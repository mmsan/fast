using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using FormsDataObject = System.Windows.Forms.DataObject;
using FormsDataFormats = System.Windows.Forms.DataFormats;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingImage = System.Drawing.Image;

namespace fast {
  /// <summary>Builds clipboard formats from a bounded, declarative subset of saved clip content.</summary>
  internal sealed class ClipPastePayload : IDisposable {
    private const int MaxPackageBytes = 16 * 1024 * 1024;
    private const int MaxExpandedBytes = 32 * 1024 * 1024;
    private const int MaxXmlBytes = 4 * 1024 * 1024;
    private const int MaxEntries = 64;
    private const int MaxImages = 16;
    private const long MaxPixels = 16L * 1024 * 1024;
    private const string PresentationNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    private readonly DrawingBitmap bitmap;
    internal readonly FormsDataObject Data;
    internal readonly string Text;

    private ClipPastePayload(FormsDataObject data, string text, DrawingBitmap bitmap) {
      Data = data;
      Text = text;
      this.bitmap = bitmap;
    }

    internal static bool IsRich(string value) {
      return value != null && (value.StartsWith(F.ImageStreamStarts, StringComparison.Ordinal) ||
        value.StartsWith("<FlowDocument", StringComparison.Ordinal) ||
        value.StartsWith("<?xml", StringComparison.Ordinal));
    }

    internal static ClipPastePayload Create(string value, string prefix) {
      if (!IsRich(value)) throw new InvalidDataException("This is not a rich clipboard value.");
      if (value.Length > MaxPackageBytes * 2) throw new InvalidDataException("Clipboard value exceeds the size limit.");

      var parts = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
      byte[] xml;
      var documentPath = "";
      if (value.StartsWith(F.ImageStreamStarts, StringComparison.Ordinal)) {
        var encoded = value.Substring(F.ImageStreamStarts.Length);
        if (encoded.Length > ((MaxPackageBytes + 2L) / 3L) * 4L)
          throw new InvalidDataException("Clipboard package exceeds the size limit.");
        var package = Convert.FromBase64String(encoded);
        if (package.Length > MaxPackageBytes) throw new InvalidDataException("Clipboard package exceeds the size limit.");
        using (var stream = new MemoryStream(package, false))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, false)) {
          if (archive.Entries.Count > MaxEntries) throw new InvalidDataException("Clipboard package has too many entries.");
          long expanded = 0;
          foreach (var entry in archive.Entries) {
            var name = entry.FullName;
            if (!IsSafePath(name) || parts.ContainsKey(name))
              throw new InvalidDataException("Clipboard package contains an invalid entry path.");
            expanded += entry.Length;
            if (expanded > MaxExpandedBytes || entry.Length > MaxExpandedBytes)
              throw new InvalidDataException("Clipboard package expands beyond the size limit.");
            parts.Add(name, ReadBounded(entry.Open(), (int)entry.Length, MaxExpandedBytes));
          }
        }
        var xaml = parts.Where(item => item.Key.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (xaml.Length != 1 || xaml[0].Value.Length > MaxXmlBytes)
          throw new InvalidDataException("Clipboard package must contain one bounded XAML document.");
        documentPath = xaml[0].Key;
        xml = xaml[0].Value;
      } else {
        xml = Encoding.UTF8.GetBytes(value);
        if (xml.Length > MaxXmlBytes) throw new InvalidDataException("Clipboard document exceeds the size limit.");
      }

      var parsed = ParseXml(xml);
      var document = new FlowDocument();
      var plain = new StringBuilder(prefix ?? "");
      var html = new StringBuilder();
      var images = new List<byte[]>();
      long pixels = 0;
      var context = new ParseContext(parts, documentPath, plain, html, images);
      AppendBlocks(parsed.DocumentElement, document, context, ref pixels);
      if (!string.IsNullOrEmpty(prefix)) {
        var first = document.Blocks.FirstBlock as Paragraph;
        if (first == null) {
          first = new Paragraph();
          if (document.Blocks.FirstBlock == null) document.Blocks.Add(first);
          else document.Blocks.InsertBefore(document.Blocks.FirstBlock, first);
        }
        if (first.Inlines.FirstInline == null) first.Inlines.Add(new Run(prefix));
        else first.Inlines.InsertBefore(first.Inlines.FirstInline, new Run(prefix));
        var opening = html.ToString().IndexOf("<p>", StringComparison.Ordinal);
        if (opening >= 0) html.Insert(opening + 3, System.Net.WebUtility.HtmlEncode(prefix));
        else html.Insert(0, System.Net.WebUtility.HtmlEncode(prefix));
      }
      if (images.Count == 0 && plain.Length == 0)
        throw new InvalidDataException("Clipboard document has no supported content.");

