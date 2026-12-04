using System;
using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using FastContracts;

namespace FastBroker {
  /// <summary>A fixed licensing denial with no decrypted server or state data in exception text.</summary>
  public sealed class LicenseAccessException : InvalidOperationException {
    public LicenseAccessStatus Status { get; }
    public bool PreviouslySubscribed { get; }

    /// <summary>Retains a bounded display status for the open host.</summary>
    public LicenseAccessException(LicenseAccessStatus status, bool previouslySubscribed = false) : base("LicenseAccessUnavailable") {
      Status = status;
      PreviouslySubscribed = previouslySubscribed;
    }
  }

  public static partial class CoreClient {
    /// <summary>Verifies a fresh paid login and binds only the caller's scrubbed configuration in an independent restricted Core.</summary>
    public static LicenseContext StagePaidRecovery(LicenseContext original, string hash,
      string trustHash, LicenseRegion region, string recipientModulus, string receipt, long expiry, string hostTransport = null) {
      if (hostTransport != null && !LicenseVerificationRequest.ValidBase64(hostTransport, 1, 32768))
        throw new ArgumentException("Invalid recovery transport.");
      var begin = new LicenseSessionRequest { Operation = LicenseSessionOperation.BeginLogin,
        Context = new LicenseContext { ConfigurationHash = hash }, Region = region, ResponseKeyModulus = recipientModulus };
      if (!begin.Validate() || !LicenseVerificationRequest.ValidBase64(trustHash, 32, 32) ||
          !LicenseVerificationRequest.ValidBase64(receipt, 1, 4096) || expiry <= 0)
        throw new ArgumentException("Invalid paid recovery request.");
      lock (Gate) {
        if (desktop == null || root == null) throw new InvalidOperationException("CoreUnavailable");
        var scratch = Path.Combine(CoreDeployment.PrepareProfileWorkspace(), "paid-recovery-" + Guid.NewGuid().ToString("N"));
        CoreDeployment.CreateInstalledTemp(scratch);
        CoreSession isolated = null;
        try {
          isolated = CoreSandbox.Start(Path.Combine(root, "FastGoToCore.exe"), root, profileName, scratch, desktop, null, requireExactScratch: true);
          var ping = isolated.Call(ProtocolOperation.Ping, RenderLaneCapability, 5000);
          if (ping.Length != RenderLaneCapability.Length + 1 || ping[0] != ProtocolFrame.Version ||
              !System.Linq.Enumerable.SequenceEqual(System.Linq.Enumerable.Skip(ping, 1), RenderLaneCapability))
            throw new InvalidDataException("CoreCompatibilityUnavailable");
          LicenseSessionResponse Run(LicenseSessionRequest request) {
            if (!request.Validate()) throw new InvalidDataException("RecoveryRequestInvalid");
            var result = ContractJson.Decode<LicenseSessionResponse>(isolated.Call(
              ProtocolOperation.LicenseSession, ContractJson.Encode(request), 30000));
            var expectedHash = request.Operation == LicenseSessionOperation.ChangeConfiguration ? request.NewConfigurationHash : request.Context.ConfigurationHash;
            if (result == null || !result.Validate(request.Operation, expectedHash)) throw new InvalidDataException("RecoveryResultInvalid");
            return result;
          }
          LicenseUsageInspectionResponse Observe(LicenseContext context) {
            var value = ContractJson.Decode<LicenseUsageInspectionResponse>(isolated.Call(ProtocolOperation.LicenseUsageInspection,
              ContractJson.Encode(context), 30000));
            if (value == null || !value.Validate()) throw new InvalidDataException("RecoveryMeterUnavailable");
            return value;
          }
          var originalMeter = original != null && original.Validate() ? Observe(original) : null;
          var preserve = originalMeter?.Authenticated == true;
          if (preserve) {
            begin.Context = Run(new LicenseSessionRequest { Operation = LicenseSessionOperation.MigrateTransport, Context = original, Region = region }).Context;
            if (begin.Context.Protector != original.Protector) throw new InvalidDataException("RecoveryMeterChanged");
          }
          var prepared = Run(begin);
          if (preserve && prepared.Context.Protector != original.Protector) throw new InvalidDataException("RecoveryMeterChanged");
          var staged = Run(new LicenseSessionRequest { Operation = LicenseSessionOperation.StageResponse,
            Context = prepared.Context, Region = region, Response = receipt, HttpStatus = 200 });
          if (staged.Status != LicenseAccessStatus.Pending) throw new InvalidDataException("RecoveryReceiptInvalid");
          var committed = Run(new LicenseSessionRequest { Operation = LicenseSessionOperation.CommitPaidRecovery, Context = staged.Context, Region = region });
          if (!committed.PendingCommitted || committed.Status != LicenseAccessStatus.Paid || !committed.HasRegionalAuthorization ||
              !committed.HasAuthorization || committed.RegisteredRegion != region || committed.SubscriptionExpiresAt != expiry)
            throw new InvalidDataException("RecoverySubscriptionUnavailable");
          var current = committed.Context;
          if (current.ConfigurationHash != hash) {
            current = Run(new LicenseSessionRequest { Operation = LicenseSessionOperation.ChangeConfiguration,
              Context = current, NewConfigurationHash = hash, Region = region }).Context;
          }
          string empty;
          using (var sha = SHA256.Create()) empty = Convert.ToBase64String(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes("[]")));
          var bind = new ScriptAuthorizationRequest { Operation = ScriptAuthorizationOperation.ChangeTrustedSet, Context = current,
            TrustedSetHash = empty, NewTrustedSetHash = trustHash };
          if (!bind.Validate()) throw new InvalidDataException("RecoveryTrustUnavailable");
          var bound = ContractJson.Decode<ScriptAuthorizationResponse>(isolated.Call(ProtocolOperation.ScriptAuthorization, ContractJson.Encode(bind), 30000));
          if (bound == null || !bound.Validate(bind)) throw new InvalidDataException("RecoveryTrustUnavailable");
          var checkedPaid = Run(new LicenseSessionRequest { Operation = LicenseSessionOperation.Inspect, Context = bound.Context, Region = region });
          if (checkedPaid.Status != LicenseAccessStatus.Paid || !checkedPaid.HasRegionalAuthorization ||
              checkedPaid.SubscriptionExpiresAt != expiry) throw new InvalidDataException("RecoverySubscriptionUnavailable");
          if (preserve) {
            var retained = Observe(checkedPaid.Context);
            if (checkedPaid.Context.Protector != original.Protector || !retained.Authenticated ||
                retained.StoredTenths < originalMeter.ActiveTenths && DateTimeOffset.UtcNow.ToUnixTimeSeconds() < originalMeter.NextExpiryUnixSeconds)
              throw new InvalidDataException("RecoveryMeterChanged");
          }
          if (hostTransport == null) return checkedPaid.Context;
          var sealedTransport = Run(new LicenseSessionRequest { Operation = LicenseSessionOperation.WriteHostTransport,
            Context = checkedPaid.Context, HostTransport = hostTransport, Region = region });
          if (sealedTransport.HostTransportAuthenticated != true || sealedTransport.HostTransport != hostTransport ||
              sealedTransport.Context.Protector != checkedPaid.Context.Protector) throw new InvalidDataException("RecoveryTransportUnavailable");
          var verified = Run(new LicenseSessionRequest { Operation = LicenseSessionOperation.ReadHostTransport,
            Context = sealedTransport.Context, Region = region });
          if (verified.HostTransportAuthenticated != true || verified.HostTransport != hostTransport ||
              verified.Context.State != sealedTransport.Context.State || verified.Context.Protector != checkedPaid.Context.Protector ||
              verified.Status != LicenseAccessStatus.Paid || verified.SubscriptionExpiresAt != expiry)
            throw new InvalidDataException("RecoveryTransportUnavailable");
          return sealedTransport.Context;
        } finally {
          isolated?.Dispose();
          if (isolated != null && !isolated.ScratchCleaned) throw new IOException("RecoveryCoreCleanupFailed");
          var engine = Path.Combine(scratch, "fast-engine");
          if (Directory.Exists(engine)) Directory.Delete(engine, false);
          Directory.Delete(scratch, false);
        }
      }
    }
    private static Func<Func<LicenseContext, LicenseSessionResponse>, LicenseSessionResponse> licensePersistence;
    private static Func<Func<LicenseContext, LicenseSessionResponse>, LicenseSessionResponse> visionLicensePersistence;
    private static LicenseContext isolatedLicense;

