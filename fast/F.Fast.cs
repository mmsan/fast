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
    #region fast

    public static string dataDir = App.binDirectory + "\\data\\";
    public static DateTime timeOpenShiftCmd = DateTime.MinValue;
    public static DateTime timePauseInput = DateTime.MinValue;
    public static string dotForIn = "∙";

    // public static string types = "";
    public static bool isInputting = false;
    public static bool isDebug = false;
    public static DateTime autoMoveTime = DateTime.MinValue;
    public static DateTime autoPressTime = DateTime.MinValue;
    public static bool isClicking = false;
    public static DateTime manualPressTime = DateTime.MinValue;
    public static Point movePoint = new Point(-8888, -8888);
    public static Point movePointAuto = new Point(-8888, -8888);
    public static Dictionary<string, List<string>> synonym = new Dictionary<string, List<string>>();



    /// <summary>异步恢复剪贴板中的手动复制内容</summary>
    public static void rebackClipboard() {
      Debounce(150, () => {
        ClipThread(() => {
          if (isInputting || App.mainWindow.isCtrlVing || App.mainWindow.isCtrlCing) {
            rebackClipboard();
            return;
          }


          ManualClipboard.Restore();
          MainWindow.getClipText();
        });
      });
    }

    /// <summary>Restores after a temporary paste without overwriting a later user copy or paste.</summary>
    internal static void RebackClipboardIfSequence(uint expectedSequence) {
      if (expectedSequence == 0) return;
      Debounce(150, () => {
        ClipThread(() => {
          if (ManualClipboard.SequenceNumber != expectedSequence) return;
          if (isInputting || App.mainWindow.isCtrlVing || App.mainWindow.isCtrlCing) {
            RebackClipboardIfSequence(expectedSequence);
            return;
          }
          if (ManualClipboard.RestoreIfSequence(expectedSequence)) MainWindow.getClipText();
        });
      });
    }


    public static string voice = "";

    /// <summary>设置默认播放的声音文件路径</summary>
    /// <param name="filePath">声音文件路径</param>
    public static void setVoice(string filePath) {
      voice = filePath;
    }


    /// <summary>获取指定虚拟键的当前状态</summary>
    /// <param name="vKey">虚拟键代码</param>
    /// <returns>键状态标志</returns>
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    /// <summary>向系统发送键盘事件</summary>
    /// <param name="bVk">虚拟键代码</param>
    /// <param name="bScan">硬件扫描码</param>
    /// <param name="dwFlags">事件标志</param>
    /// <param name="dwExtraInfo">附加信息</param>
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, int dwFlags, int dwExtraInfo);

    /// <summary>向系统发送鼠标事件</summary>
    /// <param name="dwFlags">事件标志</param>
    /// <param name="dx">鼠标横向坐标或移动量</param>
    /// <param name="dy">鼠标纵向坐标或移动量</param>
    /// <param name="dwData">附加鼠标数据</param>
    /// <param name="dwExtraInfo">附加信息</param>
    [DllImport("user32.dll")]
    private static extern void mouse_event(int dwFlags, int dx, int dy, int dwData, int dwExtraInfo);

    const int KEYEVENTF_KEYUP = 0x0002;

    const int MOUSEEVENTF_LEFTUP = 0x0004;
    const int MOUSEEVENTF_RIGHTUP = 0x0010;
    const int MOUSEEVENTF_MIDDLEUP = 0x0040;

    /// <summary>判断指定按键当前是否处于按下状态</summary>
    /// <param name="key">虚拟键代码</param>
    /// <returns>按下时返回 true，否则返回 false</returns>
    public static bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    /// <summary>释放常用键盘和鼠标按键，清理残留输入状态</summary>
    public static void releaseAll() {
      // 常用键范围
      int[] keys = new int[] {
        // A-Z
        0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A,
        0x4B, 0x4C, 0x4D, 0x4E, 0x4F, 0x50, 0x51, 0x52, 0x53, 0x54,
        0x55, 0x56, 0x57, 0x58, 0x59, 0x5A,

        // 0-9
        0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39,

        // 功能键
        0x70, 0x71, 0x72, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x7B,

        // 控制键
        0x10, // Shift
        0x11, // Ctrl
        0x12, // Alt
        0x1B, // Esc
        0x20, // Space
        0x0D, // Enter
        0x08, // Backspace
        0x09, // Tab

        // 方向键
        0x25, 0x26, 0x27, 0x28,

        // Win
        0x5B, 0x5C
      };

      foreach (var key in keys) {
        if (IsDown(key)) {
          keybd_event((byte)key, 0, KEYEVENTF_KEYUP, 0);
        }
      }

      // 鼠标键
      if (IsDown(0x01)) mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, 0);
      if (IsDown(0x02)) mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, 0);
      if (IsDown(0x04)) mouse_event(MOUSEEVENTF_MIDDLEUP, 0, 0, 0, 0);
    }


    /// <summary>创建一个数据库客户端实例</summary>
    /// <returns>新建的数据库客户端</returns>
    public static DbStoreClient GetDbClient() {
      return new DbStoreClient();
    }

    /// <summary>向主窗口写入一条状态消息</summary>
    /// <param name="msg">消息内容</param>
    /// <param name="isError">是否按错误消息显示，默认是</param>
    static void msg(string msg, bool isError = true) {
      App.mainWindow.showToast(msg, isError);
    }

    /// <summary>播放指定声音文件，未指定时使用默认声音文件</summary>
    /// <param name="filePath">声音文件路径，可选</param>
    public static void playVoice(string filePath = null) {
      filePath = filePath ?? voice;
      if (filePath == null) {
        msg(I18n.T("No sound file specified"));
        return;
      }

      if (!File.Exists(filePath)) {
        msg(I18n.T("Sound file not found:") + " " + filePath);
        return;
      }

      SoundPlayer msgSound = new SoundPlayer(filePath);
      msgSound.Play();
    }

    /// <summary>解析并格式化文档中的命令标记</summary>
    /// <param name="input">待处理的文档文本</param>
    /// <param name="sep">命令分隔符，默认是点号</param>
    /// <returns>格式化后的文档文本</returns>
    public static string handleDoc(string input, string sep = ".") {
      var doc = Regex.Replace(input, @"^\s*/{2,}\s*", "");
      var doc_ = doc;
      doc = Regex.Replace(doc, @"\.\.\.", "__dotdotdot__");
      bool has3 = doc_ != doc;

      var regex = new Regex(
        $@"[\[`]?(?<arg>.*?)?(?<cmd>{Regex.Escape(sep)}{Regex.Escape(sep)}?[^\[\].]*?)[\]`](?<other>.*)? ?➞ ?");
      var match = regex.Match(doc);
      while (match.Success) {
        var cmdStr = match.Groups["cmd"].Value;

        cmdStr = Regex.Replace(cmdStr, @"^[\[`]", "");

        var arg = match.Groups["arg"].Value;
        var other = match.Groups["other"].Value;
        var i = match.Index;
        arg = Regex.Replace(arg, @"(?<=\s*)`$", "");
        var spaceTip = "";
        if (cmdStr.EndsWith("   ")) {
          spaceTip = "[//³//](" + I18n.T("Ends with 3 spaces") + ")";
        } else if (cmdStr.EndsWith("  ")) {
          spaceTip = "[//²//](" + I18n.T("Ends with 2 spaces") + ")";
        } else if (cmdStr.EndsWith(" ")) {
          spaceTip = "[//¹//](" + I18n.T("Ends with 1 space") + ")";
        }


        doc = doc.Sub(0, i) + doc.Substring(i).Replace(match.Value, $"{arg}`{cmdStr}`{spaceTip}{other} //➞// ");

        break;
      }


      if (!doc.Contains("` //➞")) {
        doc = Regex.Replace(doc, $@"\[?(?<cmd>{Regex.Escape(sep)}{Regex.Escape(sep)}?[^\]`]*?) ?➞ ?",
          "`${cmd}` //➞// ");
      }

      doc = Regex.Replace(doc, @"[ 　]+//➞", " //➞");

      if (has3) {
        doc = Regex.Replace(doc, @"__dotdotdot__", "...");
      }

      return doc;
    }

    public static DateTime notAutoPressTime = DateTime.MinValue;

    /// <summary>判断当前是否处于自动输入状态</summary>
    /// <returns>处于自动输入状态时返回 true</returns>
    public static bool isAutoInputting() {
      if (DateTime.Now.Subtract(notAutoPressTime).TotalMilliseconds < 50) return false;
      return DateTime.Now.Subtract(autoPressTime).TotalMilliseconds < 100;
    }

    static readonly ConcurrentDictionary<string, string[]> langs = new ConcurrentDictionary<string, string[]>();

    /// <summary>判断两个命令是否属于相同或兼容的语言</summary>
    /// <param name="a">第一个命令</param>
    /// <param name="b">第二个命令</param>
    /// <returns>语言相同或兼容时返回 true</returns>
    public static bool isSameLang(CmdBean a, CmdBean b) {
      if (a == null || b == null) return false;
      if (a.Lang == b.Lang) return true;
      if (a.Lang == null || b.Lang == null) return true;
      var aa = langs.GetOrAdd(a.Lang, value => value.Split('|'));
      var bb = langs.GetOrAdd(b.Lang, value => value.Split('|'));

      return aa.Any(v => bb.Contains(v));
    }


    public const string csRegexp = @"(Microsoft Visual Studio|\.cs\b(?!\.))";
    public const string pyRegexp = @"\.(py|ipynb)(\.vm)?\b(?!\.)";
    public const string rustRegexp = @"\.(rs)\b(?!\.)";

    public static Dictionary<string, string> regexpMap = new Dictionary<string, string> {
      { "js", @"\.(js|mjs|cjs|vue|wpy|html|ts|jsx|tsx)\b(?!\.)" },
      { "java", @"\.(java)\b(?!\.)" },
      { "go", @"\.(go)\b(?!\.)" },
      { "py", pyRegexp },
      { "python", pyRegexp },
      { "c#", csRegexp },
      { "cs", csRegexp },
      { "rs", rustRegexp },
      { "c", @"\.(c|h|cpp)\b(?!\.)" },
      { "md", @"\.(md)\b(?!\.)" },
    };

    public const string ImageStreamStarts = "fastMS";

    public static bool isWorkPc = false; // 工作台式机
    public static bool isOpenIdeaFast = false;
    private static IntPtr ideaFastHwnd_ = IntPtr.Zero;
    private static IntPtr vsCodeFastHwnd_ = IntPtr.Zero;

    /// <summary>
    /// 命令名字
    /// </summary>
    public static IntPtr ideaFastHwnd {
      get => ideaFastHwnd_;
      set {
        if (ideaFastHwnd_ != value) {
          ideaFastHwnd_ = value;
          DB.Set(Channels.ideaFastHwnd, value.ToString(),
            TimeSpan.FromHours(24 - DateTime.Now.Hour));
        }
      }
    }

    public static IntPtr vsCodeFastHwnd {
      get => vsCodeFastHwnd_;
      set {
        if (vsCodeFastHwnd_ != value) {
          vsCodeFastHwnd_ = value;
          DB.Set(Channels.vsCodeFastHwnd, value.ToString(),
            TimeSpan.FromHours(24 - DateTime.Now.Hour));
        }
      }
    }

    public static bool isOpenIdeaPyfast = false;

    public static string types =
      "i8 i16 i32 i64 f32 f64 int8 int16 int32 int64 float32 float64 int long float double u8 u16 u32 u64 uint8 uint16 uint32 uint64 byte bool char string str object obj datetime time date";

    public static HashSet<string> WordsWithNum = new HashSet<string> {
      "md5",
      "mp3",
      "esp32",
      "n1",
      "n2",
      "n3",
      "d2",
    };


    static DateTime timeLastShow = DateTime.MinValue;
    static DateTime timeLastMergeShow = DateTime.MinValue;
    static DateTime timeShowLast = DateTime.MinValue;
    static bool isFrequent = false;
    static DateTime timeFrequent = DateTime.MinValue;
    static string titleLast = null;
    static string coutTextLast = "";
    static string msgLastAlone = null;
    static string tagLast = null;
    static string logIdLast = null;
    static bool isErrorLast = false;
    static bool isFirstMsgGroup = false;
    static int countFrequent = 0;
    static object showLock = new object();

    /// <summary>显示一条消息，并按时间和标签合并重复消息</summary>
    /// <param name="title">消息标题</param>
    /// <param name="msg">消息正文</param>
    /// <param name="isAutoClose">是否自动关闭，默认是</param>
    /// <param name="tag">消息标签，可选</param>
    /// <param name="isError">是否按错误消息显示，默认否</param>
    /// <param name="isMustShow">是否强制显示，默认否</param>
    /// <returns>显示消息的窗口实例</returns>
    public static Window Show(string title, string msg, bool isAutoClose = true, string tag = null,
      bool isError = false, bool isMustShow = false) {
      var timeShow = DateTime.Now;


      timeShowLast = timeShow;
      lock (showLock) {
        return Show_(title, msg, timeShow, isAutoClose, tag, isError, isMustShow);
      }
    }

    /// <summary>显示带标签的红色提示，不写入日志</summary>
    internal static void Error(I18nText message, string tag) {
      Show("", I18n.Resolve(message.ToString()), tag: tag, isError: true);
    }

    /// <summary>显示短暂的确认提示框</summary>
    public static void showOk() {
      F.RunUI(() => {
        App.cancelBox.Hide();
        App.okBox.Show();
        F.Debounce(2000, () => { F.RunUI(() => { App.okBox.Hide(); }); });
      });
    }
    public static void showCancel() {
      F.RunUI(() => {
        App.okBox.Hide();
        App.cancelBox.Show();
        F.Debounce(2000, () => { F.RunUI(() => { App.cancelBox.Hide(); }); });
      });
    }

    /// <summary>移除文本中的来源文件标记</summary>
    /// <param name="text">待处理的文本</param>
    /// <param name="fromFile">输出提取到的来源文件信息</param>
    /// <returns>移除来源标记后的文本</returns>
    public static string RemoveFromFileTag(string text, out string fromFile) {
      // 移除文本中的来源文件标记
      fromFile = null;
      var offset = 0;
      var regex = new Regex(@"(\n *)?__from__.*\.[A-Za-z0-9]+(?:\?(?:v|entry)=[^:\s_]+)?(:\d+(:\d+)?)?__ *(\r?\n|$)");
      var match = regex.Match(text);
      while (match.Success) {
        fromFile = match.Value;
        fromFile = fromFile.Trim();
        fromFile = fromFile.Sub(8, fromFile.Length - 2);
        var from = match.Value;
        var to = "";
        var index = match.Index + offset;
        text = text.Sub(0, index) + text.Substring(index).ReplaceFirst(from, to);
        offset += to.Length - from.Length;

        match = match.NextMatch();
      }

      return text;
    }

    /// <summary>Drop trailing blank lines while preserving whitespace on the last content line.</summary>
    internal static string TrimMessageEnd(string text) {
      int end = text.Length;
      for (int i = end - 1; i >= 0 && char.IsWhiteSpace(text[i]); i--) {
        if (text[i] == '\r' || text[i] == '\n') end = i;
      }
      return text.Substring(0, end);
    }

    /// <summary>按指定时间和显示选项创建或更新消息窗口</summary>
    /// <param name="title">消息标题</param>
    /// <param name="msg">消息正文</param>
    /// <param name="timeShow">消息产生时间</param>
    /// <param name="isAutoClose">是否自动关闭，默认是</param>
    /// <param name="tag">消息标签，可选</param>
    /// <param name="isError">是否按错误消息显示，默认否</param>
    /// <param name="isMustShow">是否强制显示，默认否</param>
    /// <returns>显示消息的窗口实例，必要时可为空</returns>
    public static Window Show_(string title, string msg, DateTime timeShow, bool isAutoClose = true, string tag = null,
      bool isError = false, bool isMustShow = false) {
      if (MsgBox.allMsgBoxes.Count > 100) {
        F.RunUI(() => { MsgBox.allMsgBoxes[99].Close(); });
      }

      msg = TrimMessageEnd(RemoveFromFileTag(msg, out string fromFile));
      string whitespaceMarker = null;


      if (Regex.IsMatch(msg, @"\s$")) {
        if (!Regex.IsMatch(msg, @"^.+\s+清单") &&
            !Regex.IsMatch(msg, @"(\r?\n|^\s*\d+\s*:)\s*\| $")) {
          whitespaceMarker = "[//'//](" + I18n.T("Tip: trailing whitespace") + ")";
          msg += whitespaceMarker;
        }
      }

      var matchCollection = Regex.Matches(msg, @"^\s*\d+\s*:\|.*(\r?\n *\| )?");
      var logId = matchCollection.Count == 0 ? "" : matchCollection[0].Value;
      var isLog = logId.IsNotEmpty();
      msg = clip(msg);
      var trailingWhitespaceTip = whitespaceMarker != null && msg.EndsWith(whitespaceMarker, StringComparison.Ordinal);
      var hashMsg = GetMD5HashFromString(msg);
      if (tag.IsNotEmpty()) {
        var pendingBox = MsgBox.allMsgBoxesWillShow.FirstOrDefault(v =>
          !MsgBox.allMsgBoxes.Contains(v) && v.tag == tag);
        if (pendingBox != null) {
          pendingBox.SetMsg(title, msg, isAutoClose, isLog, true, trailingWhitespaceTip);
          return pendingBox;
        }

        if (F.size(MsgBox.allMsgBoxes) > 0) {
          var lastBox = MsgBox.allMsgBoxes.First();
          if (lastBox.tag == tag) {
            lastBox.SetMsg(title, msg, isAutoClose, isLog, true, trailingWhitespaceTip);
            return lastBox;
          }
        }

        foreach (var msgBox in MsgBox.allMsgBoxes) {
          if (msgBox.tag == tag) {
            if (tag.EndsWith("-bg")) {
              msgBox.SetMsg(title, msg, isAutoClose, isLog, true, trailingWhitespaceTip);
              return msgBox;
            }

            msgBox.Close();
            break;
          }
        }

        var msgbox = new MsgBox();
        msgbox.fromFile = fromFile;
        msgbox.tag = tag;
        msgbox.IsError = isError;
        msgbox.SetMsg(title, msg, isAutoClose, isLog, trailingWhitespaceTip: trailingWhitespaceTip);
        msgbox.hashMsg = hashMsg;
        F.RunUIAsync(() => {
          msgbox.Show();
        });

        return msgbox;
      }

      MsgBox last = null;

      if (MsgBox.allMsgBoxesWillShow.Count > 0) {
        last = MsgBox.allMsgBoxesWillShow[0];
        if ((tag == null || tag.Trim().IsEmpty()) &&
            last.hashMsg == hashMsg) {
          F.RunUIAsync(() => {
            last.Show();
            try {
              if (last.CountText.Text.IsNullOrEmpty()) {
                last.CountText.Text = "2";
                last.CountText.Visibility = Visibility.Hidden;
                last.CountText.Visibility = Visibility.Visible;
              } else {
                last.CountText.Text = int.Parse(last.CountText.Text) + 1 + "";
                last.CountText.Visibility = Visibility.Hidden;
                last.CountText.Visibility = Visibility.Visible;
              }
            } catch (Exception) {
              // ignored
            }

            last.showTime = DateTime.Now;
          });

          return last;
        }
      }

      if (!isMustShow) {
        var age = DateTime.Now.Subtract(timeLastShow).TotalMilliseconds;
        var isTooFast = MsgBox.allMsgBoxes.Count > 80 && age < 380;
        if (isTooFast) {
          if (!isFrequent && countFrequent > 10) {
            isFrequent = true;

            Show(null, I18n.TLong(new Dictionary<string, string> {
              ["ko"] = "메시지가 너무 빠르게 도착하여 표시를 일시 중지했습니다. 메시지를 닫거나 잠시 기다리면 다시 표시됩니다.", ["en"] = "Messages paused because they arrived too quickly. Close a message or wait briefly to resume.",
              ["zh-CN"] = "消息过于频繁, 已暂停(关闭消息|暂停一会儿 ➞ 恢复)",
              ["zh-TW"] = "訊息過於頻繁, 已暫停(關閉訊息或稍候即可恢復)",
              ["es"] = "Mensajes pausados por llegar demasiado rápido. Cierre uno o espere un momento para reanudar.",
              ["ja"] = "メッセージが頻繁なため一時停止しました。閉じるか、しばらく待つと再開します。",
              ["de"] = "Nachrichten wegen zu schneller Folge pausiert. Zum Fortsetzen eine schließen oder kurz warten.",
              ["fr"] = "Messages suspendus car trop fréquents. Fermez un message ou patientez pour reprendre."
            }), true, "frequent", true, true);
          }

          if (DateTime.Now.Subtract(timeFrequent).TotalMilliseconds < 380) {
            countFrequent++;
          }

          timeFrequent = DateTime.Now;
          if (isFrequent) return null;
        }

        if (age > 380) {
          if (DateTime.Now.Subtract(timeFrequent).TotalMilliseconds > 1000) {
            isFrequent = false;
            countFrequent = 0;
          }
        }
      }


      timeLastShow = DateTime.Now;


      var t = timeShow;
      var hasSameLogTitle = !string.IsNullOrWhiteSpace(logId) &&
        last?.logId == logId;
      var hasSameTitle = !string.IsNullOrWhiteSpace(title) &&
        string.Equals(last?.title, title, StringComparison.Ordinal);
      if (!MsgBox.allMsgBoxes.Contains(last) &&
          (hasSameLogTitle || hasSameTitle) &&
          last.IsError == isError) {
        timeLastMergeShow = t;
        last.hashMsg = null;
        // 拼接
        if (F.size(last.msg) > 5000) {
          if (!last.msg.EndsWith("...//")) {
            last.msg += "\n---\n//...//";
          }

          if (isFrequent) return last;
          isFrequent = true;
        } else if (!string.IsNullOrWhiteSpace(logId)) {
          if (isFirstMsgGroup) {
            isFirstMsgGroup = false;
            if (last.msg != null) {
              last.msg = last.msg.ReplaceFirst(logId, "");
              last.msg = MarkdownRenderer.formatIndent(last.msg, out _);
              last.msg = logId + last.msg;
            }
          }

          var msg_ = msg;
          msg = msg.ReplaceFirst(logId, "");
          if (string.IsNullOrWhiteSpace(msg) || msg_ == msgLastAlone) {
            return ShowLastAndThisMsg(title, msg_, isAutoClose, tag, isError, logId, t, fromFile);
          }

          msgLastAlone = msg_;
          msg = MarkdownRenderer.formatIndent(msg, out _);

          last.msg += "\n---\n" + msg;
        } else {
          last.msg += "\n---\n" + msg;
        }

        last.countChildren++;

        F.Debounce(() => {
          last.SetMsg(title, last.msg, isAutoClose, isLog, true);
          Runner.aThread = () => {
            Thread.Sleep(200);
            if (t == timeLastMergeShow) {
              F.RunUIAsync(() => { last.Show(); });
            }
          };
        });
        return last;
      } else {
        return ShowLastAndThisMsg(title, msg, isAutoClose, tag, isError, logId, t, fromFile);
      }
    }

    /// <summary>将消息裁剪到允许的最大长度</summary>
    /// <param name="msg">待裁剪的消息</param>
    /// <returns>裁剪后的消息</returns>
    public static string clip(string msg) {
      int max = 30000;
      if (msg.Length > max + 20) {
        msg = msg.Sub(0, max) + $"...({msg.Length - max - 10})..." + msg.Substring(msg.Length - 10);
      }

      return msg;
    }

    public static bool isGoingToFile = false;

    /// <summary>请求编辑器打开指定文件位置</summary>
    /// <param name="url">文件路径或编辑器文件标识</param>
    public static void gotoFile(string url) {
      F.Debounce(() => {
        try {
          isGoingToFile = true;
          F.RunUI(() => { App.mainWindow.Hide(restorePreviousWindow: false); });
          ReleaseCtrl();


          var map = new Dictionary<string, string>();

          if (url.StartsWith("fast.")) {
            map["process"] = "devenv";
            map["file"] = url;
            map["title"] = "fast";
          } else if (Regex.IsMatch(url, @"\.cs(?::\d+(?::\d+)?)?$", RegexOptions.IgnoreCase)) {
            map["process"] = "devenv";
            map["file"] = url;
            map["title"] = "fast";
          } else {
            map["process"] = F.ideaProcess;
            map["file"] = url;
            map["title"] = $"^{Settings.GetNodeProjectName(url)} ";
          }

          PublishRequest.of("gotoFile", map.ToJson());

          Thread.Sleep(500);
        } catch (Exception e) {
          Log.ErrorOnlyLog(e);
        }

        isGoingToFile = false;
      });
    }

    /// <summary>创建消息窗口并处理与上一条消息的显示衔接</summary>
    /// <param name="title">消息标题</param>
    /// <param name="msg">消息正文</param>
    /// <param name="isAutoClose">是否自动关闭</param>
    /// <param name="tag">消息标签</param>
    /// <param name="isError">是否按错误消息显示</param>
    /// <param name="logId">日志标识</param>
    /// <param name="t">消息时间</param>
    /// <param name="fromFile">来源文件信息</param>
    /// <returns>新建的消息窗口</returns>
    private static Window ShowLastAndThisMsg(string title, string msg, bool isAutoClose, string tag, bool isError,
      string logId, DateTime t, string fromFile) {
      if (MsgBox.allMsgBoxesWillShow.Count > 0) {
        var last = MsgBox.allMsgBoxesWillShow[0];
        if (!last.IsVisible) {
          F.RunUI(() => { last.Show(); });
        }
      }


      titleLast = title;
      logIdLast = logId;
      isErrorLast = isError;
      tagLast = tag;
      msgLastAlone = msg;
      isFirstMsgGroup = true;
      DateTime t_ = DateTime.Now;

      var msgbox = new MsgBox {
        fromFile = fromFile
      };
      msgbox.SetMsg(titleLast, msg, isAutoClose, logIdLast.IsNotEmpty());
      msgbox.tag = tagLast;
      msgbox.logId = logId;
      msgbox.IsError = isErrorLast;
      F.RunUI(() => {
        msgbox.CountText.Text = coutTextLast;

        logIdLast = null;
        coutTextLast = "";


        Runner.aThread = () => {
          while (t == timeShowLast) {
            if (DateTime.Now.Subtract(t_).TotalMilliseconds > 200) break;
            Thread.Sleep(5);
          }

          if (MsgBox.allMsgBoxesWillShow.Contains(msgbox)) {
            F.RunUI(() => {
              if (MsgBox.allMsgBoxesWillShow.Contains(msgbox) &&
                  !msgbox.IsVisible) {
                msgbox.Show();
              }
            });
          }
        };
      });
      return msgbox;
    }


    /// <summary>关闭当前所有消息窗口</summary>
    public static void CloseAllMsgBox() {
      foreach (var msgBox in MsgBox.allMsgBoxes.ToList()) {
        msgBox.Close();
      }
    }


    static DateTime lastWinRunTime = DateTime.MinValue;


    /// <summary>在合适的线程执行回调，并等待其完成</summary>
    /// <param name="cb">待执行的字符串回调</param>
    /// <param name="arg">传给回调的参数</param>
    /// <returns>回调执行结果，超时或异常时返回 false</returns>
    public static bool WaitRun(Predicate<string> cb, string arg) {
      if (!Thread.CurrentThread.IsBackground) {
        return cb.Invoke(arg);
      }

      bool? ok = null;
      Runner.aThread = () => {
        try {
          ok = cb.Invoke(arg);
        } catch (Exception e) {
          ok = false;
          Log.Error(e);
        }
      };
      var startedAt = DateTime.Now;
      while (ok == null) {
        if (DateTime.Now.Subtract(startedAt).TotalSeconds > 60) {
          Log.ErrorOnlyLog("WaitRun timeout");
          return false;
        }

        Thread.Sleep(1);
      }

      return (bool)ok;
    }


    /// <summary>通过系统运行窗口执行命令</summary>
    /// <param name="cmd">待执行的命令文本</param>
    /// <returns>命令已提交时返回 true，否则返回 false</returns>
    public static bool WinRun(string cmd) {
      if (!WindowHelper.IsAdministrator()) {
        string shellTarget = Environment.ExpandEnvironmentVariables(cmd.Trim());
        if (shellTarget.Length >= 2 && shellTarget[0] == '"' && shellTarget[shellTarget.Length - 1] == '"') {
          shellTarget = shellTarget.Substring(1, shellTarget.Length - 2);
        }

        if (File.Exists(shellTarget) || Directory.Exists(shellTarget)) {
          try {
            if (Process.Start(new ProcessStartInfo {
              FileName = "explorer.exe",
              Arguments = "\"" + shellTarget + "\"",
              UseShellExecute = false
            }) != null) return true;
          } catch (Exception e) {
            Log.ErrorOnlyLog(e);
          }
        }

        try {
          if (cmd.TrimStart().StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
            cmd = "start \"\" " + cmd.Trim();
          bool keepsConsoleOpen = Regex.IsMatch(cmd, @"^\s*cmd(?:\.exe)?\s+/k(?:\s|$)", RegexOptions.IgnoreCase);
          using (var process = Process.Start(new ProcessStartInfo {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            Arguments = "/d /s /c \"" + cmd + "\"",
            CreateNoWindow = !keepsConsoleOpen,
            UseShellExecute = false
          })) {
            if (process != null && (!process.WaitForExit(200) || process.ExitCode == 0)) return true;
          }
        } catch (Exception e) {
          Log.ErrorOnlyLog(e);
        }
      }

      Keyboard.Press(Key.LWin);
      Keyboard.Press(Key.R);
      Keyboard.Release(Key.R);
      Keyboard.Release(Key.LWin);
      if (lastWinRunTime == DateTime.MinValue) {
        lastWinRunTime = DateTime.Now;
      }

      IntPtr hwnd = IntPtr.Zero;
      bool isShow = false;
      {
        DateTime t = DateTime.Now;

        while (true) {
          if (DateTime.Now.Subtract(t).TotalMilliseconds > 3_000) break;
          Thread.Sleep(20);
          hwnd = WindowApi.GetForegroundWindow();
          if (WindowApi.GetTitle(hwnd) == "运行") {
            isShow = true;
          }

          if (isShow) break;
        }
      }
      if (!isShow) return false;
      bool isPasted = false;
      {
        DateTime t_ = DateTime.Now;
        if (!ManualClipboard.HasValue && string.IsNullOrWhiteSpace(MainWindow.copyTextManual)) {
          MainWindow.setCopyTextManual(MainWindow.getClipText());
        }

        ClipThread(() => {
          MainWindow.LastClipTime = DateTime.MinValue;
          WindowApi.copy(cmd);
        });
        while (true) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 5_000) break;

          if (WindowApi.GetTitle(WindowApi.GetForegroundWindow()) != "运行") {
            rebackClipboard();
            return false;
          }

          {
            var tt = App.mainWindow.ctrlC(true);
            if (tt != cmd) {
              ClipThread(() => {
                MainWindow.LastClipTime = DateTime.MinValue;
                WindowApi.copy(cmd);
              });
            }
          }
          if (hwnd != WindowApi.GetForegroundWindow()) {
            WindowApi.SetForeground(hwnd);
          }
          
          InputKeys.Input(hwnd, "ctrl v");
          InputKeys.Input(hwnd, "ctrl a");

          var t = App.mainWindow.ctrlC(true);
          isPasted = t == cmd;
          if (isPasted) break;
        }

        rebackClipboard();
      }
      if (isShow && isPasted) {
        if (hwnd != WindowApi.GetForegroundWindow()) {
          WindowApi.SetForeground(hwnd);
        }

        Keyboard.Press(Key.Enter);
        Keyboard.Release(Key.Enter);

        if (Regex.IsMatch(cmd, @"^\s*code ", RegexOptions.IgnoreCase)) {
          Runner.aThread = () => {
            Thread.Sleep(10);
            IntPtr hwndCmd = IntPtr.Zero;
            DateTime t_ = DateTime.Now;
            while (true) {
              if (DateTime.Now.Subtract(t_).TotalMilliseconds > 2_000) break;
              Thread.Sleep(80);
              var h = WindowApi.GetForegroundWindow();
              var process = WindowApi.GetProcess(h);
              if (process.ProcessName == "cmd" && TaskThread.WindowInfos.ContainsKey(h)) {
                hwndCmd = h;
                break;
              }
            }

            if (hwndCmd != IntPtr.Zero) {
              Thread.Sleep(2000);
              WindowApi.CloseWindow(hwndCmd);
            }
          };
        }
      }

      // 确保
      {
        DateTime t = DateTime.Now;
        while (true) {
          if (DateTime.Now.Subtract(t).TotalMilliseconds > 1_000) break;
          Thread.Sleep(20);
          isShow = WindowApi.GetTitle(WindowApi.GetForegroundWindow()) == "运行";

          if (!isShow) break;
        }

        if (isShow) {
          if (DateTime.Now.Subtract(lastWinRunTime).TotalMilliseconds < 3000) {
            return WinRun(cmd);
          }

          return false;
        }
      }
      lastWinRunTime = DateTime.MinValue;

      return true;
    }


    /// <summary>比较两个命令对象的关键配置是否一致</summary>
    /// <param name="a">第一个命令</param>
    /// <param name="b">第二个命令</param>
    /// <returns>配置一致时返回 true</returns>
    public static bool isSameCmd(CmdBean a, CmdBean b) {
      return a.Name == b.Name &&
             a.argRegexp == b.argRegexp &&
             a.argRegexpNot == b.argRegexpNot &&
             a.argRegexpMust == b.argRegexpMust &&
             a.argRegexpMustNot == b.argRegexpMustNot &&
             a.titleRegexpNot == b.titleRegexpNot &&
             a.IsInAndJscmd == b.IsInAndJscmd &&
             a.OnlyForProcessName == b.OnlyForProcessName &&
             a.titleRegexp == b.titleRegexp &&
             a.Tip == b.Tip &&
             a.doc == b.doc &&
             a.Tips == b.Tips &&
             a.noArg == b.noArg;
    }


    /// <summary>为命令追加二级数字签名参数</summary>
    /// <param name="cmd">待修改的命令</param>
    public static void addD2(CmdBean cmd) {
      var add = " /d2";
      if (!cmd.Name.Contains(" - ")) add = " - /d2";
      cmd.Name += add;
    }

    /// <summary>为命令追加一级数字签名参数</summary>
    /// <param name="cmd">待修改的命令</param>
    public static void addD1(CmdBean cmd) {
      var add = " /d";
      if (!cmd.Name.Contains(" - ")) add = " - /d";
      cmd.Name += add;
    }

    /// <summary>根据主命令正文为主命令补充数字签名参数</summary>
    /// <param name="body">主命令正文缓冲区</param>
    /// <param name="cmd">待处理的主命令</param>
    /// <param name="hasD1Main">输出是否存在一级签名</param>
    /// <param name="hasD2Main">输出是否存在二级签名</param>
    public static void addDigitalSignToMain(StringBuilder body, CmdBean cmd, ref bool hasD1Main, ref bool hasD2Main) {
      if (body.Length > 0) {
        var (hasD1, hasD2) = autoAddDigitalSign(cmd, null, null, null, body.ToString());
        body.Clear();
        hasD1Main = hasD1;
        hasD2Main = hasD2;
      }
    }


    /// <summary>根据正文为同组子命令补充数字签名参数</summary>
    /// <param name="cmdsSameBody">同一正文下的子命令列表</param>
    /// <param name="body">命令正文缓冲区</param>
    /// <param name="hasD1Main">主命令是否存在一级签名</param>
    /// <param name="hasD2Main">主命令是否存在二级签名</param>
    public static void addDigitalSignToChildren(List<CmdBean> cmdsSameBody, StringBuilder body, bool hasD1Main,
      bool hasD2Main) {
      if (cmdsSameBody.Count > 0) {
        var bd = body.ToString();
        body.Clear();

        var hasD2SignBody = hasD1Main || HasD2SignBody(bd);
        var hasD1SignBody = hasD2Main || HasD1SignBody(bd);
        var hasDsSignBody = hasD2Main || HasDsSignBody(bd);

        foreach (var v in cmdsSameBody) {
          autoAddDigitalSign(v, hasD1SignBody, hasD2SignBody, hasDsSignBody);
        }
      }

      cmdsSameBody.Clear();
    }


    /// <summary>根据命令正文和已有标记自动补充数字签名参数</summary>
    /// <param name="cmd">待处理的命令</param>
    /// <param name="hasD1SignBody">正文是否包含一级签名，可选</param>
    /// <param name="hasD2SignBody">正文是否包含二级签名，可选</param>
    /// <param name="hasDsSignBody">正文是否包含通用签名，可选</param>
    /// <param name="input">用于检测签名的正文，可选</param>
    /// <returns>补充后是否包含一级和二级签名</returns>
    public static (bool hasD1, bool hasD2) autoAddDigitalSign(
      CmdBean cmd,
      bool? hasD1SignBody = null,
      bool? hasD2SignBody = null,
      bool? hasDsSignBody = null, string input = "") {
      var hasD1 = Regex.IsMatch(cmd.Name, @"\.?/d(\s|$)");
      var hasD2 = Regex.IsMatch(cmd.Name, @"\.?/d2(\s|$)");
      if (!hasD2) {
        if (hasD2SignBody == null) hasD2SignBody = HasD2SignBody(input);
        if ((bool)hasD2SignBody) {
          if (!hasD1) {
            hasD1 = true;
            addD1(cmd);
          }

          hasD2 = true;
          addD2(cmd);
        }
      }

      if (!hasD1) {
        if (hasD1SignBody == null) hasD1SignBody = HasD1SignBody(input);
        if ((bool)hasD1SignBody) {
          hasD1 = true;
          addD1(cmd);
        }
      }

      if (!hasD2) {
        if (hasDsSignBody == null) hasDsSignBody = HasDsSignBody(input);
        if ((bool)hasDsSignBody) {
          if (!hasD1) {
            addD1(cmd);
          }

          addD2(cmd);
        }
      }

      return (hasD1, hasD2);
    }

    /// <summary>检查文本是否包含带编号的通用数字签名</summary>
    /// <param name="input">待检查的文本</param>
    /// <returns>包含签名时返回 true</returns>
    public static bool HasDsSignBody(string input) {
      return Regex.IsMatch(input, @"\bf\.ds\d+\b");
    }

    /// <summary>检查文本是否包含一级数字签名</summary>
    /// <param name="input">待检查的文本</param>
    /// <returns>包含签名时返回 true</returns>
    public static bool HasD1SignBody(string input) {
      return Regex.IsMatch(input, @"\bf\.d(Str)?\b");
    }

    /// <summary>检查文本是否包含二级数字签名</summary>
    /// <param name="input">待检查的文本</param>
    /// <returns>包含签名时返回 true</returns>
    public static bool HasD2SignBody(string input) {
      return Regex.IsMatch(input, @"\bf\.d2(Str)?\b");
    }

    #endregion
  }
}
