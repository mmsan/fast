using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using WindowApi = fast.utils.WindowApi;

namespace fast {
  /// <summary>
  /// Native callbacks only mark handles. The existing maintenance worker owns all observations.
  /// A destroy notification is a request to observe the current handle, never a delete command.
  /// </summary>
  internal sealed class WindowScanTracker {
    internal sealed class Observation {
      internal IntPtr Handle;
      internal string Title, ClassName, ProcessName;
      internal int ProcessId;
      internal long ProcessStarted;
      internal bool Same(Observation other) => other != null && Handle == other.Handle &&
        Title == other.Title && ClassName == other.ClassName && ProcessId == other.ProcessId &&
        ProcessStarted == other.ProcessStarted && ProcessName == other.ProcessName;
    }

    private sealed class Retry {
      internal long Due;
      internal int Remaining;
    }
    private sealed class ProcessIdentity {
      internal string Name = "";
      internal long Started;
    }
    private readonly object gate = new object();
    private readonly HashSet<IntPtr> dirty = new HashSet<IntPtr>();
    private readonly HashSet<IntPtr> created = new HashSet<IntPtr>();
    private readonly Dictionary<IntPtr, Retry> retries = new Dictionary<IntPtr, Retry>();
    private Dictionary<IntPtr, IntPtr> sources = new Dictionary<IntPtr, IntPtr>();
    private Dictionary<IntPtr, Observation> windows = new Dictionary<IntPtr, Observation>();
    private bool fullRequested = true, hooksAvailable, overflowed;
    private long eventVersion;
    private bool initialized, incremental;
    private volatile bool fallback;
    private int comparisons, matches;
    private long lastFull;
    private long lastObservationFailureLog = -60000;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private const int MaxPending = 4096;
    internal long FullScans { get; private set; }
    internal long HandleReads { get; private set; }
    internal long ProcessReads { get; private set; }
    internal long CoalescedEvents { get; private set; }
    internal string Mode => fallback || !hooksAvailable ? "full" : incremental ? "incremental" : "validation";
    internal IReadOnlyCollection<Observation> Windows => windows.Values;
    internal IEnumerable<KeyValuePair<IntPtr, Observation>> SourceObservations() {
      foreach (var source in sources) if (windows.TryGetValue(source.Value, out var window))
        yield return new KeyValuePair<IntPtr, Observation>(source.Key, window);
    }

    internal static bool IsCurrent(Observation window) {
      try {
        if (GetWindowThreadProcessId(window.Handle, out var pid) == 0 || pid != window.ProcessId ||
            WindowApi.GetTitle(window.Handle) != window.Title || WindowApi.GetClassName(window.Handle) != window.ClassName)
          return false;
        // Title/class rules also cover protected owners for which StartTime was unavailable.
        // Their fresh title/class/PID comparison above preserves the legacy rule behavior.
        if (window.ProcessStarted == 0) return true;
        using (var process = Process.GetProcessById(pid))
          return process.StartTime.ToUniversalTime().Ticks == window.ProcessStarted;
      } catch (Exception error) when (error is ArgumentException || error is InvalidOperationException ||
          error is System.ComponentModel.Win32Exception) { return false; }
    }

    internal void SetHooksAvailable(bool available) {
      lock (gate) { hooksAvailable = available; fullRequested = true; }
    }
    internal void RequestFull() {
      lock (gate) { fullRequested = true; }
    }
    internal void Mark(IntPtr handle, bool isCreate = false) {
      if (handle == IntPtr.Zero || fallback) return;
      lock (gate) {
        eventVersion++;
        if (dirty.Count >= MaxPending) { fullRequested = overflowed = true; return; }
        if (!dirty.Add(handle)) CoalescedEvents++;
        if (isCreate) created.Add(handle);
      }
    }

