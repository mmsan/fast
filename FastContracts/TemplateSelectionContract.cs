using System;
using System.Collections.Generic;

namespace FastContracts {
  public enum TemplateSelectionEditKind { Branch, Child, Number }

  /// <summary>A complete grammar-token rewrite at an offset in the current template.</summary>
  public sealed class TemplateSelectionEdit {
    public TemplateSelectionEditKind Kind { get; set; }
    public int Start { get; set; }
    public int Length { get; set; }
    public bool Keep { get; set; }
    public int NumberIndex { get; set; }
    public TemplateNumberKind NumberKind { get; set; }
    public List<TemplateSelectionEdit> Children { get; set; }
  }

  /// <summary>One authorized original command template and its bounded condition facts.</summary>
  public sealed class TemplateSelectionRequest {
    public const int MaxTemplateLength = 16384;
    public string Template { get; set; }
    public string Name { get; set; }
    public bool HasArguments { get; set; }
    public bool[] Has { get; set; }
    public double? FirstNumber { get; set; }
    public double? SecondNumber { get; set; }
    public string FirstNumberText { get; set; }
    public string SecondNumberText { get; set; }

    /// <summary>Rejects oversized input and nonfinite caller numbers.</summary>
    public bool IsValid() {
      return Template != null && Template.Length <= MaxTemplateLength && Name != null && Name.Length <= 16384 &&
        Has != null && Has.Length <= CommandConditionRequest.MaxFlags && Finite(FirstNumber) && Finite(SecondNumber) &&
        FirstNumberText != null && FirstNumberText.Length <= 64 && SecondNumberText != null && SecondNumberText.Length <= 64;
    }

    /// <summary>Accepts only finite input numbers.</summary>
    private static bool Finite(double? value) {
      return !value.HasValue || !double.IsNaN(value.Value) && !double.IsInfinity(value.Value);
    }
  }

  /// <summary>Closed decisions expressed solely as source-bound rewrites.</summary>
  public sealed class TemplateSelectionResponse {
    public List<TemplateSelectionEdit> Edits { get; set; }
    public string Error { get; set; }
  }
}
