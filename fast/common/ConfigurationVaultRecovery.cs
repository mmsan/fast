using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using FastBroker;

namespace fast {
  internal sealed partial class CredentialVault {
    /// <summary>Runs existing password recovery even when ordinary singleton schema admission has failed.</summary>
    internal static void RecoverScriptConfiguration(System.Security.SecureString password) {
      new CredentialVault(false).Recover(password);
    }

    /// <summary>Detects deterministic vault damage without treating Core or storage availability as data loss.</summary>
    internal static bool ScriptConfigurationNeedsRecovery() {
      using (AcquireExistingWriteLock()) using (var gate = new ProtectedStoreGate.Lease()) {
        if (!File.Exists(ExistingDatabasePath)) return false;
        using (var db = OpenExistingReadOnly()) {
#pragma warning disable 618
          using (var tx = db.BeginTransaction(true)) {
#pragma warning restore 618
            if (ConfigurationRuntimeBridge.OrdinaryScriptConfigurationNeedsRecovery(db, tx)) return true;
            try {
              using (var state = ReadExistingState(db, tx)) {
                if (state == null || state.Local == null) return false;
                var probe = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, true, state.Local,
                  Encoding.ASCII.GetBytes("Fast.CredentialVault.UnlockCheck.v1"), Array.Empty<byte>());
                HostDataProtection.Clear(probe);
                return false;
              }
            } catch (VaultMaintenanceException) { return true; }
            catch (CoreRequestException) { throw; }
            catch (InvalidOperationException error) when (error.Message == NativeDomainCrypto.Unavailable) { return true; }
          }
        }
      }
    }