    /// <summary>Called only by the serial scan owner. Maintenance retains the original ten-second clock.</summary>
    internal bool Refresh(IntPtr ownWindow, bool maintenance, bool force = false) {
      var now = clock.ElapsedMilliseconds;
      HashSet<IntPtr> pending, newlyCreated;
      bool requested, hooked, overloaded;
      lock (gate) {
        pending = new HashSet<IntPtr>(dirty);
        dirty.Clear();
        newlyCreated = new HashSet<IntPtr>(created);
        created.Clear();
        requested = fullRequested;
        fullRequested = false;
        hooked = hooksAvailable;
        overloaded = overflowed;
        overflowed = false;
      }
      if (overloaded) {
        fallback = true;
        Log.log.Info("[window-scan] event queue overflow; full-scan fallback");
      }
      foreach (var handle in newlyCreated) retries.Remove(handle);
      foreach (var retry in retries.Where(pair => pair.Value.Remaining > 0 && pair.Value.Due <= now).ToList()) {
        pending.Add(retry.Key);
        retry.Value.Due = now + 1000;
        retry.Value.Remaining--;
      }
      if (hooked && !fallback) foreach (var handle in pending) {
        if (handle != ownWindow && WindowApi.IsWindow(handle) != 0 && GetAncestor(handle, 2) == handle &&
            !retries.ContainsKey(handle)) {
          // CREATE can precede visibility as well as title. Retain bounded retries for both cases.
          if (retries.Count < MaxPending) retries[handle] = new Retry { Due = now + 1000, Remaining = 5 };
          else {
            var enteringFallback = !fallback;
            fallback = true;
            RequestFull();
            if (enteringFallback) Log.log.Info("[window-scan] retry queue limit; full-scan fallback");
          }
        }
      }
      var full = force || requested || !initialized || incremental && now - lastFull >= 60000 ||
        maintenance && (fallback || !hooked || !incremental);
      try {
        var changed = false;
        if (initialized && hooked && !fallback && !force && !requested && pending.Count != 0) {
          changed = ApplyDirty(pending, ownWindow, now);
        }
        if (!full) return changed;

        long before;
        lock (gate) before = eventVersion;
        Dictionary<IntPtr, IntPtr> nextSources;
        var next = ReadAll(ownWindow, out nextSources, now);
        bool quiet;
        lock (gate) quiet = before == eventVersion && dirty.Count == 0;
        var same = Equal(windows, next) && EqualSources(sources, nextSources);
        // Compare observations without invoking rules, closing windows or updating command lists twice.
        // Never run a permanent shadow scan: six attempts maximum, then the safe full-only path.
        if (initialized && hooked && !fallback && !force) {
          comparisons++;
          if (!requested && quiet && same) matches++;
          else if (!requested && quiet) matches = 0;
          if (incremental && !requested && quiet && !same) {
            fallback = true;
            if (AppUpdates.DiagnosticTimingEnabled)
              Log.log.Info("[window-scan] calibration mismatch; full-scan fallback");
          } else if (!incremental && matches >= 3) {
            incremental = true;
          } else if (!incremental && comparisons >= 6) {
            fallback = true;
            if (AppUpdates.DiagnosticTimingEnabled)
              Log.log.Info("[window-scan] validation inconclusive; full-scan fallback");
          }
        }
        changed |= !same;
        windows = next;
        sources = nextSources;
        foreach (var expired in retries.Keys.Where(handle => WindowApi.IsWindow(handle) == 0).ToList()) retries.Remove(expired);
        initialized = true;
        lastFull = now;
        return changed || force;
      } catch (Exception error) {
        fallback = true;
        RequestFull();
        // Do not clear queued events or replace the last good baseline after a partial/failed read.
        var failureTime = clock.ElapsedMilliseconds;
        if (failureTime - lastObservationFailureLog >= 60000) {
          lastObservationFailureLog = failureTime;
          Log.ErrorOnlyLog("[window-scan] observation failed; full-scan fallback: " + error.GetType().Name);
        }
        throw;
      }
    }

    private static bool Equal(Dictionary<IntPtr, Observation> left, Dictionary<IntPtr, Observation> right) {
      return left.Count == right.Count && left.All(pair =>
        right.TryGetValue(pair.Key, out var value) && pair.Value.Same(value));
    }

    private static bool EqualSources(Dictionary<IntPtr, IntPtr> left, Dictionary<IntPtr, IntPtr> right) {
      return left.Count == right.Count && left.All(pair =>
        right.TryGetValue(pair.Key, out var root) && pair.Value == root);
    }

    private Dictionary<IntPtr, Observation> ReadAll(IntPtr ownWindow,
      out Dictionary<IntPtr, IntPtr> nextSources, long now) {
      var members = new Dictionary<IntPtr, IntPtr>();
      // Keep EnumWindows' top-level membership and the legacy recursive GetParent owner grouping.
      if (WindowApi.EnumWindows((handle, _) => {
        var root = RootForSource(handle, ownWindow);
        if (root != IntPtr.Zero) members[handle] = root;
        return true;
      }, IntPtr.Zero) == 0) throw new InvalidOperationException("Window enumeration failed.");
      var next = new Dictionary<IntPtr, Observation>();
      var processes = new Dictionary<int, ProcessIdentity>();
      foreach (var root in members.Values.Distinct()) {
        var value = Read(root, processes);
        if (value != null) { next[root] = value; ScheduleRetry(value, now); }
      }
      nextSources = members;
      FullScans++;
      return next;
    }

