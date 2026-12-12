using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;
using FastBroker;
using FastContracts;
using JiebaNet.Segmenter.Common;
using ServiceStack.Common.Extensions;

namespace fast {
  /// <summary>Open display adapter: Core parses semantic nodes; this host owns presentation, files and WPF.</summary>
  public class MarkdownRenderer {
    public static Dictionary<string, string> imagesLine = new Dictionary<string, string>(); // name: line
    public static Dictionary<string, string> imagesUrl = new Dictionary<string, string>(); // name: url
    public static Dictionary<string, DateTime> imagesTime = new Dictionary<string, DateTime>(); // name: time
    public static int idEl = 0;

    public static DateTime timeLoading = DateTime.MinValue;
    public static readonly int MaxWidth = 1079;
    public static readonly double MaxWidthForProp = MaxWidth;

    public const int maxWidthMd = 1049;
    public const int maxImageWidth = 1000;

    public static string red = "{DynamicResource MarkdownAccentBrush}";
    public static string strong = "{DynamicResource MarkdownStrongBrush}";
    public static string grey = "{DynamicResource MarkdownMutedBrush}";
    public static string greygreygrey = "{DynamicResource MarkdownHeaderSurfaceBrush}";
    public static string greyBackground = "{DynamicResource MarkdownCodeSurfaceBrush}";
    public static string greyLine = "{DynamicResource MarkdownLineBrush}";
    public static string greygrey = "{DynamicResource ConsoleTipBrush}";
    public static string borderColor = "{DynamicResource MarkdownBorderBrush}";
    public static string green = "{DynamicResource ConsoleSuccessBrush}";
    public static string white = "{DynamicResource ConsoleTextBrush}";
    public static string darkGreen = "{DynamicResource ConsoleDarkSuccessBrush}";



    static Dictionary<string, string> escapts = new() {
      { "&amp;", "&" },
      { "&lt;", "<" },
      { "&gt;", ">" },
      { "&quot;", "\"" },
    };


    public const double widthDouble = 1.8;
    public static double fontSize = 13;
    public static int marginLeft = 20;
    public const double lineHeight = 19;
    public static string lastCopyText;
    private static DateTime lastTimeCopyUi = DateTime.MinValue;
    private static readonly object imageGate = new object();
    private const string FormulaPendingTag = "FastGoTo.Formula.Pending.v1";
    private static readonly Dictionary<string, MarkdownFormula> pendingFormulas = new Dictionary<string, MarkdownFormula>();
    private static readonly Dictionary<string, string> downloadedImages = new Dictionary<string, string>();
    private static readonly Lazy<byte[]> wideCharacters = new Lazy<byte[]>(LoadWideCharacters);

    /// <summary>Obtains the closed character metric table once, avoiding per-character IPC.</summary>
    private static byte[] LoadWideCharacters() {
      var bytes = Convert.FromBase64String(Call(MarkdownOperation.WideCharacters).WideCharacters);
      if (bytes.Length != 8192) throw new InvalidDataException("Invalid Markdown character metrics.");
      return bytes;
    }

    /// <summary>Looks up the closed renderer's cached character classification.</summary>
    public static bool isWideChar(char c) {
      return (wideCharacters.Value[c >> 3] & (1 << (c & 7))) != 0;
    }

    /// <summary>Measures text using the original closed renderer calculation.</summary>
    public static double getWidth(string str, bool isAccurate = false) {
      return getWidths(new[] { str }, isAccurate)[0];
    }

    /// <summary>Measures a group of lines in one Core request.</summary>
    public static double[] getWidths(string[] texts, bool isAccurate = false) {
      return CoreClient.Markdown(new MarkdownRequest {
        Operation = MarkdownOperation.Widths, Texts = texts, IsAccurate = isAccurate,
        FontSize = fontSize, MarginLeft = marginLeft
      }).Widths;
    }

    /// <summary>Invokes only the named pure text operation with current display settings.</summary>
    private static MarkdownResponse Call(MarkdownOperation operation, string text = null) {
      return CoreClient.Markdown(new MarkdownRequest {
        Operation = operation, Text = text, FontSize = fontSize, MarginLeft = marginLeft,
        ImagePrefix = "__md_" + Guid.NewGuid().ToString("N") + "_"
      });
    }

