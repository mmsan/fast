using System;
using System.Data.SQLite;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using fast.tools;
using FastContracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class LicenseRuntime {
    private const string GoogleSubscriptionCacheKey = "license:google:display-cache:v1";
    private const string GoogleSubscriptionMirrorTicketKey = "license:google:mirror-ticket:v1";
    private const int GoogleSubscriptionCacheMaximumBytes = 4096;
    private static readonly byte[] GoogleSubscriptionCacheEntropy = Encoding.UTF8.GetBytes("Fast.License.Google.DisplayCache.v1");
    private static int googleSubscriptionCacheRefreshStarted;

    /// <summary>Starts one background billing refresh for the current paid Google account at application startup.</summary>
    internal static void StartGoogleSubscriptionCacheRefresh() {
      if (Interlocked.Exchange(ref googleSubscriptionCacheRefreshStarted, 1) != 0) return;
      _ = Task.Run(async () => {
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token)) {
          timeout.CancelAfter(TimeSpan.FromSeconds(20));
          try {
            var account = await Task.Run(ReadAccountStatus, timeout.Token).ConfigureAwait(false);
            if (account?.Provider == "google" && account.HasSubscription)
              await GetGoogleSubscriptionDisplayDetailsAsync(account, timeout.Token).ConfigureAwait(false);
          } catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
          catch (Exception error) {
            TraceLicenseRecovery("billing cache refresh failed=" + error.GetType().Name);
          }
        }
      });
    }

    /// <summary>Refreshes the local display cache using one authenticated read for an existing paid Google account.</summary>
    internal static Task<bool> SeedGoogleSubscriptionCacheAsync(CancellationToken token) {
      return SeedGoogleSubscriptionCacheAsync(ReadAccountStatus(), token,
        (expected, cancellation) => GetGoogleSubscriptionDetailsAsync(expected, cancellation));
    }

    /// <summary>Refreshes the cache through an injectable account read and persists only while that account remains current.</summary>
    internal static async Task<bool> SeedGoogleSubscriptionCacheAsync(AccountStatus expectedAccount, CancellationToken token,
      Func<AccountStatus, CancellationToken, Task<LicenseServiceClient.GoogleSubscriptionDetails>> readDetails) {
      if (expectedAccount?.Provider != "google" || !expectedAccount.HasSubscription || readDetails == null) return false;
      var details = await readDetails(expectedAccount, token).ConfigureAwait(false);
      token.ThrowIfCancellationRequested();
      if (details == null || details.MirrorCheckedAt > 0) return false;

      await AccountGate.WaitAsync(token).ConfigureAwait(false);
      try {
        var session = RequireGoogleAccount(expectedAccount, LicenseServiceClient.LoadConfiguration());
        if (!session.HasSubscription) return false;
        PersistGoogleSubscriptionCache(expectedAccount, session, details);
        return true;
      } finally { AccountGate.Release(); }
    }

    /// <summary>Returns a cached Google display expiry, with zero meaning a fresh cache explicitly has no expiry.</summary>
    internal static long? ReadCachedGoogleSubscriptionDisplayExpiry() {
      try {
        var account = ReadAccountStatus();
        if (account?.Provider != "google") return null;
        return SqliteStore.ProtectedTransaction((db, transaction) => {
          var session = ReadAccountSession(db, transaction, includeExpired: false);
          if (session?.Provider != "google" || !account.MatchesSession(session.Identity)) return null;
          var cache = ReadGoogleSubscriptionCache(db, transaction, session);
          return cache?.DisplayExpiresAt;
        });
      } catch (Exception error) {
        Log.ErrorOnlyLog(new InvalidOperationException("Google billing display cache is unavailable (" + error.GetType().Name + ")."));
        return null;
      }
    }

    /// <summary>Stores authenticated billing details and their display-only projection under the same protected transaction.</summary>
    private static void PersistGoogleSubscriptionCache(AccountStatus expectedAccount, AccountSession session,
      LicenseServiceClient.GoogleSubscriptionDetails details) {
      if (expectedAccount?.Provider != "google" || details == null) throw new ArgumentException("Google billing cache input is invalid.");
      var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
      var binding = GoogleSubscriptionAccountBinding(session.Identity);
      var displayExpiry = LoginWindow.GoogleSubscriptionDisplayExpiry(session.Status, details, now);
      var plain = Encoding.UTF8.GetBytes(new JObject {
        ["schema"] = 1,
        ["accountBinding"] = binding,
        ["endpoint"] = session.Endpoint,
        ["checkedAt"] = now,
        ["displayExpiresAt"] = displayExpiry,
        ["refundUntil"] = details.RefundUntil,
        ["trialUntil"] = details.TrialUntil,
        ["canCancel"] = details.CanCancel,
        ["renewalOff"] = details.RenewalOff,
        ["hasSubscriptionExpiresAt"] = details.SubscriptionExpiresAt.HasValue,
        ["subscriptionExpiresAt"] = details.SubscriptionExpiresAt.HasValue ? new JValue(details.SubscriptionExpiresAt.Value) : JValue.CreateNull()
      }.ToString(Formatting.None));
      byte[] cipher = null;
      try {
        cipher = ProtectedData.Protect(plain, GoogleSubscriptionCacheEntropy, DataProtectionScope.CurrentUser);
        if (cipher.Length > GoogleSubscriptionCacheMaximumBytes) throw new InvalidDataException("GoogleBillingCacheUnavailable");
        SqliteStore.ProtectedTransaction((db, transaction) => {
          var current = ReadAccountSession(db, transaction, includeExpired: false);
          if (current?.Provider != "google" || !expectedAccount.MatchesSession(current.Identity) ||
              current.Endpoint != session.Endpoint || current.Identity != session.Identity)
            throw new LicenseServiceClient.AccountSessionEndedException();
          SqliteStore.WriteProtectedBlob(db, transaction, GoogleSubscriptionCacheKey, cipher);
          return true;
        });
      } finally {
        Array.Clear(plain, 0, plain.Length);
        if (cipher != null) Array.Clear(cipher, 0, cipher.Length);
      }
    }

    /// <summary>Reads and validates the current-user encrypted cache against the active Google session and endpoint.</summary>
    private static GoogleSubscriptionCache ReadGoogleSubscriptionCache(SQLiteConnection db, SQLiteTransaction transaction,
      AccountSession session) {
      var cipher = SqliteStore.ReadProtectedBlob(db, transaction, GoogleSubscriptionCacheKey);
      if (cipher == null) return null;
      if (cipher.Length == 0 || cipher.Length > GoogleSubscriptionCacheMaximumBytes)
        throw new InvalidDataException("GoogleBillingCacheUnavailable");
      var plain = ProtectedData.Unprotect(cipher, GoogleSubscriptionCacheEntropy, DataProtectionScope.CurrentUser);
      try {
        var body = LicenseServiceClient.ParseJson(new UTF8Encoding(false, true).GetString(plain));
        if (body.Count != 11 || !JToken.DeepEquals(body["schema"], new JValue(1)) ||
            body["accountBinding"]?.Type != JTokenType.String || body["endpoint"]?.Type != JTokenType.String ||
            body["checkedAt"]?.Type != JTokenType.Integer || body["displayExpiresAt"]?.Type != JTokenType.Integer ||
            body["refundUntil"]?.Type != JTokenType.Integer || body["trialUntil"]?.Type != JTokenType.Integer ||
            body["canCancel"]?.Type != JTokenType.Boolean || body["renewalOff"]?.Type != JTokenType.Boolean ||
            body["hasSubscriptionExpiresAt"]?.Type != JTokenType.Boolean ||
            body["subscriptionExpiresAt"]?.Type != JTokenType.Integer && body["subscriptionExpiresAt"]?.Type != JTokenType.Null)
          throw new InvalidDataException("GoogleBillingCacheUnavailable");

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var checkedAt = (long)body["checkedAt"];
        var displayExpiry = (long)body["displayExpiresAt"];
        var refundUntil = (long)body["refundUntil"];
        var trialUntil = (long)body["trialUntil"];
        var hasExpiry = (bool)body["hasSubscriptionExpiresAt"];
        long? subscriptionExpiry = hasExpiry ? (long?)body["subscriptionExpiresAt"] : null;
        if (checkedAt <= 0 || checkedAt > now + 300 || displayExpiry < 0 || refundUntil < 0 ||
            trialUntil < 0 || hasExpiry != subscriptionExpiry.HasValue || subscriptionExpiry < 0 ||
            (string)body["endpoint"] != session.Endpoint ||
            (string)body["accountBinding"] != GoogleSubscriptionAccountBinding(session.Identity))
          throw new InvalidDataException("GoogleBillingCacheUnavailable");

        return new GoogleSubscriptionCache(displayExpiry,
          new LicenseServiceClient.GoogleSubscriptionDetails(refundUntil, trialUntil,
            (bool)body["canCancel"], (bool)body["renewalOff"], subscriptionExpiry));
      } finally { Array.Clear(plain, 0, plain.Length); }
    }

    /// <summary>Invalidates only the billing display snapshot when the account identity or subscription flag changes.</summary>
    private static void InvalidateGoogleSubscriptionCache(SQLiteConnection db, SQLiteTransaction transaction) {
      SqliteStore.RemoveInternal(db, transaction, GoogleSubscriptionCacheKey);
    }

    /// <summary>Reads only a still-current China display ticket for this exact Google login and endpoint.</summary>
    private static string ReadGoogleSubscriptionMirrorTicket(AccountSession session, string chinaEndpoint) {
      if (string.IsNullOrEmpty(chinaEndpoint)) return null;
      try {
        return SqliteStore.ProtectedTransaction((db, transaction) => {
          var cipher = SqliteStore.ReadProtectedBlob(db, transaction, GoogleSubscriptionMirrorTicketKey);
          if (cipher == null || cipher.Length == 0 || cipher.Length > GoogleSubscriptionCacheMaximumBytes) return null;
          var plain = ProtectedData.Unprotect(cipher, GoogleSubscriptionCacheEntropy, DataProtectionScope.CurrentUser);
          try {
            var body = LicenseServiceClient.ParseJson(new UTF8Encoding(false, true).GetString(plain));
            if (body.Count != 4 || body["accountBinding"]?.Type != JTokenType.String ||
                body["chinaEndpoint"]?.Type != JTokenType.String || body["ticket"]?.Type != JTokenType.String ||
                body["expiresAt"]?.Type != JTokenType.Integer ||
                (string)body["accountBinding"] != GoogleSubscriptionAccountBinding(session.Identity) ||
                (string)body["chinaEndpoint"] != chinaEndpoint) return null;
            var expiresAt = (long)body["expiresAt"];
            var ticket = (string)body["ticket"];
            return expiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() && expiresAt <= session.ExpiresAt &&
              LicenseServiceClient.ValidGoogleSubscriptionMirrorTicket(ticket) ? ticket : null;
          } finally { Array.Clear(plain, 0, plain.Length); }
        });
      } catch (Exception error) {
        TraceLicenseRecovery("billing mirror cache read failed=" + error.GetType().Name);
        return null;
      }
    }

    /// <summary>Persists the read-only backup capability without changing the protected account-session schema.</summary>
    private static void PersistGoogleSubscriptionMirrorTicket(AccountSession session, string chinaEndpoint, string ticket, long expiresAt) {
      if (expiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || expiresAt > session.ExpiresAt) return;
      var plain = Encoding.UTF8.GetBytes(new JObject {
        ["accountBinding"] = GoogleSubscriptionAccountBinding(session.Identity),
        ["chinaEndpoint"] = chinaEndpoint,
        ["ticket"] = ticket,
        ["expiresAt"] = expiresAt
      }.ToString(Formatting.None));
      try {
        var cipher = ProtectedData.Protect(plain, GoogleSubscriptionCacheEntropy, DataProtectionScope.CurrentUser);
        SqliteStore.ProtectedTransaction((db, transaction) => {
          var current = ReadAccountSession(db, transaction, includeExpired: false);
          if (session.Status.MatchesAccount(current?.Status) != true || current.Endpoint != session.Endpoint) return false;
          SqliteStore.WriteProtectedBlob(db, transaction, GoogleSubscriptionMirrorTicketKey, cipher);
          return true;
        });
      } catch (Exception error) {
        TraceLicenseRecovery("billing mirror cache write failed=" + error.GetType().Name);
      } finally { Array.Clear(plain, 0, plain.Length); }
    }

    /// <summary>Removes the backup capability when the owning sign-in ends or changes.</summary>
    private static void InvalidateGoogleSubscriptionMirrorTicket(SQLiteConnection db, SQLiteTransaction transaction) {
      SqliteStore.RemoveInternal(db, transaction, GoogleSubscriptionMirrorTicketKey);
    }

    /// <summary>Hashes the session credential so the encrypted cache is bound to the exact account login.</summary>
    private static string GoogleSubscriptionAccountBinding(string sessionToken) {
      var bytes = Encoding.UTF8.GetBytes(sessionToken);
      try {
        using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(bytes));
      } finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    private sealed class GoogleSubscriptionCache {
      internal long DisplayExpiresAt { get; }
      internal LicenseServiceClient.GoogleSubscriptionDetails Details { get; }

      internal GoogleSubscriptionCache(long displayExpiresAt, LicenseServiceClient.GoogleSubscriptionDetails details) {
        DisplayExpiresAt = displayExpiresAt;
        Details = details;
      }
    }
  }
}
