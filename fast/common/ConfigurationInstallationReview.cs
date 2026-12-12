using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>
  /// Durable first-enable storage guard for new completed installations. This is ordinary metadata,
  /// never a grant, a secret, a global script-content hash rule, or an installer enablement switch.
  /// </summary>
  internal static class ConfigurationInstallationReview {
    private static bool Hash(string value) => value != null && value.Length == 64 &&
      value.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f');
    private static bool InstallId(string value) => Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && id.ToString("N") == value;
    private static void Bind(SQLiteCommand command, ScriptFeature feature) {
      command.Parameters.AddWithValue("@id", feature.Id); command.Parameters.AddWithValue("@library", feature.LibraryId);
      command.Parameters.AddWithValue("@path", feature.RelativePath);
    }
    /// <summary>Returns null for pre-migration installations; reads never initialize a schema or invent a marker.</summary>
    internal static JObject Read(SQLiteConnection db, SQLiteTransaction transaction, ScriptFeature feature) {
      ConfigurationRuntimeObservations.Identity(new JObject { ["id"] = feature.Id, ["libraryId"] = feature.LibraryId, ["relativePath"] = feature.RelativePath });
      JObject marker;
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction; command.CommandText = "SELECT type FROM sqlite_master WHERE name='config_install_review'";
        var kind = command.ExecuteScalar(); if (kind == null) return null;
        if ((string)kind != "table") throw new ConfigurationRuntimeObservations.InstallationReviewChangedException();
        command.CommandText = "SELECT install_id,package_sha256,source_sha256,state FROM config_install_review WHERE id=@id AND library_id=@library AND relative_path=@path";
        Bind(command, feature);
        using (var reader = command.ExecuteReader()) {
          if (!reader.Read()) return null;
          if (!(reader[0] is string install) || !InstallId(install) || !(reader[1] is string package) || !Hash(package) ||
              !(reader[2] is string source) || !Hash(source) || !(reader[3] is string state) || state != "pending" && state != "activated")
            throw new ConfigurationRuntimeObservations.InstallationReviewChangedException();
          marker = new JObject { ["installId"] = install, ["packageSha256"] = package, ["sourceSha256"] = source, ["state"] = state };
        }
      }
      var receipt = ScriptOriginMetadata.ReadInstallReceipt(db, transaction, feature);
      if (receipt == null || receipt.InstallId != (string)marker["installId"] || receipt.PackageSha256 != (string)marker["packageSha256"])
        throw new ConfigurationRuntimeObservations.InstallationReviewChangedException();
      return new JObject { ["receipt"] = new JObject { ["id"] = receipt.Id, ["libraryId"] = receipt.LibraryId,
          ["relativePath"] = receipt.RelativePath, ["installId"] = receipt.InstallId, ["packageSha256"] = receipt.PackageSha256,
          ["installedAt"] = receipt.InstalledAtUtc.ToUnixTimeMilliseconds() },
        ["sourceSha256"] = marker["sourceSha256"].DeepClone(), ["state"] = marker["state"].DeepClone() };
    }

    /// <summary>Called only from RecordInstalled's existing transaction after a new receipt is written and verified.</summary>
    internal static void RecordNewInstallation(SQLiteConnection db, SQLiteTransaction transaction, ScriptFeature feature,
      ScriptInstallReceipt receipt) {
      if (receipt == null || receipt.Id != feature.Id || receipt.LibraryId != feature.LibraryId || receipt.RelativePath != feature.RelativePath ||
          !InstallId(receipt.InstallId) || !Hash(receipt.PackageSha256)) throw new InvalidDataException("Invalid installation review receipt.");
      // Exact retries return earlier in ScriptOriginMetadata.RecordInstalled. They do not rehash, replace or add a missing historical marker.
      var sourceHash = ConfigurationRuntimeObservations.CaptureInstalledSourceHash(feature);
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "CREATE TABLE IF NOT EXISTS config_install_review(id TEXT NOT NULL,library_id TEXT NOT NULL,relative_path TEXT NOT NULL,install_id TEXT NOT NULL,package_sha256 TEXT NOT NULL,source_sha256 TEXT NOT NULL,state TEXT NOT NULL,PRIMARY KEY(id,library_id,relative_path))";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO config_install_review(id,library_id,relative_path,install_id,package_sha256,source_sha256,state) VALUES(@id,@library,@path,@install,@package,@source,'pending') " +
          "ON CONFLICT(id,library_id,relative_path) DO UPDATE SET install_id=excluded.install_id,package_sha256=excluded.package_sha256,source_sha256=excluded.source_sha256,state='pending' " +
          "WHERE config_install_review.install_id<>excluded.install_id";
        Bind(command, feature); command.Parameters.AddWithValue("@install", receipt.InstallId);
        command.Parameters.AddWithValue("@package", receipt.PackageSha256); command.Parameters.AddWithValue("@source", sourceHash);
        if (command.ExecuteNonQuery() != 1) throw new ConfigurationRuntimeObservations.InstallationReviewChangedException();
      }
      var written = Read(db, transaction, feature);
      if (written == null || (string)written["state"] != "pending" || (string)written["sourceSha256"] != sourceHash)
        throw new ConfigurationRuntimeObservations.InstallationReviewChangedException();
    }

    /// <summary>Node restart or omitted review fields cannot bypass a persisted pending first-enable marker.</summary>
    internal static JArray RequirePendingActivations(SQLiteConnection db, SQLiteTransaction transaction, JArray plans) {
      var activations = new JArray();
      foreach (JObject plan in plans) {
        if ((string)plan["row"]?["state"] != "enabled") continue;
        var feature = ConfigurationRuntimeObservations.Identity(plan); var marker = Read(db, transaction, feature);
        if (marker == null || (string)marker["state"] != "pending") continue;
        if (!(plan["expectedInstallReceipt"] is JObject receipt) || plan["expectedSourceSha256"]?.Type != JTokenType.String ||
            !JToken.DeepEquals(receipt, marker["receipt"]) || (string)plan["expectedSourceSha256"] != (string)marker["sourceSha256"])
          throw new ConfigurationRuntimeObservations.InstallationReviewChangedException();
        activations.Add(marker);
      }
      return activations;
    }

    /// <summary>Executed after locked source/receipt validation and before the same configuration transaction commits.</summary>
    internal static void Activate(SQLiteConnection db, SQLiteTransaction transaction, JArray activations) {
      foreach (JObject activation in activations) {
        var receipt = (JObject)activation["receipt"]; var feature = ConfigurationRuntimeObservations.Identity(receipt);
        using (var command = db.CreateCommand()) {
          command.Transaction = transaction;
          command.CommandText = "UPDATE config_install_review SET state='activated' WHERE id=@id AND library_id=@library AND relative_path=@path AND install_id=@install AND package_sha256=@package AND source_sha256=@source AND state='pending'";
          Bind(command, feature); command.Parameters.AddWithValue("@install", (string)receipt["installId"]);
          command.Parameters.AddWithValue("@package", (string)receipt["packageSha256"]); command.Parameters.AddWithValue("@source", (string)activation["sourceSha256"]);
          if (command.ExecuteNonQuery() != 1) throw new ConfigurationRuntimeObservations.InstallationReviewChangedException();
        }
      }
    }
  }
}
