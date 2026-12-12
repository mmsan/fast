using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using fast.controls;
using fast.tools;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Guid = System.Guid;

namespace fast {
  internal static partial class ConfigurationRuntimeBridge {
    private static readonly byte[] UnifiedRecoveryPurpose = Encoding.UTF8.GetBytes("FastGoTo.UnifiedRecovery.Pending.v1");

    /// <summary>Holds one locally sealed, explicitly confirmed continuation without retaining its password.</summary>
    internal sealed class UnifiedRecoveryPending {
      internal string Id, Hash;
      internal JObject Payload;
    }

    /// <summary>Detects pending recovery without decrypting user data or initializing a vault.</summary>
    internal static bool HasPendingUnifiedRecovery() {
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        if (!HasTable(db, tx, "config_unified_recovery")) return false;
        using (var command = db.CreateCommand()) {
          command.Transaction = tx;
          command.CommandText = "SELECT COUNT(*) FROM config_unified_recovery";
          var count = Convert.ToInt64(command.ExecuteScalar());
          Require(count <= 1, "BACKUP_RESTORE_RECOVERY_REQUIRED");
          return count == 1;
        }
      }
    }

    /// <summary>Seals the authenticated selected payload for this Windows user; no password or backup root key is saved.</summary>
    internal static byte[] SealUnifiedRecovery(JObject payload, string id) {
      byte[] plain = null;
      try {
        Require(Uuid(id), "BACKUP_INVALID");
        var continuation = new JObject { ["document"] = payload["document"].DeepClone(), ["secrets"] = payload["secrets"].DeepClone() };
        if (payload.Property("mainSettings") != null) continuation["mainSettings"] = payload["mainSettings"].DeepClone();
        if (payload.Property("apiDevices") != null) {
          ApiDeviceGrantLedger.ValidateBackup(payload["apiDevices"] as JObject);
          continuation["apiDevices"] = payload["apiDevices"].DeepClone();
        }
        plain = Encoding.UTF8.GetBytes(new JObject { ["id"] = id, ["payload"] = continuation }.ToString(Formatting.None));
        Require(plain.Length <= ConfigurationBackupFiles.MaxBytes, "BACKUP_LIMIT");
        return ProtectedData.Protect(plain, UnifiedRecoveryPurpose, DataProtectionScope.CurrentUser);
      } finally { HostDataProtection.Clear(plain); }
    }

