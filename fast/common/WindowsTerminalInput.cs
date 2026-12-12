using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
#if !TERMINAL_INPUT_TESTS
using System.Windows.Automation;
using System.Windows.Automation.Text;
#endif
using System.Windows.Input;
using fast.utils;
using Keyboard = fast.utils.Keyboard;
using WindowApi = fast.utils.WindowApi;

namespace fast {
  /// <summary>
  /// Candidate support for a normally launched, single-tab/single-pane CMD or PSReadLine
  /// default prompt. Every mutation rechecks live UIA/process evidence. Handoff/reparented,
  /// nested, customized and ambiguous sessions fail closed. No shell identity cache is used.
  /// </summary>
  internal static class WindowsTerminalInput {
    internal sealed class Snapshot {
      internal IntPtr Window;
      internal uint HostPid, ShellPid;
      internal long ShellStarted, Generation;
      internal string Pane, Prompt, Command, RequestId;
      /// <summary>Copies the captured request context without sharing mutable transaction flags.</summary>
      internal Snapshot Copy() {
        return (Snapshot)MemberwiseClone();
      }
      internal WindowsTerminalShell Shell;
      internal DateTime Captured;
      /// <summary>Compares the window, shell lifetime, pane and prompt identities.</summary>
      internal bool SameTarget(Snapshot other) {
        return other != null && Window == other.Window && HostPid == other.HostPid &&
          ShellPid == other.ShellPid && ShellStarted == other.ShellStarted && Pane == other.Pane &&
          Prompt == other.Prompt && Shell == other.Shell;
      }
    }

    private static readonly object sync = new object();
    private static Snapshot current;
    private static bool pendingRead;
    private static long generation;
    private static readonly string requestPrefix = Guid.NewGuid().ToString("N") + ":";
    private static int requestSequence;
    private static readonly Dictionary<string, Snapshot> requests = new Dictionary<string, Snapshot>();
    private static readonly AsyncLocal<Snapshot> requestContext = new AsyncLocal<Snapshot>();
    [ThreadStatic] private static Snapshot inputTarget;
    [ThreadStatic] private static bool inputCleared, clipboardTouched;

    /// <summary>Returns the current capture for deferred completion dispatch.</summary>
    internal static Snapshot CaptureCurrentTarget() {
      lock (sync) return current;
    }
    /// <summary>Returns the response-bound target for the queued input worker.</summary>
    internal static Snapshot CaptureInputTarget() {
      return requestContext.Value;
    }
    internal static string CurrentRequestId { get { return requestContext.Value?.RequestId; } }
    /// <summary>Starts one worker-local input transaction.</summary>
    internal static void SetInputTarget(Snapshot target) {
      inputTarget = target;
      inputCleared = clipboardTouched = false;
    }
    /// <summary>Tracks clipboard effects so failed input can restore the saved value.</summary>
    internal static void MarkClipboardTouched() {
      if (inputTarget != null) clipboardTouched = true;
    }
    internal static bool ClipboardTouched { get { return clipboardTouched; } }
    /// <summary>Retires the response and clears worker-local transaction state.</summary>
    internal static void ClearInputTarget() {
      lock (sync) { if (inputTarget?.RequestId != null) requests.Remove(inputTarget.RequestId); }
      inputTarget = null;
      inputCleared = clipboardTouched = false;
    }

    /// <summary>Binds one completion dispatch to a fresh, bounded correlation identifier.</summary>
    internal static void RunCompletion(Snapshot target, Action action) {
      if (target == null) { action(); return; }
      RequireSame(target, true); // Unconditional: a foreground switch cannot bypass this guard.
      var request = target.Copy();
      request.RequestId = requestPrefix + Interlocked.Increment(ref requestSequence);
      lock (sync) {
        foreach (var id in requests.Where(p => DateTime.UtcNow - p.Value.Captured > TimeSpan.FromSeconds(15)).Select(p => p.Key).ToArray()) requests.Remove(id);
        if (requests.Count >= 32) Stop();
        requests.Add(request.RequestId, request);
      }
      var previous = requestContext.Value;
      requestContext.Value = request;
      try { action(); }
      catch { lock (sync) requests.Remove(request.RequestId); throw; }
      finally { requestContext.Value = previous; }
    }

    /// <summary>Admits a response only against its original still-valid terminal capture.</summary>
    internal static T RunResponse<T>(string id, Func<T> action) {
      Snapshot target = null;
      lock (sync) {
        if (id != null && id.StartsWith(requestPrefix, StringComparison.Ordinal)) {
          if (!requests.TryGetValue(id, out target)) Stop(); // Retired/late response, never reuse a new target.
        } else if (requests.Values.Any(p => DateTime.UtcNow - p.Captured <= TimeSpan.FromSeconds(15))) {
          Stop(); // Missing correlation on an older runtime is not permission to type elsewhere.
        }
      }
      if (target != null) RequireSame(target, true);
      var previous = requestContext.Value;
      requestContext.Value = target;
      try { return action(); }
      finally { requestContext.Value = previous; }
    }

