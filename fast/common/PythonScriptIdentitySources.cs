using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace fast {
  internal sealed partial class ConfigurationScriptTrustSources {
    private readonly string pythonRoot;
    private HashSet<string> pythonFiles;
    private readonly Action pythonScope;

    // The caller supplies a Host-admitted scope, never a root from an RPC body.
    internal ConfigurationScriptTrustSources(string admittedPythonRoot, Action assertScope) {
      completeTargets = new JArray(); complete = false; pythonScope = assertScope;
      try {
        pythonScope(); pythonRoot = Path.GetFullPath(admittedPythonRoot).TrimEnd(Path.DirectorySeparatorChar);
        ConfigurationScriptTrust.Require(pythonRoot != Path.GetPathRoot(pythonRoot) &&
          string.Equals(ScriptConfigurationService.PhysicalPath(pythonRoot), pythonRoot, StringComparison.OrdinalIgnoreCase), "TRUST_ROOT_CHANGED");
        LockAncestors(pythonRoot, true); roots.Add("python", pythonRoot);
        pythonFiles = ScanPythonFiles(); Revalidate();
      } catch { Dispose(); throw; }
    }

    internal string PythonTarget(string relative) {
      ConfigurationScriptTrust.Require(relative != null && relative.Length <= 4096 && relative.IndexOfAny(new[] { '\\', ':', '\0' }) < 0 &&
        relative.Split('/').Length >= 2 && new[] { "cmd", "api", "clipboard_cmd" }.Contains(relative.Split('/')[0], StringComparer.Ordinal) &&
        relative.Split('/').All(part => part.Length > 0 && part != "." && part != ".." && part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0), "IDENTITY_REPAIR_REQUEST_INVALID");
      var file = Path.GetFullPath(Path.Combine(pythonRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
      ConfigurationScriptTrust.Require(Contains(pythonRoot, file) && pythonFiles.Contains(file), "IDENTITY_REPAIR_SOURCE_CHANGED");
      return file;
    }

    private HashSet<string> ScanPythonFiles() {
      var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var visited = 0;
      foreach (var category in new[] { "cmd", "api", "clipboard_cmd" }) {
        var top = Path.Combine(pythonRoot, category); if (!Directory.Exists(top)) continue;
        var pending = new Stack<string>(); pending.Push(top);
        while (pending.Count > 0) {
          pythonScope(); var directory = pending.Pop();
          ConfigurationScriptTrust.Require(++visited <= 50000, "IDENTITY_REPAIR_INVENTORY_CHANGED");
          LockAncestors(directory, true);
          foreach (var file in Directory.EnumerateFiles(directory)) {
            var name = Path.GetFileName(file);
            if (name.StartsWith(".", StringComparison.Ordinal) || name == "__init__.py" || !name.EndsWith(".py", StringComparison.OrdinalIgnoreCase)) continue;
            ConfigurationScriptTrust.Require(result.Count < ConfigurationScriptTrust.MaxRows && result.Add(file) &&
              (File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0, "IDENTITY_REPAIR_INVENTORY_CHANGED");
          }
          foreach (var child in Directory.EnumerateDirectories(directory)) {
            var name = Path.GetFileName(child);
            if (!name.StartsWith(".", StringComparison.Ordinal) && name != "__pycache__") pending.Push(child);
          }
        }
      }
      return result;
    }

    internal JObject InspectPythonInventory(string file, byte[] before, string fileId, string token, string interpreter, Action assert) {
      var files = pythonFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
      var targetIndex = Array.FindIndex(files, path => string.Equals(path, file, StringComparison.OrdinalIgnoreCase));
      ConfigurationScriptTrust.Require(targetIndex >= 0, "IDENTITY_REPAIR_SOURCE_CHANGED");
      var sources = new JArray(); long total = 0;
      foreach (var path in files) {
        assert(); byte[] source;
        if (string.Equals(path, file, StringComparison.OrdinalIgnoreCase)) source = before;
        else { LockAncestors(path, false); source = ReadBytes(LockFile(path, 2 * 1024 * 1024), 2 * 1024 * 1024); }
        total += source.Length; ConfigurationScriptTrust.Require(total <= 64 * 1024 * 1024, "IDENTITY_REPAIR_INVENTORY_CHANGED");
        sources.Add(Convert.ToBase64String(source));
      }
      Revalidate(); assert();
      return PythonScriptMetadata.Parse(interpreter, new JObject { ["entries"] = sources, ["targetIndex"] = targetIndex, ["newToken"] = token }, assert);
    }

    internal JObject VerifyPythonIdentity(string file, JObject target, string interpreter, Action assert) {
      LockAncestors(file, false); var expected = ExpectedBytes(target, 2 * 1024 * 1024); var entry = LockFile(file, 2 * 1024 * 1024);
      ConfigurationScriptTrust.Require(GetFileInformationByHandle(entry.Stream.SafeFileHandle, out var info) &&
        (((ulong)info.FileIndexHigh << 32) | info.FileIndexLow).ToString(System.Globalization.CultureInfo.InvariantCulture) == (string)target["sourceFileId"] &&
        ReadBytes(entry, 2 * 1024 * 1024).SequenceEqual(expected), "IDENTITY_REPAIR_SOURCE_CHANGED");
      var parsed = InspectPythonInventory(file, expected, (string)target["sourceFileId"], null, interpreter, assert);
      var index = Array.FindIndex(pythonFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray(), path => string.Equals(path, file, StringComparison.OrdinalIgnoreCase));
      var identity = (JObject)parsed["entries"][index];
      ConfigurationScriptTrust.Require(ConfigurationRuntimeBridge.Uuid((string)identity["scriptId"]), "IDENTITY_REPAIR_EDIT_INVALID");
      Revalidate(); assert();
      return new JObject { ["committed"] = true, ["id"] = identity["scriptId"].DeepClone(), ["sourceId"] = identity["sourceId"].DeepClone(),
        ["relativePath"] = target["relativePath"].DeepClone(), ["sourceSha256"] = entry.Hash, ["sourceFileId"] = target["sourceFileId"].DeepClone() };
    }

    internal JObject InsertMissingPythonIdentity(string file, JObject target, JObject edit, string interpreter, Action assert) {
      ConfigurationScriptTrust.Exact(edit, "offset", "text", "newId", "newToken"); LockAncestors(file, false);
      var before = ExpectedBytes(target, 2 * 1024 * 1024);
      ConfigurationScriptTrust.Require(ConfigurationRuntimeBridge.Uuid((string)edit["newId"]) && Base62Uuid((string)edit["newToken"]) == (string)edit["newId"], "IDENTITY_REPAIR_EDIT_INVALID");
      var proof = InspectPythonInventory(file, before, (string)target["sourceFileId"], (string)edit["newToken"], interpreter, assert);
      ConfigurationScriptTrust.Require(JToken.DeepEquals(proof["edit"], edit), "IDENTITY_REPAIR_EDIT_INVALID");
      var offset = (int)edit["offset"]; var inserted = Encoding.ASCII.GetBytes((string)edit["text"]);
      ConfigurationScriptTrust.Require(offset >= 0 && offset <= before.Length && before.Length + inserted.Length <= 2 * 1024 * 1024, "IDENTITY_REPAIR_EDIT_INVALID");
      var after = before.Take(offset).Concat(inserted).Concat(before.Skip(offset)).ToArray();
      return InsertIdentityBytes(file, before, (string)target["sourceFileId"], () => new IdentityInsertion {
        Offset = offset, After = after, Receipt = new JObject { ["id"] = edit["newId"].DeepClone(), ["sourceId"] = edit["newToken"].DeepClone(),
          ["relativePath"] = target["relativePath"].DeepClone(), ["sourceFileId"] = target["sourceFileId"].DeepClone() } }, assert);
    }
  }

  internal static class PythonScriptMetadata {
    internal static JObject Parse(string interpreter, JObject input, Action assert) {
      string source;
      using (var stream = typeof(PythonScriptMetadata).Assembly.GetManifestResourceStream("fast.PythonScriptMetadataProbe.py"))
      using (var reader = new StreamReader(stream ?? throw new InvalidOperationException("Python parser unavailable"), new UTF8Encoding(false, true))) source = reader.ReadToEnd();
      var hexadecimal = BitConverter.ToString(Encoding.UTF8.GetBytes(source)).Replace("-", "");
      var start = new ProcessStartInfo(interpreter, "-I -S -B -X utf8 -c \"exec(bytes.fromhex('" + hexadecimal + "').decode('utf-8'))\"") {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        WorkingDirectory = Path.GetDirectoryName(interpreter), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
      };
      foreach (var name in start.EnvironmentVariables.Keys.Cast<string>().Where(name => name.StartsWith("FAST_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase)).ToArray()) start.EnvironmentVariables.Remove(name);
      assert(); using (var process = Process.Start(start)) {
        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        try {
          var write = process.StandardInput.WriteAsync(input.ToString(Newtonsoft.Json.Formatting.None));
          while (!write.IsCompleted) { assert(); Thread.Sleep(10); }
          write.GetAwaiter().GetResult(); process.StandardInput.Close();
          while (!process.WaitForExit(10)) assert();
          assert(); var text = output.GetAwaiter().GetResult(); errors.GetAwaiter().GetResult();
          ConfigurationScriptTrust.Require(process.ExitCode == 0 && Encoding.UTF8.GetByteCount(text) <= 4 * 1024 * 1024, "IDENTITY_REPAIR_INVENTORY_AMBIGUOUS");
          var result = ConfigurationRuntimeBridge.Parse(text, 4 * 1024 * 1024);
          ConfigurationScriptTrust.Exact(result, "entries", "edit");
          ConfigurationScriptTrust.Require(result["entries"] is JArray entries && entries.Count == ((JArray)input["entries"]).Count, "IDENTITY_REPAIR_INVENTORY_AMBIGUOUS");
          return result;
        } finally { if (!process.HasExited) { process.Kill(); process.WaitForExit(1000); } }
      }
    }
  }
}
