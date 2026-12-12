using System;
using System.IO;
using Path = System.IO.Path;

namespace fast.tools {
  internal static class PathEnvironment {
    /// <summary>Adds a normalized path to the current user's PATH unless it is already present.</summary>
    internal static void AddToUserPath(string path) {
      if (string.IsNullOrWhiteSpace(path)) return;

      string normalizedPath = Normalize(path);
      string pathOld = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? string.Empty;
      foreach (string segment in pathOld.Split(';')) {
        if (segment.Length != 0 && string.Equals(Normalize(segment), normalizedPath, StringComparison.OrdinalIgnoreCase)) return;
      }

      string separator = pathOld.Length == 0 || pathOld.EndsWith(";", StringComparison.Ordinal) ? string.Empty : ";";
      Environment.SetEnvironmentVariable("Path", pathOld + separator + normalizedPath, EnvironmentVariableTarget.User);
    }

    /// <summary>Resolves and normalizes a PATH segment for comparison.</summary>
    private static string Normalize(string path) {
      path = path.Trim();
      if (path.Length >= 2 && path[0] == '"' && path[path.Length - 1] == '"') path = path.Substring(1, path.Length - 2);
      path = Environment.ExpandEnvironmentVariables(path);

      try {
        string fullPath = Path.GetFullPath(path);
        string root = Path.GetPathRoot(fullPath);
        return fullPath.Length > root.Length ? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : fullPath;
      } catch (Exception e) when (e is ArgumentException || e is IOException || e is NotSupportedException) {
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
      }
    }
  }
}
