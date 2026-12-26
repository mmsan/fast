using System;
using System.Linq;
using Grpc.Core;
using Newtonsoft.Json.Linq;

namespace fast {
    /// <summary>Fixed short-lived browser leases on the existing admitted Node channel.</summary>
  internal sealed class ConfigurationBrowserSessionBridge {
    internal static readonly ConfigurationBrowserSessionBridge Shared = new ConfigurationBrowserSessionBridge(new ConfigurationBrowserSessions());
    private readonly ConfigurationBrowserSessions sessions;
    internal ConfigurationBrowserSessionBridge(ConfigurationBrowserSessions sessions) { this.sessions = sessions; }
    internal void PrepareTrustedLaunch(string scope) { sessions.PrepareTrustedLaunch(scope); }
    /// <summary>Looks up a native API window only through its protected typed lease.</summary>
    internal string ActiveApiWindow(string scope, string origin) {
      return sessions.ActiveApiWindow(scope, origin);
    }
    /// <summary>Binds a protected device effect to its enrolled owner and the in-process lease if present.</summary>
    internal Action<Action> CaptureApiEffectOwner(ServerCallContext context, string session, string owner) {
      string scope;
      using (NodeServiceSession.AcquireBrowserSessionScope(context, session, out scope)) { }
      var window = sessions.ActiveApiOwnerWindow(scope, owner);
      if (window == null) throw new InvalidOperationException("API_PAIR_OWNER_CLOSED");
      var embedded = EmbeddedApiDeviceLease.Find(scope + "\napiDevices", window);
      return effect => {
        if (sessions.ActiveApiOwnerWindow(scope, owner) != window)
          throw new InvalidOperationException("API_PAIR_OWNER_CLOSED");
        if (embedded == null) effect(); else embedded.WithAuthority(effect);
      };
    }
    // A managed marker alone does not grant Save: only the native search command calls this.
    internal void MarkManualApiSaveWindow(string scope, string origin, string windowId) {
      sessions.MarkManualApiSaveWindow(scope, origin, windowId);
    }
    internal void RequireManualApiSave(ServerCallContext context, string session, string origin, string token, string csrf) {
      string scope;
      using (NodeServiceSession.AcquireBrowserSessionScope(context, session, out scope)) {
        if (!sessions.IsManualApiSaveWindow(scope, origin, token, csrf))
          throw new InvalidOperationException("HOST_SESSION_EXPIRED");
      }
    }
    /// <summary>Accept only a live items lease, never a script editor or API device lease.</summary>
    internal bool ValidateItems(ServerCallContext context, string session, string origin, string token, string csrf) {
      using (NodeServiceSession.AcquireBrowserSessionScope(context, session, out var scope)) {
        return sessions.Validate(scope, origin, token, csrf, "items").HasValue;
      }
    }
    /// <summary>Closing the original desktop owner revokes its temporary phone access.</summary>
    internal bool OwnsItems(ServerCallContext context, string session, string digest) {
      using (NodeServiceSession.AcquireBrowserSessionScope(context, session, out var scope)) {
        return sessions.OwnsItems(scope, digest);
      }
    }
    internal void OnNodeAdmitted(string scope) { sessions.OnNodeAdmitted(scope); }
    internal static bool IsOperation(string op) {
      return op == "browserSessionEnroll" || op == "browserSessionContinue" || op == "browserSessionValidate" || op == "browserSessionRevoke";
    }
    private static string Text(JObject body, string key, int length) {
      if (body[key]?.Type != JTokenType.String || ((string)body[key]).Length == 0 || ((string)body[key]).Length > length)
        throw new InvalidOperationException("Invalid browser lease field");
      return (string)body[key];
    }
    internal JObject Handle(JObject body, ServerCallContext context) {
      var operation = Text(body,"operation",64);
      if (!IsOperation(operation) || (int?)body["protocol"] != 1 || !Guid.TryParseExact(Text(body,"generation",36),"D",out _))
        throw new InvalidOperationException("Invalid browser lease envelope");
      var fields = new[] { "protocol", "generation", "operation", "session", "browserToken", "csrfToken", "origin" };
      if (body["entry"] != null) fields = fields.Concat(new[] { "entry" }).ToArray();
      var entry = body["entry"] == null ? "" : Text(body,"entry",32);
      if (entry != "" && entry != "apiDevices" && entry != "items") throw new InvalidOperationException("Invalid browser entry");
      if (operation == "browserSessionEnroll") {
        fields = fields.Concat(new[] { "expiresAt" }).ToArray();
        if (body["windowId"] != null) fields = fields.Concat(new[] { "windowId" }).ToArray();
      }
      if (body.Properties().Any(p=>!fields.Contains(p.Name)) || body.Count != fields.Length)
        throw new InvalidOperationException("Invalid browser lease shape");
      string scope;
      using (NodeServiceSession.AcquireBrowserSessionScope(context,Text(body,"session",256),out scope)) {
        // Admission holds NodeServiceSession.Sync. The protected ledger serializes entry
        // replacement and revocation across Host restarts, before replying to Node.
        var token=Text(body,"browserToken",43); var csrf=Text(body,"csrfToken",43); var origin=Text(body,"origin",256);
        if (operation == "browserSessionEnroll") {
          if (body["expiresAt"]?.Type != JTokenType.Integer) throw new InvalidOperationException("Invalid browser lease deadline");
          var windowId = body["windowId"] == null ? "" : Text(body,"windowId",64);
          sessions.EnrollWindow(scope,origin,token,csrf,(long)body["expiresAt"],windowId,entry);
          return new JObject { ["accepted"]=true,["expiresAt"]=(long)body["expiresAt"],["entry"]=entry };
        }
        if (operation == "browserSessionRevoke") return new JObject { ["accepted"]=sessions.Revoke(scope,origin,token,csrf,entry) };
        var windowManaged = false;
        var expiresAt = operation == "browserSessionContinue" ? sessions.ContinueWindow(scope,origin,token,csrf,out windowManaged,entry) : sessions.Validate(scope,origin,token,csrf,entry);
        if (!expiresAt.HasValue) return new JObject { ["accepted"]=false };
        return new JObject { ["accepted"]=true,["expiresAt"]=expiresAt.Value,["windowManaged"]=windowManaged,["entry"]=entry,
          ["apiDeviceSingleSave"]=expiresAt.HasValue && entry=="apiDevices" && sessions.IsManualApiSaveWindow(scope,origin,token,csrf) };
      }
    }
  }
}
