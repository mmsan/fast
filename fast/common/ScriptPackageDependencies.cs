using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace fast {
  internal sealed class ScriptPackageDependencyLink {
    internal string From, To;
  }

  internal sealed class ScriptPackageSelection {
    internal string Root;
    internal readonly List<string> Files = new List<string>();
    internal readonly List<string> RequiredFiles = new List<string>();
    internal readonly List<string> RelatedFiles = new List<string>();
    internal readonly List<string> DataRelatedFiles = new List<string>();
    internal readonly List<ScriptPackageDependencyLink> Links = new List<ScriptPackageDependencyLink>();
    internal readonly List<ScriptPackageUtilityBinding> Utilities = new List<ScriptPackageUtilityBinding>();
  }

  /// <summary>Builds a bounded static graph solely from private-library files.</summary>
  internal sealed class ScriptPackageDependencies {
    private const int MaxNodes = 4096, MaxReferences = 32768, MaxBytes = 64 * 1024 * 1024, MaxSourceBytes = 2 * 1024 * 1024;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, HashSet<string>> edges = new Dictionary<string, HashSet<string>>(Paths);
    private readonly Dictionary<string, string> canonicalPaths = new Dictionary<string, string>(Paths);
    private readonly HashSet<string> functional = new HashSet<string>(Paths);
    private readonly HashSet<string> dictionaryUsers = new HashSet<string>(Paths);
    private readonly HashSet<string> inspectionFailures = new HashSet<string>(Paths);
    private readonly Dictionary<string, List<ScriptPackageUtilityBinding>> utilityUses = new Dictionary<string, List<ScriptPackageUtilityBinding>>(Paths);
    internal string Root;
    internal readonly List<ScriptFeature> Candidates = new List<ScriptFeature>();

    private sealed class GraphLimitException : Exception {
      internal GraphLimitException(string message) : base(message) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation {
      internal uint Attributes;
      internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, AccessTime, WriteTime;
      internal uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    /// <summary>Check the opened file rather than trusting only its path.</summary>
    private static void CheckFile(FileStream stream) {
      if (!GetFileInformationByHandle(stream.SafeFileHandle, out var info) || info.NumberOfLinks != 1 ||
          (info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory)) != 0)
        throw new InvalidDataException("Linked package files are not supported.");
    }

    /// <summary>Resolve and open an existing private file without permitting linked objects.</summary>
    private FileStream Open(string relative) {
      var file = ScriptPackageService.Resolve(Root, relative);
      ScriptPackageService.RequirePrivateExportFile(file, Root);
      var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
      try { CheckFile(stream); return stream; }
      catch { stream.Dispose(); throw; }
    }

    /// <summary>Convert a normalized absolute path to a package-relative path.</summary>
    private string Relative(string file) {
      var full = Path.GetFullPath(file);
      if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Package file is outside the library.");
      return full.Substring(Root.Length + 1).Replace('\\', '/');
    }

    /// <summary>Return a stable path ordering independent of enumeration order.</summary>
    private static IEnumerable<string> Sorted(IEnumerable<string> paths) {
      return paths.OrderBy(path => path, Paths).ThenBy(path => path, StringComparer.Ordinal);
    }

    /// <summary>Reads only named private facade re-exports; the protected facade itself is never packaged.</summary>
    private Dictionary<string, ScriptPackageUtilityBinding> ReadUtilityProviders(out int readBytes) {
      var providers = new Dictionary<string, ScriptPackageUtilityBinding>(StringComparer.Ordinal);
      var ambiguous = new HashSet<string>(StringComparer.Ordinal);
      var facade = Path.Combine(Root, "utils", "f.js");
      readBytes = 0;
      if (!File.Exists(facade)) return providers;
      ScriptPackageService.RequirePrivateExportFile(facade, Root);
      byte[] bytes;
      using (var stream = new FileStream(facade, FileMode.Open, FileAccess.Read, FileShare.Read)) {
        CheckFile(stream); bytes = ScriptPackageService.ReadBounded(stream, MaxSourceBytes);
      }
      var totalBytes = bytes.Length;
      var inspected = new Dictionary<string, List<ScriptFeatureMetadata.PackageExport>>(Paths);
      foreach (var declaration in ScriptFeatureMetadata.ReadPackageExports(ScriptPackageService.DecodeText(bytes)).Where(export => export.Specifier != null && export.Name != "*")) {
        try {
          var relative = ScriptPackageService.ResolveDependency(Root, "utils/f.js", new ScriptFeatureMetadata.DependencyReference {
            Kind = "export", Specifier = declaration.Specifier }, new List<string>());
          if (relative == null || ScriptPackageService.IsFeature(relative)) continue;
          if (!inspected.TryGetValue(relative, out var exports)) {
            if (inspected.Count >= MaxNodes) throw new GraphLimitException("Private utility graph exceeds limit.");
            using (var stream = Open(relative)) bytes = ScriptPackageService.ReadBounded(stream, MaxSourceBytes);
            totalBytes += bytes.Length;
            if (totalBytes > MaxBytes) throw new GraphLimitException("Private utility graph exceeds its read limit.");
            exports = ScriptFeatureMetadata.ReadPackageExports(ScriptPackageService.DecodeText(bytes)); inspected.Add(relative, exports);
          }
          foreach (var exported in exports.Where(export => export.Specifier == null && export.Name == declaration.Export)) {
            var name = declaration.Name;
            var binding = new ScriptPackageUtilityBinding { Name = name, Export = exported.Name, RelativePath = relative };
            if (providers.TryGetValue(name, out var previous) && (previous.RelativePath != relative || previous.Export != binding.Export)) ambiguous.Add(name);
            else providers[name] = binding;
          }
        } catch (GraphLimitException) { throw; }
        catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is ArgumentException || error is NotSupportedException) { }
      }
      foreach (var name in ambiguous) providers.Remove(name);
      readBytes = totalBytes;
      return providers;
    }

    /// <summary>Inspect the existing feature roots and their reachable private files.</summary>
    internal static ScriptPackageDependencies Build(string root, IEnumerable<ScriptFeature> features) {
      if (string.IsNullOrWhiteSpace(root) || features == null) throw new ArgumentException("A library and its features are required.");
      var graph = new ScriptPackageDependencies { Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) };
      if (!Directory.Exists(graph.Root) || (File.GetAttributes(graph.Root) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Package root must be a real directory.");
      var pending = new Queue<string>();
      var knownFeatures = new HashSet<string>(Paths);
      var originals = features.ToList();
      string library = null;
      string AddNode(string relative) {
        var file = Path.GetFullPath(ScriptPackageService.Resolve(graph.Root, relative));
        if (graph.canonicalPaths.TryGetValue(file, out var canonical)) return canonical;
        using (graph.Open(relative)) {
          if (!ScriptPackageService.IsFeature(relative)) {
            var physical = ScriptConfigurationService.PhysicalPath(file);
            if (!Paths.Equals(physical, file)) throw new InvalidDataException("Dependency path changed while opening the file.");
            file = physical;
          }
        }
        if (graph.edges.Count >= MaxNodes) throw new GraphLimitException("Package dependency graph exceeds its node limit.");
        graph.edges.Add(file, new HashSet<string>(Paths));
        graph.canonicalPaths.Add(file, file);
        pending.Enqueue(file);
        return file;
      }
      foreach (var feature in originals) {
        if (feature == null || string.IsNullOrEmpty(feature.File) || string.IsNullOrEmpty(feature.Root)) continue;
        try {
          if (!Paths.Equals(Path.GetFullPath(feature.Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), graph.Root)) continue;
          var relative = graph.Relative(feature.File);
          AddNode(relative);
          var file = Path.GetFullPath(feature.File);
          graph.Candidates.Add(feature);
          if (library == null) library = feature.LibraryId;
          if (ScriptPackageService.IsFeature(relative)) graph.functional.Add(file);
          knownFeatures.Add(file);
        } catch (GraphLimitException) { throw; }
        catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is ArgumentException || error is NotSupportedException) { }
      }
      var providers = graph.ReadUtilityProviders(out var bytesRead);
      var identities = originals.Where(feature => feature.Id != null && feature.Error == null).GroupBy(feature => feature.Id, StringComparer.Ordinal)
        .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
      var references = 0;
      while (pending.Count > 0) {
        var owner = pending.Dequeue();
        if (!ScriptPackageService.IsCode(owner)) continue;
        var relative = graph.Relative(owner);
        var inspectionFailed = false;
        try {
          string source;
          using (var stream = graph.Open(relative)) {
            if (stream.Length > MaxSourceBytes) throw new InvalidDataException("Dependency source exceeds the static inspection limit.");
            if (stream.Length > MaxBytes - bytesRead) throw new GraphLimitException("Package dependency graph exceeds its read limit.");
            var bytes = ScriptPackageService.ReadBounded(stream, Math.Min(MaxSourceBytes, MaxBytes - bytesRead));
            bytesRead += bytes.Length;
            source = ScriptPackageService.DecodeText(bytes);
          }
          var discovered = new List<string>();
          foreach (var declaration in ScriptPackageService.PackageFiles(source)) {
            if (++references > MaxReferences) throw new GraphLimitException("Package dependency graph exceeds its reference limit.");
            discovered.Add(declaration);
          }
          var sidecar = Path.ChangeExtension(relative, ".i18n.yml").Replace('\\', '/');
          if (File.Exists(ScriptPackageService.Resolve(graph.Root, sidecar, false))) {
            if (++references > MaxReferences) throw new GraphLimitException("Package dependency graph exceeds its reference limit.");
            discovered.Add(sidecar);
          }
          var warnings = new List<string>();
          foreach (var reference in ScriptFeatureMetadata.InspectDependencies(source, includePackageCalls: true)) {
            if (++references > MaxReferences) throw new GraphLimitException("Package dependency graph exceeds its reference limit.");
            if (reference.Kind == "facade") {
              if (reference.Specifier == "translate") graph.dictionaryUsers.Add(owner);
              if (providers.TryGetValue(reference.Specifier, out var binding)) {
                discovered.Add(binding.RelativePath);
                if (!graph.utilityUses.TryGetValue(owner, out var bindings)) graph.utilityUses.Add(owner, bindings = new List<ScriptPackageUtilityBinding>());
                if (!bindings.Any(item => item.Name == binding.Name)) bindings.Add(binding);
              }
              continue;
            }
            if (reference.Kind == "feature") {
              string id;
              if ((reference.Specifier.Length == 22 ? FastContracts.FeatureIdentity.TryCanonicalBase62(reference.Specifier, out id) :
                  FastContracts.FeatureIdentity.TryCanonical(reference.Specifier, out id)) && identities.TryGetValue(id, out var feature)) discovered.Add(feature.RelativePath);
              continue;
            }
            if (reference.Specifier == "fastjs-runtime/utils/dictionary.js" || reference.Specifier == "fastjs-runtime/utils/translate.js") graph.dictionaryUsers.Add(owner);
            var dependency = ScriptPackageService.ResolveDependency(graph.Root, relative, reference, warnings);
            if (dependency != null) discovered.Add(dependency);
          }
          foreach (var target in discovered) {
            try {
              graph.edges[owner].Add(AddNode(target));
            } catch (GraphLimitException) { throw; }
            catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is ArgumentException || error is NotSupportedException) { }
          }
        } catch (GraphLimitException) { throw; }
        catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is ArgumentException || error is NotSupportedException || error is System.Text.DecoderFallbackException || error is TimeoutException) {
          inspectionFailed = true;
        }
        if (inspectionFailed) graph.inspectionFailures.Add(owner);
        if (!knownFeatures.Contains(owner)) {
          var ownerRelative = graph.Relative(owner);
          if (!ScriptPackageService.IsFeature(ownerRelative)) {
            var helper = new ScriptFeature { Root = graph.Root, LibraryId = library, File = owner, RelativePath = ownerRelative,
              Category = ownerRelative.Split('/')[0], Title = Path.GetFileNameWithoutExtension(owner),
              Error = inspectionFailed ? "Dependency source could not be inspected." : null };
            graph.Candidates.Add(helper);
          }
        }
      }
      graph.Candidates.Sort((a, b) => { var compare = Paths.Compare(a.File, b.File); return compare != 0 ? compare : StringComparer.Ordinal.Compare(a.File, b.File); });
      return graph;
    }

    /// <summary>Reads an optional tree file as inert preview bytes under the same private-path checks.</summary>
    internal ScriptPackageEntry PreviewFile(string relative) {
      var file = ScriptPackageService.Resolve(Root, relative);
      if (!canonicalPaths.ContainsKey(file)) throw new InvalidDataException("Unknown package preview file.");
      byte[] bytes;
      using (var stream = Open(relative)) bytes = ScriptPackageService.ReadBounded(stream, ScriptPackageService.MaxFileBytes);
      return new ScriptPackageEntry { RelativePath = relative, Bytes = bytes, Length = bytes.Length, Sha256 = ScriptPackageService.Hash(bytes),
        Kind = ScriptPackageService.IsFeature(relative) ? "script" : "dependency" };
    }

    /// <summary>Compute forward requirements and functional reverse-reference suggestions.</summary>
    internal ScriptPackageSelection Select(IEnumerable<string> requested) {
      if (requested == null) throw new ArgumentNullException(nameof(requested));
      var candidates = Candidates.ToDictionary(f => Path.GetFullPath(f.File), f => Path.GetFullPath(f.File), Paths);
      var chosen = new HashSet<string>(Paths);
      foreach (var path in requested) {
        var full = Path.GetFullPath(path);
        if (!candidates.TryGetValue(full, out var canonical) || !edges.ContainsKey(canonical)) throw new InvalidDataException("Unknown package selection.");
        chosen.Add(canonicalPaths[canonical]);
      }
      var all = new HashSet<string>(chosen, Paths);
      var queue = new Queue<string>(chosen);
      while (queue.Count > 0) foreach (var target in edges[queue.Dequeue()]) if (all.Add(target)) queue.Enqueue(target);
      if (all.Any(inspectionFailures.Contains)) throw new InvalidDataException("A selected dependency could not be completely inspected.");
      var reverse = new Dictionary<string, List<string>>(Paths);
      foreach (var edge in edges) foreach (var target in edge.Value) {
        if (!reverse.TryGetValue(target, out var sources)) reverse.Add(target, sources = new List<string>());
        sources.Add(edge.Key);
      }
      var related = new HashSet<string>(all, Paths);
      queue = new Queue<string>(all);
      while (queue.Count > 0) if (reverse.TryGetValue(queue.Dequeue(), out var sources)) foreach (var source in sources) if (related.Add(source)) queue.Enqueue(source);
      var result = new ScriptPackageSelection { Root = Root };
      result.Files.AddRange(Sorted(all));
      result.RequiredFiles.AddRange(Sorted(all.Except(chosen, Paths)));
      if (all.Any(dictionaryUsers.Contains)) {
        result.DataRelatedFiles.AddRange(Sorted(dictionaryUsers.Where(path => functional.Contains(path) && !all.Contains(path))));
        related.UnionWith(result.DataRelatedFiles);
      }
      result.RelatedFiles.AddRange(Sorted(related.Where(path => functional.Contains(path) && !all.Contains(path))));
      var bindings = new Dictionary<string, ScriptPackageUtilityBinding>(StringComparer.Ordinal);
      foreach (var owner in all) if (utilityUses.TryGetValue(owner, out var uses)) foreach (var binding in uses) {
        var file = canonicalPaths[ScriptPackageService.Resolve(Root, binding.RelativePath)];
        bindings[binding.Name] = new ScriptPackageUtilityBinding { Name = binding.Name, Export = binding.Export, RelativePath = Relative(file) };
      }
      result.Utilities.AddRange(bindings.Values.OrderBy(binding => binding.Name, StringComparer.Ordinal));
      foreach (var from in Sorted(all)) foreach (var to in Sorted(edges[from].Where(all.Contains))) result.Links.Add(new ScriptPackageDependencyLink { From = from, To = to });
      return result;
    }
  }
}
