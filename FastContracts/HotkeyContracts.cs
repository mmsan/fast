using System.Runtime.Serialization;

namespace FastContracts {
  [DataContract]
  public sealed class HotkeyRequest {
    [DataMember] public string Process { get; set; }
    [DataMember] public bool Disabled { get; set; }
    [DataMember] public int Trigger { get; set; } = -1;
    [DataMember] public HotkeyRule[] Rules { get; set; }
    [DataMember] public HotkeyScope[] Scopes { get; set; }
    [DataMember] public LicenseContext License { get; set; }
    [DataMember] public int[] CommandTokens { get; set; }
  }

  [DataContract]
  public sealed class HotkeyRule {
    [DataMember] public int Id { get; set; }
    [DataMember] public bool Registered { get; set; }
    [DataMember] public HotkeyGroup[] Groups { get; set; }
  }

  [DataContract]
  public sealed class HotkeyGroup {
    [DataMember] public string Process { get; set; }
    // The open owner evaluates title/URL eligibility without forwarding browser secrets.
    [DataMember] public int[] EligibleCommands { get; set; }
  }

  [DataContract]
  public sealed class HotkeyScope {
    [DataMember] public string Process { get; set; }
    [DataMember] public int[] Rules { get; set; }
  }

  [DataContract]
  public sealed class HotkeyResponse {
    [DataMember] public int[] Unregister { get; set; }
    [DataMember] public int[] Register { get; set; }
    [DataMember] public int Command { get; set; } = -1;
    [DataMember] public LicenseSessionResponse License { get; set; }
  }
}
