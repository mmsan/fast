using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Threading;

namespace fast {
  /// <summary>Delivers bounded package-open requests to the static preview UI after the host window is ready.</summary>
  internal static class ScriptPackageStartup {
    private const int MaximumPending = 16;
    private static readonly object Sync = new object();
    private static readonly Queue<string> Pending = new Queue<string>();
    private static readonly HashSet<string> PendingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static DispatcherTimer readyTimer;
    private static bool stopped;

    /// <summary>Queues an acknowledged preview request; this never approves installation or runs a script.</summary>
    internal static bool QueueInstall(string path) {
      if (!ScriptPackageOpenRequest.TryNormalizePath(path, true, out var normalized)) return false;
      var dispatcher = Application.Current?.Dispatcher;
      if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return false;
      lock (Sync) {
        if (stopped) return false;
        if (PendingPaths.Contains(normalized)) return true;
        if (Pending.Count >= MaximumPending) return false;
        Pending.Enqueue(normalized);
        PendingPaths.Add(normalized);
      }
      try {
        dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(DeliverPending));
        return true;
      } catch (InvalidOperationException) { return false; }
    }

    /// <summary>Opens only the static install-preview surface on the UI thread, preserving spaces in each path.</summary>
    private static void DeliverPending() {
      lock (Sync) if (stopped || Pending.Count == 0) return;
      if (App.mainWindow == null || !App.mainWindow.IsLoaded) {
        if (readyTimer == null) {
          readyTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(100) };
          readyTimer.Tick += (_, __) => DeliverPending();
          readyTimer.Start();
        }
        return;
      }
      readyTimer?.Stop();
      readyTimer = null;
      while (true) {
        string path;
        lock (Sync) {
          if (stopped || Pending.Count == 0) return;
          path = Pending.Dequeue();
          PendingPaths.Remove(path);
        }
        try { fast.tools.ScriptPackageWindow.OpenInstall(path); }
        catch (Exception error) { Log.ErrorOnlyLog("Script package preview failed: " + error.GetType().Name); }
      }
    }

    /// <summary>Discards pending previews when the primary host is shutting down.</summary>
    internal static void Stop() {
      readyTimer?.Stop();
      readyTimer = null;
      lock (Sync) {
        stopped = true;
        Pending.Clear();
        PendingPaths.Clear();
      }
    }
  }
}
