using System;
using System.IO;
using FastBroker;
using Microsoft.Win32;
using fast;

namespace fast.sys {
  internal static class AutoRun {
    /// <summary>Indicates whether startup registry writes are allowed in the current runtime mode.</summary>
    internal static bool CanWriteInCurrentMode => true;

    /// <summary>Sets or removes the current-user startup registration.</summary>
    internal static void Set(string fileName, bool isAutoRun, bool preserveExisting = false) {
      var name = Path.GetFileNameWithoutExtension(fileName);
      var isFastGoTo = name.Equals("FastGoTo", StringComparison.OrdinalIgnoreCase);
      var canReplaceProfileEntry = isFastGoTo && App.IsAuthenticatedFullAdministratorInstallation &&
        string.Equals(fileName, Path.Combine(InstallationScope.MachineRoot, "FastGoTo.exe"), StringComparison.OrdinalIgnoreCase);
      const string runPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
      using (var key = isAutoRun ? Registry.CurrentUser.CreateSubKey(runPath) : Registry.CurrentUser.OpenSubKey(runPath, true)) {
        if (key == null) { if (isAutoRun) throw new InvalidOperationException("Startup registration unavailable."); return; }
        var value = StartupCommand(fileName);
        var existingValue = key.GetValue(name);
        var existing = existingValue as string;
        var owned = IsStartupCommand(existing, fileName);
        var legacyValue = isFastGoTo ? key.GetValue("fast") : null;
        var legacyOwned = IsStartupCommand(legacyValue as string, Path.Combine(Path.GetDirectoryName(fileName), "fast.exe"));
        var profileEntry = canReplaceProfileEntry && IsProfileStartupCommand(existing, "FastGoTo.exe");
        var legacyProfileEntry = canReplaceProfileEntry && IsProfileStartupCommand(legacyValue as string, "fast.exe");
        var switching = isAutoRun && isFastGoTo && !preserveExisting;
        var replaceEntry = profileEntry || switching && IsFastGoToStartupCommand(existing, "FastGoTo.exe");
        var replaceLegacy = legacyProfileEntry || switching && IsFastGoToStartupCommand(legacyValue as string, "fast.exe");
        var blocked = existingValue != null ? !owned && !replaceEntry : legacyValue != null && !legacyOwned && !replaceLegacy;
        if (isAutoRun && blocked) {
          Log.log.Info("AUTORUN stage=repair code=other-installation value=" + (existingValue != null ? "current" : "legacy"));
          if (preserveExisting) return;
          throw new InvalidOperationException("Startup registration belongs to another installation.");
        }
        if (isAutoRun) { if (!string.Equals(existing, value, StringComparison.OrdinalIgnoreCase)) key.SetValue(name, value); }
        else if (owned) key.DeleteValue(name, false);
        // Write the replacement first so a failed migration preserves the previous startup entry.
        if (legacyOwned || isAutoRun && replaceLegacy) key.DeleteValue("fast", false);
        if (isAutoRun && (replaceEntry || replaceLegacy)) Log.log.Info("AUTORUN stage=register code=fastgoto-installation-switched");
      }
    }

    /// <summary>Recognizes only the fixed installation paths owned by the signed-in Windows profile.</summary>
    private static bool IsProfileStartupCommand(string command, string executable) {
      return IsStartupCommand(command, Path.Combine(InstallationScope.CurrentUserRoot, executable)) ||
        IsStartupCommand(command, Path.Combine(InstallationScope.LegacyCurrentUserRoot, executable)) ||
        IsStartupCommand(command, Path.Combine(InstallationScope.SystemCurrentUserRoot, executable));
    }

    /// <summary>Recognizes FastGoTo's own command shape during an explicit startup switch.</summary>
    private static bool IsFastGoToStartupCommand(string command, string executable) {
      const string argument = " -autorun";
      command = command?.Trim();
      if (command == null || !command.EndsWith(argument, StringComparison.OrdinalIgnoreCase)) return false;
      var path = command.Substring(0, command.Length - argument.Length);
      if (path.Length > 1 && path[0] == '"' && path[path.Length - 1] == '"')
        path = path.Substring(1, path.Length - 2);
      return path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
        path.IndexOfAny(Path.GetInvalidPathChars()) < 0 &&
        string.Equals(Path.GetFileName(path), executable, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Matches a startup entry for one executable with the fixed logon argument.</summary>
    private static bool IsStartupCommand(string command, string fileName) {
      command = command?.Trim();
      return string.Equals(command, StartupCommand(fileName), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(command, fileName + " -autorun", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Quotes the exact executable Windows should launch at sign-in.</summary>
    private static string StartupCommand(string fileName) {
      return "\"" + fileName + "\" -autorun";
    }
  }
}
