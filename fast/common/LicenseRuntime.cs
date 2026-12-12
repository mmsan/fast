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
using System.Windows;
using FastBroker;
using FastContracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Owns transport keys, fixed HTTPS actions and atomic storage; Core independently enforces licensing.</summary>
  internal static partial class LicenseRuntime {
    internal const string StateKey = "license:closed:state:v1";
    internal const string CreatedKey = "license:closed:created:v1";
    private const string RegionalConsentKey = "legal:regional-consent:v1";
    private static readonly byte[] RegionalConsentEntropy = Encoding.ASCII.GetBytes("Fast.RegionalConsent.v1");
    private static readonly SemaphoreSlim NetworkGate = new SemaphoreSlim(1, 1);
    private static readonly CancellationTokenSource Lifetime = new CancellationTokenSource();
    private static Timer timer;
    private static readonly object DueVerificationGate = new object();
    private static Task dueVerification = Task.CompletedTask;
    private static long nextAccountlessGrantCheck;
    private static bool backgroundCheckUnavailable;
    private static long nextExpiredRestoreCheck;
    private static AccountStatus refusedRestoreAccount;
    private static string refusedRestoreAuthId;
    private static WeakReference restrictionWindow;
    private static int runtimeGoogleReconciliationRunning;
    private static bool freeLimitWindowShown;
    private const string FreeLimitNoticeTag = "license-free-limit-bg";
    private static readonly I18nText FreeLimitNotice = new I18nText(
      "Free uses exhausted. They reset in 2 hours. Subscribe for unlimited use.",
      "免费次数已用完，2 小时后恢复，订阅享无限畅用",
      "免費次數已用完，2 小時後恢復，訂閱享無限暢用",
      "Has agotado los usos gratis. Se restablecen en 2 horas. Suscríbete para un uso ilimitado.",
      "無料利用回数を使い切りました。2 時間後に回復します。登録すると回数制限なく使えます。",
      "Kostenlose Nutzungen aufgebraucht. In 2 Stunden wieder verfügbar. Mit Abo unbegrenzt nutzen.",
      "Vous avez épuisé vos utilisations gratuites. Elles se renouvellent dans 2 heures. Abonnez-vous pour un accès illimité.",
      "무료 사용 횟수를 모두 소진했습니다. 2시간 후 다시 이용할 수 있으며, 구독하면 무제한으로 이용할 수 있습니다.");
    private static byte[] settledMeterContextHash;
    private static readonly object SearchPreparationGate = new object();
    private static Task searchPreparation;
    private static long searchPreparationStarted;
    private const int UsageCheckpointMilliseconds = 60000;
    private static PendingUsage pendingUsage;
    private static bool usagePersistenceConfigured;
    private static readonly Timer usageCheckpointTimer = new Timer(_ => CheckpointUsageFromTimer(), null,
      Timeout.Infinite, Timeout.Infinite);

    /// <summary>Keeps only Core-issued opaque bytes and their exact durable baseline until the fixed checkpoint.</summary>
    private sealed class PendingUsage {
      internal readonly LicenseContext Context;
      internal readonly byte[] Bytes, Baseline;
      internal readonly string Database;
      internal readonly long Started;

      /// <summary>Owns an immutable snapshot independently of the Core response returned to a caller.</summary>
      internal PendingUsage(LicenseContext context, byte[] baseline, string database, long started) {
        Context = new LicenseContext { Protector = context.Protector, State = context.State,
          ConfigurationHash = context.ConfigurationHash };
        Bytes = EncodeContext(Context, TransportHash(baseline));
        if (Bytes.Length > LicenseContext.MaxContextBytes) throw new InvalidDataException("LicensePersistenceUnavailable");
        Baseline = baseline;
        Database = database;
        Started = started;
      }
    }

    /// <summary>Uses a canonical database identity without initializing the normal store on read-only trust paths.</summary>
    private static string UsageDatabase(SQLiteConnection db) {
      return Path.GetFullPath(new SQLiteConnectionStringBuilder(db.ConnectionString).DataSource);
    }

    /// <summary>Never overlays a different database or a changed durable envelope.</summary>
    private static bool MatchesUsageBaseline(PendingUsage pending, SQLiteConnection db, byte[] saved) {
      return pending != null && saved != null &&
        string.Equals(pending.Database, UsageDatabase(db), StringComparison.OrdinalIgnoreCase) &&
        pending.Baseline.SequenceEqual(saved);
    }

    /// <summary>Supplies the latest opaque revision while preserving detection of disk changes and rollback.</summary>
    private static byte[] ResolveUsageState(SQLiteConnection db, byte[] saved) {
      var pending = Volatile.Read(ref pendingUsage);
      return MatchesUsageBaseline(pending, db, saved) ? pending.Bytes : saved;
    }

    /// <summary>Tests a fixed monotonic deadline; subsequent invocations never move it.</summary>
    private static bool UsageCheckpointDue(PendingUsage pending) {
      return pending != null && (Stopwatch.GetTimestamp() - pending.Started) * 1000 / Stopwatch.Frequency >=
        UsageCheckpointMilliseconds;
    }

    /// <summary>Schedules the current batch's original deadline, or disables the timer while clean.</summary>
    private static void ScheduleUsageCheckpoint(PendingUsage failed = null) {
      lock (usageCheckpointTimer) {
        var pending = Volatile.Read(ref pendingUsage);
        if (pending == null || Lifetime.IsCancellationRequested) {
          usageCheckpointTimer.Change(Timeout.Infinite, Timeout.Infinite);
          return;
        }
        var elapsed = (Stopwatch.GetTimestamp() - pending.Started) * 1000 / Stopwatch.Frequency;
        var remaining = elapsed >= UsageCheckpointMilliseconds && failed != null &&
          pending.Started == failed.Started && pending.Database == failed.Database
          ? UsageCheckpointMilliseconds
          : (int)Math.Max(1, UsageCheckpointMilliseconds - Math.Min(UsageCheckpointMilliseconds, elapsed));
        usageCheckpointTimer.Change(remaining, Timeout.Infinite);
      }
    }

    /// <summary>Retains a failed checkpoint for retry; overdue metered calls must save before further execution.</summary>
    private static void CheckpointUsageFromTimer() {
      var failed = Volatile.Read(ref pendingUsage);
      try { FlushUsageCheckpoint(false); }
      catch (Exception error) {
        try { Log.ErrorOnlyLog("License usage checkpoint failed: " + error.GetType().Name); }
        catch { }
        ScheduleUsageCheckpoint(failed);
      }
    }

    /// <summary>Saves the latest opaque state before shutdown, or when its original deadline is due.</summary>
    internal static void FlushUsageCheckpoint(bool force = true) {
      if (Volatile.Read(ref pendingUsage) == null && (!force || !Volatile.Read(ref usagePersistenceConfigured))) return;
      SqliteStore.ProtectedTransaction((db, transaction) => {
        var pending = Volatile.Read(ref pendingUsage);
        if (pending == null || !force && !UsageCheckpointDue(pending)) return null;
        var saved = SqliteStore.ReadProtectedBlob(db, transaction, StateKey);
        if (MatchesUsageBaseline(pending, db, saved)) WriteContext(db, transaction, pending.Context);
        return pending;
      }, completed => {
        if (completed != null) Interlocked.CompareExchange(ref pendingUsage, null, completed);
        ScheduleUsageCheckpoint();
      });
    }

    /// <summary>Prepares the existing local license at search intent, without consuming usage or starting network work.</summary>
    internal static bool QueueSearchPreparation() {
      if (Lifetime.IsCancellationRequested) return false;
      lock (SearchPreparationGate) {
        var now = Stopwatch.GetTimestamp();
        if (searchPreparation != null && (!searchPreparation.IsCompleted ||
            (now - searchPreparationStarted) * 1000 / Stopwatch.Frequency < 10000)) return false;
        searchPreparationStarted = now;
        searchPreparation = Task.Run(() => {
          var clock = Stopwatch.StartNew();
          var status = "cancelled";
          try {
            if (!Lifetime.IsCancellationRequested) {
              var response = Persist(context => CoreClient.LicenseSession(new LicenseSessionRequest {
                Operation = LicenseSessionOperation.Inspect, Context = context
              }), reuseSettledContext: true, deferUsageWrites: true);
              status = response.AllowsExecution() ? "ok" : "denied";
              StartupNavigation.UpdateSubscriptionOffer(response);
            }
          } catch { status = "failed"; }
          finally {
            try {
              if (MainWindow.IsSearchTimingEnabled) Log.log.Info("SEARCH-KEY-PREPARE phaseMs=" +
                clock.ElapsedMilliseconds + ";status=" + status);
            } catch { }
          }
        });
        return true;
      }
    }

    /// <summary>Connects concrete metered operations to the host's existing serialized SQLite transaction.</summary>
    internal static void Configure() {
      settledMeterContextHash = null;
      Volatile.Write(ref usagePersistenceConfigured, true);
      CoreClient.ConfigureLicensePersistence(operation => PersistTransport(
        (db, transaction, context, transport) => operation(context),
        reuseSettledContext: true, deferUsageWrites: true, needsTransport: false));
    }

    /// <summary>Recognizes only exact ciphertext already returned without pending state by a real metered Core decision.</summary>
    private static bool MatchesSettledMeterContext(LicenseContext context, string transportHash) {
      var settled = settledMeterContextHash;
      return settled != null && context != null && settled.SequenceEqual(MeterContextHash(EncodeContext(context, transportHash)));
    }

    /// <summary>Retains only a fingerprint of the complete opaque context, never a key or authorization verdict.</summary>
    private static byte[] MeterContextHash(byte[] row) {
      using (var hash = SHA256.Create()) return hash.ComputeHash(row);
    }

    /// <summary>Starts host-owned due checks derived only from authenticated receipts and the local clock.</summary>
    internal static void Start() {
      if (timer != null) return;
      timer = new Timer(_ => { _ = CheckDueAsync(); }, null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    /// <summary>Stops future network actions before the host shuts down its Core session.</summary>
    internal static void Stop() {
      timer?.Dispose();
      timer = null;
      Task preparation;
      lock (SearchPreparationGate) {
        Lifetime.Cancel();
        preparation = searchPreparation;
      }
      preparation?.GetAwaiter().GetResult();
      WaitForInteractiveAccountCheck();
      WaitForGoogleManagementWatch();
      ScheduleUsageCheckpoint();
      FlushUsageCheckpoint();
    }

    /// <summary>Runs one fixed session action and commits its returned ciphertext before returning.</summary>
    internal static LicenseSessionResponse Perform(LicenseSessionOperation operation,
      LicenseRegion region = LicenseRegion.China, string response = null, int httpStatus = 0, string challenge = null) {
      if (operation == LicenseSessionOperation.BeginLogin) {
        using var recipient = new LicenseTransportCodec.NewRecipient();
        return BeginLogin(region, recipient);
      }
      if (operation == LicenseSessionOperation.CommitPending) {
        return SqliteStore.ProtectedTransaction((db, transaction) => {
          RecoverContext(db, transaction, true, out var recovered, out _, explicitCommit: true);
          return recovered;
        });
      }
      if (operation == LicenseSessionOperation.ClearAuthorization) {
        return PersistTransport((db, transaction, context, transport) => ClearAuthorization(db, transaction, context, transport, region));
      }
      return Persist(context => CoreClient.LicenseSession(new LicenseSessionRequest {
        Operation = operation, Context = context, Region = region, Response = response,
        HttpStatus = httpStatus, Challenge = challenge
      }),
        reuseSettledContext: operation == LicenseSessionOperation.Inspect,
        deferUsageWrites: operation == LicenseSessionOperation.Inspect);
    }

    /// <summary>Clears regional grants and pending recipients while retaining the authenticated usage ledger and consent.</summary>
    private static LicenseSessionResponse ClearAuthorization(SQLiteConnection db, SQLiteTransaction transaction,
      LicenseContext context, LicenseTransportState transport, LicenseRegion region) {
      var cleared = CoreClient.LicenseSession(new LicenseSessionRequest {
        Operation = LicenseSessionOperation.ClearAuthorization, Context = context, Region = region
      });
      if (cleared.HasAuthorization || (cleared.Status != LicenseAccessStatus.Free && cleared.Status != LicenseAccessStatus.FreeLimitReached))
        throw new LicenseAccessException(cleared.Status, cleared.PreviouslySubscribed);
      cleared.Context = WriteTransport(db, transaction, cleared.Context,
        new LicenseTransportState { LastClock = HostNow(transport), FirstUseConsent = transport.FirstUseConsent });
      Interlocked.Increment(ref paymentAuthorizationGeneration);
      return cleared;
    }

    /// <summary>Persists the exact caller-owned login recipient after checking the current authorization boundary.</summary>
    private static LicenseSessionResponse BeginLogin(LicenseRegion region, LicenseTransportCodec.NewRecipient recipient,
      LicenseTransportKey existingKey = null, Action<string, LicenseContext, LicenseTransportState> validate = null) {
      return PersistTransport((db, transaction, context, transport) => {
        if (validate != null) validate(UsageDatabase(db), context, transport);
        transport.Requests.RemoveAll(value => value.Region == region);
        var pending = new LicenseTransportRequest { Region = region, Kind = 1, Key = existingKey ?? recipient.Create() };
        transport.Requests.Add(pending);
        var request = new LicenseSessionRequest {
          Operation = LicenseSessionOperation.BeginLogin, Context = context, Region = region, ResponseKeyModulus = pending.Key.Modulus
        };
        var prepared = CoreClient.LicenseSession(request);
        if (prepared.Status == LicenseAccessStatus.Pending && validate == null) {
          // A lost legacy envelope can leave an independently signed pending decision without its Host copy.
          var committed = CoreClient.LicenseSession(new LicenseSessionRequest {
            Operation = LicenseSessionOperation.CommitPending, Context = prepared.Context, Region = region
          });
          if (!committed.PendingCommitted) throw new LicenseAccessException(committed.Status, committed.PreviouslySubscribed);
          request.Context = committed.Context;
          prepared = CoreClient.LicenseSession(request);
        }
        if (prepared.Status != LicenseAccessStatus.OnlineRequired)
          throw new LicenseAccessException(prepared.Status, prepared.PreviouslySubscribed);
        prepared.Context = WriteTransport(db, transaction, prepared.Context, transport);
        recipient.Keep();
        Interlocked.Increment(ref paymentAuthorizationGeneration);
        return prepared;
      });
    }

    /// <summary>Recovers pending verified responses before any network action or command can run.</summary>
    private static LicenseContext ReadContext(SQLiteConnection db, SQLiteTransaction transaction, bool initialize) {
      return RecoverContext(db, transaction, initialize, out _, out _);
    }

    /// <summary>Refuses structurally invalid persisted state while leaving SQLite and IPC failures distinguishable.</summary>
    private static byte[] ReadOperationState(SQLiteConnection db, SQLiteTransaction transaction) {
      try { return SqliteStore.ReadProtectedBlob(db, transaction, StateKey); }
      catch (InvalidDataException) { throw new LicenseAccessException(LicenseAccessStatus.LoginRequired); }
    }

    /// <summary>Authenticates the original license, migrates legacy custody, and reconciles any staged receipt atomically.</summary>
    private static LicenseContext RecoverContext(SQLiteConnection db, SQLiteTransaction transaction, bool initialize,
      out LicenseSessionResponse recovered, out LicenseTransportState transport, bool reuseSettledContext = false, bool explicitCommit = false,
      bool recoverStaged = true) {
      var saved = ResolveUsageState(db, ReadOperationState(db, transaction));
      var hash = ConfigurationHash(db, transaction);
      if (saved == null) {
        if (!initialize || SqliteStore.ReadProtectedBlob(db, transaction, CreatedKey) != null ||
            SqliteStore.ReadProtectedBlob(db, transaction, LicenseTransportStore.StoreKey) != null)
          throw new LicenseAccessException(LicenseAccessStatus.LoginRequired);
        recovered = CoreClient.LicenseSession(new LicenseSessionRequest {
          Operation = LicenseSessionOperation.Initialize, Context = new LicenseContext { ConfigurationHash = hash }
        });
        transport = new LicenseTransportState();
        recovered.Context = WriteTransport(db, transaction, recovered.Context, transport);
        SqliteStore.WriteProtectedBlob(db, transaction, CreatedKey, new byte[] { 1 });
        return recovered.Context;
      }
      LicenseContext context;
      string expectedHash;
      try { context = ParseContext(saved, out expectedHash); }
      catch (Exception error) when (error is JsonException || error is InvalidDataException || error is DecoderFallbackException) {
        throw new LicenseAccessException(LicenseAccessStatus.LoginRequired);
      }
      if (!context.Validate() || context.ConfigurationHash != hash)
        throw new LicenseAccessException(LicenseAccessStatus.LoginRequired);
      if (expectedHash != null && reuseSettledContext && MatchesSettledMeterContext(context, expectedHash)) {
        recovered = null;
        transport = null;
        return context;
      }
      context = MigrateTransport(db, transaction, context, expectedHash, out transport);
      var staged = transport.Requests.SingleOrDefault(value => value.StagedReceipt != null);
      if (!recoverStaged || (staged == null && !explicitCommit)) {
        if (recoverStaged && transport.Sessions.Count == 0 && transport.Requests.Count == 0 &&
            SqliteStore.ReadProtectedBlob(db, transaction, FreshAccountLoginRequiredKey)?.SequenceEqual(new byte[] { 1 }) == true) {
          recovered = RestoreFreeWithFreshLoginRequired(db, transaction, context, transport, LicenseRegion.China);
          return recovered.Context;
        }
        recovered = null;
        return context;
      }
      LicenseReceipt receipt = null, previousReceipt = null;
      if (staged != null) {
        receipt = LicenseTransportCodec.ReadReceipt(staged.StagedReceipt, staged.Key, staged.Region,
          LicenseServiceClient.LoadConfiguration().GetPublicKeys(staged.Region));
        previousReceipt = ValidateTransportReceipt(transport, staged, receipt);
      }
      recovered = CoreClient.LicenseSession(new LicenseSessionRequest {
        Operation = LicenseSessionOperation.CommitPending, Context = context
      });
      if (staged != null && recovered.PendingCommitted) {
        CommitTransportReceipt(transport, staged, receipt);
        if (receipt.Kind == 3 && (previousReceipt?.RegisteredRegion == LicenseRegion.China ||
            IsAccountMissingForGrantCheck(db, transaction))) {
          recovered = RestoreFreeWithFreshLoginRequired(db, transaction, recovered.Context, transport, staged.Region);
          recovered.PendingCommitted = true;
        } else recovered.Context = WriteTransport(db, transaction, recovered.Context, transport);
      } else if (staged?.Kind == 2 && recovered.Status == LicenseAccessStatus.LoginRequired &&
          !recovered.HasAuthorization && context.State != recovered.Context.State) {
        // Core invalidated the paid chain. Persist both halves and require fresh provider authentication.
        transport.Sessions.Clear();
        transport.Requests.Clear();
        recovered.Context = WriteTransport(db, transaction, recovered.Context, transport);
        SqliteStore.WriteProtectedBlob(db, transaction, FreshAccountLoginRequiredKey, new byte[] { 1 });
      } else {
        if (staged != null)
          throw new LicenseAccessException(LicenseAccessStatus.LoginRequired);
        if (context.State != recovered.Context.State || context.Protector != recovered.Context.Protector)
          WriteContext(db, transaction, recovered.Context);
      }
      return recovered.Context;
    }

    /// <summary>Reopens the protected free meter while keeping the withdrawn login blocked.</summary>
    private static LicenseSessionResponse RestoreFreeWithFreshLoginRequired(SQLiteConnection db, SQLiteTransaction transaction,
      LicenseContext context, LicenseTransportState transport, LicenseRegion region) {
      var result = ClearAuthorization(db, transaction, context, transport, region);
      SqliteStore.WriteProtectedBlob(db, transaction, FreshAccountLoginRequiredKey, new byte[] { 2 });
      return result;
    }

    /// <summary>Migrates an existing authenticated row without advancing any pending account decision or usage clock.</summary>
    internal static LicenseContext MigrateExistingTransport(SQLiteConnection db, SQLiteTransaction tx) {
      var context = ReadExistingScriptContext(db, tx);
      var hash = TransportHash(ReadExistingBlob(db, tx, StateKey, LicenseContext.MaxContextBytes));
      return MigrateTransport(db, tx, context, hash, out _);
    }

    /// <summary>Replaces old custody only after authenticating and reading back the original license with its new transport.</summary>
    private static LicenseContext MigrateTransport(SQLiteConnection db, SQLiteTransaction tx, LicenseContext context,
      string expectedHash, out LicenseTransportState transport) {
      transport = LicenseTransportStore.Read(context, expectedHash);
      if (transport != null) return context;
      try { transport = LicenseTransportStore.ReadExisting(db, tx); }
      catch (LicenseTransportStore.UnprotectException) { transport = null; }
      if (transport == null) transport = new LicenseTransportState();
      else {
        ValidateLegacyReceipts(transport);
        LicenseTransportStore.MigrateKeys(transport);
      }
      context = WriteTransport(db, tx, context, transport);
      LicenseTransportStore.DeleteLegacy(db, tx);
      return context;
    }

    /// <summary>Keeps real-time Core decisions separate from the bounded usage checkpoint interval.</summary>
    private static LicenseSessionResponse Persist(Func<LicenseContext, LicenseSessionResponse> operation,
      bool reuseSettledContext = false, bool deferUsageWrites = false) {
      return PersistTransport((db, transaction, context, transport) => operation(context), reuseSettledContext,
        deferUsageWrites, needsTransport: false);
    }

    /// <summary>Serializes current Core decisions, checkpoints ordinary usage, and commits security changes immediately.</summary>
    private static LicenseSessionResponse PersistTransport(
      Func<SQLiteConnection, SQLiteTransaction, LicenseContext, LicenseTransportState, LicenseSessionResponse> operation,
      bool reuseSettledContext = false, bool deferUsageWrites = false,
      bool needsTransport = true) {
      var inputTimingPhase = InputTiming.Point("license-transaction-wait-begin");
      PendingUsage previousPending = null, nextPending = null;
      byte[] settledCandidate = null;
      return SqliteStore.ProtectedTransaction((db, transaction) => {
        if (Lifetime.IsCancellationRequested) throw new InvalidOperationException("LicensePersistenceUnavailable");
        inputTimingPhase = InputTiming.Point("license-transaction-acquired", inputTimingPhase);
        previousPending = Volatile.Read(ref pendingUsage);
        if (deferUsageWrites && UsageCheckpointDue(previousPending) &&
            MatchesUsageBaseline(previousPending, db, ReadOperationState(db, transaction)))
          WriteContext(db, transaction, previousPending.Context);
        LicenseContext context;
        LicenseTransportState transport;
        try {
          context = RecoverContext(db, transaction, true, out _, out transport, reuseSettledContext && !needsTransport);
        } catch (LicenseTransportStore.CommitmentException) {
          throw new LicenseAccessException(LicenseAccessStatus.LoginRequired);
        }
        inputTimingPhase = InputTiming.Point("license-recover-end", inputTimingPhase);
        if (reuseSettledContext) settledMeterContextHash = null;
        inputTimingPhase = InputTiming.Point("license-core-decision-begin", inputTimingPhase);
        var decision = operation(db, transaction, context, transport);
        inputTimingPhase = InputTiming.Point("license-core-decision-end", inputTimingPhase);
        if (decision?.Context == null || !decision.Context.Validate() ||
            decision.Context.ConfigurationHash != context.ConfigurationHash)
          throw new InvalidDataException("LicensePersistenceUnavailable");
        if (deferUsageWrites && decision.AllowsExecution()) {
          var saved = SqliteStore.ReadProtectedBlob(db, transaction, StateKey);
          var started = MatchesUsageBaseline(previousPending, db, saved) ? previousPending.Started : Stopwatch.GetTimestamp();
          var pending = new PendingUsage(decision.Context, saved, UsageDatabase(db), started);
          if (reuseSettledContext) settledCandidate = MeterContextHash(pending.Bytes);
          if (!pending.Bytes.SequenceEqual(saved)) nextPending = pending;
        } else WriteContext(db, transaction, decision.Context);
        inputTimingPhase = InputTiming.Point(nextPending == null ? "license-state-write-end" : "license-state-queued", inputTimingPhase);
        // Custom trust transactions can start as soon as SQLite commits; expose their current revision before releasing its lock.
        if (nextPending != null) {
          Volatile.Write(ref pendingUsage, nextPending);
          ScheduleUsageCheckpoint();
        }
        return decision;
      }, response => {
        Volatile.Write(ref pendingUsage, nextPending);
        ScheduleUsageCheckpoint();
        InputTiming.Point("license-transaction-commit-end", inputTimingPhase);
        if (reuseSettledContext) settledMeterContextHash = settledCandidate;
      }, () => {
        if (nextPending != null && ReferenceEquals(Interlocked.CompareExchange(ref pendingUsage, previousPending, nextPending), nextPending))
          ScheduleUsageCheckpoint(previousPending);
      });
    }

    /// <summary>Stores a new sealed transport and its independent Host commitment in the original licensing row.</summary>
    private static LicenseContext WriteTransport(SQLiteConnection db, SQLiteTransaction transaction, LicenseContext context,
      LicenseTransportState transport, bool updateCacheStamp = true) {
      var next = LicenseTransportStore.Seal(context, transport, out var hash);
      WriteContext(db, transaction, next, updateCacheStamp, hash);
      return next;
    }

    /// <summary>Reads the local commitment outside the IPC contract.</summary>
    private static string TransportHash(byte[] bytes) {
      if (bytes == null) return null;
      ParseContext(bytes, out var hash);
      return hash;
    }

    /// <summary>Separates Host-owned metadata from the bounded closed IPC context.</summary>
    private static LicenseContext ParseContext(byte[] bytes, out string hash) {
      if (bytes.Length > LicenseContext.MaxContextBytes) throw new InvalidDataException("LicensePersistenceUnavailable");
      var json = LicenseServiceClient.ParseJson(new UTF8Encoding(false, true).GetString(bytes));
      var property = json.Property("HostTransportHash");
      hash = null;
      if (property != null) {
        if (property.Value.Type != JTokenType.String || !LicenseVerificationRequest.ValidBase64((string)property.Value, 32, 32))
          throw new LicenseTransportStore.CommitmentException();
        hash = (string)property.Value;
        property.Remove();
      }
      return json.ToObject<LicenseContext>(JsonSerializer.Create(new JsonSerializerSettings {
        MissingMemberHandling = MissingMemberHandling.Error, MaxDepth = 4
      }));
    }

    /// <summary>Preserves the locally verified transport commitment across all closed state revisions.</summary>
    private static byte[] EncodeContext(LicenseContext context, string hash) {
      var json = JObject.FromObject(context);
      if (hash != null) json["HostTransportHash"] = hash;
      var bytes = Encoding.UTF8.GetBytes(json.ToString(Formatting.None));
      if (bytes.Length > LicenseContext.MaxContextBytes) throw new InvalidDataException("LicensePersistenceUnavailable");
      return bytes;
    }

    /// <summary>Stores only an opaque closed envelope and confirms the exact bytes before commit.</summary>
    private static void WriteContext(SQLiteConnection db, SQLiteTransaction transaction, LicenseContext context, bool updateCacheStamp = true, string transportHash = null) {
      byte[] previous;
      try { previous = SqliteStore.ReadProtectedBlob(db, transaction, StateKey); }
      catch (InvalidDataException) { previous = null; }
      var bytes = EncodeContext(context, transportHash ?? TransportHash(previous));
      if (settledMeterContextHash != null && !settledMeterContextHash.SequenceEqual(MeterContextHash(bytes))) settledMeterContextHash = null;
      SqliteStore.WriteProtectedBlob(db, transaction, StateKey, bytes);
      var written = SqliteStore.ReadProtectedBlob(db, transaction, StateKey);
      if (written == null || !bytes.SequenceEqual(written)) throw new InvalidDataException("LicensePersistenceUnavailable");
      if (updateCacheStamp && (previous == null || !previous.SequenceEqual(bytes))) WriteCommandCacheStamp(bytes);
    }

    /// <summary>Requires parsed input-command caches to match the current opaque licensing revision.</summary>
    internal static bool CanUseCommandCache() {
      try {
        return SqliteStore.ProtectedTransaction((db, transaction) => {
          var state = SqliteStore.ReadProtectedBlob(db, transaction, StateKey);
          var path = Path.Combine(App.binDirectory, "data", "in-license.state");
          return state != null && File.Exists(path) && new FileInfo(path).Length == 32 &&
            File.ReadAllBytes(path).SequenceEqual(CommandCacheStamp(state));
        });
      } catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
          error is InvalidDataException || error is SQLiteException) {
        return false;
      }
    }

    /// <summary>Records a rebuilt command cache without changing authorization or usage.</summary>
    internal static void CommitCommandCache() {
      try {
        SqliteStore.ProtectedTransaction((db, transaction) => {
          var state = SqliteStore.ReadProtectedBlob(db, transaction, StateKey);
          if (state != null) WriteCommandCacheStamp(state);
          return true;
        });
      } catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
          error is InvalidDataException || error is SQLiteException) { }
    }

    /// <summary>Derives only rebuildable cache metadata from the sealed state, without decrypting it.</summary>
    private static byte[] CommandCacheStamp(byte[] state) {
      using (var sha = SHA256.Create()) return sha.ComputeHash(state);
    }

    /// <summary>Atomically advances cache metadata; a failed write merely requires cache rebuilding.</summary>
    private static void WriteCommandCacheStamp(byte[] state) {
      var path = Path.Combine(App.binDirectory, "data", "in-license.state");
      var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(temporary, CommandCacheStamp(state));
        if (File.Exists(path)) File.Replace(temporary, path, null);
        else File.Move(temporary, path);
      } catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) {
        // ponytail: this is soft rollback coupling; a full database-and-cache restore still requires server rolling verification.
      } finally {
        try { if (File.Exists(temporary)) File.Delete(temporary); }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { }
      }
    }

    /// <summary>Hashes the complete settings ciphertext without opening its configuration contents.</summary>
    private static string ConfigurationHash(SQLiteConnection db, SQLiteTransaction transaction) {
      using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(
        SqliteStore.ReadProtectedBlob(db, transaction, ProtectedSettingsStore.SettingsKey) ?? Array.Empty<byte>()));
    }

    /// <summary>Changes only the configuration commitment in the same transaction as a settings write.</summary>
    internal static void ChangeConfiguration(SQLiteConnection db, SQLiteTransaction transaction, byte[] settingsCipher) {
      if (SqliteStore.ReadProtectedBlob(db, transaction, StateKey) == null) return;
      var context = SettingsService.MeasureCommit("license-recover", () => ReadContext(db, transaction, false));
      string hash;
      using (var sha = SHA256.Create()) hash = Convert.ToBase64String(sha.ComputeHash(settingsCipher));
      var response = SettingsService.MeasureCommit("license-change", () => CoreClient.LicenseSession(new LicenseSessionRequest {
        Operation = LicenseSessionOperation.ChangeConfiguration, Context = context, NewConfigurationHash = hash
      }));
      SettingsService.MeasureCommit("license-write", () => WriteContext(db, transaction, response.Context));
    }

    /// <summary>Authenticates script trust inside the same transaction as the caller's configuration rows.</summary>
    internal static void CommitScriptTrust(SQLiteConnection db, SQLiteTransaction transaction,
      string currentHash, string nextHash = null) {
      // Script transactions must not run licensing migration/CommitPending before their own Core operation.
      var context = ReadExistingScriptContext(db, transaction);
      var response = CoreClient.ScriptAuthorization(new ScriptAuthorizationRequest {
        Operation = nextHash == null ? ScriptAuthorizationOperation.Inspect : ScriptAuthorizationOperation.ChangeTrustedSet,
        Context = context, TrustedSetHash = currentHash, NewTrustedSetHash = nextHash
      });
      // Broker also requires Core's exact-retry guarantee. Missing support remains fail-closed.
      // Keep the old cache stamp until the existing cache rebuild path commits a new one.
      WriteContext(db, transaction, response.Context, updateCacheStamp: false);
    }

    /// <summary>
    /// Obtains the existing Core-validated trust envelope without writing or initializing anything.
    /// The fixed configuration effect persists these exact bytes in its caller-owned SQLite transaction.
    /// Core must support read-only Inspect and exact accepted-request replay after host rollback.
    /// </summary>
    internal static byte[] StageExistingScriptTrust(SQLiteConnection db, SQLiteTransaction transaction,
      string currentHash, string nextHash = null, Action<string> bindExactRequest = null) {
      var request = new ScriptAuthorizationRequest {
        Operation = nextHash == null ? ScriptAuthorizationOperation.Inspect : ScriptAuthorizationOperation.ChangeTrustedSet,
        Context = ReadExistingScriptContext(db, transaction), TrustedSetHash = currentHash, NewTrustedSetHash = nextHash
      };
      // Verified Core replay is bounded to its live 64-entry cache with output still current.
      // Capture every serialized request field before the first call; reject any changed retry.
      // This does not grant replay after Core/Broker restart or cache eviction.
      bindExactRequest?.Invoke(JsonConvert.SerializeObject(request));
      var response = CoreClient.ScriptAuthorization(request);
      // CoreClient validates Accepted, ExactRetrySupported, hash binding and envelope consistency.
      var bytes = EncodeContext(response.Context, TransportHash(ReadExistingBlob(db, transaction, StateKey, LicenseContext.MaxContextBytes)));
      if (bytes.Length == 0 || bytes.Length > LicenseContext.MaxContextBytes) throw new InvalidDataException("LicensePersistenceUnavailable");
      return bytes;
    }

    /// <summary>Read-only exact request description; does not call Core or initialize custody.</summary>
    internal static string DescribeExistingScriptTrustRequest(SQLiteConnection db, SQLiteTransaction transaction, string currentHash, string nextHash) {
      return JsonConvert.SerializeObject(new ScriptAuthorizationRequest {
        Operation = nextHash == null ? ScriptAuthorizationOperation.Inspect : ScriptAuthorizationOperation.ChangeTrustedSet,
        Context = ReadExistingScriptContext(db, transaction), TrustedSetHash = currentHash, NewTrustedSetHash = nextHash
      });
    }

    /// <summary>Authenticates a read-only trust snapshot without initialization, persistence or cache changes.</summary>
    internal static void VerifyScriptTrust(SQLiteConnection db, SQLiteTransaction transaction, string currentHash) {
      var phase = "trust-context";
      var watch = Stopwatch.StartNew();
      try {
        var context = ReadExistingScriptContext(db, transaction);
        phase = "trust-core";
        CoreClient.ScriptAuthorization(new ScriptAuthorizationRequest {
          Operation = ScriptAuthorizationOperation.Inspect, Context = context,
          TrustedSetHash = currentHash
        });
      } catch {
        ConfigurationRuntimeEffects.TraceTiming("verifyScriptTrust", 0, watch.ElapsedMilliseconds,
          "PROTECTED_CONFIG_INVALID", phase, "PROTECTED_CONFIG_INVALID");
        // A failed attempted protected-root verification is never evidence that this is an
        // older/unavailable Host. In particular, deletion of a committed copy barrier must
        // not send a fresh Node session into legacy/developer fallback before capabilities.
        throw new ConfigurationProtectedDigest.InvalidProtectedConfigurationException();
      }
    }

    /// <summary>Reads persisted BLOBs without entering SqliteStore's migration/schema static initializer.</summary>
    internal static byte[] ReadExistingBlob(SQLiteConnection db, SQLiteTransaction transaction, string name, int limit) {
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "SELECT k.type,k.expires_at,length(s.value),s.value FROM store_strings s " +
          "LEFT JOIN store_keys k ON k.name=s.name WHERE s.name=@name";
        command.Parameters.AddWithValue("@name", name);
        using (var reader = command.ExecuteReader()) {
          if (reader.Read()) {
            if (reader.IsDBNull(0) || reader.GetString(0) != "string" || !reader.IsDBNull(1) ||
                reader.IsDBNull(2) || reader.GetInt64(2) > limit || !(reader[3] is byte[] bytes) || bytes.Length > limit)
              throw new InvalidDataException("ProtectedRecordInvalid");
            return bytes;
          }
        }
        command.CommandText = "SELECT COUNT(*) FROM store_keys WHERE name=@name";
        if (Convert.ToInt64(command.ExecuteScalar()) != 0) throw new InvalidDataException("ProtectedRecordInvalid");
        return null;
      }
    }

    /// <summary>Reads original meter totals independently of transport health, under the checkpoint's store lock.</summary>
    internal static LicenseUsageInspectionResponse InspectExistingUsage(out bool transportReadable) {
      transportReadable = false;
      lock (ProtectedStoreGate.Sync) {
        var options = new SQLiteConnectionStringBuilder {
          DataSource = CredentialVault.ExistingDatabasePath, ReadOnly = true, FailIfMissing = true, Pooling = false
        };
        using (var db = new SQLiteConnection(options.ToString())) {
          db.Open();
#pragma warning disable 618
          using (var transaction = db.BeginTransaction(true)) {
#pragma warning restore 618
            var meter = CoreClient.InspectLicenseUsage(ReadExistingScriptContext(db, transaction));
            if (meter.Authenticated) {
              try { transportReadable = ReadExistingTransport(db, transaction) != null; }
              catch (Exception error) when (IsInvalidResponse(error) || error is SQLiteException || error is CoreRequestException || error is TimeoutException ||
                error is ArgumentException || error is InvalidCastException || error is OverflowException ||
                error is System.Security.SecurityException) { }
            }
            return meter;
          }
        }
      }
    }

    /// <summary>Observes embedded or historical custody without migrating either one.</summary>
    internal static LicenseTransportState ReadExistingTransport(SQLiteConnection db, SQLiteTransaction tx) {
      var bytes = ResolveUsageState(db, ReadExistingBlob(db, tx, StateKey, LicenseContext.MaxContextBytes));
      var context = ParseContext(bytes, out var hash);
      return LicenseTransportStore.Read(context, hash) ?? LicenseTransportStore.ReadExisting(db, tx);
    }

    /// <summary>Reads the latest opaque licensing revision without initializing or migrating custody.</summary>
    private static LicenseContext ReadExistingScriptContext(SQLiteConnection db, SQLiteTransaction transaction) {
      var saved = ReadExistingBlob(db, transaction, StateKey, LicenseContext.MaxContextBytes);
      saved = ResolveUsageState(db, saved);
      if (saved == null || saved.Length > LicenseContext.MaxContextBytes)
        throw new InvalidDataException("ScriptAuthorizationRequiresInitializedLicenseState");
      var context = ParseContext(saved, out _);
      string configurationHash;
      using (var sha = SHA256.Create()) configurationHash = Convert.ToBase64String(sha.ComputeHash(
        ReadExistingBlob(db, transaction, ProtectedSettingsStore.SettingsKey, 65 * 1024 * 1024) ?? Array.Empty<byte>()));
      if (context == null || !context.Validate() || context.ConfigurationHash != configurationHash)
        throw new InvalidDataException("ScriptAuthorizationContextInvalid");
      return context;
    }

    /// <summary>Chooses the due writer chain without using a stale backup to poll a healthy registered region.</summary>
    private static LicenseRegion? SelectDueVerificationRegion(LicenseRegion? primary, LicenseRegion? backup,
      bool primaryDue, bool primaryInBackoff, bool backupDue) {
      if (primaryDue) return primary;
      if (backupDue && (!primary.HasValue || primaryInBackoff)) return backup;
      return null;
    }

    /// <summary>Lets the timer and subscription window share the same authorization verification.</summary>
    internal static Task CheckDueAsync() {
      lock (DueVerificationGate) {
        if (dueVerification.IsCompleted && !Lifetime.IsCancellationRequested)
          dueVerification = Task.Run(CheckDueCoreAsync);
        return dueVerification;
      }
    }

    /// <summary>Checks persisted deadlines and revalidates a paid grant after its account becomes unavailable.</summary>
    private static async Task CheckDueCoreAsync() {
      try {
        string expiredAuthId = null;
        LicenseRegion? expiredRegion = null;
        var hasCurrentGrant = false;
        var outcome = RegionOutcome.Success;
        await NetworkGate.WaitAsync(Lifetime.Token).ConfigureAwait(false);
        try {
          LicenseRegion? primary = null;
          LicenseRegion? secondary = null;
          var checkAfterAccountLoss = false;
          var due = SqliteStore.ProtectedTransaction((db, transaction) => {
            var context = RecoverContext(db, transaction, true, out _, out var transport);
            if (transport.Sessions.Count == 0) {
              nextAccountlessGrantCheck = 0;
              return (LicenseRegion?)null;
            }
            var now = HostNow(transport);
            var configuration = LicenseServiceClient.LoadConfiguration();
            LicenseRegion? backup = null;
            bool primaryDue = false, backupDue = false, primaryInBackoff = false;
            foreach (var session in transport.Sessions) {
              if (LicenseTransportCodec.IsMissingKey(session.Key)) continue;
              var receipt = LicenseTransportCodec.ReadReceipt(session.Receipt, session.Key, session.Region,
                configuration.GetPublicKeys(session.Region));
              var interval = Math.Abs(session.VerifiedAt - receipt.ServerTime) > 86400 ? 86400 : 7 * 86400;
              if (receipt.ServerTime + Math.Max(0, now - session.VerifiedAt) > receipt.SubscriptionExpiresAt + 7 * 86400) {
                if (session.Region == receipt.RegisteredRegion) {
                  expiredAuthId = receipt.AuthId;
                  expiredRegion = session.Region;
                }
                continue;
              }
              hasCurrentGrant = true;
              var needsCheck = now >= session.VerifiedAt + interval && session.RetryAt <= now;
              if (session.Region == receipt.RegisteredRegion) {
                primary = session.Region;
                primaryDue = needsCheck;
                primaryInBackoff = session.RetryAt > now;
              } else {
                backup = session.Region;
                backupDue = needsCheck;
              }
            }
            secondary = backup;
            if (!hasCurrentGrant || !IsAccountMissingForGrantCheck(db, transaction)) nextAccountlessGrantCheck = 0;
            else checkAfterAccountLoss = Stopwatch.GetTimestamp() >= Volatile.Read(ref nextAccountlessGrantCheck);
            if (transport.Sessions.Count > 0 && transport.LastClock < now) {
              transport.LastClock = now;
              WriteTransport(db, transaction, context, transport);
            }
            return SelectDueVerificationRegion(primary, backup, primaryDue, primaryInBackoff, backupDue);
          });
          if (checkAfterAccountLoss && (primary ?? secondary) is LicenseRegion accountlessRegion) {
            // The account alone cannot revoke a grant. Wait for the issuer's signed answer.
            nextAccountlessGrantCheck = Stopwatch.GetTimestamp() + 300L * Stopwatch.Frequency;
            outcome = await VerifyRegionAsync(accountlessRegion, Lifetime.Token, requireSignedOutcome: true).ConfigureAwait(false);
            if (outcome != RegionOutcome.ServiceFailure) nextAccountlessGrantCheck = long.MaxValue;
          } else if (due.HasValue) {
            outcome = due == primary ? await VerifyRegionsAsync(due.Value, Lifetime.Token).ConfigureAwait(false) :
              await VerifyRegionAsync(due.Value, Lifetime.Token).ConfigureAwait(false);
          }
        } finally { NetworkGate.Release(); }
        await ConfirmGoogleAccountAfterGrantDenialAsync(outcome, Lifetime.Token).ConfigureAwait(false);
        if (!hasCurrentGrant && expiredAuthId != null && Stopwatch.GetTimestamp() >= nextExpiredRestoreCheck) {
          var account = ReadAccountStatus();
          if (account != null && expiredRegion == (account.Provider == "wechat" ? LicenseRegion.China : LicenseRegion.Global) &&
              !(expiredAuthId == refusedRestoreAuthId && account.MatchesAccount(refusedRestoreAccount))) {
            nextExpiredRestoreCheck = Stopwatch.GetTimestamp() + 3600L * Stopwatch.Frequency;
            try {
              await RestoreAccountSubscriptionAsync(Lifetime.Token, account, expiredAuthId).ConfigureAwait(false);
            } catch (LicenseServiceClient.SilentRestoreUnavailableException) {
              refusedRestoreAuthId = expiredAuthId;
              refusedRestoreAccount = account;
            }
          }
        }
        if (backgroundCheckUnavailable) {
          backgroundCheckUnavailable = false;
          Log.log.Info("LicenseBackgroundCheckRecovered");
        }
      } catch (OperationCanceledException) { }
      catch {
        if (!backgroundCheckUnavailable) {
          backgroundCheckUnavailable = true;
          Log.log.Warn("LicenseBackgroundCheckUnavailable");
        }
      }
    }

    /// <summary>Refreshes existing authorization on an explicit user action without login or usage consumption.</summary>
    internal static async Task<LicenseSessionResponse> RefreshAuthorizationAsync(CancellationToken token, bool verifyRefund = false) {
      var outcome = RegionOutcome.Success;
      await NetworkGate.WaitAsync(token).ConfigureAwait(false);
      try {
        var transport = ReadTransport();
        var session = transport.Sessions.FirstOrDefault(candidate => !LicenseTransportCodec.IsMissingKey(candidate.Key));
        if (session != null) {
          var receipt = LicenseTransportCodec.ReadReceipt(session.Receipt, session.Key, session.Region,
            LicenseServiceClient.LoadConfiguration().GetPublicKeys(session.Region));
          if (verifyRefund) {
            var region = transport.Sessions.Any(candidate => candidate.Region == receipt.RegisteredRegion &&
              !LicenseTransportCodec.IsMissingKey(candidate.Key)) ? receipt.RegisteredRegion : session.Region;
            outcome = await VerifyRegionAsync(region, token, requireSignedOutcome: true).ConfigureAwait(false);
            if (outcome == RegionOutcome.ServiceFailure) throw new LicenseServiceClient.AccountServiceUnavailableException();
            if ((outcome == RegionOutcome.Denied || outcome == RegionOutcome.Revoked) &&
                Perform(LicenseSessionOperation.Inspect).Status == LicenseAccessStatus.Paid)
              throw new InvalidDataException("LicenseServiceInvalidResponse");
          } else outcome = await VerifyRegionsAsync(receipt.RegisteredRegion, token).ConfigureAwait(false);
        }
      } finally { NetworkGate.Release(); }
      if (!verifyRefund) await ConfirmGoogleAccountAfterGrantDenialAsync(outcome, token).ConfigureAwait(false);
      return Perform(LicenseSessionOperation.Inspect);
    }

    /// <summary>Attempts the registered region first and the backup only for service/network failures.</summary>
    private static async Task<RegionOutcome> VerifyRegionsAsync(LicenseRegion primary, CancellationToken token) {
      var outcome = await VerifyRegionAsync(primary, token).ConfigureAwait(false);
      if (outcome != RegionOutcome.ServiceFailure) return outcome;
      var backup = primary == LicenseRegion.China ? LicenseRegion.Global : LicenseRegion.China;
      return await VerifyRegionAsync(backup, token).ConfigureAwait(false);
    }

    private enum RegionOutcome { Success, ServiceFailure, Denied, Revoked }

    /// <summary>Checks the current Google login after a hard grant denial, outside the license network gate.</summary>
    private static Task ConfirmGoogleAccountAfterGrantDenialAsync(RegionOutcome outcome, CancellationToken token) {
      if (outcome != RegionOutcome.Revoked) return Task.CompletedTask;
      var account = ReadAccountStatus();
      if (account?.Provider != "google") return Task.CompletedTask;
      var generation = Interlocked.Read(ref accountGeneration);
      return Task.Run(() => RunInteractiveAccountCheck(generation, true,
        LicenseServiceClient.RenewDeviceAccountAsync, account), token);
    }

    /// <summary>Retries the same request once for the server's bounded compensation, without a second client increment.</summary>
    private static async Task<RegionOutcome> VerifyRegionAsync(LicenseRegion region, CancellationToken token,
      bool requireSignedOutcome = false) {
      LicenseReceipt current = null;
      PersistTransport((db, transaction, context, transport) => {
        var session = transport.Sessions.SingleOrDefault(value => value.Region == region);
        if (session == null || LicenseTransportCodec.IsMissingKey(session.Key)) return CoreClient.LicenseSession(new LicenseSessionRequest { Operation = LicenseSessionOperation.Inspect, Context = context });
        current = LicenseTransportCodec.ReadReceipt(session.Receipt, session.Key, region,
          LicenseServiceClient.LoadConfiguration().GetPublicKeys(region));
        var pending = transport.Requests.SingleOrDefault(value => value.Region == region);
        if (pending != null && (pending.Kind != 2 || pending.Key.Modulus != session.Key.Modulus))
          throw new InvalidOperationException("LicenseTransportUnavailable");
        if (pending == null) transport.Requests.Add(new LicenseTransportRequest { Region = region, Kind = 2, Key = session.Key });
        var decision = CoreClient.LicenseSession(new LicenseSessionRequest {
          Operation = LicenseSessionOperation.PrepareVerification, Context = context, Region = region,
          AuthId = current.AuthId, ResponseKeyModulus = session.Key.Modulus
        });
        decision.Context = WriteTransport(db, transaction, decision.Context, transport);
        return decision;
      });
      if (current == null) return requireSignedOutcome ? RegionOutcome.ServiceFailure :
        await FallbackAsync(region, token).ConfigureAwait(false);
      var payload = new JObject { ["protocolVersion"] = 1, ["authId"] = current.AuthId };
      for (var attempt = 0; attempt < 2; attempt++) {
        try {
          using (var response = await LicenseServiceClient.SendRegionalAsync(region, "v1/license/verify", payload, token).ConfigureAwait(false)) {
            if (response.Status == 200) {
              AcceptResponse(region, response, out var kind, requireSignedOutcome, requireSignedOutcome ? token : default);
              if (kind == 6) return requireSignedOutcome ? RegionOutcome.ServiceFailure :
                await FallbackAsync(region, token).ConfigureAwait(false);
              if (kind == 3) return RegionOutcome.Revoked;
              return kind == 2 ? RegionOutcome.Success : RegionOutcome.Denied;
            }
            if (response.Status < 500 && response.Status != 429) {
              if (requireSignedOutcome) return RegionOutcome.ServiceFailure;
              RejectResponse(region);
              return response.Status == 403 ? RegionOutcome.Revoked : RegionOutcome.Denied;
            }
          }
        } catch (Exception error) when (IsInvalidResponse(error)) {
          if (requireSignedOutcome) return RegionOutcome.ServiceFailure;
          RejectResponse(region);
          return RegionOutcome.Denied;
        } catch (Exception error) when (IsServiceFailure(error, token)) { }
        if (attempt == 0) await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
      }
      if (requireSignedOutcome) return RegionOutcome.ServiceFailure;
      PersistTransport((db, transaction, context, transport) => {
        var session = transport.Sessions.SingleOrDefault(value => value.Region == region);
        if (session != null) session.RetryAt = HostNow(transport) + 86400;
        var decision = CoreClient.LicenseSession(new LicenseSessionRequest { Operation = LicenseSessionOperation.NetworkFailure, Context = context, Region = region });
        decision.Context = WriteTransport(db, transaction, decision.Context, transport);
        return decision;
      });
      return RegionOutcome.ServiceFailure;
    }

    /// <summary>Establishes an independent regional chain with an unchanged server grant and an Open-generated proof.</summary>
    private static async Task<RegionOutcome> FallbackAsync(LicenseRegion region, CancellationToken token) {
      try {
        var transport = ReadTransport();
        var now = HostNow(transport);
        var configuration = LicenseServiceClient.LoadConfiguration();
        var source = transport.Sessions.FirstOrDefault(value => {
          if (value.Region == region || LicenseTransportCodec.IsMissingKey(value.Key)) return false;
          var receipt = LicenseTransportCodec.ReadReceipt(value.Receipt, value.Key, value.Region,
            configuration.GetPublicKeys(value.Region));
          return receipt.SubscriptionExpiresAt >= receipt.ServerTime + Math.Max(0, now - value.VerifiedAt);
        });
        if (source == null) return RegionOutcome.Denied;
        var sourceReceipt = LicenseTransportCodec.ReadReceipt(source.Receipt, source.Key, source.Region,
          configuration.GetPublicKeys(source.Region));
        string sourceTokenHash;
        var sourceTokenBytes = Convert.FromBase64String(sourceReceipt.Token);
        try {
          using (var sha = SHA256.Create()) sourceTokenHash = Convert.ToBase64String(sha.ComputeHash(sourceTokenBytes));
        } finally { Array.Clear(sourceTokenBytes, 0, sourceTokenBytes.Length); }
        string challenge;
        using (var response = await LicenseServiceClient.SendRegionalAsync(region, "v1/license/challenge",
          new JObject { ["protocolVersion"] = 1 }, token).ConfigureAwait(false)) {
          if (response.Status != 200) {
            if (response.Status >= 500 || response.Status == 429) return RegionOutcome.ServiceFailure;
            RejectResponse(region);
            return RegionOutcome.Denied;
          }
          var body = LicenseServiceClient.ParseJson(Encoding.UTF8.GetString(response.Body));
          if (body.Count != 3 || (int?)body["protocolVersion"] != 1 || body["challenge"]?.Type != JTokenType.String ||
              body["expiresAt"]?.Type != JTokenType.Integer ||
              !LicenseVerificationRequest.ValidBase64((string)body["challenge"], 32, 32) ||
              (long)body["expiresAt"] < 0 || (long)body["expiresAt"] > 253402300799L)
            throw new InvalidDataException("LicenseServiceInvalidResponse");
          challenge = (string)body["challenge"];
        }
        LicenseTransportKey targetKey = null;
        PersistTransport((db, transaction, context, state) => {
          using var recipient = new LicenseTransportCodec.NewRecipient();
          var pending = state.Requests.SingleOrDefault(value => value.Region == region);
          if (pending != null && (pending.Kind != 3 || pending.SourceTokenHash != sourceTokenHash))
            throw new LicenseAccessException(LicenseAccessStatus.LoginRequired);
          if (pending == null) {
            pending = new LicenseTransportRequest {
              Region = region, Kind = 3, Challenge = challenge, SourceTokenHash = sourceTokenHash,
              Key = recipient.Create()
            };
            state.Requests.Add(pending);
          }
          if (LicenseTransportCodec.IsMissingKey(pending.Key)) throw new InvalidOperationException("LicenseRecipientKeyUnavailable");
          FallbackSource(state, pending);
          pending.Challenge = challenge;
          targetKey = pending.Key;
          var decision = CoreClient.LicenseSession(new LicenseSessionRequest {
            Operation = LicenseSessionOperation.PrepareFallback, Context = context, Region = region,
            Challenge = challenge, SourceToken = sourceReceipt.Token, ResponseKeyModulus = targetKey.Modulus
          });
          decision.Context = WriteTransport(db, transaction, decision.Context, state);
          recipient.Keep();
          return decision;
        });
        var payload = new JObject {
          ["protocolVersion"] = 1, ["challenge"] = challenge, ["token"] = sourceReceipt.Token,
          ["sourceKeyModulus"] = source.Key.Modulus, ["responseKeyModulus"] = targetKey.Modulus,
          ["responseKeyExponent"] = "AQAB", ["proof"] = LicenseTransportCodec.Proof(source.Key, challenge, sourceReceipt.Token, targetKey, region)
        };
        using (var response = await LicenseServiceClient.SendRegionalAsync(region, "v1/license/fallback", payload, token).ConfigureAwait(false)) {
          if (response.Status != 200) {
            if (response.Status >= 500 || response.Status == 429) return RegionOutcome.ServiceFailure;
            RejectResponse(region);
            return RegionOutcome.Denied;
          }
          AcceptResponse(region, response, out var kind);
          return kind == 1 ? RegionOutcome.Success : RegionOutcome.Denied;
        }
      } catch (Exception error) when (IsInvalidResponse(error)) {
        RejectResponse(region);
        return RegionOutcome.Denied;
      } catch (Exception error) when (IsServiceFailure(error, token)) { return RegionOutcome.ServiceFailure; }
    }

    /// <summary>Distinguishes cancellation from ordinary transport/configuration failure without logging server content.</summary>
    private static bool IsServiceFailure(Exception error, CancellationToken token) {
      if (token.IsCancellationRequested) return false;
      return error is HttpRequestException || error is OperationCanceledException ||
        error is IOException && !(error is InvalidDataException) ||
        error is InvalidOperationException &&
          (error.Message == "LicenseServiceNotConfigured" || error.Message == "LicenseConfigurationUnavailable");
    }

    /// <summary>Separates malformed or unauthenticated protocol input from temporary connectivity failures.</summary>
    private static bool IsInvalidResponse(Exception error) {
      return error is InvalidDataException || error is CryptographicException || error is FormatException ||
        error is JsonException || error is InvalidOperationException && error.Message == "LicenseServiceInvalidResponse";
    }

    /// <summary>Consumes a terminal denial without giving invalid credentials network grace or resetting usage.</summary>
    private static LicenseSessionResponse RejectResponse(LicenseRegion region, string expectedLoginRecipient = null) {
      return PersistTransport((db, transaction, context, transport) => {
        var pending = transport.Requests.SingleOrDefault(value => value.Region == region);
        if (expectedLoginRecipient != null && (pending?.Kind != 1 || pending.Key.Modulus != expectedLoginRecipient))
          return CoreClient.LicenseSession(new LicenseSessionRequest { Operation = LicenseSessionOperation.Inspect, Context = context });
        var decision = CoreClient.LicenseSession(new LicenseSessionRequest {
          Operation = LicenseSessionOperation.StageResponse, Context = context, Region = region,
          Response = "AA==", HttpStatus = 403
        });
        if (pending?.Kind == 2) {
          transport.Sessions.Clear();
          transport.Requests.Clear();
        } else transport.Requests.RemoveAll(value => value.Region == region);
        decision.Context = WriteTransport(db, transaction, decision.Context, transport);
        return decision;
      });
    }

    /// <summary>Durably stages an authenticated result before the separate idempotent official-state commit.</summary>
    private static LicenseSessionResponse AcceptResponse(LicenseRegion region, LicenseServiceClient.ServiceResponse response, out int kind,
      bool requireSignedOutcome = false, CancellationToken token = default) {
      var staged = StageAuthenticatedResponse(region, response, out var acceptedKind, token: token);
      if (staged.Status != LicenseAccessStatus.Pending) {
        if (requireSignedOutcome) throw new InvalidOperationException("LicenseServiceInvalidResponse");
        kind = 0;
        return RejectResponse(region);
      }
      var committed = Perform(LicenseSessionOperation.CommitPending, region);
      if (requireSignedOutcome && !committed.PendingCommitted) throw new InvalidOperationException("LicenseServiceInvalidResponse");
      kind = committed.PendingCommitted ? acceptedKind : 0;
      return committed;
    }

    /// <summary>Authenticates the exact persisted recipient and lets Core independently validate the server receipt.</summary>
    private static LicenseSessionResponse StageAuthenticatedResponse(LicenseRegion region, LicenseServiceClient.ServiceResponse response,
      out int kind, string paymentRecipient = null, CancellationToken token = default, string restoreRecipient = null,
      bool allowRefundFreeReceipt = false, string expectedGrantIdentity = null) {
      if (response.ContentType != "application/octet-stream")
        throw new InvalidOperationException("LicenseServiceInvalidResponse");
      var acceptedKind = 0;
      var staged = PersistTransport((db, transaction, context, transport) => {
        token.ThrowIfCancellationRequested();
        var pending = transport.Requests.SingleOrDefault(value => value.Region == region);
        if (pending == null) throw new InvalidOperationException("LicenseServiceInvalidResponse");
        if (paymentRecipient != null && (pending.Kind != 1 || pending.Key.Modulus != paymentRecipient))
          throw new LoginSessionEndedException();
        if (restoreRecipient != null && (pending.Kind != 1 || pending.Key.Modulus != restoreRecipient))
          throw new InvalidDataException("LicenseServiceInvalidResponse");
        var configuration = LicenseServiceClient.LoadConfiguration();
        var receipt = LicenseTransportCodec.Decode(response.Body, pending.Key, region, configuration.GetPublicKeys(region));
        ValidateTransportReceipt(transport, pending, receipt);
        if (paymentRecipient != null && !IsPaidPaymentReceipt(receipt))
          throw new InvalidOperationException("LicenseServiceInvalidResponse");
        if (restoreRecipient != null && !(allowRefundFreeReceipt && receipt.Kind == 5) &&
            (receipt.Kind != 1 || receipt.SubscriptionExpiresAt <= receipt.ServerTime))
          throw new InvalidDataException("LicenseServiceInvalidResponse");
        if (expectedGrantIdentity != null && (receipt.GrantIdentity != expectedGrantIdentity || transport.Sessions.Count != 0))
          throw new LicenseServiceClient.SubscriptionRestoreStaleException();
        acceptedKind = receipt.Kind;
        token.ThrowIfCancellationRequested();
        var decision = CoreClient.LicenseSession(new LicenseSessionRequest {
          Operation = LicenseSessionOperation.StageResponse, Context = context, Region = region,
          Response = Convert.ToBase64String(receipt.Bytes), HttpStatus = response.Status
        });
        if (decision.Status == LicenseAccessStatus.Pending) {
          pending.StagedReceipt = Convert.ToBase64String(receipt.Bytes);
          decision.Context = WriteTransport(db, transaction, decision.Context, transport);
        }
        return decision;
      });
      kind = acceptedKind;
      return staged;
    }

    /// <summary>Reports that the user declined a WeChat login in the provider flow.</summary>
    internal sealed class LoginCancelledException : Exception { }

    /// <summary>Reports that the current WeChat flow needs a new authorization session.</summary>
    internal sealed class LoginSessionEndedException : Exception { }

    /// <summary>Polls the one-time login bound to the caller-created recipient key and returns its signed response.</summary>
    private static async Task<LicenseServiceClient.ServiceResponse> PollLoginAsync(string provider, LicenseRegion region,
      string recipientModulus, Action<Uri> openBrowser, CancellationToken token, ForegroundStatusPoll polling) {
      var payload = new JObject { ["protocolVersion"] = 1, ["provider"] = provider,
        ["responseKeyModulus"] = recipientModulus, ["responseKeyExponent"] = "AQAB" };
      JObject started;
      using (var response = await LicenseServiceClient.SendRegionalAsync(region, "v1/auth/start", payload, token).ConfigureAwait(false)) {
        if (response.Status != 200) throw new InvalidOperationException("LicenseLoginUnavailable");
        started = LicenseServiceClient.ParseJson(Encoding.UTF8.GetString(response.Body));
      }
      if (started.Count != 4 || (int?)started["protocolVersion"] != 1 ||
          started["authorizationUrl"]?.Type != JTokenType.String || started["state"]?.Type != JTokenType.String ||
          started["pollSecret"]?.Type != JTokenType.String ||
          !LicenseVerificationRequest.ValidBase64((string)started["pollSecret"], 32, 32) ||
          !LicenseVerificationRequest.ValidBase64((string)started["state"], 32, 32) ||
          !Uri.TryCreate((string)started["authorizationUrl"], UriKind.Absolute, out var uri) ||
          !LicenseServiceClient.ValidLoginUri(uri, provider, (string)started["state"])) throw new InvalidOperationException("LicenseLoginUnavailable");
      openBrowser(uri);
      var poll = new JObject { ["protocolVersion"] = 1, ["state"] = started["state"], ["pollSecret"] = started["pollSecret"] };
      using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token)) {
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        try {
          while (true) {
            await polling.WaitForCheckAsync(deadline.Token).ConfigureAwait(false);
            try {
              deadline.Token.ThrowIfCancellationRequested();
              var response = await LicenseServiceClient.SendRegionalAsync(region, "v1/auth/login", poll, deadline.Token).ConfigureAwait(false);
              if (response.Status == 200) return response;
              using (response) {
                if (response.Status != 202) throw LoginPollFailure(provider, response);
              }
            } finally { polling.CompleteCheck(); }
          }
        } catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested) {
          throw new LoginSessionEndedException();
        }
      }
    }

    /// <summary>Recognizes the fixed WeChat poll errors without treating other replies as an authorization outcome.</summary>
    internal static Exception LoginPollFailure(string provider, LicenseServiceClient.ServiceResponse response, int protocolVersion = 1) {
      if (provider == "wechat" && (response.Status == 400 || response.Status == 409) && response.ContentType == "application/json") {
        var body = LicenseServiceClient.ParseJson(Encoding.UTF8.GetString(response.Body));
        if (body.Count == 2 && body["protocolVersion"]?.Type == JTokenType.Integer && (int)body["protocolVersion"] == protocolVersion &&
            body["error"] is JObject error && error.Count == 1 && error["code"]?.Type == JTokenType.String) {
          var code = (string)error["code"];
          if (response.Status == 409 && code == "login_cancelled") return new LoginCancelledException();
          if (response.Status == 400 && code == "oauth_state_invalid") return new LoginSessionEndedException();
        }
      }
      return new InvalidOperationException("LicenseLoginUnavailable");
    }

    /// <summary>Reads the existing sealed receipt without creating a database or starting an authorization session.</summary>
    internal static bool HasFirstUseConsent(FastInstaller.InstallLegal legal) {
      // No new license is created and no usage is charged while showing the decision window.
      if (!File.Exists(CredentialVault.ExistingDatabasePath)) return false;
      using (var gate = new ProtectedStoreGate.Lease())
      using (var db = OpenRecoveryReader())
#pragma warning disable 618
      using (var transaction = db.BeginTransaction(true)) {
#pragma warning restore 618
        using (var command = db.CreateCommand()) {
          command.Transaction = transaction;
          command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('store_keys','store_strings')";
          var tables = Convert.ToInt32(command.ExecuteScalar());
          if (tables == 0) return false;
          if (tables != 2) throw new InvalidDataException("LicensePersistenceUnavailable");
        }
        if (legal.Regions != null) {
          var receipt = ReadRegionalConsent(db, transaction);
          var documents = receipt == null ? null : legal.GetDocuments(receipt.Region, receipt.Locale);
          return documents != null && receipt.Covers(legal.Generation) &&
            (legal.Unified || receipt.DocumentSet != DocumentVersions(documents) || receipt.DocumentDigest == DocumentDigest(documents));
        }
        if (ReadExistingBlob(db, transaction, StateKey, LicenseContext.MaxContextBytes) == null) return false;
        return ReadExistingTransport(db, transaction)?.FirstUseConsent?.Covers(legal.Generation) == true;
      }
    }

    /// <summary>Commits the exact signed document versions and the user's original decision time.</summary>
    internal static string RecordFirstUseConsent(FastInstaller.InstallLegal legal, string locale, string region, long acceptedAtUtc,
        bool exactDecision = false) {
      var documents = legal.GetDocuments(region, locale) ?? throw new ArgumentException("FirstUseConsentInvalid");
      var receipt = new FirstUseConsentReceipt {
        DocumentSet = DocumentVersions(documents),
        Locale = locale, AcceptedAtUtc = acceptedAtUtc, Generation = legal.Generation == 1 ? (int?)null : legal.Generation,
        Region = region, DocumentDigest = region == null ? null : DocumentDigest(documents)
      };
      if (!receipt.Valid()) throw new ArgumentException("FirstUseConsentInvalid");
      if (region != null) return RecordRegionalConsent(receipt, exactDecision);
      return SqliteStore.ProtectedTransaction((db, transaction) => {
        // Preserve the exact allowance, pending receipts and authorization; do not commit staged payments here.
        var context = RecoverContext(db, transaction, true, out _, out var transport, recoverStaged: false);
        var existing = ExistingConsentStatus(transport.FirstUseConsent, receipt, exactDecision);
        if (existing != null) return existing;
        transport.FirstUseConsent = receipt;
        WriteTransport(db, transaction, context, transport);
        return "applied";
      });
    }

    /// <summary>Retains a newer generation and distinguishes replay of the exact staged decision from fresh acceptance.</summary>
    private static string ExistingConsentStatus(FirstUseConsentReceipt previous, FirstUseConsentReceipt receipt, bool exactDecision) {
      if (previous == null) return null;
      var generation = receipt.Generation ?? 1;
      if (exactDecision && (previous.Generation ?? 1) > generation) return "newer-recorded";
      if (!previous.Covers(generation) || previous.Region != receipt.Region) return null;
      if (exactDecision) return previous.AcceptedAtUtc == receipt.AcceptedAtUtc && previous.Locale == receipt.Locale &&
        previous.DocumentSet == receipt.DocumentSet && previous.DocumentDigest == receipt.DocumentDigest ? "already-recorded" : null;
      return receipt.Region == null || previous.DocumentSet != receipt.DocumentSet || previous.DocumentDigest == receipt.DocumentDigest
        ? "already-recorded" : null;
    }

    /// <summary>Names both independently versioned documents in the persisted audit record.</summary>
    private static string DocumentVersions(FastInstaller.InstallLegalDocuments documents) {
      return "privacy:" + documents.Privacy.Version + ";terms:" + documents.Terms.Version;
    }

    /// <summary>Hashes the two length-prefixed signed texts in their fixed order.</summary>
    private static string DocumentDigest(FastInstaller.InstallLegalDocuments documents) {
      using var value = new MemoryStream();
      using var writer = new BinaryWriter(value, Encoding.UTF8, true);
      writer.Write(documents.Privacy.Text);
      writer.Write(documents.Terms.Text);
      writer.Flush();
      using var hash = SHA256.Create();
      return BitConverter.ToString(hash.ComputeHash(value.ToArray())).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>Reads the protected regional decision without modifying the legacy license envelope.</summary>
    private static FirstUseConsentReceipt ReadRegionalConsent(SQLiteConnection db, SQLiteTransaction transaction) {
      try {
        var encrypted = ReadExistingBlob(db, transaction, RegionalConsentKey, 4096);
        if (encrypted == null) return null;
        var data = ProtectedData.Unprotect(encrypted, RegionalConsentEntropy, DataProtectionScope.CurrentUser);
        var receipt = JsonConvert.DeserializeObject<FirstUseConsentReceipt>(new UTF8Encoding(false, true).GetString(data),
          new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error, MaxDepth = 3 });
        return receipt != null && receipt.Valid() && receipt.Region != null ? receipt : null;
      } catch (Exception error) when (error is InvalidDataException || error is CryptographicException ||
          error is DecoderFallbackException || error is JsonException) {
        return null; // A copied or damaged receipt cannot satisfy the regional consent gate.
      }
    }

    /// <summary>Persists a selected region without upgrading the license envelope read by an older Host.</summary>
    private static string RecordRegionalConsent(FirstUseConsentReceipt receipt, bool exactDecision) {
      return SqliteStore.ProtectedTransaction((db, transaction) => {
        var existing = ExistingConsentStatus(ReadRegionalConsent(db, transaction), receipt, exactDecision);
        if (existing != null) return existing;
        var protectedReceipt = ProtectedData.Protect(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(receipt)),
          RegionalConsentEntropy, DataProtectionScope.CurrentUser);
        SqliteStore.WriteProtectedBlob(db, transaction, RegionalConsentKey, protectedReceipt);
        return "applied";
      });
    }

    private static LicenseTransportState ReadTransport() {
      return SqliteStore.ProtectedTransaction((db, transaction) => {
        RecoverContext(db, transaction, true, out _, out var transport);
        return transport;
      });
    }

    /// <summary>Uses only the host clock and its own persisted high-water mark for network scheduling.</summary>
    private static long HostNow(LicenseTransportState transport) {
      return Math.Max(transport.LastClock, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    /// <summary>Checks historical sessions and in-flight receipts before importing any private keys or retiring legacy custody.</summary>
    private static void ValidateLegacyReceipts(LicenseTransportState state) {
      if (state.Sessions.Count == 0 && state.Requests.Count == 0) return;
      var configuration = LicenseServiceClient.LoadConfiguration();
      foreach (var session in state.Sessions) {
        var receipt = LicenseTransportCodec.ReadReceipt(session.Receipt, session.Key, session.Region,
          configuration.GetPublicKeys(session.Region));
        if (receipt.Kind != 1 && receipt.Kind != 2) throw new InvalidDataException("LicenseTransportUnavailable");
      }
      foreach (var request in state.Requests) {
        if (request.Kind == 2 && !state.Sessions.Any(s => s.Region == request.Region && s.Key.Modulus == request.Key.Modulus))
          throw new InvalidDataException("LicenseTransportUnavailable");
        if (request.Kind == 3) FallbackSource(state, request);
        if (request.StagedReceipt != null) ValidateTransportReceipt(state, request,
          LicenseTransportCodec.ReadReceipt(request.StagedReceipt, request.Key, request.Region,
            configuration.GetPublicKeys(request.Region)));
      }
    }

    /// <summary>Checks the opposite region's signed grant against the exact Host-bound fallback token hash.</summary>
    private static LicenseReceipt FallbackSource(LicenseTransportState transport, LicenseTransportRequest pending) {
      var source = transport.Sessions.SingleOrDefault(session => session.Region != pending.Region);
      if (source == null) throw new InvalidDataException("LicenseTransportUnavailable");
      var receipt = LicenseTransportCodec.ReadReceipt(source.Receipt, source.Key, source.Region,
        LicenseServiceClient.LoadConfiguration().GetPublicKeys(source.Region));
      var token = Convert.FromBase64String(receipt.Token);
      try {
        using (var sha = SHA256.Create()) {
          if (Convert.ToBase64String(sha.ComputeHash(token)) != pending.SourceTokenHash)
            throw new InvalidDataException("LicenseTransportUnavailable");
        }
      } finally { Array.Clear(token, 0, token.Length); }
      return receipt;
    }

    /// <summary>Checks the signed reply and returns the previous receipt for a verification request.</summary>
    private static LicenseReceipt ValidateTransportReceipt(LicenseTransportState transport, LicenseTransportRequest pending, LicenseReceipt receipt) {
      if (pending.Kind == 1 ? receipt.Kind != 1 && receipt.Kind != 5 :
          pending.Kind == 3 ? receipt.Kind != 1 : receipt.Kind != 2 && receipt.Kind != 3 && receipt.Kind != 4 && receipt.Kind != 6)
        throw new InvalidOperationException("LicenseServiceInvalidResponse");
      if (receipt.Kind == 1 && pending.Kind == 1 && receipt.RegisteredRegion != pending.Region)
        throw new InvalidOperationException("LicenseServiceInvalidResponse");
      if (pending.Kind == 3 && FallbackSource(transport, pending).RegisteredRegion != receipt.RegisteredRegion)
        throw new InvalidOperationException("LicenseServiceInvalidResponse");
      if (pending.Kind != 2) return null;
      var current = transport.Sessions.SingleOrDefault(value => value.Region == pending.Region);
      if (current == null || current.Key.Modulus != pending.Key.Modulus) throw new InvalidOperationException("LicenseServiceInvalidResponse");
      var previous = LicenseTransportCodec.ReadReceipt(current.Receipt, current.Key, current.Region,
        LicenseServiceClient.LoadConfiguration().GetPublicKeys(current.Region));
      if (receipt.AuthId != previous.AuthId || receipt.ServerTime < previous.ServerTime)
        throw new InvalidOperationException("LicenseServiceInvalidResponse");
      if (receipt.Kind == 2 && receipt.RegisteredRegion != previous.RegisteredRegion)
        throw new InvalidOperationException("LicenseServiceInvalidResponse");
      return previous;
    }

    /// <summary>Advances Open credentials only from a staged authenticated receipt, retaining pending keys until commit.</summary>
    private static void CommitTransportReceipt(LicenseTransportState transport, LicenseTransportRequest pending, LicenseReceipt receipt) {
      ValidateTransportReceipt(transport, pending, receipt);
      transport.LastClock = HostNow(transport);
      if (receipt.Kind == 3) {
        transport.Sessions.Clear();
        transport.Requests.Clear();
        return;
      }
      transport.Sessions.RemoveAll(value => value.Region == pending.Region);
      if (receipt.Kind == 1 || receipt.Kind == 2) {
        transport.Sessions.Add(new LicenseTransportSession {
          Region = pending.Region, Key = pending.Key, Receipt = pending.StagedReceipt,
          VerifiedAt = transport.LastClock, RetryAt = 0
        });
      }
      transport.Requests.Remove(pending);
    }

    /// <summary>Maps only a completed reconciliation result; missing and failed results retain the original denial.</summary>
    internal static LicenseAccessStatus ResolveRestrictionStatus(LicenseAccessStatus original,
      LicenseSessionResponse reconciled) {
      if (original != LicenseAccessStatus.LoginRequired || reconciled == null) return original;
      switch (reconciled.Status) {
        case LicenseAccessStatus.Free:
        case LicenseAccessStatus.FreeLimitReached:
        case LicenseAccessStatus.Paid:
        case LicenseAccessStatus.NetworkGrace:
        case LicenseAccessStatus.SubscriptionGrace:
          return reconciled.Status;
        default:
          return original;
      }
    }

    /// <summary>Shows a fixed localized restriction through the existing UI after a bounded Google check.</summary>
    internal static void ShowRestriction(LicenseAccessStatus status, bool previouslySubscribed = false) {
      if (App.Current == null) return;
      _ = App.Current.Dispatcher.BeginInvoke(new Action(() => {
        if (status == LicenseAccessStatus.LoginRequired) {
          if (Interlocked.Exchange(ref runtimeGoogleReconciliationRunning, 1) == 0)
            _ = ReconcileRuntimeRestrictionAsync(previouslySubscribed);
          return;
        }
        if (status == LicenseAccessStatus.FreeLimitReached) {
          if (freeLimitWindowShown) return;
          freeLimitWindowShown = true;
          Notify.OpenSubscription();
          if (App.mainWindow?.IsVisible == true) {
            F.Throttle(2000, () => F.RunUI(() => {
              if (App.mainWindow?.IsVisible == true) F.Error(FreeLimitNotice, FreeLimitNoticeTag);
            }));
          }
          return;
        }
        if (restrictionWindow?.Target is fast.tools.LoginWindow existing && existing.IsVisible) {
          existing.Activate();
          return;
        }
        var window = new fast.tools.LoginWindow(status, previouslySubscribed);
        restrictionWindow = new WeakReference(window);
        window.Show();
      }));
    }

    /// <summary>Reconciles the current account's authorization without replaying the denied command.</summary>
    private static async Task ReconcileRuntimeRestrictionAsync(bool previouslySubscribed) {
      var resolved = LicenseAccessStatus.LoginRequired;
      try {
        using (var timeout = new CancellationTokenSource(GoogleRecoveryTimeout)) {
          var result = await ReconcileCurrentGoogleAuthorizationAsync(timeout.Token).ConfigureAwait(false);
          resolved = ResolveRestrictionStatus(LicenseAccessStatus.LoginRequired, result);
        }
      } catch (OperationCanceledException) { }
      catch (Exception error) {
        try { Log.ErrorOnlyLog("Google license recovery was not confirmed: " + error.GetType().Name); } catch { }
      } finally { Interlocked.Exchange(ref runtimeGoogleReconciliationRunning, 0); }

      if (App.Current == null) return;
      _ = App.Current.Dispatcher.BeginInvoke(new Action(() => {
        if (resolved == LicenseAccessStatus.Free) {
          return;
        }
        if (resolved == LicenseAccessStatus.FreeLimitReached) {
          if (!freeLimitWindowShown) {
            freeLimitWindowShown = true;
            Notify.OpenSubscription();
          }
          return;
        }
        if (resolved != LicenseAccessStatus.LoginRequired) return;
        ShowRestrictionWindow(LicenseAccessStatus.LoginRequired, previouslySubscribed);
      }));
    }

    /// <summary>Creates or focuses the existing restriction window on the UI dispatcher.</summary>
    private static void ShowRestrictionWindow(LicenseAccessStatus status, bool previouslySubscribed) {
      if (restrictionWindow?.Target is fast.tools.LoginWindow existing && existing.IsVisible) {
        existing.Activate();
        return;
      }
      var window = new fast.tools.LoginWindow(status, previouslySubscribed);
      restrictionWindow = new WeakReference(window);
      window.Show();
    }
  }
}
