using System;
using System.Runtime.Serialization;

namespace FastContracts {
  public enum ScriptAuthorizationOperation { Inspect = 0, ChangeTrustedSet = 1 }

  /// <summary>One host-initiated commitment check or explicit user-approved trust mutation.</summary>
  [DataContract]
  public sealed class ScriptAuthorizationRequest {
    [DataMember] public ScriptAuthorizationOperation Operation { get; set; }
    [DataMember] public LicenseContext Context { get; set; }
    [DataMember] public string TrustedSetHash { get; set; }
    [DataMember(EmitDefaultValue = false)] public string NewTrustedSetHash { get; set; }

    public bool Validate() {
      return Enum.IsDefined(typeof(ScriptAuthorizationOperation), Operation) && Context != null && Context.Validate() &&
        LicenseVerificationRequest.ValidBase64(TrustedSetHash, 32, 32) &&
        (Operation == ScriptAuthorizationOperation.ChangeTrustedSet
          ? LicenseVerificationRequest.ValidBase64(NewTrustedSetHash, 32, 32) : NewTrustedSetHash == null);
    }
  }

  /// <summary>The existing opaque Core envelope, never a replacement grant list or executor.</summary>
  [DataContract]
  public sealed class ScriptAuthorizationResponse {
    [DataMember] public LicenseContext Context { get; set; }
    [DataMember] public string TrustedSetHash { get; set; }
    [DataMember] public bool Accepted { get; set; }
    /// <summary>Core implements read-only Inspect and exact accepted-request replay without admitting arbitrary stale state.</summary>
    [DataMember] public bool ExactRetrySupported { get; set; }

    public bool Validate(ScriptAuthorizationRequest request) {
      return request != null && request.Validate() && Accepted && ExactRetrySupported && Context != null && Context.Validate() &&
        Context.ConfigurationHash == request.Context.ConfigurationHash &&
        (request.Operation != ScriptAuthorizationOperation.Inspect ||
          Context.Protector == request.Context.Protector && Context.State == request.Context.State) &&
        TrustedSetHash == (request.Operation == ScriptAuthorizationOperation.ChangeTrustedSet
          ? request.NewTrustedSetHash : request.TrustedSetHash);
    }
  }
}
