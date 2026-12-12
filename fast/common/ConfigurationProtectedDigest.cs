using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>
  /// Fixed protected-storage commitment, not a new permission or source-code policy.
  /// The stable ID owns manual enablement; library/path record its current verified location.
  /// Legacy source-approval history remains authenticated storage, never execution policy.
  /// Every read/write is inside the bridge's caller-owned consistent SQLite transaction.
  /// </summary>
  internal static class ConfigurationProtectedDigest {
    internal const int FormatVersion = 3; // Exact v1/v2 verification precedes one complete ordinary-content baseline.
    private const long MaxVersion = 9007199254740991L;
    private const int MaxRows = 20000;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    internal const string SelectMaterialSql = "SELECT id,library_id,relative_path,state,typeof(id),length(CAST(id AS BLOB)),typeof(library_id),length(CAST(library_id AS BLOB)),typeof(relative_path),length(CAST(relative_path AS BLOB)),typeof(state),length(CAST(state AS BLOB)),overrides_json,typeof(overrides_json),length(CAST(overrides_json AS BLOB)) FROM config ORDER BY id COLLATE BINARY LIMIT 20001";
    internal const string SelectHistorySql = "SELECT id,material_sha256,approved_source_current,approved_source_previous,approved_source_older,typeof(id),length(CAST(id AS BLOB)),typeof(material_sha256),length(CAST(material_sha256 AS BLOB)),typeof(approved_source_current),length(CAST(approved_source_current AS BLOB)),typeof(approved_source_previous),length(CAST(approved_source_previous AS BLOB)),typeof(approved_source_older),length(CAST(approved_source_older AS BLOB)) FROM config_protected_rows ORDER BY id COLLATE BINARY LIMIT 20001";
    internal const string SelectStateSql = "SELECT singleton,format_version,protection_version,aggregate_sha256,typeof(singleton),typeof(format_version),typeof(protection_version),typeof(aggregate_sha256),length(CAST(aggregate_sha256 AS BLOB)) FROM config_protected_state ORDER BY singleton LIMIT 2";
    internal const string SchemaSql =
      "CREATE TABLE IF NOT EXISTS config_protected_state(singleton INTEGER PRIMARY KEY CHECK(singleton=1),format_version INTEGER NOT NULL CHECK(format_version IN (1,2,3)),protection_version INTEGER NOT NULL CHECK(protection_version>=1 AND protection_version<=9007199254740991),aggregate_sha256 TEXT NOT NULL);" +
      "CREATE TABLE IF NOT EXISTS config_protected_rows(id TEXT PRIMARY KEY COLLATE BINARY,material_sha256 TEXT NOT NULL,approved_source_current TEXT,approved_source_previous TEXT,approved_source_older TEXT);" +
      "CREATE INDEX IF NOT EXISTS config_protected_lookup ON config(id COLLATE BINARY,library_id,relative_path,state);";
    internal const string WriteHistorySql = "INSERT INTO config_protected_rows(id,material_sha256,approved_source_current,approved_source_previous,approved_source_older) VALUES(@id,@material,@current,@previous,@older) " +
      "ON CONFLICT(id) DO UPDATE SET material_sha256=excluded.material_sha256,approved_source_current=excluded.approved_source_current,approved_source_previous=excluded.approved_source_previous,approved_source_older=excluded.approved_source_older";
    internal const string WriteStateSql = "INSERT INTO config_protected_state(singleton,format_version,protection_version,aggregate_sha256) VALUES(1,@format,@version,@aggregate) " +
      "ON CONFLICT(singleton) DO UPDATE SET format_version=excluded.format_version,protection_version=excluded.protection_version,aggregate_sha256=excluded.aggregate_sha256";

    internal sealed class InvalidProtectedConfigurationException : InvalidOperationException { }
    internal sealed class Row {
      internal string Id, LibraryId, RelativePath, State, Material, Current, Previous, Older, Choice, Overrides;
      internal Row Copy() => (Row)MemberwiseClone();
    }
    internal sealed class Snapshot {
      internal readonly List<Row> Rows = new List<Row>();
      internal readonly List<Row> Changed = new List<Row>();
      internal int Format = 1;
      internal long Version; // 0 is verified legacy format; never persisted as format 1.
      internal string Aggregate, TrustedSetHash, ConfigurationRoot, BaseConfigurationRoot;
      internal JArray IdentityObservations = new JArray();
      internal JObject ScriptTrust, CopyRepairBarrier;
      internal bool TrustInstalled;
      internal bool IsLegacy => Version == 0;
    }

    /// <summary>Reads only protected columns; does not create schemas, repair hashes or touch the vault.</summary>
    internal static Snapshot Read(SQLiteConnection db, SQLiteTransaction tx) {
      var result = new Snapshot(); long bytes = 0;
      if (HasTable(db, tx, "config")) using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = SelectMaterialSql;
        using (var reader = command.ExecuteReader()) while (reader.Read()) {
          Check(result.Rows.Count < MaxRows);
          var row = new Row { Id = ReadText(reader, 0, 4, 36, 36), LibraryId = ReadText(reader, 1, 6, 36, 36), RelativePath = ReadText(reader, 2, 8, 1, 16384), State = ReadText(reader, 3, 10, 7, 8) };
          row.Overrides = ReadOverrides(reader);
          ValidateMaterial(row);
          bytes += Utf8.GetByteCount(row.RelativePath) + reader.GetInt64(14) + 256; Check(bytes <= 16 * 1024 * 1024);
          Check(result.Rows.Count == 0 || string.CompareOrdinal(result.Rows[result.Rows.Count - 1].Id, row.Id) < 0);
          result.Rows.Add(row);
        }
      }
      ReadChoices(db, tx, result.Rows);
      var stateExists = HasTable(db, tx, "config_protected_state");
      var historyExists = HasTable(db, tx, "config_protected_rows");
      Check(stateExists == historyExists); // Partial upgrades/corruption are never repaired from plaintext.
      if (!stateExists) {
        foreach (var row in result.Rows) { Check(row.Choice == null); row.Material = MaterialHash(row, 1); }
        result.ConfigurationRoot = LegacyHash(result.Rows); return BindScriptTrust(db, tx, result);
      }
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = SelectStateSql;
        using (var reader = command.ExecuteReader()) {
          Check(reader.Read());
          Check(reader.GetString(4) == "integer" && reader.GetString(5) == "integer" && reader.GetString(6) == "integer");
          Check(reader.GetInt64(0) == 1 && (reader.GetInt64(1) >= 1 && reader.GetInt64(1) <= FormatVersion));
          result.Format = checked((int)reader.GetInt64(1));
          result.Version = reader.GetInt64(2); Check(result.Version >= 1 && result.Version <= MaxVersion);
          result.Aggregate = ReadText(reader, 3, 7, 44, 44); Check(IsDigest(result.Aggregate)); Check(!reader.Read());
        }
        command.CommandText = SelectHistorySql;
        var index = 0;
        using (var reader = command.ExecuteReader()) while (reader.Read()) {
          Check(index < result.Rows.Count);
          var row = result.Rows[index++]; Check(row.Id == ReadText(reader, 0, 5, 36, 36));
          row.Current = ReadText(reader, 2, 9, 64, 64, true);
          row.Previous = ReadText(reader, 3, 11, 64, 64, true);
          row.Older = ReadText(reader, 4, 13, 64, 64, true);
          ValidateSources(row);
          Check(result.Format >= 2 || row.Choice == null);
          row.Material = MaterialHash(row, result.Format); // Recompute from live protected fields, including source-approval slots.
          Check(row.Material == ReadText(reader, 1, 7, 44, 44)); // Cached material hashes are never accepted as source truth.
        }
        Check(index == result.Rows.Count); // Reject missing/extra IDs or an empty forged history table.
      }
      Check(result.Aggregate == AggregateHash(result.Rows, result.Format));
      result.ConfigurationRoot = RootHash(result.Version, result.Aggregate, result.Format);
      return BindScriptTrust(db, tx, result); // The caller must authenticate this hash with the existing Core Inspect/Stage operation.
    }


    private static Snapshot BindScriptTrust(SQLiteConnection db, SQLiteTransaction tx, Snapshot snapshot) {
      snapshot.BaseConfigurationRoot = snapshot.ConfigurationRoot;
      snapshot.IdentityObservations = ConfigurationScriptIdentity.Read(db, tx);
      snapshot.CopyRepairBarrier = ConfigurationScriptCopyBarrier.Read(db, tx);
      snapshot.ConfigurationRoot = ConfigurationScriptIdentity.ComposeRoot(snapshot.BaseConfigurationRoot, snapshot.IdentityObservations);
      snapshot.ConfigurationRoot = ConfigurationScriptCopyBarrier.ComposeRoot(snapshot.ConfigurationRoot, snapshot.CopyRepairBarrier);
      snapshot.TrustInstalled = ConfigurationScriptTrust.IsInstalled(db, tx);
      snapshot.ScriptTrust = ConfigurationScriptTrust.Read(db, tx);
      snapshot.TrustedSetHash = snapshot.TrustInstalled ? ConfigurationScriptTrust.ComposedRoot(snapshot.ConfigurationRoot, snapshot.ScriptTrust) : snapshot.ConfigurationRoot;
      return snapshot;
    }
    /// <summary>
    /// Only host-verified pending installation activations are a source-version approval entry point.
    /// Caller has checked receipt, locked actual source bytes and bound the explicit first-enable plan.
    /// Ordinary Save, an already activated receipt or a browser-provided hash cannot add history.
    /// </summary>
    internal static Snapshot Plan(Snapshot before, JArray plans, JArray verifiedInstallationActivations, bool syncManualTrust = true) {
      var byId = before.Rows.ToDictionary(row => row.Id, row => row.Copy(), StringComparer.Ordinal);
      var approvals = verifiedInstallationActivations.OfType<JObject>().ToDictionary(
        item => (string)item["receipt"]["id"], item => item, StringComparer.Ordinal);
      var changed = new List<Row>();
      foreach (JObject plan in plans) {
        var material = new Row { Id = (string)plan["id"], LibraryId = (string)plan["libraryId"], RelativePath = (string)plan["relativePath"], State = (string)plan["row"]["state"],
          Overrides = ConfigurationRuntimeBridge.SerializeOverrides((JObject)plan["row"]) };
        ValidateMaterial(material);
        if (byId.TryGetValue(material.Id, out var old)) {
          Check(old.LibraryId == material.LibraryId && old.RelativePath == material.RelativePath);
          material.Choice = old.Choice;
          material.Current = old.Current; material.Previous = old.Previous; material.Older = old.Older;
        }
        if (plan["choice"] is JObject choice) material.Choice = ChoiceValue(choice);
        if (approvals.TryGetValue(material.Id, out var approval)) {
          var receipt = (JObject)approval["receipt"]; var source = (string)approval["sourceSha256"];
          Check((string)approval["state"] == "pending" && material.State == "enabled" && IsSourceHash(source) &&
            (string)receipt["libraryId"] == material.LibraryId && (string)receipt["relativePath"] == material.RelativePath &&
            JToken.DeepEquals(receipt, plan["expectedInstallReceipt"]) && source == (string)plan["expectedSourceSha256"]);
          // Most recently explicitly approved version first; revisiting a retained version promotes, never duplicates it.
          var history = new[] { source, material.Current, material.Previous, material.Older }
            .Where(hash => hash != null).Distinct(StringComparer.Ordinal).Take(3).ToArray();
          material.Current = history[0]; material.Previous = history.Length > 1 ? history[1] : null; material.Older = history.Length > 2 ? history[2] : null;
        }
        ValidateSources(material); material.Material = MaterialHash(material, FormatVersion);
        if (old != null && old.Id == material.Id && old.LibraryId == material.LibraryId && old.RelativePath == material.RelativePath &&
            old.State == material.State && old.Overrides == material.Overrides && old.Choice == material.Choice && old.Current == material.Current && old.Previous == material.Previous && old.Older == material.Older) continue;
        byId[material.Id] = material; changed.Add(material);
      }
      var trustAfter = before.ScriptTrust; // Legacy digest compatibility only; config rows own explicit state.
      if (changed.Count == 0 && !before.IsLegacy && before.Format == FormatVersion) {
        if (ReferenceEquals(trustAfter, before.ScriptTrust)) return before; // Semantically unchanged current-format content retains its root.
        var trustOnly = new Snapshot { Version = before.Version, Format = before.Format, Aggregate = before.Aggregate, ConfigurationRoot = before.ConfigurationRoot,
          BaseConfigurationRoot = before.BaseConfigurationRoot, IdentityObservations = (JArray)before.IdentityObservations.DeepClone(), CopyRepairBarrier = (JObject)before.CopyRepairBarrier?.DeepClone(),
          ScriptTrust = trustAfter, TrustInstalled = true, TrustedSetHash = ConfigurationScriptTrust.ComposedRoot(before.ConfigurationRoot, trustAfter) };
        trustOnly.Rows.AddRange(before.Rows.Select(row => row.Copy())); return trustOnly;
      }
      Check(before.Version < MaxVersion && byId.Count <= MaxRows);
      var result = new Snapshot { Version = before.Version + 1, Format = FormatVersion, TrustInstalled = before.TrustInstalled,
        ScriptTrust = trustAfter, IdentityObservations = (JArray)before.IdentityObservations.DeepClone(), CopyRepairBarrier = (JObject)before.CopyRepairBarrier?.DeepClone() };
      result.Rows.AddRange(byId.Values.OrderBy(row => row.Id, StringComparer.Ordinal));
      // The caller authenticates the exact old root with Core Stage, including a first unchanged save.
      // Rehash ALL rows on a format transition; untouched rows carry their live ordinary content.
      foreach (var row in result.Rows) row.Material = MaterialHash(row, FormatVersion);
      result.Changed.AddRange(before.IsLegacy || before.Format != FormatVersion ? result.Rows : changed);
      result.Aggregate = AggregateHash(result.Rows, FormatVersion); result.BaseConfigurationRoot = RootHash(result.Version, result.Aggregate, result.Format);
      result.ConfigurationRoot = ConfigurationScriptCopyBarrier.ComposeRoot(ConfigurationScriptIdentity.ComposeRoot(result.BaseConfigurationRoot, result.IdentityObservations), result.CopyRepairBarrier);
      result.TrustedSetHash = result.TrustInstalled ? ConfigurationScriptTrust.ComposedRoot(result.ConfigurationRoot, result.ScriptTrust) : result.ConfigurationRoot;
      return result;
    }

    // This planner is reachable only from the locked complete-inventory reconciliation route.
    // Ordinary Plan retains its exact path binding and cannot submit a path replacement.
    internal static Snapshot PlanIdentityReconciliation(Snapshot before, ConfigurationScriptIdentity.Plan plan) {
      var result = new Snapshot { Version = before.Version, Format = before.Format, Aggregate = before.Aggregate,
        BaseConfigurationRoot = before.BaseConfigurationRoot, ScriptTrust = plan.Trust, TrustInstalled = before.TrustInstalled,
        IdentityObservations = (JArray)plan.Observations.DeepClone(), CopyRepairBarrier = (JObject)before.CopyRepairBarrier?.DeepClone() };
      result.Rows.AddRange(before.Rows.Select(row => row.Copy()));
      foreach (JObject move in plan.Moves) {
        if (!(bool)move["hasConfig"]) continue;
        var row = result.Rows.Single(item => item.Id == (string)move["id"]);
          Check(row.LibraryId == (string)move["previousLibraryId"] && row.RelativePath == (string)move["previousRelativePath"]);
          row.LibraryId = (string)move["libraryId"]; row.RelativePath = (string)move["relativePath"]; ValidateMaterial(row); result.Changed.Add(row);
      }
      if (result.Changed.Count > 0 || before.IsLegacy || before.Format != FormatVersion) {
        Check(before.Version < MaxVersion); result.Version++; result.Format = FormatVersion;
        foreach (var row in result.Rows) row.Material = MaterialHash(row, result.Format);
        if (before.IsLegacy || before.Format != result.Format) { result.Changed.Clear(); result.Changed.AddRange(result.Rows); }
        result.Aggregate = AggregateHash(result.Rows, result.Format);
        result.BaseConfigurationRoot = RootHash(result.Version, result.Aggregate, result.Format);
      }
      result.ConfigurationRoot = ConfigurationScriptCopyBarrier.ComposeRoot(ConfigurationScriptIdentity.ComposeRoot(result.BaseConfigurationRoot, result.IdentityObservations), result.CopyRepairBarrier);
      result.TrustedSetHash = result.TrustInstalled ? ConfigurationScriptTrust.ComposedRoot(result.ConfigurationRoot, result.ScriptTrust) : result.ConfigurationRoot;
      return result;
    }

    // Only the guarded Host writer can plan this root-only transition. No config or grant changes.
    internal static Snapshot PlanCopyBarrier(Snapshot before, JObject barrier) {
      var result = new Snapshot { Version = before.Version, Format = before.Format, Aggregate = before.Aggregate,
        BaseConfigurationRoot = before.BaseConfigurationRoot, ScriptTrust = (JObject)before.ScriptTrust.DeepClone(), TrustInstalled = before.TrustInstalled,
        IdentityObservations = (JArray)before.IdentityObservations.DeepClone(), CopyRepairBarrier = (JObject)barrier?.DeepClone() };
      result.Rows.AddRange(before.Rows.Select(row => row.Copy()));
      if (before.IsLegacy || before.Format != FormatVersion) {
        Check(before.Version < MaxVersion); result.Version++; result.Format = FormatVersion;
        foreach (var row in result.Rows) row.Material = MaterialHash(row, result.Format);
        result.Changed.AddRange(result.Rows);
        result.Aggregate = AggregateHash(result.Rows, result.Format);
        result.BaseConfigurationRoot = RootHash(result.Version, result.Aggregate, result.Format);
      }
      result.ConfigurationRoot = ConfigurationScriptCopyBarrier.ComposeRoot(ConfigurationScriptIdentity.ComposeRoot(result.BaseConfigurationRoot, result.IdentityObservations), result.CopyRepairBarrier);
      result.TrustedSetHash = result.TrustInstalled ? ConfigurationScriptTrust.ComposedRoot(result.ConfigurationRoot, result.ScriptTrust) : result.ConfigurationRoot;
      return result;
    }

    /// <summary>Persist after Core accepts the exact before/after roots, in the same transaction as config + envelope.</summary>
    internal static void Write(SQLiteConnection db, SQLiteTransaction tx, Snapshot before, Snapshot after) {
      if (ReferenceEquals(before, after)) return;
      if (before.Version != after.Version || before.Format != after.Format) {
      Check(!after.IsLegacy);
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        if (before.IsLegacy) { command.CommandText = SchemaSql; command.ExecuteNonQuery(); }
        else if (before.Format != after.Format) {
          // Old singleton schemas constrain accepted formats; replace only inside the caller transaction.
          command.CommandText = "ALTER TABLE config_protected_state RENAME TO config_protected_state_previous;" + SchemaSql + "DROP TABLE config_protected_state_previous;";
          command.ExecuteNonQuery();
        }
        command.CommandText = WriteHistorySql;
        foreach (var row in after.Changed) {
          command.Parameters.Clear(); command.Parameters.AddWithValue("@id", row.Id); command.Parameters.AddWithValue("@material", row.Material);
          command.Parameters.AddWithValue("@current", (object)row.Current ?? DBNull.Value); command.Parameters.AddWithValue("@previous", (object)row.Previous ?? DBNull.Value);
          command.Parameters.AddWithValue("@older", (object)row.Older ?? DBNull.Value); Check(command.ExecuteNonQuery() == 1);
        }
        command.Parameters.Clear(); command.CommandText = WriteStateSql;
        command.Parameters.AddWithValue("@format", after.Format); command.Parameters.AddWithValue("@version", after.Version); command.Parameters.AddWithValue("@aggregate", after.Aggregate);
        Check(command.ExecuteNonQuery() == 1);
      }
      }
      ConfigurationScriptIdentity.Write(db, tx, before.IdentityObservations, after.IdentityObservations);
      ConfigurationScriptCopyBarrier.Write(db, tx, before.CopyRepairBarrier, after.CopyRepairBarrier);
      if (after.TrustInstalled && !JToken.DeepEquals(before.ScriptTrust, after.ScriptTrust))
        ConfigurationScriptTrust.Write(db, tx, before.ScriptTrust, after.ScriptTrust);
      Check(Read(db, tx).TrustedSetHash == after.TrustedSetHash); // Same-snapshot readback before one outer COMMIT.
    }

    // Canonical content is concatenated decimal UTF-8-byte-length ':' UTF-8 bytes for each fixed field.
    // Strict UTF-8 rejects invalid surrogates. No locale, JSON escaping, timestamps, own digest or implicit normalization.
    private static string MaterialHash(Row row, int format) => format == 1
      ? Digest(new[] { "fastgoto.protected-config.row/v1", row.Id, row.LibraryId, row.RelativePath, row.State, row.Current ?? "", row.Previous ?? "", row.Older ?? "" })
      : format == 2 ? Digest(new[] { "fastgoto.protected-config.row/v2", row.Id, row.LibraryId, row.RelativePath, row.State, row.Current ?? "", row.Previous ?? "", row.Older ?? "", row.Choice ?? "" })
      : Digest(new[] { "fastgoto.protected-config.row/v3", row.Id, row.LibraryId, row.RelativePath, row.State, row.Current ?? "", row.Previous ?? "", row.Older ?? "", row.Choice ?? "", row.Overrides });
    private static string AggregateHash(List<Row> rows, int format) => Digest(AggregateFields(rows, format));
    private static IEnumerable<string> AggregateFields(List<Row> rows, int format) {
      yield return "fastgoto.protected-config.aggregate/v" + format.ToString(CultureInfo.InvariantCulture); yield return rows.Count.ToString(CultureInfo.InvariantCulture);
      foreach (var row in rows) {
        yield return row.Id; yield return row.Material;
      }
    }
    private static string RootHash(long version, string aggregate, int format) => Digest(new[] { "fastgoto.protected-config.root/v" + format.ToString(CultureInfo.InvariantCulture), format.ToString(CultureInfo.InvariantCulture), version.ToString(CultureInfo.InvariantCulture), aggregate });
    private static string Digest(IEnumerable<string> fields) {
      using (var sha = SHA256.Create()) {
        foreach (var field in fields) {
          var bytes = Utf8.GetBytes(field); var prefix = Encoding.ASCII.GetBytes(bytes.Length.ToString(CultureInfo.InvariantCulture) + ":");
          sha.TransformBlock(prefix, 0, prefix.Length, prefix, 0); sha.TransformBlock(bytes, 0, bytes.Length, bytes, 0);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0); return Convert.ToBase64String(sha.Hash);
      }
    }
    private static string LegacyHash(List<Row> rows) {
      // Exact pre-increment serialization, only to authenticate existing state during the read-only compatibility window.
      var material = new JArray(rows.Select(row => new JArray(row.Id, row.LibraryId, row.RelativePath, row.State)));
      using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(Utf8.GetBytes(material.ToString(Formatting.None))));
    }
    private static void ReadChoices(SQLiteConnection db, SQLiteTransaction tx, List<Row> rows) {
      if (!HasTable(db, tx, "config_backup_metadata")) return;
      var byId = rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "SELECT id,choice_json,typeof(id),length(CAST(id AS BLOB)),typeof(choice_json),length(CAST(choice_json AS BLOB)) FROM config_backup_metadata WHERE choice_json IS NOT NULL ORDER BY id COLLATE BINARY LIMIT 20001";
        var count = 0;
        using (var reader = command.ExecuteReader()) while (reader.Read()) {
          Check(++count <= MaxRows); var id = ReadText(reader, 0, 2, 36, 36);
          Check(byId.TryGetValue(id, out var row)); var json = ReadText(reader, 1, 4, 2, 1024);
          row.Choice = ChoiceValue(ConfigurationRuntimeBridge.Parse(json, 1024));
        }
      }
    }
    private static string ChoiceValue(JObject value) {
      Check(value != null && value.Count == 2 && value["enabledPreference"]?.Type == JTokenType.Boolean && value["source"]?.Type == JTokenType.String &&
        ((string)value["source"] == "manual" || (string)value["source"] == "restored"));
      return (string)value["source"] + ((bool)value["enabledPreference"] ? ":true" : ":false");
    }

    private static string ReadOverrides(SQLiteDataReader reader) {
      try { return ConfigurationRuntimeBridge.CanonicalOverrides(ReadText(reader, 12, 13, 2, 2 * 1024 * 1024)); }
      catch (Exception error) when (error is JsonException || error is InvalidOperationException || error is EncoderFallbackException) {
        // Corrupt ordinary JSON is a protected-storage failure, never an unavailable-bridge fallback.
        throw new InvalidProtectedConfigurationException();
      }
    }

    // SQLite computes byte lengths before managed GetString materialization. Invalid giant fields fail boundedly.
    private static string ReadText(SQLiteDataReader reader, int valueColumn, int typeColumn, int minBytes, int maxBytes, bool nullable = false) {
      var type = reader.GetString(typeColumn);
      if (nullable && type == "null") { Check(reader.IsDBNull(valueColumn) && reader.IsDBNull(typeColumn + 1)); return null; }
      Check(type == "text" && !reader.IsDBNull(typeColumn + 1));
      var length = reader.GetInt64(typeColumn + 1); Check(length >= minBytes && length <= maxBytes);
      var value = reader.GetString(valueColumn); Check(Utf8.GetByteCount(value) == length); return value;
    }
    private static bool IsSourceHash(string value) => value != null && value.Length == 64 && value.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f');
    private static void ValidateSources(Row row) {
      var history = new[] { row.Current, row.Previous, row.Older };
      Check(history.Where(hash => hash != null).All(IsSourceHash) &&
        (row.Current != null || row.Previous == null && row.Older == null) && (row.Previous != null || row.Older == null));
      Check(history.Where(hash => hash != null).Distinct(StringComparer.Ordinal).Count() == history.Count(hash => hash != null));
    }
    private static bool IsDigest(string value) {
      if (value == null || value.Length != 44) return false;
      try { var bytes = Convert.FromBase64String(value); return bytes.Length == 32 && Convert.ToBase64String(bytes) == value; } catch (FormatException) { return false; }
    }
    private static bool HasTable(SQLiteConnection db, SQLiteTransaction tx, string name) {
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = "SELECT type FROM sqlite_master WHERE name=@name"; command.Parameters.AddWithValue("@name", name);
        var kind = command.ExecuteScalar(); if (kind == null) return false; Check((string)kind == "table"); return true;
      }
    }
    private static void ValidateMaterial(Row row) {
      Check(ConfigurationRuntimeBridge.Uuid(row.Id) && ConfigurationRuntimeBridge.Uuid(row.LibraryId) &&
        !string.IsNullOrEmpty(row.RelativePath) && row.RelativePath.Length <= 4096 &&
        row.RelativePath.IndexOfAny(new[] { '\\', ':', '\0' }) < 0 && !row.RelativePath.StartsWith("/", StringComparison.Ordinal) &&
        row.RelativePath.Split('/').All(part => part.Length > 0 && part != "." && part != "..") && (row.State == "enabled" || row.State == "disabled"));
    }
    private static void Check(bool condition) { if (!condition) throw new InvalidProtectedConfigurationException(); }
  }
}