    internal const string TemporaryCodeMarker = "FASTTEMPORARYCODECONTENT";

    /// <summary>Reuses the OCR code frame without persisting copy payloads or sending private text to Core.</summary>
    internal static string TemporaryCodeFrame() {
      var result = Call(MarkdownOperation.Render, "'xx\n" + TemporaryCodeMarker + "\n'");
      return FormatXml(result.DisplayText.Replace("__fast_copy_tooltip__", CopyLabel()));
    }

    /// <summary>Formats authorized text in Core and applies validated image/copy metadata locally.</summary>
    public static string toMarkdown(string text, List<string> mark, ref string current, bool isDebug = false) {
      var result = Call(MarkdownOperation.Render, text);
      mark.AddRange(result.Marks);
      current = null;
      if (result.Copies.Count != 0) {
        using (var db = F.GetDbClient()) {
          foreach (var pair in result.Copies)
            if (!db.HashContainsEntry(Channels.Temp, pair.Key))
              db.SetEntryInHash(Channels.Temp, pair.Key, pair.Value);
        }
      }
      lock (imageGate) {
        foreach (var image in result.Images) {
          var url = WebUtility.HtmlDecode(image.Url);
          if (Uri.TryCreate(url, UriKind.Absolute, out Uri remote) &&
              (remote.Scheme == Uri.UriSchemeHttp || remote.Scheme == Uri.UriSchemeHttps)) continue;
          imagesTime[image.Name] = DateTime.Now;
          if (image.TrackWidth) {
            imagesUrl[image.Name] = url;
            imagesLine[image.Name] = image.Line;
          }
        }
        if (result.LastCopyText != null) {
          if ((DateTime.Now - lastTimeCopyUi).TotalMilliseconds > 500) lastCopyText = result.LastCopyText;
          lastTimeCopyUi = DateTime.Now;
        }
        if (result.HasLoading) timeLoading = DateTime.Now;
      }
      if (result.Images.Count != 0 || result.Formulas.Count != 0) F.Debounce(RemoveExpiredImages, 30000);
      var displayText = result.DisplayText;
      const string copyTooltip = "ToolTip=\"__fast_copy_tooltip__\"";
      if (displayText.Contains(copyTooltip))
        displayText = displayText.Replace(copyTooltip, new XAttribute("ToolTip", CopyLabel()).ToString());
      if (result.Images.Count == 0 && result.Formulas.Count == 0) return displayText;

      // Core references have already been rebound to the caller's original resources.
      var document = XDocument.Parse(displayText, LoadOptions.PreserveWhitespace);
      XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
      var fetched = new Dictionary<string, string>();
      foreach (var source in result.Images) {
        var url = WebUtility.HtmlDecode(source.Url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) continue;
        if (!fetched.TryGetValue(url, out string file)) {
          file = DownloadImage(uri);
          fetched[url] = file;
        }
        var image = document.Descendants(presentation + "Image")
          .Single(element => (string)element.Attribute("Name") == source.Name);
        if (file == null) {
          image.Remove();
          lock (imageGate) {
            imagesTime.Remove(source.Name);
            imagesUrl.Remove(source.Name);
            imagesLine.Remove(source.Name);
          }
        }
        else {
          image.SetAttributeValue("Source", file);
          image.SetAttributeValue("Tag", file);
          lock (imageGate) {
            downloadedImages[source.Name] = file;
            imagesTime[source.Name] = DateTime.Now;
            if (source.TrackWidth) {
              imagesUrl[source.Name] = file;
              imagesLine[source.Name] = source.Line?.Replace(url, file);
            }
          }
        }
      }
      if (result.Formulas.Count != 0) document.Root.SetAttributeValue("Tag", FormulaPendingTag);
      foreach (var formula in result.Formulas) {
        var image = document.Descendants(presentation + "Image")
          .Single(element => (string)element.Attribute("Name") == formula.Name);
        image.ReplaceWith(new XElement(presentation + "Label",
          new XAttribute("Name", formula.Name), new XAttribute("Tag", "loading"),
          new XAttribute("Padding", "0"),
          new XAttribute("Style", "{DynamicResource loading_dots}"),
          new XAttribute("ToolTip", FormulaLoadingLabel()),
          new XAttribute("AutomationProperties.Name", FormulaLoadingLabel())));
        lock (imageGate) {
          pendingFormulas[formula.Name] = formula;
          imagesTime[formula.Name] = DateTime.Now;
        }
      }
      return document.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Fills only this live document's formula slots after shared asynchronous preparation, without rerunning commands.</summary>
    internal static void BindFormulas(FlowDocument document, Action changed) {
      if (!Equals(document.Tag, FormulaPendingTag)) return;
      var slots = new List<(ContentControl Control, MarkdownFormula Formula)>();
      lock (imageGate) {
        foreach (var pair in pendingFormulas)
          if (document.FindName(pair.Key) is ContentControl control) slots.Add((control, pair.Value));
      }
      if (slots.Count == 0) return;
      var diagnosticDocument = FormulaRuntimeManager.NextDiagnosticDocument();
      var diagnosticAttempts = 0;
      CancellationTokenSource current = null;

      async void Render() {
        if (current != null || !document.IsLoaded || document.Dispatcher.HasShutdownStarted) return;
        var cancellation = new CancellationTokenSource();
        current = cancellation;
        var attempt = diagnosticDocument == 0 ? 0 : ++diagnosticAttempts;
        var watch = diagnosticDocument == 0 ? null : System.Diagnostics.Stopwatch.StartNew();
        var imageCount = 0;
        bool IsCurrent() => ReferenceEquals(current, cancellation) && !cancellation.IsCancellationRequested &&
          document.IsLoaded && !document.Dispatcher.HasShutdownStarted;
        try {
          FormulaRuntimeManager.Trace("phase=document-begin;document=" + diagnosticDocument + ";attempt=" + attempt + ";slots=" + slots.Count);
          var slotIndex = 0;
          foreach (var slot in slots) {
            if (!ReferenceEquals(document.FindName(slot.Formula.Name), slot.Control)) continue;
            slot.Control.Content = null;
            slot.Control.SetResourceReference(FrameworkElement.StyleProperty, "loading_dots");
            if (diagnosticDocument != 0)
              System.Windows.Automation.AutomationProperties.SetAutomationId(slot.Control,
                "FastGoTo.Formula." + diagnosticDocument + "." + ++slotIndex);
          }
          if (diagnosticDocument != 0)
            _ = ObserveFormulaAnimationAsync(document, slots.ToArray(), diagnosticDocument, cancellation.Token);
          using (var runtime = await FormulaRuntimeManager.AcquireAsync(cancellation.Token, diagnosticDocument)) {
            foreach (var slot in slots) {
              if (!IsCurrent()) return;
              if (!ReferenceEquals(document.FindName(slot.Formula.Name), slot.Control)) continue;
              var rendered = runtime == null ? (fileName: (string)null, w: 0, h: 0)
                : await Task.Run(() => FormulaImage(slot.Formula.Latex, runtime, diagnosticDocument));
              if (!IsCurrent()) return;
              if (rendered.fileName == null) { ShowFallback(slot.Control, slot.Formula); continue; }
              var bitmap = new BitmapImage();
              bitmap.BeginInit();
              bitmap.CacheOption = BitmapCacheOption.OnLoad;
              bitmap.UriSource = new Uri(rendered.fileName, UriKind.Absolute);
              bitmap.EndInit();
              var image = new Image { Name = slot.Formula.Name, Source = bitmap, Tag = rendered.fileName,
                Width = rendered.w, Height = rendered.h, MaxWidth = maxImageWidth,
                Stretch = Stretch.Uniform, UseLayoutRounding = true, Margin = new Thickness(0, 2, 0, 2) };
              RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
              if (diagnosticDocument != 0)
                System.Windows.Automation.AutomationProperties.SetAutomationId(image,
                  System.Windows.Automation.AutomationProperties.GetAutomationId(slot.Control));
              if (!(slot.Control.Parent is InlineUIContainer container) || !ReferenceEquals(container.Child, slot.Control)) continue;
              document.UnregisterName(slot.Formula.Name);
              container.Child = image;
              document.RegisterName(slot.Formula.Name, image);
              imageCount++;
              lock (imageGate) imagesTime[slot.Formula.Name] = DateTime.Now;
            }
          }
        } catch (OperationCanceledException) {
        } catch (Exception error) {
          FormulaRuntimeManager.ReportFailure(error);
          if (IsCurrent()) foreach (var slot in slots)
            if (ReferenceEquals(document.FindName(slot.Formula.Name), slot.Control)) ShowFallback(slot.Control, slot.Formula);
        } finally {
          if (IsCurrent()) try { changed?.Invoke(); } catch (Exception error) { FormulaRuntimeManager.ReportFailure(error); }
          FormulaRuntimeManager.Trace("phase=document-end;document=" + diagnosticDocument + ";attempt=" + attempt +
            ";status=" + (IsCurrent() ? imageCount == slots.Count ? "rendered" : "fallback" : "abandoned") +
            ";images=" + imageCount + ";slots=" + slots.Count + ";elapsedMs=" + (watch?.ElapsedMilliseconds ?? 0));
          if (ReferenceEquals(current, cancellation)) current = null;
          cancellation.Dispose();
        }
      }

      void ShowFallback(ContentControl control, MarkdownFormula formula) {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        text.Inlines.Add(new Run(WebUtility.HtmlDecode(formula.SourceText)));
        text.Inlines.Add(new Run(" "));
        var retry = new Hyperlink(new Run(FormulaRetryLabel()));
        retry.Click += (_, __) => Render();
        text.Inlines.Add(retry);
        control.ClearValue(FrameworkElement.StyleProperty);
        control.Content = text;
      }

      document.Loaded += (_, __) => Render();
      document.Unloaded += (_, __) => { var canceled = current; current = null; canceled?.Cancel(); };
      if (document.IsLoaded) document.Dispatcher.BeginInvoke(new Action(Render));
    }

    /// <summary>Samples actual attached loading-dot opacity only for an opted-in bounded diagnostic run.</summary>
    private static async Task ObserveFormulaAnimationAsync(FlowDocument document,
      (ContentControl Control, MarkdownFormula Formula)[] slots,
      int diagnosticDocument, CancellationToken cancellation) {
      bool Attached((ContentControl Control, MarkdownFormula Formula) slot) => document.IsLoaded &&
        ReferenceEquals(document.FindName(slot.Formula.Name), slot.Control) &&
        slot.Control.Parent is InlineUIContainer parent && ReferenceEquals(parent.Child, slot.Control);
      try {
        await Task.Delay(100, cancellation);
        var active = slots.Where(slot => Attached(slot) && slot.Control.IsLoaded).ToArray();
        if (active.Length == 0) {
          FormulaRuntimeManager.Trace("phase=animation;status=skipped;document=" + diagnosticDocument);
          return;
        }
        foreach (var slot in active) slot.Control.ApplyTemplate();
        var dots = active.SelectMany(slot => new[] { "d1", "d2", "d3" }
          .Select(name => slot.Control.Template?.FindName(name, slot.Control) as System.Windows.Shapes.Ellipse))
          .Where(dot => dot != null).ToArray();
        if (dots.Length != active.Length * 3 || dots.Any(dot => !dot.IsVisible)) {
          FormulaRuntimeManager.Trace("phase=animation;status=unavailable;document=" + diagnosticDocument + ";dots=" + dots.Length);
          return;
        }
        var before = dots.Select(dot => dot.Opacity).ToArray();
        for (var sample = 1; sample <= 3; sample++) {
          await Task.Delay(180, cancellation);
          if (active.Any(slot => !Attached(slot)) || dots.Any(dot => !dot.IsLoaded || !dot.IsVisible)) {
            FormulaRuntimeManager.Trace("phase=animation;status=skipped;document=" + diagnosticDocument);
            return;
          }
          if (dots.All(dot => dot.HasAnimatedProperties) &&
              dots.Where((dot, index) => Math.Abs(dot.Opacity - before[index]) > 0.01).Any()) {
            FormulaRuntimeManager.Trace("phase=animation;status=sampled;document=" + diagnosticDocument +
              ";slots=" + active.Length + ";dots=" + dots.Length + ";samples=" + (sample + 1) + ";changed=1");
            return;
          }
        }
        FormulaRuntimeManager.Trace("phase=animation;status=not-observed;document=" + diagnosticDocument + ";dots=" + dots.Length);
      } catch (OperationCanceledException) {
        FormulaRuntimeManager.Trace("phase=animation;status=canceled;document=" + diagnosticDocument);
      } catch (Exception) {
        FormulaRuntimeManager.Trace("phase=animation;status=unavailable;document=" + diagnosticDocument);
      }
    }

    /// <summary>Labels the existing loading animation without disclosing the formula to diagnostics.</summary>
    private static string FormulaLoadingLabel() {
      return I18n.TLong(new Dictionary<string, string> {
        ["ko"] = "수식 구성 요소를 준비하고 있습니다. 준비가 완료되면 수식이 자동으로 표시됩니다.", ["en"] = "Preparing formula components. Formulas will appear automatically.",
        ["zh-CN"] = "正在准备公式渲染组件, 完成后将自动显示公式.",
        ["zh-TW"] = "正在準備公式轉譯元件, 完成後將自動顯示公式.",
        ["es"] = "Preparando componentes. Las fórmulas aparecerán automáticamente.",
        ["ja"] = "数式コンポーネントを準備中です。完了後に数式を自動表示します。",
        ["de"] = "Formelkomponenten werden vorbereitet. Formeln erscheinen automatisch.",
        ["fr"] = "Préparation des composants. Les formules apparaîtront automatiquement."
      });
    }

    /// <summary>Offers an explicit inline retry after a failed or canceled preparation.</summary>
    private static string FormulaRetryLabel() {
      return I18n.TLong(new Dictionary<string, string> {
        ["ko"] = "수식 다시 시도", ["en"] = "Retry formula", ["zh-CN"] = "重试公式", ["zh-TW"] = "重試公式", ["es"] = "Reintentar fórmula",
        ["ja"] = "数式を再試行", ["de"] = "Formel erneut versuchen", ["fr"] = "Réessayer la formule"
      });
    }

    /// <summary>Downloads an original raster URL without redirects or unbounded response data.</summary>
    private static string DownloadImage(Uri uri) {
      string file = null;
      try {
        var request = (HttpWebRequest)WebRequest.Create(uri);
        request.AllowAutoRedirect = false;
        request.Timeout = 5000;
        request.ReadWriteTimeout = 5000;
        using (var response = (HttpWebResponse)request.GetResponse()) {
          if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > 8 * 1048576) return null;
          string type = (response.ContentType ?? "").Split(';')[0].Trim().ToLowerInvariant();
          string extension = type == "image/png" ? ".png" : type == "image/jpeg" ? ".jpg" :
            type == "image/gif" ? ".gif" : type == "image/bmp" ? ".bmp" : null;
          if (extension == null) return null;
          file = Path.Combine(App.tempDir, "md-image-" + Guid.NewGuid().ToString("N") + extension);
          using (var input = response.GetResponseStream() ?? throw new InvalidDataException("Empty Markdown image."))
          using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) {
            byte[] buffer = new byte[8192];
            int length;
            long total = 0;
            while ((length = input.Read(buffer, 0, buffer.Length)) != 0) {
              total += length;
              if (total > 8 * 1048576) throw new InvalidDataException("Markdown image too large.");
              output.Write(buffer, 0, length);
            }
          }
          return file;
        }
      } catch (Exception exception) when (exception is WebException || exception is IOException ||
                                           exception is UnauthorizedAccessException) {
        Log.Error("Markdown image download failed.");
        if (file != null) try { File.Delete(file); } catch (IOException) { }
        return null;
      }
    }