    /// <summary>Preserves a verified complete database before explicitly replacing only script values and vault custody.</summary>
    internal static string StartFreshScriptConfiguration(string verifiedBackupPath = null) {
      using (AcquireExistingWriteLock()) using (var gate = new ProtectedStoreGate.Lease()) {
        var options = new SQLiteConnectionStringBuilder { DataSource = ExistingDatabasePath, FailIfMissing = true, Pooling = false };
        using (var db = new SQLiteConnection(options.ToString())) {
          db.Open();
          ConfigurationProtectedDigest.Snapshot before;
          byte[] sourceStamp;
#pragma warning disable 618
          using (var tx = db.BeginTransaction(true)) {
#pragma warning restore 618
            before = ConfigurationProtectedDigest.Read(db, tx);
            LicenseRuntime.VerifyScriptTrust(db, tx, before.TrustedSetHash);
            using (var command = db.CreateCommand()) {
              command.Transaction = tx;
              command.CommandText = "SELECT COUNT(DISTINCT substr(name,-32)) FROM sqlite_master WHERE name GLOB 'credentials_recovery_archive_*' OR name GLOB 'credential_meta_recovery_archive_*'";
              if (Convert.ToInt64(command.ExecuteScalar()) >= 16) throw new InvalidOperationException("RecoveryArchiveLimitReached");
            }
            sourceStamp = RecoveryDatabaseStamp(db, tx, true);
          }
          var backupPath = verifiedBackupPath ?? BackupScriptConfigurationForRecovery();
          using var backupLease = new FileStream(backupPath, FileMode.Open, FileAccess.Read, FileShare.Read);
          VerifyRecoveryBackup(backupPath, sourceStamp, true);
          var backupName = Path.GetFileNameWithoutExtension(backupPath);
          var suffix = backupName.StartsWith("script-recovery-", StringComparison.Ordinal) ? backupName.Substring(16) : "";
          if (suffix.Length != 32 || !suffix.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f')) throw new IOException("RecoveryBackupUnsafe");
          var archive = "_recovery_archive_" + suffix;
          byte[] local = null;
          var committed = false;
          try {
            local = NativeDomainCrypto.Create(ProtectionDomain.Credentials);
            var probe = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, true, local,
              Encoding.ASCII.GetBytes("Fast.CredentialVault.UnlockCheck.v1"), Array.Empty<byte>());
            HostDataProtection.Clear(probe);
            using (var tx = db.BeginTransaction()) {
              if (!SameBytes(sourceStamp, RecoveryDatabaseStamp(db, tx, true))) throw new InvalidOperationException("RecoverySourceChanged");
              var current = ConfigurationProtectedDigest.Read(db, tx);
              if (current.TrustedSetHash != before.TrustedSetHash) throw new InvalidOperationException("RecoverySourceChanged");
              LicenseRuntime.VerifyScriptTrust(db, tx, current.TrustedSetHash);
              using (var command = db.CreateCommand()) {
                command.Transaction = tx;
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name=@credentials OR name=@metadata";
                command.Parameters.AddWithValue("@credentials", "credentials" + archive);
                command.Parameters.AddWithValue("@metadata", "credential_meta" + archive);
                if (Convert.ToInt64(command.ExecuteScalar()) != 0) throw new InvalidOperationException("RecoveryArchiveAlreadyExists");
                command.Parameters.Clear();
                command.CommandText = "SELECT name,type FROM sqlite_master WHERE name IN ('credentials','credential_meta')";
                var existingTables = new List<string>();
                using (var reader = command.ExecuteReader()) while (reader.Read()) {
                  if (reader.GetString(1) != "table") throw new VaultMaintenanceException();
                  existingTables.Add(reader.GetString(0));
                }
                command.CommandText = string.Concat(existingTables.Select(table => "ALTER TABLE " + table + " RENAME TO " + table + archive + ";")) +
                  "CREATE TABLE credentials(app_id TEXT NOT NULL,id TEXT NOT NULL,description TEXT NOT NULL,secret BLOB NOT NULL,created_at INTEGER NOT NULL,updated_at INTEGER NOT NULL,PRIMARY KEY(app_id,id));" +
                  "CREATE TABLE credential_meta(name TEXT PRIMARY KEY,value BLOB NOT NULL);" +
                  "INSERT INTO credential_meta(name,value) VALUES('domain_format',x'02');" +
                  "INSERT INTO credential_meta(name,value) VALUES('domain_local_key',@local);";
                command.Parameters.Add("@local", System.Data.DbType.Binary).Value = local;
                command.ExecuteNonQuery(); command.Parameters.Clear();
                foreach (var table in new[] { "config", "config_web_revision", "config_web_yaml", "config_backup_retained", "config_backup_retained_secrets", "config_backup_secret_scope",
                  "config_backup_restore_barrier", "config_backup_restore_receipts", "config_backup_publication", "config_backup_files", "config_backup_state" }) {
                  command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@table";
                  command.Parameters.AddWithValue("@table", table);
                  var exists = Convert.ToInt64(command.ExecuteScalar()) == 1; command.Parameters.Clear();
                  if (!exists) continue;
                  if (table == "config_web_revision") {
                    command.CommandText = "SELECT COUNT(*) FROM config_web_revision WHERE typeof(revision)<>'integer' OR revision<0 OR revision>=9007199254740991";
                    if (Convert.ToInt64(command.ExecuteScalar()) != 0) throw new InvalidDataException("RecoveryRevisionInvalid");
                  }
                  command.CommandText = table == "config" ? "UPDATE config SET overrides_json='{\"values\":{},\"aliases\":{}}'" :
                    table == "config_web_revision" ? "UPDATE config_web_revision SET revision=revision+1" :
                    table == "config_backup_state" ? "UPDATE config_backup_state SET pending_snapshot=NULL,last_snapshot=NULL" :
                    "DELETE FROM \"" + table + "\"";
                  command.ExecuteNonQuery();
                }
              }
              if (ConfigurationProtectedDigest.Read(db, tx).TrustedSetHash != before.TrustedSetHash)
                throw new ConfigurationProtectedDigest.InvalidProtectedConfigurationException();
              using (var state = ReadExistingState(db, tx)) {
                if (state?.Local == null || !SameBytes(state.Local, local)) throw new VaultMaintenanceException();
              }
              tx.Commit(); committed = true;
            }
            return backupPath;
          } finally {
            if (!committed) NativeDomainCrypto.Discard(ProtectionDomain.Credentials, local);
            HostDataProtection.Clear(local); HostDataProtection.Clear(sourceStamp);
          }
        }
      }
    }

