using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FastBroker;
using FastContracts;
using Newtonsoft.Json;

namespace fast {
  internal enum LicenseRecoveryState {
    NoHistory, Available, TransportUnavailable, ProtectedStateUnreadable, AuthenticationUnavailable, InfrastructureUnavailable, LoginOnly
  }

  internal sealed class LicenseResetPreparation {
    internal string BackupPath { get; }
    internal bool ForFreeReset { get; }
    private readonly byte[] stamp;
    private readonly System.Diagnostics.Stopwatch verifiedFreeAge;
    private int usedFreeProof;
    private int issuedFreeProof;

    /// <summary>Retains the exact original snapshot that the operator can confirm.</summary>
    internal LicenseResetPreparation(string backupPath, byte[] sourceStamp, bool forFreeReset) : this(backupPath, sourceStamp, forFreeReset, false) { }

    /// <summary>Creates either a normal confirmation or a single-use, server-confirmed choice.</summary>
    private LicenseResetPreparation(string backupPath, byte[] sourceStamp, bool forFreeReset, bool verifiedFree) {
      BackupPath = backupPath;
      ForFreeReset = forFreeReset;
      stamp = (byte[])sourceStamp.Clone();
      if (verifiedFree) verifiedFreeAge = System.Diagnostics.Stopwatch.StartNew();
    }

    /// <summary>Starts a separate login against the same verified backup without carrying reset permission.</summary>
    internal LicenseResetPreparation ForLogin() {
      return new LicenseResetPreparation(BackupPath, stamp, false);
    }

    /// <summary>Associates the verified free login with the exact previously backed-up database.</summary>
    internal LicenseResetPreparation WithVerifiedFreeLogin(LicenseTransportRequest pending, LicenseReceipt receipt) {
      if (ForFreeReset || pending == null || pending.Kind != 1 || receipt?.Bytes == null)
        throw new InvalidDataException("RecoveryFreeLoginRequired");
      var verified = LicenseTransportCodec.ReadReceipt(Convert.ToBase64String(receipt.Bytes), pending.Key, pending.Region,
        LicenseServiceClient.LoadConfiguration().GetPublicKeys(pending.Region));
      try {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (verified.Kind != 5 || Math.Abs(verified.ServerTime - now) > 300 ||
            System.Threading.Interlocked.Exchange(ref issuedFreeProof, 1) != 0)
          throw new InvalidDataException("RecoveryFreeLoginRequired");
      } finally { Array.Clear(verified.Bytes, 0, verified.Bytes.Length); }
      return new LicenseResetPreparation(BackupPath, stamp, true, true);
    }

    /// <summary>Consumes the short-lived server-confirmed choice once before destructive changes.</summary>
    internal bool AllowsReset(bool requiresFreeProof) {
      if (verifiedFreeAge == null) return ForFreeReset && !requiresFreeProof;
      return verifiedFreeAge.Elapsed < TimeSpan.FromMinutes(5) && System.Threading.Interlocked.Exchange(ref usedFreeProof, 1) == 0;
    }

    /// <summary>Requires the verified private backup and current write transaction to describe the same complete database.</summary>
    internal void AssertUnchanged(SQLiteConnection db, SQLiteTransaction tx) {
      CredentialVault.VerifyRecoveryBackup(BackupPath, stamp);
      if (!CredentialVault.RecoveryDatabaseStamp(db, tx).SequenceEqual(stamp))
        throw new InvalidOperationException("RecoverySourceChanged");
    }
  }

  internal static partial class LicenseRuntime {
    private static readonly string[] TrustRecoveryTables = {
      "config_script_trust_config_journal", "config_script_trust_journal", "config_script_trust_rows",
      "config_script_trust_roots", "config_script_trust_state", "config_script_copy_barrier",
      "config_install_review", "config_script_identity_observations"
    };
    private static readonly string[] ScriptRecoveryTables = {
      "config", "config_web_revision", "config_web_yaml", "config_protected_rows", "config_protected_state",
      "config_backup_retained", "config_backup_retained_secrets", "config_backup_secret_scope",
      "config_backup_restore_barrier", "config_backup_restore_receipts", "config_backup_publication",
      "config_backup_files", "config_backup_state", "config_backup_metadata", "config_unified_recovery",
      "config_unified_recovery_archive", "settings_reconfiguration_archive"
    };

