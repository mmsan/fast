using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using Grpc.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class ConfigurationRuntimeBridge {
    private static readonly byte[] BackupMagic = Encoding.ASCII.GetBytes("FGCFGBK2");
    private static readonly Dictionary<string, BackupRestorePlan> BackupPreviews = new Dictionary<string, BackupRestorePlan>(StringComparer.Ordinal);
    private static string NativeRecoveryBackupPath;
    private static string NativeRecoveryBackupIdentity;

    /// <summary>Finds a matching backup for an empty configuration without decrypting or changing stored data.</summary>
    internal static bool DiscoverNativeRecoveryBackup(bool recovering = false) {
      lock (Gate) {
        NativeRecoveryBackupPath = NativeRecoveryBackupIdentity = null;
        try {
          using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
            if (!recovering && HasTable(db, tx, "config")) using (var command = db.CreateCommand()) {
              command.Transaction = tx; command.CommandText = "SELECT EXISTS(SELECT 1 FROM config)";
              if (Convert.ToInt64(command.ExecuteScalar()) != 0) return false;
            }
            var configured = ReadBackupDirectory(db, tx);
            if (configured.Path == null) return false;
            using (var directory = new ConfigurationBackupFiles.DirectoryLease(configured.Path, configured.Identity)) {
              var prefix = "fastgoto-config-v2-" + configured.Owner + "-";
              var names = Directory.EnumerateFiles(directory.Path, prefix + "*.fgbackup").Take(1001).ToArray();
              if (names.Length > 1000) return false;
              foreach (var path in names.OrderByDescending(File.GetLastWriteTimeUtc)) {
                var name = Path.GetFileName(path);
                var id = name.Substring(prefix.Length, name.Length - prefix.Length - ".fgbackup".Length);
                if (!Uuid(id)) continue;
                using (var file = new ConfigurationBackupFiles.FileLease(directory, name, false)) {
                  file.Revalidate();
                  NativeRecoveryBackupPath = path; NativeRecoveryBackupIdentity = directory.Identity;
                  return true;
                }
              }
            }
          }
        } catch { /* Discovery is optional; the normal native picker remains available. */ }
        return false;
      }
    }
    private sealed class BackupRestorePlan : IDisposable {
      internal string UnifiedId, UnifiedHash;
      /// <summary>Revalidates either the pinned source file or the exact locally sealed recovery continuation.</summary>
      internal void Revalidate() {
        if (UnifiedId != null) VerifyPendingUnifiedRecovery(UnifiedId, UnifiedHash);
        else File.Revalidate();
      }
      internal string Id, Generation, ExpectedSnapshot, Intent, StageRequestJson;
      internal bool StageAttempted, StageEverAttempted, RollbackConfirmed, CommitStarted, OutcomeUnknown;
      internal long Expires;
      internal ConfigurationBackupFiles.FileLease File;
      internal JObject Document, ApiDevices;
      internal JArray Presence, SelectedIdentities = new JArray();
      internal readonly List<CredentialVault.PreparedWrite> Selected = new List<CredentialVault.PreparedWrite>();
      internal readonly Dictionary<string, CredentialVault.PreparedWrite> Candidates = new Dictionary<string, CredentialVault.PreparedWrite>(StringComparer.Ordinal);
      internal readonly List<CredentialVault.BackupRetainedSecret> Retained = new List<CredentialVault.BackupRetainedSecret>();
      internal void ValidateRetained(SQLiteConnection db, SQLiteTransaction tx) => CredentialVault.ValidatePrepared(db, tx, Retained.Select(item => item.Cipher));
      internal void WriteRetained(SQLiteConnection db, SQLiteTransaction tx) {
        foreach (var value in Retained) CredentialVault.WriteBackupRetainedSecret(db, tx, value);
        foreach (JObject selected in SelectedIdentities) foreach (var field in (JArray)selected["fields"])
          CredentialVault.RemoveBackupRetainedSecret(db, tx, (string)selected["id"], (string)selected["libraryId"], (string)selected["relativePath"], (string)field);
      }
      public void Dispose() {
        File?.Dispose(); File = null; foreach (var item in Candidates.Values) item.Clear(); Candidates.Clear();
        foreach (var item in Retained) item.Clear(); Retained.Clear(); Selected.Clear(); Document = null; ApiDevices = null; Presence = null;
      }
    }
    // A browser supplies only an opaque draft ID. Paths originate exclusively in the native picker.
    private sealed class BackupDirectoryDraft {
      internal string Session, Generation, Path, Identity;
      internal long Expires;
    }
    private static readonly Dictionary<string, BackupDirectoryDraft> BackupDirectoryDrafts = new Dictionary<string, BackupDirectoryDraft>(StringComparer.Ordinal);
    private static JObject StageBackupDirectory(string path, JObject body) {
      var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
      foreach (var id in BackupDirectoryDrafts.Where(pair => pair.Value.Expires <= now || pair.Value.Generation != generation || pair.Value.Session != activeSession).Select(pair => pair.Key).ToArray()) BackupDirectoryDrafts.Remove(id);
      Require(BackupDirectoryDrafts.Count < 4, "BACKUP_DIRECTORY_DRAFT_LIMIT");
      using (var directory = new ConfigurationBackupFiles.DirectoryLease(path)) {
        var id = Guid.NewGuid().ToString("D");
        BackupDirectoryDrafts.Add(id, new BackupDirectoryDraft { Session = (string)body["session"], Generation = generation,
          Path = directory.Path, Identity = directory.Identity, Expires = Math.Min((long)body["authorizationExpiresAt"], now + 10 * 60 * 1000) });
        return new JObject { ["cancelled"] = false, ["directoryDraftId"] = id, ["directoryPath"] = directory.Path };
      }
    }
    private static JObject SaveBackupDirectory(JObject body, Action assert) {
      assert(); RequireNoPendingRestore(null);
      var id = Text(body, "directoryDraftId", 36); Require(Uuid(id), "INVALID_FIELD");
      BackupDirectoryDraft draft;
      Require(BackupDirectoryDrafts.TryGetValue(id, out draft) && draft.Session == (string)body["session"] && draft.Session == activeSession &&
        draft.Generation == generation && draft.Expires > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "BACKUP_DIRECTORY_DRAFT_EXPIRED");
      using (var directory = new ConfigurationBackupFiles.DirectoryLease(draft.Path, draft.Identity)) using (var db = OpenExisting(false))
#pragma warning disable 618
      using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
        Require(!HasTable(db, tx, "config_backup_publication") || !HasPendingPublication(db, tx), "BACKUP_PUBLICATION_PENDING");
        using (var c = db.CreateCommand()) {
          c.Transaction = tx; c.CommandText = BackupStateSchema; c.ExecuteNonQuery();
          // Directory preferences alone never enqueue backup work. Existing immutable files remain untouched.
          c.CommandText = "INSERT INTO config_backup_state(singleton,directory,directory_identity,owner_id,pending_snapshot) VALUES(1,@directory,@identity,@owner,'selected') ON CONFLICT(singleton) DO UPDATE SET directory=excluded.directory,directory_identity=excluded.directory_identity,owner_id=CASE WHEN directory=excluded.directory AND directory_identity=excluded.directory_identity THEN owner_id ELSE excluded.owner_id END,pending_snapshot=COALESCE(pending_snapshot,'selected'),last_snapshot=CASE WHEN directory=excluded.directory AND directory_identity=excluded.directory_identity THEN last_snapshot ELSE NULL END";
          c.Parameters.AddWithValue("@directory", directory.Path); c.Parameters.AddWithValue("@identity", directory.Identity); c.Parameters.AddWithValue("@owner", Guid.NewGuid().ToString("D")); c.ExecuteNonQuery();
        }
        assert(); tx.Commit(); ScheduleUnifiedBackup(); BackupDirectoryDrafts.Remove(id);
        return new JObject { ["saved"] = true };
      }
    }
    private sealed class BackupDirectory {
      internal string Path, Identity, Owner, Pending, Last;
    }
    private static string BackupIdentity(JObject value) => new JArray(value["id"].DeepClone(), value["libraryId"].DeepClone(), value["relativePath"].DeepClone()).ToString(Formatting.None);
    private static string BackupSecretIdentity(JObject value, string field) => new JArray(value["id"].DeepClone(), value["libraryId"].DeepClone(), value["relativePath"].DeepClone(), field).ToString(Formatting.None);
    private static BackupDirectory ReadBackupDirectory(SQLiteConnection db, SQLiteTransaction tx) {
      if (!HasTable(db, tx, "config_backup_state")) return new BackupDirectory();
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = "SELECT directory,directory_identity,owner_id,pending_snapshot,last_snapshot FROM config_backup_state WHERE singleton=1";
        using (var r = c.ExecuteReader()) {
          if (!r.Read()) return new BackupDirectory();
          var value = new BackupDirectory { Path = r.IsDBNull(0) ? null : r.GetString(0), Identity = r.IsDBNull(1) ? null : r.GetString(1), Owner = r.IsDBNull(2) ? null : r.GetString(2), Pending = r.IsDBNull(3) ? null : r.GetString(3), Last = r.IsDBNull(4) ? null : r.GetString(4) };
          Require(value.Path == null || value.Path.Length <= 32767 && value.Identity != null && value.Identity.Length <= 100 && Uuid(value.Owner), "BACKUP_STORAGE_INVALID");
          Require(value.Pending == null || value.Pending == "selected" || IsHash(value.Pending), "BACKUP_STORAGE_INVALID");
          return value;
        }
      }
    }
    private static JObject BackupStatus() {
      var timing = System.Diagnostics.Stopwatch.StartNew();
      TraceBackupStatus("start", timing.ElapsedMilliseconds);
      try {
        ExpireBackupPreviews();
        TraceBackupStatus("custody-start", timing.ElapsedMilliseconds);
        var state = CredentialVault.InspectConfigurationBackupCustody();
        TraceBackupStatus("custody-end", timing.ElapsedMilliseconds);
        var masterPasswordConfigured = CredentialVault.InspectRecoveryPasswordConfigured();
        TraceBackupStatus("password-metadata-end", timing.ElapsedMilliseconds);
        using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
          TraceBackupStatus("database-open", timing.ElapsedMilliseconds);
          var directory = ReadBackupDirectory(db, tx);
          var restoreBlocked = false;
          if (HasTable(db, tx, "config_backup_restore_barrier")) using (var c = db.CreateCommand()) {
            c.Transaction = tx; c.CommandText = "SELECT COUNT(*) FROM config_backup_restore_barrier WHERE singleton=1";
            restoreBlocked = Convert.ToInt64(c.ExecuteScalar()) != 0;
          }
          // DirectoryLease already normalized this display-only path when the user selected it.
          if (directory.Path != null) Require(directory.Path.Length > 0 && directory.Path.Length <= 32000 && !directory.Path.Any(char.IsControl), "BACKUP_STORAGE_INVALID");
          var status = new JObject { ["format"] = 1, ["state"] = state, ["masterPasswordConfigured"] = masterPasswordConfigured.HasValue ? new JValue(masterPasswordConfigured.Value) : JValue.CreateNull(), ["directorySelected"] = directory.Path != null,
            ["pending"] = directory.Pending != null || ApiDeviceBackupPending, ["pendingSnapshot"] = directory.Pending == "selected" ? JValue.CreateNull() : (JToken)directory.Pending,
            ["defaultRetention"] = 10, ["lastError"] = restoreBlocked ? (JToken)"BACKUP_RESTORE_RECOVERY_REQUIRED" : (JToken)UnifiedBackupFailure ?? JValue.CreateNull() };
          if (directory.Path != null) status["directoryPath"] = directory.Path;
          TraceBackupStatus("complete", timing.ElapsedMilliseconds,
            restoreBlocked ? "BACKUP_RESTORE_RECOVERY_REQUIRED" : UnifiedBackupFailure ?? "OK");
          return status;
        }
      } catch (Exception error) {
        var code = error is BridgeException bridge &&
          System.Text.RegularExpressions.Regex.IsMatch(bridge.Code ?? "", "^[A-Z][A-Z0-9_]{0,63}$")
          ? bridge.Code : "STATUS_EXCEPTION";
        TraceBackupStatus("failed", timing.ElapsedMilliseconds, code);
        throw;
      }
    }

    /// <summary>Records opt-in fixed status phases without paths, configuration, credentials or exception text.</summary>
    private static void TraceBackupStatus(string phase, long elapsedMilliseconds, string code = "OK") {
      if (Environment.GetEnvironmentVariable("FAST_CONFIG_BACKUP_DIAGNOSTICS") != "1") return;
      try {
        if (!System.Text.RegularExpressions.Regex.IsMatch(code ?? "", "^[A-Z][A-Z0-9_]{0,63}$")) code = "UNKNOWN";
        Log.ErrorOnlyLog("CONFIG-BACKUP-STATUS phase=" + phase + ";elapsedMs=" +
          elapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + ";code=" + code);
      } catch { /* Diagnostics must not alter backup admission or its result. */ }
    }
    private static void WithBackupAuthority(JObject body, ServerCallContext context, Action action) {
      using (NodeServiceSession.AcquireConfigurationSession(context, (string)body["session"])) lock (Gate) {
        context.CancellationToken.ThrowIfCancellationRequested(); Require(generation == (string)body["generation"], "GENERATION_CHANGED");
        RequireEffectDeadline(body); RequireNoPendingIdentity(); action();
      }
    }
    private static JObject BackupNativeEffect(string operation, JObject body, ServerCallContext context) {
      Action assert = () => { RevalidateDeferredEffect(body, context); RequireNoPendingIdentity(); };
      assert(); var result = new JObject { ["cancelled"] = true };
      if (operation == "stageBackupDirectory") {
        RequireNoPendingRestore(null);
        string path = null;
        F.RunUI(() => { assert(); path = fast.controls.NativePathPicker.PickFolder(null, "选择本地配置备份目录"); });
        assert(); if (path == null) return result;
        WithBackupAuthority(body, context, () => { RequireNoPendingRestore(null); try { result = StageBackupDirectory(path, body); } catch (IOException) { throw new BridgeException("BACKUP_DIRECTORY_INVALID"); } catch (UnauthorizedAccessException) { throw new BridgeException("BACKUP_DIRECTORY_INVALID"); } });
        return result;
      }
      if (operation == "chooseBackupDirectory") {
        RequireNoPendingRestore(null);
        string path = null;
        F.RunUI(() => { assert(); path = fast.controls.NativePathPicker.PickFolder(null, "选择本地配置备份目录"); });
        assert(); if (path == null) return result;
        WithBackupAuthority(body, context, () => {
          RequireNoPendingRestore(null);
          using (var directory = new ConfigurationBackupFiles.DirectoryLease(path)) using (var db = OpenExisting(false))
#pragma warning disable 618
          using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
            using (var c = db.CreateCommand()) {
              c.Transaction = tx;
              Require(!HasTable(db, tx, "config_backup_publication") || !HasPendingPublication(db, tx), "BACKUP_PUBLICATION_PENDING");
              c.CommandText = BackupStateSchema; c.ExecuteNonQuery();
              c.CommandText = "INSERT INTO config_backup_state(singleton,directory,directory_identity,owner_id,pending_snapshot) VALUES(1,@directory,@identity,@owner,'selected') ON CONFLICT(singleton) DO UPDATE SET directory=excluded.directory,directory_identity=excluded.directory_identity,owner_id=excluded.owner_id,pending_snapshot='selected',last_snapshot=NULL";
              c.Parameters.AddWithValue("@directory", directory.Path); c.Parameters.AddWithValue("@identity", directory.Identity); c.Parameters.AddWithValue("@owner", Guid.NewGuid().ToString("D")); c.ExecuteNonQuery();
            }
            assert(); tx.Commit(); ScheduleUnifiedBackup(); result = new JObject { ["cancelled"] = false, ["directorySelected"] = true };
          }
        }); return result;
      }
            if (operation == "manageRecoveryPassword") {
                RequireNoPendingRestore(null);
                var configured = CredentialVault.InspectRecoveryPasswordConfigured();
                Require(configured.HasValue, "BACKUP_UNAVAILABLE");
                var accepted = false;
                F.RunUI(() => {
                    assert();
                    accepted = fast.tools.RecoveryPasswordDialog.ShowBackupPasswordManagement(null, configured.Value, (current, next) =>
                        WithBackupAuthority(body, context, () => {
                            RequireNoPendingRestore(null);
                            Require(CredentialVault.InspectRecoveryPasswordConfigured() == configured, "BACKUP_CONFIGURATION_CHANGED");
                            CredentialVault.Instance.SetRecoveryPassword(next, assertAuthorized: assert);
                        }), context.CancellationToken);
                });
                assert(); return new JObject { ["cancelled"] = !accepted, ["state"] = CredentialVault.InspectConfigurationBackupCustody() };
            }
            if (operation == "openRecoverySetup") {
                RequireNoPendingRestore(null);
                if (SettingsService.RecoveryRequired || ConfigurationRuntimeBridge.HasPendingUnifiedRecovery()) {
                    var resume = UnifiedConfigurationRecovery.Prepare(null, assert, context.CancellationToken,
                      authorizeWrite: action => WithBackupAuthority(body, context, () => WithUnifiedRecoveryWrite(action)));
                    if (resume) System.Threading.Tasks.Task.Run(() => ConfigurationRuntimeEffects.Open());
                    return new JObject { ["cancelled"] = !resume, ["state"] = CredentialVault.InspectConfigurationBackupCustody() };
                }
                var state = CredentialVault.InspectConfigurationBackupCustody(); var accepted = false;
                Require(state != "setup-required", "BACKUP_SETUP_REQUIRED");
                Require(state != "unavailable", "BACKUP_UNAVAILABLE");
                F.RunUI(() => {
                    assert();
                    if (state == "recovery-required") accepted = fast.tools.RecoveryPasswordDialog.ShowBackupRecovery(null, password =>
                        WithBackupAuthority(body, context, () => {
                            RequireNoPendingRestore(null);
                            CredentialVault.Instance.Recover(password, assert);
                            CredentialVault.UnlockConfigurationBackup(password, assert);
                        }), context.CancellationToken);
                    else accepted = fast.tools.RecoveryPasswordDialog.ShowBackupMasterPassword(null, false, password =>
                        WithBackupAuthority(body, context, () => { RequireNoPendingRestore(null); CredentialVault.UnlockConfigurationBackup(password, assert); }), context.CancellationToken);
                });
                assert(); return new JObject { ["cancelled"] = !accepted, ["state"] = CredentialVault.InspectConfigurationBackupCustody() };
            }
      if (operation == "openBackupPreview") {
        if (!UnifiedConfigurationRecovery.Prepare(null, assert, context.CancellationToken, () => result["mainSettingsRestored"] = true,
          action => WithBackupAuthority(body, context, () => WithUnifiedRecoveryWrite(action)))) return result;
        if (HasPendingUnifiedRecovery()) {
          BackupRestorePlan pending = null;
          try {
            WithBackupAuthority(body, context, () => {
              var stage = ReadPendingUnifiedRecovery();
              Require(stage != null, "BACKUP_PREVIEW_EXPIRED");
              pending = PrepareBackupPreview(null, null, body, assert, stage);
              ExpireBackupPreviews(); RequireNoPendingRestore(null); Require(BackupPreviews.Count < 4, "BACKUP_PREVIEW_LIMIT");
              result = new JObject { ["cancelled"] = false, ["previewId"] = pending.Id, ["expectedSnapshot"] = pending.ExpectedSnapshot,
                ["format"] = 1, ["document"] = pending.Document.DeepClone(), ["secretPresence"] = pending.Presence.DeepClone(), ["nativeConfirmed"] = true };
              assert(); pending.Revalidate();
              BackupPreviews.Add(pending.Id, pending); pending = null;
            });
            return result;
          } finally { pending?.Dispose(); }
        }
        return result;
      }
      throw new BridgeException("OPERATION_NOT_SUPPORTED");
    }
    private static void ExpireBackupPreviews() {
      var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
      foreach (var id in BackupPreviews.Where(pair => pair.Value.Generation != generation || pair.Value.Expires <= now).Select(pair => pair.Key).ToArray()) CloseBackupPreview(id);
    }
    private static void CloseBackupPreview(string id) { if (BackupPreviews.TryGetValue(id, out var plan)) { BackupPreviews.Remove(id); plan.Dispose(); } }
    private static void CloseBackupPreviews() { foreach (var value in BackupPreviews.Values) value.Dispose(); BackupPreviews.Clear(); }

    private static void RequireCurrentBackupSnapshot(SQLiteConnection db, SQLiteTransaction tx, string expected, JArray targets, out JArray rows, out JArray yaml) {
      var protection = ConfigurationProtectedDigest.Read(db, tx); LicenseRuntime.VerifyScriptTrust(db, tx, protection.TrustedSetHash);
      rows = ReadRows(db, tx); yaml = ReadYaml(db, tx); ValidateTargetBindings(rows, targets, false);
      var stamp = CredentialStamp(db, tx, targets, new JArray());
      try { Require(SnapshotHash(rows, yaml, targets, stamp, protection.TrustedSetHash, ReadBackupRetained(db, tx)) == expected, "REVISION_CONFLICT"); }
      finally { HostDataProtection.Clear(stamp); }
    }
    private static JObject SealBackupSnapshot(JObject body, Action assert, JObject apiDevices) {
      if (HasPendingUnifiedRecovery()) throw new BridgeException("BACKUP_RESTORE_PENDING");
      var expected = Text(body, "expectedSnapshot", 64); Require(snapshots.TryGetValue(expected, out var targets), "SNAPSHOT_EXPIRED");
      Require(body["keepCount"]?.Type == JTokenType.Integer && (int)body["keepCount"] >= 1 && (int)body["keepCount"] <= 100, "BACKUP_RETENTION_INVALID");
      var document = ValidateBackupDocument(body["document"]); byte[] fileBytes = null; BackupDirectory destination = null;
      var backupId = Guid.NewGuid().ToString("D");
      using (CredentialVault.AcquireExistingWriteLock()) {
        try {
          ReconcileBackupPublication(assert);
          if ((bool?)body["force"] == true) using (var db = OpenExisting(false))
#pragma warning disable 618
          using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
            assert(); RequireNoPendingRestore(null);
            RequireCurrentBackupSnapshot(db, tx, expected, targets, out var currentRows, out var currentYaml);
            ValidateBackupDocumentAgainstRows(document, currentRows, currentYaml, targets);
            Require(ReadBackupDirectory(db, tx).Path != null, "BACKUP_DIRECTORY_REQUIRED");
            MarkBackupPending(db, tx, expected); assert(); tx.Commit();
          }
          using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
            var capturedDevices = ApiDeviceGrantLedger.Shared.CaptureBackup(db, tx);
            Require(JToken.DeepEquals(capturedDevices, apiDevices), "BACKUP_STATE_CHANGED");
            apiDevices = capturedDevices;
            assert(); RequireCurrentBackupSnapshot(db, tx, expected, targets, out var rows, out var yaml);
            destination = ReadBackupDirectory(db, tx); Require(destination.Path != null, "BACKUP_DIRECTORY_REQUIRED");
            if (destination.Pending == null) return new JObject { ["saved"] = false, ["snapshot"] = expected };
            ValidateBackupDocumentAgainstRows(document, rows, yaml, targets);
            var secrets = ReadBackupSecrets(db, tx, AugmentBackupTargets(db, tx, targets), document);
            try {
              byte[] bytes = null;
              JObject apiIdentity = null;
              try {
                bytes = ProtectedSettingsStore.ReadTransaction(db, tx);
                var settings = bytes == null ? SettingsService.UnpersistedBackupSettings() :
                  SettingsService.ToBackupSettings(SettingsService.ValidateBackupSettings(JObject.Parse(new UTF8Encoding(false, true).GetString(bytes))));
                apiIdentity = ReadApiIdentity(db, tx);
                var apiTlsState = ReadApiTlsTrust(db, tx);
                using (var key = CredentialVault.ReadConfigurationBackupKey(db, tx))
                  fileBytes = SealBackupFile(key, destination.Owner, backupId, document, secrets, settings, apiIdentity, apiTlsState, apiDevices);
              } finally { HostDataProtection.Clear(bytes); apiIdentity?.Remove("pfx"); }
            }
            finally { foreach (JObject secret in secrets) secret.Remove("value"); secrets.Clear(); }
          }
          // Journal ciphertext and its exact publication identity before touching the directory.
          // A crash after rename can therefore only resume this same immutable file.
          JournalBackupPublication(destination, backupId, expected, fileBytes, apiDevices);
          ReconcileBackupPublication(assert);
          var rotationWarning = false;
          try { using (var directory = new ConfigurationBackupFiles.DirectoryLease(destination.Path, destination.Identity))
            RotateOwnBackups(directory, destination.Owner, (int)body["keepCount"]); } catch { rotationWarning = true; }
          return new JObject { ["saved"] = true, ["snapshot"] = expected, ["backupId"] = backupId, ["rotationWarning"] = rotationWarning };
        } finally { HostDataProtection.Clear(fileBytes); }
      }
    }
    private static bool HasPendingPublication(SQLiteConnection db, SQLiteTransaction tx) {
      using (var c = db.CreateCommand()) { c.Transaction = tx; c.CommandText = "SELECT COUNT(*) FROM config_backup_publication"; return Convert.ToInt64(c.ExecuteScalar()) != 0; }
    }
    private static void JournalBackupPublication(BackupDirectory destination, string id, string snapshot, byte[] bytes, JObject apiDevices = null) {
      using (var db = OpenExisting(false))
#pragma warning disable 618
      using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
        var current = ReadBackupDirectory(db, tx);
        Require(current.Owner == destination.Owner && current.Pending == destination.Pending && current.Path == destination.Path && current.Identity == destination.Identity, "BACKUP_STATE_CHANGED");
        using (var c = db.CreateCommand()) {
          c.Transaction = tx; c.CommandText = "CREATE TABLE IF NOT EXISTS config_backup_publication(singleton INTEGER PRIMARY KEY CHECK(singleton=1),owner_id TEXT NOT NULL,backup_id TEXT NOT NULL,snapshot TEXT NOT NULL,pending TEXT NOT NULL,sha256 TEXT NOT NULL,cipher BLOB NOT NULL);"; c.ExecuteNonQuery();
          c.CommandText = "INSERT INTO config_backup_publication(singleton,owner_id,backup_id,snapshot,pending,sha256,cipher) VALUES(1,@owner,@id,@snapshot,@pending,@hash,@cipher)";
          c.Parameters.AddWithValue("@owner", destination.Owner); c.Parameters.AddWithValue("@id", id); c.Parameters.AddWithValue("@snapshot", snapshot);
          c.Parameters.AddWithValue("@pending", destination.Pending); c.Parameters.AddWithValue("@hash", ConfigurationBackupFiles.Digest(bytes)); c.Parameters.Add("@cipher", System.Data.DbType.Binary).Value = bytes; c.ExecuteNonQuery();
        }
        StoreApiDevicesBackupPublication(db, tx, id, apiDevices);
        tx.Commit();
      }
    }
    private static void ReconcileBackupPublication(Action assert) {
      byte[] bytes = null; string owner = null, id = null, snapshot = null, pending = null, hash = null; BackupDirectory destination;
      try {
        using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
          if (!HasTable(db, tx, "config_backup_publication")) return;
          destination = ReadBackupDirectory(db, tx);
          using (var c = db.CreateCommand()) {
            c.Transaction = tx; c.CommandText = "SELECT owner_id,backup_id,snapshot,pending,sha256,length(cipher),cipher FROM config_backup_publication WHERE singleton=1";
            using (var r = c.ExecuteReader()) {
              if (!r.Read()) return;
              owner = r.GetString(0); id = r.GetString(1); snapshot = r.GetString(2); pending = r.GetString(3); hash = r.GetString(4);
              Require(Uuid(owner) && Uuid(id) && IsHash(snapshot) && IsHash(hash) && r.GetInt64(5) >= 64 && r.GetInt64(5) <= ConfigurationBackupFiles.MaxBytes, "BACKUP_STORAGE_INVALID");
              bytes = (byte[])r[6];
            }
          }
        }
        Require(destination.Owner == owner && destination.Path != null && ConfigurationBackupFiles.Digest(bytes) == hash, "BACKUP_PUBLICATION_CHANGED");
        VerifyOwnedBackup(bytes, owner, id); // Authenticate journal before filesystem publication.
        using (var directory = new ConfigurationBackupFiles.DirectoryLease(destination.Path, destination.Identity)) {
          assert(); var name = "fastgoto-config-v2-" + owner + "-" + id + ".fgbackup";
          if (!File.Exists(directory.Child(name))) ConfigurationBackupFiles.Publish(directory, owner, id, bytes);
          using (var file = new ConfigurationBackupFiles.FileLease(directory, name, false)) Require(file.Hash == hash, "BACKUP_PUBLICATION_CHANGED");
          using (var db = OpenExisting(false))
#pragma warning disable 618
          using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
            assert(); var current = ReadBackupDirectory(db, tx); Require(current.Owner == owner, "BACKUP_STATE_CHANGED");
            using (var c = db.CreateCommand()) {
              c.Transaction = tx; c.CommandText = "INSERT INTO config_backup_files(owner_id,backup_id,name,sha256,created_at) VALUES(@owner,@id,@name,@hash,@now)";
              c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@id", id); c.Parameters.AddWithValue("@name", name); c.Parameters.AddWithValue("@hash", hash);
              c.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); c.ExecuteNonQuery();
              c.Parameters.Clear(); c.CommandText = "UPDATE config_backup_state SET pending_snapshot=NULL,last_snapshot=@snapshot WHERE singleton=1 AND owner_id=@owner AND pending_snapshot=@pending";
              c.Parameters.AddWithValue("@snapshot", snapshot); c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@pending", pending); c.ExecuteNonQuery();
              CompleteApiDevicesBackupPublication(db, tx, id);
              c.Parameters.Clear(); c.CommandText = "DELETE FROM config_backup_publication WHERE singleton=1 AND owner_id=@owner AND backup_id=@id";
              c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@id", id); Require(c.ExecuteNonQuery() == 1, "BACKUP_PUBLICATION_CHANGED");
            }
            assert(); tx.Commit();
          }
        }
      } finally { HostDataProtection.Clear(bytes); }
    }
    private static void ValidateBackupDocumentAgainstRows(JObject document, JArray rows, JArray yaml, JArray targets) {
      var records = ((JArray)document["records"]).OfType<JObject>().ToDictionary(BackupIdentity, StringComparer.Ordinal);
      foreach (JObject row in rows) {
        Require(records.TryGetValue(BackupIdentity(row), out var record), "BACKUP_SCOPE_MISMATCH");
        Require(JToken.DeepEquals(record["configuration"]["values"], row["values"]) && JToken.DeepEquals(record["configuration"]["aliases"], row["aliases"]), "BACKUP_SCOPE_MISMATCH");
        var expectedYaml = new JObject(); foreach (JObject item in yaml.Where(item => (string)item["id"] == (string)row["id"])) expectedYaml[(string)item["field"]] = item["text"].DeepClone();
        Require(JToken.DeepEquals(record["configuration"]["yaml"], expectedYaml), "BACKUP_SCOPE_MISMATCH");
      }
      foreach (JObject target in targets) if (records.TryGetValue(BackupIdentity(target), out var record)) foreach (var field in (JArray)target["fields"])
        Require(!IsBackupSecretType(record["configuration"]["types"][(string)field]) || record["configuration"]["values"][(string)field] == null && record["configuration"]["yaml"][(string)field] == null, "SECRET_IN_ORDINARY_VALUES");
    }
    private static JArray ReadBackupSecrets(SQLiteConnection db, SQLiteTransaction tx, JArray targets, JObject document) {
      var records = ((JArray)document["records"]).OfType<JObject>().ToDictionary(BackupIdentity, StringComparer.Ordinal);
      var byKey = new Dictionary<string, JObject>(StringComparer.Ordinal);
      foreach (JObject secret in CredentialVault.ReadBackupRetainedSecrets(db, tx)) {
        Require(records.ContainsKey(BackupIdentity(secret)), "BACKUP_RETAINED_SCOPE_MISSING"); byKey.Add(BackupSecretIdentity(secret, (string)secret["field"]), secret);
      }
      long bytes = 0;
      foreach (JObject target in targets) {
        if (!records.ContainsKey(BackupIdentity(target))) continue;
        foreach (var field in (JArray)target["fields"]) if (IsBackupSecretType(records[BackupIdentity(target)]["configuration"]["types"][(string)field]) && CredentialVault.TryReadExistingInTransaction(db, tx, (string)target["id"], (string)field, out var secret)) {
          bytes += Encoding.UTF8.GetByteCount(secret); Require(bytes <= 6 * 1024 * 1024, "BACKUP_LIMIT");
          var value = new JObject { ["id"] = target["id"].DeepClone(), ["libraryId"] = target["libraryId"].DeepClone(), ["relativePath"] = target["relativePath"].DeepClone(),
            ["field"] = field.DeepClone(), ["description"] = (string)field, ["value"] = secret };
          byKey[BackupSecretIdentity(value, (string)field)] = value;
        }
      }
      var result = new JArray(byKey.Values); ValidateBackupSecretPayload(document, result); return result;
    }
    private static byte[] SealBackupFile(CredentialVault.BackupKey key, string owner, string id, JObject document, JArray secrets, JObject mainSettings = null, JObject apiIdentity = null, JObject apiTlsState = null, JObject apiDevices = null) {
      byte[] plain = null, pair = null, cipher = null;
      try {
        var payload = new JObject { ["document"] = document.DeepClone(), ["secrets"] = secrets.DeepClone() };
        var version = apiIdentity != null || apiTlsState != null ? 4 : mainSettings == null ? 2 : 3;
        if (version == 4) {
          Require(apiIdentity != null, "API_IDENTITY_MISSING");
          if (apiTlsState != null) {
            ValidateApiTlsTrust(apiTlsState);
            Require((string)apiTlsState["fingerprint"] == (string)apiIdentity["fingerprint"], "API_IDENTITY_MISMATCH");
          }
          payload["apiTlsState"] = apiTlsState?.DeepClone() ?? JValue.CreateNull();
          Require(mainSettings != null, "BACKUP_FORMAT_INVALID");
          ValidateApiIdentity(apiIdentity);
          payload["apiIdentity"] = apiIdentity.DeepClone();
        }
        if (mainSettings != null) {
          Require(Encoding.UTF8.GetByteCount(mainSettings.ToString(Formatting.None)) <= 8 * 1024 * 1024, "BACKUP_LIMIT");
          SettingsService.ValidateBackupSettings(mainSettings);
          payload["mainSettings"] = mainSettings.DeepClone();
        }
        if (apiDevices != null) {
          Require(mainSettings != null, "BACKUP_FORMAT_INVALID");
          ApiDeviceGrantLedger.ValidateBackup(apiDevices);
          payload["apiDevices"] = apiDevices.DeepClone();
        }
        plain = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
        Require(plain.Length <= (version == 2 ? 8 : 16) * 1024 * 1024, "BACKUP_LIMIT");
        var cipherLength = checked(53 + 16 * (plain.Length / 16 + 1));
        var header = BackupHeader(key, owner, id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), cipherLength, version);
        pair = HostDataProtection.PasswordKey(key.Key, "configuration-backup-payload-v" + version + "/" + id, true);
        cipher = HostDataProtection.Transform(true, ProtectionDomain.Credentials, pair, DigestBytes(header), plain);
        Require(cipher.Length == cipherLength, "BACKUP_CRYPTO_UNAVAILABLE"); return header.Concat(cipher).ToArray();
      } finally { HostDataProtection.Clear(plain); HostDataProtection.Clear(pair); HostDataProtection.Clear(cipher); }
    }
    private static byte[] BackupHeader(CredentialVault.BackupKey key, string owner, string id, long createdAt, int length, int version) {
      using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream)) {
        writer.Write(version == 2 ? BackupMagic : Encoding.ASCII.GetBytes(version == 4 ? "FGCFGBK4" : "FGCFGBK3")); writer.Write(version); writer.Write(600000); writer.Write(new Guid(key.KeyId).ToByteArray()); writer.Write(key.Salt);
        writer.Write(key.Wrapped.Length); writer.Write(key.Wrapped); writer.Write(new Guid(owner).ToByteArray()); writer.Write(new Guid(id).ToByteArray()); writer.Write(createdAt); writer.Write(length); writer.Flush(); return stream.ToArray();
      }
    }
    private static byte[] DigestBytes(byte[] bytes) { using (var sha = System.Security.Cryptography.SHA256.Create()) return sha.ComputeHash(bytes); }
    private static JObject OpenBackupFile(byte[] file, SecureString password) {
      byte[] salt = null, wrap = null, key = null, pair = null, plain = null;
      CredentialVault.BackupKey localKey = null;
      try {
        using (var stream = new MemoryStream(file, false)) using (var reader = new BinaryReader(stream)) {
          var magic = ReadExact(reader, 8); var version = reader.ReadInt32();
          Require((version == 2 && magic.SequenceEqual(BackupMagic)) || (version == 3 && magic.SequenceEqual(Encoding.ASCII.GetBytes("FGCFGBK3"))) || (version == 4 && magic.SequenceEqual(Encoding.ASCII.GetBytes("FGCFGBK4"))), "BACKUP_FORMAT_UNSUPPORTED");
          Require(reader.ReadInt32() == 600000, "BACKUP_FORMAT_UNSUPPORTED"); // No attacker-controlled KDF work factor.
          var keyId = new Guid(ReadExact(reader, 16)); Require(keyId != Guid.Empty, "BACKUP_FORMAT_INVALID"); salt = ReadExact(reader, 16);
          var wrapLength = reader.ReadInt32(); Require(wrapLength > 0 && wrapLength <= 32768, "BACKUP_LIMIT"); wrap = ReadExact(reader, wrapLength);
          Require(new Guid(ReadExact(reader, 16)) != Guid.Empty, "BACKUP_FORMAT_INVALID"); // Fixed owner scope; authenticated with the rest of the header.
          var id = new Guid(ReadExact(reader, 16)).ToString("D"); Require(Uuid(id), "BACKUP_FORMAT_INVALID");
          var created = reader.ReadInt64(); Require(created >= 0 && created <= 253402300799999L, "BACKUP_FORMAT_INVALID");
          var length = reader.ReadInt32(); Require(length >= 69 && length <= (version == 2 ? 8 : 16) * 1024 * 1024 + 128 && length == stream.Length - stream.Position, "BACKUP_LIMIT");
          var header = file.Take(checked((int)stream.Position)).ToArray(); var cipher = ReadExact(reader, length);
          if (password == null) {
            // Existing protected custody only. Never enroll, repair or persist a credential during a preview.
            try {
              using (CredentialVault.AcquireExistingWriteLock()) using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db))
                localKey = CredentialVault.ReadConfigurationBackupKey(db, tx);
            } catch (Exception error) when (!(error is OperationCanceledException)) { return null; }
            if (localKey.KeyId != keyId.ToString("D")) return null;
            key = (byte[])localKey.Key.Clone();
          } else key = CredentialVault.OpenBackupPasswordWrapper(password, salt, wrap);
          // A matching key must authenticate the full header and ciphertext. Authentication errors are never a fallback success.
          pair = HostDataProtection.PasswordKey(key, "configuration-backup-payload-v" + version + "/" + id, true);
          plain = HostDataProtection.Transform(false, ProtectionDomain.Credentials, pair, DigestBytes(header), cipher);
          var payload = Parse(new UTF8Encoding(false, true).GetString(plain), (version == 2 ? 8 : 16) * 1024 * 1024);
          if (version == 2) Shape(payload, "document", "secrets");
          else {
            if (version == 4) {
              // Original v4 files without trust state remain readable but cannot auto-enable HTTPS.
              if (payload.Property("apiTlsState") == null) Shape(payload, "document", "secrets", "mainSettings", "apiIdentity", "apiDevices");
              else Shape(payload, "document", "secrets", "mainSettings", "apiIdentity", "apiTlsState", "apiDevices");
              ValidateApiIdentity(payload["apiIdentity"] as JObject);
              if (payload["apiTlsState"] != null && payload["apiTlsState"].Type != JTokenType.Null) {
                ValidateApiTlsTrust(payload["apiTlsState"] as JObject);
                Require((string)payload["apiTlsState"]["fingerprint"] == (string)payload["apiIdentity"]["fingerprint"], "API_IDENTITY_MISMATCH");
              }
            }
            else Shape(payload, "document", "secrets", "mainSettings", "apiDevices");
            if (payload.Property("apiDevices") != null) {
              var apiDevices = payload["apiDevices"] as JObject; Require(apiDevices != null, "BACKUP_FORMAT_INVALID");
              ApiDeviceGrantLedger.ValidateBackup(apiDevices);
            }
            var settings = payload["mainSettings"] as JObject; Require(settings != null, "BACKUP_FORMAT_INVALID");
            Require(Encoding.UTF8.GetByteCount(settings.ToString(Formatting.None)) <= 8 * 1024 * 1024, "BACKUP_LIMIT");
            SettingsService.ValidateBackupSettings(settings);
          }
          ValidateBackupDocument(payload["document"]); ValidateBackupSecretPayload((JObject)payload["document"], payload["secrets"]); return payload;
        }
      } catch (Exception error) when (error is InvalidDataException || error is System.Security.Cryptography.CryptographicException || error is JsonException || error is EndOfStreamException) {
        throw new BridgeException("BACKUP_INVALID");
      } finally { localKey?.Dispose(); HostDataProtection.Clear(salt); HostDataProtection.Clear(wrap); HostDataProtection.Clear(key); HostDataProtection.Clear(pair); HostDataProtection.Clear(plain); }
    }
    /// <summary>Authenticates and validates a backup using its master password.</summary>
    internal static JObject ReadUnifiedBackupFile(byte[] bytes, SecureString password) {
      return OpenBackupFile(bytes, password);
    }
    private static byte[] ReadExact(BinaryReader reader, int length) {
      Require(length >= 0 && length <= reader.BaseStream.Length - reader.BaseStream.Position, "BACKUP_FORMAT_INVALID"); var value = reader.ReadBytes(length);
      Require(value.Length == length, "BACKUP_FORMAT_INVALID"); return value;
    }
    private static void ValidateBackupSecretPayload(JObject document, JToken value) {
      var secrets = value as JArray; Require(secrets != null && secrets.Count <= 30000, "BACKUP_FORMAT_INVALID");
      var records = ((JArray)document["records"]).OfType<JObject>().ToDictionary(BackupIdentity, StringComparer.Ordinal); var seen = new HashSet<string>(StringComparer.Ordinal); long bytes = 0;
      foreach (var token in secrets) {
        var secret = token as JObject; Require(secret != null, "BACKUP_FORMAT_INVALID"); Shape(secret, "id", "libraryId", "relativePath", "field", "description", "value");
        Require(Uuid(Text(secret, "id", 36)) && Uuid(Text(secret, "libraryId", 36)) && RelativePath(Text(secret, "relativePath", 4096)), "IDENTITY_INVALID");
        var field = Text(secret, "field", 200); Require(Field(field) && seen.Add(BackupSecretIdentity(secret, field)), "BACKUP_FORMAT_INVALID");
        Require(records.TryGetValue(BackupIdentity(secret), out var record), "BACKUP_SCOPE_MISMATCH");
        Require(record["configuration"]["values"][field] == null && record["configuration"]["yaml"][field] == null, "SECRET_IN_ORDINARY_VALUES");
        Text(secret, "description", 1024 * 1024, true); var text = Text(secret, "value", 4 * 1024 * 1024);
        bytes += Encoding.UTF8.GetByteCount(text); Require(!string.IsNullOrWhiteSpace(text) && bytes <= 6 * 1024 * 1024, "BACKUP_LIMIT");
      }
    }
    private static BackupRestorePlan PrepareBackupPreview(ConfigurationBackupFiles.FileLease file, SecureString password, JObject body, Action assert,
      UnifiedRecoveryPending unified = null) {
      var expected = Text(body, "expectedSnapshot", 64); Require(snapshots.TryGetValue(expected, out var targets), "SNAPSHOT_EXPIRED");
      var plan = new BackupRestorePlan { Id = Guid.NewGuid().ToString("D"), Generation = generation, ExpectedSnapshot = expected,
        Expires = Math.Min((long)body["authorizationExpiresAt"], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 10 * 60 * 1000) };
      JObject payload = null; var prepared = false;
      try {
        payload = unified?.Payload ?? OpenBackupFile(file.Bytes, password);
        if (payload == null) return null;
        plan.File = file;
        plan.UnifiedId = unified?.Id; plan.UnifiedHash = unified?.Hash;
        if (payload.Property("apiDevices") != null) {
          var apiDevices = payload["apiDevices"] as JObject; Require(apiDevices != null, "BACKUP_FORMAT_INVALID");
          ApiDeviceGrantLedger.ValidateBackup(apiDevices);
          plan.ApiDevices = (JObject)apiDevices.DeepClone();
        }
        plan.Document = (JObject)payload["document"].DeepClone(); plan.Presence = new JArray();
        using (CredentialVault.AcquireExistingWriteLock()) {
          using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) RequireCurrentBackupSnapshot(db, tx, expected, targets, out _, out _);
          var groups = new Dictionary<string, JObject>(StringComparer.Ordinal);
          foreach (JObject secret in (JArray)payload["secrets"]) {
            var id = (string)secret["id"]; var library = (string)secret["libraryId"]; var relative = (string)secret["relativePath"]; var field = (string)secret["field"];
            var description = (string)secret["description"]; var text = (string)secret["value"];
            var identity = BackupIdentity(secret);
            if (!groups.TryGetValue(identity, out var presence)) {
              presence = new JObject { ["id"] = id, ["libraryId"] = library, ["relativePath"] = relative, ["fields"] = new JArray() }; groups.Add(identity, presence);
            }
            ((JArray)presence["fields"]).Add(field);
            if (ContainsTarget(targets, id, library, relative, field)) plan.Candidates.Add(BackupSecretIdentity(secret, field), CredentialVault.PrepareExistingWrite(id, field, description, text));
            plan.Retained.Add(CredentialVault.PrepareBackupRetainedSecret(id, library, relative, field, description, text));
            secret.Remove("value");
          }
          plan.Presence = new JArray(groups.Values); assert(); plan.Revalidate(); prepared = true; return plan;
        }
      } finally {
        if (!prepared) { plan.File = null; plan.Dispose(); } // The caller retains the same lease across password retries/cancellation.
        if (payload?["secrets"] is JArray secrets) { foreach (JObject secret in secrets) secret.Remove("value"); secrets.Clear(); }
      }
    }
    /// <summary>Restores paused devices before committing the associated durable configuration recovery.</summary>
    private static JObject CommitBackupRestoreWithDevices(JObject body, ServerCallContext context, Action markCommitStarted) {
      BackupRestorePlan plan = null; JObject devices = null; string stageId = null, stageHash = null;
      WithBackupAuthority(body, context, () => {
        RevalidateDeferredEffect(body, context); ExpireBackupPreviews();
        var id = Text(body, "previewId", 36);
        Require(BackupPreviews.TryGetValue(id, out plan) && plan.Generation == generation && plan.ExpectedSnapshot == Text(body, "expectedSnapshot", 64), "BACKUP_PREVIEW_EXPIRED");
        plan.Revalidate(); devices = (JObject)plan.ApiDevices?.DeepClone(); stageId = plan.UnifiedId; stageHash = plan.UnifiedHash;
        if (devices != null) Require(stageId != null, "BACKUP_RESTORE_RECOVERY_REQUIRED");
      });
      Action check = () => {
        RevalidateDeferredEffect(body, context); ExpireBackupPreviews();
        Require(BackupPreviews.TryGetValue(plan.Id, out var current) && ReferenceEquals(current, plan) &&
          plan.Generation == generation && plan.ExpectedSnapshot == Text(body, "expectedSnapshot", 64), "BACKUP_PREVIEW_EXPIRED");
        plan.Revalidate();
        if (devices != null) { RequireApiDeviceRecoveryTarget(); VerifyPendingUnifiedRecovery(stageId, stageHash); }
      };
      if (devices != null) ApiDeviceGrantLedger.Shared.RestoreBackup(devices, stageId,
        () => WithBackupAuthority(body, context, check),
        action => WithBackupAuthority(body, context, () => { check(); markCommitStarted(); action(); }));
      JObject result = null;
      WithBackupAuthority(body, context, () => { check(); result = CommitBackupRestore(body, () => RevalidateDeferredEffect(body, context), markCommitStarted); });
      return result;
    }
    private static JObject CommitBackupRestore(JObject body, Action assert, Action markStarted) {
      ExpireBackupPreviews(); var id = Text(body, "previewId", 36);
      Require(BackupPreviews.TryGetValue(id, out var plan) && plan.Generation == generation && plan.ExpectedSnapshot == Text(body, "expectedSnapshot", 64), "BACKUP_PREVIEW_EXPIRED");
      var selections = ReadTargets(body["secretSelections"]); var plans = body["plans"] as JArray;
      Require(plans != null && plans.OfType<JObject>().All(item => item["secretChanges"] is JArray changes && changes.Count == 0), "INVALID_RESTORE_PLAN");
      plan.Selected.Clear(); plan.SelectedIdentities = (JArray)selections.DeepClone();
      foreach (JObject target in selections) foreach (var field in (JArray)target["fields"]) {
        var matching = plans.OfType<JObject>().SingleOrDefault(item => BackupIdentity(item) == BackupIdentity(target));
        Require(matching != null && ((JObject)matching["row"]["values"]).Property((string)field) == null, "SECRET_NOT_OBSERVED");
        Require(plan.Candidates.TryGetValue(BackupSecretIdentity(target, (string)field), out var prepared), "SECRET_NOT_OBSERVED"); plan.Selected.Add(prepared);
      }
      Require(!plan.OutcomeUnknown, "COMMIT_OUTCOME_UNKNOWN");
      var intent = Hash(new JObject { ["expectedSnapshot"] = body["expectedSnapshot"].DeepClone(), ["plans"] = body["plans"].DeepClone(),
        ["secretSelections"] = body["secretSelections"].DeepClone(), ["retainedRecords"] = body["retainedRecords"]?.DeepClone() ?? JValue.CreateNull() }.ToString(Formatting.None));
      Require(plan.Intent == null || plan.Intent == intent, "BACKUP_RESTORE_INTENT_CHANGED"); plan.Intent = intent;
      // Selected credentials are active values, never duplicate quarantine values that could resurrect a reset.
      foreach (var item in plan.Retained.Where(item => plan.SelectedIdentities.OfType<JObject>().Any(target =>
          (string)target["id"] == item.Id && (string)target["libraryId"] == item.LibraryId && (string)target["relativePath"] == item.RelativePath &&
          ((JArray)target["fields"]).Any(field => (string)field == item.Field))).ToArray()) { plan.Retained.Remove(item); item.Clear(); }
      plan.StageAttempted = plan.RollbackConfirmed = plan.CommitStarted = false;
      BeginRestoreBarrier(plan);
      try {
        Action verify = () => { assert(); Require(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < plan.Expires, "BACKUP_PREVIEW_EXPIRED"); plan.Revalidate(); };
        verify(); var result = Commit(body, verify, () => { plan.CommitStarted = true; markStarted(); }, plan);
        CloseBackupPreview(id); return result;
      } catch {
        if (plan.CommitStarted) { plan.OutcomeUnknown = true; throw new BridgeException("COMMIT_OUTCOME_UNKNOWN"); }
        if (plan.StageAttempted && plan.RollbackConfirmed && plan.Expires > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
          throw new BridgeException("BACKUP_RESTORE_RETRYABLE");
        if (!plan.StageEverAttempted) ClearRestoreBarrier(plan);
        CloseBackupPreview(id); throw;
      }
    }
    private static void WriteRestoreReceipt(SQLiteConnection db, SQLiteTransaction tx, BackupRestorePlan plan, JObject result) {
      if (plan == null) return;
      CompleteUnifiedRecovery(db, tx, plan);
      var json = result.ToString(Formatting.None); var proof = CredentialVault.BackupRestoreReceiptProof(db, tx, true, plan.Id, plan.Intent, json, null);
      try { using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = "CREATE TABLE IF NOT EXISTS config_backup_restore_receipts(preview_id TEXT PRIMARY KEY,intent TEXT NOT NULL,result_json TEXT NOT NULL,proof BLOB NOT NULL,created_at INTEGER NOT NULL);"; c.ExecuteNonQuery();
        c.CommandText = "INSERT INTO config_backup_restore_receipts(preview_id,intent,result_json,proof,created_at) VALUES(@id,@intent,@json,@proof,@now)";
        c.Parameters.AddWithValue("@id", plan.Id); c.Parameters.AddWithValue("@intent", plan.Intent); c.Parameters.AddWithValue("@json", json);
        c.Parameters.Add("@proof", System.Data.DbType.Binary).Value = proof; c.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); c.ExecuteNonQuery();
        c.Parameters.Clear(); c.CommandText = "DELETE FROM config_backup_restore_barrier WHERE singleton=1; DELETE FROM config_backup_restore_receipts WHERE preview_id NOT IN (SELECT preview_id FROM config_backup_restore_receipts ORDER BY created_at DESC,preview_id DESC LIMIT 128)"; c.ExecuteNonQuery();
      } } finally { HostDataProtection.Clear(proof); }
    }
    // Persisted before Stage, independently of the configuration transaction. Losing in-memory
    // retry authority never removes this barrier; recovery remains fail-closed after restart.
    private static void RequireNoPendingRestore(BackupRestorePlan allowed) {
      RequireNoPendingTrust(null);
      RequireNoPendingRestoreBarrier(allowed);
    }
    private static void RequireNoPendingRestoreBarrier(BackupRestorePlan allowed) {
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        if (!HasTable(db, tx, "config_backup_restore_barrier")) return;
        using (var c = db.CreateCommand()) {
          c.Transaction = tx; c.CommandText = "SELECT preview_id,intent FROM config_backup_restore_barrier WHERE singleton=1";
          using (var r = c.ExecuteReader()) if (r.Read())
            Require(allowed != null && r.GetString(0) == allowed.Id && r.GetString(1) == allowed.Intent, "BACKUP_RESTORE_PENDING");
        }
      }
    }
    private static void BeginRestoreBarrier(BackupRestorePlan plan) {
      RequireNoPendingRestore(plan);
      using (var db = OpenExisting(false)) using (var c = db.CreateCommand()) {
        c.CommandText = "CREATE TABLE IF NOT EXISTS config_backup_restore_barrier(singleton INTEGER PRIMARY KEY CHECK(singleton=1),preview_id TEXT NOT NULL,intent TEXT NOT NULL);"; c.ExecuteNonQuery();
        c.CommandText = "INSERT INTO config_backup_restore_barrier(singleton,preview_id,intent) VALUES(1,@id,@intent) ON CONFLICT(singleton) DO NOTHING";
        c.Parameters.AddWithValue("@id", plan.Id); c.Parameters.AddWithValue("@intent", plan.Intent); c.ExecuteNonQuery();
      }
      RequireNoPendingRestore(plan);
    }
    private static void ClearRestoreBarrier(BackupRestorePlan plan) {
      using (var db = OpenExisting(false)) using (var c = db.CreateCommand()) {
        c.CommandText = "DELETE FROM config_backup_restore_barrier WHERE singleton=1 AND preview_id=@id AND intent=@intent";
        c.Parameters.AddWithValue("@id", plan.Id); c.Parameters.AddWithValue("@intent", plan.Intent); c.ExecuteNonQuery();
      }
    }
    private static JObject ResolveBackupRestore(JObject body, Action assert) {
      var id = Text(body, "previewId", 36); Require(Uuid(id), "INVALID_FIELD");
      BackupPreviews.TryGetValue(id, out var plan); assert();
      using (CredentialVault.AcquireExistingWriteLock()) using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        // The opaque operation id plus current authenticated Node session permits only nonsecret
        // receipt lookup. No live preview or original session is needed, and lookup is repeatable.
        if (HasTable(db, tx, "config_backup_restore_receipts")) using (var c = db.CreateCommand()) {
          c.Transaction = tx; c.CommandText = "SELECT intent,result_json,proof,length(CAST(result_json AS BLOB)),length(proof) FROM config_backup_restore_receipts WHERE preview_id=@id"; c.Parameters.AddWithValue("@id", id);
          using (var r = c.ExecuteReader()) if (r.Read()) {
            var intent = r.GetString(0);
            Require(IsHash(intent) && (plan == null || plan.Intent == intent) && r.GetInt64(3) <= 4 * 1024 * 1024 && r.GetInt64(4) > 0 && r.GetInt64(4) <= 32768, "BACKUP_RECEIPT_INVALID");
            var json = r.GetString(1); CredentialVault.BackupRestoreReceiptProof(db, tx, false, id, intent, json, (byte[])r[2]);
            var result = Parse(json, 4 * 1024 * 1024); CloseBackupPreview(id); return new JObject { ["status"] = "committed", ["result"] = result };
          }
        }
        // Absence is never permission to reapply after restart, expiry, or session replacement.
        if (plan == null || plan.Generation != generation || plan.Intent == null || plan.Expires <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
          return new JObject { ["status"] = "unknown" };
        var protection = ConfigurationProtectedDigest.Read(db, tx); var targets = snapshots.TryGetValue(plan.ExpectedSnapshot, out var found) ? found : null;
        if (targets != null) {
          var rows = ReadRows(db, tx); var yaml = ReadYaml(db, tx); var stamp = CredentialStamp(db, tx, targets, new JArray());
          try {
            if (SnapshotHash(rows, yaml, targets, stamp, protection.TrustedSetHash, ReadBackupRetained(db, tx)) == plan.ExpectedSnapshot) {
              plan.OutcomeUnknown = false; plan.CommitStarted = false; plan.RollbackConfirmed = true;
              // Only the same live intent may retry; the durable barrier remains until commit.
              return new JObject { ["status"] = "not-committed" };
            }
          } finally { HostDataProtection.Clear(stamp); }
        }
        return new JObject { ["status"] = "unknown" };
      }
    }

    private static List<CredentialVault.PreparedWrite> PrepareRetainedSelections(JObject body, JArray targets, JArray plans) {
      var selections = ReadTargets(body["retainedSecretSelections"]); var result = new List<CredentialVault.PreparedWrite>();
      if (selections.Count == 0) return result;
      foreach (JObject target in selections) foreach (var field in (JArray)target["fields"]) {
        Require(ContainsTarget(targets, (string)target["id"], (string)target["libraryId"], (string)target["relativePath"], (string)field), "SECRET_NOT_OBSERVED");
        var plan = plans.OfType<JObject>().SingleOrDefault(item => BackupIdentity(item) == BackupIdentity(target));
        Require(plan != null && plan["row"]["values"][(string)field] == null && !((JArray)plan["secretChanges"]).Any(item => (string)item["key"] == (string)field), "INVALID_RESTORE_PLAN");
      }
      JArray stored;
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) stored = CredentialVault.ReadBackupRetainedSecrets(db, tx);
      try {
        var byKey = stored.OfType<JObject>().ToDictionary(item => BackupSecretIdentity(item, (string)item["field"]), StringComparer.Ordinal);
        foreach (JObject target in selections) foreach (var field in (JArray)target["fields"]) {
          Require(byKey.TryGetValue(BackupSecretIdentity(target, (string)field), out var secret), "RETAINED_SECRET_UNAVAILABLE");
          result.Add(CredentialVault.PrepareExistingWrite((string)target["id"], (string)field, (string)secret["description"], (string)secret["value"]));
        }
        return result;
      } catch { foreach (var item in result) item.Clear(); throw; }
      finally { foreach (JObject secret in stored) secret.Remove("value"); stored.Clear(); }
    }

    private static void ValidateRestoreState(JObject plan, JObject old) {
      // Preferences cannot confer a grant. Existing manual choices, and legacy rows of unknown origin, are preserved.
      var proposed = (string)plan["row"]["state"];
      Require(proposed != "enabled" || old != null && (string)old["state"] == "enabled", "RESTORE_CANNOT_ENABLE");
      if (old != null && (old["choice"] == null || (string)old["choice"]["source"] == "manual")) {
        Require(proposed == (string)old["state"], "RESTORE_MANUAL_CHOICE_CONFLICT");
        Require(plan["choice"] == null || JToken.DeepEquals(plan["choice"], old["choice"]), "RESTORE_MANUAL_CHOICE_CONFLICT");
      }
      Require(plan["expectedInstallReceipt"] == null && plan["expectedSourceSha256"] == null, "RESTORE_CANNOT_AUTHORIZE_SOURCE");
    }
    /// <summary>Authenticates backup ownership before publication or deletion.</summary>
    private static void VerifyOwnedBackup(byte[] file, string owner, string backupId) {
      byte[] pair = null, plain = null;
      try {
        using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) using (var key = CredentialVault.ReadConfigurationBackupKey(db, tx))
        using (var stream = new MemoryStream(file, false)) using (var reader = new BinaryReader(stream)) {
          var magic = ReadExact(reader, 8); var version = reader.ReadInt32();
          Require(((version == 2 && magic.SequenceEqual(BackupMagic)) || (version == 3 && magic.SequenceEqual(Encoding.ASCII.GetBytes("FGCFGBK3"))) || (version == 4 && magic.SequenceEqual(Encoding.ASCII.GetBytes("FGCFGBK4")))) && reader.ReadInt32() == 600000, "BACKUP_ROTATION_CHANGED");
          Require(new Guid(ReadExact(reader, 16)).ToString("D") == key.KeyId, "BACKUP_ROTATION_CHANGED");
          var salt = ReadExact(reader, 16);
          var length = reader.ReadInt32(); Require(length > 0 && length <= 32768, "BACKUP_ROTATION_CHANGED");
          var wrapped = ReadExact(reader, length);
          Require(new Guid(ReadExact(reader, 16)).ToString("D") == owner && new Guid(ReadExact(reader, 16)).ToString("D") == backupId, "BACKUP_ROTATION_CHANGED");
          reader.ReadInt64(); var cipherLength = reader.ReadInt32(); Require(cipherLength >= 69 && cipherLength == stream.Length - stream.Position, "BACKUP_ROTATION_CHANGED");
          var header = file.Take(checked((int)stream.Position)).ToArray(); var cipher = ReadExact(reader, cipherLength);
          pair = HostDataProtection.PasswordKey(key.Key, "configuration-backup-payload-v" + version + "/" + backupId, true);
          plain = HostDataProtection.Transform(false, ProtectionDomain.Credentials, pair, DigestBytes(header), cipher); // Authenticate before deleting; no JSON/secret exposure.
        }
      } finally { HostDataProtection.Clear(pair); HostDataProtection.Clear(plain); }
    }

    /// <summary>Leaves backup files from earlier passwords outside the current retention sweep.</summary>
    private static bool UsesCurrentBackupPassword(byte[] file) {
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db))
      using (var key = CredentialVault.ReadConfigurationBackupKey(db, tx))
      using (var stream = new MemoryStream(file, false)) using (var reader = new BinaryReader(stream)) {
        ReadExact(reader, 16);
        if (new Guid(ReadExact(reader, 16)).ToString("D") != key.KeyId) return false;
        var salt = ReadExact(reader, 16);
        var length = reader.ReadInt32();
        Require(length > 0 && length <= 32768, "BACKUP_ROTATION_CHANGED");
        return salt.SequenceEqual(key.Salt) && ReadExact(reader, length).SequenceEqual(key.Wrapped);
      }
    }

    private static void RotateOwnBackups(ConfigurationBackupFiles.DirectoryLease directory, string owner, int keep) {
      var old = new List<Tuple<string, string, string>>();
      string pinnedHash;
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) using (var c = db.CreateCommand()) {
        pinnedHash = (string)ReadCaReplacement(db, tx)?["backup"];
        c.Transaction = tx; c.CommandText = "SELECT backup_id,name,sha256 FROM config_backup_files WHERE owner_id=@owner ORDER BY created_at DESC,backup_id DESC LIMIT 1001 OFFSET @keep";
        c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@keep", keep);
        using (var r = c.ExecuteReader()) while (r.Read()) {
          Require(old.Count < 1000, "BACKUP_ROTATION_LIMIT"); old.Add(Tuple.Create(r.GetString(0), r.GetString(1), r.GetString(2)));
        }
      }
      foreach (var entry in old) {
        if (entry.Item3 == pinnedHash) continue;
        Require(Uuid(entry.Item1) && entry.Item2 == "fastgoto-config-v2-" + owner + "-" + entry.Item1 + ".fgbackup" && IsHash(entry.Item3), "BACKUP_STORAGE_INVALID");
        using (var file = new ConfigurationBackupFiles.FileLease(directory, entry.Item2, true)) {
          Require(file.Hash == entry.Item3, "BACKUP_ROTATION_CHANGED");
          if (!UsesCurrentBackupPassword(file.Bytes)) continue;
          VerifyOwnedBackup(file.Bytes, owner, entry.Item1);
          file.DeleteExact();
        }
        using (var db = OpenExisting(false)) using (var c = db.CreateCommand()) {
          c.CommandText = "DELETE FROM config_backup_files WHERE owner_id=@owner AND backup_id=@id AND sha256=@hash";
          c.Parameters.AddWithValue("@owner", owner); c.Parameters.AddWithValue("@id", entry.Item1); c.Parameters.AddWithValue("@hash", entry.Item3); c.ExecuteNonQuery();
        }
      }
    }
  }
}