    /// <summary>Registers open-owned atomic storage before metered operations; Core cannot invoke this callback.</summary>
    public static void ConfigureLicensePersistence(
      Func<Func<LicenseContext, LicenseSessionResponse>, LicenseSessionResponse> persist) {
      licensePersistence = persist ?? throw new ArgumentNullException(nameof(persist));
    }

    /// <summary>Registers the Host-owned transaction used only for the fixed OCR and image-matching admission operations.</summary>
    public static void ConfigureVisionLicensePersistence(
      Func<Func<LicenseContext, LicenseSessionResponse>, LicenseSessionResponse> persist) {
      visionLicensePersistence = persist ?? throw new ArgumentNullException(nameof(persist));
    }

    /// <summary>Checks whether the exact sealed meter is independent of regional authorization and recovery state.</summary>
    public static bool IsAnonymousMeterContext(LicenseContext context) {
      if (context == null || !context.Validate()) throw new ArgumentException("Invalid anonymous meter context.");
      return CallCore<LicenseContext, bool>(ProtocolOperation.InspectAnonymousMeter, context, timeoutMilliseconds: 30000);
    }

    /// <summary>Reads the caller's retained meter without entering the licensing persistence path.</summary>
    public static LicenseUsageInspectionResponse InspectLicenseUsage(LicenseContext context) {
      if (context == null || !context.Validate()) throw new ArgumentException("Invalid usage inspection context.");
      var response = CallCore<LicenseContext, LicenseUsageInspectionResponse>(
        ProtocolOperation.LicenseUsageInspection, context, timeoutMilliseconds: 30000);
      if (response == null || !response.Validate()) throw new InvalidDataException("Invalid usage inspection response.");
      return response;
    }

