using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;

namespace fast {
  internal sealed partial class CredentialVault {
    internal sealed class BackupRetainedSecret {
      internal string Id, LibraryId, RelativePath, Field, Description;
      internal PreparedWrite Cipher;
      internal void Clear() => Cipher?.Clear();
    }
    internal const string BackupRetainedSchema = "CREATE TABLE IF NOT EXISTS config_backup_retained_secrets(id TEXT NOT NULL,library_id TEXT NOT NULL,relative_path TEXT NOT NULL,field TEXT NOT NULL,description TEXT NOT NULL,secret BLOB NOT NULL,PRIMARY KEY(id,library_id,relative_path,field));";
    internal static BackupRetainedSecret PrepareBackupRetainedSecret(string id, string library, string path, string field, string description, string secret) {
      LocalContentEncryption.ValidateStored(id, field, secret);
      if (!System.Threading.Monitor.IsEntered(Sync)) throw new VaultMaintenanceException();
      using (var db = OpenExistingReadOnly())
#pragma warning disable 618
      using (var tx = db.BeginTransaction(true))
#pragma warning restore 618
      using (var state = ReadExistingState(db, tx)) {
        if (state?.Local == null) throw new VaultMaintenanceException();
        var plain = Encoding.UTF8.GetBytes(secret); var contentChanged = true;
        if (HasBackupRetained(db, tx)) using (var c = db.CreateCommand()) {
          c.Transaction = tx; c.CommandText = "SELECT description,secret,length(secret) FROM config_backup_retained_secrets WHERE id=@id AND library_id=@library AND relative_path=@path AND field=@field";
          c.Parameters.AddWithValue("@id", id); c.Parameters.AddWithValue("@library", library); c.Parameters.AddWithValue("@path", path); c.Parameters.AddWithValue("@field", field);
          using (var r = c.ExecuteReader()) if (r.Read()) {
            if (r.GetInt64(2) <= 0 || r.GetInt64(2) > 4 * 1024 * 1024 + 1024) throw new VaultMaintenanceException();
            byte[] previous = null;
            try { previous = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, false, state.Local, RetainedContext(id, library, path, field, r.GetString(0)), (byte[])r[1]); contentChanged = !SameBytes(previous, plain); }
            finally { HostDataProtection.Clear(previous); }
          }
        }
        try { return new BackupRetainedSecret { Id = id, LibraryId = library, RelativePath = path, Field = field, Description = description,
          Cipher = new PreparedWrite { AppId = id, Id = field, Description = description, ContentChanged = contentChanged,
            DatabasePath = Path.GetFullPath(ExistingDatabasePath), MetadataStamp = (byte[])state.Stamp.Clone(),
            Encrypted = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, true, state.Local, RetainedContext(id, library, path, field, description), plain) } }; }
        finally { HostDataProtection.Clear(plain); }
      }
    }
    internal static void WriteBackupRetainedSecret(SQLiteConnection db, SQLiteTransaction tx, BackupRetainedSecret value) {
      ValidatePrepared(db, tx, new[] { value.Cipher });
      if (!value.Cipher.ContentChanged) return; // Do not re-encrypt unchanged semantic content merely to produce another backup.
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = BackupRetainedSchema; c.ExecuteNonQuery();
        c.CommandText = "INSERT INTO config_backup_retained_secrets(id,library_id,relative_path,field,description,secret) VALUES(@id,@library,@path,@field,@description,@secret) ON CONFLICT(id,library_id,relative_path,field) DO UPDATE SET description=excluded.description,secret=excluded.secret";
        c.Parameters.AddWithValue("@id", value.Id); c.Parameters.AddWithValue("@library", value.LibraryId); c.Parameters.AddWithValue("@path", value.RelativePath);
        c.Parameters.AddWithValue("@field", value.Field); c.Parameters.AddWithValue("@description", value.Description); c.Parameters.Add("@secret", System.Data.DbType.Binary).Value = value.Cipher.Encrypted; c.ExecuteNonQuery();
      }
    }
    internal static void RemoveBackupRetainedSecret(SQLiteConnection db, SQLiteTransaction tx, string id, string library, string path, string field) {
      if (!HasBackupRetained(db, tx)) return;
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = "DELETE FROM config_backup_retained_secrets WHERE id=@id AND library_id=@library AND relative_path=@path AND field=@field";
        c.Parameters.AddWithValue("@id", id); c.Parameters.AddWithValue("@library", library); c.Parameters.AddWithValue("@path", path); c.Parameters.AddWithValue("@field", field); c.ExecuteNonQuery();
      }
    }
    // Host-private plaintext only, immediately packed into the authenticated backup. Never returned to Node/Web.
    internal static JArray ReadBackupRetainedSecrets(SQLiteConnection db, SQLiteTransaction tx) {
      var result = new JArray(); if (!HasBackupRetained(db, tx)) return result;
      using (var state = ReadExistingState(db, tx)) {
        if (state?.Local == null) throw new VaultMaintenanceException();
        foreach (var row in ReadBackupRetainedCipherRows(db, tx)) {
          byte[] plain = null;
          try {
            plain = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, false, state.Local,
              RetainedContext(row.Id, row.LibraryId, row.RelativePath, row.Field, row.Description), row.Cipher.Encrypted);
            result.Add(new JObject { ["id"] = row.Id, ["libraryId"] = row.LibraryId, ["relativePath"] = row.RelativePath,
              ["field"] = row.Field, ["description"] = row.Description, ["value"] = new UTF8Encoding(false, true).GetString(plain) });
          } finally { HostDataProtection.Clear(plain); row.Clear(); }
        }
      }
      return result;
    }
    internal static byte[] BackupRetainedStamp(SQLiteConnection db, SQLiteTransaction tx) {
      if (!HasBackupRetained(db, tx)) return Array.Empty<byte>();
      using (var state = ReadExistingState(db, tx)) using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) {
        writer.Write("Fast.ConfigurationBackup.RetainedStamp.v1");
        var stamp = state?.Stamp ?? Array.Empty<byte>(); writer.Write(stamp.Length); writer.Write(stamp);
        foreach (var row in ReadBackupRetainedCipherRows(db, tx)) {
          try {
            writer.Write(row.Id); writer.Write(row.LibraryId); writer.Write(row.RelativePath); writer.Write(row.Field); writer.Write(row.Description);
            writer.Write(row.Cipher.Encrypted.Length); writer.Write(row.Cipher.Encrypted);
          } finally { row.Clear(); }
        }
        writer.Flush(); using (var sha = SHA256.Create()) return sha.ComputeHash(stream.ToArray());
      }
    }
    private static List<BackupRetainedSecret> ReadBackupRetainedCipherRows(SQLiteConnection db, SQLiteTransaction tx) {
      var result = new List<BackupRetainedSecret>(); long bytes = 0;
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = "SELECT id,library_id,relative_path,field,description,secret,length(secret),length(CAST(description AS BLOB)),length(CAST(relative_path AS BLOB)) FROM config_backup_retained_secrets ORDER BY id,library_id,relative_path,field LIMIT 30001";
        using (var r = c.ExecuteReader()) while (r.Read()) {
          var size = r.GetInt64(6); bytes += size;
          if (result.Count >= 30000 || size <= 0 || size > 4 * 1024 * 1024 + 1024 || bytes > 6 * 1024 * 1024 || r.GetInt64(7) > 1024 * 1024 || r.GetInt64(8) > 16384) throw new VaultMaintenanceException();
          var row = new BackupRetainedSecret { Id = r.GetString(0), LibraryId = r.GetString(1), RelativePath = r.GetString(2), Field = r.GetString(3), Description = r.GetString(4), Cipher = new PreparedWrite { Encrypted = (byte[])r[5] } };
          if (!ConfigurationRuntimeBridge.Uuid(row.Id) || !ConfigurationRuntimeBridge.Uuid(row.LibraryId) || row.Field.Length == 0 || row.Field.Length > 200) throw new VaultMaintenanceException();
          result.Add(row);
        }
      }
      return result;
    }
    private static bool HasBackupRetained(SQLiteConnection db, SQLiteTransaction tx) {
      using (var c = db.CreateCommand()) { c.Transaction = tx; c.CommandText = "SELECT type FROM sqlite_master WHERE name='config_backup_retained_secrets'";
        var kind = c.ExecuteScalar(); if (kind == null) return false; if ((string)kind != "table") throw new VaultMaintenanceException(); return true; }
    }
    // Uses existing-only credential custody. No new key, recovery setup, or backup-key dependency.
    internal static byte[] ScriptTrustReceiptProof(SQLiteConnection db, SQLiteTransaction tx, bool seal, string id, string intent, string json, byte[] proof) {
      using (var state = ReadExistingState(db, tx)) {
        if (state?.Local == null) throw new VaultMaintenanceException();
        var context = RetainedContext(id, intent, json, "receipt", "Fast.ScriptTrust.Receipt.v2");
        var result = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, seal, state.Local, context, seal ? Array.Empty<byte>() : proof);
        if (seal) return result;
        try { if (result.Length != 0) throw new VaultMaintenanceException(); return null; } finally { HostDataProtection.Clear(result); }
      }
    }
    internal static byte[] BackupRestoreReceiptProof(SQLiteConnection db, SQLiteTransaction tx, bool seal, string id, string intent, string json, byte[] proof) {
      using (var state = ReadExistingState(db, tx)) {
        if (state?.Local == null) throw new VaultMaintenanceException();
        var context = RetainedContext(id, intent, json, "receipt", "Fast.ConfigurationBackup.RestoreReceipt.v1");
        var result = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, seal, state.Local, context, seal ? Array.Empty<byte>() : proof);
        if (seal) return result;
        try { if (result.Length != 0) throw new VaultMaintenanceException(); return null; } finally { HostDataProtection.Clear(result); }
      }
    }
    internal static byte[] CreateBackupScopeProof(SQLiteConnection db, SQLiteTransaction tx, string id, string library, string path, string field) {
      using (var state = ReadExistingState(db, tx)) {
        if (state == null) return null;
        using (var c = db.CreateCommand()) {
          c.Transaction = tx; c.CommandText = "SELECT COUNT(*) FROM credentials WHERE app_id=@app AND id=@id";
          c.Parameters.AddWithValue("@app", id); c.Parameters.AddWithValue("@id", field); if (Convert.ToInt64(c.ExecuteScalar()) == 0) return null;
        }
        if (state.Local == null) throw new VaultMaintenanceException();
        return NativeDomainCrypto.Transform(ProtectionDomain.Credentials, true, state.Local,
          RetainedContext(id, library, path, field, "Fast.ConfigurationBackup.AdmittedScopeProof.v1"), Array.Empty<byte>());
      }
    }
    internal static void VerifyBackupScopeProof(SQLiteConnection db, SQLiteTransaction tx, string id, string library, string path, string field, byte[] proof) {
      byte[] empty = null;
      try {
        if (proof == null || proof.Length == 0 || proof.Length > 32768) throw new VaultMaintenanceException();
        using (var state = ReadExistingState(db, tx)) {
          if (state?.Local == null) throw new VaultMaintenanceException();
          empty = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, false, state.Local,
            RetainedContext(id, library, path, field, "Fast.ConfigurationBackup.AdmittedScopeProof.v1"), proof);
          if (empty.Length != 0) throw new VaultMaintenanceException();
        }
      } finally { HostDataProtection.Clear(empty); }
    }
    private static byte[] RetainedContext(string id, string library, string path, string field, string description) {
      using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) {
        writer.Write("Fast.ConfigurationBackup.RetainedSecret.v1"); writer.Write(id); writer.Write(library); writer.Write(path); writer.Write(field); writer.Write(description);
        writer.Flush(); using (var sha = SHA256.Create()) return sha.ComputeHash(stream.ToArray());
      }
    }
  }
}
