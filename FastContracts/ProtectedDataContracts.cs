using System;
using System.IO;
using System.Runtime.Serialization;

namespace FastContracts {
  public enum ProtectedDataAction {
    Create = 1, Encrypt, Decrypt, WrapRecovery, Recover, ChangeRecovery,
    Discard, PortableEncrypt, PortableDecrypt, Probe, ProbeDetailed, DeriveLocalEncryption
  }

  [DataContract]
  public sealed class ProtectedDataRequest {
    public const int MaxInput = 16 * 1024 * 1024;
    public const int MaxOutput = MaxInput + 1024;
    [DataMember] public int Domain { get; set; }
    [DataMember] public ProtectedDataAction Action { get; set; }
    [DataMember(EmitDefaultValue = false)] public string Local { get; set; }
    [DataMember(EmitDefaultValue = false)] public string Context { get; set; }
    [DataMember(EmitDefaultValue = false)] public string Input { get; set; }
    [DataMember(EmitDefaultValue = false)] public string Token { get; set; }
    [DataMember(EmitDefaultValue = false)] public string Recovery { get; set; }
    [DataMember(EmitDefaultValue = false)] public string OldToken { get; set; }

    /// <summary>Rejects unsupported domains, fields, and oversized encoded data before native dispatch.</summary>
    public bool Validate() {
      if (Domain < 1 || Domain > 4 || !Enum.IsDefined(typeof(ProtectedDataAction), Action)) return false;
      bool local = Local != null, context = Context != null, input = Input != null;
      bool token = Token != null, recovery = Recovery != null, old = OldToken != null;
      if (Action == ProtectedDataAction.DeriveLocalEncryption) {
        return Domain == 2 && input && !local && !context && !token && !recovery && !old &&
          Valid(Input, 4096, false, true);
      }
      if ((Action == ProtectedDataAction.WrapRecovery || Action == ProtectedDataAction.Recover ||
           Action == ProtectedDataAction.ChangeRecovery || Action == ProtectedDataAction.PortableEncrypt ||
           Action == ProtectedDataAction.PortableDecrypt) && Domain != 2) return false;
      switch (Action) {
        case ProtectedDataAction.Probe:
        case ProtectedDataAction.ProbeDetailed:
          if (Domain != 1 || local || context || input || token || recovery || old) return false;
          break;
        case ProtectedDataAction.Create:
          if (local || context || input || token || recovery || old) return false;
          break;
        case ProtectedDataAction.Encrypt:
        case ProtectedDataAction.Decrypt:
          if (!local || !context || !input || token || recovery || old) return false;
          break;
        case ProtectedDataAction.WrapRecovery:
          if (!local || !token || context || input || recovery || old) return false;
          break;
        case ProtectedDataAction.Recover:
          if (!recovery || !token || local || context || input || old) return false;
          break;
        case ProtectedDataAction.ChangeRecovery:
          if (!local || !recovery || !token || !old || context || input) return false;
          break;
        case ProtectedDataAction.Discard:
          if (!local || context || input || token || recovery || old) return false;
          break;
        default:
          if (!context || !input || !token || local || recovery || old) return false;
          break;
      }
      return Valid(Local, 8500, false, true) && Valid(Context, 256) && Valid(Input, MaxInput) &&
        Valid(Recovery, 16384, false, true) && Valid(Token, 32, true) && Valid(OldToken, 32, true);
    }

    /// <summary>Checks a bounded canonical base64 field without retaining decoded sensitive bytes.</summary>
    private static bool Valid(string value, int limit, bool exact = false, bool nonempty = false) {
      if (value == null) return true;
      if (value.Length > ((limit + 2) / 3) * 4) return false;
      byte[] decoded = null;
      try {
        decoded = Convert.FromBase64String(value);
        return decoded.Length <= limit && (!exact || decoded.Length == limit) && (!nonempty || decoded.Length > 0) &&
          Convert.ToBase64String(decoded) == value;
      } catch (FormatException) { return false; }
      finally { if (decoded != null) Array.Clear(decoded, 0, decoded.Length); }
    }
  }

  [DataContract]
  public sealed class ProtectedDataResponse {
    [DataMember] public string Result { get; set; }
  }
}