    /// <summary>Classifies existing records before services start without creating a database, protector or meter.</summary>
    internal static LicenseRecoveryState InspectRecoveryState() {
      try {
        try { File.GetAttributes(CredentialVault.ExistingDatabasePath); }
        catch (FileNotFoundException) { return LicenseRecoveryState.NoHistory; }
        catch (DirectoryNotFoundException) { return LicenseRecoveryState.NoHistory; }
        using (var gate = new ProtectedStoreGate.Lease())
        using (var db = OpenRecoveryReader())
#pragma warning disable 618
        using (var tx = db.BeginTransaction(true)) {
#pragma warning restore 618
          return InspectRecoveryState(db, tx);
        }
      } catch (Exception error) when (error is SQLiteException || error is IOException || error is UnauthorizedAccessException ||
        error is CoreRequestException || error is TimeoutException || error is InvalidOperationException) {
        return LicenseRecoveryState.InfrastructureUnavailable;
      }
    }

    /// <summary>Separates structural damage from a valid response that cannot authenticate the original meter.</summary>
    private static LicenseRecoveryState InspectRecoveryState(SQLiteConnection db, SQLiteTransaction tx) {
      var state = InspectProtectedRecoveryState(db, tx);
      if (state != LicenseRecoveryState.ProtectedStateUnreadable && state != LicenseRecoveryState.AuthenticationUnavailable) return state;
      using (var cmd = db.CreateCommand()) {
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('store_keys','store_strings')";
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 2) return state;
      }
      try {
        LicenseTransportState transport = null;
        try {
          var saved = ResolveUsageState(db, ReadExistingBlob(db, tx, StateKey, LicenseContext.MaxContextBytes));
          var hash = TransportHash(saved);
          if (hash != null) transport = LicenseTransportStore.Read(ParseContext(saved, out _), hash);
        } catch (Exception error) when (IsInvalidResponse(error) || error is InvalidCastException || error is LicenseAccessException) { }
        if (transport == null) transport = LicenseTransportStore.ReadExisting(db, tx);
        // Only a completed, issuer-verified login/refresh installs a session. This is routing evidence even after key rotation.
        if (transport != null && transport.Sessions.Count > 0) return LicenseRecoveryState.LoginOnly;
        foreach (var request in (transport?.Requests ?? Enumerable.Empty<LicenseTransportRequest>()).Where(value => value.StagedReceipt != null)) {
          var receipt = LicenseTransportCodec.ReadReceipt(request.StagedReceipt, request.Key, request.Region,
            LicenseServiceClient.LoadConfiguration().GetPublicKeys(request.Region));
          ValidateTransportReceipt(transport, request, receipt);
          if ((receipt.Kind == 1 || receipt.Kind == 2) && receipt.AuthId != null) return LicenseRecoveryState.LoginOnly;
        }
      } catch (Exception error) when (IsInvalidResponse(error) || error is InvalidCastException) { }
      try {
        // A changed settings blob may invalidate the current binding, but cannot forge the original sealed account history.
        var saved = ResolveUsageState(db, ReadExistingBlob(db, tx, StateKey, LicenseContext.MaxContextBytes));
        if (saved == null || saved.Length > LicenseContext.MaxContextBytes) return state;
        var original = ParseContext(saved, out _);
        if (original != null && original.Validate()) {
          var observation = CoreClient.InspectLicenseUsage(original);
          if (observation.Authenticated && observation.HasAccountHistory) return LicenseRecoveryState.LoginOnly;
        }
      } catch (Exception error) when (IsInvalidResponse(error) || error is InvalidCastException) { }
      return state;
    }

