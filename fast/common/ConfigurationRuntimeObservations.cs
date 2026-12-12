using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using System.Text;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Read-only, host-owned origin and policy evidence. Source comments and browser fields cannot create it.</summary>
  internal static class ConfigurationRuntimeObservations {
    internal static JObject PinnedIssuer() {
      using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("FastGoTo.ScriptTrustIssuer.xml")) {
        if (resource == null) return new JObject { ["publicXml"] = JValue.CreateNull() };
        if (resource.Length > 8192) throw new InvalidDataException();
        using (var reader = new StreamReader(resource, new UTF8Encoding(false, true)))
          return new JObject { ["publicXml"] = reader.ReadToEnd() };
      }
    }
    internal static ScriptFeature Identity(JObject body) {
      if (body["id"]?.Type != JTokenType.String || body["libraryId"]?.Type != JTokenType.String || body["relativePath"]?.Type != JTokenType.String) throw new InvalidDataException();
      var id = (string)body["id"]; var library = (string)body["libraryId"]; var path = (string)body["relativePath"];
      if (!ConfigurationRuntimeBridge.Uuid(id) || !ConfigurationRuntimeBridge.Uuid(library) || string.IsNullOrEmpty(path) ||
          path.Length > 4096 || path.IndexOfAny(new[] { '\\', ':', '\0' }) >= 0 || path.StartsWith("/", StringComparison.Ordinal) ||
          path.Split('/').Any(p => p.Length == 0 || p == "." || p == "..")) throw new InvalidDataException();
      return new ScriptFeature { Id = id, LibraryId = library, RelativePath = path };
    }
    internal static JObject Receipt(SQLiteConnection db, SQLiteTransaction tx, JObject identity) {
      var saved = ScriptOriginMetadata.ReadInstallReceipt(db, tx, Identity(identity));
      return new JObject { ["receipt"] = saved == null ? (JToken)JValue.CreateNull() : new JObject {
        ["id"] = saved.Id, ["libraryId"] = saved.LibraryId, ["relativePath"] = saved.RelativePath,
        ["installId"] = saved.InstallId, ["packageSha256"] = saved.PackageSha256,
        ["installedAt"] = saved.InstalledAtUtc.ToUnixTimeMilliseconds() } };
    }
    internal static void VerifyReceipt(SQLiteConnection db, SQLiteTransaction tx, JObject plan) {
      if (plan["expectedInstallReceipt"] == null) return;
      var expected = plan["expectedInstallReceipt"] as JObject;
      if (expected == null || expected.Count != 6 || expected.Properties().Any(p => !new[] {
          "id", "libraryId", "relativePath", "installId", "packageSha256", "installedAt" }.Contains(p.Name, StringComparer.Ordinal)) ||
          (string)expected["id"] != (string)plan["id"] || (string)expected["libraryId"] != (string)plan["libraryId"] ||
          (string)expected["relativePath"] != (string)plan["relativePath"]) throw new InstallationReviewChangedException();
      var actual = Receipt(db, tx, plan)["receipt"];
      if (actual == null || actual.Type == JTokenType.Null || !JToken.DeepEquals(actual, expected))
        throw new InstallationReviewChangedException();
    }
    internal static JObject Origin(SQLiteConnection db, SQLiteTransaction tx, JObject identity) {
      var feature = Identity(identity);
      var installed = ScriptOriginMetadata.ReadInstallReceipt(db, tx, feature);
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = "SELECT type FROM sqlite_master WHERE name='script_origin'";
        var kind = command.ExecuteScalar();
        if (kind == null) return new JObject { ["origin"] = JValue.CreateNull() };
        if ((string)kind != "table") throw new InvalidDataException();
        command.CommandText = "SELECT provenance,acquisition,first_seen_at,acquired_at FROM script_origin WHERE id=@id AND library_id=@library AND relative_path=@path";
        command.Parameters.AddWithValue("@id", feature.Id); command.Parameters.AddWithValue("@library", feature.LibraryId); command.Parameters.AddWithValue("@path", feature.RelativePath);
        using (var reader = command.ExecuteReader()) {
          if (!reader.Read()) return new JObject { ["origin"] = JValue.CreateNull() };
          var provenance = reader.GetString(0); var acquisition = reader.GetString(1); var seen = reader.GetInt64(2);
          long? acquired = reader.IsDBNull(3) ? (long?)null : reader.GetInt64(3);
          if (provenance != "unknown" || !new[] { "first-discovered", "import", "install", "copy" }.Contains(acquisition) ||
              seen < 0 || seen > 253402300799999L || acquired.HasValue && (acquired < 0 || acquired > 253402300799999L) ||
              acquisition == "first-discovered" && acquired.HasValue || acquisition != "first-discovered" && (!acquired.HasValue || acquired.Value != seen)) throw new InvalidDataException();
          return new JObject { ["origin"] = new JObject { ["provenance"] = provenance, ["acquisition"] = acquisition,
            ["firstSeen"] = seen, ["acquiredAt"] = acquired.HasValue ? new JValue(acquired.Value) : JValue.CreateNull(),
            ["installedAt"] = installed == null ? JValue.CreateNull() : new JValue(installed.InstalledAtUtc.ToUnixTimeMilliseconds()) } };
        }
      }
    }
    internal static JArray Targets(JToken token) {
      var targets = token as JArray;
      if (targets == null || targets.Count > 256 || Encoding.UTF8.GetByteCount(targets.ToString(Newtonsoft.Json.Formatting.None)) > 256 * 1024) throw new InvalidDataException();
      var seen = new HashSet<string>(StringComparer.Ordinal);
      foreach (var item in targets) {
        var target = item as JObject;
        if (target == null || target.Count != 3 || target.Properties().Any(property => !new[] { "id", "libraryId", "relativePath" }.Contains(property.Name, StringComparer.Ordinal))) throw new InvalidDataException();
        var feature = Identity(target); if (!seen.Add(feature.Id)) throw new InvalidDataException();
      }
      return targets;
    }
    private static Dictionary<string, string> ConfiguredRoots() {
      var roots = new Dictionary<string, string>(StringComparer.Ordinal); var duplicates = new HashSet<string>(StringComparer.Ordinal);
      foreach (var configured in Settings.NodeProjectRoots) {
        try {
          var root = ScriptConfigurationService.PhysicalPath(configured);
          var file = Path.Combine(root, "package.json"); if (new FileInfo(file).Length > 1024 * 1024) continue;
          var package = ConfigurationRuntimeBridge.Parse(File.ReadAllText(file, new UTF8Encoding(false, true)));
          var id = (string)package["fastgoto"]?["libraryId"]; if (!ConfigurationRuntimeBridge.Uuid(id)) continue;
          if (roots.TryGetValue(id, out var old) && !string.Equals(old, root, StringComparison.OrdinalIgnoreCase)) duplicates.Add(id);
          else roots[id] = root;
        } catch { }
      }
      foreach (var id in duplicates) roots.Remove(id); return roots;
    }
    private static bool ResolveSource(ScriptFeature feature, Dictionary<string, string> roots) {
      if (!roots.TryGetValue(feature.LibraryId, out var root)) return false;
      try {
        var expected = Path.GetFullPath(Path.Combine(root, feature.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var physical = ScriptConfigurationService.PhysicalPath(expected);
        if (!string.Equals(expected, physical, StringComparison.OrdinalIgnoreCase) || !physical.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !ScriptFeatureMetadata.Categories.Contains(feature.RelativePath.Split('/')[0], StringComparer.Ordinal) ||
            !new[] { ".js", ".cjs", ".mjs" }.Contains(Path.GetExtension(physical), StringComparer.OrdinalIgnoreCase)) return false;
        feature.Root = root; feature.File = physical; return true;
      } catch { return false; }
    }
    private static JObject DevelopmentEvidence(JObject body, SQLiteConnection db, SQLiteTransaction tx,
      ScriptDevelopmentPolicy policy, Dictionary<string, string> roots, JToken origin) {
      var feature = Identity(body);
      var observation = new JObject { ["eligible"] = false, ["denied"] = false, ["identityConflict"] = false, ["denialBindingsAvailable"] = false };
      try {
        if (db != null) using (var command = db.CreateCommand()) {
          command.Transaction = tx; command.CommandText = "SELECT type FROM sqlite_master WHERE name='config'";
          var kind = command.ExecuteScalar();
          if (kind != null) {
            if ((string)kind != "table") throw new InvalidDataException();
            command.CommandText = "SELECT library_id,relative_path,state FROM config WHERE id=@id";
            command.Parameters.AddWithValue("@id", feature.Id);
            using (var reader = command.ExecuteReader()) if (reader.Read()) {
              var library = reader.GetString(0); var relative = reader.GetString(1); var state = reader.GetString(2);
              if (!ConfigurationRuntimeBridge.Uuid(library) || state != "enabled" && state != "disabled") throw new InvalidDataException();
              observation["denied"] = state == "disabled";
              observation["identityConflict"] = library != feature.LibraryId || relative != feature.RelativePath;
            }
          }
        }
        observation["denialBindingsAvailable"] = true;
      } catch { observation["denialBindingsAvailable"] = false; }
      if (origin is JObject observed) {
        feature.Origin = new ScriptOrigin { Provenance = (string)observed["provenance"], Acquisition = (string)observed["acquisition"],
          FirstSeenUtc = DateTimeOffset.FromUnixTimeMilliseconds((long)observed["firstSeen"]),
          AcquiredAtUtc = observed["acquiredAt"]?.Type == JTokenType.Integer ? DateTimeOffset.FromUnixTimeMilliseconds((long)observed["acquiredAt"]) : (DateTimeOffset?)null,
          InstalledAtUtc = observed["installedAt"]?.Type == JTokenType.Integer ? DateTimeOffset.FromUnixTimeMilliseconds((long)observed["installedAt"]) : (DateTimeOffset?)null };
      }
      if (feature.Origin != null && policy != null && ResolveSource(feature, roots))
        observation["eligible"] = policy.Allows(feature, App.appPath, Settings.NodeProjectRoot,
          Settings.NodeRuntimeProjectRoot, ScriptConfigurationService.PhysicalPath);
      return observation;
    }
    internal static JObject Development(JObject body) {
      return ReadBatch(new JArray(new JObject { ["id"] = body["id"].DeepClone(), ["libraryId"] = body["libraryId"].DeepClone(), ["relativePath"] = body["relativePath"].DeepClone() }), true)["entries"][0]["development"] as JObject;
    }
    internal static JObject ReadBatch(JArray targets, bool includeDevelopment) {
      var entries = new JArray(); var roots = includeDevelopment ? ConfiguredRoots() : null;
      var policy = includeDevelopment ? ScriptDevelopmentPolicy.Load() : null;
      SQLiteConnection db = null; SQLiteTransaction tx = null;
      var unavailable = false;
      try {
        if (File.Exists(CredentialVault.ExistingDatabasePath)) {
          try {
            var options = new SQLiteConnectionStringBuilder { DataSource = CredentialVault.ExistingDatabasePath, ReadOnly = true, FailIfMissing = true, Pooling = false, DefaultTimeout = 5 };
            db = new SQLiteConnection(options.ToString()); db.Open();
#pragma warning disable 618
            tx = db.BeginTransaction(true);
#pragma warning restore 618
          } catch { tx?.Dispose(); tx = null; db?.Dispose(); db = null; unavailable = true; }
        }
        foreach (JObject target in targets) {
          JToken origin = JValue.CreateNull();
          if (db != null) try { origin = Origin(db, tx, target)["origin"].DeepClone(); } catch { }
          var entry = (JObject)target.DeepClone(); entry["origin"] = origin;
          // A durable pending marker is independent of the lifetime of the Node process or browser review map.
          entry["installationReview"] = db == null ? JValue.CreateNull() :
            (JToken)ConfigurationInstallationReview.Read(db, tx, Identity(target)) ?? JValue.CreateNull();
          if (includeDevelopment) {
            var development = DevelopmentEvidence(target, db, tx, policy, roots, origin);
            if (unavailable) development["denialBindingsAvailable"] = false;
            entry["development"] = development;
          }
          entries.Add(entry);
        }
        return new JObject { ["entries"] = entries };
      } finally { tx?.Dispose(); db?.Dispose(); }
    }
    /// <summary>Locks only the source identities in the temporary installation-review activation plan.</summary>
    internal sealed class InstallationReviewChangedException : InvalidOperationException { }
    internal static string CaptureInstalledSourceHash(ScriptFeature feature) {
      try { return InstallationSourceGuards.CaptureInstalledHash(feature); } catch { throw new InstallationReviewChangedException(); }
    }
    internal static InstallationSourceGuards LockInstallSources(JArray plans) {
      try { return new InstallationSourceGuards(plans); } catch { throw new InstallationReviewChangedException(); }
    }

    internal sealed class InstallationSourceGuards : IDisposable {
      private sealed class Entry { internal ScriptFeature Feature; internal FileStream Stream; internal string Hash; }
      private readonly List<Entry> files = new List<Entry>();
      private readonly Dictionary<string, SafeFileHandle> directories = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
      internal InstallationSourceGuards(JArray plans) {
        try {
          var targets = plans.OfType<JObject>().Where(plan => plan["expectedSourceSha256"] != null).ToArray();
          if (targets.Length > 256) throw new InvalidDataException("Installation review exceeds source limit.");
          var roots = ConfiguredRoots(); long total = 0;
          foreach (var plan in targets) {
            var hash = (string)plan["expectedSourceSha256"];
            if (plan["expectedInstallReceipt"] == null || (string)plan["row"]?["state"] != "enabled" ||
                hash == null || hash.Length != 64 || hash.Any(c => !(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')))
              throw new InvalidDataException("Invalid installation review source binding.");
            var feature = Identity(plan);
            if (!ResolveSource(feature, roots)) throw new InvalidDataException("Installation review source changed.");
            // Prevent directory replacement/renaming along the complete resolved path while its file lock is held.
            // FILE_SHARE_READ|FILE_SHARE_WRITE permits unrelated child-file activity; omitting DELETE blocks path replacement.
            for (var directory = Path.GetDirectoryName(feature.File); !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory)) {
              if (directories.ContainsKey(directory)) continue;
              var handle = OpenDirectory(directory, 0, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
              if (handle.IsInvalid) { handle.Dispose(); throw new IOException("Installation review source cannot be locked."); }
              directories.Add(directory, handle);
            }
            // FILE_SHARE_READ rejects concurrent source writers and replacement; keep the handle until COMMIT/rollback.
            var stream = new FileStream(feature.File, FileMode.Open, FileAccess.Read, FileShare.Read);
            try {
              if (stream.Length > 2 * 1024 * 1024 || (total += stream.Length) > 32 * 1024 * 1024)
                throw new InvalidDataException("Installation review exceeds source limit.");
              if (!string.Equals(FinalPath(stream.SafeFileHandle), feature.File, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Installation review source changed.");
              using (var sha = SHA256.Create()) {
                var actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                if (actual != hash) throw new InvalidDataException("Installation review source changed.");
              }
              files.Add(new Entry { Feature = feature, Stream = stream, Hash = hash }); stream = null;
            } finally { stream?.Dispose(); }
          }
          Revalidate();
        } catch { Dispose(); throw; }
      }
      internal static string CaptureInstalledHash(ScriptFeature installed) {
        if (installed == null || string.IsNullOrEmpty(installed.File)) throw new InvalidDataException("Missing installed source.");
        var feature = Identity(new JObject { ["id"] = installed.Id, ["libraryId"] = installed.LibraryId, ["relativePath"] = installed.RelativePath });
        if (!ResolveSource(feature, ConfiguredRoots()) || !string.Equals(Path.GetFullPath(installed.File), feature.File, StringComparison.OrdinalIgnoreCase))
          throw new InvalidDataException("Installed source target changed.");
        using (var guards = new InstallationSourceGuards(new JArray())) {
          for (var directory = Path.GetDirectoryName(feature.File); !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory)) {
            var handle = OpenDirectory(directory, 0, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (handle.IsInvalid) { handle.Dispose(); throw new IOException("Installed source cannot be locked."); }
            guards.directories.Add(directory, handle);
          }
          using (var stream = new FileStream(feature.File, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            if (stream.Length > 2 * 1024 * 1024 || !string.Equals(FinalPath(stream.SafeFileHandle), feature.File, StringComparison.OrdinalIgnoreCase))
              throw new InvalidDataException("Installed source target changed.");
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
          }
        }
      }
      internal void Revalidate() {
        if (files.Count == 0) return;
        var roots = ConfiguredRoots();
        foreach (var entry in files) {
          var feature = entry.Feature;
          if (!roots.TryGetValue(feature.LibraryId, out var root) || !string.Equals(root, feature.Root, StringComparison.OrdinalIgnoreCase) ||
              !string.Equals(FinalPath(entry.Stream.SafeFileHandle), feature.File, StringComparison.OrdinalIgnoreCase) ||
              !string.Equals(ScriptConfigurationService.PhysicalPath(Path.Combine(root, feature.RelativePath.Replace('/', Path.DirectorySeparatorChar))), feature.File, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Installation review source changed.");
          entry.Stream.Position = 0;
          using (var sha = SHA256.Create())
            if (BitConverter.ToString(sha.ComputeHash(entry.Stream)).Replace("-", "").ToLowerInvariant() != entry.Hash)
              throw new InvalidDataException("Installation review source changed.");
        }
      }
      public void Dispose() {
        foreach (var entry in files) entry.Stream.Dispose(); files.Clear();
        foreach (var handle in directories.Values) handle.Dispose(); directories.Clear();
      }
      private static string FinalPath(SafeFileHandle handle) {
        var buffer = new StringBuilder(32768); var count = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (count == 0 || count >= buffer.Capacity) throw new IOException("Installation source path is unavailable.");
        var path = buffer.ToString();
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) path = @"\\" + path.Substring(8);
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path.Substring(4);
        return path.TrimEnd(Path.DirectorySeparatorChar);
      }
      [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
      private static extern SafeFileHandle OpenDirectory(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
      [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
      private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    }

    internal static JObject Observe(SQLiteConnection db, SQLiteTransaction tx, JArray targets) {
      var roots = ConfiguredRoots(); var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
      var features = targets.OfType<JObject>().Select(Identity).ToArray();
      if (features.Any(feature => !ResolveSource(feature, roots))) throw new InvalidDataException("Discovery identity changed.");
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "CREATE TABLE IF NOT EXISTS script_origin(id TEXT NOT NULL,library_id TEXT NOT NULL,relative_path TEXT NOT NULL,provenance TEXT NOT NULL,acquisition TEXT NOT NULL,first_seen_at INTEGER NOT NULL,acquired_at INTEGER,PRIMARY KEY(id,library_id,relative_path))";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO script_origin(id,library_id,relative_path,provenance,acquisition,first_seen_at,acquired_at) VALUES(@id,@library,@path,'unknown','first-discovered',@seen,NULL) ON CONFLICT(id,library_id,relative_path) DO NOTHING";
        foreach (var feature in features) {
          command.Parameters.Clear(); command.Parameters.AddWithValue("@id", feature.Id);
          command.Parameters.AddWithValue("@library", feature.LibraryId); command.Parameters.AddWithValue("@path", feature.RelativePath);
          command.Parameters.AddWithValue("@seen", now); command.ExecuteNonQuery();
        }
      }
      return new JObject { ["observed"] = features.Length };
    }
  }
}
