using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace fast {
  // Fixed install lifecycle effects; only the native installer constructs the live transport.
  internal sealed class ScriptPackageRuntime {
    private readonly Func<string, JObject, JObject> effects;
    private readonly Func<string> generation;
    private readonly Action<string[]> reconcile;
    private readonly Action<string, string, ScriptPackageReceipts.Snapshot> project;
    internal ScriptPackageRuntime(Func<string, JObject, JObject> effects, Func<string> generation, Action<string[]> reconcile,
      Action<string, string, ScriptPackageReceipts.Snapshot> project) {
      this.effects = effects ?? throw new ArgumentNullException(nameof(effects)); this.generation = generation ?? throw new ArgumentNullException(nameof(generation));
      this.reconcile = reconcile ?? throw new ArgumentNullException(nameof(reconcile)); this.project = project ?? throw new ArgumentNullException(nameof(project));
    }
    internal static ScriptPackageRuntime Live() => new ScriptPackageRuntime(
      (operation, payload) => ConfigurationRuntimeEffects.Invoke(operation, payload), () => ConfigurationRuntimeBridge.Generation,
      paths => ScriptConfigurationService.ReconcileInstalled(paths), ScriptPackageReceipts.Project);
    internal string Generation => generation();
    internal void RequireCurrent(string expected) {
      if (expected == null || Generation != expected) throw new IOException("Runtime session changed. Preview the package again.");
    }
    internal JObject Call(string operation, JObject payload = null) {
      try { return effects(operation, payload ?? new JObject()); }
      catch (ConfigurationRuntimeEffects.ConfigurationRuntimeException error) when (error.Code == "PACKAGE_LIFECYCLE_UNMANAGED" || error.Code == "PACKAGE_INSTALL_BUSY") {
        throw new InvalidOperationException(error.Code == "PACKAGE_LIFECYCLE_UNMANAGED"
          ? "Installation refused: an affected script's existing callbacks cannot be safely stopped."
          : "An affected script or configuration change is still running. Wait for it to finish, then retry.");
      }
    }
    internal JObject Capabilities() {
      var result = Call("packageInstallCapabilities");
      if ((int?)result["version"] != 1 || (bool?)result["atomicReload"] != true || (bool?)result["sessionRecovery"] != true)
        throw new InvalidOperationException("The running Node runtime does not support coordinated package installation.");
      return result;
    }
    /// <summary>Data packages require the matching snapshot, import and startup-recovery protocol.</summary>
    internal void RequireDataCapabilities(bool sqliteRecovery = false) {
      var capabilities = Capabilities();
      if ((int?)capabilities["redisData"] != 1 || sqliteRecovery && (bool?)capabilities["packageDataSqliteRecovery"] != true)
        throw new InvalidOperationException("The running Node runtime does not support Redis data packages or SQLite recovery.");
    }
    /// <summary>Utility packages require the matching authenticated facade binding protocol.</summary>
    internal void RequireUtilityCapabilities() {
      var capability = Capabilities()["packageUtilities"];
      if (capability?.Type != JTokenType.Integer || (int)capability != 1) throw new InvalidOperationException("The running Node runtime does not support package utility bindings.");
    }
    internal void Reconcile(IEnumerable<string> paths) => reconcile(paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    internal void Project(string root, string library, ScriptPackageReceipts.Snapshot receipt) => project(root, library, receipt);
    internal static string[] Affected(JObject reply) {
      if (!(reply["affectedFiles"] is JArray paths) || paths.Count > 20000 || paths.Any(p => p.Type != JTokenType.String))
        throw new InvalidDataException("Runtime did not return a bounded installation dependency closure.");
      var result = paths.Select(p => (string)p).ToArray();
      if (result.Any(p => p.Length == 0 || p.Length > 4096 || !Path.IsPathRooted(p) || !ConfigurationRuntimeEffects.IsConfiguredSource(p)))
        throw new InvalidDataException("Runtime returned an invalid installation dependency closure.");
      return result.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Called after a new admitted runtime generation is published, before preparing Host bindings.
    // Only the already-confirmed interrupted action can resume; a live same-generation installation is never aborted here.
    private static int recovering;
    private sealed class DeferredCompletion { internal JObject Begin; internal string Token, Epoch; internal bool? Committed; }
    private static readonly object DeferredGate = new object();
    private static DeferredCompletion deferred;
    internal static void Defer(JObject begin, string token, string epoch, bool? committed = null) {
      lock (DeferredGate) deferred = new DeferredCompletion { Begin = (JObject)begin.DeepClone(), Token = token, Epoch = epoch, Committed = committed };
    }
    internal static void RecoverDeferred(ScriptPackageRuntime runtime) {
      lock (DeferredGate) if (deferred == null) return;
      RecoverWithRuntime(runtime);
    }
    internal static void RecoverPending() => RecoverWithRuntime(Live());
    internal static void RecoverWithRuntime(ScriptPackageRuntime runtime) {
      if (Interlocked.CompareExchange(ref recovering, 1, 0) != 0) return;
      try {
        JObject capabilities;
        try { capabilities = runtime.Capabilities(); } catch { return; } // Older runtime cannot have this protocol's pending lease.
        DeferredCompletion retry;
        lock (DeferredGate) retry = deferred;
        var pending = capabilities["pending"] as JObject;
        // Without an admission reply Host cannot have started a source transaction.
        if (retry != null && retry.Token == null && pending == null) {
          lock (DeferredGate) if (deferred == retry) deferred = null;
          return;
        }
        // Runtime already completed: query its immutable result, never require pre-hook bytes or replay hooks.
        if (retry != null && retry.Token != null && retry.Committed.HasValue && pending == null) {
          var saved = retry.Begin; var finished = retry.Committed.Value;
          JObject reply = null;
          if (retry.Epoch == runtime.Generation) {
            reply = runtime.Call("completePackageInstall", new JObject { ["installationId"] = saved["installationId"], ["token"] = retry.Token, ["committed"] = finished });
            if ((string)reply["installationId"] != (string)saved["installationId"] || (bool?)reply["reloaded"] != finished && !(finished && (bool?)reply["reloadFailed"] == true))
              throw new IOException("Completed installation acknowledgement remains unavailable.");
          }
          if (finished) {
            var savedRoot = (string)saved["destinationRoot"]; var savedLibrary = (string)saved["libraryId"];
            runtime.Project(savedRoot, savedLibrary, ScriptPackageReceipts.Read(savedRoot, savedLibrary));
            var currentPaths = ((JArray)saved["files"]).Select(p => Path.Combine(savedRoot, ((string)p).Replace('/', Path.DirectorySeparatorChar)));
            if (reply?["affectedFiles"] is JArray closure) currentPaths = currentPaths.Concat(closure.Where(p => p.Type == JTokenType.String).Select(p => (string)p));
            runtime.Reconcile(currentPaths.Where(ConfigurationRuntimeEffects.IsConfiguredSource));
          }
          lock (DeferredGate) if (deferred == retry) deferred = null;
          return;
        }
        if (retry != null) {
          if (pending != null && (string)pending["installationId"] != (string)retry.Begin["installationId"])
            throw new IOException("A different installation is pending; recovery remains blocked.");
          pending = (JObject)retry.Begin.DeepClone();
        } else if (pending == null || (bool?)pending["recoveryRequired"] != true) return;
        var root = (string)pending["destinationRoot"]; var library = (string)pending["libraryId"]; var id = (string)pending["installationId"];
        if (!Guid.TryParseExact(id, "N", out _) || !ConfigurationRuntimeBridge.Uuid(library) || string.IsNullOrEmpty(root) ||
          !Settings.NodeProjectRoots.Any(p => string.Equals(Path.GetFullPath(p).TrimEnd('\\', '/'), root, StringComparison.OrdinalIgnoreCase)) ||
          ScriptPackageService.LibraryId(root) != library || !(pending["files"] is JArray files) || files.Count == 0 || files.Count > ScriptPackageService.MaxEntries ||
          !(pending["beforeHashes"] is JObject before) || before.Count != files.Count)
          throw new InvalidDataException("Interrupted package installation requires authenticated recovery.");
        var begin = new JObject { ["installationId"] = id, ["libraryId"] = library, ["destinationRoot"] = root,
          ["files"] = files.DeepClone(), ["receiptSha256"] = pending["receiptSha256"]?.DeepClone() ?? JValue.CreateNull(), ["beforeHashes"] = before.DeepClone() };
        if (pending["dataToken"] != null) {
          begin["dataToken"] = pending["dataToken"].DeepClone(); begin["dataDigest"] = pending["dataDigest"]?.DeepClone(); begin["overwriteData"] = pending["overwriteData"]?.DeepClone();
        }
        bool committed;
        using (ScriptPackageHostBarrier.Read()) {
          var receipt = ScriptPackageReceipts.Read(root, library);
          committed = (string)receipt.Document["installationId"] == id;
          if (!committed) {
            if (receipt.Sha256 != (string)pending["receiptSha256"]) throw new IOException("Interrupted package receipt changed; recovery remains blocked.");
            var proof = new ScriptPackageInstallPreview { DestinationRoot = root, LibraryId = library, ReceiptSha256 = receipt.Sha256 };
            foreach (var token in files) {
              var path = token.Type == JTokenType.String ? (string)token : null; ScriptPackageService.ValidatePath(path);
              var value = before[path];
              if (value == null || value.Type != JTokenType.Null && (value.Type != JTokenType.String ||
                  !System.Text.RegularExpressions.Regex.IsMatch((string)value, "^[0-9a-f]{64}$"))) throw new InvalidDataException("Invalid interrupted installation snapshot.");
              proof.BeforeHashes.Add(path, value.Type == JTokenType.Null ? null : (string)value);
            }
            ScriptPackageFileTransaction.VerifyBefore(proof);
          } else {
            // A sealed commit marker proves acquisition, not that a later editor left the source untouched.
            var proof = new ScriptPackageInstallPreview { DestinationRoot = root, LibraryId = library, ReceiptSha256 = receipt.Sha256 };
            foreach (var hash in ((JObject)receipt.Document["afterHashes"]).Properties()) proof.BeforeHashes.Add(hash.Name, (string)hash.Value);
            ScriptPackageFileTransaction.VerifyBefore(proof);
            runtime.Project(root, library, receipt);
          }
        }
        var currentGeneration = runtime.Generation;
        var tokenValue = retry?.Epoch == currentGeneration && (bool?)capabilities["pending"]?["recoveryRequired"] != true ? retry.Token : null;
        JObject completed = null;
        // A completed old generation has already run its ordinary startup recovery. Never replay its hooks.
        if (retry == null || retry.Epoch == currentGeneration || capabilities["pending"] is JObject) {
          if (tokenValue == null) {
            var rebound = runtime.Call("beginPackageInstall", begin);
            tokenValue = (string)rebound["token"];
            if ((string)rebound["installationId"] != id || !ConfigurationRuntimeBridge.Uuid(tokenValue) || (bool?)rebound["quiescenceAcknowledged"] != true)
              throw new InvalidDataException("Interrupted package runtime recovery is unavailable.");
          }
          completed = runtime.Call("completePackageInstall", new JObject { ["installationId"] = id, ["token"] = tokenValue, ["committed"] = committed });
          if ((string)completed["installationId"] != id || (bool?)completed["reloaded"] != committed && !(committed && (bool?)completed["reloadFailed"] == true)) throw new IOException("Interrupted package reload remains unconfirmed.");
        }
        if (committed) runtime.Reconcile((completed == null ? new string[0] : Affected(completed)).Concat(files.Select(p => Path.Combine(root, ((string)p).Replace('/', Path.DirectorySeparatorChar)))));
        lock (DeferredGate) if (deferred == retry) deferred = null;
      } finally { Volatile.Write(ref recovering, 0); }
    }
  }
}
