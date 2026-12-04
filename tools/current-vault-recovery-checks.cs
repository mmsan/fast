using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace FastBroker {
  public class CoreRequestException : InvalidOperationException { }
}
namespace fast {
  internal sealed class ProtectedStoreGate {
    internal sealed class Lease : IDisposable {
      /// <summary>Supports the Dispose recovery flow check.</summary>
      public void Dispose() {
      }
    }
  }
  internal enum ProtectionDomain { Credentials }
  internal static class HostDataProtection {
    /// <summary>Supports the Clear recovery flow check.</summary>
    internal static void Clear(byte[] value) {
      if (value != null) Array.Clear(value, 0, value.Length);
    }
  }
  internal static class NativeDomainCrypto {
    internal const string Unavailable = "ProtectedDataUnavailable";
    internal static bool Reject, Transport;
    internal static Action BeforeCreate;
    /// <summary>Supports the Create recovery flow check.</summary>
    internal static byte[] Create(ProtectionDomain domain) {
      BeforeCreate?.Invoke(); return new byte[] { 9, 8, 7 };
    }
    /// <summary>Supports the Transform recovery flow check.</summary>
    internal static byte[] Transform(ProtectionDomain domain, bool encrypt, byte[] local, byte[] aad, byte[] value) {
      if (Transport) throw new FastBroker.CoreRequestException();
      if (Reject) throw new InvalidOperationException(Unavailable);
      return new byte[] { 1 };
    }
    /// <summary>Supports the Discard recovery flow check.</summary>
    internal static void Discard(ProtectionDomain domain, byte[] local) {
    }
  }
  internal static class ConfigurationProtectedDigest {
    internal sealed class InvalidProtectedConfigurationException : InvalidOperationException { }
    internal sealed class Snapshot { internal string TrustedSetHash; }
    /// <summary>Supports the Read recovery flow check.</summary>
    internal static Snapshot Read(SQLiteConnection db, SQLiteTransaction tx) {
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = "SELECT id||library_id||relative_path||state FROM config ORDER BY id";
        using (var reader = command.ExecuteReader()) {
          var result = new StringBuilder(); while (reader.Read()) result.Append(reader.GetString(0));
          return new Snapshot { TrustedSetHash = result.ToString() };
        }
      }
    }
  }
  internal static class LicenseRuntime {
    internal static bool Reject;
    /// <summary>Supports the VerifyScriptTrust recovery flow check.</summary>
    internal static void VerifyScriptTrust(SQLiteConnection db, SQLiteTransaction tx, string root) {
      if (Reject) throw new ConfigurationProtectedDigest.InvalidProtectedConfigurationException();
    }
  }
  internal static class ConfigurationRuntimeBridge {
    /// <summary>Supports the OrdinaryScriptConfigurationNeedsRecovery recovery flow check.</summary>
    internal static bool OrdinaryScriptConfigurationNeedsRecovery(SQLiteConnection db, SQLiteTransaction tx) {
      return false;
    }
  }
  internal sealed partial class CredentialVault {
    internal static string ExistingDatabasePath;
    /// <summary>Supports the CredentialVault recovery flow check.</summary>
    private CredentialVault(bool initialize) {
    }
    /// <summary>Supports the Recover recovery flow check.</summary>
    internal void Recover(System.Security.SecureString password) {
    }
    private sealed class VaultMaintenanceException : InvalidOperationException { }
    private sealed class State : IDisposable {
      internal byte[] Local;
      /// <summary>Supports the Dispose recovery flow check.</summary>
      public void Dispose() {
      }
    }
    /// <summary>Supports the AcquireExistingWriteLock recovery flow check.</summary>
    internal static IDisposable AcquireExistingWriteLock() {
      return new ProtectedStoreGate.Lease();
    }
    /// <summary>Supports the SameBytes recovery flow check.</summary>
    private static bool SameBytes(byte[] first, byte[] second) {
      return first != null && second != null && first.SequenceEqual(second);
    }
    /// <summary>Supports the OpenExistingReadOnly recovery flow check.</summary>
    private static SQLiteConnection OpenExistingReadOnly() {
      var db = new SQLiteConnection(new SQLiteConnectionStringBuilder { DataSource = ExistingDatabasePath, ReadOnly = true, Pooling = false }.ToString()); db.Open(); return db;
    }
    /// <summary>Supports the ReadExistingState recovery flow check.</summary>
    private static State ReadExistingState(SQLiteConnection db, SQLiteTransaction tx) {
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = "SELECT value FROM credential_meta WHERE name='domain_local_key'";
        var local = command.ExecuteScalar() as byte[]; if (local == null) throw new VaultMaintenanceException(); return new State { Local = local };
      }
    }
  }
  internal static class RecoveryChecks {
    private static int checks;
    /// <summary>Supports the Assert recovery flow check.</summary>
    private static void Assert(bool value, string name) {
      if (!value) throw new Exception(name); checks++;
    }
    /// <summary>Supports the Sql recovery flow check.</summary>
    private static void Sql(string sql, string path = null) {
      using (var db = new SQLiteConnection(new SQLiteConnectionStringBuilder { DataSource = path ?? CredentialVault.ExistingDatabasePath, Pooling = false }.ToString())) {
        db.Open(); using (var command = db.CreateCommand()) { command.CommandText = sql; command.ExecuteNonQuery(); }
      }
    }
    /// <summary>Supports the Scalar recovery flow check.</summary>
    private static string Scalar(string sql, string path = null) {
      using (var db = new SQLiteConnection(new SQLiteConnectionStringBuilder { DataSource = path ?? CredentialVault.ExistingDatabasePath, ReadOnly = true, Pooling = false }.ToString())) {
        db.Open(); using (var command = db.CreateCommand()) { command.CommandText = sql; return Convert.ToString(command.ExecuteScalar()); }
      }
    }
    /// <summary>Supports the Throws recovery flow check.</summary>
    private static void Throws(Action action, string name) {
      try { action(); } catch { checks++; return; } throw new Exception(name);
    }
    /// <summary>Supports the Fixture recovery flow check.</summary>
    private static void Fixture(string root, string name) {
      var directory = Path.Combine(root, name); Directory.CreateDirectory(directory); CredentialVault.ExistingDatabasePath = Path.Combine(directory, "fixture.db");
      NativeDomainCrypto.Reject = NativeDomainCrypto.Transport = LicenseRuntime.Reject = false; NativeDomainCrypto.BeforeCreate = null;
      Sql("CREATE TABLE credentials(app_id TEXT,id TEXT,description TEXT,secret BLOB,created_at INTEGER,updated_at INTEGER,PRIMARY KEY(app_id,id));" +
        "INSERT INTO credentials VALUES('feature','password','old',x'000102ff',1,2);" +
        "CREATE TABLE credential_meta(name TEXT PRIMARY KEY,value BLOB); INSERT INTO credential_meta VALUES('domain_format',x'02'),('domain_local_key',x'010203'),('domain_recovery_master',x'112233');" +
        "CREATE TABLE config(id TEXT PRIMARY KEY,library_id TEXT,relative_path TEXT,state TEXT,overrides_json TEXT,updated_at INTEGER);" +
        "INSERT INTO config VALUES('id','library','path.js','disabled','{\"values\":{\"old\":1},\"aliases\":{\"a\":\"b\"}}',7);" +
        "CREATE TABLE config_web_revision(id TEXT PRIMARY KEY,revision INTEGER); INSERT INTO config_web_revision VALUES('id',4);" +
        "CREATE TABLE config_web_yaml(id TEXT,field TEXT,text TEXT); INSERT INTO config_web_yaml VALUES('id','yaml','old');" +
        "CREATE TABLE config_script_identity_observations(id TEXT,identity TEXT); INSERT INTO config_script_identity_observations VALUES('id','keep');" +
        "CREATE TABLE config_backup_retained_secrets(id TEXT,secret BLOB); INSERT INTO config_backup_retained_secrets VALUES('id',x'1234');" +
        "CREATE TABLE config_backup_restore_barrier(singleton INTEGER,preview_id TEXT,intent TEXT); INSERT INTO config_backup_restore_barrier VALUES(1,'old-preview','old-intent');" +
        "CREATE TABLE config_backup_restore_receipts(preview_id TEXT,proof BLOB); INSERT INTO config_backup_restore_receipts VALUES('old-preview',x'4455');" +
        "CREATE TABLE config_backup_publication(singleton INTEGER,cipher BLOB); INSERT INTO config_backup_publication VALUES(1,x'6677');" +
        "CREATE TABLE config_backup_files(owner_id TEXT,backup_id TEXT,name TEXT,sha256 TEXT,created_at INTEGER); INSERT INTO config_backup_files VALUES('owner','backup','old.fgbackup','old-hash',12);" +
        "CREATE TABLE config_backup_state(singleton INTEGER,directory TEXT,directory_identity TEXT,owner_id TEXT,pending_snapshot TEXT,last_snapshot TEXT); INSERT INTO config_backup_state VALUES(1,'old-directory','directory-id','owner','pending','last');" +
        "CREATE TABLE config_script_copy_barrier(singleton INTEGER,document_json TEXT); INSERT INTO config_script_copy_barrier VALUES(1,'keep-barrier');" +
        "CREATE TABLE store_strings(name TEXT,value BLOB); INSERT INTO store_strings VALUES('license',x'1122'),('settings',x'3344'),('usage',x'5566');" +
        "CREATE TABLE odd(text TEXT,number REAL,stamp DATETIME); INSERT INTO odd VALUES(CAST(x'610062' AS TEXT),1.2345678901234567,123456789),(CAST(x'610062' AS TEXT),1.2345678901234567,123456789);");
    }
    /// <summary>Supports the Main recovery flow check.</summary>
    public static int Main(string[] args) {
      try {
        var root = args[0]; Fixture(root, "success");
        Assert(!CredentialVault.ScriptConfigurationNeedsRecovery(), "healthy detection");
        NativeDomainCrypto.Reject = true; Assert(CredentialVault.ScriptConfigurationNeedsRecovery(), "host rejection detection"); NativeDomainCrypto.Reject = false;
        NativeDomainCrypto.Transport = true; Throws(() => CredentialVault.ScriptConfigurationNeedsRecovery(), "transport propagates"); NativeDomainCrypto.Transport = false;
        var backup = CredentialVault.BackupScriptConfigurationForRecovery();
        Assert(Scalar("SELECT hex(secret) FROM credentials", backup) == "000102FF", "backup ciphertext");
        Assert(Scalar("SELECT hex(value) FROM credential_meta WHERE name='domain_recovery_master'", backup) == "112233", "backup recovery key");
        Sql("UPDATE store_strings SET value=x'7788' WHERE name='usage'");
        Assert(CredentialVault.StartFreshScriptConfiguration(backup) == backup, "reuse backup with unrelated writes");
        Assert(Scalar("SELECT overrides_json FROM config") == "{\"values\":{},\"aliases\":{}}", "fresh overrides");
        Assert(Scalar("SELECT state||library_id||relative_path||updated_at FROM config") == "disabledlibrarypath.js7", "protected binding unchanged");
        Assert(Scalar("SELECT COUNT(*) FROM credentials") == "0", "fresh secret presence");
        Assert(Scalar("SELECT hex(value) FROM credential_meta WHERE name='domain_local_key'") == "090807", "new custody");
        Assert(Scalar("SELECT revision FROM config_web_revision") == "5", "CAS invalidation");
        Assert(Scalar("SELECT COUNT(*) FROM config_web_yaml") == "0", "clear yaml");
        Assert(Scalar("SELECT COUNT(*) FROM config_backup_retained_secrets") == "0", "clear retained active secrets");
        Assert(Scalar("SELECT COUNT(*) FROM config_backup_restore_barrier") == "0", "clear obsolete backup restore barrier");
        Assert(Scalar("SELECT COUNT(*) FROM config_backup_restore_receipts") == "0", "clear obsolete backup restore receipts");
        Assert(Scalar("SELECT COUNT(*) FROM config_backup_publication") == "0", "clear obsolete backup publication");
        Assert(Scalar("SELECT COUNT(*) FROM config_backup_files") == "0", "detach old-key rotation bookkeeping without touching files");
        Assert(Scalar("SELECT directory||directory_identity||owner_id||coalesce(pending_snapshot,'NULL')||coalesce(last_snapshot,'NULL') FROM config_backup_state") == "old-directorydirectory-idownerNULLNULL", "preserve backup directory owner and clear old snapshots");
        Assert(Scalar("SELECT preview_id||intent FROM config_backup_restore_barrier", backup) == "old-previewold-intent", "backup preserves old restore barrier");
        Assert(Scalar("SELECT hex(proof) FROM config_backup_restore_receipts", backup) == "4455", "backup preserves old restore receipt");
        Assert(Scalar("SELECT hex(cipher) FROM config_backup_publication", backup) == "6677", "backup preserves old publication cipher");
        Assert(Scalar("SELECT owner_id||backup_id||name||sha256||created_at FROM config_backup_files", backup) == "ownerbackupold.fgbackupold-hash12", "backup preserves exact old-key file bookkeeping");
        Assert(Scalar("SELECT pending_snapshot||last_snapshot FROM config_backup_state", backup) == "pendinglast", "backup preserves old snapshot markers");
        Assert(Scalar("SELECT document_json FROM config_script_copy_barrier") == "keep-barrier", "identity copy barrier remains authoritative");
        Assert(Scalar("SELECT identity FROM config_script_identity_observations") == "keep", "identity unchanged");
        Assert(Scalar("SELECT hex(value) FROM store_strings WHERE name='usage'") == "7788", "new usage preserved");
        Assert(Scalar("SELECT group_concat(hex(value),'|') FROM store_strings WHERE name IN ('license','settings')") == "1122|3344", "license settings unchanged");
        var suffix = Path.GetFileNameWithoutExtension(backup).Substring(16);
        Assert(Scalar("SELECT hex(secret) FROM credentials_recovery_archive_" + suffix) == "000102FF", "archive ciphertext");
        Assert(Scalar("SELECT hex(value) FROM credential_meta_recovery_archive_" + suffix + " WHERE name='domain_local_key'") == "010203", "archive local key");
        Throws(() => CredentialVault.StartFreshScriptConfiguration(backup), "old backup cannot reset newer vault");
        var secondBackup = CredentialVault.BackupScriptConfigurationForRecovery();
        CredentialVault.StartFreshScriptConfiguration(secondBackup);
        Assert(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'credentials_recovery_archive_*'") == "2", "second recovery retains both generations");
        Assert(Scalar("SELECT hex(secret) FROM credentials_recovery_archive_" + suffix) == "000102FF", "second recovery preserves original ciphertext");
        Fixture(root, "rollback"); backup = CredentialVault.BackupScriptConfigurationForRecovery();
        Sql("CREATE TRIGGER stop_reset BEFORE UPDATE ON config BEGIN SELECT RAISE(ABORT,'synthetic commit failure'); END");
        backup = CredentialVault.BackupScriptConfigurationForRecovery();
        var rollbackBackup = backup; Throws(() => CredentialVault.StartFreshScriptConfiguration(rollbackBackup), "write failure rolls back");
        Assert(Scalar("SELECT hex(secret) FROM credentials") == "000102FF", "rollback original ciphertext");
        Assert(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'credentials_recovery_archive_*'") == "0", "rollback archive rename");
        Fixture(root, "changed"); backup = CredentialVault.BackupScriptConfigurationForRecovery();
        NativeDomainCrypto.BeforeCreate = () => Sql("UPDATE config SET overrides_json='newer'");
        var changedBackup = backup; Throws(() => CredentialVault.StartFreshScriptConfiguration(changedBackup), "concurrent relevant change rejected");
        Assert(Scalar("SELECT overrides_json FROM config") == "newer", "concurrent source preserved");
        Fixture(root, "tampered"); backup = CredentialVault.BackupScriptConfigurationForRecovery(); Sql("UPDATE credential_meta SET value=x'99' WHERE name='domain_local_key'", backup);
        var tamperedBackup = backup; Throws(() => CredentialVault.StartFreshScriptConfiguration(tamperedBackup), "tampered backup rejected");
        Assert(Scalar("SELECT hex(secret) FROM credentials") == "000102FF", "tampered backup no reset");
        LicenseRuntime.Reject = true; Throws(() => CredentialVault.BackupScriptConfigurationForRecovery(), "invalid protected root rejected");
        foreach (var missing in new[] { "credentials", "credential_meta" }) {
          Fixture(root, "missing-" + missing); Sql("DROP TABLE " + missing);
          var preserved = CredentialVault.BackupScriptConfigurationForRecovery();
          CredentialVault.StartFreshScriptConfiguration(preserved);
          Assert(Scalar("SELECT COUNT(*) FROM credentials") == "0", "missing table fresh credentials " + missing);
          Assert(Scalar("SELECT hex(value) FROM credential_meta WHERE name='domain_local_key'") == "090807", "missing table fresh custody " + missing);
          var retained = missing == "credentials" ? "credential_meta" : "credentials";
          Assert(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name='" + retained + "_recovery_archive_" + Path.GetFileNameWithoutExtension(preserved).Substring(16) + "'") == "1", "partial surviving table preserved " + missing);
        }
        Console.WriteLine("Passed " + checks + " synthetic vault recovery checks. No production data was accessed."); return 0;
      } catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
  }
}
