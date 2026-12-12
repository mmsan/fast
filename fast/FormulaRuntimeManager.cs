using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FastInstaller;

namespace fast {
  /// <summary>Prepares and retains the signed formula extension only when a document actually needs formulas.</summary>
  internal static class FormulaRuntimeManager {
    private static readonly object Gate = new object();
    private static readonly CancellationTokenSource Lifetime = new CancellationTokenSource();
    private static readonly HashSet<string> FailureCodes = new HashSet<string>(StringComparer.Ordinal) {
      "access", "archive", "busy", "delete", "directory", "download", "entry", "file", "identity", "inventory",
      "local", "metadata", "objects", "path", "prepare", "readiness", "receipt", "size", "source"
    };
    private static Task<bool> preparation;
    private static CancellationTokenSource preparationCancellation;
    private static int waiters;
    private static FormulaRuntimePackage package;
    private static ReleaseDownload release;
    private static string appRoot;
    private static string publicKey;
    private static bool legacy;
    private static volatile bool stopped;
    private static int users;
    private static int diagnosticRecords;
    private static int diagnosticDocuments;

    /// <summary>Returns a document lease without blocking Markdown construction or the UI dispatcher.</summary>
    internal static async Task<FormulaUse> AcquireAsync(CancellationToken cancellation = default, int document = 0) {
      while (true) {
        cancellation.ThrowIfCancellationRequested();
        Task<bool> pending;
        bool finishingCanceledPreparation;
        lock (Gate) {
          if (stopped) return null;
          if (preparation?.IsCompleted == true && waiters == 0) {
            preparation = null;
            preparationCancellation.Dispose();
            preparationCancellation = null;
          }
          if (package != null || legacy) return CreateUse(document, "memory");
          if (preparation == null) {
            preparationCancellation = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token);
            var token = preparationCancellation.Token;
            preparation = Task.Run(() => PrepareForUseAsync(token));
          }
          pending = preparation;
          finishingCanceledPreparation = preparationCancellation.IsCancellationRequested;
          waiters++;
        }
        try {
          var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
          using (cancellation.Register(() => canceled.TrySetResult(false))) {
            await Task.WhenAny(pending, canceled.Task).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            var ready = await pending.ConfigureAwait(false);
            // A new document may arrive while the abandoned one's canceled download is still cleaning up.
            if (!ready && finishingCanceledPreparation) continue;
            lock (Gate) return !stopped && ready && (package != null || legacy) ? CreateUse(document, "prepared") : null;
          }
        } finally {
          lock (Gate) {
            waiters--;
            if (waiters == 0 && ReferenceEquals(preparation, pending)) {
              if (pending.IsCompleted) {
                preparation = null;
                preparationCancellation.Dispose();
                preparationCancellation = null;
              }
              else if (cancellation.IsCancellationRequested) preparationCancellation.Cancel();
            }
          }
        }
      }
    }

    /// <summary>Preserves the synchronous direct-image API while ordinary Markdown uses asynchronous document leases.</summary>
    internal static FormulaUse Acquire() {
      return AcquireAsync().GetAwaiter().GetResult();
    }

    /// <summary>Counts an active document while holding the manager gate.</summary>
    private static FormulaUse CreateUse(int document, string source) {
      users++;
      Trace("phase=lease;status=ready;document=" + document + ";source=" + (legacy ? "legacy" : source));
      return new FormulaUse(package?.IsBundled == true ? null : package?.Root);
    }

    /// <summary>Authenticates or prepares the signed version entirely off the UI thread, without a window.</summary>
    private static async Task<bool> PrepareForUseAsync(CancellationToken cancellation) {
      FormulaRuntimePackage cached = null;
      try {
        Trace("phase=prepare;status=begin");
        appRoot = Path.GetDirectoryName(typeof(FormulaRuntimeManager).Assembly.Location);
        bool signed = false;
        foreach (var marker in new[] { "FastGoTo.install.json", "FastGoTo.install.sig", "FastGoTo.formula.json", "FastGoTo.formula.sig" }) {
          try { File.GetAttributes(Path.Combine(appRoot, marker)); signed = true; }
          catch (FileNotFoundException) { }
          catch (DirectoryNotFoundException) { }
        }
        cancellation.ThrowIfCancellationRequested();
        if (!signed) {
          lock (Gate) {
            if (stopped) return false;
            legacy = true;
            return true;
          }
        }
        using (var stream = typeof(FormulaRuntimeManager).Assembly.GetManifestResourceStream("FastGoTo.UpdatePublicKey.xml"))
        using (var reader = new StreamReader(stream)) publicKey = reader.ReadToEnd();
        release = FormulaRuntimePackage.ReadRelease(appRoot, publicKey);
        try {
          cached = release.Manifest.FormulaRuntime == null
            ? FormulaRuntimePackage.OpenBundled(appRoot, release, publicKey)
            : FormulaRuntimePackage.OpenLocal(release, publicKey, cancellation, Diagnostic);
        }
        catch (InvalidDataException) { /* Repair only the exact authenticated formula package. */ }
        if (release.Manifest.FormulaRuntime == null && cached == null)
          throw new InvalidDataException("FORMULA-RUNTIME code=metadata");
        if (cached != null) {
          cancellation.ThrowIfCancellationRequested();
          lock (Gate) {
            if (stopped) return false;
            package = cached;
            cached = null;
            return true;
          }
        }
        await PrepareAsync(cancellation, null).ConfigureAwait(false);
        return true;
      } catch (OperationCanceledException) {
        Trace("phase=prepare;status=canceled");
        return false;
      } catch (Exception error) {
        Trace("phase=prepare;status=failed");
        ReportFailure(error);
        return false;
      } finally {
        cached?.Dispose();
      }
    }

