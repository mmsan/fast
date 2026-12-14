using Emgu.CV;
using Emgu.CV.CvEnum;
using Emgu.CV.Flann;
using Emgu.CV.Rapid;
using Emgu.CV.Reg;
using Emgu.CV.Structure;
using Emgu.CV.XFeatures2D;
using fast.loader;
using fast.tools;
using fast.utils;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using JiebaNet.Segmenter.Common;
using log4net;
using ServiceStack.Common;
using ShimSkiaSharp;
using SkiaSharp;
using Svg;
using Svg.Skia;
using System;
using System.CodeDom.Compiler;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ConstrainedExecution;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.UI.WebControls;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using WpfMath.Fonts;
using WpfMath.Parsers;
using WpfMath.Rendering;
using XamlMath;
using XamlMath.Fonts;
using XTSoft.Util;
using YamlDotNet.Core.Tokens;
using static log4net.Appender.ColoredConsoleAppender;
using static System.Net.Mime.MediaTypeNames;
using static System.Windows.Forms.VisualStyles.VisualStyleElement.Tab;
using Cmd = fast.utils.Cmd;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Control = System.Windows.Forms.Control;
using Guid = System.Guid;
using Image = System.Windows.Controls.Image;
using InputKeys = fast.utils.InputKeys;
using Json = fast.utils.Json;
using Key = System.Windows.Input.Key;
using Keyboard = fast.utils.Keyboard;
using Point = System.Drawing.Point;
using SKCanvas = SkiaSharp.SKCanvas;
using SKFilterQuality = SkiaSharp.SKFilterQuality;
using SKPaint = SkiaSharp.SKPaint;
using SKRect = SkiaSharp.SKRect;
using StringExtensions = ServiceStack.Common.StringExtensions;
using Timer = System.Timers.Timer;
using WindowApi = fast.utils.WindowApi;
using WindowHelper = fast.utils.WindowHelper;

namespace fast {
  public partial class F {
    #region media
    /// <summary>
    /// 计算用于内部标识的 MD5 哈希字符串。
    /// </summary>
    /// <param name="str">要计算哈希的文本</param>
    /// <returns>包含哈希内容和结束标记的字符串</returns>
    public static string GetHash(string str) {
      using (var md5 = MD5.Create()) {
        var bs = md5.ComputeHash(Encoding.UTF8.GetBytes(str ?? string.Empty));
        return $"{Encoding.Unicode.GetString(bs)}●";
      }
    }

    /// <summary>
    /// 计算文本的 32 位小写 MD5。
    /// </summary>
    /// <param name="str">要计算哈希的文本</param>
    /// <returns>32 位小写十六进制 MD5 字符串</returns>
    public static string GetMD5(string str) {
      using (var md5 = MD5.Create()) {
        var result = md5.ComputeHash(Encoding.UTF8.GetBytes(str ?? string.Empty));
        var strbul = new StringBuilder(32);
        foreach (byte t in result) {
          strbul.Append(t.ToString("x2")); //加密结果"x2"结果为32位,"x3"结果为48位,"x4"结果为64位
        }

        return strbul.ToString();
      }
    }

    /// <summary>
    /// 生成不带连字符的 GUID 字符串。
    /// </summary>
    /// <returns>32 位 GUID 字符串</returns>
    public static string GuidN() {
      return System.Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// 生成新的 UUID 字符串。
    /// </summary>
    /// <returns>不带连字符的 UUID 字符串</returns>
    public static string Uuid() {
      return GuidN();
    }

    /// <summary>
    /// 将窗口移动到主窗口所在屏幕的中央。
    /// </summary>
    /// <param name="window">要居中的窗口</param>
    public static void toMidOfScreen(Window window) {
      F.RunUI(() => {
        ApplyWindowCenter(window, new FastContracts.LayoutRect {
          Left = App.mainWindow.CurrentScreenLeft, Top = App.mainWindow.CurrentScreenTop,
          Right = App.mainWindow.CurrentScreenLeft + App.mainWindow.CurrentScreenWidth,
          Bottom = App.mainWindow.CurrentScreenTop + App.mainWindow.CurrentScreenHight
        }, FastContracts.LayoutOperation.CenterLegacyWindow, App.screenScaleSys, false);
      });
    }

    /// <summary>Centers a window on the explicitly selected screen.</summary>
    public static void toMidOfScreen(Window window, Screen screen) {
      if (window == null) throw new ArgumentNullException(nameof(window));
      if (screen == null) throw new ArgumentNullException(nameof(screen));
      F.RunUI(() => {
        var area = screen.WorkingArea;
        var bounds = new FastContracts.LayoutRect {
          Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom
        };
        var systemScale = App.screenScaleSys > 0 ? App.screenScaleSys : 1;
        ApplyWindowCenter(window, bounds, FastContracts.LayoutOperation.CenterMonitorWindow, systemScale, true);
        window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
          ApplyWindowCenter(window, bounds, FastContracts.LayoutOperation.CenterMonitorWindow, systemScale, false)));
      });
    }

