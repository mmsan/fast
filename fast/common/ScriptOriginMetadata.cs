using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;

namespace fast {
  /// <summary>Display-only arrival metadata is independent of authorship and never grants execution authority.</summary>
  internal sealed class ScriptOrigin {
    internal string Provenance, Acquisition;
    internal DateTimeOffset FirstSeenUtc;
    internal DateTimeOffset? AcquiredAtUtc, InstalledAtUtc;
  }

  /// <summary>Display-only successful-install receipt; never grants trust or replaces protected authorization.</summary>
  internal sealed class ScriptInstallReceipt {
    internal string Id, LibraryId, RelativePath, InstallId, PackageSha256;
    internal DateTimeOffset InstalledAtUtc;
  }

  /// <summary>Host-local observations in the existing database; no script/Node import or credential dependency.</summary>
  internal static class ScriptOriginMetadata {
    // The table is separate from config: pending scripts also need an observation, but must not gain a trust row.
    private static void EnsureTable(SQLiteConnection db, SQLiteTransaction transaction) {
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "CREATE TABLE IF NOT EXISTS script_origin(" +
          "id TEXT NOT NULL,library_id TEXT NOT NULL,relative_path TEXT NOT NULL," +
          "provenance TEXT NOT NULL,acquisition TEXT NOT NULL,first_seen_at INTEGER NOT NULL,acquired_at INTEGER," +
          "PRIMARY KEY(id,library_id,relative_path))";
        command.ExecuteNonQuery();
      }
    }

    /// <summary>Called only after host enumeration resolves duplicate/physical identities; ordinary edits preserve dates.</summary>
    internal static void Attach(IEnumerable<ScriptFeature> inventory) {
      var features = inventory.ToArray();
      foreach (var feature in features) feature.Origin = null;
      var valid = features.Where(HasIdentity).ToArray();
      if (valid.Length == 0) return;
      try {
        var records = SqliteStore.ProtectedTransaction((db, transaction) => {
          EnsureTable(db, transaction);
          var result = new Dictionary<ScriptFeature, ScriptOrigin>();
          var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
          foreach (var feature in valid) {
            // INSERT-only: a rescan, edit, restart, update, or removal/re-add cannot reset/reclassify this identity.
            Insert(db, transaction, feature, "unknown", "first-discovered", now, null);
            var origin = Read(db, transaction, feature);
            origin.InstalledAtUtc = ReadInstalled(db, transaction, feature);
            result.Add(feature, origin);
          }
          return result;
        });
        // Do not display an observation as saved until the whole transaction actually commits.
        foreach (var pair in records) pair.Key.Origin = pair.Value;
      } catch (Exception error) when (error is SQLiteException || error is IOException || error is InvalidDataException ||
          error is UnauthorizedAccessException || error is TypeInitializationException) {
        // Includes SqliteStore static-initialization failure: discovery must still reach the existing authorization gate.
        // Source details are unavailable, not invented in memory. Execution authorization still follows its own gate.
      }
    }

    /// <summary>
    /// Reserved host-only integration seam, not currently called. A future installer must validate identity/paths,
    /// finish the user-confirmed file acquisition and record it before exposing that new identity to discovery.
    /// Never wire this to script annotations, Node descriptors, config import, or an untrusted emit endpoint.
    /// Only a real dedicated-package installer uses "install". Authorship remains unverified for every entry.
    /// Caller holds the service gate and its existing database transaction. This method neither installs nor enables.
    /// </summary>
    internal static void RecordAcquisition(SQLiteConnection db, SQLiteTransaction transaction, ScriptFeature feature,
        string acquisition) {
      if (!HasIdentity(feature) || (acquisition != "import" && acquisition != "install" && acquisition != "copy"))
        throw new InvalidDataException("Invalid host acquisition record.");
      EnsureTable(db, transaction);
      var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
      // Existing observations win. Edits/updates do not reset arrival or reclassify the entry.
      Insert(db, transaction, feature, "unknown", acquisition, now, now);
    }

    /// <summary>Records and reads back successful local installation; exact retries preserve its original completion time.</summary>
    internal static ScriptInstallReceipt RecordInstalled(SQLiteConnection db, SQLiteTransaction transaction, ScriptFeature feature,
        string installId, string packageSha256) => RecordInstalledCore(db, transaction, feature, installId, packageSha256, DateTimeOffset.UtcNow, true);

