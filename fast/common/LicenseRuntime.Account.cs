using System;
using System.Data.SQLite;
using System.Diagnostics;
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
    private const string FreshAccountLoginRequiredKey = "license:account:fresh-login-required:v1";
    private static readonly byte[] AccountEntropy = Encoding.UTF8.GetBytes("Fast.License.Account.Session.v2");
    private static readonly byte[] LastLoginProviderEntropy = Encoding.UTF8.GetBytes("Fast.License.Account.LastProvider.v1");
    private static readonly SemaphoreSlim AccountGate = new SemaphoreSlim(1, 1);
    private static readonly object InteractiveAccountGate = new object();
    private static Task interactiveAccountCheck = Task.CompletedTask;
    private static bool interactiveAccountCheckRequiresAccess;
    private static long interactiveAccountScheduleGeneration;
    private static long nextRoutineAccountCheck;
    private static long nextAccountRetry;
    private static int accountRetryDelay;
    private static long accountGeneration;
    private const int RoutineAccountRenewalSeconds = 7 * 86400;
    private const int AccountAccessRenewalMarginSeconds = 5 * 60;
    private const int NoRoutineAccountCheckSeconds = 5 * 60;
    private const int InitialAccountRetrySeconds = 2 * 60;
    private const int MaximumAccountRetrySeconds = 30 * 60;
    private const string InteractiveAccountMutex = @"Local\FastGoTo.Account.Renew.v2";
    private static readonly object GoogleRecoveryGate = new object();
    private static AccountStatus googleRecoveryAccount;
    private static Task<LicenseSessionResponse> googleRecovery;
    private static readonly object GoogleManagementGate = new object();
    private static Task<bool> googleManagementWatch;
    private static CancellationTokenSource googleManagementCancellation;
    private static AccountStatus googleManagementAccount;
    private static ForegroundStatusPoll googleManagementPoll;
    private static long nextGoogleManagementActivationCheck;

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
      internal string Provider, Endpoint, Token, RestoreRecipient, RefreshToken, DeviceKeyName;
      internal long ExpiresAt, RefreshExpiresAt, LastRenewedAt;
      internal bool HasSubscription, DeviceLogoutPending;
      internal string Identity => RefreshToken ?? Token;
      internal AccountStatus Status => new AccountStatus(Provider, HasSubscription, Identity);
    }

    /// <summary>Reports that a new sign-in is waiting for the previous device sign-out to finish.</summary>
    internal sealed class AccountLogoutPendingException : Exception {
      internal AccountLogoutPendingException(Exception cause = null) : base("Pending device sign-out.", cause) { }
    }

    /// <summary>Runs the regional OAuth flow and saves only an ordinary account session.</summary>
    internal static async Task<AccountStatus> LoginAsync(string provider, Action<Uri> openBrowser, CancellationToken token,
      ForegroundStatusPoll poll = null) {
      poll ??= new ForegroundStatusPoll();
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        await ResumePendingDeviceLogoutAsync(token, LicenseServiceClient.LogoutDeviceAccountAsync).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var configuration = LicenseServiceClient.LoadConfiguration();
        var endpoint = AccountEndpoint(configuration, provider);
        using var deviceKey = TryCreateAccountDeviceKey();
        var start = await LicenseServiceClient.StartAccountLoginAsync(provider, configuration, token, deviceKey?.Modulus)
          .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        openBrowser(start.AuthorizationUri);
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token)) {
          var remaining = start.ExpiresAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
          deadline.CancelAfter(TimeSpan.FromSeconds(Math.Max(0, Math.Min(600, remaining))));
          try {
            while (DateTimeOffset.UtcNow.ToUnixTimeSeconds() < start.ExpiresAt) {
              await poll.WaitForCheckAsync(deadline.Token).ConfigureAwait(false);
              LicenseServiceClient.AccountLoginSession completed;
              try {
                deadline.Token.ThrowIfCancellationRequested();
                if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= start.ExpiresAt) throw new LoginSessionEndedException();
                completed = await LicenseServiceClient.PollAccountLoginAsync(provider, configuration, start, deadline.Token).ConfigureAwait(false);
              } catch (Exception error) when ((provider == "google" || start.DeviceKeyOffered) && !deadline.IsCancellationRequested &&
                  (error is HttpRequestException || error is OperationCanceledException)) {
                // A poll with the same state and secret can recover the original session.
                continue;
              } finally { poll.CompleteCheck(); }
              if (completed == null) continue;
              token.ThrowIfCancellationRequested();
              var session = new AccountSession {
                Provider = provider, Endpoint = endpoint, Token = completed.SessionToken,
                ExpiresAt = completed.ExpiresAt, HasSubscription = completed.HasSubscription,
                RefreshToken = completed.RefreshToken, RefreshExpiresAt = completed.RefreshExpiresAt,
                DeviceKeyName = completed.RefreshToken == null ? null : deviceKey.Name,
                LastRenewedAt = completed.RefreshToken == null ? 0 : DateTimeOffset.UtcNow.ToUnixTimeSeconds()
              };
              RequireAccountEndpoint(session, LicenseServiceClient.LoadConfiguration());
              if (session.DeviceKeyName != null) deviceKey.Keep();
              var previous = SqliteStore.ProtectedTransaction((db, tx) => {
                var saved = ReadAccountSession(db, tx, includeExpired: true);
                if (HasRetryableDeviceLogout(saved)) throw new AccountLogoutPendingException();
                if (saved?.DeviceLogoutPending == true)
                  Log.log.Warn("Previous account device key missing. Remote logout was not confirmed.");
                WriteAccountSession(db, tx, session, rememberProvider: true);
                SqliteStore.RemoveInternal(db, tx, FreshAccountLoginRequiredKey);
                return saved;
              });
              Interlocked.Increment(ref accountGeneration);
              AccountDeviceKey.Delete(previous?.DeviceKeyName);
              return session.Status;
            }
          } catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested) {
            throw new LoginSessionEndedException();
          }
        }
        throw new LoginSessionEndedException();
      } finally {
        AccountGate.Release();
        poll.Finish();
      }
    }

    /// <summary>Reads the current local account without sending a credential or changing authorization.</summary>
    internal static AccountStatus ReadAccountStatus() {
      var session = SqliteStore.ProtectedTransaction((db, tx) => {
        var saved = ReadAccountSession(db, tx, includeExpired: true);
        return saved?.DeviceLogoutPending != true && RequiresFreshAccountLogin(db, tx) ? null : saved;
      });
      var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
      if (session?.DeviceLogoutPending == true && !HasRetryableDeviceLogout(session)) return null;
      if (session != null && !session.DeviceLogoutPending &&
          (session.RefreshToken == null ? session.ExpiresAt : session.RefreshExpiresAt) <= now) return null;
      return session != null && session.Endpoint == AccountEndpoint(LicenseServiceClient.LoadConfiguration(), session.Provider)
        ? session.Status : null;
    }

    /// <summary>Recognizes absent or expired account credentials without treating unreadable state as a logout.</summary>
    private static bool IsAccountMissingForGrantCheck(SQLiteConnection db, SQLiteTransaction tx) {
      try {
        var session = ReadAccountSession(db, tx, includeExpired: true);
        return session == null || !session.DeviceLogoutPending &&
          (session.RefreshToken == null ? session.ExpiresAt : session.RefreshExpiresAt) <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
      } catch (Exception error) when (error is CryptographicException || error is InvalidDataException ||
          error is JsonException || error is DecoderFallbackException) {
        return false;
      }
    }

    /// <summary>Preserves the retry while the original device key still exists.</summary>
    private static bool HasRetryableDeviceLogout(AccountSession session) {
      return session?.DeviceLogoutPending == true && !AccountDeviceKey.IsMissing(session.DeviceKeyName);
    }

    /// <summary>Queues an account-only admission check after foreground input without blocking the input thread.</summary>
    internal static void NoteInteractiveAccountUse() {
      lock (InteractiveAccountGate) QueueInteractiveAccountCheck(requiresAccess: false);
    }

    /// <summary>Joins an existing check and obtains short-lived access when a foreground account action needs it.</summary>
    internal static async Task AwaitInteractiveAccountUseAsync() {
      Task pending;
      bool joinedRoutine;
      long generation;
      lock (InteractiveAccountGate) {
        generation = Interlocked.Read(ref accountGeneration);
        joinedRoutine = !interactiveAccountCheck.IsCompleted && !interactiveAccountCheckRequiresAccess;
        pending = QueueInteractiveAccountCheck(requiresAccess: true);
      }
      await pending.ConfigureAwait(false);
      if (!joinedRoutine) return;
      lock (InteractiveAccountGate) {
        if (generation != Interlocked.Read(ref accountGeneration)) return;
        pending = QueueInteractiveAccountCheck(requiresAccess: true);
      }
      await pending.ConfigureAwait(false);
    }

    /// <summary>Coalesces foreground work and bounds retries through an outage for both callers.</summary>
    private static Task QueueInteractiveAccountCheck(bool requiresAccess) {
      if (!interactiveAccountCheck.IsCompleted) return interactiveAccountCheck;
      if (Lifetime.IsCancellationRequested) return Task.CompletedTask;
      var generation = Interlocked.Read(ref accountGeneration);
      if (interactiveAccountScheduleGeneration != generation) {
        interactiveAccountScheduleGeneration = generation;
        nextRoutineAccountCheck = nextAccountRetry = accountRetryDelay = 0;
      }
      var now = Stopwatch.GetTimestamp();
      if (now < nextAccountRetry || !requiresAccess && now < nextRoutineAccountCheck) return Task.CompletedTask;
      interactiveAccountCheckRequiresAccess = requiresAccess;
      return interactiveAccountCheck = Task.Run(() =>
        RunInteractiveAccountCheck(generation, requiresAccess, LicenseServiceClient.RenewDeviceAccountAsync));
    }

    /// <summary>Serializes renewal with other Windows processes while keeping SQLite and HTTPS off the input thread.</summary>
    private static void RunInteractiveAccountCheck(long generation, bool requiresAccess,
      Func<string, LicenseClientConfiguration, string, string, CancellationToken, Task<LicenseServiceClient.AccountLoginSession>> renew,
      AccountStatus afterGrantDenial = null) {
      try {
        using (var guard = new Mutex(false, InteractiveAccountMutex)) {
          bool acquired;
          try { acquired = guard.WaitOne(requiresAccess ? TimeSpan.FromSeconds(3) : TimeSpan.Zero); }
          catch (AbandonedMutexException) { acquired = true; }
          try {
            var delay = acquired
              ? RenewInteractiveAccountAsync(Lifetime.Token, renew, generation, requiresAccess, afterGrantDenial).GetAwaiter().GetResult()
              : 60;
            lock (InteractiveAccountGate) {
              nextRoutineAccountCheck = Stopwatch.GetTimestamp() + delay * Stopwatch.Frequency;
              nextAccountRetry = accountRetryDelay = 0;
            }
          } finally { if (acquired) guard.ReleaseMutex(); }
        }
      } catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
      catch (Exception error) {
        lock (InteractiveAccountGate) {
          accountRetryDelay = accountRetryDelay == 0 ? InitialAccountRetrySeconds :
            Math.Min(accountRetryDelay * 2, MaximumAccountRetrySeconds);
          nextAccountRetry = Stopwatch.GetTimestamp() + accountRetryDelay * Stopwatch.Frequency;
        }
        try { Log.ErrorOnlyLog("Interactive account check unavailable: " + error.GetType().Name); } catch { }
      }
    }

    /// <summary>Joins the final account persistence operation before Host shutdown.</summary>
    private static void WaitForInteractiveAccountCheck() {
      Task pending;
      lock (InteractiveAccountGate) pending = interactiveAccountCheck;
      pending.GetAwaiter().GetResult();
    }

    /// <summary>Starts login with ordinary provider authentication when the software key store is unavailable.</summary>
    private static AccountDeviceKey TryCreateAccountDeviceKey() {
      try { return AccountDeviceKey.Create(); }
      catch (Exception error) when (error is CryptographicException || error is PlatformNotSupportedException ||
          error is UnauthorizedAccessException) {
        Log.log.Warn("AccountDeviceSigningUnavailable");
        return null;
      }
    }

    /// <summary>Renews only this exact device account and leaves signed Core authorization untouched.</summary>
    private static async Task<long> RenewInteractiveAccountAsync(CancellationToken token,
      Func<string, LicenseClientConfiguration, string, string, CancellationToken, Task<LicenseServiceClient.AccountLoginSession>> renew,
      long generation, bool requiresAccess, AccountStatus afterGrantDenial = null) {
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        if (generation != Interlocked.Read(ref accountGeneration)) return NoRoutineAccountCheckSeconds;
        var session = SqliteStore.ProtectedTransaction((db, tx) =>
          RequiresFreshAccountLogin(db, tx) ? null : ReadAccountSession(db, tx, includeExpired: true));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (session == null || session.DeviceLogoutPending ||
            afterGrantDenial != null && !afterGrantDenial.MatchesAccount(session.Status))
          return NoRoutineAccountCheckSeconds;
        var renewable = session.RefreshToken != null;
        if (renewable ? session.RefreshExpiresAt <= now : afterGrantDenial == null || session.ExpiresAt <= now)
          return NoRoutineAccountCheckSeconds;
        var routineDelay = Math.Min(RoutineAccountRenewalSeconds, Math.Max(0, session.LastRenewedAt + RoutineAccountRenewalSeconds - now));
        if (afterGrantDenial == null && (requiresAccess ? session.ExpiresAt - now > AccountAccessRenewalMarginSeconds : routineDelay > 0))
          return routineDelay;
        var configuration = LicenseServiceClient.LoadConfiguration();
        RequireAccountEndpoint(session, configuration);
        LicenseServiceClient.AccountLoginSession refreshed;
        var confirmedSessionDenial = false;
        try {
          if (!renewable) {
            await LicenseServiceClient.GetGoogleSubscriptionDetailsAsync(configuration, session.Token, token).ConfigureAwait(false);
            return NoRoutineAccountCheckSeconds;
          }
          refreshed = await renew(session.Provider, configuration, session.RefreshToken, session.DeviceKeyName, token)
            .ConfigureAwait(false);
        } catch (Exception error) when (error is LicenseServiceClient.AccountSessionEndedException ||
            error is AccountDeviceKey.UnavailableException) {
          confirmedSessionDenial = error is LicenseServiceClient.AccountSessionEndedException;
          refreshed = null;
        }
        // Once the response may have rotated credentials, finish the local comparison and write even on shutdown.
        RequireAccountEndpoint(session, LicenseServiceClient.LoadConfiguration());
        var retired = SqliteStore.ProtectedTransaction((db, tx) => {
          var current = ReadAccountSession(db, tx, includeExpired: true);
          if (session.Status.MatchesAccount(current?.Status) != true || current.Endpoint != session.Endpoint ||
              current.Token != session.Token || current.DeviceLogoutPending || RequiresFreshAccountLogin(db, tx)) return false;
          if (refreshed == null) {
            InvalidateGoogleSubscriptionCache(db, tx);
            InvalidateGoogleSubscriptionMirrorTicket(db, tx);
            SqliteStore.RemoveInternal(db, tx, AccountStoreKey);
            if (afterGrantDenial != null && confirmedSessionDenial)
              SqliteStore.WriteProtectedBlob(db, tx, FreshAccountLoginRequiredKey, new byte[] { 1 });
            return true;
          }
          current.Token = refreshed.SessionToken;
          current.ExpiresAt = refreshed.ExpiresAt;
          current.RefreshExpiresAt = refreshed.RefreshExpiresAt;
          current.LastRenewedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
          WriteAccountSession(db, tx, current, rotateToken: true);
          return false;
        });
        if (retired) {
          Interlocked.Increment(ref accountGeneration);
          if (renewable) AccountDeviceKey.Delete(session.DeviceKeyName);
          if (confirmedSessionDenial && afterGrantDenial == null) {
            Volatile.Write(ref nextAccountlessGrantCheck, 0);
            _ = CheckDueAsync();
          }
        }
        return refreshed == null ? NoRoutineAccountCheckSeconds : RoutineAccountRenewalSeconds;
      } finally { AccountGate.Release(); }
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
        var poll = new ForegroundStatusPoll(automaticPolling: false);
        googleManagementCancellation = watch;
        googleManagementAccount = expectedAccount;
        googleManagementPoll = poll;
        nextGoogleManagementActivationCheck = 0;
        googleManagementWatch = WatchAsync();
        return googleManagementWatch;

        async Task<bool> WatchAsync() {
          try {
            if (previous != null) await previous.ConfigureAwait(false);
            return await ReconcileGoogleSubscriptionManagementAsync(expectedAccount, before, poll, watch.Token).ConfigureAwait(false);
          }
          finally {
            lock (GoogleManagementGate) {
              if (ReferenceEquals(googleManagementCancellation, watch)) {
                googleManagementCancellation = null;
                googleManagementAccount = null;
                googleManagementPoll = null;
              }
              watch.Dispose();
            }
            poll.Finish();
          }
        }
      }
    }

    /// <summary>Reads the existing browser watch so a reopened dialog can offer its manual check.</summary>
    internal static ForegroundStatusPoll ReadGoogleManagementPoll(AccountStatus expectedAccount) {
      lock (GoogleManagementGate)
        return expectedAccount?.MatchesAccount(googleManagementAccount) == true ? googleManagementPoll : null;
    }

    /// <summary>Checks immediately after returning from the browser, subject to the current watch's cutoff and cooldown.</summary>
    internal static void RequestGoogleManagementActivationCheck(AccountStatus expectedAccount) {
      lock (GoogleManagementGate) {
        var now = Stopwatch.GetTimestamp();
        if (expectedAccount?.MatchesAccount(googleManagementAccount) != true || now < nextGoogleManagementActivationCheck ||
            googleManagementPoll?.RequestAutomaticCheck() != true) return;
        nextGoogleManagementActivationCheck = now + 15 * Stopwatch.Frequency;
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
      LicenseServiceClient.GoogleSubscriptionDetails before, ForegroundStatusPoll poll, CancellationToken token) {
      string restoreGrantIdentity = null;
      try {
        while (true) {
          await poll.WaitForCheckAsync(token).ConfigureAwait(false);
          try {
            token.ThrowIfCancellationRequested();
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
                if (!access.HasAuthorization && current.SubscriptionExpiresAt > 0 &&
                    (outcome == RegionOutcome.Denied || outcome == RegionOutcome.Revoked)) {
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
          finally { poll.CompleteCheck(); }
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

    /// <summary>Delays between successive status reads while the subscription window remains open.</summary>
    private static int NextWeChatRefundDelay(int previousSeconds) {
      switch (previousSeconds) {
        case 0: return 10;
        case 10: return 30;
        case 30: return 60;
        default: return 300;
      }
    }

    /// <summary>Observes the original order while its window is open, then reconciles confirmed signed access.</summary>
    internal static async Task<(LicenseServiceClient.WeChatRefundStatus Refund, LicenseSessionResponse Access)> ReconcileWeChatRefundAsync(
      AccountStatus account, string order, LicenseServiceClient.WeChatRefundStatus status, CancellationToken token) {
      var delay = 0;
      var uncertainReads = 0;
      while (true) {
        token.ThrowIfCancellationRequested();
        delay = NextWeChatRefundDelay(delay);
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
      }
    }

    /// <summary>Signs out the captured account after the issuing service confirms revocation.</summary>
    internal static Task<LicenseSessionResponse> LogoutAccountAsync(AccountStatus expectedAccount, CancellationToken token) {
      return LogoutAccountAsync(expectedAccount, token, LicenseServiceClient.LogoutAccountAsync);
    }

    /// <summary>Serializes revocation and local cleanup for the exact captured sign-in.</summary>
    private static async Task<LicenseSessionResponse> LogoutAccountAsync(AccountStatus expectedAccount, CancellationToken token,
      Func<string, LicenseClientConfiguration, string, CancellationToken, Task> revokeSession) {
      return await LogoutAccountAsync(expectedAccount, token, revokeSession, LicenseServiceClient.LogoutDeviceAccountAsync)
        .ConfigureAwait(false);
    }

    /// <summary>Retains a pending device logout across response loss, closure and restart.</summary>
    private static async Task<LicenseSessionResponse> LogoutAccountAsync(AccountStatus expectedAccount, CancellationToken token,
      Func<string, LicenseClientConfiguration, string, CancellationToken, Task> revokeSession,
      Func<string, LicenseClientConfiguration, string, string, CancellationToken, Task> revokeDevice) {
      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try { return await CompleteAccountLogoutAsync(expectedAccount, token, revokeSession, revokeDevice).ConfigureAwait(false); }
      finally { AccountGate.Release(); }
    }

    /// <summary>Resumes a durable sign-out under the account gate before requesting a new login session.</summary>
    private static async Task ResumePendingDeviceLogoutAsync(CancellationToken token,
      Func<string, LicenseClientConfiguration, string, string, CancellationToken, Task> revokeDevice) {
      var session = ReadAccountSession(includeExpired: true);
      if (!HasRetryableDeviceLogout(session)) return;
      try { await CompleteAccountLogoutAsync(session.Status, token, null, revokeDevice).ConfigureAwait(false); }
      catch (Exception error) when (!(error is OperationCanceledException && token.IsCancellationRequested)) {
        throw new AccountLogoutPendingException(error);
      }
    }

    /// <summary>Confirms revocation and commits local cleanup while the caller owns the account gate.</summary>
    private static async Task<LicenseSessionResponse> CompleteAccountLogoutAsync(AccountStatus expectedAccount, CancellationToken token,
      Func<string, LicenseClientConfiguration, string, CancellationToken, Task> revokeSession,
      Func<string, LicenseClientConfiguration, string, string, CancellationToken, Task> revokeDevice) {
      var stage = "read-account";
      try {
        var session = ReadAccountSession(includeExpired: true);
        if (session == null || expectedAccount?.MatchesAccount(session.Status) != true)
          throw new LicenseServiceClient.AccountSessionEndedException();
        var configuration = LicenseServiceClient.LoadConfiguration();
        RequireAccountEndpoint(session, configuration);
        if (session.RefreshToken != null) {
          stage = "save-pending";
          SqliteStore.ProtectedTransaction((db, tx) => {
            var current = ReadAccountSession(db, tx, includeExpired: true);
            if (expectedAccount.MatchesAccount(current?.Status) != true || current.Endpoint != session.Endpoint)
              throw new LicenseServiceClient.AccountSessionEndedException();
            current.DeviceLogoutPending = true;
            WriteAccountSession(db, tx, current);
            InvalidateGoogleSubscriptionCache(db, tx);
            InvalidateGoogleSubscriptionMirrorTicket(db, tx);
            return true;
          });
          stage = "remote-revoke";
          try {
            await revokeDevice(session.Provider, configuration, session.RefreshToken, session.DeviceKeyName, token)
              .ConfigureAwait(false);
          } catch (LicenseServiceClient.AccountSessionEndedException) { }
        } else {
          // Only the issuing service can confirm that its session has expired or been revoked.
          stage = "remote-revoke";
          try {
            await revokeSession(session.Provider, configuration, session.Token, token).ConfigureAwait(false);
          } catch (LicenseServiceClient.AccountSessionEndedException) { }
        }

        LicenseSessionResponse access;
        stage = "local-cleanup";
        // Complete local cleanup after confirmed revocation even if the dialog closes.
        await NetworkGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try {
          access = PersistTransport((db, tx, context, transport) => {
            var current = ReadAccountSession(db, tx, includeExpired: true);
            if (expectedAccount.MatchesAccount(current?.Status) != true || current.Endpoint != session.Endpoint)
              throw new LicenseServiceClient.AccountSessionEndedException();
            var region = session.Provider == "wechat" ? LicenseRegion.China : LicenseRegion.Global;
            var cleared = RequiresFreshAccountLogin(db, tx)
              ? CoreClient.LicenseSession(new LicenseSessionRequest { Operation = LicenseSessionOperation.Inspect, Context = context, Region = region })
              : ClearAuthorization(db, tx, context, transport, region);
            if (SqliteStore.ReadProtectedBlob(db, tx, LastLoginProviderKey) == null)
              SqliteStore.WriteProtectedBlob(db, tx, LastLoginProviderKey, ProtectLoginProvider(session.Provider));
            InvalidateGoogleSubscriptionCache(db, tx);
            InvalidateGoogleSubscriptionMirrorTicket(db, tx);
            SqliteStore.RemoveInternal(db, tx, AccountStoreKey);
            return cleared;
          });
        } finally { NetworkGate.Release(); }
        Interlocked.Increment(ref accountGeneration);
        AccountDeviceKey.Delete(session.DeviceKeyName);
        return access;
      } catch (Exception error) {
        error.Data["FastGoTo.AccountLogoutStage"] = stage;
        if (!token.IsCancellationRequested || stage == "local-cleanup")
          TraceLicenseRecovery($"account-logout stage={stage} code={error.GetType().Name}");
        throw;
      }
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
          if (session?.Provider != "google" || !expectedAccount.MatchesSession(session.Identity) || session.Endpoint != checkedEndpoint)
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
          if (expectedAccount != null && !expectedAccount.MatchesSession(session.Identity))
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
            if (session.RefreshToken == null) {
              SqliteStore.Remove(AccountStoreKey);
              Interlocked.Increment(ref accountGeneration);
            } else {
              session.RestoreRecipient = null;
              session.ExpiresAt = 0;
              WriteAccountSession(session);
            }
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
      if (session?.Provider != "google" || expectedAccount?.Provider != "google" || !expectedAccount.MatchesSession(session.Identity))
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
      if (!includeExpired && RequiresFreshAccountLogin(db, tx)) return null;
      var cipher = SqliteStore.ReadProtectedBlob(db, tx, AccountStoreKey);
      if (cipher == null) return null;
      if (cipher.Length > 4096) throw new InvalidDataException("AccountSessionUnavailable");
      var plain = ProtectedData.Unprotect(cipher, AccountEntropy, DataProtectionScope.CurrentUser);
      try {
        var body = LicenseServiceClient.ParseJson(new UTF8Encoding(false, true).GetString(plain));
        var renewable = body.Count == 11;
        if (body.Count != 6 && !renewable || renewable && body["deviceLogoutPending"]?.Type != JTokenType.Boolean ||
            body["provider"]?.Type != JTokenType.String || body["endpoint"]?.Type != JTokenType.String ||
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
        var refreshToken = renewable ? (string)body["refreshToken"] : null;
        var keyName = renewable ? (string)body["deviceKeyName"] : null;
        var refreshExpiresAt = 0L;
        var lastRenewedAt = 0L;
        var deviceLogoutPending = renewable && (bool)body["deviceLogoutPending"];
        if (renewable) {
          if (body["refreshToken"]?.Type != JTokenType.String || !LicenseServiceClient.ValidAccountToken(refreshToken) ||
              refreshToken == accountToken || body["deviceKeyName"]?.Type != JTokenType.String || !AccountDeviceKey.ValidName(keyName) ||
              body["refreshExpiresAt"]?.Type != JTokenType.Integer || body["lastRenewedAt"]?.Type != JTokenType.Integer)
            throw new InvalidDataException("AccountSessionUnavailable");
          refreshExpiresAt = (long)body["refreshExpiresAt"];
          lastRenewedAt = (long)body["lastRenewedAt"];
          if (lastRenewedAt <= 0 || refreshExpiresAt <= lastRenewedAt || refreshExpiresAt < expiresAt)
            throw new InvalidDataException("AccountSessionUnavailable");
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!includeExpired && (deviceLogoutPending || expiresAt <= now || renewable && refreshExpiresAt <= now)) return null;
        return new AccountSession {
          Provider = provider, Endpoint = (string)body["endpoint"], Token = accountToken,
          ExpiresAt = expiresAt, HasSubscription = (bool)body["hasSubscription"], RestoreRecipient = recipient,
          RefreshToken = refreshToken, DeviceKeyName = keyName, RefreshExpiresAt = refreshExpiresAt,
          LastRenewedAt = lastRenewedAt, DeviceLogoutPending = deviceLogoutPending
        };
      } finally { Array.Clear(plain, 0, plain.Length); }
    }

    /// <summary>Recognizes the durable barrier left by a terminal signed verification failure.</summary>
    private static bool RequiresFreshAccountLogin(SQLiteConnection db, SQLiteTransaction tx) {
      return SqliteStore.ReadProtectedBlob(db, tx, FreshAccountLoginRequiredKey) != null;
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
      AccountSession session, bool rememberProvider = false, bool rotateToken = false) {
      var previous = ReadAccountSession(db, tx, includeExpired: true);
      var replaced = previous == null || previous.Provider != session.Provider || previous.Endpoint != session.Endpoint ||
        previous.Identity != session.Identity;
      if (session.RefreshToken != null && !rememberProvider && (replaced ||
          !rotateToken && previous.Token != session.Token || previous.DeviceLogoutPending && !session.DeviceLogoutPending))
        throw new LicenseServiceClient.AccountSessionEndedException();
      if (replaced || previous.HasSubscription != session.HasSubscription)
        InvalidateGoogleSubscriptionCache(db, tx);
      if (replaced) InvalidateGoogleSubscriptionMirrorTicket(db, tx);
      var body = new JObject {
        ["provider"] = session.Provider, ["endpoint"] = session.Endpoint, ["token"] = session.Token,
        ["expiresAt"] = session.ExpiresAt, ["hasSubscription"] = session.HasSubscription, ["restoreRecipient"] = session.RestoreRecipient
      };
      if (session.RefreshToken != null) {
        body["refreshToken"] = session.RefreshToken;
        body["deviceKeyName"] = session.DeviceKeyName;
        body["refreshExpiresAt"] = session.RefreshExpiresAt;
        body["lastRenewedAt"] = session.LastRenewedAt;
        body["deviceLogoutPending"] = session.DeviceLogoutPending;
      }
      var plain = Encoding.UTF8.GetBytes(body.ToString(Formatting.None));
      try {
        var cipher = ProtectedData.Protect(plain, AccountEntropy, DataProtectionScope.CurrentUser);
        var providerCipher = rememberProvider ? ProtectLoginProvider(session.Provider) : null;
        SqliteStore.WriteProtectedBlob(db, tx, AccountStoreKey, cipher);
        if (providerCipher != null) SqliteStore.WriteProtectedBlob(db, tx, LastLoginProviderKey, providerCipher);
      } finally { Array.Clear(plain, 0, plain.Length); }
    }
  }
}