    /// <summary>Collects own-window measurements and applies the closed centering decision on the UI thread.</summary>
    private static void ApplyWindowCenter(Window window, FastContracts.LayoutRect bounds,
        FastContracts.LayoutOperation operation, double systemScale, bool useMinimumSize) {
      var rect = new WindowApi.RECT();
      WindowApi.GetWindowRect(new WindowInteropHelper(window).Handle, ref rect);
      var decision = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
        Operation = operation, CurrentScreen = bounds, SystemScale = systemScale,
        Own = new FastContracts.LayoutRect { Left = rect.Left, Top = rect.Top, Right = rect.Right, Bottom = rect.Bottom },
        WindowLeft = operation == FastContracts.LayoutOperation.CenterLegacyWindow ? 0 : window.Left,
        WindowTop = operation == FastContracts.LayoutOperation.CenterLegacyWindow ? 0 : window.Top,
        DesignWidth = useMinimumSize ? window.MinWidth : 0,
        DesignHeight = useMinimumSize ? window.MinHeight : 0
      });
      window.Left = decision.WindowLeft;
      window.Top = decision.WindowTop;
    }

    /// <summary>将窗口移动到主显示器工作区中央。</summary>
    public static void toMidOfPrimaryScreen(Window window) {
      F.RunUI(() => {
        var workArea = SystemParameters.WorkArea;
        window.Left = workArea.Left + (workArea.Width - window.ActualWidth) / 2.0;
        window.Top = workArea.Top + (workArea.Height - window.ActualHeight) / 2.0;
      });
    }

    /// <summary>首次显示时将窗口带到前台，但不保持置顶。</summary>
    public static void bringToFrontOnce(Window window) {
      WindowApi.BringToFront(new WindowInteropHelper(window).Handle);
      window.Focus();
    }

    static readonly ConcurrentDictionary<string, byte> tasksSvg2Png = new ConcurrentDictionary<string, byte>();

    /// <summary>
    /// 将 SVG 文件转换为 PNG，并返回输出尺寸。
    /// </summary>
    /// <param name="fileNameSvg">SVG 源文件路径</param>
    /// <param name="fileName">PNG 输出文件路径</param>
    /// <param name="dpi_">输出 DPI；为 0 时使用默认 DPI</param>
    /// <returns>输出图片的宽度和高度</returns>
    public static (int w, int h) svg2Pngs(string fileNameSvg, string fileName, uint dpi_ = 0) {
      int w = 0;
      int h = 0;
      var dpis = MainWindow.dpis;
      if (dpi_ != 0) {
        if (!tasksSvg2Png.TryAdd(fileName, 0)) return (0, 0);
        dpis = new List<uint>();
        dpis.Add(dpi_);
      }

      try {
        using (var svg = new SKSvg()) {
          svg.Load(fileNameSvg);
          if (svg.Model == null || svg.Picture == null) return (0, 0);

          const float scaleBase = 1.5f;
          w = (int)(svg.Model.CullRect.Width * scaleBase);
          h = (int)(svg.Model.CullRect.Height * scaleBase);

          foreach (var dpi in dpis) {
            var name = fileName;
            if (dpi_ == 0) {
              name = Regex.Replace(name, @"_\d+\.png$", $"_{dpi}.png");
            }

            if (!(new FileInfo(name).Exists)) {
              var scale = scaleBase * dpi / 96.0f;
              var width = (int)(svg.Model.CullRect.Width * scale);
              var height = (int)(svg.Model.CullRect.Height * scale);
              if (width <= 0 || height <= 0) continue;

              using (var bitmap = new SKBitmap(width, height)) {
                using (var canvas = new SKCanvas(bitmap)) {
                  canvas.Scale(scale);
                  canvas.Translate(-svg.Model.CullRect.Left, -svg.Model.CullRect.Top);
                  canvas.DrawPicture(svg.Picture);
                }

                using (var fs = new SKFileWStream(name)) {
                  bitmap.Encode(fs, SKEncodedImageFormat.Png, 100);
                }
              }
            }
          }
        }
      } catch (Exception e) {
        Log.ErrorOnlyLog(e);
        Log.Error(e);
      } finally {
        if (dpi_ != 0) {
          tasksSvg2Png.TryRemove(fileName, out _);
        }
      }

      return (w, h);
    }

    /// <summary>
    /// 获取字符串长度。
    /// </summary>
    /// <param name="str">目标字符串</param>
    /// <returns>字符串包含的字符数</returns>
    public static int size(string str) {
      return str.Length;
    }

    /// <summary>
    /// 获取数组长度。
    /// </summary>
    /// <typeparam name="T">数组元素类型。</typeparam>
    /// <param name="arr">目标数组</param>
    /// <returns>数组元素数量</returns>
    public static int size<T>(T[] arr) {
      return arr.Length;
    }

    /// <summary>
    /// 获取集合中的元素数量。
    /// </summary>
    /// <typeparam name="T">集合元素类型。</typeparam>
    /// <param name="collection">目标集合</param>
    /// <returns>集合元素数量</returns>
    public static int size<T>(ICollection<T> collection) {
      return collection.Count;
    }

    /// <summary>
    /// 获取正则匹配结果数量。
    /// </summary>
    /// <param name="collection">正则匹配集合</param>
    /// <returns>匹配项数量</returns>
    public static int size(MatchCollection collection) {
      return collection.Count;
    }

    static readonly Dictionary<string, DateTime> urlsOld = new Dictionary<string, DateTime>();
    static readonly object urlsOldLock = new object();
    const int maxImageDownloadBytes = 20 * 1024 * 1024;

    /// <summary>
    /// 下载远程图片到临时目录，并复用短时间内的缓存结果。
    /// </summary>
    /// <param name="url">图片地址</param>
    /// <returns>下载后的本地路径；失败时返回空字符串</returns>
    public static string downloadImage(string url) {
      if (string.IsNullOrWhiteSpace(url)) return null;
      if (url.StartsWith("/")) {
        var baseDirectory = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory);
        var localPath = Path.GetFullPath(Path.Combine(baseDirectory, url.TrimStart('/', '\\')));
        if (!IsPathWithinDirectory(localPath, baseDirectory)) {
          Log.ErrorOnlyLog("图片路径超出应用目录: " + url);
          return null;
        }

        url = localPath;
      }

      try {
        if (new FileInfo(url).Exists) return url;
      } catch (Exception) {
      }

      if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
          (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) {
        Log.ErrorOnlyLog("不支持的图片地址: " + url);
        return null;
      }

      var matchCollection = Regex.Matches(url, @"\.[a-zA-Z0-9]{1,4}$");
      var suffix = ".png";
      if (matchCollection.Count > 0) {
        suffix = matchCollection[0].Value;
      }

      var path = App.tempDir + url.ToMD5() + suffix;
      if (new FileInfo(path).Exists) return path;

      bool isDownloading;
      lock (urlsOldLock) {
        isDownloading = urlsOld.ContainsKey(path);
        if (!isDownloading) {
          urlsOld[path] = DateTime.Now;
        }
      }

      if (isDownloading) {
        DateTime t_ = DateTime.Now;
        while (DateTime.Now.Subtract(t_).TotalMilliseconds <= 20_000) {
          Thread.Sleep(10);
          if (new FileInfo(path).Exists) return path;
        }

        return null;
      }

      F.Debounce(() => {
        lock (urlsOldLock) {
          var expired = urlsOld
            .Where(pair => DateTime.Now.Subtract(pair.Value).TotalMilliseconds > 50_000)
            .Select(pair => pair.Key)
            .ToList();
          foreach (var key in expired) {
            urlsOld.Remove(key);
          }
        }
      }, 5000);

      var tempPath = path + "." + GuidN() + ".tmp";
      try {
        var request = (HttpWebRequest)WebRequest.Create(uri);
        request.Timeout = 10_000;
        request.ReadWriteTimeout = 10_000;
        request.AllowAutoRedirect = true;
        request.MaximumAutomaticRedirections = 3;

        using (var response = (HttpWebResponse)request.GetResponse()) {
          if (response.ContentLength > maxImageDownloadBytes) {
            throw new InvalidDataException("图片文件过大");
          }

          using (var reader = response.GetResponseStream())
          using (var writer = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None)) {
            var buffer = new byte[8192];
            var total = 0;
            int count;
            while (reader != null && (count = reader.Read(buffer, 0, buffer.Length)) > 0) {
              total += count;
              if (total > maxImageDownloadBytes) {
                throw new InvalidDataException("图片文件过大");
              }

              writer.Write(buffer, 0, count);
            }
          }
        }

        File.Move(tempPath, path);
        return path;
      } catch (Exception e) {
        Log.ErrorOnlyLog("图片下载失败: " + url + "\n" + e.Message);
        return null;
      } finally {
        if (File.Exists(tempPath)) {
          try {
            File.Delete(tempPath);
          } catch (Exception) {
          }
        }

        lock (urlsOldLock) {
          urlsOld.Remove(path);
        }
      }
    }

    /// <summary>
    /// 判断指定路径是否位于目标目录内。
    /// </summary>
    /// <param name="path">待检查的路径</param>
    /// <param name="directory">目标目录</param>
    /// <returns>位于目录内时返回 <visible langword="true"/></returns>
    static bool IsPathWithinDirectory(string path, string directory) {
      var normalizedDirectory = Path.GetFullPath(directory)
        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
      var normalizedPath = Path.GetFullPath(path);
      return normalizedPath.StartsWith(normalizedDirectory, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 对文本中的 HTML 特殊字符进行编码。
    /// </summary>
    /// <param name="str">要编码的文本</param>
    /// <returns>HTML 编码后的文本</returns>
    public static string HTMLEnCode(string str) {
      if (string.IsNullOrEmpty(str)) {
        return "";
      }

      var sTemp = str.Replace("&", "&amp;");
      sTemp = sTemp.Replace("<", "&lt;");
      sTemp = sTemp.Replace(">", "&gt;");
      sTemp = sTemp.Replace("'", "&#39;");
      sTemp = sTemp.Replace(" ", "&nbsp;");
      sTemp = sTemp.Replace("\"", "&quot;");
      sTemp = sTemp.Replace("\n", "<br />");
      return sTemp;
    }

    /// <summary>
    /// 删除文件修改标识
    /// * xxx ➞ xxx
    /// xxx* ➞ xxx
    /// </summary>
    /// <param name="topTitle">原始窗口标题</param>
    /// <returns>移除修改标识后的窗口标题</returns>
    public static string simpleWindowTitle(string topTitle) {
      topTitle = topTitle.Trim();
      topTitle = Regex.Replace(topTitle, @"(^[*•●]|[*•●]$)", "");
      topTitle = topTitle.Trim();
      return topTitle;
    }


    /// <summary>
    /// 判断指定名称的进程是否正在运行。
    /// </summary>
    /// <param name="process">进程名称</param>
    /// <returns>存在匹配进程时返回 <visible langword="true"/></returns>
    public static bool isRunning(string process) {
      var ps = Process.GetProcessesByName(Regex.Replace(process, @"\.exe$", ""));
      if (ps.Length > 0) {
        return true;
      }

      return false;
    }

    /// <summary>
    /// 查找匹配的进程窗口并将其置于前台。
    /// </summary>
    /// <param name="process">进程名称</param>
    /// <param name="title">可选的窗口标题条件</param>
    /// <param name="isNotTitle">是否排除标题匹配的窗口</param>
    /// <param name="url">可选的浏览器地址条件</param>
    /// <returns>成功激活窗口时返回 <visible langword="true"/></returns>
    public static bool setTopWindown(string process, string title = null, bool isNotTitle = false, string url = null) {
      if ((process == "chrome" || process == "ChatGPT") && string.IsNullOrEmpty(title) && string.IsNullOrWhiteSpace(url)) {
        var hwnd = WindowApi.FindVisibleProcessWindow(process);
        return hwnd != IntPtr.Zero && WindowApi.SetForeground(hwnd);
      }
      TaskThread.EnumWindows();
      List<TaskThread.WindowInfo> infos = new List<TaskThread.WindowInfo>(TaskThread.WindowInfos.Values);
      bool has = false;
      Regex titleRegex = null;
      if (!title.IsNullOrEmpty()) {
        try {
          titleRegex = new Regex(title, RegexOptions.None, TimeSpan.FromSeconds(1));
        } catch (ArgumentException e) {
          Log.ErrorOnlyLog("窗口标题正则无效: " + e.Message);
          return false;
        }
      }


      bool isForeground = false;

      foreach (var info in infos) {
        var process1 = WindowApi.GetProcess(info.hwnd);
        if (process1 != null && process == process1.ProcessName) {
          has = true;
          if (process == "chrome" && !string.IsNullOrWhiteSpace(url)) {
            isForeground = WindowApi.SetForeground(info.hwnd);
            if (!isForeground) continue;
            RefreshCurrentUrl().GetAwaiter().GetResult();
            if (WindowApi.GetForegroundWindow() != info.hwnd || !currentUrl.Contains(url)) {
              isForeground = false;
              continue;
            }
          }

          if (title.IsNullOrEmpty()) {
            isForeground = isForeground || WindowApi.SetForeground(info.hwnd);
            break;
          }

          bool isMatch;
          try {
            isMatch = titleRegex.IsMatch(info.windowName) || titleRegex.IsMatch(info.className);
          } catch (RegexMatchTimeoutException e) {
            Log.ErrorOnlyLog("窗口标题正则匹配超时: " + e.Message);
            return false;
          }

          if (isNotTitle) {
            if (!isMatch) {
              isForeground = isForeground || WindowApi.SetForeground(info.hwnd);
              break;
            }

            continue;
          }


          if (isMatch) {
            isForeground = isForeground || WindowApi.SetForeground(info.hwnd);
            break;
          }
        }
      }

      if (!has) {
        var processes = Process.GetProcessesByName(process);
        foreach (var p in processes) {
          isForeground = isForeground || WindowApi.SetForeground(p.MainWindowHandle);
          break;
        }
      }

      return isForeground;
    }

    // static List<string> tagsName = new List<string>();

    /// <summary>
    /// 处理文档中的链接、图片和显示样式。
    /// </summary>
    /// <param name="xml">要处理的流文档</param>
    /// <param name="msgbox">可选的消息窗口上下文</param>
    public static void handleDocment(FlowDocument xml, MsgBox msgbox = null, Action formulaChanged = null) {
      xml.SetResourceReference(FlowDocument.FontFamilyProperty, "AppFontFamily");
      MarkdownRenderer.BindFormulas(xml, formulaChanged ?? (msgbox == null ? (Action)null : msgbox.DisplayWindows));
      constrainDocumentWidth(xml);
      darkAndFixImg(xml, msgbox);


      // tags
      // List<string> removesTag = new List<string>();
      // foreach (var v in tagsName) {
      //   if (xml.FindName(v) is Border tag){
      //     tag.SetValue(RenderOptions.EdgeModeProperty, EdgeMode.Unspecified);
      //     removesTag.Add(v);
      //   }
      // }
      // foreach (var e in removesTag) {
      //   tagsName.Remove(e);
      // }
    }

    /// <summary>为未指定页面宽度的文档补充按内容计算的受限宽度。</summary>
    /// <param name="document">要约束宽度的流文档</param>
    private static void constrainDocumentWidth(FlowDocument document) {
      if (Equals(document.Tag, ServiceEndpoints.StatusTag)) return;
      if (!double.IsNaN(document.PageWidth) && !double.IsInfinity(document.PageWidth) && document.PageWidth > 0)
        return;
      if (MarkdownRenderer.imagesLine.Keys.Any(name => document.FindName(name) is Image)) return;

      var text = new TextRange(document.ContentStart, document.ContentEnd).Text;
      var width = MarkdownRenderer.getWidths(Regex.Split(text, @"\r?\n"))
        .DefaultIfEmpty(0)
        .Max() + document.PagePadding.Left + document.PagePadding.Right + MarkdownRenderer.marginLeft;
      document.PageWidth = Math.Min(MarkdownRenderer.maxWidthMd, Math.Max(1, width));
    }

    /// <summary>
    /// 调整文档暗色样式并修正图片显示。
    /// </summary>
    /// <param name="xml">要处理的流文档</param>
    /// <param name="msgbox">可选的消息窗口上下文</param>
    public static void darkAndFixImg(FlowDocument xml, MsgBox msgbox = null) {
      // Only documents owning tracked images need the asynchronous layout polling.
      if (!MarkdownRenderer.imagesLine.Keys.Any(name => xml.FindName(name) is Image)) return;

      Runner.aThread = () => {
        bool isInited = false;
        DateTime t_ = DateTime.Now;

        var imagesUrl = new Dictionary<string, string>(MarkdownRenderer.imagesUrl);
        var imagesLine = new Dictionary<string, string>(MarkdownRenderer.imagesLine);
        double pw = 0;
        while (true) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 3_000) break;
          Thread.Sleep(100);
          F.RunUI(() => {
            pw = xml.PageWidth;
            if (double.IsNaN(pw) || double.IsInfinity(pw) || pw <= 0) pw = 0;
            else if (pw > MarkdownRenderer.maxWidthMd) pw = MarkdownRenderer.maxWidthMd;
            List<string> removes = new List<string>();
            foreach (var pair in imagesLine) {
              var k = pair.Key;
              var v = pair.Value;
              var image = xml.FindName(k) as Image;
              if (image == null) continue;

              var w = image.Width;
              if (double.IsNaN(w) || double.IsInfinity(w) || w <= 0) w = image.ActualWidth;
              if (double.IsNaN(w) || double.IsInfinity(w) || w < 50) {
                isInited = false;
                return;
              }

              isInited = true;
              foreach (var pair2 in imagesUrl) {
                var k2 = pair2.Key;
                var v2 = pair2.Value;
                if (k2 != k && v.Contains(v2)) {
                  var image2 = xml.FindName(k2) as Image;
                  if (image2 != null) {
                    var imageWidth = image2.Width;
                    if (double.IsNaN(imageWidth) || double.IsInfinity(imageWidth) || imageWidth <= 0)
                      imageWidth = image2.ActualWidth;
                    if (!double.IsNaN(imageWidth) && !double.IsInfinity(imageWidth) && imageWidth > 0)
                      w += imageWidth + 20;
                  }
                }
              }

              w += xml.PagePadding.Left + xml.PagePadding.Right + MarkdownRenderer.marginLeft;
              if (w > MarkdownRenderer.maxWidthMd) w = MarkdownRenderer.maxWidthMd;

              if (pw < w) pw = w;
              removes.Add(k);
            }

            foreach (var e in removes) {
              MarkdownRenderer.imagesLine.Remove(e);
              MarkdownRenderer.imagesUrl.Remove(e);
            }
          });

          if (isInited) {
            F.RunUI(() => {
              xml.PageWidth = pw;
              if (msgbox != null) {
                MsgBox.minWidth = Convert.ToInt32(pw + 10);
                F.RunUI(() => { msgbox.DisplayWindows(); });
                msgbox.rich.MinWidth = pw;
              }
              foreach (var pair in imagesUrl) {
                if (xml.FindName(pair.Key) is Image image &&
                    !string.Equals(Path.GetExtension(pair.Value), ".ico", StringComparison.OrdinalIgnoreCase)) {
                  MarkdownImageDimming.Bind(image, pair.Value);
                }
              }
            });
            break;
          }
        }
      };
    }


    /// <summary>让已打开的 Markdown 图片跟随实际主题，浅色时不分析亮度。</summary>
    internal static class MarkdownImageDimming {
      private static readonly DependencyProperty PathProperty = DependencyProperty.RegisterAttached(
        "ImagePath", typeof(string), typeof(MarkdownImageDimming));
      private static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "DimImage", typeof(bool), typeof(MarkdownImageDimming), new PropertyMetadata(false, OnThemeChanged));

      /// <summary>通过动态资源跟踪主题，避免静态事件持有已关闭的文档。</summary>
      internal static void Bind(Image image, string path) {
        image.SetValue(PathProperty, path);
        image.SetResourceReference(EnabledProperty, "MarkdownDimImages");
      }

      /// <summary>只在深色主题计算遮罩，回到 UI 线程后再次核对主题及图片来源。</summary>
      private static async void OnThemeChanged(DependencyObject target, DependencyPropertyChangedEventArgs args) {
        var image = (Image)target;
        if (!(bool)args.NewValue) {
          image.ClearValue(UIElement.OpacityMaskProperty);
          return;
        }

        var path = (string)image.GetValue(PathProperty);
        try {
          var light = await System.Threading.Tasks.Task.Run(() => {
            using (var src = CvInvoke.Imread(F.downloadImage(path))) {
              CvInvoke.CvtColor(src, src, ColorConversion.Rgb2Gray);
              return CvInvoke.Mean(src).V0;
            }
          });
          if (!(bool)image.GetValue(EnabledProperty) || (string)image.GetValue(PathProperty) != path) return;
          var alpha = light > 100 ? (byte)Math.Round(255 - (light - 100)) : (byte)255;
          image.OpacityMask = new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0));
        } catch (Exception e) {
          Log.Error(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "이미지 로드 실패:", ["en"] = "Image loading failed:", ["zh-CN"] = "图片加载错误:",
            ["zh-TW"] = "圖片載入失敗:", ["es"] = "Error al cargar la imagen:",
            ["ja"] = "画像の読み込みに失敗しました:", ["de"] = "Bild konnte nicht geladen werden:",
            ["fr"] = "Échec du chargement de l'image :"
          }) + $" `![]({path})`" + e.StackTrace);
        }
      }
    }

    /// <summary>
    /// 判断文本是否为 FlowDocument XML。
    /// </summary>
    /// <param name="text">待检查的文本</param>
    /// <returns>文本以 FlowDocument 根节点开头时返回 <visible langword="true"/></returns>
    public static bool IsXml(string text) {
      return text.StartsWith("<FlowDocument");
    }

    /// <summary>
    /// 获取当前窗口 DPI 相对于 96 DPI 的缩放比例。
    /// </summary>
    /// <returns>DPI 缩放比例</returns>
    static double getRatio() {
      var dpiForWindow = MainWindow.GetDpiForWindow(App.LastWindowHwnd);
      return dpiForWindow / 96.0;
    }


    /// <summary>
    /// 将输入文本转换为用于显示的 Markdown 内容。
    /// </summary>
    /// <param name="text">待转换的文本</param>
    /// <param name="isFromMsgbox">是否来自消息窗口</param>
    /// <returns>转换后的 Markdown 文本</returns>
    public static string toMarkdown(string text, bool isFromMsgbox = false) {
      var md = text;
      var rendered = text;
      List<string> marks = new List<string>(); // 卡在哪
      string current = null;
      var completed = new ManualResetEventSlim(false);
      var theard = new Thread(() => {
        try {
          rendered = MarkdownRenderer.toMarkdown(text, marks, ref current);
        } catch (Exception e) {
          Log.ErrorOnlyLog(e);
          Log.ErrorOnlyLog(text);
        } finally {
          try {
            completed.Set();
          } catch (ObjectDisposedException) {
          }
        }
      }) {
        IsBackground = true
      };

      theard.Start();
      var ok = completed.Wait(3000);
      completed.Dispose();
      if (!ok) {
        Log.ErrorOnlyLog("md 加载超时:\n" + marks.Join("\n") + "\n" + current);
        return md;
      }

      return rendered;
    }

    #endregion
  }
}