    /// <summary>Stages continuation in the same transaction as restored main settings.</summary>
    internal static void WriteUnifiedRecovery(SQLiteConnection db, SQLiteTransaction tx, string id, byte[] cipher, bool replaceUnreadable = false) {
      Require(Uuid(id) && cipher != null && cipher.Length <= ConfigurationBackupFiles.MaxBytes + 4096, "BACKUP_INVALID");
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "CREATE TABLE IF NOT EXISTS config_unified_recovery(singleton INTEGER PRIMARY KEY CHECK(singleton=1),id TEXT NOT NULL,cipher BLOB NOT NULL);";
        command.ExecuteNonQuery();
        if (replaceUnreadable) {
          command.CommandText = "CREATE TABLE IF NOT EXISTS config_unified_recovery_archive(id TEXT PRIMARY KEY,cipher BLOB NOT NULL);SELECT COUNT(*) FROM config_unified_recovery_archive";
          Require(Convert.ToInt64(command.ExecuteScalar()) < 16, "BACKUP_RESTORE_RECOVERY_REQUIRED");
          command.CommandText = "INSERT INTO config_unified_recovery_archive(id,cipher) SELECT id,cipher FROM config_unified_recovery WHERE singleton=1;DELETE FROM config_unified_recovery WHERE singleton=1";
          command.ExecuteNonQuery();
        }
        command.CommandText = "INSERT INTO config_unified_recovery(singleton,id,cipher) VALUES(1,@id,@cipher)";
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.Add("@cipher", System.Data.DbType.Binary).Value = cipher;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT cipher FROM config_unified_recovery WHERE singleton=1 AND id=@id";
        var written = command.ExecuteScalar() as byte[];
        Require(written != null && ConfigurationBackupFiles.Digest(written) == ConfigurationBackupFiles.Digest(cipher), "BACKUP_RESTORE_RECOVERY_REQUIRED");
      }
    }

    /// <summary>Authenticates staged recovery before allowing the existing script preview path to use it.</summary>
    internal static UnifiedRecoveryPending ReadPendingUnifiedRecovery() {
      byte[] cipher = null, plain = null;
      try {
        string id;
        using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
          if (!HasTable(db, tx, "config_unified_recovery")) return null;
          using (var command = db.CreateCommand()) {
            command.Transaction = tx;
            command.CommandText = "SELECT id,length(cipher),cipher FROM config_unified_recovery WHERE singleton=1";
            using (var reader = command.ExecuteReader()) {
              if (!reader.Read()) return null;
              id = reader.GetString(0);
              Require(Uuid(id) && reader.GetInt64(1) > 0 && reader.GetInt64(1) <= ConfigurationBackupFiles.MaxBytes + 4096, "BACKUP_RESTORE_RECOVERY_REQUIRED");
              cipher = (byte[])reader[2];
            }
          }
        }
        plain = ProtectedData.Unprotect(cipher, UnifiedRecoveryPurpose, DataProtectionScope.CurrentUser);
        var record = Parse(new UTF8Encoding(false, true).GetString(plain), ConfigurationBackupFiles.MaxBytes);
        Shape(record, "id", "payload");
        Require((string)record["id"] == id && record["payload"] is JObject, "BACKUP_RESTORE_RECOVERY_REQUIRED");
        var payload = (JObject)record["payload"];
        if (payload.Property("apiDevices") == null) Shape(payload, "document", "secrets", "mainSettings");
        else { Shape(payload, "document", "secrets", "mainSettings", "apiDevices"); ApiDeviceGrantLedger.ValidateBackup(payload["apiDevices"] as JObject); }
        ValidateBackupDocument(payload["document"]);
        ValidateBackupSecretPayload((JObject)payload["document"], payload["secrets"]);
        if (payload["mainSettings"] != null) SettingsService.ValidateBackupSettings(payload["mainSettings"] as JObject);
        return new UnifiedRecoveryPending { Id = id, Hash = ConfigurationBackupFiles.Digest(cipher), Payload = payload };
      } finally { HostDataProtection.Clear(cipher); HostDataProtection.Clear(plain); }
    }

    /// <summary>Checks exact continuation identity without exposing or decrypting its stored payload.</summary>
    private static void VerifyPendingUnifiedRecovery(string id, string hash) {
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        using (var command = db.CreateCommand()) {
          command.Transaction = tx;
          command.CommandText = "SELECT cipher FROM config_unified_recovery WHERE singleton=1 AND id=@id";
          command.Parameters.AddWithValue("@id", id);
          var cipher = command.ExecuteScalar() as byte[];
          Require(cipher != null && ConfigurationBackupFiles.Digest(cipher) == hash, "BACKUP_PREVIEW_EXPIRED");
        }
      }
    }

    /// <summary>Removes only the exact confirmed continuation, atomically with the script restore receipt.</summary>
    private static void CompleteUnifiedRecovery(SQLiteConnection db, SQLiteTransaction tx, BackupRestorePlan plan) {
      if (plan?.UnifiedId == null) return;
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "DELETE FROM config_unified_recovery WHERE singleton=1 AND id=@id";
        command.Parameters.AddWithValue("@id", plan.UnifiedId);
        Require(command.ExecuteNonQuery() == 1, "BACKUP_PREVIEW_EXPIRED");
      }
    }

    /// <summary>Prevents native recovery from replacing an unresolved script commit.</summary>
    internal static void RequireUnifiedRecoveryAvailable() {
      lock (Gate) RequireNoPendingRestore(null);
    }

    // A rejected portable copy may be replaced by an explicitly selected file, never by unverified plaintext.
    internal static bool IsInvalidAutomaticSettingsBackup(Exception error) => error is InvalidDataException ||
      error is BridgeException rejection && (rejection.Code == "BACKUP_INVALID" || rejection.Code == "BACKUP_LIMIT" ||
        rejection.Code == "BACKUP_FORMAT_INVALID" || rejection.Code == "BACKUP_FORMAT_UNSUPPORTED");

    /// <summary>Keeps native recovery writes in the bridge, vault and protected-store lock order.</summary>
    internal static void WithUnifiedRecoveryWrite(Action action) {
      lock (Gate) using (CredentialVault.AcquireExistingWriteLock()) {
        RequireNoPendingRestore(null);
        action();
      }
    }

    /// <summary>Consumes only a native-discovered path; browser callers cannot choose a filesystem location.</summary>
    internal static (string Path, string DirectoryIdentity) TakeUnifiedRecoveryPath() {
      lock (Gate) {
        var path = NativeRecoveryBackupPath;
        var identity = NativeRecoveryBackupIdentity;
        NativeRecoveryBackupPath = NativeRecoveryBackupIdentity = null;
        return (path, identity);
      }
    }

    /// <summary>Chooses one local backup directory and requests an initial snapshot without Node.</summary>
    internal static void ConfigureUnifiedBackupDirectory(string path) {
      lock (Gate) {
        RequireNoPendingRestore(null);
        using (var directory = new ConfigurationBackupFiles.DirectoryLease(path)) using (var db = OpenExisting(false))
#pragma warning disable 618
        using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
          Require(!HasTable(db, tx, "config_backup_publication") || !HasPendingPublication(db, tx), "BACKUP_PUBLICATION_PENDING");
          using (var command = db.CreateCommand()) {
            command.Transaction = tx;
            command.CommandText = BackupStateSchema;
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO config_backup_state(singleton,directory,directory_identity,owner_id,pending_snapshot) VALUES(1,@path,@identity,@owner,'selected') ON CONFLICT(singleton) DO UPDATE SET directory=excluded.directory,directory_identity=excluded.directory_identity,owner_id=CASE WHEN directory=excluded.directory AND directory_identity=excluded.directory_identity THEN owner_id ELSE excluded.owner_id END,pending_snapshot='selected',last_snapshot=NULL";
            command.Parameters.AddWithValue("@path", directory.Path);
            command.Parameters.AddWithValue("@identity", directory.Identity);
            command.Parameters.AddWithValue("@owner", Guid.NewGuid().ToString("D"));
            command.ExecuteNonQuery();
          }
          directory.Revalidate();
          tx.Commit();
        }
      }
      ScheduleUnifiedBackup();
    }
  }

  /// <summary>Provides the same password-once recovery flow before or after the script runtime is available.</summary>
  internal static class UnifiedConfigurationRecovery {
    private static readonly object RecoveryGate = new object();
    private static bool active;

    /// <summary>Enrolls older password-only databases once without introducing a separate backup setup.</summary>
    internal static void EnsureAutomaticSettingsBackup() {
      if (SettingsService.RecoveryRequired || CredentialVault.InspectConfigurationBackupCustody() != "unlock-required") return;
      var accepted = false;
      F.RunUI(() => accepted = RecoveryPasswordDialog.ShowAutomaticSettingsRecovery(null,
        password => CredentialVault.UnlockConfigurationBackup(password, () => { }), CancellationToken.None, enrolling: true));
      if (accepted) ConfigurationRuntimeBridge.ScheduleUnifiedBackup();
    }

    /// <summary>Restores the database snapshot with one native password entry and preserves the old protected records.</summary>
    private static bool? RestoreAutomaticSettings(Window owner, Action assert, CancellationToken cancellation,
      Action mainSettingsRestored, Action<Action> write) {
      if (!SettingsService.RecoveryRequired) return null;
      byte[] bytes;
      try { bytes = ConfigurationRuntimeBridge.ReadAutomaticSettingsBackup(); }
      catch (Exception error) when (ConfigurationRuntimeBridge.IsInvalidAutomaticSettingsBackup(error)) { return null; }
      if (bytes == null) return null;
      try {
        (SettingsModel Old, SettingsModel Next) committed = default;
        JObject localPayload;
        try { localPayload = ConfigurationRuntimeBridge.ReadUnifiedBackupFile(bytes, null); }
        catch (Exception error) when (ConfigurationRuntimeBridge.IsInvalidAutomaticSettingsBackup(error)) { return null; }
        var chooseFile = false;
        Action<SecureString> restore = password => {
          assert?.Invoke(); cancellation.ThrowIfCancellationRequested();
          var payload = localPayload ?? ConfigurationRuntimeBridge.ReadUnifiedBackupFile(bytes, password);
          if (((JArray)payload["document"]["records"]).Count != 0 || ((JArray)payload["secrets"]).Count != 0)
            throw new InvalidDataException("Invalid settings recovery record.");
          var settings = SettingsService.ValidateBackupSettings(payload["mainSettings"] as JObject);
          var current = SettingsService.CreateDraft();
          SettingsService.RemapUnavailablePortablePaths(settings, current);
          var ready = false;
          F.RunUI(() => ready = JapaneseSearchManager.EnsureLocale(settings.Locale, owner));
          if (!ready) throw new InvalidOperationException("Settings locale is unavailable.");
          write(() => {
            assert?.Invoke(); cancellation.ThrowIfCancellationRequested();
            if (!SettingsService.RecoveryRequired) throw new InvalidOperationException("Settings recovery state changed.");
            if (CredentialVault.InspectConfigurationBackupCustody() == "recovery-required")
              CredentialVault.RecoverScriptConfiguration(password);
            else if (CredentialVault.InspectConfigurationBackupCustody() == "unlock-required")
              CredentialVault.UnlockConfigurationBackup(password, () => assert?.Invoke());
            settings.Revision = current.Revision;
            committed = SettingsService.CommitUnifiedRecovery(settings, (db, tx) => {
              assert?.Invoke(); cancellation.ThrowIfCancellationRequested();
              var existing = SqliteStore.ReadProtectedBlob(db, tx, ConfigurationRuntimeBridge.AutomaticSettingsBackupKey);
              if (existing == null || ConfigurationBackupFiles.Digest(existing) != ConfigurationBackupFiles.Digest(bytes))
                throw new InvalidOperationException("Settings recovery record changed.");
            });
          });
        };
        var accepted = localPayload != null;
        if (accepted) restore(null);
        else F.RunUI(() => accepted = RecoveryPasswordDialog.ShowAutomaticSettingsRecovery(owner, restore,
          cancellation, selectBackup: () => chooseFile = true));
        if (chooseFile) return null;
        if (!accepted) return false;
        mainSettingsRestored?.Invoke();
        System.Collections.Generic.List<string> effects = null;
        F.RunUI(() => effects = Settings.Activate(committed.Old, committed.Next));
        if (effects.Contains("nodejs_restart") || effects.Contains("python_restart")) F.RunUI(() => {
          if (ConfirmDialog.Show(owner, I18n.T("Backup and recovery"),
            I18n.T("Main settings are restored. Restart now to continue script recovery without entering the password again?"), I18n.T("Restart"), I18n.T("Later"))) F.Restart();
        });
        return true;
      } finally { HostDataProtection.Clear(bytes); }
    }

    /// <summary>Starts native recovery from a settings, script configuration, or startup entry.</summary>
    internal static void Start(Window owner = null, Action refreshed = null, string selectedPath = null) {
      Task.Run(() => {
        try {
          if (Prepare(owner, selectedPath: selectedPath) && ConfigurationRuntimeBridge.HasPendingUnifiedRecovery() && !ConfigurationRuntimeEffects.Open())
            F.RunUI(() => MessageBox.Show(owner, I18n.T("Restore or select your script application folder first, then restart the application if requested and open script backups."),
              I18n.T("Backup and recovery"), MessageBoxButton.OK, MessageBoxImage.Information));
        } catch {
          F.RunUI(() => MessageBox.Show(owner, I18n.T("Recovery did not complete. The backup is unchanged. Reopen Backup and recovery to continue."),
            I18n.T("Backup and recovery"), MessageBoxButton.OK, MessageBoxImage.Warning));
        } finally { if (refreshed != null) F.RunUI(refreshed); }
      });
    }

    /// <summary>Authenticates once, commits main settings, and seals scripts for their normal validated restore.</summary>
    internal static bool Prepare(Window owner = null, Action assert = null, CancellationToken cancellation = default(CancellationToken),
      Action mainSettingsRestored = null, Action<Action> authorizeWrite = null, string selectedPath = null) {
      lock (RecoveryGate) {
        if (active) return false;
        active = true;
      }
      JObject payload = null;
      SecureString passwordCopy = null;
      byte[] staged = null;
      var write = authorizeWrite ?? ConfigurationRuntimeBridge.WithUnifiedRecoveryWrite;
      try {
        assert?.Invoke(); cancellation.ThrowIfCancellationRequested();
        ConfigurationRuntimeBridge.RequireUnifiedRecoveryAvailable();
        var replaceUnreadable = false;
        if (ConfigurationRuntimeBridge.HasPendingUnifiedRecovery()) {
          try {
            var pending = ConfigurationRuntimeBridge.ReadPendingUnifiedRecovery();
            if (pending != null) {
              ((JArray)pending.Payload["secrets"]).Clear();
              return true;
            }
          } catch (CryptographicException) { replaceUnreadable = true; }
        }
        if (!replaceUnreadable && selectedPath == null) {
          var automatic = RestoreAutomaticSettings(owner, assert, cancellation, mainSettingsRestored, write);
          if (automatic.HasValue) return automatic.Value;
        }
        var discovered = selectedPath == null ? ConfigurationRuntimeBridge.TakeUnifiedRecoveryPath() : (Path: selectedPath, DirectoryIdentity: (string)null);
        var path = discovered.Path;
        if (path == null) F.RunUI(() => path = NativePathPicker.PickFile(owner, I18n.T("Backup and recovery"),
          "FastGoTo backups|*.fgbackup;*.fastsettings|FastGoTo encrypted backup|*.fgbackup|Settings|*.fastsettings"));
        assert?.Invoke(); cancellation.ThrowIfCancellationRequested();
        if (path == null) return false;
        SettingsModel settings;
        if (string.Equals(Path.GetExtension(path), ".fastsettings", StringComparison.OrdinalIgnoreCase)) {
          settings = null;
          if (SettingsService.IsEncryptedPortable(path)) {
            var accepted = false;
            F.RunUI(() => accepted = RecoveryPasswordDialog.ShowPassword(owner, I18n.T("Unlock settings file"),
              I18n.T("Enter the migration password used when exporting this file."), I18n.T("Import"),
              password => settings = SettingsService.ImportPortable(path, password)));
            if (!accepted) return false;
          } else settings = SettingsService.ImportPortable(path);
        } else {
          using (var file = new ConfigurationBackupFiles.FileLease(path)) {
            if (discovered.DirectoryIdentity != null && file.Directory.Identity != discovered.DirectoryIdentity)
              throw new InvalidDataException("Backup directory changed.");
            payload = ConfigurationRuntimeBridge.ReadUnifiedBackupFile(file.Bytes, null);
            if (payload == null) {
              var accepted = false;
              F.RunUI(() => accepted = RecoveryPasswordDialog.ShowBackupMasterPassword(owner, true, password => {
                assert?.Invoke(); cancellation.ThrowIfCancellationRequested();
                payload = ConfigurationRuntimeBridge.ReadUnifiedBackupFile(file.Bytes, password);
                passwordCopy = password.Copy();
              }, cancellation));
              if (!accepted) return false;
            }
            file.Revalidate();
          }
          settings = payload["mainSettings"] is JObject main ? SettingsService.ValidateBackupSettings(main) : null;
        }
        if (payload?["apiDevices"] is JObject deviceBackup) {
          ApiDeviceGrantLedger.ValidateBackup(deviceBackup);
          ConfigurationRuntimeBridge.RequireApiDeviceRecoveryTarget();
          var localDevices = ApiDeviceGrantLedger.Shared.CaptureBackup();
          if ((long)localDevices["revision"] != 0 || ((JArray)localDevices["devices"]).Count != 0)
            throw new InvalidOperationException("API_DEVICE_RESTORE_LOCAL_STATE_PRESENT");
        }
        var current = SettingsService.CreateDraft();
        var replaced = settings == null ? null : SettingsService.RemapUnavailablePortablePaths(settings, current);
        var prompt = I18n.T("Restore the main settings and script configuration contained in this backup? Script source files and licensing are not replaced. The recovery password is entered only once.");
        if (payload?["apiDevices"] is JObject) prompt += "\n\n" +
          I18n.T("Device authorizations in this backup will also be restored. All restored devices start paused; review each device and its APIs before explicitly resuming access. Existing local device state will not be overwritten.");
        if (settings == null) prompt += "\n\n" + I18n.T("This older backup contains script configuration only; current main settings will be kept.");
        if (payload == null) prompt += "\n\n" + I18n.T("This settings file contains main settings only; script configuration will be kept.");
        if (replaced?.Count > 0) prompt += "\n\n" + I18n.T("Unavailable folders will use valid current folders or be left empty. Select new folders after recovery.") +
          "\n" + string.Join("\n", replaced.Values);
        var confirmed = false;
        F.RunUI(() => confirmed = ConfirmDialog.Show(owner, I18n.T("Backup and recovery"), prompt, I18n.T("Recover"), I18n.T("Cancel")));
        if (!confirmed) return false;
        assert?.Invoke(); cancellation.ThrowIfCancellationRequested();
        if (settings != null) {
          var ready = false;
          F.RunUI(() => ready = JapaneseSearchManager.EnsureLocale(settings.Locale, owner));
          if (!ready) return false;
        }
        if (payload != null) write(() => {
          if (CredentialVault.InspectConfigurationBackupCustody() == "recovery-required" && passwordCopy != null)
            CredentialVault.RecoverScriptConfiguration(passwordCopy);
          var vault = CredentialVault.Instance;
          if (!vault.IsAutomaticUnlockAvailable) {
            if (passwordCopy == null) throw new InvalidOperationException("Vault recovery required.");
            vault.Recover(passwordCopy, assert);
          }
          if (!vault.HasRecoveryPassword && passwordCopy != null) vault.SetRecoveryPassword(passwordCopy, assertAuthorized: assert);
        });
        var id = Guid.NewGuid().ToString("D");
        var hasScripts = payload != null && (((JArray)payload["document"]["records"]).Count != 0 || replaceUnreadable || payload.Property("apiDevices") != null);
        if (hasScripts) staged = ConfigurationRuntimeBridge.SealUnifiedRecovery(payload, id);
        Action<SQLiteConnection, SQLiteTransaction> stage = (db, tx) => {
          assert?.Invoke(); cancellation.ThrowIfCancellationRequested();
          if (hasScripts) ConfigurationRuntimeBridge.WriteUnifiedRecovery(db, tx, id, staged, replaceUnreadable);
        };
        if (settings != null) {
          settings.Revision = current.Revision;
          (SettingsModel Old, SettingsModel Next) committed = default;
          write(() => committed = SettingsService.CommitUnifiedRecovery(settings, stage));
          mainSettingsRestored?.Invoke();
          System.Collections.Generic.List<string> effects = null;
          F.RunUI(() => effects = Settings.Activate(committed.Old, committed.Next));
          if (effects.Contains("nodejs_restart") || effects.Contains("python_restart")) {
            var restart = false;
            F.RunUI(() => restart = ConfirmDialog.Show(owner, I18n.T("Backup and recovery"),
              I18n.T("Main settings are restored. Restart now to continue script recovery without entering the password again?"), I18n.T("Restart"), I18n.T("Later")));
            if (restart) F.RunUI(() => F.Restart());
            return false;
          }
        } else if (hasScripts) {
          write(() => SqliteStore.ProtectedTransaction((db, tx) => { stage(db, tx); return true; }));
        }
        if (!hasScripts) F.RunUI(() => MessageBox.Show(owner, I18n.T("Main settings are restored. This backup has no script configuration to restore."), I18n.T("Backup and recovery")));
        return hasScripts;
      } finally {
        passwordCopy?.Dispose(); HostDataProtection.Clear(staged);
        if (payload?["secrets"] is JArray secrets) { foreach (JObject secret in secrets) secret.Remove("value"); secrets.Clear(); }
        lock (RecoveryGate) active = false;
      }
    }

    /// <summary>Configures the existing master password and one selected local directory for automatic unified backups.</summary>
    internal static void Configure(Window owner) {
      Task.Run(() => {
        try {
          if (SettingsService.RecoveryRequired) { Start(owner); return; }
          var vault = CredentialVault.Instance;
          var accepted = true;
          if (!vault.HasRecoveryPassword) F.RunUI(() => accepted = RecoveryPasswordDialog.Show(owner, vault));
          else if (!vault.IsAutomaticUnlockAvailable) { Start(owner); return; }
          else if (CredentialVault.InspectConfigurationBackupCustody() != "ready")
            F.RunUI(() => accepted = RecoveryPasswordDialog.ShowBackupMasterPassword(owner, false,
              password => CredentialVault.UnlockConfigurationBackup(password, () => { })));
          if (!accepted) return;
          string directory = null;
          F.RunUI(() => directory = NativePathPicker.PickFolder(owner, I18n.T("Choose automatic backup folder")));
          if (directory == null) return;
          ConfigurationRuntimeBridge.ConfigureUnifiedBackupDirectory(directory);
          var current = SettingsService.CreateDraft();
          var committed = SettingsService.CommitUnifiedRecovery(current, null);
          F.RunUI(() => Settings.Activate(committed.Old, committed.Next));
          ConfigurationRuntimeBridge.ScheduleUnifiedBackup();
          ConfigurationRuntimeBridge.PublishUnifiedBackupNow();
          F.RunUI(() => MessageBox.Show(owner, I18n.T("Encrypted backup saved. Future main settings and script configuration changes will be backed up automatically."), I18n.T("Backup and recovery")));
        } catch {
          F.RunUI(() => MessageBox.Show(owner, I18n.T("Automatic backup setup did not complete. Check the password and backup folder."), I18n.T("Backup and recovery")));
        }
      });
    }
  }
}
