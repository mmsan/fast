using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace fast {
  /// <summary>Accepts only bounded local formula graphics, never SVG navigation or active content.</summary>
  internal static class FormulaSvg {
    private const int MaxLength = 4 * 1048576;
    private static readonly object Gate = new object();
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private static readonly HashSet<string> Elements = new HashSet<string>(StringComparer.Ordinal) {
      "svg", "g", "defs", "path", "use", "rect", "line", "polygon", "polyline",
      "circle", "ellipse", "text", "tspan", "clipPath", "linearGradient", "stop"
    };
    private static readonly Regex LayoutStyle = new Regex(
      @"\A(?:\s*(?:vertical-align|margin-left|margin-right)\s*:\s*[+-]?(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)(?:ex|em|px|pt)?\s*;\s*)+\z",
      RegexOptions.CultureInvariant);
    private static readonly Regex CssUrl = new Regex(@"url\(\s*['"" ]?(?<value>[^)'"" ]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Removes only known non-drawing MathJax metadata after the complete SVG passes validation.</summary>
    internal static bool TryNormalize(string path) {
      lock (Gate) {
        try {
          if (new FileInfo(path).Length > MaxLength) return false;
          XDocument document;
          using (var reader = XmlReader.Create(path, new XmlReaderSettings {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxLength
          })) document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
          var root = document.Root;
          if (root == null || root.Name != Svg + "svg" ||
              document.DescendantNodes().Any(node => node is XProcessingInstruction || node is XDocumentType)) return false;
          var elements = root.DescendantsAndSelf().Take(100001).ToArray();
          if (elements.Length > 100000 || elements.Any(element => element.Ancestors().Take(129).Count() > 128)) return false;
          var remove = new List<XObject>();
          foreach (var element in elements) {
            bool metadata = element.Name.LocalName == "title" || element.Name.LocalName == "desc";
            if (element.Name.Namespace != Svg || (!Elements.Contains(element.Name.LocalName) && !metadata) ||
                metadata && element.HasElements) return false;
            foreach (var text in element.Nodes().OfType<XText>())
              if (UnsafeCss(text.Value)) return false;
            foreach (var attribute in element.Attributes()) {
              string name = attribute.Name.LocalName;
              if (name.Equals("src", StringComparison.OrdinalIgnoreCase) ||
                  name.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
                  attribute.Name == XNamespace.Xml + "base" || UnsafeCss(attribute.Value) ||
                  attribute.Value.Contains("\\")) return false;
              if (name.Equals("href", StringComparison.OrdinalIgnoreCase) &&
                  !attribute.Value.StartsWith("#", StringComparison.Ordinal)) return false;
              if (name.Equals("style", StringComparison.OrdinalIgnoreCase)) {
                if (element != root || attribute.Name.NamespaceName.Length != 0 || !LayoutStyle.IsMatch(attribute.Value)) return false;
                remove.Add(attribute);
              }
            }
            if (metadata) remove.Add(element);
          }
          if (remove.Count != 0) {
            foreach (var item in remove) {
              if (item is XAttribute attribute) attribute.Remove();
              else ((XElement)item).Remove();
            }
            root.Attribute("aria-labelledby")?.Remove();
            root.Attribute("aria-describedby")?.Remove();
            File.WriteAllText(path, document.ToString(SaveOptions.DisableFormatting), new UTF8Encoding(false));
          }
          return true;
        } catch (Exception exception) when (exception is IOException || exception is XmlException ||
                                             exception is UnauthorizedAccessException) {
          return false;
        }
      }
    }

    private static bool UnsafeCss(string value) {
      return value.IndexOf("@import", StringComparison.OrdinalIgnoreCase) >= 0 ||
        CssUrl.Matches(value).Cast<Match>().Any(url => !url.Groups["value"].Value.StartsWith("#", StringComparison.Ordinal));
    }
  }
}
