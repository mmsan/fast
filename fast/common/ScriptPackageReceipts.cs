using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  // Host-local acquisition ledger. Never grants script execution, transfers settings, or replaces protected identity validation.
  internal static class ScriptPackageReceipts {
    internal const string DirectoryName = ".fast-install", FileName = "receipt.bin";
    internal const int MaxBytes = 16 * 1024 * 1024, MaxRecords = 20000;
    internal sealed class Snapshot {
      internal JObject Document;
      internal string Sha256;
      internal readonly Dictionary<string, string[]> Owners = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
    }
    internal static string PathFor(string root) => Path.Combine(root, DirectoryName, FileName);
    private static byte[] Entropy(string root, string library) => Encoding.UTF8.GetBytes("Fast.ScriptPackageAcquisition.v1\n" + Path.GetFullPath(root).TrimEnd('\\', '/').ToUpperInvariant() + "\n" + library);
    private static bool Id(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;
    private static bool InstallId(string value) => Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && id.ToString("N") == value;
    private static bool Hash(string value) => value != null && System.Text.RegularExpressions.Regex.IsMatch(value, "^[0-9a-f]{64}$");
    private static void Require(bool value) { if (!value) throw new InvalidDataException("Package installation receipt requires recovery; no source was changed."); }
    private static void Shape(JObject value, params string[] names) => Require(value != null && value.Count == names.Length && value.Properties().All(p => names.Contains(p.Name, StringComparer.Ordinal)));

    internal static Snapshot Read(string root, string library) {
      Require(Id(library));
      var empty = new Snapshot { Document = new JObject { ["formatVersion"] = 1, ["libraryId"] = library,
        ["installationId"] = JValue.CreateNull(), ["files"] = new JArray(), ["scripts"] = new JArray() } };
      var directory = Path.Combine(root, DirectoryName);
      try {
        var attributes = File.GetAttributes(directory);
        Require((attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0);
      } catch (FileNotFoundException) { return empty; } catch (DirectoryNotFoundException) { return empty; }
      // Old staging skeletons and unknown records need explicit recovery, never an invented successful receipt.
      Require(Directory.GetDirectories(directory).Length == 0);
      var files = Directory.GetFiles(directory);
      Require(files.All(p => string.Equals(Path.GetFileName(p), FileName, StringComparison.Ordinal)));
      if (files.Length == 0) return empty;
      Require(files.Length == 1);
      var file = PathFor(root);
      Require((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0);
      byte[] encrypted, plain = null;
      using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read)) encrypted = ScriptPackageService.ReadBounded(stream, MaxBytes);
      try {
        plain = ProtectedData.Unprotect(encrypted, Entropy(root, library), DataProtectionScope.CurrentUser);
        Require(plain.Length <= MaxBytes);
        var snapshot = new Snapshot { Sha256 = ScriptPackageService.Hash(encrypted),
          Document = ConfigurationRuntimeBridge.Parse(ScriptPackageService.Utf8.GetString(plain), MaxBytes) };
        Validate(snapshot, library); return snapshot;
      } catch (CryptographicException) { throw new InvalidDataException("Package installation receipt authentication failed."); }
      finally { if (plain != null) Array.Clear(plain, 0, plain.Length); }
    }

    private static void Validate(Snapshot snapshot, string library) {
      var document = snapshot.Document;
      var data = document["dataImport"] as JObject;
      var version = document["formatVersion"]?.Type == JTokenType.Integer ? (int)document["formatVersion"] : 0;
      var fields = new List<string> { "formatVersion", "libraryId", "installationId", "files", "scripts", "afterHashes" };
      if (data != null) fields.Add("dataImport");
      if (version == 3) fields.Add("utilities");
      Shape(document, fields.ToArray());
      Require((version == 1 && data == null || version == 2 && data != null || version == 3) &&
        (string)document["libraryId"] == library && InstallId((string)document["installationId"]) &&
        document["files"] is JArray && document["scripts"] is JArray);
      var entries = (JArray)document["files"]; var scripts = (JArray)document["scripts"];
      Require(entries.Count <= MaxRecords && scripts.Count <= MaxRecords && entries.Count > 0 && scripts.Count > 0);
      var known = new HashSet<string>(StringComparer.Ordinal);
      foreach (var token in scripts) {
        var item = token as JObject; Shape(item, "id", "path", "installationId", "packageSha256", "installedAt");
        Require(Id((string)item["id"]) && known.Add((string)item["id"]) && InstallId((string)item["installationId"]) && Hash((string)item["packageSha256"]) &&
          item["installedAt"]?.Type == JTokenType.Integer && (long)item["installedAt"] >= 0 && (long)item["installedAt"] <= 253402300799999L);
        ScriptPackageService.ValidatePath((string)item["path"]); Require(ScriptPackageService.IsFeature((string)item["path"]));
      }
      foreach (var token in entries) {
        var item = token as JObject; Shape(item, "path", "owners"); var path = (string)item["path"];
        ScriptPackageService.ValidatePath(path);
        Require(item["owners"] is JArray owners && owners.Count > 0 && owners.Count <= ScriptPackageService.MaxEntries);
        var values = ((JArray)item["owners"]).Select(o => o.Type == JTokenType.String ? (string)o : null).ToArray();
        Require(values.All(o => o != null && known.Contains(o)) && values.Distinct(StringComparer.Ordinal).Count() == values.Length && !snapshot.Owners.ContainsKey(path));
        snapshot.Owners.Add(path, values);
      }
      ScriptPackageService.ValidateNoDescendantCollisions(snapshot.Owners.Keys);
      Require(document["afterHashes"] is JObject hashes && hashes.Count > 0 && hashes.Count <= ScriptPackageService.MaxEntries);
      foreach (var item in ((JObject)document["afterHashes"]).Properties()) {
        ScriptPackageService.ValidatePath(item.Name);
        Require(snapshot.Owners.ContainsKey(item.Name) && item.Value.Type == JTokenType.String && Hash((string)item.Value));
      }
      if (data != null) ScriptPackageData.ValidateIntent(data, library, new HashSet<string>(snapshot.Owners.Keys, StringComparer.OrdinalIgnoreCase));
      if (version == 3) ValidateUtilities(snapshot, known);
    }

    /// <summary>Validates sealed utility ownership without reading installed source files.</summary>
    private static void ValidateUtilities(Snapshot snapshot, ISet<string> known) {
      var items = snapshot.Document["utilities"] as JArray;
      Require(items != null && items.Count > 0 && items.Count <= ScriptPackageService.MaxEntries);
      var plain = new JArray();
      foreach (var token in items) {
        var item = token as JObject; Shape(item, "name", "export", "path", "owners");
        Require(item["owners"] is JArray && ((JArray)item["owners"]).Count > 0 && ((JArray)item["owners"]).Count <= ScriptPackageService.MaxEntries);
        var owners = ((JArray)item["owners"]).Select(o => o.Type == JTokenType.String ? (string)o : null).ToArray();
        var path = (string)item["path"];
        Require(snapshot.Owners.TryGetValue(path ?? "", out var fileOwners) && owners.All(o => o != null && known.Contains(o) && fileOwners.Contains(o, StringComparer.Ordinal)) && owners.Distinct(StringComparer.Ordinal).Count() == owners.Length);
        plain.Add(new JObject { ["name"] = item["name"].DeepClone(), ["export"] = item["export"].DeepClone(), ["path"] = item["path"].DeepClone() });
      }
      ScriptPackageUtilities.Parse(plain);
    }

    /// <summary>Merges same-identity bindings while refusing conflicting facade ownership.</summary>
    internal static JArray MergeUtilities(Snapshot before, IEnumerable<ScriptPackageUtilityBinding> bindings, IEnumerable<string> owners) {
      var merged = ((before.Document["utilities"] as JArray) ?? new JArray()).OfType<JObject>()
        .ToDictionary(item => (string)item["name"], item => (JObject)item.DeepClone(), StringComparer.Ordinal);
      var ownerIds = owners.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
      foreach (var binding in bindings) {
        if (merged.TryGetValue(binding.Name, out var old)) {
          if ((string)old["export"] != binding.Export || (string)old["path"] != binding.RelativePath) throw new InvalidDataException("A different installed utility already owns this facade name.");
          old["owners"] = new JArray(((JArray)old["owners"]).Values<string>().Concat(ownerIds).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal));
        } else {
          var item = ScriptPackageUtilities.Json(binding); item["owners"] = new JArray(ownerIds); merged.Add(binding.Name, item);
        }
      }
      if (merged.Count > ScriptPackageService.MaxEntries) throw new InvalidDataException("Package utility inventory exceeds limit.");
      return new JArray(merged.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => item.Value));
    }

    internal static bool Owns(Snapshot snapshot, string relative, ISet<string> replacedIds) =>
      snapshot.Owners.TryGetValue(relative, out var owners) && owners.Length != 0 && owners.All(replacedIds.Contains);

    internal static byte[] Prepare(ScriptPackageInstallPreview preview, Snapshot before, string installationId) {
      Require(InstallId(installationId));
      var document = (JObject)before.Document.DeepClone(); document["installationId"] = installationId;
      var files = ((JArray)document["files"]).OfType<JObject>().ToDictionary(f => (string)f["path"], f => f, StringComparer.OrdinalIgnoreCase);
      var scripts = ((JArray)document["scripts"]).OfType<JObject>().ToDictionary(s => (string)s["id"], s => s, StringComparer.Ordinal);
      var owners = preview.Scripts.Select(s => s.Id).ToArray(); var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
      foreach (var script in preview.Scripts) scripts[script.Id] = new JObject { ["id"] = script.Id, ["path"] = script.RelativePath,
        ["installationId"] = installationId, ["packageSha256"] = preview.PackageSha256, ["installedAt"] = now };
      foreach (var entry in preview.Entries.Where(e => e.Kind != "data")) {
        var script = preview.Scripts.SingleOrDefault(s => s.RelativePath == entry.RelativePath);
        files[entry.RelativePath] = new JObject { ["path"] = entry.RelativePath, ["owners"] = new JArray(script == null ? owners : new[] { script.Id }) };
      }
      var utilities = MergeUtilities(before, preview.Utilities, owners);
      foreach (JObject utility in utilities) {
        var file = files[(string)utility["path"]];
        file["owners"] = new JArray(((JArray)file["owners"]).Values<string>().Concat(((JArray)utility["owners"]).Values<string>()).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal));
      }
      document["files"] = new JArray(files.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value));
      document["scripts"] = new JArray(scripts.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value));
      document["afterHashes"] = new JObject(preview.Entries.Where(e => e.Kind != "data").Select(e => new JProperty(e.RelativePath, e.Sha256)));
      if (preview.Data.Count != 0) { document["formatVersion"] = 2; document["dataImport"] = ScriptPackageData.Intent(preview, installationId, preview.OverwriteData); }
      if (utilities.Count != 0) { document["formatVersion"] = 3; document["utilities"] = utilities; }
      Validate(new Snapshot { Document = document }, preview.LibraryId);
      var plain = ScriptPackageService.Utf8.GetBytes(document.ToString(Formatting.None));
      try {
        Require(plain.Length <= MaxBytes - 4096);
        var encrypted = ProtectedData.Protect(plain, Entropy(preview.DestinationRoot, preview.LibraryId), DataProtectionScope.CurrentUser);
        Require(encrypted.Length <= MaxBytes); return encrypted;
      } finally { Array.Clear(plain, 0, plain.Length); }
    }

    // A projection is display metadata only. Source/ownership completion is already atomic in receipt.bin.
    // Existing authorizations and saved values are neither read nor changed by this writer.
    internal static void Project(string root, string library, Snapshot snapshot) {
      ConfigurationRuntimeBridge.ProjectPackageReceipts(root, library, (JArray)snapshot.Document["scripts"]);
    }
  }
}