      var data = new FormsDataObject();
      data.SetData(FormsDataFormats.UnicodeText, plain.ToString());
      DrawingBitmap bitmap = null;
      try {
        if (images.Count > 0) {
          using (var xamlPackage = new MemoryStream()) {
            new TextRange(document.ContentStart, document.ContentEnd).Save(xamlPackage, System.Windows.DataFormats.XamlPackage);
            data.SetData(System.Windows.DataFormats.XamlPackage, new MemoryStream(xamlPackage.ToArray(), false));
          }
          if (images.Count == 1) {
            data.SetData("PNG", new MemoryStream(images[0], false));
            using (var png = new MemoryStream(images[0], false))
            using (var original = DrawingImage.FromStream(png)) bitmap = new DrawingBitmap(original);
            data.SetImage(bitmap);
          }
        }
        using (var rtf = new MemoryStream()) {
          new TextRange(document.ContentStart, document.ContentEnd).Save(rtf, System.Windows.DataFormats.Rtf);
          data.SetData(FormsDataFormats.Rtf, Encoding.ASCII.GetString(rtf.ToArray()));
        }
        data.SetData(FormsDataFormats.Html, ClipboardHtml(html.ToString()));
        return new ClipPastePayload(data, plain.ToString(), bitmap);
      } catch {
        if (bitmap != null) bitmap.Dispose();
        throw;
      }
    }

    public void Dispose() { if (bitmap != null) bitmap.Dispose(); }

    private sealed class ParseContext {
      internal readonly Dictionary<string, byte[]> Parts;
      internal readonly string DocumentPath;
      internal readonly StringBuilder Plain;
      internal readonly StringBuilder Html;
      internal readonly List<byte[]> Images;
      internal int Paragraphs;
      internal ParseContext(Dictionary<string, byte[]> parts, string path, StringBuilder plain,
          StringBuilder html, List<byte[]> images) {
        Parts = parts; DocumentPath = path; Plain = plain; Html = html; Images = images;
      }
    }

    private static XmlDocument ParseXml(byte[] xml) {
      var settings = new XmlReaderSettings {
        DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
        MaxCharactersInDocument = MaxXmlBytes, MaxCharactersFromEntities = 0
      };
      using (var stream = new MemoryStream(xml, false))
      using (var reader = XmlReader.Create(stream, settings)) {
        while (reader.Read())
          if (reader.Depth > 32) throw new InvalidDataException("Clipboard document is too deeply nested.");
      }
      var result = new XmlDocument { XmlResolver = null, PreserveWhitespace = true };
      using (var stream = new MemoryStream(xml, false))
      using (var reader = XmlReader.Create(stream, settings)) result.Load(reader);
      if (result.DocumentElement == null || result.DocumentElement.NamespaceURI != PresentationNamespace ||
          (result.DocumentElement.LocalName != "Section" && result.DocumentElement.LocalName != "FlowDocument"))
        throw new InvalidDataException("Clipboard document has an unsupported root.");
      return result;
    }

    private static void AppendBlocks(XmlElement element, FlowDocument document, ParseContext context, ref long pixels) {
      CheckNamespace(element);
      switch (element.LocalName) {
        case "Section":
        case "FlowDocument":
        case "List":
        case "ListItem":
          foreach (XmlNode child in element.ChildNodes)
            if (child is XmlElement block) AppendBlocks(block, document, context, ref pixels);
          return;
        case "Paragraph":
          if (context.Paragraphs++ > 0) context.Plain.Append('\n');
          var paragraph = new Paragraph();
          context.Html.Append("<p>");
          foreach (XmlNode child in element.ChildNodes) AppendInline(child, paragraph.Inlines, context, ref pixels);
          context.Html.Append("</p>");
          document.Blocks.Add(paragraph);
          return;
        case "BlockUIContainer":
          if (context.Paragraphs++ > 0) context.Plain.Append('\n');
          var imageParagraph = new Paragraph();
          context.Html.Append("<p>");
          foreach (XmlNode child in element.ChildNodes) AppendInline(child, imageParagraph.Inlines, context, ref pixels);
          context.Html.Append("</p>");
          document.Blocks.Add(imageParagraph);
          return;
        default:
          throw new InvalidDataException("Clipboard document has an unsupported block.");
      }
    }

