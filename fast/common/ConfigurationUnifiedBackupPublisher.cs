using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class ConfigurationRuntimeBridge {
    private static readonly object UnifiedBackupScheduleGate = new object();
    private static Timer unifiedBackupTimer;
    private static bool unifiedBackupRunning, unifiedBackupScheduled, unifiedBackupStopped;
    private static int unifiedBackupFailures;
    private static string unifiedBackupFailure;

    /// <summary>Returns the last bounded publisher status code without exposing paths or backup data.</summary>
    internal static string UnifiedBackupFailure => Volatile.Read(ref unifiedBackupFailure);

    internal const string AutomaticSettingsBackupKey = "settings:recovery:v1";

    private static long apiDeviceBackupChanges = 1, apiDeviceBackupPublished;

    /// <summary>Shows work until the captured durable ledger generation has actually been published.</summary>
    internal static bool ApiDeviceBackupPending => Interlocked.Read(ref apiDeviceBackupChanges) != Interlocked.Read(ref apiDeviceBackupPublished);

    /// <summary>Wakes the existing publisher after a committed ledger write, outside the ledger monitor.</summary>
    internal static void NotifyApiDeviceLedgerChanged() {
      Interlocked.Increment(ref apiDeviceBackupChanges);
      ScheduleUnifiedBackup();
    }

    /// <summary>Binds the portable revision and its allowlisted logical records to the publication receipt.</summary>
    private static string ApiDevicesBackupDigest(JObject devices) {
      ApiDeviceGrantLedger.ValidateBackup(devices);
      var bytes = Encoding.UTF8.GetBytes(devices.ToString(Formatting.None));
      try { return ConfigurationBackupFiles.Digest(bytes); }
      finally { HostDataProtection.Clear(bytes); }
    }

    /// <summary>Reads the durable local publication evidence without assuming a missing ledger means a fresh installation.</summary>
    private static JObject ReadApiDevicesBackupCoverage(SQLiteConnection db, SQLiteTransaction tx) {
      if (!HasTable(db, tx, "config_backup_api_devices")) return null;
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "SELECT owner_id,revision,sha256 FROM config_backup_api_devices WHERE singleton=1";
        using (var reader = command.ExecuteReader()) {
          if (!reader.Read()) return null;
          Require(Uuid(reader.GetString(0)) && reader.GetInt64(1) >= 0 && IsHash(reader.GetString(2)), "BACKUP_STORAGE_INVALID");
          return new JObject { ["owner"] = reader.GetString(0), ["revision"] = reader.GetInt64(1), ["sha256"] = reader.GetString(2) };
        }
      }
    }

    /// <summary>Reads only the proof for this selected backup owner.</summary>
    private static string ReadApiDevicesBackupDigest(SQLiteConnection db, SQLiteTransaction tx, string owner) {
      var coverage = ReadApiDevicesBackupCoverage(db, tx);
      return (string)coverage?["owner"] == owner ? (string)coverage["sha256"] : null;
    }

    /// <summary>Refuses to treat loss of a previously published local ledger as a pristine restore destination.</summary>
    internal static void RequireApiDeviceRecoveryTarget() {
      lock (Gate) using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        var coverage = ReadApiDevicesBackupCoverage(db, tx);
        var empty = new JObject { ["format"] = 1, ["revision"] = 0L, ["devices"] = new JArray() };
        Require(coverage == null || (long)coverage["revision"] == 0 && (string)coverage["sha256"] == ApiDevicesBackupDigest(empty), "API_DEVICE_RESTORE_LOCAL_STATE_PRESENT");
      }
    }

    /// <summary>Reconciles durable ledger changes even when a crash lost the in-memory scheduler wakeup.</summary>
    private static bool EnsureApiDevicesBackupPending(JObject devices) {
      var digest = ApiDevicesBackupDigest(devices);
      using (var db = OpenExisting(false))
#pragma warning disable 618
      using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
        var destination = ReadBackupDirectory(db, tx);
        if (destination.Path == null || !HasConfiguredBackupCustody(db, tx)) {
          Require((long)devices["revision"] == 0 && ((JArray)devices["devices"]).Count == 0, "BACKUP_NOT_CONFIGURED");
          return false;
        }
        RequireCurrentApiDevicesBackupCoverage(db, tx, devices, digest);
        if (ReadApiDevicesBackupDigest(db, tx, destination.Owner) != digest && destination.Pending == null) {
          MarkUniqueUnifiedBackupPending(db, tx);
          destination = ReadBackupDirectory(db, tx);
        }
        tx.Commit();
        return destination.Pending != null;
      }
    }

    /// <summary>Rejects a captured ledger that is older than or contradicts published device history.</summary>
    private static void RequireCurrentApiDevicesBackupCoverage(SQLiteConnection db, SQLiteTransaction tx, JObject devices, string digest) {
      var coverage = ReadApiDevicesBackupCoverage(db, tx);
      Require(coverage == null || (long)coverage["revision"] < (long)devices["revision"] ||
        (long)coverage["revision"] == (long)devices["revision"] && (string)coverage["sha256"] == digest, "BACKUP_DATA_INVALID");
    }

    /// <summary>Journals only the captured device proof in the same transaction as immutable backup bytes.</summary>
    private static void StoreApiDevicesBackupPublication(SQLiteConnection db, SQLiteTransaction tx, string id, JObject devices) {
      if (devices == null) return;
      var digest = ApiDevicesBackupDigest(devices);
      RequireCurrentApiDevicesBackupCoverage(db, tx, devices, digest);
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "CREATE TABLE IF NOT EXISTS config_backup_device_publication(singleton INTEGER PRIMARY KEY CHECK(singleton=1),backup_id TEXT NOT NULL,revision INTEGER NOT NULL,sha256 TEXT NOT NULL);" +
          "DELETE FROM config_backup_device_publication WHERE singleton=1;" +
          "INSERT INTO config_backup_device_publication(singleton,backup_id,revision,sha256) VALUES(1,@id,@revision,@hash)";
        command.Parameters.AddWithValue("@id", id); command.Parameters.AddWithValue("@revision", (long)devices["revision"]); command.Parameters.AddWithValue("@hash", digest);
        command.ExecuteNonQuery();
      }
    }

    /// <summary>Advances only the proof captured by the verified immutable publication, never a fresh ledger read.</summary>
    private static void CompleteApiDevicesBackupPublication(SQLiteConnection db, SQLiteTransaction tx, string id) {
      if (!HasTable(db, tx, "config_backup_device_publication")) return;
      long revision; string digest;
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "SELECT backup_id,revision,sha256 FROM config_backup_device_publication WHERE singleton=1";
        using (var reader = command.ExecuteReader()) {
          if (!reader.Read()) return;
          Require(reader.GetString(0) == id && reader.GetInt64(1) >= 0 && IsHash(reader.GetString(2)), "BACKUP_STORAGE_INVALID");
          revision = reader.GetInt64(1); digest = reader.GetString(2);
        }
      }
      var owner = ReadBackupDirectory(db, tx).Owner;
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "CREATE TABLE IF NOT EXISTS config_backup_api_devices(singleton INTEGER PRIMARY KEY CHECK(singleton=1),owner_id TEXT NOT NULL,revision INTEGER NOT NULL,sha256 TEXT NOT NULL);" +
          "INSERT OR REPLACE INTO config_backup_api_devices(singleton,owner_id,revision,sha256) VALUES(1,@owner,@revision,@hash);" +
          "DELETE FROM config_backup_device_publication WHERE singleton=1 AND backup_id=@id";
        command.Parameters.AddWithValue("@owner", owner); command.Parameters.AddWithValue("@revision", revision); command.Parameters.AddWithValue("@hash", digest); command.Parameters.AddWithValue("@id", id);
        command.ExecuteNonQuery();
      }
    }


    /// <summary>Stores a portable settings snapshot in the settings/password caller's SQLite transaction.</summary>
    internal static void WriteAutomaticSettingsBackup(SQLiteConnection db, SQLiteTransaction tx, byte[] settingsBytes) {
      if (!HasTable(db, tx, "credential_meta") || !HasConfiguredBackupCustody(db, tx)) return;
      var settings = settingsBytes == null ? SettingsService.UnpersistedBackupSettings() :
        SettingsService.ToBackupSettings(SettingsService.ValidateBackupSettings(JObject.Parse(Encoding.UTF8.GetString(settingsBytes))));
      byte[] cipher = null;
      try {
        using (var key = CredentialVault.ReadConfigurationBackupKey(db, tx))
          cipher = SealBackupFile(key, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"),
            new JObject { ["format"] = 1, ["records"] = new JArray() }, new JArray(), settings);
        SqliteStore.WriteProtectedBlob(db, tx, AutomaticSettingsBackupKey, cipher);
        var written = SqliteStore.ReadProtectedBlob(db, tx, AutomaticSettingsBackupKey);
        Require(written != null && ConfigurationBackupFiles.Digest(written) == ConfigurationBackupFiles.Digest(cipher), "BACKUP_STORAGE_UNAVAILABLE");
      } finally { HostDataProtection.Clear(cipher); }
    }

    /// <summary>Reads the bounded portable record without decrypting or initializing vault custody.</summary>
    internal static byte[] ReadAutomaticSettingsBackup() {
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        var bytes = SqliteStore.ReadProtectedBlob(db, tx, AutomaticSettingsBackupKey);
        Require(bytes == null || bytes.Length <= ConfigurationBackupFiles.MaxBytes, "BACKUP_LIMIT");
        return bytes;
      }
    }

    /// <summary>Enrolls existing password users on startup without requiring a backup directory.</summary>
    internal static void InitializeAutomaticSettingsBackup() {
      if (SettingsService.RecoveryRequired) return;
      using (CredentialVault.AcquireExistingWriteLock()) {
        SqliteStore.ProtectedTransaction((db, tx) => {
          if (SqliteStore.ReadProtectedBlob(db, tx, AutomaticSettingsBackupKey) != null) return false;
          var bytes = ProtectedSettingsStore.ReadTransaction(db, tx);
          try { WriteAutomaticSettingsBackup(db, tx, bytes); }
          finally { HostDataProtection.Clear(bytes); }
          return true;
        });
      }
    }

    /// <summary>Marks a settings revision for backup only when backup custody and a selected directory exist.</summary>
    internal static void MarkMainSettingsBackupPending(SQLiteConnection db, SQLiteTransaction tx, byte[] committedSettingsBytes) {
      if (committedSettingsBytes == null || committedSettingsBytes.Length == 0 || !CanMarkUnifiedBackupPending(db, tx)) return;
      MarkUniqueUnifiedBackupPending(db, tx);
    }

    /// <summary>Marks current configuration dirty when backup custody is rewrapped or enrolled.</summary>
    internal static void MarkUnifiedBackupPending(SQLiteConnection db, SQLiteTransaction tx) {
      if (!CanMarkUnifiedBackupPending(db, tx)) return;
      MarkUniqueUnifiedBackupPending(db, tx);
    }

    /// <summary>Rejects password changes while immutable publication or recovery work owns the previous custody.</summary>
    internal static void RequireMasterPasswordChangeReady(SQLiteConnection db, SQLiteTransaction tx) {
      foreach (var table in new[] { "config_backup_publication", "config_backup_restore_barrier", "config_unified_recovery" }) {
        if (!HasTable(db, tx, table)) continue;
        using (var command = db.CreateCommand()) {
          command.Transaction = tx;
          command.CommandText = "SELECT EXISTS(SELECT 1 FROM " + table + ")";
          Require(Convert.ToInt64(command.ExecuteScalar()) == 0,
            table == "config_backup_publication" ? "BACKUP_PUBLICATION_PENDING" : "BACKUP_RESTORE_PENDING");
        }
      }
    }

    /// <summary>Checks for a selected directory and an existing master-password envelope in the caller transaction.</summary>
    private static bool CanMarkUnifiedBackupPending(SQLiteConnection db, SQLiteTransaction tx) {
      if (db == null || tx == null || !HasTable(db, tx, "config_backup_state") || !HasTable(db, tx, "credential_meta")) return false;
      var directory = ReadBackupDirectory(db, tx);
      if (string.IsNullOrEmpty(directory.Path) || string.IsNullOrEmpty(directory.Identity) || !Uuid(directory.Owner)) return false;

      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "SELECT COUNT(*) FROM credential_meta WHERE name IN ('domain_recovery_salt','domain_recovery_master') " +
          "AND typeof(value)='blob' AND length(value)>0";
        return Convert.ToInt64(command.ExecuteScalar()) == 2;
      }
    }

    /// <summary>Uses a unique marker so equal settings bytes cannot erase a newer pending script change.</summary>
    private static void MarkUniqueUnifiedBackupPending(SQLiteConnection db, SQLiteTransaction tx) {
      var marker = Guid.NewGuid().ToByteArray();
      try { MarkBackupPending(db, tx, ConfigurationBackupFiles.Digest(marker)); }
      finally { HostDataProtection.Clear(marker); }
    }

    /// <summary>Coalesces automatic backup work after a committed settings or custody change.</summary>
    internal static void ScheduleUnifiedBackup() {
      lock (UnifiedBackupScheduleGate) {
        if (unifiedBackupStopped) return;
        if (unifiedBackupRunning) { unifiedBackupScheduled = true; return; }
        ScheduleUnifiedBackupLocked(300);
      }
    }

    /// <summary>Stops the coalesced worker during Host shutdown.</summary>
    internal static void StopUnifiedBackup() {
      lock (UnifiedBackupScheduleGate) {
        unifiedBackupStopped = true;
        unifiedBackupScheduled = false;
        unifiedBackupTimer?.Dispose();
        unifiedBackupTimer = null;
      }
    }

    /// <summary>Arms the single-shot worker timer while its schedule lock is held.</summary>
    private static void ScheduleUnifiedBackupLocked(int delayMilliseconds) {
      if (unifiedBackupStopped) return;
      if (unifiedBackupTimer == null) unifiedBackupTimer = new Timer(RunUnifiedBackup, null, Timeout.Infinite, Timeout.Infinite);
      unifiedBackupTimer.Change(delayMilliseconds, Timeout.Infinite);
    }

    /// <summary>Runs one coalesced publication attempt and schedules bounded retries when appropriate.</summary>
    private static void RunUnifiedBackup(object ignored) {
      lock (UnifiedBackupScheduleGate) {
        if (unifiedBackupStopped || unifiedBackupRunning) return;
        unifiedBackupRunning = true;
        unifiedBackupScheduled = false;
        Monitor.PulseAll(UnifiedBackupScheduleGate);
      }

      var retry = false;
      try {
        retry = PublishUnifiedBackup();
        Volatile.Write(ref unifiedBackupFailure, null);
        unifiedBackupFailures = 0;
      } catch (Exception error) {
        Volatile.Write(ref unifiedBackupFailure, BackupFailureCode(error));
        retry = !string.Equals(unifiedBackupFailure, "BACKUP_NOT_CONFIGURED", StringComparison.Ordinal) &&
          !string.Equals(unifiedBackupFailure, "BACKUP_CUSTODY_INVALID", StringComparison.Ordinal) &&
          !string.Equals(unifiedBackupFailure, "BACKUP_RESTORE_PENDING", StringComparison.Ordinal) &&
          !string.Equals(unifiedBackupFailure, "IDENTITY_SCAN_INCOMPLETE", StringComparison.Ordinal) &&
          !string.Equals(unifiedBackupFailure, "TRUST_REVIEW_PENDING", StringComparison.Ordinal);
      }

      lock (UnifiedBackupScheduleGate) {
        unifiedBackupRunning = false;
        if (!unifiedBackupStopped) {
          if (unifiedBackupScheduled) ScheduleUnifiedBackupLocked(300);
          else if (retry) {
            unifiedBackupFailures = Math.Min(unifiedBackupFailures + 1, 9);
            var delay = Math.Min(300000, 1000 * (1 << Math.Min(unifiedBackupFailures, 8)));
            ScheduleUnifiedBackupLocked(delay);
          }
        }
        Monitor.PulseAll(UnifiedBackupScheduleGate);
      }
    }

    /// <summary>Publishes synchronously and verifies the selected directory has a completed current snapshot.</summary>
    internal static void PublishUnifiedBackupNow() {
      lock (UnifiedBackupScheduleGate) {
        if (unifiedBackupStopped) throw new InvalidOperationException("BACKUP_PUBLISHER_STOPPED");
        while (unifiedBackupRunning) Monitor.Wait(UnifiedBackupScheduleGate);
        if (unifiedBackupStopped) throw new InvalidOperationException("BACKUP_PUBLISHER_STOPPED");
        unifiedBackupRunning = true;
        unifiedBackupScheduled = false;
        unifiedBackupTimer?.Change(Timeout.Infinite, Timeout.Infinite);
      }

      var completed = false;
      try {
        RequireUnifiedBackupReady();
        for (var attempt = 0; attempt < 3; attempt++) if (!PublishUnifiedBackup()) break;
        if (!HasPublishedUnifiedBackup())
          throw new BridgeException(HasPendingUnifiedBackup() ? "BACKUP_STATE_CHANGED" : "BACKUP_NOT_CONFIGURED");
        Volatile.Write(ref unifiedBackupFailure, null);
        unifiedBackupFailures = 0;
        completed = true;
      } catch (Exception error) {
        Volatile.Write(ref unifiedBackupFailure, BackupFailureCode(error));
        throw new InvalidOperationException("BACKUP_PUBLICATION_INCOMPLETE: " + unifiedBackupFailure);
      } finally {
        lock (UnifiedBackupScheduleGate) {
          unifiedBackupRunning = false;
          if (!unifiedBackupStopped) {
            if (unifiedBackupScheduled) ScheduleUnifiedBackupLocked(300);
            else if (!completed && !string.Equals(unifiedBackupFailure, "BACKUP_NOT_CONFIGURED", StringComparison.Ordinal) &&
                !string.Equals(unifiedBackupFailure, "BACKUP_RESTORE_PENDING", StringComparison.Ordinal)) {
              unifiedBackupFailures = Math.Min(unifiedBackupFailures + 1, 9);
              ScheduleUnifiedBackupLocked(Math.Min(300000, 1000 * (1 << Math.Min(unifiedBackupFailures, 8))));
            }
          }
          Monitor.PulseAll(UnifiedBackupScheduleGate);
        }
      }
    }

    /// <summary>Checks ready local backup custody without prompting or initializing storage.</summary>
    private static void RequireUnifiedBackupReady() {
      lock (Gate) using (CredentialVault.AcquireExistingWriteLock()) {
        RequireNoPendingRestore(null);
        Require(!HasPendingUnifiedRecovery(), "BACKUP_RESTORE_PENDING");
        using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
          var directory = ReadBackupDirectory(db, tx);
          Require(directory.Path != null && directory.Identity != null && Uuid(directory.Owner) && HasConfiguredBackupCustody(db, tx), "BACKUP_NOT_CONFIGURED");
        }
      }
    }

    /// <summary>Owns a transient plaintext snapshot and the sealed journal payload.</summary>
    private sealed class UnifiedBackupSnapshot : IDisposable {
      internal BackupDirectory Destination;
      internal string Pending, Snapshot, BackupId;
      internal JObject Document, Settings;
      internal JArray Secrets;
      internal byte[] Ciphertext;

      /// <summary>Clears retained secret strings and ciphertext buffers owned by the snapshot.</summary>
      public void Dispose() {
        HostDataProtection.Clear(Ciphertext); Ciphertext = null;
        if (Secrets != null) foreach (JObject secret in Secrets.OfType<JObject>()) secret.Remove("value");
        Secrets?.Clear(); Secrets = null;
        Document = null; Settings = null;
      }
    }

    /// <summary>Publishes one immutable snapshot and reports whether a newer pending snapshot remains.</summary>
    private static bool PublishUnifiedBackup() {
      var pending = false;
      var completed = false;
      var change = Interlocked.Read(ref apiDeviceBackupChanges);
      // Nonblocking acquisition avoids waiting on a native confirmation or another publisher's lock chain.
      ApiDeviceGrantLedger.Shared.WithBackupSnapshot(devices => {
        lock (Gate) using (CredentialVault.AcquireExistingWriteLock()) {
          InitializeAutomaticSettingsBackup();
          ReconcileBackupPublication(() => { });
          Require(!HasPendingUnifiedRecovery(), "BACKUP_RESTORE_PENDING");
          if (!EnsureApiDevicesBackupPending(devices)) { completed = true; return; }
          using (var snapshot = CaptureUnifiedBackup(devices)) {
            Require(snapshot != null, "BACKUP_STATE_CHANGED");
            JournalBackupPublication(snapshot.Destination, snapshot.BackupId, snapshot.Snapshot, snapshot.Ciphertext, devices);
          }
          ReconcileBackupPublication(() => { });
          pending = HasPendingUnifiedBackup();
          using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
            var destination = ReadBackupDirectory(db, tx);
            completed = !pending && ReadApiDevicesBackupDigest(db, tx, destination.Owner) == ApiDevicesBackupDigest(devices);
          }
          try {
            BackupDirectory destination;
            using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) destination = ReadBackupDirectory(db, tx);
            if (destination.Path != null) using (var directory = new ConfigurationBackupFiles.DirectoryLease(destination.Path, destination.Identity))
              RotateOwnBackups(directory, destination.Owner, 10);
          } catch { /* The verified immutable backup is already published. */ }
        }
      });
      if (completed) Interlocked.Exchange(ref apiDeviceBackupPublished, change);
      return pending || !completed || ApiDeviceBackupPending;
    }

    /// <summary>Captures only a configured, unlocked unified backup while the publisher locks are held.</summary>
    private static UnifiedBackupSnapshot CaptureUnifiedBackup(JObject apiDevices) {
      RequireNoPendingIdentity();
      RequireNoPendingRestore(null);
      if (HasPendingUnifiedRecovery()) return null;
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        var capturedDevices = ApiDeviceGrantLedger.Shared.CaptureBackup(db, tx);
        Require(JToken.DeepEquals(capturedDevices, apiDevices), "BACKUP_STATE_CHANGED");
        apiDevices = capturedDevices;
        var destination = ReadBackupDirectory(db, tx);
        if (destination.Path == null || destination.Pending == null) return null;
        if (!HasTable(db, tx, "credential_meta")) return null;
        if (!HasConfiguredBackupCustody(db, tx)) return null;

        byte[] settingsBytes = null;
        try {
          settingsBytes = ProtectedSettingsStore.ReadTransaction(db, tx);
          var settings = settingsBytes == null ? SettingsService.UnpersistedBackupSettings() :
            SettingsService.ToBackupSettings(JObject.Parse(Encoding.UTF8.GetString(settingsBytes)).ToObject<SettingsModel>());
          Require(settings != null, "BACKUP_SETTINGS_INVALID");
          SettingsService.ValidateBackupSettings(settings);

          var protectedDigest = ConfigurationProtectedDigest.Read(db, tx);
          LicenseRuntime.VerifyScriptTrust(db, tx, protectedDigest.TrustedSetHash);
          var rows = ReadRows(db, tx);
          var yaml = ReadYaml(db, tx);
          var retained = ReadBackupRetained(db, tx);
          var targets = AugmentBackupTargets(db, tx, new JArray());
          var document = CreateUnifiedBackupDocument(rows, yaml, retained, targets);
          var secrets = ReadBackupSecrets(db, tx, targets, document);
          var apiIdentity = ReadApiIdentity(db, tx);
          var apiTlsState = ReadApiTlsTrust(db, tx);
          UnifiedBackupSnapshot backup = null;
          try {
            using (var key = CredentialVault.ReadConfigurationBackupKey(db, tx)) {
              byte[] snapshotBytes = null;
              try {
                snapshotBytes = Encoding.UTF8.GetBytes(new JObject {
                  ["settings"] = settings.DeepClone(), ["document"] = document.DeepClone(), ["secrets"] = secrets.DeepClone(), ["apiIdentity"] = apiIdentity?.DeepClone(), ["apiTlsState"] = apiTlsState?.DeepClone(), ["apiDevices"] = apiDevices.DeepClone()
                }.ToString(Formatting.None));
                backup = new UnifiedBackupSnapshot {
                  Destination = destination, Pending = destination.Pending,
                  Snapshot = ConfigurationBackupFiles.Digest(snapshotBytes), BackupId = Guid.NewGuid().ToString("D"),
                  Document = document, Settings = settings, Secrets = secrets
                };
                backup.Ciphertext = SealBackupFile(key, destination.Owner, backup.BackupId, document, secrets, settings, apiIdentity, apiTlsState, apiDevices);
                Require(backup.Ciphertext.Length <= ConfigurationBackupFiles.MaxBytes, "BACKUP_LIMIT");
                return backup;
              } finally { HostDataProtection.Clear(snapshotBytes); }
            }
          } catch {
            backup?.Dispose();
            backup = null;
            throw;
          } finally {
            apiIdentity?.Remove("pfx");
            if (backup == null) {
              foreach (JObject secret in secrets.OfType<JObject>()) secret.Remove("value");
              secrets.Clear();
            }
          }
        } finally { HostDataProtection.Clear(settingsBytes); }
      }
    }

    /// <summary>Checks for complete configured local custody metadata without attempting recovery.</summary>
    private static bool HasConfiguredBackupCustody(SQLiteConnection db, SQLiteTransaction tx) {
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "SELECT COUNT(*) FROM credential_meta WHERE name IN " +
          "('domain_recovery_salt','domain_recovery_master','config_backup_format','config_backup_id','config_backup_salt','config_backup_wrapped','config_backup_local') " +
          "AND typeof(value)='blob' AND length(value)>0";
        return Convert.ToInt64(command.ExecuteScalar()) == 7;
      }
    }

    /// <summary>Checks whether a settings or script change left an automatic snapshot pending.</summary>
    private static bool HasPendingUnifiedBackup() {
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db))
        return ReadBackupDirectory(db, tx).Pending != null;
    }

    /// <summary>Confirms publication acknowledgement cleared pending state for the selected directory.</summary>
    private static bool HasPublishedUnifiedBackup() {
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        var state = ReadBackupDirectory(db, tx);
        return state.Path != null && state.Last != null && state.Pending == null && !ApiDeviceBackupPending;
      }
    }

    /// <summary>Builds bounded records from committed rows and verified secret-scope targets.</summary>
    private static JObject CreateUnifiedBackupDocument(JArray rows, JArray yaml, JArray retained, JArray targets) {
      var targetFields = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
      foreach (JObject target in targets.OfType<JObject>())
        targetFields[BackupIdentity(target)] = new HashSet<string>(((JArray)target["fields"]).Select(field => (string)field), StringComparer.Ordinal);
      var records = new Dictionary<string, JObject>(StringComparer.Ordinal);
      foreach (JObject record in retained.OfType<JObject>()) records[BackupIdentity(record)] = (JObject)record.DeepClone();

      foreach (JObject row in rows.OfType<JObject>()) {
        var identity = BackupIdentity(row);
        var old = row["backupMetadata"] as JObject;
        var types = (JObject)(old?["types"]?.DeepClone() ?? new JObject());
        var inactive = (JObject)(old?["inactiveFields"]?.DeepClone() ?? new JObject());
        var metadata = old?["inactiveSince"]?.DeepClone() ?? JValue.CreateNull();
        var scoped = targetFields.TryGetValue(identity, out var scopedFields) ? scopedFields : new HashSet<string>(StringComparer.Ordinal);
        var values = (JObject)row["values"].DeepClone();
        var rowYaml = new JObject();
        foreach (JObject item in yaml.OfType<JObject>().Where(item => (string)item["id"] == (string)row["id"]))
          rowYaml[(string)item["field"]] = item["text"].DeepClone();

        foreach (var value in values.Properties()) if (types[value.Name] == null) types[value.Name] = "unknown";
        foreach (var value in rowYaml.Properties()) if (types[value.Name] == null) types[value.Name] = "unknown";
        foreach (var field in scoped) {
          Require(types[field] == null || (string)types[field] == "password", "BACKUP_SCOPE_TYPE_CONFLICT");
          Require(values[field] == null && rowYaml[field] == null, "BACKUP_SECRET_IN_ORDINARY_VALUES");
          types[field] = "password";
        }
        foreach (var type in types.Properties()) if ((string)type.Value == "password" && !scoped.Contains(type.Name))
          Require(values[type.Name] == null && rowYaml[type.Name] == null, "BACKUP_SCOPE_UNVERIFIED");

        foreach (var type in types.Properties().Where(property => (string)property.Value == "password").ToArray()) {
          values.Remove(type.Name);
          rowYaml.Remove(type.Name);
        }
        var choice = row["choice"] as JObject;
        var enabledPreference = choice?["enabledPreference"]?.DeepClone() ?? new JValue((string)row["state"] == "enabled");
        records[identity] = new JObject {
          ["id"] = row["id"].DeepClone(), ["libraryId"] = row["libraryId"].DeepClone(), ["relativePath"] = row["relativePath"].DeepClone(),
          ["enabledPreference"] = enabledPreference,
          ["configuration"] = new JObject {
            ["values"] = values, ["aliases"] = row["aliases"].DeepClone(), ["yaml"] = rowYaml,
            ["types"] = types, ["inactiveFields"] = inactive
          }, ["inactiveSince"] = metadata
        };
      }
      return ValidateBackupDocument(new JObject { ["format"] = 1, ["records"] = new JArray(records.Values.OrderBy(BackupIdentity, StringComparer.Ordinal)) });
    }

    /// <summary>Maps failures to fixed non-sensitive status codes.</summary>
    private static string BackupFailureCode(Exception error) {
      if (error is BridgeException bridge) return new[] {
        "BACKUP_RESTORE_RECOVERY_REQUIRED", "BACKUP_RESTORE_PENDING", "BACKUP_DATA_INVALID", "BACKUP_CUSTODY_INVALID",
        "BACKUP_STORAGE_UNAVAILABLE", "BACKUP_PUBLISH_FAILED", "BACKUP_STATE_CHANGED", "BACKUP_NOT_CONFIGURED",
        "IDENTITY_SCAN_INCOMPLETE", "TRUST_REVIEW_PENDING", "COMMIT_OUTCOME_UNKNOWN", "BACKUP_WRITE_FAILED",
        "BACKUP_INVALID", "BACKUP_RECONCILE_FAILED", "BACKUP_UNLOCK_REQUIRED", "BACKUP_SETUP_REQUIRED", "REVISION_CONFLICT"
      }.Contains(bridge.Code, StringComparer.Ordinal) ? bridge.Code : "BACKUP_PUBLISH_FAILED";
      if (error is InvalidDataException) return "BACKUP_DATA_INVALID";
      if (error is UnauthorizedAccessException || error is System.IO.IOException) return "BACKUP_STORAGE_UNAVAILABLE";
      if (error is InvalidOperationException) {
        var message = error.Message ?? "";
        if (message == "BACKUP_DEVICES_BUSY") return "BACKUP_STATE_CHANGED";
        if (message == "BACKUP_RESTORE_PENDING" || message == "IDENTITY_SCAN_INCOMPLETE" || message == "TRUST_REVIEW_PENDING") return message;
        if (message.IndexOf("backup", StringComparison.OrdinalIgnoreCase) >= 0) return "BACKUP_CUSTODY_INVALID";
      }
      return "BACKUP_PUBLISH_FAILED";
    }
  }
}
