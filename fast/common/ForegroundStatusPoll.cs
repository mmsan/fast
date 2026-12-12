using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace fast {
  /// <summary>Schedules one status request at a time for one open foreground flow.</summary>
  internal sealed class ForegroundStatusPoll {
    private static readonly TimeSpan AutomaticDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ManualCooldown = TimeSpan.FromSeconds(1);
    private readonly object gate = new object();
    private readonly SemaphoreSlim request = new SemaphoreSlim(0, 1);
    private readonly Stopwatch clock = new Stopwatch();
    private readonly Func<TimeSpan> elapsed;
    private readonly bool automaticPolling;
    private TimeSpan? lastCheckStarted;
    private bool waiting, requested, focusRequest, checking, paused, finished;

    internal event Action StateChanged;

    /// <summary>Starts the monotonic polling clock upon the flow's first status wait.</summary>
    internal ForegroundStatusPoll() : this(true) { }

    /// <summary>Optionally allows focus-triggered checks without enabling timer polls.</summary>
    internal ForegroundStatusPoll(bool automaticPolling) {
      this.automaticPolling = automaticPolling;
      elapsed = () => clock.Elapsed;
    }

    /// <summary>Supports deterministic elapsed-time checks without making network requests.</summary>
    internal ForegroundStatusPoll(Func<TimeSpan> elapsed) : this(true, elapsed) { }

    /// <summary>Provides a monotonic clock for deterministic coverage of either scheduling mode.</summary>
    internal ForegroundStatusPoll(bool automaticPolling, Func<TimeSpan> elapsed) {
      this.elapsed = elapsed ?? throw new ArgumentNullException(nameof(elapsed));
      this.automaticPolling = automaticPolling;
    }

    internal bool IsAutomaticPaused {
      get { lock (gate) return paused && !finished; }
    }

    internal bool CanRequestCheck {
      get { lock (gate) return CanRequestCheckAt(elapsed()); }
    }

    /// <summary>Checks the request slot and recent sends while the caller holds the gate.</summary>
    private bool CanRequestCheckAt(TimeSpan now) {
      return waiting && !requested && !finished && (!lastCheckStarted.HasValue || now - lastCheckStarted.Value >= ManualCooldown);
    }

    /// <summary>Requests one check of the existing attempt while its poll loop is waiting.</summary>
    internal bool RequestCheck() {
      return RequestCheck(focus: false);
    }

    /// <summary>Accepts one focus-triggered check before the original automatic cutoff.</summary>
    internal bool RequestAutomaticCheck() {
      return RequestCheck(focus: true);
    }

    /// <summary>Coalesces concurrent manual or focus requests into a single check.</summary>
    private bool RequestCheck(bool focus) {
      lock (gate) {
        var now = elapsed();
        if (!CanRequestCheckAt(now) || focus && now >= AutomaticDuration) return false;
        requested = true;
        focusRequest = focus;
        request.Release();
      }
      NotifyStateChanged();
      return true;
    }

    /// <summary>Waits for the next cadence tick or accepted manual check, under the caller's original deadline.</summary>
    internal async Task WaitForCheckAsync(CancellationToken token, bool immediately = false) {
      token.ThrowIfCancellationRequested();
      bool checkNow;
      lock (gate) {
        if (finished) throw new OperationCanceledException();
        if (waiting || checking) throw new InvalidOperationException("A foreground status check is already active.");
        clock.Start();
        var now = elapsed();
        checkNow = checking = automaticPolling && immediately && !paused && now < AutomaticDuration;
        if (checkNow) lastCheckStarted = now;
        waiting = !checking;
      }
      NotifyStateChanged();
      if (checkNow) return;

      try {
        while (true) {
          var current = elapsed();
          var delay = GetAutomaticDelay(current);
          if (delay.HasValue && !automaticPolling) delay = AutomaticDuration - current;
          if (delay.HasValue && delay.Value.TotalMilliseconds < 1) delay = TimeSpan.FromMilliseconds(1);
          if (!delay.HasValue) {
            bool changed;
            lock (gate) {
              changed = !paused && !finished;
              if (changed) paused = true;
            }
            if (changed) NotifyStateChanged();
          }
          var manual = await request.WaitAsync(delay ?? Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
          token.ThrowIfCancellationRequested();
          lock (gate) {
            if (finished) throw new OperationCanceledException();
            var now = elapsed();
            var autoExpired = now >= AutomaticDuration;
            if (!requested && (manual || !automaticPolling || autoExpired)) continue;
            // A click arriving at a cadence tick is satisfied by that one request.
            if (requested && !manual) request.Wait(0);
            if (requested && focusRequest && autoExpired) {
              requested = false;
              continue;
            }
            requested = waiting = false;
            checking = true;
            lastCheckStarted = now;
          }
          NotifyStateChanged();
          return;
        }
      } catch {
        lock (gate) {
          waiting = requested = false;
          request.Wait(0);
        }
        NotifyStateChanged();
        throw;
      }
    }

    /// <summary>Releases the request slot so the same loop can wait for another check.</summary>
    internal void CompleteCheck() {
      lock (gate) checking = false;
      NotifyStateChanged();
    }

    /// <summary>Disables requests and releases a waiter when the foreground flow ends.</summary>
    internal void Finish() {
      lock (gate) {
        if (finished) return;
        finished = true;
        if (waiting && !requested) request.Release();
      }
      NotifyStateChanged();
    }

    /// <summary>Caps the final delay so automatic polling stops at the five-minute cutoff.</summary>
    internal static TimeSpan? GetAutomaticDelay(TimeSpan elapsed) {
      if (elapsed >= AutomaticDuration) return null;
      var interval = TimeSpan.FromSeconds(elapsed < TimeSpan.FromSeconds(30) ? 2 : elapsed < TimeSpan.FromMinutes(2) ? 5 : 15);
      var remaining = AutomaticDuration - elapsed;
      return interval < remaining ? interval : remaining;
    }

    /// <summary>Publishes state after releasing the lock without letting a view interrupt the active flow.</summary>
    private void NotifyStateChanged() {
      try { StateChanged?.Invoke(); }
      catch (Exception error) {
        try { Log.ErrorOnlyLog("Foreground status view unavailable: " + error.GetType().Name); } catch { }
      }
    }
  }
}