    private static void AppendInline(XmlNode node, InlineCollection target, ParseContext context, ref long pixels) {
      if (node.NodeType == XmlNodeType.Text || node.NodeType == XmlNodeType.CDATA ||
          node.NodeType == XmlNodeType.SignificantWhitespace) {
        AddText(node.Value, target, context);
        return;
      }
      if (!(node is XmlElement element)) return;
      CheckNamespace(element);
      switch (element.LocalName) {
        case "Run":
          var runText = element.HasAttribute("Text") ? element.GetAttribute("Text") : element.InnerText;
          var runBold = element.GetAttribute("FontWeight") == "Bold";
          var runItalic = element.GetAttribute("FontStyle") == "Italic";
          var runUnderline = element.GetAttribute("TextDecorations") == "Underline";
          if (!runBold && !runItalic && !runUnderline) {
            AddText(runText, target, context);
            return;
          }
          var styledRun = new Span();
          if (runBold) styledRun.FontWeight = FontWeights.Bold;
          if (runItalic) styledRun.FontStyle = FontStyles.Italic;
          if (runUnderline) styledRun.TextDecorations = TextDecorations.Underline;
          target.Add(styledRun);
          if (runBold) context.Html.Append("<strong>");
          if (runItalic) context.Html.Append("<em>");
          if (runUnderline) context.Html.Append("<u>");
          AddText(runText, styledRun.Inlines, context);
          if (runUnderline) context.Html.Append("</u>");
          if (runItalic) context.Html.Append("</em>");
          if (runBold) context.Html.Append("</strong>");
          return;
        case "Span":
        case "Bold":
        case "Italic":
        case "Underline":
        case "Hyperlink":
          var span = new Span();
          var bold = element.LocalName == "Bold" || element.GetAttribute("FontWeight") == "Bold";
          var italic = element.LocalName == "Italic" || element.GetAttribute("FontStyle") == "Italic";
          var underline = element.LocalName == "Underline";
          if (bold) span.FontWeight = FontWeights.Bold;
          if (italic) span.FontStyle = FontStyles.Italic;
          if (underline) span.TextDecorations = TextDecorations.Underline;
          target.Add(span);
          if (bold) context.Html.Append("<strong>");
          if (italic) context.Html.Append("<em>");
          if (underline) context.Html.Append("<u>");
          foreach (XmlNode child in element.ChildNodes) AppendInline(child, span.Inlines, context, ref pixels);
          if (underline) context.Html.Append("</u>");
          if (italic) context.Html.Append("</em>");
          if (bold) context.Html.Append("</strong>");
          return;
        case "LineBreak":
          target.Add(new LineBreak()); context.Plain.Append('\n'); context.Html.Append("<br>");
          return;
        case "InlineUIContainer":
          if (element.ChildNodes.OfType<XmlElement>().Count() != 1)
            throw new InvalidDataException("Clipboard image container is invalid.");
          AppendInline(element.ChildNodes.OfType<XmlElement>().Single(), target, context, ref pixels);
          return;
        case "Image":
          var png = ResolveImage(element, context, ref pixels);
          var source = new BitmapImage();
          using (var stream = new MemoryStream(png, false)) {
            source.BeginInit();
            source.CacheOption = BitmapCacheOption.OnLoad;
            source.StreamSource = stream;
            source.EndInit();
          }
          source.Freeze();
          target.Add(new InlineUIContainer(new Image { Source = source }));
          context.Images.Add(png);
          context.Plain.Append("[image]");
          context.Html.Append("<img src=\"data:image/png;base64,").Append(Convert.ToBase64String(png)).Append("\">");
          return;
        default:
          throw new InvalidDataException("Clipboard document has an unsupported inline.");
      }
    }

