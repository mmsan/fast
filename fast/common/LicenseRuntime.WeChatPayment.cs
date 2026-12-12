using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FastBroker;
using FastContracts;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class LicenseRuntime {
    private const LicenseRegion PaymentRegion = LicenseRegion.China;
    private const int PaymentAmountFen = LicenseServiceClient.WeChatPaymentAmountFen;
    private static readonly SemaphoreSlim WeChatPaymentGate = new SemaphoreSlim(1, 1);
    private static long paymentAuthorizationGeneration;

    /// <summary>Reports only the checked display fields from a mainland desktop checkout response.</summary>
    internal sealed class WeChatCheckoutStatus {
      internal string Status { get; }
      internal int AmountFen { get; }
      internal long ExpiresAt { get; }
      internal Uri CodeUrl { get; }

      /// <summary>Creates a validated, immutable checkout status for the UI.</summary>
      internal WeChatCheckoutStatus(string status, long expiresAt = 0, Uri codeUrl = null) {
        Status = status;
        AmountFen = PaymentAmountFen;
        ExpiresAt = expiresAt;
        CodeUrl = codeUrl;
      }
    }

    /// <summary>Reports that the payment service confirmed this order is closed.</summary>
    internal sealed class WeChatPaymentClosedException : Exception { }

    /// <summary>Checks whether the mainland API offers desktop payment at the expected price.</summary>
    internal static Task<bool> ProbeWeChatPaymentAsync(CancellationToken token) {
      return LicenseServiceClient.ProbeWeChatPaymentAsync(token);
    }

    /// <summary>Runs WeChat checkout against the connected session, or starts scoped sign-in when no account is connected.</summary>
    internal static async Task<LicenseSessionResponse> PurchaseWeChatAsync(Action<Uri> openBrowser,
      Action<WeChatCheckoutStatus> updateCheckout, CancellationToken token, AccountStatus connected = null,
      ForegroundStatusPoll poll = null) {
      if (openBrowser == null) throw new ArgumentNullException(nameof(openBrowser));
      if (updateCheckout == null) throw new ArgumentNullException(nameof(updateCheckout));
      poll ??= new ForegroundStatusPoll();
      using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime.Token)) {
        if (!await WeChatPaymentGate.WaitAsync(0, cancellation.Token).ConfigureAwait(false))
          throw new InvalidOperationException("WeChatPaymentUnavailable");
        try {
          cancellation.Token.ThrowIfCancellationRequested();
          var configuration = LicenseServiceClient.LoadConfiguration();
          if (string.IsNullOrEmpty(configuration.ChinaApiUrl)) throw new InvalidOperationException("LicenseServiceNotConfigured");
          var session = connected == null ? null : RequireWeChatPaymentAccount(connected, configuration);
          var authorization = ReadPaymentAuthorizationSnapshot();
          using var recipient = new LicenseTransportCodec.NewRecipient();
          var key = recipient.Create();
          return await PollWeChatPaymentAsync(configuration, authorization, recipient, key, openBrowser, updateCheckout,
            cancellation.Token, connected, session, poll).ConfigureAwait(false);
        } finally {
          WeChatPaymentGate.Release();
          poll.Finish();
        }
      }
    }

    /// <summary>Starts checkout with a fresh recipient and bounds polling before and after an order is reserved.</summary>
    private static async Task<LicenseSessionResponse> PollWeChatPaymentAsync(LicenseClientConfiguration configuration,
      string[] authorization, LicenseTransportCodec.NewRecipient recipient, LicenseTransportKey key,
      Action<Uri> openBrowser, Action<WeChatCheckoutStatus> updateCheckout, CancellationToken token,
      AccountStatus connected, AccountSession session, ForegroundStatusPoll polling) {
      using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token)) {
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        try {
          var poll = session == null
            ? await StartWeChatPaymentAsync(configuration, authorization, key.Modulus, openBrowser, deadline.Token).ConfigureAwait(false)
            : new JObject { ["protocolVersion"] = 1, ["sessionToken"] = session.Token,
              ["responseKeyModulus"] = key.Modulus, ["responseKeyExponent"] = "AQAB" };
          var current = new WeChatCheckoutStatus("authorizing");
          deadline.Token.ThrowIfCancellationRequested();
          updateCheckout(current);
          var readOnly = false;
          var firstCheck = session != null;
          while (true) {
            await polling.WaitForCheckAsync(deadline.Token, immediately: firstCheck).ConfigureAwait(false);
            firstCheck = false;
            try {
              RequireCurrentPaymentAuthorization(configuration, authorization, deadline.Token);
              if (connected != null) poll["sessionToken"] = RequireWeChatPaymentAccount(connected, configuration).Token;
              LicenseServiceClient.ServiceResponse response;
              try {
                response = await LicenseServiceClient.SendWeChatPaymentAsync(configuration, readOnly ? "status" : "checkout",
                  poll, deadline.Token).ConfigureAwait(false);
              } catch (Exception error) when (IsServiceFailure(error, deadline.Token)) {
                // Checkout might have reached the server. Further polls must be read-only.
                readOnly = true;
                continue;
              }
              using (response) {
                deadline.Token.ThrowIfCancellationRequested();
                if (response.Status >= 500 || response.Status == 429) {
                  readOnly = true;
                  continue;
                }
                RequireCurrentPaymentAuthorization(configuration, authorization, deadline.Token);
                if (connected != null) {
                  var active = RequireWeChatPaymentAccount(connected, configuration);
                  if (response.Status == 403 && active.Token != (string)poll["sessionToken"]) {
                    // Observe the original checkout with its new bearer; never resubmit an uncertain order.
                    readOnly = true;
                    continue;
                  }
                }
                if (response.Status == 200 && response.ContentType == "application/octet-stream")
                  return await AcceptWeChatPaymentAsync(configuration, authorization, recipient, key, response,
                    deadline.Token, connected).ConfigureAwait(false);
                if (connected != null && response.Status == 403)
                  throw new LicenseServiceClient.AccountSessionEndedException();
                if (response.Status != 200 && response.Status != 202) throw LoginPollFailure("wechat", response);
                var next = ReadWeChatCheckoutStatus(response, current);
                if (connected != null) readOnly = true;
                if (next.Status == "pending") {
                  readOnly = true;
                  if (current.Status == "authorizing") {
                    var remaining = next.ExpiresAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    deadline.CancelAfter(TimeSpan.FromSeconds(Math.Max(60, Math.Min(16 * 60, remaining + 60))));
                  }
                }
                if (next.Status != current.Status || next.CodeUrl?.OriginalString != current.CodeUrl?.OriginalString) updateCheckout(next);
                if (next.Status == "closed") throw new WeChatPaymentClosedException();
                current = next;
              }
            } finally { polling.CompleteCheck(); }
          }
        } catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested) {
          throw new LoginSessionEndedException();
        }
      }
    }

    /// <summary>Checks that the exact account selected in the window still owns this checkout attempt.</summary>
    private static AccountSession RequireWeChatPaymentAccount(AccountStatus connected, LicenseClientConfiguration configuration) {
      var session = ReadAccountSession();
      if (session?.Provider != "wechat" || connected.Provider != "wechat" || !connected.MatchesSession(session.Identity))
        throw new LicenseServiceClient.AccountSessionEndedException();
      RequireAccountEndpoint(session, configuration);
      return session;
    }

    /// <summary>Serializes connected-account receipt acceptance with local sign-in and sign-out.</summary>
    private static async Task<LicenseSessionResponse> AcceptWeChatPaymentAsync(LicenseClientConfiguration configuration,
      string[] authorization, LicenseTransportCodec.NewRecipient recipient, LicenseTransportKey key,
      LicenseServiceClient.ServiceResponse response, CancellationToken token, AccountStatus connected) {
      if (connected == null)
        return await AcceptPaymentReceiptAsync(configuration, authorization, recipient, key, response, token).ConfigureAwait(false);
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        var session = RequireWeChatPaymentAccount(connected, configuration);
        var result = await AcceptPaymentReceiptAsync(configuration, authorization, recipient, key, response, token).ConfigureAwait(false);
        session.HasSubscription = true;
        session.RestoreRecipient = null;
        WriteAccountSession(session);
        return result;
      } finally { AccountGate.Release(); }
    }

    /// <summary>Validates the bounded OAuth start response and opens only the matching WeChat authorization page.</summary>
    private static async Task<JObject> StartWeChatPaymentAsync(LicenseClientConfiguration configuration, string[] authorization, string recipient,
      Action<Uri> openBrowser, CancellationToken token) {
      var start = new JObject {
        ["protocolVersion"] = 1, ["provider"] = "wechat", ["responseKeyModulus"] = recipient, ["responseKeyExponent"] = "AQAB"
      };
      using (var response = await LicenseServiceClient.SendWeChatPaymentAsync(configuration, "start", start, token).ConfigureAwait(false)) {
        if (response.Status != 200) throw new InvalidOperationException("WeChatPaymentUnavailable");
        var body = LicenseServiceClient.ReadWeChatPaymentJson(response);
        if (body.Count != 4 || body["authorizationUrl"]?.Type != JTokenType.String ||
            body["state"]?.Type != JTokenType.String || body["pollSecret"]?.Type != JTokenType.String ||
            !LicenseVerificationRequest.ValidBase64((string)body["state"], 32, 32) ||
            !LicenseVerificationRequest.ValidBase64((string)body["pollSecret"], 32, 32) ||
            !Uri.TryCreate((string)body["authorizationUrl"], UriKind.Absolute, out var uri) ||
            !LicenseServiceClient.ValidLoginUri(uri, "wechat", (string)body["state"], configuration))
          throw new InvalidDataException("LicenseServiceInvalidResponse");
        RequireCurrentPaymentAuthorization(configuration, authorization, token);
        openBrowser(uri);
        return new JObject { ["protocolVersion"] = 1, ["state"] = body["state"], ["pollSecret"] = body["pollSecret"] };
      }
    }

    /// <summary>Accepts the fixed checkout display envelope and prevents a reserved order from changing under the UI.</summary>
    private static WeChatCheckoutStatus ReadWeChatCheckoutStatus(LicenseServiceClient.ServiceResponse response,
      WeChatCheckoutStatus current) {
      var body = LicenseServiceClient.ReadWeChatPaymentJson(response);
      var status = body["status"]?.Type == JTokenType.String ? (string)body["status"] : null;
      if (status == "authorizing" && response.Status == 202 && body.Count == 2 && current.Status == "authorizing")
        return current;
      var code = body["codeUrl"];
      if ((status != "pending" && status != "closed") || (status == "closed" && code != null) ||
          body.Count != (code == null ? 4 : 5) ||
          !JToken.DeepEquals(body["amountFen"], new JValue(PaymentAmountFen)) || body["expiresAt"]?.Type != JTokenType.Integer ||
          !long.TryParse((string)body["expiresAt"], NumberStyles.None, CultureInfo.InvariantCulture, out var expiry) ||
          expiry <= 0 || expiry > 253402300799L || (current.ExpiresAt != 0 && expiry != current.ExpiresAt))
        throw new InvalidDataException("LicenseServiceInvalidResponse");
      Uri codeUrl = null;
      if (code != null && (code.Type != JTokenType.String || !TryReadWeChatCodeUrl((string)code, out codeUrl) ||
          (current.CodeUrl != null && codeUrl.OriginalString != current.CodeUrl.OriginalString)))
        throw new InvalidDataException("LicenseServiceInvalidResponse");
      return new WeChatCheckoutStatus(status, expiry, codeUrl);
    }

    /// <summary>Validates bounded native WeChat QR content before passing it to the UI.</summary>
    private static bool TryReadWeChatCodeUrl(string value, out Uri uri) {
      uri = null;
      const string prefix = "weixin://wxpay/";
      return value != null && value.Length > prefix.Length && value.Length <= 2048 &&
        value.StartsWith(prefix, StringComparison.Ordinal) && !value.Any(character => character <= ' ' || character >= '\x7f' || character == '\\') &&
        Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.IsWellFormedOriginalString() && uri.Host == "wxpay" &&
        uri.IsDefaultPort && uri.UserInfo == "" && uri.AbsolutePath.Length > 1 && uri.Fragment == "";
    }

    /// <summary>Aborts stale purchase work when local authorization or its configured service has changed.</summary>
    private static void RequireCurrentPaymentAuthorization(LicenseClientConfiguration configuration, string[] authorization,
      CancellationToken token) {
      token.ThrowIfCancellationRequested();
      if (LicenseServiceClient.LoadConfiguration().ChinaApiUrl != configuration.ChinaApiUrl ||
          !authorization.SequenceEqual(ReadPaymentAuthorizationSnapshot(), StringComparer.Ordinal))
        throw new LoginSessionEndedException();
      token.ThrowIfCancellationRequested();
    }

    /// <summary>Captures account and pending-login identities without blocking HTTPS verification or updating usage.</summary>
    private static string[] ReadPaymentAuthorizationSnapshot() {
      return SqliteStore.ProtectedTransaction((db, transaction) => {
        var context = RecoverContext(db, transaction, true, out _, out var transport, recoverStaged: false);
        return PaymentAuthorizationSnapshot(UsageDatabase(db), context, transport);
      });
    }

    /// <summary>Ignores same-session verification ticks while detecting state replacement, new login and revocation.</summary>
    private static string[] PaymentAuthorizationSnapshot(string database, LicenseContext context, LicenseTransportState transport) {
      return new[] { database, context.Protector, context.ConfigurationHash,
        Interlocked.Read(ref paymentAuthorizationGeneration).ToString(CultureInfo.InvariantCulture) }
        .Concat(transport.Sessions.OrderBy(value => value.Region).Select(value => ((int)value.Region) + ":" + value.Key.Modulus))
        .Concat(transport.Requests.Where(value => value.Kind == 1).OrderBy(value => value.Region)
          .Select(value => "login:" + ((int)value.Region) + ":" + value.Key.Modulus)).ToArray();
    }

    /// <summary>Matches only this live checkout's original recipient in the expected region.</summary>
    private static bool IsPaymentRequest(LicenseTransportRequest request, string recipient) {
      return request.Region == PaymentRegion && request.Kind == 1 && request.Key.Modulus == recipient && request.StagedReceipt == null;
    }

    /// <summary>Commits the staged paid receipt and requires the exact checkout recipient to own the resulting authorization.</summary>
    private static async Task<LicenseSessionResponse> AcceptPaymentReceiptAsync(LicenseClientConfiguration configuration,
      string[] authorization, LicenseTransportCodec.NewRecipient recipient, LicenseTransportKey key,
      LicenseServiceClient.ServiceResponse response, CancellationToken token) {
      await NetworkGate.WaitAsync(token).ConfigureAwait(false);
      var committed = false;
      try {
        token.ThrowIfCancellationRequested();
        var currentConfiguration = LicenseServiceClient.LoadConfiguration();
        if (currentConfiguration.ChinaApiUrl != configuration.ChinaApiUrl) throw new LoginSessionEndedException();
        var receipt = LicenseTransportCodec.Decode(response.Body, key, PaymentRegion,
          currentConfiguration.GetPublicKeys(PaymentRegion));
        if (!IsPaidPaymentReceipt(receipt)) throw new InvalidDataException("LicenseServiceInvalidResponse");
        BeginLogin(PaymentRegion, recipient, key, (database, context, transport) => {
          token.ThrowIfCancellationRequested();
          if (!authorization.SequenceEqual(PaymentAuthorizationSnapshot(database, context, transport), StringComparer.Ordinal))
            throw new LoginSessionEndedException();
        });
        var staged = StageAuthenticatedResponse(PaymentRegion, response, out _, key.Modulus, token);
        if (staged.Status != LicenseAccessStatus.Pending) throw new InvalidOperationException("WeChatPaymentUnavailable");
        var result = SqliteStore.ProtectedTransaction((db, transaction) => {
          var context = RecoverContext(db, transaction, true, out var recovered, out var transport);
          if (!transport.Sessions.Any(value => value.Region == PaymentRegion && value.Key.Modulus == key.Modulus))
            throw new LoginSessionEndedException();
          var decision = recovered ?? CoreClient.LicenseSession(new LicenseSessionRequest {
            Operation = LicenseSessionOperation.Inspect, Context = context, Region = PaymentRegion
          });
          if (decision.Status != LicenseAccessStatus.Paid || !decision.HasRegionalAuthorization || decision.RegisteredRegion != PaymentRegion)
            throw new InvalidOperationException("WeChatPaymentUnavailable");
          return decision;
        });
        committed = true;
        return result;
      } finally {
        if (!committed && !Lifetime.IsCancellationRequested) DiscardPaymentRequest(key.Modulus);
        NetworkGate.Release();
      }
    }

    /// <summary>Requires an authenticated, mainland-paid login grant before staging it for Core.</summary>
    private static bool IsPaidPaymentReceipt(LicenseReceipt receipt) {
      return receipt.Kind == 1 && receipt.RegisteredRegion == PaymentRegion && receipt.SubscriptionExpiresAt > receipt.ServerTime;
    }

    /// <summary>Discards only a matching unstaged request while retaining active authorization and recoverable receipts.</summary>
    private static void DiscardPaymentRequest(string recipient) {
      try {
        SqliteStore.ProtectedTransaction((db, transaction) => {
          var context = RecoverContext(db, transaction, true, out _, out var transport, recoverStaged: false);
          var pending = transport.Requests.SingleOrDefault(value => IsPaymentRequest(value, recipient));
          if (pending == null) return false;
          var rejected = CoreClient.LicenseSession(new LicenseSessionRequest {
            Operation = LicenseSessionOperation.StageResponse, Context = context, Region = PaymentRegion,
            Response = "AA==", HttpStatus = 409
          });
          if (rejected.Status != LicenseAccessStatus.OnlineRequired) throw new InvalidDataException("LicensePersistenceUnavailable");
          transport.Requests.Remove(pending);
          WriteTransport(db, transaction, rejected.Context, transport);
          return true;
        });
      } catch {
        Log.log.Warn("WeChatPaymentRequestCleanupUnavailable");
      }
    }
  }
}