    /// <summary>Revalidates an active terminal operation before shared input effects.</summary>
    internal static void GuardMutation() {
      if (IsActive) EnsureCurrentTarget();
    }

    /// <summary>Captures the current command without changing selection or clipboard.</summary>
    internal static void SelectCommand() {
      lock (sync) pendingRead = false;
      var snapshot = ReadOrThrow();
      snapshot.Generation = Interlocked.Increment(ref generation);
      lock (sync) { current = snapshot; pendingRead = true; }
    }

    /// <summary>Consumes one pending command read after validating the live capture.</summary>
    internal static bool TryTakeRead(out string command) {
      command = null;
      Snapshot snapshot;
      lock (sync) {
        if (!pendingRead) return false;
        pendingRead = false;
        snapshot = current;
      }
      var live = RequireSame(snapshot, true);
      command = live.Command;
      return true;
    }

    /// <summary>Reads the current command without changing pending completion state.</summary>
    internal static string ReadCommand() {
      var snapshot = ReadOrThrow();
      return snapshot.Command; // RPC inspection must not change a pending completion transaction.
    }

    /// <summary>Checks that a deferred action still owns its captured terminal.</summary>
    internal static void EnsureCapturedTarget(Snapshot target) {
      if (target != null) RequireSame(target, false);
    }

    /// <summary>Checks the worker target or latest capture against live terminal evidence.</summary>
    internal static void EnsureCurrentTarget() {
      Snapshot snapshot;
      lock (sync) snapshot = current;
      RequireSame(inputTarget ?? snapshot, false);
    }

    /// <summary>Requests one line clear and verifies its result before permitting paste.</summary>
    internal static void ClearExpected(string expected) {
      Snapshot snapshot;
      lock (sync) snapshot = current;
      var live = RequireSame(inputTarget ?? snapshot, false);
      if (!string.Equals(live.Command, expected, StringComparison.Ordinal)) Stop();
      if (live.Command.Length == 0) return;
      // Capture never entered mark mode or selected text, so there is no "cleanup Esc".
      // One Esc is an intentional clear for the verified default shell; confirm its result.
#if !TERMINAL_INPUT_TESTS
      foreach (var key in new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C })
        if ((GetAsyncKeyState(key) & 0x8000) != 0) Stop();
#endif
      if (live.Generation != Interlocked.Read(ref generation)) Stop();
      Keyboard.Press(Key.Escape);
      Keyboard.Release(Key.Escape);
      for (var i = 0; i < 25; i++) {
        Thread.Sleep(10);
        var after = RequireSame(live, false);
        // UIA may retain blank prompt padding after the shell has erased the command.
        if (after.Command.All(c => c == ' ')) {
          after.Generation = live.Generation;
          lock (sync) current = after;
          return;
        }
        if (after.Command != expected) Stop();
      }
      Stop(); // Remapped Esc or failed injection: never paste after an unconfirmed clear.
    }

    /// <summary>Validates all queued input steps before any command mutation.</summary>
    internal static void PrepareQueuedInput(string executor) {
      if (inputTarget == null) return;
      if (executor == null || executor.Split('\uffff').Any(s => !WindowsTerminalPolicy.IsSafeInputStep(s))) Stop();
      RequireSame(inputTarget, true);
      foreach (var step in executor.Split('\uffff')) {
        var value = step.Trim();
        if (value.StartsWith("copy(", StringComparison.OrdinalIgnoreCase)) {
          var text = value.Substring(5, value.Length - 6).Replace('\ufffe', '\n');
          if (!WindowsTerminalPolicy.IsSingleLine(text)) Stop();
        } else if (value.StartsWith("'") || value.StartsWith("\"")) {
          if (!WindowsTerminalPolicy.IsSingleLine(value.Substring(1, value.Length - 2))) Stop();
        }
      }
    }

