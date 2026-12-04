using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FastBroker;
using FastContracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class LicenseRuntime {
    private const string AccountStoreKey = "license:account:session:v2";
    private const string LastLoginProviderKey = "license:account:last-provider:v1";
    private static readonly byte[] AccountEntropy = Encoding.UTF8.GetBytes("Fast.License.Account.Session.v2");
    private static readonly byte[] LastLoginProviderEntropy = Encoding.UTF8.GetBytes("Fast.License.Account.LastProvider.v1");
    private static readonly SemaphoreSlim AccountGate = new SemaphoreSlim(1, 1);
    private static readonly object GoogleRecoveryGate = new object();
    private static AccountStatus googleRecoveryAccount;
    private static Task<LicenseSessionResponse> googleRecovery;
    private static readonly object GoogleManagementGate = new object();
    private static Task<bool> googleManagementWatch;
    private static CancellationTokenSource googleManagementCancellation;
    private static AccountStatus googleManagementAccount;
    private static readonly object RefundMonitorGate = new object();
    private static AccountStatus monitoredRefundAccount;
    private static string monitoredRefundOrder;
    private static Task<(LicenseServiceClient.WeChatRefundStatus Refund, LicenseSessionResponse Access)> refundMonitor;

    /// <summary>Exposes only the connected provider and its last reported subscription availability to the UI.</summary>
    internal sealed class AccountStatus {
      private readonly string sessionToken;
      internal string Provider { get; }
      internal bool HasSubscription { get; }

      internal AccountStatus(string provider, bool hasSubscription, string sessionToken) {
        Provider = provider;
        HasSubscription = hasSubscription;
        this.sessionToken = sessionToken;
      }

      /// <summary>Confirms a later action still uses this exact sign-in without handing its credential to the window.</summary>
      internal bool MatchesSession(string token) {
        return string.Equals(sessionToken, token, StringComparison.Ordinal);
      }

      /// <summary>Identifies later snapshots of the same ordinary login session.</summary>
      internal bool MatchesAccount(AccountStatus other) {
        return other != null && Provider == other.Provider && MatchesSession(other.sessionToken);
      }
    }

    /// <summary>Stores the opaque account credential independently of Core and subscription authorization.</summary>
    private sealed class AccountSession {
      internal string Provider, Endpoint, Token, RestoreRecipient;
      internal long ExpiresAt;
      internal bool HasSubscription;
      internal AccountStatus Status => new AccountStatus(Provider, HasSubscription, Token);
    }

    /// <summary>Runs the regional OAuth flow and saves only an ordinary account session.</summary>
    internal static async Task<AccountStatus> LoginAsync(string provider, Action<Uri> openBrowser, CancellationToken token) {
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        var configuration = LicenseServiceClient.LoadConfiguration();
        var endpoint = AccountEndpoint(configuration, provider);
        var start = await LicenseServiceClient.StartAccountLoginAsync(provider, configuration, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        openBrowser(start.AuthorizationUri);
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token)) {
          deadline.CancelAfter(TimeSpan.FromMinutes(10));
          try {
            while (DateTimeOffset.UtcNow.ToUnixTimeSeconds() < start.ExpiresAt) {
              await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token).ConfigureAwait(false);
              LicenseServiceClient.AccountLoginSession completed;
              try {
                completed = await LicenseServiceClient.PollAccountLoginAsync(provider, configuration, start, deadline.Token).ConfigureAwait(false);
              } catch (Exception error) when (provider == "google" && !deadline.IsCancellationRequested &&
                  (error is HttpRequestException || error is OperationCanceledException)) {
                // A poll with the same state and secret can recover the original session.
                continue;
              }
              if (completed == null) continue;
              token.ThrowIfCancellationRequested();
              var session = new AccountSession {
                Provider = provider, Endpoint = endpoint, Token = completed.SessionToken,
                ExpiresAt = completed.ExpiresAt, HasSubscription = completed.HasSubscription
              };
              RequireAccountEndpoint(session, LicenseServiceClient.LoadConfiguration());
              WriteAccountSession(session, rememberProvider: true);
              return session.Status;
            }
          } catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested) {
            throw new LoginSessionEndedException();
          }
        }
        throw new LoginSessionEndedException();
      } finally { AccountGate.Release(); }
    }

    /// <summary>Reads the current local account without sending a credential or changing authorization.</summary>
    internal static AccountStatus ReadAccountStatus() {
      var session = ReadAccountSession();
      return session != null && session.Endpoint == AccountEndpoint(LicenseServiceClient.LoadConfiguration(), session.Provider)
        ? session.Status : null;
    }

    /// <summary>Reads the support lookup key for the current unexpired account without contacting the service.</summary>
    internal static string ReadAccountLookupKey(AccountStatus expected) {
      var session = ReadAccountSession();
      if (expected?.MatchesAccount(session?.Status) != true ||
          session.Endpoint != AccountEndpoint(LicenseServiceClient.LoadConfiguration(), session.Provider)) return null;
      return FormatAccountLookupKey(session.Token);
    }

    /// <summary>Matches the server's lowercase SHA-256 key over the decoded account session token.</summary>
    private static string FormatAccountLookupKey(string sessionToken) {
      var bytes = Convert.FromBase64String(sessionToken.Replace('-', '+').Replace('_', '/') + "=");
      try {
        using (var sha = SHA256.Create())
          return "account-session:" + BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
      } finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    /// <summary>Reads the last successful provider as a presentation hint, including valid older expired records.</summary>
    internal static string ReadLastLoginProvider() {
      var cipher = SqliteStore.ProtectedTransaction((db, tx) => SqliteStore.ReadProtectedBlob(db, tx, LastLoginProviderKey));
      if (cipher == null) return ReadAccountSession(includeExpired: true)?.Provider;
      if (cipher.Length > 4096) throw new InvalidDataException("AccountProviderUnavailable");
      var plain = ProtectedData.Unprotect(cipher, LastLoginProviderEntropy, DataProtectionScope.CurrentUser);
      try {
        var provider = new UTF8Encoding(false, true).GetString(plain);
        if (provider != "wechat" && provider != "google") throw new InvalidDataException("AccountProviderUnavailable");
        return provider;
      } finally { Array.Clear(plain, 0, plain.Length); }
    }

    /// <summary>Opens the matched browser flow only while the captured Google sign-in is current.</summary>
    internal static async Task<LicenseServiceClient.GoogleBillingHandoff> OpenGoogleSubscriptionAsync(
      AccountStatus expectedAccount, Action<Uri> openBrowser, CancellationToken token) {
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        var configuration = LicenseServiceClient.LoadConfiguration();
        var session = RequireGoogleAccount(expectedAccount, configuration);
        var handoff = await LicenseServiceClient.StartGoogleSubscriptionAsync(configuration, session.Token, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        RequireGoogleAccount(expectedAccount, LicenseServiceClient.LoadConfiguration());
        openBrowser(handoff.BrowserUri);
        return handoff;
      } finally { AccountGate.Release(); }
    }

    /// <summary>Reads one captured browser checkout while its exact Google account remains current.</summary>
    internal static async Task<LicenseServiceClient.GoogleCheckoutStatus> GetGoogleCheckoutStatusAsync(
      AccountStatus expectedAccount, LicenseServiceClient.GoogleBillingHandoff handoff, CancellationToken token) {
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        var configuration = LicenseServiceClient.LoadConfiguration();
        var session = RequireGoogleAccount(expectedAccount, configuration);
        var status = await LicenseServiceClient.GetGoogleCheckoutStatusAsync(configuration, session.Token, handoff, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        RequireGoogleAccount(expectedAccount, LicenseServiceClient.LoadConfiguration());
        return status;
      } finally { AccountGate.Release(); }
    }

    /// <summary>Reads subscription details only while the captured Google session is still current.</summary>
    internal static async Task<LicenseServiceClient.GoogleSubscriptionDetails> GetGoogleSubscriptionDetailsAsync(
      AccountStatus expectedAccount, CancellationToken token) {
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        var configuration = LicenseServiceClient.LoadConfiguration();
        var session = RequireGoogleAccount(expectedAccount, configuration);
        var details = await ReadGoogleSubscriptionWithRetryAsync(expectedAccount, configuration, session,
          LicenseServiceClient.GetGoogleSubscriptionDetailsAsync, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        session = RequireGoogleAccount(expectedAccount, LicenseServiceClient.LoadConfiguration());
        PersistGoogleSubscriptionCache(expectedAccount, session, details);
        return details;
      } finally { AccountGate.Release(); }
    }

    /// <summary>Reads the Google subscription display, allowing the China mirror after a transient failure.</summary>
    internal static async Task<LicenseServiceClient.GoogleSubscriptionDetails> GetGoogleSubscriptionDisplayDetailsAsync(
      AccountStatus expectedAccount, CancellationToken token) {
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        var configuration = LicenseServiceClient.LoadConfiguration();
        var session = RequireGoogleAccount(expectedAccount, configuration);
        var chinaEndpoint = configuration.ChinaApiUrl;
        var mirrorTicket = ReadGoogleSubscriptionMirrorTicket(session, chinaEndpoint);
        LicenseServiceClient.GoogleSubscriptionMirrorView refreshedTicket = null;
        var details = await ReadGoogleSubscriptionWithRetryAsync(expectedAccount, configuration, session,
          async (config, sessionToken, cancellation) => {
            if (mirrorTicket == null && !string.IsNullOrEmpty(config.ChinaApiUrl)) {
              refreshedTicket = await LicenseServiceClient.GetGoogleSubscriptionViewWithMirrorAsync(config, sessionToken,
                cancellation).ConfigureAwait(false);
              if (refreshedTicket != null) return refreshedTicket.Details;
            }
            var result = await LicenseServiceClient.GetGoogleSubscriptionDetailsAsync(config, sessionToken,
              cancellation).ConfigureAwait(false);
            if (mirrorTicket != null && result?.SubscriptionExpiresAt.HasValue != true)
              throw new LicenseServiceClient.AccountServiceUnavailableException();
            return result;
          }, token, mirrorTicket == null ? null :
          new Func<LicenseClientConfiguration, CancellationToken, Task<LicenseServiceClient.GoogleSubscriptionDetails>>(
            async (config, cancellation) => {
              if (config.ChinaApiUrl != chinaEndpoint) throw new LicenseServiceClient.AccountServiceUnavailableException();
              var expiry = await LicenseServiceClient.ReadChinaGoogleSubscriptionExpiryAsync(config, mirrorTicket, cancellation).ConfigureAwait(false);
              return new LicenseServiceClient.GoogleSubscriptionDetails(expiry.ExpiresAt, expiry.CheckedAt);
            })).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var currentConfiguration = LicenseServiceClient.LoadConfiguration();
        session = RequireGoogleAccount(expectedAccount, currentConfiguration);
        if (details.MirrorCheckedAt > 0) {
          if (currentConfiguration.ChinaApiUrl != chinaEndpoint) throw new LicenseServiceClient.AccountServiceUnavailableException();
        } else {
          PersistGoogleSubscriptionCache(expectedAccount, session, details);
          if (refreshedTicket?.MirrorTicket != null && currentConfiguration.ChinaApiUrl == chinaEndpoint)
            PersistGoogleSubscriptionMirrorTicket(session, chinaEndpoint, refreshedTicket.MirrorTicket, refreshedTicket.MirrorTicketExpiresAt);
        }
        return details;
      } finally { AccountGate.Release(); }
    }

    /// <summary>Reconciles a browser management action during the Host lifetime, independently of its window.</summary>
    internal static Task<bool> WatchGoogleSubscriptionManagementAsync(AccountStatus expectedAccount,
      LicenseServiceClient.GoogleSubscriptionDetails before) {
      lock (GoogleManagementGate) {
        if (Lifetime.IsCancellationRequested) return Task.FromResult(false);
        if (googleManagementCancellation?.IsCancellationRequested == false &&
            expectedAccount.MatchesAccount(googleManagementAccount)) return googleManagementWatch;
        var previous = googleManagementWatch;
        googleManagementCancellation?.Cancel();
        var watch = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token);
        watch.CancelAfter(TimeSpan.FromMinutes(10));
        googleManagementCancellation = watch;
        googleManagementAccount = expectedAccount;
        googleManagementWatch = Task.Run(async () => {
          try {
            if (previous != null) await previous.ConfigureAwait(false);
            return await ReconcileGoogleSubscriptionManagementAsync(expectedAccount, before, watch.Token).ConfigureAwait(false);
          }
          finally {
            lock (GoogleManagementGate) {
              if (ReferenceEquals(googleManagementCancellation, watch)) {
                googleManagementCancellation = null;
                googleManagementAccount = null;
              }
              watch.Dispose();
            }
          }
        });
        return googleManagementWatch;
      }
    }

    /// <summary>Lets in-flight account or receipt work settle before Core shuts down.</summary>
    private static void WaitForGoogleManagementWatch() {
      Task watch;
      lock (GoogleManagementGate) { watch = googleManagementWatch; }
      watch?.GetAwaiter().GetResult();
    }

    /// <summary>Waits for durable billing changes and then reconciles the current device grant through its signed chain.</summary>
    private static async Task<bool> ReconcileGoogleSubscriptionManagementAsync(AccountStatus expectedAccount,
      LicenseServiceClient.GoogleSubscriptionDetails before, CancellationToken token) {
      string restoreGrantIdentity = null;
      try {
        while (true) {
          await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
          try {
            await AccountGate.WaitAsync(token).ConfigureAwait(false);
            try {
              var configuration = LicenseServiceClient.LoadConfiguration();
              var session = RequireGoogleAccount(expectedAccount, configuration);
              var current = await LicenseServiceClient.GetGoogleSubscriptionDetailsAsync(configuration, session.Token, token)
                .ConfigureAwait(false);
              token.ThrowIfCancellationRequested();
              RequireGoogleAccount(expectedAccount, LicenseServiceClient.LoadConfiguration());
              var expiryChanged = current.SubscriptionExpiresAt.HasValue && before.SubscriptionExpiresAt.HasValue &&
                current.SubscriptionExpiresAt != before.SubscriptionExpiresAt;
              var refundChanged = before.RefundUntil >= DateTimeOffset.UtcNow.ToUnixTimeSeconds() &&
                current.RefundUntil != before.RefundUntil;
              if (restoreGrantIdentity == null && !expiryChanged && !refundChanged && current.RenewalOff == before.RenewalOff &&
                  current.TrialUntil == before.TrialUntil) continue;
              await NetworkGate.WaitAsync(token).ConfigureAwait(false);
              try {
                RequireGoogleAccount(expectedAccount, LicenseServiceClient.LoadConfiguration());
                var grant = ReadTransport().Sessions.OrderBy(value => value.Region != LicenseRegion.Global).FirstOrDefault(value =>
                  !LicenseTransportCodec.IsMissingKey(value.Key) &&
                  LicenseTransportCodec.ReadReceipt(value.Receipt, value.Key, value.Region,
                    configuration.GetPublicKeys(value.Region)).RegisteredRegion == LicenseRegion.Global);
                var outcome = grant == null ? (RegionOutcome?)null :
                  await VerifyRegionAsync(grant.Region, token, requireSignedOutcome: true).ConfigureAwait(false);
                if (outcome == RegionOutcome.ServiceFailure) continue;
                token.ThrowIfCancellationRequested();
                RequireGoogleAccount(expectedAccount, LicenseServiceClient.LoadConfiguration());
                if (current.SubscriptionExpiresAt.HasValue && session.HasSubscription != (current.SubscriptionExpiresAt.Value > 0)) {
                  session.HasSubscription = current.SubscriptionExpiresAt.Value > 0;
                  WriteAccountSession(session);
                }
                PersistGoogleSubscriptionCache(expectedAccount, session, current);
                var access = Perform(LicenseSessionOperation.Inspect);
                if (!access.HasAuthorization && current.SubscriptionExpiresAt > 0 && outcome == RegionOutcome.Denied) {
                  restoreGrantIdentity = LicenseTransportCodec.ReadReceipt(grant.Receipt, grant.Key, grant.Region,
                    configuration.GetPublicKeys(grant.Region)).GrantIdentity;
                }
                if (access.HasAuthorization || current.SubscriptionExpiresAt is null or 0) restoreGrantIdentity = null;
                if (restoreGrantIdentity == null) {
                  StartupNavigation.UpdateSubscriptionOffer(access);
                  return true;
                }
              } finally { NetworkGate.Release(); }
            } finally { AccountGate.Release(); }
            var restored = await RestoreAccountSubscriptionAsync(token, expectedAccount, expectedGrantIdentity: restoreGrantIdentity)
              .ConfigureAwait(false);
            if (restored == null) continue;
            if (expectedAccount.MatchesAccount(ReadAccountStatus())) StartupNavigation.UpdateSubscriptionOffer(restored);
            return true;
          } catch (Exception error) when (IsServiceFailure(error, token) ||
              error is LicenseServiceClient.AccountServiceUnavailableException || IsInvalidResponse(error)) { }
        }
      } catch (OperationCanceledException) when (token.IsCancellationRequested) {
        return false;
      } catch (LicenseServiceClient.AccountSessionEndedException) {
        return false;
      } catch (LicenseServiceClient.SubscriptionRestoreStaleException) {
        return false;
      } catch (Exception error) {
        Log.ErrorOnlyLog("Google subscription reconciliation failed (" + error.GetType().Name + ").");
        return false;
      }
    }

    /// <summary>Reads refund availability only while the captured Google session is still current.</summary>
    internal static async Task<long> GetGoogleRefundDeadlineAsync(
      AccountStatus expectedAccount, CancellationToken token) {
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        var configuration = LicenseServiceClient.LoadConfiguration();
        var session = RequireGoogleAccount(expectedAccount, configuration);
        var deadline = await LicenseServiceClient.GetGoogleRefundDeadlineAsync(configuration, session.Token, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        RequireGoogleAccount(expectedAccount, LicenseServiceClient.LoadConfiguration());
        return deadline;
      } finally { AccountGate.Release(); }
    }

    /// <summary>Binds refund reads and submissions to the exact WeChat session shown at confirmation.</summary>
    internal static async Task<LicenseServiceClient.WeChatRefundStatus> GetWeChatRefundAsync(AccountStatus expectedAccount,
      string orderNumber, CancellationToken token) {
      if (orderNumber != null) token = Lifetime.Token;
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        var configuration = LicenseServiceClient.LoadConfiguration();
        var session = RequireWeChatPaymentAccount(expectedAccount, configuration);
        var result = await LicenseServiceClient.GetWeChatRefundAsync(configuration, session.Token, orderNumber, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        RequireWeChatPaymentAccount(expectedAccount, LicenseServiceClient.LoadConfiguration());
        return result;
      } finally { AccountGate.Release(); }
    }

    /// <summary>Shares one process-owned status and authorization check for the same sign-in and order.</summary>
    internal static Task<(LicenseServiceClient.WeChatRefundStatus Refund, LicenseSessionResponse Access)> MonitorWeChatRefundAsync(
      AccountStatus account, string order, LicenseServiceClient.WeChatRefundStatus status) {
      lock (RefundMonitorGate) {
        if (refundMonitor != null && !refundMonitor.IsCompleted && account.MatchesAccount(monitoredRefundAccount) &&
            monitoredRefundOrder == order) return refundMonitor;
        monitoredRefundAccount = account;
        monitoredRefundOrder = order;
        refundMonitor = Task.Run(() => ReconcileWeChatRefundAsync(account, order, status, Lifetime.Token));
        var started = refundMonitor;
        _ = started.ContinueWith(completed => {
          if (completed.IsFaulted && !(completed.Exception.GetBaseException() is LicenseServiceClient.AccountSessionEndedException))
            Log.log.Warn("WeChatRefundReconciliationUnavailable");
          lock (RefundMonitorGate) {
            if (refundMonitor != completed) return;
            refundMonitor = null;
            monitoredRefundOrder = null;
            monitoredRefundAccount = null;
          }
        }, TaskScheduler.Default);
        return started;
      }
    }

    /// <summary>Polls only the read endpoint and reconciles signed access after confirmation for the original order.</summary>
    private static async Task<(LicenseServiceClient.WeChatRefundStatus Refund, LicenseSessionResponse Access)> ReconcileWeChatRefundAsync(
      AccountStatus account, string order, LicenseServiceClient.WeChatRefundStatus status, CancellationToken token) {
      var delay = 10;
      var uncertainReads = 0;
      while (true) {
        try {
          if (status?.Status == "refunded") {
            await AccountGate.WaitAsync(token).ConfigureAwait(false);
            LicenseSessionResponse access;
            bool hasSubscription;
            try {
              hasSubscription = RequireWeChatPaymentAccount(account, LicenseServiceClient.LoadConfiguration()).HasSubscription;
              access = await RefreshAuthorizationAsync(token, verifyRefund: true).ConfigureAwait(false);
              RequireWeChatPaymentAccount(account, LicenseServiceClient.LoadConfiguration());
            } finally { AccountGate.Release(); }
            if (access.Status != LicenseAccessStatus.Paid && (hasSubscription || access.Status == LicenseAccessStatus.LoginRequired)) {
              var restored = await RestoreAccountSubscriptionAsync(token, account,
                refundOrder: access.Status == LicenseAccessStatus.LoginRequired ? order : null).ConfigureAwait(false);
              access = restored ?? access;
            }
            if (account.MatchesAccount(ReadAccountStatus())) StartupNavigation.UpdateSubscriptionOffer(access);
            return (status, access);
          }
          await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false);
          var observed = await GetWeChatRefundAsync(account, null, token).ConfigureAwait(false);
          if (status == null && (observed.Status == "unavailable" || observed.Status == "eligible" && observed.OrderNumber == order) &&
              ++uncertainReads < 3) continue;
          if (observed.OrderNumber != order || observed.Status == "failed" || observed.Status == "eligible")
            return (observed.OrderNumber == order ? observed : null, null);
          status = observed;
        } catch (Exception error) when (IsServiceFailure(error, token) || error is LicenseServiceClient.AccountServiceUnavailableException) {
          if (status?.Status == "refunded") await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false);
        }
        delay = Math.Min(delay * 2, 60);
      }
    }

    /// <summary>Signs out the captured account and requires remote confirmation for Google.</summary>
    internal static Task<LicenseSessionResponse> LogoutAccountAsync(AccountStatus expectedAccount, CancellationToken token) {
      return LogoutAccountAsync(expectedAccount, token, LicenseServiceClient.LogoutAccountAsync);
    }

    /// <summary>Serializes revocation and local cleanup for the exact captured sign-in.</summary>
    private static async Task<LicenseSessionResponse> LogoutAccountAsync(AccountStatus expectedAccount, CancellationToken token,
      Func<string, LicenseClientConfiguration, string, CancellationToken, Task> revokeSession) {
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        var session = ReadAccountSession(includeExpired: true);
        if (session == null || expectedAccount?.MatchesAccount(session.Status) != true)
          throw new LicenseServiceClient.AccountSessionEndedException();
        var google = session.Provider == "google";
        if (google) {
          var configuration = LicenseServiceClient.LoadConfiguration();
          RequireAccountEndpoint(session, configuration);
          // Only the issuing service can confirm that its session has expired or been revoked.
          try {
            await revokeSession(session.Provider, configuration, session.Token, token).ConfigureAwait(false);
          } catch (LicenseServiceClient.AccountSessionEndedException) { }
        }

        LicenseSessionResponse access;
        // Complete local cleanup after confirmed revocation even if the dialog closes.
        await NetworkGate.WaitAsync(google ? CancellationToken.None : token).ConfigureAwait(false);
        try {
          access = PersistTransport((db, tx, context, transport) => {
            var current = ReadAccountSession(db, tx, includeExpired: true);
            if (expectedAccount.MatchesAccount(current?.Status) != true || current.Endpoint != session.Endpoint)
              throw new LicenseServiceClient.AccountSessionEndedException();
            var cleared = ClearAuthorization(db, tx, context, transport,
              session.Provider == "wechat" ? LicenseRegion.China : LicenseRegion.Global);
            if (SqliteStore.ReadProtectedBlob(db, tx, LastLoginProviderKey) == null)
              SqliteStore.WriteProtectedBlob(db, tx, LastLoginProviderKey, ProtectLoginProvider(session.Provider));
            InvalidateGoogleSubscriptionCache(db, tx);
            InvalidateGoogleSubscriptionMirrorTicket(db, tx);
            SqliteStore.RemoveInternal(db, tx, AccountStoreKey);
            return cleared;
          });
        } finally { NetworkGate.Release(); }

        if (!google && session.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds()) {
          try {
            var configuration = LicenseServiceClient.LoadConfiguration();
            RequireAccountEndpoint(session, configuration);
            await revokeSession(session.Provider, configuration, session.Token, token).ConfigureAwait(false);
          } catch (LicenseServiceClient.AccountSessionEndedException) { }
          catch (Exception error) when (error is HttpRequestException || error is OperationCanceledException ||
              error is IOException || error is InvalidOperationException || error is InvalidDataException) {
            Log.ErrorOnlyLog(new InvalidOperationException("Remote account sign-out could not be confirmed."));
          }
        }
        return access;
      } finally { AccountGate.Release(); }
    }

    /// <summary>Bounds automatic recovery through an account-view retry and a same-account grant restore.</summary>
    internal static readonly TimeSpan GoogleRecoveryTimeout = TimeSpan.FromSeconds(32);

    /// <summary>Reconciles device access from the same Google account's current entitlement.</summary>
    internal static Task<LicenseSessionResponse> ReconcileGoogleAuthorizationAsync(
      AccountStatus expectedAccount, CancellationToken token) {
      if (expectedAccount?.Provider != "google") throw new LicenseServiceClient.AccountSessionEndedException();
      lock (GoogleRecoveryGate) {
        if (googleRecovery != null && !googleRecovery.IsCompleted &&
            expectedAccount.MatchesAccount(googleRecoveryAccount)) return googleRecovery;
        googleRecoveryAccount = expectedAccount;
        googleRecovery = ReconcileGoogleAuthorizationAsync(expectedAccount, token,
          LicenseServiceClient.GetGoogleSubscriptionViewAsync,
          (account, endpoint, cancellation) => RestoreAccountSubscriptionAsync(cancellation, account,
            automaticGoogleEndpoint: endpoint));
        var started = googleRecovery;
        _ = started.ContinueWith(_ => {
          lock (GoogleRecoveryGate) {
            if (!ReferenceEquals(googleRecovery, started)) return;
            googleRecovery = null;
            googleRecoveryAccount = null;
          }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return started;
      }
    }

    /// <summary>Starts reconciliation for the saved current Google account without opening its page.</summary>
    internal static Task<LicenseSessionResponse> ReconcileCurrentGoogleAuthorizationAsync(CancellationToken token) {
      return ReconcileCurrentGoogleAuthorizationAsync(token, ReconcileGoogleAuthorizationAsync);
    }

    /// <summary>Allows isolated authorization tests to exercise current-account selection without a live service.</summary>
    private static async Task<LicenseSessionResponse> ReconcileCurrentGoogleAuthorizationAsync(CancellationToken token,
      Func<AccountStatus, CancellationToken, Task<LicenseSessionResponse>> reconcile) {
      var account = await Task.Run(ReadAccountStatus, token).ConfigureAwait(false);
      TraceLicenseRecovery("account google=" + (account?.Provider == "google"));
      return account?.Provider == "google" && reconcile != null ?
        await reconcile(account, token).ConfigureAwait(false) : null;
    }

    /// <summary>Uses injectable account reads and restores to verify recovery without a live service.</summary>
    private static async Task<LicenseSessionResponse> ReconcileGoogleAuthorizationAsync(AccountStatus expectedAccount,
      CancellationToken token,
      Func<LicenseClientConfiguration, string, CancellationToken, Task<LicenseServiceClient.GoogleSubscriptionDetails>> readDetails,
      Func<AccountStatus, string, CancellationToken, Task<LicenseSessionResponse>> restoreActive) {
      if (expectedAccount?.Provider != "google") throw new LicenseServiceClient.AccountSessionEndedException();
      if (readDetails == null) throw new ArgumentNullException(nameof(readDetails));
      if (restoreActive == null) throw new ArgumentNullException(nameof(restoreActive));
      string checkedEndpoint;
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      var stage = "subscription-service";
      try {
        var config = LicenseServiceClient.LoadConfiguration();
        var session = RequireGoogleAccount(expectedAccount, config);
        checkedEndpoint = session.Endpoint;
        var details = await ReadGoogleSubscriptionWithRetryAsync(expectedAccount, config, session, readDetails, token)
          .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var current = RequireGoogleAccount(expectedAccount, LicenseServiceClient.LoadConfiguration());
        if (current.Endpoint != checkedEndpoint) throw new LicenseServiceClient.AccountSessionEndedException();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        TraceLicenseRecovery("service known=" + (details?.SubscriptionExpiresAt.HasValue == true) +
          " active=" + (details?.SubscriptionExpiresAt > now) + " trial=" + (details?.TrialUntil > now));
        if (details == null || !details.SubscriptionExpiresAt.HasValue ||
            details.TrialUntil > now && details.SubscriptionExpiresAt.Value <= now)
          throw new InvalidOperationException("GoogleNoSubscriptionNotConfirmed");

        if (details.SubscriptionExpiresAt.Value <= now) {
          stage = "transport";
          return await ReconcileUnsubscribedGoogleAsync(expectedAccount, checkedEndpoint, token).ConfigureAwait(false);
        }
      } catch (Exception error) {
        TraceLicenseRecovery("failed stage=" + stage + " error=" + error.GetType().Name);
        throw;
      } finally { AccountGate.Release(); }

      try {
        token.ThrowIfCancellationRequested();
        var restored = await restoreActive(expectedAccount, checkedEndpoint, token).ConfigureAwait(false);
        TraceLicenseRecovery("restore status=" + restored?.Status + " authorized=" + restored?.HasAuthorization);
        return restored?.Status == LicenseAccessStatus.Paid && restored.HasAuthorization ? restored : null;
      } catch (Exception error) {
        TraceLicenseRecovery("failed stage=restore error=" + error.GetType().Name);
        throw;
      }
    }

    /// <summary>Clears an authenticated grant-free restriction while the current account gate is held.</summary>
    private static async Task<LicenseSessionResponse> ReconcileUnsubscribedGoogleAsync(AccountStatus expectedAccount,
      string checkedEndpoint, CancellationToken token) {
      await NetworkGate.WaitAsync(token).ConfigureAwait(false);
      try {
        return SqliteStore.ProtectedTransaction((db, tx) => {
          token.ThrowIfCancellationRequested();
          var session = ReadAccountSession(db, tx, includeExpired: false);
          if (session?.Provider != "google" || !expectedAccount.MatchesSession(session.Token) || session.Endpoint != checkedEndpoint)
            throw new LicenseServiceClient.AccountSessionEndedException();
          RequireAccountEndpoint(session, LicenseServiceClient.LoadConfiguration());

          var observedTransport = ReadExistingTransport(db, tx);
          TraceLicenseRecovery("transport sessions=" + observedTransport?.Sessions.Count + " requests=" + observedTransport?.Requests.Count);
          if (observedTransport == null || observedTransport.Sessions.Count != 0 || observedTransport.Requests.Count != 0)
            throw new InvalidOperationException("GoogleNoSubscriptionDeviceGrantUnresolved");

          var context = RecoverContext(db, tx, false, out _, out var transport, recoverStaged: false);
          if (transport.Sessions.Count != 0 || transport.Requests.Count != 0)
            throw new InvalidOperationException("GoogleNoSubscriptionDeviceGrantUnresolved");

          var cleared = CoreClient.LicenseSession(new LicenseSessionRequest {
            Operation = LicenseSessionOperation.ClearUnentitledAuthorization,
            Context = context,
            Region = LicenseRegion.Global
          });
          TraceLicenseRecovery("core status=" + cleared.Status + " authorized=" + cleared.HasAuthorization);
          if (cleared.HasAuthorization ||
              (cleared.Status != LicenseAccessStatus.Free && cleared.Status != LicenseAccessStatus.FreeLimitReached))
            return cleared;

          cleared.Context = WriteTransport(db, tx, cleared.Context,
            new LicenseTransportState { LastClock = HostNow(transport), FirstUseConsent = transport.FirstUseConsent });
          session.HasSubscription = false;
          session.RestoreRecipient = null;
          WriteAccountSession(db, tx, session);
          return cleared;
        });
      } finally { NetworkGate.Release(); }
    }

    /// <summary>Retries this read once after a transient failure, using the same current account and endpoint.</summary>
    private static async Task<LicenseServiceClient.GoogleSubscriptionDetails> ReadGoogleSubscriptionWithRetryAsync(
      AccountStatus expectedAccount, LicenseClientConfiguration configuration, AccountSession session,
      Func<LicenseClientConfiguration, string, CancellationToken,
      Task<LicenseServiceClient.GoogleSubscriptionDetails>> readDetails, CancellationToken token,
      Func<LicenseClientConfiguration, CancellationToken, Task<LicenseServiceClient.GoogleSubscriptionDetails>> readMirror = null) {
      try {
        return await readDetails(configuration, session.Token, token).ConfigureAwait(false);
      } catch (Exception error) when (IsTransientGoogleSubscriptionRead(error, token)) {
        await Task.Delay(250, token).ConfigureAwait(false);
        configuration = LicenseServiceClient.LoadConfiguration();
        var current = RequireGoogleAccount(expectedAccount, configuration);
        if (current.Endpoint != session.Endpoint) throw new LicenseServiceClient.AccountSessionEndedException();
        if (readMirror == null) return await readDetails(configuration, current.Token, token).ConfigureAwait(false);
        return await RaceGoogleSubscriptionReadsAsync(
          cancellation => readDetails(configuration, current.Token, cancellation),
          cancellation => readMirror(configuration, cancellation), token).ConfigureAwait(false);
      }
    }

    /// <summary>Returns the first valid regional display result and cancels the outstanding read.</summary>
    private static async Task<LicenseServiceClient.GoogleSubscriptionDetails> RaceGoogleSubscriptionReadsAsync(
      Func<CancellationToken, Task<LicenseServiceClient.GoogleSubscriptionDetails>> readGlobal,
      Func<CancellationToken, Task<LicenseServiceClient.GoogleSubscriptionDetails>> readChina, CancellationToken token) {
      using (var retry = CancellationTokenSource.CreateLinkedTokenSource(token)) {
        var global = readGlobal(retry.Token);
        var china = readChina(retry.Token);
        try {
          var first = await Task.WhenAny(global, china).ConfigureAwait(false);
          if (first == global || global.IsCompleted) {
            try { return await global.ConfigureAwait(false); }
            catch (Exception error) when (IsTransientGoogleSubscriptionRead(error, token)) {
              return await china.ConfigureAwait(false);
            }
          }
          try { return await china.ConfigureAwait(false); }
          catch (Exception) when (!token.IsCancellationRequested) { return await global.ConfigureAwait(false); }
        } finally {
          retry.Cancel();
          ObserveSubscriptionReadFailure(global);
          ObserveSubscriptionReadFailure(china);
        }
      }
    }

    /// <summary>Retries transport and temporary service failures while the caller still wants the result.</summary>
    private static bool IsTransientGoogleSubscriptionRead(Exception error, CancellationToken token) {
      return IsServiceFailure(error, token) ||
        !token.IsCancellationRequested && error is LicenseServiceClient.AccountServiceUnavailableException;
    }

    /// <summary>Observes failures from a canceled or superseded regional read.</summary>
    private static void ObserveSubscriptionReadFailure(Task read) {
      _ = read.ContinueWith(completed => { _ = completed.Exception; }, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Records bounded recovery decisions without storing account identifiers or credentials.</summary>
    internal static void TraceLicenseRecovery(string decision) {
      Log.ErrorOnlyLog("[license-recovery] " + decision);
    }

    /// <summary>Restores a signed grant, binding background renewal to the previous authorization and retries to their recipient.</summary>
    internal static async Task<LicenseSessionResponse> RestoreAccountSubscriptionAsync(CancellationToken token, AccountStatus expectedAccount = null,
      string expiredAuthId = null, string refundOrder = null, string expectedGrantIdentity = null,
      string automaticGoogleEndpoint = null) {
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        await NetworkGate.WaitAsync(token).ConfigureAwait(false);
        try {
          var session = ReadAccountSession() ?? throw new LicenseServiceClient.AccountSessionEndedException();
          if (expectedAccount != null && !expectedAccount.MatchesSession(session.Token))
            throw new LicenseServiceClient.AccountSessionEndedException();
          var configuration = LicenseServiceClient.LoadConfiguration();
          RequireAccountEndpoint(session, configuration);
          var region = session.Provider == "wechat" ? LicenseRegion.China : LicenseRegion.Global;
          if (automaticGoogleEndpoint != null) {
            if (session.Provider != "google" || session.Endpoint != automaticGoogleEndpoint)
              throw new LicenseServiceClient.AccountSessionEndedException();
            var observed = SqliteStore.ProtectedTransaction((db, tx) => ReadExistingTransport(db, tx));
            TraceLicenseRecovery("restore transport sessions=" + observed?.Sessions.Count + " requests=" + observed?.Requests.Count);
            if (observed == null || observed.Sessions.Count != 0 || observed.Requests.Any(value => value.Kind != 1 ||
                value.Region != region || value.Key.Modulus != session.RestoreRecipient || value.StagedReceipt != null ||
                LicenseTransportCodec.IsMissingKey(value.Key))) return null;
          }
          var transport = ReadTransport();
          if (expectedGrantIdentity != null && (transport.Sessions.Count != 0 ||
              transport.Requests.Any(value => value.Kind != 1 || value.Region != region ||
                value.Key.Modulus != session.RestoreRecipient || value.StagedReceipt != null)))
            throw new LicenseServiceClient.SubscriptionRestoreStaleException();
          if (expiredAuthId != null) {
            var now = HostNow(transport);
            var found = false;
            foreach (var saved in transport.Sessions) {
              if (LicenseTransportCodec.IsMissingKey(saved.Key)) return null;
              var receipt = LicenseTransportCodec.ReadReceipt(saved.Receipt, saved.Key, saved.Region, configuration.GetPublicKeys(saved.Region));
              if (receipt.ServerTime + Math.Max(0, now - saved.VerifiedAt) <= receipt.SubscriptionExpiresAt + 7 * 86400) return null;
              found |= saved.Region == region && receipt.RegisteredRegion == region && receipt.AuthId == expiredAuthId;
            }
            if (!found || transport.Requests.Any(value => value.Kind != 1 || value.Region != region ||
                value.Key.Modulus != session.RestoreRecipient || value.StagedReceipt != null)) return null;
          }
          if (session.RestoreRecipient != null && transport.Sessions.Any(value =>
              value.Region == region && value.Key.Modulus == session.RestoreRecipient)) {
            session.RestoreRecipient = null;
            session.HasSubscription = true;
            WriteAccountSession(session);
            return Perform(LicenseSessionOperation.Inspect);
          }
          var pending = transport.Requests.SingleOrDefault(value => value.Region == region && value.Kind == 1 &&
            value.Key.Modulus == session.RestoreRecipient && !LicenseTransportCodec.IsMissingKey(value.Key));
          if (pending == null) {
            Perform(LicenseSessionOperation.BeginLogin, region);
            pending = ReadTransport().Requests.Single(value => value.Region == region && value.Kind == 1);
            session.RestoreRecipient = pending.Key.Modulus;
            WriteAccountSession(session);
          }

          try {
            int receiptKind;
            using (var response = await LicenseServiceClient.RestoreAccountSubscriptionAsync(session.Provider, configuration,
              session.Token, pending.Key.Modulus, token, expiredAuthId, refundOrder).ConfigureAwait(false)) {
              token.ThrowIfCancellationRequested();
              RequireAccountEndpoint(session, LicenseServiceClient.LoadConfiguration());
              if (response.ContentType == "application/json") {
                RejectResponse(region, pending.Key.Modulus);
                session.HasSubscription = false;
                session.RestoreRecipient = null;
                WriteAccountSession(session);
                return null;
              }
              var staged = StageAuthenticatedResponse(region, response, out receiptKind, token: token,
                restoreRecipient: pending.Key.Modulus, allowRefundFreeReceipt: refundOrder != null,
                expectedGrantIdentity: expectedGrantIdentity);
              if (staged.Status != LicenseAccessStatus.Pending) throw new InvalidDataException("LicenseServiceInvalidResponse");
            }
            var committed = Perform(LicenseSessionOperation.CommitPending, region);
            var paid = receiptKind == 1 && committed.Status == LicenseAccessStatus.Paid;
            var free = refundOrder != null && receiptKind == 5 &&
              (committed.Status == LicenseAccessStatus.Free || committed.Status == LicenseAccessStatus.FreeLimitReached);
            if (!committed.PendingCommitted || !(paid || free))
              throw new InvalidDataException("LicenseServiceInvalidResponse");
            session.HasSubscription = paid;
            session.RestoreRecipient = null;
            WriteAccountSession(session);
            return committed;
          } catch (LicenseServiceClient.AccountSessionEndedException) {
            RejectResponse(region, pending.Key.Modulus);
            RememberLegacyLoginProvider(session.Provider);
            SqliteStore.ProtectedTransaction((db, tx) => {
              InvalidateGoogleSubscriptionCache(db, tx);
              InvalidateGoogleSubscriptionMirrorTicket(db, tx);
              return true;
            });
            SqliteStore.Remove(AccountStoreKey);
            throw;
          } catch (LicenseServiceClient.SilentRestoreUnavailableException) {
            RejectResponse(region, pending.Key.Modulus);
            session.RestoreRecipient = null;
            WriteAccountSession(session);
            throw;
          } catch (LicenseServiceClient.SubscriptionRestoreStaleException) {
            RejectResponse(region, pending.Key.Modulus);
            session.RestoreRecipient = null;
            WriteAccountSession(session);
            throw;
          }
        } finally { NetworkGate.Release(); }
      } finally { AccountGate.Release(); }
    }

    /// <summary>Preserves the provider of a validated legacy session before its credential is retired.</summary>
    private static void RememberLegacyLoginProvider(string provider) {
      if (provider == null) return;
      SqliteStore.ProtectedTransaction((db, tx) => {
        if (SqliteStore.ReadProtectedBlob(db, tx, LastLoginProviderKey) == null)
          SqliteStore.WriteProtectedBlob(db, tx, LastLoginProviderKey, ProtectLoginProvider(provider));
        return true;
      });
    }

    /// <summary>Protects the provider name using its own current-user domain.</summary>
    private static byte[] ProtectLoginProvider(string provider) {
      return ProtectedData.Protect(Encoding.UTF8.GetBytes(provider), LastLoginProviderEntropy, DataProtectionScope.CurrentUser);
    }

    /// <summary>Binds a session to the HTTPS base address captured when login began.</summary>
    private static string AccountEndpoint(LicenseClientConfiguration configuration, string provider) {
      var address = provider == "wechat" ? configuration.ChinaApiUrl : provider == "google" ? configuration.GlobalApiUrl :
        throw new ArgumentException("Invalid account provider.", nameof(provider));
      return address.Length == 0 ? "" : new Uri(address).AbsoluteUri.TrimEnd('/');
    }

    /// <summary>Prevents a settings change from redirecting an in-flight account credential or its response.</summary>
    private static void RequireAccountEndpoint(AccountSession session, LicenseClientConfiguration configuration) {
      if (session.Endpoint.Length == 0 || session.Endpoint != AccountEndpoint(configuration, session.Provider))
        throw new InvalidOperationException("LicenseLoginUnavailable");
    }

    /// <summary>Checks the current Google credential against the expected local sign-in and endpoint.</summary>
    private static AccountSession RequireGoogleAccount(AccountStatus expectedAccount, LicenseClientConfiguration configuration) {
      var session = ReadAccountSession();
      if (session?.Provider != "google" || expectedAccount?.Provider != "google" || !expectedAccount.MatchesSession(session.Token))
        throw new LicenseServiceClient.AccountSessionEndedException();
      RequireAccountEndpoint(session, configuration);
      return session;
    }

    /// <summary>Opens the current-user account record and ignores expired credentials.</summary>
    private static AccountSession ReadAccountSession(bool includeExpired = false) {
      return SqliteStore.ProtectedTransaction((db, tx) => ReadAccountSession(db, tx, includeExpired));
    }

    /// <summary>Reads the protected credential within the transaction that owns the account action.</summary>
    private static AccountSession ReadAccountSession(SQLiteConnection db, SQLiteTransaction tx, bool includeExpired) {
      var cipher = SqliteStore.ReadProtectedBlob(db, tx, AccountStoreKey);
      if (cipher == null) return null;
      if (cipher.Length > 4096) throw new InvalidDataException("AccountSessionUnavailable");
      var plain = ProtectedData.Unprotect(cipher, AccountEntropy, DataProtectionScope.CurrentUser);
      try {
        var body = LicenseServiceClient.ParseJson(new UTF8Encoding(false, true).GetString(plain));
        if (body.Count != 6 || body["provider"]?.Type != JTokenType.String || body["endpoint"]?.Type != JTokenType.String ||
            body["token"]?.Type != JTokenType.String || body["expiresAt"]?.Type != JTokenType.Integer ||
            body["hasSubscription"]?.Type != JTokenType.Boolean ||
            body["restoreRecipient"]?.Type != JTokenType.String && body["restoreRecipient"]?.Type != JTokenType.Null)
          throw new InvalidDataException("AccountSessionUnavailable");
        var expiresAt = (long)body["expiresAt"];
        var provider = (string)body["provider"];
        var accountToken = (string)body["token"];
        var recipient = (string)body["restoreRecipient"];
        if ((provider != "wechat" && provider != "google") || !LicenseServiceClient.ValidAccountToken(accountToken) ||
            recipient != null && !LicenseVerificationRequest.ValidBase64(recipient, 256, 256))
          throw new InvalidDataException("AccountSessionUnavailable");
        if (!includeExpired && expiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
        return new AccountSession {
          Provider = provider, Endpoint = (string)body["endpoint"], Token = accountToken,
          ExpiresAt = expiresAt, HasSubscription = (bool)body["hasSubscription"], RestoreRecipient = recipient
        };
      } finally { Array.Clear(plain, 0, plain.Length); }
    }

    /// <summary>Commits the account session to a separate current-user-protected record.</summary>
    private static void WriteAccountSession(AccountSession session, bool rememberProvider = false) {
      SqliteStore.ProtectedTransaction((db, tx) => {
        WriteAccountSession(db, tx, session, rememberProvider);
        return true;
      });
    }

    /// <summary>Writes the account session with the transaction that owns its authorization change.</summary>
    private static void WriteAccountSession(SQLiteConnection db, SQLiteTransaction tx,
      AccountSession session, bool rememberProvider = false) {
      var previous = ReadAccountSession(db, tx, includeExpired: true);
      var replaced = previous == null || previous.Provider != session.Provider || previous.Endpoint != session.Endpoint ||
        previous.Token != session.Token;
      if (replaced || previous.HasSubscription != session.HasSubscription)
        InvalidateGoogleSubscriptionCache(db, tx);
      if (replaced) InvalidateGoogleSubscriptionMirrorTicket(db, tx);
      var plain = Encoding.UTF8.GetBytes(new JObject {
        ["provider"] = session.Provider, ["endpoint"] = session.Endpoint, ["token"] = session.Token,
        ["expiresAt"] = session.ExpiresAt, ["hasSubscription"] = session.HasSubscription, ["restoreRecipient"] = session.RestoreRecipient
      }.ToString(Formatting.None));
      try {
        var cipher = ProtectedData.Protect(plain, AccountEntropy, DataProtectionScope.CurrentUser);
        var providerCipher = rememberProvider ? ProtectLoginProvider(session.Provider) : null;
        SqliteStore.WriteProtectedBlob(db, tx, AccountStoreKey, cipher);
        if (providerCipher != null) SqliteStore.WriteProtectedBlob(db, tx, LastLoginProviderKey, providerCipher);
      } finally { Array.Clear(plain, 0, plain.Length); }
    }
  }
}
