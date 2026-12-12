using System;
using System.Globalization;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using FastContracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Local configuration for API access and issuer trust; contains no cloud or login secrets.</summary>
  public sealed class LicenseClientConfiguration {
    public int ProtocolVersion { get; set; } = 1;
    public string ChinaApiUrl { get; set; } = "";
    public string GlobalApiUrl { get; set; } = "";
    public string GlobalOAuthCallbackUri { get; set; } = "";
    public string SubscriptionWebsiteOrigin { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 10;
    public string PreferredProvider { get; set; } = "";
    public List<LicensePublicKey> PublicKeys { get; set; } = new List<LicensePublicKey>();
    public List<LicensePublicKey> ChinaPublicKeys { get; set; } = new List<LicensePublicKey>();

    /// <summary>Validates locally chosen HTTPS destinations and each optional set of annual issuer pins.</summary>
    public bool Validate() {
      if (ProtocolVersion != 1 || TimeoutSeconds < 1 || TimeoutSeconds > 60 ||
          (PreferredProvider != "" && PreferredProvider != "wechat" && PreferredProvider != "google") ||
          !ValidApiUrl(ChinaApiUrl) || !ValidApiUrl(GlobalApiUrl) ||
          (GlobalOAuthCallbackUri != "" && !ValidOAuthCallbackUri(GlobalOAuthCallbackUri)) ||
          !ValidPublicKeys(PublicKeys) || !ValidPublicKeys(ChinaPublicKeys)) return false;
      return true;
    }

    /// <summary>Selects explicit China pins, falling back to the legacy shared issuer set when absent.</summary>
    internal IList<LicensePublicKey> GetPublicKeys(LicenseRegion region) {
      if (region != LicenseRegion.China && region != LicenseRegion.Global)
        throw new ArgumentOutOfRangeException(nameof(region));
      return region == LicenseRegion.China && ChinaPublicKeys.Count > 0 ? ChinaPublicKeys : PublicKeys;
    }

    /// <summary>Accepts an empty trust set or one/two valid annual pins with unique year identifiers.</summary>
    private static bool ValidPublicKeys(IList<LicensePublicKey> keys) {
      if (keys == null || keys.Count > 2 || keys.Any(key => key == null || !key.Validate())) return false;
      return keys.Count != 2 || keys[0].KeyId != keys[1].KeyId;
    }

    /// <summary>Allows an unconfigured destination or a bounded HTTPS base address without credentials.</summary>
    private static bool ValidApiUrl(string value) {
      if (value == "") return true;
      return value != null && value.Length <= 2048 && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "";
    }

    /// <summary>Allows an explicit public HTTPS callback on the fixed OAuth route.</summary>
    private static bool ValidOAuthCallbackUri(string value) {
      return value != null && value.Length <= 2048 && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.IsWellFormedOriginalString() && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.HostNameType == UriHostNameType.Dns && !uri.IsLoopback && uri.UserInfo == "" &&
        uri.AbsolutePath == LicenseServiceClient.LoginCallbackPath && uri.Query == "" && uri.Fragment == "";
    }
  }

  /// <summary>Open-side fixed HTTPS acquisition; Open authenticates transport and Core independently enforces authorization.</summary>
  public static class LicenseServiceClient {
    internal const string LoginCallbackPath = "/v1/auth/callback";
    internal const int WeChatPaymentAmountFen = 3900;
    private const string WeChatAuthorizationAddress = "https://open.weixin.qq.com/connect/qrconnect";
    private const int AccountProtocolVersion = 2;
    private const int AccountStartLifetimeSeconds = 600;
    private const int AccountSessionLifetimeSeconds = 86400;
    private const int AccountRefreshLifetimeSeconds = 30 * 86400;
    private const int AccountClockSkewSeconds = 300;
    public static string ConfigurationPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "license-client.json");
    public static string PreferredProvider => LoadConfiguration().PreferredProvider;

    /// <summary>Reloads explicit local configuration so API destinations can be changed without recompiling.</summary>
    public static LicenseClientConfiguration LoadConfiguration() {
      if (!File.Exists(ConfigurationPath)) return new LicenseClientConfiguration();
      try {
        if (new FileInfo(ConfigurationPath).Length > 16384) throw new InvalidDataException();
        var root = ParseJson(File.ReadAllText(ConfigurationPath, Encoding.UTF8));
        var config = root.ToObject<LicenseClientConfiguration>(JsonSerializer.Create(new JsonSerializerSettings {
          MissingMemberHandling = MissingMemberHandling.Error, MaxDepth = 8
        }));
        if (config == null || !config.Validate()) throw new InvalidDataException();
        return config;
      } catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
          error is JsonException || error is ArgumentException) {
        throw new InvalidOperationException("LicenseConfigurationUnavailable");
      }
    }

    /// <summary>Checks public login availability and whether this computer can reach the WeChat authorization page.</summary>
    public static async Task<bool> ProbeLoginAsync(string provider, CancellationToken cancellationToken) {
      var phase = "authorization-service";
      try {
        var config = LoadConfiguration();
        if (string.IsNullOrEmpty(BaseUrl(config, provider))) return false;
        using (var response = await SendAsync(config, provider, "v1/login/ping?account=health", null, cancellationToken).ConfigureAwait(false)) {
          if (response.Status != 200) return ReportLoginProbeFailure(provider, phase, "http-" + response.Status);
          var body = ReadAccountJson(response);
          if (body.Count != 2 || body["provider"]?.Type != JTokenType.String || (string)body["provider"] != provider)
            return ReportLoginProbeFailure(provider, phase, "invalid-response");
        }
        if (provider != "wechat") return true;
        phase = "wechat-page";
        return await CanReachWeChatAuthorizationAsync(config, cancellationToken).ConfigureAwait(false) ||
          ReportLoginProbeFailure(provider, phase, "invalid-response");
      } catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException ||
          error is InvalidOperationException || error is JsonException || error is IOException || error is DecoderFallbackException) {
        cancellationToken.ThrowIfCancellationRequested();
        return ReportLoginProbeFailure(provider, phase, $"0x{error.HResult:X8}");
      }
    }

    /// <summary>Reports which WeChat availability check failed without recording request data.</summary>
    private static bool ReportLoginProbeFailure(string provider, string phase, string code) {
      if (provider == "wechat") Log.ErrorOnlyLog($"WeChat login probe unavailable: {phase} code={code}");
      return false;
    }

    /// <summary>Checks the fixed provider page without cookies, query parameters, user data or redirects.</summary>
    private static async Task<bool> CanReachWeChatAuthorizationAsync(LicenseClientConfiguration config, CancellationToken token) {
      using (var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
      using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(Math.Min(config.TimeoutSeconds, 5)) })
      using (var response = await client.GetAsync(WeChatAuthorizationAddress, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false)) {
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html";
      }
    }

    /// <summary>Holds one provider authorization URL and its one-time desktop polling credential.</summary>
    internal sealed class AccountLoginStart {
      internal Uri AuthorizationUri { get; set; }
      internal string State { get; set; }
      internal string PollSecret { get; set; }
      internal long ExpiresAt { get; set; }
      internal bool DeviceKeyOffered { get; set; }
    }

    /// <summary>Holds an ordinary account session and an advisory indication that a subscription can be restored.</summary>
    internal sealed class AccountLoginSession {
      internal string SessionToken { get; set; }
      internal long ExpiresAt { get; set; }
      internal bool HasSubscription { get; set; }
      internal string RefreshToken { get; set; }
      internal long RefreshExpiresAt { get; set; }
    }

    /// <summary>Reports verified expiry or revocation of an ordinary account session.</summary>
    internal sealed class AccountSessionEndedException : Exception { }
    internal sealed class SilentRestoreUnavailableException : Exception { }

    /// <summary>Reports that the overseas service has not enabled subscription billing.</summary>
    internal sealed class GoogleBillingNotReadyException : Exception { }

    /// <summary>Reports a restore attempt whose exact signed response is no longer available for replay.</summary>
    internal sealed class SubscriptionRestoreStaleException : Exception { }

    /// <summary>Signals a temporary account endpoint failure without changing session authority.</summary>
    internal sealed class AccountServiceUnavailableException : InvalidOperationException {
      internal AccountServiceUnavailableException() : base("LicenseLoginUnavailable") { }
    }

    /// <summary>Starts account authentication without transmitting a device or subscription credential.</summary>
    internal static async Task<AccountLoginStart> StartAccountLoginAsync(string provider, LicenseClientConfiguration configuration,
      CancellationToken token, string deviceKeyModulus = null) {
      var payload = new JObject { ["protocolVersion"] = AccountProtocolVersion };
      if (deviceKeyModulus != null) {
        payload["deviceKeyModulus"] = deviceKeyModulus;
        payload["deviceKeyExponent"] = "AQAB";
      }
      using (var response = await SendAsync(configuration, provider, "v1/auth/start?account=start", payload, token).ConfigureAwait(false)) {
        if (provider == "wechat" && response.Status != 200)
          LicenseRuntime.TraceLicenseRecovery($"wechat-login stage=account-start http={response.Status}");
        if (deviceKeyModulus != null && response.Status == 400 && response.ContentType == "application/json") {
          var failure = ReadAccountJson(response);
          if (failure.Count == 2 && failure["error"] is JObject error && error.Count == 1 &&
              JToken.DeepEquals(error["code"], new JValue("invalid_request")))
            return await StartAccountLoginAsync(provider, configuration, token).ConfigureAwait(false);
        }
        if (response.Status != 200) throw new InvalidOperationException("LicenseLoginUnavailable");
        var body = ReadAccountJson(response);
        var state = body["state"]?.Type == JTokenType.String ? (string)body["state"] : null;
        var pollSecret = body["pollSecret"]?.Type == JTokenType.String ? (string)body["pollSecret"] : null;
        if (body.Count != 5 || !LicenseVerificationRequest.ValidBase64(state, 32, 32) ||
            !LicenseVerificationRequest.ValidBase64(pollSecret, 32, 32) || body["authorizationUrl"]?.Type != JTokenType.String ||
            !Uri.TryCreate((string)body["authorizationUrl"], UriKind.Absolute, out var uri) ||
            !ValidLoginUri(uri, provider, state, configuration))
          throw new InvalidDataException("LicenseServiceInvalidResponse");
        return new AccountLoginStart { AuthorizationUri = uri, State = state, PollSecret = pollSecret,
          ExpiresAt = ReadAccountExpiry(body, AccountStartLifetimeSeconds), DeviceKeyOffered = deviceKeyModulus != null };
      }
    }

    /// <summary>Polls the selected account attempt, returning null while the approved provider is pending.</summary>
    internal static async Task<AccountLoginSession> PollAccountLoginAsync(string provider, LicenseClientConfiguration configuration,
      AccountLoginStart start, CancellationToken token) {
      var payload = new JObject { ["protocolVersion"] = AccountProtocolVersion, ["state"] = start.State, ["pollSecret"] = start.PollSecret };
      using (var response = await SendAsync(configuration, provider, "v1/auth/login?account=poll", payload, token).ConfigureAwait(false)) {
        if (response.Status != 200 && response.Status != 202)
          throw LicenseRuntime.LoginPollFailure(provider, response, AccountProtocolVersion);
        var body = ReadAccountJson(response);
        if (response.Status == 202 && body.Count == 2 && JToken.DeepEquals(body["pending"], new JValue(true))) return null;
        var sessionToken = body["sessionToken"]?.Type == JTokenType.String ? (string)body["sessionToken"] : null;
        var refreshToken = body["refreshToken"]?.Type == JTokenType.String ? (string)body["refreshToken"] : null;
        var renewable = body.Count == 6 && start.DeviceKeyOffered && ValidAccountToken(refreshToken) && refreshToken != sessionToken;
        if (response.Status != 200 || body.Count != 4 && !renewable || !ValidAccountToken(sessionToken) ||
            body["hasSubscription"]?.Type != JTokenType.Boolean)
          throw new InvalidDataException("LicenseServiceInvalidResponse");
        var expiresAt = ReadAccountExpiry(body, AccountSessionLifetimeSeconds);
        return new AccountLoginSession {
          SessionToken = sessionToken, HasSubscription = (bool)body["hasSubscription"], ExpiresAt = expiresAt,
          RefreshToken = renewable ? refreshToken : null,
          RefreshExpiresAt = renewable ? ReadDeviceAccountExpiry(body, expiresAt) : 0
        };
      }
    }

    /// <summary>Renews the ordinary account credential with a proof usable only at its issuing region.</summary>
    internal static async Task<AccountLoginSession> RenewDeviceAccountAsync(string provider, LicenseClientConfiguration configuration,
      string refreshToken, string keyName, CancellationToken token) {
      var payload = AccountDeviceProof(provider, refreshToken, keyName, "Renew");
      for (var attempt = 0; ; attempt++) {
        try {
          using (var response = await SendAsync(configuration, provider, "v1/auth/login?account=renew", payload, token).ConfigureAwait(false)) {
            RequireAccountSuccess(response);
            var body = ReadAccountJson(response);
            var access = body["sessionToken"]?.Type == JTokenType.String ? (string)body["sessionToken"] : null;
            if (body.Count != 4 || !ValidAccountToken(access) || access == refreshToken)
              throw new InvalidDataException("LicenseServiceInvalidResponse");
            var expiresAt = ReadAccountExpiry(body, AccountSessionLifetimeSeconds);
            return new AccountLoginSession { SessionToken = access, ExpiresAt = expiresAt,
              RefreshExpiresAt = ReadDeviceAccountExpiry(body, expiresAt) };
          }
        } catch (Exception error) when (attempt == 0 && !token.IsCancellationRequested &&
            (error is HttpRequestException || error is IOException && !(error is InvalidDataException) ||
             error is OperationCanceledException || error is AccountServiceUnavailableException)) {
          // Reuse the proof for the server's bounded same-request recovery.
        }
      }
    }

    /// <summary>Requires a positive server acknowledgment before the device account can be retired locally.</summary>
    internal static async Task LogoutDeviceAccountAsync(string provider, LicenseClientConfiguration configuration,
      string refreshToken, string keyName, CancellationToken token) {
      var payload = AccountDeviceProof(provider, refreshToken, keyName, "Logout");
      await ConfirmAccountLogoutAsync(cancel => SendAsync(configuration, provider, "v1/auth/login?account=logout-device", payload, cancel),
        token).ConfigureAwait(false);
    }

    /// <summary>Signs the exact ASCII transcript with the non-exportable account signing key.</summary>
    private static JObject AccountDeviceProof(string provider, string refreshToken, string keyName, string action) {
      if (!ValidAccountToken(refreshToken)) throw new InvalidDataException("AccountSessionUnavailable");
      var bytes = new byte[32];
      using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
      var nonce = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
      Array.Clear(bytes, 0, bytes.Length);
      var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
      var region = provider == "wechat" ? "cn" : "global";
      var transcript = Encoding.ASCII.GetBytes(string.Join("\n", "FastGoTo.Account." + action + ".v2", region,
        refreshToken, timestamp.ToString(CultureInfo.InvariantCulture), nonce));
      try {
        return new JObject {
          ["protocolVersion"] = AccountProtocolVersion, ["refreshToken"] = refreshToken, ["timestamp"] = timestamp,
          ["nonce"] = nonce, ["signature"] = AccountDeviceKey.Sign(keyName, transcript)
        };
      } finally { Array.Clear(transcript, 0, transcript.Length); }
    }

    /// <summary>Bounds the idle expiry and requires it to cover the returned short account session.</summary>
    private static long ReadDeviceAccountExpiry(JObject body, long accessExpiry) {
      var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
      if (!((body["refreshExpiresAt"] as JValue)?.Value is long expiry) || expiry < accessExpiry ||
          expiry > now + AccountRefreshLifetimeSeconds + AccountClockSkewSeconds)
        throw new InvalidDataException("LicenseServiceInvalidResponse");
      return expiry;
    }

    /// <summary>Requests subscription restoration for the selected account and transfers the validated response to its caller.</summary>
    internal static async Task<ServiceResponse> RestoreAccountSubscriptionAsync(string provider, LicenseClientConfiguration configuration,
      string sessionToken, string responseKeyModulus, CancellationToken token, string expiredAuthId = null, string refundOrder = null) {
      if (!LicenseVerificationRequest.ValidBase64(responseKeyModulus, 256, 256))
        throw new ArgumentException("Invalid subscription response key.", nameof(responseKeyModulus));
      var payload = AccountSessionPayload(sessionToken);
      if (expiredAuthId != null) payload["previousAuthId"] = expiredAuthId;
      if (refundOrder != null) {
        if (provider != "wechat" || expiredAuthId != null || !ValidWeChatRefundOrder(refundOrder))
          throw new ArgumentException("Invalid refund order.", nameof(refundOrder));
        payload["refundOrderNumber"] = refundOrder;
      }
      payload["responseKeyModulus"] = responseKeyModulus;
      payload["responseKeyExponent"] = "AQAB";
      var response = await SendAsync(configuration, provider, "v1/auth/login?account=restore", payload, token).ConfigureAwait(false);
      try {
        if (expiredAuthId != null && (response.Status == 400 || response.Status == 409) && response.ContentType == "application/json") {
          var code = (string)ReadAccountJson(response)["error"]?["code"];
          if (code == "invalid_request" || code == "subscription_restore_ineligible") throw new SilentRestoreUnavailableException();
        }
        RequireAccountSuccess(response);
        if (response.ContentType != "application/octet-stream") {
          var body = ReadAccountJson(response);
          if (body.Count != 2 || !JToken.DeepEquals(body["hasSubscription"], new JValue(false)))
            throw new InvalidDataException("LicenseServiceInvalidResponse");
        }
        return response;
      } catch {
        response.Dispose();
        throw;
      }
    }

    internal sealed class GoogleBillingHandoff {
      internal Uri BrowserUri { get; }
      internal string Ticket { get; }

      internal GoogleBillingHandoff(Uri browserUri, string ticket) {
        BrowserUri = browserUri;
        Ticket = ticket;
      }
    }

    internal enum GoogleCheckoutStatus { Pending, Paid, Trial, Ended }

    /// <summary>Exchanges the captured session for a browser ticket and retries a temporary failure once.</summary>
    internal static async Task<GoogleBillingHandoff> StartGoogleSubscriptionAsync(LicenseClientConfiguration configuration,
      string sessionToken, CancellationToken token) {
      var payload = AccountSessionPayload(sessionToken);
      GoogleBillingHandoff handoff;
      try {
        handoff = await RequestGoogleSubscriptionAsync(configuration, payload, true, token).ConfigureAwait(false);
      } catch (Exception error) when (!token.IsCancellationRequested &&
          (error is HttpRequestException || error is OperationCanceledException ||
           error is IOException && !(error is InvalidDataException))) {
        handoff = null;
      }
      if (handoff != null) return handoff;
      // The handoff only issues an expiring ticket. Checkout starts after the browser redeems it.
      await Task.Delay(400, token).ConfigureAwait(false);
      return await RequestGoogleSubscriptionAsync(configuration, payload, false, token).ConfigureAwait(false);
    }

    /// <summary>Requests one handoff and validates the browser destination before returning it.</summary>
    private static async Task<GoogleBillingHandoff> RequestGoogleSubscriptionAsync(LicenseClientConfiguration configuration,
      JObject payload, bool retryTemporaryFailure, CancellationToken token) {
      using (var response = await SendAsync(configuration, "google", "v1/billing/auth/handoff", payload, token).ConfigureAwait(false)) {
        if (IsGoogleBillingUnavailable(response)) throw new GoogleBillingNotReadyException();
        if (retryTemporaryFailure && (response.Status == 408 || response.Status >= 500 && response.Status <= 504))
          return null;
        if (response.Status != 200)
          throw new InvalidOperationException("SubscriptionWebsiteUnavailable (HTTP " + response.Status + ")");
        if (response.ContentType != "application/json") throw new InvalidDataException("LicenseServiceInvalidResponse");
        var body = ParseJson(new UTF8Encoding(false, true).GetString(response.Body));
        if (body.Count != 2 || !JToken.DeepEquals(body["protocolVersion"], new JValue(1)) ||
            body["ticket"]?.Type != JTokenType.String || !ValidAccountToken((string)body["ticket"]))
          throw new InvalidDataException("LicenseServiceInvalidResponse");
        var ticket = (string)body["ticket"];
        return new GoogleBillingHandoff(new Uri(new Uri(configuration.GlobalApiUrl), "/v1/billing#" + ticket), ticket);
      }
    }

    /// <summary>Reads only the checkout associated with the handoff and the current account session.</summary>
    internal static async Task<GoogleCheckoutStatus> GetGoogleCheckoutStatusAsync(LicenseClientConfiguration configuration,
      string sessionToken, GoogleBillingHandoff handoff, CancellationToken token) {
      var payload = AccountSessionPayload(sessionToken);
      payload["checkoutTicket"] = handoff.Ticket;
      using (var response = await SendAsync(configuration, "google", "v1/auth/login?account=checkout-status",
        payload, token).ConfigureAwait(false)) {
        if (IsUnsupportedAccountSelector(response)) return GoogleCheckoutStatus.Ended;
        RequireAccountSuccess(response);
        if (response.Body.Length > 1024) throw new InvalidDataException("LicenseServiceInvalidResponse");
        var body = ReadAccountJson(response);
        if (body.Count != 2 || body["checkoutStatus"]?.Type != JTokenType.String)
          throw new InvalidDataException("LicenseServiceInvalidResponse");
        switch ((string)body["checkoutStatus"]) {
          case "pending": return GoogleCheckoutStatus.Pending;
          case "paid": return GoogleCheckoutStatus.Paid;
          case "trial": return GoogleCheckoutStatus.Trial;
          case "ended": return GoogleCheckoutStatus.Ended;
          default: throw new InvalidDataException("LicenseServiceInvalidResponse");
        }
      }
    }

    /// <summary>Recognizes a disabled overseas billing service or a gateway without the checkout handoff route.</summary>
    private static bool IsGoogleBillingUnavailable(ServiceResponse response) {
      if (response.ContentType != "application/json" || (response.Status != 503 && response.Status != 404)) return false;
      try {
        var body = ParseJson(new UTF8Encoding(false, true).GetString(response.Body));
        if (response.Status == 404) return body.Count == 1 && JToken.DeepEquals(body["message"], new JValue("Not Found"));
        return JToken.DeepEquals(body["protocolVersion"], new JValue(1)) &&
          JToken.DeepEquals((body["error"] as JObject)?["code"], new JValue("billing_not_ready"));
      } catch (Exception error) when (error is JsonException || error is DecoderFallbackException) {
        return false;
      }
    }

    /// <summary>Holds the validated subscription dates and cancellation availability.</summary>
    internal sealed class GoogleSubscriptionDetails {
      internal long RefundUntil { get; }
      internal long TrialUntil { get; }
      internal bool CanCancel { get; }
      internal bool RenewalOff { get; }
      internal long? SubscriptionExpiresAt { get; }
      internal long MirrorCheckedAt { get; }

      /// <summary>Captures the authorized account's current subscription display and action state.</summary>
      internal GoogleSubscriptionDetails(long refundUntil, long trialUntil, bool canCancel, bool renewalOff,
        long? subscriptionExpiresAt = null) {
        RefundUntil = refundUntil;
        TrialUntil = trialUntil;
        CanCancel = canCancel;
        RenewalOff = renewalOff;
        SubscriptionExpiresAt = subscriptionExpiresAt;
      }

      /// <summary>Captures a read-only regional mirror and its check time.</summary>
      internal GoogleSubscriptionDetails(long subscriptionExpiresAt, long mirrorCheckedAt)
        : this(0, 0, false, false, subscriptionExpiresAt) {
        MirrorCheckedAt = mirrorCheckedAt;
      }
    }

    /// <summary>Holds a subscription view and its optional regional mirror credential.</summary>
    internal sealed class GoogleSubscriptionMirrorView {
      internal GoogleSubscriptionDetails Details { get; set; }
      internal string MirrorTicket { get; set; }
      internal long MirrorTicketExpiresAt { get; set; }
    }

    /// <summary>Reads subscription details, falling back only when the new route is unsupported.</summary>
    internal static async Task<GoogleSubscriptionDetails> GetGoogleSubscriptionDetailsAsync(
      LicenseClientConfiguration configuration, string sessionToken, CancellationToken token) {
      var view = await GetGoogleSubscriptionViewAsync(configuration, sessionToken, token).ConfigureAwait(false);
      if (view != null) return view;
      var payload = AccountSessionPayload(sessionToken);
      using (var response = await SendAsync(configuration, "google", "v1/auth/login?account=subscription-status",
        payload, token).ConfigureAwait(false)) {
        if (!IsUnsupportedAccountSelector(response)) {
          RequireAccountSuccess(response);
          return ReadGoogleSubscriptionDetails(response, includesRenewal: true);
        }
      }
      using (var response = await SendAsync(configuration, "google", "v1/auth/login?account=subscription-details",
        payload, token).ConfigureAwait(false)) {
        if (IsUnsupportedAccountSelector(response)) {
          var refund = await GetGoogleRefundDeadlineAsync(configuration, sessionToken, token).ConfigureAwait(false);
          return new GoogleSubscriptionDetails(refund, 0, false, false);
        }
        RequireAccountSuccess(response);
        return ReadGoogleSubscriptionDetails(response, includesRenewal: false);
      }
    }

    /// <summary>Reads only the account view that can confirm an explicit authorization expiry.</summary>
    internal static async Task<GoogleSubscriptionDetails> GetGoogleSubscriptionViewAsync(
      LicenseClientConfiguration configuration, string sessionToken, CancellationToken token) {
      using (var response = await SendAsync(configuration, "google", "v1/auth/login?account=subscription-view",
        AccountSessionPayload(sessionToken), token).ConfigureAwait(false)) {
        if (IsUnsupportedAccountSelector(response)) return null;
        RequireAccountSuccess(response);
        return ReadGoogleSubscriptionDetails(response, includesRenewal: true, includesExpiry: true);
      }
    }

    /// <summary>Reads the Google subscription view and optional mirror credential.</summary>
    internal static async Task<GoogleSubscriptionMirrorView> GetGoogleSubscriptionViewWithMirrorAsync(
      LicenseClientConfiguration configuration, string sessionToken, CancellationToken token) {
      using (var response = await SendAsync(configuration, "google", "v1/auth/login?account=subscription-view-with-mirror",
        AccountSessionPayload(sessionToken), token).ConfigureAwait(false)) {
        if (IsUnsupportedAccountSelector(response)) return null;
        RequireAccountSuccess(response);
        if (response.Body.Length > 2048) throw new InvalidDataException("LicenseServiceInvalidResponse");
        var body = ReadAccountJson(response);
        var ticket = body["mirrorTicket"]?.Type == JTokenType.String ? (string)body["mirrorTicket"] : null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ticketExpiry = (body["mirrorTicketExpiresAt"] as JValue)?.Value as long?;
        if (body.Count != 8 ||
            (ticket == null ? body["mirrorTicket"]?.Type != JTokenType.Null || body["mirrorTicketExpiresAt"]?.Type != JTokenType.Null :
              !ValidGoogleSubscriptionMirrorTicket(ticket) || !ticketExpiry.HasValue || ticketExpiry <= 0 ||
              ticketExpiry > now + 24 * 3600 + AccountClockSkewSeconds))
          throw new InvalidDataException("LicenseServiceInvalidResponse");
        body.Remove("mirrorTicket");
        body.Remove("mirrorTicketExpiresAt");
        return new GoogleSubscriptionMirrorView {
          Details = ReadGoogleSubscriptionDetails(body, includesRenewal: true, includesExpiry: true),
          MirrorTicket = ticketExpiry > now ? ticket : null,
          MirrorTicketExpiresAt = ticketExpiry > now ? ticketExpiry.Value : 0
        };
      }
    }

    /// <summary>Reads expiry and check time using only the regional mirror credential.</summary>
    internal static async Task<(long ExpiresAt, long CheckedAt)> ReadChinaGoogleSubscriptionExpiryAsync(
      LicenseClientConfiguration configuration, string mirrorTicket, CancellationToken token) {
      if (!ValidGoogleSubscriptionMirrorTicket(mirrorTicket)) throw new ArgumentException("Invalid mirror ticket.", nameof(mirrorTicket));
      var payload = new JObject { ["protocolVersion"] = AccountProtocolVersion, ["mirrorTicket"] = mirrorTicket };
      using (var response = await SendAsync(configuration, "wechat", "v1/auth/login?account=subscription-mirror",
        payload, token).ConfigureAwait(false)) {
        RequireAccountSuccess(response);
        if (response.Body.Length > 1024) throw new InvalidDataException("LicenseServiceInvalidResponse");
        var body = ReadAccountJson(response);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (body.Count != 3 || !((body["subscriptionExpiresAt"] as JValue)?.Value is long expiresAt) ||
            expiresAt < 0 || expiresAt > DateTimeOffset.MaxValue.ToUnixTimeSeconds() ||
            !((body["checkedAt"] as JValue)?.Value is long checkedAt) ||
            checkedAt < now - 26 * 3600 || checkedAt > now + AccountClockSkewSeconds)
          throw new InvalidDataException("LicenseServiceInvalidResponse");
        return (expiresAt, checkedAt);
      }
    }

    /// <summary>Accepts the canonical unpadded base64url encoding of a fixed-size signed ticket.</summary>
    internal static bool ValidGoogleSubscriptionMirrorTicket(string ticket) {
      if (ticket == null || ticket.Length != 418 || ticket.Any(c =>
          !(c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '-' || c == '_')))
        return false;
      try {
        var bytes = Convert.FromBase64String(ticket.Replace('-', '+').Replace('_', '/') + "==");
        return bytes.Length == 313 && Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') == ticket;
      } catch (FormatException) { return false; }
    }

    /// <summary>Validates the response for the requested subscription selector.</summary>
    private static GoogleSubscriptionDetails ReadGoogleSubscriptionDetails(ServiceResponse response, bool includesRenewal,
      bool includesExpiry = false) {
      if (response.Body.Length > 1024) throw new InvalidDataException("LicenseServiceInvalidResponse");
      return ReadGoogleSubscriptionDetails(ReadAccountJson(response), includesRenewal, includesExpiry);
    }

    /// <summary>Validates the fields of an account subscription view.</summary>
    private static GoogleSubscriptionDetails ReadGoogleSubscriptionDetails(JObject body, bool includesRenewal, bool includesExpiry) {
      var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
      var maximumTrial = DateTimeOffset.MaxValue.AddYears(-1).ToUnixTimeSeconds();
      var renewalOff = (body["renewalOff"] as JValue)?.Value as bool?;
      var expiry = (body["subscriptionExpiresAt"] as JValue)?.Value as long?;
      if (body.Count != (includesRenewal ? 5 : 4) + (includesExpiry ? 1 : 0) ||
          includesExpiry && (!expiry.HasValue || expiry < 0 || expiry > DateTimeOffset.MaxValue.ToUnixTimeSeconds()) ||
          !((body["refundUntil"] as JValue)?.Value is long refundUntil) ||
          !((body["trialUntil"] as JValue)?.Value is long trialUntil) ||
          refundUntil < 0 || refundUntil > now + 15 * 86400 || trialUntil < 0 || trialUntil > maximumTrial ||
          !((body["canCancel"] as JValue)?.Value is bool canCancel) || trialUntil != 0 && !canCancel ||
          includesRenewal && !renewalOff.HasValue || renewalOff == true && canCancel)
        throw new InvalidDataException("LicenseServiceInvalidResponse");
      return new GoogleSubscriptionDetails(refundUntil, trialUntil, canCancel, renewalOff == true, includesExpiry ? expiry : null);
    }

    /// <summary>Recognizes only the old router's exact unsupported-route response.</summary>
    private static bool IsUnsupportedAccountSelector(ServiceResponse response) {
      if (response.Status == 404) return true;
      if (response.Status != 400 || response.ContentType != "application/json" || response.Body.Length > 1024) return false;
      var body = ParseJson(new UTF8Encoding(false, true).GetString(response.Body));
      return body.Count == 2 && JToken.DeepEquals(body["protocolVersion"], new JValue(1)) &&
        body["error"] is JObject error && error.Count == 1 && JToken.DeepEquals(error["code"], new JValue("invalid_request"));
    }

    /// <summary>Reads the latest eligible Creem refund deadline from the account service.</summary>
    internal static async Task<long> GetGoogleRefundDeadlineAsync(LicenseClientConfiguration configuration,
      string sessionToken, CancellationToken token) {
      using (var response = await SendAsync(configuration, "google", "v1/auth/login?account=subscription",
        AccountSessionPayload(sessionToken), token).ConfigureAwait(false)) {
        if (response.Status == 400 || response.Status == 404) return 0;
        RequireAccountSuccess(response);
        return ReadGoogleRefundDeadline(response);
      }
    }

    /// <summary>Accepts only the bounded deadline provided by the account service.</summary>
    private static long ReadGoogleRefundDeadline(ServiceResponse response) {
      if (response.Body.Length > 1024) throw new InvalidDataException("LicenseServiceInvalidResponse");
      var body = ReadAccountJson(response);
      var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
      if (body.Count != 2 || !((body["refundUntil"] as JValue)?.Value is long deadline) ||
          deadline < 0 || deadline > now + 15 * 86400)
        throw new InvalidDataException("LicenseServiceInvalidResponse");
      return deadline >= now ? deadline : 0;
    }

    /// <summary>Revokes the selected ordinary account session at the original service.</summary>
    internal static async Task LogoutAccountAsync(string provider, LicenseClientConfiguration configuration, string sessionToken,
      CancellationToken token) {
      var payload = AccountSessionPayload(sessionToken);
      await ConfirmAccountLogoutAsync(cancel => SendAsync(configuration, provider, "v1/auth/login?account=logout", payload, cancel),
        token).ConfigureAwait(false);
    }

    /// <summary>Retries the same idempotent revocation once after a temporary failure at its issuing endpoint.</summary>
    private static async Task ConfirmAccountLogoutAsync(Func<CancellationToken, Task<ServiceResponse>> send, CancellationToken token) {
      for (var attempt = 1; ; attempt++) {
        token.ThrowIfCancellationRequested();
        try {
          using var response = await send(token).ConfigureAwait(false);
          LicenseRuntime.TraceLicenseRecovery($"account-logout response-attempt={attempt} http={response.Status}");
          RequireAccountSuccess(response);
          var body = ReadAccountJson(response);
          if (body.Count != 2 || !JToken.DeepEquals(body["completed"], new JValue(true)))
            throw new InvalidDataException("LicenseServiceInvalidResponse");
          return;
        } catch (Exception error) when (attempt == 1 && !token.IsCancellationRequested &&
            (error is HttpRequestException || error is IOException && !(error is InvalidDataException) ||
             error is OperationCanceledException || error is AccountServiceUnavailableException)) {
          await Task.Delay(350, token).ConfigureAwait(false);
        }
      }
    }

    /// <summary>Builds a bounded request carrying only a canonical opaque account credential.</summary>
    private static JObject AccountSessionPayload(string sessionToken) {
      if (!ValidAccountToken(sessionToken)) throw new ArgumentException("Invalid account session token.", nameof(sessionToken));
      return new JObject { ["protocolVersion"] = AccountProtocolVersion, ["sessionToken"] = sessionToken };
    }

    /// <summary>Accepts only the canonical unpadded base64url encoding of a 32-byte opaque account token.</summary>
    internal static bool ValidAccountToken(string token) {
      return token != null && token.Length == 43 && token.IndexOfAny(new[] { '/', '+', '=' }) < 0 &&
        LicenseVerificationRequest.ValidBase64(token.Replace('-', '+').Replace('_', '/') + "=", 32, 32);
    }

    /// <summary>Classifies a confirmed expired/revoked account session separately from other failures.</summary>
    private static void RequireAccountSuccess(ServiceResponse response) {
      if (response.Status == 200) return;
      if (response.Status == 408 || response.Status == 429 || response.Status >= 500 && response.Status <= 599)
        throw new AccountServiceUnavailableException();
      if ((response.Status == 403 || response.Status == 409) && response.ContentType == "application/json") {
        var body = ReadAccountJson(response);
        if (body.Count == 2 && body["error"] is JObject error && error.Count == 1) {
          if (response.Status == 403 && JToken.DeepEquals(error["code"], new JValue("account_session_invalid")))
            throw new AccountSessionEndedException();
          if (response.Status == 409 && JToken.DeepEquals(error["code"], new JValue("subscription_restore_stale")))
            throw new SubscriptionRestoreStaleException();
        }
      }
      throw new InvalidOperationException("LicenseLoginUnavailable");
    }

    /// <summary>Reads a strict bounded JSON envelope for the ordinary account protocol.</summary>
    private static JObject ReadAccountJson(ServiceResponse response) {
      if (response.ContentType != "application/json") throw new InvalidDataException("LicenseServiceInvalidResponse");
      var body = ParseJson(new UTF8Encoding(false, true).GetString(response.Body));
      if (!JToken.DeepEquals(body["protocolVersion"], new JValue(AccountProtocolVersion)))
        throw new InvalidDataException("LicenseServiceInvalidResponse");
      return body;
    }

    /// <summary>Accepts current Unix-second deadlines within the protocol lifetime and bounded clock skew.</summary>
    private static long ReadAccountExpiry(JObject body, int lifetimeSeconds) {
      var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
      if (!((body["expiresAt"] as JValue)?.Value is long expiry) || expiry <= now ||
          expiry > now + lifetimeSeconds + AccountClockSkewSeconds) throw new InvalidDataException("LicenseServiceInvalidResponse");
      return expiry;
    }

    /// <summary>Opens only an approved provider's real HTTPS login page through the normal browser.</summary>
    public static void OpenLoginUri(Uri uri) {
      if (!ValidLoginUri(uri, "wechat") && !ValidLoginUri(uri, "google")) throw new InvalidOperationException("LicenseLoginUnavailable");
      Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    /// <summary>Builds a public information-page URL without transferring account or authorization data.</summary>
    internal static bool TryGetSubscriptionUri(out Uri uri) {
      uri = null;
      try {
        return TryBuildSubscriptionUri(LoadConfiguration().SubscriptionWebsiteOrigin, out uri);
      } catch (InvalidOperationException) { return false; }
    }

    /// <summary>Accepts only an explicitly configured HTTPS origin; paths, credentials and URL data are forbidden.</summary>
    internal static bool TryBuildSubscriptionUri(string origin, out Uri uri) {
      uri = null;
      if (string.IsNullOrWhiteSpace(origin) || origin.Length > 2048 ||
          !Uri.TryCreate(origin, UriKind.Absolute, out var address) || !address.IsWellFormedOriginalString() ||
          address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort || address.HostNameType != UriHostNameType.Dns ||
          address.IsLoopback || address.UserInfo != "" || address.AbsolutePath != "/" ||
          address.Query != "" || address.Fragment != "") return false;
      uri = new Uri(address, "/subscribe/");
      return true;
    }

    /// <summary>Opens the configured public subscription page only after a user click; this does not transfer login or buy anything.</summary>
    internal static void OpenSubscriptionPage() {
      if (!TryGetSubscriptionUri(out var uri)) throw new InvalidOperationException("SubscriptionWebsiteUnavailable");
      Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    /// <summary>Binds browser login to the selected provider, minimal scope, local callback and returned OAuth state.</summary>
    internal static bool ValidLoginUri(Uri uri, string provider, string state = null, LicenseClientConfiguration configuration = null) {
      if (!(uri != null && uri.IsAbsoluteUri && uri.IsWellFormedOriginalString() && uri.AbsoluteUri.Length <= 8192 && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo == "" &&
        ((provider == "wechat" && uri.GetLeftPart(UriPartial.Path) == WeChatAuthorizationAddress &&
           (uri.Fragment == "" || uri.Fragment == "#wechat_redirect")) ||
         (provider == "google" && uri.Host == "accounts.google.com" && uri.AbsolutePath == "/o/oauth2/v2/auth" && uri.Fragment == "")))) return false;
      var query = HttpUtility.ParseQueryString(uri.Query);
      var expected = provider == "wechat" ? new[] { "appid", "redirect_uri", "response_type", "state", "scope" } :
        new[] { "client_id", "redirect_uri", "response_type", "state", "scope", "nonce", "code_challenge", "code_challenge_method" };
      if (query.Count != expected.Length || query.AllKeys.Any(key => key == null || !expected.Contains(key, StringComparer.Ordinal) ||
          query.GetValues(key).Length != 1 || string.IsNullOrEmpty(query[key])) ||
          query["response_type"] != "code" || query["scope"] != (provider == "wechat" ? "snsapi_login" : "openid") ||
          !LicenseVerificationRequest.ValidBase64(query["state"], 32, 32) || (state != null && query["state"] != state)) return false;
      if (provider == "google" && (query["code_challenge_method"] != "S256" ||
          !LicenseVerificationRequest.ValidBase64(query["nonce"], 32, 32) || query["code_challenge"].Length != 43 ||
          !LicenseVerificationRequest.ValidBase64(query["code_challenge"].Replace('-', '+').Replace('_', '/') + "=", 32, 32))) return false;
      return ValidLoginCallbackUri(configuration ?? LoadConfiguration(), provider, query["redirect_uri"]);
    }

    /// <summary>Binds the callback to the local regional origin or an explicitly configured Google callback.</summary>
    internal static bool ValidLoginCallbackUri(LicenseClientConfiguration config, string provider, string value) {
      var address = BaseUrl(config, provider);
      if (string.IsNullOrEmpty(address) || !Uri.TryCreate(value, UriKind.Absolute, out var callback)) return false;
      var expected = provider == "google" && !string.IsNullOrEmpty(config.GlobalOAuthCallbackUri) ?
        config.GlobalOAuthCallbackUri : address.TrimEnd('/') + LoginCallbackPath;
      return callback.AbsoluteUri == new Uri(expected).AbsoluteUri;
    }

    /// <summary>Selects the caller-owned regional API; redirects and Core responses cannot change it.</summary>
    private static string BaseUrl(LicenseClientConfiguration config, string provider) {
      if (provider == "wechat") return config.ChinaApiUrl;
      if (provider == "google") return config.GlobalApiUrl;
      throw new ArgumentException("Invalid login provider.", nameof(provider));
    }

    /// <summary>Uses a caller-selected region and a fixed authorization route; Core never returns a URL.</summary>
    internal static Task<ServiceResponse> SendRegionalAsync(LicenseRegion region, string path, JObject payload,
      CancellationToken cancellationToken) {
      if (region != LicenseRegion.China && region != LicenseRegion.Global ||
          (path != "v1/auth/start" && path != "v1/auth/login" && path != "v1/license/verify" &&
           path != "v1/license/challenge" && path != "v1/license/fallback"))
        throw new ArgumentException("Invalid authorization route.");
      if (payload == null || Encoding.UTF8.GetByteCount(payload.ToString(Formatting.None)) > 16384)
        throw new ArgumentException("Invalid authorization payload.");
      var configuration = LoadConfiguration();
      if (path == "v1/license/verify") configuration.TimeoutSeconds = Math.Min(configuration.TimeoutSeconds, 8);
      return SendAsync(configuration, region == LicenseRegion.China ? "wechat" : "google", path,
        payload, cancellationToken);
    }

    /// <summary>Probes the mainland desktop checkout using its fixed, anonymous HTTPS route.</summary>
    internal static async Task<bool> ProbeWeChatPaymentAsync(CancellationToken token) {
      token.ThrowIfCancellationRequested();
      try {
        var configuration = LoadConfiguration();
        if (string.IsNullOrEmpty(configuration.ChinaApiUrl)) return false;
        using (var response = await SendAsync(configuration, "wechat", "v1/billing/wechat/ping", null, token).ConfigureAwait(false)) {
          token.ThrowIfCancellationRequested();
          if (response.Status != 200) return false;
          var body = ReadWeChatPaymentJson(response);
          return body.Count == 3 && JToken.DeepEquals(body["available"], new JValue(true)) &&
            JToken.DeepEquals(body["amountFen"], new JValue(WeChatPaymentAmountFen));
        }
      } catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException ||
          error is InvalidOperationException || error is IOException || error is JsonException || error is DecoderFallbackException) {
        token.ThrowIfCancellationRequested();
        return false;
      }
    }

    /// <summary>Sends one fixed desktop payment request to the mainland API captured at checkout start.</summary>
    internal static Task<ServiceResponse> SendWeChatPaymentAsync(LicenseClientConfiguration configuration, string action,
      JObject payload, CancellationToken token) {
      if (action != "start" && action != "checkout" && action != "status") throw new ArgumentException("Invalid payment route.");
      if (payload == null || Encoding.UTF8.GetByteCount(payload.ToString(Formatting.None)) > 16384)
        throw new ArgumentException("Invalid payment payload.");
      return SendAsync(configuration, "wechat", "v1/billing/wechat/" + action, payload, token);
    }

    /// <summary>Holds the refund status and bounded order details returned for the signed-in account.</summary>
    internal sealed class WeChatRefundStatus {
      internal string Status { get; }
      internal string OrderNumber { get; }
      internal int AmountFen { get; }
      internal long RefundUntil { get; }

      internal WeChatRefundStatus(string status, string orderNumber = null, int amountFen = 0, long refundUntil = 0) {
        Status = status;
        OrderNumber = orderNumber;
        AmountFen = amountFen;
        RefundUntil = refundUntil;
      }
    }

    /// <summary>Checks refund availability or submits the exact order confirmed by the account holder.</summary>
    internal static async Task<WeChatRefundStatus> GetWeChatRefundAsync(LicenseClientConfiguration configuration,
      string sessionToken, string orderNumber, CancellationToken token) {
      if (!ValidAccountToken(sessionToken)) throw new ArgumentException("Invalid account session token.", nameof(sessionToken));
      var path = "v1/billing/wechat/refund/status";
      var payload = new JObject { ["protocolVersion"] = 1, ["sessionToken"] = sessionToken };
      if (orderNumber != null) {
        if (!ValidWeChatRefundOrder(orderNumber)) throw new ArgumentException("Invalid refund order.", nameof(orderNumber));
        path = "v1/billing/wechat/refund";
        payload["orderNumber"] = orderNumber;
      }

      using (var response = await SendAsync(configuration, "wechat", path, payload, token).ConfigureAwait(false)) {
        token.ThrowIfCancellationRequested();
        if (response.Status == 403 && response.ContentType == "application/json" && response.Body.Length <= 16384) {
          var error = ParseJson(new UTF8Encoding(false, true).GetString(response.Body));
          if (error.Count == 2 && (JToken.DeepEquals(error["protocolVersion"], new JValue(1)) ||
              JToken.DeepEquals(error["protocolVersion"], new JValue(AccountProtocolVersion))) &&
              error["error"] is JObject code && code.Count == 1 && JToken.DeepEquals(code["code"], new JValue("account_session_invalid")))
            throw new AccountSessionEndedException();
        }
        if (response.Status == 408 || response.Status == 429 || response.Status >= 500 && response.Status <= 599)
          throw new AccountServiceUnavailableException();
        if (response.Status != 200 && response.Status != 202) throw new InvalidOperationException("WeChatRefundUnavailable");
        return ReadWeChatRefundStatus(response, orderNumber);
      }
    }

    /// <summary>Validates that a visible or accepted refund is for the expected order and annual price.</summary>
    internal static WeChatRefundStatus ReadWeChatRefundStatus(ServiceResponse response, string expectedOrder) {
      var body = ReadWeChatPaymentJson(response);
      var status = body["status"]?.Type == JTokenType.String ? (string)body["status"] : null;
      if (status == "unavailable" && body.Count == 2) return new WeChatRefundStatus(status);
      var order = body["orderNumber"]?.Type == JTokenType.String ? (string)body["orderNumber"] : null;
      if (body.Count != 5 || status != "eligible" && status != "pending" && status != "refunded" && status != "failed" ||
          !ValidWeChatRefundOrder(order) || expectedOrder != null && (order != expectedOrder || status == "eligible") ||
          !JToken.DeepEquals(body["amountFen"], new JValue(WeChatPaymentAmountFen)) ||
          body["refundUntil"]?.Type != JTokenType.Integer || !long.TryParse(body["refundUntil"].ToString(), out var refundUntil) ||
          refundUntil <= 0 || refundUntil > 253402300799L) throw new InvalidDataException("LicenseServiceInvalidResponse");
      return new WeChatRefundStatus(status, order, WeChatPaymentAmountFen, refundUntil);
    }

    /// <summary>Recognizes the merchant order identifier without accepting alternate encodings.</summary>
    private static bool ValidWeChatRefundOrder(string value) {
      return value != null && value.Length == 32 && value.All(character =>
        character >= '0' && character <= '9' || character >= 'a' && character <= 'f');
    }

    /// <summary>Reads a bounded payment envelope with the expected media type, encoding and protocol version.</summary>
    internal static JObject ReadWeChatPaymentJson(ServiceResponse response) {
      if (response.ContentType != "application/json" || response.Body.Length > 16384)
        throw new InvalidDataException("LicenseServiceInvalidResponse");
      var body = ParseJson(new UTF8Encoding(false, true).GetString(response.Body));
      if (!JToken.DeepEquals(body["protocolVersion"], new JValue(1)))
        throw new InvalidDataException("LicenseServiceInvalidResponse");
      return body;
    }

    /// <summary>Uses bounded streamed HTTPS with cancellation and no redirects or server-provided destinations.</summary>
    private static async Task<ServiceResponse> SendAsync(LicenseClientConfiguration config, string provider, string path,
      JObject payload, CancellationToken cancellationToken) {
      var address = BaseUrl(config, provider);
      if (string.IsNullOrEmpty(address)) throw new InvalidOperationException("LicenseServiceNotConfigured");
      var uri = new Uri(address.TrimEnd('/') + "/" + path);
      using (var handler = new HttpClientHandler { AllowAutoRedirect = false })
      using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(config.TimeoutSeconds) })
      using (var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, uri)) {
        if (path == "v1/auth/login" || path == "v1/auth/login?account=restore" || path == "v1/license/verify" ||
            path == "v1/license/fallback" || path == "v1/billing/wechat/checkout" || path == "v1/billing/wechat/status")
          request.Headers.Add("X-Fast-Receipt-Format", "2");
        if (payload != null) request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)) {
          deadline.CancelAfter(TimeSpan.FromSeconds(config.TimeoutSeconds));
          using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false)) {
            if (response.Content.Headers.ContentLength > LicenseVerificationRequest.MaxResponseBytes)
              throw new InvalidDataException("LicenseServiceInvalidResponse");
            using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var output = new MemoryStream()) {
              var buffer = new byte[1024];
              try {
                int count;
                while ((count = await source.ReadAsync(buffer, 0, buffer.Length, deadline.Token).ConfigureAwait(false)) != 0) {
                  if (output.Length + count > LicenseVerificationRequest.MaxResponseBytes)
                    throw new InvalidDataException("LicenseServiceInvalidResponse");
                  output.Write(buffer, 0, count);
                }
                return new ServiceResponse {
                  Status = (int)response.StatusCode, Body = output.ToArray(),
                  ContentType = response.Content.Headers.ContentType?.MediaType
                };
              } finally { Array.Clear(buffer, 0, buffer.Length); }
            }
          }
        }
      }
    }

    /// <summary>Rejects duplicate JSON members and excess nesting in local configuration and protocol envelopes.</summary>
    internal static JObject ParseJson(string text) {
      using (var reader = new JsonTextReader(new StringReader(text)) { MaxDepth = 8, DateParseHandling = DateParseHandling.None }) {
        var value = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (reader.Read()) throw new JsonReaderException("Invalid service envelope.");
        return value;
      }
    }

    /// <summary>Owns transient response bytes and clears them after processing.</summary>
    internal sealed class ServiceResponse : IDisposable {
      internal int Status;
      internal string ContentType;
      internal byte[] Body;

      /// <summary>Clears the bounded transient HTTP body.</summary>
      public void Dispose() {
        if (Body != null) Array.Clear(Body, 0, Body.Length);
      }
    }
  }
}
