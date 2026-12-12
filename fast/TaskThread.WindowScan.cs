using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using fast.loader;

namespace fast {
  public static partial class TaskThread {
    private static readonly WindowScanTracker windowScan = new WindowScanTracker();
    private static readonly object windowScanOwner = new object();
    private static readonly System.Diagnostics.Stopwatch windowScanPump = System.Diagnostics.Stopwatch.StartNew();
    private static long lastWindowScanPump, retryWindowScanAfter;
    private static volatile bool pendingWindowPublication;
    private static long windowPublicationSequence;
    // UI-owned: remember windows removed by events until the same maintenance generations
    // that the previous full-scan implementation would have retained for isNew checks.
    private static Dictionary<IntPtr, WindowInfo> windowIntervalWindows = new Dictionary<IntPtr, WindowInfo>();
    private static Dictionary<IntPtr, WindowScanTracker.Observation> ruleExclusions =
      new Dictionary<IntPtr, WindowScanTracker.Observation>();

    /// <summary>Resolve project directories once per scan publication, never once per window.</summary>
    private static string[] CaptureEditorProjectNames() {
      var runtimeRoot = Settings.NodeRuntimeProjectRoot;
      var projectRoot = Settings.NodeProjectRoot;
      return new[] { runtimeRoot, projectRoot }.Where(root => !string.IsNullOrWhiteSpace(root))
        .Select(root => new DirectoryInfo(root).Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Native probes are serialized; command selection only queues changes.</summary>
    private static void PumpWindowChanges(bool maintenance = false, bool force = false, bool refreshCommands = true) {
      var now = windowScanPump.ElapsedMilliseconds;
      if (!force && (now < retryWindowScanAfter || !maintenance && now - lastWindowScanPump < 500)) return;
      bool selecting = false;
      F.RunUI(() => selecting = App.mainWindow.IsActive);
      if (!force && selecting) return;
      List<KeyValuePair<IntPtr, WindowScanTracker.Observation>> observations;
      Dictionary<IntPtr, WindowScanTracker.Observation> exclusions;
      long generation;
      lock (windowScanOwner) {
        lastWindowScanPump = now;
        try {
          pendingWindowPublication |= windowScan.Refresh(App.mainWindow.Hwnd, maintenance, force);
        } catch {
          // A persistent native failure must not create a busy exception/retry loop in ThreadDo.
          retryWindowScanAfter = now + 10000;
          if (force) throw;
          return;
        }
        if (!pendingWindowPublication && !maintenance && !force) return;
        observations = windowScan.SourceObservations().ToList();
        exclusions = new Dictionary<IntPtr, WindowScanTracker.Observation>(ruleExclusions);
        generation = System.Threading.Interlocked.Increment(ref windowPublicationSequence);
      }
      // Never hold the scan gate across a subscriber, close effect or dispatcher call. Subscribers
      // can synchronously invoke UI code, including the existing public full-scan APIs.
      var names = CaptureEditorProjectNames();
      var next = new Dictionary<IntPtr, WindowInfo>();
      var managedWindows = new Dictionary<IntPtr, KeyValuePair<string, string>>();
      var idea = IntPtr.Zero;
      var code = IntPtr.Zero;
      var pythonOpen = false;
      foreach (var entry in observations) {
        if (generation != System.Threading.Interlocked.Read(ref windowPublicationSequence)) return;
        var window = entry.Value;
        if (window.Title == "Program Manager" || window.Title == "Windows Shell Experience 主机") continue;
        // Retain source-window multiplicity and subscriber order as well as the old ten-second cadence.
        if (maintenance || force) {
          if (ShouldCloseWindow(window.Title, window.ClassName, out var excluded)) {
            exclusions[window.Handle] = window;
            // Cached titles must never authorize closing an unrelated replacement HWND.
            if (WindowScanTracker.IsCurrent(window)) CloseWindow(window.Handle);
            else windowScan.Mark(window.Handle);
            continue;
          }
          exclusions.Remove(window.Handle);
          if (excluded) continue;
        } else {
          if (window.ClassName == "ApplicationFrameWindow" || window.ClassName == "Windows.UI.Core.CoreWindow") continue;
          if (exclusions.TryGetValue(window.Handle, out var excluded) && excluded.Same(window)) continue;
        }
        if (window.ClassName == "ConsoleWindowClass")
          managedWindows[entry.Key] = new KeyValuePair<string, string>(window.Title, "cmd");
        else if (isAutoClose(window.Handle, window.ProcessName, window.ClassName))
          managedWindows[window.Handle] = new KeyValuePair<string, string>(window.Title, window.ProcessName);
        if (names.Any(name => window.Title.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase))) {
          if (F.isIdea(window.ProcessName)) idea = window.Handle;
          else if (F.isVscode(window.ProcessName)) code = window.Handle;
        } else if (Regex.IsMatch(window.Title, @"^fastpy\s+") && F.isIdea(window.ProcessName)) {
          pythonOpen = true;
        }
        next[window.Handle] = new WindowInfo {
          hwnd = window.Handle, windowName = window.Title, className = window.ClassName,
          processId = window.ProcessId, processStarted = window.ProcessStarted
        };
      }
      var observedRoots = new HashSet<IntPtr>(observations.Select(entry => entry.Value.Handle));
      foreach (var stale in exclusions.Keys.Where(handle => !observedRoots.Contains(handle)).ToList()) exclusions.Remove(stale);
      lock (windowScanOwner) {
        if (generation != System.Threading.Interlocked.Read(ref windowPublicationSequence)) return;
        ruleExclusions = exclusions;
      }
      // The UI owns foreground insertion and ToWindow.Add. Publish captured data on that same thread;
      // directory resolution and process inspection are finished before entering this callback.
      F.RunUI(() => {
        if (generation != System.Threading.Interlocked.Read(ref windowPublicationSequence)) return;
        if (!force && App.mainWindow.IsActive) { pendingWindowPublication = true; return; }
        foreach (var previous in WindowInfos) windowIntervalWindows[previous.Key] = previous.Value;
        if (maintenance || force) {
          windowInfosOld = new Dictionary<IntPtr, WindowInfo>(windowIntervalWindows);
          windowIntervalWindows = new Dictionary<IntPtr, WindowInfo>(next);
        } else {
          foreach (var removed in WindowInfos.Where(pair => !next.ContainsKey(pair.Key)))
            windowInfosOld[removed.Key] = removed.Value;
        }
        WindowInfos = next;
        foreach (var window in managedWindows) currentOpenWindows[window.Key] = window.Value;
        F.isOpenIdeaPyfast = pythonOpen;
        if (idea != IntPtr.Zero) F.ideaFastHwnd = idea;
        if (code != IntPtr.Zero) F.vsCodeFastHwnd = code;
        if (refreshCommands) ToWindow.Refresh(next.Values.ToList());
        pendingWindowPublication = false;
      });
    }

    private static bool ShouldCloseWindow(string title, string className, out bool excluded) {
      excluded = false;
      var titleRules = IsCloseWindowWithTitle;
      if (titleRules != null) foreach (IsCloseWindowWithTitleHandler rule in titleRules.GetInvocationList()) {
        if (rule(title)) return true;
      }
      if (className == "ApplicationFrameWindow" || className == "Windows.UI.Core.CoreWindow") {
        excluded = true;
        return false;
      }
      var classRules = IsCloseWindowWithClassName;
      if (classRules != null) foreach (IsCloseWindowWithClassNameHandler rule in classRules.GetInvocationList()) {
        if (rule(className)) return true;
      }
      return false;
    }

    public static void EnumWindowsAndRefishCmds() {
      PumpWindowChanges(force: true);
    }

    public static void EnumWindows() {
      PumpWindowChanges(force: true, refreshCommands: false);
    }
  }
}