    /// <summary>Checks the original protected components independently of account recovery routing.</summary>
    private static LicenseRecoveryState InspectProtectedRecoveryState(SQLiteConnection db, SQLiteTransaction tx) {
      LicenseContext context;
      try {
        using (var cmd = db.CreateCommand()) {
          cmd.Transaction = tx;
          cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('store_keys','store_strings')";
          var tables = Convert.ToInt32(cmd.ExecuteScalar());
          if (tables == 0) return LicenseRecoveryState.NoHistory;
          if (tables != 2) return LicenseRecoveryState.ProtectedStateUnreadable;
        }
        if (ReadExistingBlob(db, tx, StateKey, LicenseContext.MaxContextBytes) == null) {
          return ReadExistingBlob(db, tx, CreatedKey, 1) == null && ReadExistingBlob(db, tx, LicenseTransportStore.StoreKey, 33792) == null
            ? LicenseRecoveryState.NoHistory : LicenseRecoveryState.ProtectedStateUnreadable;
        }
        context = ReadExistingScriptContext(db, tx);
      } catch (Exception error) when (error is JsonException || error is InvalidDataException || error is FormatException || error is InvalidCastException ||
        error is LicenseTransportStore.CommitmentException) {
        return LicenseRecoveryState.ProtectedStateUnreadable;
      }
      if (!CoreClient.InspectLicenseUsage(context).Authenticated) return LicenseRecoveryState.AuthenticationUnavailable;
      try {
        var settings = ProtectedSettingsStore.ReadProtected(key => ReadExistingBlob(db, tx, key, 65 * 1024 * 1024));
        if (settings != null) Array.Clear(settings, 0, settings.Length);
        var snapshot = ConfigurationProtectedDigest.Read(db, tx);
        // A pre-transport installation can authenticate its meter before normal migration enables v2 trust operations.
        if (snapshot.IsLegacy && !snapshot.TrustInstalled &&
            TransportHash(ReadExistingBlob(db, tx, StateKey, LicenseContext.MaxContextBytes)) == null &&
            ReadExistingBlob(db, tx, LicenseTransportStore.StoreKey, 33792) == null) return LicenseRecoveryState.TransportUnavailable;
        CoreClient.ScriptAuthorization(new ScriptAuthorizationRequest { Operation = ScriptAuthorizationOperation.Inspect,
          Context = context, TrustedSetHash = snapshot.TrustedSetHash });
      } catch (ConfigurationProtectedDigest.InvalidProtectedConfigurationException) {
        return LicenseRecoveryState.ProtectedStateUnreadable;
      } catch (InvalidDataException error) when (error.Message == "ScriptAuthorizationUnavailable") {
        return LicenseRecoveryState.AuthenticationUnavailable;
      } catch (InvalidDataException) { return LicenseRecoveryState.ProtectedStateUnreadable; }
      catch (CryptographicException) { return LicenseRecoveryState.AuthenticationUnavailable; }
      catch (InvalidOperationException error) when (error.Message == NativeDomainCrypto.Unavailable) {
        return LicenseRecoveryState.AuthenticationUnavailable;
      }
      try {
        return ReadExistingTransport(db, tx) != null ? LicenseRecoveryState.Available : LicenseRecoveryState.TransportUnavailable;
      } catch (Exception error) when (IsInvalidResponse(error)) { return LicenseRecoveryState.TransportUnavailable; }
    }

    /// <summary>Opens the exact instance database without migrations or database creation.</summary>
    private static SQLiteConnection OpenRecoveryReader() {
      var options = new SQLiteConnectionStringBuilder { DataSource = CredentialVault.ExistingDatabasePath, ReadOnly = true, FailIfMissing = true, Pooling = false };
      var db = new SQLiteConnection(options.ToString());
      try { db.Open(); return db; }
      catch { db.Dispose(); throw; }
    }

    /// <summary>Creates and authenticates the operator's full database backup before asking for destructive confirmation.</summary>
    internal static LicenseResetPreparation PrepareFreeReset() {
      return PrepareRecovery(true);
    }

    /// <summary>Backs up the confirmed source before a separately authorized account recovery.</summary>
    internal static LicenseResetPreparation PreparePaidRecovery() {
      return PrepareRecovery(false);
    }

    /// <summary>Accepts only a recent issuer-signed free result for the freshly polled regional login key.</summary>
    internal static LicenseResetPreparation AuthorizeVerifiedFreeReset(LicenseResetPreparation preparation,
      LicenseTransportRequest pending, LicenseReceipt receipt) {
      if (preparation == null) throw new ArgumentNullException(nameof(preparation));
      using (var gate = new ProtectedStoreGate.Lease())
      using (var db = OpenRecoveryReader())
#pragma warning disable 618
      using (var tx = db.BeginTransaction(true)) {
#pragma warning restore 618
        preparation.AssertUnchanged(db, tx);
        return preparation.WithVerifiedFreeLogin(pending, receipt);
      }
    }

