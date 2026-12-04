using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal sealed class ScriptPackageInstallPreview {
    internal string PackagePath, PackageSha256, DestinationRoot, LibraryId, LibraryManifestSha256, ReceiptSha256, RuntimeGeneration;
    internal ScriptPackageReceipts.Snapshot Receipt;
    internal DateTimeOffset PackagedAtUtc;
    internal readonly List<ScriptPackageEntry> Entries = new List<ScriptPackageEntry>();
    internal readonly List<ScriptPackageScript> Scripts = new List<ScriptPackageScript>();
    internal readonly List<ScriptPackageDataEntry> Data = new List<ScriptPackageDataEntry>();
    internal readonly List<ScriptPackageUtilityBinding> Utilities = new List<ScriptPackageUtilityBinding>();
    internal bool UtilitiesChanged, UtilityTargetsIncluded;
    internal string DataToken, DataDigest;
    internal JArray DataExpected;
    internal bool OverwriteData;
    internal readonly List<string> Warnings = new List<string>(), Conflicts = new List<string>(), Blockers = new List<string>();
    internal readonly Dictionary<string, string> BeforeHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    internal readonly List<string> AffectedExistingFiles = new List<string>();
    internal readonly List<string> AddedFiles = new List<string>(), UnchangedFiles = new List<string>(), ChangedFiles = new List<string>();
  }

  /// <summary>
  /// Static preview followed by acknowledged runtime admission and one atomic source/acquisition commit.
  /// Installation never changes configuration, credentials, enablement or protected execution bindings.
  /// </summary>
  internal static class ScriptPackageInstaller {
    private static readonly object InstallationGate = new object();
    internal static bool StartupRecoveryFailed { get; private set; }
    internal static ScriptPackageInstallPreview Preview(string packagePath, string destinationRoot) => PreviewWithRuntime(packagePath, destinationRoot, ScriptPackageRuntime.Live());
    internal static ScriptPackageInstallPreview PreviewWithRuntime(string packagePath, string destinationRoot, ScriptPackageRuntime runtime) {
      lock (InstallationGate) {
        if (StartupRecoveryFailed) throw new InvalidOperationException("Script package recovery failed. Package installation is blocked; repair recovery state and restart Host.");
        ScriptPackageRuntime.RecoverDeferred(runtime); return PreviewCore(packagePath, destinationRoot, runtime, false);
      }
    }
    private static ScriptPackageInstallPreview PreviewCore(string packagePath, string destinationRoot, ScriptPackageRuntime runtime, bool localOnly) {
      if (string.IsNullOrWhiteSpace(packagePath) || !packagePath.EndsWith(".fast", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Choose a .fast script package.");
      var root = Path.GetFullPath(destinationRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
      if (!Settings.NodeProjectRoots.Any(p => string.Equals(Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root, StringComparison.OrdinalIgnoreCase)))
        throw new InvalidDataException("Choose a configured library root.");
      var preview = new ScriptPackageInstallPreview { PackagePath = Path.GetFullPath(packagePath), DestinationRoot = root, LibraryId = ScriptPackageService.LibraryId(root) };
      preview.LibraryManifestSha256 = ReadHash(Path.Combine(root, "package.json"));
      preview.Receipt = ScriptPackageReceipts.Read(root, preview.LibraryId); preview.ReceiptSha256 = preview.Receipt.Sha256;
      preview.RuntimeGeneration = runtime.Generation;
      if (new FileInfo(preview.PackagePath).Length > ScriptPackageService.MaxArchiveBytes) throw new InvalidDataException("Package exceeds size limit.");
      byte[] bytes;
      using (var stream = new FileStream(preview.PackagePath, FileMode.Open, FileAccess.Read, FileShare.Read)) bytes = ScriptPackageService.ReadBounded(stream, ScriptPackageService.MaxArchiveBytes);
      preview.PackageSha256 = ScriptPackageService.Hash(bytes);
      ValidateZipEnvelope(bytes);
      using (var memory = new MemoryStream(bytes, false)) using (var zip = new ZipArchive(memory, ZipArchiveMode.Read)) {
        if (zip.Entries.Count < 2 || zip.Entries.Count > ScriptPackageService.MaxEntries + 1) throw new InvalidDataException("Invalid package entry count.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries) {
          if (!names.Add(entry.FullName) || entry.FullName.EndsWith("/", StringComparison.Ordinal) || entry.Length > ScriptPackageService.MaxFileBytes ||
              entry.Length > 0 && entry.CompressedLength == 0 ||
              ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Duplicate, linked, oversized, or invalid ZIP entry.");
        }
        var manifestEntry = zip.Entries.SingleOrDefault(e => e.FullName == "manifest.json");
        if (manifestEntry == null || manifestEntry.Length > 1024 * 1024) throw new InvalidDataException("A bounded manifest.json is required.");
        JObject manifest;
        using (var stream = manifestEntry.Open()) manifest = ScriptConfigurationService.ParseObject(ScriptPackageService.Utf8.GetString(ScriptPackageService.ReadBounded(stream, 1024 * 1024)));
        var version = manifest["formatVersion"]?.Type == JTokenType.Integer ? (int)manifest["formatVersion"] : 0;
        Keys(manifest, version == 3 ? new[] { "formatVersion", "packagedAt", "scripts", "files", "data", "utilities" } : version == 2 ? new[] { "formatVersion", "packagedAt", "scripts", "files", "data" } : new[] { "formatVersion", "packagedAt", "scripts", "files" });
        if (version != 1 && version != 2 && version != 3 ||
            !DateTimeOffset.TryParseExact(Text(manifest, "packagedAt", 64), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out preview.PackagedAtUtc))
          throw new InvalidDataException("Unsupported package format or invalid packaged time.");
        var files = manifest["files"] as JArray; var scripts = manifest["scripts"] as JArray;
        if (files == null || scripts == null || files.Count == 0 || files.Count > ScriptPackageService.MaxEntries || scripts.Count == 0 || scripts.Count > files.Count || zip.Entries.Count != files.Count + 1)
          throw new InvalidDataException("Invalid package manifest inventory.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase); long total = 0;
        foreach (var token in files) {
          var item = token as JObject; Keys(item, "path", "kind", "sha256", "length");
          var path = Text(item, "path", 240); ScriptPackageService.ValidatePath(path);
          var kind = Text(item, "kind", 20); var sha = Text(item, "sha256", 64);
          if (!paths.Add(path) || !new[] { "script", "dependency", "resource", "data" }.Contains(kind) ||
              (kind == "data" ? version == 1 || !path.StartsWith(ScriptPackageData.Prefix, StringComparison.Ordinal) : path.StartsWith(ScriptPackageData.Prefix, StringComparison.OrdinalIgnoreCase)) ||
              !System.Text.RegularExpressions.Regex.IsMatch(sha, "^[0-9a-f]{64}$") || item["length"]?.Type != JTokenType.Integer)
            throw new InvalidDataException("Invalid package file metadata.");
          var length = item["length"].Value<long>();
          if (length < 0 || length > ScriptPackageService.MaxFileBytes || (total += length) > ScriptPackageService.MaxTotalBytes) throw new InvalidDataException("Package size exceeds limit.");
          var archived = zip.Entries.SingleOrDefault(e => e.FullName == "files/" + path);
          if (archived == null || archived.Length != length) throw new InvalidDataException("Manifest and archive disagree: " + path);
          byte[] content; using (var stream = archived.Open()) content = ScriptPackageService.ReadBounded(stream, ScriptPackageService.MaxFileBytes);
          if (content.LongLength != length || ScriptPackageService.Hash(content) != sha) throw new InvalidDataException("Package integrity check failed: " + path);
          preview.Entries.Add(new ScriptPackageEntry { RelativePath = path, Kind = kind, Sha256 = sha, Length = length, Bytes = content });
        }
        var ids = new HashSet<string>(StringComparer.Ordinal); var scriptPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in scripts) {
          var item = token as JObject; Keys(item, "id", "path", "title");
          var id = Text(item, "id", 36); var path = Text(item, "path", 240); var title = Text(item, "title", 2000);
          if (!Guid.TryParseExact(id, "D", out var uuid) || uuid == Guid.Empty || id != uuid.ToString("D") || !ids.Add(id) || !scriptPaths.Add(path)) throw new InvalidDataException("Duplicate or invalid script identity.");
          var entry = preview.Entries.SingleOrDefault(e => e.RelativePath == path && e.Kind == "script");
          if (entry == null || !ScriptPackageService.IsFeature(path)) throw new InvalidDataException("A script must have one recognized feature path.");
          var target = ScriptPackageService.Resolve(root, path, false);
          var feature = ScriptFeatureMetadata.Read(root, preview.LibraryId, target, path.Split('/')[0], ScriptPackageService.DecodeText(entry.Bytes));
          if (feature.Error != null || feature.Id != id) throw new InvalidDataException("Static script identity/definition mismatch: " + path);
          preview.Scripts.Add(new ScriptPackageScript { Id = id, RelativePath = path, Title = title });
        }
        if (preview.Entries.Any(e => (e.Kind == "script" || ScriptPackageService.IsFeature(e.RelativePath)) && !scriptPaths.Contains(e.RelativePath)))
          throw new InvalidDataException("Undeclared discoverable script in package.");
        if (version == 2) ScriptPackageData.ReadInventory(preview, manifest["data"] as JArray);
        if (version == 3) {
          var data = manifest["data"] as JArray;
          if (data == null) throw new InvalidDataException("Invalid script data inventory.");
          if (data.Count != 0) ScriptPackageData.ReadInventory(preview, data);
          else if (preview.Entries.Any(entry => entry.Kind == "data")) throw new InvalidDataException("Undeclared script data part.");
          preview.Utilities.AddRange(ScriptPackageUtilities.Parse(manifest["utilities"] as JArray));
          if (preview.Utilities.Count == 0 || !string.Equals(Path.GetFullPath(Settings.NodeProjectRoot).TrimEnd('\\', '/'), root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Package utilities require the configured private library.");
          ScriptPackageUtilities.Validate(preview.Utilities, preview.Entries);
        }
      }
      var mergedUtilities = ScriptPackageReceipts.MergeUtilities(preview.Receipt, preview.Utilities, preview.Scripts.Select(script => script.Id));
      preview.UtilitiesChanged = !JToken.DeepEquals((preview.Receipt.Document["utilities"] as JArray) ?? new JArray(), mergedUtilities);
      var retained = ScriptPackageUtilities.Parse(new JArray(mergedUtilities.OfType<JObject>().Select(item => new JObject {
        ["name"] = item["name"].DeepClone(), ["export"] = item["export"].DeepClone(), ["path"] = item["path"].DeepClone() })));
      var includedUtilities = retained.Where(binding => preview.Entries.Any(entry => string.Equals(entry.RelativePath, binding.RelativePath, StringComparison.OrdinalIgnoreCase))).ToArray();
      preview.UtilityTargetsIncluded = includedUtilities.Length != 0;
      ScriptPackageUtilities.Validate(includedUtilities, preview.Entries);
      ScriptPackageService.ValidateNoDescendantCollisions(preview.Entries.Select(e => e.RelativePath));
      var existing = ScriptPackageService.ListCandidates();
      if (!localOnly) {
        try {
          var result = runtime.Call("packageIdentityBlockers", new JObject { ["libraryId"] = preview.LibraryId,
            ["scripts"] = new JArray(preview.Scripts.Select(s => new JObject { ["id"] = s.Id, ["relativePath"] = s.RelativePath })) });
          if (!(result["blockers"] is JArray blockers) || blockers.Count > 20000) throw new InvalidDataException("Package identity validation unavailable.");
          preview.Blockers.AddRange(blockers.Select(b => "Retained script identity conflict: " + (string)b["id"]));
          runtime.RequireCurrent(preview.RuntimeGeneration);
        } catch { preview.Blockers.Add("Persisted UUID bindings could not be authenticated without initialization. Existing authorization is required."); }
      }
      foreach (var script in preview.Scripts) {
        foreach (var match in existing.Where(f => f.Id == script.Id)) {
          if (match.Error != null || match.LibraryId != preview.LibraryId || match.RelativePath != script.RelativePath || !string.Equals(match.Root, root, StringComparison.OrdinalIgnoreCase))
            preview.Blockers.Add("UUID is already bound elsewhere or duplicated: " + script.Id + " (" + match.RelativePath + "). Explicit migration is required.");
        }
      }
      var replacedIds = new HashSet<string>(preview.Scripts.Select(s => s.Id), StringComparer.Ordinal);
      var targetScripts = new Dictionary<string, Tuple<ScriptFeature, string>>(StringComparer.OrdinalIgnoreCase);
      foreach (var script in preview.Scripts) {
        var target = ScriptPackageService.Resolve(root, script.RelativePath, false);
        if (!File.Exists(target)) continue;
        var current = ReadCurrentFeature(root, preview.LibraryId, target, script.RelativePath, out var currentHash);
        targetScripts.Add(script.RelativePath, Tuple.Create(current, currentHash));
        if (current?.Id != null) replacedIds.Add(current.Id);
      }
      foreach (var entry in preview.Entries.Where(e => e.Kind != "data")) {
        var path = ScriptPackageService.Resolve(root, entry.RelativePath, false);
        if (Directory.Exists(path)) { preview.Blockers.Add("A directory occupies the target: " + entry.RelativePath); continue; }
        ScriptFeature targetFeature = null;
        string before;
        if (entry.Kind == "script" && targetScripts.TryGetValue(entry.RelativePath, out var captured)) { targetFeature = captured.Item1; before = captured.Item2; }
        else before = File.Exists(path) ? ReadHash(path) : null;
        preview.BeforeHashes.Add(entry.RelativePath, before);
        if (before == null) preview.AddedFiles.Add(entry.RelativePath);
        else if (before == entry.Sha256) preview.UnchangedFiles.Add(entry.RelativePath);
        else preview.ChangedFiles.Add(entry.RelativePath);
        if (before != null) {
          var old = targetFeature;
          var next = preview.Scripts.SingleOrDefault(s => s.RelativePath == entry.RelativePath);
          if (before != entry.Sha256) preview.Conflicts.Add(entry.RelativePath + (next != null && old != null && next.Id != old.Id ? " — replace with a different UUID; old configuration/credentials stay with the old UUID" : " — overwrite existing file"));
          if (old != null) { if (before != entry.Sha256) preview.AffectedExistingFiles.Add(old.File); }
          else if (entry.Kind != "script" && !ScriptPackageReceipts.Owns(preview.Receipt, entry.RelativePath, replacedIds)) preview.Blockers.Add("Shared dependency/resource ownership is unverified or other owners are not included; cannot safely overwrite: " + entry.RelativePath);
          else if (entry.Kind == "script") preview.Blockers.Add("Existing script identity could not be safely established: " + entry.RelativePath);
        }
        if (entry.Kind != "data") ScriptPackageService.ScanPrivacy(entry, preview.Warnings);
      }
      preview.Warnings.Insert(0, "Package contents and timestamps are untrusted claims. Preview executes no package code. Installation runs no package installer or npm; after commit the existing hot-reload hooks and automatic entries may run.");
      preview.Warnings.Add("Existing configuration, credentials and enable/disable choices are retained under their original UUID. A different UUID never inherits them. Confirmed installation immediately uses the existing hot-reload behavior; automatic entries may run.");
      preview.Warnings.Add("The entire affected file list is shown above. Cancel leaves source files unchanged.");
      if (!localOnly && (preview.AddedFiles.Count != 0 || preview.ChangedFiles.Count != 0 || preview.Data.Count != 0 || preview.UtilitiesChanged)) {
        try {
          var capabilities = runtime.Capabilities();
          if (capabilities["pending"] is JObject) preview.Blockers.Add("Another package installation is pending. Wait for completion or authenticated recovery.");
        } catch { preview.Blockers.Add("The running Node runtime does not support coordinated atomic installation and recovery."); }
        if (preview.Utilities.Count != 0 || preview.UtilitiesChanged || preview.UtilityTargetsIncluded) {
          try { runtime.RequireUtilityCapabilities(); }
          catch { preview.Blockers.Add("The running Node runtime does not support package utility bindings."); }
        }
        if (preview.Data.Count != 0) {
          try { ScriptPackageData.PreviewImport(preview, runtime); }
          catch { preview.Blockers.Add("script data could not be compared with the receiving runtime. No installation is allowed."); }
        }
      }
      return preview;
    }

    private static ScriptFeature ReadCurrentFeature(string root, string library, string file, string relative, out string hash) {
      byte[] bytes;
      using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read)) bytes = ScriptPackageService.ReadBounded(stream, ScriptPackageService.MaxFileBytes);
      hash = ScriptPackageService.Hash(bytes);
      var feature = ScriptFeatureMetadata.ReadConfigurationCandidate(root, library, file, relative.Split('/')[0], ScriptPackageService.DecodeText(bytes));
      return feature.Error == null ? feature : null;
    }

    /// <summary>Bound the central directory before ZipArchive allocates an entry object for every attacker-supplied record.</summary>
    private static void ValidateZipEnvelope(byte[] bytes) {
      if (bytes.Length < 22 || U32(bytes, 0) != 0x04034b50) throw new InvalidDataException("Invalid dedicated package ZIP.");
      var end = bytes.Length - 22;
      // The dedicated exporter emits no comments. Reject them to avoid EOCD parser ambiguity.
      if (U32(bytes, end) != 0x06054b50 || U16(bytes, end + 20) != 0 ||
          U16(bytes, end + 4) != 0 || U16(bytes, end + 6) != 0)
        throw new InvalidDataException("Comments, multipart and ZIP64 archives are not supported.");
      var count = U16(bytes, end + 10); var size = U32(bytes, end + 12); var offset = U32(bytes, end + 16);
      if (count < 2 || count > ScriptPackageService.MaxEntries + 1 || U16(bytes, end + 8) != count ||
          size > 1024 * 1024 || (long)offset + size != end) throw new InvalidDataException("ZIP directory exceeds package limits.");
      var cursor = (long)offset;
      for (var n = 0; n < count; n++) {
        if (cursor < 0 || cursor + 46 > end || U32(bytes, (int)cursor) != 0x02014b50) throw new InvalidDataException("Invalid ZIP central directory.");
        var at = (int)cursor; var method = U16(bytes, at + 10);
        if ((U16(bytes, at + 8) & 1) != 0 || method != 0 && method != 8 || U16(bytes, at + 34) != 0 ||
            U32(bytes, at + 24) > ScriptPackageService.MaxFileBytes || U32(bytes, at + 42) >= offset)
          throw new InvalidDataException("Unsupported, encrypted or oversized ZIP entry.");
        cursor += 46L + U16(bytes, at + 28) + U16(bytes, at + 30) + U16(bytes, at + 32);
      }
      if (cursor != end) throw new InvalidDataException("ZIP entry count does not match its directory.");
    }
    private static int U16(byte[] bytes, int at) => bytes[at] | bytes[at + 1] << 8;
    private static uint U32(byte[] bytes, int at) => (uint)(bytes[at] | bytes[at + 1] << 8 | bytes[at + 2] << 16 | bytes[at + 3] << 24);

    private static void Keys(JObject value, params string[] allowed) {
      if (value == null || value.Count != allowed.Length || value.Properties().Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal))) throw new InvalidDataException("Unknown or missing manifest field.");
    }
    private static string Text(JObject value, string name, int max) {
      var token = value[name]; if (token?.Type != JTokenType.String) throw new InvalidDataException("Invalid manifest text field.");
      var text = token.Value<string>(); if (text.Length == 0 || text.Length > max || text.Any(c => c < 32 && c != '\n' && c != '\t')) throw new InvalidDataException("Manifest text exceeds limits."); return text;
    }
    private static string ReadHash(string path) {
      using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) return ScriptPackageService.Hash(ScriptPackageService.ReadBounded(stream, ScriptPackageService.MaxFileBytes));
    }

    internal static string Install(ScriptPackageInstallPreview preview, bool overwriteConfirmed) => InstallWithRuntime(preview, overwriteConfirmed, ScriptPackageRuntime.Live());

    /// <summary>Keeps data replacement separate from ordinary file replacement consent.</summary>
    internal static string InstallData(ScriptPackageInstallPreview preview, bool overwriteFiles, bool overwriteData) {
      return InstallWithRuntimeData(preview, overwriteFiles, overwriteData, ScriptPackageRuntime.Live());
    }

    internal static string InstallWithRuntime(ScriptPackageInstallPreview preview, bool overwriteConfirmed, ScriptPackageRuntime runtime) {
      return InstallWithRuntimeData(preview, overwriteConfirmed, false, runtime);
    }

    /// <summary>Commits source and its durable data intent before applying data and resuming code.</summary>
    internal static string InstallWithRuntimeData(ScriptPackageInstallPreview preview, bool overwriteConfirmed, bool overwriteData, ScriptPackageRuntime runtime) {
      if (preview == null) throw new InvalidOperationException("Preview the package first.");
      lock (InstallationGate) {
        // Recompute security blockers. A mutated preview can never unlock installation.
        if (preview.DataToken != null) runtime.Call("packageData", new JObject { ["action"] = "release", ["token"] = preview.DataToken });
        var fresh = PreviewWithRuntime(preview.PackagePath, preview.DestinationRoot, runtime);
        try {
          RequireSame(preview, fresh);
          if (fresh.Blockers.Count != 0) throw new InvalidOperationException(string.Join("\n", fresh.Blockers));
          if (fresh.Conflicts.Count != 0 && !overwriteConfirmed) throw new InvalidOperationException("Confirm overwrite of every listed conflict or cancel.");
          fresh.OverwriteData = overwriteData;
          if (fresh.AddedFiles.Count == 0 && fresh.ChangedFiles.Count == 0 && !fresh.UtilitiesChanged && !fresh.Data.Any(d => d.Status == "added" || overwriteData && d.Status == "conflict")) {
            using (ScriptPackageHostBarrier.Read()) ScriptPackageFileTransaction.VerifyUnchanged(fresh);
            if (fresh.DataToken != null) runtime.Call("packageData", new JObject { ["action"] = "release", ["token"] = fresh.DataToken });
            return "Package contents already match the destination. No files were changed." +
              (fresh.Data.Any(d => d.Status == "conflict") ? "\nConflicting script data was retained." : "");
          }
        } catch { ReleaseDataPreview(fresh, runtime); throw; }
        var id = Guid.NewGuid().ToString("N"); var epoch = fresh.RuntimeGeneration;
        var paths = fresh.AddedFiles.Concat(fresh.ChangedFiles).Concat(fresh.Data.Count == 0 && !fresh.UtilitiesChanged ? Enumerable.Empty<string>() : fresh.Scripts.Select(s => s.RelativePath))
          .Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        var begin = new JObject { ["installationId"] = id, ["libraryId"] = fresh.LibraryId, ["destinationRoot"] = fresh.DestinationRoot,
          ["files"] = new JArray(paths), ["receiptSha256"] = fresh.ReceiptSha256 == null ? JValue.CreateNull() : new JValue(fresh.ReceiptSha256),
          ["beforeHashes"] = new JObject(paths.Select(p => new JProperty(p, fresh.BeforeHashes[p] == null ? JValue.CreateNull() : new JValue(fresh.BeforeHashes[p])))) };
        if (fresh.Data.Count != 0) { begin["dataToken"] = fresh.DataToken; begin["dataDigest"] = fresh.DataDigest; begin["overwriteData"] = overwriteData; }
        string token = null; var committed = false; var uncertain = false; var completionAttempted = false; var admissionAttempted = false;
        var warnings = new List<string>(); string[] affected = null;
        try {
          runtime.RequireCurrent(epoch);
          admissionAttempted = true;
          var admitted = runtime.Call("beginPackageInstall", begin);
          token = (string)admitted["token"];
          if ((string)admitted["installationId"] != id || !ConfigurationRuntimeBridge.Uuid(token) || (bool?)admitted["quiescenceAcknowledged"] != true)
            throw new InvalidDataException("Runtime installation admission was not acknowledged.");
          affected = ScriptPackageRuntime.Affected(admitted);
          var validated = runtime.Call("validatePackageInstall", new JObject { ["installationId"] = id, ["token"] = token });
          if ((string)validated["installationId"] != id || (bool?)validated["quiescenceAcknowledged"] != true) throw new IOException("Runtime installation lease changed.");
          // All RPC waits precede the writer. Node-to-Host callbacks must remain able to finish under Read.
          using (ScriptPackageHostBarrier.Write()) {
            runtime.RequireCurrent(epoch);
            var locked = PreviewCore(fresh.PackagePath, fresh.DestinationRoot, runtime, true);
            RequireSame(fresh, locked);
            locked.DataDigest = fresh.DataDigest; locked.DataExpected = fresh.DataExpected; locked.OverwriteData = overwriteData;
            if (locked.Blockers.Count != 0) throw new InvalidOperationException(string.Join("\n", locked.Blockers));
            var receipt = ScriptPackageReceipts.Prepare(locked, locked.Receipt, id);
            try { ScriptPackageFileTransaction.ApplyWithReceipt(locked, receipt, () => runtime.RequireCurrent(epoch)); }
            catch (ScriptPackageFileTransaction.OutcomeUnknownException) { uncertain = true; throw; }
            committed = true;
            // This projection changes ordinary arrival metadata only, not the Core commitment or user choices.
            // If its SQLite commit is interrupted, startup replays it from the atomic authenticated receipt.
            try { runtime.Project(locked.DestinationRoot, locked.LibraryId, ScriptPackageReceipts.Read(locked.DestinationRoot, locked.LibraryId)); }
            catch { warnings.Add("Files were installed; installation display metadata will be recovered on the next discovery."); }
          }
          completionAttempted = true;
          var completed = runtime.Call("completePackageInstall", new JObject { ["installationId"] = id, ["token"] = token, ["committed"] = true });
          if ((string)completed["installationId"] != id || (bool?)completed["reloaded"] != true && (bool?)completed["reloadFailed"] != true) throw new IOException("Runtime reload was not acknowledged.");
          var closure = ScriptPackageRuntime.Affected(completed);
          if (completed["warnings"] is JArray reported) warnings.AddRange(reported.Take(32).Where(w => w.Type == JTokenType.String).Select(w => ((string)w).Substring(0, Math.Min(((string)w).Length, 1000))));
          if ((long?)completed["data"]?["kept"] > 0) warnings.Add("Conflicting script data was retained.");
          try { runtime.Reconcile(closure.Concat(affected).Concat(paths.Select(p => Path.Combine(fresh.DestinationRoot, p.Replace('/', Path.DirectorySeparatorChar))))); }
          catch { ScriptPackageRuntime.Defer(begin, token, epoch, true); warnings.Add("Files and runtime were updated; the Host command index refresh needs to be retried."); }
          var outcome = (bool?)completed["reloadFailed"] == true
            ? "Package files and receipt were installed, but one or more scripts failed to load. Committed files were not rolled back; automatic entries will not be replayed."
            : "Package installed and reloaded.";
          return outcome + (warnings.Count == 0 ? "" : "\n" + string.Join("\n", warnings));
        } catch (Exception error) when (committed) {
          ScriptPackageRuntime.Defer(begin, token, epoch, true);
          // Never replay hooks or restore source after new code may already have run. The completion request is idempotent.
          if (error is ConfigurationRuntimeEffects.ConfigurationRuntimeException failure && failure.Code == "PACKAGE_RELOAD_FAILED")
            return "Package files and receipt were installed, but runtime loading failed. Committed files were not rolled back. Recovery will finish the acknowledged installation without repeating successful automatic entries.";
          return "Package files and receipt were installed. Runtime/index completion is unconfirmed; recovery will reconcile this installation. " +
            (completionAttempted ? "Do not repeat installation to rerun automatic entries." : "The runtime installation barrier remains closed.") +
            (fresh.Data.Count == 0 ? "" : " script data must be confirmed before affected scripts can run.") + "\n" + error.GetType().Name;
        } finally {
          ReleaseDataPreview(fresh, runtime);
          if (!committed && !uncertain && token != null) {
            // Rollback/validation failures release only after the native transaction has positively rolled back.
            try { runtime.Call("completePackageInstall", new JObject { ["installationId"] = id, ["token"] = token, ["committed"] = false }); }
            catch { ScriptPackageRuntime.Defer(begin, token, epoch, false); }
          }
          else if (!committed && admissionAttempted) ScriptPackageRuntime.Defer(begin, token, epoch, uncertain ? (bool?)null : false);
        }
      }
    }

    /// <summary>Reclaims a stale preview; a held installation owns its data independently of the upload token.</summary>
    private static void ReleaseDataPreview(ScriptPackageInstallPreview preview, ScriptPackageRuntime runtime) {
      if (preview.DataToken == null) return;
      try { runtime.Call("packageData", new JObject { ["action"] = "release", ["token"] = preview.DataToken }); } catch { }
      preview.DataToken = null;
    }

    private static void RequireSame(ScriptPackageInstallPreview before, ScriptPackageInstallPreview after) {
      if (after.PackageSha256 != before.PackageSha256 || after.LibraryId != before.LibraryId || after.LibraryManifestSha256 != before.LibraryManifestSha256 ||
          after.ReceiptSha256 != before.ReceiptSha256 || after.UtilitiesChanged != before.UtilitiesChanged || after.UtilityTargetsIncluded != before.UtilityTargetsIncluded || after.BeforeHashes.Count != before.BeforeHashes.Count ||
          after.BeforeHashes.Any(p => !before.BeforeHashes.TryGetValue(p.Key, out var hash) || hash != p.Value) ||
          before.DataExpected != null && after.DataExpected != null && (before.DataDigest != after.DataDigest || !JToken.DeepEquals(before.DataExpected, after.DataExpected)))
        throw new IOException("Package, library, receipt or destination changed after preview.");
    }

    /// <summary>TxF restores uncommitted writes before process-handle recovery. Only an authenticated complete receipt is projected.</summary>
    internal static void RecoverBeforeDiscovery() {
      try {
        using (ScriptPackageHostBarrier.Read()) foreach (var raw in Settings.NodeProjectRoots) {
          var root = Path.GetFullPath(raw).TrimEnd('\\', '/');
          try { File.GetAttributes(Path.Combine(root, ScriptPackageReceipts.DirectoryName)); }
          catch (FileNotFoundException) { continue; } catch (DirectoryNotFoundException) { continue; }
          var library = ScriptPackageService.LibraryId(root);
          var receipt = ScriptPackageReceipts.Read(root, library);
          if (receipt.Sha256 != null) ScriptPackageReceipts.Project(root, library, receipt);
        }
      } catch {
        StartupRecoveryFailed = true;
        throw;
      }
    }
  }
}
