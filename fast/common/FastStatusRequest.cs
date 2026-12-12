using System;
using System.Threading;

namespace fast {
  /// <summary>One F12 snapshot. Each read settles once; cancellation and deadlines reject late replies.</summary>
  internal sealed class FastStatusRequest {
    private readonly object sync = new object();
    private readonly string commands, endpoints, licenseUnavailable, editorsUnavailable;
    private string overview;
    private string license, editors;
    private bool canceled, started, licenseDone, editorsDone, overviewStarted, overviewDone;
    private int revision;
    private Action changed;
    private Timer licenseDeadline, editorDeadline, overviewDeadline;

    internal FastStatusRequest(string overview, string commands, string endpoints,
        string licensePending, string editorsPending, string licenseUnavailable, string editorsUnavailable, Action changed) {
      this.overview = overview; this.commands = commands; this.endpoints = endpoints;
      license = licensePending; editors = editorsPending;
      this.licenseUnavailable = licenseUnavailable; this.editorsUnavailable = editorsUnavailable;
      this.changed = changed;
    }

    internal bool IsCanceled { get { lock (sync) return canceled; } }
    internal int Revision { get { lock (sync) return revision; } }
    internal string Snapshot(out int version) {
      lock (sync) {
        version = revision;
        var loading = !licenseDone || !editorsDone || (overviewStarted && !overviewDone);
        return overview + "|" + license + "|\n" + commands + endpoints + editors +
          (loading ? "\n\n" + IconFont.loading : "");
      }
    }

    // Display-only lazy state. Never changes the real hotkey setting or registration.
    internal void StartOverview(Func<string> read, string unavailable, int timeoutMs = 11000) {
      lock (sync) {
        if (canceled || overviewStarted) return;
        overviewStarted = true;
        overviewDeadline = new Timer(_ => CompleteOverview(unavailable), null, timeoutMs, Timeout.Infinite);
      }
      ThreadPool.QueueUserWorkItem(_ => {
        lock (sync) { if (canceled || overviewDone) return; }
        string value;
        try { value = read() ?? unavailable; } catch { value = unavailable; }
        CompleteOverview(value);
      });
    }

    private void CompleteOverview(string value) {
      Action notify;
      lock (sync) {
        if (canceled || overviewDone) return;
        overviewDone = true; overview = value;
        overviewDeadline?.Dispose(); overviewDeadline = null;
        revision++;
        notify = changed;
      }
      notify?.Invoke();
    }

    // One existing read per source, never a retry, authentication refresh, or usage charge.
    internal void StartChecks(Func<string> readLicense, Func<string> readEditors,
        int licenseTimeoutMs = 31000, int editorTimeoutMs = 11000) {
      lock (sync) {
        if (started || canceled) return;
        started = true;
        licenseDeadline = new Timer(_ => CompleteLicense(licenseUnavailable), null, licenseTimeoutMs, Timeout.Infinite);
        editorDeadline = new Timer(_ => CompleteEditors(editorsUnavailable), null, editorTimeoutMs, Timeout.Infinite);
      }
      ThreadPool.QueueUserWorkItem(_ => Read(true, readLicense, CompleteLicense, licenseUnavailable));
      ThreadPool.QueueUserWorkItem(_ => Read(false, readEditors, CompleteEditors, editorsUnavailable));
    }

    private void Read(bool isLicense, Func<string> read, Action<string> complete, string unavailable) {
      lock (sync) { if (canceled || (isLicense ? licenseDone : editorsDone)) return; }
      string value;
      try { value = read() ?? unavailable; } catch { value = unavailable; }
      complete(value);
    }

    internal void CompleteLicense(string value) { Complete(true, value); }
    internal void CompleteEditors(string value) { Complete(false, value); }
    private void Complete(bool isLicense, string value) {
      Action notify;
      lock (sync) {
        if (canceled || (isLicense ? licenseDone : editorsDone)) return;
        if (isLicense) {
          licenseDone = true; license = value ?? licenseUnavailable;
          licenseDeadline?.Dispose(); licenseDeadline = null;
        } else {
          editorsDone = true; editors = value ?? editorsUnavailable;
          editorDeadline?.Dispose(); editorDeadline = null;
        }
        revision++;
        notify = changed;
      }
      notify?.Invoke();
    }

    internal void Cancel() {
      lock (sync) {
        canceled = true; changed = null;
        overviewDeadline?.Dispose(); overviewDeadline = null;
        licenseDeadline?.Dispose(); licenseDeadline = null;
        editorDeadline?.Dispose(); editorDeadline = null;
      }
    }
  }
}
