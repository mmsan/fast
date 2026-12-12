using System;
using System.Linq;

namespace FastContracts {
  /// <summary>Lexical facts about one caller-owned step; no script, payload, path or window data.</summary>
  public sealed class ScriptStepFact {
    public bool Ignored { get; set; }
    public bool Sleep { get; set; }
    public bool Move { get; set; }
    public bool ValidDelay { get; set; }
    public int Delay { get; set; }
    public int HotkeyDelay { get; set; }
    public bool SingleKey { get; set; }
  }

  /// <summary>One synchronous script invocation represented only by bounded syntax facts.</summary>
  public sealed class ScriptGroupRequest {
    public LicenseContext License { get; set; }
    public ScriptStepFact[] Steps { get; set; }

    /// <summary>Bounds the plan size and restricts host-owned hotkey defaults.</summary>
    public bool IsValid() {
      return (License == null || License.Validate(true)) && Steps != null && Steps.Length <= 4096 && Steps.All(s => s != null && s.Delay >= 0 &&
        (s.HotkeyDelay == 0 || s.HotkeyDelay == 88 || s.HotkeyDelay == 100));
    }
  }

  /// <summary>Groups original step indices and supplies a source-bound wait decision.</summary>
  public sealed class ScriptExecutionGroup {
    public int[] Indices { get; set; }
    public int Delay { get; set; }
    public int DelaySource { get; set; } = -1;
    public bool HotkeyDefault { get; set; }
    public bool NeedsEnglish { get; set; }
  }

  public sealed class ScriptGroupResponse {
    public LicenseSessionResponse License { get; set; }
    public bool InvalidDelay { get; set; }
    public ScriptExecutionGroup[] Groups { get; set; }
  }
}
