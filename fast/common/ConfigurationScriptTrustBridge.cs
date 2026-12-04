using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.Diagnostics;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class ConfigurationRuntimeBridge {
    private static long trustInventoryVersion;
    private sealed class TrustAuthority : ConfigurationScriptTrustTransactions.IAuthorityLease {
      internal string SessionValue, GenerationValue;
      internal long Deadline, InventoryVersion;
      internal Action CurrentAssert;
      public string Session => SessionValue;
      public string Generation => GenerationValue;
      public long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
      public void Revalidate() {
        Require(CurrentAssert != null && SessionValue == activeSession && GenerationValue == generation &&
          InventoryVersion == trustInventoryVersion && NowMs < Deadline, "TRUST_REVIEW_EXPIRED"); CurrentAssert();
      }
    }
    private static string TrustToken() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    private static void ResetTrustSession() {
      trustInventoryVersion++; PendingIdentityMoves = new Dictionary<string, JObject>(StringComparer.Ordinal); ResetCopyRepairSession();
      // Never delete/reconstruct a durable journal or reset wall-clock evidence on Node reconnect.
    }
    private static TrustAuthority NewTrustAuthority(JObject body, Action assert, long deadline) => new TrustAuthority {
      SessionValue = (string)body["session"], GenerationValue = (string)body["generation"], InventoryVersion = trustInventoryVersion,
      Deadline = deadline, CurrentAssert = assert
    };
    private static void WriteTrustConfigMirror(SQLiteConnection db, SQLiteTransaction tx, JArray plans) {
      // Read current ordinary values inside the write transaction, not stale review-time copies.
      // Only state/choice/revision change; YAML, aliases, values, inactive metadata and secrets remain intact.
      var current = ReadRows(db, tx).OfType<JObject>().ToDictionary(row => (string)row["id"], StringComparer.Ordinal);
      EnsureConfigurationTables(db, tx);
      foreach (JObject plan in plans) {
        current.TryGetValue((string)plan["id"], out var prior);
        Require(prior == null || (string)prior["libraryId"] == (string)plan["libraryId"] && (string)prior["relativePath"] == (string)plan["relativePath"], "TRUST_IDENTITY_CHANGED");
        var next = prior == null ? new JObject { ["id"] = plan["id"].DeepClone(), ["libraryId"] = plan["libraryId"].DeepClone(), ["relativePath"] = plan["relativePath"].DeepClone(),
          ["values"] = new JObject(), ["aliases"] = new JObject(), ["revision"] = "0" } : (JObject)prior.DeepClone();
        var revision = Revision((string)next["revision"]); Require(revision < ConfigurationScriptTrust.MaxInteger, "REVISION_LIMIT");
        next["revision"] = (revision + 1).ToString(System.Globalization.CultureInfo.InvariantCulture); next["state"] = plan["row"]["state"].DeepClone();
        next["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); WriteRow(db, tx, next); WriteBackupRowMetadata(db, tx, plan);
      }
    }
    private static void ClearUnattemptedTrustJournal(ConfigurationScriptTrustTransactions.Review review) {
      Require(!review.StageAttempted && !review.CommitAttempted, "TRUST_RECOVERY_REQUIRED");
      using (var db = OpenExisting(false)) using (var c = db.CreateCommand()) {
        if (!HasTable(db, null, "config_script_trust_journal")) return;
        c.CommandText = ConfigurationScriptTrustTransactions.DeleteJournalSql; c.Parameters.AddWithValue("@id", review.OperationId); c.Parameters.AddWithValue("@intent", review.IntentHash); c.ExecuteNonQuery();
      }
    }

    private sealed class TrustConfigJournal {
      internal string Id, Intent, ExactRequest;
      internal bool StageAttempted, CommitStarted;
    }
    private static TrustConfigJournal BeginTrustConfigJournal(string expected, JArray plans) {
      using (var db = OpenExisting(false))
#pragma warning disable 618
      using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
        if (!ConfigurationScriptTrust.IsInstalled(db, tx)) return null;
        Require(!HasTrustJournal(db, tx), "TRUST_RECOVERY_REQUIRED");
        var relevant = new JArray(plans.OfType<JObject>().Select(plan => new JObject { ["id"] = plan["id"].DeepClone(),
          ["libraryId"] = plan["libraryId"].DeepClone(), ["relativePath"] = plan["relativePath"].DeepClone(), ["state"] = plan["row"]["state"].DeepClone(),
          ["choice"] = plan["choice"]?.DeepClone() ?? JValue.CreateNull() }));
        var journal = new TrustConfigJournal { Id = Guid.NewGuid().ToString("D"), Intent = Hash(new JArray(expected, relevant).ToString(Formatting.None)) };
        using (var c = db.CreateCommand()) {
          c.Transaction = tx; c.CommandText = "CREATE TABLE IF NOT EXISTS config_script_trust_config_journal(singleton INTEGER PRIMARY KEY CHECK(singleton=1),operation_id TEXT NOT NULL,intent_sha256 TEXT NOT NULL)"; c.ExecuteNonQuery();
          c.CommandText = "INSERT INTO config_script_trust_config_journal(singleton,operation_id,intent_sha256) VALUES(1,@id,@intent)";
          c.Parameters.AddWithValue("@id", journal.Id); c.Parameters.AddWithValue("@intent", journal.Intent); Require(c.ExecuteNonQuery() == 1, "TRUST_RECOVERY_REQUIRED");
        }
        tx.Commit(); return journal;
      }
    }
    private static void DeleteTrustConfigJournal(SQLiteConnection db, SQLiteTransaction tx, TrustConfigJournal journal) {
      if (journal == null) return;
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = "DELETE FROM config_script_trust_config_journal WHERE singleton=1 AND operation_id=@id AND intent_sha256=@intent";
        c.Parameters.AddWithValue("@id", journal.Id); c.Parameters.AddWithValue("@intent", journal.Intent); Require(c.ExecuteNonQuery() == 1, "TRUST_RECOVERY_REQUIRED");
      }
    }
    private static void ClearUnattemptedTrustConfigJournal(TrustConfigJournal journal) {
      if (journal == null || journal.StageAttempted || journal.CommitStarted) return;
      using (var db = OpenExisting(false)) DeleteTrustConfigJournal(db, null, journal);
    }
    private static bool HasTrustJournal(SQLiteConnection db, SQLiteTransaction tx) {
      long total = 0;
      foreach (var name in new[] { "config_script_trust_journal", "config_script_trust_config_journal" }) {
        if (!HasTable(db, tx, name)) continue;
        using (var c = db.CreateCommand()) { c.Transaction = tx; c.CommandText = "SELECT COUNT(*) FROM " + name; total += Convert.ToInt64(c.ExecuteScalar()); }
      }
      Require(total <= 1, "TRUST_RECOVERY_REQUIRED"); return total != 0;
    }
    private static void RequireNoPendingTrust(ConfigurationScriptTrustTransactions.Review allowed) {
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        if (!HasTrustJournal(db, tx)) return;
        Require(allowed != null, "TRUST_RECOVERY_REQUIRED"); TrustSqlStore.RequireJournal(db, tx, allowed);
      }
    }
    private sealed class TrustSqlStore : ConfigurationScriptTrustTransactions.IStore {
      internal readonly ConfigurationScriptTrustTransactions.Review Review;
      internal TrustSqlTransaction Current;
      internal readonly JArray MirrorPlans, IdentityMoves;
      internal readonly ConfigurationProtectedDigest.Snapshot IdentityAfter;
      internal readonly IdentityBackupBindings IdentityBindings;
      internal readonly bool DurableWrites;
      internal readonly JObject CopyRepairIdentity;
      private readonly byte[] identityHistoryAuthority;
      internal TrustSqlStore(ConfigurationScriptTrustTransactions.Review review, JArray mirrorPlans = null, ConfigurationProtectedDigest.Snapshot identityAfter = null, JArray identityMoves = null, IdentityBackupBindings identityBindings = null, bool durableWrites = false, JObject copyRepairIdentity = null, byte[] identityHistoryAuthority = null) {
        DurableWrites = durableWrites; CopyRepairIdentity = (JObject)copyRepairIdentity?.DeepClone(); Review = review; MirrorPlans = mirrorPlans ?? new JArray(); IdentityAfter = identityAfter; IdentityMoves = identityMoves; IdentityBindings = identityBindings;
        this.identityHistoryAuthority = identityHistoryAuthority;
      }
      public ConfigurationScriptTrustTransactions.ITransaction BeginImmediate() { Require(Current == null, "TRUST_RECOVERY_REQUIRED"); return Current = new TrustSqlTransaction(this); }
      public void CreateOrRequireMatchingJournal(ConfigurationScriptTrustTransactions.Review review) {
        RequireNoPendingTrust(review); RequireNoPendingRestoreBarrier(null);
        using (var db = OpenExisting(false)) {
        if (DurableWrites) RequireDurableCopyConnection(db);
#pragma warning disable 618
        using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
          using (var c = db.CreateCommand()) {
            c.Transaction = tx; if (!HasTable(db, tx, "config_script_trust_journal")) { c.CommandText = ConfigurationScriptTrustTransactions.JournalSchemaSql; c.ExecuteNonQuery(); }
            if (!HasTrustJournal(db, tx)) {
              c.CommandText = ConfigurationScriptTrustTransactions.InsertJournalSql;
              c.Parameters.AddWithValue("@id", review.OperationId); c.Parameters.AddWithValue("@intent", review.IntentHash);
              c.Parameters.AddWithValue("@before", review.BeforeRoot); c.Parameters.AddWithValue("@after", review.AfterRoot); c.Parameters.AddWithValue("@expires", review.JournalExpiresAtMs); Require(c.ExecuteNonQuery() == 1, "TRUST_RECOVERY_REQUIRED");
              if (identityHistoryAuthority != null) {
                c.CommandText = "INSERT INTO store_keys(name,type,expires_at) VALUES(@historyKey,'string',NULL) ON CONFLICT(name) DO UPDATE SET type='string',expires_at=NULL;" +
                  "INSERT INTO store_strings(name,value) VALUES(@historyKey,@historyAuthority) ON CONFLICT(name) DO UPDATE SET value=excluded.value";
                c.Parameters.AddWithValue("@historyKey", IdentityHistoryAuthorityKey);
                c.Parameters.Add("@historyAuthority", DbType.Binary).Value = identityHistoryAuthority;
                c.ExecuteNonQuery();
              }
            }
            RequireJournal(db, tx, review); tx.Commit();
          }
        }
        }
      }
      internal static void RequireJournal(SQLiteConnection db, SQLiteTransaction tx, ConfigurationScriptTrustTransactions.Review review) {
        using (var c = db.CreateCommand()) {
          c.Transaction = tx; c.CommandText = ConfigurationScriptTrustTransactions.SelectJournalSql;
          using (var r = c.ExecuteReader()) {
            Require(r.Read() && r.GetString(5) == "text" && r.GetInt64(6) == 36 && r.GetString(7) == "text" && r.GetInt64(8) == 44 &&
              r.GetString(9) == "text" && r.GetInt64(10) == 44 && r.GetString(11) == "text" && r.GetInt64(12) == 44 && r.GetString(13) == "integer", "TRUST_RECOVERY_REQUIRED");
            Require(r.GetString(0) == review.OperationId && r.GetString(1) == review.IntentHash && r.GetString(2) == review.BeforeRoot &&
              r.GetString(3) == review.AfterRoot && r.GetInt64(4) == review.JournalExpiresAtMs && !r.Read(), "TRUST_RECOVERY_REQUIRED");
          }
        }
      }
      public void RequireMatchingJournal(ConfigurationScriptTrustTransactions.Review review) {
        if (Current != null) RequireJournal(Current.Db, Current.Tx, review);
        else using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) RequireJournal(db, tx, review);
      }
      public JObject ResolveAuthenticatedReceipt(string operationId, string intentHash) { throw new NotSupportedException("Use the token-bound read-only bridge resolution route."); }
    }
    private sealed class TrustSqlTransaction : ConfigurationScriptTrustTransactions.ITransaction {
      internal readonly SQLiteConnection Db;
      internal readonly SQLiteTransaction Tx;
      private readonly TrustSqlStore store;
      private readonly ConfigurationProtectedDigest.Snapshot protection;
      public string ConfigurationRoot => protection.ConfigurationRoot;
      public JObject TrustSnapshot => (JObject)protection.ScriptTrust.DeepClone();
      internal TrustSqlTransaction(TrustSqlStore store) {
        this.store = store; Db = OpenExisting(false);
        try {
          if (store.DurableWrites) RequireDurableCopyConnection(Db);
#pragma warning disable 618
          Tx = Db.BeginTransaction(false);
#pragma warning restore 618
          protection = ConfigurationProtectedDigest.Read(Db, Tx);
        } catch { Tx?.Dispose(); Db.Dispose(); throw; }
      }
      public string BuildExactCoreRequest(string beforeRoot, string afterRoot) {
        Require(protection.TrustedSetHash == beforeRoot, "TRUST_REVIEW_CHANGED");
        if (store.CopyRepairIdentity != null) { RequireUnownedCopy(protection, store.CopyRepairIdentity); RequireUnownedCopyMetadata(Db, Tx, store.CopyRepairIdentity, false); }
        if (store.IdentityMoves != null) ValidateIdentityAuxiliaryMoves(Db, Tx, store.IdentityMoves);
        store.IdentityBindings?.Revalidate(Db, Tx);
        return LicenseRuntime.DescribeExistingScriptTrustRequest(Db, Tx, beforeRoot, afterRoot);
      }
      public void WriteTrustAndEnvelope(JObject before, JObject after, byte[] envelope) {
        if (store.IdentityAfter != null) {
          Require(store.IdentityAfter.ConfigurationRoot == store.Review.AfterConfigurationRoot && store.IdentityAfter.TrustedSetHash == store.Review.AfterRoot, "TRUST_REVIEW_CHANGED");
          // First identity reconciliation can migrate an empty store without any path or mirror writes.
          EnsureConfigurationTables(Db, Tx);
          store.IdentityBindings?.Write(Db, Tx);
          if (store.IdentityMoves != null && store.IdentityMoves.Count > 0) WriteReconciledIdentityPaths(Db, Tx, store.IdentityMoves);
          if (store.MirrorPlans.Count > 0) WriteTrustConfigMirror(Db, Tx, store.MirrorPlans);
          ConfigurationProtectedDigest.Write(Db, Tx, protection, store.IdentityAfter);
          WriteLicenseEnvelope(Db, Tx, envelope); return;
        }
        if (store.MirrorPlans.Count > 0) {
          var protectedAfter = ConfigurationProtectedDigest.Plan(protection, store.MirrorPlans, new JArray(), false);
          Require(protectedAfter.ConfigurationRoot == store.Review.AfterConfigurationRoot, "TRUST_REVIEW_CHANGED");
          WriteTrustConfigMirror(Db, Tx, store.MirrorPlans); ConfigurationProtectedDigest.Write(Db, Tx, protection, protectedAfter);
        }
        if (!JToken.DeepEquals(before, after)) ConfigurationScriptTrust.Write(Db, Tx, before, after);
        WriteLicenseEnvelope(Db, Tx, envelope);
      }
      public void RevalidateReadback(string expectedRoot) {
        Require(ConfigurationProtectedDigest.Read(Db, Tx).TrustedSetHash == expectedRoot, "TRUST_STATE_INVALID");
        if (store.CopyRepairIdentity != null) RequireUnownedCopyMetadata(Db, Tx, store.CopyRepairIdentity, false);
      }
      // Identity/copy transactions keep their existing exact journal; source review receipts are retired.
      public void WriteReceiptAndDeleteMatchingJournal(ConfigurationScriptTrustTransactions.Review review) {
        using (var c = Db.CreateCommand()) {
          c.Transaction = Tx; c.CommandText = ConfigurationScriptTrustTransactions.DeleteJournalSql;
          c.Parameters.AddWithValue("@id", review.OperationId); c.Parameters.AddWithValue("@intent", review.IntentHash);
          Require(c.ExecuteNonQuery() == 1, "TRUST_RECOVERY_REQUIRED");
        }
      }
      public void Commit() { Tx.Commit(); }
      public bool Rollback() { Tx.Rollback(); return true; }
      public void Dispose() { Tx.Dispose(); Db.Dispose(); store.Current = null; }
    }
    private sealed class TrustCoreAdapter : ConfigurationScriptTrustTransactions.ICore {
      private readonly TrustSqlStore store;
      internal TrustCoreAdapter(TrustSqlStore store) { this.store = store; }
      public string LiveEpoch => null;
      public bool ExactLiveRetrySupported => false; // Existing Core API exposes no verified restart/cache epoch.
      public byte[] StageExact(string exactRequest) {
        Require(store.Current != null, "TRUST_RECOVERY_REQUIRED");
        return LicenseRuntime.StageExistingScriptTrust(store.Current.Db, store.Current.Tx, store.Review.BeforeRoot, store.Review.AfterRoot,
          request => Require(request == exactRequest, "TRUST_RECOVERY_REQUIRED"));
      }
    }
  }
}
