using FastContracts;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace FastBroker {
  /// <summary>Serializes a bounded semantic Markdown tree for existing open XAML consumers.</summary>
  public static class MarkdownDocumentWriter {
    public const string NavigationLinkPrefix = "@navigation/";
    public const string StartupCardLinkPrefix = NavigationLinkPrefix + "startup/";
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace Xml = "http://www.w3.org/XML/1998/namespace";
    private const int MaxDocumentLength = 8 * 1048576;

    /// <summary>Writes only the fixed Markdown display grammar, escaping all literal text as XML.</summary>
    public static string Write(MarkdownNode document) {
      if (document == null || !document.Validate()) throw new InvalidDataException("Invalid Markdown document.");
      var xml = BuildDocument(document).ToString(SaveOptions.DisableFormatting);
      if (xml.Length > MaxDocumentLength) throw new InvalidDataException("Invalid Markdown document.");
      return xml;
    }

    /// <summary>Builds the sole allowed root and its fixed WPF namespace declarations.</summary>
    private static XElement BuildDocument(MarkdownNode document) {
      var root = new XElement(Presentation + "FlowDocument",
        new XAttribute(XNamespace.Xmlns + "fast", "clr-namespace:fast"),
        new XAttribute(XNamespace.Xmlns + "x", Xaml.NamespaceName),
        new XAttribute("AllowDrop", "True"),
        new XAttribute("NumberSubstitution.CultureSource", "User"));
      if (document.Padding != null) root.Add(new XAttribute("PagePadding", Thickness(document.Padding)));
      if (document.Width.HasValue) root.Add(new XAttribute("PageWidth", Number(document.Width.Value)));
      AppendChildren(root, document);
      PreserveExplicitLinkColors(root);
      return root;
    }

    /// <summary>Lets author-colored ancestors and labels win over the default navigation palette.</summary>
    private static void PreserveExplicitLinkColors(XElement root) {
      // Inspect the completed tree so even table/badge subtrees have their full ancestry.
      foreach (var link in root.Descendants(Presentation + "Hyperlink")
          .Where(element => element.Attribute("Style") != null)) {
        var inherited = link.Ancestors().Select(element => element.Attribute("Foreground"))
          .FirstOrDefault(attribute => attribute != null);
        if (inherited == null && !link.Descendants().Any(element => element.Attribute("Foreground") != null))
          continue;
        link.Attribute("Style").Remove();
        link.SetAttributeValue("Foreground", inherited?.Value ?? ToneValue(MarkdownTone.Text));
        if (((string)link.Attribute("NavigateUri")).StartsWith(NavigationLinkPrefix, StringComparison.Ordinal)) continue;
        var decoration = link.Element(Presentation + "Hyperlink.TextDecorations")
          .Element(Presentation + "TextDecorationCollection").Element(Presentation + "TextDecoration");
        decoration.Attribute("PenThicknessUnit")?.Remove();
        var pen = decoration.Element(Presentation + "TextDecoration.Pen")?.Element(Presentation + "Pen");
        if (pen == null) continue;
        pen.Attribute("Thickness")?.Remove();
        if ((string)pen.Attribute("Brush") != "#0000")
          pen.SetAttributeValue("Brush", ToneValue(MarkdownTone.Underline));
      }
    }

    /// <summary>Creates one typed node without accepting CLR type or property names from Core.</summary>
    private static XElement BuildElement(MarkdownNode node) {
      switch (node.Kind) {
        case MarkdownNodeKind.Paragraph:
          return Styled(node, new XElement(Presentation + "Paragraph"));
        case MarkdownNodeKind.Span:
          return Styled(node, new XElement(Presentation + "Span"));
        case MarkdownNodeKind.LineBreak:
          return Mark(new XElement(Presentation + "LineBreak"), node.Marker);
        case MarkdownNodeKind.Table:
          return BuildTable(node);
        case MarkdownNodeKind.Column:
          return new XElement(Presentation + "TableColumn", new XAttribute("Width", Number(node.Width.Value)));
        case MarkdownNodeKind.RowGroup:
          return new XElement(Presentation + "TableRowGroup");
        case MarkdownNodeKind.Row:
          return new XElement(Presentation + "TableRow");
        case MarkdownNodeKind.Cell:
          return Styled(node, new XElement(Presentation + "TableCell"));
        case MarkdownNodeKind.Link:
          return BuildLink(node);
        case MarkdownNodeKind.Image:
          return BuildImage(node);
        case MarkdownNodeKind.Formula:
          return BuildFormula(node);
        case MarkdownNodeKind.Badge:
          return BuildBadge(node);
        case MarkdownNodeKind.Spacer:
          return BuildSpacer(node);
        case MarkdownNodeKind.Loading:
          return new XElement(Presentation + "InlineUIContainer",
            new XElement(Presentation + "ContentControl", new XAttribute("Tag", "loading")));
        default:
          throw new InvalidDataException("Invalid Markdown node.");
      }
    }

    /// <summary>Writes ordered table columns followed by its single row group.</summary>
    private static XElement BuildTable(MarkdownNode node) {
      var table = Styled(node, new XElement(Presentation + "Table", new XAttribute("CellSpacing", "0")));
      var columns = node.Children.TakeWhile(child => child.Kind == MarkdownNodeKind.Column).ToArray();
      table.Add(new XElement(Presentation + "Table.Columns", columns.Select(BuildElement)));
      AppendNode(table, node.Children[node.Children.Count - 1]);
      return table;
    }

    /// <summary>Builds a hyperlink with its fixed underline structure and caller-owned target.</summary>
    private static XElement BuildLink(MarkdownNode node) {
      var link = new XElement(Presentation + "Hyperlink",
        new XAttribute("Cursor", "Hand"), new XAttribute("NavigateUri", node.Target));
      // Only ordinary, uncolored links use the navigation palette. Copy controls and
      // non-default semantic tones keep their existing foreground and underline behavior.
      // Core emits Text for ordinary links; authored label colors live in child spans.
      bool startupLink = node.Target.StartsWith(NavigationLinkPrefix, StringComparison.Ordinal);
      bool startupCardLink = node.Target.StartsWith(StartupCardLinkPrefix, StringComparison.Ordinal);
      bool navigationStyle = (node.Tone == MarkdownTone.Inherit || node.Tone == MarkdownTone.Text) &&
        !node.Target.StartsWith("@copy ", StringComparison.Ordinal);
      if (navigationStyle) {
        var style = startupCardLink ? "{DynamicResource StartupCardLinkStyle}" : startupLink
          ? "{DynamicResource StartupNavigationLinkStyle}" : "{DynamicResource MarkdownNavigationLinkStyle}";
        link.Add(new XAttribute("Style", style));
      } else
        AddTone(link, "Foreground", node.Tone == MarkdownTone.Inherit ? MarkdownTone.Text : node.Tone);
      var brush = startupCardLink ? "{DynamicResource StartupCardLinkBrush}" : startupLink
        ? "{DynamicResource StartupLinkBrush}" : !node.Underline ? "#0000" : navigationStyle
        ? "{DynamicResource MarkdownLinkUnderlineBrush}" : ToneValue(MarkdownTone.Underline);
      var thickness = startupLink ? "0.5" : navigationStyle ? "1" : null;
      link.Add(new XElement(Presentation + "Hyperlink.TextDecorations",
        new XElement(Presentation + "TextDecorationCollection",
          new XElement(Presentation + "TextDecoration",
            new XAttribute("Location", "Underline"),
            new XAttribute("PenOffset", "3"),
            new XAttribute("PenOffsetUnit", "Pixel"),
            thickness != null ? new XAttribute("PenThicknessUnit", "Pixel") : null,
            new XElement(Presentation + "TextDecoration.Pen",
              new XElement(Presentation + "Pen", new XAttribute("Brush", brush),
                thickness != null ? new XAttribute("Thickness", thickness) : null))))));
      AppendChildren(link, node);
      return link;
    }

    /// <summary>Creates the original fixed raster-image XAML with a source-bound resource name.</summary>
    private static XElement BuildImage(MarkdownNode node) {
      return new XElement(Presentation + "Image",
        new XAttribute("UseLayoutRounding", "True"),
        new XAttribute("RenderOptions.BitmapScalingMode", "NearestNeighbor"),
        new XAttribute("Source", node.Target), new XAttribute("Tag", node.Target),
        new XAttribute("Name", node.ResourceName), new XAttribute("OpacityMask", "#8000"),
        new XAttribute("Stretch", "Fill"),
        new XAttribute("Width", "{Binding RelativeSource={RelativeSource Self}, Path=Source.PixelWidth}"),
        new XAttribute("MaxWidth", "1000"));
    }

    /// <summary>Creates the original fixed formula placeholder consumed by the open MathJax path.</summary>
    private static XElement BuildFormula(MarkdownNode node) {
      return new XElement(Presentation + "InlineUIContainer",
        new XElement(Presentation + "Image",
          new XAttribute("UseLayoutRounding", "True"),
          new XAttribute("RenderOptions.BitmapScalingMode", "NearestNeighbor"),
          new XAttribute("Margin", "0,2,0,2"),
          new XAttribute("Source", node.Target), new XAttribute("Name", node.ResourceName),
          new XAttribute("Tag", node.Target), new XAttribute("Stretch", "Uniform"),
          new XAttribute("Width", "1"), new XAttribute("Height", "1")));
    }

    /// <summary>Creates the fixed code badge visuals using only named palette roles and dimensions.</summary>
    private static XElement BuildBadge(MarkdownNode node) {
      var border = new XElement(Presentation + "Border",
        new XAttribute("BorderThickness", node.Border == null ? "0" : Thickness(node.Border)),
        new XAttribute("CornerRadius", "5"));
      AddOptionalNumber(border, "Height", node.Height);
      AddInsets(border, "Margin", node.Margin);
      AddInsets(border, "Padding", node.Padding);
      AddTone(border, "Background", node.Background);
      AddTone(border, "BorderBrush", node.BorderTone);

      var text = new XElement(Presentation + "TextBlock",
        new XAttribute(Xml + "space", "preserve"));
      if (node.CodeFont) text.Add(new XAttribute("FontFamily", "{DynamicResource CodeFontFamily}"));
      AddOptionalNumber(text, "LineHeight", node.LineHeight);
      AddOptionalNumber(text, "FontSize", node.FontSize);
      AppendChildren(text, node);
      border.Add(text);
      return node.InlineContainer
        ? new XElement(Presentation + "InlineUIContainer", border)
        : border;
    }

    /// <summary>Creates the single-space measured spacer retained by code rendering.</summary>
    private static XElement BuildSpacer(MarkdownNode node) {
      var border = new XElement(Presentation + "Border", new XAttribute("BorderThickness", "0"));
      AddInsets(border, "Margin", node.Margin);
      AddOptionalNumber(border, "Width", node.Width);
      AddOptionalNumber(border, "Height", node.Height);
      var text = new XElement(Presentation + "TextBlock", new XAttribute(Xml + "space", "preserve"),
        new XAttribute("FontFamily", "{DynamicResource CodeFontFamily}"));
      AddOptionalNumber(text, "FontSize", node.FontSize);
      AddOptionalNumber(text, "LineHeight", node.LineHeight);
      text.Add(new XText(" "));
      border.Add(text);
      return node.InlineContainer
        ? new XElement(Presentation + "InlineUIContainer", border)
        : border;
    }

    /// <summary>Applies fixed style attributes for a Paragraph, Span, or TableCell.</summary>
    private static XElement Styled(MarkdownNode node, XElement element) {
      AddTone(element, "Foreground", node.Tone);
      if (node.Kind == MarkdownNodeKind.Paragraph || node.Kind == MarkdownNodeKind.Table) {
        AddInsets(element, "Margin", node.Margin);
        AddInsets(element, "Padding", node.Padding);
      }
      if (node.Kind == MarkdownNodeKind.Cell) AddInsets(element, "Padding", node.Padding);
      if (node.Kind == MarkdownNodeKind.Paragraph || node.Kind == MarkdownNodeKind.Table ||
          node.Kind == MarkdownNodeKind.Cell) {
        AddInsets(element, "BorderThickness", node.Border);
        AddTone(element, "BorderBrush", node.BorderTone);
      }
      if (node.Kind == MarkdownNodeKind.Cell) {
        AddTone(element, "Background", node.Background);
        if (node.Alignment != MarkdownAlignment.Default)
          element.Add(new XAttribute("TextAlignment", AlignmentValue(node.Alignment)));
        if (node.CodeFont) element.Add(new XAttribute("FontFamily", "{DynamicResource CodeFontFamily}"));
      }
      if (node.Kind == MarkdownNodeKind.Span) {
        // Selection overlays must reserve the same glyph widths as the visible code badge.
        if (IsCodeSelection(node))
          element.Add(new XAttribute("FontFamily", "{DynamicResource CodeFontFamily}"));
        AddOptionalNumber(element, "FontSize", node.FontSize);
        if (node.AccentWeight) element.Add(new XAttribute("FontWeight", "{DynamicResource MarkdownAccentFontWeight}"));
        if (node.Tooltip != null) element.Add(new XAttribute("ToolTip", node.Tooltip));
        if (node.PreserveSpace) element.Add(new XAttribute(Xml + "space", "preserve"));
      }
      if (node.Kind == MarkdownNodeKind.Table && node.PreserveSpace)
        element.Add(new XAttribute(Xml + "space", "preserve"));
      return Mark(element, node.Marker);
    }

    /// <summary>Adds the fixed marker tags understood by the existing host display code.</summary>
    private static XElement Mark(XElement element, MarkdownMarker marker) {
      var value = MarkerValue(marker);
      if (value != null) element.Add(new XAttribute("Tag", value));
      return element;
    }

    /// <summary>Appends each child using XML text nodes for literal content.</summary>
    private static void AppendChildren(XElement parent, MarkdownNode node) {
      var followsCodeSelection = false;
      foreach (var child in node.Children) {
        if (followsCodeSelection && child.Kind == MarkdownNodeKind.Text && child.Text == " ")
          parent.Add(new XElement(Presentation + "Span", new XAttribute(Xml + "space", "preserve"),
            new XAttribute("FontFamily", "{DynamicResource CodeFontFamily}"), new XText(child.Text)));
        else AppendNode(parent, child);
        followsCodeSelection = IsCodeSelection(child);
      }
    }

    /// <summary>Identifies the selectable text overlay used by an ordinary inline code badge.</summary>
    private static bool IsCodeSelection(MarkdownNode node) {
      return node.Kind == MarkdownNodeKind.Span && node.Marker == MarkdownMarker.NoFind &&
             node.Tone == MarkdownTone.Selection && node.FontSize > 1;
    }

    /// <summary>Detects padded badge layouts without counting text inside badges or selection overlays.</summary>
    private static bool HasAlignedBadges(XElement element) {
      return element.Descendants(Presentation + "Border")
          .Any(border => (string)border.Attribute("Background") == ToneValue(MarkdownTone.CodeSurface)) &&
        element.DescendantNodes().OfType<XText>().Any(text =>
          HasAlignmentSpace(text.Value) && !text.Ancestors().Any(parent =>
            parent.Name == Presentation + "Border" || (string)parent.Attribute("Tag") == "noFind"));
    }

    /// <summary>Checks literal alignment whitespace before walking any parent elements.</summary>
    private static bool HasAlignmentSpace(string text) {
      var previousSpace = false;
      foreach (var character in text) {
        if (character == '\t') return true;
        var space = character == ' ' || character == '　';
        if (space && previousSpace) return true;
        previousSpace = space;
      }
      return false;
    }

    /// <summary>Recognizes literal line indentation across spans without allocating flattened text.</summary>
    private static bool HasLineIndentation(MarkdownNode node, ref int indentation) {
      foreach (var child in node.Children) {
        if (child.Kind == MarkdownNodeKind.LineBreak) indentation = 0;
        else if (child.Kind == MarkdownNodeKind.Text) {
          foreach (var character in child.Text) {
            if (character == '\r' || character == '\n') indentation = 0;
            else if (character == ' ' || character == '\u3000' || character == '\t') {
              if (indentation >= 0) indentation = Math.Min(2, indentation + (character == '\t' ? 2 : 1));
            } else {
              if (indentation >= 2) return true;
              indentation = -1;
            }
          }
        } else if (child.Kind == MarkdownNodeKind.Span || child.Kind == MarkdownNodeKind.Link) {
          if (child.Marker != MarkdownMarker.NoFind && HasLineIndentation(child, ref indentation)) return true;
        } else indentation = -1;
      }
      return false;
    }

    /// <summary>Appends one typed child to its already-fixed parent element.</summary>
    private static void AppendNode(XElement parent, MarkdownNode child) {
      if (child.Kind == MarkdownNodeKind.Text) {
        parent.Add(new XText(child.Text));
        return;
      }
      var element = BuildElement(child);
      parent.Add(element);
      if (child.Kind != MarkdownNodeKind.Table && child.Kind != MarkdownNodeKind.Badge &&
          child.Kind != MarkdownNodeKind.Spacer && child.Kind != MarkdownNodeKind.Link &&
          child.Kind != MarkdownNodeKind.Image && child.Kind != MarkdownNodeKind.Formula &&
          child.Kind != MarkdownNodeKind.LineBreak && child.Kind != MarkdownNodeKind.Loading &&
          child.Kind != MarkdownNodeKind.Column) AppendChildren(element, child);
      if (child.Kind == MarkdownNodeKind.Paragraph) {
        var firstText = element.DescendantNodes().OfType<XText>().FirstOrDefault();
        // Bullet spacing must retain the same font grid as the following code-block indent.
        if (firstText != null && firstText.Value.StartsWith("• ", StringComparison.Ordinal))
          firstText.ReplaceWith(new XElement(Presentation + "Span", new XAttribute(Xml + "space", "preserve"),
            new XAttribute("FontFamily", "{DynamicResource CodeFontFamily}"), new XText("• ")),
            new XText(firstText.Value.Substring(2)));
      }
      // Diagram anchors and space-aligned badges must share the same font grid.
      var indentation = 0;
      if ((child.Kind == MarkdownNodeKind.Paragraph && (HasLineIndentation(child, ref indentation) ||
          element.Descendants(Presentation + "Span")
            .Any(span => (string)span.Attribute("Foreground") == ToneValue(MarkdownTone.Line)))) ||
          ((child.Kind == MarkdownNodeKind.Paragraph || child.Kind == MarkdownNodeKind.Table) && HasAlignedBadges(element)))
        element.Add(new XAttribute("FontFamily", "{DynamicResource CodeFontFamily}"));
      if (child.Kind == MarkdownNodeKind.Cell && child.CodeFont) ApplyCodeSyntaxColors(element);
    }

    /// <summary>Uses code-specific brushes only inside a fenced code cell.</summary>
    private static void ApplyCodeSyntaxColors(XElement cell) {
      foreach (var span in cell.Descendants()) {
        var foreground = span.Attribute("Foreground");
        if (foreground == null) continue;
        switch (foreground.Value) {
          case "{DynamicResource MarkdownAccentBrush}": foreground.Value = "{DynamicResource CodeKeywordBrush}"; break;
          case "{DynamicResource ConsoleDarkSuccessBrush}": foreground.Value = "{DynamicResource CodeCommentBrush}"; break;
          case "{DynamicResource ConsoleSuccessBrush}": foreground.Value = "{DynamicResource CodeStringBrush}"; break;
        }
      }
    }

    /// <summary>Writes an optional insets field under a fixed property name.</summary>
    private static void AddInsets(XElement element, string name, MarkdownInsets value) {
      if (value != null) element.Add(new XAttribute(name, Thickness(value)));
    }

    /// <summary>Writes an optional finite number using invariant XML formatting.</summary>
    private static void AddOptionalNumber(XElement element, string name, double? value) {
      if (value.HasValue) element.Add(new XAttribute(name, Number(value.Value)));
    }

    /// <summary>Formats one four-sided value without locale-dependent separators.</summary>
    private static string Thickness(MarkdownInsets value) {
      return string.Join(",", Number(value.Left), Number(value.Top), Number(value.Right), Number(value.Bottom));
    }

    /// <summary>Formats one validated finite number invariantly.</summary>
    private static string Number(double value) {
      return value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Adds a palette role without accepting arbitrary brush strings.</summary>
    private static void AddTone(XElement element, string property, MarkdownTone tone) {
      var value = ToneValue(tone);
      if (value != null) element.Add(new XAttribute(property, value));
    }

    /// <summary>Maps each semantic tone to one fixed resource or fixed literal color.</summary>
    private static string ToneValue(MarkdownTone tone) {
      switch (tone) {
        case MarkdownTone.Inherit: return null;
        case MarkdownTone.Accent: return "{DynamicResource MarkdownAccentBrush}";
        case MarkdownTone.Strong: return "{DynamicResource MarkdownStrongBrush}";
        case MarkdownTone.Muted: return "{DynamicResource MarkdownMutedBrush}";
        case MarkdownTone.HeaderSurface: return "{DynamicResource MarkdownHeaderSurfaceBrush}";
        case MarkdownTone.CodeSurface: return "{DynamicResource MarkdownCodeSurfaceBrush}";
        case MarkdownTone.Line: return "{DynamicResource MarkdownLineBrush}";
        case MarkdownTone.Tip: return "{DynamicResource ConsoleTipBrush}";
        case MarkdownTone.Border: return "{DynamicResource MarkdownBorderBrush}";
        case MarkdownTone.ConsoleBorder: return "{DynamicResource ConsoleBorderBrush}";
        case MarkdownTone.Success: return "{DynamicResource ConsoleSuccessBrush}";
        case MarkdownTone.Text: return "{DynamicResource ConsoleTextBrush}";
        case MarkdownTone.DarkSuccess: return "{DynamicResource ConsoleDarkSuccessBrush}";
        case MarkdownTone.OldText: return "{DynamicResource ConsoleOldTextBrush}";
        case MarkdownTone.Underline: return "{DynamicResource MarkdownUnderlineBrush}";
        case MarkdownTone.CodeBorder: return "{DynamicResource MarkdownCodeBorderBrush}";
        case MarkdownTone.Transparent: return "#0000";
        case MarkdownTone.Selection: return "#060";
        default: throw new InvalidDataException("Invalid Markdown tone.");
      }
    }

    /// <summary>Maps a marker to the small legacy Tag vocabulary.</summary>
    private static string MarkerValue(MarkdownMarker marker) {
      switch (marker) {
        case MarkdownMarker.None: return null;
        case MarkdownMarker.Color: return "color";
        case MarkdownMarker.Separator: return "sep";
        case MarkdownMarker.NoFind: return "noFind";
        case MarkdownMarker.Important: return "important";
        case MarkdownMarker.KeepEmpty: return "❄";
        case MarkdownMarker.Highlight: return "highLight";
        default: throw new InvalidDataException("Invalid Markdown marker.");
      }
    }

    /// <summary>Maps bounded cell alignment to the original TextAlignment enum.</summary>
    private static string AlignmentValue(MarkdownAlignment alignment) {
      switch (alignment) {
        case MarkdownAlignment.Left: return "Left";
        case MarkdownAlignment.Center: return "Center";
        case MarkdownAlignment.Right: return "Right";
        default: throw new InvalidDataException("Invalid Markdown alignment.");
      }
    }
  }
}
