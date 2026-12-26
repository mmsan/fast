using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using Emgu.CV;
using Emgu.CV.CvEnum;
using fast.cmds;
using fast.loader;
using fast.sys;
using fast.@on;
using JiebaNet.Segmenter.Common;
using Microsoft.Win32;
using ServiceStack.Common;
using static fast.utils.WindowHelper;
using Application = System.Windows.Forms.Application;
using Brushes = System.Windows.Media.Brushes;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using DataFormats = System.Windows.DataFormats;
using Keyboard = fast.utils.Keyboard;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using TextBox = System.Windows.Controls.TextBox;
using ServiceStack.Text;
using Cmd = fast.utils.Cmd;
using Control = System.Windows.Forms.Control;
using InputKeys = fast.utils.InputKeys;
using Json = fast.utils.Json;
using Mouse = fast.utils.Mouse;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using PrimaryScreen = fast.utils.PrimaryScreen;
using ResultBean = fast.utils.ResultBean;
using RichTextBox = System.Windows.Controls.RichTextBox;
using Shortcut = fast.loader.Shortcut;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;
using WindowApi = fast.utils.WindowApi;
using WindowHelper = fast.utils.WindowHelper;
using JiebaNet.Segmenter;
using YamlDotNet.Core.Events;
using Cursors = System.Windows.Input.Cursors;
using Key = System.Windows.Input.Key;
using fast.utils;
using fast.tools;
using Guid = System.Guid;
using Emgu.CV.Rapid;
using Emgu.CV.Structure;
using YamlDotNet.Core.Tokens;
using Emgu.CV.Flann;
using XamlFlair;
using FastGrpc;
using static System.Net.Mime.MediaTypeNames;
using Image = System.Windows.Controls.Image;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Policy;
using System.Xml.Linq;
using fast.proto;
using TableCell = System.Windows.Documents.TableCell;
using static Microsoft.WindowsAPICodePack.Shell.PropertySystem.SystemProperties.System;
using SkiaSharp;
using static System.Windows.Forms.VisualStyles.VisualStyleElement.TrayNotify;
using System.Drawing.Imaging;
using System.Drawing;
using System.Globalization;
using System.Xml;
using Js = fast.loader.Js;
using PixelFormat = System.Windows.Media.PixelFormat;
using Point = System.Windows.Point;
using System.Windows.Media.Media3D;
using fast.common.utils;

namespace fast {
  /// <summary>
  /// MainWindow.xaml 的交互逻辑
  /// </summary>
  public partial class MainWindow : Window {
    public IntPtr Hwnd;

    /// <summary>Reads native window styles for isolation and desktop discovery.</summary>
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    /// <summary>Updates native window styles for isolation and desktop discovery.</summary>
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int style);

    /// <summary>Places an isolated non-UI test window behind other windows without activating it.</summary>
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    private HoverTip hoverTip;
    private HoverTip MessageTip => hoverTip ?? (hoverTip = new HoverTip(this, MainGrid, TipPopup, TipTextGlobal, 200));

    public MainWindow() {
      InitializeComponent();
      ShowActivated = false;
      ResultScorllMain.MaxWidth = MarkdownRenderer.MaxWidth - WindowSurface.Margin.Left
                                   - WindowSurface.Margin.Right - ResultScorllMain.Margin.Right;
      InitializeTemporaryInfo();
      Directory.SetCurrentDirectory(App.binDirectory);

      Hwnd = new WindowInteropHelper(this).Handle;

      // 移动窗口
      {
        MainGrid.MouseLeftButtonDown += delegate { DragMove(); };
        LocationChanged += MainWindow_OnLocationChanged;
      }
      Topmost = true;
      App.mainWindow = this;

      Loaded += MainWindow_Loaded;

      CmdTextBox.Focus();

      //Run.isDebug = false;
      App.SetIco(this);

      Closed += MainWindow_Closed;

      IsVisibleChanged += OnVisibleChanged_MainWindow;
      TextBlock.SetLineHeight(MsgTextGlobal,MarkdownRenderer.lineHeight);
      TextBlock.SetLineHeight(CmdTextBox, MarkdownRenderer.lineHeight);
      var p = Process.GetCurrentProcess();
      p.PriorityClass = ProcessPriorityClass.High;
    }

    
    

    #region 剪切板监听

    /// <summary>
    /// 剪贴板内容改变时API函数向windows发送的消息
    /// </summary>
    const int WM_CLIPBOARDUPDATE = 0x031D;

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    /// <summary>
    /// windows用于监视剪贴板的API函数
    /// </summary>
    /// <param name="hwnd">要监视剪贴板的窗口的句柄</param>
    /// <returns>成功则返回true</returns>
    [DllImport("user32.dll")] //引用dll,确保API可用
    public static extern bool AddClipboardFormatListener(IntPtr hwnd);

