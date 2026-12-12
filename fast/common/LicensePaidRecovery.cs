using System;
using System.Data.SQLite;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using FastBroker;
using FastContracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal enum LicenseRecoveryLoginOutcome { Cancelled, Paid, VerifiedFree }

  internal sealed class LicenseRecoveryLoginResult {
    internal LicenseRecoveryLoginOutcome Outcome { get; }
    internal LicenseResetPreparation FreePreparation { get; }
    internal static readonly LicenseRecoveryLoginResult Cancelled = new LicenseRecoveryLoginResult(LicenseRecoveryLoginOutcome.Cancelled);
    internal static readonly LicenseRecoveryLoginResult Paid = new LicenseRecoveryLoginResult(LicenseRecoveryLoginOutcome.Paid);

    /// <summary>Retains the confirmation capability only when the current account signed in without a subscription.</summary>
    private LicenseRecoveryLoginResult(LicenseRecoveryLoginOutcome outcome, LicenseResetPreparation preparation = null) {
      Outcome = outcome;
      FreePreparation = preparation;
    }

    /// <summary>Returns the verified free account choice without exposing the authenticated exchange to the UI.</summary>
    internal static LicenseRecoveryLoginResult VerifiedFree(LicenseResetPreparation preparation) {
      return new LicenseRecoveryLoginResult(LicenseRecoveryLoginOutcome.VerifiedFree, preparation ?? throw new ArgumentNullException(nameof(preparation)));
    }
  }

  internal static class LicensePaidRecovery {
    /// <summary>Captures a full recovery baseline and waits for the user's signed subscription login and durable commit.</summary>
    internal static async Task<LicenseRecoveryLoginResult> ShowAsync(Window owner, bool openSubscription = false, LicenseResetPreparation preparation = null) {
      preparation = preparation?.ForLogin() ?? await Task.Run(LicenseRuntime.PreparePaidRecovery);
      if (owner != null && !owner.IsLoaded) return LicenseRecoveryLoginResult.Cancelled;
      var window = new tools.LoginWindow(null, recovery: preparation, openSubscription: openSubscription);
      if (owner != null) window.Owner = owner;
      window.ShowDialog();
      return window.RecoveryResult;
    }
  }

  internal static partial class LicenseRuntime {
    /// <summary>Keeps a fresh login key in memory until a paid issuer receipt authorizes a single protected transaction.</summary>
    internal static async Task<LicenseRecoveryLoginResult> RecoverPaidAsync(LicenseResetPreparation preparation, string provider,
      Action<Uri> openBrowser, Action beginCommit, CancellationToken token, ForegroundStatusPoll poll = null) {
      var region = provider == "wechat" ? LicenseRegion.China : provider == "google" ? LicenseRegion.Global :
        throw new ArgumentException("Invalid login provider.");
      poll ??= new ForegroundStatusPoll();
      await NetworkGate.WaitAsync(token).ConfigureAwait(false);
      try {
        using var recipient = new LicenseTransportCodec.NewRecipient();
        var pending = new LicenseTransportRequest { Region = region, Kind = 1, Key = recipient.Create() };
        var transport = new LicenseTransportState();
        transport.Requests.Add(pending);
        using (var response = await PollLoginAsync(provider, region, pending.Key.Modulus, openBrowser, token, poll).ConfigureAwait(false)) {
          if (response.ContentType != "application/octet-stream") throw new InvalidDataException("LicenseServiceInvalidResponse");
          var receipt = LicenseTransportCodec.Decode(response.Body, pending.Key, region,
            LicenseServiceClient.LoadConfiguration().GetPublicKeys(region));
          try {
            ValidateTransportReceipt(transport, pending, receipt);
            token.ThrowIfCancellationRequested();
            if (receipt.Kind == 5)
              return LicenseRecoveryLoginResult.VerifiedFree(AuthorizeVerifiedFreeReset(preparation, pending, receipt));
            if (!IsActiveRecoveryReceipt(receipt, region)) throw new InvalidDataException("RecoverySubscriptionUnavailable");
            pending.StagedReceipt = Convert.ToBase64String(receipt.Bytes);
            CommitTransportReceipt(transport, pending, receipt);
            token.ThrowIfCancellationRequested();
            beginCommit();
            token.ThrowIfCancellationRequested();
            recipient.Keep();
            CommitPaidRecovery(preparation, region, pending, transport, receipt);
            return LicenseRecoveryLoginResult.Paid;
          } finally { Array.Clear(receipt.Bytes, 0, receipt.Bytes.Length); }
        }
      } finally {
        NetworkGate.Release();
        poll.Finish();
      }
    }

    /// <summary>Requires a signed regional login grant that is active at both issuance and the current local time.</summary>
    private static bool IsActiveRecoveryReceipt(LicenseReceipt receipt, LicenseRegion region) {
      return receipt.Kind == 1 && receipt.RegisteredRegion == region && receipt.SubscriptionExpiresAt > receipt.ServerTime &&
        receipt.SubscriptionExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    /// <summary>Rechecks the backed-up source, seals validated preferences, and installs only the independently verified paid candidate.</summary>
    private static void CommitPaidRecovery(LicenseResetPreparation preparation, LicenseRegion region,
      LicenseTransportRequest pending, LicenseTransportState transport, LicenseReceipt receipt) {
      if (preparation == null || preparation.ForFreeReset) throw new InvalidOperationException("RecoveryLoginRequired");
      using (CredentialVault.AcquireExistingWriteLock()) using (var gate = new ProtectedStoreGate.Lease()) {
        if (Volatile.Read(ref pendingUsage) != null) throw new InvalidOperationException("RecoveryWritersActive");
        byte[] plain;
        LicenseContext original;
        using (var db = OpenRecoveryReader()) {
#pragma warning disable 618
          using (var tx = db.BeginTransaction(true)) {
#pragma warning restore 618
            preparation.AssertUnchanged(db, tx);
            DemandExistingStoreReady(db, tx);
            original = ReadRecoveryMeter(db, tx);
            plain = ProtectedSettingsStore.ReadPaidRecoverySettings(db, tx);
          }
        }
        try {
          SettingsService.ValidateBackupSettings(JObject.Parse(new UTF8Encoding(false, true).GetString(plain),
            new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error }));
          ProtectedSettingsStore.Write(plain, (db, tx) => {
            preparation.AssertUnchanged(db, tx);
            if (!IsActiveRecoveryReceipt(receipt, region)) throw new InvalidDataException("RecoverySubscriptionUnavailable");
            ClearScriptTrustForRecovery(db, tx);
            if (ConfigurationRuntimeBridge.OrdinaryScriptConfigurationNeedsRecovery(db, tx))
              throw new InvalidDataException("RecoveryScriptConfigurationUnavailable");
            DropRecoveryTable(db, tx, "config_protected_rows");
            DropRecoveryTable(db, tx, "config_protected_state");
            DropRecoveryTable(db, tx, "config_unified_recovery");
            using (var cmd = db.CreateCommand()) {
              cmd.Transaction = tx;
              cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='config'";
              if (Convert.ToInt32(cmd.ExecuteScalar()) != 0) {
                cmd.CommandText = "UPDATE config SET state='disabled' WHERE state='enabled'";
                cmd.ExecuteNonQuery();
              }
              cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='config_backup_metadata'";
              if (Convert.ToInt32(cmd.ExecuteScalar()) != 0) {
                cmd.CommandText = "UPDATE config_backup_metadata SET choice_json=NULL WHERE choice_json IS NOT NULL";
                cmd.ExecuteNonQuery();
              }
              cmd.CommandText = "DELETE FROM store_strings WHERE name=@name;DELETE FROM store_keys WHERE name=@name";
              cmd.Parameters.AddWithValue("@name", StateKey);
              cmd.ExecuteNonQuery();
            }
            var empty = ConfigurationScriptTrust.Empty();
            var strict = (JObject)empty.DeepClone();
            strict["revision"] = 1;
            ConfigurationScriptTrust.Write(db, tx, empty, strict);
          }, allowReconfiguration: true, afterWrite: (db, tx) => {
            var root = ConfigurationProtectedDigest.Read(db, tx);
            var hash = ConfigurationHash(db, tx);
            var encoded = LicenseTransportStore.Encode(transport, out var transportHash);
            var context = CoreClient.StagePaidRecovery(original, hash, root.TrustedSetHash, region, pending.Key.Modulus,
              pending.StagedReceipt, receipt.SubscriptionExpiresAt, encoded);
            WriteContext(db, tx, context, false, transportHash);
            SqliteStore.WriteProtectedBlob(db, tx, CreatedKey, new byte[] { 1 });
            LicenseTransportStore.DeleteLegacy(db, tx);
          });
          settledMeterContextHash = null;
        } finally { Array.Clear(plain, 0, plain.Length); }
      }
    }

    /// <summary>Reads the meter under its original ciphertext commitment even when local metadata or current settings differ.</summary>
    private static LicenseContext ReadRecoveryMeter(SQLiteConnection db, SQLiteTransaction tx) {
      using (var cmd = db.CreateCommand()) {
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM store_strings WHERE name=@key AND typeof(value)='blob' AND length(value) BETWEEN 1 AND @limit";
        cmd.Parameters.AddWithValue("@key", StateKey);
        cmd.Parameters.AddWithValue("@limit", LicenseContext.MaxContextBytes);
        if (!(cmd.ExecuteScalar() is byte[] bytes)) return null;
        try {
          var candidate = ParseContext(bytes, out _);
          return candidate?.Validate() == true ? candidate : null;
        } catch (JsonException) { return null; }
        catch (DecoderFallbackException) { return null; }
        finally { Array.Clear(bytes, 0, bytes.Length); }
      }
    }
  }
}