    /// <summary>Performs a fixed license action without network or storage authority inside Core.</summary>
    public static LicenseSessionResponse LicenseSession(LicenseSessionRequest request) {
      if (request == null || !request.Validate()) throw new ArgumentException("Invalid license session request.");
      var response = CallCore<LicenseSessionRequest, LicenseSessionResponse>(ProtocolOperation.LicenseSession, request,
        timeoutMilliseconds: 30000);
      var hash = request.Operation == LicenseSessionOperation.ChangeConfiguration ?
        request.NewConfigurationHash : request.Context.ConfigurationHash;
      if (response == null || !response.Validate(request.Operation, hash) ||
          ((request.Operation == LicenseSessionOperation.ReadHostTransport || response.HostTransportAuthenticated == false) &&
           (response.Context.State != request.Context.State || response.Context.Protector != request.Context.Protector)) ||
          (request.Operation == LicenseSessionOperation.WriteHostTransport && response.HostTransportAuthenticated == true &&
           (response.Context.Protector != request.Context.Protector || response.HostTransport != request.HostTransport)))
        throw new InvalidDataException("Invalid license session response: operation=" + request.Operation +
          ";present=" + (response != null) + ";contextValid=" + (response?.Context?.Validate() == true) +
          ";matchesRequestedHash=" + (response?.Context?.ConfigurationHash == hash) +
          ";matchesPreviousHash=" + (response?.Context?.ConfigurationHash == request.Context.ConfigurationHash) +
          ";status=" + (response == null ? "missing" : ((int)response.Status).ToString()) +
          ";statusValid=" + (response != null && Enum.IsDefined(typeof(LicenseAccessStatus), response.Status)) +
          ";regionValid=" + (response != null && Enum.IsDefined(typeof(LicenseRegion), response.RegisteredRegion)) +
          ";usageValid=" + (response != null && response.UsedTenths >= 0 && response.RemainingTenths >= 0 &&
            response.UsedTenths <= LicenseSessionResponse.UsageLimitTenths && response.RemainingTenths <= LicenseSessionResponse.UsageLimitTenths &&
            response.UsedTenths + response.RemainingTenths == LicenseSessionResponse.UsageLimitTenths) +
          ";timesValid=" + (response != null && response.WindowEndsAt >= 0 && response.WindowEndsAt <= 253402300799L &&
            response.SubscriptionExpiresAt >= 0 && response.SubscriptionExpiresAt <= 253402300799L) +
          ";outboundEmpty=" + (response != null && response.AuthId == null && response.ResponseKeyModulus == null &&
            response.SourceKeyModulus == null && response.Token == null && response.Proof == null) +
          ";pendingCommitted=" + (response?.PendingCommitted == true));
      return response;
    }