    /// <summary>Expires host image references with the original rich-box lifetime.</summary>
    private static void RemoveExpiredImages() {
      lock (imageGate) {
        foreach (var name in imagesTime.Where(pair =>
            (DateTime.Now - pair.Value).TotalMilliseconds > MainWindow.keepTimeRichBox)
            .Select(pair => pair.Key).ToArray()) {
          imagesLine.Remove(name);
          imagesTime.Remove(name);
          imagesUrl.Remove(name);
          pendingFormulas.Remove(name);
          if (downloadedImages.TryGetValue(name, out string file)) {
            downloadedImages.Remove(name);
            if (!downloadedImages.Values.Contains(file)) try { File.Delete(file); } catch (IOException) { }
          }
        }
      }
    }

    /// <summary>Applies local document spacing; WPF construction/fallback stays on the caller thread.</summary>
    public static string FormatXml(string xml) {
      try {
        var candidate = FormatDocumentSpacing(xml);
        if (candidate == xml) return xml;
        XamlReader.Parse(candidate);
        return candidate;
      } catch {
        return xml;
      }
    }

    /// <summary>Applies the existing spacing rules to caller-owned display content.</summary>
    private static string FormatDocumentSpacing(string xml) {
      if (Regex.IsMatch(xml, @"^.*PageWidth=")) return xml;

      xml = Regex.Replace(xml, "Margin=\"0(\\.\\d+)?,0(\\.\\d+)?,0(\\.\\d+)?,0(\\.\\d+)?\"", "");
      bool has = false;
      var xml_ = "";
      if (xml.Contains("TableCell Padding=")) {
        xml = Regex.Replace(xml, "TableCell Padding=\".*?\"", "TableCell Padding=\"6,6,6,4\"");
      } else {
        if (Regex.Matches(xml, @"(<Paragraph)(?=[ >])").Count > 1) {
          xml_ = Regex.Replace(xml, @"(<Paragraph)(?=[ >])", $"$1 Padding=\"{marginLeft},8,0,0\"");
          has = true;
        }
      }

      if (!has) {
        xml_ = Regex.Replace(xml, @$"^(<.+?><[A-Za-z]+)( Margin=""2\d,0,0,0"")?(?=[ >])",
          $"$1 Padding=\"{marginLeft},8,0,0\"");
      }


      if (!string.IsNullOrEmpty(xml_)) xml = xml_;

      return xml;
    }


