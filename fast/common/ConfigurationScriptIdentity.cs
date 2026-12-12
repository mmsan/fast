using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Protected observations of entry identity, never source approval or permission.</summary>
  internal static class ConfigurationScriptIdentity {
    internal const string SchemaSql = "CREATE TABLE IF NOT EXISTS config_script_identity_observations(id TEXT PRIMARY KEY COLLATE BINARY,library_id TEXT NOT NULL,relative_path TEXT NOT NULL,canonical_root TEXT NOT NULL,root_identity TEXT NOT NULL,source_sha256 TEXT NOT NULL)";
    internal const string SelectSql = "SELECT id,library_id,relative_path,canonical_root,root_identity,source_sha256,typeof(id),length(CAST(id AS BLOB)),typeof(library_id),length(CAST(library_id AS BLOB)),typeof(relative_path),length(CAST(relative_path AS BLOB)),typeof(canonical_root),length(CAST(canonical_root AS BLOB)),typeof(root_identity),length(CAST(root_identity AS BLOB)),typeof(source_sha256),length(CAST(source_sha256 AS BLOB)) FROM config_script_identity_observations ORDER BY id COLLATE BINARY LIMIT 20001";
    internal const string UpsertSql = "INSERT INTO config_script_identity_observations(id,library_id,relative_path,canonical_root,root_identity,source_sha256) VALUES(@id,@library,@path,@root,@rootIdentity,@source) ON CONFLICT(id) DO UPDATE SET library_id=excluded.library_id,relative_path=excluded.relative_path,canonical_root=excluded.canonical_root,root_identity=excluded.root_identity,source_sha256=excluded.source_sha256";
    internal const string MoveConfigSql = "UPDATE config SET library_id=@library,relative_path=@next WHERE id=@id AND library_id=@previousLibrary AND relative_path=@previous";
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly string[] Keys = { "id", "libraryId", "relativePath", "canonicalRoot", "rootIdentity", "sourceHash" };
    internal static JArray Read(SQLiteConnection db, SQLiteTransaction tx) {
      var rows = new JArray();
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = "SELECT type FROM sqlite_master WHERE name='config_script_identity_observations'";
        var type = c.ExecuteScalar(); if (type == null) return rows;
        ConfigurationScriptTrust.Require((string)type == "table", "TRUST_IDENTITY_INVALID"); c.CommandText = SelectSql;
        long budget = 0;
        using (var r = c.ExecuteReader()) while (r.Read()) {
          ConfigurationScriptTrust.Require(rows.Count < ConfigurationScriptTrust.MaxRows, "TRUST_IDENTITY_INVALID");
          var row = new JObject();
          for (var i = 0; i < Keys.Length; i++) {
            var maximum = i < 2 ? 36 : i < 4 ? 16384 : 64;
            ConfigurationScriptTrust.Require(r.GetString(6 + i * 2) == "text" && !r.IsDBNull(7 + i * 2), "TRUST_IDENTITY_INVALID");
            var length = r.GetInt64(7 + i * 2); budget += length;
            ConfigurationScriptTrust.Require(length > 0 && length <= maximum && budget <= 16 * 1024 * 1024, "TRUST_IDENTITY_INVALID");
            var text = r.GetString(i); ConfigurationScriptTrust.Require(Utf8.GetByteCount(text) == length, "TRUST_IDENTITY_INVALID");
            row[Keys[i]] = text;
          }
          Validate(row); rows.Add(row);
        }
      }
      return rows;
    }
    internal static void Validate(JObject row) {
      ConfigurationScriptTrust.Exact(row, Keys);
      var identity = new JObject { ["id"] = row["id"], ["libraryId"] = row["libraryId"], ["relativePath"] = row["relativePath"], ["permissionBinding"] = ConfigurationScriptTrustSources.PermissionBinding };
      ConfigurationScriptTrust.ValidateIdentity(identity);
      var root = (string)row["canonicalRoot"];
      ConfigurationScriptTrust.Require(ConfigurationScriptTrust.SourceHash(row["rootIdentity"]) && ConfigurationScriptTrust.SourceHash(row["sourceHash"]) &&
        !string.IsNullOrEmpty(root) && root.Length <= 4096 && root.IndexOf('\0') < 0 && Path.IsPathRooted(root) && Path.GetFullPath(root) == root && root != Path.GetPathRoot(root), "TRUST_IDENTITY_INVALID");
    }
    internal static string ComposeRoot(string configurationRoot, JArray observations) {
      if (observations.Count == 0) return configurationRoot; // Exact backward-compatible root until first proven observation.
      ConfigurationScriptTrust.Require(observations.Count <= ConfigurationScriptTrust.MaxRows, "TRUST_IDENTITY_INVALID");
      var fields = new List<string> { "fastgoto.script-identity.root/v1", configurationRoot, observations.Count.ToString(CultureInfo.InvariantCulture) };
      var ids = new HashSet<string>(StringComparer.Ordinal);
      foreach (JObject row in observations.OrderBy(item => (string)item["id"], StringComparer.Ordinal)) {
        Validate(row); ConfigurationScriptTrust.Require(ids.Add((string)row["id"]), "TRUST_IDENTITY_INVALID");
        fields.AddRange(Keys.Select(key => (string)row[key]));
      }
      return ConfigurationScriptTrust.Digest(fields);
    }
    internal static void Write(SQLiteConnection db, SQLiteTransaction tx, JArray before, JArray after) {
      if (JToken.DeepEquals(before, after)) return;
      ConfigurationScriptTrust.Require(JToken.DeepEquals(Read(db, tx), before), "TRUST_IDENTITY_CHANGED");
      var known = before.OfType<JObject>().ToDictionary(row => (string)row["id"], StringComparer.Ordinal);
      ConfigurationScriptTrust.Require(known.Keys.All(id => after.OfType<JObject>().Any(row => (string)row["id"] == id)), "TRUST_IDENTITY_CHANGED");
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = SchemaSql; c.ExecuteNonQuery();
        foreach (JObject row in after) {
          Validate(row); if (known.TryGetValue((string)row["id"], out var old) && JToken.DeepEquals(old, row)) continue;
          c.Parameters.Clear(); c.CommandText = UpsertSql;
          foreach (var pair in new[] { new[] { "@id", "id" }, new[] { "@library", "libraryId" }, new[] { "@path", "relativePath" }, new[] { "@root", "canonicalRoot" }, new[] { "@rootIdentity", "rootIdentity" }, new[] { "@source", "sourceHash" } }) c.Parameters.AddWithValue(pair[0], (string)row[pair[1]]);
          ConfigurationScriptTrust.Require(c.ExecuteNonQuery() == 1, "TRUST_IDENTITY_CHANGED");
        }
      }
    }
    internal sealed class Plan {
      internal JArray Observations, Moves, Pending;
      internal JObject Trust;
      internal int DeploymentReobserved;
      internal int PreviousLibraryDeploymentProofs, PendingPreviousLibraryUnscanned;
      internal int PendingLibraryChanged, PendingPathChanged, PendingFactoryHello, PendingFactoryDemo;
    }
    internal static Plan Reconcile(ConfigurationProtectedDigest.Snapshot before, ConfigurationScriptTrustSources sources, JArray targets,
        bool historicalReadAuthorized = false, bool allowActiveProjectRebind = true) {
      sources.Revalidate();
      var known = before.IdentityObservations.OfType<JObject>().ToDictionary(row => (string)row["id"], row => (JObject)row.DeepClone(), StringComparer.Ordinal);
      var config = before.Rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
      var trust = (JObject)before.ScriptTrust.DeepClone();
      var policy = ((JArray)trust["rows"]).OfType<JObject>().ToDictionary(row => (string)row["id"], StringComparer.Ordinal);
      var expectedHashes = targets.OfType<JObject>().ToDictionary(row => (string)row["id"], row => (string)row["sourceSha256"], StringComparer.Ordinal);
      var moves = new JArray(); var pending = new JArray(); var deploymentReobserved = 0;
      var previousLibraryDeploymentProofs = 0; var pendingPreviousLibraryUnscanned = 0;
      var pendingLibraryChanged = 0; var pendingPathChanged = 0; var pendingFactoryHello = 0; var pendingFactoryDemo = 0;
      foreach (JObject source in sources.Inventory) {
        var id = (string)source["id"]; var library = (string)source["libraryId"]; var path = (string)source["relativePath"];
        ConfigurationScriptTrust.Require(expectedHashes[id] == (string)source["sourceHash"], "TRUST_SOURCE_CHANGED");
        known.TryGetValue(id, out var prior); config.TryGetValue(id, out var row);
        policy.TryGetValue(id, out var policyRow);
        var previousLibrary = prior == null ? row?.LibraryId ?? (string)policyRow?["libraryId"] ?? library : (string)prior["libraryId"];
        var previous = prior == null ? row?.RelativePath ?? (string)policyRow?["relativePath"] ?? path : (string)prior["relativePath"];
        ConfigurationScriptTrust.Require(row == null || row.LibraryId == previousLibrary && row.RelativePath == previous, "TRUST_IDENTITY_CHANGED");
        ConfigurationScriptTrust.Require(policyRow == null || (string)policyRow["libraryId"] == previousLibrary && (string)policyRow["relativePath"] == previous, "TRUST_IDENTITY_CHANGED");
        var sameBinding = previousLibrary == library && previous == path;
        // A whole-library deployment changes its physical root, not an observed script's logical identity or permissions.
        var deploymentRelocated = prior != null && sameBinding && sources.IsPreviousLocationScanned(source) &&
          !string.Equals((string)prior["canonicalRoot"], (string)source["canonicalRoot"], StringComparison.OrdinalIgnoreCase);
        // A library deployment and a cross-library move can happen together; the active old slot still needs absence proof.
        var previousLocation = prior;
        var previousLibraryDeployed = prior != null && !sameBinding && !sources.IsPreviousLocationScanned(prior) && sources.IsLibraryScanned(previousLibrary);
        if (previousLibraryDeployed) previousLocation = sources.PreviousLocation(previousLibrary, previous);
        var outsideActiveInventory = prior != null && !deploymentRelocated && !sources.IsPreviousLocationScanned(previousLocation);
        var useActiveProject = outsideActiveInventory && allowActiveProjectRebind && sources.TryUseActiveProjectLocation(prior, source);
        string pendingReason = null;
        if (prior == null && (row != null || policyRow != null)) {
          // Establish legacy evidence at the stored location before a later automatic move.
          if (previousLibrary != library || previous != path) pendingReason = "legacy-location-unobserved";
          var historicalRoot = ((JArray)trust["roots"]).OfType<JObject>().SingleOrDefault(item => (string)item["libraryId"] == previousLibrary);
          if (pendingReason == null && historicalRoot != null && !string.Equals((string)historicalRoot["canonicalPath"], (string)source["canonicalRoot"], StringComparison.OrdinalIgnoreCase)) pendingReason = "legacy-root-unobserved";
        } else if (outsideActiveInventory && !useActiveProject &&
          !(historicalReadAuthorized && (sources.TryProveHistoricalAbsence(prior) || sources.TryProveHistoricalDeployment(prior, source)))) pendingReason = "previous-root-unscanned";
        if (pendingReason != null) {
          // Keep unproven owners and their settings unchanged while independent identities reconcile.
          pending.Add(new JObject { ["id"] = id, ["libraryId"] = library, ["relativePath"] = path, ["reason"] = pendingReason });
          if (previousLibrary != library) pendingLibraryChanged++;
          if (previous != path) pendingPathChanged++;
          if (pendingReason == "previous-root-unscanned" && !sources.IsLibraryScanned(previousLibrary)) pendingPreviousLibraryUnscanned++;
          // Public factory identity matches are diagnostic counts, never source trust or an execution grant.
          if (library == "cc1aabf8-0941-4531-b56f-1f9e75a75573") {
            if (id == "2ba96b64-0bfc-4bd9-bd8a-e4a191355242" && path == "cmd/hello.js") pendingFactoryHello++;
            if (id == "7a6b9e3b-3b7b-483e-82a7-f29b982672da" && path == "cmd/demo.js") pendingFactoryDemo++;
          }
          continue;
        }
        if (!sameBinding || prior != null && !deploymentRelocated && !string.Equals((string)prior["canonicalRoot"], (string)source["canonicalRoot"], StringComparison.OrdinalIgnoreCase)) {
          if (!useActiveProject) {
            var locationProof = previousLocation ?? sources.PreviousLocation(previousLibrary, previous);
            sources.RequirePreviousOwnerAbsent(locationProof, source);
          }
          if (previousLibraryDeployed) previousLibraryDeploymentProofs++;
          moves.Add(new JObject { ["id"] = id, ["previousLibraryId"] = previousLibrary, ["libraryId"] = library, ["previousRelativePath"] = previous, ["relativePath"] = path, ["hasConfig"] = row != null });
          if (policyRow != null) { policyRow["libraryId"] = library; policyRow["relativePath"] = path; }
        }
        if (deploymentRelocated) deploymentReobserved++;
        known[id] = new JObject(Keys.Select(key => new JProperty(key, source[key].DeepClone())));
      }
      if (!JToken.DeepEquals(trust, before.ScriptTrust)) {
        ConfigurationScriptTrust.Require((long)trust["revision"] < ConfigurationScriptTrust.MaxInteger, "REVISION_LIMIT");
        trust["revision"] = (long)trust["revision"] + 1;
        // Location-only changes retain the approval clock, making an exact journal plan reproducible.
      }
      ConfigurationScriptTrust.Validate(trust);
      var observations = new JArray(known.Values.OrderBy(row => (string)row["id"], StringComparer.Ordinal));
      ConfigurationScriptTrust.Require(observations.Count <= ConfigurationScriptTrust.MaxRows, "TRUST_IDENTITY_INVALID");
      return new Plan { Observations = observations, Moves = moves, Trust = trust, Pending = pending, DeploymentReobserved = deploymentReobserved,
        PreviousLibraryDeploymentProofs = previousLibraryDeploymentProofs, PendingPreviousLibraryUnscanned = pendingPreviousLibraryUnscanned,
        PendingLibraryChanged = pendingLibraryChanged, PendingPathChanged = pendingPathChanged,
        PendingFactoryHello = pendingFactoryHello, PendingFactoryDemo = pendingFactoryDemo };
    }
  }

  internal static partial class ConfigurationRuntimeBridge {
    private const string IdentityHistoryAuthorityKey = "config:identity-history-authority:v1";
    private static readonly byte[] IdentityHistoryEntropy = Encoding.UTF8.GetBytes("FastGoTo.IdentityHistoryAuthority.v1");
    private static volatile Dictionary<string, JObject> PendingIdentityMoves = new Dictionary<string, JObject>(StringComparer.Ordinal);
    /// <summary>Binds recovery read authority to one previously native-verified journal preimage.</summary>
    private static byte[] IdentityHistoryAuthority(string id, string intent, string before, string after) {
      return Encoding.UTF8.GetBytes(string.Join("\n", new[] { "FastGoTo.IdentityHistoryAuthority.v1", id, intent, before, after }));
    }
    /// <summary>Authorizes historical metadata reads only; exact native commit and fresh path proofs remain required.</summary>
    private static bool HasIdentityHistoryAuthority(SQLiteConnection db, SQLiteTransaction tx, JObject journal, string beforeRoot) {
      if ((string)journal["beforeRoot"] != beforeRoot) return false;
      var cipher = LicenseRuntime.ReadExistingBlob(db, tx, IdentityHistoryAuthorityKey, 4096);
      if (cipher == null || cipher.Length > 4096) return false;
      byte[] plain = null;
      try {
        plain = ProtectedData.Unprotect(cipher, IdentityHistoryEntropy, DataProtectionScope.CurrentUser);
        return plain.SequenceEqual(IdentityHistoryAuthority((string)journal["id"], (string)journal["intent"], beforeRoot, (string)journal["afterRoot"]));
      } catch (CryptographicException) { return false; }
      finally { if (plain != null) Array.Clear(plain, 0, plain.Length); }
    }
    /// <summary>Seals the already verified preimage before its first native transition can be attempted.</summary>
    private static byte[] ProtectIdentityHistoryAuthority(ConfigurationScriptTrustTransactions.Review review) {
      var plain = IdentityHistoryAuthority(review.OperationId, review.IntentHash, review.BeforeRoot, review.AfterRoot);
      try { return ProtectedData.Protect(plain, IdentityHistoryEntropy, DataProtectionScope.CurrentUser); }
      finally { Array.Clear(plain, 0, plain.Length); }
    }
    /// <summary>Rejects access to an identity whose stored owner was not proven in this authenticated generation.</summary>
    private static void RequireResolvedIdentity(string id) {
      Require(!PendingIdentityMoves.ContainsKey(id), "IDENTITY_SCAN_INCOMPLETE");
    }
    /// <summary>Stops whole-store backup and retention effects while any identity remains unproven.</summary>
    private static void RequireNoPendingIdentity() {
      Require(PendingIdentityMoves.Count == 0, "IDENTITY_SCAN_INCOMPLETE");
    }
    /// <summary>Omits unproven owners from responses while the full store remains part of the protected CAS root.</summary>
    private static JArray ResolvedIdentityRows(JArray rows) {
      if (PendingIdentityMoves.Count == 0) return rows;
      return new JArray(rows.OfType<JObject>().Where(row => !PendingIdentityMoves.ContainsKey((string)row["id"])).Select(row => row.DeepClone()));
    }
    private static JObject ReconcileScriptIdentities(JObject body, Action assert) {
      var elapsed = Stopwatch.StartNew(); var phaseTime = Stopwatch.StartNew();
      var phase = "request"; var status = "failed";
      long scanMs = -1, readMs = -1, policyMs = -1, proofMs = -1, commitMs = -1;
      var targetCount = 0; var storedCount = 0; var observationCount = 0;
      var legacyLocationPending = 0; var legacyRootPending = 0; var previousRootPending = 0; var deploymentReobserved = 0;
      var previousLibraryDeploymentProofs = 0; var pendingPreviousLibraryUnscanned = 0;
      var pendingLibraryChanged = 0; var pendingPathChanged = 0; var pendingFactoryHello = 0; var pendingFactoryDemo = 0;
      ConfigurationScriptTrustSources sources = null;
      var historicalReadAuthorized = false;
      var nativeCommitConfirmed = false; var moveCount = 0;
      try {
      RequireNoPendingRestoreBarrier(null); assert();
      var targets = body["targets"] as JArray;
      Require(targets != null && targets.Count <= ConfigurationScriptTrust.MaxRows, "INVALID_TARGETS");
      targetCount = targets.Count;
      foreach (var value in targets) {
        var target = value as JObject; ConfigurationScriptTrust.Exact(target, "id", "libraryId", "relativePath", "sourceSha256");
        Require(ConfigurationScriptTrust.SourceHash(target["sourceSha256"]), "TRUST_SOURCE_CHANGED");
      }
      var identities = ConfigurationScriptTrustSources.ValidateTargets(new JArray(targets.OfType<JObject>().Select(target =>
        new JObject { ["id"] = target["id"].DeepClone(), ["libraryId"] = target["libraryId"].DeepClone(), ["relativePath"] = target["relativePath"].DeepClone() })));
      var authority = NewTrustAuthority(body, assert, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 120000);
      Require(body["sourceEntries"] == null || body["sourceEntries"] is JArray, "INVALID_TARGETS");
      phase = "source-scan"; phaseTime.Restart();
      sources = new ConfigurationScriptTrustSources(identities, null, true, true, body["sourceEntries"] as JArray);
      scanMs = phaseTime.ElapsedMilliseconds;
      using (sources)
      using (CredentialVault.AcquireExistingWriteLock()) {
        RetireUncommittedTrustJournal(assert);
        ConfigurationProtectedDigest.Snapshot before; ConfigurationScriptIdentity.Plan plan; ConfigurationProtectedDigest.Snapshot after;
        JObject journal;
        IdentityBackupBindings bindings = null;
        try {
        phase = "protected-read"; phaseTime.Restart();
        using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
          before = ConfigurationProtectedDigest.Read(db, tx); journal = ReadPendingIdentityJournal(db, tx);
          readMs = phaseTime.ElapsedMilliseconds;
          phase = "policy-verify"; phaseTime.Restart();
          if (journal == null) LicenseRuntime.VerifyScriptTrust(db, tx, before.TrustedSetHash);
          storedCount = before.Rows.Count; observationCount = before.IdentityObservations.Count;
          policyMs = phaseTime.ElapsedMilliseconds;
          phase = "identity-proof"; phaseTime.Restart();
          historicalReadAuthorized = journal == null || HasIdentityHistoryAuthority(db, tx, journal, before.TrustedSetHash);
          sources.DiagnoseHistoricalOccupants = journal == null && Environment.GetEnvironmentVariable("FAST_SEARCH_TIMING") == "1";
          plan = ConfigurationScriptIdentity.Reconcile(before, sources, targets, historicalReadAuthorized);
          after = ConfigurationProtectedDigest.PlanIdentityReconciliation(before, plan);
          if (journal != null && (string)journal["beforeRoot"] == before.TrustedSetHash && (string)journal["afterRoot"] != after.TrustedSetHash) {
            // A journal staged before active-project rebinding must still recover its exact original plan.
            plan = ConfigurationScriptIdentity.Reconcile(before, sources, targets, historicalReadAuthorized, allowActiveProjectRebind: false);
            after = ConfigurationProtectedDigest.PlanIdentityReconciliation(before, plan);
          }
          moveCount = plan.Moves.Count;
          legacyLocationPending = plan.Pending.OfType<JObject>().Count(item => (string)item["reason"] == "legacy-location-unobserved");
          legacyRootPending = plan.Pending.OfType<JObject>().Count(item => (string)item["reason"] == "legacy-root-unobserved");
          previousRootPending = plan.Pending.OfType<JObject>().Count(item => (string)item["reason"] == "previous-root-unscanned");
          deploymentReobserved = plan.DeploymentReobserved;
          previousLibraryDeploymentProofs = plan.PreviousLibraryDeploymentProofs; pendingPreviousLibraryUnscanned = plan.PendingPreviousLibraryUnscanned;
          pendingLibraryChanged = plan.PendingLibraryChanged; pendingPathChanged = plan.PendingPathChanged;
          pendingFactoryHello = plan.PendingFactoryHello; pendingFactoryDemo = plan.PendingFactoryDemo;
          if (journal != null) Require((string)journal["beforeRoot"] == before.TrustedSetHash && (string)journal["afterRoot"] == after.TrustedSetHash &&
            before.TrustedSetHash != after.TrustedSetHash, "TRUST_RECOVERY_REQUIRED");
          ValidateIdentityAuxiliaryMoves(db, tx, plan.Moves);
          if (plan.Moves.Count > 0) bindings = PrepareIdentityBackupBindings(db, tx, plan.Moves);
        }
        proofMs = phaseTime.ElapsedMilliseconds;
        phase = "protected-commit"; phaseTime.Restart();
        if (after.TrustedSetHash != before.TrustedSetHash) {
          var operation = (string)journal?["id"] ?? Guid.NewGuid().ToString("D"); var intent = (string)journal?["intent"] ?? ConfigurationScriptTrust.Digest(new[] {
            "fastgoto.script-identity.intent/v1", operation, before.TrustedSetHash, after.TrustedSetHash, authority.Session, authority.Generation, sources.InventoryDigest });
          using (var review = new ConfigurationScriptTrustTransactions.Review(operation, intent, before.ConfigurationRoot,
            before.TrustedSetHash, after.TrustedSetHash, before.ScriptTrust, after.ScriptTrust, sources, authority, authority.Deadline, false, after.ConfigurationRoot,
            journalExpiresAtMs: (long?)journal?["expiresAtMs"])) {
            try {
              var store = new TrustSqlStore(review, identityAfter: after, identityMoves: plan.Moves, identityBindings: bindings,
                identityHistoryAuthority: journal == null && (sources.HistoricalAbsent > 0 || sources.HistoricalReplaced > 0) ? ProtectIdentityHistoryAuthority(review) : null);
              review.Execute(store, new TrustCoreAdapter(store));
              nativeCommitConfirmed = true;
            } catch { if (journal == null && !review.StageAttempted && !review.CommitAttempted) ClearUnattemptedTrustJournal(review); throw; }
          }
          snapshots.Clear(); snapshotOrder.Clear();
        }
        commitMs = phaseTime.ElapsedMilliseconds;
        var pendingChanged = PendingIdentityMoves.Count != plan.Pending.Count || plan.Pending.OfType<JObject>().Any(pending =>
          !PendingIdentityMoves.TryGetValue((string)pending["id"], out var previous) || !JToken.DeepEquals(previous, pending));
        PendingIdentityMoves = plan.Pending.OfType<JObject>().ToDictionary(pending => (string)pending["id"], pending => (JObject)pending.DeepClone(), StringComparer.Ordinal);
        if (pendingChanged) { snapshots.Clear(); snapshotOrder.Clear(); }
        phase = "complete"; status = "ok";
        return new JObject { ["pending"] = plan.Pending.DeepClone(), ["reconciled"] = new JArray(plan.Moves.OfType<JObject>().Select(move => {
          var item = (JObject)move.DeepClone(); item.Remove("hasConfig"); return item;
        })), ["observed"] = targets.Count };
        } finally { bindings?.Dispose(); }
      }
      } catch (ConfigurationScriptTrust.TrustException error) { status = error.Code; throw; }
      finally {
        try {
          if (status != "ok" || AppUpdates.DiagnosticTimingEnabled) {
            Log.log.Info("CONFIG-IDENTITY phase=" + phase + ";status=" + status + ";totalMs=" + elapsed.ElapsedMilliseconds +
              ";phaseMs=" + phaseTime.ElapsedMilliseconds + ";scanMs=" + scanMs + ";readMs=" + readMs + ";policyMs=" + policyMs + ";proofMs=" + proofMs + ";commitMs=" + commitMs +
              ";targets=" + targetCount + ";stored=" + storedCount + ";observations=" + observationCount +
              ";pendingLegacyLocation=" + legacyLocationPending + ";pendingLegacyRoot=" + legacyRootPending + ";pendingPreviousRoot=" + previousRootPending + ";deploymentReobserved=" + deploymentReobserved +
              ";previousLibraryDeploymentProofs=" + previousLibraryDeploymentProofs + ";pendingPreviousLibraryUnscanned=" + pendingPreviousLibraryUnscanned +
              ";pendingLibraryChanged=" + pendingLibraryChanged + ";pendingPathChanged=" + pendingPathChanged +
              ";pendingFactoryHello=" + pendingFactoryHello + ";pendingFactoryDemo=" + pendingFactoryDemo +
              ";sourceValidationMs=" + (sources?.RevalidationMilliseconds ?? 0) + ";sourceValidations=" + (sources?.RevalidationCount ?? 0));
            Log.log.Info("CONFIG-IDENTITY-HISTORY readAuthorized=" + (historicalReadAuthorized ? 1 : 0) + ";absent=" + (sources?.HistoricalAbsent ?? 0) +
              ";occupied=" + (sources?.HistoricalOccupied ?? 0) + ";changed=" + (sources?.HistoricalChanged ?? 0) +
              ";unavailable=" + (sources?.HistoricalUnavailable ?? 0));
            Log.log.Info("CONFIG-IDENTITY-REPLACEMENT proven=" + (sources?.HistoricalReplaced ?? 0));
            Log.log.Info("CONFIG-IDENTITY-COMMIT status=" + (nativeCommitConfirmed ? "committed" : phase == "complete" ? "unchanged" : "unconfirmed") +
              ";moves=" + moveCount + ";historicalReplaced=" + (sources?.HistoricalReplaced ?? 0));
            if (sources != null) foreach (var diagnostic in sources.HistoricalDiagnostics) Log.log.Info(diagnostic);
            Log.log.Info("CONFIG-IDENTITY-PROOF-SUMMARY emitted=" + (sources?.HistoricalDiagnostics.Count() ?? 0) + ";omitted=" + (sources?.HistoricalDiagnosticsOmitted ?? 0));
          }
        } catch { /* Fixed diagnostic metadata cannot change reconciliation. */ }
      }
    }
    /// <summary>Abandons an uncommitted intent only when Core authenticates the unchanged preimage.</summary>
    private static void RetireUncommittedTrustJournal(Action assert) {
      using (var db = OpenExisting(false))
#pragma warning disable 618
      using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
        var journal = ReadPendingIdentityJournal(db, tx);
        if (journal == null) return;
        var before = ConfigurationProtectedDigest.Read(db, tx);
        if (before.CopyRepairBarrier != null || before.TrustedSetHash != (string)journal["beforeRoot"]) return;
        // A staged newer Core revision rejects this preimage; preserve its exact recovery path.
        try { LicenseRuntime.VerifyScriptTrust(db, tx, before.TrustedSetHash); }
        catch (ConfigurationProtectedDigest.InvalidProtectedConfigurationException) { return; }
        assert();
        using (var c = db.CreateCommand()) {
          c.Transaction = tx;
          c.CommandText = ConfigurationScriptTrustTransactions.DeleteJournalSql + " AND before_root=@before AND after_root=@after AND review_expires_ms=@expires";
          c.Parameters.AddWithValue("@id", (string)journal["id"]); c.Parameters.AddWithValue("@intent", (string)journal["intent"]);
          c.Parameters.AddWithValue("@before", (string)journal["beforeRoot"]); c.Parameters.AddWithValue("@after", (string)journal["afterRoot"]);
          c.Parameters.AddWithValue("@expires", (long)journal["expiresAtMs"]);
          Require(c.ExecuteNonQuery() == 1, "TRUST_RECOVERY_REQUIRED");
        }
        var readback = ConfigurationProtectedDigest.Read(db, tx);
        Require(!HasTrustJournal(db, tx) && readback.CopyRepairBarrier == null && readback.TrustedSetHash == before.TrustedSetHash, "TRUST_RECOVERY_REQUIRED");
        assert(); tx.Commit();
        Log.log.Info("CONFIG-IDENTITY-RECOVERY status=abandoned-uncommitted;preimage=authenticated");
      }
    }
    /// <summary>Reads only a bounded existing journal; native acceptance still proves any recovery transition.</summary>
    private static JObject ReadPendingIdentityJournal(SQLiteConnection db, SQLiteTransaction tx) {
      if (!HasTrustJournal(db, tx)) return null;
      Require(HasTable(db, tx, "config_script_trust_journal"), "TRUST_RECOVERY_REQUIRED");
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = ConfigurationScriptTrustTransactions.SelectJournalSql;
        using (var r = c.ExecuteReader()) {
          Require(r.Read() && r.GetString(5) == "text" && r.GetInt64(6) == 36 && r.GetString(7) == "text" && r.GetInt64(8) == 44 &&
            r.GetString(9) == "text" && r.GetInt64(10) == 44 && r.GetString(11) == "text" && r.GetInt64(12) == 44 && r.GetString(13) == "integer", "TRUST_RECOVERY_REQUIRED");
          var result = new JObject { ["id"] = r.GetString(0), ["intent"] = r.GetString(1), ["beforeRoot"] = r.GetString(2), ["afterRoot"] = r.GetString(3), ["expiresAtMs"] = r.GetInt64(4) };
          Require(Uuid((string)result["id"]) && (long)result["expiresAtMs"] >= 0 && (long)result["expiresAtMs"] <= ConfigurationScriptTrust.MaxInteger && !r.Read(), "TRUST_RECOVERY_REQUIRED");
          return result;
        }
      }
    }
    private static void ValidateIdentityAuxiliaryMoves(SQLiteConnection db, SQLiteTransaction tx, JArray moves) {
      // Reject known nonrecoverable revision limits BEFORE native staging, not after the path write.
      if (HasTable(db, tx, "config_web_revision")) foreach (JObject move in moves) {
        if (!(bool)move["hasConfig"]) continue;
        using (var c = db.CreateCommand()) {
          c.Transaction = tx; c.CommandText = "SELECT revision,typeof(revision) FROM config_web_revision WHERE id=@id LIMIT 2";
          c.Parameters.AddWithValue("@id", (string)move["id"]);
          using (var r = c.ExecuteReader()) if (r.Read()) Require(r.GetString(1) == "integer" && r.GetInt64(0) >= 0 && r.GetInt64(0) < ConfigurationScriptTrust.MaxInteger - 1 && !r.Read(), "REVISION_LIMIT");
        }
      }
      foreach (JObject move in moves) foreach (var table in new[] { "script_origin", "script_install_origin", "config_install_review" }) {
        if (!HasTable(db, tx, table)) continue;
        using (var c = db.CreateCommand()) {
          c.Transaction = tx;
          c.CommandText = "SELECT library_id,relative_path FROM " + table + " WHERE id=@id AND ((library_id=@previousLibrary AND relative_path=@previous) OR (library_id=@library AND relative_path=@next)) LIMIT 3";
          c.Parameters.AddWithValue("@id", (string)move["id"]); c.Parameters.AddWithValue("@library", (string)move["libraryId"]);
          c.Parameters.AddWithValue("@previousLibrary", (string)move["previousLibraryId"]);
          c.Parameters.AddWithValue("@previous", (string)move["previousRelativePath"]); c.Parameters.AddWithValue("@next", (string)move["relativePath"]);
          var previous = 0; var next = 0;
          using (var r = c.ExecuteReader()) while (r.Read()) { if (r.GetString(0) == (string)move["previousLibraryId"] && r.GetString(1) == (string)move["previousRelativePath"]) previous++; else next++; }
          // Discovery can record the destination independently of a protected move.
          Require(previous <= 1 && next <= 1 && (table == "script_origin" || previous == 0 || next == 0), "TRUST_IDENTITY_METADATA_CONFLICT");
        }
      }
    }
    private static void WriteReconciledIdentityPaths(SQLiteConnection db, SQLiteTransaction tx, JArray moves) {
      EnsureConfigurationTables(db, tx);
      foreach (JObject move in moves) {
        if ((bool)move["hasConfig"]) using (var c = db.CreateCommand()) {
          c.Transaction = tx; c.CommandText = ConfigurationScriptIdentity.MoveConfigSql;
          c.Parameters.AddWithValue("@id", (string)move["id"]); c.Parameters.AddWithValue("@library", (string)move["libraryId"]);
          c.Parameters.AddWithValue("@previousLibrary", (string)move["previousLibraryId"]);
          c.Parameters.AddWithValue("@previous", (string)move["previousRelativePath"]); c.Parameters.AddWithValue("@next", (string)move["relativePath"]);
          Require(c.ExecuteNonQuery() == 1, "TRUST_IDENTITY_CHANGED");
          c.Parameters.Clear(); c.Parameters.AddWithValue("@id", (string)move["id"]);
          c.CommandText = "INSERT INTO config_web_revision(id,revision) VALUES(@id,1) ON CONFLICT(id) DO UPDATE SET revision=config_web_revision.revision+1 WHERE typeof(config_web_revision.revision)='integer' AND config_web_revision.revision>=0 AND config_web_revision.revision<9007199254740991";
          Require(c.ExecuteNonQuery() == 1, "REVISION_LIMIT");
        }
        foreach (var table in new[] { "script_origin", "script_install_origin", "config_install_review" }) {
          if (!HasTable(db, tx, table)) continue;
          using (var c = db.CreateCommand()) {
            c.Transaction = tx; c.CommandText = "UPDATE " + table + " SET library_id=@library,relative_path=@next WHERE id=@id AND library_id=@previousLibrary AND relative_path=@previous";
            // Keep both locations' arrival history if the destination already has its own observation.
            if (table == "script_origin") c.CommandText += " AND NOT EXISTS (SELECT 1 FROM script_origin WHERE id=@id AND library_id=@library AND relative_path=@next)";
            c.Parameters.AddWithValue("@id", (string)move["id"]); c.Parameters.AddWithValue("@library", (string)move["libraryId"]);
            c.Parameters.AddWithValue("@previousLibrary", (string)move["previousLibraryId"]);
            c.Parameters.AddWithValue("@previous", (string)move["previousRelativePath"]); c.Parameters.AddWithValue("@next", (string)move["relativePath"]);
            Require(c.ExecuteNonQuery() <= 1, "TRUST_IDENTITY_CHANGED");
          }
        }
        // All payloads remain keyed by the unchanged ID. Never rewrite aliases/YAML/secret data.
      }
    }
  }
}
