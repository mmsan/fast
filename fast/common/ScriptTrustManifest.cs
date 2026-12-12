using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Verifies the official package inventory with a reviewed assembly-pinned issuer, never a caller key.</summary>
  internal static class ScriptTrustManifest {
    internal const string OfficialLibraryId = "2f5a00f6-c59c-46ca-8ce7-79a477df520b";
    internal static HashSet<string> VerifiedEntries(string root) {
      var entries = new HashSet<string>(StringComparer.Ordinal);
      try {
        using (var issuer = Assembly.GetExecutingAssembly().GetManifestResourceStream("FastGoTo.ScriptTrustIssuer.xml")) {
          if (issuer == null) return new HashSet<string>(StringComparer.Ordinal); // No release issuer configured means no automatic trust.
          string key; using (var text = new StreamReader(issuer, Encoding.UTF8)) key = text.ReadToEnd();
          if (key.Length > 8192) return new HashSet<string>(StringComparer.Ordinal);
          var path = Path.Combine(root, ".fastgoto", "script-manifest.json");
          var signaturePath = Path.Combine(root, ".fastgoto", "script-manifest.sig");
          if (!File.Exists(path) || !File.Exists(signaturePath) || new FileInfo(path).Length > 2 * 1024 * 1024 || new FileInfo(signaturePath).Length > 4096) return new HashSet<string>(StringComparer.Ordinal);
          var manifest = ScriptConfigurationService.ParseObject(File.ReadAllText(path, Encoding.UTF8));
          if (manifest.Count != 3 || manifest["format"]?.Value<int>() != 1 || manifest["libraryId"]?.Value<string>() != OfficialLibraryId ||
              !(manifest["entries"] is JArray list) || list.Count > 20000) return new HashSet<string>(StringComparer.Ordinal);
          var canonicalEntries = new JArray();
          var ids = new HashSet<string>(StringComparer.Ordinal); var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
          foreach (var item in list) {
            if (!(item is JObject entry) || entry.Count != 2 || entry["id"]?.Type != JTokenType.String || entry["relativePath"]?.Type != JTokenType.String) return new HashSet<string>(StringComparer.Ordinal);
            var id = entry["id"].Value<string>(); var relative = entry["relativePath"].Value<string>();
            if (!Guid.TryParseExact(id, "D", out var uuid) || uuid == Guid.Empty || uuid.ToString("D") != id ||
                string.IsNullOrEmpty(relative) || relative.Length > 4096 || relative.IndexOf('\\') >= 0 || relative.IndexOf(':') >= 0 ||
                relative != relative.Trim() || Regex.IsMatch(relative, "[\\x00-\\x1f\\x7f<>\\\"|?*\\u2028\\u2029]") ||
                relative.StartsWith("/", StringComparison.Ordinal) || relative.Split('/').Any(p => p == "" || p == "." || p == ".." || p.EndsWith(".", StringComparison.Ordinal) || p.EndsWith(" ", StringComparison.Ordinal) || Regex.IsMatch(p, @"^(con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\.|$)", RegexOptions.IgnoreCase)) ||
                !ids.Add(id) || !paths.Add(relative) ||
                !entries.Add(id + "\n" + relative)) return new HashSet<string>(StringComparer.Ordinal);
            canonicalEntries.Add(new JObject { ["id"] = id, ["relativePath"] = relative });
          }
          canonicalEntries = new JArray(canonicalEntries.OrderBy(e => e["relativePath"].Value<string>(), StringComparer.Ordinal).ThenBy(e => e["id"].Value<string>(), StringComparer.Ordinal));
          var canonical = new JObject { ["format"] = 1, ["libraryId"] = OfficialLibraryId, ["entries"] = canonicalEntries }.ToString(Formatting.None) + "\n";
          if (!File.ReadAllBytes(path).SequenceEqual(new UTF8Encoding(false).GetBytes(canonical))) return new HashSet<string>(StringComparer.Ordinal);
          var signatureText = File.ReadAllText(signaturePath, Encoding.ASCII);
          var signature = Convert.FromBase64String(signatureText);
          if (Convert.ToBase64String(signature) != signatureText) return new HashSet<string>(StringComparer.Ordinal);
          using (var rsa = new RSACryptoServiceProvider()) {
            rsa.PersistKeyInCsp = false; rsa.FromXmlString(key);
            if (rsa.KeySize < 2048 || !rsa.PublicOnly || !rsa.VerifyData(Encoding.UTF8.GetBytes(canonical), CryptoConfig.MapNameToOID("SHA256"), signature)) entries.Clear();
          }
        }
      } catch { entries.Clear(); }
      return entries;
    }
  }
}