    /// <summary>Aligns images in caller-owned display content without sending XAML to Core.</summary>
    public static string FormatImageXml(string xml) {
      if (!xml.Contains("<Image ")) {
        return xml;
      }

      xml = Regex.Replace(xml, "(?<=<Image [^>]*?)\\s*HorizontalAlignment=\"[^\"]*?\"", " ");
      xml = Regex.Replace(xml, @"<Image ",
        "<Image HorizontalAlignment=\"Left\" ");


      xml = Regex.Replace(xml, "(?<=<BlockUIContainer [^>]*?)\\s*Margin=\"[^\"]*?\"", " ");
      xml = Regex.Replace(xml, @"<BlockUIContainer ",
        $"<BlockUIContainer Margin=\"{marginLeft},0,0,0\" ");

      return xml;
    }

    /// <summary>Normalizes display indentation and computes its width in one request.</summary>
    public static string formatIndent(string body, out double width) {
      var result = Call(MarkdownOperation.Indent, body);
      width = result.Widths[0];
      return result.Text;
    }

    /// <summary>Decodes display entities with the original closed renderer rules.</summary>
    public static string HTMLDeCode(string text) {
      return Call(MarkdownOperation.Decode, text).Text;
    }

    /// <summary>Splices caller-owned image markup without requesting another Core operation.</summary>
    public static string replaceFirst(string text, string from, string to, int index) {
      return text.Sub(0, index) + text.Substring(index).ReplaceFirst(from, to);
    }

