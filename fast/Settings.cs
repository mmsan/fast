using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using fast.loader;
using fast.sys;

namespace fast {
  /// <summary>Compatibility facade for runtime settings consumers.</summary>
  static class Settings {
    private static readonly HashSet<string> PendingReloads = new HashSet<string>();
    private static readonly object CommandRefreshSync = new object();
    private static readonly object RuntimeLocaleSync = new object();
    internal static event Action<bool> LocalizedCommandsRefreshed;
    private static readonly HashSet<string> PendingRestart = new HashSet<string>();
    private static readonly Dictionary<string, string> BuiltInRegexp = new Dictionary<string, string>(F.regexpMap);
    private static SettingsModel runtimeModel;
    private static volatile bool taskbarControlEnabled;
    private static SettingsModel Model => runtimeModel ?? SettingsService.Snapshot();
    public static string Locale => I18n.NormalizeLocale(Model.Locale);
    public static string Theme => Model.Theme;
    public static Dictionary<string, string> DarkColors => Model.DarkColors;
    public static Dictionary<string, string> LightColors => Model.LightColors;
    public static string Font => Model.Font;
    public static string CodeFont => Model.CodeFont;
    public static bool IsQuiet => Model.IsQuiet;
    public static bool EnableRest => Model.EnableRest;
    public static bool EnableCtrlSpace => Model.EnableCtrlSpace;
    public static bool EnableFJShortcuts => Model.EnableFJShortcuts;
    public static bool EnableShiftTapShortcuts => Model.EnableShiftTapShortcuts;
    public static bool EnableShiftF13Shortcuts => Model.EnableShiftF13Shortcuts;
    public static string EditerPath => Model.EditerPath;
    public static bool IsAutoRun => Model.IsAutoRun;
    public static bool TaskbarControlEnabled => taskbarControlEnabled;
    public static List<string> AutoCloseWindowNames => Model.AutoCloseWindow.Title.ToList();
    public static List<string> AutoCloseWindowClassNames => Model.AutoCloseWindow.ClassName.ToList();
    public static List<string> AutoCloseProcessNames => Model.AutoCloseWindow.ProcessName.ToList();
    public static List<string> AutoCloseWindowLaterNames => Model.AutoCloseWindowLater.ToList();
    public static List<string> AutoCloseProcessAfterATime => Model.AutoCloseProcess.ToList();
    public static List<string> AutoCloseProcessLostFocus => Model.AutoCloseProcessLostFocus.ToList();
    public static List<string> withoutBackupPointProcess => Model.WithoutBackupPointProcess.ToList();
    public static List<string> SearchPath => Model.Search.Path.ToList();
    public static List<string> SearchPathRoot => Model.Search.PathRoot.ToList();
    public static Dictionary<string, string> DefaultRegexp => new Dictionary<string, string>(Model.DefaultRegexp);
    public static List<List<string>> Synonym => Model.Synonym.Select(group => group.ToList()).ToList();
    public static string NodeProjectRoot => string.IsNullOrWhiteSpace(Model.Project.Nodejs) ? App.GetDefaultNodeProjectRoot(App.appPath, App.writableRoot) : Model.Project.Nodejs;
    public static string NodeProjectName => string.IsNullOrWhiteSpace(NodeProjectRoot) ? "" : new DirectoryInfo(NodeProjectRoot).Name;
    /// <summary>Identifies a default project using the split application-local runtime, in either installation mode.</summary>
    public static bool IsBundledNodeProject => string.IsNullOrWhiteSpace(Model.Project.Nodejs) &&
      File.Exists(Path.Combine(App.appPath, "fastjs-runtime", "fast.js")) && !string.IsNullOrWhiteSpace(NodeProjectRoot);
    /// <summary>Retains the configured package path only for denying aliases and preserving startup acknowledgements.</summary>
    internal static string NodeRuntimePackageRoot => string.IsNullOrWhiteSpace(NodeProjectRoot) ? "" :
      IsBundledNodeProject ? Path.Combine(App.appPath, "fastjs-runtime") :
      Path.Combine(NodeProjectRoot, "node_modules", "fastjs-runtime");
    /// <summary>Uses the same physical runtime root as Node's package resolver for linked developer dependencies.</summary>
    public static string NodeRuntimeProjectRoot {
      get {
        var root = NodeRuntimePackageRoot;
        if (string.IsNullOrWhiteSpace(root)) return "";
        return Directory.Exists(root) ? ScriptConfigurationService.PhysicalPath(root) : root;
      }
    }
    /// <summary>Uses the packaged absolute interpreter for default portable and installed services; configured projects retain their existing interpreter selection.</summary>
    internal static bool UsesBundledNodeExecutable => string.IsNullOrWhiteSpace(Model.Project.Nodejs);
    public static string NodeExecutablePath => UsesBundledNodeExecutable ? Path.Combine(App.appPath, "runtimes", "node-win-x64", "node.exe") :
      "node.exe";
    public static string NodeRuntimeProjectName => string.IsNullOrWhiteSpace(NodeRuntimeProjectRoot) ? "" : new DirectoryInfo(NodeRuntimeProjectRoot).Name;
    public static IEnumerable<string> NodeProjectRoots => new[] { NodeRuntimeProjectRoot, NodeProjectRoot }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
    public static string PythonProjectRoot => string.IsNullOrWhiteSpace(Model.Project.Python) ? Path.Combine(App.appPath, "fastpy") : Model.Project.Python;
    public static string BatchCommandRoot { get { var path = Model.Project.Bat; return string.IsNullOrWhiteSpace(path) ? Path.Combine(App.writableRoot, "bat") : path; } }
    public static string HexoNote => Model.Project.HexoNote;
    public static string HexoNoteLocalBaseUrl => Model.Project.HexoNoteLocalBaseUrl;
    public static string HexoNoteBaseUrl => Model.Project.HexoNoteBaseUrl;
    public static string NotePath => string.IsNullOrWhiteSpace(Model.Project.Note)
      ? Path.Combine(App.writableRoot, "fast-notes") : Model.Project.Note;
    public static string EyeshieldImageDir => null;

