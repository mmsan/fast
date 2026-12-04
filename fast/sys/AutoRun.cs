using System;
using System.IO;
using Microsoft.Win32;
using fast;

namespace fast.sys {
  internal static class AutoRun {
    /// <summary>Indicates whether startup registry writes are allowed in the current runtime mode.</summary>
    internal static bool CanWriteInCurrentMode => true;

    /// <summary>Sets or removes the current-user startup registration.</summary>
    internal static void Set(string fileName, bool isAutoRun, bool preserveExisting = false) {
      var name = Path.GetFileNameWithoutExtension(fileName);
      const string runPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
      using (var key = isAutoRun ? Registry.CurrentUser.CreateSubKey(runPath) : Registry.CurrentUser.OpenSubKey(runPath, true)) {
        if (key == null) { if (isAutoRun) throw new InvalidOperationException("Startup registration unavailable."); return; }
        var value = "\"" + fileName + "\" -autorun";
        var existingValue = key.GetValue(name);
        var existing = existingValue as string;
        var owned = string.Equals(existing?.Replace("\"", "").Trim(), value.Replace("\"", ""), StringComparison.OrdinalIgnoreCase);
        var legacyValue = name.Equals("FastGoTo", StringComparison.OrdinalIgnoreCase) ? key.GetValue("fast") : null;
        var legacyCommand = Path.Combine(Path.GetDirectoryName(fileName), "fast.exe") + " -autorun";
        var legacyOwned = legacyValue is string legacy &&
          string.Equals(legacy.Replace("\"", "").Trim(), legacyCommand, StringComparison.OrdinalIgnoreCase);
        if (isAutoRun && (existingValue != null && !owned ||
            existingValue == null && legacyValue != null && !legacyOwned)) {
          Log.log.Info("AUTORUN stage=repair code=other-installation");
          if (preserveExisting) return;
          throw new InvalidOperationException("Startup registration belongs to another installation.");
        }
        if (isAutoRun) { if (!string.Equals(existing, value, StringComparison.OrdinalIgnoreCase)) key.SetValue(name, value); }
        else if (owned) key.DeleteValue(name, false);
        // Write the replacement first so a failed migration preserves the previous startup entry.
        if (legacyOwned) key.DeleteValue("fast", false);
      }
    }
  }
}
