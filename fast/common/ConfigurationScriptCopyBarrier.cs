using System;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  // The barrier changes the EXISTING Core-authenticated configuration root. A removed,
  // rolled-back or modified plaintext row cannot authenticate as the barrier-bearing root.
  internal static class ConfigurationScriptCopyBarrier {
    internal const string SchemaSql = "CREATE TABLE IF NOT EXISTS config_script_copy_barrier(singleton INTEGER PRIMARY KEY CHECK(singleton=1),document_json TEXT NOT NULL)";
    internal const string SelectSql = "SELECT singleton,document_json,typeof(singleton),typeof(document_json),length(CAST(document_json AS BLOB)) FROM config_script_copy_barrier ORDER BY singleton LIMIT 2";
    private static readonly string[] Keys = { "operationId", "id", "newId", "libraryId", "ownerPath", "candidatePath", "canonicalRoot", "rootIdentity", "ownerIdentity", "candidateIdentity", "ownerHash", "beforeHash", "afterHash", "packageHash", "offset" };
    internal static JObject Read(SQLiteConnection db, SQLiteTransaction tx) {
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = "SELECT type FROM sqlite_master WHERE name='config_script_copy_barrier'";
        var type = command.ExecuteScalar(); if (type == null) return null;
        ConfigurationScriptTrust.Require((string)type == "table", "IDENTITY_REPAIR_BARRIER_PENDING"); command.CommandText = SelectSql;
        using (var reader = command.ExecuteReader()) {
          if (!reader.Read()) return null;
          ConfigurationScriptTrust.Require(reader.GetString(2) == "integer" && reader.GetInt64(0) == 1 && reader.GetString(3) == "text" && reader.GetInt64(4) > 0 && reader.GetInt64(4) <= 32768, "IDENTITY_REPAIR_BARRIER_PENDING");
          var json = reader.GetString(1); ConfigurationScriptTrust.Require(Encoding.UTF8.GetByteCount(json) == reader.GetInt64(4), "IDENTITY_REPAIR_BARRIER_PENDING");
          var barrier = ConfigurationRuntimeBridge.Parse(json, 32768); Validate(barrier);
          ConfigurationScriptTrust.Require(!reader.Read(), "IDENTITY_REPAIR_BARRIER_PENDING"); return barrier;
        }
      }
    }
    internal static void Validate(JObject barrier) {
      ConfigurationScriptTrust.Exact(barrier, Keys);
      foreach (var key in new[] { "operationId", "id", "newId", "libraryId" }) ConfigurationScriptTrust.Require(ConfigurationScriptTrust.Text(barrier[key]) && ConfigurationRuntimeBridge.Uuid((string)barrier[key]), "IDENTITY_REPAIR_BARRIER_PENDING");
      foreach (var key in new[] { "ownerPath", "candidatePath" }) ConfigurationScriptTrust.ValidateIdentity(new JObject {
        ["id"] = barrier["id"].DeepClone(), ["libraryId"] = barrier["libraryId"].DeepClone(), ["relativePath"] = barrier[key].DeepClone(), ["permissionBinding"] = ConfigurationScriptTrustSources.PermissionBinding });
      foreach (var key in new[] { "rootIdentity", "ownerHash", "beforeHash", "afterHash", "packageHash" }) ConfigurationScriptTrust.Require(ConfigurationScriptTrust.SourceHash(barrier[key]), "IDENTITY_REPAIR_BARRIER_PENDING");
      foreach (var key in new[] { "ownerIdentity", "candidateIdentity" }) ConfigurationScriptTrust.Require(ConfigurationScriptTrust.Text(barrier[key]) && System.Text.RegularExpressions.Regex.IsMatch((string)barrier[key], "^[0-9a-f]{8}:[0-9a-f]{16}$"), "IDENTITY_REPAIR_BARRIER_PENDING");
      var root = (string)barrier["canonicalRoot"];
      ConfigurationScriptTrust.Require(ConfigurationScriptTrust.Text(barrier["canonicalRoot"]) && root.Length <= 4096 && root.IndexOf('\0') < 0 && Path.IsPathRooted(root) && Path.GetFullPath(root) == root && root != Path.GetPathRoot(root) &&
        ConfigurationScriptTrust.Integer(barrier["offset"]) && (long)barrier["offset"] <= 2 * 1024 * 1024 - 22 && (string)barrier["id"] != (string)barrier["newId"] &&
        !string.Equals((string)barrier["ownerPath"], (string)barrier["candidatePath"], StringComparison.OrdinalIgnoreCase) && (string)barrier["ownerIdentity"] != (string)barrier["candidateIdentity"], "IDENTITY_REPAIR_BARRIER_PENDING");
    }
    internal static string ComposeRoot(string root, JObject barrier) {
      if (barrier == null) return root; Validate(barrier);
      return ConfigurationScriptTrust.Digest(new[] { "fastgoto.script-copy-barrier.root/v1", root }.Concat(Keys.Select(key => key == "offset" ? ((long)barrier[key]).ToString(CultureInfo.InvariantCulture) : (string)barrier[key])));
    }
    internal static void Write(SQLiteConnection db, SQLiteTransaction tx, JObject before, JObject after) {
      if (JToken.DeepEquals(before, after)) return;
      ConfigurationScriptTrust.Require(JToken.DeepEquals(Read(db, tx), before) && (before == null) != (after == null), "IDENTITY_REPAIR_BARRIER_PENDING");
      if (after != null) Validate(after);
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        if (after != null) { command.CommandText = SchemaSql; command.ExecuteNonQuery(); command.CommandText = "INSERT INTO config_script_copy_barrier(singleton,document_json) VALUES(1,@document)"; command.Parameters.AddWithValue("@document", after.ToString(Formatting.None)); }
        else { command.CommandText = "DELETE FROM config_script_copy_barrier WHERE singleton=1 AND document_json=@document"; command.Parameters.AddWithValue("@document", before.ToString(Formatting.None)); }
        ConfigurationScriptTrust.Require(command.ExecuteNonQuery() == 1, "IDENTITY_REPAIR_BARRIER_PENDING");
      }
    }
  }
}