    // Current package installation preserves default-enabled/manual-disable policy. Do not revive legacy source approval.
    internal static void RecordPackageInstalled(SQLiteConnection db, SQLiteTransaction transaction, ScriptFeature feature,
        string installId, string packageSha256, DateTimeOffset installedAt) {
      // Historical activation markers retain their original receipt/recovery contract; they are never silently reset.
      if (ConfigurationInstallationReview.Read(db, transaction, feature) != null) return;
      RecordInstalledCore(db, transaction, feature, installId, packageSha256, installedAt, false);
    }

    private static ScriptInstallReceipt RecordInstalledCore(SQLiteConnection db, SQLiteTransaction transaction, ScriptFeature feature,
        string installId, string packageSha256, DateTimeOffset installedAt, bool legacyReview) {
      if (!HasIdentity(feature) || !ValidInstallId(installId) || !ValidPackageHash(packageSha256))
        throw new InvalidDataException("Invalid completed-install record.");
      EnsureTable(db, transaction); EnsureInstallTable(db, transaction);
      var prior = ReadInstallReceipt(db, transaction, feature);
      if (prior != null && prior.InstallId == installId) {
        if (prior.PackageSha256 != packageSha256) throw new InvalidDataException("Install receipt identity conflict.");
        return prior;
      }
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM script_install_origin WHERE install_id=@install AND package_sha256<>@sha";
        command.Parameters.AddWithValue("@install", installId); command.Parameters.AddWithValue("@sha", packageSha256);
        if (Convert.ToInt64(command.ExecuteScalar()) != 0) throw new InvalidDataException("Install receipt package conflict.");
      }
      var now = installedAt.ToUnixTimeMilliseconds();
      if (now < 0 || now > 253402300799999L) throw new InvalidDataException("Invalid completed-install time.");
      Insert(db, transaction, feature, "unknown", "install", now, now);
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO script_install_origin(id,library_id,relative_path,installed_at,install_id,package_sha256) " +
          "VALUES(@id,@library,@path,@at,@install,@sha) ON CONFLICT(id,library_id,relative_path) DO UPDATE SET " +
          "installed_at=excluded.installed_at,install_id=excluded.install_id,package_sha256=excluded.package_sha256";
        BindIdentity(command, feature); command.Parameters.AddWithValue("@at", now);
        command.Parameters.AddWithValue("@install", installId); command.Parameters.AddWithValue("@sha", packageSha256);
        command.ExecuteNonQuery();
      }
      var saved = ReadInstallReceipt(db, transaction, feature);
      if (saved == null || saved.InstallId != installId || saved.PackageSha256 != packageSha256 ||
          saved.InstalledAtUtc.ToUnixTimeMilliseconds() != now) throw new InvalidDataException("Install receipt readback failed.");
      // The future confirmed installer records its first-enable marker in this exact receipt transaction.
      // The exact-retry return above intentionally does not invent a marker for historical installations.
      if (legacyReview) ConfigurationInstallationReview.RecordNewInstallation(db, transaction, feature, saved);
      return saved;
    }

    /// <summary>Creates display metadata only in the caller's confirmed-install transaction.</summary>
    private static void EnsureInstallTable(SQLiteConnection db, SQLiteTransaction transaction) {
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "CREATE TABLE IF NOT EXISTS script_install_origin(" +
          "id TEXT NOT NULL,library_id TEXT NOT NULL,relative_path TEXT NOT NULL,installed_at INTEGER NOT NULL," +
          "install_id TEXT NOT NULL,package_sha256 TEXT NOT NULL,PRIMARY KEY(id,library_id,relative_path))";
        command.ExecuteNonQuery();
      }
    }

    /// <summary>Reads a validated receipt in the caller's snapshot without creating schema or changing timestamps.</summary>
    internal static ScriptInstallReceipt ReadInstallReceipt(SQLiteConnection db, SQLiteTransaction transaction, ScriptFeature feature) {
      if (!HasIdentity(feature)) throw new InvalidDataException("Invalid installed identity.");
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "SELECT type FROM sqlite_master WHERE name='script_install_origin'";
        var type = command.ExecuteScalar();
        if (type == null) return null;
        if (!string.Equals(type as string, "table", StringComparison.Ordinal)) throw new InvalidDataException("Invalid install receipt storage.");
        command.CommandText = "SELECT installed_at,install_id,package_sha256 FROM script_install_origin " +
          "WHERE id=@id AND library_id=@library AND relative_path=@path";
        BindIdentity(command, feature);
        using (var reader = command.ExecuteReader()) {
          if (!reader.Read()) return null;
          if (!(reader[0] is long time) || time < 0 || time > 253402300799999L ||
              !(reader[1] is string installId) || !ValidInstallId(installId) ||
              !(reader[2] is string packageSha256) || !ValidPackageHash(packageSha256))
            throw new InvalidDataException("Invalid completed-install receipt.");
          return new ScriptInstallReceipt { Id = feature.Id, LibraryId = feature.LibraryId, RelativePath = feature.RelativePath,
            InstallId = installId, PackageSha256 = packageSha256, InstalledAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(time) };
        }
      }
    }

    /// <summary>Returns only local completion time; a missing receipt is not an installation claim.</summary>
    private static DateTimeOffset? ReadInstalled(SQLiteConnection db, SQLiteTransaction transaction, ScriptFeature feature) {
      return ReadInstallReceipt(db, transaction, feature)?.InstalledAtUtc;
    }

    private static bool ValidInstallId(string value) => Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && id.ToString("N") == value;
    private static bool ValidPackageHash(string value) => value != null && System.Text.RegularExpressions.Regex.IsMatch(value, "^[0-9a-f]{64}$");

    private static bool HasIdentity(ScriptFeature feature) => feature != null && feature.Error == null &&
      CanonicalUuid(feature.Id) && CanonicalUuid(feature.LibraryId) && !string.IsNullOrEmpty(feature.RelativePath) &&
      feature.RelativePath.Length <= 4096 && feature.RelativePath.IndexOf('\\') < 0 && feature.RelativePath.IndexOf(':') < 0 &&
      !feature.RelativePath.StartsWith("/", StringComparison.Ordinal) &&
      feature.RelativePath.Split('/').All(p => p.Length > 0 && p != "." && p != "..");

    private static bool CanonicalUuid(string value) => Guid.TryParseExact(value, "D", out var id) &&
      id != Guid.Empty && id.ToString("D") == value;
    private static bool ValidProvenance(string value) => value == "unknown";

    private static void BindIdentity(SQLiteCommand command, ScriptFeature feature) {
      command.Parameters.AddWithValue("@id", feature.Id);
      command.Parameters.AddWithValue("@library", feature.LibraryId);
      command.Parameters.AddWithValue("@path", feature.RelativePath);
    }

    private static void Insert(SQLiteConnection db, SQLiteTransaction transaction, ScriptFeature feature,
        string provenance, string acquisition, long firstSeen, long? acquiredAt) {
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO script_origin(id,library_id,relative_path,provenance,acquisition,first_seen_at,acquired_at) " +
          "VALUES(@id,@library,@path,@provenance,@acquisition,@seen,@acquired) " +
          "ON CONFLICT(id,library_id,relative_path) DO NOTHING";
        BindIdentity(command, feature);
        command.Parameters.AddWithValue("@provenance", provenance);
        command.Parameters.AddWithValue("@acquisition", acquisition);
        command.Parameters.AddWithValue("@seen", firstSeen);
        command.Parameters.AddWithValue("@acquired", (object)acquiredAt ?? DBNull.Value);
        command.ExecuteNonQuery();
      }
    }

    private static ScriptOrigin Read(SQLiteConnection db, SQLiteTransaction transaction, ScriptFeature feature) {
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "SELECT provenance,acquisition,first_seen_at,acquired_at FROM script_origin " +
          "WHERE id=@id AND library_id=@library AND relative_path=@path";
        BindIdentity(command, feature);
        using (var reader = command.ExecuteReader()) {
          if (!reader.Read() || !(reader[0] is string provenance) || !(reader[1] is string acquisition) ||
              !(reader[2] is long firstSeen) || firstSeen < 0 || firstSeen > 253402300799999L || !ValidProvenance(provenance))
            throw new InvalidDataException("Script origin record is invalid.");
          long? acquiredAt = reader.IsDBNull(3) ? (long?)null : reader[3] as long?;
          if ((!reader.IsDBNull(3) && !acquiredAt.HasValue) ||
              (acquiredAt.HasValue && (acquiredAt.Value < 0 || acquiredAt.Value > 253402300799999L)) ||
              acquisition == "first-discovered" && acquiredAt.HasValue ||
              acquisition != "first-discovered" && (acquisition != "import" && acquisition != "install" && acquisition != "copy" ||
                !acquiredAt.HasValue || acquiredAt.Value != firstSeen))
            throw new InvalidDataException("Script origin record is invalid.");
          return new ScriptOrigin { Provenance = provenance, Acquisition = acquisition,
            FirstSeenUtc = DateTimeOffset.FromUnixTimeMilliseconds(firstSeen),
            AcquiredAtUtc = acquiredAt.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(acquiredAt.Value) : (DateTimeOffset?)null };
        }
      }
    }
  }
}
