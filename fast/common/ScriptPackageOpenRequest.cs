using System;
using System.IO;
using System.Linq;

namespace fast {
  /// <summary>Recognizes one static package-open request without reading or executing its contents.</summary>
  internal static class ScriptPackageOpenRequest {
    internal const string Switch = "--install-script-package";
    internal const int MaximumPathCharacters = 32767;

    internal enum Kind { NotPackage, Package, Invalid }

    /// <summary>Keeps malformed package attempts out of the legacy command/DefaultOpen route.</summary>
    internal static Kind Parse(string[] arguments, out string packagePath) {
      packagePath = null;
      if (arguments == null || arguments.Length == 0) return Kind.NotPackage;
      var explicitRequest = arguments.Any(argument => argument != null &&
        (string.Equals(argument, Switch, StringComparison.OrdinalIgnoreCase) ||
         argument.StartsWith(Switch + "=", StringComparison.OrdinalIgnoreCase)));
      if (explicitRequest) {
        if (arguments.Length != 2 || !string.Equals(arguments[0], Switch, StringComparison.Ordinal))
          return Kind.Invalid;
        return TryNormalizePath(arguments[1], false, out packagePath) ? Kind.Package : Kind.Invalid;
      }
      if (!arguments.Any(LooksLikePackage)) return Kind.NotPackage;
      return arguments.Length == 1 && TryNormalizePath(arguments[0], false, out packagePath)
        ? Kind.Package : Kind.Invalid;
    }

    private static bool LooksLikePackage(string argument) {
      return argument != null && argument.TrimEnd().EndsWith(".fast", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Accepts local drive paths only; no URL, UNC, device path, ADS, wildcard or control characters.</summary>
    internal static bool TryNormalizePath(string value, bool requireAbsolute, out string normalized) {
      normalized = null;
      if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumPathCharacters ||
          value.Any(character => char.IsControl(character) || "\"<>|*?".IndexOf(character) >= 0) ||
          !value.EndsWith(".fast", StringComparison.OrdinalIgnoreCase)) return false;
      var local = value.Replace('/', '\\');
      if (local.StartsWith("\\", StringComparison.Ordinal) ||
          (local.Length > 1 && local[1] == ':' &&
           (local.Length < 3 || !IsDriveLetter(local[0]) || local[2] != '\\'))) return false;
      if (requireAbsolute && !IsAbsoluteDrivePath(local)) return false;
      if (local.IndexOf(':', IsAbsoluteDrivePath(local) ? 2 : 0) >= 0) return false;
      foreach (var component in local.Split('\\')) {
        if (component.Length == 0 || component == "." || component == ".." || component.EndsWith(":")) continue;
        if (component.Length > 255 || component.EndsWith(" ") || component.EndsWith(".")) return false;
        var stem = component.Split('.')[0].ToUpperInvariant();
        if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" ||
            stem == "CONIN$" || stem == "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
             (stem[3] >= '0' && stem[3] <= '9' || stem[3] == '¹' || stem[3] == '²' || stem[3] == '³'))) return false;
      }
      try {
        var fullPath = Path.GetFullPath(local);
        if (!IsAbsoluteDrivePath(fullPath) || fullPath.Length > MaximumPathCharacters ||
            !string.Equals(Path.GetExtension(fullPath), ".fast", StringComparison.OrdinalIgnoreCase)) return false;
        normalized = fullPath;
        return true;
      } catch (ArgumentException) { return false; }
      catch (NotSupportedException) { return false; }
      catch (PathTooLongException) { return false; }
      catch (System.Security.SecurityException) { return false; }
    }

    private static bool IsDriveLetter(char character) {
      return character >= 'A' && character <= 'Z' || character >= 'a' && character <= 'z';
    }

    private static bool IsAbsoluteDrivePath(string value) {
      return value.Length >= 3 && IsDriveLetter(value[0]) && value[1] == ':' && value[2] == '\\';
    }
  }
}