    /// <summary>Downloads the authenticated version and commits its retained lease after cancellation checks.</summary>
    internal static async Task PrepareAsync(CancellationToken cancellation, Action<long> progress) {
      FormulaRuntimePackage prepared = null;
      using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Lifetime.Token)) {
        try {
          var configuration = SourceConfiguration.Load(Path.Combine(appRoot, "FastGoToSetup.sources.json"));
          prepared = await FormulaRuntimePackage.PrepareAsync(appRoot, configuration, publicKey, linked.Token,
            release, progress, Diagnostic).ConfigureAwait(false);
          linked.Token.ThrowIfCancellationRequested();
          lock (Gate) {
            if (stopped) throw new OperationCanceledException(linked.Token);
            package = prepared;
            prepared = null;
          }
        } finally {
          prepared?.Dispose();
        }
      }
    }

    /// <summary>Uses the existing opt-in timing switch without emitting normal-operation traces.</summary>
    private static Action<string> Diagnostic => AppUpdates.DiagnosticTimingEnabled ? Trace : (Action<string>)null;

    /// <summary>Allocates a process-local document number, unrelated to script and license identity.</summary>
    internal static int NextDiagnosticDocument() {
      return AppUpdates.DiagnosticTimingEnabled ? Interlocked.Increment(ref diagnosticDocuments) : 0;
    }

    /// <summary>Writes capped fixed-field diagnostics without formulas, paths, endpoints or credentials.</summary>
    internal static void Trace(string fields) {
      if (!AppUpdates.DiagnosticTimingEnabled || fields == null || fields.Length > 320) return;
      foreach (var character in fields)
        if (!(character >= 'a' && character <= 'z' || character >= 'A' && character <= 'Z' ||
            character >= '0' && character <= '9' || character == '=' || character == ';' || character == '-')) return;
      var sequence = Interlocked.Increment(ref diagnosticRecords);
      if (sequence > 257) return;
      if (sequence == 257) fields = "phase=limit;status=truncated";
      try {
        Log.log.Info("FORMULA-TIMING runId=" + Program.StartupId + ";sequence=" + sequence +
          ";sinceStartMs=" + Program.StartupClock.ElapsedMilliseconds + ";" + fields);
      } catch { }
    }

    /// <summary>Logs only a fixed operational code, excluding formulas, private paths and exception payloads.</summary>
    internal static void ReportFailure(Exception error) {
      const string prefix = "FORMULA-RUNTIME code=";
      var message = error.Message ?? "";
      var code = message.StartsWith(prefix, StringComparison.Ordinal) ? message.Substring(prefix.Length) : "prepare";
      Log.ErrorOnlyLog(prefix + (FailureCodes.Contains(code) ? code : "prepare"));
    }

    /// <summary>Stops future preparation while retaining package identities until active requests return.</summary>
    internal static void Stop() {
      Trace("phase=lifecycle;status=stopping");
      FormulaRuntimePackage retained = null;
      lock (Gate) {
        stopped = true;
        if (users == 0) { retained = package; package = null; }
      }
      Lifetime.Cancel();
      retained?.Dispose();
    }

    /// <summary>Keeps the prepared cache available for one complete document or direct formula render.</summary>
    internal sealed class FormulaUse : IDisposable {
      internal readonly string RuntimeRoot;
      private int disposed;

      /// <summary>Binds a document to the verified cache, or to the legacy local dependency resolver.</summary>
      internal FormulaUse(string runtimeRoot) {
        RuntimeRoot = runtimeRoot;
      }

      /// <summary>Releases the final package lease only after shutdown and all active uses have completed.</summary>
      public void Dispose() {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        FormulaRuntimePackage retained = null;
        lock (Gate) {
          users--;
          if (stopped && users == 0) { retained = package; package = null; }
        }
        retained?.Dispose();
      }
    }
  }
}