    /// <summary>Returns the configured application or runtime Node project name for a file.</summary>
    public static string GetNodeProjectName(string file) {
      if (!string.IsNullOrWhiteSpace(file)) {
        var path = file.Replace('/', '\\');
        var runtimeRoot = NodeRuntimeProjectRoot.TrimEnd('\\');
        if (!string.IsNullOrWhiteSpace(runtimeRoot) && path.StartsWith(runtimeRoot + "\\", StringComparison.OrdinalIgnoreCase)) return NodeRuntimeProjectName;
      }
      return NodeProjectName;
    }

    /// <summary>Checks whether a title names a configured Node project.</summary>
    public static bool IsNodeProjectTitle(string title) {
      return !string.IsNullOrWhiteSpace(title) && new[] { NodeRuntimeProjectName, NodeProjectName }
        .Where(name => !string.IsNullOrWhiteSpace(name)).Any(name => title.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Enumerates existing directories under both Node projects.</summary>
    public static IEnumerable<DirectoryInfo> GetNodeProjectDirectories(string relativePath) {
      return NodeProjectRoots.Select(root => new DirectoryInfo(Path.Combine(root, relativePath))).Where(value => value.Exists);
    }

    /// <summary>Activates a committed snapshot and reports failed reloads.</summary>
    internal static List<string> Activate(SettingsModel old, SettingsModel next) {
      var failures = new List<string>();
      var previousRuntime = runtimeModel ?? old;
      PendingRestart.Clear();
      if (previousRuntime.Project.Nodejs != next.Project.Nodejs) PendingRestart.Add("nodejs_restart");
      if (previousRuntime.Project.Python != next.Project.Python) PendingRestart.Add("python_restart");
      var active = next.Clone();
      if (PendingRestart.Contains("nodejs_restart")) active.Project.Nodejs = previousRuntime.Project.Nodejs;
      if (PendingRestart.Contains("python_restart")) active.Project.Python = previousRuntime.Project.Python;
      runtimeModel = active;
      var localeChanged = old.Locale != next.Locale;
      if (old.EnableRest != next.EnableRest) TaskThread.resetWatch();
      if (old.AutoHideTaskbar != next.AutoHideTaskbar || next.AutoHideTaskbar && !taskbarControlEnabled)
        try { ConfigureTaskbar(next.AutoHideTaskbar); } catch { failures.Add("taskbar"); }
      // Unchanged resources can reflow the command window into a synchronous Core layout call during index warmup.
      if (old.Theme != next.Theme || !SameEntries(old.DarkColors, next.DarkColors) ||
          !SameEntries(old.LightColors, next.LightColors))
        try { ThemeManager.Apply(next.Theme); } catch { failures.Add("theme"); }
      else if (localeChanged) ConfigurationRuntimeEffects.ThemeChanged(ThemeManager.Current);
      if (localeChanged || old.Font != next.Font || old.CodeFont != next.CodeFont)
        try { FontManager.Apply(next.Font, next.CodeFont); } catch { failures.Add("font"); }
      try { ApplyRuntime(active); } catch { failures.Add("runtime"); }
      if (localeChanged) Task.Run(() => {
        // Slow command discovery must not delay the runtime's current UI language.
        lock (RuntimeLocaleSync) {
          if (Js.isJsServerStart) Js.PublishHandshake();
          if (Python.isPyServerStart) Python.PublishHandshake();
        }
      });
      var regexpChanged = !SameEntries(old.DefaultRegexp, next.DefaultRegexp);
      var pathsChanged = !old.Search.Path.SequenceEqual(next.Search.Path) ||
        !old.Search.PathRoot.SequenceEqual(next.Search.PathRoot);
      if (regexpChanged || (pathsChanged && (localeChanged || PendingReloads.Contains("localized_commands"))) ||
          PendingReloads.Contains("commands")) {
        Reload("commands", true, CmdBeanHandler.RefreshCmds, failures);
        if (!PendingReloads.Contains("commands")) PendingReloads.Remove("localized_commands");
      } else if (localeChanged || PendingReloads.Contains("localized_commands")) {
        RefreshLocalizedCommandsAsync();
      } else if (pathsChanged) {
        CmdBeanHandler.RefreshSearchPathsAsync();
      }
      try {
        F.RunUI(() => {
          var ctrlSpaceReady = App.mainWindow.UpdateCtrlSpaceHotkey(next.EnableCtrlSpace);
          var shiftF13Ready = App.mainWindow.UpdateShiftF13Hotkey(next.EnableShiftF13Shortcuts);
          if (!ctrlSpaceReady || !shiftF13Ready)
            throw new InvalidOperationException("HotkeyUnavailable");
        });
      } catch { failures.Add("runtime"); }
      try { Sound.Init(); } catch { failures.Add("sound"); }
      Reload("hexo_notes", old.Project.HexoNote != next.Project.HexoNote, Notes.Refresh, failures);
      Reload("notes", old.Project.Note != next.Project.Note, () => {
        TaskThread.WatchShortcutDirectory();
        F.RunUI(Shortcut.ReloadCurrentProcess);
        Note.Init();
        Link.Init();
        Clip.Init();
      }, failures);
      Reload("batch", old.Project.Bat != next.Project.Bat, Bat.Refresh, failures);
      if (old.IsAutoRun != next.IsAutoRun)
        try { SetAutoRun(Process.GetCurrentProcess().MainModule.FileName, next.IsAutoRun); }
        catch (Exception error) {
          Log.log.Warn($"AUTORUN stage=apply code={error.GetType().Name} hresult=0x{error.HResult:X8}");
          failures.Add("autorun");
        }
      failures.AddRange(PendingRestart);
      return failures;
    }

    /// <summary>Rebuilds localized commands off the UI thread and retries failures on later saves.</summary>
    private static void RefreshLocalizedCommandsAsync() {
      F.Debounce(150, () => Task.Run(() => {
        try {
          lock (CommandRefreshSync) CmdBeanHandler.RefreshLocalizedCmds();
          F.RunUIAsync(() => {
            PendingReloads.Remove("localized_commands");
            LocalizedCommandsRefreshed?.Invoke(true);
          });
        } catch (Exception error) {
          Log.ErrorOnlyLog(error);
          F.RunUIAsync(() => {
            PendingReloads.Add("localized_commands");
            LocalizedCommandsRefreshed?.Invoke(false);
          });
        }
      }));
    }

    /// <summary>Retries failed cache reloads without rolling back committed settings.</summary>
    private static void Reload(string name, bool changed, Action action, List<string> failures) {
      if (!changed && !PendingReloads.Contains(name)) return;
      try {
        action();
        PendingReloads.Remove(name);
      } catch {
        PendingReloads.Add(name);
        failures.Add(name);
      }
    }

    /// <summary>Refreshes live settings and synonym caches from the active model.</summary>
    internal static void ApplyRuntime(SettingsModel value) {
      App.setting = new Setting { isQuiet = value.IsQuiet, editerPath = value.EditerPath };
      if (GlobalHook.isFromShiftF13lastUDLR ? !value.EnableShiftF13Shortcuts : !value.EnableShiftTapShortcuts) {
        GlobalHook.isFromShiftF13lastUDLR = false;
        GlobalHook.lastOnlyShiftTime = GlobalHook.lastContinueOnlyShiftTime = DateTime.MinValue;
        if (GlobalHook.lastUDLRTime != DateTime.MinValue) GlobalHook.lastUDLRTime = DateTime.MinValue;
      }
      var synonyms = new Dictionary<string, List<string>>();
      foreach (var group in value.Synonym) {
        var words = group.ToList();
        foreach (var word in group) synonyms[word] = words;
      }
      F.synonym = synonyms;
      var regexp = new Dictionary<string, string>(BuiltInRegexp);
      foreach (var pair in value.DefaultRegexp) regexp[pair.Key] = pair.Value;
      F.regexpMap = regexp;
    }

    /// <summary>Compares configured maps without treating insertion order as a settings change.</summary>
    private static bool SameEntries(Dictionary<string, string> left, Dictionary<string, string> right) {
      return left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && value == pair.Value);
    }

    /// <summary>Refreshes live settings and restores a missing enabled startup registration.</summary>
    public static void Refresh() {
      ApplyRuntime(Model);
      if (Model.AutoHideTaskbar)
        try { ConfigureTaskbar(true); } catch (Exception error) { Log.Error(error); }
      if (IsAutoRun) {
        try { SetAutoRun(Process.GetCurrentProcess().MainModule.FileName, true, true); }
        catch (Exception error) { Log.Error(error); }
      }
      SettingsService.CompleteStartupActivation();
    }

    /// <summary>Applies the Windows setting before enabling main-window taskbar control.</summary>
    private static void ConfigureTaskbar(bool enabled) {
      F.RunUI(() => {
        if (!enabled) {
          taskbarControlEnabled = false;
          fast.utils.WindowHelper.ShowTask();
        }
        if (!fast.utils.WindowHelper.SetTaskbarAutoHide(enabled)) {
          taskbarControlEnabled = false;
          fast.utils.WindowHelper.ShowTask();
          throw new InvalidOperationException("Taskbar auto-hide could not be changed.");
        }
        if (enabled) {
          taskbarControlEnabled = true;
          if (App.mainWindow != null && App.mainWindow.Visibility == System.Windows.Visibility.Visible)
            fast.utils.WindowHelper.ShowTask();
          else fast.utils.WindowHelper.HideTask();
        }
      });
    }

    /// <summary>Sets or removes the current-user startup registration.</summary>
    public static void SetAutoRun(string fileName, bool isAutoRun) {
      AutoRun.Set(fileName, isAutoRun);
    }

    /// <summary>Repairs only this installation's startup value unless the user explicitly changes the setting.</summary>
    private static void SetAutoRun(string fileName, bool isAutoRun, bool preserveExisting) {
      AutoRun.Set(fileName, isAutoRun, preserveExisting);
    }
  }
}