    /// <summary>
    /// 取消对剪贴板的监视
    /// </summary>
    /// <param name="hwnd">监视剪贴板的窗口的句柄</param>
    /// <returns>成功则返回true</returns>
    [DllImport("user32.dll")] //引用dll,确保API可用
    public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);


    /// <summary> WPF窗口重写 </summary>
    protected override void OnSourceInitialized(EventArgs e) {
      base.OnSourceInitialized(e);
      this.win_SourceInitialized(this, e);
      mainWindowScreenDeviceName = Screen.FromHandle(new WindowInteropHelper(this).Handle).DeviceName;


      AddClipboardFormatListener(Hwnd);
    }


    /// <summary> 添加监视消息 </summary>
    void win_SourceInitialized(object sender, EventArgs e) {
      HwndSource hwndSource = PresentationSource.FromVisual(this) as HwndSource;

      if (hwndSource != null) {
        hwndSource.AddHook(WndProc);
      }
    }

    static DateTime lastDoubleClipTime = DateTime.MinValue;
    private static string lastDoubleClipText = null;
    private static DateTime lastDoubleClipTextTime = DateTime.MinValue;
    private static ClipbaordContent nextDoubleClipText;

    /// <summary>
    /// 快速2次复制
    /// </summary>
    public static Func<string, bool> DoubleClipHandler = lastId => {
      var textFromBridge = nextDoubleClipText;
      nextDoubleClipText = null;
      if (App.mainWindow.isCtrlCing) {
        return false;
      }
      // 最小时间间隔
      if (DateTime.Now.Subtract(lastDoubleClipTime).TotalMilliseconds < 300) {
        return false;
      }

      lastDoubleClipTime = DateTime.Now;


      // text
      var text = textFromBridge ?? getTextFromClipboard();
      if (text != null) {
        text.lastId = lastId;
        lastDoubleClipText = LastClipbaordText;
        lastDoubleClipTextTime = DateTime.Now;
        if (isFromMsgBox && text.fromWindowProcess == App.ProcessName) {
          text.disable = true;
        }

        SendClipboardContent(text);
      }

      if (textFromBridge != null || text?.isForCode == true ||
          DateTime.Now.Subtract(timeForCode).TotalMilliseconds < 300) {
        return false;
      }

      // html
      var html = getHtmlFromClipboard();
      if (html != null) {
        html.lastId = lastId;
        SendClipboardContent(html);
      }

      // 复制的图片
      System.Drawing.Image image = null;
      F.ClipThread(() => image = System.Windows.Forms.Clipboard.GetImage());
      if (image != null) {
        ClipbaordContent clipboardContent;
        using (image) clipboardContent = ClipboardTransfer.FromImage(image);
        clipboardContent.fromWindow = App.topWindow.hwnd.ToString();
        clipboardContent.fromWindowTitle = App.topWindow.title;
        clipboardContent.fromWindowProcess = App.topWindow.process;
        clipboardContent.time = DateTime.Now;
        clipboardContent.lastId = lastId;
        SendClipboardContent(clipboardContent);
        return false;
      }

      // 复制的文件
      var files = getFilesFromClipboard();
      if (files != null) {
        files.lastId = lastId;
        SendClipboardContent(files);
      }

      return false;
    };

    /// <summary>
    /// 保存图片到文件
    /// </summary>
    /// <param name="image">图片数据</param>
    /// <param name="filePath">保存路径</param>
    private void SaveImageToFile(BitmapSource image, string filePath) {
      BitmapEncoder encoder = new PngBitmapEncoder();
      encoder.Frames.Add(BitmapFrame.Create(image));

      using (var stream = new FileStream(filePath, FileMode.Create)) {
        encoder.Save(stream);
      }
    }

    public static DateTime lastTimeClipFiles = DateTime.Now;

    private static ClipbaordContent getFilesFromClipboard() {
      ClipbaordContent clipboardContent = null;
      System.Collections.Specialized.StringCollection list = null;
      F.ClipThread(() => list = Clipboard.GetFileDropList());
      if (list != null && list.Count > 0) {
        List<string> files = new List<string>();
        foreach (var item in list) {
          if (Directory.Exists(item) || File.Exists(item)) {
            files.Add(item);
          }
        }

        lastTimeClipFiles = DateTime.Now;

        clipboardContent = new ClipbaordContent() {
          type = "files",
          files = files,
          fromWindow = App.topWindow.hwnd,
          fromWindowTitle = App.topWindow.title,
          fromWindowProcess = App.topWindow.process,
          time = DateTime.Now,
        };
      }

      return clipboardContent;
    }

    private static ClipbaordContent getHtmlFromClipboard() {
      ClipbaordContent clipboardContent = null;
      string html = null;
      F.ClipThread(() => html = Clipboard.GetData(DataFormats.Html) as string);
      if (!string.IsNullOrEmpty(html)) {
        clipboardContent = new ClipbaordContent {
          type = "html",
          html = html,
          fromWindow = App.topWindow.hwnd,
          fromWindowTitle = App.topWindow.title,
          fromWindowProcess = App.topWindow.process,
          time = DateTime.Now,
          disable = !F.isCodeEditer(),
        };
      }

      return clipboardContent;
    }

    static DateTime timeForCode = DateTime.MinValue;
    static DateTime timeForCodeOnly = DateTime.MinValue;

    private static ClipbaordContent getTextFromClipboard(string text = null,
        bool? isForCodeValue = null, bool? isForCodeOnlyValue = null) {
      ClipbaordContent clipboardContent = null;
      var isForCode = isForCodeValue ?? DateTime.Now.Subtract(timeForCode).TotalMilliseconds < 300;
      var isForCodeOnly = isForCodeOnlyValue ?? DateTime.Now.Subtract(timeForCodeOnly).TotalMilliseconds < 300;

      if (text == null) text = getClipText();
      if (text != null && Encoding.UTF8.GetByteCount(text) > ClipboardTransfer.MaxMessageBytes)
        throw new InvalidDataException("Clipboard text exceeds 24 MiB.");
      var isSearch = !F.isCodeEditer() && Regex.IsMatch(text, @"^\s*[A-Za-z]+\s*$");
      if (!string.IsNullOrWhiteSpace(text) || isForCode) {
        clipboardContent = new ClipbaordContent() {
          type = "text",
          isSearch = isSearch,
          fromWindow = App.topWindow.hwnd,
          fromWindowTitle = App.topWindow.title,
          fromWindowProcess = App.topWindow.process,
          time = DateTime.Now,
        };
        if (isForCode) {
          clipboardContent.isForCode = true;
        }

        if (isForCodeOnly) {
          clipboardContent.isForCodeOnly = true;
        }

        // 从 fast 复制内容 关闭命令窗口
        if (WindowApi.GetForegroundWindow() == App.mainWindow.Hwnd) {
          clipboardContent.fromWindow = App.ProcessName;
          clipboardContent.fromWindowTitle = "fast-cmd";

          if (App.mainWindow.Dispatcher != null &&
              DateTime.Now.Subtract(showTime).TotalMilliseconds > 1000 &&
              DateTime.Now.Subtract(GlobalHook.lastCtrlCTime).TotalMilliseconds < 1500
          ) {
            F.RunUI(App.mainWindow.Hide);
          }
        }
        clipboardContent.text = text;

      }

      LastClipbaordText = text;

      return clipboardContent;
    }

    private static void SendClipboardContent(ClipbaordContent content) {
      try {
        ClipboardTransfer.Publish(Channels.ToCliipboardContent, content);
      } catch (Exception e) {
        Log.Error("Clipboard publish failed: " + e.GetType().Name);
      }
    }

    public static ClipbaordContent LastClipbaordContent;
    public static string LastClipbaordText;
    private static readonly System.Threading.Timer clipboardExpiry = new System.Threading.Timer(_ => {
      LastClipbaordContent = null;
      LastClipbaordText = null;
      lastDoubleClipText = null;
    }, null, Timeout.Infinite, Timeout.Infinite);

    public static DateTime LastClipTime_ = DateTime.Now;

    public static DateTime LastClipTime {
      get { return LastClipTime_; }
      set {
        LastClipTime_ = value;
        if (value == DateTime.MinValue) {
          LastAutoClipTime = DateTime.Now;
        }
      }
    }


    static DateTime LastClipImageTime = DateTime.Now;
    public static DateTime LastClipTextTime = DateTime.Now;
    public static DateTime LastAutoClipTime = DateTime.Now;

    public static DateTime LastClipChangeTime = DateTime.Now;

    static string lastTrimCode = "";
    static string lastNotTrimCode = "";
    static string lasTrimCodeTitle = ""; // 格式代码来自窗口名


    public static string copyTextManual = null;
    public static DateTime timeAutoCopyText = DateTime.MinValue;
    public static DateTime timeVoiceInput = DateTime.MinValue;

    public static void setCopyTextManual(string text) {
      copyTextManual = text;
      ManualClipboard.SetText(text);
    }

    public static DateTime timeClicpChanged = DateTime.MinValue;

    /// <summary> 剪贴板内容改变 </summary>
    static void OnClipboardChanged() {
      OnClipboardChanged(null);
    }

    static void OnClipboardChanged(string text, bool? isForCodeValue = null,
        bool? isForCodeOnlyValue = null) {
      var isAutomaticSelection = App.mainWindow?.isCtrlCing == true || isCtrCing;
      onClipChangedTask?.Invoke();
      if (DateTime.Now.Subtract(LastAutoClipTime).TotalMilliseconds < 100) return;
      if (DateTime.Now.Subtract(CmdBeanHandler.copyTimeInput).TotalMilliseconds < 300) return;
      if (text == null && ManualClipboard.IsAutomaticWrite) return;
      var textFromBridge = text != null;
      if (text == null) text = getClipText(); // <<<
      var sequence = textFromBridge ? 0u : GetClipboardSequenceNumber();
      // Menu/button copies have no Ctrl+C timestamp; exclude only our temporary selection copies.
      if (!textFromBridge && !isAutomaticSelection) {
        F.ClipThread(() => {
          if (sequence == GetClipboardSequenceNumber() && !ManualClipboard.IsAutomaticWrite) ManualClipboard.Capture();
        });
      }
      clipboardExpiry.Change(TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
      if (!text.IsNullOrEmpty()) {
        timeClicpChanged = DateTime.Now;
      }

      if (F.isBrowser()) {
        // 公
        // 式
        // 中
        // 文 ➞ 公式中文
        if (Regex.IsMatch(text, @"^[\u4e00-\u9fa5](\r?\n[\u4e00-\u9fa5]){1,}$")) {
          text = Regex.Replace(text, @"\r?\n", "");
          F.ClipThread(() => WindowApi.copy(text));
          return;
        }
      }

      if (App.topWindow == null) return;

      // 窗口变化
      // 1. 同一个窗口 不格式化
      // 2. 不同窗口 格式化
      // 格式化代码
      if (DateTime.Now.Subtract(InputHook.lastCDownTime).TotalMilliseconds < 300 ||
          DateTime.Now.Subtract(InputHook.lastXDownTime).TotalMilliseconds < 300) {
        lastNotTrimCode = "";
        lastTrimCode = "";

        var text__ = TrimStartCode(text);
        if (text__ != text) {
          lastNotTrimCode = text;
          lastTrimCode = text__;
        }
      }

      // onClipboardChange
      var isForCode = isForCodeValue ?? DateTime.Now.Subtract(timeForCode).TotalMilliseconds < 300;
      var isForCodeOnly = isForCodeOnlyValue ??
                          DateTime.Now.Subtract(timeForCodeOnly).TotalMilliseconds < 300;
      LastClipChangeTime = DateTime.Now;
      Runner.aThread = () => {
        try {
        Thread.Sleep(300);
        if (!textFromBridge && sequence != GetClipboardSequenceNumber()) return;
        if (DateTime.Now.Subtract(LastClipChangeTime).TotalMilliseconds >= 300 &&
            DateTime.Now.Subtract(timeAutoCopyText).TotalMilliseconds >= 800 &&
            DateTime.Now.Subtract(ShiftSpace.lastTabTime).TotalMilliseconds >= 1300 &&
            DateTime.Now.Subtract(lastShiftSpaceTime).TotalMilliseconds >= 1300 &&
            DateTime.Now.Subtract(lastDoubleClipTime).TotalMilliseconds > 1300) {
          var clip = getTextFromClipboard(text, isForCode, isForCodeOnly);
          if (clip != null) {
            var message = Json.ToJson(clip);
            ClipboardTransfer.Publish("onClipboardChange", clip);
            if(DateTime.Now.Subtract(timeVoiceInput).TotalMilliseconds < 1500) {
              PublishRequest.of("copyFromVoice", message);
            }
          } else {
            //：复制的文件
            var files = getFilesFromClipboard();
            if (files == null) {
              System.Drawing.Image image = null;
              F.ClipThread(() => image = System.Windows.Forms.Clipboard.GetImage());
              if (image != null) {
                ClipbaordContent imageContent;
                using (image) imageContent = ClipboardTransfer.FromImage(image);
                imageContent.fromWindow = App.topWindow.hwnd;
                imageContent.fromWindowTitle = App.topWindow.title;
                imageContent.fromWindowProcess = App.topWindow.process;
                imageContent.time = DateTime.Now;
                ClipboardTransfer.Publish("onClipboardChange", imageContent);
              }
            } else {
              ClipboardTransfer.Publish("onClipboardChange", files);
            }
          }
        }
        } catch (Exception e) {
          Log.Error("Clipboard transfer failed: " + e.GetType().Name);
        }
      };


      LastClipTime = DateTime.Now;


      // 记录上一次复制的内容
      try {
        if (text != null) {
          if (text.Length < 1024 * 1024) {
            LastClipbaordContent = getTextFromClipboard(text,
              isForCode, isForCodeOnly);
          }

          if (!Regex.IsMatch(text, @"^[\s\r\n]+$")) {
            LastClipTextTime = DateTime.Now;
          }
        }

        // Editor bridge text is independent of the system clipboard's older formats.
        if (textFromBridge) return;

        var files = getFilesFromClipboard();
        if (files != null) {
          LastClipbaordContent = files;
          timeClicpChanged = DateTime.Now;
        }

        timeClipSmallImage = DateTime.MinValue;
        dpiSysLastClipImage = 0;
        System.Drawing.Image image = null;
        F.ClipThread(() => { image = System.Windows.Forms.Clipboard.GetImage(); });
        if (image != null) {
          LastClipImageTime = DateTime.Now;
          foreach (var pair in dpisSysOfRect) {
            var k = pair.Key;
            var v = pair.Value;
            if (k.Left <= InputHook.xMouseLeft && InputHook.xMouseLeft <= k.Right &&
                k.Top <= InputHook.yMouseLeft && InputHook.yMouseLeft <= k.Bottom) {
              dpiSysLastClipImage = v;
            }
          }

          // 截图自动文字识别
          if (image.Width < 800 || image.Height < 800) {
            timeClipSmallImage = DateTime.Now;
          }

          // Exclude tiny images without suppressing narrow text screenshots.
          if (image.Width < 50 && image.Height < 50) {
            timeClipSmallImage = DateTime.MinValue;
            DoubleClipHandler.Invoke(null);
          }
        }
      } catch (Exception) {
        // ignored
      }
    }

    static DateTime timeClipSmallImage = DateTime.MinValue;

    public static uint dpiSysLastClipImage = 0;


    /// <summary>
    /// 将 System.Drawing.Image 转换为 SKBitmap。
    /// </summary>
    /// <param name="sdImage">要转换的 System.Drawing.Image 对象</param>
    /// <returns>转换后的 SKBitmap 对象</returns>
    public static SKBitmap ToSKBitmap(System.Drawing.Image sdImage) {
      if (sdImage == null) {
        return null;
      }

      // 使用内存流来保存和加载图像
      using (MemoryStream ms = new MemoryStream()) {
        // 将 System.Drawing.Image 保存到内存流中。
        // 建议使用 PNG 或 BMP 格式，因为它们是无损的，并且 SkiaSharp 支持良好。
        // JPEG 是有损格式，可能会导致图像质量下降。
        sdImage.Save(ms, ImageFormat.Png);

        // 将内存流的位置重置到开头，以便 SKBitmap 可以从头开始读取。
        ms.Position = 0;

        // 使用 SKBitmap.Decode() 从内存流中解码图像。
        return SKBitmap.Decode(ms);
      }
    }


    /// <summary>
    /// 将 WPF BitmapSource 转换为 SkiaSharp.SKBitmap。
    /// </summary>
    /// <param name="wpfBitmapSource">要转换的 BitmapSource 对象</param>
    /// <returns>转换后的 SkiaSharp.SKBitmap 对象</returns>
    public static SKBitmap ToSKBitmap(BitmapSource wpfBitmapSource) {
      if (wpfBitmapSource == null) {
        throw new ArgumentNullException(nameof(wpfBitmapSource));
      }

      if (wpfBitmapSource.Format != PixelFormats.Bgra32) {
        wpfBitmapSource = new FormatConvertedBitmap(wpfBitmapSource, PixelFormats.Bgra32, null, 0);
      }

      int stride = wpfBitmapSource.PixelWidth * ((wpfBitmapSource.Format.BitsPerPixel + 7) / 8);
      byte[] pixels = new byte[wpfBitmapSource.PixelHeight * stride];

      wpfBitmapSource.CopyPixels(pixels, stride, 0);

      SKColorType colorType = MapPixelFormatToSKColorType(wpfBitmapSource.Format);
      if (colorType == SKColorType.Unknown) {
        throw new NotSupportedException(I18n.T("Unsupported WPF pixel format:") + " " + wpfBitmapSource.Format);
      }

      SKImageInfo info = new SKImageInfo(
        wpfBitmapSource.PixelWidth,
        wpfBitmapSource.PixelHeight,
        colorType,
        SKAlphaType.Premul);

      SKBitmap skBitmap = new SKBitmap(info);

      try {
        var destination = skBitmap.GetPixels();
        if (destination == IntPtr.Zero) throw new OutOfMemoryException("Could not allocate bitmap pixels.");
        for (var row = 0; row < wpfBitmapSource.PixelHeight; row++) {
          Marshal.Copy(pixels, checked(row * stride),
            IntPtr.Add(destination, checked(row * skBitmap.RowBytes)), stride);
        }
      } catch {
        skBitmap.Dispose();
        throw;
      }

      return skBitmap;
    }


    /// <summary>
    /// 将 SKBitmap 转换为 BitmapSource。
    /// </summary>
    /// <param name="skBitmap">要转换的 SKBitmap</param>
    /// <returns>转换后的 BitmapSource，如果转换失败则为 null</returns>
    public static BitmapSource ToBitmapSource(SKBitmap skBitmap) {
      if (skBitmap == null) {
        return null;
      }

      // 确保 SKBitmap 的颜色类型是 Bgra8888，以便直接映射到 Bgra32
      if (skBitmap.ColorType != SKColorType.Bgra8888) {
        skBitmap = new SKBitmap(skBitmap.Width, skBitmap.Height, SKColorType.Bgra8888, skBitmap.AlphaType);
      }

      // 获取像素数据
      IntPtr pixelsPtr = skBitmap.GetPixels();
      int width = skBitmap.Width;
      int height = skBitmap.Height;
      int stride = skBitmap.RowBytes; // 每行字节数

      // 创建 BitmapSource
      // PixelFormats.Bgra32 对应 SKColorType.Bgra8888
      BitmapSource bitmapSource = BitmapSource.Create(
        width,
        height,
        96, // DPI X
        96, // DPI Y
        PixelFormats.Bgra32,
        null, // BitmapPalette
        pixelsPtr, // 像素数据指针
        height * stride, // 像素数据大小
        stride // 步幅
      );

      return bitmapSource;
    }


    Action ClipboardChangedHandle = OnClipboardChanged;
    static Action onClipChangedTask;
    private const int WM_SYSCOMMAND = 0x0112; // 系统命令消息
    private const int SC_MINIMIZE = 0xF020; // 最小化命令

    private static readonly int ShowMainMessage = RegisterControlMessage("FastGoTo.ShowMain.v1");
    private static readonly int OpenSettingsMessage = RegisterControlMessage("FastGoTo.OpenSettings.v1");
    private static readonly int ExitApplicationMessage = RegisterControlMessage("FastGoTo.Exit.v1");
    private static readonly int TaskbarCreatedMessage = RegisterControlMessage("TaskbarCreated");
    private static readonly int TaskbarButtonCreatedMessage = RegisterControlMessage("TaskbarButtonCreated");
    private const int NativeAppWindow = 0x00040000;
    private bool automationDiscoveryEnabled;
    private bool automationDiscoveryStyleAdded;
    private bool exitApplicationRequested;

    [ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopTaskbarList {
      /// <summary>Initializes the shell taskbar interface.</summary>
      void HrInit();
      /// <summary>Adds the specified window's taskbar button.</summary>
      void AddTab(IntPtr hwnd);
      /// <summary>Removes the specified window's taskbar button.</summary>
      void DeleteTab(IntPtr hwnd);
      /// <summary>Activates the specified taskbar button.</summary>
      void ActivateTab(IntPtr hwnd);
      /// <summary>Marks the specified window as active.</summary>
      void SetActiveAlt(IntPtr hwnd);
    }

    /// <summary>Makes the visible search window discoverable without a taskbar button.</summary>
    private void EnableAutomationDiscovery() {
      if (!IsVisible || Hwnd == IntPtr.Zero) return;
      try {
        var style = GetWindowLong(Hwnd, -20);
        if ((style & NativeAppWindow) == 0) {
          automationDiscoveryStyleAdded = true;
          SetWindowLong(Hwnd, -20, style | NativeAppWindow);
          if ((GetWindowLong(Hwnd, -20) & NativeAppWindow) == 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        automationDiscoveryEnabled = true;
        // WPF's hidden owner is preserved; shell suppression keeps the floating/tray workflow.
        var taskbar = (IDesktopTaskbarList)Activator.CreateInstance(Type.GetTypeFromCLSID(
          new Guid("56FDF344-FD6D-11d0-958A-006097C9A090")));
        try {
          taskbar.HrInit();
          taskbar.DeleteTab(Hwnd);
        } finally { Marshal.FinalReleaseComObject(taskbar); }
      } catch (Exception error) {
        DisableAutomationDiscovery();
        Log.Error("WINDOW_DISCOVERY_UNAVAILABLE type=" + error.GetType().Name);
      }
    }

    /// <summary>Restores the ordinary floating-window style after the search window is hidden.</summary>
    private void DisableAutomationDiscovery() {
      automationDiscoveryEnabled = false;
      if (!automationDiscoveryStyleAdded || Hwnd == IntPtr.Zero) return;
      SetWindowLong(Hwnd, -20, GetWindowLong(Hwnd, -20) & ~NativeAppWindow);
      automationDiscoveryStyleAdded = false;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegisterWindowMessage(string message);

    /// <summary>Registers a stable payload-free control message without weakening Windows message isolation.</summary>
    private static int RegisterControlMessage(string name) {
      var message = RegisterWindowMessage(name);
      if (message == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Window control message registration failed.");
      return message;
    }

    protected virtual IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) {
      if ((msg == TaskbarCreatedMessage || msg == TaskbarButtonCreatedMessage) && automationDiscoveryEnabled)
        Dispatcher.BeginInvoke(new Action(EnableAutomationDiscovery));
      if (msg == ShowMainMessage || msg == OpenSettingsMessage || msg == ExitApplicationMessage) {
        handled = true;
        if (wParam != IntPtr.Zero || lParam != IntPtr.Zero) return IntPtr.Zero;
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return IntPtr.Zero;
        if (exitApplicationRequested) return msg == ExitApplicationMessage ? new IntPtr(1) : IntPtr.Zero;
        if (msg == ShowMainMessage) {
          Dispatcher.BeginInvoke(new Action(ShowMainForAutomation));
        } else if (msg == OpenSettingsMessage) Notify.OpenSettings();
        else {
          exitApplicationRequested = true;
          Dispatcher.BeginInvoke(new Action(App.ExitProgram));
        }
        return new IntPtr(1);
      }
      switch (msg) {
        case WM_CLIPBOARDUPDATE: {
          //if (isclipDoubleClick <= 0)
          {
            if (ClipboardChangedHandle != null) {
              try { ClipboardChangedHandle.Invoke(); }
              catch (Exception e) { Log.Error("Clipboard change failed: " + e.GetType().Name); }
            }
          }

          //isclipDoubleClick--;
        }
          break;
        case WM_SYSCOMMAND:
          if ((int)wParam == SC_MINIMIZE) {
            handled = true; // 标记消息已处理
          }

          break;
      }

      return IntPtr.Zero;
    }

    #endregion

    #region 回车 执行

    private string currentCmd;

    /// <summary>Suggests Ctrl only when it cannot execute a command or change search scope.</summary>
    private void HideWindowButton_OnToolTipOpening(object sender, System.Windows.Controls.ToolTipEventArgs e) {
      var canClose = !isCtrlF && !IsSelectedCommandPending && SelectedCmd == null &&
                     selectableCmdList.Count == 0 && !cmdTipLast.EndsWith(iconEnter) &&
                     (!CmdTextBox.Text.IsEmpty() || CurrentSearch == Search.Default());
      HideWindowTip.Text = canClose ? I18n.T("With no suggestions, tap left Ctrl to close") : I18n.T("Close");
    }

    /// <summary>Dismisses the search window through the same path as Escape.</summary>
    private void HideWindowButton_OnClick(object sender, RoutedEventArgs e) {
      e.Handled = true;
      CmdBeanHandler.ClearInfosAndPositions();
    }

    private void EnterButton_OnClick(object sender, RoutedEventArgs e) {
      if (System.Windows.Input.Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) {
        return;
      }

      RunEnterCommand();
    }

    /// <summary>在没有候选命令且显示回车提示时执行回车命令。</summary>
    public bool TryRunEnterCommand() {
      if (AwaitItemQuantity()) return true;
      if (selectableCmdList.Count != 0 || !cmdTipLast.EndsWith(iconEnter)) return false;
      RunEnterCommand();
      return true;
    }

    /// <summary>执行输入框当前的回车命令。</summary>
    private void RunEnterCommand() {
      if (AwaitItemQuantity()) return;
      if (SelectedCmd?.InventoryEntry != null) {
        RunSelectedCmdFromNativeInput();
        return;
      }
      currentCmd = CmdTextBox.Text;
      LastCmdString = currentCmd;
      if (!getDefaultCmd(currentCmd)) {
        if (currentCmd == "cmd") {
          var atDir = !string.IsNullOrEmpty(lastExplorerPath) && Directory.Exists(lastExplorerPath);
          if (atDir) {
            Hide(restorePreviousWindow: false);
            CmdTextBox.Clear();
            Cmd.RunCmd("cd /d " + lastExplorerPath + " && start");
            return;
          }
        }

        var selectedCmdLast = SelectedCmd;
        new Thread(() => { EnterRun(currentCmd, selectedCmdLast); }).Start();
        return;
      }

      Hide(restorePreviousWindow: false);
      CmdTextBox.Clear();
    }

    string iconEnter = "\ue692";

    private bool getDefaultCmd(string currentCmd, bool isTip = false) {
      if (isTip) setCmdTip("");
      currentCmd = currentCmd.ToLower();
      switch (currentCmd) {
        case "":
          CmdsPanel.Children.Clear();
          break;
        case "'":
          if (isTip) {
            setCmdTip(" " + I18n.T("Desktop") + " " + iconEnter);
          } else {
            Hide(restorePreviousWindow: false);
            Cmd.RunCmd("start " + App.desktop);
          }

          break;
        case "''":
          if (isTip) {
            setCmdTip(" " + I18n.T("Program folder") + " " + iconEnter);
          } else {
            Hide(restorePreviousWindow: false);
            Cmd.RunCmd("start " + App.appPath);
          }

          break;

        case "exit":
          if (isTip) {
            setCmdTip(" " + I18n.T("Exit program") + " " + iconEnter);
          } else {
            App.ExitProgram();
          }

          break;
        case "re":
        case "restart":
          if (isTip) {
            setCmdTip(" " + I18n.T("Restart program") + " " + iconEnter);
          } else {
            using (var db = F.GetDbClient()) {
              db.Set(
                "__willOpenFast",
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                TimeSpan.FromSeconds(15)
              );
            }

            F.Restart();
          }

          break;
        case "c":
        case "d":
        case "e":
        case "f":
        case "z":
          if (isTip) {
            setCmdTip(" " + string.Format(I18n.T("{0} drive"), currentCmd.ToUpper()) + " " + iconEnter);
          } else {
            Hide(restorePreviousWindow: false);
            Cmd.RunCmd("start " + currentCmd + ":");
          }

          break;

        default:
          return false;
      }

      return true;
    }




    /// <summary>
    /// 回车执行
    /// </summary>
    /// <param name="cmdStr"></param>
    /// <param name="selectedCmdLast"></param>
    private void EnterRun(string cmdStr, CmdBean selectedCmdLast) {
      if (isLocked) {
        F.RunUI(() => { Hide(); });
        return;
      }

      // todo 一年后删除 2025-08-13
      // //执行 带参数的选中命令
      // if (selectedCmdLast != null && Regex.IsMatch(cmdStr, @"^[\s]*[^\s]+(\.|(\s\.))+.+")) {
      //   Dispatcher.Invoke(() => {
      //     lastCmdBeansOfTopProcessName[App.LastWindowsProcessName] = SelectedCmd;
      //     //参数
      //     if (cmdStr.Contains(dotChar)) {
      //       try {
      //         selectedCmdLast.Arguments = cmdStr.Substring(cmdStr.IndexOf(dotChar) + 1).TrimStart();
      //       } catch (Exception) {
      //       }
      //     }
      //
      //     lastCmd = selectedCmdLast;
      //     selectedCmdLast.Run();
      //     CmdTextBox.Text = "";
      //   });
      //   return;
      // }
      //
      //
      // Dispatcher.Invoke(() => {
      //   CmdsPanel.Children.Clear();
      //   var cmds = cmdStr.Split(spaceChar);
      //
      //   var cmdName = cmds[0];
      //   //执行有统计过的js+参数   ↑↑
      //
      //   var jsFile = App.binDirectory + "\\js\\cmd\\" + cmdName + ".js";
      //
      //   if (File.Exists(jsFile)) {
      //     Run.aThread = () => {
      //       var args = "";
      //       if (cmds.Length > 1) {
      //         args = cmdStr.Substring(cmdName.Length);
      //       }
      //
      //       var jsCmd = new JsCmdBean {
      //         file = jsFile,
      //         arguments = args,
      //         clipboard = MainWindow.LastClipbaordContent
      //       };
      //
      //       GrpcMessageBus.Publish(Channels.ToRunJsCmd, Json.ToJson(jsCmd));
      //     };
      //     return;
      //   }
      //
      //
      //   //执行有统计过的bat+参数   ↑
      //   var fileName = cmdName + batSuffix;
      //
      //   if (Bat.FileNameCmds.ContainsKey(fileName)) {
      //     var cmd = Bat.FileNameCmds[fileName];
      //     cmd.Arguments = cmdStr.Substring(cmdName.Length);
      //
      //     lastCmd = cmd;
      //     Run.aThread = () => { ResultHandler(cmd.Run()); };
      //
      //     return;
      //   }
      //
      //
      //   // 执行为统计 bat+参数
      //   var batName = cmdStr.Split(spaceChar)[0] + batSuffix;
      //
      //   if (File.Exists(batName)) {
      //     Run.aThread = () => { ResultHandler(Cmd.RunCmd(batName)); };
      //   } else {
      //     // 非 cmd 自带命令
      //     if (windowsCmsds.IsNullOrEmpty()) {
      //       var result = Cmd.RunCmd("help");
      //       var cmdss = Regex.Matches(result.Info, "[a-zA-Z]{2,}\\s{2,}");
      //       var sb = new StringBuilder(",");
      //       foreach (var o in cmdss) {
      //         sb.Append(o.ToString().Trim());
      //         sb.Append(',');
      //       }
      //
      //       windowsCmsds = sb.ToString().ToLower();
      //     }
      //
      //     string cmdCode = "";
      //     foreach (var s in cmdStr.Split(' ')) {
      //       if (s.IsNullOrEmpty()) {
      //         continue;
      //       }
      //
      //       cmdCode = s;
      //       break;
      //     }
      //
      //     if (windowsCmsds.Contains($",{cmdCode},") || (
      //         cmdCode.EndsWith("/?") &&
      //         windowsCmsds.Contains($",{cmdCode.Substring(0, cmdCode.Length - 2)},")
      //       )) {
      //       Run.aThread = () => RunWindowCmd(cmdStr);
      //     } else {
      //       Run.aThread = () => RunUserInstallCmd(cmdStr, cmdCode);
      //     }
      //   }
      // });

      F.RunUI(() => {
        if (App.mainWindow.SelectedCmd != null) {
          // 执行
          App.mainWindow.RunSelectedCmdFromNativeInput();
        } else {
          // 关闭
          MainWindow.timeHideFromCtrl = DateTime.Now;
          App.mainWindow.Hide();
        }
      });
    }

    private string RunUserInstallCmd(string cmdStr, string cmdCode) {
      var testCmdExist = $"( echo \"(\" && {cmdCode} -v || {cmdCode} /? || {cmdCode} -version && echo \")\" )";

      var result = Cmd.RunCmd(testCmdExist);
      result.IsLaterDisplay = false;


      // 处理err字符串
      if (result != null &&
          result.Error != null &&
          !result.Error.IsNullOrEmpty() &&
          result.Error.Contains("不是内部或外部命令")) {
        return cmdStr;
        // var err = result.Error;
        // result.Error = err.Substring(err.LastIndexOf(cmdCode) > 1 ? err.LastIndexOf(cmdCode) - 1 : 0);
      }

      string fastCmd;

      var atDir = !string.IsNullOrEmpty(lastExplorerPath) && Directory.Exists(lastExplorerPath);
      if (atDir) {
        fastCmd = $"@echo off && cd /d {lastExplorerPath} && ({cmdStr})";
      } else {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        fastCmd = $"@echo off && cd /d {desktop} && ({cmdStr})";
      }


      var tempPath = App.tempDir +
                     DateTime.Now.ToString()
                       .Replace("/", "")
                       .Replace(" ", "-")
                       .Replace(":", "") + ".bat";
      using (var fs = new FileStream(tempPath, FileMode.Create)) {
        var data = Encoding.UTF8.GetBytes(fastCmd);
        fs.Write(data, 0, data.Length);
        fs.Flush();
      }

      cmdStr = $"start {tempPath}";
      result = Cmd.RunCmd(cmdStr);
      result.IsLaterDisplay = false;

      ResultHandler(result);
      return cmdStr;
    }

    private void RunWindowCmd(string cmdStr) {
      var oldCmdStr = cmdStr;

      var atDir = !string.IsNullOrEmpty(lastExplorerPath) && Directory.Exists(lastExplorerPath);

      var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

      var runPath = atDir ? lastExplorerPath : desktop;


      cmdStr = "cd /d " + runPath + " && " + cmdStr;

      var result = Cmd.RunCmd(cmdStr);
      result.IsLaterDisplay = false;

      if (!string.IsNullOrEmpty(result.Error)) {
        result.Title = $"{runPath} > {oldCmdStr}";
      }

      result.Info = "   " + Regex.Replace(result.Info, @"(\r?\n|\r(?!\n))", "\n   ");
      if (!string.IsNullOrEmpty(result.Info)) {
        result.Title = $"{runPath} > {oldCmdStr}";
      }

      ResultHandler(result);
    }

    #endregion

    #region 消息

    string toastFromFile;
    private long toastGeneration;

    public void showToast(string msg, bool isError = true, string fromFile = null) {
      showToast(msg, isError ? NotificationKind.Error : NotificationKind.Success, fromFile);
    }

    /// <summary>Shows a main-window notification without changing its tuned position.</summary>
    public void showToast(string msg, NotificationKind kind, string fromFile = null) {
      F.RunUI(() => {
        var generation = ++toastGeneration;
        toastFromFile = fromFile;
        if (Visibility != Visibility.Visible) Open();
        MsgGlobal.Visibility = Visibility.Hidden;
        var msgGlobalMargin = MsgGlobal.Margin;
        msgGlobalMargin.Left = 0;
        msgGlobalMargin.Top = 0;
        MsgGlobal.Margin = msgGlobalMargin;
        MsgTextGlobal.Text = msg;
        MsgTextGlobal.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, kind == NotificationKind.Success
          ? "NotificationSuccessBrush" : kind == NotificationKind.Error ? "NotificationErrorBrush" : "NotificationNormalBrush");
        _ = FinishToastAsync(generation);
      });
    }

    /// <summary>Keeps the original timing while allowing MouseLeave and newer notifications to run.</summary>
    private async System.Threading.Tasks.Task FinishToastAsync(long generation) {
      try {
        var expiry = System.Threading.Tasks.Task.Delay(4300);
        await System.Threading.Tasks.Task.Delay(30);
        if (generation != toastGeneration || Dispatcher.HasShutdownStarted) return;
        MsgGlobal.Visibility = Visibility.Visible;
        var margin = MsgGlobal.Margin;
        margin.Left = (MainGrid.ActualWidth - MsgGlobal.ActualWidth - 10) / 2;
        margin.Right = 0;
        margin.Top = 26;
        MsgGlobal.Margin = margin;
        await expiry;
        DateTime hoverStarted = DateTime.Now;
        while (generation == toastGeneration && isMouseOnMsgGlobal) {
          if (DateTime.Now.Subtract(hoverStarted).TotalMilliseconds > 50_000) break;
          await System.Threading.Tasks.Task.Delay(10);
        }
        if (generation == toastGeneration && !Dispatcher.HasShutdownStarted)
          MsgGlobal.Visibility = Visibility.Collapsed;
      } catch (Exception error) {
        Log.ErrorOnlyLog("Toast display failed: " + error.GetType().Name);
      }
    }

    string cmdTip = "";
    string cmdTipLast = "";
    string cmdTipInput;
    private bool hasConfigurationSelectionTip;
    internal long ConfigurationSelectionRevision { get; private set; }

    /// <summary>Shows a configuration error belonging to the current command selection.</summary>
    internal void SetConfigurationSelectionTip(string tip) {
      if (cmdTipInput == CmdTextBox.Text && !hasConfigurationSelectionTip) return;
      setCmdTip(" " + tip, true);
      hasConfigurationSelectionTip = true;
    }

    /// <summary>Clears a configuration error without dismissing other input notices.</summary>
    internal void ClearConfigurationSelectionTip() {
      if (hasConfigurationSelectionTip) setCmdTip("");
    }

    /// <summary>Renders a tip without letting automatic selection replace a tip for unchanged input.</summary>
    public void setCmdTip(string text, bool isError = false, bool isSelectionTip = false) {
      F.RunUI(() => {
        if (isSelectionTip && cmdTipInput == CmdTextBox.Text) return;
        hasConfigurationSelectionTip = false;
        if (!isSelectionTip) cmdTipInput = string.IsNullOrWhiteSpace(text) ? null : CmdTextBox.Text;
        if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(cmdTipLast)) return;

        cmdTip = text;
        string t = "";

        if (text != null) {
          if (text.StartsWith("   " + IconFont.find)) {
            t += "   ";
          } else if (!CmdTextBox.Text.EndsWith(" ") && text.StartsWith(" ")) {
            t += ' ';
          } else if (text.StartsWith("　")) {
            t += '　';
          }
        }


        CmdTextBoxTip.SetResourceReference(TextBlock.ForegroundProperty, isError ? "ConsoleOldErrorBrush" : "ConsoleTipBrush");
        var hasEnterTip = cmdTipLast.EndsWith(iconEnter) && !string.IsNullOrWhiteSpace(text);
        cmdTipLast = t + text.TrimStart() + (hasEnterTip ? " | " + cmdTipLast.TrimStart() : "");
        var start = CmdTextBox.GetRectFromCharacterIndex(0);
        if (!start.IsEmpty) {
          var padding = CmdTextBoxTip.Padding;
          padding.Left = start.Left;
          CmdTextBoxTip.Padding = padding;
        }
        CmdTextBoxTip.Inlines.Clear();
        CmdTextBoxTip.Inlines.Add(new Run(CmdTextBox.Text) {
          Foreground = Brushes.Transparent, FontWeight = CmdTextBox.FontWeight
        });
        CmdTextBoxTip.Inlines.Add(new Run(cmdTipLast));
      });
    }

    public SolidColorBrush red => (SolidColorBrush)System.Windows.Application.Current.FindResource("ConsoleErrorBrush");
    public SolidColorBrush infoColor => (SolidColorBrush)System.Windows.Application.Current.FindResource("ConsoleTextBrush");
    public SolidColorBrush greenColor => (SolidColorBrush)System.Windows.Application.Current.FindResource("SuccessBrush");
    public SolidColorBrush lightGreenColor => (SolidColorBrush)System.Windows.Application.Current.FindResource("ConsoleDarkSuccessBrush");

    public void ResultHandler(ResultBean result) {
      var timing = InputTiming.Capture();
      var received = timing?.Mark("result-received") ?? 0;
      if (result == null) {
        return;
      }
      if (result.Tag == TemporaryInfoTag) {
        var text = result.Info;
        result.Info = result.Error = result.Title = null;
        result.result = null;
        Dispatcher.Invoke(() => ShowTemporaryInfo(text));
        return;
      }
      Log.CaptureResultScriptIdentity(result);
      result.Title = I18n.Resolve(result.Title);
      if (!result.IsPlainText) result.Info = I18n.Resolve(result.Info);
      result.Error = I18n.Resolve(result.Error);
      if (isRunningF13 && !result.IsLaterDisplay) {
        result.IsLaterDisplay = true;
      }
#if DEBUG
      if (!result.IsPlainText) { timing?.Mark("result-debug-suppressed"); return; }
#endif
      Log.PersistScriptResultError(result);
      // 不是主动打开的窗口 失去焦点关闭
      if (!result.IsLaterDisplay) {
        App.mainWindow.isOpenPassive = true;
      }

      if (result != null) {
        var hasInfo = result.Info != null && Regex.IsMatch(result.Info, "[^\\s\n\r]+");
        var hasErr = result.Error != null && Regex.IsMatch(result.Error, "[^\\s\n\r]+");
        if (hasInfo) {
          result.Info = Regex.Replace(result.Info, @"^[\n\r]+", "");
        }

        if (hasErr) {
          result.Error = Regex.Replace(result.Error, @"^[\n\r]+", "");
        }

        if (hasInfo || hasErr) Runner.ThreadUI(this, () => {
          timing?.Mark("result-ui-callback", received);
          ResultHandler_(result, timing: timing);
        });
      }
    }

    ScrollViewer reusltScrollViewer;


    private byte maxResultTextBlock = 24;

    Dictionary<ResultBean, RichTextBox> nonShowResults =
      new Dictionary<ResultBean, RichTextBox>();

    Dictionary<ResultBean, RichTextBox> showResults =
      new Dictionary<ResultBean, RichTextBox>();

    /// <summary>
    /// [msgMd5]:box
    /// </summary>
    Dictionary<string, RichTextBox> resultMd5s = new Dictionary<string, RichTextBox>();

    Dictionary<UIElement, Border> dividsResult = new Dictionary<UIElement, Border>();

    void removeResult(UIElement box) {
      {
        List<ResultBean> removes = new List<ResultBean>();
        foreach (var pair in nonShowResults) {
          var k = pair.Key;
          var v = pair.Value;
          if (v == box) {
            removes.Add(k);
          }
        }

        foreach (var e in removes) {
          nonShowResults.Remove(e);
        }
      }
      {
        List<ResultBean> removes = new List<ResultBean>();
        foreach (var pair in showResults) {
          var k = pair.Key;
          var v = pair.Value;
          if (v == box) {
            removes.Add(k);
          }
        }

        foreach (var e in removes) {
          showResults.Remove(e);
        }
      }


      if (box == lastDoc) {
        if (isCtrlF) ExitRichSearch();
        lastDoc = null;
      }
      InfoPanel.Children.Remove(box);
      if (dividsResult.ContainsKey(box)) {
        InfoPanel.Children.Remove(dividsResult[box]);
      }

      dividsResult.Remove(box);
    }

    Dictionary<string, int> resultMd5Counts = new Dictionary<string, int>();
    Dictionary<string, TextBlock> resultMd5CountBoxes = new Dictionary<string, TextBlock>();
    TextBlock countBoxLast = null;

    private void ResultHandler_(ResultBean result, Action afterShow = null, InputTiming timing = null) {
      var queued = timing?.Mark("result-selection-queued") ?? 0;
      MsgBox.RunAfterScreenAreaSelection(() => {
        var selected = timing?.Mark("result-selection-ready", queued) ?? 0;
        Runner.aThread = () => { timing?.Mark("result-worker-start", selected); ResultHandler__(result, afterShow, timing); };
      });
    }


    string md5Last = "";
    IntPtr hwndTopLast = IntPtr.Zero;

    private void ResultHandler__(ResultBean result, Action afterShow = null, InputTiming timing = null) {
      var browserStart = timing?.Mark("result-browser-start") ?? 0;
      FocusCmdContentBean browserContext = null;
      Task<string> browserUrl = null;
      F.RunUI(() => {
        if (IsVisible) return;
        var window = new TopWindowMsg();
        var process = window.GetProcess().ProcessName;
        if (process != "chrome" && process != "msedge") return;
        browserContext = new FocusCmdContentBean {
          hwnd = window.Hwnd.ToString(), title = window.GetTitle(), process = process,
          className = window.GetClassName()
        };
        var cachedUrl = F.currentUrl;
        browserUrl = string.IsNullOrEmpty(cachedUrl) ? F.RefreshCurrentUrl() : System.Threading.Tasks.Task.FromResult(cachedUrl);
      });
      // Finish the bounded observation on this worker before Show takes browser focus.
      var capturedUrl = browserUrl?.GetAwaiter().GetResult() ?? "";
      timing?.Mark("result-browser-end", browserStart);
      var msg = result.Info.IsNullOrEmpty() ? result.Error : result.Info;
      var hasState = false;
      string md5 = null;
      bool isNotResize = false;
      var isSame = false;
      bool isBgTag = result.IsLaterDisplay && result.Tag != null && result.Tag.EndsWith("-bg");
      F.RunUI(() => {
        if (!IsVisible) {
          commandBrowserContext = null;
          CommandBrowserUrl = "";
          if (browserContext != null &&
              WindowApi.GetForegroundWindow().ToString() == browserContext.hwnd &&
              WindowApi.GetTitle(WindowApi.GetForegroundWindow()) == browserContext.title) {
            commandBrowserContext = browserContext;
            CommandBrowserUrl = capturedUrl;
          }
          BeforeShow();
        }

        // 清理已经删除的box
        var keys = resultMd5s.Keys.ToArray();
        foreach (var key in keys) {
          if (!InfoPanel.Children.Contains(resultMd5s[key])) {
            resultMd5s.Remove(key);
          }
        }


        // box 去重  对比md5
        if (!msg.IsNullOrEmpty() && !isBgTag) {
          md5 = F.GetMD5(msg);
            isSame = md5Last == md5;
          if (isSame) return;
          if (resultMd5s.ContainsKey(md5)) {
            var index = InfoPanel.Children.IndexOf(resultMd5s[md5]);

            removeResult(resultMd5s[md5]); //  same info ✖
            HideDoubleLine();

            if (index < 2 && IsVisible) isNotResize = true;


            resultMd5Counts[md5] += 1;
            var isXml = msg.StartsWith("<FlowDocument");
            var isImage = msg.StartsWith(F.ImageStreamStarts);

            if (!isXml && !isImage) {
              hasState = true;
            }
          }
        }
      });


      if (!isOpen && isSame && hwndTopLast == App.LastWindowHwnd) {
        if ((!result.IsLaterDisplay || IsVisible) &&
            DateTime.Now.Subtract(lastDoubleF13).TotalMilliseconds > 1500) {
          F.RunUI(() => {
            ShowWithSearchSource();
            CmdTextBox.Focus();
          });
        }

        return;
      }

      md5Last = md5;
      hwndTopLast = App.LastWindowHwnd;


      if (!result.IsPlainText && msg != null && msg.Length < 1000 && msg.Contains("[ERR_UNKNOWN_SIGNAL]")) {
        Js.RestartFastJs();
        result.IsLaterDisplay = true;
      }


      var boxStart = timing?.Mark("result-box-start") ?? 0;
      RichTextBox lastResultView = null;
      if (result.Info != null && Regex.IsMatch(result.Info, "[^\\s\n\r]+")) {
        lastResultView = GetResultBox(result.Title, msg, "ConsoleTextBrush", result.IsPlainText);
        if (result.Tag == "inList" || result.Tag == "inList auto")
          F.RunUI(() => FormatInputMatches(lastResultView));

        if (result.IsLaterDisplay) {
          nonShowResults[result] = lastResultView;
        } else {
          showResults[result] = lastResultView;
        }
      }

      if (result.Error != null && Regex.IsMatch(result.Error, "[^\\s\n\r]+")) {
        Log.ErrorOnlyLogResult(result);
        lastResultView = GetResultBox(result.Title, msg, "ConsoleErrorBrush", result.IsPlainText);
        if (result.IsLaterDisplay) {
          nonShowResults[result] = lastResultView;
        } else {
          showResults[result] = lastResultView;
        }

        F.RunUI(() => {
          // 命令 enter 执行异常显示上一次输入内容
          if (!result.IsLaterDisplay &&
              lastCmdString != null &&
              DateTime.Now.Subtract(lastCmdStringTime).TotalMilliseconds < 2000) {
            var hasDot = lastCmdString.Contains(".");
            if (hasDot) {
              var cmdStrLast = lastCmdString.Substring(0, lastCmdString.IndexOf("."));
              var cmdArgLast = lastCmdString.Substring(lastCmdString.IndexOf("."));

              if (!cmdStrLast.IsNullOrEmpty()) {
                CmdTextBox.Text = cmdStrLast;
                CursorToEnd();
              }

              if (!cmdArgLast.IsNullOrEmpty()) {
                Runner.aThread = () => {
                  Thread.Sleep(200);
                  Dispatcher.Invoke(() => { InputKeys.Input(Hwnd, $"'{cmdArgLast}'"); });
                };
              }
            } else {
              CmdTextBox.Text = lastCmdString;
              CursorToEnd();
            }
          }
        });
      }

      timing?.Mark("result-box-end", boxStart);
      int indexOldBgTag = -1;
      bool refreshVisibleReplacement = false;
      var panelStart = timing?.Mark("result-panel-queued") ?? 0;
      F.RunUI(() => {
        var panelStarted = timing?.Mark("result-panel-start", panelStart) ?? 0;
        if (lastResultView != null) {
          // lastResultView.GotFocus += LastResultView_GotFocus;

          // 同 Tag 只留一个
          RichTextBox lastSameTag = null;

          int indexLastRead = -1;
          if (!result.Tag.IsNullOrEmpty()) {
            lastResultView.Tag = result.Tag;

            for (var i = 0; i < InfoPanel.Children.Count; i++) {
              if (InfoPanel.Children[i] is RichTextBox box) {
                if (indexLastRead == -1 && infosRead.Contains(InfoPanel.Children[i])) {
                  indexLastRead = i - 1;
                }

                if (!result.Tag.Equals(box.Tag)) continue;
                if (Visibility == Visibility.Visible && isBgTag) {
                  indexOldBgTag = i - 1;
                  isNotResize = true;
                }

                lastSameTag = box;
                break;
              }
            }
          }


          bool isReplace = false;
          if (indexOldBgTag > -1) {
            isReplace = true;
            if (InfoPanel.Children.Count <= indexOldBgTag + 1) {
              var divid = CopyView<Border>(Line);
              dividsResult[lastResultView] = divid;
              InfoPanel.Children.Add(divid);
              InfoPanel.Children.Add(lastResultView);
            } else {
              InfoPanel.Children.Insert(indexOldBgTag, lastResultView);
              var divid = CopyView<Border>(Line);
              dividsResult[lastResultView] = divid;
              InfoPanel.Children.Insert(indexOldBgTag, divid); // 分割线
            }
          } else if (indexLastRead > -1 && Visibility == Visibility.Visible && isBgTag) {
            isNotResize = true;
            isReplace = true;
            if (InfoPanel.Children.Count <= indexLastRead + 1) {
              var divid = CopyView<Border>(Line);
              dividsResult[lastResultView] = divid;
              InfoPanel.Children.Add(divid);
              InfoPanel.Children.Add(lastResultView);
            } else {
              InfoPanel.Children.Insert(indexLastRead, lastResultView);
              var divid = CopyView<Border>(Line);
              dividsResult[lastResultView] = divid;
              InfoPanel.Children.Insert(indexLastRead, divid); // 分割线
            }
          } else {
            InfoPanel.Children.Insert(0, lastResultView);
            var divid = CopyView<Border>(Line);
            dividsResult[lastResultView] = divid;
            InfoPanel.Children.Insert(0, divid); // 分割线
          }

          if (!isCtrlF) lastDoc = lastResultView;
          if (lastSameTag != null) {
            removeResult(lastSameTag);
            refreshVisibleReplacement = IsVisible && !isOpen;
            if (refreshVisibleReplacement) {
              Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => RefreshResultHeight(lastResultView)));
            }
          }

          if (hasState && (result.Tag == null || result.Tag.Trim().IsEmpty())) {
            var n = resultMd5Counts[md5] + 1 + "";
            ResultStateGlobal.Text = n;
            InfoPanel.Children.Remove(ResultStateGlobal);
            InfoPanel.Children.Insert(0, ResultStateGlobal);
            ResultStateGlobal.Visibility = Visibility.Hidden;
            ResultStateGlobal.Visibility = Visibility.Visible;
            if (countBoxLast != null) {
              countBoxLast.Visibility = Visibility.Visible;
            }

            if (resultMd5CountBoxes.ContainsKey(md5)) {
              InfoPanel.Children.Remove(resultMd5CountBoxes[md5]);
            }

            lastResultView.Padding = new Thickness(lastResultView.Padding.Left, 5, n.Length * 6 + 16, 5);
            var countBox = GetResultStateBox(n);

            InfoPanel.Children.Insert(0, countBox);
            countBox.Visibility = Visibility.Hidden;
            countBoxLast = countBox;
            resultMd5CountBoxes[md5] = countBox;
          }


          if (md5 != null) {
            resultMd5s[md5] = lastResultView;
            if (!resultMd5Counts.ContainsKey(md5)) {
              resultMd5Counts[md5] = 0;
            }
          }


          // 滚动到顶部
          if (reusltScrollViewer == null) {
            reusltScrollViewer = FindVisualChildItem<ScrollViewer>(ResultPanel, "ResultScorll");
          }

          if (!isReplace) {
            reusltScrollViewer?.ScrollToVerticalOffset(0);
          }
        }

        HideDoubleLine();
        timing?.Mark("result-panel-end", panelStarted);
      });
      if (refreshVisibleReplacement) return;
      if (isBgTag && indexOldBgTag != 0 && !isOpen) return;

      Runner.aThread = () => {
        if (isNotResize && !isOpen && indexOldBgTag != 0) return;
        if (isOpen || ((!result.IsLaterDisplay || IsVisible) &&
                       DateTime.Now.Subtract(lastDoubleF13).TotalMilliseconds > 1500)) {
          ResizeResultView(afterShow, !result.IsLaterDisplay, timing);
        } else timing?.Mark("result-display-deferred");
      };
    }


    private void LastResultView_GotFocus(object sender, RoutedEventArgs e) {
      Runner.aThread = () => {
        Thread.Sleep(300);
        var isDoubleClick = DateTime.Now.Subtract(doubleClickTime).TotalMilliseconds < 400;
      };
    }

    Action afterShow_;
    bool isWillShow = false;

    private void ResizeResultView(Action afterShow = null, bool isShow = false, InputTiming timing = null) {
      var queued = timing?.Mark(isShow ? "result-resize-show-queued" : "result-resize-deferred-queued") ?? 0;
      isWillShow = isWillShow || isShow;
      if (afterShow != null) {
        afterShow_ = afterShow;
      }

      F.Debounce(100, () => {
        var fired = timing?.Mark("result-resize-fired", queued) ?? 0;
        F.RunUI(() => {
          var started = timing?.Mark("result-resize-ui-start", fired) ?? 0;
          ToMiddle();
          ResizeResultView_();
          var isVisible = IsVisible;
          if (isWillShow) {
            var taskbarScreen = !isVisible && isOpen ? GetWakeTaskbarScreen() : null;
            isOpen = false;
            isWillShow = false;
            ShowWithSearchSource();
            if (taskbarScreen != null) CenterOnTaskbarScreen(taskbarScreen);
            CmdTextBox.Focus();
          }

          if (!isVisible) {
            afterShow_?.Invoke();
            afterShow_ = null;
            AfterShow();
          }
          timing?.Mark("result-layout-show-end", started);
        });
      });
    }

    /// <summary>Finds the monitor of the primary or secondary taskbar that had focus before the wake.</summary>
    private static Screen GetWakeTaskbarScreen() {
      var hwnd = App.LastWindowHwnd;
      if (hwnd == IntPtr.Zero) return null;
      var className = WindowApi.GetClassName(hwnd);
      return className == "Shell_TrayWnd" || className == "Shell_SecondaryTrayWnd" ? Screen.FromHandle(hwnd) : null;
    }

    /// <summary>Centers the measured window in the taskbar monitor's usable area using physical pixels.</summary>
    private void CenterOnTaskbarScreen(Screen screen) {
      UpdateLayout();
      var bounds = new WindowApi.RECT();
      if (!WindowApi.GetWindowRect(Hwnd, ref bounds)) return;
      var area = screen.WorkingArea;
      var x = area.Left + Math.Max(0, (area.Width - (bounds.Right - bounds.Left)) / 2);
      var y = area.Top + Math.Max(0, (area.Height - (bounds.Bottom - bounds.Top)) / 2);
      if (!WindowApi.MoveWindowOnly(Hwnd, x, y)) return;
      left = limitLeft = x;
      top = limitTop = y;
      topFromMouseRight = 0;
    }


    // F12 owns its own delayed launch, not the ordinary shared isWillShow/afterShow_ state.
    private void ResizeResultView(FastStatusDisplay display, Action shown) {
      F.Debounce(100, () => F.RunUI(() => RunFastStatus(display, () => {
        if (!FastStatusIsCurrent(display)) return;
        if (FastStatusInteractionBusy()) { ResizeResultView(display, shown); return; }
        ToMiddle();
        if (!FastStatusIsCurrent(display)) return;
        ResizeResultView_();
        if (!FastStatusIsCurrent(display)) return;
        var isVisible = IsVisible;
        isOpen = false;
        ShowWithSearchSource();
        if (!FastStatusIsCurrent(display) || !IsVisible) return;
        CmdTextBox.Focus();
        if (!FastStatusIsCurrent(display) || !IsVisible) return;
        if (!isVisible) {
          var previousLifecycle = fastStatusAfterShow;
          fastStatusAfterShow = display;
          try { AfterShow(() => FastStatusIsCurrent(display)); } finally { fastStatusAfterShow = previousLifecycle; }
          if (!IsVisible) { CancelFastStatus(); return; }
        }
        if (FastStatusIsCurrent(display) && IsVisible) shown();
      })));
    }

    private double BorderHeith => WindowSurface.Margin.Top + WindowSurface.Margin.Bottom +
                                  Border4.BorderThickness.Top + Border4.BorderThickness.Bottom;

    /// <summary>Grows a visible replaced result only when its bottom is clipped and screen space remains.</summary>
    private void RefreshResultHeight(RichTextBox view) {
      if (!IsVisible || WindowState == WindowState.Maximized || view == null ||
          !InfoPanel.Children.Contains(view) || reusltScrollViewer == null ||
          MainGrid.ActualHeight * ratio >= maxHeight - 1) return;
      UpdateLayout();
      var bottom = view.TranslatePoint(new Point(0, view.ActualHeight), InfoPanel).Y;
      if (bottom <= reusltScrollViewer.VerticalOffset + reusltScrollViewer.ViewportHeight + 1) return;
      ResizeResultView_();
    }

    /// <summary>
    /// 调整窗口 大小
    /// </summary>
    private void ResizeResultView_() {
      var decision = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
        Operation = FastContracts.LayoutOperation.ResizeResults,
        ResultHeights = nonShowResults.Values.Concat(showResults.Values).Select(view => view.ActualHeight)
          .Concat(temporaryInfoPanel == null ? new double[0] : new[] { temporaryInfoPanel.ActualHeight }).ToArray(),
        CurrentScreen = CurrentLayoutScreen(),
        InputPanelHeight = InputControl.ActualHeight, CommandsHeight = CmdsPanel.ActualHeight,
        BorderHeight = BorderHeith
      });
      if (decision.ResultHeight <= 0) return;
      if (decision.ApplyResultHeight) ResultScorllMain.MaxHeight = decision.ResultMaxHeight;

      ToMiddle();

      if (topFromMouseRight != 0 && Top != topFromMouseRight) {
        var anchor = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
          Operation = FastContracts.LayoutOperation.AnchorResults,
          CurrentScreen = CurrentLayoutScreen(), ActualHeight = ActualHeight,
          MouseAnchorTop = topFromMouseRight, MouseAnchorLeft = leftFromMouseRight
        });
        if (anchor.MoveToMouseAnchor) {
          Top = anchor.Top;
          Left = anchor.Left;
        }
      }
    }


    /// <summary>
    /// 查找View 主要用于不方便定位的
    /// </summary>
    /// <typeparam name="ChildItem"></typeparam>
    /// <param name="obj"></param>
    /// <param name="name"></param>
    /// <returns></returns>
    private static ChildItem FindVisualChildItem<ChildItem>(DependencyObject obj, string name)
      where ChildItem : FrameworkElement {
      if (null != obj) {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(obj); i++) {
          DependencyObject child = VisualTreeHelper.GetChild(obj, i);
          if (child != null && child is ChildItem && (child as ChildItem).Name.Equals(name)) {
            return (ChildItem)child;
          } else {
            ChildItem childOfChild = FindVisualChildItem<ChildItem>(child, name);
            if (childOfChild != null && childOfChild is ChildItem && (childOfChild as ChildItem).Name.Equals(name)) {
              return childOfChild;
            }
          }
        }
      }

      return null;
    }

    private TextBlock GetResultStateBox(string text) {
      var box = CopyView<TextBlock>(ResultState);
      box.Text = text;

      return box;
    }

    /// <summary>Connects the result document to the main window's selection and source actions.</summary>
    private RichTextBox GetResultBox(string title, string text, string textColor, bool isPlainText = false) {
      string fromFile = null;
      if (!isPlainText) text = F.RemoveFromFileTag(text, out fromFile);
      var richTextBox = CreateResultView(title, text, isPlainText);
      F.RunUI(() => {
        AttachResultHandlers(richTextBox);
        richTextBox.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, textColor);
        if (fromFile != null) {
          if (!pathsOfTextBox.TryGetValue(richTextBox, out _)) {
            pathsOfTextBox.Add(richTextBox, fromFile);
          }

          richTextBox.PreviewMouseDown += (a, b) => {
            if (F.hasCtrl()) F.gotoFile(fromFile);
          };
        }
      });
      lastBox = richTextBox;

      return richTextBox;
    }

    /// <summary>Keeps match markers at the original origin and makes the existing label inlines the source link.</summary>
    private static void FormatInputMatches(RichTextBox box) {
      var document = box.Document;
      var table = document.Blocks.OfType<Table>().LastOrDefault();
      if (table == null || table.Columns.Count != 3) return;
      var rows = table.RowGroups.SelectMany(group => group.Rows.Cast<TableRow>()).ToArray();
      if (rows.Length == 0 || rows.Any(row => row.Cells.Count != 3 ||
          row.Cells[1].Blocks.FirstBlock != null && !(row.Cells[1].Blocks.FirstBlock is Paragraph)) ||
          new TextRange(rows[0].Cells[0].ContentStart, rows[0].Cells[0].ContentEnd).Text.Trim() != IconFont.ok) return;
      var indent = table.Margin.Left;
      table.Margin = new Thickness(0, table.Margin.Top, table.Margin.Right, table.Margin.Bottom);
      table.Columns[0].Width = new GridLength(indent);
      table.Columns.RemoveAt(2);
      foreach (var row in rows) {
        var markerPadding = row.Cells[0].Padding;
        row.Cells[0].Padding = new Thickness(0, markerPadding.Top, 0, markerPadding.Bottom);
        var labelPadding = row.Cells[1].Padding;
        row.Cells[1].Padding = new Thickness(0, labelPadding.Top, labelPadding.Right, labelPadding.Bottom);
        var source = findVisualChildren<Hyperlink>(row.Cells[2]).FirstOrDefault(link =>
          link.NavigateUri?.OriginalString.StartsWith("@goto ", StringComparison.Ordinal) == true);
        if (source != null && row.Cells[1].Blocks.FirstBlock is Paragraph paragraph) {
          var inlines = paragraph.Inlines.Cast<Inline>().ToArray();
          source.SiblingInlines.Remove(source);
          source.Inlines.Clear();
          paragraph.Inlines.Clear();
          source.Inlines.AddRange(inlines);
          source.ToolTip = null;
          paragraph.Inlines.Add(source);
        }
        row.Cells.RemoveAt(2);
      }
      var last = rows[rows.Length - 1];
      if (rows.Length > 1 && last.Cells.Cast<TableCell>().All(cell =>
          string.IsNullOrWhiteSpace(new TextRange(cell.ContentStart, cell.ContentEnd).Text)))
        ((TableRowGroup)last.Parent).Rows.Remove(last);
      FitInputMatches(box, table);
    }

    /// <summary>Recompute the page after the source column is removed, preserving the label's line breaks.</summary>
    private static void FitInputMatches(RichTextBox box, Table matches) {
      var document = box.Document;
      if (double.IsNaN(document.PageWidth) || !matches.Columns[1].Width.IsAbsolute) return;
      // The renderer budgets a multi-line label as one string. Measure its displayed lines instead.
      box.FontSize = MarkdownRenderer.fontSize;
      box.SetResourceReference(System.Windows.Controls.Control.FontFamilyProperty, "AppFontFamily");
      double labelWidth = 0;
      foreach (var row in matches.RowGroups.SelectMany(group => group.Rows.Cast<TableRow>())) {
        var cell = row.Cells[1];
        if (cell.Blocks.Count != 1 || !(cell.Blocks.FirstBlock is Paragraph label) ||
            findVisualChildren<InlineUIContainer>(label).Any()) return;
        var text = new TextRange(label.ContentStart, label.ContentEnd).Text;
        labelWidth = Math.Max(labelWidth, MeasureResultText(document, text));
      }
      labelWidth = Math.Min(matches.Columns[1].Width.Value, Math.Ceiling(labelWidth + 24));
      double width = matches.Columns[0].Width.Value + labelWidth;
      foreach (var block in document.Blocks) {
        if (block == matches) continue;
        var margin = block.Margin;
        double inset = double.IsNaN(margin.Left) ? 0 : margin.Left + margin.Right;
        if (block is Table table) {
          if (table.Columns.Any(column => !column.Width.IsAbsolute)) return;
          width = Math.Max(width, table.Columns.Sum(column => column.Width.Value) + inset);
        } else if (block is Paragraph paragraph) {
          if (findVisualChildren<InlineUIContainer>(paragraph).Any()) return;
          var text = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
          width = Math.Max(width, MeasureResultText(document, text) + inset);
        } else {
          return;
        }
      }
      var padding = document.PagePadding;
      double pageWidth = width + (double.IsNaN(padding.Left) ? 0 : padding.Left + padding.Right) + 16;
      if (pageWidth >= document.PageWidth) return;
      matches.Columns[1].Width = new GridLength(labelWidth);
      document.PageWidth = Math.Ceiling(pageWidth);
      box.MaxWidth = document.PageWidth + box.Padding.Left + box.Padding.Right;
    }

    /// <summary>Connects mouse and selection handling once the result becomes interactive.</summary>
    internal void AttachResultHandlers(RichTextBox box, System.Windows.Input.MouseEventHandler mouseMove = null) {
      box.PreviewMouseLeftButtonUp += RichBox_OnLeftUp;
      box.MouseMove += mouseMove ?? RichBox_OnMouseMove;
      box.AddHandler(System.Windows.Input.Mouse.QueryCursorEvent, new QueryCursorEventHandler(ResultBox_OnQueryCursor), true);
      box.PreviewMouseDoubleClick += RichBox_OnPreviewMouseDoubleClick;
      box.SelectionChanged += RichBox_OnSelectionChanged;
    }

    RichTextBox lastBox = null;
    public ConditionalWeakTable<RichTextBox, string> pathsOfTextBox = new ConditionalWeakTable<RichTextBox, string>();

    public static IEnumerable<T>
      findVisualChildren<T>(
        object obj
      )
      where T : class {
      if (obj == null)
        yield break;

      if (obj is T t)
        yield return t;

      switch (obj) {
        case FlowDocument doc:

          foreach (var block in doc.Blocks) {
            foreach (
              var x
              in findVisualChildren<T>(block)
            ) {
              yield return x;
            }
          }

          break;

        case Section section:

          foreach (var block in section.Blocks) {
            foreach (
              var x
              in findVisualChildren<T>(block)
            ) {
              yield return x;
            }
          }

          break;

        case Paragraph p:

          foreach (var inline in p.Inlines) {
            foreach (
              var x
              in findVisualChildren<T>(inline)
            ) {
              yield return x;
            }
          }

          break;

        case Span span:

          foreach (var inline in span.Inlines) {
            foreach (
              var x
              in findVisualChildren<T>(inline)
            ) {
              yield return x;
            }
          }

          break;

        case InlineUIContainer ui:

          if (ui.Child != null) {
            foreach (
              var x
              in findVisualChildren<T>(ui.Child)
            ) {
              yield return x;
            }
          }

          break;

        case AnchoredBlock block:

          foreach (
            var x
            in findVisualChildren<T>(block.Blocks)
          ) {
            yield return x;
          }

          break;

        case BlockCollection blocks:

          foreach (var block in blocks) {
            foreach (
              var x
              in findVisualChildren<T>(block)
            ) {
              yield return x;
            }
          }

          break;

        case InlineCollection inlines:

          foreach (var inline in inlines) {
            foreach (
              var x
              in findVisualChildren<T>(inline)
            ) {
              yield return x;
            }
          }

          break;

        case List list:

          foreach (var item in list.ListItems) {
            foreach (
              var x
              in findVisualChildren<T>(item)
            ) {
              yield return x;
            }
          }

          break;

        case ListItem item:

          foreach (var block in item.Blocks) {
            foreach (
              var x
              in findVisualChildren<T>(block)
            ) {
              yield return x;
            }
          }

          break;

        case Table table:

          foreach (var rg in table.RowGroups) {
            foreach (
              var x
              in findVisualChildren<T>(rg)
            ) {
              yield return x;
            }
          }

          break;

        case TableRowGroup rg:

          foreach (var row in rg.Rows) {
            foreach (
              var x
              in findVisualChildren<T>(row)
            ) {
              yield return x;
            }
          }

          break;

        case TableRow row:

          foreach (var cell in row.Cells) {
            foreach (
              var x
              in findVisualChildren<T>(cell)
            ) {
              yield return x;
            }
          }

          break;

        case TableCell cell:

          foreach (var block in cell.Blocks) {
            foreach (
              var x
              in findVisualChildren<T>(block)
            ) {
              yield return x;
            }
          }

          break;

        case Visual visual:

          int count =
            VisualTreeHelper
              .GetChildrenCount(visual);

          for (int i = 0; i < count; i++) {
            var child =
              VisualTreeHelper
                .GetChild(visual, i);

            foreach (
              var x
              in findVisualChildren<T>(child)
            ) {
              yield return x;
            }
          }

          break;

        case Visual3D visual3D:

          int count3D =
            VisualTreeHelper
              .GetChildrenCount(visual3D);

          for (int i = 0; i < count3D; i++) {
            var child =
              VisualTreeHelper
                .GetChild(visual3D, i);

            foreach (
              var x
              in findVisualChildren<T>(child)
            ) {
              yield return x;
            }
          }

          break;
      }
    }

    public RichTextBox lastDoc = null;

    /// <summary>Uses one read-only result template for Markdown, images and literal content.</summary>
    private RichTextBox CreateResultView(string title, string text, bool literal = false) {
      text = F.TrimMessageEnd(text);
      if (!string.IsNullOrWhiteSpace(title) && title.Contains("\n")) {
        title = Regex.Replace(title, @"\r?\n", " ");
      }

      int width = 0;
      var original = text;
      if (!literal) {
        text = F.handleImage(text);
        if (!text.StartsWith(F.ImageStreamStarts) && !text.StartsWith("<FlowDocument")) {
          original = text = F.clip(text);
          var source = text.StartsWith("   ") && !title.IsEmpty()
            ? Regex.Replace(text, @"(?<=(\r?\n|^)) {3}", "")
            : text;
          var rendered = F.toMarkdown(source);
          if (F.IsXml(rendered)) text = rendered;
          else literal = true;
        }
      }

      RichTextBox rbox = null;
      F.RunUI(() => {
        rbox = CopyView<RichTextBox>(RichBox);
        rbox.MaxWidth = MarkdownRenderer.MaxWidth;
        TextBlock.SetLineHeight(rbox, MarkdownRenderer.lineHeight);
        if (literal) {
          SetLiteralResult(rbox, title, original);
        } else if (text.StartsWith(F.ImageStreamStarts)) {
          TextRange documentTextRange = new TextRange(rbox.Document.ContentStart,
            rbox.Document.ContentEnd);

          using (
            MemoryStream ms =
            new MemoryStream(Convert.FromBase64String(text.Substring(F.ImageStreamStarts.Length)))) {
            ms.Position = 0;
            documentTextRange.Load(ms, DataFormats.XamlPackage);
          }

          var xml = XamlWriter.Save(rbox.Document);

          var xmlStr = xml.ReplaceFirst(">",
            $"><Paragraph><Span>{XamlWriter.Save($"{title}\n")}</Span></Paragraph>");
          xmlStr = MarkdownRenderer.FormatImageXml(xmlStr);
          var matches = Regex.Matches(xmlStr, "(?<=Width=\")\\d+(?=\")");
          if (matches.Count > 0) {
            width = int.Parse(matches[0].Value);
          }

          xmlStr = ImageHandle(xmlStr);
          try {
            rbox.Document = XamlReader.Parse(xmlStr) as FlowDocument;
            PrepareResultImages(rbox.Document);
            if (width > 0) rbox.MaxWidth = width + 50;
            rbox.UpdateDefaultStyle();
          } catch (Exception e) {
            Log.Error(e);
            SetLiteralResult(rbox, title, original);
          }
        } else {
          text = MarkdownRenderer.FormatXml(text);
          var xmlStr = text;
          if (!string.IsNullOrWhiteSpace(title)) {
            var matches = Regex.Matches(xmlStr, "(?<=PageWidth=\")\\d+(?=\")");
            if (matches.Count > 0) {
              width = int.Parse(matches[0].Value);
              if (width < 750 && MarkdownRenderer.getWidth(title) > width) {
                width = 750;
              }
            }

            var t = $"><Paragraph Margin=\"0,0,0,8\"><Span xml:space=\"preserve\" Foreground=\"{MarkdownRenderer.grey}\">";
            var lines = Regex.Split(F.Wrap(title, 100), @"\r?\n");
            for (var i = 0; i < F.size(lines); i++) {
              var e = lines[i];
              if (i > 0) {
                t +=
                  $"<LineBreak /><Border BorderThickness=\"0\" CornerRadius=\"0\" Background=\"{MarkdownRenderer.grey}\" Width=\"20\"></Border>";
              }

              t += $"<Span>{XamlWriter.Save($"{e}")}</Span>";
            }

            t += "</Span></Paragraph>";
            xmlStr = text.ReplaceFirst(">", t);
            if (width == 750) {
              xmlStr = new Regex(@"(?<=PageWidth="")\d+(?="")").Replace(xmlStr, "750", 1);
            }
          }

          // 标签上边缘被遮住
          var regex = new Regex(@"(?<=^.*?<(Paragraph|Table) ).*?(?=>)");
          var match = regex.Match(xmlStr);
          while (match.Success) {
            var all = match.Value;
            all = Regex.Replace(all, @"(?<=Padding=""\d+,)(0|1)(?=,)", "2");
            if (all == match.Value) {
              all = Regex.Replace(all, @"(?<=Padding="")(?="")", "0,2,0,0");
            }

            if (all == match.Value) {
              all = Regex.Replace(all, @"(?<=Padding="")(?<old>(0|1))(?="")", "${old},2,${old},${old}");
            }

            if (all != match.Value) {
              xmlStr = xmlStr.ReplaceFirst(match.Value, all);
            }

            break;
          }

          try {
            rbox.Document = XamlReader.Parse(xmlStr) as FlowDocument;
            if (xmlStr.Contains("<Image ")) PrepareResultImages(rbox.Document);
            if (width > 0) rbox.MaxWidth = width + 50;
            var xml = rbox.Document;
            F.handleDocment(xml, formulaChanged: () => {
              if (IsVisible && rbox.IsLoaded && ReferenceEquals(rbox.Document, xml)) ResizeResultView();
            });
            if (DateTime.Now.Subtract(MarkdownRenderer.timeLoading).TotalMilliseconds < 5000) {
              foreach (
                var cc
                in findVisualChildren<ContentControl>(
                  rbox.Document
                )
              ) {
                if ((string)cc.Tag == "loading") {
                  cc.Style =
                    FindResource("loading_dots")
                      as Style;
                }
              }
            }
          } catch (Exception e) {
            Log.ErrorOnlyLog(e);
            SetLiteralResult(rbox, title, original);
          }
        }
      });
      return rbox;
    }

    /// <summary>Limit the first layout pass to the actual text width, even before the box is attached.</summary>
    private static void SetLiteralResult(RichTextBox box, string title, string text) {
      box.FontSize = MarkdownRenderer.fontSize;
      box.SetResourceReference(System.Windows.Controls.Control.FontFamilyProperty, "AppFontFamily");
      box.MaxWidth = MarkdownRenderer.MaxWidth;
      box.Document = CreateLiteralDocument(title, text);
      SizeLiteralDocument(box);
      box.MaxWidth = box.Document.PageWidth + box.Padding.Left + box.Padding.Right;
    }

    /// <summary>Constrain the document to its natural width so a short result does not fill the stack.</summary>
    internal static void SizeLiteralDocument(RichTextBox box) {
      var document = box.Document;
      var paragraph = (Paragraph)document.Blocks.FirstBlock;
      var margin = paragraph.Margin;
      double inset = double.IsNaN(margin.Left) ? 0 : margin.Left + margin.Right;
      double padding = box.Padding.Left + box.Padding.Right;
      double textWidth = MeasureResultText(document, ((Run)paragraph.Inlines.FirstInline).Text);
      double width = Math.Ceiling(textWidth + inset + 24);
      document.PageWidth = Math.Max(box.MinWidth - padding, Math.Min(box.MaxWidth - padding, width));
    }

    /// <summary>Measure the longest unwrapped line using the result document's font.</summary>
    private static double MeasureResultText(FlowDocument document, string text) {
      var measure = new TextBlock {
        Text = text,
        FontFamily = document.FontFamily,
        FontSize = document.FontSize,
        FontWeight = document.FontWeight,
        FontStyle = document.FontStyle
      };
      measure.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
      return measure.DesiredSize.Width;
    }

    /// <summary>Keep untrusted diagnostics and non-Markdown text literal, including whitespace.</summary>
    internal static FlowDocument CreateLiteralDocument(string title, string text) {
      bool hasTitle = !string.IsNullOrEmpty(title);
      var content = hasTitle ? $"{title}\n{text}" : text;
      var paragraph = new Paragraph(new Run(content));
      var document = new FlowDocument(paragraph) { PagePadding = new Thickness(0) };
      bool hasIcon = F.HasIcon(hasTitle ? title : text);
      // Reserve the icon column visually so copying and searching still use the original text.
      if (hasIcon) {
        int bodyStart = hasTitle ? 0 : text.IndexOfAny(new[] { '\r', '\n' }) + 1;
        while (bodyStart < text.Length && (text[bodyStart] == '\r' || text[bodyStart] == '\n'))
          bodyStart++;
        bool indented = bodyStart < text.Length && (text[bodyStart] == '\t' || text[bodyStart] == '\u3000' ||
          string.CompareOrdinal(text, bodyStart, "   ", 0, 3) == 0);
        if (!indented) {
          paragraph.Margin = new Thickness(MarkdownRenderer.marginLeft, 0, 5, 0);
          paragraph.TextIndent = -MarkdownRenderer.marginLeft;
        }
      } else if (!hasTitle) {
        // Match the Markdown body column at the active display scale.
        double left = text.Contains("•") || text.Contains("●") ? MarkdownRenderer.marginLeft / 3.0 : MarkdownRenderer.marginLeft;
        paragraph.Margin = new Thickness(left, 0, 5, 0);
      }
      if (hasIcon || HasLineIndentation(content))
        document.SetResourceReference(FlowDocument.FontFamilyProperty, "CodeFontFamily");
      return document;
    }

    /// <summary>Recognizes nonblank space-indented lines without allocating per-line strings.</summary>
    private static bool HasLineIndentation(string text) {
      var indentation = 0;
      foreach (var character in text) {
        if (character == '\r' || character == '\n') {
          indentation = 0;
        } else if (character == ' ' || character == '\u3000' || character == '\t') {
          if (indentation >= 0) indentation = Math.Min(2, indentation + (character == '\t' ? 2 : 1));
        } else {
          if (indentation >= 2) return true;
          indentation = -1;
        }
      }
      return false;
    }


    /// <summary>Keep native-size note bitmaps independent of the window's default enlargement.</summary>
    private static void PrepareResultImages(FlowDocument document) {
      foreach (var block in findVisualChildren<BlockUIContainer>(document)) {
        if (!(block.Child is Image image) || !(image.Source is BitmapSource bitmap)) continue;
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        if (image.Width != bitmap.PixelWidth ||
            image.Height != bitmap.PixelHeight || !image.LayoutTransform.Value.IsIdentity) continue;

        // Apply once on document creation. Monitor DPI and Ctrl+wheel still scale the entire view.
        var scale = 1.0 / DefaultWindowEnlargement;
        image.LayoutTransform = new ScaleTransform(scale, scale);
        image.SnapsToDevicePixels = true;
      }
    }

    const string toImageStr = "RenderOptions.BitmapScalingMode=\"NearestNeighbor\" UseLayoutRounding=\"True\"";

    private static string ImageHandle(string xmlStr) {
      var images = Regex.Matches(xmlStr,
        "<Image [^<>]+>");

      foreach (var im in images) {
        var iStr = im.ToString();
        if (!iStr.Contains(toImageStr)) {
          var iStr_ = $"<Image {toImageStr} {iStr.Substring(7)}";
          xmlStr = xmlStr.ReplaceAll(iStr, iStr_);
        }
      }


      return xmlStr;
    }

    #endregion

    #region 热键

    // f24 ➞ CapsLock
    // f23 ➞ rightAlt
    // f22 ➞ rightCtrl
    // f20 ➞ apps (菜单键)
    // f19 ➞ rightWin
    int ctrlSpace,
      f24,
      f22,
      shiftF15,
      altF13,
      ctrlF13,
      shiftF13,
      f23,
      shiftSpace,
      tab,
      ctrlShiftA;


    //    public void HotKeyRegister() {
    //      if (!isHotKeyRegisterCtrlJ) {
    //        isHotKeyRegisterCtrlJ = !isHotKeyRegisterCtrlJ;
    //
    //        //默认 Ctrl+J
    //        var keyModifiers = HotKeySource.KeyModifiers.Ctrl;
    //        var firstKey = Keys.J;
    //
    //
    //        if (Settings.HotKey != null) {
    //          var nKeyModifiers = HotKeySource.KeyModifiers.Ctrl;
    //          var hasShift = false;
    //          var hasCtrl = false;
    //          var hasAlt = false;
    //          var keys = Settings.HotKey.ToUpper().Split(spaceChar);
    //          if (keys.Contains("CTRL")) {
    //            hasCtrl = true;
    //          }
    //
    //          if (keys.Contains("SHIFT")) {
    //            hasShift = true;
    //          }
    //
    //          if (keys.Contains("ALT")) {
    //            hasAlt = true;
    //          }
    //
    //          if (hasCtrl && hasShift && hasAlt) {
    //            nKeyModifiers = HotKeySource.KeyModifiers.Ctrl | HotKeySource.KeyModifiers.Shift |
    //                            HotKeySource.KeyModifiers.Alt;
    //          } else if (hasCtrl && hasShift) {
    //            nKeyModifiers = HotKeySource.KeyModifiers.Ctrl | HotKeySource.KeyModifiers.Shift;
    //          } else if (hasCtrl && hasAlt) {
    //            nKeyModifiers = HotKeySource.KeyModifiers.Ctrl | HotKeySource.KeyModifiers.Alt;
    //          } else if (hasShift && hasAlt) {
    //            nKeyModifiers = HotKeySource.KeyModifiers.Shift | HotKeySource.KeyModifiers.Alt;
    //          } else if (hasCtrl) {
    //            nKeyModifiers = HotKeySource.KeyModifiers.Ctrl;
    //          } else if (hasShift) {
    //            nKeyModifiers = HotKeySource.KeyModifiers.Shift;
    //          } else if (hasAlt) {
    //            nKeyModifiers = HotKeySource.KeyModifiers.Alt;
    //          }
    //
    //
    //          foreach (var key in keys) {
    //            if (key != "CTRL" && key != "SHIFT" && key != "ALT") {
    //              var o = InputKeys.GetKeys(key);
    //              if (o != null && (hasCtrl || hasShift || hasAlt)) //快捷键有效才改变默认
    //              {
    //                keyModifiers = nKeyModifiers;
    //                firstKey = (Keys)o;
    //              }
    //
    //              break;
    //            }
    //          }
    //        }
    //
    //        ctrlJ = HotKey.Register(this, keyModifiers, firstKey, HotKeyHandler);
    //      }
    //    }


    public bool isHotKeyRegisterTab;

    /// <summary>
    /// 切换窗口 ➞ 注册 tab 热键
    /// </summary>
    public void RegisterTabWhenWindowChanged() {
      var topTitle = WindowApi.GetTitle(WindowApi.GetForegroundWindow());
      topTitle = F.simpleWindowTitle(topTitle);
      if (ShiftSpace.tabPositions != null &&
          ShiftSpace.tabPositions.ContainsKey(topTitle) &&
          ShiftSpace.tabPositions[topTitle] != null &&
          ShiftSpace.tabPositions[topTitle].Count > 0) {
        RegisterTab();
      } else {
        UnRegisterTab();
      }
    }

    public void RegisterTab() {
      Dispatcher.Invoke(() => {
        if (tab != 0) {
          UnRegisterTab();
        }

        tab = HotKey.Register(this, HotKeySource.KeyModifiers.None, Keys.Tab, HotKeyHandler);
        isHotKeyRegisterTab = true;
      });
    }

    public void UnRegisterTab() {
      Dispatcher.Invoke(() => {
        isHotKeyRegisterTab = false;
        HotKey.UnRegister(this, tab);
        tab = 0;
      });
    }


    private string explorer;
    private int minMarginToScreen = 15; //该窗口距屏幕边缘最小值

    public bool isOpenPassive; // 该窗口被动打开 失去焦点关闭

    public DateTime lastPressF13 = DateTime.Now;
    DateTime lastPressF14 = DateTime.Now;
    private long f14Index = 0;
    private const short doubleDelay = 240; // ms


    public DateTime lastHasPerfectMatchTime = DateTime.MinValue; // js 上一次有完美匹配命令时间

    private string urlReg = @"(https?|ftp|file):\/\/[-A-Za-z0-9+&@#/%?=~_|!:,.;]+[-A-Za-z0-9+&@#/%=~_|]";


    void funJsCmd(string cmdStr) {
      var cmds = cmdStr.Split(spaceChar);
      var cmdName = cmds[0];
      //执行有统计过的js+参数   ↑↑
      var jsFile = Path.Combine(Settings.NodeProjectRoot, "cmd", cmdName + ".js");
      if (File.Exists(jsFile)) {
        Runner.aThread = () => {
          var args = "";
          if (cmds.Length > 1) {
            args = cmdStr.Substring(cmdName.Length);
          }

          var jsCmd = new JsCmdBean {
            file = jsFile,
            arguments = args,
            clipboard = MainWindow.LastClipbaordContent
          };

          GrpcMessageBus.Publish(Channels.ToRunJsCmd, Json.ToJson(jsCmd));
        };
      }
    }

    /// <summary>Registers or removes Ctrl+Space after a settings change.</summary>
    internal bool UpdateCtrlSpaceHotkey(bool enabled) {
      if (enabled && ctrlSpace == 0)
        ctrlSpace = HotKey.Register(this, HotKeySource.KeyModifiers.Ctrl, Keys.Space, HotKeyHandler);
      else if (!enabled && ctrlSpace != 0) {
        HotKey.UnRegister(this, ctrlSpace);
        ctrlSpace = 0;
      }
      return !enabled || ctrlSpace != 0;
    }

    /// <summary>Registers or removes the persistent selection shortcut after a settings change.</summary>
    internal bool UpdateShiftF13Hotkey(bool enabled) {
      if (enabled && shiftF13 == 0)
        shiftF13 = HotKey.Register(this, HotKeySource.KeyModifiers.Shift, Keys.F24, HotKeyHandler);
      else if (!enabled && shiftF13 != 0) {
        HotKey.UnRegister(this, shiftF13);
        shiftF13 = 0;
      }
      return !enabled || shiftF13 != 0;
    }

    public void HotKeyHandler(int keyid) {
      InputHook.lastHotkeyTime = DateTime.Now;
      isOpenPassive = false;

      if (keyid == ctrlF13) {
        Runner.aThread = () => {
          string text2 = ctrlC();
        

          if (Regex.IsMatch(text2, urlReg)) {
            Cmd.RunCmd($"start \"\" \"{Regex.Matches(text2, urlReg)[0].Value}\"");
          } else {
            funJsCmd($"s {text2}");
          }
        };
      } else if (keyid == altF13) {
        isOpenByAltF13 = true;
        Open();
        //
        // } else if (keyid==altU) {
        //   PressWithAlt(() => {
        //     Keyboard.Press(Key.Up);
        //     Keyboard.Release(Key.Up);
        //   });
        // } else if (keyid==altD) {
        //   PressWithAlt(() => {
        //     Keyboard.Press(Key.Down);
        //     Keyboard.Release(Key.Down);
        //   });
        // } else if (keyid==altL) {
        //   PressWithAlt(() => {
        //     Keyboard.Press(Key.Left);
        //     Keyboard.Release(Key.Left);
        //   });
        // } else if (keyid==altR) {
        //   PressWithAlt(() => {
        //     Keyboard.Press(Key.Right);
        //     Keyboard.Release(Key.Right);
        //   });
      } else if (keyid == shiftF13) {
        if (!Settings.EnableShiftF13Shortcuts) return;
        // 禅 不受时间限制
        GlobalHook.lastOnlyShiftTime = DateTime.Now;
        GlobalHook.lastUDLRTime = DateTime.Now;
        GlobalHook.isFromShiftF13lastUDLR = true;
      } else if (keyid == tab) {
        ShiftSpace.handleTab();
      } else if (keyid == f24) {
        isOpenPassive = true;
        handleF13();
      } else if (keyid == f22) {
        CtrlW();
      } else if (keyid == shiftF15) {
        CtrlShiftW();
      } else if (keyid == ctrlShiftA) {
        CtrlShiftA();
      } else if (keyid == f23) {
        f14Index++;
        if (DateTime.Now.Subtract(lastPressF14).TotalMilliseconds < doubleDelay) {
          // 双击
          InputKeys.Input("f11");
        } else {
          // 单击
          var lastIndex = f14Index;
          Runner.aThread = () => {
            Thread.Sleep(doubleDelay);
            if (lastIndex == f14Index) {
              Runner.ThreadUI(this, () => { InputKeys.Input("f21"); });
            }
          };
        }

        lastPressF14 = DateTime.Now;
      } else if (keyid == ctrlSpace) {
        //切换输入法
        RunCtrlSpace();
      } else if (keyid == shiftSpace) {
        ShiftSpace.handleShiftSpace();
      } else {
        RunHotkey(keyid);
      }
    }

    public DateTime altEscTime = DateTime.Now;


    public static DateTime lastShiftSpaceTime = DateTime.MinValue;
    public static string lastShiftSpaceTitle;

    public static StringCollection fileDropList;

    public static string getClipText() {
      var t = "";
      try {
        F.ClipThread(() => {
          var files = Clipboard.GetFileDropList();
          if (files.Count > 0) {
            fileDropList = files;
          } else {
            t = Clipboard.GetText();
          }
        });
      } catch (Exception) {
        Thread.Sleep(20);
        return getClipText();
      }

      return t;
    }

    public List<string> positionsInArgStr = new List<string>();


    public string lastInCmdStr;
    public bool isDoubleLastInCmdStr = false;

    public bool canCtrlZ = false;
    private string inputUndoToken;

    /// <summary>Captures the native editor undo boundary before Shift+Space changes the selection.</summary>
    internal void BeginInputUndo() {
      inputUndoToken = null;
      canCtrlZ = false;
      F.ReleaseCtrl();
      if (F.isIdea() && JsGrpcClient.TryBeginInputUndo(out var token)) inputUndoToken = token;
    }


    /// <summary>
    /// Input 撤销输入 一步到位
    /// </summary>
    public void ctrlZ() {
      F.ReleaseCtrl();
      canCtrlZ = false;
      Runner.aThread = () => {
        try {
          ctrlZ_();
        } finally {
          F.reBackCtrl();
        }
      };
    }


    public void ctrlZ_(int n = 0) {
      if (F.isWindowsTerminal()) return; // Never apply editor retry/redo heuristics to a shell.
      if (n == 0 && inputUndoToken != null) {
        var token = inputUndoToken;
        inputUndoToken = null;
        var wait = Stopwatch.StartNew();
        while (ShiftSpace.isShiftSpacing || ShiftSpace.isTabing || CmdBeanHandler.HasPendingInput) {
          if (wait.ElapsedMilliseconds >= 5000) {
            Log.Error(I18n.T("Automatic undo failed"));
            return;
          }
          Thread.Sleep(10);
        }
        if (!JsGrpcClient.TryUndoInput(token)) {
          Log.Error(I18n.T("Automatic undo failed"));
          return;
        }
        clearInputForCopy(true);
        inputForIn.Clear();
        return;
      }
      ctrlZ__();
      Runner.aThread = () => {
        Thread.Sleep(500);
        clearInputForCopy(true);
        inputForIn.Clear();
      };
      Thread.Sleep(50);
      var t = ctrlC(true);
      if (n >= 10) {
        Log.Error(I18n.T("Automatic undo failed"));
        for (var i = 0; i < n; i++) {
          Keyboard.Press(Key.RightCtrl);
          Keyboard.Press(Key.LeftShift);
          Keyboard.Press(Key.Z);
          Keyboard.Release(Key.Z);
          Keyboard.Release(Key.LeftShift);
          Keyboard.Release(Key.RightCtrl);
          Thread.Sleep(50);
        }


        return;
      }

      if (t == lastInCmdStr) {
        if (isDoubleLastInCmdStr) {
          ctrlZ__();
        } else {
          var inputForIn_ = inputForIn.ToString();
          if (!string.IsNullOrWhiteSpace(inputForIn_) && t.EndsWith(inputForIn_)) {
            Keyboard.Press(Key.RightCtrl);
            Keyboard.Press(Key.RightShift);
            Keyboard.Press(Key.Z);
            Keyboard.Release(Key.Z);
            Keyboard.Release(Key.RightShift);
            Keyboard.Release(Key.RightCtrl);
          } else {
            Keyboard.Press(Key.Right);
            Keyboard.Release(Key.Right);
            Runner.aThread = () => {
              Thread.Sleep(500);
              clearInputForCopy(true);
              inputForIn.Clear();
            };
          }
        }
      } else {
        if (!t.Contains("\n") && t.StartsWith(lastInCmdStr)) {
          ctrlZ__();
          t = ctrlC(true);
          if (t.Contains("\n")) {
            if (t.StartsWith(lastInCmdStr)) return;

            string diff = "";
            bool isStartDiff = false;
            for (var i = 0; i < lastInCmdStr.Length; i++) {
              var el = lastInCmdStr[i];
              if (!isStartDiff && t[i] != el) isStartDiff = true;
              if (isStartDiff) diff += el;
            }

            if (diff.Length > 0) InputKeys.Input($"'{diff}'");
          }

          return;
        }

        ctrlZ_(n + 1);
      }
    }

    private static void ctrlZ__() {
      Keyboard.Press(Key.RightCtrl);
      Keyboard.Press(Key.Z);
      Keyboard.Release(Key.Z);
      Keyboard.Release(Key.RightCtrl);
    }

    public static StringBuilder inputForCopy = new StringBuilder();
    public static StringBuilder inputForIn = new StringBuilder();
    public static DateTime timeInputForCopy = DateTime.MinValue;
    public static DateTime timeHandleCopyCmd = DateTime.MinValue;
    public static DateTime timeClearInputForCopy = DateTime.MinValue;


    static bool isNonContinuousInput = false;

    public static void clearInputForCopy(bool isManualInput = false, bool isNonContinuousInput_ = false,
      bool isShiftSpace = false, bool isNavigation = false) {
      if (timeInputForCopy == DateTime.MinValue) {
        if (isManualInput) isNonContinuousInput = isNonContinuousInput_;
        return;
      }

      if (!isNavigation && GlobalHook.lastKeyAlone == Keys.Enter && F.IsTopChineseInput()) {
        if (isManualInput) isNonContinuousInput = isNonContinuousInput_;
        return;
      }

      inputForIn.Clear();
      var hasNotDotLatest = DateTime.Now.Subtract(GlobalHook.lastDotTime).TotalMilliseconds > 2000;
      if (isNonContinuousInput && hasNotDotLatest && isShiftSpace) {
        inputForIn.Append(inputForCopy);
        var now = DateTime.Now;
        timeClearInputForCopy = now;
        Runner.aThread = () => {
          Thread.Sleep(1000);
          if (timeClearInputForCopy == now) {
            inputForIn.Clear();
          }
        };
      }

      if (isManualInput) isNonContinuousInput = isNonContinuousInput_;
      inputForCopy.Clear();
      timeInputForCopy = DateTime.MinValue;
    }


    /// <summary>Checks the live editor selection before executing a buffered copy command.</summary>
    public static void handleCopyCmd(IntPtr targetWindow, DateTime inputTime) {
      try {
        if (targetWindow == IntPtr.Zero || App.mainWindow.Visibility == Visibility.Visible ||
            targetWindow != WindowApi.GetForegroundWindow() || timeInputForCopy != inputTime) return;

        var hasSelection = F.isCodeEditer() &&
          JsGrpcClient.TryGetSelectedText(out var selectedText, selectionOnly: true) && !string.IsNullOrEmpty(selectedText);
        if (App.mainWindow.Visibility == Visibility.Visible ||
            targetWindow != WindowApi.GetForegroundWindow() || timeInputForCopy != inputTime) return;

        if (hasSelection) {
          clearInputForCopy(isNavigation: true);
          var pressCtrl = !F.hasCtrl();
          try {
            if (pressCtrl && !Keyboard.ReplayInput((uint)Keys.RControlKey, 0, 1, true))
              throw new InvalidOperationException("Copy modifier replay failed.");
            if (!Keyboard.ReplayInput((uint)Keys.C, 0, 0, true))
              throw new InvalidOperationException("Copy key replay failed.");
          } finally {
            if (!Keyboard.ReplayInput((uint)Keys.C, 0, 0x80, true))
              Log.Error("Copy key release failed.");
            if (pressCtrl && !Keyboard.ReplayInput((uint)Keys.RControlKey, 0, 0x81, true))
              Log.Error("Copy modifier release failed.");
          }
          return;
        }

        handleCopyCmd_();
      } catch (Exception e) {
        Log.Error(e);
      }
    }

    static void handleCopyCmd_() {
      timeHandleCopyCmd = DateTime.Now;
      F.ReleaseCtrl();
      var cmdStr = inputForCopy.ToString();

      for (var i = 0; i < cmdStr.Length; i++) {
        Keyboard.Press(Key.Back);
        Keyboard.Release(Key.Back);
        Thread.Sleep(50);
      }

      clearInputForCopy();
      copies.Clear();
      indexCopy = -1;
      DB.Remove(Channels.copiesForCopyCmd);

      var cmds = findCopyCmd(cmdStr);

      var max = 6;
      var cmd = runCopyCmds(new List<CmdBean>(cmds.Take(max)), cmdStr);


      var title = string.Format(I18n.T("Matches for [{0}]: {1}"), cmdStr, cmds.Count);
      var info = "";
      var len = cmds.Count <= max ? cmds.Count : max;
      for (var i = 0; i < len; i++) {
        var cmdBean = cmds[i];
        CmdBeanHandler.SetSimpleName(cmdBean);
        var name = cmdBean.NameSimple;
        name = F.sepWithDoubleSpaces(name);
        info += cmdBean == cmd ? "\n" + IconFont.ok + " " : "\n   ";
        info += Regex.Replace(name, @"(\r?\n|\r(?!\n))", "\n   ");
        if (cmdBean.TipSearch != null) {
          info += $" ({cmdBean.TipSearch})";
        }

        if (cmdBean == cmd) {
          info += "\n     —— " + cmdBean.FilePath.Replace(Input.inDir.FullName + "\\", "");
        }
      }

      if (cmds.Count > max) {
        info += "\n   ...";
      }

      var tip = "";
      if (cmd != null && !string.IsNullOrWhiteSpace(cmd.wordsMatch)) {
        var keys = "`" + Regex.Split(cmd.wordsMatch.Trim(), @"[ 　]+").Join("``") + "`";
        tip = $"//{I18n.T("Matched words:")}// {keys}\n\n";
      }


      App.mainWindow.ResultHandler(new ResultBean() {
        Title = $"{IconFont.codeBrackets} {title}",
        Info = tip + info,
        IsLaterDisplay = true,
        Tag = "copyList",
      });

      F.rebackClipboard();

      foreach (var cmdBean in cmds) {
        cmdBean.Arguments = null;
        cmdBean.d = null;
        cmdBean.d2 = null;
        for (var i = 0; i < cmdBean.Has.Length; i++) {
          cmdBean.Has[i] = null;
        }
      }
    }


    static double? d1Copy = null;
    static double? d2Copy = null;
    static Dictionary<string, string> ddCopy = null;


    static CmdBean lastCopyCmd;
    static int indexCopy = -1;

    static List<string> copies = new List<string>();
    public static DateTime lastRunCopyCmd = DateTime.MinValue;
    public static DateTime lastResponseCopyCmd = DateTime.MinValue;

    static CmdBean runCopyCmds(List<CmdBean> cmds, string cmdStr, bool isCtrlW = true) {
      bool isMax = false;
      if (isCtrlW) {
        CtrlW();

        var t = App.mainWindow.ctrlC(true);
        if (string.IsNullOrWhiteSpace(t)) {
          t = App.mainWindow.ctrlC(true);
          if (string.IsNullOrWhiteSpace(t)) {
            t = App.mainWindow.ctrlC(true);
            if (string.IsNullOrWhiteSpace(t)) {
              t = App.mainWindow.ctrlC(true);
            }
          }
        }


        if (!string.IsNullOrWhiteSpace(t)) {
          isMax = copies.Contains(t);
          if (copies.Count > 0) {
            var last = copies.Last();
            bool isChangedSelection = !string.IsNullOrWhiteSpace(last) && !t.Contains(last);
            if (isChangedSelection) {
              return null;
            }
          }

          if (!isMax) {
            var lines = Regex.Split(t, @"\r?\n");
            if (lines.Length < 1000) {
              copies.Add(t);
              indexCopy++;
              DB.AddItemToList(Channels.copiesForCopyCmd, t);
              DB.AddRangeToList(Channels.linesCopiesSuffix + indexCopy, lines.ToList());
              DB.ExpireEntryIn(Channels.copiesForCopyCmd, 3600);
              DB.ExpireEntryIn(Channels.linesCopiesSuffix + indexCopy, 3600);
            } else {
              return null;
            }
          }
        }
      }

      if (!isMax) {
        var cmd = getCopyCmd(cmds, cmdStr);
        if (cmd == null) {
          return null;
        }

        ResultBean r = cmd.Run();
        var hasResponse = DateTime.Now.Subtract(lastResponseCopyCmd).TotalMilliseconds < 500;
        if (r == null && !hasResponse) return null;

        // 无匹配 ➞ 扩大选区
        if (!hasResponse && (r.result == null || !r.result.ContainsKey("ok"))) {
          return runCopyCmds(cmds, cmdStr);
        }

        // 有匹配
        if (hasResponse || (bool)r.result["ok"]) {
          return cmd;
        }
      }

      // 不匹配 ➞ 换
      if (cmds.Count > 1) {
        cmds.RemoveAt(0);
        indexCopy = 0;
        CmdBeanHandler.CountCtrlShiftW = 0;
        return runCopyCmds(cmds, cmdStr, false);
      }

      return null;
    }

    private static CmdBean getCopyCmd(List<CmdBean> cmds, string cmdStr) {
      if (cmds.Count == 0) {
        return null;
      }

      var cmd = cmds.First();
      CmdBeanHandler.handleHas(cmd);
      cmd.Arguments = indexCopy.ToString();
      cmd.Search = cmdStr;
      cmd.IsRunFromHide = true;
      cmd.d = d1Copy;
      cmd.d2 = d2Copy;

      cmd.numbersBySearch = ddCopy;
      lastCopyCmd = cmd;
      return cmd;
    }

    private static List<CmdBean> findCopyCmd(string cmdStr) {
      var cmdStr_ = cmdStr;
      // 双空格开始参数
      if (cmdStr_.Contains("  ")) {
        cmdStr_ = Regex.Split(cmdStr_, @"\s{2,}")[0];
      }

      d1Copy = null;
      d2Copy = null;
      var isArg = Regex.IsMatch(cmdStr_, @"^(.|\d{2,2}) ");
      var regex = new Regex(@"(?<= )-?(0|[1-9]\d*)(\.\d+)?");
      var match = regex.Match(cmdStr_);
      ddCopy = null;
      while (match.Success) {
        var d = match.Groups[0].Value;
        var index = match.Groups[0].Index;

        if (d1Copy == null) {
          d1Copy = double.Parse(d);
          if (isArg) {
            cmdStr_ += " /d";
          } else {
            cmdStr_ = cmdStr_.ReplaceFirst(d, "/d");
          }
        } else {
          d2Copy = double.Parse(d);
          if (isArg) {
            cmdStr_ += " /d2";
          } else {
            cmdStr_ = cmdStr_.ReplaceFirst(d, "/d2");
          }
        }

        if (ddCopy == null) {
          ddCopy = new DefaultDictionary<string, string>();
        }

        var lastKey = Regex.Split(cmdStr_.Sub(0, index).Trim(), @"\s+").Last();
        ddCopy[lastKey] = d;

        match = match.NextMatch();
      }

      if (Regex.IsMatch(cmdStr_, @"^-?\d\s+")) { // .1 .2 ... ➞ xxx(1,2).1 x ➞ xxx(x,2) 
        // 参数不参与查询
        if (cmdStr_.StartsWith("-")) {
          cmdStr_ = cmdStr.Substring(0, 2);
        } else {
          cmdStr_ = cmdStr.Substring(0, 1);
        }
      } else if (cmdStr_.StartsWith("=")) {
        cmdStr_ = "=";
      } else if (Regex.IsMatch(cmdStr_, @"^.\s")) {
        cmdStr_ = cmdStr.Substring(0, 1);
      } else if (Regex.IsMatch(cmdStr_, @"^\d{2,2}\s")) {
        cmdStr_ = cmdStr.Substring(0, 2);
      } else if (cmdStr_.StartsWith("** ")) {
        cmdStr_ = cmdStr.Substring(0, 2);
      }

      List<CmdBean> cmds = Search.Default().FindCopy(cmdStr_.ToLower());


      if (cmds.Count == 0) {
        InputKeys.Input("right");
        App.mainWindow.ResultHandler(new ResultBean() {
          Title = $"{IconFont.codeBrackets} {I18n.T("No match:")}",
          Error = cmdStr.Length < 2 ? $"   [{cmdStr}] {I18n.T("Enter at least 2 characters")}" : $"   [{cmdStr}]",
          IsLaterDisplay = true,
          Tag = "noCopy"
        });

        Runner.aThread = () => {
          Thread.Sleep(200);
          F.ReleaseCtrl();
          for (var i = 0; i < 2; i++) {
            Thread.Sleep(20);
            CtrlShiftW();
          }
        };
      }

      return cmds;
    }

    public bool isCtrlVing = false;

    public void ctrlV(string text, bool hasShift = false, bool allowPasteFormatting = false) {
      if (WindowsTerminalInput.IsActive) WindowsTerminalInput.BeforePaste(text);
      F.ReleaseCtrl();
      isCtrlVing = true;
      if (!allowPasteFormatting && !hasShift && F.isCodeEditer() && JsGrpcClient.TryInput(text)) {
        isCtrlVing = false;
        return;
      }

      try {
        LastClipTime = DateTime.MinValue;
        WindowApi.copy(text);
        getClipText();
        Keyboard.Press(Key.RightCtrl);
        if (hasShift && F.isIdea()) Keyboard.Press(Key.RightShift);
        Keyboard.Press(Key.V);
        Keyboard.Release(Key.V);
        if (hasShift && F.isIdea()) Keyboard.Release(Key.RightShift);
        Keyboard.Release(Key.RightCtrl);
      } catch (Exception e) {
        Log.Error("ctrlV:\n" + e);
      }

      if (hasShift && F.isIdea()) {
        Thread.Sleep(300);
      } else {
        Thread.Sleep(100);
      }


      isCtrlVing = false;
    }


    public void ctrlC(out string text2) {
      if (WindowsTerminalInput.TryTakeRead(out text2)) return;
      isCtrlCing = true;
      var isPhysicalCopy = false;
      try {
        if (F.isCodeEditer() && JsGrpcClient.TryGetSelectedText(out var pluginText)) {
          text2 = pluginText;
          return;
        }

        isPhysicalCopy = true;
        text2 = ctrlC_();
      } finally {
        isCtrlCing = false;
        if (isPhysicalCopy) F.rebackClipboard();
      }
    }


    public bool isCtrlCing;

    public string ctrlC(bool isWithoutBackup = false, bool triggerClipboardChanged = true,
        bool? isForCodeValue = null, bool? isForCodeOnlyValue = null,
        Action<bool> bridgeResult = null, bool selectionOnly = false) {
      string terminalCommand;
      if (WindowsTerminalInput.TryTakeRead(out terminalCommand)) return terminalCommand;
      isCtrlCing = true;
      if (!isWithoutBackup) {
        while (ShiftSpace.isTabing && !F.isTerminal()) {
          Thread.Sleep(5);
        }
      }

      string text2;
      try {
        isCtrCing = true;
        var isEditor = F.isCodeEditer();
        if (isEditor && JsGrpcClient.TryGetSelectedText(out var pluginText, selectionOnly)) {
          bridgeResult?.Invoke(true);
          if (triggerClipboardChanged && (!selectionOnly || !string.IsNullOrEmpty(pluginText))) {
            OnClipboardChanged(pluginText, isForCodeValue, isForCodeOnlyValue);
          }
          return pluginText;
        }
        bridgeResult?.Invoke(false);

        if (!ManualClipboard.HasValue && copyTextManual == null) {
          setCopyTextManual(getClipText());
        }

        text2 = ctrlC_();
        if (!selectionOnly && string.IsNullOrEmpty(text2)) {
          List<string> filePaths = null;
          F.ClipThread(() => {
            var files = Clipboard.GetFileDropList();
            if (files.Count > 0) {
              filePaths = files.Cast<string>().ToList();
            }
          });
          if (filePaths != null) {
            text2 = filePaths.Count == 1 ? filePaths[0] : Json.ToJson(filePaths);
          }
        }

        // 还原 剪切板
        if (!isWithoutBackup) F.rebackClipboard();
      } finally {
        isCtrCing = false;
        isCtrlCing = false;
      }

      return text2;
    }

    public static bool isCtrCing;

    private static string ctrlC_() {
      // F.ReleaseCtrl();
 
      bool ok = false;
      onClipChangedTask = () => { ok = true; };
      // ctrl c
      LastClipTime = DateTime.MinValue;


      var isterminal = F.isTerminal();
      timeAutoCopyText = DateTime.Now;
      Keyboard.Press(Key.RightCtrl);
      if (isterminal) Keyboard.Press(Key.RightShift);
      Keyboard.Press(Key.C);
      Keyboard.Release(Key.C);
      if (isterminal) Keyboard.Release(Key.RightShift);
      Keyboard.Release(Key.RightCtrl);

      DateTime t_ = DateTime.Now;
      while (!ok) {
        Thread.Sleep(1);
        if (DateTime.Now.Subtract(t_).TotalMilliseconds > 120) break;
      }

      onClipChangedTask = null;
      string textCtrlC = ok ? getClipText() : "";
      isCtrCing = false;
      return textCtrlC;
    }


    public bool isOpenByAltF13;
    DateTime lastDoubleF13 = DateTime.MinValue;
    DateTime lastYmlF13 = DateTime.MinValue;
    public IntPtr autoHwnd = IntPtr.Zero;

    public static void CtrlW() {
      // F.ReleaseCtrl();

      if (F.isCodeEditer()) {
        if (JsGrpcClient.TryCtrlW()) return;

        Keyboard.Press(Key.RightCtrl);
        Keyboard.Press(Key.W);
        Keyboard.Release(Key.W);
        Keyboard.Release(Key.RightCtrl);
        return;
      }

      Keyboard.Press(Key.RightCtrl);
      Keyboard.Press(Key.RightShift);
      Keyboard.Press(Key.Left);
      Keyboard.Release(Key.Left);
      Keyboard.Release(Key.RightShift);
      Keyboard.Release(Key.RightCtrl);
    }

    public static void CtrlShiftW() {
      // F.ReleaseCtrl();

      if (F.isCodeEditer()) {
        if (JsGrpcClient.TryCtrlShiftW()) return;

        Keyboard.Press(Key.RightCtrl);
        Keyboard.Press(Key.RightShift);
        Keyboard.Press(Key.W);
        Keyboard.Release(Key.W);
        Keyboard.Release(Key.RightShift);
        Keyboard.Release(Key.RightCtrl);
        return;
      }

      Keyboard.Press(Key.RightCtrl);
      Keyboard.Press(Key.RightShift);
      Keyboard.Press(Key.Right);
      Keyboard.Release(Key.Right);
      Keyboard.Release(Key.RightShift);
      Keyboard.Release(Key.RightCtrl);
    }

    public static bool isCtrlShiftAing;

    public void CtrlShiftA() {
      if (isCtrlShiftAing) return;
      isCtrlShiftAing = true;

      if (F.isCodeEditer()) {
        Runner.aThread = () => {
          F.ReleaseCtrl();
          bool ok = false;
          PublishRequest.of("ctrl+shift+a", "", r => ok = true);
          DateTime t_ = DateTime.Now;
          while (!ok) {
            if (DateTime.Now.Subtract(t_).TotalMilliseconds > 5_000) break;
            Thread.Sleep(10);
          }

          isCtrlShiftAing = false;
        };
        return;
      }

      F.ReleaseCtrl();
      F.RunUI(() => HotKey.UnRegister(this, ctrlShiftA));
      Keyboard.Press(Key.RightCtrl);
      Keyboard.Press(Key.RightShift);
      Keyboard.Press(Key.A);
      Keyboard.Release(Key.A);
      Keyboard.Release(Key.RightShift);
      Keyboard.Release(Key.RightCtrl);

      F.RunUI(() => ctrlShiftA = HotKey.Register(this,
        HotKeySource.KeyModifiers.Ctrl | HotKeySource.KeyModifiers.Shift,
        Keys.A, HotKeyHandler));

      isCtrlShiftAing = false;
    }


    public static DateTime timeF13 = DateTime.MinValue;
    private string f24SelectedText;
    private DateTime f24SelectionTime = DateTime.MinValue;

    internal string TakeF24SelectionForClip() {
      var text = DateTime.UtcNow - f24SelectionTime <= TimeSpan.FromMinutes(5) ? f24SelectedText : null;
      f24SelectedText = null;
      f24SelectionTime = DateTime.MinValue;
      return text;
    }

    /// <summary>Identify spreadsheet windows without treating an entire office suite as a grid.</summary>
    private static bool IsSpreadsheetWindow(string process, string title) {
      var name = (process ?? "").ToLowerInvariant();
      if (name.EndsWith(".exe", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 4);
      if (name == "excel" || name == "et" || name == "scalc") return true;
      if (name == "wps" || name == "wpsoffice")
        return Regex.IsMatch(title ?? "", @"WPS\s*(表格|Spreadsheets?)\s*$", RegexOptions.IgnoreCase);
      return (name == "soffice" || name == "soffice.bin") &&
        Regex.IsMatch(title ?? "", @"(LibreOffice|OpenOffice) Calc\s*$", RegexOptions.IgnoreCase);
    }

    public void handleF13(bool isForCode = false) {
      if (isForCode) {
        // 代码块 补全 ➞ only code
        timeForCode = DateTime.Now;
        timeForCodeOnly = DateTime.Now;
        lastHasPerfectMatchTime = DateTime.Now;

        handleF13_(null, true, true);
        InputHook.isPositionLast = false;
        return;
      }

      if (DateTime.Now.Subtract(timeF13).TotalMilliseconds < 300) {
        timeF13 = DateTime.Now;
        return;
      }

      timeF13 = DateTime.Now;

      var topHwnd = WindowApi.GetForegroundWindow();

      if (autoHwnd == topHwnd) {
        PublishRequest.of("runAuto", null, null);
        return;
      }

      bool? hasEditorSelection = null;
      if (App.topHwnd != Hwnd && F.isCodeEditer() &&
          JsGrpcClient.TryGetSelectedText(out var editorSelection, selectionOnly: true)) {
        hasEditorSelection = !string.IsNullOrEmpty(editorSelection);
      }

      // A single cell can include a trailing newline. Ctrl+Shift+Left would extend the range.
      if (App.topHwnd != Hwnd && !IsSpreadsheetWindow(App.topWindow.process, App.topWindow.title) &&
          (hasEditorSelection.HasValue ? !hasEditorSelection.Value : InputHook.isPositionLast)) {
        Runner.aThread = () => {
          bool isSelectedBefore = false;
          bool isForCodeCopy = false;

          // Keep the line probe for code suffixes and the legacy selection estimate.
          var t = ctrlC(false, false);
          if (!hasEditorSelection.HasValue &&
              !(t.Contains("\n") && !Regex.IsMatch(t, @"\r?\n(.*\r?\n|.+$)"))) {
            isSelectedBefore = true;
          } else {
            CtrlW();
            var tt = ctrlC(false, false, selectionOnly: true);
            // 选中结尾回退, 结尾留给自动代码补全 ➞ clipboard + code
            if (!string.IsNullOrEmpty(tt) && t.TrimEnd().EndsWith(tt)) {
              // CtrlShiftW();
              timeForCode = DateTime.Now;
              lastHasPerfectMatchTime = DateTime.Now;
              isForCodeCopy = true;
            }
          }

          Thread.Sleep(doubleDelay);
          if (DateTime.Now.Subtract(lastDoubleF13).TotalMilliseconds < doubleDelay) return;


          if (!isSelectedBefore && F.isIdea()) {
            // 代码块 补全 ➞ clipboard + code
            timeForCode = DateTime.Now;
            lastHasPerfectMatchTime = DateTime.Now;
            isForCodeCopy = true;
          }

          handleF13_(null, isForCodeCopy ? true : (bool?)null);
          InputHook.isPositionLast = false;
        };
        return;
      }

      if (DateTime.Now.Subtract(timeNoDelayF13).TotalMilliseconds < 1000) {
        handleF13_();
        return;
      }

      F.Debounce(doubleDelay, () => {
        if (DateTime.Now.Subtract(lastDoubleF13).TotalMilliseconds < doubleDelay) return;


        var isYml = App.topWindow.process == "Code" && Regex.IsMatch(App.topWindow.title, @"\.yml\b");
        if (isYml) {
          Runner.aThread = () => {
            if (DateTime.Now.Subtract(lastYmlF13).TotalMilliseconds < 280) { // 双击
              lastYmlF13 = DateTime.Now;
              Keyboard.Press(Key.RightCtrl);
              Keyboard.Press(Key.A);
              Keyboard.Release(Key.A);
              Keyboard.Release(Key.RightCtrl);
              Dispatcher.Invoke(() => handleF13_());
            } else { // 单击
              lastYmlF13 = DateTime.Now;
              Thread.Sleep(280);
              if (DateTime.Now.Subtract(lastYmlF13).TotalMilliseconds >= 280) {
                Dispatcher.Invoke(() => handleF13_());
              }
            }
          };
        } else {
          handleF13_();
        }
      });
    }

    /// <summary>Acquires the selection without blocking clipboard messages on the UI thread.</summary>
    private void handleF13_(string lastId = null, bool? isForCodeValue = null,
        bool? isForCodeOnlyValue = null) {
      lastPressF13 = DateTime.Now;
      Runner.aThread = () => {
        bool isFromBridge = false;
        // Ctrl+J reads the current line; F24 uses the selection prepared by handleF13.
        var selectedText = ctrlC(true, true, isForCodeValue, isForCodeOnlyValue,
          value => isFromBridge = value, selectionOnly: isForCodeOnlyValue != true);
        var textForDoubleClip = !string.IsNullOrEmpty(selectedText)
          ? getTextFromClipboard(selectedText, isForCodeValue, isForCodeOnlyValue)
          : isForCodeValue.HasValue || isForCodeOnlyValue.HasValue
            ? getTextFromClipboard(null, isForCodeValue, isForCodeOnlyValue)
            : null;
        // Alphabetic cell values also need the full set of text commands on F24.
        if (textForDoubleClip?.isSearch == true &&
            IsSpreadsheetWindow(textForDoubleClip.fromWindowProcess, textForDoubleClip.fromWindowTitle)) {
          textForDoubleClip.isSearch = false;
        }
        F.RunUI(() => handleF13__(lastId, textForDoubleClip));
        // 还原 剪切板
        if (!isFromBridge) F.rebackClipboard();
      };
    }

    public bool isRunningF13;
    public DateTime timeNoDelayF13 = DateTime.MinValue;

    private void handleF13__(string lastId = null, ClipbaordContent textFromBridge = null) {
      // A fresh text query supersedes queued recognition of an older clipboard image.
      if (textFromBridge != null) {
        timeClipSmallImage = DateTime.MinValue;
        LastClipImageTime = DateTime.MinValue;
      }
      // 识别图片
      var t = DateTime.Now.Subtract(LastClipImageTime).TotalMilliseconds;
      var isForImage = textFromBridge == null && 100 < t && t < 3000;
      if (isForImage) {
        CmdBeanHandler.lastRunF13 = DateTime.Now;
        DoubleClipHandler.Invoke(null);
        return;
      }

      DateTime time = DateTime.Now;

      // 执行 / 关闭fast弹窗
      bool isFocused = false;
      F.RunUI(() => isFocused = IsActive && CmdTextBox.IsFocused);
      if (isFocused && IsVisible) {
        // 执行选中命令
        if (SelectedCmd != null) {
          if (SelectedCmd.InventoryEntry != null) return;
          lastCmd = SelectedCmd;

          //参数
          if (cmdString.Contains(dotChar)) {
            try {
              SelectedCmd.Arguments = cmdString.Substring(cmdString.IndexOf(dotChar) + 1).TrimStart();
            } catch (Exception) {
            }
          }

          F.RunUI(RunSelectedCmd);
        } else {
          F.RunUI(Hide);
        }

        return;
      }

      f24SelectedText = textFromBridge?.type == "text" && textFromBridge.isForCodeOnly != true
        ? textFromBridge.text : null;
      f24SelectionTime = f24SelectedText == null ? DateTime.MinValue : DateTime.UtcNow;

      CmdBeanHandler.lastRunF13 = DateTime.Now;
      foreach (var e in ClipboardCmd.mCmds) {
        e.isInvalid = true;
      }

      ClipboardCmd.mCmds.Clear();
      ClearSelectvableCmds();
      nextDoubleClipText = textFromBridge;
      DoubleClipHandler.Invoke(lastId);

      if (textFromBridge?.isForCode == true ||
          DateTime.Now.Subtract(timeForCode).TotalMilliseconds < 300) return;
      // 显示命令窗口
      Runner.aThread = () => {
        if (DateTime.Now.Subtract(timeNoDelayF13).TotalMilliseconds > 1000) {
          var waitStarted = DateTime.Now;
          var waitForStartUntil = waitStarted.AddMilliseconds(600);
          var waitUntil = waitStarted.AddMilliseconds(2_600);
          while (!isRunningF13 && DateTime.Now < waitForStartUntil) {
            Thread.Sleep(20);
          }

          while (isRunningF13 && DateTime.Now < waitUntil) {
            Thread.Sleep(20);
          }

          if (isRunningF13) isRunningF13 = false;
        }

        var hasPerfectMatch = lastHasPerfectMatchTime >= time;
        var isDoubleF13 = DateTime.Now.Subtract(lastDoubleF13).TotalMilliseconds <= 2000;
        if (!hasPerfectMatch && !isDoubleF13) {
          Dispatcher.Invoke(() => Open(fromF24: true));
        }
      };
    }

    public CmdBean lastInCmd;

    private void RunHotkey(int keyid) {
      if (isLocked) return;
      var foreground = WindowApi.GetForegroundWindow();
      var snapshotStale = TaskThread.TopWindow == null || TaskThread.TopWindow.Hwnd != foreground;
      string processName, title, className;
      var url = F.currentUrl;
      int processId;
      long processStarted;
      try {
        using (var owner = WindowApi.GetProcess(foreground)) {
          processName = owner.ProcessName.ToLower();
          processId = owner.Id;
          processStarted = owner.StartTime.ToUniversalTime().Ticks;
        }
        title = WindowApi.GetTitle(foreground);
        className = WindowApi.GetClassName(foreground);
      } catch {
        var fallbackHotkey = UnAllHotkey(keyid);
        if (fallbackHotkey != null) {
          var fallback = new CoreHotkeys(string.Empty, isOffHotkey, fallbackHotkey, wildcardOnly: true);
          var decision = fallback.Decide();
          if (decision.Command >= 0 && fallback.IsStillEligible(decision.Command, string.Empty)) {
            fallback.Commands[decision.Command].Run(RegistHotkeys);
            return;
          }
        }
        Log.Error("Hotkey action rejected: foreground identity is unavailable.");
        RegistHotkeys();
        return;
      }
      var contextStale = App.topWindow == null || App.topWindow.hwnd != foreground.ToString() ||
        !string.Equals(App.topWindow.process, processName, StringComparison.OrdinalIgnoreCase);
      var hotkey = UnAllHotkey(keyid);
      if (hotkey != null) {
        var wildcardOnly = snapshotStale || contextStale;
        var plan = new CoreHotkeys(processName, isOffHotkey, hotkey, wildcardOnly);
        if (plan.UsesTitleContext && App.topWindow.title != title) {
          Log.Error("Hotkey action rejected: title context is stale.");
          RegistHotkeys();
          return;
        }
        var decision = plan.Decide();
        var eligible = decision.Command < 0 || plan.IsStillEligible(decision.Command, processName);
        bool current = false;
        bool titleCurrent = false, urlCurrent = false;
        try {
          using (var owner = WindowApi.GetProcess(foreground)) {
            current = WindowApi.GetForegroundWindow() == foreground && owner.Id == processId &&
              owner.StartTime.ToUniversalTime().Ticks == processStarted &&
              string.Equals(owner.ProcessName, processName, StringComparison.OrdinalIgnoreCase) &&
              WindowApi.GetClassName(foreground) == className &&
              (wildcardOnly || App.topWindow != null && App.topWindow.hwnd == foreground.ToString() &&
              string.Equals(App.topWindow.process, processName, StringComparison.OrdinalIgnoreCase));
            titleCurrent = !plan.UsesTitleContext ||
              WindowApi.GetTitle(foreground) == title && App.topWindow?.title == title;
            urlCurrent = !plan.UsesUrlContext || F.currentUrl == url;
          }
        } catch { current = false; }
        if (!current || !titleCurrent || !urlCurrent || !eligible) {
          var reason = !current ? "foreground identity changed" :
            !titleCurrent ? "title context changed" : !urlCurrent ? "URL context changed" :
            "command is no longer eligible";
          Log.Error($"Hotkey action rejected (id={keyid}): {reason}.");
          RegistHotkeys();
          return;
        }
        if (decision.Command >= 0) {
          plan.Commands[decision.Command].Run(RegistHotkeys);
          return;
        }
      } else if (keyid == tab) {
        ShiftSpace.handleTab();
        HotKey.UnRegister(this, keyid);
        RegisterTab_();
      }
      RegistHotkeys();
    }
    public void UnAllHotkey() {
      Runner.ThreadUI(this, UnAllHotkey_);
    }

    public void UnAllHotkey_() {
      UnAllHotkey(-1);
    }

    public Hotkey UnAllHotkey(int keyid) {
      ++hotkeyRegistrationRequest;
      Hotkey thisHotkey = null;
      var hotkeys = HotkeyCmd.HotkeyCmds.Keys;
      foreach (var hotkey in hotkeys) {
        if (hotkey.RegistValue == keyid) {
          thisHotkey = hotkey;
        }

        if (hotkey.RegistValue != 0) {
          HotKey.UnRegister(this, hotkey.RegistValue); // 注销所有热键
          hotkey.RegistValue = 0;
        }
      }

      return thisHotkey;
    }

    private void RunCtrlSpace() {
      Runner.aThread = () => {
        var isCtrlUp = false;
        while (true) {
          F.RunUI(() => isCtrlUp = !System.Windows.Input.Keyboard.Modifiers.HasFlag(ModifierKeys.Control));

          if (isCtrlUp) {
            break;
          }

          Thread.Sleep(10);
        }

        var handledInSearch = false;
        F.RunUI(() => {
          if (WindowApi.GetForegroundWindow() != Hwnd || !CmdTextBox.IsKeyboardFocused) return;
          var locale = Settings.Locale;
          var input = WindowHelper.ReadInputMethodDiagnostics();
          var isNativeMode = WindowHelper.IsNativeInputMode(input, locale);
          if (WindowHelper.HasNativeInputMode(locale) && (!input.OpenRead || !input.ConversionRead)) {
            isNativeMode = WindowHelper.InputLanguageMatches(input.Layout, locale) &&
              InputMethod.Current.ImeState == InputMethodState.On &&
              (InputMethod.Current.ImeConversionMode & ImeConversionModeValues.Native) != 0;
          }
          SetSearchInputMode(!isNativeMode);
          handledInSearch = true;
        });
        if (handledInSearch) return;

        var target = WindowApi.GetForegroundWindow();
        var input = WindowHelper.ReadInputMethodDiagnostics();
        var locale = Settings.Locale;
        var native = WindowHelper.IsNativeInputMode(input, locale);
        if (WindowHelper.TrySwitchInputMode(target, !native, locale, input.Window)) {
          App.windowChineseInput[target] = WindowHelper.IsTopChineseInput(target);
        } else Log.Error("Ctrl+Space: failed to verify the requested input mode in the foreground window.");

        // Keyboard.Press(Key.LeftAlt);
        // Keyboard.Press(Key.LeftShift);
        // Keyboard.Release(Key.LeftShift);
        // Keyboard.Release(Key.LeftAlt);
        //
        // if (topExplorerPath != null) {
        //   // 文件夹窗口 微软输入法 en → cn
        //   Keyboard.Press(Key.RightShift);
        //   Keyboard.Release(Key.RightShift);
        // }
      };
    }

    public DateTime lastCtrlJTime = DateTime.MinValue;
    private Search _currentSearch = Search.Default();
    private Search _lastNotDefaultSearch = null;
    private IntPtr lastHwndNotDefaultSearch = IntPtr.Zero;


    public Search LastNotDefaultSearch {
      get {
        if (lastHwndNotDefaultSearch != App.LastWindowHwnd) {
          return null;
        }

        return _lastNotDefaultSearch;
      }
      private set {
        lastHwndNotDefaultSearch = App.LastWindowHwnd;
        _lastNotDefaultSearch = value;
      }
    }


    public Search CurrentSearch {
      get { return _currentSearch; }
      private set {
        pendingFindGeneration++;
        _currentSearch = value;
        if (value == Search.Default()) {
          Placeholder = "";
        }
      }
    }


    /// <summary>Queues the fixed main-window action after a verified local request.</summary>
    internal static bool QueueShowMainForAutomation() {
      var window = App.mainWindow;
      if (window == null || window.Dispatcher.HasShutdownStarted || window.Dispatcher.HasShutdownFinished) return false;
      window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(window.ShowMainForAutomation));
      return true;
    }

    /// <summary>Uses the same show-or-focus behavior for event and executable entry points.</summary>
    private void ShowMainForAutomation() {
      if (exitApplicationRequested || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
      automationDiscoveryEnabled = true;
      if (!IsVisible) OpenSearchAll();
      else { Activate(); CmdTextBox.Focus(); }
      EnableAutomationDiscovery();
    }

    /// <summary>Restores the existing search surface after verified login using Windows foreground rules.</summary>
    internal bool TryResumeAfterLogin() {
      if (exitApplicationRequested || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished || Hwnd == IntPtr.Zero)
        return false;
      if (IsVisible && WindowState != WindowState.Minimized) return IsActive || Activate();

      var wasVisible = IsVisible;
      var showActivated = ShowActivated;
      var wasTopmost = Topmost;
      try {
        restoringAfterLogin = true;
        ShowActivated = false;
        Topmost = false;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        if (!IsActive && !Activate()) {
          if (!wasVisible) Hide(restorePreviousWindow: false);
          return false;
        }
        CmdTextBox.Focus();
        return true;
      } finally {
        restoringAfterLogin = false;
        ShowActivated = showActivated;
        Topmost = wasTopmost;
      }
    }

    /// <summary>
    /// 查询所有类型的命令
    /// </summary>
    public void OpenSearchAll() {
      isOpenPassive = false;
      isOpenByAltF13 = false;
      Open();
    }

    /// <summary>Shows the current-locale rest prompt while command input is locked.</summary>
    public static string restText => I18n.T("Take a break");
    private Thread lockedTask;
    public static bool isLocked = false;
    public static bool isOverRest = false;

    public bool IsLocked {
      get { return isLocked; }
      set {
        bool last = isLocked;
        isLocked = value;
        if (value) {
          Dispatcher.Invoke(() => {
            CmdTextBox.Text = restText;
            Runner.aThread = () => {
              DateTime t_ = DateTime.Now;
              while (true) {
                if (DateTime.Now.Subtract(t_).TotalMilliseconds > 5_000) break;
                F.RunUI(() => { CmdTextBox.Text = restText; });
                Thread.Sleep(500);
              }
            };
          });
          if (!last) {
            lockedTask?.Abort();
            lockedTask = new Thread(() => {
              Thread.Sleep((int)TaskThread.restTime);
              isLocked = false;
              isOverRest = false;

              Dispatcher.Invoke(() => {
                CmdTextBox.IsReadOnly = false;
                if (CmdTextBox.Text == restText) {
                  CmdTextBox.Text = "";
                }
              });
            }) {
              IsBackground = true
            };
            lockedTask.Start();
          }
        } else {
          Dispatcher.Invoke(() => {
            if (CmdTextBox.Text == restText) {
              CmdTextBox.Text = "";
            }
          });
        }

        Dispatcher.Invoke(() => { CmdTextBox.IsReadOnly = isLocked; });
      }
    }

    void setPlaceholder() {
      PlaceholderbTextBlock.Text = CmdTextBox.Text.IsEmpty() ? _placeholder : "";
    }

    private string _placeholder;

    public string Placeholder {
      get {
        setPlaceholder();
        return _placeholder;
      }
      set {
        _placeholder = value;
        setPlaceholder();
      }
    }

    DateTime lastOpenTime = DateTime.MinValue;

    /// <summary>
    /// 打开命令窗口
    /// </summary>
    /// <param name="search">指定搜索对象</param>
    public void Open(Search search = null, bool fromF24 = false) {
      if (!fromF24) TakeF24SelectionForClip();
      if (F.isGoingToFile || CmdBeanHandler.isRunningHotkey) return;
      if (DateTime.Now.Subtract(timeHandleCopyCmd).TotalMilliseconds < 100) return;
      if (DateTime.Now.Subtract(lastGetFilePathTime).TotalMilliseconds < 300) return;
      if (DateTime.Now.Subtract(F.timeReleaseCtrl).TotalMilliseconds < 300) return;

      GlobalHook.lastCtrlTime = DateTime.MinValue;


      if (search == null) {
        Placeholder = "";
        CurrentSearch = Search.Default();
      } else {
        LastNotDefaultSearch = search;

        if (!InputHook.IsClickShift()) return;

        Placeholder = IconFont.linkedShapes;

        CurrentSearch = search;
      }

      if (DateTime.Now.Subtract(timeClipSmallImage).TotalMilliseconds < 8000) {
        timeClipSmallImage = DateTime.MinValue;
        DoubleClipHandler.Invoke(null);
      }

      Keyboard.Release(Key.LeftCtrl);
      Keyboard.Release(Key.LeftShift);
      lastOpenTime = DateTime.Now;
      if (!IsVisible) {
        lastCtrlJTime = DateTime.Now;
      }

      if (isLocked) CmdTextBox.Text = restText;
      RowBg.Visibility = Visibility.Collapsed;
      isOpen = true;
      ResultHandler_(new ResultBean() { IsLaterDisplay = false }); // 显示未读 + toMid
    }

    private const double reusltDefaultHeight = 103.1415926;
    bool isOpen = false;

    private FocusCmdContentBean commandBrowserContext;
    private FocusCmdContentBean commandWindowContext;
    internal string CommandBrowserUrl { get; private set; } = "";
    internal (IntPtr Window, uint Thread, uint Process) SearchSource { get; private set; }
    private bool hasPresentedSearch;

    /// <summary>Binds each new search presentation to the window actually in front just before showing it.</summary>
    private void ShowWithSearchSource() {
      if (!IsVisible) {
        SearchSource = WindowApi.CaptureSearchSource(includeMessageWindow: true);
        if (SearchSource.Window == IntPtr.Zero && !hasPresentedSearch && WindowApi.IsLiveSearchSource(App.StartupSearchSource))
          SearchSource = App.StartupSearchSource;
        commandWindowContext = null;
        if (WindowApi.IsLiveSearchSource(SearchSource)) {
          GetLastWindow(SearchSource.Window);
          var source = SearchSource.Window;
          var process = WindowApi.GetProcessName(source);
          if (!string.IsNullOrEmpty(process) && !string.Equals(process, "chrome", StringComparison.OrdinalIgnoreCase) &&
              !string.Equals(process, "msedge", StringComparison.OrdinalIgnoreCase)) {
            commandWindowContext = new FocusCmdContentBean {
              hwnd = source.ToString(), title = WindowApi.GetTitle(source), process = process,
              className = WindowApi.GetClassName(source)
            };
          }
        }
        hasPresentedSearch = true;
      }
      Show();
    }

    /// <summary>Exposes the invoking non-browser window only while the same search and source are live.</summary>
    internal FocusCmdContentBean CommandWindowContext {
      get {
        var context = commandWindowContext;
        var source = SearchSource;
        if (context == null || source.Window != App.LastWindowHwnd || source.Window.ToString() != context.hwnd ||
            WindowApi.GetForegroundWindow() != Hwnd || !WindowApi.IsLiveSearchSource(source) ||
            WindowApi.GetTitle(source.Window) != context.title) return null;
        return context;
      }
    }

    /// <summary>Retains the invoking browser only for searches in this foreground command window.</summary>
    internal FocusCmdContentBean CommandBrowserContext {
      get {
        var context = commandBrowserContext;
        if (!WindowApi.IsWindowVisible(Hwnd) || WindowApi.GetForegroundWindow() != Hwnd || context == null ||
            App.LastWindowHwnd.ToString() != context.hwnd ||
            WindowApi.GetTitle(App.LastWindowHwnd) != context.title) return null;
        return context;
      }
    }

    private void BeforeShow() {
      isCtrlJToOpenWindow = true;
      isAutoAddSpace = false;
      isAutoToChinese = false;
      App.isTopChineseInput = F.IsTopChineseInput();

      // 窗口只会越来越靠右上角
      limitLeft = 10000000;
      limitTop = 10000000;


      GetLastWindow();
      App.windowChineseInput[App.LastWindowHwnd] = App.isTopChineseInput;

      // 路径查询在后台进行，不能阻塞主窗口显示。
      lastExplorerPath = App.GetCachedExplorerPath();
      RefreshExplorerPath();

      ResultScorllMain.MaxHeight = lastBox != null ? lastBox.ActualHeight : reusltDefaultHeight;
      //窗口整理
      if (!isLocked) CmdTextBox.Clear();

      foreach (var cmdBean in FocusCmd.cmdsFocue) {
        lastAddCmds.Add(cmdBean);
        AddSelectableCmds(cmdBean);
      }
    }


    public static readonly string version =
      System.Reflection.Assembly.GetExecutingAssembly().GetName().Version.ToString();

    private async void RefreshExplorerPath() {
      var hwnd = App.LastWindowHwnd;

      try {
        var path = await App.GetExplorerPathAsync(hwnd);
        if (App.LastWindowHwnd == hwnd) {
          lastExplorerPath = path;
        }
      } catch (Exception e) {
        Log.Error(e);
      }
    }

    /// <summary>Refreshes command context from the captured external window or the current foreground.</summary>
    private static void GetLastWindow(IntPtr? source = null) {
      var hwnd = source ?? WindowApi.CaptureSearchSource().Window;
      if (hwnd == IntPtr.Zero || App.LastWindowHwnd == hwnd) return;
      var title = WindowApi.GetTitle(hwnd);
      if (title == "MsgBox") return;
      var process = WindowApi.GetProcessName(hwnd);
      if (process.Length == 0) return;
      App.LastWindowHwnd = hwnd;
      App.LastWindowsProcessName = process;
      App.LastWindowsTitle = title;
      _ = PublishLastWindowContext(hwnd, title, process);
    }

    private static async System.Threading.Tasks.Task PublishLastWindowContext(
      IntPtr hwnd, string title, string process) {
      try {
        var currentDir = await App.GetExplorerPathAsync(hwnd);
        if (App.LastWindowHwnd != hwnd) {
          return;
        }

        var context = new ContextBean {
          title = title,
          process = process,
          currentDir = currentDir,
          version = version,
        };
        GrpcMessageBus.Publish(Channels.ToContext, Json.ToJson(context));
      } catch (Exception e) {
        Log.Error(e);
      }
    }


    public DateTime timeShow = DateTime.MinValue;
    private bool resetSearchInputOnFocus;
    private int searchInputModeGeneration;

    private void AfterShow() { AfterShow(null); }

    private void AfterShow(Func<bool> current) {
      CmdTextBox.AcceptsReturn = false;

      if (isDesktopLastTopWindow && App.LastWindowsProcessName == explorer) {
        Hide(restorePreviousWindow: false);
        Show();
      }

      resetSearchInputOnFocus = true;
      Activate();
      Focus();
      Runner.aThread = () => {
        Thread.Sleep(100);
        if (WindowApi.GetForegroundWindow() != Hwnd) {
          F.RunUI(() => {
            // Ordinary callers preserve their existing behavior; F12 cannot focus after dismissal/replacement.
            if (current != null && (!IsVisible || !current())) return;
            var point = Control.MousePosition;
            InputKeys.Input("moveTo(" + (int)(Left + 5) + "," + (int)(Top + 5) + ")");
            InputKeys.Input("clickLeft");
            Mouse.MoveTo(point);
          });
        }
      };

      HideDoubleLine();
      CmdTextBox.Focus();
      ApplyPendingSearchInputMode();
      if (resetSearchInputOnFocus)
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(ApplyPendingSearchInputMode));

      timeShow = DateTime.Now;
    }

    /// <summary>Consumes the wake request only after the search box owns the actual foreground input.</summary>
    private void ApplyPendingSearchInputMode() {
      if (!resetSearchInputOnFocus || !IsVisible || !CmdTextBox.IsKeyboardFocused ||
          WindowApi.GetForegroundWindow() != Hwnd) return;
      resetSearchInputOnFocus = false;
      SetSearchInputMode(false, retryAfterWake: true);
    }

    /// <summary>Applies the requested search input mode after focus and layout activation, including each reopening.</summary>
    private void SetSearchInputMode(bool native, bool retryAfterWake = false) {
      if (!IsVisible || !CmdTextBox.IsKeyboardFocused || WindowApi.GetForegroundWindow() != Hwnd) return;
      var generation = ++searchInputModeGeneration;
      var locale = Settings.Locale;
      var hwnd = Hwnd;
      var box = CmdTextBox;
      native = native && locale != "en";
      var input = WindowHelper.ReadInputMethodDiagnostics();
      var useCurrentIme = WindowHelper.HasNativeInputMode(locale) && WindowHelper.InputLanguageMatches(input.Layout, locale);
      if (!useCurrentIme && !WindowHelper.TryChangeInputLanguage(native ? locale : "en", hwnd) && native) return;

      // A previous wake or user-selected mode never updates a later focus session.
      bool IsCurrent() => generation == searchInputModeGeneration && Settings.Locale == locale && IsVisible &&
        Hwnd == hwnd && ReferenceEquals(CmdTextBox, box) && box.IsKeyboardFocused && WindowApi.GetForegroundWindow() == hwnd;

      Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(async () => {
        try {
          if (!IsCurrent()) return;
          if (native && (!WindowHelper.InputLanguageMatches(WindowHelper.ReadInputMethodDiagnostics().Layout, locale) ||
                         !WindowHelper.HasNativeInputMode(locale))) return;
          var roman = locale == "ja" ? InputMethod.Current.ImeConversionMode & ImeConversionModeValues.Roman : 0;
          InputMethod.Current.ImeConversionMode = (native
            ? (locale == "ja" ? ImeConversionModeValues.Native | ImeConversionModeValues.FullShape : ImeConversionModeValues.Native)
            : ImeConversionModeValues.Alphanumeric) | roman;
          InputMethod.Current.ImeState = native || locale == "ko" ? InputMethodState.On : InputMethodState.Off;
          if (!native && retryAfterWake) {
            // The first TSF focus transition can restore the IME's previous mode after WPF has set it.
            await System.Threading.Tasks.Task.Delay(50);
            if (!IsCurrent()) return;
            InputMethod.Current.ImeConversionMode = ImeConversionModeValues.Alphanumeric | roman;
            InputMethod.Current.ImeState = locale == "ko" ? InputMethodState.On : InputMethodState.Off;
            var actual = WindowHelper.ReadInputMethodDiagnostics();
            if (actual.OpenRead && actual.ConversionRead && actual.OpenStatus != IntPtr.Zero &&
                (actual.ConversionMode.ToInt64() & 1) != 0)
              WindowHelper.TrySwitchInputMode(hwnd, false, locale);
          }
          if (!native || locale != "ja") return;
          WindowHelper.TrySwitchInputMode(hwnd, true, locale);
          // shortcut: Japanese profile repair is bounded to 1 s, use a readiness event when one becomes reliable.
          for (var attempt = 0; attempt < 20; attempt++) {
            await System.Threading.Tasks.Task.Delay(50);
            if (!IsCurrent()) return;
            var actual = WindowHelper.ReadInputMethodDiagnostics();
            if (!WindowHelper.InputLanguageMatches(actual.Layout, locale) || !actual.OpenRead || !actual.ConversionRead) return;
            if (!WindowHelper.IsNativeInputMode(actual, locale) && !WindowHelper.TrySwitchInputMode(hwnd, true, locale)) {
              Log.Error("Search: failed to verify Japanese input mode.");
              return;
            }
          }
        } catch (Exception ex) {
          Log.Error(ex.Message);
        }
      }));
    }


    public int CurrentScreenHight = 0;
    public int CurrentScreenWidth = 0;
    public int CurrentScreenTop = 0;
    public int CurrentScreenLeft = 0;


    const int mMax = 10000000;


    double limitLeft = mMax;
    double limitTop = mMax;

    //屏幕最值
    public int minScreenLeft = mMax;
    public int minScreenTop = mMax;
    public int maxScreenRight = -mMax;
    public int maxScreenBottom = -mMax;
    bool hasInitScreenSize;


    public void ToMiddle() {
      MaxWidth = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
        Operation = FastContracts.LayoutOperation.Scale, Dpi = 96,
        ManualScale = ratio, SystemScale = 1, DesignWidth = MarkdownRenderer.MaxWidth,
        ForceScale = true
      }).ScaledWidth;
      UpdateLayout();
      fixDpi();
      UpdateLayout();
      ToMiddle_();
      UpdateLayout();

      var placement = new FastContracts.LayoutState {
        Operation = FastContracts.LayoutOperation.FinishPlacement,
        CurrentScreen = CurrentLayoutScreen(), Left = left, Top = top,
        WindowLeft = Left, WindowTop = Top, ActualWidth = ActualWidth, ActualHeight = ActualHeight,
        Ratio = ratio, SystemScale = App.screenScaleSys, Visible = IsVisible,
        LimitLeft = limitLeft, LimitTop = limitTop,
        InputPanelHeight = InputControl.ActualHeight, CommandsHeight = CmdsPanel.ActualHeight,
        BorderHeight = BorderHeith, PanelMinHeight = MainPanel.MinHeight,
        PanelActualHeight = MainPanel.ActualHeight
      };
      MeasureMessageWindowPlacement(placement);
      var decision = FastBroker.CoreClient.Layout(placement);
      left = decision.Left;
      top = decision.Top;
      limitLeft = decision.LimitLeft;
      limitTop = decision.LimitTop;
      CurrentScreenLeft = decision.CurrentScreen.Left;
      CurrentScreenTop = decision.CurrentScreen.Top;
      CurrentScreenWidth = decision.CurrentScreen.Right - decision.CurrentScreen.Left;
      CurrentScreenHight = decision.CurrentScreen.Bottom - decision.CurrentScreen.Top;
      if (decision.ApplyPreliminaryTop) Top = decision.PreliminaryWindowTop;
      Left = decision.WindowLeft;
      Top = decision.FinalWindowTop;
      if (decision.ApplyResultHeight) ResultScorllMain.MaxHeight = decision.ResultMaxHeight;
      hasInitScreenSize = true;
      MainPanel.MinHeight = decision.PanelMinHeight;
      setMinHeight();
    }

    /// <summary>Measures the visible message and search surfaces in physical pixels.</summary>
    private void MeasureMessageWindowPlacement(FastContracts.LayoutState placement) {
      if (App.topTitle != "MsgBox" || App.topHwnd == IntPtr.Zero ||
          !(HwndSource.FromHwnd(App.topHwnd)?.RootVisual is MsgBox message) || !message.IsVisible) return;

      var border = message.MainBorder;
      var messageStart = border.PointToScreen(new Point(0, 0));
      var messageEnd = border.PointToScreen(new Point(border.ActualWidth, border.ActualHeight));
      var surfaceStart = WindowSurface.TranslatePoint(new Point(0, 0), this);
      var surfaceEnd = WindowSurface.TranslatePoint(new Point(WindowSurface.ActualWidth, WindowSurface.ActualHeight), this);
      var dpi = VisualTreeHelper.GetDpi(this);
      var area = Screen.FromHandle(App.topHwnd).WorkingArea;
      placement.Target = new FastContracts.LayoutRect {
        Left = (int)Math.Floor(messageStart.X), Top = (int)Math.Floor(messageStart.Y),
        Right = (int)Math.Ceiling(messageEnd.X), Bottom = (int)Math.Ceiling(messageEnd.Y)
      };
      placement.Own = new FastContracts.LayoutRect {
        Left = (int)Math.Floor(surfaceStart.X * dpi.DpiScaleX), Top = (int)Math.Floor(surfaceStart.Y * dpi.DpiScaleY),
        Right = (int)Math.Ceiling(surfaceEnd.X * dpi.DpiScaleX), Bottom = (int)Math.Ceiling(surfaceEnd.Y * dpi.DpiScaleY)
      };
      placement.Screen = new FastContracts.LayoutRect {
        Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom
      };
    }

    /// <summary>Captures the current screen bounds for a typed layout request.</summary>
    private FastContracts.LayoutRect CurrentLayoutScreen() {
      return new FastContracts.LayoutRect {
        Left = CurrentScreenLeft, Top = CurrentScreenTop,
        Right = CurrentScreenLeft + CurrentScreenWidth, Bottom = CurrentScreenTop + CurrentScreenHight
      };
    }

    private void setMinHeight() {
      F.Debounce(() => {
        F.RunUI(() => {
          var decision = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
            Operation = FastContracts.LayoutOperation.MinimumHeight,
            PanelMinHeight = MainPanel.MinHeight, InputPanelHeight = InputControl.ActualHeight,
            CommandsHeight = CmdsPanel.ActualHeight,
            // Measure only chrome inside MainPanel; the surface margins and border are outside its minimum height.
            BorderHeight = ResultScorllMain.TranslatePoint(new Point(0, 0), MainPanel).Y
                           - InputControl.ActualHeight - CmdsPanel.ActualHeight,
            MaxHeight = maxHeight
          });
          ResultScorllMain.MinHeight = decision.ResultMinHeight;
        });
      });
    }

    /// <summary>
    /// 尝试获取 WPF Image 控件所显示图片的本地文件路径。
    /// </summary>
    /// <param name="imageControl">要检查的 Image 控件</param>
    /// <returns>如果图片是从本地文件加载的，则返回其路径；否则返回 null 或空字符串</returns>
    public string GetImageFilePath(Image imageControl) {
      if (imageControl?.Source is BitmapImage bitmapImage) {
        if (bitmapImage.UriSource != null) {
          if (bitmapImage.UriSource.IsFile) {
            return bitmapImage.UriSource.LocalPath;
          } else if (bitmapImage.UriSource.IsAbsoluteUri && bitmapImage.UriSource.Scheme == "file") {
            return bitmapImage.UriSource.LocalPath;
          } else if (bitmapImage.UriSource.Scheme == "pack") {
            return null;
          } else {
            return bitmapImage.UriSource.AbsoluteUri;
          }
        }
      }

      return null;
    }

    /// <summary>
    /// 将 System.Windows.Media.PixelFormat 映射到 SkiaSharp.SKColorType。
    /// </summary>
    private static SKColorType MapPixelFormatToSKColorType(PixelFormat pixelFormat) {
      if (pixelFormat == PixelFormats.Bgra32 || pixelFormat == PixelFormats.Pbgra32 ||
          pixelFormat == PixelFormats.Bgr24) {
        return SKColorType.Bgra8888;
      }

      if (pixelFormat == PixelFormats.Gray8) {
        return SKColorType.Gray8;
      }

      // 添加更多你可能需要的映射
      return SKColorType.Unknown;
    }


    bool hasClearTempFile = false;

    private void fixDpi() {
      fixDpi(IsVisible && Hwnd != IntPtr.Zero
        ? Screen.FromHandle(Hwnd)
        : Screen.FromHandle(App.topTitle == "MsgBox" ? App.topHwnd : App.LastWindowHwnd));
    }

    /// <summary>Applies the main window's existing physical-DPI layout rule for one screen.</summary>
    private void fixDpi(Screen screen) {
      // 自适应分辨力 DPI
      try {
        if (!dpisOfRect.TryGetValue(screen.WorkingArea, out var dpi)) {
          MonitorDpiHelper.GetRawDpiForScreen(screen, out dpi, out _);
          dpisOfRect[screen.WorkingArea] = dpi;
        }

        if (!defaultWindowScale.HasValue) {
          MonitorDpiHelper.GetRawDpiForScreen(Screen.PrimaryScreen, out var primaryDpi, out _);
          defaultWindowScale = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
            Operation = FastContracts.LayoutOperation.DefaultWindowScale, Dpi = primaryDpi
          }).Ratio;
        }
        var decision = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
          Operation = FastContracts.LayoutOperation.Scale, Dpi = dpi,
          ManualScale = EffectiveManualScale, SystemScale = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX,
          DesignWidth = MarkdownRenderer.MaxWidth, GridWidth = MainGrid.ActualWidth
        });
        ratio = decision.Ratio;
        if (!decision.ApplyScale) return;
        MaxWidth = decision.ScaledWidth;
        Viewbox.Width = decision.GridWidth;

        // image
        foreach (var result in InfoPanel.Children) {
          if (result is RichTextBox rbox) {
            replaceImages(rbox, decision.Dpi);
          }
        }
      } catch (Exception e) {
        Log.Error(e, "fixDpi");
      }
    }

    /// <summary>Reapplies physical sizing after WPF changes its actual rendering DPI.</summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) {
      base.OnDpiChanged(oldDpi, newDpi);
      Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => {
        if (Hwnd != IntPtr.Zero) fixDpi(Screen.FromHandle(Hwnd));
      }));
    }

    string mainWindowScreenDeviceName;

    /// <summary>Reapplies the existing main-window scale once when dragging across monitors.</summary>
    private void MainWindow_OnLocationChanged(object sender, EventArgs e) {
      if (Hwnd == IntPtr.Zero) return;
      var screen = Screen.FromHandle(Hwnd);
      if (screen.DeviceName == mainWindowScreenDeviceName) return;
      mainWindowScreenDeviceName = screen.DeviceName;
      fixDpi(screen);
    }

    double top; // 未缩放
    double left; // 未缩放

    public int xFromMouseRight;
    public int yFromMouseRight;

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow([In] IntPtr hmonitor);

    double topFromMouseRight;
    double leftFromMouseRight;
    public static double ratio = 1;
    WindowApi.RECT lastScreen;
    WindowApi.RECT fastRect;
    double maxHeight = 200;

    /// <summary>Collects public window facts and applies closed placement decisions to this UI only.</summary>
    private void ToMiddle_() {
      var target = new WindowApi.RECT();
      WindowApi.GetWindowRect(App.topTitle == "MsgBox" ? App.topHwnd : App.LastWindowHwnd, ref target);
      var mirrorTarget = App.topHwnd != App.LastWindowHwnd && App.topTitle == "MsgBox";
      fastRect = new WindowApi.RECT();
      WindowApi.GetWindowRect(Hwnd, ref fastRect);
      foreach (var screen in App.screenRects) {
        var decision = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
          Target = LayoutRect(target), Own = LayoutRect(fastRect), Screen = LayoutRect(screen),
          LastScreen = LayoutRect(lastScreen),
          CurrentScreen = CurrentLayoutScreen(), MirrorTarget = mirrorTarget,
          InitializeExtents = !hasInitScreenSize,
          MinLeft = minScreenLeft, MinTop = minScreenTop, MaxRight = maxScreenRight, MaxBottom = maxScreenBottom,
          MouseX = xFromMouseRight, MouseY = yFromMouseRight,
          RecentMouse = App.topTitle != "MsgBox" && DateTime.Now.Subtract(InputHook.rightDownTime).TotalMilliseconds < 8000,
          InputHeight = InputControl.ActualHeight, Left = left, Top = top,
          WindowLeft = Left, ActualWidth = ActualWidth, ActualHeight = ActualHeight,
          SurfaceMarginTop = WindowSurface.Margin.Top, MaxHeight = maxHeight,
          LimitLeft = limitLeft, LimitTop = limitTop, MinimumMargin = minMarginToScreen,
          Visible = Visibility == Visibility.Visible, Ratio = ratio,
          InputPanelHeight = InputControl.ActualHeight, CommandsHeight = CmdsPanel.ActualHeight,
          BorderHeight = BorderHeith
        });
        mirrorTarget = false;
        target = NativeRect(decision.Target);
        lastScreen = NativeRect(decision.LastScreen);
        minScreenLeft = decision.MinLeft;
        minScreenTop = decision.MinTop;
        maxScreenRight = decision.MaxRight;
        maxScreenBottom = decision.MaxBottom;
        CurrentScreenLeft = decision.CurrentScreen.Left;
        CurrentScreenTop = decision.CurrentScreen.Top;
        CurrentScreenWidth = decision.CurrentScreen.Right - decision.CurrentScreen.Left;
        CurrentScreenHight = decision.CurrentScreen.Bottom - decision.CurrentScreen.Top;
        xFromMouseRight = decision.MouseX;
        left = decision.Left;
        top = decision.Top;
        maxHeight = decision.MaxHeight;
        limitLeft = decision.LimitLeft;
        limitTop = decision.LimitTop;
        if (decision.Action == 1) {
          topFromMouseRight = top;
          leftFromMouseRight = left;
          Runner.aThread = () => {
            Thread.Sleep(2000);
            topFromMouseRight = 0;
          };
          return;
        }
        if (decision.Action == 2 || decision.Action == 3) {
          WindowSurface.Margin = decision.Action == 3 ? new Thickness(12, 0, 12, 0) : new Thickness(12);
          UpdateLayout();
          if (decision.Action == 3) {
            var constrained = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
              Operation = FastContracts.LayoutOperation.ConstrainedResultHeight,
              MaxHeight = maxHeight, Ratio = ratio,
              InputPanelHeight = InputControl.ActualHeight,
              CommandsHeight = CmdsPanel.ActualHeight, BorderHeight = BorderHeith
            });
            ResultScorllMain.MaxHeight = constrained.ResultMaxHeight;
            ResultScorllMain.Height = ResultScorllMain.MaxHeight;
          }
        }
      }
    }

    /// <summary>Strips native handles from geometry crossing the Core boundary.</summary>
    private static FastContracts.LayoutRect LayoutRect(WindowApi.RECT value) {
      return new FastContracts.LayoutRect { Left = value.Left, Top = value.Top, Right = value.Right, Bottom = value.Bottom };
    }

    /// <summary>Restores a validated geometry result for existing public UI state.</summary>
    private static WindowApi.RECT NativeRect(FastContracts.LayoutRect value) {
      return new WindowApi.RECT { Left = value.Left, Top = value.Top, Right = value.Right, Bottom = value.Bottom };
    }
    /// <summary>Updates image DPI without retaining file handles and removes available expired cache files.</summary>
    public void replaceImages(RichTextBox rbox, uint dpi) {
      if (EffectiveManualScale - 1 > 0.1) {
        dpi = (uint)Math.Round(dpi * EffectiveManualScale);
      }

      foreach (var pair2 in MarkdownRenderer.imagesTime) {
        var k2 = pair2.Key;
        var image = rbox.Document.FindName(k2) as Image;

        if (image != null) {
          var src_ = GetImageFilePath(image);
          var src = src_;
          if (src == null && image.Tag != null) {
            src = image.Tag.ToString();
          }

          if (src != null) {
            if (!hasClearTempFile) {
              hasClearTempFile = !hasClearTempFile;
              Runner.aThread = () => {
                Thread.Sleep(3000);
                foreach (FileInfo file in new DirectoryInfo(App.tempDir).GetFiles()) {
                  if (DateTime.Now.Subtract(file.CreationTime).TotalMilliseconds > 7 * 24 * 3600_000L) {
                    // An image may still be displayed or held by another process; retry on a later run.
                    try {
                      file.Delete();
                    } catch (IOException) {
                    } catch (UnauthorizedAccessException) {
                    }
                  }
                }
              };
            }

            var dSuffix = @"(_\d+)?\.(?<suffix>[a-zA-Z$_][a-zA-Z$0-9_]*)$";
            var path = Regex.Replace(src, dSuffix,
              "_" + dpi + ".${suffix}");

            if (dpi == 96 && !path.StartsWith("http") && !new FileInfo(path).Exists) {
              path = Regex.Replace(src, @"_\d+\.([a-zA-Z$_][a-zA-Z$0-9_]*)$", $".$1");
            }

            if (Math.Abs(EffectiveManualScale - 1) > 0.1 && !path.StartsWith("http") && !new FileInfo(path).Exists) {
              var svgPath = Regex.Replace(path, dSuffix, ".svg");
              if (new FileInfo(svgPath).Exists && !new FileInfo(path).Exists) {
                var dpi_ = dpi;
                Runner.aThread = () => {
                  F.svg2Pngs(svgPath, path, dpi_);
                  F.RunUI(() => { ToMiddle(); });
                };
              }
            }

            double maxImageWidth = MarkdownRenderer.maxImageWidth;
            var pageWidth = rbox.Document.PageWidth;
            if (!double.IsNaN(pageWidth) && !double.IsInfinity(pageWidth) && pageWidth > 0) {
              maxImageWidth = Math.Min(maxImageWidth,
                Math.Max(1, pageWidth - rbox.Document.PagePadding.Left -
                            rbox.Document.PagePadding.Right - MarkdownRenderer.marginLeft));
            }

            image.MaxWidth = maxImageWidth;
            if (image.Width > maxImageWidth) {
              image.Stretch = Stretch.Uniform;
              image.Height = double.NaN;
            }

            var displayWidth = !double.IsNaN(image.Width) && !double.IsInfinity(image.Width) && image.Width > 0
              ? Math.Min(image.Width, maxImageWidth)
              : Math.Min(image.ActualWidth, maxImageWidth);


            if (path != src_ || path.StartsWith("http")) {
              if (!path.StartsWith("http") && new FileInfo(path).Exists) {
                try {
                  BitmapImage bitmap = new BitmapImage();
                  bitmap.BeginInit();
                  bitmap.CacheOption = BitmapCacheOption.OnLoad;
                  bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                  bitmap.UriSource = new Uri(path, UriKind.Absolute);
                  bitmap.EndInit();
                  image.Width = displayWidth;
                  image.Height = double.NaN;
                  image.Stretch = Stretch.Uniform;
                  image.Source = bitmap;
                } catch (Exception) {
                }
              } else if (path.StartsWith("http")) {
                if (image.Width < 2 || image.Source == null) continue;
                if (dpi == 96) continue;
                var file = path;
                file = App.tempDir + file.ToMD5() +
                       Regex.Match(file, @"\.[a-zA-Z$_][a-zA-Z$0-9_]*$").Value;
                var outputImagePath = Regex.Replace(file, @"\.([a-zA-Z$_][a-zA-Z$0-9_]*)$", $"_{dpi}.$1");
                if (!(new FileInfo(outputImagePath).Exists)) {
                  using (var originalBitmap = ToSKBitmap((BitmapSource)image.Source)) {
                    var original = Regex.Replace(outputImagePath,
                      dSuffix, "_" + 96 + ".${suffix}");
                    if (!(new FileInfo(original).Exists)) {
                      using (var outputStream = File.OpenWrite(original)) {
                        SKEncodedImageFormat format = F.GetImageFormat(original);
                        originalBitmap.Encode(outputStream, format, 100);
                      }
                    }

                    int newWidth = (int)Math.Round((originalBitmap.Width / 96.0) * dpi);
                    int newHeight = (int)Math.Round((originalBitmap.Height / 96.0) * dpi);
                      using (var newBitmap = new SKBitmap(newWidth, newHeight)) {
                        using (var canvas = new SKCanvas(newBitmap)) {
                        using (var originalImage = SKImage.FromBitmap(originalBitmap)) {
                          canvas.DrawImage(originalImage,
                            SKRect.Create(0, 0, originalBitmap.Width, originalBitmap.Height),
                            SKRect.Create(0, 0, newWidth, newHeight),
                            new SKSamplingOptions(SKCubicResampler.Mitchell));
                        }
                      }
                     
                     
                      using (var outputStream = File.OpenWrite(outputImagePath)) {
                        SKEncodedImageFormat format = F.GetImageFormat(outputImagePath);
                        newBitmap.Encode(outputStream, format, 100);
                      }
                    }
                  }
                }

                BitmapImage bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bitmap.UriSource = new Uri(outputImagePath, UriKind.Absolute);
                bitmap.EndInit();
                image.Width = displayWidth;
                image.Height = double.NaN;
                image.Stretch = Stretch.Uniform;
                image.Source = bitmap;
              }
            }
          }
        }
      }
    }

    static IntPtr inputHwnd = IntPtr.Zero;

    #endregion

    #region 命令筛选

    // 查找命令
    private void FindCmd_(Action onApplied = null) {
      if (CmdTextBox.Text == ".") {
        // var ls = lastAddCmds.FindAll(v => v.canArgs).ToList();
        // if (ls.Count > 0) {
        //   ClearSelectvableCmds();
        //   foreach (var v in ls) {
        //     AddSelectableCmds(v);
        //   }
        //
        //   return;
        // }


        findKeyString = ">";
      } else if (cmdString.Contains(".")) {
        findKeyString = cmdString.Substring(0, cmdString.IndexOf(".")); //更新查找内容
      } else {
        findKeyString = cmdString;
      }


      if (findKeyString != null) {
        CurrentSearch.Find(findKeyString, onApplied);
        TopPathCmd.AddDir(App.GetCachedExplorerPath());
        findKeyString = null; //清空本次查找的内容   有新的时递归
      }

      if (findKeyString != null) //有新关键字 递归
      {
        FindCmd_(onApplied);
      }
    }

    public string cmdStrAll = null;
    public bool isCtrlF = false;
    RichTextBoxSearchHelper currentSearchRichBox = null;
    private long pendingFindGeneration;
    private long pendingOrdinaryFindGeneration = -1;
    private string pendingOrdinaryFindText;
    private static readonly bool searchTimingEnabled =
      string.Equals(Environment.GetEnvironmentVariable("FAST_SEARCH_TIMING"), "1", StringComparison.Ordinal);
    private long searchTimingSequence;
    private long activeSearchTimingSequence;
    private long activeSearchTimingInputGeneration = -1;
    private long searchTimingInputStartedAt;
    private int searchTimingInputLength;

    private void OnChanged_CmdTextBox(object sender, TextChangedEventArgs e) {
      ConfigurationSelectionRevision++;
      ClearConfigurationSelectionTip();
      if (cmdTipInput != CmdTextBox.Text) cmdTipInput = null;
      // A single trailing space keeps the previous command selection. Finish its pending search first.
      if (!isCtrlF && IsVisible && !isStartInputArgs &&
          pendingOrdinaryFindGeneration == pendingFindGeneration &&
          CmdTextBox.Text == pendingOrdinaryFindText + spaceChar) {
        pendingOrdinaryFindGeneration = -1;
        FindCmd();
      }
      pendingFindGeneration++;
      if (searchTimingEnabled) {
        activeSearchTimingSequence = Interlocked.Increment(ref searchTimingSequence);
        activeSearchTimingInputGeneration = pendingFindGeneration;
        searchTimingInputStartedAt = Stopwatch.GetTimestamp();
        searchTimingInputLength = CmdTextBox.Text.Length;
        if (!isCtrlF) TraceCommandSearchTiming("input-change", 0);
      }
      if (isCtrlF) {
        F.Debounce(() => { findInRich(); }, 300);


        return;
      }

      Placeholder = Placeholder;
      if (CmdTextBox.Text == restText) return;

      OnChanged_CmdTextBox_(sender, e);
      lastCmdStr = CmdTextBox.Text;
      if (SelectedCmd?.InventoryEntry != null) ShowItemHint(SelectedCmd.InventoryEntry);
      else getDefaultCmd(lastCmdStr, true);
    }

    /// <summary>Restore the document when leaving the in-place search.</summary>
    internal void ExitRichSearch() {
      isCtrlF = false;
      currentSearchRichBox?.Dispose();
      currentSearchRichBox = null;
      UpdateResultBackground(lastDoc);
    }

    /// <summary>Reindex refreshed popup content only when the popup owns the active search.</summary>
    internal void RefreshPopupSearch(RichTextBox box) {
      if (isCtrlF && lastDoc == box) findInRich();
    }

    private void findInRich() {
      F.RunUI(() => {
        if (!isCtrlF) return;
        currentSearchRichBox?.Dispose();
        currentSearchRichBox = null;
        if (lastDoc != null && !string.IsNullOrWhiteSpace(CmdTextBox.Text)) {
          currentSearchRichBox = new RichTextBoxSearchHelper(lastDoc);
          int n = currentSearchRichBox.Search(CmdTextBox.Text);

          setCmdTip("   " + IconFont.find + " " + (currentSearchRichBox.CurrentIndex + 1) + "/" + n + f3Tip);
        } else {
          setCmdTip("   " + IconFont.find);
        }
      });
    }

    public string lastCmdStr;
    bool isAdd = false; // 命令字符增加

    /// <summary>
    /// 上一次主动触发的命令
    /// </summary>
    public CmdBean lastCmd;

    public CmdBean lastClipboardCmd;

    private CmdBean quantitySelection;
    private string quantityPrefix;
    private long requestedPickGeneration = -1;

    /// <summary>Keep a quick Ctrl tap tied to the same pending search and original item, even during debounce.</summary>
    private bool AwaitItemQuantity() {
      if (SelectedCmd != null || quantitySelection == null || d1 == null || !IsVisible || isCtrlF ||
          pendingOrdinaryFindGeneration != pendingFindGeneration || pendingOrdinaryFindText != CmdTextBox.Text)
        return false;
      requestedPickGeneration = pendingFindGeneration;
      return true;
    }

    double? d1 = null;
    double? d2 = null;
    Dictionary<string, string> dd;

    bool isAutoToChinese = false;
    bool isAutoAddSpace = false;

    private void OnChanged_CmdTextBox_(object sender, TextChangedEventArgs e) {
      int changedOffset = 0;
      foreach (var ee in e.Changes) {
        isAdd = ee.AddedLength > ee.RemovedLength;
        changedOffset = ee.Offset;
      }

      cmdString = CmdTextBox.Text;
      if (!string.IsNullOrWhiteSpace(cmdString)) {
        cmdStrAll = cmdString;
        OnInput();
      }

      if (cmdString.IsNotEmpty()) {
        Arguments = null;
      }

      cmdString = handleStartNumOfCmdstr(cmdString);

      // >  ➞  中文输入
      if (!isAutoToChinese && Regex.IsMatch(cmdString, @"^\s*[>.]")) {
        isAutoToChinese = true;
        SetSearchInputMode(true);
      }

      if (!isAutoAddSpace && (cmdString == ">" || cmdString == ".")) {
        isAutoAddSpace = true;
        Runner.aThread = () => {
          Thread.Sleep(200);
          F.RunUI(() => {
            if (CmdTextBox.Text == ">" || CmdTextBox.Text == ".") {
              Keyboard.Press(Key.Space);
              Keyboard.Release(Key.Space);
            }
          });
        };
      }


      // 参数
      //   xxx.arg
      //   xxx  arg
      //   x arg
      var hasArg = false;
      var isStartArg = false;
      var indexDoubleSpace = cmdString.IndexOf("  ");
      var isOneCharCmd = Regex.IsMatch(cmdString, @"^[A-Za-z] ");
      if (!cmdString.Contains(twoDotChar) && (
        isOneCharCmd ||
        cmdString.Contains(dotChar) ||
        cmdString.Contains("  "))) {
        hasArg = true;

        isStartArg = Arguments.IsNullOrEmpty();
        var indexDot = cmdString.IndexOf(dotChar);
        if (isOneCharCmd) {
          Arguments = cmdString.Substring(2).TrimStart();
          cmdString = cmdString.Substring(0, 1);
        } else if (indexDot > -1 && (indexDoubleSpace == -1 || indexDot < indexDoubleSpace)) {
          try {
            Arguments = cmdString.Substring(indexDot + 1).TrimStart();
            cmdString = cmdString.Substring(0, indexDot);
          } catch (Exception) {
          }
        } else {
          Arguments = cmdString.Substring(indexDoubleSpace).TrimStart();
          cmdString = cmdString.Substring(0, indexDoubleSpace);
        }

        if (Arguments.Length == 1) {
          setCmdTip("");
        }

        CmdTextBoxBackground.Text = cmdString;
        CmdTextBoxBackgroundBorder.Visibility = Visibility.Visible;

        F.Debounce(() => {
          if (SelectedCmd?.WhatEnum == CmdWhatEnum.Js && !SelectedCmd.IsContentItem) {
            var child = Regex.Match(SelectedCmd.Name, "(?<=\\[).+(?=\\])").Value;
            SelectedCmd.Arguments = Arguments;
            SelectedCmd.Search = cmdString;
            CmdBeanHandler.handleHas(SelectedCmd);
            var jsCmd = CmdBeanHandler.getJsCmdBean(SelectedCmd, child, true);
            jsCmd.typeEvent = "onInput";
            jsCmd.cmdStr = cmdStrAll;
            GrpcMessageBus.Publish(Channels.ToRunJsCmd, Json.ToJson(jsCmd));
          }
        }, 300);
      } else {
        if (SelectedCmd != null) {
          SelectedCmd.Select();
        } else {
          setCmdTip("");
        }

        CmdTextBoxBackgroundBorder.Visibility = Visibility.Collapsed;
        CmdTextBoxBackground.Text = "";
      }

      d1 = null;
      d2 = null;
      dd = null;
      handleNumOfCmdstr(ref cmdString, ref d1, ref dd, ref d2);
      // Keep an explicitly chosen box selected when several items have the same label.
      if (SelectedCmd != null && d1 == null && CmdTextBox.Text.EndsWith(" ")) {
        quantitySelection = SelectedCmd.InventoryEntry == null ? null : SelectedCmd;
        quantityPrefix = CmdTextBox.Text;
      } else if (quantitySelection != null) {
        if (d1 == null || !CmdTextBox.Text.StartsWith(quantityPrefix, StringComparison.Ordinal) ||
            !Regex.IsMatch(CmdTextBox.Text.Substring(quantityPrefix.Length), @"^[+-]?\d+$")) {
          quantitySelection = null;
        } else if (SelectedCmd != null) {
          quantitySelection = SelectedCmd.InventoryEntry == null ? null : SelectedCmd;
        }
      }


      if (hasArg) {
        if (isStartArg && !isStartInputArgs) {
          // 筛选命令  去掉不需要参数的命令
          isStartInputArgs = true;
          ClearSelectvableCmds();
          SelectStatusBarCmd(null);
          FindCmd();
        }

        return;
      }

      if (Regex.IsMatch(cmdString, @"\S [^\s\d]$")) {
        return;
      }

      isPutOneSpace = cmdString.Length > 0 && cmdString[cmdString.Length - 1] == spaceChar;
      isStartInputArgs = cmdString.Contains(dotChar); //开始输入参数
      // isStartInputMultiLineArg = SelectedCmd != null && cmdString.Contains(twoDotChar); //开始输入多行参数

      if (cmdString == "") {
        //清理
        ClearSelectvableCmds();
        SelectStatusBarCmd(null);

        HideDoubleLine();
        return;
      }


      if (!isPutOneSpace) {
        if (!isStartInputArgs) { //开始输入参数时 停止搜索命令
          isStartInputFirstDot = false;
          //清理
          ClearSelectvableCmds();
          SelectStatusBarCmd(null);

          QueueFindCmd();
        } else if (!isStartInputFirstDot) {
          //第一次输入.时  筛选命令  去掉不需要参数的命令 在FindCmd()去

          isStartInputFirstDot = true;

          //清理
          ClearSelectvableCmds();
          SelectStatusBarCmd(null);

          FindCmd();
        }


        //查找状态栏命令
        inputStatusBarCmdString = "";
        StatusBarTool.FindCmds();
      }

      if (isStartInputArgs) {
        // 有状态栏命令 显示无参命令
        hasStartCmd = StatusBarTool.HasCmd();

        // 引号自动补全
        if (isAdd) {
          var matchs = Regex.Matches(CmdTextBox.Text, @"[\'""]");
          if (matchs.Count % 2 == 1 && (CmdTextBox.Text.EndsWith("\'") || CmdTextBox.Text.EndsWith("\""))) {
            var lastChar = CmdTextBox.Text.Substring(CmdTextBox.Text.Length - 1);
            CmdTextBox.Text = CmdTextBox.Text + lastChar;
            CmdTextBox.Select(CmdTextBox.Text.Length - 1, 0);
          }
        } else {
          if (changedOffset != 0 && changedOffset < cmdString.Length) {
            var delStr = lastCmdStr.Substring(changedOffset, 1);
            if ("'\"".Contains(delStr) && cmdString.Substring(changedOffset, 1) == delStr) {
              CmdTextBox.Text = CmdTextBox.Text.Remove(changedOffset, 1);
              CmdTextBox.Select(changedOffset, 0);
            }
          }
        }


        if (hasStartCmd || (!hasStartCmd && hasStartCmdLast)) {
          //清理
          ClearSelectvableCmds();
          SelectStatusBarCmd(null);

          FindCmd();
        }

        hasStartCmdLast = hasStartCmd;
      }

      if (CmdTextBox.AcceptsReturn) {
        CmdTextBox.AcceptsReturn = false;
        SelectStatusBarCmd(null);
      }

      #region 双空格执行

        if (!isPutTwoSpace) {
          isPutTwoSpace = isPutOneSpace && (cmdString.Length > 1 && cmdString[cmdString.Length - 2] == spaceChar);
        }

        if (isPutTwoSpace) {
          isPutTwoSpace = !isPutTwoSpace;


          if (SelectedCmd != null) {
            // RunSelectedCmd();
            SelectedCmd.Arguments = cmdString.Substring(indexDoubleSpace).Trim();
          } else {
            //非双空格执行　→　普通字符(删除连续空格)
            cmdString = cmdString.Replace(twoSpace, aSpace);
            CmdTextBox.Text = cmdString;
          }

          CursorToEnd();
        }

      #endregion
    }

    public string handleStartNumOfCmdstr(string cmdString) {
      // 1 2 ms ➞ ms 1 2
      var r = Regex.Replace(cmdString, @"(?<=^\s*)(?<d>-?\d+(\.\d+)?(\s+(-?\d+(\.\d+)?))?)(?<sp>\s+)(?<other>\S+)",
        "${other}${sp}${d}");
      return r;
    }

    public void handleNumOfCmdstr(ref string cmdString, ref double? d1, ref Dictionary<string, string> dd,
      ref double? d2) {
      var cmdString_ = cmdString;

      var regex = new Regex(@"\s+-?(0|[1-9]\d*)(\.\d+)?");
      var match = regex.Match(cmdString_);
      bool has = false;
      var cmdString2 = cmdString_.TrimEnd();
      string spaceEnd = null;
      var isEndSpace = cmdString_.EndsWith(" ");
      if (isEndSpace) {
        spaceEnd = "";
        for (int i = 0; i < cmdString_.Length - cmdString2.Length; i++) {
          spaceEnd += " ";
        }

        cmdString_ = cmdString2;
      }

      while (match.Success) {
        var d = match.Groups[0].Value;
        var index = match.Groups[0].Index;
        has = true;
        var d_ = d.Trim();
        if (d_.Length >= 1) {
          cmdString_ = cmdString_.Substring(0, index) + Regex.Replace(d, @".", "\ufff8") +
                       cmdString_.Substring(index + d.Length);
        }

        d = d_;
        if (d1 == null) {
          d1 = double.Parse(d);
          cmdString_ += " " + d + " " + "/d";
        } else {
          d2 = double.Parse(d);
          cmdString_ += " " + d + " " + "/d2";
        }

        if (dd == null) {
          dd = new DefaultDictionary<string, string>();
        }

        var lastKey = Regex.Split(cmdString_.Sub(0, index).Trim(), @"\s+").Last();

        dd[lastKey] = d;

        if (d2 != null) break;
        match = match.NextMatch();
      }

      if (has) {
        cmdString_ = cmdString_.Replace("\ufff8", "");
      }

      if (isEndSpace) {
        cmdString_ += spaceEnd;
      }

      if (!Regex.IsMatch(cmdString, @"^. ")) {
        cmdString = cmdString_;
      }
    }


    /// <summary>
    /// 删除代码多余缩进
    /// </summary>
    /// <param name="code"></param>
    /// <returns></returns>
    private static string TrimStartCode(string code) {
      var lastLine = code.Substring(code.LastIndexOf('\n') + 1);

      if (lastLine.StartsWith(" ")) {
        var leftSpaceStr = "";

        var leftSpaceStrMatch = Regex.Matches(lastLine, @"^\s+");

        foreach (Match o in leftSpaceStrMatch) {
          leftSpaceStr = o.Value;
          break;
        }


        var lines = code.Split('\n');

        if (lines.Length > 1) {
          var isRetract = true; // 每行都有这么多空格
          var isFirstLine = true;
          var spaceStrMin = leftSpaceStr;

          foreach (var str in lines) {
            if (isFirstLine) {
              // 第一行忽略
              isFirstLine = !isFirstLine;
              continue;
            }

            if (Regex.IsMatch(str, @"^\s*$")) // 忽略空行
            {
              continue;
            }

            isRetract = isRetract && str.StartsWith(leftSpaceStr);

            if (!isRetract) {
              // 最小空格数
              var _leftSpaceStrMatch = Regex.Matches(str, @"^\s+");
              foreach (Match o in _leftSpaceStrMatch) {
                if (o.Value.Length < spaceStrMin.Length) {
                  spaceStrMin = o.Value;
                }

                break;
              }

              if (_leftSpaceStrMatch.Count == 0) {
                spaceStrMin = "";
              }
            }
          }


          if (isRetract) {
            code = code.TrimStart();
            code = code.Replace('\n' + leftSpaceStr, "\n");
          } else if (leftSpaceStr != spaceStrMin && spaceStrMin != "") {
            code = code.TrimStart();
            code = code.Replace('\n' + spaceStrMin, "\n");
          }
        }
      }

      return code;
    }

    public string Arguments = null;

    private volatile bool selectedCommandPending;

    /// <summary>Reports a selected command still preparing so repeat Ctrl taps cannot queue it again.</summary>
    internal bool IsSelectedCommandPending {
      get { return selectedCommandPending; }
    }

    public void RunSelectedCmd() {
      RunSelectedCmdCore(null);
    }

    /// <summary>Only native search input handlers mint API-device preparation authority.</summary>
    internal void RunSelectedCmdFromNativeInput() {
      if (SelectedCmd?.InventoryEntry is ItemSearch.Entry entry) {
        if (selectedCommandPending || !IsVisible || SelectedCmd.isInvalid || !selectableCmds.ContainsKey(SelectedCmd)) return;
        var amount = entry.Quantity(CmdTextBox.Text);
        if (entry.Stock == 0 || amount < 1 || amount > entry.Stock) {
          ShowItemHint(entry);
          return;
        }
        Hide(restorePreviousWindow: true);
        System.Threading.Tasks.Task.Run(() => entry.Execute(amount));
        return;
      }
      RunSelectedCmdCore(ConfigurationRuntimeEffects.NativeApiDeviceLaunch.Capture(SelectedCmd));
    }

    /// <summary>Routes F1 and execution of the setup-only encryption candidate to the password field.</summary>
    private bool OpenMissingEncryptionPassword() {
      if (SelectedCmd?.NeedsEncryptionPassword != true || SelectedCmd.isInvalid) return false;
      Hide(restorePreviousWindow: false);
      ConfigurationRuntimeEffects.Open(scriptId: LocalContentEncryption.FeatureId, fieldKey: LocalContentEncryption.Field);
      return true;
    }

    /// <summary>Preserves generic command execution without granting remote callers native preparation authority.</summary>
    private void RunSelectedCmdCore(ConfigurationRuntimeEffects.NativeApiDeviceLaunch nativeApiLaunch) {
      if (SelectedCmd?.InventoryEntry != null) return;
      if (selectedCommandPending) return;
      if (SelectedCmd == null || CmdsPanel.ActualHeight == 0) {
        Hide();
        return;
      }

      if (OpenMissingEncryptionPassword()) return;
      if (SelectedCmd.WhatEnum != CmdWhatEnum.Tool ||
          (SelectedCmd.SourceName != "添加快捷粘贴" && SelectedCmd.SourceName != "剪切板"))
        TakeF24SelectionForClip();

      if (SelectedCmd.WhatEnum == CmdWhatEnum.Clipboard) {
        lastClipboardCmd = SelectedCmd;
      }

      SelectedCmd.Search = CmdTextBox.Text;
      if (CmdTextBox.Text.Contains("  ")) {
        SelectedCmd.Search = CmdTextBox.Text.Substring(0, CmdTextBox.Text.IndexOf("  ") + 1);
      }

      var sourceProcess = App.LastWindowsProcessName ?? "";
      lastCmdBeansOfTopProcessName[sourceProcess] = SelectedCmd;
      if (SelectedCmd.WhatEnum == CmdWhatEnum.Clipboard) {
        lastClipCmdOfTopProcessName[sourceProcess] = SelectedCmd;
      }

      // 参数
      if (cmdString.Contains(dotChar)) {
        try {
          SelectedCmd.Arguments = cmdString.Substring(cmdString.IndexOf(dotChar) + 1).TrimStart();
        } catch (Exception) {
        }
      } else {
        if (!CmdTextBox.Text.Contains("  ")) {
          SelectedCmd.Arguments = null;
        }
      }


      SelectedCmd.d = d1;
      SelectedCmd.d2 = d2;
      SelectedCmd.numbersBySearch = dd;

      SelectedCmd.Arguments = Arguments;
      if (Regex.IsMatch(CmdTextBox.Text, @"^\s*[>.]")) {
        SelectedCmd.Arguments = Regex.Replace(CmdTextBox.Text, @"^\s*\.", ">");
      }

      var selectedCmd = SelectedCmd;
      var usesSearchSource = selectedCmd.WhatEnum == CmdWhatEnum.Clip && IsVisible ||
        selectedCmd.WhatEnum == CmdWhatEnum.Js && !selectedCmd.IsAuto && WindowApi.GetForegroundWindow() == Hwnd;
      (IntPtr Window, uint Thread, uint Process)? searchSource = usesSearchSource
        ? SearchSource : null;
      selectedCommandPending = true;
      Runner.aThread = () => {
        try {
          if (nativeApiLaunch != null) CmdBeanHandler.RunNativeSelection(selectedCmd, nativeApiLaunch);
          else if (searchSource.HasValue) CmdBeanHandler.RunSearchSelection(selectedCmd, searchSource.Value);
          else selectedCmd.Run();
        } finally {
          F.RunUI(() => {
            try {
              lastCmd = selectedCmd;
              if (ReferenceEquals(SelectedCmd, selectedCmd)) {
                ClearSelectvableCmds();
                SelectedCmd = null;
                CmdTextBox.Text = "";
              }
            } finally {
              selectedCommandPending = false;
            }
          });
        }
      };
    }


    /// <summary>
    /// 曾显示过的命令
    /// </summary>
    Dictionary<CmdBean, Border> selectableCmdsOld = new Dictionary<CmdBean, Border>();

    /// <summary>
    /// 当前可选命令
    /// </summary>
    public Dictionary<CmdBean, Border> selectableCmds = new Dictionary<CmdBean, Border>();

    /// <summary>
    /// 当前可选命令列表
    /// </summary>
    public List<CmdBean> selectableCmdList = new List<CmdBean>();


    // 上一次添加的命令
    List<CmdBean> lastAddCmds = new List<CmdBean>();

    DateTime lastAddCmdsDateTime = DateTime.MinValue;

    public void AddSelectableCmds(List<CmdBean> cmdBeans, bool isAddFirst = false) {
      if (DateTime.Now.Subtract(lastDoubleF13).TotalMilliseconds < 1500) return;

      F.RunUI(() => {
        if (DateTime.Now.Subtract(lastAddCmdsDateTime).TotalMilliseconds > 1500) {
          lastAddCmds.Clear();
          ClearSelectvableCmds();
        }

        lastAddCmdsDateTime = DateTime.Now;

        var hasUserSelectCmd = false;
        foreach (var cmdBean in cmdBeans) {
          lastAddCmds.Add(cmdBean);
          AddSelectableCmds(cmdBean, isAddFirst);
          if (cmdBean == userSelectCmd) {
            hasUserSelectCmd = true;
          }
        }


        if (!hasUserSelectCmd) {
          userSelectCmd = null;
        }
      });
    }


    public void AddSelectableCmds(CmdBean cmd, bool isAddFirst = false) {
      setMinHeight();
      if (cmd.WhatEnum == CmdWhatEnum.Clipboard) {
        foreach (Border cmdBorder in CmdsPanel.Children) {
          var cmdGrid = (StackPanel)cmdBorder.Child;

          var icoTextBlock = (TextBlock)cmdGrid.Children[0];
          var nameTextBlock = (TextBlock)cmdGrid.Children[1];
          var name = nameTextBlock.Text;
          var icon = icoTextBlock.Text;
          if (icon == cmd.IcoString && name == cmd.Name) {
            return;
          }
        }
      }


      // 清理失效
      List<CmdBean> invalids = new List<CmdBean>();
      foreach (var e in selectableCmds.Keys) {
        if (e.isInvalid) {
          invalids.Add(e);
        }
      }

      foreach (var e in invalids) {
        if (CmdsPanel.Children.Contains(selectableCmds[e])) {
          CmdsPanel.Children.Remove(selectableCmds[e]);
        }

        selectableCmds.Remove(e);
      }


      if (cmd.isInvalid) return;


      // 限制显示个数
      if (selectableCmds.Count >= CurrentSearch.MaxResult && !isAddFirst) {
        return;
      }

      var isInsertSecond = false;
      if (selectableCmdList.Count > 0) {
        isInsertSecond = selectableCmdList[0].Name.StartsWith("log(");

        if (CmdsPanel.Children.Count == 0) {
          isInsertSecond = false;
        }
      }

      if (!selectableCmdList.Contains(cmd)) {
        if (isAddFirst) {
          selectableCmdList.Insert(isInsertSecond ? 1 : 0, cmd);
        } else {
          selectableCmdList.Add(cmd);
        }
      }


      if (selectableCmdsOld.ContainsKey(cmd)) {
        selectableCmdsOld[cmd].Visibility = Visibility.Visible;
        selectableCmds[cmd] = selectableCmdsOld[cmd];
        if (!CmdsPanel.Children.Contains(selectableCmdsOld[cmd])) {
          if (isAddFirst) {
            CmdsPanel.Children.Insert(isInsertSecond ? 1 : 0, selectableCmdsOld[cmd]);
          } else {
            CmdsPanel.Children.Add(selectableCmdsOld[cmd]);
          }
        }
      } else if (!selectableCmdsOld.ContainsKey(cmd)) {
        var cmdBorder = CopyView<Border>(CmdView);
        cmdBorder.MouseEnter += Cmd_OnMouseEnter;
        cmdBorder.MouseLeave += Cmd_OnMouseLeave;

        var cmdGrid = (StackPanel)cmdBorder.Child;
        cmdBorder.MouseLeftButtonDown += (object sender, MouseButtonEventArgs e) => {
          setCmdTip("");
          SelectCmd(cmd);
          RunSelectedCmdFromNativeInput();
        };
        var icoTextBlock = (TextBlock)cmdGrid.Children[0];
        var nameTextBlock = (TextBlock)cmdGrid.Children[1];
        var tipTextBlock = (TextBlock)cmdGrid.Children[2];

        CmdBeanHandler.SetSimpleName(cmd);

        var name = cmd.NameSimple ?? cmd.Name;

        nameTextBlock.Text = F.sepWithDoubleSpaces(name);

        var resultTip = cmd.InventoryEntry?.Detail ?? cmd.TipSearch;
        if (resultTip != null) {
          tipTextBlock.Text = resultTip;
          tipTextBlock.Tag = cmd.TipSearchInfo;
          tipTextBlock.MouseMove += SelectedTip_OnMouseMove;
          tipTextBlock.Unloaded += (s, e) => { tipTextBlock.MouseMove -= RichBox_OnMouseMove; };
        }

        if (cmd.InventoryEntry == null) icoTextBlock.Text = cmd.IcoString;
        else {
          icoTextBlock.Inlines.Clear();
          icoTextBlock.Inlines.Add(new InlineUIContainer(new Image {
            Source = cmd.InventoryEntry.Image, Width = 16, Height = 16, Stretch = Stretch.Uniform
          }) { BaselineAlignment = BaselineAlignment.Center });
        }


        // 当前窗口关联 图标颜色更深
        if (cmd.IsUseForLastWindow) {
          icoTextBlock.SetResourceReference(TextBlock.ForegroundProperty, "ConsoleContextIconBrush");
        }

        if (!CmdsPanel.Children.Contains(cmdBorder)) {
          if (isAddFirst) {
            CmdsPanel.Children.Insert(isInsertSecond ? 1 : 0, cmdBorder);
          } else {
            CmdsPanel.Children.Add(cmdBorder);
          }
        }

        selectableCmds[cmd] = cmdBorder;
        if (cmd.InventoryEntry == null) selectableCmdsOld[cmd] = selectableCmds[cmd];
      }

      if (isAddFirst && !isInsertSecond) {
        SelectCmd(null);
        SelectCmd(cmd);
        HideDoubleLine();
      } else if (userSelectCmd != null && isStartInputFirstDot) {
        SelectCmd(userSelectCmd);
        HideDoubleLine();
      } else if (selectableCmdList.Count == 1) {
        //选中第一个
        SelectCmd(cmd);
        HideDoubleLine();
      }
    }


    /// <summary>Clones a view and restores theme resources flattened by XAML serialization.</summary>
    private T CopyView<T>(UIElement control) {
      using (MemoryStream stream = new MemoryStream()) {
        XamlWriter.Save(control, stream);
        stream.Seek(0, SeekOrigin.Begin);
        var copy = XamlReader.Load(stream);
        if (control == Line) {
          ((Border)copy).SetResourceReference(Border.BackgroundProperty, "ConsoleResultDividerBrush");
        } else if (control == ResultState) {
          ((TextBlock)copy).SetResourceReference(TextBlock.ForegroundProperty, "ConsoleStatusTextBrush");
        } else if (control == CmdView) {
          var children = ((StackPanel)((Border)copy).Child).Children;
          ((TextBlock)children[0]).SetResourceReference(TextBlock.ForegroundProperty, "ConsoleTextBrush");
          ((TextBlock)children[1]).SetResourceReference(TextBlock.ForegroundProperty, "ConsoleTextBrush");
          ((TextBlock)children[2]).SetResourceReference(TextBlock.ForegroundProperty, "ConsoleStatusTextBrush");
        } else if (control == RichBox) {
          ((RichTextBox)copy).SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "ConsoleTextBrush");
        }
        return (T)copy;
      }
    }


    public void ClearSelectvableCmds() {
      setMinHeight();

      F.RunUI(() => {
        CmdsPanel.Children.Clear();
        selectableCmds.Clear();
        selectableCmdList.Clear();

        SelectCmd(null);
        CmdTextBox.MinWidth = 200;
        HideDoubleLine();
      });
    }


    public string cmdString = "";
    private bool isPutTwoSpace;

    /// <summary>
    /// 开头输入空格
    /// </summary>
    public bool isPutOneSpace;

    private string lastLastCmdString;
    private string lastCmdString; //回车输入的命令 或: 双空格输入的命令检索字符串
    private DateTime lastCmdStringTime = DateTime.MinValue; //回车输入的命令时间


    private string LastCmdString {
      get { return lastCmdString; }
      set {
        if (!value.Equals("")) {
          if (!string.IsNullOrEmpty(LastCmdString) && LastCmdString.Equals(value)) {
            lastLastCmdString = lastCmdString;
          }

          lastCmdString = value;
          lastCmdStringTime = DateTime.Now;
        }
      }
    }


    public CmdBean SelectedCmd;
    Border SelectedView;

    private CmdBean userSelectCmd;
    public CmdBean lastSelectCmd;

    /// <summary>Show the available stock and explain the normal numeric argument on the selected row.</summary>
    private void ShowItemHint(ItemSearch.Entry entry) {
      var amount = entry.Quantity(CmdTextBox.Text);
      setCmdTip(" " + entry.Hint(amount), entry.Stock == 0 || amount < 1 || amount > entry.Stock, isSelectionTip: true);
    }

    public void SelectCmd(CmdBean cmd) {
      if (!ReferenceEquals(SelectedCmd, cmd)) {
        ConfigurationSelectionRevision++;
        ClearConfigurationSelectionTip();
      }
      if (cmd == null) {
        SelectedCmd = null;
        SelectedTip.Text = "";
        SelectedTip.Tag = "";

        if (SelectedView != null) {
          SelectedView.Background = Brushes.Transparent;
          SelectedView.BorderBrush = Brushes.Transparent;
        }

        return;
      }

      if (SelectedCmd == cmd) return;

      OnSelectCmd();
      if (SelectedCmd != cmd) {
        setCmdTip("", isSelectionTip: true);
      }

      SelectedCmd = cmd;
      lastSelectCmd = cmd;
      Runner.aThread = () => {
        Thread.Sleep(330);
        F.RunUI(() => {
          // SelectedTip.Text = cmd.Tip;
          SelectedTip.Tag = I18n.T("Matching keywords: xx1 xxx2 ...");
        });
      };


      if (selectableCmdList.IndexOf(cmd) > 1) {
        // 记录用户选择命令
        userSelectCmd = cmd;
      }


      if (selectableCmds.ContainsKey(cmd)) {
        SelectedView = selectableCmds[cmd];
      }

      SelectedView.SetResourceReference(Border.BackgroundProperty, "ConsoleSelectionBrush");
      SelectedView.SetResourceReference(Border.BorderBrushProperty, "ConsoleSelectionBorderBrush");

      inputStatusBarCmdString = "";
      if (cmd.InventoryEntry != null) {
        SelectStatusBarCmd(null);
        ShowItemHint(cmd.InventoryEntry);
        return;
      }
      StatusBarTool.FindCmds(); // 查找状态栏命令
    }


    DateTime lastOnselectCmdTime = DateTime.MinValue;
    private bool isOnSelecting = false;

    /// <summary>
    /// 命令选中事件
    /// </summary>
    private void OnSelectCmd() {
      if (App.mainWindow.CmdTextBox.Focusable) {
        lastOnselectCmdTime = DateTime.Now;
        if (!isOnSelecting) {
          Runner.aThread = () => {
            isOnSelecting = true;
            while (DateTime.Now.Subtract(lastOnselectCmdTime).TotalMilliseconds < 300) // 延迟
            {
              Thread.Sleep(10);
            }

            isOnSelecting = false;
            SelectedCmd?.Select();
          };
        }
      }
    }


    public CmdBean SelectedStatusBarCmd;
    private string ctrlEnter;

    public void SelectStatusBarCmd(CmdBean cmd) {
      if (cmd == null) {
        SelectedStatusBarCmd = null;
        SelectedStatusBarCmdTextBlock.Visibility = Visibility.Collapsed;
      } else {
        SelectedStatusBarCmd = cmd;
        SelectedStatusBarCmdTextBlock.Text = cmd.Name + " " + ctrlEnter;
        SelectedStatusBarCmdTextBlock.Visibility = Visibility.Visible;
      }
    }


    SolidColorBrush transparent = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#00000001"));
    public string inputStatusBarCmdString;
    public bool isStartInputArgs;
    private bool isStartInputFirstDot;
    public bool hasStartCmd;
    private bool hasStartCmdLast;
    private char dotChar;
    private string twoDotChar = "..";
    private string aSpace;
    private string twoSpace;

    public Dictionary<string, CmdBean> lastCmdBeansOfTopProcessName = new Dictionary<string, CmdBean>();
    public Dictionary<string, CmdBean> lastClipCmdOfTopProcessName = new Dictionary<string, CmdBean>();

    public bool isFinding;
    string findKeyString;
    List<CmdBean> overMatchingCmds = new List<CmdBean>();
    List<CmdBean> unOverMatchingCmds = new List<CmdBean>();
    private char spaceChar;

    /// <summary>
    /// 空查询结果
    /// </summary>
    FindCmdResult emptyFindCmdResult = new FindCmdResult() {
      higherQuery = new List<CmdBean>(),
      lowerQuery = new List<CmdBean>()
    };


    /// <summary>
    /// Searches after the current command input remains unchanged for 230 milliseconds.
    /// </summary>
    private void QueueFindCmd() {
      if (LicenseRuntime.QueueSearchPreparation()) TraceCommandSearchTiming("license-prewarm-queued", 0);
      var generation = pendingFindGeneration;
      var text = CmdTextBox.Text;
      var command = cmdString;
      var search = CurrentSearch;
      var inArguments = isStartInputArgs;
      var firstDot = isStartInputFirstDot;
      pendingOrdinaryFindGeneration = generation;
      pendingOrdinaryFindText = text;
      F.Debounce(230, () => F.RunUI(() => {
        if (generation != pendingFindGeneration || pendingOrdinaryFindGeneration != generation ||
            !IsVisible || isCtrlF ||
            string.IsNullOrWhiteSpace(CmdTextBox.Text) || CmdTextBox.Text != text ||
            cmdString != command || !ReferenceEquals(CurrentSearch, search) ||
            isStartInputArgs != inArguments || isStartInputFirstDot != firstDot) return;
        TraceCommandSearchTiming("debounce-fire", 0);
        FindCmd();
      }));
    }

    /// <summary>Accepts results only for the input revision and search context that requested them.</summary>
    internal Action<List<CmdBean>, FastBroker.LicenseAccessException> CaptureCommandSearchResults(Search search, Action onApplied = null) {
      Action<List<CmdBean>, FastBroker.LicenseAccessException> publish = null;
      F.RunUI(() => {
        var generation = pendingFindGeneration;
        var text = CmdTextBox.Text;
        var command = cmdString;
        var inArguments = isStartInputArgs;
        var firstDot = isStartInputFirstDot;
        var maxResult = search.MaxResult;
        var timingSequence = activeSearchTimingSequence;
        var timingInputLength = searchTimingInputLength;
        var timingInputStartedAt = searchTimingInputStartedAt;
        var defer = !inArguments && !text.EndsWith(spaceChar.ToString());
        publish = (commands, restriction) => {
          Action apply = () => {
            if (generation != pendingFindGeneration || !IsVisible || isCtrlF ||
                CmdTextBox.Text != text || cmdString != command ||
                !ReferenceEquals(CurrentSearch, search) ||
                isStartInputArgs != inArguments || isStartInputFirstDot != firstDot) return;
            if (pendingOrdinaryFindGeneration == generation) pendingOrdinaryFindGeneration = -1;
            if (restriction != null) {
              ClearSelectvableCmds();
              SelectStatusBarCmd(null);
              LicenseRuntime.ShowRestriction(restriction.Status, restriction.PreviouslySubscribed);
              return;
            }
            var previousMaxResult = search.MaxResult;
            try {
              search.MaxResult = maxResult;
              AddSelectableCmds(commands);
              if (d1 != null && quantitySelection != null && selectableCmds.ContainsKey(quantitySelection)) {
                SelectCmd(quantitySelection);
                if (requestedPickGeneration == generation && !quantitySelection.isInvalid && IsKeyboardFocusWithin) {
                  requestedPickGeneration = -1;
                  RunSelectedCmdFromNativeInput();
                  return;
                }
              }
              HideDoubleLine();
              onApplied?.Invoke();
              TraceCommandSearchTiming("results-applied", 0, commands?.Count ?? 0,
                timingSequence, timingInputLength, timingInputStartedAt);
            } finally {
              search.MaxResult = previousMaxResult;
            }
          };
          // Process queued typing/deletion before displaying a synchronous Core reply.
          if (defer) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, apply);
          else F.RunUI(apply);
        };
      });
      return publish;
    }

    /// <summary>Writes bounded command-search timings only when explicitly enabled for this process.</summary>
    internal void TraceCommandSearchTiming(string phase, long phaseStartedAt, int? count = null,
      long sequence = -1, int inputLength = -1, long inputStartedAt = -1, long phaseEndedAt = 0) {
      if (!searchTimingEnabled) return;
      var now = phaseEndedAt == 0 ? Stopwatch.GetTimestamp() : phaseEndedAt;
      var start = inputStartedAt < 0 ? searchTimingInputStartedAt : inputStartedAt;
      var elapsedInputMs = start == 0 ? 0 : Math.Max(0, (now - start) * 1000L / Stopwatch.Frequency);
      var elapsedPhaseMs = phaseStartedAt == 0 ? 0 : Math.Max(0, (now - phaseStartedAt) * 1000L / Stopwatch.Frequency);
      var currentSequence = sequence < 0 ? activeSearchTimingSequence : sequence;
      var currentLength = inputLength < 0 ? searchTimingInputLength : inputLength;
      try {
        Log.log.Info("SEARCH-TIMING querySeq=" + currentSequence + ";inputGeneration=" + pendingFindGeneration +
          ";phase=" + phase + ";inputLength=" + currentLength +
          ";inputMs=" + elapsedInputMs + ";phaseMs=" + elapsedPhaseMs + (count.HasValue ? ";count=" + count.Value : ""));
      } catch { }
    }

    /// <summary>Indicates that an ordinary command search is currently running on the UI path.</summary>
    internal bool IsSearchTimingActive => searchTimingEnabled && isFinding;

    /// <summary>Returns the current unique query sequence for temporary timing checkpoints.</summary>
    internal long ActiveSearchTimingSequence => activeSearchTimingSequence;

    /// <summary>Reports whether invocation-scoped command-search timing was enabled at process start.</summary>
    internal static bool IsSearchTimingEnabled => searchTimingEnabled;

    private void FindCmd() {
      if (isFinding) {
        return;
      }

      isFinding = true;
      if (searchTimingEnabled && activeSearchTimingInputGeneration != pendingFindGeneration) {
        activeSearchTimingSequence = Interlocked.Increment(ref searchTimingSequence);
        activeSearchTimingInputGeneration = pendingFindGeneration;
      }
      var searchStartedAt = searchTimingEnabled ? Stopwatch.GetTimestamp() : 0;
      TraceCommandSearchTiming("find-start", 0);


#if DEBUG
// debug让异常抛出
      FindCmd_();





      TraceCommandSearchTiming("find-end", searchStartedAt);
      isFinding = false;
      OnInput();
      HideDoubleLine();
      return;
#else
      try {
        FindCmd_();
      } catch (Exception e) {
        Log.Error(I18n.T("Command search failed:") + " " + e.Message + "\n" + e.StackTrace);
      } finally {
        TraceCommandSearchTiming("find-end", searchStartedAt);
        isFinding = false;

        HideDoubleLine();
      }
#endif
    }

    private void HideDoubleLine() {
      // 影藏双分割线  显示第二根线

      // 命令与消息直之间
      Border line = null;
      Border nextLine = null;
      foreach (var child in InfoPanel.Children) {
        if (line == null) {
          line = child as Border;
        } else {
          nextLine = child as Border;
          if (nextLine != null) {
            break;
          }
        }
      }

      if (line != null) {
        if (selectableCmds.Count == 0 && selectableCmds.Count == 0) {
          line.Visibility = Visibility.Collapsed;
        } else {
          line.Visibility = Visibility.Visible;
        }
      }

      if (nextLine != null) {
        nextLine.Visibility = Visibility.Visible;
      }


      // 消息之间
      Border lastLine = null;
      foreach (var child in InfoPanel.Children) {
        var thisLine = child as Border;
        if (lastLine != null && thisLine != null) {
          lastLine.Visibility = Visibility.Collapsed;
        }

        lastLine = thisLine;
      }
    }


    string lastWord;
    DateTime lastInputWordTime = DateTime.MinValue;

    /// <summary>
    /// 输入事件
    /// </summary>
    private void OnInput() {
      // 只查单词
      if ((cmdString != lastWord && cmdString.Trim().Length > 1) ||
          Regex.IsMatch(cmdString.Trim(), @"[\u4e00-\u9fa5]+")) {
        F.Debounce(300, () => {
          if (string.IsNullOrWhiteSpace(cmdString) || Visibility != Visibility.Visible) return;
          lastWord = cmdStrAll;
          GrpcMessageBus.Publish(Channels.ToOnInput, lastWord);
        });
      }
    }


    private void AddHighMatchCmds(FindCmdResult cmds, bool isNotForTopWindow) {
      foreach (var cmdBean in cmds.higherQuery) {
        //以空格开头 命令以当前窗口无关
        if (isNotForTopWindow && cmdBean.IsUseForLastWindow) {
          continue;
        }

        AddSelectableCmds(cmdBean);
      }
    }


    public void CursorToEnd() {
      CmdTextBox.Select(CmdTextBox.Text.Length, 0);
    }

    #endregion

    #region 快捷键

    string f3Tip => "   " + I18n.T("F3 next (Shift+F3 previous) | Esc exit");


    private void MainWindow_OnPreviewTextInput(object sender, TextCompositionEventArgs e) {
      CmdTextBox.Focus();
    }

    private void onKeyDown(object sender, KeyEventArgs e) {
      if (e.Handled) return;
      if (RunWindowHotkey(e)) return;
      if (e.Key == Key.Tab && e.KeyboardDevice.Modifiers == ModifierKeys.Control) {
        e.Handled = true;
        var text = CmdTextBox.Text;
        if (string.IsNullOrEmpty(text)) return;
        if (text.StartsWith(" ")) {
          CmdTextBox.Text = Regex.Replace(text, @"^\s+", "");
        } else {
          CurrentSearch = Search.Default();
          CmdTextBox.Text = " " + text;
        }
        CursorToEnd();
        return;
      }
      if (!isCtrlCing && e.Key == Key.C && e.KeyboardDevice.Modifiers == ModifierKeys.Control) {
        var focused = e.KeyboardDevice.FocusedElement;
        if ((focused is TextBox textBox && textBox.SelectionLength > 0) ||
            (focused is RichTextBox richTextBox && !richTextBox.Selection.IsEmpty)) {
          if (DateTime.Now.Subtract(showTime).TotalMilliseconds > 1000) {
            // Complete the control's copy before hiding, independently of clipboard notification filters.
            ((TextBoxBase)focused).Copy();
            e.Handled = true;
            Hide(restorePreviousWindow: false);
          }
          return;
        }
        if (!string.IsNullOrWhiteSpace(MarkdownRenderer.lastCopyText)) {
          PublishRequest.of("copy", MarkdownRenderer.lastCopyText, (dict) => { });
          Runner.aThread = () => {
            Thread.Sleep(150);
            F.RunUI(() => { Hide(restorePreviousWindow: false); });
          };
          e.Handled = true;
          return;
        }
      }
      var hasCtrl = e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Control);
      var hasShift = e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Shift);
      var hasAlt = e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Alt);
      if (e.Key == Key.Back && !isCtrlF) {
        setCmdTip("");
      }

      if ((!hasCtrl && !hasShift && !hasAlt &&
           (e.Key == Key.Back ||
            e.Key == Key.Up ||
            e.Key == Key.Down)) ||
          (hasCtrl && e.Key == Key.Back)
      ) {
        CmdTextBox.Focus();
      } else if (e.Key == Key.F9) {
        PublishRequest.of("switchTaskIdle", null);
      } else if (e.Key == Key.F5) {
        // F5
        // CmdBeanHandler.RefreshCmds();
        // Hide();
      } else if (e.Key == Key.Tab) {
        if (!string.IsNullOrWhiteSpace(cmdTip)) {
          if (!cmdTip.StartsWith(" ")) {
            F.RunUI(() => {
              CmdTextBox.Text += cmdTip;
              CmdTextBox.Select(CmdTextBox.Text.Length, 0);
            });
          } else if (Regex.IsMatch(cmdTip, @"^\s*➞")) {
            CmdTextBox.Text = Regex.Replace(CmdTextBox.Text, @"\S+$", "") +
                              Regex.Replace(cmdTip, @"^\s*➞\s*", "");
            CmdTextBox.Select(CmdTextBox.Text.Length, 0);
          }
        } else {
          if (hasShift) {
            SelectPreCmd();
          } else {
            SelectNextCmd();
          }


        }

        Runner.aThread = () => {
          Thread.Sleep(80);
          F.RunUI(() => { CmdTextBox.Focus(); });
        };
        e.Handled = true;
      } else if (hasCtrl && e.Key == Key.F12) {
        F.isDebug = !F.isDebug;
        if(F.isDebug) {
          F.showOk();
        } else {
          F.showCancel();
        }
      } else if (e.Key == Key.F12) {
        States.ShowStatus();
      } else if (F.hasCtrl() && e.Key >= Key.D3 && e.Key <= Key.D6) {
        e.Handled = true;
        if (e.IsRepeat) return;
        var openedAt = showTime;
        var shortcut = "ctrl" + ((int)e.Key - (int)Key.D0);
        // Keep foreground authority until Node has activated the target editor.
        PublishRequest.of("gotoRecentScript", shortcut, _ => F.RunUI(() => {
          if (IsVisible && showTime == openedAt) Hide(restorePreviousWindow: false);
        }));
      } else if (e.Key == Key.F11) {
        // F11
        maxWindow();
      } else if (e.Key == Key.Down && hasCtrl) { // ctrl Down 展开跟多命令

        var search = CurrentSearch;
        byte maxResult = search.MaxResult;
        var currentCmd = SelectedCmd;
        Action onApplied = () => {
          if (currentCmd != null && selectableCmds.ContainsKey(currentCmd)) {
            if (SelectedCmd != null && selectableCmds.ContainsKey(SelectedCmd))
              selectableCmds[SelectedCmd].Background = transparent;
            SelectCmd(currentCmd);
          }
          ToMiddle();
        };
        // Invalidate a queued ordinary reply/debounce before requesting the expanded list.
        pendingFindGeneration++;
        pendingOrdinaryFindGeneration = -1;
        try {
          search.MaxResult = (byte)Math.Min(byte.MaxValue, maxResult * 4);
          if (cmdString.IsNullOrEmpty()) {
            AddSelectableCmds(isOpenPassive ? ClipboardCmd.mCmds : new List<CmdBean>(lastAddCmds));
            onApplied();
          } else {
            FindCmd_(onApplied);
          }
        } finally {
          search.MaxResult = maxResult;
        }
      } else if (hasCtrl &&
                 hasShift &&
                 e.Key == Key.Left) {
        // ctrl + shift + Left
        CtrlShiftLeft();
      } else if (hasCtrl && e.Key == Key.F) {
        CtrlF();
      } else if (hasCtrl && hasShift && e.Key == Key.Right) {
        // ctrl + shift + Left
        CtrlShiftRight();
      } else if (e.Key == Key.F8) { // f8 ➞ demo.js
        App.mainWindow.showToast("run demo.js", false);
        PublishRequest.of("runDemo", null);
      } else if (e.Key == Key.F1) {
        if (OpenMissingEncryptionPassword()) {
          e.Handled = true;
          return;
        }
        if (SelectedCmd?.ContentBinding != null) {
          var scriptId = SelectedCmd.ContentBinding.ScriptId;
          Hide(restorePreviousWindow: false);
          ConfigurationRuntimeEffects.Open(scriptId: scriptId);
          e.Handled = true; return;
        }
        if (SelectedCmd == null || !ScriptConfigurationService.IsConfigurationSource(SelectedCmd.FilePath)) {
          var configurationWindow = new ScriptConfigurationWindow();
          Hide(restorePreviousWindow: false);
          configurationWindow.Show();
          e.Handled = true;
          return;
        }
        if (SelectedCmd != null && !string.IsNullOrEmpty(SelectedCmd.FilePath)) {
          var file = SelectedCmd.FilePath;
          Hide(restorePreviousWindow: false);
          if (ScriptConfigurationService.Open(file)) {
            e.Handled = true;
            return;
          }
        }
        if (!CmdTextBox.Text.StartsWith(" ")) {
          CmdTextBox.Text = " " + CmdTextBox.Text;
          CursorToEnd();
        } else {
          CmdTextBox.Text = Regex.Replace(CmdTextBox.Text, @"^\s+", "");
          CursorToEnd();
        }
      } else if (e.Key == Key.F2) { // F2 编辑 || 定位(ctrl+f2)
        if (SelectedCmd?.InventoryEntry is ItemSearch.Entry item && !F.hasCtrl() && !F.hasShift()) {
          e.Handled = true;
          if (SelectedCmd.isInvalid || selectedCommandPending || !selectableCmds.ContainsKey(SelectedCmd)) return;
          Hide(restorePreviousWindow: false);
          ConfigurationRuntimeEffects.OpenItems(false, item.Id);
        } else if (SelectedCmd != null) {
          if (SelectedCmd.isEditable() && !(F.hasShift() || F.hasCtrl())) {
            StatusBarTool.SelectedCmdForEdit = SelectedCmd;
            Hide(restorePreviousWindow: false);
            StatusBarTool.EditCmdFile();
          } else {
            if (!string.IsNullOrWhiteSpace(App.mainWindow.SelectedCmd.FilePath)) {
              Hide(restorePreviousWindow: false);
              StatusBarTool.OpenFolderAndSelectFile();
            } else {
              Log.Error(I18n.T("Cannot locate current command"));
            }
          }
        } else {
          Log.Error(I18n.T("No command selected"));
        }
      } else if (e.Key == Key.F9) { // enable hotkey
        isOffHotkey = !isOffHotkey;
        Log.Info(isOffHotkey ? I18n.T("Hotkeys **disabled**") : I18n.T("Hotkeys ++enabled++"), "isOffHotkey");
      } else if (e.Key == Key.F3) { // 播放
        F3();
      } else if (e.Key == Key.F4) {
        if (SelectedCmd != null) {
          if (!SelectedCmd.IsContentItem && (SelectedCmd.WhatEnum == CmdWhatEnum.Js || SelectedCmd.WhatEnum == CmdWhatEnum.Python)) {
            Hide(restorePreviousWindow: false);
            StatusBarTool.RunAtTime();
          } else {
            Log.Error(I18n.T("This command type is unsupported"));
          }
        } else {
          Log.Error(I18n.T("No command selected"));
        }
      } else if (hasShift && hasCtrl && e.Key == Key.Enter) {
        // ctrl + shift + enter
        if (cmdString.IsNullOrEmpty()) return;
        if (!CmdTextBox.Text.StartsWith("c ")) {
          CmdTextBox.Text = "c " + CmdTextBox.Text;
        }

        Runner.aThread = () => {
          Thread.Sleep(100);
          Keyboard.Release(Key.RightCtrl);
          InputKeys.Input("return");
        };
      } else if (hasCtrl && e.Key == Key.Enter) {
        // ctrl + enter
        if (SelectedStatusBarCmd != null) {
          SelectedStatusBarCmd.Run();
        } else {
          if (cmdString.IsNullOrEmpty()) return;
          if (!CmdTextBox.Text.StartsWith("s ")) {
            CmdTextBox.Text = "s " + CmdTextBox.Text;
          }


          Runner.aThread = () => {
            Thread.Sleep(100);
            Keyboard.Release(Key.RightCtrl);
            InputKeys.Input("return"); // 回车执行
          };
        }
      } else if (e.Key == Key.J && hasCtrl) {
        if (isCtrlJToOpenWindow) {
          isCtrlJToOpenWindow = false;
        } else {
          // ctrl + j   执行上一次命令
          if (DateTime.Now.Subtract(lastCtrlJTime).TotalMilliseconds < 1000 &&
              lastCmdBeansOfTopProcessName.ContainsKey(App.LastWindowsProcessName)) {
            Keyboard.Release(Key.RightCtrl);
            Keyboard.Release(Key.J);
            lastCmdBeansOfTopProcessName[App.LastWindowsProcessName].Run(() => {
              Keyboard.Release(Key.RightCtrl);
              Keyboard.Release(Key.J);
            });
          }
        }
      }
    }

    /// <summary>Start a fresh search on the requested message without using the last displayed result.</summary>
    internal void FindMessage(RichTextBox box) {
      if (!IsVisible || !box.IsVisible) return;
      if (isCtrlF) ExitRichSearch();
      lastDoc = box;
      CtrlF();
      Activate();
      CmdTextBox.Focus();
    }

    public void CtrlF() {
      if (lastDoc == null || !lastDoc.IsVisible)
        lastDoc = InfoPanel.Children.OfType<RichTextBox>().FirstOrDefault(box => box.IsVisible);
      isCtrlF = true;
      UpdateResultBackground(lastDoc);
      CmdTextBox.Clear();
      ClearSelectvableCmds();
      setCmdTip("   " + IconFont.find);
    }

    public void F3() {
      if (isCtrlF) {
        if (currentSearchRichBox == null) return;
        if (F.hasShift()) {
          currentSearchRichBox.Previous();
        } else {
          currentSearchRichBox.Next();
        }

        setCmdTip("   " + IconFont.find + " " + (currentSearchRichBox.CurrentIndex + 1) + "/" +
                  currentSearchRichBox.MatchCount + f3Tip);
      } else {
        F.playVoice();
      }
    }


    public void maxWindow() {
      var decision = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
        Operation = FastContracts.LayoutOperation.ToggleResults,
        ResultHeights = InfoPanel.Children.OfType<RichTextBox>().Select(view => view.ActualHeight).ToArray(),
        CurrentScreen = CurrentLayoutScreen(),
        ResultMaxHeight = ResultScorllMain.MaxHeight,
        PreviousResultMaxHeight = lastResultMaxHeiht
      });
      ResultScorllMain.MaxHeight = decision.ResultMaxHeight;
      lastResultMaxHeiht = decision.PreviousResultMaxHeight;
      if (decision.ResetLimits) {
        limitLeft = mMax;
        limitTop = mMax;
      }

      ToMiddle();
    }



    private void SelectPreCmd() {
      if (selectableCmdList.Count > 0) setCmdTip("");
      var selectedCmdIndex = selectableCmdList.IndexOf(SelectedCmd);
      if (selectedCmdIndex > 0) {
        SelectCmd(null);
        SelectCmd(selectableCmdList[selectedCmdIndex - 1]);
      } else if (selectedCmdIndex == 0) {
        SelectCmd(null);
        SelectCmd(selectableCmdList[selectableCmdList.Count - 1]);
      }

      if (selectableCmds.Count == 0) {
        CmdTextBox.Text = cmdStrAll;
        CursorToEnd();
      }
    }

    #endregion

    #region 窗口事件

    bool isDesktopLastTopWindow;
    public static bool isFromMsgBox = false;
    public static DateTime timeHideFromCtrl = DateTime.MinValue;
    private bool restorePreviousWindowOnHide = true;
    private bool restoringAfterLogin;
    private Window hostPortWarning;
    private bool hostPortWarningEnabled;
    private bool hostPortWarningShown;

    /// <summary>Hides search with explicit control over activating the previous window.</summary>
    public void Hide(bool restorePreviousWindow) {
      var previous = restorePreviousWindowOnHide;
      restorePreviousWindowOnHide = restorePreviousWindow;
      try {
        base.Hide();
      } finally {
        restorePreviousWindowOnHide = previous;
      }
    }

    /// <summary>Schedules the native error popup after startup or a change in port availability.</summary>
    private void QueueHostPortWarningRefresh() {
      if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(RefreshHostPortWarning));
    }

    /// <summary>Shows the confirmed conflict without activating search and closes the popup after recovery.</summary>
    private void RefreshHostPortWarning() {
      if (!hostPortWarningEnabled) return;
      if (!ServiceEndpoints.HostPortInUse) {
        hostPortWarningShown = false;
        hostPortWarning?.Close();
        return;
      }

      if (hostPortWarningShown) return;
      hostPortWarningShown = true;
      try {
        hostPortWarning = F.Show(ServiceEndpoints.HostPortWarningTitle, ServiceEndpoints.HostPortWarningDetails,
          isAutoClose: false, tag: "host-port-in-use", isError: true);
        if (hostPortWarning != null) hostPortWarning.Closed += (_, _) => hostPortWarning = null;
      } catch (Exception error) {
        Log.ErrorOnlyLog("Host port conflict notification failed: " + error.GetType().Name);
      }
    }

    private void MainWindow_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) {
      if ((bool)e.NewValue) { // 显示
        if (isStarting) return;
        if (Settings.TaskbarControlEnabled) WindowHelper.ShowTask();
        if (!restoringAfterLogin) {
          Activate();
          Focus();
          CmdTextBox.Focus();
        }
        EnableAutomationDiscovery();
      } else { // 隐藏
        resetSearchInputOnFocus = false;
        searchInputModeGeneration++;
        ConfigurationSelectionRevision++;
        ClearConfigurationSelectionTip();
        if (automationDiscoveryEnabled && automationDiscoveryStyleAdded)
          Dispatcher.BeginInvoke(new Action(() => { if (!IsVisible) DisableAutomationDiscovery(); }));
        pendingFindGeneration++;
        if (Settings.TaskbarControlEnabled) WindowHelper.HideTask();
        if (isStarting) return;

        if (isCtrlF) ExitRichSearch();

        setCmdTip("");
        isOpenByAltF13 = false;
        if (!restorePreviousWindowOnHide) {
          isFromMsgBox = false;
        } else if (isFromMsgBox) {
          isFromMsgBox = false;
          Runner.aThread = () => {
            Thread.Sleep(100);
            F.RunUI(() => { WindowApi.SetForeground(App.LastWindowHwnd); });
          };
        } else if (App.DesktopHwnd == App.LastWindowHwnd &&
                   App.DesktopHwnd != IntPtr.Zero &&
                   (SelectedCmd == null || SelectedCmd.IsUseForLastWindow)) {
          //显示桌面 及焦点状态
          isDesktopLastTopWindow = true;
          WindowApi.SetForegroundWindow(App.DesktopChildHwnd);
        } else if (DateTime.Now.Subtract(timeHideFromCtrl).TotalMilliseconds > 200) {
          Thread.Sleep(200);
          if (TaskThread.topHwnd != Hwnd) {
            WindowApi.SetForeground(TaskThread.topHwnd);
          } else {
            WindowApi.SetForeground(App.LastWindowHwnd);
          }
        }

        Runner.aThread = () => {
          Thread.Sleep(10);
          // 注册 tab 热键
          RegisterTabWhenWindowChanged();
        };
      }
    }

    static DateTime showTime = DateTime.MinValue;
    static DateTime hideTime = DateTime.MinValue;
    bool isStarting = true;
    ConditionalWeakTable<RichTextBox, object> timeRichBoxShow = new ConditionalWeakTable<RichTextBox, object>();
    Dictionary<int, int> map = new Dictionary<int, int>();
    public static int keepTimeRichBox = 26 * 60_000;

    List<object> infosRead = new();

    private void OnVisibleChanged_MainWindow(object sender, DependencyPropertyChangedEventArgs e) {
      if (Visibility != Visibility.Visible) { // 隐藏
        if (isStarting) return;
        setCmdTip("");
        if (lastOpenTime > DateTime.MinValue) {
          ResultScorllMain.Height = maxHeight;
        }

        MainPanel.MinHeight = 28;
        ResultScorllMain.MinHeight = 28;

        if (isFastVisible) {
          isFastVisible = false;
          PublishRequest.of("isFastVisible", null, (dict) => { });
        }

        hoverTip?.Hide();
        hideTime = DateTime.Now;
        // info → 变暗
        List<UIElement> removes = new List<UIElement>();
        bool isFirstRbox = true;

        infosRead.Clear();

        foreach (var child in InfoPanel.Children) {
          infosRead.Add(child);
          if (!(child is RichTextBox rbox)) continue;
          if (isFirstRbox) {
            isFirstRbox = false;
          } else if (!timeRichBoxShow.TryGetValue(rbox, out var shown)) {
            timeRichBoxShow.Add(rbox, DateTime.Now);
          } else if ((DateTime.Now - (DateTime)shown).TotalMilliseconds > keepTimeRichBox) {
            removes.Add(rbox);
            timeRichBoxShow.Remove(rbox);
          }
        }

        foreach (var remove in removes) {
          if (remove != null) {
            removeResult(remove);
          }
        }


        // 删除超出上限的info
        if (InfoPanel.Children.Count > maxResultTextBlock) {
          for (var i = maxResultTextBlock; i < InfoPanel.Children.Count - maxResultTextBlock; i++) {
            removeResult(InfoPanel.Children[i]);
          }
        }

        nonShowResults.Clear(); // 未显示消息清空
        showResults.Clear(); // 未显示消息清空
        ClearSelectvableCmds();

        ClipboardCmd.Clean();
      } else { // 显示
        if (!isStarting && !isCtrlF) LicenseRuntime.QueueSearchPreparation();
        RegisterTab_();
        showTime = DateTime.Now;
      }
    }

    private void MainWindow_Closed(object sender, EventArgs e) {
      hostPortWarningEnabled = false;
      ServiceEndpoints.HostPortInUseChanged -= QueueHostPortWarningRefresh;
      hostPortWarning?.Close();
      RemoveClipboardFormatListener(Hwnd);
      InputHook.Stop();
    }


    private void MainWindow_Loaded(object sender, RoutedEventArgs eventArgse) {
      // 获取显示器区域
      GetScreens();


      //            App.mCopyText.Show();


      Hwnd = new WindowInteropHelper(this).Handle;


      Visibility = Visibility.Hidden;
      ShowActivated = true;
      isStarting = false;


      spaceChar = ' ';
      dotChar = '.';
      aSpace = " ";
      twoSpace = "  ";
      // D:\key 中原值为 "( Ctrl + Enter )"，旧 Release 流程随后会覆盖成下面的实际显示值。
      ctrlEnter = "Ctrl+Enter";
      explorer = "explorer";


      Runner.ThreadUI(this, LoadOther);
      hostPortWarningEnabled = true;
      ServiceEndpoints.HostPortInUseChanged += QueueHostPortWarningRefresh;
      QueueHostPortWarningRefresh();
      if (!string.IsNullOrEmpty(SettingsService.StartupMessage))
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
          new Action(() => {
            var window = (Window)Tool.CreateInstance(typeof(fast.tools.EditSetting), out var existing);
            if (existing) return;
            App.SetIco(window);
            window.Show();
          }));
    }

    public static List<uint> dpis = new();
    static Dictionary<Rectangle, uint> dpisOfRect = new();
    static Dictionary<Rectangle, uint> dpisSysOfRect = new();

    public void GetScreens() {
      if (App.screenRects != null && App.screenRects.Count == WindowHelper.GetScreens().Length) return;
      dpisOfRect = new();
      dpisSysOfRect = new();
      dpis = new();

      foreach (Screen screen in Screen.AllScreens) {
        uint dpiX, dpiY;
        MonitorDpiHelper.GetRawDpiForScreen(screen, out dpiX, out dpiY);
        if (dpiX < 96) {
          dpiX = 96;
        }

        if (screen == Screen.PrimaryScreen) {
          App.screenScale = dpiX / 96.0;
          if (App.screenScale < 1) {
            App.screenScale = 1;
          }

          App.mainDpi = dpiX;
        }

        if (!dpis.Contains(dpiX)) {
          dpis.Add(dpiX);
        }

        dpisOfRect[screen.WorkingArea] = dpiX;
        {
          MonitorDpiHelper.GetSysDpiForScreen(screen, out var dx, out _);
          dpisSysOfRect[screen.WorkingArea] = dx;
        }
      }

      if (dpis.All(v => v > 108)) {
        MarkdownRenderer.fontSize = 14;
        MarkdownRenderer.marginLeft = 22;
        FontSize = MarkdownRenderer.fontSize;
      }

      App.screenRects = new List<WindowApi.RECT>();
      var screens = WindowHelper.GetScreens();
      if (screens.Length > 1) {
        F.isWorkPc = true;
      }

      foreach (var screen in screens) {
        WindowApi.RECT rect;
        rect.Left = screen.Bounds.Left;
        rect.Right = screen.Bounds.Right;
        rect.Top = screen.Bounds.Top;
        rect.Bottom = screen.Bounds.Bottom;

        if (rect.Right - rect.Left < rect.Bottom - rect.Top) {
          App.verticalScreen = rect;
        }

        App.screenRects.Add(rect);
      }

    }


    /// <summary>
    /// 当显示器设置发生变化时触发的事件处理程序。
    /// </summary>
    private void onDisplayChanged(object sender, EventArgs e) {
      try {
        initDisplay(true);
        F.RunUI(() => OnTopWindowLocationChanged(App.topHwnd));
      } catch (Exception ee) {
        Log.ErrorOnlyLog(ee);
      }
    }

    void initDisplay(bool isFromDisplayChanged = false) {
      // 屏幕缩放比例
      App.screenScaleSys = PrimaryScreen.DpiX() / 96.0;
      top = PrimaryScreen.WorkingArea().Height / 2.0 - Height / 2;
      left = PrimaryScreen.WorkingArea().Width / 2.0 - Width / 2;
      MonitorControl.clear();
      if (isFromDisplayChanged) {
        App.screenRects = null;
        dpis = new();
        GetScreens();
      }
    }

    private void LoadOther() {
      initDisplay();
      LicenseRuntime.Start();
      scaleManual = DB.GetManualScale("mainWindowScaleManual");
      SystemEvents.DisplaySettingsChanged += onDisplayChanged;
      // SystemEvents.DisplaySettingsChanged -= onDisplayChanged;

      // HotKeyRegister();
      var startCommands = TaskThread.Start(); // 开启服务, 等 UI 初始化完成后加载命令
      TaskThread.StartWindowEvents();

      try {
        Notify.Binding(this);

        // 热键注册 ------------------------------------------------------------
        // 搜索文件
        // ctrlK = HotKey.Register(this, HotKeySource.KeyModifiers.Ctrl,Keys.K, HotKeyHandler);
        // 切换输入法 win10
        UpdateCtrlSpaceHotkey(Settings.EnableCtrlSpace);

        // F24 单击复制 双击粘贴
        f24 = HotKey.Register(this, HotKeySource.KeyModifiers.None, Keys.F24, HotKeyHandler);

        // alt+F24 窗口切换
        altF13 = HotKey.Register(this, HotKeySource.KeyModifiers.Alt, Keys.F24, HotKeyHandler);


        // ctrl+F24 网页搜索
        ctrlF13 = HotKey.Register(this, HotKeySource.KeyModifiers.Ctrl, Keys.F24, HotKeyHandler);

        // shift+F24 开启禅模式
        UpdateShiftF13Hotkey(Settings.EnableShiftF13Shortcuts);

        f22 = HotKey.Register(this, HotKeySource.KeyModifiers.None, Keys.F22, HotKeyHandler);
        shiftF15 = HotKey.Register(this, HotKeySource.KeyModifiers.Shift, Keys.F22, HotKeyHandler);


        // F23 single click sends the resource action F21; double click sends F11.
        f23 = HotKey.Register(this, HotKeySource.KeyModifiers.None, Keys.F23, HotKeyHandler);


        // 反斜杠 → 整理输入
        shiftSpace = HotKey.Register(this, HotKeySource.KeyModifiers.Shift, Keys.Space, HotKeyHandler);


        ctrlShiftA = HotKey.Register(this, HotKeySource.KeyModifiers.Ctrl | HotKeySource.KeyModifiers.Shift,
          Keys.A, HotKeyHandler);

        InputHook.Init();


        OpenAfterStartupIfRequested();
      } finally {
        startCommands?.Invoke();
      }
    }


    /// <summary>Shows the ready main window and focuses its command box when startup requested it.</summary>
    private async void OpenAfterStartupIfRequested() {
      if (!App.OpenAfterRelease) return;
      // The Start menu can still be dismissing itself when the first search is requested.
      for (var attempt = 0; attempt < 6 && WindowApi.CaptureSearchSource().Window == IntPtr.Zero; attempt++) {
        await System.Threading.Tasks.Task.Delay(40);
        if (exitApplicationRequested || IsVisible) return;
      }
      if (exitApplicationRequested || IsVisible) return;
      isOpenPassive = true;
      Open();
      CmdTextBox.Focus();
    }

    /// <summary>
    /// Ctrl + J 目的是打开命令窗口
    /// </summary>
    bool isCtrlJToOpenWindow;

    double lastResultMaxHeiht = 200;


    DateTime lastCtrlUpTime = DateTime.MinValue;
    DateTime lastNotCtrlUpTime = DateTime.MinValue; // 最近一次按压非 ctrl 时间


    private void CmdTextBox_OnKeyDown(object sender, KeyEventArgs e) {
      if (e.Key == Key.Tab) {
        onKeyDown(sender, e);
        return;
      }




      var hasCtrl = e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Control);
      // var hasShift = e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Shift);
      // var hasAlt = e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Alt);
      if (e.Key == Key.Up ||
          (e.Key == Key.I && hasCtrl)) {
        // Up
        SelectPreCmd();
      } else if ((!hasCtrl && e.Key == Key.Down) ||
                 (e.Key == Key.K && hasCtrl)) {
        // Down
        SelectNextCmd();
      }
    }


    public void SelectNextCmd() {
      if (selectableCmdList.Count > 0) setCmdTip("");
      var selectedCmdIndex = selectableCmdList.IndexOf(SelectedCmd);
      if (selectableCmdList.Count > selectedCmdIndex + 1) {
        SelectCmd(null);
        SelectCmd(selectableCmdList[selectedCmdIndex + 1]);
      } else if (selectableCmdList.Count > 0) {
        SelectCmd(null);
        SelectCmd(selectableCmdList[0]);
      }
    }

    private static void CtrlShiftRight() {
      // 位置 当前窗口中间
      var topRect = new WindowApi.RECT();
      WindowApi.GetWindowRect(App.LastWindowHwnd, ref topRect);

      var mLeft = topRect.Left + 320;
      var mTop = topRect.Top + 10;
      var cmdStr = "moveto(" + mLeft + "," + mTop + ")";
      cmdStr += "\uffff";


      cmdStr += "downLeft";
      cmdStr += "\uffff";
      mTop += 10;
      cmdStr += "moveto(" + mLeft + "," + mTop + ")";
      cmdStr += "downLeft";
      cmdStr += "\uffff";
      mTop += 10;
      cmdStr += "moveto(" + mLeft + "," + mTop + ")";


      cmdStr += "\uffff";
      cmdStr += "moveto(2638,424)";
      cmdStr += "\uffff";
      cmdStr += "upLeft";
      cmdStr += "\uffff";
      cmdStr += "clickLeft";
      cmdStr += "\uffff";
      cmdStr += "clickLeft";

      var cmd = new CmdBean() {
        WhatEnum = CmdWhatEnum.Input,
        Name = "当前窗口 → 右显示器 → 全屏",
        Executor = cmdStr
      };
      cmd.Run();
    }

    private static void CtrlShiftLeft() {
      // 位置 当前窗口中间
      var topRect = new WindowApi.RECT();
      WindowApi.GetWindowRect(App.LastWindowHwnd, ref topRect);

      var mLeft = topRect.Left + 320;
      var mTop = topRect.Top + 10;
      var cmdStr = "moveto(" + mLeft + "," + mTop + ")";
      cmdStr += "\uffff";

      cmdStr += "downLeft";
      cmdStr += "\uffff";
      mTop += 10;
      cmdStr += "moveto(" + mLeft + "," + mTop + ")";
      cmdStr += "downLeft";
      cmdStr += "\uffff";
      mTop += 10;
      cmdStr += "moveto(" + mLeft + "," + mTop + ")";

      cmdStr += "\uffff";
      cmdStr += "moveto(" + 233 + "," + 642 + ")";
      cmdStr += "\uffff";
      cmdStr += "upLeft";
      cmdStr += "\uffff";
      cmdStr += "clickLeft";
      cmdStr += "\uffff";
      cmdStr += "clickLeft";

      var cmd = new CmdBean() {
        WhatEnum = CmdWhatEnum.Input,
        Name = "当前窗口 → 左显示器 → 全屏",
        Executor = cmdStr
      };
      cmd.Run();
    }


    public DateTime lastTimeTopHwndChanged = DateTime.Now;
    bool isFastVisible = false;
    static bool? _isOffHotkey;

    public static bool isOffHotkey {
      get {
        if (_isOffHotkey == null) {
          using (var db = F.GetDbClient()) {
            _isOffHotkey = db.GetValueFromHash("fast", "isOffHotkey") == "true";
          }
        }

        return (bool)_isOffHotkey;
      }
      set {
        _isOffHotkey = value;
        using (var db = F.GetDbClient()) {
          db.SetEntryInHash("fast", "isOffHotkey", value.ToString().ToLower());
        }
      }
    }


    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT {
      public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    struct MONITORINFO {
      public int cbSize;
      public RECT rcMonitor;
      public RECT rcWork;
      public uint dwFlags;
    }

    public static Rectangle GetMonitorRect(IntPtr hwnd) {
      var hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
      var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
      if (!GetMonitorInfo(hMon, ref mi)) return Rectangle.Empty;
      return RectToRectangle(mi.rcMonitor);
    }

    static Rectangle RectToRectangle(RECT r) => new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    /// <summary>Captures display bounds directly in physical pixels without querying display models or WMI.</summary>
    internal static void CaptureWindowScreens(FocusCmdContentBean content, IntPtr hwnd) {
      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      content.monitor = null;
      var nearest = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
      var screens = new List<WindowScreenInfo>();
      /// <summary>Copies one native display without querying its hardware model.</summary>
      bool Capture(IntPtr monitor, IntPtr dc, ref DisplayMonitorInfo.RECT bounds, IntPtr data) {
        var info = new DisplayMonitorInfo.MONITORINFOEX();
        if (!DisplayMonitorInfo.GetMonitorInfo(monitor, ref info)) return true;
        var screen = new WindowScreenInfo {
          name = info.szDevice, primary = (info.dwFlags & 1) != 0,
          dpi = 96 * MonitorDpiHelper.GetEffectiveScaleForMonitor(monitor),
          x = info.rcMonitor.left, y = info.rcMonitor.top,
          width = info.rcMonitor.right - info.rcMonitor.left, height = info.rcMonitor.bottom - info.rcMonitor.top,
          workX = info.rcWork.left, workY = info.rcWork.top,
          workWidth = info.rcWork.right - info.rcWork.left, workHeight = info.rcWork.bottom - info.rcWork.top
        };
        screens.Add(screen);
        if (monitor == nearest) content.monitor = screen;
        return true;
      }
      if (!DisplayMonitorInfo.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Capture, IntPtr.Zero)) {
        content.monitor = null;
        screens.Clear();
      }
      content.screens = screens.ToArray();
    }


    double lastRatioSysChrome = 0;
    bool isTopMsgBox = false;

    /// <summary>
    /// 窗口切换
    /// </summary>
    /// <param name="topWindow"></param>
    /// <summary>Refreshes the cached geometry of the current foreground window.</summary>
    public void OnTopWindowLocationChanged(IntPtr hwnd) {
      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      if (App.topWindow == null || App.topWindow.hwnd != hwnd.ToString()) return;
      var rect = new WindowApi.RECT();
      if (!WindowApi.GetWindowRect(hwnd, ref rect)) return;
      App.topWindow.x = rect.Left;
      App.topWindow.y = rect.Top;
      App.topWindow.width = rect.Right - rect.Left;
      App.topWindow.height = rect.Bottom - rect.Top;
      CaptureWindowScreens(App.topWindow, hwnd);
      GrpcMessageBus.Publish(Channels.ToWindowLocationChanged, Json.ToJson(new {
        hwnd = hwnd.ToString(), x = rect.Left, y = rect.Top,
        width = rect.Right - rect.Left, height = rect.Bottom - rect.Top,
        App.topWindow.monitor, App.topWindow.screens
      }));
    }

    public void OnTopHwndChange(TopWindowMsg topWindow, bool isChanged = false, bool skipFocusCommands = false) {
      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      F.InvalidateCurrentUrl();
      lastTimeTopHwndChanged = DateTime.Now;
      if (topWindow.Hwnd != App.topHwnd) GrpcMessageBus.Publish(Channels.ToFocusCmdCancel, "");
      topExplorerPath = null;
      var returningFromMain = App.topHwnd == Hwnd && Hwnd != IntPtr.Zero;
      App.topHwnd = topWindow.Hwnd;
      App.topTitle = topWindow.GetTitle();
      var process = "";
      try {
        process = topWindow.GetProcess().ProcessName;
        App.topProcess = process;
        if (process == "chrome" || process == "msedge") _ = F.RefreshCurrentUrl();
      } catch (Exception) {
      }

      if (F.isCodeEditer(process)) {
        F.canCtrlW = true;
      }

      // 守护 输入钩子
      Runner.aThread = () => {
        DateTime t_ = DateTime.Now;
        while (F.hasCtrlShiftAlt()) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 5_000) break;
          Thread.Sleep(10);
        }

        Thread.Sleep(100);
        if (DateTime.Now.Subtract(InputHook.lastInputTime).TotalMilliseconds > 1500 &&
            TaskThread.DurationLastInput() < 1000) {
          F.RunUI(() => InputHook.Init());
          Thread.Sleep(20);
        }
      };

      initFastEditor(process, App.topTitle, topWindow.Hwnd);


      if (F.isIdea(process)) {
        App.lastIdeaHwnd = topWindow.Hwnd;
      }

      isTopMsgBox = process == App.ProcessName && topWindow.GetTitle() == "MsgBox";

      if (topWindow.Hwnd == Hwnd) {
        // Keep the external snapshot for search and Node reconnects. Hotkeys use real focus.
        RefreshForegroundWindowHotkeys(topWindow);
        isFastVisible = true;
        PublishRequest.of("isFastVisible", "true", (dict) => { });
        return;
      }

      ToWindow.Add(new TaskThread.WindowInfo() {
        windowName = topWindow.GetTitle(),
        hwnd = topWindow.Hwnd
      });

      if (!isChanged) {
        if (isTopMsgBox ||
            !returningFromMain && topWindow.GetTitle() == lastTopWindowTitle && App.topWindow?.hwnd == topWindow.Hwnd.ToString()) {
          try {
            if (!isTopMsgBox) RefreshForegroundWindowHotkeys(topWindow);
          } catch (Exception) {
          }

          return;
        }
      }


      var isNew = !TaskThread.WindowInfos.ContainsKey(topWindow.Hwnd) &&
                  !TaskThread.windowInfosOld.ContainsKey(topWindow.Hwnd);
      if (isNew) {
        TaskThread.WindowInfos[topWindow.Hwnd] = new TaskThread.WindowInfo() {
          hwnd = topWindow.Hwnd,
          className = topWindow.GetClassName(),
          windowName = topWindow.GetTitle()
        };
      }

      lastTopWindowTitle = topWindow.GetTitle();
      var topRect = new WindowApi.RECT();
      WindowApi.GetWindowRect(topWindow.Hwnd, ref topRect);
      var topMonitorRect = GetMonitorRect(topWindow.Hwnd);
      var isScreenFull = topMonitorRect != Rectangle.Empty &&
        Math.Abs(topRect.Left - topMonitorRect.Left) < 2 && Math.Abs(topRect.Top - topMonitorRect.Top) < 2 &&
        Math.Abs((topRect.Right - topRect.Left) - topMonitorRect.Width) < 2 &&
        Math.Abs((topRect.Bottom - topRect.Top) - topMonitorRect.Height) < 2;

      var content = new FocusCmdContentBean() {
        x = topRect.Left,
        y = topRect.Top,
        width = topRect.Right - topRect.Left,
        height = topRect.Bottom - topRect.Top,
        isScreenFull = isScreenFull,
        isNew = isNew,
        title = topWindow.GetTitle(),
        process = process,
        className = topWindow.GetClassName(),
        hwnd = topWindow.Hwnd.ToString(),
        clipboard = LastClipbaordContent,
        skipFocusCommands = skipFocusCommands,
      };
      CaptureWindowScreens(content, topWindow.Hwnd);

      if (content.process == "chrome" || content.process == "ChatGPT") {
        uint dpi = GetDpiForWindow(topWindow.Hwnd);
        double scale = dpi / 96.0;

        if (Math.Abs(lastRatioSysChrome - scale) > 0.1) {
          lastRatioSysChrome = scale;
          PublishRequest.of("ratioChrome", scale.ToString());
        }

      }

      // Explorer /select can activate a folder before its caption is ready.
      var explorerFolder = content.process == "explorer" && content.className == "CabinetWClass";
      if (explorerFolder || content.process != "explorer" || !string.IsNullOrWhiteSpace(content.title)) {
        content.RememberPrevious(App.topWindow);
        App.topWindow = content;
        try {
          RefreshForegroundWindowHotkeys(topWindow);
        } catch (Exception) {
        }

        OnTopChanged.On();
        // UI-triggered focus changes can register Tab now, avoiding another dispatcher turn before publication.
        var registerTabOnWorker = !Dispatcher.CheckAccess();
        if (!registerTabOnWorker) {
          try {
            RegisterTabWhenWindowChanged();
          } catch (Exception e) {
            Log.Error(I18n.T("Publishing foreground window information failed:") + " " + e.Message + "\n" + e.StackTrace);
            return;
          }
        }
        Runner.aThread = () => {
          try {
            // tab 热键
            if (registerTabOnWorker) RegisterTabWhenWindowChanged();
            if (content.className == "CabinetWClass") {
              topExplorerPath = App.GetExplorerPath(topWindow.Hwnd);
              content.dir = topExplorerPath;

              // 预加载目录文件多的 TopPathCmd 命令
              if (!TopPathCmd.MCmds.ContainsKey(topExplorerPath) && TopPathCmd.slowPaths.Contains(topExplorerPath)) {
                new Thread(() => { TopPathCmd.AddDir(topExplorerPath); }) {
                  Priority = ThreadPriority.Lowest
                }.Start();
              }
            }

            // 去除剪切板 代码 前多余的空格
            // 复制来源窗口 不去除
            //  ➞ vsCode: note 笔记时
            if (!lastTrimCode.IsNullOrEmpty() && content.title.Contains("- note -") && content.process == "Code") {
              F.ClipThread(() => {
                if (content.title == lasTrimCodeTitle) {
                  LastClipTime = DateTime.MinValue;
                  WindowApi.copy(lastNotTrimCode);
                } else {
                  LastClipTime = DateTime.MinValue;
                  WindowApi.copy(lastNotTrimCode);
                }
              });
            }

            // idea: filePath 太多误操作
            // if (F.isIdea() && content.title.Contains(".")) {
            //   if (filePathsByTitle.ContainsKey(content.title)) {
            //     content.filePath = filePathsByTitle[content.title];
            //   } else {
            //     CmdBeanHandler.BackupClip();
            //     timeAutoCopyText = DateTime.Now;
            //     lastGetFilePathTime = DateTime.Now;
            //
            //     Keyboard.Press(Key.RightAlt);
            //     Keyboard.Press(Key.M);
            //     Keyboard.Release(Key.M);
            //     Keyboard.Release(Key.RightAlt);
            //
            //     Keyboard.Press(Key.RightCtrl);
            //     Keyboard.Press(Key.P);
            //     Keyboard.Release(Key.P);
            //     Keyboard.Release(Key.RightCtrl);
            //
            //
            //     Thread.Sleep(50);
            //     content.filePath = getClipText();
            //     filePathsByTitle[content.title] = content.filePath;
            //     CmdBeanHandler.RebackClip();
            //   }
            // }

            if (ReferenceEquals(App.topWindow, content))
              GrpcMessageBus.Publish(Channels.ToFocusCmdContent, Json.ToJson(content));
          } catch (Exception e) {
            Log.Error(I18n.T("Publishing foreground window information failed:") + " " + e.Message + "\n" + e.StackTrace);
          }
        };
      }
    }

    public static void initFastEditor(string process, string title, IntPtr hwnd) {
      if (Settings.IsNodeProjectTitle(title)) {
        if (F.isIdea(process)) {
          F.ideaFastHwnd = hwnd;
        } else if (F.isVscode(process)) {
          F.vsCodeFastHwnd = hwnd;
        }
      } else if (Regex.IsMatch(title, @"^fastpy\s+")) {
        if (F.isIdea(process)) {
          F.isOpenIdeaPyfast = true;
        }
      }
    }

    Dictionary<string, string> filePathsByTitle = new Dictionary<string, string>();

    DateTime lastGetFilePathTime = DateTime.MinValue;

    string lastTopWindowTitle;

    private IntPtr lastHotkeyWindowHwnd;
    private string lastHotkeyWindowTitle;

    /// <summary>Updates hotkeys when the foreground context changes, including the host window.</summary>
    private void RefreshForegroundWindowHotkeys(TopWindowMsg topWindow) {
      var title = topWindow.GetTitle();
      if (topWindow.Hwnd == lastHotkeyWindowHwnd && title == lastHotkeyWindowTitle) return;
      lastHotkeyWindowHwnd = topWindow.Hwnd;
      lastHotkeyWindowTitle = title;
      try {
        Shortcut.InitTopPrecessNameShortcut();
      } finally {
        RegistHotkeys();
      }
    }


    private string topExplorerPath;

    private string lastExplorerPath;


    DateTime lastIdeaTopTime = DateTime.MinValue;

    /// <summary>
    /// 热键管理
    /// </summary>
    public void RegistHotkeys() {
      if (CmdBeanHandler.isRunningScriptWithoutHotkey) return;
      Runner.ThreadUI(this, RegistHotkeys_);
    }

    /// <summary>
    /// 热键管理
    /// </summary>
    private async void RegistHotkeys_() {
      try {
        var request = ++hotkeyRegistrationRequest;
        for (var attempt = 0; attempt < 4; attempt++) {
          if (request != hotkeyRegistrationRequest || Dispatcher.HasShutdownStarted ||
              CmdBeanHandler.isRunningScriptWithoutHotkey || IsHotkeyLockedForCtrlK()) return;
          if (RegistHotkeys__()) {
            SuspendWindowHotkeys();
            return;
          }
          // Allow the coalesced foreground notification to catch up before rebuilding the plan.
          if (attempt < 3) await System.Threading.Tasks.Task.Delay(75);
        }
        lastHotkeyWindowHwnd = IntPtr.Zero;
      } catch (Exception e) {
        lastHotkeyWindowHwnd = IntPtr.Zero;
        Log.Error(e);
      }
    }

    private int hotkeyRegistrationRequest;
    public List<int> hotKeyIds = new List<int>();
    private int isCtrlKHotkeyLocked;

    /// <summary>
    /// 判断指定热键是否已经在当前窗口上注册。
    /// </summary>
    public bool IsHotkeyRegistered(uint ctrlkey, Keys keys) {
      return HotkeyCmd.HotkeyCmds.Keys.Any(hotkey =>
        hotkey.RegistValue != 0 && hotkey.Ctrlkey == ctrlkey && hotkey.Keys == keys);
    }

    public bool IsCtrlKHotkeyRegistered() {
      return IsHotkeyRegistered((uint)HotKeySource.KeyModifiers.Ctrl, Keys.K);
    }

    public bool IsHotkeyLockedForCtrlK() {
      return Volatile.Read(ref isCtrlKHotkeyLocked) != 0;
    }

    DateTime timeLockHotkeysForCtrlK = DateTime.MinValue;
    public void LockHotkeysForCtrlK() {
      if (Interlocked.Exchange(ref isCtrlKHotkeyLocked, 1) != 0) return;
      F.RunUI(UnAllHotkey_);
    }

    public void RestoreHotkeysAfterCtrlK() {
      if (Interlocked.Exchange(ref isCtrlKHotkeyLocked, 0) == 1) {
        F.RunUI(RegistHotkeys);
        
      }
    }

    /// <summary>
    /// 热键管理
    /// </summary>
    private bool RegistHotkeys__() {
      var foreground = WindowApi.GetForegroundWindow();

      if (foreground == IntPtr.Zero || TaskThread.TopWindow == null || TaskThread.TopWindow.Hwnd != foreground) return false;
      var plan = new CoreHotkeys(TaskThread.TopWindow.GetProcess().ProcessName.ToLower(), isOffHotkey);
      var decision = plan.Decide();
      if (WindowApi.GetForegroundWindow() != foreground) return false;
      foreach (var id in decision.Unregister) {
        var hotkey = plan.Rules[id];
        HotKey.UnRegister(this, hotkey.RegistValue);
        hotKeyIds.Remove(hotkey.RegistValue);
        hotkey.RegistValue = 0;
      }
      foreach (var id in decision.Register) {
        var hotkey = plan.Rules[id];
        if (IsActive && IsMainWindowShortcut(hotkey)) continue;
        if (hotkey.RegistValue != 0) continue;
        var sourceFiles = plan.Request.Rules[id].Groups
          .SelectMany(group => group.EligibleCommands)
          .Select(token => plan.Commands[token].FilePath)
          .Where(path => !string.IsNullOrWhiteSpace(path))
          .Distinct()
          .ToArray();
        hotkey.RegistValue = HotKey.Register(this, hotkey.Ctrlkey, hotkey.Keys, HotKeyHandler,
          sourceFiles: sourceFiles);
        if (hotkey.RegistValue != 0) hotKeyIds.Add(hotkey.RegistValue);
      }
      return WindowApi.GetForegroundWindow() == foreground;
    }
    private void RegisterTab_() {
      if (!TaskThread.isInitOk) {
        Runner.aThreadInPool = () => {
          while (true) {
            Thread.Sleep(500);
            if (TaskThread.isInitOk) {
              RegisterTab();
              break;
            }
          }
        };
      } else {
        RegisterTab();
      }
    }

    private void CmdTextBox_OnGotFocus(object sender, RoutedEventArgs e) {
      if (Activate()) {
        RegisterTab_();
      }
    }


    private void CmdTextBox_OnLostFocus(object sender, RoutedEventArgs e) {
    }

    /// <summary>
    /// 禁用 alt 组合键
    /// </summary>
    /// <param name="e"></param>
    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e) {
      if (e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Alt)) {
        e.Handled = true;
      } else {
        base.OnKeyDown(e);
      }
    }


    private DateTime starTime = DateTime.Now;

    private void MainWindow_OnActivated(object sender, EventArgs e) {
      ApplyPendingSearchInputMode();
      if (DateTime.Now.Subtract(starTime).TotalMilliseconds < 2000) return;
      onFocus();
    }

    private bool isFirstOnFocus = true;

    private void CmdTextBox_OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) {
      ApplyPendingSearchInputMode();
      // 弥补 onActivated 第一次不触发
      if (isFirstOnFocus) {
        isFirstOnFocus = !isFirstOnFocus;
        onFocus();
      }
    }

    public DateTime lastMsgBosShowTime = DateTime.MinValue;

    /// <summary>
    /// 失去焦点
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="e"></param>
    private void MainWindow_OnDeactivated(object sender, EventArgs e) {
      lostFocus();
    }

    /// <summary>
    /// 获取焦点
    /// </summary>
    private void onFocus() {
      // Release the previous application's native bindings before WPF receives the next key.
      UnAllHotkey_();
      SuspendWindowHotkeys();
      RegistHotkeys();
      RegisterTab_();
    }

    /// <summary>Dispatches loaded host shortcuts only from the active main window's key events.</summary>
    private bool RunWindowHotkey(KeyEventArgs e) {
      if (!IsActive || CmdBeanHandler.isRunningScriptWithoutHotkey) return false;
      var modifiers = e.KeyboardDevice.Modifiers;
      var nativeModifiers = (uint)(((modifiers & ModifierKeys.Alt) != 0 ? 1 : 0) |
        ((modifiers & ModifierKeys.Control) != 0 ? 2 : 0) |
        ((modifiers & ModifierKeys.Shift) != 0 ? 4 : 0) |
        ((modifiers & ModifierKeys.Windows) != 0 ? 8 : 0));
      var key = e.Key == Key.System ? e.SystemKey : e.Key;
      var hotkey = HotkeyCmd.WindowHotkeyCmds.Keys.FirstOrDefault(rule =>
        rule.Ctrlkey == nativeModifiers && (int)rule.Keys == KeyInterop.VirtualKeyFromKey(key));
      if (hotkey == null) return false;
      e.Handled = true;
      if (e.IsRepeat || isOffHotkey) return true;
      try {
        var title = Title ?? string.Empty;
        var plan = new CoreHotkeys("fastgoto", isOffHotkey, hotkey, windowTitle: title);
        var decision = plan.Decide();
        if (decision.Command >= 0 && IsActive && WindowApi.GetForegroundWindow() == Hwnd &&
            Title == title && plan.IsStillEligible(decision.Command, "fastgoto")) {
          plan.Commands[decision.Command].Run();
        }
      } catch (Exception error) {
        Log.Error(error);
      }
      return true;
    }

    /// <summary>Protects host-local shortcuts, built-in function keys and plain Escape from native registration.</summary>
    private static bool IsMainWindowShortcut(Hotkey hotkey) {
      return HotkeyCmd.WindowHotkeyCmds.ContainsKey(hotkey) ||
             hotkey.Keys == Keys.Escape && hotkey.Ctrlkey == 0 ||
             (hotkey.Ctrlkey & (uint)HotKeySource.KeyModifiers.Alt) == 0 &&
             (hotkey.Keys == Keys.F1 || hotkey.Keys == Keys.F2 || hotkey.Keys == Keys.F3 ||
              hotkey.Keys == Keys.F4 || hotkey.Keys == Keys.F5 || hotkey.Keys == Keys.F8 ||
              hotkey.Keys == Keys.F9 || hotkey.Keys == Keys.F11 || hotkey.Keys == Keys.F12);
    }

    /// <summary>Releases overlapping external hotkeys while the main window owns their key events.</summary>
    private void SuspendWindowHotkeys() {
      if (!Dispatcher.CheckAccess()) {
        F.RunUIAsync(SuspendWindowHotkeys);
        return;
      }
      if (!IsActive) return;
      foreach (var hotkey in HotkeyCmd.HotkeyCmds.Keys.Concat(HotkeyCmd.WindowHotkeyCmds.Keys)
                 .Where(IsMainWindowShortcut).Distinct()) {
        if (hotkey.RegistValue == 0) continue;
        HotKey.UnRegister(this, hotkey.RegistValue);
        hotKeyIds.Remove(hotkey.RegistValue);
        hotkey.RegistValue = 0;
      }
      lastHotkeyWindowHwnd = IntPtr.Zero;
    }

    /// <summary>
    /// 失去焦点
    /// </summary>
    private void lostFocus() {
      // The selection overlay takes focus while the main window remains the selection target.
      if (MsgBox.IsSelectingScreenArea) {
        UnRegisterTab();
        return;
      }

      bool isMsgBoxDo = DateTime.Now.Subtract(lastMsgBosShowTime).TotalMilliseconds < 188;
      if (isOpenPassive && !isMsgBoxDo) {
        Hide(restorePreviousWindow: false);
      }

      if (isMsgBoxDo && IsVisible) {
        // WindowApi.SetForeground(App.LastWindowHwnd);
        Runner.aThread = () => {
          Thread.Sleep(100);
          WindowApi.SetForeground(Hwnd);
        };
      }


      UnRegisterTab();
    }

    #endregion

    #region events

    DateTime doubleClickTime = DateTime.Now;
    DateTime autoSelectTime = DateTime.MinValue;


    private void RichBox_OnSelectionChanged(object sender, RoutedEventArgs e) {
      var isDoubleClick = DateTime.Now.Subtract(doubleClickTime).TotalMilliseconds < 500;
      var isAutoSelect = DateTime.Now.Subtract(autoSelectTime).TotalMilliseconds < 50;
      if (!(isDoubleClick && !isAutoSelect)) return;

      clipSelection(sender);
    }

    public void clipSelection(object sender) {
      F.Debounce(() => { F.RunUI(() => { clipSelection_(sender); }); }, 10);
    }

    string lastDestSelect = null;

    public void clipSelection_(object sender) {
      if (sender is RichTextBox rbox) {
        var selectionStart = rbox.Selection.Start;
        var pre = selectionStart.GetTextInRun(LogicalDirection.Backward);
        var next = selectionStart.GetTextInRun(LogicalDirection.Forward);

        var pre_ = matchSelection(pre, next, out var next_);
        var selectionText = rbox.Selection.Text;
        if (string.IsNullOrWhiteSpace(pre_) && selectionText.Contains(next_)) {
          next_ = selectionText;
        }

        var dest = pre_ + next_;
        var isSame = DateTime.Now.Subtract(autoSelectTime).TotalMilliseconds < 3000 && dest == lastDestSelect;
        if (selectionText != dest && !isSame) {
          var preLength = pre.Length - pre_.Length;
          var nextLength = next.Length - next_.Length;
          var start = selectionStart.GetTextRunLength(LogicalDirection.Backward);
          var end = selectionStart.GetTextRunLength(LogicalDirection.Forward);
          autoSelectTime = DateTime.Now;
          rbox.Selection.Select(selectionStart.GetPositionAtOffset(-start + preLength),
            selectionStart.GetPositionAtOffset(end - nextLength));
          lastDestSelect = dest;
          showDecode(dest);
        } else {
          if (Regex.IsMatch(selectionText, @"[\p{L}\d][ 　]+$")) {
            autoSelectTime = DateTime.Now;
            var preLength = pre.Length;
            selectionText = selectionText.TrimEnd();
            var nextLength = next.Length - selectionText.Length;
            var start = selectionStart.GetTextRunLength(LogicalDirection.Backward);
            var end = selectionStart.GetTextRunLength(LogicalDirection.Forward);
            rbox.Selection.Select(selectionStart.GetPositionAtOffset(-start + preLength),
              selectionStart.GetPositionAtOffset(end - nextLength));
          }

          lastDestSelect = selectionText;
          showDecode(selectionText);
        }
      }
    }

    private static string matchSelection(string pre, string next, out string next_) {
      var pre_ = pre;
      // url pre
      var hasUrl = HasUrl(pre, ref pre_);
      if (!hasUrl) {
        var ss = Regex.Split(pre_, F.sep_);
        if (ss.Length > 1) {
          pre_ = ss[ss.Length - 1];
        }

        pre_ = Regex.Replace(pre_, @"^[-.](?!\d+)", "");
      }


      next_ = next;

      // url next
      var hasUrlNext = HasUrl(next, ref next_);

      if (!hasUrlNext) {
        var ns = Regex.Split(next_, F.sep_);

        if (ns.Length > 1) {
          next_ = ns[0];
        }

        next_ = Regex.Replace(next_, @"[-.]$", "");

        // color
        if (Regex.IsMatch(pre, @"(\r?\n|^|\s)#$") && Regex.IsMatch(next_, @"^([a-fA-F0-9]{6}|#[a-fA-F0-9]{3})\b")) {
          pre_ = "#";
        }
      }

      return pre_;
    }

    private static bool HasUrl(string pre, ref string pre_) {
      var urls = Regex.Matches(pre, $@"{F.url}$");
      bool hasUrl = false;
      if (urls.Count > 0) {
        var v = urls[0].Value;
        if (!string.IsNullOrWhiteSpace(v)) {
          pre_ = urls[0].Value;
          hasUrl = true;
        }
      }

      return hasUrl;
    }

    private static void showDecode(string selectText) {
      if (Regex.IsMatch(selectText, @"^\*\*\*[A-Za-z0-9+/]{20,}={0,2}$")) {
        PublishRequest.of("decode", selectText, (dict) => {
          if (dict.ContainsKey("text")) {
            App.mainWindow.showToast((string)dict["text"], false);
          }
        });
      }
    }

    private void RichBox_OnPreviewMouseDoubleClick(object sender, MouseButtonEventArgs e) {
      doubleClickTime = DateTime.Now;
    }

    bool isDowning;
    bool isTipping;
    DateTime lastMoveTime = DateTime.MinValue;

    public void RichBox_OnMouseMove(object sender, MouseEventArgs e) {
      if (sender is RichTextBox box) {
        var link = FindHyperlink(e.OriginalSource as DependencyObject);
        if (link == null) link = FindHyperlink(box.GetPositionFromPoint(e.GetPosition(box), false)?.Parent);
        box.Cursor = link?.NavigateUri != null ? Cursors.Hand : Cursors.Arrow;
      }
      isDowning = e.LeftButton == MouseButtonState.Pressed;
      lastMoveTime = DateTime.Now;

      // tip

      if (!isTipping) {
        isTipping = true;
        Runner.aThread = () => {
          // while (true) {
          //   if (DateTime.Now.Subtract(lastMoveTime).TotalMilliseconds > 20) break;
          //   Thread.Sleep(10);
          // }
          Thread.Sleep(30);
          try {
            F.RunUI(() => { tip(sender, e); });
          } catch (Exception) {
          }

          isTipping = false;
        };
      }
    }


    public void RichBox_OnLeftUp(object sender, MouseEventArgs e) {
      isDowning = false;
      if (isCtrlF) {
        if (sender is RichTextBox box) {
          setCurrentFind(box);
        }
      }
      if (sender is RichTextBox &&
          !System.Windows.Input.Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) openUrl(sender, e);
    }

    public void setCurrentFind(RichTextBox box) {
      if (!isCtrlF || box == lastDoc || box == null) return;
      var previous = lastDoc;
      lastDoc = box;
      UpdateResultBackground(previous);
      UpdateResultBackground(box);
      findInRich();
    }


    HashSet<TableCell> cells = new HashSet<TableCell>();

    static IEnumerable<T> FindVisualChildren<T>(DependencyObject d)
      where T : DependencyObject {
      if (d == null)
        yield break;

      for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) {
        var child = VisualTreeHelper.GetChild(d, i);

        if (child is T t)
          yield return t;

        foreach (var c in FindVisualChildren<T>(child))
          yield return c;
      }
    }

    public void tip(object sender, MouseEventArgs e) {
      if (!(sender is UIElement source) || !source.IsMouseOver) return;
      bool isVisibleTip = false;

      if (sender is RichTextBox rbox) {
        var positionRichBox = e.GetPosition(rbox);
        TextPointer textPointer = rbox.GetPositionFromPoint(positionRichBox, true);
        if (textPointer != null) {
          TextPointer p = textPointer.GetNextContextPosition(LogicalDirection.Backward);
          if (p != null) {
            Span span = null;

            // url
            while (true) {
              var el = p.GetAdjacentElement(LogicalDirection.Backward);
              if (el == null) {
                var p1 = p;
                p = p.GetNextContextPosition(LogicalDirection.Backward);
                if (p == null || p == p1) break;
                continue;
              }

              span = el as Span;

              if (span != null) break;
              var p_ = p;
              p = p.GetNextContextPosition(LogicalDirection.Backward);
              if (p == null || p == p_) break;
            }

            var row = highLightRow(p);
            if (row != null) {
              TextRange rowRange = new TextRange(row.ElementStart, row.ElementEnd);
              Rect rowRect = rowRange.Start.GetCharacterRect(LogicalDirection.Forward);
              Rect rowEndRect = rowRange.End.GetCharacterRect(LogicalDirection.Backward);
              double rowWidth = rowEndRect.Right - rowRect.Left;
              double rowHeight = rowEndRect.Bottom - rowRect.Top;

              var rect = GetRelativeToControl(rbox, row.ElementStart);
              Point stackPanelOrigin = rbox.TranslatePoint(new Point(0, 0), floatingLayer);
              Canvas.SetLeft(RowBg, stackPanelOrigin.X + rect.Left - 10);
              Canvas.SetTop(RowBg, stackPanelOrigin.Y + rect.Top - 10);
              RowBg.Width = rowWidth + 7;
              RowBg.Height = rowHeight + 4;
              var minHeight = 21;
              if (RowBg.Height < minHeight) {
                Canvas.SetTop(RowBg, stackPanelOrigin.Y + rect.Top - 10 - (minHeight - RowBg.Height));
                RowBg.Height = minHeight;
              }

              RowBg.Visibility = Visibility.Visible;
            } else {
              RowBg.Visibility = Visibility.Collapsed;
            }


            if (span != null) {
              var tip = span.ToolTip?.ToString();

              if (string.IsNullOrWhiteSpace(tip)) {
                tip = (span.Parent as Span)?.ToolTip?.ToString();
              }

              if (!string.IsNullOrWhiteSpace(tip)) {
                tip = Regex.Replace(tip, @"\\n", "\n");
                tip = Regex.Replace(tip, @"\\\(", "(");
                tip = Regex.Replace(tip, @"\\\)", ")");
                isVisibleTip = true;
                MessageTip.Show(rbox, tip);
              }
            }
          }
        }
      }

      if (!isVisibleTip) hoverTip?.Hide();
    }


    public TableRow highLightRow(TextPointer p) {
      cells.Clear();

      bool hasOtherRow = false;
      // table left
      TextPointer pNextCell = null;

      DateTime t_ = DateTime.Now;
      while (true) {
        if (DateTime.Now.Subtract(t_).TotalMilliseconds > 5_000) break;

        var el = p.GetAdjacentElement(LogicalDirection.Backward);
        if (el == null) {
          var p_ = p;
          p = p.GetNextContextPosition(LogicalDirection.Backward);
          if (p == null || p == p_) {
            break;
          }

          continue;
        }

        if (el is TextElement s) {
          var ss = s;
          int i = 0;
          while (ss != null) {
            if (i++ > 20) break;
            if (ss is Paragraph) break;
            ss = ss.Parent as TextElement;
          }

          if (ss is Paragraph pr) {
            if (pr.Parent is TableCell c) {
              p = c.ContentStart;
              if (pNextCell == null) {
                pNextCell = c.ContentEnd;
              }

              continue;
            }
          }
        }

        if (el is Table) {
          break;
        }

        if (el is TableRow) {
          if (p.GetNextContextPosition(LogicalDirection.Backward)
              ?.GetAdjacentElement(LogicalDirection.Backward) is TableRow) {
            hasOtherRow = true;
            break;
          }
        }

        if (el is TableCell cell && !cells.Contains(cell)) {
          if (cell.Background == null || cell.Background == transparent) {
            cells.Add(cell);
            p = cell.ContentStart;
            if (pNextCell == null) {
              pNextCell = cell.ContentEnd;
            }

            continue;
          }
        }

        {
          var p_ = p;
          p = p.GetNextContextPosition(LogicalDirection.Backward);
          if (p == null || p == p_) {
            break;
          }
        }
      }


      // table right
      p = pNextCell;
      bool hasRowRight = false;
      while (p != null) {
        var el = p.GetAdjacentElement(LogicalDirection.Forward);
        if (el == null) break;
        if (el is TableRow) hasRowRight = true;
        if (!hasRowRight) {
          if (el is TableCell cell && !cells.Contains(cell)) {
            if (cell.Background == null || cell.Background == transparent) {
              cells.Add(cell);
              p = cell.ContentEnd;
              continue;
            }
          }
        }

        p = p.GetNextContextPosition(LogicalDirection.Forward);
        if (p == null) break;
      }

      if (hasOtherRow && cells.Count > 2) {
        if (cells.Any(v => v.Tag?.ToString() == "highLight")) {
          foreach (var cell in cells) {
            var row = cell.Parent as TableRow;
            return row;
          }
        }
      }

      return null;
    }

    
    // 获取相对于 RichTextBox 控件边界的坐标
    public static Rect GetRelativeToControl(RichTextBox richTextBox, TextPointer textPointer) {
      Rect localRect = textPointer.GetCharacterRect(LogicalDirection.Forward);
      Point contentOffset = new Point(
        richTextBox.Padding.Left + richTextBox.BorderThickness.Left,
        richTextBox.Padding.Top + richTextBox.BorderThickness.Top
      );

      return new Rect(
        localRect.X + contentOffset.X,
        localRect.Y + contentOffset.Y,
        localRect.Width,
        localRect.Height
      );
    }


    /// <summary>Normalizes stack locations and resolves filesystem aliases for command source matching.</summary>
    private static string NormalizeCommandSourcePath(string source) {
      source = Regex.Replace(source ?? "", @":\d+(?::\d+)?$", "");
      if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.IsFile) source = uri.LocalPath;
      source = source.Replace('/', '\\');
      if (File.Exists(source)) {
        try {
          return NodeProcessIdentity.CanonicalPath(source);
        } catch (InvalidOperationException error) {
          Log.ErrorOnlyLog(error);
        }
      }
      return source;
    }

    /// <summary>Scopes link candidates to their source and prefers an explicitly named child command.</summary>
    private static List<CmdBean> FindCommandLinkSourceMatches(List<CmdBean> candidates, string query, string source) {
      var path = NormalizeCommandSourcePath(source);
      var matches = candidates.FindAll(cmd => string.Equals(NormalizeCommandSourcePath(cmd.FilePath), path,
        StringComparison.OrdinalIgnoreCase));
      if (matches.Count > 1) {
        var childName = query.TrimStart().Split(' ')[0];
        var children = matches.FindAll(cmd => string.Equals(cmd.ExecutionChild.Split(' ')[0], childName,
          StringComparison.OrdinalIgnoreCase));
        if (children.Count > 0) return children;
      }
      return matches;
    }

    /// <summary>Finds the owning link through nested text spans and inline visuals.</summary>
    private static Hyperlink FindHyperlink(DependencyObject element) {
      while (element != null) {
        if (element is Hyperlink link) return link;
        if (element is FrameworkContentElement content) element = content.Parent;
        else if (element is FrameworkElement visual) element = visual.Parent ?? VisualTreeHelper.GetParent(visual);
        else break;
      }
      return null;
    }

    /// <summary>Overrides the editor's handled cursor query so focused results still expose links.</summary>
    private void ResultBox_OnQueryCursor(object sender, QueryCursorEventArgs e) {
      var box = (RichTextBox)sender;
      var link = FindHyperlink(e.OriginalSource as DependencyObject);
      if (link == null) link = FindHyperlink(box.GetPositionFromPoint(e.GetPosition(box), false)?.Parent);
      e.Cursor = link?.NavigateUri != null ? Cursors.Hand : Cursors.Arrow;
      e.Handled = true;
    }

    public void openUrl(object sender, MouseEventArgs e) {
      var rbox = sender as RichTextBox;
      if (rbox != null) {
        var hyperlink = FindHyperlink(e.OriginalSource as DependencyObject);
        var textPointer = hyperlink == null ? rbox.GetPositionFromPoint(e.GetPosition(rbox), false) : null;
        if (hyperlink != null || textPointer != null) {
          if (textPointer != null) hyperlink = FindHyperlink(textPointer.Parent as DependencyObject);
          if (rbox.Selection.IsEmpty) {
            if (hyperlink?.NavigateUri != null) {
              // Handled preview clicks skip the editor's normal mouse-up capture cleanup.
              if (rbox.IsMouseCaptured) rbox.ReleaseMouseCapture();
              var url = hyperlink.NavigateUri.OriginalString;
              if (!url.StartsWith(StartupNavigation.Prefix, StringComparison.Ordinal) && hyperlink.TextDecorations[0].Pen != null)
                hyperlink.TextDecorations[0].Pen.Brush =
                  (System.Windows.Media.Brush)System.Windows.Application.Current.FindResource("VisitedLinkUnderlineBrush");
              url = Regex.Replace(url, @"\)\(.*?$", "");
              url = Regex.Replace(url, @"\\\(", "(");
              url = Regex.Replace(url, @"\\\)", ")");
              if (TryOpenFastStatusUsageRecovery(rbox, url) || StartupNavigation.TryOpen(url)) {
                e.Handled = true;
                return;
              }
              if (url.StartsWith("@clip ")) {
                url = url.Substring(5).Trim();
                var clipboardContent = new ClipbaordContent() {
                  text = url,
                  type = "text",
                  fromWindow = App.topWindow.hwnd,
                  fromWindowTitle = App.topWindow.title,
                  fromWindowProcess = App.topWindow.process,
                  time = DateTime.Now,
                  isFromLink = true,
                };


                SendClipboardContent(clipboardContent);
                return;
              }

              if (url.StartsWith("@voice ")) {
                url = url.ReplaceFirst("@voice ", "").Trim();
                F.playVoice(url);
                return;
              }

              if (url.StartsWith("@goto ")) {
                url = url.ReplaceFirst("@goto ", "").Trim();
                F.gotoFile(url);
                e.Handled = true;
                return;
              }

              if (url.StartsWith("@copy ")) {
                url = url.ReplaceFirst("@copy ", "").Trim();
                // Markdown copy payloads are stored by the host, which may use a different database from Node.
                if (Regex.IsMatch(url, "^[a-f0-9]{32}$")) {
                  using (var db = F.GetDbClient()) {
                    if (db.HashContainsEntry(Channels.Temp, url)) url = db.GetValueFromHash(Channels.Temp, url);
                  }
                }
                PublishRequest.of("copy", url, (dict) => { });
                Runner.aThread = () => {
                  Thread.Sleep(150);
                  F.RunUI(() => { App.mainWindow.Hide(restorePreviousWindow: false); });
                };
                return;
              }

              if (url.StartsWith("@")) {
                var index = url.IndexOf("  ");
                if (index == -1) {
                  index = url.IndexOf(".");
                }

                string cmdStr = "";
                string arg = "";
                if (index == -1) {
                  cmdStr = url.Sub(1, url.Length);
                } else {
                  cmdStr = url.Sub(1, index);
                  arg = url.Substring(index).TrimStart();
                }


                var list = Search.Default().FindOnly(cmdStr, true);

                if (list.Count > 1) {
                  pathsOfTextBox.TryGetValue(rbox, out string fromFile);
                  if (!string.IsNullOrWhiteSpace(fromFile)) {
                    list = FindCommandLinkSourceMatches(list, cmdStr, fromFile);
                  }
                }

                if (list.Count > 1) {
                  CmdBeanHandler.SetSimpleName(list[0]);
                  CmdBeanHandler.SetSimpleName(list[1]);
                  var msg = $"[{url}] {I18n.T("Multiple commands matched; only an unambiguous command can run:")}\n" +
                    "• " + list[0].NameSimple + "\n• " + list[1].NameSimple;
                  showToast(msg);
                  return;
                }

                if (list.Count == 0) {
                  Log.Error($"[{url}] {I18n.T("No matching command")}");
                  return;
                }

                var cmd = list[0];
                cmd.Arguments = arg;
                if (cmd.WhatEnum == CmdWhatEnum.Note ||
                    (cmd.WhatEnum == CmdWhatEnum.Tool &&
                     cmd.Executor.StartsWith("Help") && cmd.Tips.Length > 50)) {
                  if (cmd.WhatEnum == CmdWhatEnum.Note && Control.ModifierKeys == Keys.Control) {
                    cmd.Run();
                    return;
                  }

                  cmd.Select();
                  F.RunUI(() => {
                    if (Visibility != Visibility.Visible) {
                      ShowWithSearchSource();
                    }
                  });
                  return;
                }

                if (!cmd.IsUseForLastWindow) {
                  cmd.IsRunFromClick = true;
                }

                cmd.Run(() => cmd.IsRunFromClick = false);
                return;
              }


              Uri target;
              if (Uri.TryCreate(url, UriKind.Absolute, out target) &&
                  (target.Scheme == Uri.UriSchemeHttp || target.Scheme == Uri.UriSchemeHttps)) {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target.AbsoluteUri) {
                  UseShellExecute = true
                });
              } else if (Path.IsPathRooted(url) && !url.StartsWith(@"\\", StringComparison.Ordinal)) {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.GetFullPath(url)) {
                  UseShellExecute = true
                });
              } else {
                Log.Error(I18n.T("Unsupported Markdown link target."));
                return;
              }
              isOpenPassive = true;
              e.Handled = true;
            }
          }
        }
      }
    }


    bool checkRightEdgePending;

    private void MainGrid_OnSizeChanged(object sender, SizeChangedEventArgs e) {
      fixDpi();
      if (!IsVisible || Hwnd == IntPtr.Zero || checkRightEdgePending) return;
      checkRightEdgePending = true;
      Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, (Action)(() => {
        checkRightEdgePending = false;
        if (!IsVisible) return;
        var bounds = new WindowApi.RECT();
        WindowApi.GetWindowRect(Hwnd, ref bounds);
        if (bounds.Right > Screen.FromHandle(Hwnd).Bounds.Right) ToMiddle();
      }));
    }


    bool isMouseOnMsgGlobal = false;

    private void MsgTextGlobal_OnMouseEnter(object sender, MouseEventArgs e) {
      isMouseOnMsgGlobal = true;
    }

    private void MsgTextGlobal_OnMouseLeave(object sender, MouseEventArgs e) {
      isMouseOnMsgGlobal = false;
    }


    private void SelectedTip_OnMouseMove(object sender, MouseEventArgs e) {
      var tag = (sender as TextBlock)?.Tag?.ToString();
      MessageTip.Show((UIElement)sender, string.IsNullOrWhiteSpace(tag) ? SelectedTip.Tag?.ToString() : tag, true);
    }

    private void UIElement_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
      CmdTextBox.Focus();
    }


    private void Cmd_OnMouseEnter(object sender, MouseEventArgs e) {
      var ui = sender as Border;
      ui.SetResourceReference(Border.BackgroundProperty, "ConsoleSelectionBrush");
    }

    private void Cmd_OnMouseLeave(object sender, MouseEventArgs e) {
      var ui = sender as Border;
      ui.Background = transparent;
      F.Debounce(() => {
        F.RunUI(() => {
          if (selectableCmdList.All(v => v != null && selectableCmds.ContainsKey(v) &&
                                         selectableCmds[v].Background == transparent)) {
            if (SelectedCmd != null && selectableCmds.ContainsKey(SelectedCmd)) selectableCmds[SelectedCmd].SetResourceReference(Border.BackgroundProperty, "ConsoleSelectionBrush");
          }
        });
      });
    }

    private void ResultScorll_OnScrollChanged(object sender, ScrollChangedEventArgs e) {
      RowBg.Visibility = Visibility.Collapsed;
      var scrollViewer = (ScrollViewer)sender;
      var visibility = scrollViewer.ScrollableHeight > 5
        ? ScrollBarVisibility.Auto
        : ScrollBarVisibility.Hidden;
      if (scrollViewer.VerticalScrollBarVisibility != visibility) {
        scrollViewer.VerticalScrollBarVisibility = visibility;
      }
    }


    private void MsgTextGlobal_OnMouseDown(object sender, MouseButtonEventArgs e) {
      if (Control.ModifierKeys == Keys.Control && !string.IsNullOrWhiteSpace(toastFromFile)) {
        F.gotoFile(toastFromFile);
      }
    }

    private double? defaultWindowScale;
    public float scaleManual = 1.0f;
    /// <summary>Converts the displayed scale to the main window rendering scale.</summary>
    private const float DefaultWindowEnlargement = 1.1f;
    private float EffectiveManualScale { get { return scaleManual * DefaultWindowEnlargement * (float)(defaultWindowScale ?? 1); } }
    float scaleManualMin = 0.7f;
    float scaleManualMax = 2.0f;

    private void MainWindow_OnMouseWheel(object sender, MouseWheelEventArgs e) {
      if (Control.ModifierKeys == Keys.Control) {
        ChangeManualScale(e.Delta);
        e.Handled = true;
      }
    }

    /// <summary>
    /// Changes the main-window scale.
    /// </summary>
    internal void ChangeManualScale(int delta) {
      scaleManual = (float)FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
        Operation = FastContracts.LayoutOperation.AdjustManualScale,
        ManualScale = scaleManual, ScaleDelta = delta,
        MinimumScale = scaleManualMin, MaximumScale = scaleManualMax
      }).ManualScale;

      DB.SetManualScale("mainWindowScaleManual", scaleManual);
      ToMiddle();
      showToast($"{scaleManual * 100:0}%", false);
    }


    private void ResultScorll_OnPreviewMouseUp(object sender, MouseButtonEventArgs e) {
      selectCurrentRichbox(sender, e);
    }

    /// <summary>Applies the main-window text color to the result context menu.</summary>
    private void ResultContextMenu_OnLoaded(object sender, RoutedEventArgs e) {
      ((System.Windows.Controls.ContextMenu)sender).SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "ConsoleTextBrush");
    }

    RichTextBox resultContextTarget;
    RichTextBox pendingResultTarget;
    RichTextBox highlightedMenuResult;

    /// <summary>Keep the shared highlight while either find or the context menu targets this result.</summary>
    private void UpdateResultBackground(RichTextBox box) {
      if (box == null) return;
      if (box == highlightedMenuResult || (isCtrlF && box == lastDoc))
        box.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "ActiveMessageBrush");
      else
        box.Background = Brushes.Transparent;
    }

    /// <summary>Refresh both rows even when the shared menu reopens without an intervening Closed event.</summary>
    internal void SetMenuResultHighlight(RichTextBox next) {
      var previous = highlightedMenuResult;
      highlightedMenuResult = next;
      if (previous != next) UpdateResultBackground(previous);
      UpdateResultBackground(next);
    }

    /// <summary>Ignore late close events from a menu that no longer owns the highlight.</summary>
    internal void ReleaseMenuResultHighlight(RichTextBox box) {
      if (highlightedMenuResult == box) SetMenuResultHighlight(null);
    }

    /// <summary>Release the highlight without dropping the target needed by a pending menu click.</summary>
    private void ResultContextMenu_OnClosed(object sender, RoutedEventArgs e) {
      if (!((System.Windows.Controls.ContextMenu)sender).IsOpen) SetMenuResultHighlight(null);
    }

    /// <summary>Tracks the result item under the context-menu click.</summary>
    private void ResultPanel_OnPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e) {
      pendingResultTarget = FindResultBox(e.OriginalSource as DependencyObject) ??
        FindResultBox(VisualTreeHelper.HitTest(ResultPanel, e.GetPosition(ResultPanel))?.VisualHit);
    }

    /// <summary>Disables code navigation when the selected result has no source file.</summary>
    private void ResultContextMenu_OnOpened(object sender, RoutedEventArgs e) {
      resultContextTarget = pendingResultTarget;
      pendingResultTarget = null;
      var menu = (System.Windows.Controls.ContextMenu)sender;
      menu.LayoutTransform = (Transform)MainGrid.TransformToAncestor(Viewbox);
      var goToCode = (System.Windows.Controls.MenuItem)menu.Items[0];
      goToCode.Header = I18n.T("Go to code");
      goToCode.InputGestureText = I18n.T("Ctrl+left click");
      goToCode.IsEnabled =
        resultContextTarget != null && pathsOfTextBox.TryGetValue(resultContextTarget, out _);
      var copySelected = (System.Windows.Controls.MenuItem)menu.Items[1];
      copySelected.Header = I18n.T("Copy selected results");
      copySelected.InputGestureText = I18n.T("Shift+left click");
      bool current = IsCurrentMessage(resultContextTarget);
      ConfigureMessageActions(menu, 2, current, current);
      SetMenuResultHighlight(current ? resultContextTarget : null);
    }

    /// <summary>Share message action labels and availability between both result menus.</summary>
    internal static void ConfigureMessageActions(System.Windows.Controls.ContextMenu menu, int index,
      bool canFind, bool canClear) {
      var copy = (System.Windows.Controls.MenuItem)menu.Items[index];
      copy.Header = I18n.T("Copy");
      copy.IsEnabled = canFind;
      var find = (System.Windows.Controls.MenuItem)menu.Items[index + 1];
      find.Header = I18n.T("Find");
      find.IsEnabled = canFind;
      var clear = (System.Windows.Controls.MenuItem)menu.Items[index + 2];
      clear.Header = I18n.T("Clear");
      clear.IsEnabled = canClear;
    }

    /// <summary>Search only the result that opened the menu, provided it is still present.</summary>
    private void FindCurrentMessage_OnClick(object sender, RoutedEventArgs e) {
      var box = resultContextTarget;
      resultContextTarget = null;
      if (IsCurrentMessage(box)) FindMessage(box);
    }

    /// <summary>Rejects clicks on empty space and results replaced while the menu was open.</summary>
    private bool IsCurrentMessage(RichTextBox box) {
      return box != null && (InfoPanel.Children.Contains(box) ||
        (box == temporaryInfoText && temporaryInfoPanel != null && InfoPanel.Children.Contains(temporaryInfoPanel)));
    }

    /// <summary>Removes only the clicked result and its repeat badge, allowing identical messages to appear again.</summary>
    private void ClearCurrentMessage_OnClick(object sender, RoutedEventArgs e) {
      var box = resultContextTarget;
      resultContextTarget = null;
      if (!IsCurrentMessage(box)) return;

      var wasSearching = isCtrlF && lastDoc == box;
      if (box == temporaryInfoText) {
        ClearTemporaryInfo();
      } else {
        foreach (var key in resultMd5s.Where(pair => pair.Value == box).Select(pair => pair.Key).ToArray()) {
          resultMd5s.Remove(key);
          resultMd5Counts.Remove(key);
          if (md5Last == key) md5Last = "";
          if (!resultMd5CountBoxes.TryGetValue(key, out var badge)) continue;
          InfoPanel.Children.Remove(badge);
          infosRead.Remove(badge);
          resultMd5CountBoxes.Remove(key);
          if (countBoxLast == badge) {
            countBoxLast = null;
            ResultStateGlobal.Visibility = Visibility.Collapsed;
          }
        }
        if (dividsResult.TryGetValue(box, out var divider)) infosRead.Remove(divider);
        infosRead.Remove(box);
        removeResult(box);
      }
      if (wasSearching) {
        CmdTextBox.Clear();
        setCmdTip("");
      }
      if (lastBox == box) lastBox = InfoPanel.Children.OfType<RichTextBox>().FirstOrDefault();
      RowBg.Visibility = Visibility.Collapsed;
      HideDoubleLine();
    }

    /// <summary>Copy the whole rendered message, keeping temporary previews out of clipboard history.</summary>
    private void CopyCurrentMessage_OnClick(object sender, RoutedEventArgs e) {
      var box = resultContextTarget;
      resultContextTarget = null;
      if (!IsCurrentMessage(box)) return;
      if (box == temporaryInfoText) {
        CopyTemporaryInfo();
      } else {
        var text = new TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text.TrimEnd('\r', '\n');
        if (text.Length == 0) return;
        WindowApi.copy(text, true);
      }
      F.showOk();
    }

    /// <summary>Navigates to the source file associated with the selected result.</summary>
    private void GoToResultCode_OnClick(object sender, RoutedEventArgs e) {
      if (resultContextTarget != null && pathsOfTextBox.TryGetValue(resultContextTarget, out var fromFile)) {
        F.gotoFile(fromFile);
      }
    }

    /// <summary>Finds the result text box containing a clicked visual or document element.</summary>
    private static RichTextBox FindResultBox(DependencyObject element) {
      while (element != null && !(element is RichTextBox)) {
        element = element is ContentElement content
          ? ContentOperations.GetParent(content)
          : VisualTreeHelper.GetParent(element);
      }
      return element as RichTextBox;
    }

    /// <summary>Starts result selection from the context menu.</summary>
    private void CopySelectedResults_OnClick(object sender, RoutedEventArgs e) {
      BeginResultSelection();
    }

    /// <summary>Starts result selection directly with Shift and the left mouse button.</summary>
    private void ResultPanel_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
      if (!System.Windows.Input.Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
      e.Handled = true;
      BeginResultSelection(PointToScreen(e.GetPosition(this)));
    }

    /// <summary>Copies result items intersecting the dragged rectangle, oldest first.</summary>
    private void BeginResultSelection(Point? screenStart = null) {
      MsgBox.SelectScreenArea(screenStart, selectedArea => {
        var resultArea = new Rect(ResultPanel.PointToScreen(new Point()),
          ResultPanel.PointToScreen(new Point(ResultPanel.ActualWidth, ResultPanel.ActualHeight)));
        selectedArea.Intersect(resultArea);
        var selected = InfoPanel.Children.OfType<RichTextBox>()
          .Where(box => box.IsVisible && selectedArea.IntersectsWith(new Rect(box.PointToScreen(new Point()),
            box.PointToScreen(new Point(box.ActualWidth, box.ActualHeight)))))
          .Select(box => new TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text)
          .Where(text => !string.IsNullOrWhiteSpace(text))
          .Select(text => text.TrimEnd('\r', '\n'))
          .Reverse();
        var text = string.Join("\r\n", selected);
        if (string.IsNullOrEmpty(text)) return;
        WindowApi.copy(text, true);
        F.showOk();
      });
    }

    public void selectCurrentRichbox(object sender, MouseButtonEventArgs e) {
      if (!isCtrlF) return;
      var element = (FrameworkElement)sender;
      Point p = e.GetPosition(element);
      p.X = 10;


      HitTestResult result = VisualTreeHelper.HitTest(element, p);

      if (result != null) {
        DependencyObject obj = result.VisualHit;

        while (obj != null) {
          if (obj is RichTextBox richBox) {
            setCurrentFind(richBox);
            break;
          }

          obj = VisualTreeHelper.GetParent(obj);
        }
      }
    }
  }

  #endregion
}
