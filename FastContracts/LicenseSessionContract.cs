using System;
using System.Runtime.Serialization;

namespace FastContracts {
  public enum LicenseRegion { China = 0, Global = 1 }
  public enum LicenseSessionOperation {
    Initialize, Inspect, BeginLogin, PrepareVerification, StageResponse, CommitPending,
    NetworkFailure, ClearAuthorization, ChangeConfiguration, PrepareFallback, MigrateTransport, FactoryReset, CommitPaidRecovery,
    ReadHostTransport, WriteHostTransport, ClearUnentitledAuthorization
  }
  public enum LicenseAccessStatus {
    Free, Paid, SubscriptionGrace, NetworkGrace, FreeLimitReached, LoginRequired,
    OnlineRequired, KeysNotConfigured, Pending, Moved, NotDue
  }

  /// <summary>Opaque closed-only licensing state and its configuration-ciphertext commitment.</summary>
  [DataContract]
  public sealed class LicenseContext {
    public const int MaxStateBytes = 4 * 1024 * 1024;
    public const int MaxContextBytes = 8 * 1024 * 1024;
    [DataMember] public string Protector { get; set; }
    [DataMember] public string State { get; set; }
    [DataMember] public string ConfigurationHash { get; set; }

    /// <summary>Accepts sealed state, or wholly absent state for initialization or explicit login recovery.</summary>
    public bool Validate(bool allowEmpty = false) {
      return LicenseVerificationRequest.ValidBase64(ConfigurationHash, 32, 32) &&
        (allowEmpty && Protector == null && State == null ||
         LicenseVerificationRequest.ValidBase64(Protector, 1, 8500) &&
         LicenseVerificationRequest.ValidBase64(State, 1, MaxStateBytes));
    }
  }

  /// <summary>Describes authenticated stored usage without carrying an entitlement or a replacement context.</summary>
  [DataContract]
  public sealed class LicenseUsageInspectionResponse {
    [DataMember(IsRequired = true)] public bool Authenticated { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool HasAccountHistory { get; set; }
    [DataMember(IsRequired = true)] public int StoredTenths { get; set; }
    [DataMember(IsRequired = true)] public int RowCount { get; set; }
    [DataMember(IsRequired = true)] public int ActiveTenths { get; set; }
    [DataMember(IsRequired = true)] public long NextExpiryUnixSeconds { get; set; }

    /// <summary>Bounds the observation independently of the build's enforcement limit.</summary>
    public bool Validate() {
      return RowCount >= 0 && RowCount <= LicenseSessionResponse.MaxStoredUsageRecords &&
        StoredTenths >= RowCount && StoredTenths <= RowCount * 10 &&
        StoredTenths <= LicenseSessionResponse.MaxStoredUsageTenths &&
        ActiveTenths >= 0 && ActiveTenths <= StoredTenths &&
        NextExpiryUnixSeconds >= 0 && NextExpiryUnixSeconds <= 253402300799L &&
        (ActiveTenths == 0) == (NextExpiryUnixSeconds == 0) && (Authenticated || RowCount == 0 && !HasAccountHistory);
    }
  }

  /// <summary>One bounded authorization action; no open-owned usage, cost, clock or entitlement field.</summary>
  [DataContract]
  public sealed class LicenseSessionRequest {
    public static readonly string EmptyHostTransport = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
      "{\"Version\":3,\"LastClock\":0,\"Sessions\":[],\"Requests\":[]}"));
    [DataMember] public LicenseSessionOperation Operation { get; set; }
    [DataMember] public LicenseContext Context { get; set; }
    [DataMember] public LicenseRegion Region { get; set; }
    [DataMember] public string Response { get; set; }
    [DataMember] public int HttpStatus { get; set; }
    [DataMember] public string NewConfigurationHash { get; set; }
    [DataMember] public string Challenge { get; set; }
    [DataMember] public string ResponseKeyModulus { get; set; }
    [DataMember] public string AuthId { get; set; }
    [DataMember] public string SourceToken { get; set; }
    [DataMember(EmitDefaultValue = false)] public string HostTransport { get; set; }