    private static void AddText(string value, InlineCollection target, ParseContext context) {
      if (string.IsNullOrEmpty(value)) return;
      target.Add(new Run(value));
      context.Plain.Append(value);
      context.Html.Append(System.Net.WebUtility.HtmlEncode(value));
    }

    private static byte[] ResolveImage(XmlElement image, ParseContext context, ref long pixels) {
      if (context.Images.Count >= MaxImages) throw new InvalidDataException("Clipboard document has too many images.");
      var uri = image.GetAttribute("Source");
      if (string.IsNullOrEmpty(uri)) {
        var source = image.ChildNodes.OfType<XmlElement>().SingleOrDefault(child => child.LocalName == "Image.Source");
        var bitmap = source?.ChildNodes.OfType<XmlElement>().SingleOrDefault();
        if (bitmap == null || bitmap.NamespaceURI != PresentationNamespace || bitmap.LocalName != "BitmapImage")
          throw new InvalidDataException("Clipboard image source is unsupported.");
        uri = bitmap.GetAttribute("UriSource");
      }
      if (uri.StartsWith("./", StringComparison.Ordinal)) uri = uri.Substring(2);
      if (!IsSafePath(uri)) throw new InvalidDataException("Clipboard image path is unsafe.");
      var folder = context.DocumentPath.Contains("/")
        ? context.DocumentPath.Substring(0, context.DocumentPath.LastIndexOf('/') + 1) : "";
      if (!context.Parts.TryGetValue(folder + uri, out var png))
        throw new InvalidDataException("Clipboard image is missing from the package.");
      if (png.Length < 24 || !PngSignature.SequenceEqual(png.Take(8)) ||
          png[12] != 'I' || png[13] != 'H' || png[14] != 'D' || png[15] != 'R')
        throw new InvalidDataException("Clipboard image is not a PNG.");
      var width = ReadPngDimension(png, 16);
      var height = ReadPngDimension(png, 20);
      var count = (long)width * height;
      pixels += count;
      if (width == 0 || height == 0 || count > MaxPixels || pixels > MaxPixels)
        throw new InvalidDataException("Clipboard image exceeds the pixel limit.");
      return png;
    }

    private static uint ReadPngDimension(byte[] png, int offset) {
      return ((uint)png[offset] << 24) | ((uint)png[offset + 1] << 16) |
        ((uint)png[offset + 2] << 8) | png[offset + 3];
    }

    private static bool IsSafePath(string path) {
      return !string.IsNullOrEmpty(path) && !path.StartsWith("/", StringComparison.Ordinal) &&
        !path.Contains("\\") && !path.Contains(":") && !path.Contains("%") &&
        !path.Contains("?") && !path.Contains("#") &&
        path.Split('/').All(part => part.Length > 0 && part != "." && part != "..");
    }

    private static byte[] ReadBounded(Stream input, int expected, int limit) {
      using (input)
      using (var output = new MemoryStream()) {
        var buffer = new byte[8192];
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) != 0) {
          if (output.Length + count > limit) throw new InvalidDataException("Clipboard package entry exceeds its limit.");
          output.Write(buffer, 0, count);
        }
        if (output.Length != expected) throw new InvalidDataException("Clipboard package entry length changed.");
        return output.ToArray();
      }
    }

    private static void CheckNamespace(XmlElement element) {
      if (element.NamespaceURI != PresentationNamespace)
        throw new InvalidDataException("Clipboard document contains an unsupported element namespace.");
    }

    private static string ClipboardHtml(string fragment) {
      const string before = "<html><body><!--StartFragment-->";
      const string after = "<!--EndFragment--></body></html>";
      const string format = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
      var headerSize = string.Format(CultureInfo.InvariantCulture, format, 0, 0, 0, 0).Length;
      var start = headerSize + Encoding.UTF8.GetByteCount(before);
      var end = start + Encoding.UTF8.GetByteCount(fragment);
      var endHtml = end + Encoding.UTF8.GetByteCount(after);
      return string.Format(CultureInfo.InvariantCulture, format, headerSize, endHtml, start, end) +
        before + fragment + after;
    }
  }
}