    /// <summary>Preserves the exact existing database before a user attempts password or backup recovery.</summary>
    internal static string BackupScriptConfigurationForRecovery() {
      using (AcquireExistingWriteLock()) using (var gate = new ProtectedStoreGate.Lease()) {
        var options = new SQLiteConnectionStringBuilder { DataSource = ExistingDatabasePath, FailIfMissing = true, Pooling = false };
        using (var db = new SQLiteConnection(options.ToString())) {
          db.Open(); byte[] stamp;
#pragma warning disable 618
          using (var tx = db.BeginTransaction(true)) {
#pragma warning restore 618
            var protection = ConfigurationProtectedDigest.Read(db, tx);
            LicenseRuntime.VerifyScriptTrust(db, tx, protection.TrustedSetHash);
            stamp = RecoveryDatabaseStamp(db, tx);
            try { return CreateVerifiedRecoveryBackup(db, stamp); }
            finally { HostDataProtection.Clear(stamp); }
          }
        }
      }
    }

    /// <summary>Creates a private recovery directory and rejects redirected or broadly accessible existing directories.</summary>
    private static string RecoveryDirectory() {
      var user = WindowsIdentity.GetCurrent().User;
      string owner;
      using (var sha = SHA256.Create()) owner = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(user.Value)), 0, 8).Replace("-", "");
      var path = Path.Combine(Path.GetDirectoryName(ExistingDatabasePath), "Recovery", "ScriptConfiguration-" + owner);
      var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
      if (!Directory.Exists(path)) {
        var security = new DirectorySecurity(); security.SetOwner(user); security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { user, system }) security.AddAccessRule(new FileSystemAccessRule(sid,
          FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
          PropagationFlags.None, AccessControlType.Allow));
        Directory.CreateDirectory(path, security);
      }
      for (var directory = new DirectoryInfo(path); directory != null; directory = directory.Parent)
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("RecoveryDirectoryUnsafe");
      var actual = Directory.GetAccessControl(path);
      if (!actual.AreAccessRulesProtected || !actual.GetOwner(typeof(SecurityIdentifier)).Equals(user)) throw new IOException("RecoveryDirectoryUnsafe");
      foreach (FileSystemAccessRule rule in actual.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        if (rule.AccessControlType == AccessControlType.Allow && !rule.IdentityReference.Equals(user) && !rule.IdentityReference.Equals(system))
          throw new IOException("RecoveryDirectoryUnsafe");
      return path;
    }

    /// <summary>Reopens the closed SQLite backup and compares its complete logical contents before permitting any reset.</summary>
    internal static string CreateVerifiedRecoveryBackup(SQLiteConnection source, byte[] expected) {
      var path = Path.Combine(RecoveryDirectory(), "script-recovery-" + Guid.NewGuid().ToString("N") + ".db");
      using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
      var options = new SQLiteConnectionStringBuilder { DataSource = path, Pooling = false };
      using (var target = new SQLiteConnection(options.ToString())) {
        target.Open(); source.BackupDatabase(target, "main", "main", -1, null, 0);
      }
      VerifyRecoveryBackup(path, expected);
      return path;
    }

    /// <summary>Revalidates a caller's previous backup against its private location and the exact current source.</summary>
    internal static void VerifyRecoveryBackup(string path, byte[] expected, bool resetDomainOnly = false) {
      var directory = RecoveryDirectory(); path = Path.GetFullPath(path);
      if (!string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase) ||
          (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("RecoveryBackupUnsafe");
      var options = new SQLiteConnectionStringBuilder { DataSource = path, Pooling = false };
      options.ReadOnly = true; options.FailIfMissing = true;
      using (var target = new SQLiteConnection(options.ToString())) {
        target.Open();
        using (var command = target.CreateCommand()) {
          command.CommandText = "PRAGMA integrity_check";
          if (!string.Equals(command.ExecuteScalar() as string, "ok", StringComparison.Ordinal)) throw new InvalidDataException("RecoveryBackupInvalid");
        }
#pragma warning disable 618
        using (var tx = target.BeginTransaction(true)) {
#pragma warning restore 618
          if (!SameBytes(expected, RecoveryDatabaseStamp(target, tx, resetDomainOnly))) throw new InvalidDataException("RecoveryBackupMismatch");
        }
      }
    }

    /// <summary>Hashes schema and typed row multisets, including every opaque ciphertext/key and duplicate row.</summary>
    internal static byte[] RecoveryDatabaseStamp(SQLiteConnection db, SQLiteTransaction tx, bool resetDomainOnly = false) {
      var tables = new List<string>();
      using (var material = new MemoryStream()) using (var writer = new BinaryWriter(material, Encoding.UTF8, true)) {
        using (var command = db.CreateCommand()) {
          command.Transaction = tx; command.CommandText = "SELECT type,name,tbl_name,sql FROM sqlite_master ORDER BY type COLLATE BINARY,name COLLATE BINARY";
          using (var reader = command.ExecuteReader()) while (reader.Read()) {
            var table = reader.GetString(2);
            if (resetDomainOnly && table != "credentials" && table != "credential_meta" && table != "config" && !table.StartsWith("config_", StringComparison.Ordinal)) continue;
            for (var i = 0; i < 4; i++) { writer.Write(!reader.IsDBNull(i)); if (!reader.IsDBNull(i)) writer.Write(reader.GetString(i)); }
            if (reader.GetString(0) == "table") tables.Add(reader.GetString(1));
          }
        }
        foreach (var table in tables) {
          writer.Write(table); var rows = new List<string>();
          var columns = new List<string>();
          using (var command = db.CreateCommand()) {
            command.Transaction = tx; command.CommandText = "PRAGMA table_info(\"" + table.Replace("\"", "\"\"") + "\")";
            using (var reader = command.ExecuteReader()) while (reader.Read()) columns.Add(reader.GetString(1));
          }
          using (var command = db.CreateCommand()) {
            // Unary plus removes declared-type conversions (for example DATETIME); hash native SQLite values.
            command.Transaction = tx; command.CommandText = "SELECT " + string.Join(",", columns.Select(name => "+\"" + name.Replace("\"", "\"\"") + "\"")) +
              " FROM \"" + table.Replace("\"", "\"\"") + "\"";
            using (var reader = command.ExecuteReader()) while (reader.Read()) {
              using (var row = new MemoryStream()) using (var values = new BinaryWriter(row, Encoding.UTF8, true)) {
                for (var i = 0; i < reader.FieldCount; i++) {
                  var value = reader.GetValue(i);
                  if (value == DBNull.Value) values.Write((byte)0);
                  else if (value is byte[] bytes) { values.Write((byte)1); values.Write(bytes.Length); values.Write(bytes); }
                  else if (value is string text) { values.Write((byte)2); values.Write(text); }
                  else if (value is double real) { values.Write((byte)3); values.Write(real); }
                  else { values.Write((byte)4); values.Write(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)); }
                }
                values.Flush(); using (var sha = SHA256.Create()) rows.Add(Convert.ToBase64String(sha.ComputeHash(row.ToArray())));
              }
            }
          }
          writer.Write(rows.Count); foreach (var row in rows.OrderBy(value => value, StringComparer.Ordinal)) writer.Write(row);
        }
        writer.Flush(); using (var sha = SHA256.Create()) return sha.ComputeHash(material.ToArray());
      }
    }
  }
}
