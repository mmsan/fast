using System;
using System.Collections.Generic;
using System.Linq;

namespace FastContracts {
  public enum ExecutionPreparationOperation { BeforeRun, IndexedNumbers, TemplateNumbers }
  public enum TemplateNumberKind { Value, Default, MissingRequired }

  /// <summary>Caller-owned facts for execution preparation, excluding scripts, paths and private input.</summary>
  public sealed class ExecutionPreparationRequest {
    public ExecutionPreparationOperation Operation { get; set; }
    public bool DifferentLastCommand { get; set; }
    public bool IsAuto { get; set; }
    public bool FromClick { get; set; }
    public bool IsJsHotkey { get; set; }
    public bool IsLanguageHotkey { get; set; }
    public bool KeepUi { get; set; }
    public bool UseLastWindow { get; set; }
    public bool IsInputOrShortcut { get; set; }
    public Dictionary<string, int> Indexes { get; set; }
    public Dictionary<string, string> Numbers { get; set; }
    public string Name { get; set; }
    public double? FirstNumber { get; set; }
    public double? SecondNumber { get; set; }

    /// <summary>Bounds the facts consumed by each preparation operation.</summary>
    public bool IsValid() {
      switch (Operation) {
        case ExecutionPreparationOperation.BeforeRun:
          return true;
        case ExecutionPreparationOperation.IndexedNumbers:
          return Indexes != null && Indexes.Count <= 4096 &&
            Indexes.All(pair => !string.IsNullOrEmpty(pair.Key) && pair.Key.Length <= 256 && pair.Value >= 0 && pair.Value < 30) &&
            Numbers != null && Numbers.Count <= 4096 &&
            Numbers.All(pair => !string.IsNullOrEmpty(pair.Key) && pair.Key.Length <= 256 && pair.Value != null && pair.Value.Length <= 256);
        case ExecutionPreparationOperation.TemplateNumbers:
          return Name != null && Name.Length <= 16384 && Finite(FirstNumber) && Finite(SecondNumber);
        default:
          return false;
      }
    }

    /// <summary>Rejects values that cannot be used as finite script numbers.</summary>
    private static bool Finite(double? value) {
      return !value.HasValue || !double.IsNaN(value.Value) && !double.IsInfinity(value.Value);
    }
  }

  /// <summary>Selects a numeric value or the caller's existing fallback without supplying executable text.</summary>
  public sealed class TemplateNumberDecision {
    public TemplateNumberKind Kind { get; set; }
    public double? Value { get; set; }

    /// <summary>Permits only the exact numeric input or a no-value outcome.</summary>
    public bool IsValid(double? original) {
      return Kind == TemplateNumberKind.Value ? Value.HasValue && Value.Equals(original) :
        (Kind == TemplateNumberKind.Default || Kind == TemplateNumberKind.MissingRequired) && !Value.HasValue;
    }
  }

  /// <summary>Bounded decisions over one caller-owned command; no execution target or script is returned.</summary>
  public sealed class ExecutionPreparationResponse {
    public ExecutionPreparationOperation Operation { get; set; }
    public bool ResetLanguageTracking { get; set; }
    public bool SkipPreparation { get; set; }
    public bool HideWindow { get; set; }
    public bool InspectSingleKey { get; set; }
    public Dictionary<int, string> Numbers { get; set; }
    public string[] RemovedKeys { get; set; }
    public TemplateNumberDecision[] TemplateNumbers { get; set; }

    /// <summary>Validates source-derived values and the host's effect limits without reimplementing business policy.</summary>
    public bool IsValid(ExecutionPreparationRequest request) {
      if (request == null || Operation != request.Operation) return false;
      switch (Operation) {
        case ExecutionPreparationOperation.BeforeRun:
          return (!ResetLanguageTracking || request.IsJsHotkey && request.IsLanguageHotkey) &&
            (!HideWindow || !request.KeepUi && !SkipPreparation) &&
            (!InspectSingleKey || !SkipPreparation && (request.UseLastWindow || request.IsInputOrShortcut));
        case ExecutionPreparationOperation.IndexedNumbers:
          return Numbers != null && Numbers.Count <= 30 && Numbers.All(pair => request.Indexes.Any(source =>
              source.Value == pair.Key && request.Numbers.TryGetValue(source.Key, out var number) && number == pair.Value)) &&
            RemovedKeys != null && RemovedKeys.Length <= request.Indexes.Count &&
            RemovedKeys.Distinct(StringComparer.Ordinal).Count() == RemovedKeys.Length &&
            RemovedKeys.All(key => key != null && request.Indexes.ContainsKey(key));
        case ExecutionPreparationOperation.TemplateNumbers:
          return TemplateNumbers != null && TemplateNumbers.Length == 2 &&
            TemplateNumbers[0] != null && TemplateNumbers[0].IsValid(request.FirstNumber) &&
            TemplateNumbers[1] != null && TemplateNumbers[1].IsValid(request.SecondNumber);
        default:
          return false;
      }
    }
  }
}
