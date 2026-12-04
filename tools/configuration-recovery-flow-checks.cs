using System;
using System.Collections.Generic;
using System.Threading.Tasks;

public static class RecoveryChecks {
  public static readonly List<string> events = new List<string>();
  public static bool needs, passwordConfigured, recovered, remains, chooseFresh, backupFails, candidate;
  public static int backups;
  /// <summary>Supports the Reset recovery flow check.</summary>
  public static void Reset() {
    events.Clear(); needs = passwordConfigured = recovered = remains = chooseFresh = backupFails = candidate = false; backups = 0;
  }
  /// <summary>Supports the Record recovery flow check.</summary>
  public static void Record(string value) {
    lock (events) events.Add(value);
  }
  /// <summary>Supports the Check recovery flow check.</summary>
  public static void Check(bool condition, string message) {
    if (!condition) throw new Exception(message + ": " + string.Join(",", events));
  }
  /// <summary>Supports the Run recovery flow check.</summary>
  public static void Run() {
    Reset(); Check(Effects.RecoverConfigurationVaultBeforeOpen(), "healthy"); Check(events.Count == 1 && events[0] == "inspect", "healthy effects");
    Reset(); needs = passwordConfigured = recovered = true; Check(Effects.RecoverConfigurationVaultBeforeOpen(), "recovery"); Check(string.Join(",", events) == "inspect,backup1,password,recover,inspect", "backup before password and no reset");
    Reset(); needs = passwordConfigured = true; Check(!Effects.RecoverConfigurationVaultBeforeOpen(), "cancel and decline"); Check(string.Join(",", events) == "inspect,backup1,password,confirm", "cancel preserves data");
    Reset(); needs = passwordConfigured = backupFails = true; try { Effects.RecoverConfigurationVaultBeforeOpen(); throw new Exception("backup failure ignored"); } catch (InvalidOperationException) { } Check(string.Join(",", events) == "inspect,backup1", "backup failure stops prompts");
    Reset(); needs = chooseFresh = candidate = true; Check(Effects.RecoverConfigurationVaultBeforeOpen(), "fresh"); System.Threading.SpinWait.SpinUntil(() => { lock(events) return events.Contains("open"); }, 2000); Check(string.Join(",", events) == "inspect,backup1,confirm,fresh:backup1,invalidate,prepare,discover,open", "fresh commit precedes open");
    Reset(); needs = passwordConfigured = recovered = remains = chooseFresh = true; Check(Effects.RecoverConfigurationVaultBeforeOpen(), "remaining damage"); Check(string.Join(",", events) == "inspect,backup1,password,recover,inspect,backup2,confirm,fresh:backup2,invalidate,prepare,discover", "fresh uses second backup");
    Console.WriteLine("Configuration recovery flow checks passed.");
  }
}
public static class Effects {
  /* ACTUAL METHOD */
  /// <summary>Supports the Open recovery flow check.</summary>
  public static bool Open() {
    RecoveryChecks.Check(freshConfigurationPending, "pending before open"); RecoveryChecks.Record("open"); return true;
  }
}
public static class CredentialVault {
  /// <summary>Supports the ScriptConfigurationNeedsRecovery recovery flow check.</summary>
  public static bool ScriptConfigurationNeedsRecovery() {
    RecoveryChecks.Record("inspect"); return RecoveryChecks.needs;
  }
  /// <summary>Supports the BackupScriptConfigurationForRecovery recovery flow check.</summary>
  public static string BackupScriptConfigurationForRecovery() {
    var b = "backup" + ++RecoveryChecks.backups; RecoveryChecks.Record(b); if (RecoveryChecks.backupFails) throw new InvalidOperationException(); return b;
  }
  /// <summary>Supports the InspectRecoveryPasswordConfigured recovery flow check.</summary>
  public static bool? InspectRecoveryPasswordConfigured() {
    return RecoveryChecks.passwordConfigured;
  }
  /// <summary>Supports the RecoverScriptConfiguration recovery flow check.</summary>
  public static void RecoverScriptConfiguration(string password) {
    RecoveryChecks.Record("recover"); RecoveryChecks.needs = RecoveryChecks.remains;
  }
  /// <summary>Supports the InspectConfigurationBackupCustody recovery flow check.</summary>
  public static string InspectConfigurationBackupCustody() {
    return "ready";
  }
  /// <summary>Supports the UnlockConfigurationBackup recovery flow check.</summary>
  public static void UnlockConfigurationBackup(string password, Action callback) {
    RecoveryChecks.Record("unlock");
  }
  /// <summary>Supports the StartFreshScriptConfiguration recovery flow check.</summary>
  public static string StartFreshScriptConfiguration(string backup) {
    RecoveryChecks.Record("fresh:" + backup); return backup;
  }
}
public static class F {
  /// <summary>Supports the RunUI recovery flow check.</summary>
  public static void RunUI(Action action) {
    action();
  }
}
namespace fast.tools {
  public static class RecoveryPasswordDialog {
    /// <summary>Supports the ShowBackupRecovery recovery flow check.</summary>
    public static bool ShowBackupRecovery(object owner, Action<string> callback, System.Threading.CancellationToken token) {
      RecoveryChecks.Record("password"); if (RecoveryChecks.recovered) callback("test-only"); return RecoveryChecks.recovered;
    }
  }
}
namespace System.Windows {
  public enum MessageBoxButton { YesNo } public enum MessageBoxImage { Warning } public enum MessageBoxResult { No, Yes }
  public static class MessageBox {
    /// <summary>Supports the Show recovery flow check.</summary>
    public static MessageBoxResult Show(string message, string title, MessageBoxButton button, MessageBoxImage image, MessageBoxResult defaultResult) {
      RecoveryChecks.Record("confirm"); return RecoveryChecks.chooseFresh ? MessageBoxResult.Yes : MessageBoxResult.No;
    }
  }
}
public static class I18n {
  /// <summary>Supports the T recovery flow check.</summary>
  public static string T(string value) {
    return value;
  }
  /// <summary>Supports the TLong recovery flow check.</summary>
  public static string TLong(Dictionary<string, string> values) {
    return values["en"];
  }
}
public static class ConfigurationRuntimeBridge {
  /// <summary>Supports the InvalidateRecoveredConfiguration recovery flow check.</summary>
  public static void InvalidateRecoveredConfiguration() {
    RecoveryChecks.Record("invalidate");
  }
  /// <summary>Supports the DiscoverNativeRecoveryBackup recovery flow check.</summary>
  public static bool DiscoverNativeRecoveryBackup(bool fresh) {
    RecoveryChecks.Check(fresh, "fresh flag"); RecoveryChecks.Record("discover"); return RecoveryChecks.candidate;
  }
}
public static class ScriptConfigurationService {
  /// <summary>Supports the PrepareBindings recovery flow check.</summary>
  public static void PrepareBindings() {
    RecoveryChecks.Record("prepare");
  }
}
public static class Log {
  /// <summary>Supports the Info recovery flow check.</summary>
  public static void Info(string text, string category) {
  }
}

