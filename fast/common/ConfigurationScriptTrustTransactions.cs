using System;
using System.Collections.Generic;
using System.Linq;
using FastContracts;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>
  /// Host-only source-candidate transaction coordinator, used by concrete SQLite/entry-source
  /// adapters in ConfigurationScriptTrustBridge. An uncertain outcome retains its journal;
  /// identity recovery must match a newly verified complete plan and obtain native acceptance.
  /// </summary>
  internal static class ConfigurationScriptTrustTransactions {
    internal const string JournalSchemaSql = "CREATE TABLE config_script_trust_journal(singleton INTEGER PRIMARY KEY CHECK(singleton=1),operation_id TEXT NOT NULL,intent_sha256 TEXT NOT NULL,before_root TEXT NOT NULL,after_root TEXT NOT NULL,review_expires_ms INTEGER NOT NULL)";
    internal const string InsertJournalSql = "INSERT INTO config_script_trust_journal(singleton,operation_id,intent_sha256,before_root,after_root,review_expires_ms) VALUES(1,@id,@intent,@before,@after,@expires)";
    internal const string SelectJournalSql = "SELECT operation_id,intent_sha256,before_root,after_root,review_expires_ms,typeof(operation_id),length(CAST(operation_id AS BLOB)),typeof(intent_sha256),length(CAST(intent_sha256 AS BLOB)),typeof(before_root),length(CAST(before_root AS BLOB)),typeof(after_root),length(CAST(after_root AS BLOB)),typeof(review_expires_ms) FROM config_script_trust_journal WHERE singleton=1";
    internal const string DeleteJournalSql = "DELETE FROM config_script_trust_journal WHERE singleton=1 AND operation_id=@id AND intent_sha256=@intent";

    // The trusted source adapter owns actual immutable entry-file bytes,
    // canonical realpath ancestry, library/permission identity, and their lease until execution ends.
    // Imports/dynamic imports/native dependencies remain outside this entry-only hash.
    // Booleans sent by the browser/Node can never implement this interface.
    internal interface ISourceLease : IDisposable {
      string DependencyCoverage { get; }
      JArray Inventory { get; } // Complete Host inventory, not a caller-selected exit subset.
      string InventoryDigest { get; }
      void Revalidate();
      void RequireRegisteredRoots(JArray roots); // Host registration identity, realpath/reparse/overlap checks.
      bool IsInRegisteredScope(JObject evidence, JArray roots);
    }
    internal interface IAuthorityLease {
      string Session { get; }
      string Generation { get; }
      long NowMs { get; }
      void Revalidate(); // Admitted gRPC session, cancellation, generation AND review/browser deadline.
    }
    internal interface ICore {
      string LiveEpoch { get; } // Optional verified native epoch; null when unavailable.
      bool ExactLiveRetrySupported { get; } // False without a trustworthy native epoch/cache capability.
      // The exact same request includes operation, old/new roots and every Context field.
      // Native acceptance may be a live exact replay or a fresh stage of the same verified
      // transition after restart. Never infer cache/epoch continuity or replace native
      // rejection with a new empty context; the existing opaque before-context is required.
      byte[] StageExact(string exactRequest);
    }
    internal interface ITransaction : IDisposable {
      string ConfigurationRoot { get; }
      JObject TrustSnapshot { get; }
      string BuildExactCoreRequest(string beforeRoot, string afterRoot);
      void WriteTrustAndEnvelope(JObject before, JObject after, byte[] envelope);
      void WriteReceiptAndDeleteMatchingJournal(Review review);
      void RevalidateReadback(string expectedRoot);
      void Commit();
      bool Rollback(); // true only on a positively established rollback, never guessed from an exception.
    }
    internal interface IStore {
      // Must serialize with ALL configuration/backup/vault/trust mutations and use BEGIN IMMEDIATE.
      ITransaction BeginImmediate();
      // Durable standalone write BEFORE native Change. Cannot replace another unresolved operation.
      void CreateOrRequireMatchingJournal(Review review);
      void RequireMatchingJournal(Review review);
      // Receipt must be authenticated against the existing protected envelope and operation intent.
      // A plaintext journal by itself cannot reconstruct approval or establish success after restart.
      JObject ResolveAuthenticatedReceipt(string operationId, string intentHash);
    }
    internal sealed class Review : IDisposable {
      internal readonly string OperationId, IntentHash, ConfigurationRoot, AfterConfigurationRoot, BeforeRoot, AfterRoot, Session, Generation;
      internal readonly long ExpiresAtMs, JournalExpiresAtMs;
      private readonly JObject before, after;
      private readonly ISourceLease sources;
      private readonly IAuthorityLease authority;
      private string exactRequest, nativeEpoch;
      private bool attempted, consumed, rollbackConfirmed, commitStarted, disposed;
      private readonly bool revocationOnly;
      internal Review(string operationId, string intentHash, string configurationRoot, string beforeRoot, string afterRoot,
        JObject before, JObject after, ISourceLease sources, IAuthorityLease authority, long expiresAtMs, bool revocationOnly = false, string afterConfigurationRoot = null, long? journalExpiresAtMs = null) {
        OperationId = operationId; IntentHash = intentHash; ConfigurationRoot = configurationRoot; AfterConfigurationRoot = afterConfigurationRoot ?? configurationRoot; BeforeRoot = beforeRoot; AfterRoot = afterRoot;
        this.before = (JObject)before.DeepClone(); this.after = (JObject)after.DeepClone(); this.sources = sources; this.authority = authority;
        Session = authority.Session; Generation = authority.Generation; ExpiresAtMs = expiresAtMs; this.revocationOnly = revocationOnly;
        JournalExpiresAtMs = journalExpiresAtMs ?? expiresAtMs;
      }
      internal JObject Before => (JObject)before.DeepClone();
      internal JObject After => (JObject)after.DeepClone();
      internal bool StageAttempted => attempted;
      internal bool CommitAttempted => commitStarted;
      private void Revalidate() {
        ConfigurationScriptTrust.Require(!disposed, "TRUST_REVIEW_EXPIRED"); authority.Revalidate(); sources.Revalidate();
        ConfigurationScriptTrust.Require(authority.Session == Session && authority.Generation == Generation && authority.NowMs < ExpiresAtMs, "TRUST_REVIEW_EXPIRED");
        ConfigurationScriptTrust.Require(revocationOnly || authority.NowMs >= (long)after["clockHighWaterMs"], "TRUST_CLOCK_ROLLBACK");
      }
      internal JObject Execute(IStore store, ICore core) {
        ConfigurationScriptTrust.Require(!consumed, "TRUST_OUTCOME_UNKNOWN"); consumed = true;
        return CommitExact(store, core, false);
      }
      // Retained explicit live-review retry; callers cannot reconstruct its native epoch from a journal.
      // Identity reconciliation instead rebuilds the complete current plan, matches both journal roots,
      // and requires native exact-request acceptance inside a fresh admitted transaction.
      internal JObject RetryLive(IStore store, ICore core) {
        ConfigurationScriptTrust.Require(consumed && attempted && rollbackConfirmed && !commitStarted && exactRequest != null &&
          core.ExactLiveRetrySupported && nativeEpoch != null && core.LiveEpoch == nativeEpoch, "TRUST_RECOVERY_REQUIRED");
        return CommitExact(store, core, true);
      }
      private JObject CommitExact(IStore store, ICore core, bool retry) {
        Revalidate();
        if (!retry) store.CreateOrRequireMatchingJournal(this); else store.RequireMatchingJournal(this);
        using (var tx = store.BeginImmediate()) {
          byte[] envelope = null;
          try {
            store.RequireMatchingJournal(this); Revalidate();
            ConfigurationScriptTrust.Require(tx.ConfigurationRoot == ConfigurationRoot &&
              ConfigurationScriptTrust.PolicyHash(tx.TrustSnapshot) == ConfigurationScriptTrust.PolicyHash(before), "TRUST_REVIEW_CHANGED");
            var request = tx.BuildExactCoreRequest(BeforeRoot, AfterRoot);
            ConfigurationScriptTrust.Require(!string.IsNullOrEmpty(request), "TRUST_RECOVERY_REQUIRED");
            if (retry) ConfigurationScriptTrust.Require(request == exactRequest && core.LiveEpoch == nativeEpoch, "TRUST_RECOVERY_REQUIRED");
            else { exactRequest = request; nativeEpoch = core.LiveEpoch; }
            rollbackConfirmed = false; attempted = true;
            envelope = core.StageExact(exactRequest); // No pre-Change Inspect; exact replay checks the old request itself.
            ConfigurationScriptTrust.Require(envelope != null && envelope.Length > 0 &&
              envelope.Length <= LicenseContext.MaxContextBytes, "TRUST_RECOVERY_REQUIRED");
            ConfigurationScriptTrust.Require(core.LiveEpoch == nativeEpoch, "TRUST_RECOVERY_REQUIRED");
            Revalidate(); tx.WriteTrustAndEnvelope(before, after, envelope);
            tx.RevalidateReadback(AfterRoot); tx.WriteReceiptAndDeleteMatchingJournal(this);
            Revalidate(); commitStarted = true; tx.Commit();
            return new JObject { ["outcome"] = "committed" };
          } catch {
            if (!commitStarted) { try { rollbackConfirmed = tx.Rollback(); } catch { rollbackConfirmed = false; } }
            // The standalone durable journal survives rollback, disposal, deadline, session loss,
            // Core rejection, restart and unknown COMMIT. NO cleanup/delete/reseal here.
            throw new ConfigurationScriptTrust.TrustException(commitStarted ? "TRUST_OUTCOME_UNKNOWN" : "TRUST_RECOVERY_REQUIRED");
          } finally { if (envelope != null) Array.Clear(envelope, 0, envelope.Length); }
        }
      }
      public void Dispose() { disposed = true; sources.Dispose(); } // Cannot clear durable journal or claim rollback.
    }
  }
}