    /// <summary>Creates a navigation action over the caller's original path.</summary>
    public static string gotoUi(string filePath) {
      return gotoUi(filePath, null);
    }

    /// <summary>Creates the same source action with a compact caller-selected display label.</summary>
    public static string gotoUi(string filePath, string text) {
      var label = I18n.TLong(new Dictionary<string, string> {
        ["ko"] = "위치로 이동", ["en"] = "Locate", ["zh-CN"] = "定位", ["zh-TW"] = "定位", ["es"] = "Localizar",
        ["ja"] = "場所を表示", ["de"] = "Suchen", ["fr"] = "Localiser"
      });
      return $"[//{text ?? filePath}//](@goto {filePath})({label})";
    }

    /// <summary>Creates a copy action and stores only the caller's copy payload.</summary>
    public static string copyUi(string text) {
      text = HTMLDeCode(text);
      if (Regex.IsMatch(text, @"^[\u4E00-\u9FA5A-Za-z0-9_`~!@#$%^&*\|?/,<>+ .-]{1,50}$")) {
        return $"[//{IconFont.copy}//](@copy {text})({CopyLabel()})";
      }

      var md5 = text.ToMD5();


      using (var db = F.GetDbClient()) {
        if (!db.HashContainsEntry(Channels.Temp, md5)) {
          db.SetEntryInHash(Channels.Temp, md5, text);
        }
      }


      return $"[//{IconFont.copy}//](@copy {md5})({CopyLabel()})";
    }

