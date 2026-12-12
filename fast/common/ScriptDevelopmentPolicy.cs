using System;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Explicit per-user, per-host development exception. Missing/invalid configuration always verifies.</summary>
  internal sealed class ScriptDevelopmentPolicy {
    internal const int MaxBytes = 16384;
    internal readonly string HostDirectory, ApplicationRoot, RuntimeRoot, ApplicationLibraryId, RuntimeLibraryId;
    internal readonly bool VerifyApplicationScripts, VerifyRuntimeScripts;
    private static readonly string[] Keys = { "version", "hostDirectory", "applicationRoot", "runtimeRoot",
      "applicationLibraryId", "runtimeLibraryId", "verifyApplicationScripts", "verifyRuntimeScripts" };

    internal static string ConfigurationPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
      "FastGoTo", "script-development.json");

    private ScriptDevelopmentPolicy(JObject document) {
      HostDirectory = Root(document, "hostDirectory"); ApplicationRoot = Root(document, "applicationRoot");
      RuntimeRoot = Root(document, "runtimeRoot"); ApplicationLibraryId = Uuid(document, "applicationLibraryId");
      RuntimeLibraryId = Uuid(document, "runtimeLibraryId");
      VerifyApplicationScripts = Flag(document, "verifyApplicationScripts");
      VerifyRuntimeScripts = Flag(document, "verifyRuntimeScripts");
      if (ApplicationLibraryId == RuntimeLibraryId || ApplicationRoot.Equals(RuntimeRoot, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Development libraries must be independent.");
    }

    /// <summary>Parses policy only; there is no default development grant or environment-variable override.</summary>
    internal static ScriptDevelopmentPolicy Parse(string json) {
      if (json == null || Encoding.UTF8.GetByteCount(json) > MaxBytes) throw new InvalidDataException("Development policy exceeds limit.");
      using (var source = new StringReader(json)) using (var reader = new JsonTextReader(source) { MaxDepth = 3, DateParseHandling = DateParseHandling.None }) {
        var document = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (reader.Read() || document.Count != Keys.Length || document.Properties().Any(p => !Keys.Contains(p.Name, StringComparer.Ordinal)) ||
            document["version"]?.Type != JTokenType.Integer || document["version"].Value<int>() != 1)
          throw new InvalidDataException("Unsupported development policy.");
        return new ScriptDevelopmentPolicy(document);
      }
    }

    internal static ScriptDevelopmentPolicy Load() => Load(ConfigurationPath);

    internal static ScriptDevelopmentPolicy Load(string path) {
      try {
        if (!File.Exists(path)) return null;
        RejectLinks(path);
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
          if (stream.Length > MaxBytes) return null;
          using (var text = new StreamReader(stream, new UTF8Encoding(false, true), true)) return Parse(text.ReadToEnd());
        }
      } catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is JsonException ||
          error is ArgumentException || error is FormatException || error is OverflowException) { return null; }
    }

    private static string Root(JObject document, string name) {
      if (document[name]?.Type != JTokenType.String) throw new InvalidDataException("Invalid development root.");
      var value = document[name].Value<string>();
      if (string.IsNullOrWhiteSpace(value) || value.Length > 1024 || value.Any(char.IsControl) ||
          value.Length < 3 || !char.IsLetter(value[0]) || value[1] != ':' || value[2] != '\\' ||
          value.IndexOf(':', 2) >= 0 || value.IndexOfAny(new[] { '*', '?', '"', '<', '>', '|' }) >= 0)
        throw new InvalidDataException("Development roots must be absolute local drive directories.");
      return Path.GetFullPath(value).TrimEnd('\\', '/');
    }
    private static string Uuid(JObject document, string name) {
      var text = document[name]?.Type == JTokenType.String ? document[name].Value<string>() : null;
      if (!Guid.TryParseExact(text, "D", out var value) || value == Guid.Empty || value.ToString("D") != text)
        throw new InvalidDataException("Invalid development library identity.");
      return text;
    }
    private static bool Flag(JObject document, string name) {
      if (document[name]?.Type != JTokenType.Boolean) throw new InvalidDataException("Development verification flags must be explicit.");
      return document[name].Value<bool>();
    }

    /// <summary>Only a current, bounded feature of the two exact configured repositories can qualify.</summary>
    internal bool Allows(ScriptFeature feature, string hostDirectory, string applicationRoot, string runtimeRoot,
        Func<string, string> physicalPath) {
      if (feature == null || feature.Error != null || feature.Id == null || feature.LibraryId == null ||
          feature.Origin == null || feature.Origin.Acquisition != "first-discovered" || feature.Origin.InstalledAtUtc.HasValue ||
          physicalPath == null) return false;
      if (!Guid.TryParseExact(feature.Id, "D", out var featureId) || featureId == Guid.Empty || featureId.ToString("D") != feature.Id) return false;
      try {
        var host = physicalPath(hostDirectory).TrimEnd('\\', '/');
        var application = physicalPath(applicationRoot).TrimEnd('\\', '/');
        var runtime = physicalPath(runtimeRoot).TrimEnd('\\', '/');
        if (!Equal(host, HostDirectory) || !Equal(application, ApplicationRoot) || !Equal(runtime, RuntimeRoot)) return false;
        var root = physicalPath(feature.Root).TrimEnd('\\', '/');
        var applicationFeature = Equal(root, ApplicationRoot) && feature.LibraryId == ApplicationLibraryId && !VerifyApplicationScripts;
        var runtimeFeature = Equal(root, RuntimeRoot) && feature.LibraryId == RuntimeLibraryId && !VerifyRuntimeScripts;
        if (!applicationFeature && !runtimeFeature) return false;
        // A packaged/foreign directory with copied names/UUIDs is not the pinned developer repository.
        var repository = Path.Combine(root, ".git");
        if (!Directory.Exists(repository) && !File.Exists(repository)) return false;
        RejectLinks(repository);
        var relative = feature.RelativePath;
        if (string.IsNullOrEmpty(relative) || relative.Length > 4096 || relative.IndexOf('\\') >= 0 || relative.IndexOf(':') >= 0 ||
            relative.StartsWith("/", StringComparison.Ordinal) ||
            relative.Split('/').Any(p => p.Length == 0 || p == "." || p == "..") ||
            !ScriptFeatureMetadata.Categories.Contains(relative.Split('/')[0], StringComparer.Ordinal) ||
            !new[] { ".js", ".cjs", ".mjs" }.Contains(Path.GetExtension(relative), StringComparer.OrdinalIgnoreCase)) return false;
        var expected = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var actual = physicalPath(feature.File);
        return Equal(actual, expected) && actual.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
      } catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is ArgumentException ||
          error is NotSupportedException) { return false; }
    }

    private static bool Equal(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>Restores both strict flags atomically; it never alters grants, license state, the vault or source.</summary>
    internal static void RestoreVerification() => RestoreVerification(ConfigurationPath);

    internal static void RestoreVerification(string path) {
      RejectLinks(path);
      byte[] original = File.ReadAllBytes(path);
      var parsed = Parse(new UTF8Encoding(false, true).GetString(original));
      var document = new JObject {
        ["version"] = 1, ["hostDirectory"] = parsed.HostDirectory, ["applicationRoot"] = parsed.ApplicationRoot,
        ["runtimeRoot"] = parsed.RuntimeRoot, ["applicationLibraryId"] = parsed.ApplicationLibraryId,
        ["runtimeLibraryId"] = parsed.RuntimeLibraryId, ["verifyApplicationScripts"] = true, ["verifyRuntimeScripts"] = true
      };
      var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try {
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
          var bytes = new UTF8Encoding(false).GetBytes(document.ToString(Formatting.Indented));
          stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
        }
        RejectLinks(path);
        if (!File.ReadAllBytes(path).SequenceEqual(original)) throw new IOException("Development policy changed; reopen the manager.");
        File.Replace(temporary, path, null);
      } finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void RejectLinks(string path) {
      for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
          throw new InvalidDataException("Linked development-policy paths are not accepted.");
    }
  }
}
