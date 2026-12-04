using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Xml;

namespace FastContracts {
  public enum MarkdownNodeKind {
    Document, Text, Paragraph, Span, LineBreak, Table, Column, RowGroup, Row, Cell,
    Link, Image, Formula, Badge, Spacer, Loading
  }

  public enum MarkdownTone {
    Inherit, Accent, Strong, Muted, HeaderSurface, CodeSurface, Line, Tip, Border,
    ConsoleBorder, Success, Text, DarkSuccess, OldText, Underline, CodeBorder,
    Transparent, Selection
  }

  public enum MarkdownMarker { None, Color, Separator, NoFind, Important, KeepEmpty, Highlight }

  public enum MarkdownAlignment { Default, Left, Center, Right }

  /// <summary>Four bounded display measurements with no WPF property names.</summary>
  [DataContract]
  public sealed class MarkdownInsets {
    [DataMember(EmitDefaultValue = false)]
    public double Left { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public double Top { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public double Right { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public double Bottom { get; set; }
  }

  /// <summary>One fixed-kind Markdown display node, validated before host rendering.</summary>
  [DataContract]
  public sealed class MarkdownNode {
    private const int MaxNodes = 200000;
    private const int MaxDepth = 128;
    private const int MaxTextLength = 8 * 1048576;
    private static readonly Regex SafeName = new Regex(@"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex FormulaTarget = new Regex(@"\Afast-formula:[0-9]+\z", RegexOptions.CultureInvariant);

    [DataMember(EmitDefaultValue = false)]
    public MarkdownNodeKind Kind { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public string Text { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public List<MarkdownNode> Children { get; set; } = new List<MarkdownNode>();
    [DataMember(EmitDefaultValue = false)]
    public MarkdownTone Tone { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public MarkdownTone Background { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public MarkdownTone BorderTone { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public MarkdownInsets Margin { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public MarkdownInsets Padding { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public MarkdownInsets Border { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public double? Width { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public double? Height { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public double? FontSize { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public double? LineHeight { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public bool AccentWeight { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public bool CodeFont { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public bool PreserveSpace { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public MarkdownMarker Marker { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public MarkdownAlignment Alignment { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public string Tooltip { get; set; }
    [IgnoreDataMember]
    public string Target { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public int? TargetId { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public int? CopyId { get; set; }
    [DataMember(EmitDefaultValue = false)]
    public string ResourceName { get; set; }
    [DataMember]
    public bool Underline { get; set; } = true;
    [DataMember(EmitDefaultValue = false)]
    public bool InlineContainer { get; set; }

    [Flags]
    private enum NodeField {
      Text = 1, Tone = 1 << 1, Background = 1 << 2, BorderTone = 1 << 3,
      Margin = 1 << 4, Padding = 1 << 5, Border = 1 << 6, Width = 1 << 7,
      Height = 1 << 8, FontSize = 1 << 9, LineHeight = 1 << 10,
      AccentWeight = 1 << 11, CodeFont = 1 << 12, PreserveSpace = 1 << 13,
      Marker = 1 << 14, Alignment = 1 << 15, Tooltip = 1 << 16, Target = 1 << 17,
      ResourceName = 1 << 18, Underline = 1 << 19, InlineContainer = 1 << 20,
      TargetId = 1 << 21, CopyId = 1 << 22
    }

    /// <summary>Checks node kinds, tree shape, string totals and finite display measurements.</summary>
    public bool Validate() {
      if (Kind != MarkdownNodeKind.Document) return false;

      var pending = new Stack<Tuple<MarkdownNode, int>>();
      var seen = new HashSet<MarkdownNode>();
      pending.Push(Tuple.Create(this, 1));
      var nodeCount = 0;
      long textLength = 0;
      while (pending.Count != 0) {
        var item = pending.Pop();
        var node = item.Item1;
        if (node == null || item.Item2 > MaxDepth || ++nodeCount > MaxNodes || !seen.Add(node) ||
            !Enum.IsDefined(typeof(MarkdownNodeKind), node.Kind) ||
            !Enum.IsDefined(typeof(MarkdownTone), node.Tone) ||
            !Enum.IsDefined(typeof(MarkdownTone), node.Background) ||
            !Enum.IsDefined(typeof(MarkdownTone), node.BorderTone) ||
            !Enum.IsDefined(typeof(MarkdownMarker), node.Marker) ||
            !Enum.IsDefined(typeof(MarkdownAlignment), node.Alignment) ||
            node.Children == null || node.Children.Count > MaxNodes || !ValidNode(node)) return false;

        if (!AddText(ref textLength, node.Text) || !AddText(ref textLength, node.Tooltip) ||
            !AddText(ref textLength, node.Target) || !AddText(ref textLength, node.ResourceName) ||
            textLength > MaxTextLength) return false;

        if (node.Kind == MarkdownNodeKind.Table && !ValidTable(node.Children)) return false;
        foreach (var child in node.Children) {
          if (child == null || !CanContain(node.Kind, child.Kind) ||
              node.Kind == MarkdownNodeKind.Document && child.Kind == MarkdownNodeKind.Text &&
              !string.IsNullOrWhiteSpace(child.Text)) return false;
          pending.Push(Tuple.Create(child, item.Item2 + 1));
        }
      }
      return true;
    }

    /// <summary>Adds one string length while rejecting oversized individual fields.</summary>
    private static bool AddText(ref long total, string value) {
      if (value == null) return true;
      if (value.Length > MaxTextLength) return false;
      try { XmlConvert.VerifyXmlChars(value); }
      catch (XmlException) { return false; }
      total += value.Length;
      return total <= MaxTextLength;
    }

    /// <summary>Checks fields that are meaningful for each fixed node kind.</summary>
    private static bool ValidNode(MarkdownNode node) {
      if (!ValidInsets(node.Margin, true) || !ValidInsets(node.Padding, false) ||
          !ValidInsets(node.Border, false) || !ValidMeasure(node.Width, false) ||
          !ValidMeasure(node.Height, false) || !ValidMeasure(node.FontSize, false) ||
          !ValidMeasure(node.LineHeight, false)) return false;
      if (node.Target != null && node.Target.Length > 32768 ||
          node.TargetId < 0 || node.TargetId >= 200000 || node.CopyId < 0 || node.CopyId >= 4096 ||
          node.ResourceName != null && (node.ResourceName.Length > 128 || !SafeName.IsMatch(node.ResourceName)) ||
          node.Tooltip != null && node.Tooltip.Length > 1048576) return false;
      if (!OnlySupportedFields(node) || !ValidMarker(node.Kind, node.Marker)) return false;

      switch (node.Kind) {
        case MarkdownNodeKind.Text:
          return node.Text != null && node.Children.Count == 0;
        case MarkdownNodeKind.Document:
          return node.Text == null && node.Target == null && node.ResourceName == null && node.Tooltip == null;
        case MarkdownNodeKind.Link:
          return node.Text == null && (node.TargetId.HasValue != node.CopyId.HasValue) &&
                 (node.Target == null || !node.Target.StartsWith("{", StringComparison.Ordinal)) &&
                 node.ResourceName == null &&
                 node.Width == null && node.Height == null && node.FontSize == null && node.LineHeight == null;
        case MarkdownNodeKind.Image:
          return node.Text == null && node.TargetId.HasValue &&
                 (node.Target == null || !node.Target.StartsWith("{", StringComparison.Ordinal)) &&
                 node.ResourceName != null && node.Children.Count == 0;
        case MarkdownNodeKind.Formula:
          return node.Text == null && node.TargetId.HasValue &&
                 (node.Target == null || FormulaTarget.IsMatch(node.Target)) &&
                 node.ResourceName != null && node.Children.Count == 0;
        case MarkdownNodeKind.Column:
          return node.Text == null && node.Target == null && node.ResourceName == null &&
                 node.Width.HasValue && node.Children.Count == 0;
        case MarkdownNodeKind.LineBreak:
        case MarkdownNodeKind.Loading:
          return node.Text == null && node.Target == null && node.ResourceName == null &&
                 node.Children.Count == 0;
        default:
          return node.Text == null && node.Target == null && node.ResourceName == null;
      }
    }

    /// <summary>Checks a table's required columns-then-row-group child order.</summary>
    private static bool ValidTable(IList<MarkdownNode> children) {
      var rowGroupIndex = -1;
      for (var i = 0; i < children.Count; i++) {
        if (children[i] == null) return false;
        if (children[i].Kind == MarkdownNodeKind.RowGroup) {
          if (rowGroupIndex >= 0) return false;
          rowGroupIndex = i;
        } else if (rowGroupIndex >= 0 || children[i].Kind != MarkdownNodeKind.Column) return false;
      }
      return rowGroupIndex > 0 && rowGroupIndex == children.Count - 1;
    }

    /// <summary>Restricts children to the display grammar consumed by the open writer.</summary>
    private static bool CanContain(MarkdownNodeKind parent, MarkdownNodeKind child) {
      switch (parent) {
        case MarkdownNodeKind.Document:
          return child == MarkdownNodeKind.Paragraph || child == MarkdownNodeKind.Table || child == MarkdownNodeKind.Text;
        case MarkdownNodeKind.Paragraph:
        case MarkdownNodeKind.Span:
        case MarkdownNodeKind.Link:
        case MarkdownNodeKind.Badge:
          return IsInline(child);
        case MarkdownNodeKind.Cell:
          return child == MarkdownNodeKind.Paragraph || child == MarkdownNodeKind.Table || IsInline(child);
        case MarkdownNodeKind.RowGroup:
          return child == MarkdownNodeKind.Row;
        case MarkdownNodeKind.Row:
          return child == MarkdownNodeKind.Cell;
        case MarkdownNodeKind.Table:
          return child == MarkdownNodeKind.Column || child == MarkdownNodeKind.RowGroup;
        default:
          return false;
      }
    }

    /// <summary>Identifies the fixed inline nodes accepted by paragraph-like parents.</summary>
    private static bool IsInline(MarkdownNodeKind kind) {
      return kind == MarkdownNodeKind.Text || kind == MarkdownNodeKind.Span ||
             kind == MarkdownNodeKind.LineBreak || kind == MarkdownNodeKind.Link ||
             kind == MarkdownNodeKind.Image || kind == MarkdownNodeKind.Formula ||
             kind == MarkdownNodeKind.Badge || kind == MarkdownNodeKind.Spacer ||
             kind == MarkdownNodeKind.Loading;
    }

    /// <summary>Rejects fields that the fixed writer cannot express for this node kind.</summary>
    private static bool OnlySupportedFields(MarkdownNode node) {
      NodeField allowed;
      switch (node.Kind) {
        case MarkdownNodeKind.Document:
          allowed = NodeField.Padding | NodeField.Width;
          break;
        case MarkdownNodeKind.Text:
          allowed = NodeField.Text;
          break;
        case MarkdownNodeKind.Paragraph:
          allowed = NodeField.Tone | NodeField.BorderTone | NodeField.Margin | NodeField.Padding |
                    NodeField.Border | NodeField.Marker;
          break;
        case MarkdownNodeKind.Span:
          allowed = NodeField.Tone | NodeField.FontSize | NodeField.AccentWeight | NodeField.PreserveSpace |
                    NodeField.Marker | NodeField.Tooltip;
          break;
        case MarkdownNodeKind.LineBreak:
          allowed = NodeField.Marker;
          break;
        case MarkdownNodeKind.Table:
          allowed = NodeField.Tone | NodeField.BorderTone | NodeField.Margin | NodeField.Padding |
                    NodeField.Border | NodeField.PreserveSpace;
          break;
        case MarkdownNodeKind.Column:
          allowed = NodeField.Width;
          break;
        case MarkdownNodeKind.Cell:
          allowed = NodeField.Tone | NodeField.Background | NodeField.BorderTone | NodeField.Padding |
                    NodeField.Border | NodeField.Marker | NodeField.Alignment | NodeField.CodeFont;
          break;
        case MarkdownNodeKind.Link:
          allowed = NodeField.Tone | NodeField.Target | NodeField.TargetId | NodeField.CopyId | NodeField.Underline;
          break;
        case MarkdownNodeKind.Image:
        case MarkdownNodeKind.Formula:
          allowed = NodeField.Target | NodeField.TargetId | NodeField.ResourceName;
          break;
        case MarkdownNodeKind.Badge:
          allowed = NodeField.Background | NodeField.BorderTone | NodeField.Margin | NodeField.Padding |
                    NodeField.Border | NodeField.Height | NodeField.FontSize | NodeField.LineHeight |
                    NodeField.CodeFont | NodeField.PreserveSpace | NodeField.InlineContainer;
          break;
        case MarkdownNodeKind.Spacer:
          allowed = NodeField.Margin | NodeField.Width | NodeField.Height | NodeField.FontSize |
                    NodeField.LineHeight | NodeField.InlineContainer;
          break;
        default:
          allowed = 0;
          break;
      }

      NodeField actual = 0;
      if (node.Text != null) actual |= NodeField.Text;
      if (node.Tone != MarkdownTone.Inherit) actual |= NodeField.Tone;
      if (node.Background != MarkdownTone.Inherit) actual |= NodeField.Background;
      if (node.BorderTone != MarkdownTone.Inherit) actual |= NodeField.BorderTone;
      if (node.Margin != null) actual |= NodeField.Margin;
      if (node.Padding != null) actual |= NodeField.Padding;
      if (node.Border != null) actual |= NodeField.Border;
      if (node.Width.HasValue) actual |= NodeField.Width;
      if (node.Height.HasValue) actual |= NodeField.Height;
      if (node.FontSize.HasValue) actual |= NodeField.FontSize;
      if (node.LineHeight.HasValue) actual |= NodeField.LineHeight;
      if (node.AccentWeight) actual |= NodeField.AccentWeight;
      if (node.CodeFont) actual |= NodeField.CodeFont;
      if (node.PreserveSpace) actual |= NodeField.PreserveSpace;
      if (node.Marker != MarkdownMarker.None) actual |= NodeField.Marker;
      if (node.Alignment != MarkdownAlignment.Default) actual |= NodeField.Alignment;
      if (node.Tooltip != null) actual |= NodeField.Tooltip;
      if (node.Target != null) actual |= NodeField.Target;
      if (node.TargetId.HasValue) actual |= NodeField.TargetId;
      if (node.CopyId.HasValue) actual |= NodeField.CopyId;
      if (node.ResourceName != null) actual |= NodeField.ResourceName;
      if (!node.Underline) actual |= NodeField.Underline;
      if (node.InlineContainer) actual |= NodeField.InlineContainer;
      return (actual & ~allowed) == 0;
    }

    /// <summary>Matches marker values to the fixed element Tag allowlist.</summary>
    private static bool ValidMarker(MarkdownNodeKind kind, MarkdownMarker marker) {
      switch (kind) {
        case MarkdownNodeKind.Paragraph:
          return marker == MarkdownMarker.None || marker == MarkdownMarker.KeepEmpty || marker == MarkdownMarker.Highlight;
        case MarkdownNodeKind.Span:
          return marker == MarkdownMarker.None || marker == MarkdownMarker.Color || marker == MarkdownMarker.Separator ||
                 marker == MarkdownMarker.NoFind || marker == MarkdownMarker.Important || marker == MarkdownMarker.KeepEmpty;
        case MarkdownNodeKind.LineBreak:
          return marker == MarkdownMarker.None || marker == MarkdownMarker.KeepEmpty;
        case MarkdownNodeKind.Cell:
          return marker == MarkdownMarker.None || marker == MarkdownMarker.Highlight;
        default:
          return marker == MarkdownMarker.None;
      }
    }

    /// <summary>Bounds an optional insets value, allowing negative values only for margins.</summary>
    private static bool ValidInsets(MarkdownInsets value, bool allowNegative) {
      return value == null || ValidMeasure(value.Left, allowNegative) && ValidMeasure(value.Top, allowNegative) &&
             ValidMeasure(value.Right, allowNegative) && ValidMeasure(value.Bottom, allowNegative);
    }

    /// <summary>Rejects non-finite or out-of-range display measurements.</summary>
    private static bool ValidMeasure(double? value, bool allowNegative) {
      if (!value.HasValue) return true;
      var number = value.Value;
      return !double.IsNaN(number) && !double.IsInfinity(number) && Math.Abs(number) <= 1000000 &&
             (allowNegative || number >= 0);
    }
  }
}
