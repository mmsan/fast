using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal sealed partial class CredentialVault {
    /// <summary>Existing-custody rebind. No plaintext or proof is returned to Node/Web.</summary>
    internal sealed class IdentityBackupRebind : IDisposable {
      internal sealed class Item {
        internal string Table, Id, PreviousLibrary, Library, Previous, Next, Field, Description;
        internal byte[] Before;
        internal PreparedWrite After;
        internal void Clear() { HostDataProtection.Clear(Before); After?.Clear(); }
      }
      internal readonly List<Item> Items = new List<Item>();
      internal JArray Moves;
      internal void Revalidate(SQLiteConnection db, SQLiteTransaction tx) {
        ValidatePrepared(db, tx, Items.Select(item => item.After));
        // CAS the COMPLETE scoped sets, including initially empty sets. Checking captured rows
        // alone would miss a secret/scope added while a user considered an expiring review.
        foreach (var table in new[] { "config_backup_secret_scope", "config_backup_retained_secrets" }) {
          var exists = HasIdentityBindingTable(db, tx, table);
          foreach (JObject move in Moves) {
            var expected = Items.Count(item => item.Table == table && item.Id == (string)move["id"] && item.PreviousLibrary == (string)move["previousLibraryId"] && item.Previous == (string)move["previousRelativePath"]);
            if (!exists) { if (expected != 0) throw new VaultMaintenanceException(); continue; }
            using (var c = db.CreateCommand()) {
              c.Transaction = tx; c.CommandText = "SELECT COUNT(*) FROM " + table + " WHERE id=@id AND library_id=@library AND relative_path=@path";
              c.Parameters.AddWithValue("@id", (string)move["id"]); c.Parameters.AddWithValue("@library", (string)move["previousLibraryId"]); c.Parameters.AddWithValue("@path", (string)move["previousRelativePath"]);
              if (Convert.ToInt64(c.ExecuteScalar()) != expected) throw new VaultMaintenanceException();
              c.Parameters["@library"].Value = (string)move["libraryId"];
              c.Parameters["@path"].Value = (string)move["relativePath"];
              if (Convert.ToInt64(c.ExecuteScalar()) != 0) throw new VaultMaintenanceException();
            }
          }
        }
        foreach (var item in Items) using (var c = db.CreateCommand()) {
          c.Transaction = tx; var column = item.Table == "config_backup_secret_scope" ? "proof" : "secret";
          c.CommandText = "SELECT length(" + column + "),typeof(" + column + ")," + column + (column == "secret" ? ",length(CAST(description AS BLOB)),description" : ",0,''") + " FROM " + item.Table + " WHERE id=@id AND library_id=@previousLibrary AND relative_path=@previous AND field=@field";
          BindIdentityRebind(c, item);
          using (var r = c.ExecuteReader()) {
            if (!r.Read() || r.GetInt64(0) != item.Before.Length || r.GetString(1) != "blob" || r.GetInt64(3) > 1024 * 1024 || !(r[2] is byte[] cipher) || !SameBytes(cipher, item.Before) || r.GetString(4) != item.Description || r.Read()) throw new VaultMaintenanceException();
          }
          c.CommandText = "SELECT COUNT(*) FROM " + item.Table + " WHERE id=@id AND library_id=@library AND relative_path=@next AND field=@field";
          if (Convert.ToInt64(c.ExecuteScalar()) != 0) throw new VaultMaintenanceException();
        }
      }
      internal void Write(SQLiteConnection db, SQLiteTransaction tx) {
        Revalidate(db, tx);
        foreach (var item in Items) using (var c = db.CreateCommand()) {
          c.Transaction = tx; var column = item.Table == "config_backup_secret_scope" ? "proof" : "secret";
          c.CommandText = "UPDATE " + item.Table + " SET library_id=@library,relative_path=@next," + column + "=@after WHERE id=@id AND library_id=@previousLibrary AND relative_path=@previous AND field=@field AND " + column + "=@before";
          BindIdentityRebind(c, item); c.Parameters.Add("@before", DbType.Binary).Value = item.Before; c.Parameters.Add("@after", DbType.Binary).Value = item.After.Encrypted;
          if (c.ExecuteNonQuery() != 1) throw new VaultMaintenanceException();
        }
      }
      public void Dispose() { foreach (var item in Items) item.Clear(); Items.Clear(); Moves?.Clear(); }
    }
    private static bool HasIdentityBindingTable(SQLiteConnection db, SQLiteTransaction tx, string table) {
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = "SELECT type FROM sqlite_master WHERE name=@table"; c.Parameters.AddWithValue("@table", table);
        var type = c.ExecuteScalar(); if (type == null) return false; if ((string)type != "table") throw new VaultMaintenanceException(); return true;
      }
    }
    private static void BindIdentityRebind(SQLiteCommand command, IdentityBackupRebind.Item item) {
      command.Parameters.AddWithValue("@id", item.Id); command.Parameters.AddWithValue("@library", item.Library);
      command.Parameters.AddWithValue("@previousLibrary", item.PreviousLibrary);
      command.Parameters.AddWithValue("@previous", item.Previous); command.Parameters.AddWithValue("@next", item.Next); command.Parameters.AddWithValue("@field", item.Field);
    }
    internal static IdentityBackupRebind PrepareIdentityBackupRebind(SQLiteConnection db, SQLiteTransaction tx, JArray moves) {
      if (!System.Threading.Monitor.IsEntered(Sync)) throw new VaultMaintenanceException();
      var result = new IdentityBackupRebind { Moves = (JArray)moves.DeepClone() }; long budget = 0;
      try {
        foreach (var table in new[] { "config_backup_secret_scope", "config_backup_retained_secrets" }) {
          using (var c = db.CreateCommand()) {
            c.Transaction = tx; c.CommandText = "SELECT type FROM sqlite_master WHERE name=@table"; c.Parameters.AddWithValue("@table", table);
            var type = c.ExecuteScalar(); if (type == null) continue; if ((string)type != "table") throw new VaultMaintenanceException();
          }
          foreach (JObject move in moves) using (var c = db.CreateCommand()) {
            var retained = table == "config_backup_retained_secrets";
            c.Transaction = tx; c.CommandText = retained
              ? "SELECT field,description,secret,typeof(field),length(CAST(field AS BLOB)),typeof(description),length(CAST(description AS BLOB)),typeof(secret),length(secret) FROM config_backup_retained_secrets WHERE id=@id AND library_id=@library AND relative_path=@previous ORDER BY field LIMIT 513"
              : "SELECT field,'',proof,typeof(field),length(CAST(field AS BLOB)),'text',0,typeof(proof),length(proof) FROM config_backup_secret_scope WHERE id=@id AND library_id=@library AND relative_path=@previous ORDER BY field LIMIT 513";
            c.Parameters.AddWithValue("@id", (string)move["id"]); c.Parameters.AddWithValue("@library", (string)move["previousLibraryId"]); c.Parameters.AddWithValue("@previous", (string)move["previousRelativePath"]);
            var count = 0;
            using (var r = c.ExecuteReader()) while (r.Read()) {
              var size = r.GetInt64(8); budget += size + r.GetInt64(4) + r.GetInt64(6);
              if (++count > 512 || result.Items.Count >= 30000 || r.GetString(3) != "text" || r.GetInt64(4) < 1 || r.GetInt64(4) > 800 || r.GetString(5) != "text" || r.GetInt64(6) > 1024 * 1024 ||
                r.GetString(7) != "blob" || size <= 0 || size > (retained ? 4 * 1024 * 1024 + 1024 : 32768) || budget > 16 * 1024 * 1024) throw new VaultMaintenanceException();
              result.Items.Add(new IdentityBackupRebind.Item { Table = table, Id = (string)move["id"], PreviousLibrary = (string)move["previousLibraryId"], Library = (string)move["libraryId"],
                Previous = (string)move["previousRelativePath"], Next = (string)move["relativePath"], Field = r.GetString(0), Description = r.GetString(1), Before = (byte[])r[2] });
            }
          }
        }
        if (result.Items.Count == 0) { result.Revalidate(db, tx); return result; }
        using (var state = ReadExistingState(db, tx)) {
          if (state?.Local == null) throw new VaultMaintenanceException();
          foreach (var item in result.Items) {
            byte[] plain = null;
            var scope = item.Table == "config_backup_secret_scope";
            var description = scope ? "Fast.ConfigurationBackup.AdmittedScopeProof.v1" : item.Description;
            try {
              plain = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, false, state.Local,
                RetainedContext(item.Id, item.PreviousLibrary, item.Previous, item.Field, description), item.Before);
              if (scope && plain.Length != 0) throw new VaultMaintenanceException();
              item.After = new PreparedWrite { AppId = item.Id, Id = item.Field, Description = item.Description, ContentChanged = true,
                DatabasePath = Path.GetFullPath(ExistingDatabasePath), MetadataStamp = (byte[])state.Stamp.Clone(),
                Encrypted = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, true, state.Local,
                  RetainedContext(item.Id, item.Library, item.Next, item.Field, description), plain) };
            } finally { HostDataProtection.Clear(plain); }
          }
        }
        result.Revalidate(db, tx); return result;
      } catch { result.Dispose(); throw; }
    }
  }

  internal static partial class ConfigurationRuntimeBridge {
    private sealed class IdentityBackupBindings : IDisposable {
      internal CredentialVault.IdentityBackupRebind Secrets;
      internal JArray RetainedBefore, RetainedAfter;
      internal void Revalidate(SQLiteConnection db, SQLiteTransaction tx) {
        Require(JToken.DeepEquals(ReadBackupRetained(db, tx), RetainedBefore), "TRUST_IDENTITY_CHANGED");
        Secrets.Revalidate(db, tx);
      }
      internal void Write(SQLiteConnection db, SQLiteTransaction tx) {
        Revalidate(db, tx); Secrets.Write(db, tx);
        if (!JToken.DeepEquals(RetainedBefore, RetainedAfter)) WriteBackupRetained(db, tx, RetainedAfter);
      }
      public void Dispose() { Secrets?.Dispose(); }
    }
    private static IdentityBackupBindings PrepareIdentityBackupBindings(SQLiteConnection db, SQLiteTransaction tx, JArray moves) {
      var before = ReadBackupRetained(db, tx); var after = (JArray)before.DeepClone();
      foreach (JObject move in moves) {
        var row = after.OfType<JObject>().SingleOrDefault(record => (string)record["id"] == (string)move["id"] &&
          (string)record["libraryId"] == (string)move["previousLibraryId"] && (string)record["relativePath"] == (string)move["previousRelativePath"]);
        if (row == null) continue;
        Require(!after.OfType<JObject>().Any(record => (string)record["id"] == (string)move["id"] &&
          (string)record["libraryId"] == (string)move["libraryId"] && (string)record["relativePath"] == (string)move["relativePath"]), "TRUST_IDENTITY_METADATA_CONFLICT");
        row["libraryId"] = move["libraryId"].DeepClone(); row["relativePath"] = move["relativePath"].DeepClone();
      }
      ValidateRetainedRecords(after);
      return new IdentityBackupBindings { RetainedBefore = before, RetainedAfter = after, Secrets = CredentialVault.PrepareIdentityBackupRebind(db, tx, moves) };
    }
  }
}
