using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>
  /// Script-trust v2 storage/commitment source candidate. This is NOT config-protected
  /// format 2 (which protects backup choices). An absent schema is inactive/strict;
  /// an installed policy is composed into every current configuration root. Partial
  /// schemas or mismatched native envelopes fail closed; no automatic migration.
  /// </summary>
  internal static class ConfigurationScriptTrust {
    internal const int Protocol = 2;
    internal const long MaxInteger = 9007199254740991L;
    internal const long TemporaryMilliseconds = 3600000;
    internal const int MaxRows = 20000, MaxRoots = 64, MaxDocumentBytes = 16 * 1024 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    internal const string SchemaSql =
      "CREATE TABLE config_script_trust_state(singleton INTEGER PRIMARY KEY CHECK(singleton=1),protocol INTEGER NOT NULL CHECK(protocol=2),revision INTEGER NOT NULL CHECK(revision>=0 AND revision<=9007199254740991),mode TEXT NOT NULL CHECK(mode IN ('strict','developer')),clock_high_water_ms INTEGER NOT NULL CHECK(clock_high_water_ms>=0 AND clock_high_water_ms<=9007199254740991),policy_sha256 TEXT NOT NULL);" +
      "CREATE TABLE config_script_trust_roots(library_id TEXT PRIMARY KEY COLLATE BINARY,canonical_path TEXT NOT NULL);" +
      "CREATE TABLE config_script_trust_rows(id TEXT PRIMARY KEY COLLATE BINARY,library_id TEXT NOT NULL,relative_path TEXT NOT NULL,permission_binding TEXT NOT NULL,manual_state TEXT NOT NULL CHECK(manual_state IN ('unset','enabled','disabled')),source_current TEXT,source_previous TEXT,source_older TEXT,temporary_source TEXT,temporary_issued_ms INTEGER,temporary_expires_ms INTEGER);";
    internal const string SelectStateSql = "SELECT singleton,protocol,revision,mode,clock_high_water_ms,policy_sha256,typeof(singleton),typeof(protocol),typeof(revision),typeof(mode),length(CAST(mode AS BLOB)),typeof(clock_high_water_ms),typeof(policy_sha256),length(CAST(policy_sha256 AS BLOB)) FROM config_script_trust_state ORDER BY singleton LIMIT 2";
    internal const string SelectRootsSql = "SELECT library_id,canonical_path,typeof(library_id),length(CAST(library_id AS BLOB)),typeof(canonical_path),length(CAST(canonical_path AS BLOB)) FROM config_script_trust_roots ORDER BY library_id COLLATE BINARY LIMIT 65";
    internal const string SelectRowsSql = "SELECT id,library_id,relative_path,permission_binding,manual_state,source_current,source_previous,source_older,temporary_source,temporary_issued_ms,temporary_expires_ms,typeof(id),length(CAST(id AS BLOB)),typeof(library_id),length(CAST(library_id AS BLOB)),typeof(relative_path),length(CAST(relative_path AS BLOB)),typeof(permission_binding),length(CAST(permission_binding AS BLOB)),typeof(manual_state),length(CAST(manual_state AS BLOB)),typeof(source_current),length(CAST(source_current AS BLOB)),typeof(source_previous),length(CAST(source_previous AS BLOB)),typeof(source_older),length(CAST(source_older AS BLOB)),typeof(temporary_source),length(CAST(temporary_source AS BLOB)),typeof(temporary_issued_ms),typeof(temporary_expires_ms) FROM config_script_trust_rows ORDER BY id COLLATE BINARY LIMIT 20001";
    internal const string InsertStateSql = "INSERT INTO config_script_trust_state(singleton,protocol,revision,mode,clock_high_water_ms,policy_sha256) VALUES(1,2,@revision,@mode,@clock,@hash) ON CONFLICT(singleton) DO UPDATE SET revision=excluded.revision,mode=excluded.mode,clock_high_water_ms=excluded.clock_high_water_ms,policy_sha256=excluded.policy_sha256";
    internal const string InsertRootSql = "INSERT INTO config_script_trust_roots(library_id,canonical_path) VALUES(@library,@path)";
    internal const string InsertRowSql = "INSERT INTO config_script_trust_rows(id,library_id,relative_path,permission_binding,manual_state,source_current,source_previous,source_older,temporary_source,temporary_issued_ms,temporary_expires_ms) VALUES(@id,@library,@path,@permission,@manual,@current,@previous,@older,@temporary,@issued,@expires) ON CONFLICT(id) DO UPDATE SET library_id=excluded.library_id,relative_path=excluded.relative_path,permission_binding=excluded.permission_binding,manual_state=excluded.manual_state,source_current=excluded.source_current,source_previous=excluded.source_previous,source_older=excluded.source_older,temporary_source=excluded.temporary_source,temporary_issued_ms=excluded.temporary_issued_ms,temporary_expires_ms=excluded.temporary_expires_ms";

    internal sealed class TrustException : InvalidOperationException {
      internal readonly string Code;
      internal TrustException(string code) : base(code) { Code = code; }
    }
    internal static void Require(bool condition, string code = "TRUST_STATE_INVALID") { if (!condition) throw new TrustException(code); }
    internal static JObject Empty() => new JObject {
      ["protocol"] = Protocol, ["revision"] = 0, ["mode"] = "strict", ["roots"] = new JArray(), ["rows"] = new JArray(), ["clockHighWaterMs"] = 0
    };
    internal static JObject Unavailable() => new JObject { ["supported"] = false, ["reason"] = "SOURCE_LEASE_UNAVAILABLE", ["snapshot"] = Empty() };

    internal static bool IsInstalled(SQLiteConnection db, SQLiteTransaction tx) {
      var count = SchemaCount(db, tx); Require(count == 0 || count == 3); return count == 3;
    }
    private static int SchemaCount(SQLiteConnection db, SQLiteTransaction tx) =>
      new[] { "config_script_trust_state", "config_script_trust_roots", "config_script_trust_rows" }.Count(name => HasTable(db, tx, name));
    private static bool HasTable(SQLiteConnection db, SQLiteTransaction tx, string name) {
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = "SELECT type FROM sqlite_master WHERE name=@name";
        command.Parameters.AddWithValue("@name", name); var type = command.ExecuteScalar();
        if (type == null) return false;
        Require((string)type == "table"); return true;
      }
    }

    /// <summary>Bounded consistent read, no writes/repair/adoption. Caller authenticates ComposedRoot with Core.</summary>
    internal static JObject Read(SQLiteConnection db, SQLiteTransaction tx) {
      var count = SchemaCount(db, tx); if (count == 0) return Empty(); Require(count == 3);
      var result = Empty(); string storedHash; long budget = 0;
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = SelectStateSql;
        using (var reader = command.ExecuteReader()) {
          Require(reader.Read()); Require(reader.GetString(6) == "integer" && reader.GetString(7) == "integer" && reader.GetString(8) == "integer" && reader.GetString(11) == "integer");
          Require(reader.GetInt64(0) == 1 && reader.GetInt64(1) == Protocol);
          result["revision"] = reader.GetInt64(2); result["mode"] = BoundedText(reader, 3, 9, 6, 9);
          result["clockHighWaterMs"] = reader.GetInt64(4); storedHash = BoundedText(reader, 5, 12, 44, 44); Require(!reader.Read());
        }
        command.CommandText = SelectRootsSql;
        using (var reader = command.ExecuteReader()) while (reader.Read()) {
          Require(((JArray)result["roots"]).Count < MaxRoots);
          var root = new JObject { ["libraryId"] = BoundedText(reader, 0, 2, 36, 36), ["canonicalPath"] = BoundedText(reader, 1, 4, 1, 16384) };
          budget += Utf8.GetByteCount((string)root["canonicalPath"]) + 36; Require(budget <= MaxDocumentBytes);
          ((JArray)result["roots"]).Add(root);
        }
        command.CommandText = SelectRowsSql;
        using (var reader = command.ExecuteReader()) while (reader.Read()) {
          Require(((JArray)result["rows"]).Count < MaxRows);
          var sources = new JArray(); var gap = false;
          for (var i = 0; i < 3; i++) {
            var source = BoundedText(reader, 5 + i, 21 + i * 2, 64, 64, true);
            if (source == null) gap = true; else { Require(!gap); sources.Add(source); }
          }
          var temporary = BoundedText(reader, 8, 27, 64, 64, true); JToken grant = JValue.CreateNull();
          if (temporary == null) Require(reader.GetString(29) == "null" && reader.GetString(30) == "null");
          else {
            Require(reader.GetString(29) == "integer" && reader.GetString(30) == "integer");
            grant = new JObject { ["sourceHash"] = temporary, ["issuedAtMs"] = reader.GetInt64(9), ["expiresAtMs"] = reader.GetInt64(10) };
          }
          var row = new JObject {
            ["id"] = BoundedText(reader, 0, 11, 36, 36), ["libraryId"] = BoundedText(reader, 1, 13, 36, 36),
            ["relativePath"] = BoundedText(reader, 2, 15, 1, 16384), ["permissionBinding"] = BoundedText(reader, 3, 17, 64, 64),
            ["manualState"] = BoundedText(reader, 4, 19, 5, 8), ["approvedSources"] = sources, ["temporary"] = grant
          };
          budget += Utf8.GetByteCount((string)row["relativePath"]) + 640; Require(budget <= MaxDocumentBytes);
          ((JArray)result["rows"]).Add(row);
        }
      }
      Validate(result); Require(storedHash == PolicyHash(result)); return result;
    }

    // Called only after native root staging in the same write transaction. Ordinary values,
    // startup/discovery/restore never add approval history or a temporary grant. Explicit manual
    // state changes may synchronize manualState through ConfigurationProtectedDigest.Write.
    internal static void Write(SQLiteConnection db, SQLiteTransaction tx, JObject before, JObject after) {
      Validate(before); Validate(after);
      Require((long)after["revision"] == (long)before["revision"] + 1 && (long)after["clockHighWaterMs"] >= (long)before["clockHighWaterMs"]);
      Require(PolicyHash(Read(db, tx)) == PolicyHash(before), "TRUST_REVIEW_CHANGED");
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        if (SchemaCount(db, tx) == 0) { command.CommandText = SchemaSql; command.ExecuteNonQuery(); }
        command.CommandText = InsertStateSql;
        command.Parameters.AddWithValue("@revision", (long)after["revision"]); command.Parameters.AddWithValue("@mode", (string)after["mode"]);
        command.Parameters.AddWithValue("@clock", (long)after["clockHighWaterMs"]); command.Parameters.AddWithValue("@hash", PolicyHash(after)); Require(command.ExecuteNonQuery() == 1);
        if (!JToken.DeepEquals(before["roots"], after["roots"])) {
          command.Parameters.Clear(); command.CommandText = "DELETE FROM config_script_trust_roots"; command.ExecuteNonQuery();
        foreach (JObject root in (JArray)after["roots"]) {
          command.Parameters.Clear(); command.CommandText = InsertRootSql;
          command.Parameters.AddWithValue("@library", (string)root["libraryId"]); command.Parameters.AddWithValue("@path", (string)root["canonicalPath"]); Require(command.ExecuteNonQuery() == 1);
        }
        }
        var priorRows = ((JArray)before["rows"]).OfType<JObject>().ToDictionary(row => (string)row["id"], StringComparer.Ordinal);
        var nextIds = new HashSet<string>(((JArray)after["rows"]).OfType<JObject>().Select(row => (string)row["id"]), StringComparer.Ordinal);
        foreach (var removed in priorRows.Keys.Where(id => !nextIds.Contains(id))) {
          command.Parameters.Clear(); command.CommandText = "DELETE FROM config_script_trust_rows WHERE id=@id"; command.Parameters.AddWithValue("@id", removed); Require(command.ExecuteNonQuery() == 1);
        }
        foreach (JObject row in (JArray)after["rows"]) {
          if (priorRows.TryGetValue((string)row["id"], out var prior) && JToken.DeepEquals(prior, row)) continue;
          command.Parameters.Clear(); command.CommandText = InsertRowSql; var sources = (JArray)row["approvedSources"]; var grant = row["temporary"] as JObject;
          command.Parameters.AddWithValue("@id", (string)row["id"]); command.Parameters.AddWithValue("@library", (string)row["libraryId"]);
          command.Parameters.AddWithValue("@path", (string)row["relativePath"]); command.Parameters.AddWithValue("@permission", (string)row["permissionBinding"]);
          command.Parameters.AddWithValue("@manual", (string)row["manualState"]);
          command.Parameters.AddWithValue("@current", sources.Count > 0 ? (object)(string)sources[0] : DBNull.Value);
          command.Parameters.AddWithValue("@previous", sources.Count > 1 ? (object)(string)sources[1] : DBNull.Value);
          command.Parameters.AddWithValue("@older", sources.Count > 2 ? (object)(string)sources[2] : DBNull.Value);
          command.Parameters.AddWithValue("@temporary", grant == null ? DBNull.Value : (object)(string)grant["sourceHash"]);
          command.Parameters.AddWithValue("@issued", grant == null ? DBNull.Value : (object)(long)grant["issuedAtMs"]);
          command.Parameters.AddWithValue("@expires", grant == null ? DBNull.Value : (object)(long)grant["expiresAtMs"]); Require(command.ExecuteNonQuery() == 1);
        }
      }
      Require(PolicyHash(Read(db, tx)) == PolicyHash(after));
    }

    internal static JObject SyncManualChoices(JObject snapshot, JArray plans) {
      var next = (JObject)snapshot.DeepClone(); var rows = (JArray)next["rows"]; var changed = false;
      foreach (JObject plan in plans) {
        if (!(plan["choice"] is JObject choice) || (string)choice["source"] != "manual") continue;
        Require(choice["enabledPreference"]?.Type == JTokenType.Boolean);
        var state = (bool)choice["enabledPreference"] ? "enabled" : "disabled";
        Require((string)plan["row"]?["state"] == state);
        var identity = new JObject { ["id"] = plan["id"].DeepClone(), ["libraryId"] = plan["libraryId"].DeepClone(),
          ["relativePath"] = plan["relativePath"].DeepClone(), ["permissionBinding"] = ConfigurationScriptTrustSources.PermissionBinding };
        ValidateIdentity(identity); var row = rows.OfType<JObject>().SingleOrDefault(item => (string)item["id"] == (string)identity["id"]);
        if (row == null) { row = identity; row["manualState"] = "unset"; row["approvedSources"] = new JArray(); row["temporary"] = JValue.CreateNull(); rows.Add(row); }
        Require(SameIdentity(row, identity));
        if ((string)row["manualState"] == state) continue;
        row["manualState"] = state; changed = true;
      }
      if (!changed) return snapshot;
      Require((long)snapshot["revision"] < MaxInteger); next["revision"] = (long)snapshot["revision"] + 1;
      next["clockHighWaterMs"] = Math.Max((long)snapshot["clockHighWaterMs"], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
      next["rows"] = new JArray(rows.OfType<JObject>().OrderBy(row => (string)row["id"], StringComparer.Ordinal));
      return Validate(next); // No source-history or temporary-grant creation on ordinary manual choice.
    }

    internal static JObject Validate(JObject snapshot) {
      Exact(snapshot, "protocol", "revision", "mode", "roots", "rows", "clockHighWaterMs");
      Require(Integer(snapshot["protocol"]) && (long)snapshot["protocol"] == Protocol && Integer(snapshot["revision"]) && Integer(snapshot["clockHighWaterMs"]));
      Require(Text(snapshot["mode"]) && ((string)snapshot["mode"] == "strict" || (string)snapshot["mode"] == "developer"));
      var roots = snapshot["roots"] as JArray; var rows = snapshot["rows"] as JArray;
      Require(roots != null && roots.Count <= MaxRoots && rows != null && rows.Count <= MaxRows);
      var libraries = new HashSet<string>(StringComparer.Ordinal); var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var value in roots) {
        var root = value as JObject; Exact(root, "libraryId", "canonicalPath");
        Require(Uuid(root["libraryId"]) && Text(root["canonicalPath"]) && CanonicalRoot((string)root["canonicalPath"]));
        Require(libraries.Add((string)root["libraryId"]) && paths.Add((string)root["canonicalPath"]));
      }
      Require((string)snapshot["mode"] != "developer" || roots.Count > 0);
      var ids = new HashSet<string>(StringComparer.Ordinal);
      foreach (var value in rows) {
        var row = value as JObject; Exact(row, "id", "libraryId", "relativePath", "permissionBinding", "manualState", "approvedSources", "temporary");
        ValidateIdentity(row); Require(ids.Add((string)row["id"]));
        Require(Text(row["manualState"]) && new[] { "unset", "enabled", "disabled" }.Contains((string)row["manualState"]));
        var history = row["approvedSources"] as JArray;
        Require(history != null && history.Count <= 3 && history.All(SourceHash) && history.Select(v => (string)v).Distinct(StringComparer.Ordinal).Count() == history.Count);
        if (row["temporary"].Type != JTokenType.Null) {
          var grant = row["temporary"] as JObject; Exact(grant, "sourceHash", "issuedAtMs", "expiresAtMs");
          Require(SourceHash(grant["sourceHash"]) && Integer(grant["issuedAtMs"]) && Integer(grant["expiresAtMs"]));
          Require((long)grant["expiresAtMs"] - (long)grant["issuedAtMs"] == TemporaryMilliseconds && (long)grant["issuedAtMs"] <= (long)snapshot["clockHighWaterMs"]);
        }
      }
      // Strict UTF-8 validates every string and rejects malformed surrogate pairs without normalization.
      Require(Utf8.GetByteCount(snapshot.ToString(Newtonsoft.Json.Formatting.None)) <= MaxDocumentBytes);
      foreach (var field in Fields(snapshot)) Utf8.GetBytes(field);
      return snapshot;
    }
    internal static void ValidateIdentity(JObject row) {
      Require(row != null && Uuid(row["id"]) && Uuid(row["libraryId"]) && SourceHash(row["permissionBinding"]) && Text(row["relativePath"]));
      var path = (string)row["relativePath"];
      Require(!string.IsNullOrEmpty(path) && path.Length <= 4096 && path.IndexOfAny(new[] { '\\', ':', '\0' }) < 0 &&
        path.Split('/').All(part => part.Length > 0 && part != "." && part != ".."));
    }
    internal static bool SameIdentity(JObject a, JObject b) => new[] { "id", "libraryId", "relativePath", "permissionBinding" }.All(key => (string)a[key] == (string)b[key]);
    internal static JArray Approve(JArray history, string hash) {
      Require(SourceHash(new JValue(hash)));
      return new JArray(new[] { hash }.Concat(history.Select(v => (string)v)).Distinct(StringComparer.Ordinal).Take(3));
    }
    internal static string PolicyHash(JObject snapshot) { Validate(snapshot); return Digest(Fields(snapshot)); }
    internal static string ComposedRoot(string configurationRoot, JObject snapshot) {
      Require(IsDigest(configurationRoot));
      return Digest(new[] { "fastgoto.script-trust.root/v2", "2", configurationRoot, PolicyHash(snapshot) });
    }
    private static IEnumerable<string> Fields(JObject snapshot) {
      yield return "fastgoto.script-trust.policy/v2"; yield return "2";
      yield return Number((long)snapshot["revision"]); yield return (string)snapshot["mode"]; yield return Number((long)snapshot["clockHighWaterMs"]);
      var roots = ((JArray)snapshot["roots"]).OfType<JObject>().OrderBy(root => (string)root["libraryId"], StringComparer.Ordinal).ToArray();
      yield return Number(roots.Length);
      foreach (var root in roots) { yield return (string)root["libraryId"]; yield return (string)root["canonicalPath"]; }
      var rows = ((JArray)snapshot["rows"]).OfType<JObject>().OrderBy(row => (string)row["id"], StringComparer.Ordinal).ToArray();
      yield return Number(rows.Length);
      foreach (var row in rows) {
        foreach (var key in new[] { "id", "libraryId", "relativePath", "permissionBinding", "manualState" }) yield return (string)row[key];
        var history = (JArray)row["approvedSources"]; yield return Number(history.Count);
        foreach (var hash in history) yield return (string)hash;
        var grant = row["temporary"] as JObject; yield return grant == null ? "0" : "1";
        if (grant != null) { yield return (string)grant["sourceHash"]; yield return Number((long)grant["issuedAtMs"]); yield return Number((long)grant["expiresAtMs"]); }
      }
    }
    internal static string Digest(IEnumerable<string> fields) {
      using (var sha = SHA256.Create()) {
        foreach (var field in fields) {
          var bytes = Utf8.GetBytes(field); var prefix = Encoding.ASCII.GetBytes(Number(bytes.Length) + ":");
          sha.TransformBlock(prefix, 0, prefix.Length, prefix, 0); sha.TransformBlock(bytes, 0, bytes.Length, bytes, 0);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0); return Convert.ToBase64String(sha.Hash);
      }
    }
    internal static void Exact(JObject value, params string[] keys) => Require(value != null && value.Count == keys.Length && keys.All(key => value.Property(key) != null));
    internal static bool Integer(JToken value) => value?.Type == JTokenType.Integer && (long)value >= 0 && (long)value <= MaxInteger;
    internal static bool Text(JToken value) => value?.Type == JTokenType.String;
    internal static bool SourceHash(JToken value) => Text(value) && ((string)value).Length == 64 && ((string)value).All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f');
    private static bool Uuid(JToken value) => Text(value) && ConfigurationRuntimeBridge.Uuid((string)value);
    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static bool IsDigest(string value) {
      try { return value != null && value.Length == 44 && Convert.FromBase64String(value).Length == 32 && Convert.ToBase64String(Convert.FromBase64String(value)) == value; } catch (FormatException) { return false; }
    }
    private static bool CanonicalRoot(string value) {
      if (string.IsNullOrEmpty(value) || value.Length > 4096 || value.IndexOf('\0') >= 0) return false;
      try { return Path.IsPathRooted(value) && Path.GetFullPath(value) == value && value != Path.GetPathRoot(value); } catch (ArgumentException) { return false; } catch (NotSupportedException) { return false; } catch (PathTooLongException) { return false; }
    }
    private static string BoundedText(SQLiteDataReader reader, int column, int typeColumn, int minimum, int maximum, bool nullable = false) {
      var type = reader.GetString(typeColumn);
      if (nullable && type == "null") { Require(reader.IsDBNull(column) && reader.IsDBNull(typeColumn + 1)); return null; }
      Require(type == "text" && !reader.IsDBNull(typeColumn + 1)); var length = reader.GetInt64(typeColumn + 1);
      Require(length >= minimum && length <= maximum); var value = reader.GetString(column); Require(Utf8.GetByteCount(value) == length); return value;
    }
  }
}
