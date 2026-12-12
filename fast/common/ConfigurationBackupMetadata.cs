using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class ConfigurationRuntimeBridge {
    private const string BackupMetadataSchema =
      "CREATE TABLE IF NOT EXISTS config_backup_metadata(id TEXT PRIMARY KEY,choice_json TEXT,metadata_json TEXT);" +
      "CREATE TABLE IF NOT EXISTS config_backup_retained(id TEXT NOT NULL,library_id TEXT NOT NULL,relative_path TEXT NOT NULL,document_json TEXT NOT NULL,PRIMARY KEY(id,library_id,relative_path));";
    private const string BackupStateSchema =
      "CREATE TABLE IF NOT EXISTS config_backup_state(singleton INTEGER PRIMARY KEY CHECK(singleton=1),directory TEXT,directory_identity TEXT,owner_id TEXT,pending_snapshot TEXT,last_snapshot TEXT);" +
      "CREATE TABLE IF NOT EXISTS config_backup_files(owner_id TEXT NOT NULL,backup_id TEXT NOT NULL,name TEXT NOT NULL,sha256 TEXT NOT NULL,created_at INTEGER NOT NULL,PRIMARY KEY(owner_id,backup_id));";

    // Bookkeeping only. These preferences NEVER grant execution and cannot replace protected config.state.
    private static void ValidateChoice(JToken token) {
      var choice = token as JObject; Require(choice != null, "INVALID_BACKUP_METADATA");
      Shape(choice, "enabledPreference", "source");
      Require(choice.Count == 2 && choice["enabledPreference"]?.Type == JTokenType.Boolean &&
        ((string)choice["source"] == "manual" || (string)choice["source"] == "restored"), "INVALID_BACKUP_METADATA");
    }
    private static void ValidateBackupMetadata(JToken token) {
      var value = token as JObject; Require(value != null, "INVALID_BACKUP_METADATA"); Shape(value, "types", "inactiveFields", "inactiveSince");
      Require(value["types"] is JObject && value["inactiveFields"] is JObject && value["inactiveSince"] != null, "INVALID_BACKUP_METADATA");
      ValidateInactiveTime(value["inactiveSince"]);
      var types = (JObject)value["types"]; var inactive = (JObject)value["inactiveFields"];
      Require(types.Count <= 128 && inactive.Count <= 128, "STORAGE_LIMIT");
      foreach (var property in types.Properties()) Require(Field(property.Name) && property.Value.Type == JTokenType.String &&
        ((string)property.Value).Length > 0 && ((string)property.Value).Length <= 64 &&
        (string)property.Value != "secret" && (string)property.Value != "token" && !((string)property.Value).StartsWith("map<", StringComparison.Ordinal), "INVALID_BACKUP_METADATA");
      foreach (var property in inactive.Properties()) { Require(Field(property.Name), "INVALID_BACKUP_METADATA"); ValidateInactiveTime(property.Value); }
      CheckTree(value);
    }
    private static void ValidateInactiveTime(JToken value) => Require(value != null && (value.Type == JTokenType.Null ||
      value.Type == JTokenType.Integer && (long)value >= 0 && (long)value <= 253402300799999L), "INVALID_BACKUP_METADATA");
    private static JObject ValidateBackupDocument(JToken token) {
      var document = token as JObject; Require(document != null, "BACKUP_FORMAT_INVALID"); Shape(document, "format", "records");
      Require(document["format"]?.Type == JTokenType.Integer && (int)document["format"] == 1, "BACKUP_FORMAT_UNSUPPORTED");
      ValidateRetainedRecords(document["records"]); return document;
    }
    private static JArray ValidateRetainedRecords(JToken token) {
      var records = token as JArray; Require(records != null && records.Count <= MaxRows &&
        Encoding.UTF8.GetByteCount(records.ToString(Formatting.None)) <= 4 * 1024 * 1024, "BACKUP_LIMIT");
      var seen = new HashSet<string>(StringComparer.Ordinal);
      foreach (var item in records) {
        var record = item as JObject; Require(record != null, "BACKUP_FORMAT_INVALID");
        Shape(record, "id", "libraryId", "relativePath", "enabledPreference", "configuration", "inactiveSince");
        Require(Uuid(Text(record, "id", 36)) && Uuid(Text(record, "libraryId", 36)) && RelativePath(Text(record, "relativePath", 4096)), "IDENTITY_INVALID");
        Require(seen.Add((string)record["id"] + "\n" + (string)record["libraryId"] + "\n" + (string)record["relativePath"]), "IDENTITY_CONFLICT");
        Require(record["enabledPreference"] != null && (record["enabledPreference"].Type == JTokenType.Null || record["enabledPreference"].Type == JTokenType.Boolean), "BACKUP_FORMAT_INVALID");
        var config = record["configuration"] as JObject; Require(config != null, "BACKUP_FORMAT_INVALID");
        Shape(config, "values", "aliases", "yaml", "types", "inactiveFields");
        Require(config["values"] is JObject && config["aliases"] is JObject && config["yaml"] is JObject, "BACKUP_FORMAT_INVALID");
        ValidateBackupMetadata(new JObject { ["types"] = config["types"]?.DeepClone(), ["inactiveFields"] = config["inactiveFields"]?.DeepClone(), ["inactiveSince"] = record["inactiveSince"]?.DeepClone() });
        foreach (var property in ((JObject)config["yaml"]).Properties()) Require(Field(property.Name) && property.Value.Type == JTokenType.String &&
          Encoding.UTF8.GetByteCount((string)property.Value) <= 128 * 1024, "BACKUP_FORMAT_INVALID");
        foreach (var property in ((JObject)config["values"]).Properties())
          Require(Field(property.Name) && config["types"][property.Name] != null && !IsBackupSecretType(config["types"][property.Name]), "SECRET_IN_ORDINARY_VALUES");
        foreach (var property in ((JObject)config["yaml"]).Properties()) Require(!IsBackupSecretType(config["types"][property.Name]), "SECRET_IN_ORDINARY_VALUES");
        CheckTree(record);
      }
      return records;
    }
    private static void ReadBackupRowMetadata(SQLiteConnection db, SQLiteTransaction tx, JArray rows) {
      if (!HasTable(db, tx, "config_backup_metadata")) return;
      var byId = rows.OfType<JObject>().ToDictionary(row => (string)row["id"], StringComparer.Ordinal);
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = "SELECT id,choice_json,metadata_json,length(CAST(choice_json AS BLOB)),length(CAST(metadata_json AS BLOB)) FROM config_backup_metadata ORDER BY id COLLATE BINARY LIMIT 20001";
        var count = 0; long bytes = 0;
        using (var r = c.ExecuteReader()) while (r.Read()) {
          Require(++count <= MaxRows && Uuid(r.GetString(0)), "STORAGE_INVALID");
          Require(byId.TryGetValue(r.GetString(0), out var row), "STORAGE_INVALID");
          if (!r.IsDBNull(1)) { Require(r.GetInt64(3) <= 1024, "STORAGE_LIMIT"); var choice = Parse(r.GetString(1), 1024); ValidateChoice(choice); row["choice"] = choice; }
          if (!r.IsDBNull(2)) { var length = r.GetInt64(4); bytes += length; Require(length <= 65536 && bytes <= 2 * 1024 * 1024, "STORAGE_LIMIT");
            var metadata = Parse(r.GetString(2), 65536); ValidateBackupMetadata(metadata); row["backupMetadata"] = metadata; }
        }
      }
    }
    private static JArray ReadBackupRetained(SQLiteConnection db, SQLiteTransaction tx) {
      var records = new JArray(); if (!HasTable(db, tx, "config_backup_retained")) return records;
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = "SELECT id,library_id,relative_path,document_json,length(CAST(document_json AS BLOB)) FROM config_backup_retained ORDER BY id COLLATE BINARY,library_id COLLATE BINARY,relative_path COLLATE BINARY LIMIT 20001";
        long bytes = 0; using (var r = c.ExecuteReader()) while (r.Read()) {
          bytes += r.GetInt64(4); Require(bytes <= 4 * 1024 * 1024 && records.Count < MaxRows, "STORAGE_LIMIT");
          var record = Parse(r.GetString(3)); Require((string)record["id"] == r.GetString(0) && (string)record["libraryId"] == r.GetString(1) && (string)record["relativePath"] == r.GetString(2), "STORAGE_INVALID"); records.Add(record);
        }
      }
      return ValidateRetainedRecords(records);
    }
    private static void WriteBackupRowMetadata(SQLiteConnection db, SQLiteTransaction tx, JObject plan) {
      if (plan["choice"] == null && plan["backupMetadata"] == null) return;
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = BackupMetadataSchema; c.ExecuteNonQuery();
        c.CommandText = "INSERT INTO config_backup_metadata(id,choice_json,metadata_json) VALUES(@id,@choice,@metadata) ON CONFLICT(id) DO UPDATE SET choice_json=COALESCE(excluded.choice_json,config_backup_metadata.choice_json),metadata_json=COALESCE(excluded.metadata_json,config_backup_metadata.metadata_json)";
        c.Parameters.AddWithValue("@id", (string)plan["id"]); c.Parameters.AddWithValue("@choice", (object)plan["choice"]?.ToString(Formatting.None) ?? DBNull.Value);
        c.Parameters.AddWithValue("@metadata", (object)plan["backupMetadata"]?.ToString(Formatting.None) ?? DBNull.Value); c.ExecuteNonQuery();
      }
    }
    private static void WriteBackupRetained(SQLiteConnection db, SQLiteTransaction tx, JToken value) {
      if (value == null) return; var records = ValidateRetainedRecords(value);
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = BackupMetadataSchema + "DELETE FROM config_backup_retained"; c.ExecuteNonQuery();
        c.CommandText = "INSERT INTO config_backup_retained(id,library_id,relative_path,document_json) VALUES(@id,@library,@path,@json)";
        foreach (JObject record in records) {
          c.Parameters.Clear(); c.Parameters.AddWithValue("@id", (string)record["id"]); c.Parameters.AddWithValue("@library", (string)record["libraryId"]);
          c.Parameters.AddWithValue("@path", (string)record["relativePath"]); c.Parameters.AddWithValue("@json", record.ToString(Formatting.None)); c.ExecuteNonQuery();
        }
      }
    }
    private static void ValidateRetiredSecretResets(SQLiteConnection db, SQLiteTransaction tx, JObject plan, JObject old) {
      foreach (var field in (plan["retiredSecretResets"] as JArray ?? new JArray())) {
        var key = (string)field;
        Require(old != null && IsBackupSecretType(old["backupMetadata"]?["types"]?[key]) && plan["backupMetadata"] is JObject &&
          !IsBackupSecretType(plan["backupMetadata"]["types"]?[key]) && HasTable(db, tx, "config_backup_secret_scope"), "RETIRED_SECRET_SCOPE_INVALID");
        using (var c = db.CreateCommand()) {
          c.Transaction = tx; c.CommandText = "SELECT proof FROM config_backup_secret_scope WHERE id=@id AND library_id=@library AND relative_path=@path AND field=@field";
          c.Parameters.AddWithValue("@id", (string)plan["id"]); c.Parameters.AddWithValue("@library", (string)plan["libraryId"]); c.Parameters.AddWithValue("@path", (string)plan["relativePath"]); c.Parameters.AddWithValue("@field", key);
          var proof = c.ExecuteScalar() as byte[]; Require(proof != null, "RETIRED_SECRET_SCOPE_INVALID");
          CredentialVault.VerifyBackupScopeProof(db, tx, (string)plan["id"], (string)plan["libraryId"], (string)plan["relativePath"], key, proof);
        }
      }
    }
    private static void ApplyRetiredSecretResets(SQLiteConnection db, SQLiteTransaction tx, JObject plan) {
      foreach (var field in (plan["retiredSecretResets"] as JArray ?? new JArray())) {
        CredentialVault.RemoveBackupRetainedSecret(db, tx, (string)plan["id"], (string)plan["libraryId"], (string)plan["relativePath"], (string)field);
        using (var c = db.CreateCommand()) {
          c.Transaction = tx; c.CommandText = "DELETE FROM config_backup_secret_scope WHERE id=@id AND library_id=@library AND relative_path=@path AND field=@field";
          c.Parameters.AddWithValue("@id", (string)plan["id"]); c.Parameters.AddWithValue("@library", (string)plan["libraryId"]); c.Parameters.AddWithValue("@path", (string)plan["relativePath"]); c.Parameters.AddWithValue("@field", (string)field); c.ExecuteNonQuery();
        }
      }
    }

    private static bool IsBackupSecretType(JToken value) => value?.Type == JTokenType.String && (string)value == "password";
    private static void PersistBackupScope(SQLiteConnection db, SQLiteTransaction tx, JArray targets) {
      if (targets.Count == 0) return;
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = "CREATE TABLE IF NOT EXISTS config_backup_secret_scope(id TEXT NOT NULL,library_id TEXT NOT NULL,relative_path TEXT NOT NULL,field TEXT NOT NULL,proof BLOB NOT NULL,PRIMARY KEY(id,library_id,relative_path,field));"; c.ExecuteNonQuery();
        c.CommandText = "INSERT INTO config_backup_secret_scope(id,library_id,relative_path,field,proof) SELECT @id,@library,@path,@field,@proof WHERE EXISTS(SELECT 1 FROM config WHERE id=@id AND library_id=@library AND relative_path=@path) ON CONFLICT(id,library_id,relative_path,field) DO NOTHING";
        foreach (JObject target in targets) foreach (var field in (JArray)target["fields"]) {
          var proof = CredentialVault.CreateBackupScopeProof(db, tx, (string)target["id"], (string)target["libraryId"], (string)target["relativePath"], (string)field);
          if (proof == null) continue;
          try {
            c.Parameters.Clear(); c.Parameters.AddWithValue("@id", (string)target["id"]); c.Parameters.AddWithValue("@library", (string)target["libraryId"]);
            c.Parameters.AddWithValue("@path", (string)target["relativePath"]); c.Parameters.AddWithValue("@field", (string)field);
            c.Parameters.Add("@proof", System.Data.DbType.Binary).Value = proof; c.ExecuteNonQuery();
          } finally { HostDataProtection.Clear(proof); }
        }
      }
    }
    // Historical scope comes only from successfully committed, already-admitted fixed snapshot targets, not mutable type metadata or vault enumeration.
    private static JArray AugmentBackupTargets(SQLiteConnection db, SQLiteTransaction tx, JArray current) {
      var byId = current.OfType<JObject>().ToDictionary(BackupIdentity, item => (JObject)item.DeepClone(), StringComparer.Ordinal);
      if (HasTable(db, tx, "config_backup_secret_scope")) using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = "SELECT s.id,s.library_id,s.relative_path,s.field,s.proof,length(s.proof) FROM config_backup_secret_scope s INNER JOIN config c ON c.id=s.id AND c.library_id=s.library_id AND c.relative_path=s.relative_path ORDER BY s.id,s.library_id,s.relative_path,s.field LIMIT 30001";
        var count = 0; using (var r = c.ExecuteReader()) while (r.Read()) {
          Require(++count <= 30000, "BACKUP_SCOPE_LIMIT");
          var item = new JObject { ["id"] = r.GetString(0), ["libraryId"] = r.GetString(1), ["relativePath"] = r.GetString(2), ["fields"] = new JArray() };
          Require(Uuid((string)item["id"]) && Uuid((string)item["libraryId"]) && RelativePath((string)item["relativePath"]) && Field(r.GetString(3)), "BACKUP_STORAGE_INVALID");
          Require(!r.IsDBNull(5) && r.GetInt64(5) > 0 && r.GetInt64(5) <= 32768 && r[4] is byte[], "BACKUP_SCOPE_INVALID");
          CredentialVault.VerifyBackupScopeProof(db, tx, (string)item["id"], (string)item["libraryId"], (string)item["relativePath"], r.GetString(3), (byte[])r[4]);
          if (!byId.TryGetValue(BackupIdentity(item), out var target)) { target = item; byId.Add(BackupIdentity(item), item); }
          var fields = (JArray)target["fields"]; if (!fields.Any(value => (string)value == r.GetString(3))) fields.Add(r.GetString(3));
          Require(fields.Count <= 512 && byId.Count <= MaxRows, "BACKUP_SCOPE_LIMIT");
        }
      }
      return new JArray(byId.Values.OrderBy(BackupIdentity, StringComparer.Ordinal).Select(item => {
        item["fields"] = new JArray(((JArray)item["fields"]).Select(field => (string)field).OrderBy(field => field, StringComparer.Ordinal)); return item;
      }));
    }
    private static JArray ReadRetainedSecretPresence(SQLiteConnection db, SQLiteTransaction tx) {
      var result = new JArray(); if (!HasTable(db, tx, "config_backup_retained_secrets")) return result;
      var groups = new Dictionary<string, JObject>(StringComparer.Ordinal);
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = "SELECT id,library_id,relative_path,field FROM config_backup_retained_secrets ORDER BY id,library_id,relative_path,field LIMIT 30001";
        var count = 0; using (var r = c.ExecuteReader()) while (r.Read()) {
          Require(++count <= 30000, "BACKUP_LIMIT");
          var item = new JObject { ["id"] = r.GetString(0), ["libraryId"] = r.GetString(1), ["relativePath"] = r.GetString(2), ["fields"] = new JArray() };
          Require(Uuid((string)item["id"]) && Uuid((string)item["libraryId"]) && RelativePath((string)item["relativePath"]) && Field(r.GetString(3)), "BACKUP_STORAGE_INVALID");
          if (!groups.TryGetValue(BackupIdentity(item), out var group)) { group = item; groups.Add(BackupIdentity(item), group); }
          ((JArray)group["fields"]).Add(r.GetString(3)); Require(((JArray)group["fields"]).Count <= 128, "BACKUP_LIMIT");
        }
      }
      foreach (var item in groups.Values) result.Add(item); return result;
    }
    /// <summary>Prunes expired retained ciphertext only while the complete identity inventory is resolved.</summary>
    private static void PruneRetainedSecrets(SQLiteConnection db, SQLiteTransaction tx, JArray beforeRows, JArray beforeRetained, JArray afterRows, JArray afterRetained) {
      if (PendingIdentityMoves.Count != 0) return;
      var before = BackupRetentionEvidence(beforeRows, beforeRetained); var after = BackupRetentionEvidence(afterRows, afterRetained);
      var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
      foreach (JObject presence in ReadRetainedSecretPresence(db, tx)) foreach (var field in (JArray)presence["fields"]) {
        var identity = BackupIdentity(presence); if (!before.TryGetValue(identity, out var old)) continue;
        after.TryGetValue(identity, out var next); var key = (string)field;
        var removed = next == null || next["types"]?[key] == null;
        var since = old["inactiveSince"]?.Type == JTokenType.Integer ? (long?)old["inactiveSince"] :
          old["inactiveFields"]?[key]?.Type == JTokenType.Integer ? (long?)old["inactiveFields"][key] : null;
        if (removed && since.HasValue && now - since.Value >= 30L * 24 * 60 * 60 * 1000)
          CredentialVault.RemoveBackupRetainedSecret(db, tx, (string)presence["id"], (string)presence["libraryId"], (string)presence["relativePath"], key);
      }
    }
    private static Dictionary<string, JObject> BackupRetentionEvidence(JArray rows, JArray retained) {
      var result = new Dictionary<string, JObject>(StringComparer.Ordinal);
      foreach (JObject row in rows) if (row["backupMetadata"] is JObject metadata) result[BackupIdentity(row)] = metadata;
      foreach (JObject record in retained) result[BackupIdentity(record)] = new JObject { ["types"] = record["configuration"]["types"].DeepClone(),
        ["inactiveFields"] = record["configuration"]["inactiveFields"].DeepClone(), ["inactiveSince"] = record["inactiveSince"].DeepClone() };
      return result;
    }

    private static JArray BackupSemanticRows(JArray rows) => new JArray(rows.OfType<JObject>().Select(row => {
      var copy = (JObject)row.DeepClone(); copy.Remove("revision"); copy.Remove("updatedAt"); return copy;
    }));
    private static void MarkBackupPending(SQLiteConnection db, SQLiteTransaction tx, string snapshot) {
      using (var c = db.CreateCommand()) {
        c.Transaction = tx; c.CommandText = BackupStateSchema; c.ExecuteNonQuery();
        c.CommandText = "INSERT INTO config_backup_state(singleton,pending_snapshot) VALUES(1,@snapshot) ON CONFLICT(singleton) DO UPDATE SET pending_snapshot=excluded.pending_snapshot";
        c.Parameters.AddWithValue("@snapshot", snapshot); c.ExecuteNonQuery();
      }
    }
  }
}
