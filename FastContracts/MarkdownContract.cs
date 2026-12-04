using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;

namespace FastContracts {
  public enum MarkdownOperation { Render, Widths, WideCharacters, Indent, FormatXml, FormatImageXml, Decode }

  /// <summary>One caller-initiated text conversion with display-only settings.</summary>
  public sealed class MarkdownRequest {
    public MarkdownOperation Operation { get; set; }
    public string Text { get; set; }
    public string[] Texts { get; set; }
    public double FontSize { get; set; } = 13;
    public int MarginLeft { get; set; } = 20;
    public bool IsAccurate { get; set; }
    public string ImagePrefix { get; set; }
    public string[] LinkTargets { get; set; }
    public string[] ImageTargets { get; set; }

    /// <summary>Bounds input and forbids caller-selected file or execution operations.</summary>
    public bool Validate() {
      if (Operation < MarkdownOperation.Render || Operation > MarkdownOperation.Decode ||
          Operation == MarkdownOperation.FormatXml || Operation == MarkdownOperation.FormatImageXml ||
          double.IsNaN(FontSize) || double.IsInfinity(FontSize) || FontSize < 1 || FontSize > 256 ||
          MarginLeft < 0 || MarginLeft > 4096 || !ValidTargets(LinkTargets) || !ValidTargets(ImageTargets)) return false;
      if (Operation == MarkdownOperation.WideCharacters) return true;
      if (Operation == MarkdownOperation.Widths)
        return Texts != null && Texts.Length <= 4096 &&
          Texts.All(text => text != null && text.Length <= 1048576) &&
          Texts.Sum(text => (long)text.Length) <= 1048576;
      return Text != null && Text.Length <= 1048576 &&
        (Operation != MarkdownOperation.Render || ImagePrefix != null &&
          Regex.IsMatch(ImagePrefix, @"\A__md_[a-f0-9]{32}_\z"));
    }

    /// <summary>Bounds caller-owned resource tables independently of the original document.</summary>
    private static bool ValidTargets(string[] targets) {
      return targets == null || targets.Length <= 200000 &&
        targets.All(value => value != null && value.Length <= 32768) &&
        targets.Sum(value => (long)value.Length) <= 8 * 1048576;
    }
  }

  /// <summary>Image metadata; the host authorizes every source against the supplied document.</summary>
  public sealed class MarkdownImage {
    public string Name { get; set; }
    public int? TargetId { get; set; }
    [IgnoreDataMember]
    public string Url { get; set; }
    [IgnoreDataMember]
    public string Line { get; set; }
    public bool TrackWidth { get; set; }
  }

  /// <summary>A formula in the supplied text; the host owns MathJax and temporary image files.</summary>
  public sealed class MarkdownFormula {
    public string Name { get; set; }
    public string Latex { get; set; }
    public string SourceText { get; set; }
  }

  /// <summary>Display output only; persistence and UI effects require additional open-side authorization.</summary>
  public sealed class MarkdownResponse {
    public string Text { get; set; }
    public MarkdownNode Document { get; set; }
    [IgnoreDataMember]
    public string DisplayText { get; set; }
    public double[] Widths { get; set; }
    public string WideCharacters { get; set; }
    public List<MarkdownImage> Images { get; set; } = new List<MarkdownImage>();
    public List<MarkdownFormula> Formulas { get; set; } = new List<MarkdownFormula>();
    public List<string> CopyBodies { get; set; } = new List<string>();
    [IgnoreDataMember]
    public Dictionary<string, string> Copies { get; set; } = new Dictionary<string, string>();
    public string LastCopyText { get; set; }
    public bool HasLoading { get; set; }
    public List<string> Marks { get; set; } = new List<string>();

    /// <summary>Bounds response allocation and values before contextual host validation.</summary>
    public bool Validate(MarkdownRequest request) {
      if (request == null || !request.Validate() || Text?.Length > 8 * 1048576 ||
          WideCharacters?.Length > 65536 || LastCopyText?.Length > 1048576 ||
          Images == null || Images.Count > 4096 || Formulas == null || Formulas.Count > 4096 ||
          Copies?.Count > 4096 || CopyBodies == null || CopyBodies.Count > 4096 ||
          CopyBodies.Any(body => body == null || body.Length > 1048576) ||
          CopyBodies.Sum(body => (long)body.Length) > 8 * 1048576 || Marks == null || Marks.Count > 4096 ||
          Marks.Any(mark => mark == null || mark.Length > 256)) return false;
      if (Images.Any(image => image == null || image.Name == null || image.Name.Length > 128 ||
          !image.TargetId.HasValue || image.TargetId < 0 || image.TargetId >= 200000 || image.Url?.Length > 32768 || image.Line?.Length > 1048576) ||
          Formulas.Any(formula => formula == null || formula.Name == null || formula.Name.Length > 128 ||
            formula.Latex == null || formula.Latex.Length > 1048576 ||
            formula.SourceText == null || formula.SourceText.Length > 1048576) ||
          Copies != null && Copies.Any(pair => pair.Key == null || !Regex.IsMatch(pair.Key, @"\A[a-fA-F0-9]{32}\z") ||
            pair.Value == null || pair.Value.Length > 1048576)) return false;
      if (Widths != null && (Widths.Length > 4096 || Widths.Any(width =>
          double.IsNaN(width) || double.IsInfinity(width) || width < 0 || width > 1000000000))) return false;
      if (request.Operation != MarkdownOperation.Render &&
          (Document != null || Images.Count != 0 || Formulas.Count != 0 || Copies?.Count > 0 || CopyBodies.Count != 0 || LastCopyText != null || HasLoading)) return false;
      if (request.Operation == MarkdownOperation.Render && Document != null)
        return Text == null && Document.Validate();
      if (request.Operation == MarkdownOperation.WideCharacters) return WideCharacters != null;
      if (request.Operation == MarkdownOperation.Widths) return Widths != null && Widths.Length == request.Texts.Length;
      return Text != null && (request.Operation != MarkdownOperation.Indent || Widths != null && Widths.Length == 1);
    }
  }
}