    /// <summary>Serializes the caller's actual feature decision with opaque persistence before any host effect.</summary>
    private static T WithLicense<T>(Func<LicenseContext, T> decide, Func<T, LicenseSessionResponse> license,
      bool measureSearch = false, bool vision = false) {
      T result = default(T);
      var persist = vision ? visionLicensePersistence ?? licensePersistence : licensePersistence;
      if (persist == null) {
        // Isolated regression callers have no application DB; they still execute the same private meter.
        if (profileName == null || !profileName.StartsWith("FastGoTo.Core.Test.", StringComparison.Ordinal))
          throw new InvalidOperationException("LicensePersistenceUnavailable");
        persist = PersistIsolatedLicense;
      }
      var timer = measureSearch ? Stopwatch.StartNew() : null;
      long prepareMilliseconds = 0, decisionMilliseconds = 0;
      bool entered = false;
      LicenseSessionResponse decision;
      try {
        decision = persist(context => {
          entered = true;
          prepareMilliseconds = timer?.ElapsedMilliseconds ?? 0;
          try {
            result = decide(context);
            var value = license(result);
            if (value == null || !value.Validate(LicenseSessionOperation.Inspect, context.ConfigurationHash))
              throw new InvalidDataException("Invalid metered Core response.");
            return value;
          } finally {
            decisionMilliseconds = (timer?.ElapsedMilliseconds ?? 0) - prepareMilliseconds;
          }
        });
      } finally {
        if (timer != null) {
          if (!entered) prepareMilliseconds = timer.ElapsedMilliseconds;
          MeasurePerformance("search-license-prepare", prepareMilliseconds);
          MeasurePerformance("search-decision", decisionMilliseconds, entered ? 1 : 0);
          MeasurePerformance("search-license-commit", timer.ElapsedMilliseconds - prepareMilliseconds - decisionMilliseconds);
        }
      }
      if (decision == null || !decision.AllowsExecution())
        throw new LicenseAccessException(decision?.Status ?? LicenseAccessStatus.LoginRequired,
          decision?.PreviouslySubscribed ?? false);
      return result;
    }

    /// <summary>Retains encrypted test state in memory without bypassing the production Core policy.</summary>
    private static LicenseSessionResponse PersistIsolatedLicense(Func<LicenseContext, LicenseSessionResponse> operation) {
      lock (Gate) {
        if (isolatedLicense == null) {
          string hash;
          using (var sha = SHA256.Create()) hash = Convert.ToBase64String(sha.ComputeHash(Array.Empty<byte>()));
          isolatedLicense = LicenseSession(new LicenseSessionRequest {
            Operation = LicenseSessionOperation.Initialize, Context = new LicenseContext { ConfigurationHash = hash }
          }).Context;
        }
        var response = operation(isolatedLicense);
        isolatedLicense = response.Context;
        return response;
      }
    }
  }
}
