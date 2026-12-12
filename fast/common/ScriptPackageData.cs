using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>A typed SQLite script record; export selection never changes its captured bytes.</summary>
  internal sealed class ScriptPackageDataEntry {
    internal string ScriptId, Name, Type, Sha256, Status;
    internal long Length;
    internal byte[] Bytes;
    internal bool Selected = true;
    internal readonly List<ScriptPackageEntry> Parts = new List<ScriptPackageEntry>();
  }

  /// <summary>Bounded script-store transport and receipt-backed recovery. No configuration or credential data is accessed.</summary>
  internal static class ScriptPackageData {
    internal const string Prefix = "assets/fast-package-data/", DictionaryOwner = "b89718bf-8a75-4b96-9937-424633b78966";
    internal const int PartBytes = 4 * 1024 * 1024, ChunkBytes = 512 * 1024;

    /// <summary>Requires a canonical persistent owner, literal non-temporary key and native storage type.</summary>
    private static void ValidateIdentity(string owner, string name, string type) {
      if (!Guid.TryParseExact(owner, "D", out var id) || id == Guid.Empty || id.ToString("D") != owner ||
          string.IsNullOrEmpty(name) || name.Length > 1024 || name.StartsWith("__", StringComparison.Ordinal) ||
          !new[] { "string", "hash", "list", "set", "zset" }.Contains(type)) throw new InvalidDataException("Invalid persistent script data record.");
    }

    /// <summary>Rejects unknown fields, including expiration and local database bookkeeping.</summary>
    private static void Shape(JObject value, params string[] fields) {
      if (value == null || value.Count != fields.Length || value.Properties().Any(p => !fields.Contains(p.Name, StringComparer.Ordinal)))
        throw new InvalidDataException("Invalid script data fields.");
    }

    /// <summary>Checks typed data independently of the runtime and rejects duplicate JSON properties.</summary>
    internal static void ValidateRecord(ScriptPackageDataEntry entry) {
      ValidateIdentity(entry.ScriptId, entry.Name, entry.Type);
      if (entry.Bytes == null || entry.Bytes.LongLength != entry.Length || entry.Length < 1 || entry.Length > ScriptPackageService.MaxTotalBytes ||
          ScriptPackageService.Hash(entry.Bytes) != entry.Sha256) throw new InvalidDataException("script data integrity check failed.");
      var value = ConfigurationRuntimeBridge.Parse(ScriptPackageService.Utf8.GetString(entry.Bytes), ScriptPackageService.MaxTotalBytes);
      Shape(value, "scriptId", "name", "type", "value");
      if (value["scriptId"]?.Type != JTokenType.String || (string)value["scriptId"] != entry.ScriptId ||
          value["name"]?.Type != JTokenType.String || (string)value["name"] != entry.Name || value["type"]?.Type != JTokenType.String || (string)value["type"] != entry.Type)
        throw new InvalidDataException("script data and inventory disagree.");
      var data = value["value"];
      bool valid;
      if (entry.Type == "string") valid = data?.Type == JTokenType.String;
      else if (entry.Type == "hash") valid = data is JObject map && map.Count <= 1000000 && map.Properties().All(p => p.Value.Type == JTokenType.String);
      else if (!(data is JArray items) || items.Count > 1000000) valid = false;
      else if (entry.Type == "zset") {
        var members = new HashSet<string>(StringComparer.Ordinal);
        valid = items.All(item => item is JArray pair && pair.Count == 2 && pair[0].Type == JTokenType.String && members.Add((string)pair[0]) &&
          (pair[1].Type == JTokenType.Integer || pair[1].Type == JTokenType.Float) && !double.IsNaN((double)pair[1]) && !double.IsInfinity((double)pair[1]));
      } else valid = items.All(item => item.Type == JTokenType.String) && (entry.Type != "set" || items.Select(item => (string)item).Distinct(StringComparer.Ordinal).Count() == items.Count);
      if (!valid) throw new InvalidDataException("Invalid typed script data value.");
    }

    /// <summary>Recognizes the one built-in shared corpus dependency without evaluating a script.</summary>
    internal static bool UsesDictionary(IEnumerable<ScriptPackageEntry> entries) {
      return entries.Where(e => e.Kind == "script" || e.Kind == "dependency").Any(e => {
        var text = ScriptPackageService.DecodeText(e.Bytes);
        return Regex.IsMatch(text, @"fastjs-runtime/utils/(?:dictionary|translate)\.js|\bf\.translate\s*\(|(?m)^\s*//\s*@package-data-owner\s+(?:5cJdeNnjyd23cNNIVE1uIo|b89718bf-8a75-4b96-9937-424633b78966)\s*$");
      });
    }

    /// <summary>Projects only package-selected script identities, never configuration values.</summary>
    private static JArray Scripts(IEnumerable<ScriptPackageScript> scripts) {
      return new JArray(scripts.Select(s => new JObject { ["id"] = s.Id, ["relativePath"] = s.RelativePath }));
    }

    /// <summary>Captures all eligible owned keys; the UI may then deselect individual records.</summary>
    internal static void LoadExport(ScriptPackageExportPreview preview) {
      var runtime = ScriptPackageRuntime.Live();
      runtime.RequireDataCapabilities();
      preview.DataGeneration = runtime.Generation;
      var result = runtime.Call("packageData", new JObject { ["action"] = "snapshot", ["libraryId"] = ScriptPackageService.LibraryId(preview.Root),
        ["root"] = preview.Root, ["scripts"] = Scripts(preview.Scripts), ["dictionary"] = UsesDictionary(preview.Entries) });
      preview.DataToken = (string)result["token"];
      try {
        if (!ConfigurationRuntimeBridge.Uuid(preview.DataToken) || !(result["records"] is JArray records) || records.Count > ScriptPackageService.MaxEntries)
          throw new InvalidDataException("script data snapshot unavailable.");
        long total = preview.Entries.Sum(e => e.Length);
        for (var index = 0; index < records.Count; index++) {
          var entry = ReadMetadata(records[index] as JObject, false);
          if ((total += entry.Length) > ScriptPackageService.MaxTotalBytes) throw new InvalidDataException("Package including script data exceeds size limit.");
          entry.Bytes = ReadChunks(entry.Length, offset => runtime.Call("packageData", new JObject { ["action"] = "read", ["token"] = preview.DataToken, ["index"] = index, ["offset"] = offset }));
          ValidateRecord(entry); preview.Data.Add(entry);
        }
        RequireOwners(preview.Data, preview.Scripts, UsesDictionary(preview.Entries));
        runtime.RequireCurrent(preview.DataGeneration);
      } catch { ReleaseExport(preview); throw; }
    }

    /// <summary>Releases an abandoned snapshot without blocking the UI or changing any data.</summary>
    internal static void ReleaseExport(ScriptPackageExportPreview preview) {
      if (preview == null) return;
      lock (preview) {
        if (preview.DataToken == null) return;
        var token = preview.DataToken; preview.DataToken = null;
        preview.DataRelease = System.Threading.Tasks.Task.Run(() => { try { ConfigurationRuntimeEffects.Invoke("packageData", new JObject { ["action"] = "release", ["token"] = token }, preview.DataGeneration); } catch { } });
      }
    }

    /// <summary>Waits for snapshot cleanup on a worker before allocating the next selection snapshot.</summary>
    internal static void ReleaseExportNow(ScriptPackageExportPreview preview) {
      if (preview == null) return;
      ReleaseExport(preview);
      System.Threading.Tasks.Task release;
      lock (preview) release = preview.DataRelease;
      release?.GetAwaiter().GetResult();
    }

    /// <summary>Reclaims an unconfirmed upload when an installation preview is closed or replaced.</summary>
    internal static void ReleaseImport(ScriptPackageInstallPreview preview) {
      if (preview?.DataToken == null) return;
      var token = preview.DataToken; preview.DataToken = null;
      System.Threading.Tasks.Task.Run(() => { try { ConfigurationRuntimeEffects.Invoke("packageData", new JObject { ["action"] = "release", ["token"] = token }, preview.RuntimeGeneration); } catch { } });
    }

    /// <summary>Revalidates only the selected captured records and attaches bounded immutable resource parts.</summary>
    internal static void AttachExport(ScriptPackageExportPreview approved, ScriptPackageExportPreview current) {
      if (approved.DataToken == null) return;
      var selected = approved.Data.Where(d => d.Selected).ToArray();
      var runtime = ScriptPackageRuntime.Live(); runtime.RequireCurrent(approved.DataGeneration);
      var result = runtime.Call("packageData", new JObject { ["action"] = "validate", ["token"] = approved.DataToken,
        ["indices"] = new JArray(approved.Data.Select((entry, index) => new { entry, index }).Where(item => item.entry.Selected).Select(item => item.index)) });
      if ((bool?)result["valid"] != true) throw new IOException("script data changed after preview.");
      var scope = ScriptPackageService.Hash(ScriptPackageService.Utf8.GetBytes(string.Join("\n", current.Scripts.Select(s => s.Id).OrderBy(id => id, StringComparer.Ordinal)))).Substring(0, 16);
      long total = current.Entries.Sum(e => e.Length);
      foreach (var entry in selected) {
        ValidateRecord(entry); entry.Parts.Clear();
        if ((total += entry.Length) > ScriptPackageService.MaxTotalBytes) throw new InvalidDataException("Package including script data exceeds size limit.");
        for (var offset = 0; offset < entry.Bytes.Length; offset += PartBytes) {
          var bytes = new byte[Math.Min(PartBytes, entry.Bytes.Length - offset)]; Buffer.BlockCopy(entry.Bytes, offset, bytes, 0, bytes.Length);
          var part = new ScriptPackageEntry { RelativePath = Prefix + scope + "/" + entry.Sha256 + "-" + (offset / PartBytes).ToString("D3", CultureInfo.InvariantCulture) + ".json",
            Kind = "data", Length = bytes.Length, Bytes = bytes, Sha256 = ScriptPackageService.Hash(bytes) };
          if (current.Entries.Any(e => string.Equals(e.RelativePath, part.RelativePath, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("Duplicate package data path.");
          entry.Parts.Add(part); current.Entries.Add(part);
        }
        current.Data.Add(entry);
      }
      if (current.Entries.Count > ScriptPackageService.MaxEntries) throw new InvalidDataException("Package entry limit exceeded.");
      ScriptPackageService.ValidateNoDescendantCollisions(current.Entries.Select(e => e.RelativePath));
    }

    /// <summary>Builds portable metadata without local revisions, TTLs, database paths or credentials.</summary>
    internal static JObject Metadata(ScriptPackageDataEntry entry, bool parts = false) {
      var result = new JObject { ["scriptId"] = entry.ScriptId, ["name"] = entry.Name, ["type"] = entry.Type, ["length"] = entry.Length, ["sha256"] = entry.Sha256 };
      if (parts) result["parts"] = new JArray(entry.Parts.Select(p => new JObject { ["path"] = p.RelativePath, ["length"] = p.Length, ["sha256"] = p.Sha256 }));
      return result;
    }

    /// <summary>Checks bounded portable metadata before allocation.</summary>
    private static ScriptPackageDataEntry ReadMetadata(JObject value, bool parts) {
      Shape(value, parts ? new[] { "scriptId", "name", "type", "length", "sha256", "parts" } : new[] { "scriptId", "name", "type", "length", "sha256" });
      if (new[] { "scriptId", "name", "type", "sha256" }.Any(key => value[key]?.Type != JTokenType.String) || value["length"]?.Type != JTokenType.Integer)
        throw new InvalidDataException("Invalid script data metadata.");
      var entry = new ScriptPackageDataEntry { ScriptId = (string)value["scriptId"], Name = (string)value["name"], Type = (string)value["type"], Length = (long)value["length"], Sha256 = (string)value["sha256"] };
      ValidateIdentity(entry.ScriptId, entry.Name, entry.Type);
      if (entry.Length < 1 || entry.Length > ScriptPackageService.MaxTotalBytes || !ConfigurationScriptTrust.SourceHash(entry.Sha256)) throw new InvalidDataException("Invalid script data size or digest.");
      return entry;
    }

    /// <summary>Checks that a package can target only its scripts or the explicitly used built-in corpus.</summary>
    private static void RequireOwners(IEnumerable<ScriptPackageDataEntry> data, IEnumerable<ScriptPackageScript> scripts, bool dictionary) {
      var allowed = new HashSet<string>(scripts.Where(s => s.Id != null).Select(s => s.Id), StringComparer.Ordinal);
      if (dictionary) allowed.Add(DictionaryOwner);
      var seen = new HashSet<string>(StringComparer.Ordinal);
      foreach (var entry in data) if (!allowed.Contains(entry.ScriptId) || !seen.Add(entry.ScriptId + "\n" + entry.Name) ||
          entry.ScriptId == DictionaryOwner && !new[] { "dictionary", "dictionary_en" }.Contains(entry.Name)) throw new InvalidDataException("Invalid script data owner or duplicate key.");
    }

    /// <summary>Validates each archive data part and reconstructs the original typed record.</summary>
    internal static void ReadInventory(ScriptPackageInstallPreview preview, JArray inventory) {
      if (inventory == null || inventory.Count == 0 || inventory.Count > ScriptPackageService.MaxEntries) throw new InvalidDataException("Invalid script data inventory.");
      var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var token in inventory) {
        var entry = ReadMetadata(token as JObject, true);
        var parts = token["parts"] as JArray;
        if (parts == null || parts.Count == 0 || parts.Count > ScriptPackageService.MaxEntries) throw new InvalidDataException("Invalid script data parts.");
        using (var bytes = new MemoryStream()) {
          foreach (var part in parts.OfType<JObject>()) {
            Shape(part, "path", "length", "sha256");
            var path = (string)part["path"];
            if (path == null || !path.StartsWith(Prefix, StringComparison.Ordinal) || !used.Add(path) || part["length"]?.Type != JTokenType.Integer || part["sha256"]?.Type != JTokenType.String)
              throw new InvalidDataException("Invalid script data part path.");
            var payload = preview.Entries.SingleOrDefault(e => e.RelativePath == path && e.Kind == "data");
            if (payload == null || payload.Length < 1 || payload.Length > PartBytes || payload.Length != (long)part["length"] || payload.Sha256 != (string)part["sha256"] || bytes.Length + payload.Length > entry.Length)
              throw new InvalidDataException("script data part and manifest disagree.");
            bytes.Write(payload.Bytes, 0, payload.Bytes.Length); entry.Parts.Add(payload);
          }
          if (entry.Parts.Count != parts.Count) throw new InvalidDataException("Invalid script data part record.");
          entry.Bytes = bytes.ToArray(); ValidateRecord(entry);
        }
        preview.Data.Add(entry);
      }
      if (preview.Entries.Any(e => e.Kind == "data" && !used.Contains(e.RelativePath))) throw new InvalidDataException("Undeclared script data part.");
      RequireOwners(preview.Data, preview.Scripts, UsesDictionary(preview.Entries));
    }

    /// <summary>Streams bounded chunks through the existing authenticated configuration channel.</summary>
    private static byte[] ReadChunks(long length, Func<long, JObject> read) {
      using (var bytes = new MemoryStream()) {
        while (bytes.Length < length) {
          var response = read(bytes.Length);
          var encoded = response["base64"]?.Type == JTokenType.String ? (string)response["base64"] : null;
          if (encoded == null || encoded.Length > ((ChunkBytes + 2) / 3) * 4) throw new InvalidDataException("Invalid script data chunk.");
          var part = Convert.FromBase64String(encoded);
          if (part.Length == 0 || part.Length > ChunkBytes || bytes.Length + part.Length > length || Convert.ToBase64String(part) != encoded ||
              response["done"]?.Type != JTokenType.Boolean || (bool)response["done"] != (bytes.Length + part.Length == length)) throw new InvalidDataException("Invalid script data chunk boundary.");
          bytes.Write(part, 0, part.Length);
        }
        return bytes.ToArray();
      }
    }

    /// <summary>Uploads the validated archive snapshot and captures database conflict revisions.</summary>
    internal static void PreviewImport(ScriptPackageInstallPreview preview, ScriptPackageRuntime runtime) {
      if (preview.Data.Count == 0) return;
      runtime.RequireDataCapabilities(sqliteRecovery: true);
      var result = runtime.Call("packageData", new JObject { ["action"] = "import", ["root"] = preview.DestinationRoot, ["libraryId"] = preview.LibraryId,
        ["scripts"] = Scripts(preview.Scripts), ["records"] = new JArray(preview.Data.Select(d => Metadata(d))) });
      preview.DataToken = (string)result["token"];
      try {
        if (!ConfigurationRuntimeBridge.Uuid(preview.DataToken)) throw new InvalidDataException("script data import could not be prepared.");
        for (var index = 0; index < preview.Data.Count; index++) {
          var entry = preview.Data[index];
          for (var offset = 0; offset < entry.Bytes.Length; offset += ChunkBytes) {
            var count = Math.Min(ChunkBytes, entry.Bytes.Length - offset);
            var accepted = runtime.Call("packageData", new JObject { ["action"] = "write", ["token"] = preview.DataToken, ["index"] = index, ["offset"] = offset,
              ["base64"] = Convert.ToBase64String(entry.Bytes, offset, count) });
            if ((long?)accepted["received"] != offset + count) throw new IOException("script data transfer was not acknowledged.");
          }
        }
        var compared = runtime.Call("packageData", new JObject { ["action"] = "preview", ["token"] = preview.DataToken });
        preview.DataDigest = (string)compared["digest"]; preview.DataExpected = compared["records"] as JArray;
        if (!ConfigurationScriptTrust.SourceHash(preview.DataDigest) || preview.DataExpected == null || preview.DataExpected.Count != preview.Data.Count)
          throw new InvalidDataException("script data comparison unavailable.");
        for (var index = 0; index < preview.Data.Count; index++) {
          var expected = preview.DataExpected[index] as JObject; var entry = preview.Data[index];
          Shape(expected, "scriptId", "name", "status", "fingerprint");
          if ((string)expected["scriptId"] != entry.ScriptId || (string)expected["name"] != entry.Name || !new[] { "added", "unchanged", "conflict" }.Contains((string)expected["status"]) ||
              !ConfigurationScriptTrust.SourceHash(expected["fingerprint"])) throw new InvalidDataException("Invalid script data comparison.");
          entry.Status = (string)expected["status"];
        }
      } catch {
        if (preview.DataToken != null) { try { runtime.Call("packageData", new JObject { ["action"] = "release", ["token"] = preview.DataToken }); } catch { } preview.DataToken = null; }
        throw;
      }
    }

    /// <summary>Binds the exact data intent to the same durable file receipt used for source recovery.</summary>
    internal static JObject Intent(ScriptPackageInstallPreview preview, string installationId, bool overwrite) {
      return new JObject {
        ["installationId"] = installationId, ["digest"] = preview.DataDigest, ["overwrite"] = overwrite, ["sqliteRecovery"] = true,
        ["records"] = new JArray(preview.Data.Select(d => Metadata(d, true))), ["expected"] = preview.DataExpected?.DeepClone(),
        ["libraryId"] = preview.LibraryId, ["root"] = preview.DestinationRoot, ["scripts"] = Scripts(preview.Scripts)
      };
    }

    /// <summary>Validates the sealed recovery plan independently of its untrusted original package.</summary>
    internal static void ValidateIntent(JObject intent, string library, ISet<string> ownedPaths) {
      var sqliteRecovery = intent["sqliteRecovery"] != null;
      Shape(intent, sqliteRecovery
        ? new[] { "installationId", "digest", "overwrite", "records", "expected", "libraryId", "root", "scripts", "sqliteRecovery" }
        : new[] { "installationId", "digest", "overwrite", "records", "expected", "libraryId", "root", "scripts" });
      if (sqliteRecovery && (intent["sqliteRecovery"].Type != JTokenType.Boolean || (bool)intent["sqliteRecovery"] != true))
        throw new InvalidDataException("Invalid SQLite data recovery intent.");
      if (!Guid.TryParseExact((string)intent["installationId"], "N", out var install) || install == Guid.Empty ||
          !ConfigurationScriptTrust.SourceHash(intent["digest"]) || intent["overwrite"]?.Type != JTokenType.Boolean || (string)intent["libraryId"] != library ||
          intent["root"]?.Type != JTokenType.String || !Path.IsPathRooted((string)intent["root"]) || !(intent["records"] is JArray records) || records.Count == 0 || records.Count > ScriptPackageService.MaxEntries ||
          !(intent["expected"] is JArray expected) || expected.Count != records.Count || !(intent["scripts"] is JArray scripts) || scripts.Count == 0 || scripts.Count > ScriptPackageService.MaxEntries)
        throw new InvalidDataException("Invalid Script data recovery intent.");
      var owners = new HashSet<string>(StringComparer.Ordinal) { DictionaryOwner };
      foreach (var token in scripts) {
        var script = token as JObject; Shape(script, "id", "relativePath");
        if (!ConfigurationRuntimeBridge.Uuid((string)script["id"]) || !owners.Add((string)script["id"])) throw new InvalidDataException("Invalid Script data recovery script owner.");
        ScriptPackageService.ValidatePath((string)script["relativePath"]);
        if (!ScriptPackageService.IsFeature((string)script["relativePath"])) throw new InvalidDataException("Invalid Script data recovery script path.");
      }
      var keys = new HashSet<string>(StringComparer.Ordinal); var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase); long total = 0;
      var digest = new JArray();
      for (var index = 0; index < records.Count; index++) {
        var entry = ReadMetadata(records[index] as JObject, true);
        if (!owners.Contains(entry.ScriptId) || !keys.Add(entry.ScriptId + "\n" + entry.Name) || (total += entry.Length) > ScriptPackageService.MaxTotalBytes ||
            entry.ScriptId == DictionaryOwner && !new[] { "dictionary", "dictionary_en" }.Contains(entry.Name)) throw new InvalidDataException("Invalid Script data recovery owner.");
        var before = expected[index] as JObject; Shape(before, "scriptId", "name", "status", "fingerprint");
        if ((string)before["scriptId"] != entry.ScriptId || (string)before["name"] != entry.Name || !new[] { "added", "unchanged", "conflict" }.Contains((string)before["status"]) ||
            !ConfigurationScriptTrust.SourceHash(before["fingerprint"])) throw new InvalidDataException("Invalid Script data recovery comparison.");
        var parts = records[index]["parts"] as JArray; long length = 0;
        if (parts == null || parts.Count == 0 || parts.Count > ScriptPackageService.MaxEntries) throw new InvalidDataException("Invalid Script data recovery parts.");
        foreach (var token in parts) {
          var part = token as JObject; Shape(part, "path", "length", "sha256");
          var path = (string)part["path"]; ScriptPackageService.ValidatePath(path);
          if (!path.StartsWith(Prefix, StringComparison.Ordinal) || !sqliteRecovery && !ownedPaths.Contains(path) || !paths.Add(path) ||
              part["length"]?.Type != JTokenType.Integer || (long)part["length"] < 1 || (long)part["length"] > PartBytes || !ConfigurationScriptTrust.SourceHash(part["sha256"]))
            throw new InvalidDataException("Invalid Script data recovery part.");
          length += (long)part["length"];
        }
        if (length != entry.Length) throw new InvalidDataException("Invalid Script data recovery record length.");
        digest.Add(new JArray(entry.ScriptId, Convert.ToBase64String(ScriptPackageService.Utf8.GetBytes(entry.Name)), entry.Type, entry.Length, entry.Sha256));
      }
      if (ScriptPackageService.Hash(ScriptPackageService.Utf8.GetBytes(digest.ToString(Formatting.None))) != (string)intent["digest"])
        throw new InvalidDataException("Script data recovery digest mismatch.");
    }

    /// <summary>Returns only authenticated receipt metadata; completed SQLite imports need no file hash sweep.</summary>
    internal static JObject RecoveryMetadata() {
      var intents = new JArray();
      foreach (var raw in Settings.NodeProjectRoots) {
        var root = Path.GetFullPath(raw).TrimEnd('\\', '/');
        var receipt = ScriptPackageReceipts.Read(root, ScriptPackageService.LibraryId(root));
        if (receipt.Document["dataImport"] is JObject intent) {
          if (!string.Equals(Path.GetFullPath((string)intent["root"]).TrimEnd('\\', '/'), root, StringComparison.OrdinalIgnoreCase)) throw new IOException("Script data recovery root changed.");
          intents.Add(new JObject { ["receiptSha256"] = receipt.Sha256, ["intent"] = intent.DeepClone() });
        }
      }
      return new JObject { ["imports"] = intents };
    }

    /// <summary>Checks source freshness only for a pending SQLite import, before it can apply staged data.</summary>
    internal static JObject RecoveryVerify(string library, string receiptHash) {
      var matches = Settings.NodeProjectRoots.Select(p => Path.GetFullPath(p).TrimEnd('\\', '/')).Where(p => ScriptPackageService.LibraryId(p) == library).ToArray();
      if (matches.Length != 1) throw new InvalidDataException("Script data recovery library is ambiguous.");
      var root = matches[0]; var receipt = ScriptPackageReceipts.Read(root, library);
      if (receipt.Sha256 != receiptHash || !(receipt.Document["dataImport"] is JObject intent) || (bool?)intent["sqliteRecovery"] != true ||
          !string.Equals(Path.GetFullPath((string)intent["root"]).TrimEnd('\\', '/'), root, StringComparison.OrdinalIgnoreCase))
        throw new IOException("Script data recovery receipt changed.");
      var proof = new ScriptPackageInstallPreview { DestinationRoot = root, LibraryId = library, ReceiptSha256 = receiptHash };
      foreach (var hash in ((JObject)receipt.Document["afterHashes"]).Properties()) proof.BeforeHashes.Add(hash.Name, (string)hash.Value);
      ScriptPackageFileTransaction.VerifyBefore(proof);
      return new JObject { ["verified"] = true };
    }

    /// <summary>Reads one confirmed recovery record only after its source/receipt transaction is reverified.</summary>
    internal static JObject RecoveryRead(string library, string receiptHash, int index, long offset) {
      // shortcut: Interrupted recovery revalidates each bounded read; add leased snapshot caching if large recoveries require it.
      var matches = Settings.NodeProjectRoots.Select(p => Path.GetFullPath(p).TrimEnd('\\', '/')).Where(p => ScriptPackageService.LibraryId(p) == library).ToArray();
      if (matches.Length != 1) throw new InvalidDataException("script data recovery library is ambiguous.");
      var root = matches[0]; var receipt = ScriptPackageReceipts.Read(root, library);
      if (receipt.Sha256 != receiptHash || !(receipt.Document["dataImport"] is JObject intent) || !(intent["records"] is JArray records) || index < 0 || index >= records.Count)
        throw new IOException("script data recovery receipt changed.");
      if ((bool?)intent["sqliteRecovery"] == true) throw new InvalidOperationException("Script data recovery requires the receiving SQLite database.");
      var proof = new ScriptPackageInstallPreview { DestinationRoot = root, LibraryId = library, ReceiptSha256 = receiptHash };
      foreach (var hash in ((JObject)receipt.Document["afterHashes"]).Properties()) proof.BeforeHashes.Add(hash.Name, (string)hash.Value);
      ScriptPackageFileTransaction.VerifyBefore(proof);
      var entry = ReadMetadata(records[index] as JObject, true);
      if (offset < 0 || offset >= entry.Length) throw new InvalidDataException("Invalid script data recovery offset.");
      using (var bytes = new MemoryStream()) {
        foreach (var raw in (JArray)records[index]["parts"]) {
          var part = (JObject)raw; var path = (string)part["path"];
          ScriptPackageService.ValidatePath(path);
          if (!path.StartsWith(Prefix, StringComparison.Ordinal)) throw new InvalidDataException("Invalid script data recovery path.");
          var target = ScriptPackageService.Resolve(root, path, true);
          using (var stream = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            var content = ScriptPackageService.ReadBounded(stream, PartBytes);
            if (content.LongLength != (long)part["length"] || ScriptPackageService.Hash(content) != (string)part["sha256"]) throw new IOException("script data recovery payload changed.");
            if (bytes.Length + content.Length > entry.Length) throw new InvalidDataException("script data recovery exceeds its bound.");
            bytes.Write(content, 0, content.Length);
          }
        }
        entry.Bytes = bytes.ToArray(); ValidateRecord(entry);
        var count = (int)Math.Min(ChunkBytes, entry.Length - offset);
        return new JObject { ["base64"] = Convert.ToBase64String(entry.Bytes, (int)offset, count), ["done"] = offset + count == entry.Length };
      }
    }
  }
}
