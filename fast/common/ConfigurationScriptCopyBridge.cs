using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class ConfigurationRuntimeBridge {
    private static ConfigurationScriptTrustSources.CopyInventory copyInventory;
    private static readonly Dictionary<string, JObject> copyOwnerObjects = new Dictionary<string, JObject>(StringComparer.Ordinal);
    private static bool copyHistoryExhausted;
    private static void ResetCopyRepairSession() { copyInventory = null; copyOwnerObjects.Clear(); copyHistoryExhausted = false; }
    // Cleanup/release for already admitted work remains available; only new authority is blocked.
    private static void RequireNoPendingCopyRepair(string operation) {
      if (new[] { "inspect", "readTrustState", "trustCapabilities", "resolveTrustChange", "resolveScriptCopyIdentity", "releaseTrustAdmission", "theme", "closeEditor", "closeBackupPreview", "resolveBackupRestore" }.Contains(operation, StringComparer.Ordinal)) return;
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) Require(ConfigurationScriptCopyBarrier.Read(db, tx) == null, "IDENTITY_REPAIR_BARRIER_PENDING");
    }
    private static JObject AssignMissingScriptIdentity(JObject body, Action assert) {
      var target = body["target"] as JObject; var edit = body["edit"] as JObject;
      Require(target != null && edit != null && Uuid((string)edit["newId"]), "IDENTITY_REPAIR_REQUEST_INVALID");
      assert();
      using (var sources = new ConfigurationScriptTrustSources(new JArray(), null, false, true))
      using (CredentialVault.AcquireExistingWriteLock()) {
        using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
          using (var command = db.CreateCommand()) {
            command.Transaction = tx; command.CommandText = "SELECT 1 FROM config WHERE id=@id OR library_id=@library AND relative_path=@path COLLATE NOCASE LIMIT 1";
            command.Parameters.AddWithValue("@id", (string)edit["newId"]); command.Parameters.AddWithValue("@library", (string)target["libraryId"]);
            command.Parameters.AddWithValue("@path", (string)target["relativePath"]); Require(command.ExecuteScalar() == null, "IDENTITY_CONFLICT");
          }
          RequireUnownedCopyMetadata(db, tx, new JObject { ["newId"] = edit["newId"].DeepClone(), ["libraryId"] = target["libraryId"].DeepClone(), ["candidatePath"] = target["relativePath"].DeepClone() });
        }
        return sources.InsertMissingIdentity(target, edit, assert);
      }
    }
    internal static void RequireUnownedPythonIdentity(string id) {
      Require(Uuid(id), "IDENTITY_REPAIR_REQUEST_INVALID"); RequireNoPendingTrust(null); RequireNoPendingRestore(null); RequireNoPendingCopyRepair(null);
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        foreach (var table in new[] { "config", "config_script_identity_observations", "config_script_trust_rows" }) {
          if (!HasTable(db, tx, table)) continue;
          using (var command = db.CreateCommand()) {
            command.Transaction = tx; command.CommandText = "SELECT 1 FROM " + table + " WHERE id=@id LIMIT 1";
            command.Parameters.AddWithValue("@id", id); Require(command.ExecuteScalar() == null, "IDENTITY_CONFLICT");
          }
        }
        RequireUnownedCopyMetadata(db, tx, new JObject { ["newId"] = id }, false);
      }
    }
    private static JObject ObserveScriptSourceInventory(JObject body, Action assert) {
      RequireNoPendingTrust(null); RequireNoPendingRestore(null); assert();
      Require(!copyHistoryExhausted, "IDENTITY_REPAIR_WRITER_UNAVAILABLE");
      var declared = body["entries"] as JArray; var verified = body["verifiedFeatures"] as JArray;
      Require(declared != null && verified != null && verified.Count <= ConfigurationScriptTrust.MaxRows, "IDENTITY_REPAIR_REQUEST_INVALID");
      using (var sources = new ConfigurationScriptTrustSources(new JArray(), null, false, true))
      using (CredentialVault.AcquireExistingWriteLock()) {
        var captured = sources.CaptureCopyInventory(declared); var eligible = new HashSet<string>(StringComparer.Ordinal);
        var selected = new Dictionary<string, JObject>(StringComparer.Ordinal);
        var groups = captured.OfType<JObject>().Where(row => Uuid((string)row["id"])).GroupBy(row => (string)row["id"], StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
          var protection = ConfigurationProtectedDigest.Read(db, tx); LicenseRuntime.VerifyScriptTrust(db, tx, protection.TrustedSetHash);
          Require(protection.CopyRepairBarrier == null, "IDENTITY_REPAIR_BARRIER_PENDING");
          var verifiedIds = new HashSet<string>(StringComparer.Ordinal);
          foreach (var value in verified) {
            var row = value as JObject; ConfigurationScriptTrust.Exact(row, "id", "libraryId", "relativePath", "sourceSha256");
            var id = (string)row["id"];
            Require(Uuid(id) && verifiedIds.Add(id), "IDENTITY_REPAIR_REQUEST_INVALID");
            Require(groups.TryGetValue(id, out var rows), "IDENTITY_REPAIR_SOURCE_CHANGED");
            if (rows.Length != 1) continue;
            var current = rows[0];
            Require(new[] { "id", "libraryId", "relativePath", "sourceSha256" }.All(key => JToken.DeepEquals(current[key], row[key])), "IDENTITY_REPAIR_SOURCE_CHANGED");
            RequireProtectedCopyOwner(protection, current);
            selected.Add(id, current);
          }
          foreach (var group in groups.Where(item => item.Value.Length > 1)) {
            var matches = group.Value.Where(row => IsProtectedCopyOwner(protection, row)).ToArray();
            if (matches.Length == 1) selected.Add(group.Key, matches[0]);
          }
          foreach (var owner in selected) {
            if (copyOwnerObjects.TryGetValue(owner.Key, out var prior)) {
              // Only a unique, protected owner can carry the same native file across libraries.
              // Duplicate recovery still requires the original library and root.
              var current = owner.Value;
              var moved = groups[owner.Key].Length == 1 && (string)prior["libraryId"] != (string)current["libraryId"];
              var sameRoot = new[] { "libraryId", "canonicalRoot", "rootIdentity" }.All(key => JToken.DeepEquals(prior[key], current[key]));
              Require((moved || sameRoot) && JToken.DeepEquals(prior["fileIdentity"], current["fileIdentity"]), "IDENTITY_REPAIR_OWNER_CHANGED");
            }
            eligible.Add(owner.Key);
          }
        }
        var baseline = new JArray(captured.OfType<JObject>().Where(row => !selected.ContainsKey((string)row["id"] ?? "") || groups[(string)row["id"]].Length == 1 || ReferenceEquals(selected[(string)row["id"]], row)).Select(row => row.DeepClone()));
        var objects = copyInventory == null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(copyInventory.KnownObjects, StringComparer.Ordinal);
        var paths = copyInventory == null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : new HashSet<string>(copyInventory.KnownPaths, StringComparer.OrdinalIgnoreCase);
        foreach (JObject row in baseline) { objects.Add(ConfigurationScriptTrustSources.CopyObjectKey(row)); paths.Add(ConfigurationScriptTrustSources.CopyPathKey(row)); }
        if (objects.Count > ConfigurationScriptTrust.MaxRows || paths.Count > ConfigurationScriptTrust.MaxRows || copyOwnerObjects.Count + eligible.Count(id => !copyOwnerObjects.ContainsKey(id)) > ConfigurationScriptTrust.MaxRows) {
          copyHistoryExhausted = true; copyInventory = null; throw new ConfigurationScriptTrust.TrustException("IDENTITY_REPAIR_WRITER_UNAVAILABLE");
        }
        sources.Revalidate(); assert();
        foreach (var owner in selected) copyOwnerObjects[owner.Key] = (JObject)owner.Value.DeepClone();
        copyInventory = new ConfigurationScriptTrustSources.CopyInventory { Token = TrustToken(), Session = activeSession, Generation = generation,
          Entries = baseline, EligibleIds = eligible, KnownObjects = objects, KnownPaths = paths };
        return new JObject { ["inventoryToken"] = copyInventory.Token, ["observed"] = captured.Count,
          ["owners"] = new JArray(selected.Values.Select(row => new JObject { ["id"] = row["id"].DeepClone(), ["libraryId"] = row["libraryId"].DeepClone(),
            ["relativePath"] = row["relativePath"].DeepClone(), ["sourceSha256"] = row["sourceSha256"].DeepClone() })) };
      }
    }
    private static void RequireProtectedCopyOwner(ConfigurationProtectedDigest.Snapshot protection, JObject owner) {
      Require(IsProtectedCopyOwner(protection, owner), "IDENTITY_REPAIR_OWNER_CHANGED");
    }
    /// <summary>Checks the exact protected identity and any configuration or trust owner.</summary>
    private static bool IsProtectedCopyOwner(ConfigurationProtectedDigest.Snapshot protection, JObject owner) {
      var prior = protection.IdentityObservations.OfType<JObject>().SingleOrDefault(row => (string)row["id"] == (string)owner["id"]);
      if (prior == null || !new[] { "libraryId", "relativePath", "canonicalRoot", "rootIdentity" }.All(key => JToken.DeepEquals(prior[key], owner[key])) ||
        (string)prior["sourceHash"] != (string)owner["sourceSha256"]) return false;
      var config = protection.Rows.SingleOrDefault(row => row.Id == (string)owner["id"]);
      var policy = ((JArray)protection.ScriptTrust["rows"]).OfType<JObject>().SingleOrDefault(row => (string)row["id"] == (string)owner["id"]);
      return (config == null || config.LibraryId == (string)owner["libraryId"] && config.RelativePath == (string)owner["relativePath"]) &&
        (policy == null || (string)policy["libraryId"] == (string)owner["libraryId"] && (string)policy["relativePath"] == (string)owner["relativePath"]);
    }
    private static void RequireUnownedCopy(ConfigurationProtectedDigest.Snapshot protection, JObject barrier) {
      // A recreated path may retain old IDs; the fresh ID must inherit none of their state.
      var id = (string)barrier["newId"];
      Require(!protection.Rows.Any(row => row.Id == id) &&
        !protection.IdentityObservations.OfType<JObject>().Any(row => (string)row["id"] == id) &&
        !((JArray)protection.ScriptTrust["rows"]).OfType<JObject>().Any(row => (string)row["id"] == id), "IDENTITY_REPAIR_REJECTED");
    }
    // Presence only, using existing fixed metadata tables. Never enumerate IDs, read secret
    // payloads, initialize custody or adopt orphan records. Exact namespace equality matches
    // CredentialVault.NormalizeAppId and its existing canonical-UUID lookup contract.
    private static void RequireUnownedCopyMetadata(SQLiteConnection db, SQLiteTransaction tx, JObject barrier, bool checkLocation = true) {
      var id = (string)barrier["newId"]; Require(Uuid(id), "IDENTITY_REPAIR_REJECTED");
      foreach (var table in new[] { "config_backup_metadata", "config_backup_retained", "config_backup_retained_secrets", "config_backup_secret_scope",
        "config_web_revision", "config_web_yaml", "script_origin", "script_install_origin", "config_install_review", "credentials" }) {
        if (!HasTable(db, tx, table)) continue;
        using (var command = db.CreateCommand()) {
          command.Transaction = tx;
          command.CommandText = "SELECT 1 FROM " + table + (table == "credentials" ? " WHERE app_id=@id LIMIT 1" : " WHERE id=@id LIMIT 1");
          command.Parameters.AddWithValue("@id", id);
          Require(command.ExecuteScalar() == null, "IDENTITY_REPAIR_REJECTED");
          if (checkLocation && new[] { "config_backup_retained", "config_backup_retained_secrets", "config_backup_secret_scope", "script_origin", "script_install_origin", "config_install_review" }.Contains(table, StringComparer.Ordinal)) {
            command.Parameters.Clear();
            command.CommandText = "SELECT 1 FROM " + table + " WHERE library_id=@library AND relative_path=@path COLLATE NOCASE LIMIT 1";
            command.Parameters.AddWithValue("@library", (string)barrier["libraryId"]);
            command.Parameters.AddWithValue("@path", (string)barrier["candidatePath"]);
            Require(command.ExecuteScalar() == null, "IDENTITY_REPAIR_REJECTED");
          }
        }
      }
    }
    private static JObject RepairScriptCopyIdentity(JObject body, Action assert) {
      var protectedTransitionAttempted = false;
      try {
        RequireNoPendingTrust(null); RequireNoPendingRestore(null); assert();
        var prior = copyInventory;
        Require(prior != null && !copyHistoryExhausted && prior.Token == (string)body["inventoryToken"] && prior.Session == activeSession && prior.Generation == generation, "IDENTITY_REPAIR_WRITER_UNAVAILABLE");
        Require(prior.KnownObjects.Count < ConfigurationScriptTrust.MaxRows && prior.KnownPaths.Count < ConfigurationScriptTrust.MaxRows, "IDENTITY_REPAIR_REJECTED");
        Require(prior.EligibleIds.Contains((string)body["owner"]?["id"] ?? ""), "IDENTITY_REPAIR_REJECTED");
        var authority = NewTrustAuthority(body, assert, Math.Min((long)body["authorizationExpiresAt"], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 10000));
        using (var sources = new ConfigurationScriptTrustSources(new JArray(), null, false, true))
        using (CredentialVault.AcquireExistingWriteLock()) {
          var edit = sources.PrepareCopyEdit(prior, body["owner"] as JObject, body["candidate"] as JObject, body["package"] as JObject, body["edit"] as JObject);
          ConfigurationProtectedDigest.Snapshot before;
          using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
            before = ConfigurationProtectedDigest.Read(db, tx); LicenseRuntime.VerifyScriptTrust(db, tx, before.TrustedSetHash);
            Require(before.CopyRepairBarrier == null, "IDENTITY_REPAIR_BARRIER_PENDING");
            RequireProtectedCopyOwner(before, prior.Entries.OfType<JObject>().Single(row => (string)row["id"] == (string)edit.Barrier["id"]));
            RequireUnownedCopy(before, edit.Barrier);
            RequireUnownedCopyMetadata(db, tx, edit.Barrier, false);
          }
          sources.Revalidate(); authority.Revalidate();
          var blocked = ConfigurationProtectedDigest.PlanCopyBarrier(before, edit.Barrier);
          protectedTransitionAttempted = true;
          CommitCopyBarrierTransition(before, blocked, sources, authority);
          // A successful durable protected transition is mandatory before the FIRST source byte.
          using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
            var readback = ConfigurationProtectedDigest.Read(db, tx); Require(readback.TrustedSetHash == blocked.TrustedSetHash && JToken.DeepEquals(readback.CopyRepairBarrier, edit.Barrier), "IDENTITY_REPAIR_OUTCOME_UNKNOWN");
            LicenseRuntime.VerifyScriptTrust(db, tx, readback.TrustedSetHash);
          }
          sources.WriteCopyToken(edit, authority.Revalidate);
          sources.Revalidate(); authority.Revalidate();
          var cleared = ConfigurationProtectedDigest.PlanCopyBarrier(blocked, null);
          CommitCopyBarrierTransition(blocked, cleared, sources, authority);
          // The new ID has no inherited row, approval, credentials or source history.
          prior.KnownObjects.Add((string)edit.Barrier["rootIdentity"] + ":" + (string)edit.Barrier["candidateIdentity"]);
          prior.KnownPaths.Add((string)edit.Barrier["libraryId"] + "/" + (string)edit.Barrier["candidatePath"]);
          snapshots.Clear(); snapshotOrder.Clear();
          return new JObject { ["committed"] = true, ["id"] = edit.Barrier["newId"].DeepClone(), ["libraryId"] = edit.Barrier["libraryId"].DeepClone(),
            ["relativePath"] = edit.Barrier["candidatePath"].DeepClone(), ["sourceSha256"] = edit.Barrier["afterHash"].DeepClone() };
        }
      } catch {
        // No catch path writes source bytes, retries Core, clears a barrier or claims rollback.
        throw new ConfigurationScriptTrust.TrustException(protectedTransitionAttempted ? "IDENTITY_REPAIR_OUTCOME_UNKNOWN" : "IDENTITY_REPAIR_REJECTED");
      }
    }
    private static void RequireDurableCopyConnection(SQLiteConnection db) {
      using (var command = db.CreateCommand()) {
        command.CommandText = "PRAGMA synchronous=FULL"; command.ExecuteNonQuery();
        command.CommandText = "PRAGMA synchronous"; Require(Convert.ToInt64(command.ExecuteScalar()) == 2, "IDENTITY_REPAIR_REJECTED");
        command.CommandText = "PRAGMA journal_mode"; var mode = Convert.ToString(command.ExecuteScalar());
        Require(new[] { "delete", "truncate", "persist", "wal" }.Contains(mode, StringComparer.OrdinalIgnoreCase), "IDENTITY_REPAIR_REJECTED");
      }
    }
    private static void CommitCopyBarrierTransition(ConfigurationProtectedDigest.Snapshot before, ConfigurationProtectedDigest.Snapshot after,
      ConfigurationScriptTrustSources sources, TrustAuthority authority) {
      var operation = Guid.NewGuid().ToString("D"); var intent = ConfigurationScriptTrust.Digest(new[] { "fastgoto.script-copy-barrier.intent/v1", operation, before.TrustedSetHash, after.TrustedSetHash, authority.Session, authority.Generation });
      using (var review = new ConfigurationScriptTrustTransactions.Review(operation, intent, before.ConfigurationRoot, before.TrustedSetHash, after.TrustedSetHash,
        before.ScriptTrust, after.ScriptTrust, new BorrowedCopySources(sources), authority, authority.Deadline, false, after.ConfigurationRoot)) {
        var store = new TrustSqlStore(review, identityAfter: after, identityMoves: new JArray(), durableWrites: true, copyRepairIdentity: after.CopyRepairBarrier ?? before.CopyRepairBarrier);
        try { review.Execute(store, new TrustCoreAdapter(store)); }
        catch {
          if (!review.StageAttempted && !review.CommitAttempted) ClearUnattemptedTrustJournal(review);
          throw;
        }
      }
    }
    private sealed class BorrowedCopySources : ConfigurationScriptTrustTransactions.ISourceLease {
      private readonly ConfigurationScriptTrustSources sources;
      internal BorrowedCopySources(ConfigurationScriptTrustSources sources) { this.sources = sources; }
      public string DependencyCoverage => sources.DependencyCoverage;
      public JArray Inventory => sources.Inventory;
      public string InventoryDigest => sources.InventoryDigest;
      public void Revalidate() => sources.Revalidate();
      public void RequireRegisteredRoots(JArray roots) => sources.RequireRegisteredRoots(roots);
      public bool IsInRegisteredScope(JObject evidence, JArray roots) => sources.IsInRegisteredScope(evidence, roots);
      public void Dispose() { } // The outer repair owns every native guard through both transitions.
    }
    private static JObject ResolveScriptCopyIdentity() {
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        var protection = ConfigurationProtectedDigest.Read(db, tx); var journal = HasTrustJournal(db, tx);
        try { LicenseRuntime.VerifyScriptTrust(db, tx, protection.TrustedSetHash); }
        catch { return new JObject { ["outcome"] = "unknown", ["recoveryRequired"] = true }; }
        if (protection.CopyRepairBarrier == null) return new JObject { ["outcome"] = journal ? "unknown" : "none", ["recoveryRequired"] = journal };
        try {
          using (var sources = new ConfigurationScriptTrustSources(new JArray(), null, false, true)) return new JObject {
            ["outcome"] = sources.ClassifyCopyBarrier(protection.CopyRepairBarrier), ["recoveryRequired"] = true };
        } catch { return new JObject { ["outcome"] = "unknown", ["recoveryRequired"] = true }; }
      }
    }
  }
}
