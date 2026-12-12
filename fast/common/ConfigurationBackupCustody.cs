using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace fast {
  /// <summary>Backup-purpose custody. No master password, global password token or vault key is cached/exported.</summary>
  internal sealed partial class CredentialVault {
    private static readonly byte[] BackupLocalContext = Encoding.ASCII.GetBytes("Fast.ConfigurationBackup.Local.v2");
    private static readonly byte[] BackupWrapContext = Encoding.ASCII.GetBytes("Fast.ConfigurationBackup.Wrap.v2/PBKDF2-SHA256/600000");
    internal sealed class BackupKey : IDisposable {
      internal byte[] Key, Salt, Wrapped;
      internal string KeyId;
      public void Dispose() { HostDataProtection.Clear(Key); HostDataProtection.Clear(Salt); HostDataProtection.Clear(Wrapped); }
    }

    // Existing-only; unlike Instance/LocalKey this never creates, migrates or repairs vault custody.
            internal static bool? InspectRecoveryPasswordConfigured() {
            if (!File.Exists(ExistingDatabasePath)) return false;
            try {
                using (AcquireExistingWriteLock()) using (var db = OpenExistingReadOnly())
                using (var tx = db.BeginTransaction(true)) using (var command = db.CreateCommand()) {
                    command.Transaction = tx;
                    // Project presence only; no password, encrypted envelope or key leaves custody.
                    command.CommandText = "SELECT name, CASE WHEN typeof(value)='blob' AND length(value)>0 AND length(value)<=65536 THEN 1 ELSE 0 END FROM credential_meta WHERE name IN ('domain_recovery_salt','domain_recovery_master')";
                    var count = 0; var valid = true;
                    using (var reader = command.ExecuteReader()) while (reader.Read()) {
                        count++; valid = valid && Convert.ToInt64(reader.GetValue(1)) == 1;
                    }
                    if (count == 0) return false;
                    return count == 2 && valid ? (bool?)true : null;
                }
            } catch { return null; }
        }

        internal static string InspectConfigurationBackupCustody() {
      try {
        if (!File.Exists(ExistingDatabasePath)) return "unavailable";
        using (AcquireExistingWriteLock()) using (var db = OpenExistingReadOnly())
#pragma warning disable 618
        using (var tx = db.BeginTransaction(true)) {
#pragma warning restore 618
          using (var state = ReadExistingState(db, tx, true)) {
            if (state == null) return "setup-required";
            var salt = BackupMeta(db, tx, "domain_recovery_salt");
            var recovery = BackupMeta(db, tx, "domain_recovery_master");
            if (salt == null && recovery == null) return "setup-required";
            if (salt == null || recovery == null || state.Local == null) return "recovery-required";
            byte[] probe = null;
            try { probe = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, true, state.Local, BackupLocalContext, Array.Empty<byte>()); }
            catch { return "recovery-required"; }
            finally { HostDataProtection.Clear(probe); }
            if (BackupMeta(db, tx, "config_backup_format") == null) return "unlock-required";
            try { using (var key = ReadConfigurationBackupKey(db, tx)) return "ready"; }
            catch { return "unlock-required"; }
          }
        }
      } catch { return "unavailable"; }
    }

    internal static BackupKey ReadConfigurationBackupKey(SQLiteConnection db, SQLiteTransaction tx) {
      using (var state = ReadExistingState(db, tx)) {
        if (state?.Local == null) throw new VaultMaintenanceException();
        var result = ReadConfigurationBackupEnvelope(db, tx);
        try {
          var cache = BackupMeta(db, tx, "config_backup_local");
          if (cache == null) throw new VaultMaintenanceException();
          result.Key = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, false, state.Local, BackupCacheContext(db, tx, result.KeyId, result.Salt, result.Wrapped), cache);
          if (result.Key.Length != 32) throw new VaultMaintenanceException();
          return result;
        } catch { result.Dispose(); throw; }
      }
    }

    private static BackupKey ReadConfigurationBackupEnvelope(SQLiteConnection db, SQLiteTransaction tx) {
      var format = BackupMeta(db, tx, "config_backup_format");
      var id = BackupMeta(db, tx, "config_backup_id");
      var salt = BackupMeta(db, tx, "config_backup_salt");
      var wrapped = BackupMeta(db, tx, "config_backup_wrapped");
      if (format == null || !format.SequenceEqual(new byte[] { 2 }) || id == null || id.Length != 16 ||
          salt == null || salt.Length != 16 || wrapped == null || wrapped.Length == 0 || wrapped.Length > 32768)
        throw new VaultMaintenanceException();
      return new BackupKey { KeyId = new Guid(id).ToString("D"), Salt = salt, Wrapped = wrapped };
    }

    /// <summary>Only a user-submitted native dialog invokes this. Creates no vault protector and accepts no Node password.</summary>
    internal static void UnlockConfigurationBackup(SecureString password, Action assertAuthorized) {
      using (AcquireExistingWriteLock()) {
        var options = new SQLiteConnectionStringBuilder { DataSource = ExistingDatabasePath, FailIfMissing = true, Pooling = false };
        using (var db = new SQLiteConnection(options.ToString())) {
          db.Open();
#pragma warning disable 618
          using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
            assertAuthorized();
            using (var state = ReadExistingState(db, tx)) {
              if (state?.Local == null) throw new VaultMaintenanceException();
              VerifyExistingMasterPasswordHostHalf(db, tx, state.Local, password);
              var format = BackupMeta(db, tx, "config_backup_format");
              if (format == null) {
                // Refuse a partial/corrupt enrollment rather than silently generating replacement material.
                foreach (var name in new[] { "config_backup_id", "config_backup_salt", "config_backup_wrapped", "config_backup_local" })
                  if (BackupMeta(db, tx, name) != null) throw new VaultMaintenanceException();
                using (var key = new BackupKey { Key = RandomBytes(32), KeyId = Guid.NewGuid().ToString("D") })
                  SaveConfigurationBackupEnvelope(db, tx, state.Local, key, password);
              } else using (var key = ReadConfigurationBackupEnvelope(db, tx)) {
                key.Key = OpenBackupPasswordWrapper(password, key.Salt, key.Wrapped);
                BackupSetMeta(db, tx, "config_backup_local", NativeDomainCrypto.Transform(
                  ProtectionDomain.Credentials, true, state.Local, BackupCacheContext(db, tx, key.KeyId, key.Salt, key.Wrapped), key.Key));
              }
              if (!SettingsService.RecoveryRequired) {
                var settings = ProtectedSettingsStore.ReadTransaction(db, tx);
                try { ConfigurationRuntimeBridge.WriteAutomaticSettingsBackup(db, tx, settings); }
                finally { HostDataProtection.Clear(settings); }
              }
              assertAuthorized(); tx.Commit();
            }
          }
        }
      }
    }

    // This proves the existing FHR2 host wrap/password and its binding to local custody. It does NOT
    // claim to verify native recovery half; current native availability is separately probed read-only.
    private static void VerifyExistingMasterPasswordHostHalf(SQLiteConnection db, SQLiteTransaction tx, byte[] local, SecureString password) {
      byte[] token = null, pair = null, recovered = null, current = null, probe = null;
      try {
        var salt = BackupMeta(db, tx, "domain_recovery_salt");
        var wrap = BackupMeta(db, tx, "domain_recovery_master");
        if (salt == null || salt.Length != 16 || wrap == null) throw new VaultMaintenanceException();
        HostDataProtection.Unpack("FHR2", ProtectionDomain.Credentials, wrap, out _, out var hostWrap);
        HostDataProtection.Unpack("FHL2", ProtectionDomain.Credentials, local, out _, out var hostLocal);
        token = RecoveryKey(password, salt); pair = HostDataProtection.PasswordKey(token, "recovery-host", true);
        recovered = HostDataProtection.Transform(false, ProtectionDomain.Credentials, pair,
          Encoding.ASCII.GetBytes("Fast.Host.Recovery.v2"), hostWrap);
        current = HostDataProtection.LocalKey(ProtectionDomain.Credentials, hostLocal, false);
        if (!SameBytes(recovered, current)) throw new VaultMaintenanceException();
        probe = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, true, local, BackupLocalContext, Array.Empty<byte>());
      } finally {
        HostDataProtection.Clear(token); HostDataProtection.Clear(pair); HostDataProtection.Clear(recovered);
        HostDataProtection.Clear(current); HostDataProtection.Clear(probe);
      }
    }

    // Format 2 portable root wrapper deliberately uses existing Host authenticated crypto.
    // Native Portable accepts only its fixed legacy context and cannot implement this purpose.
    // The random backup root is independent of vault keys; local cache still uses native+DPAPI custody.
    // Format 1 experimental metadata/files are rejected, never reinterpreted or auto-migrated.
    internal static byte[] OpenBackupPasswordWrapper(SecureString password, byte[] salt, byte[] wrapped) {
      byte[] token = null, isolated = null, key = null;
      try {
        if (salt == null || salt.Length != 16 || wrapped == null || wrapped.Length > 32768) throw new VaultMaintenanceException();
        token = RecoveryKey(password, salt);
        isolated = HostDataProtection.PasswordKey(token, "configuration-backup-wrap-v2", true);
        key = HostDataProtection.Transform(false, ProtectionDomain.Credentials, isolated, BackupWrapContext, wrapped);
        if (key.Length != 32) throw new VaultMaintenanceException();
        var output = key; key = null; return output;
      } finally { HostDataProtection.Clear(token); HostDataProtection.Clear(isolated); HostDataProtection.Clear(key); }
    }

    private static void SaveConfigurationBackupEnvelope(SQLiteConnection db, SQLiteTransaction tx, byte[] local, BackupKey key, SecureString password) {
      byte[] token = null, isolated = null, wrapped = null, cache = null;
      try {
        var salt = RandomBytes(16); token = RecoveryKey(password, salt);
        isolated = HostDataProtection.PasswordKey(token, "configuration-backup-wrap-v2", true);
        wrapped = HostDataProtection.Transform(true, ProtectionDomain.Credentials, isolated, BackupWrapContext, key.Key);
        cache = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, true, local, BackupCacheContext(db, tx, key.KeyId, salt, wrapped), key.Key);
        BackupSetMeta(db, tx, "config_backup_format", new byte[] { 2 });
        BackupSetMeta(db, tx, "config_backup_id", new Guid(key.KeyId).ToByteArray());
        BackupSetMeta(db, tx, "config_backup_salt", salt);
        BackupSetMeta(db, tx, "config_backup_wrapped", wrapped);
        BackupSetMeta(db, tx, "config_backup_local", cache);
      } finally { HostDataProtection.Clear(token); HostDataProtection.Clear(isolated); HostDataProtection.Clear(wrapped); HostDataProtection.Clear(cache); }
    }

    /// <summary>Authenticates the existing backup cache before its master-password binding changes.</summary>
    private static BackupKey PrepareConfigurationBackupKey(SQLiteConnection db, SQLiteTransaction tx) {
      if (BackupMeta(db, tx, "config_backup_format") == null) {
        // First enrollment shares the caller's password transaction; partial records must never get a replacement root.
        foreach (var name in new[] { "config_backup_id", "config_backup_salt", "config_backup_wrapped", "config_backup_local" })
          if (BackupMeta(db, tx, name) != null) throw new VaultMaintenanceException();
        return new BackupKey { Key = RandomBytes(32), KeyId = Guid.NewGuid().ToString("D") };
      }
      return ReadConfigurationBackupKey(db, tx);
    }
    private static void RestoreConfigurationBackupCache(SQLiteConnection db, SQLiteTransaction tx, byte[] local, SecureString password) {
      if (BackupMeta(db, tx, "config_backup_format") == null) return;
      using (var key = ReadConfigurationBackupEnvelope(db, tx)) {
        key.Key = OpenBackupPasswordWrapper(password, key.Salt, key.Wrapped);
        BackupSetMeta(db, tx, "config_backup_local", NativeDomainCrypto.Transform(
          ProtectionDomain.Credentials, true, local, BackupCacheContext(db, tx, key.KeyId, key.Salt, key.Wrapped), key.Key));
      }
    }
    // Authenticates every recovery-envelope field with local custody, preventing cache/wrapper swaps from producing unrecoverable backups.
    private static byte[] BackupCacheContext(SQLiteConnection db, SQLiteTransaction tx, string id, byte[] salt, byte[] wrapped) {
      using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) {
        writer.Write("Fast.ConfigurationBackup.Local.v2"); writer.Write(2); writer.Write(id);
        writer.Write(salt.Length); writer.Write(salt); writer.Write(wrapped.Length); writer.Write(wrapped);
        var masterSalt = BackupMeta(db, tx, "domain_recovery_salt"); var masterWrap = BackupMeta(db, tx, "domain_recovery_master");
        if (masterSalt == null || masterSalt.Length != 16 || masterWrap == null || masterWrap.Length == 0) throw new VaultMaintenanceException();
        writer.Write(masterSalt.Length); writer.Write(masterSalt); writer.Write(masterWrap.Length); writer.Write(masterWrap); writer.Flush();
        using (var sha = SHA256.Create()) return sha.ComputeHash(stream.ToArray());
      }
    }
    private static byte[] BackupMeta(SQLiteConnection db, SQLiteTransaction tx, string name) {
      using (var c = db.CreateCommand()) { c.Transaction = tx; c.CommandText = "SELECT value FROM credential_meta WHERE name=@name";
        c.Parameters.AddWithValue("@name", name); var value = c.ExecuteScalar();
        if (value == null) return null;
        if (!(value is byte[] data) || data.Length > 65536) throw new VaultMaintenanceException(); return data; }
    }
    private static void BackupSetMeta(SQLiteConnection db, SQLiteTransaction tx, string name, byte[] value) {
      using (var c = db.CreateCommand()) { c.Transaction = tx;
        c.CommandText = "INSERT INTO credential_meta(name,value) VALUES(@name,@value) ON CONFLICT(name) DO UPDATE SET value=excluded.value";
        c.Parameters.AddWithValue("@name", name); c.Parameters.Add("@value", System.Data.DbType.Binary).Value = value; c.ExecuteNonQuery(); }
    }
  }
}
