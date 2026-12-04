using System;
using System.IO;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    /// <summary>Tests a disposable protector inside Core: 0 failed, 1 TPM, 2 DPAPI fallback.</summary>
    public static int ProbeDataProtection() {
      return ProtectData(new ProtectedDataRequest { Domain = 1, Action = ProtectedDataAction.Probe })[0];
    }

    /// <summary>Returns independent TPM and DPAPI probe results as two fixed 16-byte records.</summary>
    public static byte[] ProbeDataProtectionDetailed() {
      return ProtectData(new ProtectedDataRequest { Domain = 1, Action = ProtectedDataAction.ProbeDetailed });
    }

    /// <summary>Allows for TPM key creation and finalization by Create and the protection probes.</summary>
    private static int ProtectedDataTimeoutMilliseconds(ProtectedDataAction action) {
      return action == ProtectedDataAction.Create || action == ProtectedDataAction.Probe ||
        action == ProtectedDataAction.ProbeDetailed ? 30000 : 5000;
    }

    /// <summary>Runs one bounded native protection operation in restricted Core and validates its result.</summary>
    public static byte[] ProtectData(ProtectedDataRequest request) {
      if (request == null || !request.Validate()) throw new ArgumentException("Invalid protected data request.", nameof(request));
      var reply = CallCore<ProtectedDataRequest, ProtectedDataResponse>(ProtocolOperation.ProtectedData, request,
        timeoutMilliseconds: ProtectedDataTimeoutMilliseconds(request.Action));
      if (reply == null || reply.Result == null) throw new InvalidDataException("Invalid protected data response.");
      int limit = request.Action == ProtectedDataAction.Create || request.Action == ProtectedDataAction.Recover ? 8500 :
        request.Action == ProtectedDataAction.WrapRecovery || request.Action == ProtectedDataAction.ChangeRecovery ? 16384 :
        request.Action == ProtectedDataAction.DeriveLocalEncryption ? 32 : request.Action == ProtectedDataAction.Discard ? 0 :
        request.Action == ProtectedDataAction.Probe ? 1 : request.Action == ProtectedDataAction.ProbeDetailed ? 32 : ProtectedDataRequest.MaxOutput;
      if (reply.Result.Length > ((limit + 2) / 3) * 4) throw new InvalidDataException("Invalid protected data response.");
      byte[] result;
      try { result = Convert.FromBase64String(reply.Result); }
      catch (FormatException) { throw new InvalidDataException("Invalid protected data response."); }
      if (result.Length > limit || (result.Length == 0) != (request.Action == ProtectedDataAction.Discard) ||
          (request.Action == ProtectedDataAction.DeriveLocalEncryption && result.Length != 32) ||
          Convert.ToBase64String(result) != reply.Result ||
          (request.Action == ProtectedDataAction.Probe && (result.Length != 1 || result[0] > 2)) ||
          (request.Action == ProtectedDataAction.ProbeDetailed && (result.Length != 32 ||
            result[0] > 1 || result[16] > 1 || result[1] > 13 || result[2] > 3 || result[18] > 3 ||
            (result[17] != 0 && result[17] != 1 && result[17] != 2 && result[17] != 3 && result[17] != 12) ||
            result[3] != 0 || result[19] != 0 ||
            (result[0] == 1 && (result[1] != 0 || result[2] != 0 || BitConverter.ToUInt32(result, 4) != 0 || BitConverter.ToUInt32(result, 8) != 0)) ||
            (result[16] == 1 && (result[17] != 0 || result[18] != 0 || BitConverter.ToUInt32(result, 20) != 0 || BitConverter.ToUInt32(result, 24) != 0)) ||
            (result[0] == 0 && result[1] == 0) || (result[16] == 0 && result[17] == 0)))) {
        Array.Clear(result, 0, result.Length);
        throw new InvalidDataException("Invalid protected data response.");
      }
      return result;
    }
  }
}