    /// <summary>Checks exact operation-specific input fields before crossing the private pipe.</summary>
    public bool Validate() {
      if (!Enum.IsDefined(typeof(LicenseSessionOperation), Operation) ||
          !Enum.IsDefined(typeof(LicenseRegion), Region) || Context == null ||
          !Context.Validate(Operation == LicenseSessionOperation.Initialize || Operation == LicenseSessionOperation.BeginLogin ||
            Operation == LicenseSessionOperation.MigrateTransport || Operation == LicenseSessionOperation.FactoryReset)) return false;
      if (Operation == LicenseSessionOperation.FactoryReset && Context.State != null) return false;
      if (Operation == LicenseSessionOperation.WriteHostTransport) {
        if (!LicenseVerificationRequest.ValidBase64(HostTransport, 1, 32768)) return false;
      } else if (HostTransport != null && (Operation != LicenseSessionOperation.FactoryReset ||
          HostTransport != EmptyHostTransport)) return false;
      var needsKey = Operation == LicenseSessionOperation.BeginLogin ||
        Operation == LicenseSessionOperation.PrepareVerification || Operation == LicenseSessionOperation.PrepareFallback;
      if (needsKey ? !LicenseVerificationRequest.ValidBase64(ResponseKeyModulus, 256, 256) : ResponseKeyModulus != null) return false;
      if (Operation == LicenseSessionOperation.PrepareVerification ?
          !LicenseVerificationRequest.ValidBase64(AuthId, 32, 32) : AuthId != null) return false;
      if (Operation == LicenseSessionOperation.PrepareFallback ?
          !LicenseVerificationRequest.ValidBase64(SourceToken, 1, 2048) : SourceToken != null) return false;
      if (Operation == LicenseSessionOperation.StageResponse)
        return LicenseVerificationRequest.ValidBase64(Response, 1, 4096) &&
          (HttpStatus == 200 || HttpStatus == 403 || HttpStatus == 409) && NewConfigurationHash == null && Challenge == null;
      if (Response != null || HttpStatus != 0) return false;
      if (Operation == LicenseSessionOperation.ChangeConfiguration)
        return LicenseVerificationRequest.ValidBase64(NewConfigurationHash, 32, 32) && Challenge == null;
      if (NewConfigurationHash != null) return false;
      if (Operation == LicenseSessionOperation.ClearUnentitledAuthorization &&
          Region != LicenseRegion.Global) return false;
      return Operation == LicenseSessionOperation.PrepareFallback ?
        LicenseVerificationRequest.ValidBase64(Challenge, 32, 32) : Challenge == null;
    }
  }

  /// <summary>Bounded status and opaque persistence; Core cannot supply any outbound authorization data.</summary>
  [DataContract]
  public sealed class LicenseSessionResponse {
#if FAST_LICENSE_ACCEPTANCE_TEST_QUOTA
#error Only the production free quota of 100 uses is supported.
#endif
    public const int UsageLimitTenths = 1000;
    public const string LicenseQuotaProfile = "production";
    public const int NativeQuotaProtocolFlag = 0;
    // Retain historical usage, including older one-tenth usage records.
    public const int MaxStoredUsageTenths = 100000;
    public const int MaxStoredUsageRecords = 100000;
    [DataMember] public LicenseContext Context { get; set; }
    [DataMember] public LicenseAccessStatus Status { get; set; }
    [DataMember] public LicenseRegion RegisteredRegion { get; set; }
    [DataMember] public bool HasAuthorization { get; set; }
    [DataMember] public bool HasRegionalAuthorization { get; set; }
    [DataMember] public bool VerificationRequired { get; set; }
    [DataMember] public bool PreviouslySubscribed { get; set; }
    [DataMember] public bool PendingCommitted { get; set; }
    [DataMember] public int UsedTenths { get; set; }
    [DataMember] public int RemainingTenths { get; set; }
    [DataMember] public long WindowEndsAt { get; set; }
    [DataMember] public long SubscriptionExpiresAt { get; set; }
    [DataMember] public string AuthId { get; set; }
    [DataMember] public string ResponseKeyModulus { get; set; }
    [DataMember] public string SourceKeyModulus { get; set; }
    [DataMember] public string Token { get; set; }
    [DataMember] public string Proof { get; set; }
    [DataMember(EmitDefaultValue = false)] public string HostTransport { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool? HostTransportAuthenticated { get; set; }

    /// <summary>Bounds persistence and rejects every outbound transport field from Core.</summary>
    public bool Validate(LicenseSessionOperation operation, string configurationHash) {
      if (!Enum.IsDefined(typeof(LicenseAccessStatus), Status) ||
          !Enum.IsDefined(typeof(LicenseRegion), RegisteredRegion) || Context == null || !Context.Validate() ||
          Context.ConfigurationHash != configurationHash || UsedTenths < 0 || UsedTenths > UsageLimitTenths ||
          RemainingTenths < 0 || RemainingTenths > UsageLimitTenths || UsedTenths + RemainingTenths != UsageLimitTenths ||
          WindowEndsAt < 0 || WindowEndsAt > 253402300799L || SubscriptionExpiresAt < 0 ||
          SubscriptionExpiresAt > 253402300799L) return false;
      bool transportOperation = operation == LicenseSessionOperation.ReadHostTransport || operation == LicenseSessionOperation.WriteHostTransport;
      if (HostTransportAuthenticated.HasValue != transportOperation ||
          (HostTransportAuthenticated == false && Status != LicenseAccessStatus.LoginRequired) ||
          (HostTransport != null && (HostTransportAuthenticated != true || !LicenseVerificationRequest.ValidBase64(HostTransport, 1, 32768)))) return false;
      return (!PendingCommitted || operation == LicenseSessionOperation.CommitPending || operation == LicenseSessionOperation.CommitPaidRecovery) &&
        AuthId == null && ResponseKeyModulus == null && SourceKeyModulus == null && Token == null && Proof == null;
    }

    /// <summary>Permits execution only after Core has assessed the protected state and charged its own meter.</summary>
    public bool AllowsExecution() {
      return Status == LicenseAccessStatus.Free || Status == LicenseAccessStatus.Paid ||
        Status == LicenseAccessStatus.SubscriptionGrace || Status == LicenseAccessStatus.NetworkGrace;
    }
  }
}
