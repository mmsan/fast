using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace fast.loader {
  internal static class LoaderFileIdentity {
    internal static string CanonicalPath(string path) {
      return Path.GetFullPath(path);
    }

    internal static bool SameFile(string left, string right) {
      return !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
        string.Equals(CanonicalPath(left), CanonicalPath(right), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Identical Python contents in different files retain their own execution binding.</summary>
    internal static string PythonCacheKey(string assembly, string path, string contentHash) {
      var identity = "python-path-v2\0" + assembly + "\0" + CanonicalPath(path).ToUpperInvariant() + "\0" + contentHash;
      using (var hash = SHA256.Create()) {
        return "python-path-v2-" + BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "");
      }
    }
  }
}
