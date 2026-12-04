namespace FastContracts {
  /// <summary>Requests short metering admission for the exact serialized recognition input.</summary>
  public sealed class VisionAdmissionRequest {
    public const int MaxRequestBytes = 2048;
    public ProtocolOperation Feature { get; set; }
    public byte[] Request { get; set; }
    public LicenseContext Context { get; set; }

    /// <summary>Bounds the inner descriptor before it is decoded or passed to native code.</summary>
    public static bool ValidRequest(byte[] request) {
      return request != null && request.Length > 0 && request.Length <= MaxRequestBytes;
    }
  }

  /// <summary>Returns a validated license transition and, only on success, one request-local permit.</summary>
  public sealed class VisionAdmissionResponse {
    public LicenseSessionResponse License { get; set; }
    public ulong Ticket { get; set; }
  }

  /// <summary>Claims an admission on its original Core connection without another state write.</summary>
  public sealed class VisionExecutionRequest {
    public ulong Ticket { get; set; }
    public byte[] Request { get; set; }
  }

  /// <summary>Distinguishes revoked or invalid admission from an actual empty recognition result.</summary>
  public sealed class VisionExecutionResponse<TResult> where TResult : class {
    public bool Denied { get; set; }
    public TResult Result { get; set; }
  }
}