    private bool ApplyDirty(HashSet<IntPtr> pending, IntPtr ownWindow, long now) {
      var previousSources = new Dictionary<IntPtr, IntPtr>(sources);
      var affected = new HashSet<IntPtr>();
      foreach (var handle in pending) {
        if (sources.TryGetValue(handle, out var oldRoot)) affected.Add(oldRoot);
        // A root event can change all owned windows' eligibility, even when the root itself is hidden.
        foreach (var source in sources.Where(pair => pair.Value == handle).Select(pair => pair.Key).ToList()) {
          var owner = RootForSource(source, ownWindow);
          if (owner == IntPtr.Zero) sources.Remove(source);
          else { sources[source] = owner; affected.Add(owner); }
        }
        var root = RootForSource(handle, ownWindow);
        if (root == IntPtr.Zero) sources.Remove(handle);
        else { sources[handle] = root; affected.Add(root); }
        affected.Add(handle);
      }
      var changed = false;
      var processes = new Dictionary<int, ProcessIdentity>();
      var liveRoots = new HashSet<IntPtr>(sources.Values);
      foreach (var root in affected) {
        // Re-query live identity; a delayed DESTROY for a recycled handle cannot remove its replacement.
        var value = liveRoots.Contains(root) ? Read(root, processes) : null;
        if (value == null) { changed |= windows.Remove(root);
          if (WindowApi.IsWindow(root) == 0) retries.Remove(root);
          continue; }
        changed |= !windows.TryGetValue(root, out var old) || !old.Same(value);
        windows[root] = value;
        ScheduleRetry(value, now);
      }
      return changed || !EqualSources(previousSources, sources);
    }

    private void ScheduleRetry(Observation value, long now) {
      if (value.Title.Length != 0) { retries.Remove(value.Handle); return; }
      // Do not extend the deadline for every repeated event on a permanently untitled window.
      if (!retries.ContainsKey(value.Handle)) {
        if (retries.Count < MaxPending) retries[value.Handle] = new Retry { Due = now + 1000, Remaining = 5 };
        else fallback = true;
      }
    }

    private static IntPtr RootForSource(IntPtr handle, IntPtr ownWindow) {
      if (handle == ownWindow || WindowApi.IsWindow(handle) == 0 || !WindowApi.IsWindowVisible(handle) ||
          GetAncestor(handle, 2) != handle) return IntPtr.Zero; // GA_ROOT excludes child controls, not owned popups.
      var seen = new HashSet<IntPtr>();
      var root = handle;
      while (seen.Add(root)) {
        var parent = WindowApi.GetParent(root);
        if (parent == IntPtr.Zero) return root;
        root = parent;
      }
      return IntPtr.Zero;
    }

    private Observation Read(IntPtr handle, Dictionary<int, ProcessIdentity> processes) {
      HandleReads++;
      var thread = GetWindowThreadProcessId(handle, out var pid);
      if (thread == 0 || pid == 0) return null;
      var title = WindowApi.GetTitle(handle);
      var className = WindowApi.GetClassName(handle);
      if (!processes.TryGetValue(pid, out var owner)) {
        owner = new ProcessIdentity();
        try {
          using (var process = Process.GetProcessById(pid)) {
            ProcessReads++;
            owner.Name = process.ProcessName;
            owner.Started = process.StartTime.ToUniversalTime().Ticks;
          }
        } catch (Exception error) when (error is ArgumentException || error is InvalidOperationException ||
            error is System.ComponentModel.Win32Exception) {
          // Protected/exiting owners remain observable, but never get an unverified activation binding.
        }
        processes[pid] = owner;
      }
      if (GetWindowThreadProcessId(handle, out var currentPid) != thread || currentPid != pid ||
          WindowApi.IsWindow(handle) == 0) { Mark(handle); return null; }
      return new Observation { Handle = handle, Title = title, ClassName = className,
        ProcessId = pid, ProcessName = owner.Name, ProcessStarted = owner.Started };
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr handle, uint flags);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out int processId);
  }
}
