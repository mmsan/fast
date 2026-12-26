using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using fast.utils;
using fast.cmds;
using FastGrpc;
using Google.Protobuf;
using Grpc.Core;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Fixed external-editor and loopback-page effects. Never accepts a browser path or executable.</summary>
  internal static class ConfigurationRuntimeEffects {
    internal const string EditorDraftDirectoryName = "ScriptConfigurationDrafts";
    private static int queryExecutionSessionUnavailableLogged;
    private sealed class EditorDocument {
      internal string Id, Generation, File, PendingText;
      internal bool Sending;
      internal long Sequence, PendingSequence;
      internal IDisposable Watch;
    }
    private static readonly object EditorGate = new object();
    private static readonly Dictionary<string, EditorDocument> Editors = new Dictionary<string, EditorDocument>(StringComparer.Ordinal);
    // Explicit fixed method avoids requiring a new generated host protobuf artifact in this source-only candidate.
    internal static readonly Lazy<Method<Request, Response>> RuntimeMethod = new Lazy<Method<Request, Response>>(() =>
      new Method<Request, Response>(MethodType.Unary, "fastGrpc.Js", "ConfigRuntime",
        Marshallers.Create<Request>(value => value.ToByteArray(), Request.Parser.ParseFrom),
        Marshallers.Create<Response>(value => value.ToByteArray(), Response.Parser.ParseFrom)));

    internal static bool IsUiThread => App.Current?.Dispatcher.CheckAccess() == true;
    private static readonly HashSet<string> TraceOperations = new HashSet<string>(StringComparer.Ordinal) {
      "acquireTrustAdmission", "stageBackupDirectory", "saveBackupDirectory", "backupStatus", "chooseBackupDirectory", "classifyCredentialNamespace", "closeBackupPreview",
      "closeEditor", "commit", "commitRestore", "commitTrustChange", "credentialStatus",
      "developmentStatus", "developmentValidationRestored", "disableForPackageOverwrite", "editorSaved", "fileChanged",
      "getDevelopmentObservation", "getInstallReceipt", "getObservations", "getOrigin", "getPinnedManifestIssuer",
      "registerContentItems", "inspect", "notifyCommitted", "notifyConfigurationRequired", "observeIdentities", "observeScriptSourceInventory",
      "open", "openBackupPreview", "openConfigurationPage", "openEditor", "openRecoverySetup",
      "packageIdentityBlockers", "packageInstallCapabilities", "beginPackageInstall", "validatePackageInstall", "completePackageInstall", "pickPath", "prepareBindings", "previewTrustChange", "queryExecution",
      "readExecutionSecrets", "readTrustState", "reconcileScriptIdentities", "releaseTrustAdmission", "repairScriptCopyIdentity",
      "resolveBackupRestore", "resolveScriptCopyIdentity", "resolveTrustChange", "restoreDevelopmentVerification", "reviewInstalled",
      "sealBackupSnapshot", "snapshot", "syncTrustInventory", "theme", "themeChanged",
      "trustCapabilities", "verifyScriptTrust"
    };
    internal static void TraceTiming(string operation, long lockWait, long rpcElapsed, string status, string phase = null, string code = null) {
      if (status == "ok" && (!AppUpdates.DiagnosticTimingEnabled || operation != "registerContentItems" && lockWait < 50 && rpcElapsed < 100)) return;
      if (!AppUpdates.DiagnosticTimingEnabled && operation == "queryExecution" && status == "RESPONSE_NOT_OK" &&
        (code == "HOST_SESSION_EXPIRED" || code == "CONFIGURATION_NOT_READY")) return;
      var name = operation != null && TraceOperations.Contains(operation) ? operation : "unknown";
      var diagnosticPhase = phase == "request" || phase == "generation" || phase == "headers-before" ||
        phase == "content-admission" || phase == "content-build" || phase == "content-publish" || phase == "content-ack" ||
        phase == "rpc-before" || phase == "rpc-after" || phase == "parse-after" || phase == "complete" ||
        phase == "trust-context" || phase == "trust-core" || phase == "inspect-store" || phase == "inspect-trust" ||
        phase == "inspect-vault" || phase == "inspect-metadata" || phase == "inspect-complete" ? phase : "unknown";
      try {
        Log.log.Info("CONFIG-TIMING operation=" + name + ";thread=" + System.Threading.Thread.CurrentThread.ManagedThreadId +
          ";lockWaitMs=" + lockWait + ";rpcMs=" + rpcElapsed + ";status=" + status +
          (phase == null ? "" : ";phase=" + diagnosticPhase + ";code=" + ConfigurationDiagnosticCode(code)));
      } catch { /* Diagnostics cannot change an authorization or transaction outcome. */ }
    }

    /// <summary>Restricts diagnostic output to fixed protocol error codes.</summary>
    private static string ConfigurationDiagnosticCode(string code) {
      switch (code) {
        case "CONTENT_CATALOG_CHANGED":
        case "CONTENT_REGISTRATION_NOT_READY":
        case "CONTENT_REGISTRATION_CANCELLED":
        case "CONTENT_REGISTRATION_TIMEOUT":
        case "CONTENT_REGISTRATION_UNAVAILABLE":
        case "CONTENT_CORE_FAILED":
        case "CONTENT_REGISTRATION_INVALID":
        case "CONTENT_REGISTRATION_IO_FAILED":
        case "CONTENT_REGISTRATION_FAILED":
        case "NONE":
        case "REVISION_CONFLICT":
        case "IDENTITY_CONFLICT":
        case "IDENTITY_INVALID":
        case "NOT_FOUND":
        case "HOST_SESSION_EXPIRED":
        case "HOST_RESPONSE_INVALID":
        case "PRODUCTION_BRIDGE_UNAVAILABLE":
        case "CONFIGURATION_NOT_READY":
        case "IDENTITY_SCAN_INCOMPLETE":
        case "TRUST_ROOT_CHANGED":
        case "TRUST_INVENTORY_CHANGED":
        case "TRUST_SOURCE_CHANGED":
        case "TRUST_OLD_LOCATION_PRESENT":
        case "TRUST_IDENTITY_CHANGED":
        case "TRUST_IDENTITY_METADATA_CONFLICT":
        case "TRUST_RECOVERY_REQUIRED":
        case "TRUST_OUTCOME_UNKNOWN":
        case "IDENTITY_REPAIR_BARRIER_PENDING":
        case "PROTECTED_CONFIG_INVALID":
        case "EDITOR_UNAVAILABLE":
        case "COMMIT_OUTCOME_UNKNOWN":
        case "PACKAGE_LIFECYCLE_UNMANAGED":
        case "PACKAGE_INSTALL_BUSY":
        case "PACKAGE_RELOAD_FAILED":
        case "CONFIGURATION_UNAVAILABLE": return code;
        default: return "UNCLASSIFIED";
      }
    }
    /// <summary>Reads only a bounded error classification from an untrusted response.</summary>
    private static string ConfigurationReplyCode(JObject reply) {
      var code = (reply["error"] as JObject)?["code"];
      return ConfigurationDiagnosticCode(code?.Type == JTokenType.String ? (string)code : null);
    }

    internal sealed class ConfigurationRuntimeException : InvalidOperationException {
      internal string Code { get; }
      internal ConfigurationRuntimeException(string code) : base("ConfigurationRuntimeUnavailable") { Code = code; }
    }

    internal static JObject Invoke(string operation, JObject payload = null, string expectedGeneration = null,
        NodeServiceSession.BridgeSession expectedSession = null) {
      // Never call this while holding ConfigurationRuntimeBridge.Gate or NodeServiceSession.Sync.
      var rpc = new Stopwatch();
      var phase = "request"; var status = "REQUEST_FAILED"; var code = "NONE";
      try {
        var request = payload == null ? new JObject() : (JObject)payload.DeepClone();
        request["protocol"] = 1; request["operation"] = operation;
        phase = "generation"; status = "GENERATION_READ_FAILED";
        var epoch = expectedGeneration ?? ConfigurationRuntimeBridge.Generation;
        if (epoch != null) request["generation"] = epoch;
        // An unavailable session must not initialize the native gRPC channel on the UI thread.
        phase = "headers-before"; status = "HEADERS_FAILED";
        var rpcSession = expectedSession == null ? NodeServiceSession.GetRpc() : NodeServiceSession.GetRpcForNative(expectedSession);
        var headers = rpcSession.Headers;
        phase = "rpc-before"; status = "RPC_FAILED";
        rpc.Start();
        var response = rpcSession.Invoker.BlockingUnaryCall(RuntimeMethod.Value, null,
          new CallOptions(headers: headers, deadline: DateTime.UtcNow.AddSeconds(operation == "nativeApiScopeCatalog" ? 3 : 30)),
          new Request { Data = request.ToString(Newtonsoft.Json.Formatting.None) });
        rpc.Stop();
        phase = "rpc-after"; status = "PARSE_FAILED";
        var result = ConfigurationRuntimeBridge.Parse(response.Data, 8 * 1024 * 1024);
        phase = "parse-after"; status = "RESPONSE_NOT_OK";
        if (!response.Ok) {
          code = ConfigurationReplyCode(result);
          throw new ConfigurationRuntimeException(code);
        }
        status = "PROTOCOL_INVALID";
        if ((int?)result["protocol"] != 1) throw new InvalidOperationException("ConfigurationRuntimeUnavailable");
        status = "ENVELOPE_NOT_OK";
        if ((bool?)result["ok"] != true) {
          code = ConfigurationReplyCode(result);
          throw new ConfigurationRuntimeException(code);
        }
        status = "RESULT_NOT_OBJECT";
        if (!(result["result"] is JObject value)) throw new InvalidOperationException("ConfigurationRuntimeUnavailable");
        phase = "generation"; status = "REPLY_GENERATION_MISMATCH";
        if (epoch != null && (string)result["generation"] != epoch) throw new InvalidOperationException("ConfigurationRuntimeUnavailable");
        status = "LOCAL_GENERATION_CHANGED";
        if (epoch != ConfigurationRuntimeBridge.Generation) throw new InvalidOperationException("ConfigurationRuntimeUnavailable");
        phase = "complete"; status = "ok"; return value;
      } catch (InvalidOperationException error) when (operation == "queryExecution" &&
          status == "HEADERS_FAILED" && error.Message == "NodeServiceUnavailable") {
        status = "NODE_SESSION_UNAVAILABLE";
        throw;
      } catch (RpcException error) {
        status = "rpc-" + (Enum.IsDefined(typeof(StatusCode), error.StatusCode) ? error.StatusCode.ToString() : "Unknown"); throw;
      } finally {
        rpc.Stop();
        if (status != "NODE_SESSION_UNAVAILABLE" || AppUpdates.DiagnosticTimingEnabled ||
            System.Threading.Interlocked.Exchange(ref queryExecutionSessionUnavailableLogged, 1) == 0)
          TraceTiming(operation, 0, rpc.ElapsedMilliseconds, status, phase, code);
      }
    }

    internal sealed class CredentialEdit {
      internal string EditId, Generation, AppId, Field;
    }

    internal sealed class CredentialSaveReceipt {
      internal bool RequiresReload, RefreshWarning;
    }

    /// <summary>Native-only edit metadata; the authenticated runtime binds the original password field and snapshot.</summary>
    internal static CredentialEdit BeginCredentialEdit(string appId, string field) {
      appId = CredentialVault.NormalizeAppId(appId);
      if (!ConfigurationRuntimeBridge.Uuid(appId) || string.IsNullOrWhiteSpace(field) || field.Length > 200 || field.IndexOf('\0') >= 0)
        throw new InvalidOperationException(CredentialVault.Unavailable);
      var epoch = ConfigurationRuntimeBridge.Generation;
      if (epoch == null) throw new InvalidOperationException(CredentialVault.Unavailable);
      var result = Invoke("beginCredentialEdit", new JObject { ["scriptId"] = appId, ["fieldKey"] = field }, epoch);
      if (result.Properties().Any(item => item.Name != "editId" && item.Name != "scriptId" && item.Name != "fieldKey") ||
          result["editId"]?.Type != JTokenType.String || !ConfigurationRuntimeBridge.Uuid((string)result["editId"]) ||
          (string)result["scriptId"] != appId || (string)result["fieldKey"] != field)
        throw new InvalidDataException("Invalid native credential edit.");
      return new CredentialEdit { EditId = (string)result["editId"], Generation = epoch, AppId = appId, Field = field };
    }

    /// <summary>Replaces exactly one user-entered value through the existing protected configuration commit.</summary>
    internal static CredentialSaveReceipt SaveCredentialEdit(CredentialEdit edit, string value) {
      if (edit == null) throw new ArgumentNullException(nameof(edit));
      if (string.IsNullOrWhiteSpace(value) || value.Length > 32768 || value.IndexOf('\0') >= 0) throw new ArgumentException("Invalid credential value.", nameof(value));
      try {
        var result = Invoke("saveCredentialEdit", new JObject { ["editId"] = edit.EditId, ["value"] = value,
          ["authorizationExpiresAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 10000 }, edit.Generation);
        if (result.Properties().Any(item => item.Name != "saved" && item.Name != "scriptId" && item.Name != "fieldKey" && item.Name != "requiresReload" && item.Name != "refreshWarning") ||
            result["saved"]?.Type != JTokenType.Boolean || (bool)result["saved"] != true || (string)result["scriptId"] != edit.AppId ||
            (string)result["fieldKey"] != edit.Field || result["requiresReload"]?.Type != JTokenType.Boolean || result["refreshWarning"]?.Type != JTokenType.Boolean)
          throw new InvalidDataException("Invalid native credential receipt.");
        return new CredentialSaveReceipt { RequiresReload = (bool)result["requiresReload"], RefreshWarning = (bool)result["refreshWarning"] };
      } catch (ConfigurationRuntimeException error) {
        if (error.Code == "REVISION_CONFLICT" || error.Code == "IDENTITY_CONFLICT" || error.Code == "HOST_SESSION_EXPIRED" ||
            error.Code == "PRODUCTION_BRIDGE_UNAVAILABLE" || error.Code == "CONFIGURATION_NOT_READY") throw;
        throw new ConfigurationRuntimeException("COMMIT_OUTCOME_UNKNOWN");
      }
      catch { throw new ConfigurationRuntimeException("COMMIT_OUTCOME_UNKNOWN"); }
    }

    /// <summary>Best-effort release of an in-memory edit only; cancellation never changes the vault.</summary>
    internal static void CancelCredentialEdit(CredentialEdit edit) {
      if (edit == null) return;
      try { Invoke("cancelCredentialEdit", new JObject { ["editId"] = edit.EditId }, edit.Generation); }
      catch { /* A revoked or unavailable runtime cannot extend this edit's bounded lifetime. */ }
    }

    /// <summary>Uses this command's pre-launch window, never an arbitrary previously seen IDE.</summary>
    internal static JToken CommandEditorSourceWindow() {
      var hwnd = App.LastWindowHwnd;
      if (hwnd == IntPtr.Zero) return JValue.CreateNull();
      try {
        var process = WindowApi.GetProcess(hwnd).ProcessName.ToLowerInvariant();
        if (!new[] { "idea64", "clion64", "devenv", "code" }.Contains(process)) return JValue.CreateNull();
        return new JObject { ["process"] = process, ["hwnd"] = hwnd.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture),
          ["title"] = WindowApi.GetTitle(hwnd) ?? "" };
      } catch { return JValue.CreateNull(); }
    }

    /// <summary>Maps exact stable parameters to bounded native actions; unknown input grants no authority.</summary>
    internal static string ParseApiDeviceAction(string arguments) {
      switch ((arguments ?? "").Trim()) {
        case "": return "";
        case "--https enable": return "enable";
        case "--https disable": return "disable";
        case "--ca replace": return "replaceCa";
        case "--ca resume": return "retryCa";
        case "--ca rollback": return "rollbackCa";
        case "--recover":
        case "--ca recover": return "recover";
        case "--ca revoke": return "revoke";
        case "--ca retry-backup": return "retryBackup";
        default: return null;
      }
    }

    /// <summary>One-use Host-only authority captured from the visible native search selection.</summary>
    internal sealed class NativeApiDeviceLaunch {
      private readonly CmdBean command;
      private readonly NodeServiceSession.BridgeSession admitted;
      private readonly string generation, arguments;
      private readonly long until = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 90;
      private int claimed, used;

      /// <summary>Retains only this native selection's original admission and bounded purpose.</summary>
      private NativeApiDeviceLaunch(CmdBean command, NodeServiceSession.BridgeSession admitted, string generation, string arguments) {
        this.command = command;
        this.admitted = admitted; this.generation = generation; this.arguments = arguments;
      }

      /// <summary>Does not treat a generic tool invocation, URL, or mutable command flag as native authority.</summary>
      internal static NativeApiDeviceLaunch Capture(CmdBean command) {
        var window = App.mainWindow;
        if (!IsUiThread || window == null || !window.IsVisible || !window.IsActive ||
            WindowApi.GetForegroundWindow() != window.Hwnd || !ReferenceEquals(window.SelectedCmd, command) ||
            command == null || command.IsAuto || command.WhatEnum != CmdWhatEnum.Tool ||
            command.Executor != nameof(fast.tools.ApiDeviceAuthorizationWindow)) return null;
        var generation = ConfigurationRuntimeBridge.Generation;
        var admitted = NodeServiceSession.TryCaptureNativeBridgeSession();
        if (generation == null || admitted == null || admitted.HttpPort < 1 || admitted.HttpPort > 65535 ||
            generation != ConfigurationRuntimeBridge.Generation) return null;
        var arguments = (window.Arguments ?? "").Trim();
        if (ParseApiDeviceAction(arguments) == null) return null;
        return new NativeApiDeviceLaunch(command, admitted, generation, arguments);
      }

      /// <summary>Binds this selection to exactly its reviewed tool dispatch.</summary>
      internal void Claim(CmdBean selected, Type tool) {
        if (!ReferenceEquals(command, selected) || tool != typeof(fast.tools.ApiDeviceAuthorizationWindow) ||
            (selected.Arguments ?? "").Trim() != arguments ||
            Stopwatch.GetTimestamp() >= until || System.Threading.Interlocked.CompareExchange(ref claimed, 1, 0) != 0)
          throw new InvalidOperationException("API_TLS_NATIVE_ACTION_REQUIRED");
      }

      /// <summary>Rechecks the admitted process, session, generation and deadline around every durable effect.</summary>
      internal void Prepare() {
        if (claimed != 1 || Stopwatch.GetTimestamp() >= until ||
            System.Threading.Interlocked.CompareExchange(ref used, 1, 0) != 0)
          throw new InvalidOperationException("API_TLS_NATIVE_ACTION_REQUIRED");
        if (arguments != "") {
          ConfigurationRuntimeBridge.SetupApiTlsNative(() => Guard(() => { }), Guard, ParseApiDeviceAction(arguments));
        } else ApiTlsNativeOwner.PrepareAutomatic(() => Guard(() => { }), Guard);
      }

      /// <summary>Validates the original native scope without holding admission during a runtime RPC.</summary>
      internal JObject OpenTicket(JObject body) {
        Guard(() => { });
        var result = Invoke("open", body, generation, admitted);
        Guard(() => { });
        return result;
      }

      /// <summary>Exposes the trusted native editor only for a captured zero-argument command.</summary>
      internal bool OpensScopeEditor => arguments.Length == 0;

      /// <summary>Opens the editor after the existing one-use recovery and CA preparation.</summary>
      internal ConfigurationRuntimeBridge.NativeScopeEditorSession OpenScopeEditor() {
        if (!OpensScopeEditor || !RecoverConfigurationVaultBeforeOpen()) return null;
        var recoveryBackup = ConfigurationRuntimeBridge.HasPendingUnifiedRecovery() || ConfigurationRuntimeBridge.DiscoverNativeRecoveryBackup(freshConfigurationPending);
        NodeServiceSession.PrepareBrowserSessionLaunch(waitForAdmission: false);
        if (!loader.Js.EnsureConfigurationRuntimeCurrent()) throw new InvalidOperationException("NodeServiceUnavailable");
        NodeServiceSession.PrepareBrowserSessionLaunch();
        Prepare();
        Guard(() => { });
        return new ConfigurationRuntimeBridge.NativeScopeEditorSession(ApiDeviceGrantLedger.Shared, GuardAdmission,
          () => Invoke("nativeApiScopeCatalog", expectedGeneration: generation, expectedSession: admitted),
          guard => {
            guard(() => { });
            var body = new JObject { ["windowManaged"] = true, ["entry"] = "apiDevices" };
            var pendingRecovery = recoveryBackup || ConfigurationRuntimeBridge.HasPendingUnifiedRecovery();
            if (pendingRecovery) body["nativeRecovery"] = true;
            var ticket = Invoke("open", body, generation, admitted);
            EmbeddedApiDeviceLease bound = null;
            guard(() => {
              bound = new EmbeddedApiDeviceLease(admitted.Script.ToUpperInvariant(), (string)ticket["bootstrapUrl"],
                admitted.HttpPort, () => ConfigurationRuntimeBridge.Generation == generation &&
                  NodeServiceSession.IsCurrentEmbeddedBrowser(admitted));
              freshConfigurationPending = false;
              recoveryBackup = false;
            });
            return bound;
          });
      }

      /// <summary>Checks native authority at process creation while keeping browser waits outside the admission lease.</summary>
      internal void LaunchPage(string address) {
        Guard(() => { });
        var scope = NodeProcessIdentity.CanonicalPath(admitted.Script).ToUpperInvariant();
        ConfigurationBrowserLauncher.Open(address, admitted.HttpPort, "apiDevices", Guard, scope,
          (origin, windowId) => ConfigurationBrowserSessionBridge.Shared.MarkManualApiSaveWindow(scope, origin, windowId));
      }

      /// <summary>Serializes a short effect with the original admission and protected configuration generation.</summary>
      private void Guard(Action effect) {
        GuardAdmission(() => {
          if (Stopwatch.GetTimestamp() >= until) throw new InvalidOperationException("API_TLS_SESSION_EXPIRED");
          effect();
        });
      }

      /// <summary>Binds subsequent editor effects to the original Node peer and protected generation.</summary>
      private void GuardAdmission(Action effect) {
        NodeServiceSession.WithBridgeSession(current => {
          if (current.Credential != admitted.Credential || current.NodePid != admitted.NodePid ||
              current.NodeCreated != admitted.NodeCreated || current.Script != admitted.Script || current.HttpPort != admitted.HttpPort ||
              !string.Equals(NodeProcessIdentity.CanonicalPath(Path.Combine(Settings.NodeProjectRoot, "fast.js")), admitted.Script,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("API_TLS_SESSION_EXPIRED");
          ConfigurationRuntimeBridge.WithNativeApiDeviceAuthority(admitted.Credential, generation, effect);
          return true;
        });
      }
    }

    private static Tuple<DateTime, bool, string> itemNavigation;

    /// <summary>Opens or focuses the inventory manager; a picking hint never authorizes an item operation.</summary>
    internal static bool OpenItems(bool picking, string focusItemId = null) {
      if (IsUiThread) {
        Task.Run(() => OpenItems(picking, focusItemId));
        return true;
      }
      var cancelled = false;
      if (!Open(entry: "items", apiFailure: category => cancelled = category == "cancelled")) {
        if (!cancelled) F.RunUIAsync(() => Log.Error(I18n.T("Could not open item management. Check the local runtime."), isShow: true));
        return false;
      }
      System.Threading.Interlocked.Exchange(ref itemNavigation, Tuple.Create(DateTime.UtcNow.AddSeconds(30), picking, focusItemId));
      ItemInventory.Discover();
      return true;
    }

    /// <summary>Deliver a short-lived navigation hint to the current inventory page on its next read.</summary>
    internal static void ApplyItemNavigation(JObject result) {
      var hint = System.Threading.Interlocked.Exchange(ref itemNavigation, null);
      if (hint == null || hint.Item1 <= DateTime.UtcNow) return;
      if (hint.Item2) result["picking"] = true;
      else if (hint.Item3 != null) result["focusItemId"] = hint.Item3;
    }

    internal static bool Open(string file = null, string scriptId = null, string fieldKey = null, JToken sourceWindow = null, string entry = null,
        NativeApiDeviceLaunch nativeApiLaunch = null, Action apiPagePending = null, Action<string> apiFailure = null) {
      if (entry != null && entry != "apiDevices" && entry != "items") return false;
      if (IsUiThread) { Task.Run(() => Open(file, scriptId, fieldKey, sourceWindow, entry, nativeApiLaunch, apiPagePending, apiFailure)); return true; }
      var phase = "runtime";
      try {
        if (string.IsNullOrWhiteSpace(Settings.NodeProjectRoot)) { apiFailure?.Invoke("unavailable"); return false; }
        phase = "recovery";
        if (!RecoverConfigurationVaultBeforeOpen()) { apiFailure?.Invoke("cancelled"); return false; }
        var recoveryBackup = ConfigurationRuntimeBridge.HasPendingUnifiedRecovery() || ConfigurationRuntimeBridge.DiscoverNativeRecoveryBackup(freshConfigurationPending);
        // A native new-open must prepare unusable browser leases before waiting for Node admission.
        NodeServiceSession.PrepareBrowserSessionLaunch(waitForAdmission: false);
        phase = "runtime";
        if (!loader.Js.EnsureConfigurationRuntimeCurrent()) { apiFailure?.Invoke("unavailable"); return false; }
        var body = new JObject { ["windowManaged"] = true };
        if (entry != null) body["entry"] = entry;
        if (recoveryBackup) body["nativeRecovery"] = true;
        if (file != null) body["file"] = Path.GetFullPath(file);
        if (scriptId != null) body["scriptId"] = scriptId;
        if (fieldKey != null) body["fieldKey"] = fieldKey;
        if (sourceWindow != null && file == null && scriptId == null) body["sourceWindow"] = sourceWindow.DeepClone();
        NodeServiceSession.PrepareBrowserSessionLaunch();
        phase = "maintenance";
        if (entry == "apiDevices" && nativeApiLaunch != null) nativeApiLaunch.Prepare();
        phase = "page";
        var result = nativeApiLaunch == null ? Invoke("open", body) : nativeApiLaunch.OpenTicket(body);
        if (nativeApiLaunch == null) OpenConfigurationPage((string)result["bootstrapUrl"], entry);
        else nativeApiLaunch.LaunchPage((string)result["bootstrapUrl"]);
        freshConfigurationPending = false; return true;
      } catch (InvalidOperationException error) when (entry == "apiDevices" && error.Message ==
          "The API device page is still opening. If it failed, close that page and open API device authorization from FastGoTo again.") {
        apiPagePending?.Invoke(); return false;
      } catch (Exception error) {
        var cause = error.GetBaseException();
        var code = error is ConfigurationRuntimeException runtime ? runtime.Code : cause.Message;
        var category = ClassifyApiOpenFailure(error);
        var diagnostic = category == "expired" || category == "cancelled" || code == "NodeServiceUnavailable" ||
          code == "API_CA_REPLACEMENT_PENDING" || code == "API_CA_REPLACEMENT_CONFLICT" || code == "API_TLS_TRUST_CONFLICT" ||
          code == "BACKUP_NOT_CONFIGURED" || code == "BACKUP_UNLOCK_REQUIRED" || code == "BACKUP_STATE_CHANGED" ? code : "UNCLASSIFIED";
        Log.ErrorOnlyLog("CONFIGURATION_OPEN phase=" + phase + ";code=" + diagnostic + ";type=" + cause.GetType().Name);
        apiFailure?.Invoke(category); return false;
      }
    }

    /// <summary>Distinguishes lost runtime transport from expired authority and failed operations without exposing payloads.</summary>
    internal static string ClassifyApiOpenFailure(Exception error) {
      var cause = error.GetBaseException();
      var code = error is ConfigurationRuntimeException runtime ? runtime.Code : cause.Message;
      if (code == "API_TLS_SESSION_EXPIRED" || code == "API_TLS_NATIVE_ACTION_REQUIRED" || code == "HOST_SESSION_EXPIRED") return "expired";
      if (code == "API_RECOVERY_CANCELLED") return "cancelled";
      if (code == "NodeServiceUnavailable" || cause is RpcException rpc && rpc.StatusCode == StatusCode.Unavailable) return "unavailable";
      return "failed";
    }

    private static readonly object RecoveryGate = new object();
    private static bool freshConfigurationPending;

    /// <summary>Backs up failed custody before password recovery or an explicitly chosen fresh configuration.</summary>
    internal static bool RecoverConfigurationVaultBeforeOpen() {
      lock (RecoveryGate) {
        if (ConfigurationRuntimeBridge.HasPendingUnifiedRecovery()) return true;
        if (SettingsService.RecoveryRequired) {
          ConfigurationRuntimeBridge.DiscoverNativeRecoveryBackup(true);
          return UnifiedConfigurationRecovery.Prepare();
        }
        if (!CredentialVault.ScriptConfigurationNeedsRecovery()) {
          UnifiedConfigurationRecovery.EnsureAutomaticSettingsBackup();
          return true;
        }
        var directRecovery = CredentialVault.InspectRecoveryPasswordConfigured() == true &&
          CredentialVault.InspectConfigurationBackupCustody() == "recovery-required";
        if (!directRecovery && ConfigurationRuntimeBridge.DiscoverNativeRecoveryBackup(true)) return UnifiedConfigurationRecovery.Prepare();
        var backup = CredentialVault.BackupScriptConfigurationForRecovery();
        var recovered = false;
        if (CredentialVault.InspectRecoveryPasswordConfigured() == true) F.RunUI(() => {
          recovered = fast.tools.RecoveryPasswordDialog.ShowBackupRecovery(null, password => {
            CredentialVault.RecoverScriptConfiguration(password);
            if (CredentialVault.InspectConfigurationBackupCustody() == "unlock-required")
              CredentialVault.UnlockConfigurationBackup(password, () => { });
          }, System.Threading.CancellationToken.None);
        });
        if (directRecovery && !recovered) return false;
        if (recovered && !CredentialVault.ScriptConfigurationNeedsRecovery()) return true;
        if (directRecovery && ConfigurationRuntimeBridge.DiscoverNativeRecoveryBackup(true)) return UnifiedConfigurationRecovery.Prepare();
        if (recovered) backup = CredentialVault.BackupScriptConfigurationForRecovery();
        var startFresh = false;
        F.RunUI(() => {
          startFresh = System.Windows.MessageBox.Show(
            I18n.TLong(new Dictionary<string, string> {
              { "ko", "이전 구성을 복구하지 못했습니다. 비밀번호, 키 및 설정은 백업되었습니다. 새 스크립트 설정으로 시작하시겠습니까? 스크립트에 필요한 비밀번호는 다시 입력해야 합니다. 기존 ID 연결과 비활성화 선택은 유지됩니다." }, { "en", "The previous configuration could not be recovered. Its passwords, keys and settings have been backed up. Start with fresh script settings? Required script passwords must be entered again. Existing identity bindings and disabled choices are preserved." },
              { "zh-CN", "旧配置未能恢复, 密码、密钥和设置已备份。是否使用全新的脚本设置启动? 脚本所需密码需要重新填写, 已有身份绑定和禁用选择会保留。" },
              { "zh-TW", "舊設定未能恢復, 密碼、金鑰和設定已備份。是否使用全新的腳本設定啟動? 腳本所需密碼需要重新填寫, 既有身分綁定和停用選擇會保留。" },
              { "es", "No se pudo recuperar la configuración anterior. Se ha creado una copia de las contraseñas, claves y ajustes. ¿Iniciar con ajustes de scripts nuevos? Deberá volver a introducir las contraseñas necesarias. Se conservarán las identidades y los scripts desactivados." },
              { "ja", "以前の設定を復元できませんでした。パスワード、キー、設定はバックアップ済みです。新しいスクリプト設定で開始しますか? 必要なパスワードは再入力してください。既存の識別情報と無効化の選択は保持されます。" },
              { "de", "Die bisherigen Einstellungen konnten nicht wiederhergestellt werden. Passwörter, Schlüssel und Einstellungen wurden gesichert. Mit neuen Skripteinstellungen starten? Erforderliche Passwörter müssen erneut eingegeben werden. Identitäten und deaktivierte Skripte bleiben erhalten." },
              { "fr", "La configuration précédente n’a pas pu être restaurée. Les mots de passe, clés et paramètres ont été sauvegardés. Démarrer avec de nouveaux paramètres de scripts ? Les mots de passe requis devront être saisis à nouveau. Les identités et les scripts désactivés seront conservés." }
            }) + "\n\n" + backup, I18n.T("Script configuration"), System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning, System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;
        });
        if (!startFresh) return false;
        var saved = CredentialVault.StartFreshScriptConfiguration(backup);
        ConfigurationRuntimeBridge.InvalidateRecoveredConfiguration();
        freshConfigurationPending = true;
        Log.Info(I18n.T("Previous script configuration was backed up. Fresh settings are ready.") + "\n" + saved,
          "script-configuration-recovery");
        ScriptConfigurationService.PrepareBindings();
        if (ConfigurationRuntimeBridge.DiscoverNativeRecoveryBackup(true)) Task.Run(() => Open());
        return true;
      }
    }

    // Only BeforeExecute supplies the trusted manual trigger. No HTTP "trigger" flag can call this prompt.
    internal static void PromptConfigurationRequired(JObject binding, string generation) {
      var id = (string)binding["id"]; var fields = binding["missingRequiredFields"] as JArray;
      if (!ConfigurationRuntimeBridge.Uuid(id) || fields == null || fields.Count == 0 || fields.Count > 128 ||
          fields.Any(field => field.Type != JTokenType.String || ((string)field).Length == 0 || ((string)field).Length > 200)) return;
      var name = (string)binding["name"] ?? "";
      if (name.Length > 8192) return;
      var open = false;
      F.RunUI(() => {
        if (generation == null || generation != ConfigurationRuntimeBridge.Generation) return;
        open = System.Windows.MessageBox.Show(
          I18n.T("This script has missing required configuration and was not run.") + "\n" + name + "\nID: " + id + "\n" +
          string.Join("\n", fields.Take(20).Select(field => (string)field)) + (fields.Count > 20 ? "\n" + (fields.Count - 20) + " " + I18n.T("more missing fields") : "") + "\n\n" + I18n.T("Open configuration at the first missing field?"),
          I18n.T("Script needs configuration"), System.Windows.MessageBoxButton.YesNo,
          System.Windows.MessageBoxImage.Information, System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;
      });
      if (open && generation == ConfigurationRuntimeBridge.Generation) Open(scriptId: id, fieldKey: (string)fields[0]);
      // Opening, cancelling and saving never re-run the blocked command automatically.
    }

    internal static JObject NotifyConfigurationRequired(JObject body, Action assertCurrent) {
      assertCurrent();
      // A fixed non-modal message only. Runtime deduplicates by registered ID + missing-field set.
      var generation = (string)body["generation"]; var session = (string)body["session"];
      F.RunUIAsync(() => {
        if (ConfigurationRuntimeBridge.Generation != generation || !NodeServiceSession.MatchesCredential(session)) return;
        Log.Error(I18n.T("Script needs configuration; automatic execution is paused.") + " " + (string)body["name"] +
          " [" + (string)body["id"] + "]: " + string.Join(", ", ((JArray)body["missingRequiredFields"]).Take(20).Select(field => (string)field)) +
          (((JArray)body["missingRequiredFields"]).Count > 20 ? " +" + (((JArray)body["missingRequiredFields"]).Count - 20) : ""), isShow: true);
      });
      return new JObject { ["notified"] = true };
    }

    internal static JObject OpenConfigurationPage(string address, string entry = null) {
      ConfigurationBrowserLauncher.Open(address, NodeServiceSession.ConfigurationHttpPort(), entry);
      return new JObject { ["opened"] = true };
    }

    internal static JObject OpenEditor(string editorId, string text, string generation) {
      if (!ConfigurationRuntimeBridge.Uuid(editorId) || text == null || Encoding.UTF8.GetByteCount(text) > 128 * 1024)
        throw new InvalidDataException("Invalid editor document.");
      lock (EditorGate) {
        if (Editors.TryGetValue(editorId, out var existing)) {
          if (existing.Generation != generation) throw new InvalidDataException("Editor session expired.");
          ValidateOwnedEditor(existing.File); F.RunUIAsync(() => CodeEdit.Edit(existing.File));
          return new JObject { ["opened"] = true, ["editorId"] = editorId, ["reused"] = true };
        }
        if (Editors.Count >= 64) throw new InvalidOperationException("Editor session limit.");
        var directory = Path.Combine(EditorDraftRoot, Guid.NewGuid().ToString("N"));
        RejectLinks(Path.GetDirectoryName(directory)); Directory.CreateDirectory(directory); RejectLinks(directory);
        var file = Path.Combine(directory, "configuration.yml");
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) {
          var bytes = new UTF8Encoding(false, true).GetBytes(text); stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
        }
        var document = new EditorDocument { Id = editorId, Generation = generation, File = file };
        document.Watch = CodeEdit.WatchDocument(file, saved => {
          // Coalesce queued editor saves and preserve ordering; never send concurrent writes for one document.
          lock (EditorGate) {
            if (Encoding.UTF8.GetByteCount(saved) > 128 * 1024) return;
            if (document.Sequence >= 9007199254740991L) return;
            document.PendingSequence = ++document.Sequence; document.PendingText = saved;
            if (document.Sending) return; document.Sending = true;
          }
          Task.Run(() => {
            while (true) {
              string pending; long sequence;
              lock (EditorGate) {
                if (!Editors.TryGetValue(editorId, out var current) || !ReferenceEquals(current, document) || document.PendingText == null) {
                  document.PendingText = null; document.Sending = false; return;
                }
                pending = document.PendingText; sequence = document.PendingSequence; document.PendingText = null;
              }
              try {
                ValidateOwnedEditor(file);
                Invoke("editorSaved", new JObject { ["editorId"] = editorId, ["text"] = pending, ["sequence"] = sequence }, document.Generation);
              } catch { /* Runtime sends validation status; never log document text or capabilities. */ }
            }
          });
        }, error => { /* No editor error text or source content is logged. */ });
        Editors.Add(editorId, document);
        F.RunUIAsync(() => CodeEdit.Edit(file));
        return new JObject { ["opened"] = true, ["editorId"] = editorId, ["reused"] = false };
      }
    }
    internal static void CloseEditor(string id) {
      lock (EditorGate) { if (!Editors.TryGetValue(id, out var document)) return; Editors.Remove(id); document.Watch.Dispose(); }
      // Closing stops effects. Do not delete a document the user may still have open or modify unsaved editor text.
    }
    internal static void CloseEditors() { lock (EditorGate) foreach (var id in Editors.Keys.ToArray()) CloseEditor(id); }
    private static string EditorDraftRoot => Path.GetFullPath(Path.Combine(App.tempDir, EditorDraftDirectoryName));
    private static void ValidateOwnedEditor(string file) {
      RejectLinks(file); var root = EditorDraftRoot + Path.DirectorySeparatorChar;
      if (!Path.GetFullPath(file).StartsWith(root, StringComparison.OrdinalIgnoreCase) || new FileInfo(file).Length > 128 * 1024)
        throw new InvalidDataException("Editor document unavailable.");
    }
    private static void RejectLinks(string path) {
      for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
          throw new InvalidDataException("Linked editor paths are unavailable.");
    }

    internal static JObject PickPath(string kind, Action assertAuthorized) {
      assertAuthorized(); // Recheck immediately before dispatch, not only when the RPC was initially parsed.
      string selected = null;
      F.RunUI(() => {
        assertAuthorized(); // A queued UI action may expire before the dispatcher actually executes it.
        selected = kind == "file" ? fast.controls.NativePathPicker.PickFile(null, I18n.T("Choose file"), "All files|*.*") :
          fast.controls.NativePathPicker.PickFolder(null, I18n.T("Choose folder"));
      });
      assertAuthorized(); // Do not return a selected path to an expired/replaced page session.
      if (selected == null) return new JObject { ["cancelled"] = true };
      if (selected.Length > 32767 || selected.IndexOf('\0') >= 0 || !Path.IsPathRooted(selected)) throw new InvalidDataException("Invalid picker result.");
      // Only the selected value leaves Host. Node puts it in a draft; the picker never saves configuration.
      return new JObject { ["cancelled"] = false, ["path"] = selected };
    }

    internal static JObject RestoreDevelopmentVerification(Action assertAuthorized) {
      assertAuthorized();
      F.RunUI(() => {
        assertAuthorized();
        ScriptDevelopmentPolicy.RestoreVerification();
      });
      return new JObject { ["restored"] = true };
    }

    internal static void ThemeChanged(string theme) {
      if (theme != "light" && theme != "dark") return;
      Task.Run(() => {
        var epoch = ConfigurationRuntimeBridge.Generation;
        if (epoch == null) return;
        try { Invoke("themeChanged", new JObject { ["theme"] = ThemeManager.Current, ["locale"] = Settings.Locale }, epoch); } catch { }
      });
    }

    internal static JObject NotifyCommitted(JArray affected, string expectedGeneration) {
      var warnings = new JArray();
      foreach (JObject item in affected) {
        var file = (string)item["file"];
        try {
          if (ConfigurationRuntimeBridge.Generation != expectedGeneration || !IsConfiguredSource(file)) throw new InvalidOperationException();
          // These are the existing authorized host reload effects, after the runtime committed and refreshed its own lifecycle.
          RefreshSource(file);
        } catch { warnings.Add("Configuration was saved; a host command or schedule refresh must be retried."); }
      }
      GrpcMessageBus.Publish(ScriptConfigurationService.ChangedTopic, new JObject { ["files"] = new JArray(affected.Select(item => (string)item["file"])) }.ToString(Newtonsoft.Json.Formatting.None));
      return new JObject { ["warnings"] = new JArray(warnings.Select(value => (string)value).Distinct()) };
    }

    /// <summary>Rebuilds one source and schedules coalesced warmup unless the caller owns a deferred batch.</summary>
    internal static void RefreshSource(string file) {
      ScriptConfigurationService.CacheDisplayMetadata(file);
      ScriptConfigurationService.PrepareBindings();
      var category = Settings.NodeProjectRoots.Select(root => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
        .Where(root => Path.GetFullPath(file).StartsWith(root, StringComparison.OrdinalIgnoreCase))
        .Select(root => Path.GetFullPath(file).Substring(root.Length).Split(Path.DirectorySeparatorChar)[0]).FirstOrDefault();
      var deferred = Search.DeferIndexWarmup;
      Search.DeferIndexWarmup = true;
      try {
        if (category == "cmd" || loader.Js.cmdsOfFile.ContainsKey(file)) loader.Js.ReloadFile(file);
        else if (category == "input" || loader.Input.cmdsOfFile.ContainsKey(file)) loader.Input.ReloadFile(file);
        else if (category == "copy" || loader.Copy.cmdsOfFile.ContainsKey(file)) loader.Copy.ReloadFile(file);
        else if (category == "hotkey" || loader.HotkeyCmd.cmdsOfFile.ContainsKey(file)) loader.HotkeyCmd.ReloadFile(file);
        else Search.Default().Refresh(true);
      } finally {
        Search.DeferIndexWarmup = deferred;
      }
      if (!deferred) Search.Default().ScheduleIndexWarmup();
    }

    internal static bool IsConfiguredSource(string file) {
      if (string.IsNullOrEmpty(file) || file.Length > 32767) return false;
      try {
        var full = ScriptConfigurationService.PhysicalPath(file);
        return Settings.NodeProjectRoots.Any(root => full.StartsWith(ScriptConfigurationService.PhysicalPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
      } catch { return false; }
    }
  }
}
