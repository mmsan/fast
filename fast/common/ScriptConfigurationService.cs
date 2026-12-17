using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using fast.cmds;
using Grpc.Core;
using Microsoft.Win32.SafeHandles;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>
  /// Compatibility surface for existing host callers. Runtime is the sole configuration authority.
  /// This facade contains no inventory parser, config SQL, draft, save/import/export, trust planner or fallback UI.
  /// Package privacy helpers remain available because the separate installer still uses them.
  /// </summary>
  internal static class ScriptConfigurationService {
    internal const string ChangedTopic = "scriptConfigurationChanged";
    private static readonly object BindingsGate = new object();
    private static readonly HashSet<CmdBean> Pending = new HashSet<CmdBean>();
    private static string pendingGeneration;

    internal static JObject ParseObject(string json) => ConfigurationRuntimeBridge.Parse(json);
    internal static bool Open(string file) => ConfigurationRuntimeEffects.Open(file);

    private static readonly object SelectionGate = new object();
    private static readonly HashSet<CmdBean> SelectionPending = new HashSet<CmdBean>();

    private static Task preparation = Task.CompletedTask;
    private static bool preparingBindings, preparationRequested, readinessRequested;
    private static string preparedGeneration;
    private static readonly HashSet<Action> DeferredActions = new HashSet<Action>();
    private static readonly object DisplayGate = new object();
    private static JObject cachedDisplay;
    private static string DisplayCachePath => Path.Combine(App.binDirectory, "data", "script-display-cache.bin");
    private static byte[] DisplayCacheEntropy => Encoding.UTF8.GetBytes("Fast.ScriptDisplayCache.v1\n" +
      Path.GetFullPath(App.binDirectory).ToUpperInvariant() + "\n" + Settings.NodeProjectRoot + "\n" + Settings.NodeRuntimeProjectRoot);

    /// <summary>Loads display metadata only; cached values never authorize script effects.</summary>
    private static JObject ReadDisplayCache() {
      lock (DisplayGate) {
        if (cachedDisplay != null) return cachedDisplay;
        byte[] encrypted = null, plain = null;
        try {
          var file = new FileInfo(DisplayCachePath);
          if (file.Exists && file.Length <= 8 * 1024 * 1024 + 1024) {
            encrypted = File.ReadAllBytes(file.FullName);
            plain = ProtectedData.Unprotect(encrypted, DisplayCacheEntropy, DataProtectionScope.CurrentUser);
            return cachedDisplay = ConfigurationRuntimeBridge.Parse(Encoding.UTF8.GetString(plain));
          }
        } catch { /* Unauthenticated state is never used; background discovery rebuilds the cache. */ }
        finally { HostDataProtection.Clear(encrypted); HostDataProtection.Clear(plain); }
        return cachedDisplay = new JObject();
      }
    }

    /// <summary>Applies locally cached aliases while commands enter the search catalog.</summary>
    internal static void ApplyCachedAliases(IEnumerable<CmdBean> commands) {
      var cache = ReadDisplayCache();
      foreach (var command in commands) {
        if (string.IsNullOrEmpty(command.FilePath)) continue;
        var metadata = cache.GetValue(command.FilePath, StringComparison.OrdinalIgnoreCase) as JObject;
        var aliases = metadata?["aliases"] as JObject;
        var value = aliases?[command.ExecutionChild];
        command.SetConfiguredAlias(value?.Type == JTokenType.String && ((string)value).Length <= 8192 &&
          ((string)value).IndexOf('\0') < 0 ? (string)value : null);
      }
    }

    /// <summary>Uses persisted disabled state only to omit text indexes, never to authorize execution.</summary>
    internal static bool IsCachedDisabled(CmdBean command) {
      if (string.IsNullOrEmpty(command.FilePath)) return false;
      var metadata = ReadDisplayCache().GetValue(command.FilePath, StringComparison.OrdinalIgnoreCase) as JObject;
      return metadata?["state"]?.Type == JTokenType.String && (string)metadata["state"] == "disabled" &&
        NeedsRuntime(command.FilePath);
    }

    /// <summary>Atomically saves display metadata next to command caches and refreshes affected names.</summary>
    private static void CacheDisplayMetadata(IEnumerable<JObject> features, bool replaceAll) {
      var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      lock (DisplayGate) {
        var prior = ReadDisplayCache();
        var next = replaceAll ? new JObject() : (JObject)prior.DeepClone();
        foreach (var feature in features) {
          var file = (string)feature["file"];
          if (string.IsNullOrEmpty(file) || file.Length > 32767 || !(feature["aliases"] is JObject aliases) ||
              feature["allowed"]?.Type != JTokenType.Boolean || feature["state"]?.Type != JTokenType.String) continue;
          var names = new JObject();
          foreach (var alias in aliases.Properties()) {
            if (alias.Name.Length <= 8192 && alias.Value.Type == JTokenType.String &&
                ((string)alias.Value).Length <= 8192 && ((string)alias.Value).IndexOf('\0') < 0)
              names[alias.Name] = (string)alias.Value;
          }
          var old = next.Property(file, StringComparison.OrdinalIgnoreCase);
          old?.Remove();
          next[file] = new JObject {
            ["aliases"] = names, ["availableForDisplay"] = feature["availableForDisplay"]?.Type == JTokenType.Boolean ? (bool)feature["availableForDisplay"] : (bool)feature["allowed"],
            ["state"] = (string)feature["state"], ["configurationState"] = (string)feature["configurationState"]
          };
        }
        foreach (var file in prior.Properties().Select(item => item.Name).Concat(next.Properties().Select(item => item.Name)).Distinct(StringComparer.OrdinalIgnoreCase))
          if (!JToken.DeepEquals(prior.GetValue(file, StringComparison.OrdinalIgnoreCase), next.GetValue(file, StringComparison.OrdinalIgnoreCase))) changed.Add(file);
        if (changed.Count == 0) return;
        cachedDisplay = next;
        var temporary = DisplayCachePath + ".tmp";
        byte[] plain = null, encrypted = null;
        try {
          Directory.CreateDirectory(Path.GetDirectoryName(DisplayCachePath));
          plain = Encoding.UTF8.GetBytes(next.ToString(Newtonsoft.Json.Formatting.None));
          if (plain.Length > 8 * 1024 * 1024) throw new InvalidDataException("Display cache exceeds its size limit.");
          encrypted = ProtectedData.Protect(plain, DisplayCacheEntropy, DataProtectionScope.CurrentUser);
          File.WriteAllBytes(temporary, encrypted);
          if (File.Exists(DisplayCachePath)) File.Replace(temporary, DisplayCachePath, null);
          else File.Move(temporary, DisplayCachePath);
        } catch (Exception error) { Log.Error(error); }
        finally {
          HostDataProtection.Clear(plain); HostDataProtection.Clear(encrypted);
          try { if (File.Exists(temporary)) File.Delete(temporary); } catch { /* Cache cleanup cannot fail a saved configuration. */ }
        }
      }
      Search.Default().RefreshDisplayAliases(changed);
      Search.Browser().RefreshDisplayAliases(changed);
    }

    /// <summary>Updates display metadata when the runtime reports a committed configuration change.</summary>
    internal static void CacheDisplayMetadata(string file) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      if (!NeedsRuntime(file)) return;
      var binding = File.Exists(file) ? Query(file) : new JObject {
        ["file"] = Path.GetFullPath(file), ["aliases"] = new JObject(), ["allowed"] = false, ["state"] = "disabled"
      };
      CacheDisplayMetadata(new[] { binding }, false);
    }
    /// <summary>Defers activation until configuration discovery succeeds; this is not an execution permission.</summary>
    internal static bool DeferUntilReady(Action action) {
      if (string.IsNullOrWhiteSpace(Settings.NodeProjectRoot)) return false;
      lock (BindingsGate) {
        if (preparedGeneration != null && preparedGeneration == ConfigurationRuntimeBridge.Generation) return false;
        DeferredActions.Add(action);
        readinessRequested = true;
        if (!preparingBindings) PrepareBindings();
      }
      return true;
    }
    /// <summary>Reports completed discovery for the current authenticated Host/Node generation only.</summary>
    internal static bool IsPreparedForCurrentGeneration() {
      lock (BindingsGate) {
        var generation = ConfigurationRuntimeBridge.Generation;
        return generation != null && preparedGeneration == generation;
      }
    }
    /// <summary>Coalesces discovery requests into one background worker without blocking catalog loading.</summary>
    internal static Task PrepareBindings() {
      lock (BindingsGate) {
        if (string.IsNullOrWhiteSpace(Settings.NodeProjectRoot) || ConfigurationRuntimeBridge.Generation == null) return Task.CompletedTask;
        preparationRequested = true;
        if (!preparingBindings) {
          preparingBindings = true;
          // Blocking Node discovery re-enters Host RPC; keep it off the pool that dispatches those replies.
          preparation = Task.Factory.StartNew(RunPreparation, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        return preparation;
      }
    }
    /// <summary>Drains newly requested discovery once; failures alone never schedule another attempt.</summary>
    private static void RunPreparation() {
      while (true) {
        lock (BindingsGate) {
          preparationRequested = false;
          readinessRequested = false;
        }
        PrepareBindingsCore();
        lock (BindingsGate) {
          if (preparationRequested || readinessRequested &&
              (preparedGeneration == null || preparedGeneration != ConfigurationRuntimeBridge.Generation)) continue;
          preparingBindings = false;
          return;
        }
      }
    }
    /// <summary>Prepares catalog placeholders after the runtime publishes its authenticated generation.</summary>
    private static void PrepareBindingsCore() {
      string epoch = null;
      var phase = "generation";
      var watch = Stopwatch.StartNew();
      AppUpdates.StartupDiagnostic("configuration-prepare-" + phase, 0, "begin");
      try {
        using var packageRead = ScriptPackageHostBarrier.Read();
        // Recovery needs an admitted runtime; inspect requests preparation when its generation is available.
        epoch = ConfigurationRuntimeBridge.Generation;
        if (epoch == null) {
          AppUpdates.StartupDiagnostic("configuration-prepare-" + phase, watch.ElapsedMilliseconds, "blocked", "GENERATION_UNAVAILABLE");
          return;
        }
        AppUpdates.StartupDiagnostic("configuration-prepare-" + phase, watch.ElapsedMilliseconds);
        phase = "recovery"; watch.Restart();
        AppUpdates.StartupDiagnostic("configuration-prepare-" + phase, 0, "begin");
        ScriptPackageRuntime.RecoverPending();
        AppUpdates.StartupDiagnostic("configuration-prepare-" + phase, watch.ElapsedMilliseconds);
        if (PreparationGenerationChanged(epoch, phase, watch)) return;
        phase = "rpc"; watch.Restart();
        AppUpdates.StartupDiagnostic("configuration-prepare-" + phase, 0, "begin");
        var result = ConfigurationRuntimeEffects.Invoke("prepareBindings", expectedGeneration: epoch);
        AppUpdates.StartupDiagnostic("configuration-prepare-" + phase, watch.ElapsedMilliseconds);
        if (PreparationGenerationChanged(epoch, phase, watch)) return;
        phase = "display"; watch.Restart();
        if (!(result["features"] is JArray features) || features.Count > 20000) throw new InvalidDataException();
        CacheDisplayMetadata(features.OfType<JObject>(), true);
        var additions = new List<CmdBean>();
        foreach (var feature in features.OfType<JObject>()) {
          if ((string)feature["state"] != "conflict" && (string)feature["configurationState"] != "needs-configuration" && (string)feature["configurationState"] != "needs-adjustment") continue;
          if ((string)feature["state"] == "disabled") continue;
          var file = (string)feature["file"];
          if (!ConfigurationRuntimeEffects.IsConfiguredSource(file)) continue;
          var name = (string)feature["name"];
          if (name == null || name.Length > 8192) continue;
          additions.Add(new CmdBean { WhatEnum = CmdWhatEnum.Js, FilePath = file, Executor = file,
            Name = name, IcoString = IconFont.js, Tip = "", Tips = BlockedHint(feature) });
        }
        lock (BindingsGate) {
          // The generation is routing metadata only. Bind still obtains a fresh runtime decision.
          if (PreparationGenerationChanged(epoch, phase, watch)) return;
          foreach (var prior in Pending) prior.isInvalid = true;
          Pending.Clear(); pendingGeneration = epoch;
          foreach (var command in additions) Pending.Add(command);
          if (PreparationGenerationChanged(epoch, phase, watch)) {
            foreach (var command in Pending) command.isInvalid = true;
            Pending.Clear(); pendingGeneration = null; return;
          }
        }
        AppUpdates.StartupDiagnostic("configuration-prepare-" + phase, watch.ElapsedMilliseconds);
        if (PreparationGenerationChanged(epoch, phase, watch)) return;
        phase = "catalog"; watch.Restart();
        Search.Default().Refresh(true);
        if (additions.Count > 0) Search.Default().Add(additions);
        else Search.Default().WarmIndexes();
        AppUpdates.StartupDiagnostic("configuration-prepare-" + phase, watch.ElapsedMilliseconds);
        phase = "publish"; watch.Restart();
        Action[] actions;
        lock (BindingsGate) {
          if (PreparationGenerationChanged(epoch, phase, watch)) return;
          preparedGeneration = epoch;
          actions = DeferredActions.ToArray();
          DeferredActions.Clear();
        }
        AppUpdates.StartupDiagnostic("configuration-prepare-" + phase, watch.ElapsedMilliseconds);
        var activation = Stopwatch.StartNew();
        AppUpdates.StartupDiagnostic("configuration-activate", 0, "begin");
        foreach (var action in actions) {
          var actionPhase = action == (Action)loader.HotkeyCmd.Init ? "configuration-activate-hotkeys" :
            action == (Action)TaskInit.Init ? "configuration-activate-schedules" :
            action == (Action)loader.Js.RunStartupCommands ? "configuration-activate-startup" :
            action == (Action)TaskThread.ConfirmStartupAfterServicesReady ? "configuration-activate-health" :
            "configuration-activate-other";
          try { AppUpdates.MeasureStartup(actionPhase, action); } catch (Exception error) { Log.Error(error); }
        }
        AppUpdates.StartupDiagnostic("configuration-activate", activation.ElapsedMilliseconds);
      } catch (Exception error) {
        var code = error is ConfigurationRuntimeEffects.ConfigurationRuntimeException runtime ? runtime.Code :
          error is RpcException rpc && Enum.IsDefined(typeof(StatusCode), rpc.StatusCode) ? "RPC_" + rpc.StatusCode :
          error is InvalidDataException ? "PREPARATION_DATA_INVALID" : error is IOException ? "PREPARATION_IO_FAILED" :
          error is UnauthorizedAccessException ? "PREPARATION_ACCESS_DENIED" : "CONFIGURATION_PREPARATION_FAILED";
        AppUpdates.StartupDiagnostic("configuration-prepare-" + phase, watch.ElapsedMilliseconds, "failed", code);
        lock (BindingsGate) {
          // An obsolete request cannot invalidate placeholders belonging to another generation.
          if (pendingGeneration == epoch) {
            foreach (var command in Pending) command.isInvalid = true;
            Pending.Clear(); pendingGeneration = null;
          }
        }
        // Fail closed at each execution/schedule query; never revive persisted host configuration decisions.
      }
    }

    /// <summary>Reports a superseded preparation without exposing its session or generation identifier.</summary>
    private static bool PreparationGenerationChanged(string epoch, string phase, Stopwatch watch) {
      if (epoch == ConfigurationRuntimeBridge.Generation) return false;
      AppUpdates.StartupDiagnostic("configuration-prepare-" + phase, watch.ElapsedMilliseconds, "abandoned", "GENERATION_CHANGED");
      return true;
    }

    private static bool NeedsRuntime(string file) {
      if (string.IsNullOrEmpty(file)) return false;
      var extension = Path.GetExtension(file);
      if (!new[] { ".js", ".mjs", ".cjs" }.Contains(extension, StringComparer.OrdinalIgnoreCase)) return false;
      try {
        var full = Path.GetFullPath(file);
        var runtime = Path.GetFullPath(Settings.NodeRuntimeProjectRoot);
        if (string.Equals(full, Path.Combine(runtime, "watch", "fast-watch.js"), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(full, Path.Combine(runtime, "node-init", "full-screen-bridge.js"), StringComparison.OrdinalIgnoreCase)) return false;
        // Preserve the legacy non-feature JS contract. This is a target boundary only; Node decides every feature state.
        return Settings.NodeProjectRoots.Concat(new[] { Settings.NodeRuntimePackageRoot }).Where(root => !string.IsNullOrWhiteSpace(root)).Any(root =>
          ScriptFeatureMetadata.Categories.Any(category => full.StartsWith(Path.GetFullPath(Path.Combine(root, category)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
      } catch { return true; }
    }
    internal static bool IsConfigurationSource(string file) => NeedsRuntime(file);
    private static JObject Query(string file, string sourceCron = null, string child = null, string sourceName = null, string expectedGeneration = null) {
      if (SettingsService.RecoveryRequired || ConfigurationRuntimeBridge.HasPendingUnifiedRecovery())
        throw new InvalidOperationException("BACKUP_RESTORE_PENDING");
      using var packageRead = ScriptPackageHostBarrier.Read();
      if (string.IsNullOrEmpty(file)) throw new InvalidDataException();
      var body = new JObject { ["file"] = Path.GetFullPath(file) };
      if (sourceCron != null) body["sourceCron"] = sourceCron;
      if (child != null) body["child"] = child;
      if (sourceName != null) body["sourceName"] = sourceName;
      var result = ConfigurationRuntimeEffects.Invoke("queryExecution", body, expectedGeneration);
      if (!string.Equals((string)result["file"], Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase) ||
          !ConfigurationRuntimeBridge.Uuid((string)result["id"]) || !(result["allowed"]?.Type == JTokenType.Boolean)) throw new InvalidDataException();
      return result;
    }
    internal static bool AllowsExecution(string file) {
      if (!NeedsRuntime(file)) return true;
      try { return (bool?)Query(file)["allowed"] == true; } catch { return false; }
    }
    internal static bool AllowsScheduling(string file) => AllowsExecution(file);
    /// <summary>Joins runtime discovery and captures one current authorization snapshot for hotkey registration.</summary>
    internal static HashSet<string> AllowedHotkeyFiles() {
      using var packageRead = ScriptPackageHostBarrier.Read();
      var result = ConfigurationRuntimeEffects.Invoke("prepareBindings");
      if (!(result["features"] is JArray features) || features.Count > 20000) throw new InvalidDataException();
      var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var feature in features) {
        if (!(feature is JObject binding) || binding["file"]?.Type != JTokenType.String ||
            binding["allowed"]?.Type != JTokenType.Boolean) throw new InvalidDataException();
        var file = (string)binding["file"];
        if (string.IsNullOrWhiteSpace(file) || file.Length > 32767 || !Path.IsPathRooted(file)) throw new InvalidDataException();
        if ((bool)binding["allowed"] && ConfigurationRuntimeBridge.Uuid((string)binding["id"]))
          allowed.Add(Path.GetFullPath(file));
      }
      return allowed;
    }
    internal static bool BeforeExecute(CmdBean command) {
      if (!NeedsRuntime(command.FilePath)) return true;
      try {
        var generation = ConfigurationRuntimeBridge.Generation;
        var binding = Query(command.FilePath);
        if (generation == null || generation != ConfigurationRuntimeBridge.Generation) return false;
        if ((bool?)binding["allowed"] == true) return true;
        if (!command.IsAuto) {
          if ((string)binding["state"] == "enabled" && (string)binding["configurationState"] == "needs-configuration")
            ConfigurationRuntimeEffects.PromptConfigurationRequired(binding, generation);
          else Open(command.FilePath);
        }
      } catch { /* No valid current binding means no execution and no guessed field locator. */ }
      return false;
    }
    /// <summary>Defers script selection effects until a fresh authorization for the visible selection arrives.</summary>
    internal static bool SelectionBlocked(CmdBean command, Action onAllowed) {
      if (!NeedsRuntime(command.FilePath)) return false;
      var window = App.mainWindow;
      if (window == null || window.Dispatcher.HasShutdownStarted || window.Dispatcher.HasShutdownFinished) return true;
      if (window.Dispatcher.CheckAccess()) DeferSelection(window, command, onAllowed);
      else window.Dispatcher.BeginInvoke(new Action(() => DeferSelection(window, command, onAllowed)));
      return true;
    }
            private static string BlockedHint(JObject binding, Exception error = null) {
            if (error is ConfigurationRuntimeEffects.ConfigurationRuntimeException reply) {
              if (reply.Code == "IDENTITY_INVALID" || reply.Code == "NOT_FOUND") return I18n.T("The selected script is unavailable or not registered. Press F1 to open configuration.");
              if (reply.Code == "IDENTITY_CONFLICT") return "Script identity conflicts or needs verification. Press F1 to inspect configuration.";
              if (reply.Code == "HOST_SESSION_EXPIRED") return I18n.T("The configuration session changed. Wait for reconnection and try again.");
              if (reply.Code != "CONFIGURATION_NOT_READY") return I18n.T("The configuration request was rejected. Check Host and Node compatibility.");
            }
            if (error is Grpc.Core.RpcException rpc) {
              if (rpc.StatusCode == Grpc.Core.StatusCode.Unavailable) return "Configuration service unavailable. Reconnect Node and try again.";
              if (rpc.StatusCode == Grpc.Core.StatusCode.DeadlineExceeded) return I18n.T("The configuration request timed out. Try again.");
              return I18n.T("The configuration request was rejected. Check Host and Node compatibility.");
            }
            if (error is InvalidOperationException unavailable && unavailable.Message == "NodeServiceUnavailable")
                return "Configuration service unavailable. Reconnect Node and try again.";
            if (error is InvalidDataException) return I18n.T("The configuration response is invalid. Check Host and Node versions.");
            if (error != null && !(error is ConfigurationRuntimeEffects.ConfigurationRuntimeException pending && pending.Code == "CONFIGURATION_NOT_READY"))
                return I18n.T("The configuration request was rejected. Check Host and Node compatibility.");
            if (binding == null) return I18n.T("Configuration is still preparing. Try again shortly.");
            if ((string)binding["state"] == "disabled") return "Script is disabled. Press F1 to configure.";
            if ((string)binding["state"] == "conflict") return "Script identity conflicts or needs verification. Press F1 to inspect configuration.";
            if ((string)binding["configurationState"] == "needs-configuration" || (string)binding["configurationState"] == "needs-adjustment")
                return "Script needs configuration. Press F1 to configure.";
            return I18n.T("The selected script is unavailable or not registered. Press F1 to open configuration.");
        }
    /// <summary>Joins outstanding checks for the same command and applies only the current selection's answer.</summary>
    private static void DeferSelection(MainWindow window, CmdBean command, Action onAllowed) {
      var epoch = ConfigurationRuntimeBridge.Generation;
      var file = command.FilePath;
      var revision = window.ConfigurationSelectionRevision;
      if (command.isInvalid || !window.IsVisible || !ReferenceEquals(App.mainWindow, window) ||
          !ReferenceEquals(window.SelectedCmd, command)) return;
      if (epoch == null) {
        window.SetConfigurationSelectionTip(I18n.T("Configuration service unavailable. Reconnect Node and try again."));
        return;
      }
      lock (SelectionGate) if (!SelectionPending.Add(command)) return;
      Task.Run(async () => {
        JObject binding = null;
        Exception queryError = null;
        var released = false;
        try {
          try { binding = Query(file, expectedGeneration: epoch); }
          catch (Exception error) { queryError = error; }
          if (window.Dispatcher.HasShutdownStarted || window.Dispatcher.HasShutdownFinished) return;
          await window.Dispatcher.InvokeAsync(() => {
            lock (SelectionGate) SelectionPending.Remove(command);
            released = true;
            // This is a one-use fresh answer, never a positive permission cache.
            if (!ReferenceEquals(App.mainWindow, window) || !window.IsVisible || !ReferenceEquals(window.SelectedCmd, command) ||
                command.isInvalid || command.FilePath != file) return;
            if (revision != window.ConfigurationSelectionRevision || epoch != ConfigurationRuntimeBridge.Generation) {
              DeferSelection(window, command, onAllowed);
              return;
            }
            if (binding != null && (bool?)binding["allowed"] == true) {
              if (command.NeedsEncryptionPassword) {
                window.SetConfigurationSelectionTip(I18n.T("Encryption key not set. Press F1 to set it in Script Configuration."));
                return;
              }
              window.ClearConfigurationSelectionTip();
              onAllowed();
              return;
            }
            var tip = BlockedHint(binding, queryError);
            window.SetConfigurationSelectionTip(I18n.T(tip));
          });
        } catch { ConfigurationRuntimeEffects.TraceTiming("queryExecution", 0, 0, "selection-cancelled"); }
        finally { if (!released) lock (SelectionGate) SelectionPending.Remove(command); }
      });
    }

    /// <summary>Uses cached display state for candidates; cache misses query the current runtime without authorizing execution.</summary>
    internal static bool BindCandidate(CmdBean command, string epoch, Dictionary<string, JObject> bindings) {
      if (!NeedsRuntime(command.FilePath)) return true;
      try {
        var file = Path.GetFullPath(command.FilePath);
        if (!bindings.TryGetValue(file, out var binding)) {
          bindings[file] = null;
          binding = ReadDisplayCache().GetValue(file, StringComparison.OrdinalIgnoreCase) as JObject;
          if (binding?["availableForDisplay"]?.Type != JTokenType.Boolean || binding["state"]?.Type != JTokenType.String) {
            if (epoch == null || epoch != ConfigurationRuntimeBridge.Generation) return false;
            binding = Query(file, expectedGeneration: epoch);
            if (epoch != ConfigurationRuntimeBridge.Generation) return false;
          }
          bindings[file] = binding;
        }
        if (binding == null) return false;
        if ((string)binding["state"] == "disabled") return false;
        if ((bool?)(binding["availableForDisplay"] ?? binding["allowed"]) != true) {
          lock (BindingsGate) {
            if (Pending.Any(item => !item.isInvalid && string.Equals(item.FilePath, file, StringComparison.OrdinalIgnoreCase)))
              return Pending.Contains(command);
          }
          return string.IsNullOrEmpty(command.ExecutionChild);
        }
        lock (BindingsGate) if (Pending.Contains(command)) return false;
        if (binding["aliases"] is JObject aliases) {
          var token = aliases[command.ExecutionChild];
          var value = token?.Type == JTokenType.String ? (string)token : null;
          if (value == null || value.Length <= 8192 && value.IndexOf('\0') < 0) command.SetConfiguredAlias(value);
        }
        if (binding["cron"] != null && binding["cron"].Type == JTokenType.String && ((string)binding["cron"]).Length <= 256)
          command.Crontab = (string)binding["cron"];
        return true;
      } catch { return false; }
    }
    internal static string ResolveSchedule(string file, string sourceCron) {
      if (!NeedsRuntime(file)) return sourceCron;
      try {
        var result = Query(file, sourceCron);
        if ((bool?)result["allowed"] != true || result["cron"]?.Type != JTokenType.String) return null;
        var cron = (string)result["cron"]; return cron.Length <= 256 ? cron : null;
      } catch { return null; }
    }
    internal static void FileChanged(string file) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      try {
        ConfigurationRuntimeEffects.Invoke("fileChanged", new JObject { ["file"] = Path.GetFullPath(file) });
        var sources = new[] { file };
        if (file.EndsWith(".i18n.yml", StringComparison.OrdinalIgnoreCase)) {
          var stem = file.Substring(0, file.Length - ".i18n.yml".Length);
          sources = new[] { ".js", ".mjs", ".cjs" }.Select(extension => stem + extension).Where(File.Exists).ToArray();
        }
        foreach (var source in sources) ConfigurationRuntimeEffects.RefreshSource(Path.GetFullPath(source));
      }
      catch { /* Runtime remains fail closed until a current discovery snapshot exists. */ }
    }
    /// <summary>After Node completes its authorized reload, rebuild only affected Host bindings; never runs script bodies.</summary>
    internal static void ReconcileInstalled(IEnumerable<string> changedAndDependentPaths) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      var paths = changedAndDependentPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
      if (paths.Length > 20000 || paths.Any(path => !ConfigurationRuntimeEffects.IsConfiguredSource(path)))
        throw new InvalidDataException("Invalid installed source reconciliation.");
      I18nResources.InvalidatePackageResources(paths);
      var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var path in paths) {
        if (path.EndsWith(".i18n.yml", StringComparison.OrdinalIgnoreCase)) {
          var stem = path.Substring(0, path.Length - ".i18n.yml".Length);
          foreach (var extension in new[] { ".js", ".mjs", ".cjs" }) if (File.Exists(stem + extension)) sources.Add(stem + extension);
        } else if (new[] { ".js", ".mjs", ".cjs" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) sources.Add(path);
      }
      var failures = new List<Exception>();
      foreach (var source in sources) {
        try { ConfigurationRuntimeEffects.RefreshSource(source); }
        catch (Exception error) { failures.Add(error); }
      }
      if (failures.Count != 0) throw new AggregateException("Installed files were committed; some Host bindings need a refresh retry.", failures);
    }
    internal static bool HasDevelopmentApprovalException() {
      try { return (bool?)ConfigurationRuntimeEffects.Invoke("developmentStatus")["hasException"] == true; } catch { return false; }
    }
    internal static void DevelopmentValidationRestored() {
      ConfigurationRuntimeEffects.Invoke("developmentValidationRestored");
    }
    internal static List<string> PackageIdentityBlockers(string libraryId, IEnumerable<ScriptPackageScript> scripts) {
      var result = ConfigurationRuntimeEffects.Invoke("packageIdentityBlockers", new JObject {
        ["libraryId"] = libraryId, ["scripts"] = new JArray(scripts.Select(s => new JObject { ["id"] = s.Id, ["relativePath"] = s.RelativePath })) });
      if (!(result["blockers"] is JArray blockers) || blockers.Count > 20000) throw new InvalidDataException("Package identity validation unavailable.");
      return blockers.Select(b => "Retained script identity conflict: " + (string)b["id"]).ToList();
    }
    internal static void DisableForPackageOverwrite(IEnumerable<string> files) {
      var paths = files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
      if (paths.Length == 0 || paths.Length > 20000 || paths.Any(p => !ConfigurationRuntimeEffects.IsConfiguredSource(p))) throw new InvalidDataException("Invalid overwrite selection.");
      // Disabling grants is not a quiescence acknowledgement. File overwrite stays blocked until actual cleanup is acknowledged.
      var result = ConfigurationRuntimeEffects.Invoke("disableForPackageOverwrite", new JObject { ["files"] = new JArray(paths) });
      if (!(result["disabled"] is JArray) || (bool?)result["quiescenceAcknowledged"] != true || (bool?)result["installationBlocked"] == true)
        throw new InvalidDataException("Overwrite is blocked until runtime execution quiescence is acknowledged.");
    }
    internal static void ReviewInstalled(IEnumerable<ScriptInstallReceipt> installed) {
      var result = ConfigurationRuntimeEffects.Invoke("reviewInstalled", new JObject { ["receipts"] = new JArray(installed.Select(r => new JObject {
        ["id"] = r.Id, ["libraryId"] = r.LibraryId, ["relativePath"] = r.RelativePath, ["installId"] = r.InstallId,
        ["packageSha256"] = r.PackageSha256, ["installedAt"] = r.InstalledAtUtc.ToUnixTimeMilliseconds() })) });
      if ((bool?)result["requiresExplicitApproval"] != true) throw new InvalidDataException("Installed review unavailable.");
      // Runtime already opened the one-use page with the exact installed-review intent.
    }

    internal static bool CredentialAccessAllowed(string appId) {
      try { WithCredentialAccess(appId, (_, __) => { }); return true; } catch { return false; }
    }
    internal static void WithCredentialAccess(string appId, Action<string, bool> action) {
      if (action == null) throw new ArgumentNullException(nameof(action));
      appId = CredentialVault.NormalizeAppId(appId);
      if (!Guid.TryParseExact(appId, "D", out var uuid)) { action(appId, false); return; }
      // UUID namespaces require positive current classification; unavailable runtime is never an ordinary-vault fallback.
      var canonical = uuid.ToString("D");
      var answer = ConfigurationRuntimeEffects.Invoke("classifyCredentialNamespace", new JObject { ["appId"] = canonical });
      if (answer["knownFeature"]?.Type != JTokenType.Boolean || answer["allowed"]?.Type != JTokenType.Boolean)
        throw new InvalidOperationException(CredentialVault.Unavailable);
      if ((bool)answer["knownFeature"]) {
        if ((bool)answer["allowed"] != true) throw new InvalidOperationException(CredentialVault.Unavailable);
        ConfigurationRuntimeBridge.WithExistingFeatureCredentialAccess(canonical, action);
      } else ConfigurationRuntimeBridge.WithNonFeatureCredentialAccess(canonical, action);
    }

    /// <summary>OS physical-path resolution retained for package/settings privacy validation, not configuration authority.</summary>
    internal static string PhysicalPath(string path) {
      using (var handle = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero)) {
        if (handle.IsInvalid) throw new IOException("Cannot resolve script path.");
        var buffer = new StringBuilder(32768); var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) throw new IOException("Cannot resolve script path.");
        var full = buffer.ToString();
        if (full.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) full = @"\\" + full.Substring(8);
        else if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) full = full.Substring(4);
        return full.TrimEnd(Path.DirectorySeparatorChar);
      }
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
  }
}
