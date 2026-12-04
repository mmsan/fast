using System;
using System.Linq;

namespace FastContracts {
  /// <summary>Prepares a batch of caller-owned command definitions without receiving argument contents.</summary>
  public sealed class InputStepRequest {
    public string[] Commands { get; set; }
    public bool IsShortcut { get; set; }
    public bool IsTerminal { get; set; }
    public bool ArgumentsEndSpace { get; set; }

    /// <summary>Bounds one command execution batch.</summary>
    public bool IsValid() {
      return Commands != null && Commands.Length <= 4096 &&
        Commands.All(s => s != null && s.Length <= 1048576) &&
        Commands.Sum(s => (long)s.Length) <= 2097152;
    }
  }

  public enum InputArgumentMode { None, Defaults, Argument, EndMarkers }

  /// <summary>Selects a caller-owned default fragment by its original location.</summary>
  public sealed class InputDefaultSpan {
    public int Start { get; set; }
    public int Length { get; set; }
    public int ValueStart { get; set; }
    public int ValueLength { get; set; }
  }

  /// <summary>Numbers and source selections only; no executor, target or private argument is returned.</summary>
  public sealed class InputStepDecision {
    public bool Skip { get; set; }
    public bool ShiftSpace { get; set; }
    public bool Copy { get; set; }
    public bool InvalidCount { get; set; }
    public int Count { get; set; }
    public int CountSuffixStart { get; set; } = -1;
    public InputArgumentMode ArgumentMode { get; set; }
    public InputDefaultSpan[] Defaults { get; set; } = Array.Empty<InputDefaultSpan>();
    public int[] ArgumentSlots { get; set; } = Array.Empty<int>();
    public int CountLeft { get; set; } = -1;
    public bool HasTab { get; set; }
  }

  public sealed class InputStepResponse {
    public InputStepDecision[] Steps { get; set; }
  }
}