    /// <summary>Binds a verified full backup to its permitted recovery operation.</summary>
    private static LicenseResetPreparation PrepareRecovery(bool forFreeReset) {
      using (CredentialVault.AcquireExistingWriteLock()) using (var gate = new ProtectedStoreGate.Lease())
      using (var db = OpenRecoveryReader())
#pragma warning disable 618
      using (var tx = db.BeginTransaction(true)) {
#pragma warning restore 618
        if (System.Threading.Volatile.Read(ref pendingUsage) != null) throw new InvalidOperationException("RecoveryWritersActive");
        var state = InspectRecoveryState(db, tx);
        if (state != LicenseRecoveryState.ProtectedStateUnreadable && state != LicenseRecoveryState.AuthenticationUnavailable &&
            (forFreeReset || state != LicenseRecoveryState.LoginOnly))
          throw new InvalidOperationException("RecoveryNotRequired");
        var stamp = CredentialVault.RecoveryDatabaseStamp(db, tx);
        return new LicenseResetPreparation(CredentialVault.CreateVerifiedRecoveryBackup(db, stamp), stamp, forFreeReset);
      }
    }

    /// <summary>Restores ordinary settings and script writability and initializes an empty anonymous meter in one database commit.</summary>
    internal static void CommitFreeReset(LicenseResetPreparation preparation) {
      if (preparation == null) throw new ArgumentNullException(nameof(preparation));
      if (!preparation.ForFreeReset) throw new InvalidOperationException("RecoveryNotRequired");
      var defaults = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(SettingsModel.CreateDefaults()));
      try {
        using (CredentialVault.AcquireExistingWriteLock()) using (var gate = new ProtectedStoreGate.Lease()) {
          if (System.Threading.Volatile.Read(ref pendingUsage) != null) throw new InvalidOperationException("RecoveryWritersActive");
          using (var db = OpenRecoveryReader())
#pragma warning disable 618
          using (var tx = db.BeginTransaction(true)) {
#pragma warning restore 618
            DemandExistingStoreReady(db, tx);
          }
          ProtectedSettingsStore.Write(defaults, (db, tx) => {
            preparation.AssertUnchanged(db, tx);
            var state = InspectRecoveryState(db, tx);
            if ((state != LicenseRecoveryState.ProtectedStateUnreadable && state != LicenseRecoveryState.AuthenticationUnavailable &&
                state != LicenseRecoveryState.LoginOnly) || !preparation.AllowsReset(state == LicenseRecoveryState.LoginOnly))
              throw new InvalidOperationException("RecoveryNotRequired");
            ClearScriptTrustForRecovery(db, tx);
            foreach (var table in ScriptRecoveryTables) DropRecoveryTable(db, tx, table);
            using (var cmd = db.CreateCommand()) {
              cmd.Transaction = tx;
              cmd.CommandText = "DELETE FROM store_strings WHERE name=@name;DELETE FROM store_keys WHERE name=@name";
              var name = cmd.Parameters.Add("@name", System.Data.DbType.String);
              foreach (var key in new[] { StateKey, CreatedKey, LicenseTransportStore.StoreKey, ProtectedSettingsStore.SettingsKey,
                ProtectedSettingsStore.AuthorizationKey, ProtectedSettingsStore.SettingsProtectorKey,
                ProtectedSettingsStore.AuthorizationProtectorKey, ConfigurationRuntimeBridge.AutomaticSettingsBackupKey }) {
                name.Value = key; cmd.ExecuteNonQuery();
              }
            }
          }, afterWrite: (db, tx) => {
            var hash = ConfigurationHash(db, tx);
            var transport = LicenseTransportStore.Encode(new LicenseTransportState(), out var transportHash);
            var reset = CoreClient.LicenseSession(new LicenseSessionRequest { Operation = LicenseSessionOperation.FactoryReset,
              Context = new LicenseContext { ConfigurationHash = hash }, HostTransport = transport });
            if (reset.Status != LicenseAccessStatus.Free || reset.UsedTenths != 0 ||
                reset.RemainingTenths != LicenseSessionResponse.UsageLimitTenths || reset.WindowEndsAt != 0 || reset.HasAuthorization || reset.HasRegionalAuthorization ||
                reset.PreviouslySubscribed || reset.Context.ConfigurationHash != hash) throw new InvalidDataException("RecoveryReplacementInvalid");
            WriteContext(db, tx, reset.Context, false, transportHash);
            SqliteStore.WriteProtectedBlob(db, tx, CreatedKey, new byte[] { 1 });
            if (!new byte[] { 1 }.SequenceEqual(SqliteStore.ReadProtectedBlob(db, tx, CreatedKey)) ||
                ConfigurationProtectedDigest.Read(db, tx).Rows.Count != 0) throw new InvalidDataException("RecoveryReadbackFailed");
          });
          settledMeterContextHash = null;
        }
      } finally { Array.Clear(defaults, 0, defaults.Length); }
    }

    /// <summary>Rejects sources on which opening the normal writer would first perform a separate schema repair.</summary>
    private static void DemandExistingStoreReady(SQLiteConnection db, SQLiteTransaction tx) {
      using (var cmd = db.CreateCommand()) {
        cmd.Transaction = tx;
        var tables = new[] { "store_strings", "store_hashes", "store_lists", "store_sets", "store_sorted_sets" };
        var types = new[] { "string", "hash", "list", "set", "zset" };
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN " +
          "('store_keys','store_strings','store_hashes','store_lists','store_sets','store_sorted_sets')";
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 6) throw new InvalidDataException("RecoveryStoreSchemaUnavailable");
        for (var i = 0; i < tables.Length; i++) {
          cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM " + tables[i] + " s WHERE s.name NOT IN (@state,@created,@transport)" +
            " AND NOT EXISTS(SELECT 1 FROM store_keys k WHERE k.name=s.name AND k.type=@type))";
          cmd.Parameters.Clear();
          cmd.Parameters.AddWithValue("@state", StateKey); cmd.Parameters.AddWithValue("@created", CreatedKey);
          cmd.Parameters.AddWithValue("@transport", LicenseTransportStore.StoreKey); cmd.Parameters.AddWithValue("@type", types[i]);
          if (Convert.ToInt32(cmd.ExecuteScalar()) != 0) throw new InvalidDataException("RecoveryStoreRepairRequired");
        }
      }
    }

    /// <summary>Removes only the old script approvals and identity bindings after receipt of a confirmed full-state backup.</summary>
    internal static void ClearScriptTrustForRecovery(SQLiteConnection db, SQLiteTransaction tx) {
      using (var cmd = db.CreateCommand()) {
        cmd.Transaction = tx;
        var affected = TrustRecoveryTables.Concat(ScriptRecoveryTables).Concat(new[] { "store_strings", "store_keys" }).ToArray();
        var bound = string.Join(",", affected.Select((table, index) => "@table" + index));
        for (var i = 0; i < affected.Length; i++) cmd.Parameters.AddWithValue("@table" + i, affected[i]);
        cmd.CommandText = "SELECT (SELECT count(*) FROM sqlite_master WHERE type='trigger' AND tbl_name IN (" + bound + "))+" +
          "(SELECT count(*) FROM sqlite_master s, pragma_foreign_key_list(s.name) f WHERE s.type='table' AND f.[table] IN (" + bound + "))";
        if (Convert.ToInt64(cmd.ExecuteScalar()) != 0) throw new InvalidDataException("RecoveryUnexpectedSchemaEffects");
      }
      foreach (var table in TrustRecoveryTables) DropRecoveryTable(db, tx, table);
    }

    /// <summary>Resets one fixed product-owned schema for normal lazy creation on the next startup.</summary>
    private static void DropRecoveryTable(SQLiteConnection db, SQLiteTransaction tx, string table) {
      using (var cmd = db.CreateCommand()) {
        cmd.Transaction = tx;
        cmd.CommandText = "DROP TABLE IF EXISTS " + table;
        cmd.ExecuteNonQuery();
      }
    }
  }
}
