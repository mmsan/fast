using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal sealed class ScriptPackageEntry {
    internal string RelativePath, Kind, Sha256;
    internal long Length;
    internal byte[] Bytes; // Host snapshot, never Node-supplied.
  }
  internal sealed class ScriptPackageScript {
    internal string Id, RelativePath, Title;
  }
  internal sealed class ScriptPackageIssue {
    internal string Kind, Path, Category;
    internal int Line;
    internal JObject ToJson() => new JObject { ["kind"] = Kind, ["path"] = Path, ["line"] = Line, ["category"] = Category };
  }
  internal sealed class ScriptPackageExportPreview {
    internal string Root;
    internal string DataToken, DataGeneration;
    internal System.Threading.Tasks.Task DataRelease;
    internal readonly List<string> SelectedFiles = new List<string>();
    internal ScriptPackageSelection Selection;
    internal readonly List<ScriptPackageDataEntry> Data = new List<ScriptPackageDataEntry>();
    internal readonly List<ScriptPackageUtilityBinding> Utilities = new List<ScriptPackageUtilityBinding>();
    internal DateTimeOffset PackagedAtUtc;
    internal readonly List<ScriptPackageEntry> Entries = new List<ScriptPackageEntry>();
    internal readonly List<ScriptPackageScript> Scripts = new List<ScriptPackageScript>();
    internal readonly List<string> Warnings = new List<string>();
    internal bool RequiresReview;
    internal readonly List<ScriptPackageIssue> Issues = new List<ScriptPackageIssue>();
  }

  /// <summary>Bounded, static .fast archive handling. No JS evaluation, module loading, npm, hooks, or config export.</summary>
  internal static class ScriptPackageService {
    internal const int MaxEntries = 1024, MaxFileBytes = 8 * 1024 * 1024, MaxTotalBytes = 64 * 1024 * 1024, MaxArchiveBytes = MaxTotalBytes + 4 * 1024 * 1024;
    internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly HashSet<string> BlockedSegments = new HashSet<string>(new[] {
      ".git", ".svn", ".hg", ".fast-install", "node_modules", "credentials", "credential", "vault", "secrets", "secret",
      "data", "logs", "bin", "obj", "packages", "dependencies", "proto", "scripts", "node", "runtime"
    }, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Extensions = new HashSet<string>(new[] {
      ".js", ".cjs", ".mjs", ".json", ".yml", ".yaml", ".txt", ".md", ".svg", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".css", ".html", ".csv"
    }, StringComparer.OrdinalIgnoreCase);

    internal static string DecodeText(byte[] bytes) {
      var text = Utf8.GetString(bytes);
      return text.Length > 0 && text[0] == '\ufeff' ? text.Substring(1) : text;
    }
    internal static string Hash(byte[] bytes) { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant(); }
    internal static bool IsCode(string path) => new[] { ".js", ".cjs", ".mjs" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    internal static bool IsFeature(string path) => IsCode(path) && ScriptFeatureMetadata.Categories.Contains(path.Split('/')[0], StringComparer.Ordinal);
    internal static void ValidatePath(string path) {
      if (string.IsNullOrEmpty(path) || path.Length > 240 || path != path.Normalize(NormalizationForm.FormC) ||
          path.Any(c => c < 32 || c == 127 || "\\:*?\"<>|".IndexOf(c) >= 0) || path.StartsWith("/", StringComparison.Ordinal))
        throw new InvalidDataException("Unsafe package path.");
      var parts = path.Split('/');
      if (parts.Any(part => part.Length == 0 || part == "." || part == ".." || part.EndsWith(".", StringComparison.Ordinal) ||
          part.EndsWith(" ", StringComparison.Ordinal) || part.StartsWith(".", StringComparison.Ordinal) || BlockedSegments.Contains(part) ||
          Regex.IsMatch(part, @"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", RegexOptions.IgnoreCase)))
        throw new InvalidDataException("Excluded or unsafe package path: " + path);
      var name = parts.Last();
      if (!Extensions.Contains(Path.GetExtension(name)) ||
          Regex.IsMatch(name, @"(?:^|[._-])(?:secret|credential|password|token|private[-_]?key|authorization|trust|config[-_]?values|override)(?:[._-]|$)", RegexOptions.IgnoreCase) ||
          name.Equals("package.json", StringComparison.OrdinalIgnoreCase) || name.Equals("package-lock.json", StringComparison.OrdinalIgnoreCase) ||
          name.Equals("fast.js", StringComparison.OrdinalIgnoreCase) || name.Equals("index.js", StringComparison.OrdinalIgnoreCase) && parts.Length == 1 ||
          parts.Length == 2 && (parts[0].Equals("utils", StringComparison.OrdinalIgnoreCase) || parts[0].Equals("util", StringComparison.OrdinalIgnoreCase)) && name.Equals("f.js", StringComparison.OrdinalIgnoreCase) ||
          name.Equals("fast-watch.js", StringComparison.OrdinalIgnoreCase) || name.Equals("full-screen-bridge.js", StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Runtime, private state, or unsupported file is excluded: " + path);
    }

    /// <summary>Reject links at every existing component. The final Windows acceptance must also cover concurrent reparse races.</summary>
    internal static string Resolve(string root, string relative, bool mustExist = true) {
      ValidatePath(relative);
      root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
      var current = root;
      if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Package root must be a real directory.");
      foreach (var part in relative.Split('/')) {
        current = Path.Combine(current, part);
        if (File.Exists(current) || Directory.Exists(current)) {
          if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked package paths are not supported: " + relative);
        }
      }
      if (mustExist && !File.Exists(current)) throw new FileNotFoundException("Package file is missing.", relative);
      return current;
    }

    internal static void ValidateNoDescendantCollisions(IEnumerable<string> paths) {
      var all = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
      foreach (var path in all) {
        var slash = path.IndexOf('/');
        while (slash >= 0) {
          if (all.Contains(path.Substring(0, slash))) throw new InvalidDataException("Package file also used as a directory: " + path);
          slash = path.IndexOf('/', slash + 1);
        }
      }
    }

    internal static string LibraryId(string root) {
      var file = Path.Combine(root, "package.json");
      if (!File.Exists(file) || new FileInfo(file).Length > 1024 * 1024 || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
        throw new InvalidDataException("Library identity is unavailable.");
      var id = ScriptConfigurationService.ParseObject(File.ReadAllText(file, Utf8))["fastgoto"]?["libraryId"]?.Value<string>();
      if (!Guid.TryParseExact(id, "D", out var value) || value == Guid.Empty || id != value.ToString("D")) throw new InvalidDataException("Invalid library identity.");
      return id;
    }

    private static bool AtOrUnder(string path, string root) {
      root = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
      return string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Only the explicitly configured application is shareable; runtime paths always take precedence.</summary>
    internal static void RequirePrivateExportFile(string file, string expectedRoot = null) {
      const string unavailable = "Only scripts and resources in the private application library can be packaged.";
      var configured = Settings.NodeProjectRoot;
      if (string.IsNullOrWhiteSpace(configured) || !Directory.Exists(configured)) throw new InvalidDataException(unavailable);
      var app = Path.GetFullPath(configured);
      var physicalApp = ScriptConfigurationService.PhysicalPath(app);
      file = Path.GetFullPath(file);
      if (!File.Exists(file)) throw new InvalidDataException(unavailable);
      var physicalFile = ScriptConfigurationService.PhysicalPath(file);
      if (!AtOrUnder(file, app) || !AtOrUnder(physicalFile, physicalApp) ||
          expectedRoot != null && !string.Equals(ScriptConfigurationService.PhysicalPath(expectedRoot), physicalApp, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException(unavailable);
      foreach (var configuredRuntime in new[] { Settings.NodeRuntimeProjectRoot, Settings.NodeRuntimePackageRoot }) {
        if (string.IsNullOrWhiteSpace(configuredRuntime)) continue;
        var runtime = Path.GetFullPath(configuredRuntime);
        if (AtOrUnder(file, runtime) || Directory.Exists(runtime) && AtOrUnder(physicalFile, ScriptConfigurationService.PhysicalPath(runtime)))
          throw new InvalidDataException(unavailable);
      }
    }

    private static bool IsPrivateExportCandidate(ScriptFeature feature) {
      try { RequirePrivateExportFile(feature.File, feature.Root); return true; }
      catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is InvalidDataException || error is ArgumentException) { return false; }
    }

    private static void ValidatePrivateExport(ScriptPackageExportPreview preview) {
      foreach (var entry in preview.Entries.Where(entry => entry.Kind != "data")) RequirePrivateExportFile(Resolve(preview.Root, entry.RelativePath), preview.Root);
    }

    /// <summary>Static inventory intentionally avoids configuration rows, trust changes, origin writes, and the vault.</summary>
    internal static List<ScriptFeature> ListCandidates() {
      var result = new List<ScriptFeature>();
      foreach (var raw in Settings.NodeProjectRoots) {
        var root = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string library;
        try { library = LibraryId(root); }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is InvalidDataException || error is JsonException || error is DecoderFallbackException) { continue; }
        foreach (var category in ScriptFeatureMetadata.Categories) {
          var directory = Path.Combine(root, category);
          foreach (var file in Enumerate(directory)) {
            if (!IsCode(file)) continue;
            var relative = file.Substring(root.Length + 1).Replace('\\', '/');
            ScriptFeature feature;
            try { Resolve(root, relative); feature = ScriptFeatureMetadata.ReadConfigurationCandidate(root, library, file, category); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is InvalidDataException || error is JsonException || error is DecoderFallbackException) { continue; }
            if (feature.Error == null) result.Add(feature);
            if (result.Count > 20000) throw new InvalidDataException("Package inventory exceeds limit.");
          }
        }
      }
      foreach (var group in result.Where(f => f.Id != null).GroupBy(f => f.Id).Where(g => g.Count() > 1)) foreach (var feature in group) feature.Error = "Duplicate UUID cannot be packaged.";
      return result;
    }

    // Preserve the full inventory for installation and cross-library UUID checks before filtering exports.
    internal static List<ScriptFeature> ListExportCandidates() => ListCandidates().Where(IsPrivateExportCandidate).ToList();

    /// <summary>Builds the private-only static selection graph without evaluating scripts or reading stored data.</summary>
    internal static ScriptPackageDependencies SelectionGraph() {
      return SelectionGraphFor(Enumerable.Empty<string>());
    }

    /// <summary>Adds explicitly chosen private files for references that cannot be resolved statically.</summary>
    internal static ScriptPackageDependencies SelectionGraphFor(IEnumerable<string> selectedFiles) {
      var root = Path.GetFullPath(Settings.NodeProjectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
      var features = ListExportCandidates().Where(feature => string.Equals(Path.GetFullPath(feature.Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root, StringComparison.OrdinalIgnoreCase)).ToList();
      var library = LibraryId(root);
      foreach (var input in selectedFiles.Distinct(StringComparer.OrdinalIgnoreCase)) {
        var file = Path.GetFullPath(input);
        if (IsRuntimeReference(root, "", file)) continue;
        RequirePrivateExportFile(file, root);
        var relative = file.Substring(root.Length + 1).Replace('\\', '/');
        ValidatePath(relative);
        if (features.Any(feature => string.Equals(feature.File, file, StringComparison.OrdinalIgnoreCase))) continue;
        if (IsFeature(relative)) throw new InvalidDataException("A selected entry script has an invalid or ambiguous identity.");
        features.Add(new ScriptFeature { Root = root, LibraryId = library, File = file, RelativePath = relative, Category = relative.Split('/')[0], Title = Path.GetFileName(file) });
        if (features.Count > 20000) throw new InvalidDataException("Package inventory exceeds limit.");
      }
      return ScriptPackageDependencies.Build(root, features);
    }

    private static IEnumerable<string> Enumerate(string directory) {
      if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) yield break;
      foreach (var file in Directory.GetFiles(directory)) if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0) yield return Path.GetFullPath(file);
      foreach (var child in Directory.GetDirectories(directory)) foreach (var file in Enumerate(child)) yield return file;
    }

    internal static ScriptPackageExportPreview PreviewExport(IEnumerable<string> files) {
      var selected = files.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
      if (selected.Length == 0 || selected.Length > MaxEntries) throw new InvalidDataException("Select one or more scripts.");
      foreach (var file in selected) RequirePrivateExportFile(file);
      var graph = SelectionGraphFor(selected);
      var selection = graph.Select(selected);
      var features = selection.Files.Where(file => IsFeature(file.Substring(graph.Root.Length + 1).Replace('\\', '/')))
        .Select(file => graph.Candidates.SingleOrDefault(f => string.Equals(f.File, file, StringComparison.OrdinalIgnoreCase))).ToArray();
      if (features.Length == 0) throw new InvalidDataException("Select at least one entry script for the package.");
      if (features.Any(f => f == null || f.Error != null)) throw new InvalidDataException("A selected script has an invalid or ambiguous identity.");
      if (features.Select(f => f.Root).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1) throw new InvalidDataException("Select scripts from one library per package.");
      var preview = new ScriptPackageExportPreview { Root = features[0].Root, PackagedAtUtc = DateTimeOffset.UtcNow, Selection = selection };
      preview.SelectedFiles.AddRange(selected.OrderBy(file => file, StringComparer.OrdinalIgnoreCase));
      preview.Utilities.AddRange(selection.Utilities);
      preview.Warnings.Add("Uses saved disk contents. Unsaved editor changes are not included; no editor is saved automatically.");
      preview.Warnings.Add("Static privacy checks are advisory, not a perfect sanitizer. Review every included file before sharing.");
      var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var feature in features) {
        if (string.IsNullOrEmpty(feature.Title) || feature.Title.Length > 2000 || feature.Title.Any(c => c < 32 && c != '\n' && c != '\t'))
          throw new InvalidDataException("Script title is empty or exceeds package limits: " + feature.RelativePath);
        preview.Scripts.Add(new ScriptPackageScript { Id = feature.Id, RelativePath = feature.RelativePath, Title = feature.Title });
        Add(preview, feature.RelativePath, "script", added);
        var text = DecodeText(preview.Entries.Single(e => e.RelativePath == feature.RelativePath).Bytes);
        var exact = ScriptFeatureMetadata.ReadConfigurationCandidate(feature.Root, feature.LibraryId, feature.File, feature.Category, text);
        if (exact.Error != null || exact.Id != feature.Id) throw new IOException("Script identity changed or source is invalid; refresh selection: " + feature.RelativePath);
      }
      foreach (var file in selection.Files) {
        var relative = file.Substring(preview.Root.Length + 1).Replace('\\', '/');
        if (!IsFeature(relative)) Add(preview, relative, IsCode(relative) ? "dependency" : "resource", added);
      }
      var references = 0;
      var manualFiles = selection.Utilities.Count != 0 || selected.Any(file => !IsFeature(file.Substring(preview.Root.Length + 1).Replace('\\', '/')));
      // The growing, deduplicated entry list is a bounded work queue, including transitive local code.
      for (var index = 0; index < preview.Entries.Count; index++) {
        var entry = preview.Entries[index];
        if (!IsCode(entry.RelativePath)) continue;
        var text = DecodeText(entry.Bytes);
        var declared = PackageFiles(text).ToArray();
        foreach (var relative in declared) Add(preview, relative, IsCode(relative) ? "dependency" : "resource", added);
        var sidecar = Path.ChangeExtension(entry.RelativePath, ".i18n.yml").Replace('\\', '/');
        if (File.Exists(Resolve(preview.Root, sidecar, false))) Add(preview, sidecar, "resource", added);
        foreach (var reference in ScriptFeatureMetadata.InspectDependencies(text)) {
          if (++references > 4096) throw new InvalidDataException("Package static dependency reference limit exceeded.");
          var warningCount = preview.Warnings.Count;
          var relative = ResolveDependency(preview.Root, entry.RelativePath, reference, preview.Warnings);
          var manualDynamic = reference.Dynamic && reference.Specifier == null && (manualFiles || declared.Length != 0);
          if (!manualDynamic && preview.Warnings.Count != warningCount && (reference.Specifier == null ||
              reference.Specifier.StartsWith(".", StringComparison.Ordinal) || reference.Specifier.StartsWith("/", StringComparison.Ordinal) ||
              !Regex.IsMatch(reference.Specifier, @"^(?:node:)?[A-Za-z0-9@._/-]{1,200}$"))) {
            preview.RequiresReview = true;
            preview.Issues.Add(new ScriptPackageIssue { Kind = "dependency-unresolved", Path = entry.RelativePath, Line = reference.Line });
          }
          if (relative != null) Add(preview, relative, IsCode(relative) ? "dependency" : "resource", added);
        }
      }
      // Required functional dependencies are manifest scripts; none may be hidden as an auxiliary resource.
      var scriptPaths = new HashSet<string>(preview.Scripts.Select(s => s.RelativePath), StringComparer.OrdinalIgnoreCase);
      if (preview.Entries.Any(e => IsFeature(e.RelativePath) && !scriptPaths.Contains(e.RelativePath)))
        throw new InvalidDataException("A script dependency changed while preparing the package. Refresh the selection.");
      ValidateNoDescendantCollisions(preview.Entries.Select(e => e.RelativePath));
      preview.Warnings.Add("Private file dependencies are included without loading modules. Dynamic and unresolved references require manual review; declare additional files with @package-file.");
      foreach (var entry in preview.Entries) {
        var warningCount = preview.Warnings.Count; ScanPrivacy(entry, preview.Warnings, preview.Issues);
        if (preview.Warnings.Count != warningCount) preview.RequiresReview = true;
      }
      ValidatePrivateExport(preview);
      ScriptPackageUtilities.Validate(preview.Utilities, preview.Entries);
      return preview;
    }

    /// <summary>Recognizes the separately supplied runtime without reading or reporting its files.</summary>
    private static bool IsRuntimeReference(string root, string owner, string specifier) {
      if (specifier == "fastjs-runtime" || specifier.StartsWith("fastjs-runtime/", StringComparison.Ordinal) ||
          specifier.StartsWith("node_modules/fastjs-runtime/", StringComparison.Ordinal)) return true;
      try {
        var applicationAlias = specifier.StartsWith("#/", StringComparison.Ordinal);
        var relative = applicationAlias ? specifier.Substring(2) : specifier;
        if (relative.IndexOf('\0') >= 0 || relative.IndexOf('?') >= 0 || relative.IndexOf('#') >= 0) return false;
        var target = Path.GetFullPath(Path.IsPathRooted(relative) ? relative : Path.Combine(root, applicationAlias ? "" : Path.GetDirectoryName(owner) ?? "", relative));
        foreach (var raw in new[] { Settings.NodeRuntimeProjectRoot, Settings.NodeRuntimePackageRoot, Path.Combine(root, "node_modules", "fastjs-runtime") }) {
          if (string.IsNullOrWhiteSpace(raw)) continue;
          if (AtOrUnder(target, Path.GetFullPath(raw))) return true;
        }
      } catch (Exception error) when (error is IOException || error is ArgumentException || error is NotSupportedException) { }
      return false;
    }

    /// <summary>Resolves explicit private files and application-root aliases without module loading.</summary>
    internal static string ResolveDependency(string root, string owner, ScriptFeatureMetadata.DependencyReference reference, List<string> warnings) {
      var location = owner + ":" + reference.Line;
      if (reference.Specifier == null) {
        warnings.Add(location + (reference.Dynamic ? ": dynamic dependency or template body was not resolved." : ": unresolved module declaration."));
        return null;
      }
      var specifier = reference.Specifier;
      if (IsRuntimeReference(root, owner, specifier)) return null;
      var applicationAlias = specifier.StartsWith("#/", StringComparison.Ordinal);
      if (!applicationAlias && !specifier.StartsWith("./", StringComparison.Ordinal) && !specifier.StartsWith("../", StringComparison.Ordinal)) {
        var label = Regex.IsMatch(specifier, @"^(?:node:)?[A-Za-z0-9@._/-]{1,200}$") ? specifier : "[non-local specifier]";
        warnings.Add(location + ": external dependency " + label + " is not included or installed.");
        return null;
      }
      try {
        if (applicationAlias) specifier = specifier.Substring(2);
        if (specifier.Length > 512 || specifier.IndexOf('\\') >= 0 || specifier.IndexOf(':') >= 0 ||
            specifier.IndexOf('?') >= 0 || specifier.IndexOf('#') >= 0) throw new InvalidDataException();
        var parts = applicationAlias ? new List<string>() : owner.Split('/').Take(owner.Split('/').Length - 1).ToList();
        foreach (var part in specifier.Split('/')) {
          if (part == ".") continue;
          if (part == "..") {
            if (parts.Count == 0) throw new InvalidDataException();
            parts.RemoveAt(parts.Count - 1);
          } else {
            if (part.Length == 0) throw new InvalidDataException();
            parts.Add(part);
          }
        }
        var relative = string.Join("/", parts);
        var candidates = reference.Kind == "require" && Path.GetExtension(relative).Length == 0
          ? new[] { relative + ".js", relative + ".json" } : new[] { relative };
        var matches = new List<string>();
        foreach (var candidate in candidates) {
          var file = Resolve(root, candidate, false);
          if (File.Exists(file)) matches.Add(candidate);
        }
        if (matches.Count != 1) {
          warnings.Add(location + ": local dependency is missing or ambiguous; use an explicit allowed file path or @package-file.");
          return null;
        }
        return matches[0];
      } catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException) {
        warnings.Add(location + ": local dependency is excluded, unsafe, linked or unavailable; it was not included.");
        return null;
      }
    }

    /// <summary>Reads explicit leading file declarations without directory harvesting or evaluation.</summary>
    internal static IEnumerable<string> PackageFiles(string source) {
      using (var reader = new StringReader(source)) {
        const int maximumHeaderLines = 256, maximumHeaderCharacters = 64 * 1024;
        string line; var inBlock = false; var lines = 0; var characters = 0;
        while ((line = reader.ReadLine()) != null) {
          var text = line.Trim();
          if (!inBlock && text.Length != 0 && !text.StartsWith("#!", StringComparison.Ordinal) &&
              !text.StartsWith("/*", StringComparison.Ordinal) && !text.StartsWith("//", StringComparison.Ordinal)) yield break;
          if (++lines > maximumHeaderLines || (characters += line.Length + 1) > maximumHeaderCharacters)
            throw new InvalidDataException("Package declaration header exceeds the static inspection limit.");
          if (inBlock) { if (text.Contains("*/")) inBlock = false; continue; }
          if (text.Length == 0 || text.StartsWith("#!", StringComparison.Ordinal)) continue;
          if (text.StartsWith("/*", StringComparison.Ordinal)) { inBlock = !text.Contains("*/"); continue; }
          if (!text.StartsWith("//", StringComparison.Ordinal)) yield break;
          var match = Regex.Match(text, @"^//\s*@package-file\s+(.+?)\s*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
          if (match.Success) {
            var path = match.Groups[1].Value;
            if (IsRuntimeReference(Settings.NodeProjectRoot, "", path)) continue;
            ValidatePath(path); yield return path;
          }
        }
      }
    }

    private static void Add(ScriptPackageExportPreview preview, string relative, string kind, HashSet<string> added) {
      if (!added.Add(relative)) {
        if (kind == "script") {
          var selected = preview.Entries.Single(e => string.Equals(e.RelativePath, relative, StringComparison.OrdinalIgnoreCase));
          selected.Kind = "script"; selected.RelativePath = relative;
        }
        return;
      }
      var file = Resolve(preview.Root, relative);
      RequirePrivateExportFile(file, preview.Root);
      var info = new FileInfo(file);
      if (info.Length > MaxFileBytes) throw new InvalidDataException("Package file exceeds limit: " + relative);
      byte[] bytes;
      using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read)) bytes = ReadBounded(stream, MaxFileBytes);
      preview.Entries.Add(new ScriptPackageEntry { RelativePath = relative, Kind = kind, Bytes = bytes, Length = bytes.Length, Sha256 = Hash(bytes) });
      if (preview.Entries.Count > MaxEntries || preview.Entries.Sum(e => e.Length) > MaxTotalBytes) throw new InvalidDataException("Package exceeds size limit.");
    }

    internal static void ScanPrivacy(ScriptPackageEntry entry, List<string> warnings, List<ScriptPackageIssue> issues = null) {
      void Incomplete(int line = 0) { issues?.Add(new ScriptPackageIssue { Kind = "privacy-scan-incomplete", Path = entry.RelativePath, Line = line }); }
      if (new[] { ".png", ".jpg", ".jpeg", ".gif", ".webp" }.Contains(Path.GetExtension(entry.RelativePath), StringComparer.OrdinalIgnoreCase)) return;
      string text; try { text = DecodeText(entry.Bytes); } catch (DecoderFallbackException) { warnings.Add(entry.RelativePath + ": binary or unsupported text; manually inspect contents."); Incomplete(); return; }
      const int maxScanChars = 256 * 1024, maxLineChars = 4096;
      if (text.Length > maxScanChars) { text = text.Substring(0, maxScanChars); warnings.Add(entry.RelativePath + ": privacy scan truncated; manually review the complete file."); Incomplete(); }
      var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'); var watch = System.Diagnostics.Stopwatch.StartNew();
      for (var i = 0; i < lines.Length; i++) {
        var line = lines[i];
        if (line.Length > maxLineChars) { line = line.Substring(0, maxLineChars); warnings.Add(entry.RelativePath + ":" + (i + 1) + " long line scan truncated; manually review [masked]."); Incomplete(i + 1); }
        try {
          // A field name or empty value is not a secret. Match nonempty quoted values, including
          // quoted JSON keys and one-character literals; never evaluate expressions or expose matches.
          var matches = Regex.Matches(line, @"(?<credential>(?:password|passwd|secret|token|api[_-]?key|authorization)['""`]?\s*[:=]\s*(?<quote>['""`])(?:(?:(?:\\(?:[^\r\n]|$))|(?:(?!\k<quote>)[^\\\r\n]))+?(?:\k<quote>|$)|$))|(?<localpath>[A-Z]:\\Users\\|/Users/|/home/)|(?<privatekey>BEGIN .*PRIVATE KEY)|(?<bearer>Bearer\s+[A-Za-z0-9])|(?<email>[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,})", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
          var categories = new HashSet<string>(StringComparer.Ordinal);
          foreach (Match match in matches) {
            var category = match.Groups["credential"].Success ? "credential-literal" : match.Groups["localpath"].Success ? "local-path" :
              match.Groups["privatekey"].Success ? "private-key" : match.Groups["bearer"].Success ? "bearer-token" : "email-address";
            if (!categories.Add(category)) continue;
            var issue = new ScriptPackageIssue { Kind = "sensitive-content", Path = entry.RelativePath, Line = i + 1, Category = category };
            warnings.Add(DescribeIssue(issue));
            issues?.Add(issue);
          }
        } catch (RegexMatchTimeoutException) { warnings.Add(entry.RelativePath + ":" + (i + 1) + " privacy scan timed out; manually review [masked]."); Incomplete(i + 1); }
        if (warnings.Count > 500 || watch.ElapsedMilliseconds > 250) { warnings.Add(entry.RelativePath + ": privacy scan budget reached; manually review the remaining contents."); Incomplete(i + 1); break; }
      }
    }

    internal static byte[] ReadBounded(Stream source, int limit) {
      using (var output = new MemoryStream()) {
        var buffer = new byte[8192]; int count;
        while ((count = source.Read(buffer, 0, buffer.Length)) != 0) { if (output.Length + count > limit) throw new InvalidDataException("Package stream exceeds limit."); output.Write(buffer, 0, count); }
        return output.ToArray();
      }
    }

    internal static JObject Manifest(ScriptPackageExportPreview preview) {
      var manifest = new JObject {
        ["formatVersion"] = preview.Utilities.Count != 0 ? 3 : preview.Data.Count == 0 ? 1 : 2, ["packagedAt"] = preview.PackagedAtUtc.ToUniversalTime().ToString("O"),
        ["scripts"] = new JArray(preview.Scripts.Select(s => new JObject { ["id"] = s.Id, ["path"] = s.RelativePath, ["title"] = s.Title })),
        ["files"] = new JArray(preview.Entries.Select(e => new JObject { ["path"] = e.RelativePath, ["kind"] = e.Kind, ["sha256"] = e.Sha256, ["length"] = e.Length }))
      };
      if (preview.Data.Count != 0 || preview.Utilities.Count != 0) manifest["data"] = new JArray(preview.Data.Select(entry => ScriptPackageData.Metadata(entry, true)));
      if (preview.Utilities.Count != 0) manifest["utilities"] = new JArray(preview.Utilities.Select(ScriptPackageUtilities.Json));
      return manifest;
    }

    private static readonly object DirectExportGate = new object();
    private static readonly Dictionary<string, DirectExport> DirectExports = new Dictionary<string, DirectExport>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, DirectExport> DirectExportResults = new Dictionary<string, DirectExport>(StringComparer.Ordinal);
    private static readonly System.Threading.SemaphoreSlim DirectExportSerial = new System.Threading.SemaphoreSlim(1, 1);
    private sealed class DirectExport {
      internal string Id, File, Status = "pending";
      internal DateTime CreatedUtc = DateTime.UtcNow;
      internal Func<bool> Authorized;
      internal List<ScriptPackageIssue> Issues = new List<ScriptPackageIssue>();
    }
    private sealed class DirectExportReviewException : InvalidOperationException {
      internal readonly List<ScriptPackageIssue> Issues;
      internal DirectExportReviewException(ScriptPackageExportPreview preview) : base(PrivacyText("Preview again and resolve the listed checks; sensitive source requires a separate approval for this export.", "请重新预览并处理列出的检查；敏感源码需要单独确认本次导出。", "請重新預覽並處理列出的檢查；敏感原始碼需要單獨確認本次匯出。", "Vuelva a previsualizar y resuelva las comprobaciones; el código sensible requiere aprobación aparte.", "再プレビューして検査項目を解決してください。機密情報には今回の出力の承認が必要です。", "Erneut prüfen und Probleme beheben; sensible Inhalte benötigen eine separate Exportfreigabe.", "Relancez l’aperçu et résolvez les contrôles ; le code sensible exige un accord distinct.", ko: "다시 미리 보고 표시된 검사 항목을 해결하세요. 민감한 소스는 이번 내보내기에 대한 별도 승인이 필요합니다.")) { Issues = preview?.Issues.Take(10).ToList() ?? new List<ScriptPackageIssue>(); }
    }
    private static string SafeIssueLocations(IEnumerable<ScriptPackageIssue> issues) => string.Concat(issues.Take(10).Select(issue => "\n" + DescribeIssue(issue)));

    private static string PrivacyText(string en, string zh, string tw, string es, string ja, string de, string fr, string ko) => I18n.TLong(new Dictionary<string, string> {
      ["ko"] = ko, ["en"] = en, ["zh-CN"] = zh, ["zh-TW"] = tw, ["es"] = es, ["ja"] = ja, ["de"] = de, ["fr"] = fr
    });

    internal static string DescribeIssue(ScriptPackageIssue issue) {
      var location = Regex.Replace(issue.Path ?? "", @"[^\p{L}\p{N} /._-]", "?") + (issue.Line > 0 ? ":" + issue.Line : "");
      string category, advice;
      if (issue.Kind == "dependency-unresolved") {
        category = PrivacyText("Unresolved dependency", "未解析依赖", "未解析依賴", "Dependencia sin resolver", "未解決の依存関係", "Unaufgelöste Abhängigkeit", "Dépendance non résolue", ko: "해결되지 않은 종속성");
        advice = PrivacyText("Use explicit local dependencies or declare the required resources, then preview again. Sensitive-content approval cannot bypass this check.", "请改为明确的本地依赖或声明所需资源，再重新预览。敏感内容确认不能跳过此检查。", "請改為明確的本機依賴或宣告所需資源，再重新預覽。敏感內容確認不能略過此檢查。", "Use dependencias locales explícitas o declare los recursos y vuelva a previsualizar. La aprobación de datos sensibles no omite esta comprobación.", "ローカル依存関係や必要なリソースを明示して再プレビューしてください。機密情報の承認ではこの検査を省略できません。", "Lokale Abhängigkeiten oder Ressourcen explizit angeben und erneut prüfen. Die Freigabe sensibler Inhalte umgeht diese Prüfung nicht.", "Déclarez les dépendances locales ou ressources, puis relancez l’aperçu. L’accord sur les données sensibles ne contourne pas ce contrôle.", ko: "명시적인 로컬 종속성을 사용하거나 필요한 리소스를 선언한 후 다시 미리 보세요. 민감한 내용에 대한 승인으로 이 검사를 건너뛸 수 없습니다.");
      } else if (issue.Kind != "sensitive-content") {
        category = PrivacyText("Incomplete privacy scan", "隐私扫描未完成", "隱私掃描未完成", "Análisis de privacidad incompleto", "プライバシー検査未完了", "Unvollständige Datenschutzprüfung", "Analyse de confidentialité incomplète", ko: "개인정보 검사 미완료");
        advice = PrivacyText("Check file encoding and scan size limits, then preview again. This issue cannot be overridden by sensitive-content approval.", "请检查文件编码和扫描大小限制，再重新预览。不能用敏感内容确认跳过此问题。", "請檢查檔案編碼和掃描大小限制，再重新預覽。不能用敏感內容確認略過此問題。", "Revise la codificación y los límites de tamaño; vuelva a previsualizar. La aprobación de datos sensibles no omite este problema.", "文字コードと検査サイズ制限を確認し再プレビューしてください。機密情報の承認では省略できません。", "Kodierung und Größenlimits prüfen, dann erneut prüfen. Die Freigabe sensibler Inhalte umgeht dieses Problem nicht.", "Vérifiez l’encodage et les limites de taille, puis relancez l’aperçu. L’accord sur les données sensibles ne contourne pas ce problème.", ko: "파일 인코딩과 검사 크기 제한을 확인한 후 다시 미리 보세요. 민감한 내용에 대한 승인으로 이 문제를 무시할 수 없습니다.");
      } else {
        switch (issue.Category) {
          case "local-path": category = PrivacyText("Personal local path", "个人本地路径", "個人本機路徑", "Ruta local personal", "個人のローカルパス", "Persönlicher lokaler Pfad", "Chemin local personnel", ko: "개인 로컬 경로"); break;
          case "email-address": category = PrivacyText("Email address", "邮箱地址", "電子郵件地址", "Dirección de correo", "メールアドレス", "E-Mail-Adresse", "Adresse e-mail", ko: "이메일 주소"); break;
          case "private-key": category = PrivacyText("Private key", "私钥", "私鑰", "Clave privada", "秘密鍵", "Privater Schlüssel", "Clé privée", ko: "개인 키"); break;
          case "bearer-token": category = PrivacyText("Bearer token", "访问令牌", "存取權杖", "Token de acceso", "アクセストークン", "Zugriffstoken", "Jeton d’accès", ko: "Bearer 토큰"); break;
          default: category = PrivacyText("Password / credential literal", "密码／凭据字面值", "密碼／憑證常值", "Contraseña / credencial literal", "パスワード・認証情報の値", "Passwort / Zugangsdaten im Quelltext", "Mot de passe / identifiant dans le code", ko: "비밀번호 / 자격 증명 리터럴"); break;
        }
        advice = issue.Category == "local-path" || issue.Category == "email-address"
          ? PrivacyText("Remove or replace the personal value with a shareable placeholder, save the source and preview again.", "建议删除个人值或改为可分享的占位值，保存源码后重新预览。", "建議刪除個人值或改為可分享的預留位置，儲存原始碼後重新預覽。", "Elimine el valor personal o use un marcador compartible, guarde y vuelva a previsualizar.", "個人情報を削除するか共有可能な仮の値に置き換え、保存して再プレビューしてください。", "Persönlichen Wert entfernen oder durch einen teilbaren Platzhalter ersetzen, speichern und erneut prüfen.", "Supprimez la valeur personnelle ou remplacez-la par un exemple partageable, enregistrez et relancez l’aperçu.", ko: "개인 값을 삭제하거나 공유 가능한 자리표시자로 바꾼 후 소스를 저장하고 다시 미리 보세요.")
          : PrivacyText("Remove the literal from source and use a local configuration / credential binding or an empty placeholder; save and preview again. If intentionally shared, explicitly approve this export below.", "建议从源码移除该值，改用本地配置／凭据绑定或空占位值，保存后重新预览。确实需要分享时，请单独确认本次导出。", "建議從原始碼移除該值，改用本機設定／憑證綁定或空值，儲存後重新預覽。確實需要分享時，請單獨確認本次匯出。", "Quite el literal y use configuración local, credenciales vinculadas o un valor vacío; guarde y previsualice. Para compartirlo, apruebe expresamente esta exportación.", "値をソースから削除し、ローカル設定・認証情報の参照または空の値を使って保存後に再確認してください。共有する場合は今回の出力を明示的に承認してください。", "Wert durch lokale Konfiguration, gebundene Zugangsdaten oder leeren Platzhalter ersetzen und erneut prüfen. Absichtliches Teilen erfordert eine ausdrückliche Freigabe dieses Exports.", "Remplacez la valeur par une configuration locale, des identifiants liés ou une valeur vide, puis relancez l’aperçu. Pour la partager, approuvez explicitement cet export.", ko: "소스에서 리터럴 값을 제거하고 로컬 설정 / 자격 증명 연결 또는 빈 자리표시자를 사용한 후 저장하고 다시 미리 보세요. 의도적으로 공유하려면 아래에서 이번 내보내기를 명시적으로 승인하세요.");
      }
      return location + " · " + category + "\n" + advice;
    }

    internal static bool HasSensitiveIssues(ScriptPackageExportPreview preview) => preview != null && preview.Issues.Any(issue => issue.Kind == "sensitive-content");
    internal static bool HasBlockingReview(ScriptPackageExportPreview preview) => preview == null ||
      preview.Issues.Any(issue => issue.Kind != "sensitive-content") || preview.RequiresReview && preview.Issues.Count == 0;

    // In-memory host-only authority. Never serialized, stored in settings or accepted from Node.
    internal sealed class SensitiveExportConsent {
      private readonly ScriptPackageExportPreview preview;
      private readonly string snapshot;
      private int consumed;
      internal SensitiveExportConsent(ScriptPackageExportPreview preview) { this.preview = preview; snapshot = ExportSnapshot(preview); }
      internal bool Consume(ScriptPackageExportPreview candidate) => System.Threading.Interlocked.Exchange(ref consumed, 1) == 0 &&
        ReferenceEquals(preview, candidate) && snapshot == ExportSnapshot(candidate);
    }
    internal static SensitiveExportConsent CreateSensitiveConsent(ScriptPackageExportPreview preview) {
      if (!HasSensitiveIssues(preview) || HasBlockingReview(preview)) throw new DirectExportReviewException(preview);
      return new SensitiveExportConsent(preview);
    }
    private static string ExportSnapshot(ScriptPackageExportPreview preview) => Hash(Utf8.GetBytes(new JObject {
      ["root"] = preview.Root, ["requiresReview"] = preview.RequiresReview,
      ["files"] = new JArray(preview.Entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal).Select(e => new JObject {
        ["path"] = e.RelativePath, ["kind"] = e.Kind, ["hash"] = Hash(e.Bytes), ["recordedHash"] = e.Sha256, ["length"] = e.Length })),
      ["scripts"] = new JArray(preview.Scripts.OrderBy(s => s.RelativePath, StringComparer.Ordinal).Select(s => new JObject {
        ["path"] = s.RelativePath, ["id"] = s.Id, ["title"] = s.Title })),
      ["issues"] = new JArray(preview.Issues.Select(issue => issue.ToJson())),
      ["utilities"] = new JArray(preview.Utilities.Select(ScriptPackageUtilities.Json))
    }.ToString(Formatting.None)));

    private static void RequireExportReview(ScriptPackageExportPreview preview, bool sensitiveApproved) {
      if (HasBlockingReview(preview) || HasSensitiveIssues(preview) && !sensitiveApproved) throw new DirectExportReviewException(preview);
    }

    internal static JObject SingleExportStatus(string file, string requestId) {
      file = Path.GetFullPath(file);
      lock (DirectExportGate) {
        if (!DirectExportResults.TryGetValue(requestId, out var operation) ||
            !string.Equals(file, operation.File, StringComparison.OrdinalIgnoreCase) || !operation.Authorized() ||
            operation.Status != "pending" && operation.CreatedUtc < DateTime.UtcNow.AddMinutes(-15))
          throw new InvalidOperationException("Script package status is unavailable.");
        return new JObject { ["status"] = operation.Status, ["issues"] = new JArray(operation.Issues.Take(10).Select(issue => issue.ToJson())) };
      }
    }

    /// <summary>One pending save per source; bounded memory-only outcomes remain bound to its original session.</summary>
    internal static bool BeginSingleExport(string file, Func<bool> authorized, out string requestId) {
      file = Path.GetFullPath(file);
      if (authorized == null || !authorized()) throw new InvalidOperationException("Script package session expired.");
      RequirePrivateExportFile(file);
      DirectExport operation;
      lock (DirectExportGate) {
        if (DirectExports.TryGetValue(file, out var pending)) {
          if (!pending.Authorized()) throw new InvalidOperationException("An expired package request is still finishing.");
          requestId = pending.Id; return true;
        }
        if (DirectExports.Count >= 8) throw new InvalidOperationException("Script package save queue is full.");
        foreach (var old in DirectExportResults.Values.Where(value => value.Status != "pending")
            .OrderByDescending(value => value.CreatedUtc).Skip(31).ToArray()) DirectExportResults.Remove(old.Id);
        foreach (var old in DirectExportResults.Values.Where(value => value.Status != "pending" && value.CreatedUtc < DateTime.UtcNow.AddMinutes(-15)).ToArray()) DirectExportResults.Remove(old.Id);
        operation = new DirectExport { Id = Guid.NewGuid().ToString("N"), File = file, Authorized = authorized };
        requestId = operation.Id; DirectExports.Add(file, operation); DirectExportResults.Add(operation.Id, operation);
      }
      System.Threading.Tasks.Task.Run(() => {
        DirectExportSerial.Wait();
        var outcome = "failed"; var issues = new List<ScriptPackageIssue>();
        try {
          var output = fast.tools.ScriptPackageWindow.ExportWithSelection(file,
            () => { if (authorized == null || !authorized()) throw new InvalidOperationException("Script package session expired."); });
          outcome = output == null ? "cancelled" : "saved";
          if (output != null) F.RunUIAsync(() => Log.Info(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "스크립트 패키지를 저장했습니다.", ["en"] = "Script package saved.", ["zh-CN"] = "脚本包已保存。", ["zh-TW"] = "腳本包已儲存。",
            ["es"] = "Paquete de script guardado.", ["ja"] = "スクリプトパッケージを保存しました。",
            ["de"] = "Skriptpaket gespeichert.", ["fr"] = "Paquet de script enregistré."
          }), isShow: true));
        } catch (Exception error) {
          var review = error as DirectExportReviewException;
          issues = review?.Issues ?? new List<ScriptPackageIssue>();
          var needsReview = review != null;
          F.RunUIAsync(() => Log.Error(I18n.TLong(needsReview ? new Dictionary<string, string> {
            ["ko"] = "패키지를 저장하지 않았습니다: 민감한 내용이나 해결되지 않은 종속성을 소스에서 검토해야 합니다.", ["en"] = "Package not saved: sensitive content or unresolved dependencies require source review.",
            ["zh-CN"] = "未保存脚本包：发现可能的敏感内容或未解析依赖，请先检查脚本。",
            ["zh-TW"] = "未儲存腳本包：發現可能的敏感內容或未解析依賴，請先檢查腳本。",
            ["es"] = "Paquete no guardado: revise el contenido sensible o las dependencias sin resolver.",
            ["ja"] = "未保存です。機密内容または未解決の依存関係を確認してください。",
            ["de"] = "Nicht gespeichert: sensible Inhalte oder unaufgelöste Abhängigkeiten prüfen.",
            ["fr"] = "Non enregistré : vérifiez les données sensibles ou les dépendances non résolues."
          } : new Dictionary<string, string> {
            ["ko"] = "스크립트 패키지를 저장하지 못했습니다. 스크립트, 종속성 및 저장 위치를 확인한 후 다시 시도하세요.", ["en"] = "Script package was not saved. Check the script, dependencies and output location, then retry.",
            ["zh-CN"] = "脚本包未保存，请检查脚本、依赖和保存位置后重试。",
            ["zh-TW"] = "腳本包未儲存，請檢查腳本、依賴和儲存位置後重試。",
            ["es"] = "No se guardó el paquete. Revise el script, las dependencias y la ubicación de salida.",
            ["ja"] = "パッケージを保存できませんでした。スクリプト、依存関係、保存先を確認してください。",
            ["de"] = "Nicht gespeichert. Skript, Abhängigkeiten und Speicherort prüfen.",
            ["fr"] = "Non enregistré. Vérifiez le script, les dépendances et la destination."
          }) + SafeIssueLocations(issues), isShow: true));
        } finally { lock (DirectExportGate) { operation.Status = outcome; operation.Issues = issues; DirectExports.Remove(file); } DirectExportSerial.Release(); }
      });
      return false;
    }

    /// <summary>Background package processing with one native output choice; cancellation performs no write or ID insertion.</summary>
    internal static string ExportSingle(string file, Func<string> chooseOutput, Action assertAuthorized,
      Func<ScriptPackageExportPreview, SensitiveExportConsent> confirmSensitive = null) {
      return ExportSingleData(file, chooseOutput, assertAuthorized, confirmSensitive, null);
    }

    /// <summary>Production single-script export includes a default-selected Redis data review.</summary>
    internal static string ExportSingleData(string file, Func<string> chooseOutput, Action assertAuthorized,
      Func<ScriptPackageExportPreview, SensitiveExportConsent> confirmSensitive, Func<ScriptPackageExportPreview, bool> reviewData) {
      assertAuthorized();
      var preview = PreviewExport(new[] { file });
      if (HasBlockingReview(preview)) throw new DirectExportReviewException(preview);
      try {
        if (reviewData != null) {
          ScriptPackageData.LoadExport(preview);
          if (!reviewData(preview)) { ScriptPackageData.ReleaseExport(preview); return null; }
          assertAuthorized();
        }
        SensitiveExportConsent consent = null;
        if (HasSensitiveIssues(preview)) {
          if (confirmSensitive == null) throw new DirectExportReviewException(preview);
          consent = confirmSensitive(preview);
          if (consent == null) return null;
          assertAuthorized();
        }
        var output = chooseOutput();
        if (string.IsNullOrEmpty(output)) { ScriptPackageData.ReleaseExport(preview); return null; }
        assertAuthorized();
        output = AvailableOutputPath(output);
        WritePackage(preview, output, true, automatic: true, sensitiveConsent: consent);
        return output;
      } finally { ScriptPackageData.ReleaseExport(preview); }
    }

    internal static string DefaultPackageFileName(string scriptFile) =>
      string.IsNullOrEmpty(scriptFile) ? "scripts.fast" : Path.GetFileNameWithoutExtension(scriptFile) + ".fast";

    internal static string AvailableOutputPath(string output) {
      output = Path.GetFullPath(output);
      if (!output.EndsWith(".fast", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Choose a .fast file.");
      if (!File.Exists(output) && !Directory.Exists(output)) return output;
      var directory = Path.GetDirectoryName(output); var name = Path.GetFileNameWithoutExtension(output);
      for (var index = 2; index < 10000; index++) {
        var candidate = Path.Combine(directory, name + " (" + index + ").fast");
        if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
      }
      throw new IOException("No unused package filename is available.");
    }

    internal static bool IsOnlyIdentityInsertion(byte[] before, byte[] after) {
      var extra = after.Length - before.Length;
      if (extra < 30 || extra > 34) return false;
      var first = 0; while (first < before.Length && before[first] == after[first]) first++;
      for (var offset = Math.Max(0, first - extra); offset <= first; offset++) {
        var insertion = Encoding.ASCII.GetString(after, offset, extra);
        if (!Regex.IsMatch(insertion, @"\A(?:\r\n|\r|\n)?// @id [0-9A-Za-z]{22}(?:\r\n|\r|\n)\z")) continue;
        var same = true;
        for (var i = offset; i < before.Length; i++) if (before[i] != after[i + extra]) { same = false; break; }
        if (same) return true;
      }
      return false;
    }

    internal static void WritePackage(ScriptPackageExportPreview preview, string outputPath, bool acknowledgeWarnings, bool automatic = false, SensitiveExportConsent sensitiveConsent = null) {
      if (preview == null || !acknowledgeWarnings) throw new InvalidOperationException("Review and acknowledge the saved-content and privacy warnings first.");
      var sensitiveApproved = sensitiveConsent != null && sensitiveConsent.Consume(preview);
      RequireExportReview(preview, sensitiveApproved);
      ValidatePrivateExport(preview);
      if (!outputPath.EndsWith(".fast", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Choose a .fast package file.");
      outputPath = Path.GetFullPath(outputPath);
      if (File.Exists(outputPath)) throw new IOException("Choose a new package filename; an existing package is not overwritten.");
      // Re-read every source and UUID. File changes after preview require a new preview; no silent mismatch.
      var requested = preview.SelectedFiles.Count == 0 ? preview.Scripts.Select(s => Resolve(preview.Root, s.RelativePath)) : preview.SelectedFiles;
      var current = PreviewExport(requested);
      RequireExportReview(current, sensitiveApproved);
      if (current.Root != preview.Root || current.Entries.Count != preview.Entries.Count ||
          current.Entries.Any(e => !preview.Entries.Any(p => p.RelativePath == e.RelativePath && p.Sha256 == e.Sha256 && p.Kind == e.Kind)) ||
          current.Scripts.Any(s => !preview.Scripts.Any(p => p.Id == s.Id && p.RelativePath == s.RelativePath)))
        throw new IOException("A source file changed after preview. Refresh the package preview.");
      if (ExportSnapshot(current) != ExportSnapshot(preview)) throw new IOException("The privacy scan or source changed. Refresh the package preview and confirm again.");
      ValidatePrivateExport(current);
      var missing = current.Scripts.Where(s => s.Id == null).ToArray();
      var assigned = new Dictionary<string, JObject>(StringComparer.Ordinal);
      foreach (var script in missing) {
        var entry = current.Entries.Single(e => e.RelativePath == script.RelativePath);
        var source = Resolve(current.Root, script.RelativePath);
        RequirePrivateExportFile(source, current.Root);
        var receipt = ConfigurationRuntimeEffects.Invoke("ensureScriptIdentityForExport", new JObject { ["file"] = source, ["sourceSha256"] = entry.Sha256 });
        if (!ConfigurationRuntimeBridge.Uuid((string)receipt?["id"]) || !ConfigurationScriptTrust.SourceHash(receipt?["sourceSha256"]))
          throw new IOException("A script identity could not be confirmed; refresh the package preview.");
        assigned.Add(script.RelativePath, receipt);
      }
      if (missing.Length > 0) current = PreviewExport(requested);
      RequireExportReview(current, sensitiveApproved);
      // Only the confirmed identity insertions may differ from the approved snapshot.
      if (current.Root != preview.Root || current.Entries.Count != preview.Entries.Count ||
          current.Entries.Any(e => !preview.Entries.Any(p => p.RelativePath == e.RelativePath && p.Kind == e.Kind &&
            e.Sha256 == (assigned.TryGetValue(e.RelativePath, out var receipt) ? (string)receipt["sourceSha256"] : p.Sha256))) ||
          current.Scripts.Any(s => s.Id == null || !preview.Scripts.Any(p => p.RelativePath == s.RelativePath &&
            s.Id == (assigned.TryGetValue(s.RelativePath, out var receipt) ? (string)receipt["id"] : p.Id))))
        throw new IOException("A source file changed during export. Refresh the package preview.");
      // The existing host identity effect is the only allowed edit after consent. Verify its exact
      // insertion against approved bytes, not just a returned hash; all other source edits revoke consent.
      foreach (var entry in current.Entries.Where(e => assigned.ContainsKey(e.RelativePath))) {
        var before = preview.Entries.Single(e => e.RelativePath == entry.RelativePath);
        if (!IsOnlyIdentityInsertion(before.Bytes, entry.Bytes)) throw new IOException("Source changed beyond the script identity insertion; preview again.");
      }
      ScriptPackageData.AttachExport(preview, current);
      var manifestBytes = Utf8.GetBytes(Manifest(current).ToString(Formatting.Indented));
      if (manifestBytes.Length > 1024 * 1024) throw new InvalidDataException("Package manifest exceeds limit.");
      var temporary = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try {
        ValidatePrivateExport(current);
        using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
          using (var zip = new ZipArchive(file, ZipArchiveMode.Create, true)) {
            using (var stream = zip.CreateEntry("manifest.json", CompressionLevel.Optimal).Open()) {
              stream.Write(manifestBytes, 0, manifestBytes.Length);
            }
            foreach (var entry in current.Entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal))
              using (var stream = zip.CreateEntry("files/" + entry.RelativePath, CompressionLevel.Optimal).Open()) stream.Write(entry.Bytes, 0, entry.Bytes.Length);
          }
          if (file.Length > MaxArchiveBytes) throw new InvalidDataException("Package archive exceeds limit.");
          file.Flush(true);
        }
        ValidatePrivateExport(current);
        File.Move(temporary, outputPath);
      } finally { if (File.Exists(temporary)) File.Delete(temporary); ScriptPackageData.ReleaseExport(preview); }
    }
  }
}