    /// <summary>Rechecks the target and allowed operation before each queued step.</summary>
    internal static void BeforeInputStep(string step = null) {
      if (inputTarget != null) {
        RequireSame(inputTarget, false);
        if (step != null && !WindowsTerminalPolicy.IsSafeInputStep(step)) Stop();
        if (!inputCleared && step != null) {
          var value = step.Trim();
          if (!value.StartsWith("copy(", StringComparison.OrdinalIgnoreCase) &&
              !System.Text.RegularExpressions.Regex.IsMatch(value, @"\Actrl\s+v\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
              !value.StartsWith("'") && !value.StartsWith("\"")) Stop();
        }
      }
    }

    /// <summary>Validates replacement bytes and clears the original only at actual paste time.</summary>
    internal static void BeforePaste(string text) {
      if (!WindowsTerminalPolicy.IsSingleLine(text)) Stop();
      EnsureCurrentTarget();
      if (inputTarget != null && !inputCleared) {
        RequireSame(inputTarget, true);
        ClearExpected(inputTarget.Command); // Actual expanded paste bytes are now known and valid.
        inputCleared = true;
      }
    }

    internal static bool IsActive {
      get { lock (sync) return current != null && (inputTarget != null || ShiftSpace.isShiftSpacing || ShiftSpace.isTabing); }
    }

    /// <summary>Invalidates current capture state without admitting retired responses.</summary>
    internal static void Reset() {
      Interlocked.Increment(ref generation);
      lock (sync) { current = null; pendingRead = false; }
    }

    /// <summary>Returns live evidence only while the original capture remains valid.</summary>
    private static Snapshot RequireSame(Snapshot target, bool sameCommand) {
      if (target == null || target.Generation != Interlocked.Read(ref generation) ||
          DateTime.UtcNow - target.Captured > TimeSpan.FromSeconds(15)) Stop();
      var live = ReadOrThrow();
      if (target.Generation != Interlocked.Read(ref generation) ||
          !target.SameTarget(live) || sameCommand && target.Command != live.Command) Stop();
      live.Generation = target.Generation;
      return live;
    }

    /// <summary>Invalidates captures on target changes without inferring shell identity.</summary>
    internal static void OnWindowEvent(uint eventType, IntPtr window) {
      // Invalidate, never infer shell identity. The focus event includes child objects.
      lock (sync) {
        if (current != null && (eventType == 0x0003 ||
            window == current.Window && (eventType == 0x800C || eventType == 0x8001 || eventType == 0x8005)))
          Interlocked.Increment(ref generation);
      }
    }

    /// <summary>Rejects unsupported input without exposing captured terminal content.</summary>
    private static void Stop() {
      // Never include captured commands/titles/process details in logs or diagnostics.
      throw new InvalidOperationException("Windows Terminal input stopped: the shell, pane, command or default editing behavior could not be verified. No further input was sent.");
    }

    /// <summary>Requires a supported live terminal capture.</summary>
    private static Snapshot ReadOrThrow() {
      Snapshot result;
      if (!TryRead(out result)) Stop();
      return result;
    }

#if TERMINAL_INPUT_TESTS
    internal static Func<Snapshot> TestRead;
#endif
    /// <summary>Resolves a window's shell for condition matching without reading command text or caching identity.</summary>
    internal static string GetMatchingProcessName(IntPtr window) {
      if (window == IntPtr.Zero) return null;
#if TERMINAL_INPUT_TESTS
      var snapshot = TestRead == null ? null : TestRead();
      if (snapshot == null || snapshot.Window != window) return null;
      var shell = snapshot.Shell;
#else
      WindowsTerminalShell shell;
      try {
        if (!string.Equals(WindowApi.GetProcessName(window), "WindowsTerminal", StringComparison.OrdinalIgnoreCase)) return null;
        uint host;
        GetWindowThreadProcessId(window, out host);
        if (host == 0) return null;
        var root = AutomationElement.FromHandle(window);
        var panes = root.FindAll(TreeScope.Descendants,
          new PropertyCondition(AutomationElement.ClassNameProperty, "TermControl"));
        if (panes.Count != 1 || panes[0].Current.ProcessId != host ||
            root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem)).Count > 1) return null;
        uint shellPid;
        shell = WindowsTerminalPolicy.ResolveShell(host, ReadProcesses(), out shellPid);
        uint afterHost;
        GetWindowThreadProcessId(window, out afterHost);
        if (afterHost != host || !string.Equals(WindowApi.GetProcessName(window), "WindowsTerminal", StringComparison.OrdinalIgnoreCase)) return null;
      } catch (Exception) {
        return null;
      }
#endif
      return shell == WindowsTerminalShell.Cmd ? "cmd" :
        shell == WindowsTerminalShell.PowerShell ? "powershell" : null;
    }

    /// <summary>Reads a single supported terminal input line from its window-owned UIA subtree.</summary>
    internal static bool TryRead(out Snapshot result) {
#if TERMINAL_INPUT_TESTS
      result = TestRead == null ? null : TestRead();
      return result != null;
#else
      result = null;
      try {
        var window = WindowApi.GetForegroundWindow();
        uint host;
        GetWindowThreadProcessId(window, out host);
        if (window == IntPtr.Zero || host == 0 ||
            !string.Equals(WindowApi.GetProcessName(window), "WindowsTerminal", StringComparison.OrdinalIgnoreCase)) return false;
        var root = AutomationElement.FromHandle(window);
        var panes = root.FindAll(TreeScope.Descendants,
          new PropertyCondition(AutomationElement.ClassNameProperty, "TermControl"));
        // Acquire text only from the captured HWND's subtree, even if focus changes during UIA calls.
        // Hidden tab strips expose no TabItem; the unique shell check below still rejects ambiguity.
        if (root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem)).Count > 1 ||
            panes.Count != 1) return false;
        var focused = panes[0];
        if (!focused.Current.HasKeyboardFocus || focused.Current.ProcessId != host) return false;
        uint shellPid;
        var shell = WindowsTerminalPolicy.ResolveShell(host, ReadProcesses(), out shellPid);
        if (shell == WindowsTerminalShell.Unknown) return false;
        long started;
        using (var process = Process.GetProcessById((int)shellPid)) started = process.StartTime.ToUniversalTime().Ticks;
        object value;
        if (!focused.TryGetCurrentPattern(TextPattern.Pattern, out value)) return false;
        var pattern = (TextPattern)value;
        var ranges = pattern.GetSelection();
        if (ranges == null || ranges.Length != 1 ||
            ranges[0].CompareEndpoints(TextPatternRangeEndpoint.Start, ranges[0], TextPatternRangeEndpoint.End) != 0) return false;
        var caret = ranges[0];
        var line = caret.Clone();
        line.ExpandToEnclosingUnit(TextUnit.Line);
        var before = line.Clone();
        before.MoveEndpointByRange(TextPatternRangeEndpoint.End, caret, TextPatternRangeEndpoint.Start);
        var after = line.Clone();
        after.MoveEndpointByRange(TextPatternRangeEndpoint.Start, caret, TextPatternRangeEndpoint.Start);
        var beforeText = before.GetText(4097);
        var afterText = after.GetText(4097).TrimEnd('\r', '\n');
        // A continuation or a wrapped suffix below the cursor is not a single editable line.
        var nextLine = line.Clone();
        if (nextLine.Move(TextUnit.Line, 1) != 0 && !string.IsNullOrWhiteSpace(nextLine.GetText(4097))) return false;
        string prompt, command;
        if (!WindowsTerminalPolicy.TryReadCommand(shell, beforeText, afterText, out prompt, out command)) return false;
        var pane = string.Join("/", focused.GetRuntimeId());
        if (WindowApi.GetForegroundWindow() != window || !focused.Current.HasKeyboardFocus ||
            pane != string.Join("/", focused.GetRuntimeId())) return false;
        // A second caret snapshot catches text/selection changes during provider calls.
        var again = pattern.GetSelection();
        if (again == null || again.Length != 1 || !caret.Compare(again[0]) || before.GetText(4097) != beforeText) return false;
        result = new Snapshot { Window = window, HostPid = host, ShellPid = shellPid,
          ShellStarted = started, Pane = pane, Prompt = prompt, Command = command,
          Shell = shell, Captured = DateTime.UtcNow };
        return true;
      } catch (Exception) {
        // Inaccessible/elevated/unavailable UIA and process snapshots are unsupported, not guesses.
        return false;
      }
#endif
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry {
      internal uint Size, Usage, ProcessId;
      internal UIntPtr DefaultHeap;
      internal uint ModuleId, Threads, ParentProcessId;
      internal int Priority;
      internal uint Flags;
      [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Exe;
    }
    /// <summary>Snapshots bounded process ancestry without reading command lines.</summary>
    private static IEnumerable<WindowsTerminalPolicy.ProcessNode> ReadProcesses() {
      var handle = CreateToolhelp32Snapshot(2, 0);
      if (handle == new IntPtr(-1)) throw new InvalidOperationException();
      var nodes = new List<WindowsTerminalPolicy.ProcessNode>();
      try {
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
        if (!Process32FirstW(handle, ref entry)) throw new InvalidOperationException();
        do {
          if (nodes.Count >= 16384) throw new InvalidOperationException();
          nodes.Add(new WindowsTerminalPolicy.ProcessNode { Id = entry.ProcessId, ParentId = entry.ParentProcessId, Name = entry.Exe });
        } while (Process32NextW(handle, ref entry));
        if (Marshal.GetLastWin32Error() != 18) throw new InvalidOperationException(); // ERROR_NO_MORE_FILES
        return nodes;
      } finally { CloseHandle(handle); }
    }
  }
}