    /// <summary>Returns the label for the generated copy action.</summary>
    private static string CopyLabel() {
      return I18n.TLong(new Dictionary<string, string> {
        ["ko"] = "복사", ["en"] = "Copy", ["zh-CN"] = "复制", ["zh-TW"] = "複製", ["es"] = "Copiar",
        ["ja"] = "コピー", ["de"] = "Kopieren", ["fr"] = "Copier"
      });
    }


    /// <summary>Acquires a formula image through the existing open MathJax/file pipeline.</summary>
    public static (string fileName, int w, int h) formulaImage(string latex) {
      using (var runtime = FormulaRuntimeManager.Acquire())
        return runtime == null ? (null, 0, 0) : FormulaImage(latex, runtime);
    }

    /// <summary>Renders with the document's prepared component before starting the existing five-second response window.</summary>
    private static (string fileName, int w, int h) FormulaImage(string latex, FormulaRuntimeManager.FormulaUse runtime, int document = 0) {
      string fileName = App.tempDir + latex.ToMD5() + "_" + MainWindow.dpis[0] + ".png";
      string fileNameSvg = App.tempDir + latex.ToMD5() + ".svg";
      int w = 0;
      int h = 0;
      // 转义
      foreach (var pair in escapts) {
        var k = pair.Key;
        var v = pair.Value;
        latex = Regex.Replace(latex, k, v);
      }

      Dictionary<string, string> data = new Dictionary<string, string>() {
        ["math"] = latex,
        ["color"] = "#a49d91",
        ["file"] = fileNameSvg,
      };
      if (runtime.RuntimeRoot != null) data["runtimeRoot"] = runtime.RuntimeRoot;
      int completed = 1;
      bool successful = true;
      if (new FileInfo(fileNameSvg).Exists) {
        if (!SafeFormulaSvg(fileNameSvg)) return (null, 0, 0);
        FormulaRuntimeManager.Trace("phase=formula-image;document=" + document + ";source=svg-cache");
        // A previous failed render may have left a valid SVG without its DPI-specific PNG.
        var size = F.svg2Pngs(fileNameSvg, fileName);
        w = size.w;
        h = size.h;
      } else {
        FormulaRuntimeManager.Trace("phase=formula-image;document=" + document + ";source=node-request;status=attempt");
        completed = 0;
        successful = false;
        if (!PublishRequest.of("mathjax", data.ToJson(), (res) => {
          if (res != null && res.TryGetValue("ok", out var responseOk) && responseOk is bool accepted && accepted &&
              new FileInfo(fileNameSvg).Exists) {
            if (SafeFormulaSvg(fileNameSvg)) {
              var (ww, hh) = F.svg2Pngs(fileNameSvg, fileName);
              w = ww;
              h = hh;
              successful = true;
            }
          }

          Volatile.Write(ref completed, 1);
        })) {
          FormulaRuntimeManager.Trace("phase=formula-image;document=" + document + ";source=node-request;status=rejected");
          return (null, 0, 0);
        }
        FormulaRuntimeManager.Trace("phase=formula-image;document=" + document + ";source=node-request;status=accepted");
      }

      {
        DateTime t_ = DateTime.Now;
        while (Volatile.Read(ref completed) == 0) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 5_000) break;
          Thread.Sleep(20);
        }
      }
      if (Volatile.Read(ref completed) == 0 || !successful || !new FileInfo(fileNameSvg).Exists || !SafeFormulaSvg(fileNameSvg) ||
          !File.Exists(fileName) || w <= 0 || h <= 0) {
        fileName = null;
      }

      return (fileName, w, h);
    }

    /// <summary>Normalizes harmless MathJax metadata and rejects unsafe SVG before decoding.</summary>
    private static bool SafeFormulaSvg(string path) {
      return FormulaSvg.TryNormalize(path);
    }


  }
}
