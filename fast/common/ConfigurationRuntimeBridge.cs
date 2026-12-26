using System;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Threading;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>
  /// Fixed storage/OS effects for the authenticated runtime. No script parsing, draft, type,
  /// import, alias, cron, grant-planning or metadata authority lives here. The Node runtime
  /// supplies a complete validated plan. This boundary validates target identity and CAS.
  /// </summary>
  internal static partial class ConfigurationRuntimeBridge {
    internal const string Topic = "configurationRuntime";
    private static ItemMobile itemMobile;
    private static readonly HashSet<string> PhoneActions = new HashSet<string>(StringComparer.Ordinal) {
      "add", "store", "save", "move", "take", "flash", "remove", "confirm", "finish", "importIcon"
    };
    private static readonly HashSet<string> InventoryRejections = new HashSet<string>(StringComparer.Ordinal) {
      "STALE_REVISION", "DEVICE_OFFLINE", "DEVICE_UNAVAILABLE", "INVALID_ITEM", "INVALID_QUANTITY",
      "INSUFFICIENT_STOCK", "DUPLICATE_CODE", "ITEM_IN_BATCH", "LIMIT_EXCEEDED", "INVALID_ICON",
      "UNKNOWN_ACTION", "STORE_UNAVAILABLE", "DEVICE_UNCONFIRMED"
    };
    private const int MaxRequestBytes = 8 * 1024 * 1024; // Existing TaskThread server explicitly accepts 32 MiB.
    private const int MaxResponseBytes = 8 * 1024 * 1024;
    private const int MaxRows = 20000;
    private const string LicenseStateKey = "license:closed:state:v1";
    private static readonly object Gate = new object();
    private static string activeSession, generation;
    private static readonly Dictionary<string, JArray> snapshots = new Dictionary<string, JArray>(StringComparer.Ordinal);
    private static readonly Queue<string> snapshotOrder = new Queue<string>();

    /// <summary>Returns only utility bindings from the configured private library's sealed receipt.</summary>
    private static JObject PackageUtilityBindings() {
      var root = Path.GetFullPath(Settings.NodeProjectRoot).TrimEnd('\\', '/');
      var library = ScriptPackageService.LibraryId(root);
      var receipt = ScriptPackageReceipts.Read(root, library);
      var bindings = receipt.Document["utilities"] as JArray ?? new JArray();
      return new JObject { ["root"] = root, ["libraryId"] = library,
        ["receiptSha256"] = receipt.Sha256 == null ? JValue.CreateNull() : new JValue(receipt.Sha256),
        ["bindings"] = new JArray(bindings.OfType<JObject>().Select(item => new JObject {
          ["name"] = item["name"].DeepClone(), ["export"] = item["export"].DeepClone(), ["path"] = item["path"].DeepClone() })) };
    }

    private sealed class RoutingState {
      internal readonly string Generation;
      internal RoutingState(string value) { Generation = value; }
    }
    private static RoutingState publishedRouting;
    // Routing/readiness metadata never grants authority. Final checks retain the session lease and Gate.
    internal static string Generation => Volatile.Read(ref publishedRouting)?.Generation;

    /// <summary>Runs a native-selected effect under the same admission and configuration-generation ordering as RPC effects.</summary>
    internal static void WithNativeApiDeviceAuthority(string credential, string expectedGeneration, Action effect) {
      // The caller holds NodeServiceSession's admission lease; never acquire it after Gate.
      lock (Gate) {
        Require(activeSession == credential && generation == expectedGeneration && Generation == expectedGeneration,
          "GENERATION_CHANGED");
        RequireNoPendingCopyRepair("apiTlsSetup");
        RequireNoPendingTrust(null);
        RequireNoPendingIdentity();
        RequireNoPendingRestore(null);
        Require(!HasPendingUnifiedRecovery(), "BACKUP_RESTORE_PENDING");
        effect();
      }
    }
    private static bool CurrentGenerationIs(string expected) {
      if (!ConfigurationRuntimeEffects.IsUiThread) { lock (Gate) return generation == expected; }
      if (!Monitor.TryEnter(Gate, 0)) throw new BridgeException("NOT_READY");
      try { return generation == expected; } finally { Monitor.Exit(Gate); }
    }
    private static IDisposable AcquireDeferredSession(ServerCallContext context, string credential) {
      if (!ConfigurationRuntimeEffects.IsUiThread) return NodeServiceSession.AcquireConfigurationSession(context, credential);
      try { return NodeServiceSession.AcquireConfigurationSessionIfAvailable(context, credential); }
      catch (RpcException error) when (error.StatusCode == StatusCode.Unavailable) { throw new BridgeException("NOT_READY"); }
    }

    internal static JObject Handle(string json, ServerCallContext context) {
      string requestedGeneration = null;
      var commitMayHaveSucceeded = false;
      Func<JObject> deferred = null;
      JObject completed = null;
      var routingPublished = false;
      var elapsed = Stopwatch.StartNew();
      string timingOperation = null;
      IDisposable packageRead = null;
      long lockWait = 0;
      var timingStatus = "unavailable";
      string contentPhase = null;
      string inspectPhase = null;
      try {
        packageRead = ScriptPackageHostBarrier.Read();
        var body = Parse(json, MaxRequestBytes);
        Require((int?)body["protocol"] == 1, "PROTOCOL_INVALID");
        var operation = Text(body, "operation", 64); timingOperation = operation;
        var session = Text(body, "session", 256);
        requestedGeneration = Text(body, "generation", 36);
        Require(Uuid(requestedGeneration), "GENERATION_INVALID");
        // Browser leases use the same strong admission but survive transient Node generations.
        // This independent admission branch manages only its existing browser-session ledger;
        // it cannot access configuration, execute runtime effects, or publish routing.
        if (ConfigurationBrowserSessionBridge.IsOperation(operation)) {
          var browserResult = ConfigurationBrowserSessionBridge.Shared.Handle(body, context);
          timingStatus = "ok";
          return new JObject { ["protocol"] = 1, ["generation"] = requestedGeneration, ["ok"] = true,
            ["result"] = browserResult };
        }
        // The lease holds NodeServiceSession.Sync across validation and the final DB commit.
        // A reconnect cannot revoke/admit a different session midway through this effect.
        var lockWatch = Stopwatch.StartNew();
        using (NodeServiceSession.AcquireConfigurationSession(context, session)) lock (Gate) {
          lockWait = lockWatch.ElapsedMilliseconds;
          if (activeSession != session) {
            itemMobile = null;
            Volatile.Write(ref publishedRouting, null);
            activeSession = session; generation = null; snapshots.Clear(); snapshotOrder.Clear();
            NodeContentSources.Reset();
            ConfigurationRuntimeEffects.CloseEditors();
            CloseBackupPreviews();
            BackupDirectoryDrafts.Clear();
            ResetTrustSession();
          }
          if (operation == "inspect" && generation == null) generation = requestedGeneration;
          Require(generation == requestedGeneration, "GENERATION_CHANGED");
          JObject result;
          RequireNoPendingCopyRepair(operation);
          if (operation != "inspect" && operation != "reconcileScriptIdentities") RequireNoPendingTrust(null);
          switch (operation) {
            case "itemInventoryMobile":
            case "itemMobileProbe":
            case "itemMobileLogin":
            case "itemMobileState":
            case "itemMobileChange":
            case "itemInventoryState":
            case "itemInventoryChange": {
              Require(Generation == requestedGeneration, "GENERATION_CHANGED");
              RequireNoPendingIdentity();
              RequireNoPendingRestore(null);
              Require(!HasPendingUnifiedRecovery(), "BACKUP_RESTORE_PENDING");
              var mobile = operation.StartsWith("itemMobile", StringComparison.Ordinal);
              var mutable = operation == "itemInventoryChange" || operation == "itemMobileChange";
              var request = body["request"] as JObject;
              Require(request != null && (mutable || operation == "itemInventoryMobile" || operation == "itemMobileLogin" || request.Count == 0) &&
                Encoding.UTF8.GetByteCount(request.ToString(Formatting.None)) <= 160 * 1024, "INVALID_FIELD");
              CheckTree(request);
              context.CancellationToken.ThrowIfCancellationRequested();
              var origin = Text(body, "origin", 256);
              var browser = ConfigurationBrowserSessionBridge.Shared;
              if (mobile || operation == "itemInventoryMobile") {
                if (itemMobile != null && !itemMobile.Active(generation, owner => browser.OwnsItems(context, session, owner)))
                  itemMobile = null;
              }
              if (mobile) {
                Shape(body, "protocol", "operation", "session", "generation", "origin", "peer", "token", "request");
                var remote = Text(body, "peer", 45, true);
                var token = Text(body, "token", 43, true);
                if (operation == "itemMobileProbe") {
                  result = itemMobile?.Probe(origin) ?? new JObject { ["active"] = false, ["expiresAt"] = 0 };
                  break;
                }
                if (operation == "itemMobileLogin") {
                  Shape(request, "code");
                  Require(token == "", "INVALID_FIELD");
                  result = itemMobile?.Login(origin, remote, Text(request, "code", 8)) ?? ItemMobile.Denied();
                  break;
                }
                if (itemMobile?.Allows(origin, remote, token) != true) {
                  result = ItemMobile.Denied();
                  break;
                }
                if (mutable && !PhoneActions.Contains(Text(request, "action", 24))) {
                  result = new JObject { ["rejected"] = "FORBIDDEN" };
                  break;
                }
              } else {
                Shape(body, "protocol", "operation", "session", "generation", "origin", "browserToken", "csrfToken", "authorizationExpiresAt", "request");
                var browserToken = Text(body, "browserToken", 43);
                Require(browser.ValidateItems(context, session, origin, browserToken, Text(body, "csrfToken", 43)), "HOST_SESSION_EXPIRED");
                RequireEffectDeadline(body);
                if (operation == "itemInventoryMobile") {
                  Shape(request, "action", "mobileOrigin");
                  var mode = Text(request, "action", 8);
                  var target = Text(request, "mobileOrigin", 128, true);
                  var digest = ItemMobile.Digest(browserToken);
                  if (mode == "off") itemMobile = null;
                  else if (mode != "status") {
                    Require(ItemMobile.ValidOrigin(mode, target), "INVALID_FIELD");
                    itemMobile = new ItemMobile(generation, digest, mode, target);
                  }
                  result = itemMobile?.Status(digest) ?? ItemMobile.Disabled();
                  break;
                }
              }
              commitMayHaveSucceeded = mutable;
              try {
                result = new JObject { ["state"] = mutable ? ItemInventory.Change(request) : ItemInventory.State() };
                if (!mobile && !mutable) ConfigurationRuntimeEffects.ApplyItemNavigation(result);
              } catch (InvalidOperationException error) when (InventoryRejections.Contains(error.Message)) {
                commitMayHaveSucceeded = false;
                result = new JObject { ["rejected"] = error.Message };
              }
              break;
            }
            case "apiTlsSetup":
              // A browser/HTTP request must never create or enable an issuer, even with a session flag.
              throw new BridgeException("NATIVE_ACTION_REQUIRED");
            case "apiTlsStatus":
              Shape(body, "protocol", "operation", "session", "generation");
              deferred = () => new JObject { ["state"] = ApiTlsNativeOwner.PreparationStatus() };
              result = new JObject(); break;
            case "apiDeviceRead":
              Shape(body, "protocol", "operation", "session", "generation", "ledgerVersion", "zeroScope");
              Require(body["zeroScope"] == null || body["zeroScope"].Type == JTokenType.Boolean && (bool)body["zeroScope"], "INVALID_FIELD");
              Require(body["ledgerVersion"] == null || body["ledgerVersion"].Type == JTokenType.Integer && ((int)body["ledgerVersion"] == 2 || (int)body["ledgerVersion"] == 3), "INVALID_FIELD");
              deferred = () => ApiDeviceGrantLedger.Shared.Read((int?)body["ledgerVersion"] ?? 1, (bool?)body["zeroScope"] == true); result = new JObject(); break;
            case "apiDeviceCertificateCopy":
              Shape(body, "protocol", "operation", "session", "generation", "format", "owner", "authorizationExpiresAt");
              RequireEffectDeadline(body);
              var certificateFormat = Text(body, "format", 12);
              Require(certificateFormat == "crt" || certificateFormat == "cer", "INVALID_FIELD");
              var certificateOwner = Text(body, "owner", 64);
              Require(Regex.IsMatch(certificateOwner, "^[a-f0-9]{64}$"), "INVALID_FIELD");
              var certificateAuthority = NodeServiceSession.CapturePairAuthority(context, session);
              var certificateOwnerGuard = ConfigurationBrowserSessionBridge.Shared.CaptureApiEffectOwner(context, session, certificateOwner);
              deferred = () => ApiTlsNativeOwner.CopyPublicCertificate(certificateFormat, effect => certificateAuthority(() => {
                lock (Gate) {
                  Action validate = () => {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    Require(activeSession == session && generation == requestedGeneration && Generation == requestedGeneration, "GENERATION_CHANGED");
                    RequireEffectDeadline(body); RequireNoPendingCopyRepair("apiDeviceCertificateCopy"); RequireNoPendingTrust(null);
                    RequireNoPendingIdentity(); RequireNoPendingRestore(null);
                    Require(!HasPendingUnifiedRecovery(), "BACKUP_RESTORE_PENDING");
                  };
                  certificateOwnerGuard(() => { validate(); effect(); validate(); });
                }
              }), () => commitMayHaveSucceeded = true);
              result = new JObject(); break;
            case "apiDeviceLink":
              Shape(body,"protocol","operation","session","generation","request","owner","authorizationExpiresAt");
              RequireEffectDeadline(body);
              Require((long)body["authorizationExpiresAt"] <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+90000,"INVALID_FIELD");
              var linkOwner=Text(body,"owner",64);
              Require(Regex.IsMatch(linkOwner,"^[a-f0-9]{64}$"),"INVALID_FIELD");
              var linkRequest=body["request"] as JObject;
              Require(linkRequest!=null,"INVALID_FIELD");
              var linkAction=Text(linkRequest,"action",10);
              Require(new[]{"open","update","lease","cancel","reconcile"}.Contains(linkAction),"INVALID_FIELD");
              var addDeviceToken=linkRequest["deviceId"]!=null;
              var linkId=linkAction=="open" || linkAction=="reconcile"?null:Text(linkRequest,"id",32);
              Require(linkId==null || Regex.IsMatch(linkId,"^[a-f0-9]{32}$"),"INVALID_FIELD");
              if(addDeviceToken){
                Shape(linkRequest,"action","deviceId","operationId","revision","scan");
                Require(linkAction=="open" && linkRequest.Count==5 && Uuid(Text(linkRequest,"deviceId",36)) &&
                  Uuid(Text(linkRequest,"operationId",36)) && linkRequest["scan"].Type==JTokenType.Boolean && (bool)linkRequest["scan"],"INVALID_FIELD");
                Revision(Text(linkRequest,"revision",16));
              } else if(linkAction=="open" || linkAction=="update"){
                Shape(linkRequest,"action","id","operationId","revision","name","apis","autoName","zeroScope","registerOnly","scan");
                Require(linkRequest["registerOnly"] == null || linkRequest["registerOnly"].Type == JTokenType.Boolean && (bool)linkRequest["registerOnly"] && (bool?)linkRequest["zeroScope"] == true && linkRequest["apis"] is JArray registrationApis && registrationApis.Count == 0, "INVALID_FIELD");
                Require(linkRequest["zeroScope"] == null || linkRequest["zeroScope"].Type == JTokenType.Boolean && (bool)linkRequest["zeroScope"], "INVALID_FIELD");
                Require(linkRequest["scan"]==null || linkAction=="open" && linkRequest["scan"].Type==JTokenType.Boolean &&
                  (bool)linkRequest["scan"] && (bool?)linkRequest["registerOnly"]==true && (bool?)linkRequest["zeroScope"]==true,"INVALID_FIELD");
                Require(linkAction!="open" || linkRequest["id"]==null,"INVALID_FIELD");
                Require(linkRequest["apis"] is JArray && ((JArray)linkRequest["apis"]).Count<=100,"INVALID_FIELD");
                foreach(var api in (JArray)linkRequest["apis"])RequireResolvedIdentity((string)api);
              } else if(linkAction=="reconcile"){
                Shape(linkRequest,"action","operationId");
                Require(Guid.TryParseExact(Text(linkRequest,"operationId",36),"D",out _),"INVALID_FIELD");
              } else Shape(linkRequest,"action","id");
              var immutableLinkRequest=(JObject)linkRequest.DeepClone();
              immutableLinkRequest.Remove("id");immutableLinkRequest["action"]=addDeviceToken?"addToken":"create";immutableLinkRequest["flow"]="link";
              deferred=()=>{
                RevalidateDeferredEffect(body,context);
                var authorityScope=session+":"+requestedGeneration;
                if(linkAction!="open" && linkAction!="reconcile" && linkAction!="lease")
                  return ApiDevicePairBroker.ManageLink(linkOwner,linkId,linkAction,immutableLinkRequest);
                var inlineAuthority=NodeServiceSession.CapturePairAuthority(context,session);
                var inlineOwner=ConfigurationBrowserSessionBridge.Shared.CaptureApiEffectOwner(context,session,linkOwner);
                Action<Action> inlineCommit=effect=>inlineAuthority(()=>{lock(Gate){
                  Require(activeSession==session && generation==requestedGeneration,"GENERATION_CHANGED");inlineOwner(effect);
                }});
                if(linkAction=="lease")
                  return ApiDevicePairBroker.ManageLink(linkOwner,linkId,linkAction,immutableLinkRequest,authorityScope,
                    effect=>{RevalidateDeferredEffect(body,context);inlineCommit(effect);});
                if(linkAction=="reconcile")return ApiDevicePairBroker.ReconcileLink(linkOwner,authorityScope,(string)linkRequest["operationId"],
                  effect=>{RevalidateDeferredEffect(body,context);inlineCommit(effect);});
                var approvedLink=(JObject)immutableLinkRequest.DeepClone();
                if(addDeviceToken){
                  var target=ApiDeviceGrantLedger.Shared.Read(3,true)["devices"].SingleOrDefault(device =>
                    (string)device["id"]==(string)approvedLink["deviceId"]);
                  Require(target!=null && ((long)target["revision"]).ToString(System.Globalization.CultureInfo.InvariantCulture)==(string)approvedLink["revision"] &&
                    (!(target["tokens"] is JArray tokenList) || tokenList.Count<32),"INVALID_FIELD");
                  approvedLink["name"]=target["name"].DeepClone();
                  approvedLink["apis"]=target["apis"].DeepClone();
                  approvedLink["zeroScope"]=true;
                }
                return ApiDevicePairBroker.Begin(approvedLink,(long)body["authorizationExpiresAt"],
                  ()=>RevalidateDeferredEffect(body,context),()=>inlineCommit(()=>{}),inlineCommit,linkOwner,authorityScope);
              };
              result=new JObject();break;
            case "apiDevicePair":
              Shape(body,"protocol","operation","session","generation","request","authorizationExpiresAt","owner");
              var pairWindow = OptionalApiEffectOwner(body);
              RequireEffectDeadline(body);
              var pairRequest=body["request"] as JObject;
              Require(pairRequest!=null,"INVALID_FIELD");
              Shape(pairRequest,"action","operationId","revision","name","apis","autoName","flow");
              Require(pairRequest["autoName"] == null || pairRequest["autoName"].Type == JTokenType.Boolean, "INVALID_FIELD");
              Require(pairRequest["flow"] == null || pairRequest["flow"].Type == JTokenType.String && (string)pairRequest["flow"] == "link", "INVALID_FIELD");
              Require((string)pairRequest["action"]=="create" && pairRequest["apis"] is JArray && ((JArray)pairRequest["apis"]).Count>0 && ((JArray)pairRequest["apis"]).Count<=100,"INVALID_FIELD");
              foreach(var api in (JArray)pairRequest["apis"])RequireResolvedIdentity((string)api);
              var immutablePairRequest=(JObject)pairRequest.DeepClone();
              deferred=()=>{
                RevalidateDeferredEffect(body,context);
                var pairAuthority=NodeServiceSession.CapturePairAuthority(context,session);
                var pairOwner = pairWindow == null ? null : ConfigurationBrowserSessionBridge.Shared.CaptureApiEffectOwner(context, session, pairWindow);
                Action<Action> pairCommit=effect=>pairAuthority(()=>{lock(Gate){
                  Require(activeSession==session && generation==requestedGeneration,"GENERATION_CHANGED");
                  if (pairOwner == null) effect(); else pairOwner(effect);
                }});
                return ApiDevicePairBroker.Begin(immutablePairRequest,(long)body["authorizationExpiresAt"],
                  ()=>RevalidateDeferredEffect(body,context),()=>pairCommit(()=>{}),pairCommit);
              };
              result=new JObject();break;
            case "apiDeviceChange":
              Shape(body, "protocol", "operation", "session", "generation", "request", "authorizationExpiresAt", "owner", "scopeSave", "inlineRevoke");
              var deviceWindow = OptionalApiEffectOwner(body);
              RequireEffectDeadline(body);
              var deviceRequest = body["request"] as JObject;
              Require(deviceRequest != null, "INVALID_FIELD");
              var deviceAction = Text(deviceRequest, "action", 10);
              var scopeSave = body["scopeSave"] as JObject;
              var inlineRevoke = body["inlineRevoke"] != null;
              Require(!inlineRevoke || deviceAction == "revoke" && body["inlineRevoke"].Type == JTokenType.Boolean &&
                (bool)body["inlineRevoke"] && scopeSave != null, "INVALID_FIELD");
              Require(body["scopeSave"] == null ||
                (deviceAction == "scopes" || deviceAction == "pause" || deviceAction == "resume" || inlineRevoke) &&
                scopeSave != null && scopeSave.Count == 3, "INVALID_FIELD");
              string saveOrigin = null, saveToken = null, saveCsrf = null;
              if (scopeSave != null) {
                Shape(scopeSave, "origin", "token", "csrfToken");
                saveOrigin = Text(scopeSave, "origin", 256);
                saveToken = Text(scopeSave, "token", 43);
                saveCsrf = Text(scopeSave, "csrfToken", 43);
              }
              Action validateScopeSave = () => {
                if (scopeSave != null)
                  ConfigurationBrowserSessionBridge.Shared.RequireManualApiSave(context, session, saveOrigin, saveToken, saveCsrf);
              };
              var deviceScopeInventory = copyInventory;
              if (deviceAction == "create") {
                Shape(deviceRequest, "action", "operationId", "revision", "name", "apis");
                Require(deviceRequest["apis"] is JArray && ((JArray)deviceRequest["apis"]).Count <= 100, "INVALID_FIELD");
                foreach (var api in (JArray)deviceRequest["apis"]) RequireResolvedIdentity((string)api);
              } else if (deviceAction == "scopes") {
                Shape(deviceRequest, "action", "operationId", "revision", "id", "apis", "zeroScope", "name");
                Require(deviceRequest.Count == 5 + (deviceRequest["zeroScope"] == null ? 0 : 1) + (deviceRequest["name"] == null ? 0 : 1) &&
                  Uuid(Text(deviceRequest, "id", 36)) && Uuid(Text(deviceRequest, "operationId", 36)), "INVALID_FIELD");
                if (deviceRequest["name"] != null) {
                  Require(scopeSave != null && deviceRequest["name"].Type == JTokenType.String, "INVALID_FIELD");
                  var requestedName = (string)deviceRequest["name"];
                  Require(requestedName.Trim().Length >= 1 && requestedName.Trim().Length <= 80 && !requestedName.Any(char.IsControl), "INVALID_FIELD");
                }
                Revision(Text(deviceRequest, "revision", 16)); RequireApiDeviceScopeSelection(deviceRequest, deviceScopeInventory);
              } else if (deviceAction == "pause" || deviceAction == "resume") {
                Shape(deviceRequest, "action", "operationId", "revision", "id");
                Require(deviceRequest.Count == 4 && Uuid(Text(deviceRequest, "id", 36)) && Uuid(Text(deviceRequest, "operationId", 36)), "INVALID_FIELD");
                Revision(Text(deviceRequest, "revision", 16)); RequireApiDeviceInventory(deviceScopeInventory);
              } else if (deviceAction == "dropToken") {
                Shape(deviceRequest, "action", "operationId", "revision", "id", "tokenId");
                Require(deviceWindow != null && deviceRequest.Count == 5 && Uuid(Text(deviceRequest, "id", 36)) &&
                  Uuid(Text(deviceRequest, "tokenId", 36)) && Uuid(Text(deviceRequest, "operationId", 36)), "INVALID_FIELD");
                Revision(Text(deviceRequest, "revision", 16));
              } else if (inlineRevoke) {
                Shape(deviceRequest, "action", "operationId", "revision", "id");
                Require(deviceRequest.Count == 4 && Uuid(Text(deviceRequest, "id", 36)) && Uuid(Text(deviceRequest, "operationId", 36)), "INVALID_FIELD");
                Revision(Text(deviceRequest, "revision", 16));
              } else if (deviceAction == "rename") { Shape(deviceRequest, "action", "operationId", "revision", "id", "name");
              } else { Require(deviceAction == "rotate" || deviceAction == "revoke", "INVALID_FIELD"); Shape(deviceRequest, "action", "operationId", "revision", "id"); }
              var immutableDeviceRequest = (JObject)deviceRequest.DeepClone();
              var deviceEffectDeadline = (long)body["authorizationExpiresAt"];
              var deviceEffectCancellation = context.CancellationToken;
              deferred = () => {
                validateScopeSave();
                var deviceOwner = deviceWindow == null ? null : ConfigurationBrowserSessionBridge.Shared.CaptureApiEffectOwner(context, session, deviceWindow);
                return ApiDeviceGrantLedger.Shared.Change(immutableDeviceRequest,
                summary => {
                  if (scopeSave != null) {
                    validateScopeSave();
                    return (string)summary["action"] == deviceAction &&
                      (string)summary["id"] == (string)immutableDeviceRequest["id"] &&
                      (deviceAction != "scopes" || JToken.DeepEquals(summary["apis"], immutableDeviceRequest["apis"]) &&
                        (immutableDeviceRequest["name"] == null || (string)summary["name"] == ((string)immutableDeviceRequest["name"]).Trim()));
                  }
                  return deviceAction == "scopes" || deviceAction == "pause" || deviceAction == "resume"
                    ? ApiDeviceAuthorizationNative.Confirm(summary, () => deviceEffectCancellation.IsCancellationRequested ||
                      DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= deviceEffectDeadline)
                    : ApiDeviceAuthorizationNative.Confirm(summary);
                },
                (name, bearer) => {
                  deviceOwner?.Invoke(() => { });
                  ApiDeviceAuthorizationNative.Reveal(name, bearer);
                },
                () => {
                  deviceOwner?.Invoke(() => { });
                  if (deviceAction != "scopes" && deviceAction != "pause" && deviceAction != "resume") { RevalidateDeferredEffect(body, context); return; }
                  using (AcquireDeferredSession(context, session)) lock (Gate) {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    Require(activeSession == session && generation == requestedGeneration, "GENERATION_CHANGED"); RequireEffectDeadline(body);
                    if (deviceAction == "scopes") RequireApiDeviceScopeSelection(immutableDeviceRequest, deviceScopeInventory);
                    else RequireApiDeviceInventory(deviceScopeInventory);
                  }
                }, commit => {
                  using (NodeServiceSession.AcquireConfigurationSession(context, session)) lock (Gate) {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    Require(activeSession == session && generation == requestedGeneration, "GENERATION_CHANGED");
                    RequireEffectDeadline(body);
                    if (deviceAction == "scopes") RequireApiDeviceScopeSelection(immutableDeviceRequest, deviceScopeInventory);
                    if (deviceAction == "pause" || deviceAction == "resume") RequireApiDeviceInventory(deviceScopeInventory);
                    validateScopeSave();
                    if (deviceOwner == null) { commit(); return; }
                    var entered = false;
                    try { deviceOwner(() => { entered = true; commit(); }); }
                    catch (InvalidOperationException error) when (!entered && error.Message == "API_PAIR_OWNER_CLOSED") { }
                  }
                }, allowScopeName: deviceAction == "scopes" && scopeSave != null);
              };
              result = new JObject(); break;
            case "packageUtilityBindings":
              Shape(body, "protocol", "operation", "session", "generation");
              result = PackageUtilityBindings(); break;
            case "packageDataRecovery":
              Shape(body, "protocol", "operation", "session", "generation");
              result = ScriptPackageData.RecoveryMetadata(); break;
            case "verifyPackageDataRecovery":
              Shape(body, "protocol", "operation", "session", "generation", "libraryId", "receiptSha256");
              Require(Uuid(Text(body, "libraryId", 36)) && IsHash(Text(body, "receiptSha256", 64)), "INVALID_FIELD");
              result = ScriptPackageData.RecoveryVerify((string)body["libraryId"], (string)body["receiptSha256"]); break;
            case "readPackageDataRecovery":
              Shape(body, "protocol", "operation", "session", "generation", "libraryId", "receiptSha256", "index", "offset");
              Require(Uuid(Text(body, "libraryId", 36)) && IsHash(Text(body, "receiptSha256", 64)) && body["index"]?.Type == JTokenType.Integer && body["offset"]?.Type == JTokenType.Integer, "INVALID_FIELD");
              result = ScriptPackageData.RecoveryRead((string)body["libraryId"], (string)body["receiptSha256"], (int)body["index"], (long)body["offset"]); break;
            case "legacyHexoSettings":
              Shape(body, "protocol", "operation", "session", "generation");
              result = new JObject { ["hexoNote"] = Settings.HexoNote ?? "", ["localBaseUrl"] = Settings.HexoNoteLocalBaseUrl ?? "", ["remoteBaseUrl"] = Settings.HexoNoteBaseUrl ?? "" }; break;
            case "registerContentItems":
              contentPhase = "content-admission";
              Require(!ConfigurationRuntimeEffects.IsUiThread, "NOT_READY");
              Shape(body, "protocol", "operation", "session", "generation", "scriptId", "sourceId", "version", "items", "withdrawn");
              RequireResolvedIdentity(Text(body, "scriptId", 36));
              var contentHexo = false;
              result = RegisterContentItems(body, value => { contentHexo = value; return new JObject(); });
              var contentRequest = NodeContentSources.Reserve(body);
              deferred = () => {
                contentPhase = "content-build";
                return NodeContentSources.Run(contentRequest, body, contentHexo, publish => {
                contentPhase = "content-publish";
                context.CancellationToken.ThrowIfCancellationRequested();
                using (ScriptPackageHostBarrier.Read())
                using (NodeServiceSession.AcquireConfigurationSession(context, session)) lock (Gate) {
                  Require(activeSession == session && generation == requestedGeneration, "GENERATION_CHANGED");
                  RequireResolvedIdentity(Text(body, "scriptId", 36));
                  RequireNoPendingCopyRepair(operation); RequireNoPendingTrust(null);
                  return RegisterContentItems(body, value => { Require(value == contentHexo, "CONTENT_SOURCE_CHANGED"); var receipt = publish(); if (receipt != null) commitMayHaveSucceeded = true; return receipt; });
                }
              }, context.CancellationToken);
              };
              break;
            case "inspect":
              inspectPhase = "inspect-store";
              Shape(body, "protocol", "operation", "session", "generation", "includeCredentials");
              Require(body["includeCredentials"] == null || body["includeCredentials"].Type == JTokenType.Boolean, "INVALID_FIELD");
              var identityRecoveryPending = false;
              using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
                var protection = ConfigurationProtectedDigest.Read(db, tx);
                // The existing aggregate still authenticates stored configuration and legacy material.
                // Script bytes, development mode and approval history no longer grant execution.
                Require(protection.CopyRepairBarrier == null, "IDENTITY_REPAIR_BARRIER_PENDING");
                var journal = ReadPendingIdentityJournal(db, tx);
                identityRecoveryPending = journal != null;
                if (identityRecoveryPending) Require((string)journal["beforeRoot"] == protection.TrustedSetHash, "TRUST_RECOVERY_REQUIRED");
                else {
                  inspectPhase = "inspect-trust";
                  LicenseRuntime.VerifyScriptTrust(db, tx, protection.TrustedSetHash);
                }
              }
              inspectPhase = "inspect-vault";
              var secretWrite = !identityRecoveryPending && (bool?)body["includeCredentials"] == true && CredentialVault.CanWriteExistingCredentials();
              inspectPhase = "inspect-metadata";
              result = new JObject { ["atomicCommitSupported"] = true, ["exactRetrySupported"] = true,
                ["contentSourcesReady"] = TaskThread.ContentSourcesReady, ["hostStartupId"] = TaskThread.ContentStartupId,
                ["existingProtector"] = identityRecoveryPending ? "identity-recovery-pending" : "not-inspected", ["storageContract"] = "config-json-v1",
                ["identityRecoveryPending"] = identityRecoveryPending,
                ["theme"] = ThemeManager.Current, ["locale"] = Settings.Locale,
                // A pending identity journal exposes only bounded reconciliation, never protected data/effects.
                ["capabilities"] = new JObject { ["apiDevices"] = !identityRecoveryPending, ["apiDeviceScopeEdit"] = !identityRecoveryPending, ["apiDeviceSingleSave"] = !identityRecoveryPending, ["apiDeviceInlineName"] = !identityRecoveryPending, ["apiDeviceInlineRevoke"] = !identityRecoveryPending, ["apiDeviceSingleState"] = !identityRecoveryPending, ["apiDeviceEffectOwner"] = !identityRecoveryPending, ["apiDeviceZeroScope"] = !identityRecoveryPending, ["apiDeviceZeroRegistration"] = !identityRecoveryPending, ["apiDeviceLinkReconcile"] = !identityRecoveryPending, ["apiDeviceLinkScan"] = !identityRecoveryPending, ["apiDeviceTokens"] = !identityRecoveryPending, ["apiDevicePause"] = !identityRecoveryPending, ["apiTlsSetup"] = false, ["apiTlsAutomatic"] = !identityRecoveryPending, ["apiDevicePair"] = !identityRecoveryPending, ["apiDeviceLink"] = !identityRecoveryPending, ["apiDeviceInlineLink"] = !identityRecoveryPending, ["apiDeviceCodePairing4"] = !identityRecoveryPending, ["apiDeviceCertificateFileCopy"] = !identityRecoveryPending, ["snapshot"] = !identityRecoveryPending, ["commit"] = !identityRecoveryPending, ["editor"] = !identityRecoveryPending, ["pickPath"] = !identityRecoveryPending, ["backup"] = !identityRecoveryPending, ["backupUnified"] = !identityRecoveryPending, ["backupPasswordManagement"] = !identityRecoveryPending, ["backupDirectoryDraft"] = !identityRecoveryPending, ["scriptPackage"] = !identityRecoveryPending,
                  ["identityReconciliation"] = true, ["sourceIdentityRepair"] = !identityRecoveryPending, ["sourceIdentityRepairOwners"] = !identityRecoveryPending, ["sourceIdentityAssignment"] = !identityRecoveryPending,
                  ["contentEncryptionV1"] = true,
                  ["secretWrite"] = secretWrite } };
              inspectPhase = "inspect-complete";
              break;
            case "reconcileScriptIdentities":
              Shape(body, "protocol", "operation", "session", "generation", "targets", "sourceEntries");
              result = ReconcileScriptIdentities(body, () => {
                context.CancellationToken.ThrowIfCancellationRequested();
                Require(activeSession == session && generation == requestedGeneration, "GENERATION_CHANGED");
              }); break;
            case "observeScriptSourceInventory":
              Shape(body, "protocol", "operation", "session", "generation", "entries", "verifiedFeatures");
              result = ObserveScriptSourceInventory(body, () => {
                context.CancellationToken.ThrowIfCancellationRequested();
                Require(activeSession == session && generation == requestedGeneration, "GENERATION_CHANGED");
              }); break;
            case "assignMissingScriptIdentity":
              Shape(body, "protocol", "operation", "session", "generation", "target", "edit", "authorizationExpiresAt");
              RequireEffectDeadline(body); result = AssignMissingScriptIdentity(body, () => RevalidateDeferredEffect(body, context)); break;
            case "repairScriptCopyIdentity":
              Shape(body, "protocol", "operation", "session", "generation", "inventoryToken", "owner", "candidate", "package", "edit", "authorizationExpiresAt");
              RequireEffectDeadline(body); result = RepairScriptCopyIdentity(body, () => RevalidateDeferredEffect(body, context)); break;
            case "resolveScriptCopyIdentity":
              Shape(body, "protocol", "operation", "session", "generation"); result = ResolveScriptCopyIdentity(); break;
            case "snapshot":
              Shape(body, "protocol", "operation", "session", "generation", "secretRequests");
              result = Snapshot(ReadTargets(body["secretRequests"])); break;
            case "commit":
              Shape(body, "protocol", "operation", "session", "generation", "expectedSnapshot", "plans", "retainedRecords", "retainedSecretSelections", "authorizationExpiresAt");
              if (body["authorizationExpiresAt"] != null)
                Require(body["authorizationExpiresAt"].Type == JTokenType.Integer && (long)body["authorizationExpiresAt"] > 0 && (long)body["authorizationExpiresAt"] <= 9007199254740991L, "INVALID_FIELD");
              result = Commit(body, () => {
                context.CancellationToken.ThrowIfCancellationRequested();
                Require(body["authorizationExpiresAt"] == null || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < (long)body["authorizationExpiresAt"], "HOST_SESSION_EXPIRED");
                using (NodeServiceSession.AcquireConfigurationSession(context, session))
                  Require(generation == requestedGeneration, "GENERATION_CHANGED");
              }, () => commitMayHaveSucceeded = true); break;
            case "backupStatus":
              Shape(body, "protocol", "operation", "session", "generation"); RequireNoPendingIdentity(); result = BackupStatus(); break;
            case "saveBackupDirectory":
              Shape(body, "protocol", "operation", "session", "generation", "directoryDraftId", "authorizationExpiresAt");
              RequireEffectDeadline(body); RequireNoPendingIdentity();
              try { result = SaveBackupDirectory(body, () => RevalidateDeferredEffect(body, context)); }
              catch (IOException) { throw new BridgeException("BACKUP_DIRECTORY_INVALID"); }
              catch (UnauthorizedAccessException) { throw new BridgeException("BACKUP_DIRECTORY_INVALID"); }
              break;
            case "stageBackupDirectory":
            case "chooseBackupDirectory":
            case "manageRecoveryPassword":
                        case "openRecoverySetup":
            case "openBackupPreview":
              RequireNoPendingIdentity();
              if (operation == "openBackupPreview") {
                Shape(body, "protocol", "operation", "session", "generation", "expectedSnapshot", "authorizationExpiresAt");
                Require(snapshots.ContainsKey(Text(body, "expectedSnapshot", 64)), "SNAPSHOT_EXPIRED");
              } else Shape(body, "protocol", "operation", "session", "generation", "authorizationExpiresAt");
              RequireEffectDeadline(body);
              deferred = () => BackupNativeEffect(operation, body, context); result = new JObject(); break;
            case "sealBackupSnapshot":
              RequireNoPendingIdentity();
              Shape(body, "protocol", "operation", "session", "generation", "expectedSnapshot", "document", "keepCount", "force", "authorizationExpiresAt");
              Require(body["force"] == null || body["force"].Type == JTokenType.Boolean, "INVALID_FIELD");
              if ((bool?)body["force"] == true) RequireEffectDeadline(body);
              deferred = () => {
                JObject saved = null;
                ApiDeviceGrantLedger.Shared.WithBackupSnapshot(devices => {
                  using (NodeServiceSession.AcquireConfigurationSession(context, session)) lock (Gate) {
                    Action validate = () => {
                      if ((bool?)body["force"] == true) RequireEffectDeadline(body);
                      context.CancellationToken.ThrowIfCancellationRequested();
                      Require(activeSession == session && generation == requestedGeneration, "GENERATION_CHANGED");
                    };
                    validate(); saved = SealBackupSnapshot(body, validate, devices);
                  }
                });
                return saved;
              }; result = new JObject(); break;
            case "commitRestore":
              RequireNoPendingIdentity();
              Shape(body, "protocol", "operation", "session", "generation", "previewId", "expectedSnapshot", "plans", "retainedRecords", "secretSelections", "authorizationExpiresAt");
              RequireEffectDeadline(body);
              deferred = () => CommitBackupRestoreWithDevices(body, context, () => commitMayHaveSucceeded = true); result = new JObject(); break;
            case "resolveBackupRestore":
              RequireNoPendingIdentity();
              Shape(body, "protocol", "operation", "session", "generation", "previewId", "authorizationExpiresAt"); RequireEffectDeadline(body);
              result = ResolveBackupRestore(body, () => RevalidateDeferredEffect(body, context)); break;
            case "closeBackupPreview":
              Shape(body, "protocol", "operation", "session", "generation", "previewId");
              CloseBackupPreview(Text(body, "previewId", 36)); result = new JObject { ["closed"] = true }; break;
            case "readExecutionSecrets":
            case "credentialStatus":
              Shape(body, "protocol", "operation", "session", "generation", "expectedSnapshot", "targets");
              result = ReadCredentials(body, operation == "readExecutionSecrets"); break;
            case "theme":
              Shape(body, "protocol", "operation", "session", "generation");
              result = new JObject { ["theme"] = ThemeManager.Current, ["locale"] = Settings.Locale }; break;
            case "openEditor":
              Shape(body, "protocol", "operation", "session", "generation", "editorId", "text");
              result = ConfigurationRuntimeEffects.OpenEditor(Text(body, "editorId", 36), Text(body, "text", 128 * 1024, true), generation); break;
            case "closeEditor":
              Shape(body, "protocol", "operation", "session", "generation", "editorId");
              ConfigurationRuntimeEffects.CloseEditor(Text(body, "editorId", 36)); result = new JObject { ["closed"] = true }; break;
            case "getPinnedManifestIssuer":
              Shape(body, "protocol", "operation", "session", "generation"); result = ConfigurationRuntimeObservations.PinnedIssuer(); break;
            case "getInstallReceipt":
            case "getOrigin":
              Shape(body, "protocol", "operation", "session", "generation", "id", "libraryId", "relativePath");
              RequireResolvedIdentity(Text(body, "id", 36));
              using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db))
                result = operation == "getInstallReceipt" ? ConfigurationRuntimeObservations.Receipt(db, tx, body) : ConfigurationRuntimeObservations.Origin(db, tx, body);
              break;
            case "getDevelopmentObservation":
              Shape(body, "protocol", "operation", "session", "generation", "id", "libraryId", "relativePath");
              RequireResolvedIdentity(Text(body, "id", 36));
              result = ConfigurationRuntimeObservations.Development(body); break;
            case "getObservations":
              Shape(body, "protocol", "operation", "session", "generation", "targets", "includeDevelopment");
              Require(body["includeDevelopment"]?.Type == JTokenType.Boolean, "INVALID_FIELD");
              var observationTargets = ConfigurationRuntimeObservations.Targets(body["targets"]);
              foreach (JObject target in observationTargets) RequireResolvedIdentity((string)target["id"]);
              result = ConfigurationRuntimeObservations.ReadBatch(observationTargets, (bool)body["includeDevelopment"]); break;
            case "observeIdentities":
              Shape(body, "protocol", "operation", "session", "generation", "targets");
              var observations = ConfigurationRuntimeObservations.Targets(body["targets"]);
              foreach (JObject target in observations) RequireResolvedIdentity((string)target["id"]);
              using (var db = OpenExisting(false))
#pragma warning disable 618
              using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
                result = ConfigurationRuntimeObservations.Observe(db, tx, observations);
                context.CancellationToken.ThrowIfCancellationRequested();
                using (NodeServiceSession.AcquireConfigurationSession(context, session)) Require(generation == requestedGeneration, "GENERATION_CHANGED");
                tx.Commit();
              }
              break;
            case "restoreDevelopmentVerification":
              Shape(body, "protocol", "operation", "session", "generation", "authorizationExpiresAt");
              RequireEffectDeadline(body);
              // Only an explicit confirmed page action may request this; never discovery/reconnect/save.
              deferred = () => ConfigurationRuntimeEffects.RestoreDevelopmentVerification(() => RevalidateDeferredEffect(body, context));
              result = new JObject(); break;
            case "pickPath":
              Shape(body, "protocol", "operation", "session", "generation", "kind", "authorizationExpiresAt");
              RequireEffectDeadline(body);
              var kind = Text(body, "kind", 4); Require(kind == "file" || kind == "dir", "INVALID_FIELD");
              deferred = () => ConfigurationRuntimeEffects.PickPath(kind, () => RevalidateDeferredEffect(body, context)); result = new JObject(); break;
            case "openConfigurationPage":
              Shape(body, "protocol", "operation", "session", "generation", "bootstrapUrl", "scriptId");
              var address = Text(body, "bootstrapUrl", 1024);
              deferred = () => ConfigurationRuntimeEffects.OpenConfigurationPage(address); result = new JObject(); break;
            case "notifyConfigurationRequired":
              Shape(body, "protocol", "operation", "session", "generation", "id", "name", "missingRequiredFields");
              Require(Uuid(Text(body, "id", 36)), "INVALID_TARGETS");
              Text(body, "name", 8192, true);
              var missing = body["missingRequiredFields"] as JArray;
              Require(missing != null && missing.Count > 0 && missing.Count <= 128 && missing.All(f => f.Type == JTokenType.String && Field((string)f)) && missing.Select(f => (string)f).Distinct(StringComparer.Ordinal).Count() == missing.Count, "INVALID_TARGETS");
              deferred = () => ConfigurationRuntimeEffects.NotifyConfigurationRequired(body, () => {
                context.CancellationToken.ThrowIfCancellationRequested();
                using (AcquireDeferredSession(context, session)) Require(CurrentGenerationIs(requestedGeneration), "GENERATION_CHANGED");
              }); result = new JObject(); break;
            case "notifyCommitted":
              Shape(body, "protocol", "operation", "session", "generation", "affected");
              var affected = body["affected"] as JArray;
              Require(affected != null && affected.Count > 0 && affected.Count <= MaxRows, "INVALID_TARGETS");
              foreach (var value in affected) {
                var item = value as JObject; Require(item != null, "INVALID_TARGETS"); Shape(item, "id", "file", "revision");
                Require(Uuid(Text(item, "id", 36)) && ConfigurationRuntimeEffects.IsConfiguredSource(Text(item, "file", 32767)), "INVALID_TARGETS");
                Revision(Text(item, "revision", 16));
              }
              deferred = () => ConfigurationRuntimeEffects.NotifyCommitted(affected, requestedGeneration); result = new JObject(); break;
            default: throw new BridgeException("OPERATION_NOT_SUPPORTED");
          }
          try {
            Require(Encoding.UTF8.GetByteCount(result.ToString(Formatting.None)) <= MaxResponseBytes, "RESPONSE_LIMIT");
            completed = new JObject { ["protocol"] = 1, ["generation"] = generation, ["ok"] = true, ["result"] = result };
            if (operation == "inspect") {
              routingPublished = Generation != generation;
              Volatile.Write(ref publishedRouting, new RoutingState(generation));
            }
          } catch { if (operation == "commit" || operation == "commitRestore") throw new BridgeException("COMMIT_OUTCOME_UNKNOWN"); throw; }
        }
        // Host reindex/editor/browser effects must never call Node while its admission lease is held.
        if (routingPublished) ScriptConfigurationService.PrepareBindings();
        if (deferred != null) {
          if (operation == "registerContentItems") { packageRead?.Dispose(); packageRead = null; }
          Require(NodeServiceSession.MatchesCredential((string)body["session"]) && CurrentGenerationIs(requestedGeneration), "GENERATION_CHANGED");
          // Native effects may commit before a dialog/transport/session failure is observed.
          // Conservatively report uncertainty; never imply a safe automatic retry.
          if (operation == "apiDeviceChange" || operation == "apiTlsSetup") commitMayHaveSucceeded = true;
          var outcome = deferred();
          if (operation == "registerContentItems") contentPhase = "content-ack";
          if (operation == "registerContentItems" && outcome != null) commitMayHaveSucceeded = true;
          using (NodeServiceSession.AcquireConfigurationSession(context, (string)body["session"])) {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(CurrentGenerationIs(requestedGeneration), "GENERATION_CHANGED"); completed["result"] = outcome;
          }
        }
        timingStatus = "ok"; return completed;
      } catch (Exception error) {
        // Do not log request JSON, capabilities, secrets, SQL, paths or exception messages.
        var cause = error.GetBaseException(); // Dispatcher invocation can wrap a fixed deadline/session rejection.
        var code = commitMayHaveSucceeded ? "COMMIT_OUTCOME_UNKNOWN" :
          cause is ConfigurationRuntimeObservations.InstallationReviewChangedException ? "INSTALL_REVIEW_CHANGED" :
          cause is ConfigurationScriptTrust.TrustException trustFailure ? trustFailure.Code :
          cause is ConfigurationProtectedDigest.InvalidProtectedConfigurationException ? "PROTECTED_CONFIG_INVALID" :
          cause is BridgeException failure ? failure.Code :
          cause is CredentialVault.VaultMaintenanceException ? "VAULT_MAINTENANCE_REQUIRED" :
          cause is RpcException ? "SESSION_UNAVAILABLE" : "HOST_BRIDGE_UNAVAILABLE";
        if (timingOperation == "registerContentItems" && !commitMayHaveSucceeded) {
          if (cause is NodeContentSources.CatalogChangedException) code = "CONTENT_CATALOG_CHANGED";
          else if (cause is BridgeException notReady && notReady.Code == "NOT_READY") code = "CONTENT_REGISTRATION_NOT_READY";
          else if (cause is OperationCanceledException) code = "CONTENT_REGISTRATION_CANCELLED";
          else if (cause is TimeoutException) code = "CONTENT_REGISTRATION_TIMEOUT";
          else if (cause is RpcException unavailable && unavailable.StatusCode == StatusCode.Unavailable) code = "CONTENT_REGISTRATION_UNAVAILABLE";
          else if (code == "HOST_BRIDGE_UNAVAILABLE") code = cause is FastBroker.CoreRequestException ? "CONTENT_CORE_FAILED" :
            cause is InvalidDataException || cause is ArgumentException ? "CONTENT_REGISTRATION_INVALID" :
            cause is IOException ? "CONTENT_REGISTRATION_IO_FAILED" : "CONTENT_REGISTRATION_FAILED";
        }
        timingStatus = code;
        if (contentPhase != null) TraceContentFailure(cause,contentPhase,code);
        return new JObject { ["protocol"] = 1, ["generation"] = requestedGeneration,
          ["ok"] = false, ["error"] = contentPhase == null ? new JObject { ["code"] = code } : new JObject { ["code"] = code, ["phase"] = contentPhase } };
      } finally {
        packageRead?.Dispose();
        ConfigurationRuntimeEffects.TraceTiming(timingOperation, lockWait, elapsed.ElapsedMilliseconds, timingStatus, contentPhase ?? inspectPhase, timingStatus == "ok" ? "NONE" : timingStatus);
      }
    }

    private static void TraceContentFailure(Exception cause,string phase,string code) {
      try {
        var types=new[] { typeof(ConfigurationRuntimeBridge).Assembly,typeof(FastBroker.CoreClient).Assembly,typeof(Exception).Assembly };
        var frames=new System.Diagnostics.StackTrace(cause,false).GetFrames()??Array.Empty<System.Diagnostics.StackFrame>();
        var methods=frames.Select(frame=>frame.GetMethod()).Where(method=>method?.DeclaringType!=null&&types.Contains(method.DeclaringType.Assembly))
          .Take(8).Select(method=>method.DeclaringType.FullName+"."+method.Name).Where(name=>name.Length<=180).ToArray();
        // Method metadata only: no exception Message, source paths, request bytes or credentials.
        Log.log.Info("CONTENT-FAILURE startup="+TaskThread.ContentStartupId+";phase="+phase+";code="+code+";frames="+string.Join("|",methods));
      }catch{}
    }
    /// <summary>Limits scope edits to known resolved source identities in the captured admitted inventory.</summary>
    private static void RequireApiDeviceScopeSelection(JObject request, ConfigurationScriptTrustSources.CopyInventory expected) {
      var apis = request["apis"] as JArray;
      Require(request["zeroScope"] == null || request["zeroScope"].Type == JTokenType.Boolean && (bool)request["zeroScope"], "INVALID_FIELD");
      Require(apis != null && (apis.Count > 0 || (bool?)request["zeroScope"] == true) && apis.Count <= 100 && apis.All(api => api.Type == JTokenType.String && Uuid((string)api)) &&
        apis.Select(api => (string)api).Distinct(StringComparer.Ordinal).Count() == apis.Count, "INVALID_FIELD");
      RequireApiDeviceInventory(expected);
      foreach (var api in apis) {
        Require(expected.EligibleIds.Contains((string)api), "INVALID_TARGETS"); RequireResolvedIdentity((string)api);
      }
    }
    /// <summary>Prevents an approved device edit from borrowing a replacement inventory or session.</summary>
    private static void RequireApiDeviceInventory(ConfigurationScriptTrustSources.CopyInventory expected) {
      Require(expected != null && ReferenceEquals(copyInventory, expected) && expected.Session == activeSession && expected.Generation == generation, "GENERATION_CHANGED");
    }
    private static void RequireEffectDeadline(JObject body) {
      Require(body["authorizationExpiresAt"]?.Type == JTokenType.Integer && (long)body["authorizationExpiresAt"] > 0 &&
        (long)body["authorizationExpiresAt"] <= 9007199254740991L, "INVALID_FIELD");
      Require(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < (long)body["authorizationExpiresAt"], "HOST_SESSION_EXPIRED");
    }

    /// <summary>Reads an optional window owner supplied by the admitted Runtime, never by a device form.</summary>
    private static string OptionalApiEffectOwner(JObject body) {
      if (body["owner"] == null) return null;
      var owner = Text(body, "owner", 64);
      Require(Regex.IsMatch(owner, "^[a-f0-9]{64}$"), "INVALID_FIELD");
      return owner;
    }

    private static void RevalidateDeferredEffect(JObject body, ServerCallContext context) {
      context.CancellationToken.ThrowIfCancellationRequested();
      using (AcquireDeferredSession(context, (string)body["session"])) {
        Require(CurrentGenerationIs((string)body["generation"]), "GENERATION_CHANGED");
        RequireEffectDeadline(body);
      }
    }

    /// <summary>Preserves unrelated legacy UUID namespaces only after runtime and retained-row exclusion.</summary>
    internal static void WithNonFeatureCredentialAccess(string id, Action<string, bool> action) {
      using (CredentialVault.AcquireExistingWriteLock()) {
        RequireResolvedIdentity(id);
        if (File.Exists(CredentialVault.ExistingDatabasePath)) using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
          if (HasTable(db, tx, "config")) using (var command = db.CreateCommand()) {
            command.Transaction = tx; command.CommandText = "SELECT COUNT(*) FROM config WHERE id=@id";
            command.Parameters.AddWithValue("@id", id);
            Require(Convert.ToInt64(command.ExecuteScalar()) == 0, "CREDENTIAL_ACCESS_DENIED");
          }
        }
        action(id, false); // Only the pre-existing general credential API decides initialization for unrelated namespaces.
      }
    }

    /// <summary>Retained UUID credential callers cannot bypass revocation or invoke legacy vault initialization.</summary>
    internal static void WithExistingFeatureCredentialAccess(string id, Action<string, bool> action) {
      using (CredentialVault.AcquireExistingWriteLock()) {
        RequireNoPendingTrust(null);
        RequireResolvedIdentity(id);
        using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
          var protection = ConfigurationProtectedDigest.Read(db, tx);
          LicenseRuntime.VerifyScriptTrust(db, tx, protection.TrustedSetHash);
          Require(protection.CopyRepairBarrier == null, "IDENTITY_REPAIR_BARRIER_PENDING");
          Require(protection.Rows.Any(row => row.Id == id && row.State == "enabled"), "CREDENTIAL_ACCESS_DENIED");
        }
        // Release read locks before a legacy writer opens its own connection, including non-WAL databases.
        // The same vault lock still serializes every new configuration revocation through this effect.
        action(id, true);
      }
    }

    /// <summary>Invalidates in-memory plans after a native recovery replaces ordinary configuration and custody.</summary>
    internal static void InvalidateRecoveredConfiguration() {
      lock (Gate) {
        snapshots.Clear(); snapshotOrder.Clear();
        CloseBackupPreviews();
      }
    }

    /// <summary>Recognizes invalid ordinary values without interpreting transport or SQLite availability as corruption.</summary>
    internal static bool OrdinaryScriptConfigurationNeedsRecovery(SQLiteConnection db, SQLiteTransaction tx) {
      try {
        ReadRows(db, tx); ReadYaml(db, tx);
        return false;
      } catch (BridgeException error) when (error.Code == "STORAGE_INVALID" || error.Code == "INVALID_JSON" ||
          error.Code == "INVALID_FIELD" || error.Code == "INVALID_SHAPE" || error.Code == "STORAGE_LIMIT" || error.Code == "RESPONSE_LIMIT") {
        return true;
      } catch (JsonException) { return true; }
      catch (InvalidCastException) { return true; }
      catch (FormatException) { return true; }
    }

    private static JObject Snapshot(JArray targets) {
      using (CredentialVault.AcquireExistingWriteLock())
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        var protection = ConfigurationProtectedDigest.Read(db, tx);
        LicenseRuntime.VerifyScriptTrust(db, tx, protection.TrustedSetHash);
        var rows = ReadRows(db, tx);
        ValidateTargetBindings(rows, targets, false);
        var yaml = ReadYaml(db, tx);
        var presence = new JArray();
        var stamp = CredentialStamp(db, tx, targets, presence);
        try {
          var snapshot = SnapshotHash(rows, yaml, targets, stamp, protection.TrustedSetHash, ReadBackupRetained(db, tx));
          RememberSnapshot(snapshot, targets);
          return new JObject { ["snapshot"] = snapshot, ["rows"] = ResolvedIdentityRows(rows),
            ["yaml"] = ResolvedIdentityRows(yaml), ["secretPresence"] = presence, ["retainedRecords"] = ResolvedIdentityRows(ReadBackupRetained(db, tx)), ["retainedSecretPresence"] = ResolvedIdentityRows(ReadRetainedSecretPresence(db, tx)) };
        } finally { HostDataProtection.Clear(stamp); }
      }
    }

    private static JObject Commit(JObject body, Action revalidateSession, Action markCommitStarted, BackupRestorePlan restore = null) {
      revalidateSession();
      RequireNoPendingRestore(restore);
      RequireNoPendingTrust(null);
      var expected = Text(body, "expectedSnapshot", 64);
      Require(IsHash(expected), "SNAPSHOT_EXPIRED");
      snapshots.TryGetValue(expected, out var targets); Require(targets != null, "SNAPSHOT_EXPIRED");
      var plans = body["plans"] as JArray;
      Require(plans != null && (plans.Count > 0 || body["retainedRecords"] is JArray) && plans.Count <= MaxRows && plans.All(p => p is JObject), "INVALID_BATCH");
      if (body["retainedRecords"] != null) ValidateRetainedRecords(body["retainedRecords"]);
      if (body["retainedRecords"] != null || body["retainedSecretSelections"] != null || restore != null) RequireNoPendingIdentity();
      var ids = new HashSet<string>(StringComparer.Ordinal);
      foreach (JObject plan in plans) { ValidatePlan(plan, targets); Require(ids.Add((string)plan["id"]), "INVALID_BATCH"); }
      using (CredentialVault.AcquireExistingWriteLock()) {
        var prepared = new List<CredentialVault.PreparedWrite>();
        var trustConfigJournal = restore == null ? BeginTrustConfigJournal(expected, plans) : null;
        try {
          // Encryption may involve Core. Prepare before taking SQLite's write lock, never initialize custody.
          foreach (JObject plan in plans) foreach (JObject secret in (JArray)plan["secretChanges"]) {
            if (LocalContentEncryption.IsCredential((string)plan["id"], (string)secret["key"]) && secret["value"].Type != JTokenType.Null)
              secret["value"] = LocalContentEncryption.PreparePassword((string)secret["value"]);
            prepared.Add(CredentialVault.PrepareExistingWrite((string)plan["id"], (string)secret["key"],
              (string)secret["description"], secret["value"].Type == JTokenType.Null ? null : (string)secret["value"], (bool?)secret["replaceOnly"] == true));
          }
          foreach (JObject plan in plans) foreach (var field in (plan["retiredSecretResets"] as JArray ?? new JArray()))
            prepared.Add(CredentialVault.PrepareExistingWrite((string)plan["id"], (string)field, "", null));
          if (restore != null) prepared.AddRange(restore.Selected);
          var reactivated = PrepareRetainedSelections(body, targets, plans);
          prepared.AddRange(reactivated);
          using (var db = OpenExisting(false))
#pragma warning disable 618
          using (var tx = db.BeginTransaction(false)) { // BEGIN IMMEDIATE; no concurrent writer can slip past CAS.
#pragma warning restore 618
          try {
            revalidateSession();
            var protectedBefore = ConfigurationProtectedDigest.Read(db, tx);
            var rows = ReadRows(db, tx); var yaml = ReadYaml(db, tx); var retainedBefore = ReadBackupRetained(db, tx);
            ValidateTargetBindings(rows, targets, false);
            var presence = new JArray(); var beforeStamp = CredentialStamp(db, tx, targets, presence);
            try { Require(SnapshotHash(rows, yaml, targets, beforeStamp, protectedBefore.TrustedSetHash, retainedBefore) == expected, "REVISION_CONFLICT"); }
            finally { HostDataProtection.Clear(beforeStamp); }
            var next = rows.OfType<JObject>().ToDictionary(r => (string)r["id"], r => (JObject)r.DeepClone(), StringComparer.Ordinal);
            foreach (JObject plan in plans) {
              next.TryGetValue((string)plan["id"], out var old);
              if (restore != null) ValidateRestoreState(plan, old);
              ValidateRetiredSecretResets(db, tx, plan, old);
              Require(old == null || (string)old["libraryId"] == (string)plan["libraryId"] &&
                (string)old["relativePath"] == (string)plan["relativePath"], "IDENTITY_CONFLICT");
              Require((old == null ? "0" : (string)old["revision"]) == (string)plan["expectedRevision"], "REVISION_CONFLICT");
              var revision = Revision((string)plan["expectedRevision"]);
              Require(revision < 9007199254740991L, "REVISION_LIMIT");
              next[(string)plan["id"]] = new JObject {
                ["id"] = plan["id"].DeepClone(), ["libraryId"] = plan["libraryId"].DeepClone(),
                ["relativePath"] = plan["relativePath"].DeepClone(), ["state"] = plan["row"]["state"].DeepClone(),
                ["values"] = plan["row"]["values"].DeepClone(), ["aliases"] = plan["row"]["aliases"].DeepClone(),
                ["revision"] = (revision + 1).ToString(CultureInfo.InvariantCulture),
                ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
              };
            }
            Require(next.Count <= MaxRows, "STORAGE_LIMIT");
            // Revalidate key/recovery metadata in THIS transaction before Core trust or any row write.
            var installationActivations = ConfigurationInstallationReview.RequirePendingActivations(db, tx, plans);
            foreach (JObject plan in plans) ConfigurationRuntimeObservations.VerifyReceipt(db, tx, plan);
            using var installationSources = ConfigurationRuntimeObservations.LockInstallSources(plans);
            CredentialVault.ValidatePrepared(db, tx, prepared);
            restore?.ValidateRetained(db, tx);
            revalidateSession();
            var protectedAfter = ConfigurationProtectedDigest.Plan(protectedBefore, plans, installationActivations, restore == null);
            var protectionChanged = !ReferenceEquals(protectedBefore, protectedAfter);
            // Stage validates the exact persisted current root and preserves Core exact-request replay after rollback.
            var envelope = LicenseRuntime.StageExistingScriptTrust(db, tx, protectedBefore.TrustedSetHash,
              protectionChanged ? protectedAfter.TrustedSetHash : null, request => {
                if (trustConfigJournal != null && protectionChanged) {
                  Require(trustConfigJournal.ExactRequest == null || trustConfigJournal.ExactRequest == request, "TRUST_RECOVERY_REQUIRED");
                  trustConfigJournal.ExactRequest = request; trustConfigJournal.StageAttempted = true;
                }
                if (restore != null) {
                  Require(restore.StageRequestJson == null || restore.StageRequestJson == request, "BACKUP_RESTORE_RECOVERY_REQUIRED");
                  restore.StageRequestJson = request; restore.StageEverAttempted = restore.StageAttempted = true;
                }
              });
            try {
              EnsureConfigurationTables(db, tx);
              foreach (JObject plan in plans) {
                var row = next[(string)plan["id"]]; WriteRow(db, tx, row); WriteBackupRowMetadata(db, tx, plan);
                foreach (JObject item in (JArray)plan["yamlChanges"]) WriteYaml(db, tx, (string)plan["id"], item);
              }
              foreach (var secret in prepared) CredentialVault.WritePrepared(db, tx, secret);
              PersistBackupScope(db, tx, targets);
              foreach (JObject plan in plans) {
                foreach (JObject change in (JArray)plan["secretChanges"])
                  CredentialVault.RemoveBackupRetainedSecret(db, tx, (string)plan["id"], (string)plan["libraryId"], (string)plan["relativePath"], (string)change["key"]);
                ApplyRetiredSecretResets(db, tx, plan);
              }
              WriteBackupRetained(db, tx, body["retainedRecords"]);
              restore?.WriteRetained(db, tx);
              foreach (JObject selected in ReadTargets(body["retainedSecretSelections"])) foreach (var field in (JArray)selected["fields"])
                CredentialVault.RemoveBackupRetainedSecret(db, tx, (string)selected["id"], (string)selected["libraryId"], (string)selected["relativePath"], (string)field);
              ConfigurationProtectedDigest.Write(db, tx, protectedBefore, protectedAfter);
              if (protectionChanged) WriteLicenseEnvelope(db, tx, envelope);
              ConfigurationInstallationReview.Activate(db, tx, installationActivations);
              var committedRows = ReadRows(db, tx); var committedYaml = ReadYaml(db, tx); var retainedAfter = ReadBackupRetained(db, tx);
              PruneRetainedSecrets(db, tx, rows, retainedBefore, committedRows, retainedAfter);
              var committedPresence = new JArray(); var finalStamp = CredentialStamp(db, tx, targets, committedPresence);
              string snapshot;
              try { snapshot = SnapshotHash(committedRows, committedYaml, targets, finalStamp, protectedAfter.TrustedSetHash, retainedAfter); }
              finally { HostDataProtection.Clear(finalStamp); }
              // Semantics exclude revision/time/random ciphertext. Pending belongs to THIS config transaction.
              var contentChanged = !JToken.DeepEquals(BackupSemanticRows(rows), BackupSemanticRows(committedRows)) ||
                !JToken.DeepEquals(yaml, committedYaml) || !JToken.DeepEquals(retainedBefore, retainedAfter) || prepared.Any(secret => secret.ContentChanged) ||
                restore != null && restore.Retained.Any(secret => secret.Cipher.ContentChanged);
              if (contentChanged) MarkBackupPending(db, tx, snapshot);
              // One durable commit covers ordinary rows, revisions, YAML, secret ciphertext, protected history/root and Core envelope.
              var receipt = new JObject { ["snapshot"] = snapshot, ["contentChanged"] = contentChanged, ["revisions"] = new JArray(plans.OfType<JObject>().Select(p =>
                new JObject { ["id"] = p["id"].DeepClone(), ["revision"] = next[(string)p["id"]]["revision"].DeepClone() })) };
              WriteRestoreReceipt(db, tx, restore, receipt);
              DeleteTrustConfigJournal(db, tx, trustConfigJournal);
              try { installationSources.Revalidate(); } catch { throw new BridgeException("INSTALL_REVIEW_CHANGED"); }
              revalidateSession();
              try { if (trustConfigJournal != null) trustConfigJournal.CommitStarted = true; markCommitStarted(); tx.Commit(); ScheduleUnifiedBackup(); RememberSnapshot(snapshot, targets); return receipt; }
              catch { throw new BridgeException("COMMIT_OUTCOME_UNKNOWN"); }
            } finally { HostDataProtection.Clear(envelope); }
          } catch {
            if (restore != null && !restore.CommitStarted) { try { tx.Rollback(); restore.RollbackConfirmed = true; } catch { restore.RollbackConfirmed = false; } }
            throw;
          }
          }
        } finally {
          // Opaque preview owns its selected ciphertext through a confirmed rollback/unknown-outcome resolution.
          foreach (var value in prepared) if (restore == null || !restore.Selected.Contains(value)) value.Clear();
          ClearUnattemptedTrustConfigJournal(trustConfigJournal);
        }
      }
    }

    private static JObject ReadCredentials(JObject body, bool plaintext) {
      var expected = Text(body, "expectedSnapshot", 64);
      Require(IsHash(expected), "SNAPSHOT_EXPIRED");
      snapshots.TryGetValue(expected, out var observed); Require(observed != null, "SNAPSHOT_EXPIRED");
      var targets = ReadTargets(body["targets"]);
      foreach (JObject target in targets) foreach (var field in (JArray)target["fields"])
        Require(ContainsTarget(observed, (string)target["id"], (string)target["libraryId"], (string)target["relativePath"], (string)field), "SECRET_NOT_OBSERVED");
      using (CredentialVault.AcquireExistingWriteLock())
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        var protection = ConfigurationProtectedDigest.Read(db, tx);
        LicenseRuntime.VerifyScriptTrust(db, tx, protection.TrustedSetHash);
        var rows = ReadRows(db, tx); var yaml = ReadYaml(db, tx);
        ValidateTargetBindings(rows, targets, plaintext);
        var ignored = new JArray(); var stamp = CredentialStamp(db, tx, observed, ignored);
        try { Require(SnapshotHash(rows, yaml, observed, stamp, protection.TrustedSetHash, ReadBackupRetained(db, tx)) == expected, "REVISION_CONFLICT"); }
        finally { HostDataProtection.Clear(stamp); }
        var entries = new JArray(); long secretBytes = 0;
        foreach (JObject target in targets) {
          var values = new JObject(); var fields = new JObject();
          foreach (var field in (JArray)target["fields"]) {
            var id = (string)target["id"]; var key = (string)field;
            if (plaintext) { if (CredentialVault.TryReadExistingInTransaction(db, tx, id, key, out var secret)) { secretBytes += Encoding.UTF8.GetByteCount(secret) + 256; Require(secretBytes <= 4 * 1024 * 1024, "RESPONSE_LIMIT"); values[key] = secret; } }
            else fields[key] = CredentialVault.TryReadExistingInTransaction(db, tx, id, key, out var presenceValue) && !string.IsNullOrWhiteSpace(presenceValue);
            // Status is internal boolean-only: no secret value/default is returned to configuration pages.
          }
          entries.Add(new JObject { ["id"] = target["id"].DeepClone(), [plaintext ? "values" : "fields"] = plaintext ? values : fields });
        }
        return new JObject { ["entries"] = entries };
      }
    }

    private static byte[] CredentialStamp(SQLiteConnection db, SQLiteTransaction tx, JArray targets, JArray presence) {
      var current = targets.Count == 0 ? Array.Empty<byte>() : CredentialVault.SnapshotExistingInTransaction(db, tx, targets, presence);
      var retained = CredentialVault.BackupRetainedStamp(db, tx);
      var historical = AugmentBackupTargets(db, tx, new JArray());
      var historicalStamp = historical.Count == 0 ? Array.Empty<byte>() : CredentialVault.SnapshotExistingInTransaction(db, tx, historical, new JArray());
      try { return current.Concat(retained).Concat(historicalStamp).ToArray(); }
      finally { HostDataProtection.Clear(current); HostDataProtection.Clear(retained); HostDataProtection.Clear(historicalStamp); }
    }
    private static void RememberSnapshot(string hash, JArray targets) {
      if (!snapshots.ContainsKey(hash)) snapshotOrder.Enqueue(hash);
      snapshots[hash] = (JArray)targets.DeepClone();
      while (snapshotOrder.Count > 16) snapshots.Remove(snapshotOrder.Dequeue());
    }
    private static string SnapshotHash(JArray rows, JArray yaml, JArray targets, byte[] stamp, string protectedRoot, JArray retained) => Hash(new JObject {
      ["rows"] = rows.DeepClone(), ["yaml"] = yaml.DeepClone(), ["targets"] = targets.DeepClone(),
      ["vault"] = Convert.ToBase64String(stamp), ["protectedRoot"] = protectedRoot, ["retainedRecords"] = retained.DeepClone()
    }.ToString(Formatting.None));
    private static string Hash(string value) { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant(); }

    /// <summary>Keeps existing snapshots current through Core verification and commit, without schema initialization.</summary>
    private static SQLiteConnection OpenExisting(bool readOnly) {
      var path = CredentialVault.ExistingDatabasePath;
      Require(File.Exists(path), "STORAGE_MAINTENANCE_REQUIRED");
      var options = new SQLiteConnectionStringBuilder { DataSource = path, ReadOnly = readOnly, FailIfMissing = true, Pooling = false, DefaultTimeout = 5 };
      var lease = new ProtectedStoreGate.Lease();
      SQLiteConnection db = null;
      try {
        db = new SQLiteConnection(options.ToString());
        // These scopes are synchronous; Dispose releases the gate after the transaction, on its owning thread.
        db.Disposed += (_, __) => lease.Dispose();
        db.Open();
        return db;
      } catch {
        try { db?.Dispose(); } finally { lease.Dispose(); }
        throw;
      }
    }
    private static SQLiteTransaction ReadTransaction(SQLiteConnection db) {
#pragma warning disable 618
      return db.BeginTransaction(true);
#pragma warning restore 618
    }
    private static bool HasTable(SQLiteConnection db, SQLiteTransaction tx, string table) {
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = "SELECT type FROM sqlite_master WHERE name=@name";
        command.Parameters.AddWithValue("@name", table); var kind = command.ExecuteScalar();
        if (kind == null) return false; Require((string)kind == "table", "STORAGE_INVALID"); return true;
      }
    }
    private static JArray ReadRows(SQLiteConnection db, SQLiteTransaction tx) {
      var result = new JArray(); long bytes = 0; if (!HasTable(db, tx, "config")) return result;
      var revision = HasTable(db, tx, "config_web_revision");
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "SELECT c.id,c.library_id,c.relative_path,c.state,c.overrides_json,c.updated_at," +
          (revision ? "COALESCE(r.revision,0) FROM config c LEFT JOIN config_web_revision r ON r.id=c.id" : "0 FROM config c") + " ORDER BY c.id COLLATE BINARY LIMIT 20001";
        using (var reader = command.ExecuteReader()) while (reader.Read()) {
          Require(result.Count < MaxRows, "STORAGE_LIMIT");
          var id = reader.GetString(0); var library = reader.GetString(1); var path = reader.GetString(2); var state = reader.GetString(3);
          Require(Uuid(id) && Uuid(library) && RelativePath(path) && (state == "enabled" || state == "disabled"), "STORAGE_INVALID");
          bytes += Encoding.UTF8.GetByteCount(reader.GetString(4)) + Encoding.UTF8.GetByteCount(path) + 256; Require(bytes <= 4 * 1024 * 1024, "RESPONSE_LIMIT");
          var document = Parse(reader.GetString(4), 2 * 1024 * 1024); Shape(document, "values", "aliases");
          Require(document["values"] is JObject && document["aliases"] is JObject, "STORAGE_INVALID");
          CheckTree(document);
          var rev = reader.GetInt64(6); Require(rev >= 0 && rev <= 9007199254740991L, "STORAGE_INVALID");
          result.Add(new JObject { ["id"] = id, ["libraryId"] = library, ["relativePath"] = path, ["state"] = state,
            ["values"] = document["values"], ["aliases"] = document["aliases"],
            ["revision"] = rev.ToString(CultureInfo.InvariantCulture), ["updatedAt"] = reader.GetInt64(5) });
        }
      }
      ReadBackupRowMetadata(db, tx, result);
      return result;
    }
    private static JArray ReadYaml(SQLiteConnection db, SQLiteTransaction tx) {
      var result = new JArray(); long bytes = 0; if (!HasTable(db, tx, "config_web_yaml")) return result;
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = "SELECT id,field,text FROM config_web_yaml ORDER BY id COLLATE BINARY,field COLLATE BINARY LIMIT 30001";
        using (var reader = command.ExecuteReader()) while (reader.Read()) {
          Require(result.Count < 30000 && Uuid(reader.GetString(0)) && Field(reader.GetString(1)) &&
            Encoding.UTF8.GetByteCount(reader.GetString(2)) <= 128 * 1024, "STORAGE_INVALID");
          bytes += Encoding.UTF8.GetByteCount(reader.GetString(2)) + 300; Require(bytes <= 2 * 1024 * 1024, "RESPONSE_LIMIT");
          result.Add(new JObject { ["id"] = reader.GetString(0), ["field"] = reader.GetString(1), ["text"] = reader.GetString(2) });
        }
      }
      return result;
    }
    private static void EnsureConfigurationTables(SQLiteConnection db, SQLiteTransaction tx) {
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText =
          "CREATE TABLE IF NOT EXISTS config(id TEXT PRIMARY KEY,library_id TEXT NOT NULL,relative_path TEXT NOT NULL,state TEXT NOT NULL,overrides_json TEXT NOT NULL,updated_at INTEGER NOT NULL);" +
          "CREATE TABLE IF NOT EXISTS config_web_revision(id TEXT PRIMARY KEY,revision INTEGER NOT NULL);" +
          "CREATE TABLE IF NOT EXISTS config_web_yaml(id TEXT NOT NULL,field TEXT NOT NULL,text TEXT NOT NULL,PRIMARY KEY(id,field));";
        command.ExecuteNonQuery();
      }
    }
    private static void WriteRow(SQLiteConnection db, SQLiteTransaction tx, JObject row) {
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = "INSERT INTO config(id,library_id,relative_path,state,overrides_json,updated_at) VALUES(@id,@library,@path,@state,@json,@now) " +
          "ON CONFLICT(id) DO UPDATE SET library_id=excluded.library_id,relative_path=excluded.relative_path,state=excluded.state,overrides_json=excluded.overrides_json,updated_at=excluded.updated_at;" +
          "INSERT INTO config_web_revision(id,revision) VALUES(@id,@revision) ON CONFLICT(id) DO UPDATE SET revision=excluded.revision";
        command.Parameters.AddWithValue("@id", (string)row["id"]); command.Parameters.AddWithValue("@library", (string)row["libraryId"]);
        command.Parameters.AddWithValue("@path", (string)row["relativePath"]); command.Parameters.AddWithValue("@state", (string)row["state"]);
        command.Parameters.AddWithValue("@json", SerializeOverrides(row));
        command.Parameters.AddWithValue("@now", (long)row["updatedAt"]); command.Parameters.AddWithValue("@revision", Revision((string)row["revision"])); command.ExecuteNonQuery();
      }
    }
    private static void WriteYaml(SQLiteConnection db, SQLiteTransaction tx, string id, JObject item) {
      using (var command = db.CreateCommand()) {
        command.Transaction = tx; command.CommandText = item["text"].Type == JTokenType.Null ?
          "DELETE FROM config_web_yaml WHERE id=@id AND field=@field" :
          "INSERT INTO config_web_yaml(id,field,text) VALUES(@id,@field,@text) ON CONFLICT(id,field) DO UPDATE SET text=excluded.text";
        command.Parameters.AddWithValue("@id", id); command.Parameters.AddWithValue("@field", (string)item["key"]);
        if (item["text"].Type != JTokenType.Null) command.Parameters.AddWithValue("@text", (string)item["text"]); command.ExecuteNonQuery();
      }
    }
    private static void WriteLicenseEnvelope(SQLiteConnection db, SQLiteTransaction tx, byte[] envelope) {
      Require(envelope != null && envelope.Length > 0 && envelope.Length <= FastContracts.LicenseContext.MaxContextBytes, "CORE_UNAVAILABLE");
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        // This record MUST exist and already be a protected BLOB. Do not initialize or repair licensing here.
        command.CommandText = "UPDATE store_strings SET value=@value WHERE name=@name AND EXISTS(SELECT 1 FROM store_keys WHERE name=@name AND type='string' AND expires_at IS NULL)";
        command.Parameters.AddWithValue("@name", LicenseStateKey); command.Parameters.Add("@value", DbType.Binary).Value = envelope;
        Require(command.ExecuteNonQuery() == 1, "CORE_UNAVAILABLE");
        command.CommandText = "SELECT value FROM store_strings WHERE name=@name";
        Require(command.ExecuteScalar() is byte[] written && written.SequenceEqual(envelope), "CORE_UNAVAILABLE");
      }
    }

    private static void ValidatePlan(JObject plan, JArray targets) {
      Shape(plan, "id", "libraryId", "relativePath", "expectedRevision", "row", "secretChanges", "yamlChanges", "expectedInstallReceipt", "expectedSourceSha256", "choice", "backupMetadata", "retiredSecretResets");
      Require(Uuid(Text(plan, "id", 36)) && Uuid(Text(plan, "libraryId", 36)) && RelativePath(Text(plan, "relativePath", 4096)), "IDENTITY_INVALID");
      RequireResolvedIdentity((string)plan["id"]);
      if (plan["retiredSecretResets"] != null) {
        var resets = plan["retiredSecretResets"] as JArray;
        Require(resets != null && resets.Count <= 128 && resets.All(item => item.Type == JTokenType.String && Field((string)item)) && resets.Select(item => (string)item).Distinct(StringComparer.Ordinal).Count() == resets.Count, "INVALID_RESTORE_PLAN");
      }
      if (plan["choice"] != null) ValidateChoice(plan["choice"]);
      if (plan["backupMetadata"] != null) ValidateBackupMetadata(plan["backupMetadata"]);
      Revision(Text(plan, "expectedRevision", 16)); var row = plan["row"] as JObject;
      Require(row != null, "INVALID_PLAN"); Shape(row, "state", "values", "aliases");
      Require(((string)row["state"] == "enabled" || (string)row["state"] == "disabled") && row["values"] is JObject && row["aliases"] is JObject, "INVALID_PLAN");
      Require(Encoding.UTF8.GetByteCount(new JObject { ["values"] = row["values"].DeepClone(), ["aliases"] = row["aliases"].DeepClone() }.ToString(Formatting.None)) <= 2 * 1024 * 1024, "STORAGE_LIMIT"); CheckTree(row);
      if (plan["expectedSourceSha256"] != null) Require(plan["expectedSourceSha256"].Type == JTokenType.String && IsHash((string)plan["expectedSourceSha256"]) && plan["expectedInstallReceipt"] is JObject && (string)row["state"] == "enabled", "INSTALL_REVIEW_CHANGED");
      if (plan["expectedInstallReceipt"] != null && (string)row["state"] == "enabled") Require(plan["expectedSourceSha256"] != null, "INSTALL_REVIEW_CHANGED");
      var secrets = plan["secretChanges"] as JArray; var yaml = plan["yamlChanges"] as JArray;
      Require(secrets != null && yaml != null && secrets.Count <= 128 && yaml.Count <= 128, "INVALID_PLAN");
      var seen = new HashSet<string>(StringComparer.Ordinal);
      foreach (var token in secrets) {
        var secret = token as JObject; Require(secret != null, "INVALID_PLAN"); Shape(secret, "key", "description", "value", "replaceOnly");
        var key = Text(secret, "key", 200); Require(Field(key) && seen.Add(key), "INVALID_PLAN");
        Require(ContainsTarget(targets, (string)plan["id"], (string)plan["libraryId"], (string)plan["relativePath"], key), "SECRET_NOT_OBSERVED");
        Text(secret, "description", 1024 * 1024, true);
        Require(secret["value"] != null && (secret["value"].Type == JTokenType.Null || secret["value"].Type == JTokenType.String &&
          !string.IsNullOrWhiteSpace((string)secret["value"]) && Encoding.UTF8.GetByteCount((string)secret["value"]) <= 4 * 1024 * 1024), "INVALID_SECRET");
        Require(secret["replaceOnly"] == null || secret["replaceOnly"].Type == JTokenType.Boolean && (bool)secret["replaceOnly"] &&
          secret["value"].Type == JTokenType.String && secrets.Count == 1, "INVALID_SECRET");
        // Declared-secret separation is runtime-owned, but a plan may never duplicate a secret being written into ordinary JSON.
        Require(((JObject)row["values"]).Property(key) == null, "SECRET_IN_ORDINARY_VALUES");
      }
      seen.Clear();
      foreach (var token in yaml) {
        var item = token as JObject; Require(item != null, "INVALID_PLAN"); Shape(item, "key", "text");
        Require(Field(Text(item, "key", 200)) && seen.Add((string)item["key"]), "INVALID_PLAN");
        Require(item["text"] != null && (item["text"].Type == JTokenType.Null || item["text"].Type == JTokenType.String && Encoding.UTF8.GetByteCount((string)item["text"]) <= 128 * 1024), "INVALID_PLAN");
      }
    }
    private static JArray ReadTargets(JToken token) {
      if (token == null) return new JArray(); var targets = token as JArray;
      Require(Encoding.UTF8.GetByteCount(token.ToString(Formatting.None)) <= 1024 * 1024, "REQUEST_LIMIT");
      Require(targets != null && targets.Count <= MaxRows, "INVALID_TARGETS"); var seen = new HashSet<string>(StringComparer.Ordinal);
      foreach (var value in targets) {
        var target = value as JObject; Require(target != null, "INVALID_TARGETS"); Shape(target, "id", "libraryId", "relativePath", "fields");
        Require(Uuid(Text(target, "id", 36)) && Uuid(Text(target, "libraryId", 36)) && RelativePath(Text(target, "relativePath", 4096)) && seen.Add((string)target["id"]), "INVALID_TARGETS");
        RequireResolvedIdentity((string)target["id"]);
        var fields = target["fields"] as JArray;
        Require(fields != null && fields.Count <= 128 && fields.All(f => f.Type == JTokenType.String && Field((string)f)) && fields.Select(f => (string)f).Distinct(StringComparer.Ordinal).Count() == fields.Count, "INVALID_TARGETS");
      }
      return new JArray(targets.OfType<JObject>().OrderBy(t => (string)t["id"], StringComparer.Ordinal).Select(t => new JObject {
        ["id"] = t["id"].DeepClone(), ["libraryId"] = t["libraryId"].DeepClone(), ["relativePath"] = t["relativePath"].DeepClone(),
        ["fields"] = new JArray(((JArray)t["fields"]).Select(f => (string)f).OrderBy(f => f, StringComparer.Ordinal)) }));
    }
    private static void ValidateTargetBindings(JArray rows, JArray targets, bool requireEnabled) {
      var index = rows.OfType<JObject>().ToDictionary(r => (string)r["id"], StringComparer.Ordinal);
      foreach (JObject target in targets) {
        index.TryGetValue((string)target["id"], out var row);
        Require(!requireEnabled || row != null && (string)row["state"] == "enabled", "CREDENTIAL_ACCESS_DENIED");
        Require(row == null || (string)row["libraryId"] == (string)target["libraryId"] && (string)row["relativePath"] == (string)target["relativePath"], "IDENTITY_CONFLICT");
      }
    }
    private static bool ContainsTarget(JArray targets, string id, string library, string path, string field) => targets.OfType<JObject>().Any(t => (string)t["id"] == id && (string)t["libraryId"] == library && (string)t["relativePath"] == path && ((JArray)t["fields"]).Any(f => (string)f == field));
    // Shared by protected Read/Plan and WriteRow. Round-trip through the storage parser so
    // in-memory number/date representations have exactly the semantics of persisted JSON.
    internal static string SerializeOverrides(JObject row) {
      Require(row != null && row["values"] is JObject && row["aliases"] is JObject, "STORAGE_INVALID");
      var document = new JObject { ["values"] = row["values"].DeepClone(), ["aliases"] = row["aliases"].DeepClone() };
      CheckTree(document); // Reject invalid in-memory floats before JSON serialization can turn them into strings.
      return CanonicalOverrides(document.ToString(Formatting.None));
    }
    internal static string CanonicalOverrides(string json) {
      var document = Parse(json, 2 * 1024 * 1024); Shape(document, "values", "aliases");
      Require(document["values"] is JObject && document["aliases"] is JObject, "STORAGE_INVALID");
      CheckTree(document);
      return OrderOverrides(document).ToString(Formatting.None);
    }
    private static JToken OrderOverrides(JToken value) {
      if (value is JObject obj) return new JObject(obj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal)
        .Select(p => new JProperty(p.Name, OrderOverrides(p.Value))));
      if (value is JArray array) return new JArray(array.Select(OrderOverrides));
      if (value is JConstructor constructor) return new JConstructor(constructor.Name, constructor.Select(OrderOverrides));
      return value.DeepClone(); // Preserve scalar types and array order, including nested YAML values.
    }

    internal static JObject Parse(string text, int maxBytes = 2 * 1024 * 1024) {
      Require(text != null && Encoding.UTF8.GetByteCount(text) <= maxBytes, "REQUEST_LIMIT");
      using (var input = new StringReader(text)) using (var reader = new JsonTextReader(input) { MaxDepth = 40, DateParseHandling = DateParseHandling.None }) {
        var result = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        Require(!reader.Read(), "INVALID_JSON"); return result;
      }
    }
    private static void Shape(JObject value, params string[] fields) { Require(value.Properties().All(p => fields.Contains(p.Name, StringComparer.Ordinal)), "UNKNOWN_FIELD"); }
    private static string Text(JObject value, string key, int max, bool empty = false) {
      Require(value[key]?.Type == JTokenType.String, "INVALID_FIELD"); var text = (string)value[key];
      Require((empty || text.Length > 0) && text.Length <= max && text.IndexOf('\0') < 0, "INVALID_FIELD"); return text;
    }
    private static long Revision(string value) { Require(value != null && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0 && parsed <= 9007199254740991L && parsed.ToString(CultureInfo.InvariantCulture) == value, "REVISION_INVALID"); return long.Parse(value, CultureInfo.InvariantCulture); }
    internal static bool Uuid(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;
    private static bool Field(string value) => value != null && value.Length > 0 && value.Length <= 200 && value.IndexOf('\0') < 0 && value == value.Trim() && value != "__proto__" && value != "constructor" && value != "prototype";
    private static bool RelativePath(string value) => !string.IsNullOrEmpty(value) && value.Length <= 4096 && value.IndexOfAny(new[] { '\\', ':', '\0' }) < 0 && !value.StartsWith("/", StringComparison.Ordinal) && value.Split('/').All(p => p.Length > 0 && p != "." && p != "..");
    private static bool IsHash(string value) => value != null && value.Length == 64 && value.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f');
    private static void CheckTree(JToken token) {
      var count = 0; var pending = new Stack<JToken>(); pending.Push(token);
      while (pending.Count > 0) { var node = pending.Pop(); foreach (var child in node.Children()) pending.Push(child);
        Require(++count <= 30000, "STORAGE_LIMIT");
        if (node is JProperty property) Require(property.Name != "__proto__" && property.Name != "constructor" && property.Name != "prototype" && property.Name.IndexOf('\0') < 0, "STORAGE_INVALID");
        if (node.Type == JTokenType.String) Require(((string)node).IndexOf('\0') < 0, "STORAGE_INVALID");
        if (node.Type == JTokenType.Float) { var value = node.Value<double>(); Require(!double.IsInfinity(value) && !double.IsNaN(value), "STORAGE_INVALID"); }
      }
    }
    private static void Require(bool condition, string code) { if (!condition) throw new BridgeException(code); }
    private sealed class BridgeException : InvalidOperationException { internal readonly string Code; internal BridgeException(string code) : base(code) { Code = code; } }
  }
}
