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
    #region command content
    /// <summary>
    /// 判断当前前台程序是否为受支持的终端。
    /// </summary>
    /// <returns>当前程序是终端时返回 <visible langword="true"/></returns>
    public static bool isTerminal() {
      var process = WindowApi.GetProcessName(WindowApi.GetForegroundWindow());
      return process == "Xshell" || process == "wezterm-gui" || process == "cmd" || process == "Termius" ||
        string.Equals(process, "WindowsTerminal", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断当前前台程序是否为 WezTerm。
    /// </summary>
    /// <returns>当前程序是 WezTerm 时返回 <visible langword="true"/></returns>
    public static bool isWezterm() {
      return WindowApi.GetProcessName(WindowApi.GetForegroundWindow()) == "wezterm-gui";
    }

    /// <summary>
    /// 判断当前前台程序是否为命令提示符。
    /// </summary>
    /// <returns>当前程序是 cmd 时返回 <visible langword="true"/></returns>
    // Classic console process only. A Windows Terminal HWND does not identify its active shell.
    public static bool isCmd() {
      return WindowApi.GetProcessName(WindowApi.GetForegroundWindow()) == "cmd";
    }

    /// <summary>
    /// 判断当前前台程序是否为 Windows Terminal。
    /// </summary>
    /// <returns>当前程序是 Windows Terminal 时返回 <visible langword="true"/></returns>
    public static bool isWindowsTerminal() {
      return string.Equals(WindowApi.GetProcessName(WindowApi.GetForegroundWindow()),
        "WindowsTerminal", StringComparison.OrdinalIgnoreCase);
    }


    /// <summary>
    /// 判断当前前台程序是否为 Xshell。
    /// </summary>
    /// <returns>当前程序是 Xshell 时返回 <visible langword="true"/></returns>
    public static bool isXshell() {
      return WindowApi.GetProcessName(WindowApi.GetForegroundWindow()) == "Xshell";
    }

    /// <summary>
    /// 启动后台线程读取命令进程的标准输出。
    /// </summary>
    /// <param name="proc">要读取输出的进程</param>
    /// <param name="outPutStream">用于累积输出的字符串缓冲区</param>
    /// <returns>已启动的输出读取线程</returns>
    public static Thread GetOutputFromCmd(Process proc, StringBuilder outPutStream) {
      var thread = new Thread(() => {
        var lineIndex = 0;
        var isClosed = false;
        var bracketsCount = 0; // 小括号嵌套层数
        var t = DateTime.Now;
        while (!isClosed) {
          if (DateTime.Now.Subtract(t).TotalMilliseconds > 3000) break;

          var line = proc.StandardOutput.ReadLineAsync().Result;
          if (line == null) {
            Thread.Sleep(20);
            continue;
          }

          Thread.Sleep(100);

          //过滤掉命令行 版本信息
          if (lineIndex++ < 2) {
            continue;
          }

          // 如: d:\>
          var isInputCmdInfo = line.Contains(">") &&
                               Directory.Exists(line.Split('>')[0]);


          if (isInputCmdInfo) {
            if (line.EndsWith(">exit")) {
              isClosed = true;
            }
          }


          var frontBracketsCount = Regex.Matches(line, "\\(").Count;
          bracketsCount += frontBracketsCount;

          var backBracketsCount = Regex.Matches(line, "\\)").Count;
          bracketsCount -= backBracketsCount;
          bracketsCount = bracketsCount < 0 ? 0 : bracketsCount; // 嵌套数不能为负


          if (!string.IsNullOrEmpty(line) &&
              !isInputCmdInfo &&
              bracketsCount == 0 &&
              backBracketsCount == frontBracketsCount) {
            outPutStream.Append(line + '\r');
          }


          // 内容太多
          if (outPutStream.Length > 60000) {
            outPutStream.Append("\r.\r.\r.\r");
            outPutStream.Append(I18n.TLong(new Dictionary<string, string> {
              ["ko"] = "[60,000자 초과]", ["en"] = "[Over 60,000 characters]", ["zh-CN"] = "[超出60000字]",
              ["zh-TW"] = "[超過 60000 字]", ["es"] = "[Más de 60.000 caracteres]",
              ["ja"] = "[60,000 文字を超過]", ["de"] = "[Mehr als 60.000 Zeichen]",
              ["fr"] = "[Plus de 60 000 caractères]"
            }));
            isClosed = true;
          }
        }
      });
      thread.Start();
      return thread;
    }

    const int maxALine = 90;

    /// <summary>
    /// 使用双空格分隔文本中的命令片段。
    /// </summary>
    /// <param name="name">待处理的文本</param>
    /// <returns>分隔后的文本</returns>
    public static string sepWithDoubleSpaces(string name) {
      var sep = Regex.IsMatch(name, @"^[^\x00-\xff]") ? "\n　" : "\n  ";
      name = name.Trim();
      var name_ = name;
      if (name_.Contains(" - ") && name.Length > maxALine) {
        name_ = Regex.Replace(name_, @"(?<![↑↓\)\]]) {2,}(?![↑↓])", sep);
      }

      if (name_ != name) {
        name_ = Regex.Replace(name_, @"(?<!.* - .*) - ", sep);
      }

      if (name_ == name && MarkdownRenderer.getWidth(name) > maxALine) {
        name_ = Wrap(name, maxALine);
        name_ = Regex.Replace(name_, @"\r?\n *", sep);
      }

      return name_;
    }


    /// <summary>
    /// 按最大行宽对文本进行换行。
    /// </summary>
    /// <param name="text">待换行的文本</param>
    /// <param name="maxLen">每行允许的最大长度</param>
    /// <returns>换行后的文本</returns>
    public static string Wrap(string text, int maxLen = maxALine) {
      if (text.Length <= maxLen) return text;

      var lines = Regex.Split(text, @"\r?\n");
      List<string> ls = new List<string>();
      StringBuilder sbBeforeSep = new StringBuilder();
      StringBuilder sb = new StringBuilder();
      double w = 0;
      foreach (var v in lines) {
        foreach (var e in v) {
          var c = e.ToString();
          if (Regex.IsMatch(c, @"(\s|\p{P})")) {
            sbBeforeSep.Append(sb);
            sb.Clear();
            sbBeforeSep.Append(e);
          } else {
            sb.Append(e);
          }

          if (MarkdownRenderer.isWideChar(e)) {
            w += MarkdownRenderer.widthDouble;
          } else {
            w++;
          }

          if (w > maxLen) {
            w = 0;
            if (sbBeforeSep.Length > 0) {
              ls.Add(sbBeforeSep.ToString().Trim());
              sbBeforeSep.Clear();
              sbBeforeSep.Append(sb);
              sb.Clear();
            } else {
              ls.Add(sb.ToString().Trim());
              sb.Clear();
            }
          }
        }


        if (w > 0) {
          ls.Add((sbBeforeSep + sb.ToString()).Trim());
        }
      }

      return ls.Join("\n");
    }

    /// <summary>
    /// 规范化命令名称并补充便于搜索的文本形式。
    /// </summary>
    /// <param name="name">原始命令名称</param>
    /// <returns>处理后的命令名称</returns>
    public static string handCmdName(string name) {
      return FastBroker.CoreClient.NormalizeCommandName(name, Settings.Locale);
    }


    /// <summary>
    /// 解析内容中的图片标记并更新图片映射。
    /// </summary>
    /// <param name="content">包含图片标记的内容</param>
    /// <param name="images">可选的图片名称与内容映射</param>
    /// <param name="imagePaths">可选的图片名称与本地路径映射</param>
    /// <returns>处理后的内容</returns>
    public static string handleImage(string content, Dictionary<string, string> images = null,
      Dictionary<string, string> imagePaths = null) {
      int i = 0;
      if (!string.IsNullOrEmpty(content) && content.Contains("\uffff{")) {
        var strings = content.Split(new[] { '\uffff' }, 2);
        if (strings.Length != 2) return content;
        content = strings[0];
        var regex = new Regex(@"<Image (?=(?<prop>.*?>)).+?</Image>");
        var match = regex.Match(content);
        var offset = 0;
        while (match.Success) {
          var prop = match.Groups["prop"].Value;
          if (!Regex.IsMatch(prop, @"\bName=")) {
            var name = "__image" + MarkdownRenderer.idEl++;
            MarkdownRenderer.imagesTime[name] = DateTime.Now;

            var to = Regex.Replace(match.Value, @"^<Image ", $"<Image Name=\"{name}\" ");
            var url = Regex.Match(match.Value, @"(?<= UriSource="").*?(?="")").Value;
            if (!string.IsNullOrWhiteSpace(url) && TryGetTempFilePath(url, out var imagePath)) {
              MarkdownRenderer.imagesUrl[name] = imagePath;
              MarkdownRenderer.imagesLine[name] = to;
            } else if (!string.IsNullOrWhiteSpace(url)) {
              Log.ErrorOnlyLog("图片路径超出临时目录: " + url);
            }

            content = MarkdownRenderer.replaceFirst(content, match.Value, to, match.Index + offset);
            offset += to.Length - match.Value.Length;
          }

          match = match.NextMatch();
        }

        var dict = Json.ToDict(strings[1]);
        if (dict == null) return content;
        foreach (var k in dict.Keys) {
          if (!TryGetTempFilePath(k, out var filePath)) {
            Log.ErrorOnlyLog("图片路径超出临时目录: " + k);
            continue;
          }

          if (images != null) {
            images[k] = dict[k].ToString();
          }

          if (imagePaths != null) {
            imagePaths[filePath] = k;
          }

          content = content.ReplaceFirst(k, filePath);

          if (!File.Exists(filePath)) {
            Interlocked.Increment(ref i);
            try {
              PublishRequest.of("saveImage",
                new Dictionary<string, object> { { filePath, dict[k].ToString() } }.ToJson(),
                r => {
                  try {
                    foreach (var dpi in MainWindow.dpis) {
                      using (var inputStream = File.OpenRead(filePath))
                      using (var originalBitmap = SKBitmap.Decode(inputStream)) {
                        if (dpi == 96) continue;
                        if (originalBitmap == null || originalBitmap.Width <= 0 || originalBitmap.Height <= 0 ||
                            originalBitmap.Width > 16_384 || originalBitmap.Height > 16_384) {
                          Log.ErrorOnlyLog("图片尺寸无效或过大: " + filePath);
                          break;
                        }

                        int newWidth = (int)Math.Round((originalBitmap.Width / 96.0) * dpi);
                        int newHeight = (int)Math.Round((originalBitmap.Height / 96.0) * dpi);
                        if (newWidth <= 0 || newHeight <= 0 || newWidth > 16_384 || newHeight > 16_384) {
                          Log.ErrorOnlyLog("缩放后图片尺寸无效或过大: " + filePath);
                          break;
                        }

                        using (var newBitmap = new SKBitmap(newWidth, newHeight)) {
                          using (var canvas = new SKCanvas(newBitmap)) {
                            using (var paint = new SKPaint())
                            using (var image = SkiaSharp.SKImage.FromBitmap(originalBitmap)) {
                              canvas.DrawImage(image,
                                SKRect.Create(0, 0, originalBitmap.Width, originalBitmap.Height),
                                SKRect.Create(0, 0, newWidth, newHeight),
                                new SKSamplingOptions(SKCubicResampler.Mitchell),
                                paint);
                            }
                          }

                          var outputImagePath = Regex.Replace(filePath, @"\.([a-zA-Z$_][a-zA-Z$0-9_]*)$", $"_{dpi}.$1");
                          using (var outputStream = new FileStream(outputImagePath, FileMode.Create, FileAccess.Write,
                                   FileShare.None)) {
                            SKEncodedImageFormat format = GetImageFormat(outputImagePath);
                            newBitmap.Encode(outputStream, format, 100);
                          }
                        }
                      }
                    }
                  } catch (Exception e) {
                    Log.ErrorOnlyLog("图片处理失败: " + filePath + "\n" + e.Message);
                  } finally {
                    Interlocked.Decrement(ref i);
                  }
                });
            } catch (Exception e) {
              Interlocked.Decrement(ref i);
              Log.ErrorOnlyLog("保存图片请求失败: " + filePath + "\n" + e.Message);
            }
          }
        }
      }

      DateTime t_ = DateTime.Now;
      while (Volatile.Read(ref i) > 0) {
        if (DateTime.Now.Subtract(t_).TotalMilliseconds > 5_000) break;
        Thread.Sleep(10);
      }

      return content;
    }

    /// <summary>
    /// 将相对路径解析为临时目录内的安全文件路径。
    /// </summary>
    /// <param name="relativePath">相对于临时目录的路径</param>
    /// <param name="filePath">解析成功后的完整路径</param>
    /// <returns>路径有效且位于临时目录内时返回 <visible langword="true"/></returns>
    static bool TryGetTempFilePath(string relativePath, out string filePath) {
      filePath = null;
      if (string.IsNullOrWhiteSpace(relativePath)) return false;

      try {
        var tempDirectory = Path.GetFullPath(App.tempDir);
        var candidate = Path.GetFullPath(Path.Combine(tempDirectory, relativePath.TrimStart('/', '\\')));
        if (!IsPathWithinDirectory(candidate, tempDirectory)) return false;
        filePath = candidate;
        return true;
      } catch (Exception) {
        return false;
      }
    }

    /// <summary>
    /// 根据文件路径获取 SkiaSharp 编码格式。
    /// </summary>
    /// <param name="filePath">图片文件路径</param>
    /// <returns>与扩展名对应的图片编码格式</returns>
    public static SKEncodedImageFormat GetImageFormat(string filePath) {
      string extension = Path.GetExtension(filePath ?? string.Empty).ToLowerInvariant();
      switch (extension) {
        case ".jpg":
        case ".jpeg":
          return SKEncodedImageFormat.Jpeg;
        case ".png":
          return SKEncodedImageFormat.Png;
        case ".gif":
          return SKEncodedImageFormat.Gif;
        case ".bmp":
          return SKEncodedImageFormat.Bmp;
        case ".webp":
          return SKEncodedImageFormat.Webp;
        default:
          Console.WriteLine($"警告: 未知文件扩展名 '{extension}'，将保存为 PNG 格式。");
          return SKEncodedImageFormat.Png;
      }
    }
    #endregion
  }
}
