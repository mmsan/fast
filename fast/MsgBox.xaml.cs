using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using blackForm;
using Emgu.CV;
using Emgu.CV.OCR;
using Emgu.CV.Rapid;
using fast.tools;
using fast.utils;
using JiebaNet.Segmenter.Common;
using ServiceStack.Common.Extensions;
using static System.Net.Mime.MediaTypeNames;
using Cmd = fast.utils.Cmd;
using Control = System.Windows.Forms.Control;
//using Control = System.Windows.Forms.Control;
using DataFormats = System.Windows.DataFormats;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using RichTextBox = System.Windows.Controls.RichTextBox;
using TextBox = System.Windows.Controls.TextBox;
using WindowApi = fast.utils.WindowApi;

namespace fast {
  /// <summary>
  /// MsgBox.xaml 的交互逻辑
  /// </summary>
  public partial class MsgBox : Window {
    public delegate void MHandler();

    public event MHandler AfterClose;

    public static List<MsgBox> allMsgBoxes = new List<MsgBox>();
    public static List<MsgBox> allMsgBoxesWillShow = new List<MsgBox>();
    public string hashMsg;
    public string title;
    public string tag;
    public string logId;
    public string msg;
    private bool hasTrailingWhitespaceTip;
    bool isError = false;
    public bool isAutoClose = false;
    private readonly DispatcherTimer temporaryCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };

    public bool IsError {
      get => isError;
      set {
        isError = value;
        Dispatcher.Invoke(() => {
          MsgText.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, isError ? "ConsoleErrorBrush" : "ConsoleTextBrush");
          rich.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, isError ? "ConsoleErrorBrush" : "ConsoleTextBrush");
        });
      }
    }


    public static int minWidth = 0;
    // Selection-state queries must not initialize persisted window geometry.
    private static class ManualScaleState {
      internal static float Value;

      // An explicit initializer prevents beforefieldinit from moving the DB read earlier.
      static ManualScaleState() {
        Value = DB.GetManualScale("msgBoxScaleManual");
      }
    }

    private static float scaleManual {
      get { return ManualScaleState.Value; }
      set { ManualScaleState.Value = value; }
    }
    const float scaleManualMin = 0.7f;
    const float scaleManualMax = 2.0f;
    static readonly object screenSelectionLock = new object();
    static readonly List<Action> screenSelectionDeferred = new List<Action>();
    internal static bool IsSelectingScreenArea { get; private set; }


    public MsgBox() {
      InitializeComponent();
      temporaryCloseTimer.Tick += (sender, args) => Close();

      //为了不出现横向滚动条
      MsgText.MaxWidth = MainBorder.MaxWidth
                         - ContentControl.Margin.Left
                         - ContentControl.Margin.Right
                         - MsgText.Margin.Left
                         - MsgText.Margin.Right - 5;


      Left = Screen.PrimaryScreen.WorkingArea.Left;
      Top = Screen.PrimaryScreen.WorkingArea.Top;

      MGrid.MaxHeight = Convert.ToInt32(1080 / App.screenScale / scaleManual *
                                        App.screenScaleSys);


      MainBorder.MinWidth = minWidth;
      Loaded += MLoaded;
      TextBlock.SetLineHeight(MsgText, MarkdownRenderer.lineHeight);
      this.SourceInitialized += MainWindow_SourceInitialized;

      MouseLeftButtonDown += delegate {
        try {
          DragMove();
        } catch (Exception) {
        }
      };
    }


    // 定义 WM_WINDOWPOSCHANGING 消息的常量
    private const int WM_SIZING = 0x0214;
    private const int WM_WINDOWPOSCHANGING = 0x0046;

    // 定义 SWP_NOMOVE 标志的常量
    // 这个标志在 WINDOWPOS 结构体中表示不移动窗口
    private const int SWP_NOMOVE = 0x0002;

    // 定义 WINDOWPOS 结构体，用于 WM_WINDOWPOSCHANGING 消息的 lParam
    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPOS {
      public IntPtr hwnd;
      public IntPtr hwndInsertAfter;
      public int x;
      public int y;
      public int cx;
      public int cy;
      public int flags;
    }


    private void MainWindow_SourceInitialized(object sender, EventArgs e) {
      // 获取当前 WPF 窗口的 HwndSource
      HwndSource source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
      if (source != null) {
        // 添加消息钩子
        source.AddHook(WindowProc);
      }
    }

    private bool _isMovingInternally = false;

    public double left {
      get => Left;
      set {
        _isMovingInternally = true;
        try {
          this.Left = value;
        } finally {
          Dispatcher.BeginInvoke(new Action(() => _isMovingInternally = false), DispatcherPriority.ApplicationIdle);
        }
      }
    }

    public double top {
      get => Top;
      set {
        _isMovingInternally = true;
        try {
          this.Top = value;
        } finally {
          Dispatcher.BeginInvoke(new Action(() => _isMovingInternally = false), DispatcherPriority.ApplicationIdle);
        }
      }
    }

    // 消息处理回调函数
    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) {
      if (msg == WM_WINDOWPOSCHANGING) {
        if (_isMovingInternally) {
          handled = false;
          return IntPtr.Zero;
        }

        WINDOWPOS wp = (WINDOWPOS)Marshal.PtrToStructure(lParam, typeof(WINDOWPOS));

        if ((wp.flags & SWP_NOMOVE) == 0) {
          wp.flags |= SWP_NOMOVE;
          Marshal.StructureToPtr(wp, lParam, false);
          handled = true;
        }
      } else if (msg == WM_SIZING) {
        if (!_isMovingInternally) {
          handled = true;
          return (IntPtr)1;
        }
      }

      return IntPtr.Zero;
    }


    [DllImport("user32.dll")]
    public static extern int SetWindowLong(IntPtr window, int index, int
      value);

    [DllImport("user32.dll")]
    public static extern int GetWindowLong(IntPtr window, int index);

    const int GWL_EXSTYLE = -20;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    private IntPtr Hwnd;


    private void HideAltTab() {
      var windowInterop = new WindowInteropHelper(this);
      //Make it gone from the ALT+TAB
      int windowStyle = GetWindowLong(windowInterop.Handle, GWL_EXSTYLE);
      SetWindowLong(windowInterop.Handle, GWL_EXSTYLE, windowStyle | WS_EX_TOOLWINDOW);
    }


    private void MLoaded(object sender, RoutedEventArgs e) {
      Hwnd = new WindowInteropHelper(this).Handle;
      if (IsSelectingScreenArea) {
        IsHitTestVisible = false;
        RunAfterScreenAreaSelection(() => {
          IsHitTestVisible = true;
          CompleteLoaded();
        });
        return;
      }

      CompleteLoaded();
    }

    /// <summary>Completes popup registration and positioning after loading.</summary>
    private void CompleteLoaded() {

      if (allMsgBoxes.Count == 0) {
        minWidth = 0;
      }

      HideAltTab();


      minWidth = Convert.ToInt32(minWidth < Width ? Width : minWidth);
      allMsgBoxes.Insert(0, this);

      fixDpi();
      UpdateLayout();
      DisplayWindows();
    }


    static DateTime timeGoto = DateTime.MinValue;

    private void Button_Click(object sender, RoutedEventArgs e) {
      if (DateTime.Now.Subtract(timeGoto).TotalMilliseconds < 3000) return;
      if ((Control.ModifierKeys & Keys.Control) == Keys.Control) {
        while (allMsgBoxes.Count > 0) {
          allMsgBoxes[0].Close();
        }
      } else {
        Close();
      }
    }

    const string ImageStreamStarts = "fastMS";
    public DateTime showTime = DateTime.Now;
    public int countChildren = 1;
    public static String nameFunList = "";
    public string fromFile = null;
    static string imagePath = null;

    public MsgBox SetMsg(string title, string msg, bool isAutoClose = true, bool isLog = false,
      bool isRefresh = false, bool trailingWhitespaceTip = false) {
      trailingWhitespaceTip |= (msg?.EndsWith("[//'//](提示 结尾有空白字符)", StringComparison.Ordinal) == true) ||
                               (hasTrailingWhitespaceTip && msg == this.msg);
      hasTrailingWhitespaceTip = trailingWhitespaceTip;
      if (IsSelectingScreenArea && IsVisible) {
        RunAfterScreenAreaSelection(() => SetMsg(title, msg, isAutoClose, isLog, isRefresh, trailingWhitespaceTip));
        return this;
      }

      Dispatcher.Invoke(() => {
        if (!allMsgBoxesWillShow.Contains(this)) {
          allMsgBoxesWillShow.Insert(0, this);
        }


        Image.Visibility = Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(title) && title.Contains("\n")) {
          title = Regex.Replace(title, @"\r?\n", " ");
        }

        if (string.IsNullOrWhiteSpace(hashMsg)) {
          hashMsg = F.GetMD5HashFromString(msg);
          this.msg = msg;
          this.isAutoClose = isAutoClose;
        }

        this.title = title;
        showTime = DateTime.Now;
        temporaryCloseTimer.Stop();
        if (tag == MainWindow.TemporaryInfoTag) {
          temporaryCloseTimer.Start();
        } else if (isAutoClose) {
          void CloseAction() {
            if (DateTime.Now.Subtract(showTime).TotalMilliseconds <= 180_000) return;
            TaskThread.DoEach10SButFreeList.Remove(CloseAction);
            Close();
          }

          TaskThread.DoEach10SButFreeList.Add(CloseAction);
        }


        if (!string.IsNullOrWhiteSpace(fromFile)) {
          if (!App.mainWindow.pathsOfTextBox.TryGetValue(MsgText, out _)) {
            App.mainWindow.pathsOfTextBox.Add(MsgText, fromFile);
          }

          if (!App.mainWindow.pathsOfTextBox.TryGetValue(rich, out _)) {
            App.mainWindow.pathsOfTextBox.Add(rich, fromFile);
          }

          MsgText.PreviewMouseDown += (a, b) => { gotoFile(); };
          rich.PreviewMouseDown += (a, b) => { gotoFile(); };
        }

        msg = F.handleImage(msg);
      });
      if (msg.StartsWith(ImageStreamStarts)) {
        Dispatcher.Invoke(() => {
          TextRange documentTextRange = new TextRange(rich.Document.ContentStart,
            rich.Document.ContentEnd);
          using (
            MemoryStream ms =
            new MemoryStream(Convert.FromBase64String(msg.Substring(ImageStreamStarts.Length)))) {
            ms.Position = 0;
            documentTextRange.Load(ms, DataFormats.XamlPackage);
          }

          var xml = XamlWriter.Save(rich.Document);
          var xmlStr = xml.ReplaceFirst(">",
            $"><Paragraph><Span>{XamlWriter.Save($"{title}\n")}</Span></Paragraph>");
          xmlStr = ImageHandle(xmlStr);
          xmlStr = MarkdownRenderer.FormatImageXml(xmlStr);
          var matches = Regex.Matches(xmlStr, "(?<=Width=\")\\d+(?=\")");
          if (matches.Count > 0) {
            rich.MinWidth = int.Parse(matches[0].Value) + 50;
          }


          try {
            rich.Document = XamlReader.Parse(xmlStr) as FlowDocument;
            rich.UpdateDefaultStyle();
            MsgText.Visibility = Visibility.Collapsed;
            rich.Visibility = Visibility.Visible;
          } catch (Exception e) {
            Log.Error(e);
            if (title.IsNullOrEmpty()) {
              MsgText.Text = msg;
            } else {
              MsgText.Text = $"{title}\n{msg}";
            }

            MsgText.PreviewMouseDoubleClick += RichBox_OnPreviewMouseDoubleClick;
            MsgText.SelectionChanged += RichBox_OnSelectionChanged;
          }
        });
      } else {
        var isXml = msg.StartsWith("<FlowDocument");
        if (isXml) {
          Dispatcher.Invoke(() => {
            msg = MarkdownRenderer.FormatXml(msg);

            var xmlStr = title.IsNullOrEmpty()
              ? msg
              : msg.ReplaceFirst(">",
                $"><Paragraph Margin=\"0,0,0,8\"><Span Foreground=\"{MarkdownRenderer.grey}\">{XamlWriter.Save($"{title}")}</Span></Paragraph>");

            var matches = Regex.Matches(xmlStr, "(?<=Width=\")\\d+(?=\")");
            if (matches.Count > 0) {
              rich.MinWidth = int.Parse(matches[0].Value) + 50;
            }

            if (Regex.IsMatch(xmlStr, @"^.*PageWidth=")) {
              ContentControl.Margin = new Thickness(2, isLog ? 0 : 5, 0, 0);
            }

            try {
              var xml = XamlReader.Parse(xmlStr) as FlowDocument;
              rich.Document = xml;


              F.Debounce(() => {
                F.RunUI(() => {
                  if(!App.mainWindow.isCtrlF && rich.ActualHeight >= 60) App.mainWindow.lastDoc = rich;
                });
              }, 500);
             
              F.handleDocment(xml, this);
              MsgText.Visibility = Visibility.Collapsed;
              rich.Visibility = Visibility.Visible;
              TextBlock.SetLineHeight(rich, MarkdownRenderer.lineHeight);
              rich.MouseMove += RichBox_OnMouseMove;
              rich.Unloaded += (s, e) => { rich.MouseMove -= RichBox_OnMouseMove; };
              rich.PreviewMouseLeftButtonUp += App.mainWindow.RichBox_OnLeftUp;
              rich.MaxWidth = MarkdownRenderer.MaxWidth;
              rich.PreviewMouseDoubleClick += RichBox_OnPreviewMouseDoubleClick;
              rich.SelectionChanged += RichBox_OnSelectionChanged;

              if (DateTime.Now.Subtract(MarkdownRenderer.timeLoading).TotalMilliseconds < 5000) {
                foreach (
                  var cc
                  in MainWindow.findVisualChildren<ContentControl>(
                    rich.Document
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
              Log.Error(e);
              if (title.IsNullOrEmpty()) {
                MsgText.Text = msg;
              } else {
                MsgText.Text = $"{title}\n{msg}";
              }

              MsgText.PreviewMouseDoubleClick += RichBox_OnPreviewMouseDoubleClick;
              MsgText.SelectionChanged += RichBox_OnSelectionChanged;
            }

            if (isRefresh) DisplayWindows();
          });
        } else {
          if ((msg.EndsWith(".png") ||
               msg.EndsWith(".jpg") ||
               msg.EndsWith(".jpeg")) && File.Exists(msg)) {
            Dispatcher.Invoke(() => {
              Image.Visibility = Visibility.Visible;
              imagePath = msg;
              ContentControl.Margin = new Thickness(0);

              var bmp = new BitmapImage();
              bmp.BeginInit();
              bmp.UriSource = new Uri(msg);
              bmp.CacheOption = BitmapCacheOption.OnLoad;
              bmp.EndInit();

              Image.Stretch = Stretch.None;

              Image.Width = bmp.PixelWidth;
              Image.Height = bmp.PixelHeight;

              Image.Source = bmp;
            });
          } else {
            foreach (Match match in Regex.Matches(msg, @"(?<=^.*?)[A-Za-z0-9]+(?=\s+清单)")) {
              nameFunList = match.Value.ToLower();
            }

            var md = F.toMarkdown(msg, true);
            if (md == "__notShow__") {
              Close();
              allMsgBoxes.Remove(this);
              allMsgBoxesWillShow.Remove(this);
              return this;
            }

            if (F.IsXml(md)) {
              try {
                return SetMsg(title, md, isAutoClose, isLog, isRefresh, trailingWhitespaceTip);
              } catch (Exception e) {
                Log.Error(e);
              }
            }

            Dispatcher.Invoke(() => {
              if (F.HasIcon(msg) || F.HasIcon(title)) {
                msg = "   " + Regex.Replace(msg, @"(\r?\n|\r(?!\n))", "\n   ");
              }

              if (title.IsNullOrEmpty()) {
                MsgText.Text = msg;
              } else {
                MsgText.Text = $"{title}\n{msg}";
              }


              MsgText.PreviewMouseDoubleClick += RichBox_OnPreviewMouseDoubleClick;
              MsgText.SelectionChanged += RichBox_OnSelectionChanged;
              if (isRefresh) DisplayWindows();
            });
          }
        }
      }


      return this;
    }

    private void gotoFile() {
      if (F.hasCtrl()) {
        F.Debounce(() => {
          timeGoto = DateTime.Now;
          F.gotoFile(fromFile);
        });
      }
    }


    private void fixDpi() {
      UpdateLayout();
      // 自适应分辨力 DPI
      try {
        _isMovingInternally = true;
        Viewbox.Width = MGrid.ActualWidth / App.screenScaleSys * App.screenScale * scaleManual;
        UpdateLayout();
        minWidth = Convert.ToInt32(minWidth < MainBorder.ActualWidth ? MainBorder.ActualWidth : minWidth);
        // image
        if (rich.Visibility == Visibility.Visible) {
          var dpi = App.mainDpi;
          App.mainWindow.replaceImages(rich, dpi);
        }
      } catch (Exception e) {
        Log.Error(e, "fixDpi");
      }

      _isMovingInternally = false;
    }

    bool isTipping;

    public void RichBox_OnMouseMove(object sender, MouseEventArgs e) {
      // tip
      if (!isTipping) {
        isTipping = true;
        Runner.aThreadInPool = () => {
          Thread.Sleep(30);

          try {
            Dispatcher.Invoke(() => { tip(sender, e); });
          } catch (Exception) {
          }

          isTipping = false;
        };
      }
    }

    public void tip(object sender, MouseEventArgs e) {
      bool isVisibleTip = false;
      var rbox = sender as RichTextBox;
      if (rbox != null) {
        var positionRichBox = e.GetPosition(rbox);
        TextPointer textPointer = rbox.GetPositionFromPoint(positionRichBox, true);
        if (textPointer != null) {
          // url
          Span span = null;
          TextPointer p = textPointer.GetNextContextPosition(LogicalDirection.Backward);
          if (p != null) {
            while (true) {
              var el = p.GetAdjacentElement(LogicalDirection.Backward);
              if (el == null) {
                break;
              }

              span = el as Span;
              var run = el as System.Windows.Documents.Run;
              if (span != null || run == null) {
                break;
              }

              p = p.GetNextContextPosition(LogicalDirection.Backward);
              if (p == null) {
                break;
              }
            }

            var row = App.mainWindow.highLightRow(p);
            if (row != null) {
              TextRange rowRange = new TextRange(row.ElementStart, row.ElementEnd);
              Rect rowRect = rowRange.Start.GetCharacterRect(LogicalDirection.Forward);
              Rect rowEndRect = rowRange.End.GetCharacterRect(LogicalDirection.Backward);
              double rowWidth = rowEndRect.Right - rowRect.Left;
              double rowHeight = rowEndRect.Bottom - rowRect.Top;

              var rect = MainWindow.GetRelativeToControl(rbox, row.ElementStart);
              Point stackPanelOrigin = rbox.TranslatePoint(new Point(0, 0), floatingLayer);
              Canvas.SetLeft(RowBg, stackPanelOrigin.X + rect.Left - 6);
              Canvas.SetTop(RowBg, stackPanelOrigin.Y + rect.Top - 4);
              RowBg.Width = rowWidth + 6;
              RowBg.Height = rowHeight + 3;
              var minHeight = 18;
              if (RowBg.Height < minHeight) {
                Canvas.SetTop(RowBg, stackPanelOrigin.Y + rect.Top - 4 - (minHeight - RowBg.Height));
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
                if (TipGlobal.Visibility != Visibility.Visible) {
                  Dispatcher.Invoke(() => {
                    TipTextGlobal.Text = MarkdownRenderer.HTMLDeCode(tip);
                    UpdateLayout();
                    TipGlobal.Visibility = Visibility.Visible;
                    var tipGlobalMargin = TipGlobal.Margin;
                    var position = e.GetPosition((IInputElement)TipGlobal.Parent);
                    var cursorBounds = WindowHelper.GetHoverCursorBounds((UIElement)TipGlobal.Parent, position);
                    var positionX = cursorBounds.Right + 3;
                    var positionY = position.Y + 13;
                    UpdateLayout();
                    if (TipGlobal.ActualWidth + positionX > MainGrid.ActualWidth - 20) {
                      var left = MainGrid.ActualWidth - 20 - TipGlobal.ActualWidth;
                      positionX = left > 10 ? left : 10;
                      positionY = cursorBounds.Bottom + 3;
                    }

                    if (positionY + TipGlobal.ActualHeight > MainGrid.ActualHeight) {
                      positionY = Math.Max(0, cursorBounds.Top - TipGlobal.ActualHeight - 3);
                    }

                    tipGlobalMargin.Left = positionX;
                    tipGlobalMargin.Top = positionY;
                    TipGlobal.Margin = tipGlobalMargin;
                  });
                }
              }
            }
          }
        }
      }

      if (!isVisibleTip) {
        hideGlobalTip();
      }
    }

    private void hideGlobalTip() {
      if (TipGlobal.Visibility != Visibility.Visible) return;
      Dispatcher.Invoke(() => {
        TipGlobal.Visibility = Visibility.Hidden;
        var tipGlobalMargin = TipGlobal.Margin;
        tipGlobalMargin.Left = 0;
        tipGlobalMargin.Top = 0;
        TipGlobal.Margin = tipGlobalMargin;
      });
    }

    public MsgBox SetMsgAotoClose(string title, string msg, int afterSecondsClose = 2 * 3600) {
      var t = 0;

      void CloseAction() {
        t += 10;
        if (t <= afterSecondsClose) return;
        TaskThread.DoEach10SButFreeList.Remove(CloseAction);
        Close();
      }

      TaskThread.DoEach10SButFreeList.Add(CloseAction);

      if (msg.StartsWith(ImageStreamStarts)) {
        TextRange documentTextRange = new TextRange(rich.Document.ContentStart,
          rich.Document.ContentEnd);
        using (
          MemoryStream ms =
          new MemoryStream(Convert.FromBase64String(msg.Substring(ImageStreamStarts.Length)))) {
          ms.Position = 0;
          documentTextRange.Load(ms, DataFormats.XamlPackage);
        }

        var xml = XamlWriter.Save(rich.Document);

        var xmlStr = xml.ReplaceFirst(">",
          $"><Paragraph><Span>{XamlWriter.Save($"{title}\n")}</Span></Paragraph>");

        xmlStr = ImageHandle(xmlStr);

        rich.Document = XamlReader.Parse(xmlStr) as FlowDocument;
        rich.UpdateDefaultStyle();
      } else {
        var isXml = msg.Contains("<FlowDocument");
        if (isXml) {
          var xmlStr = title.IsNullOrEmpty()
            ? msg
            : msg.ReplaceFirst(">", $"><Paragraph><Span>{XamlWriter.Save($"{title}\n")}</Span></Paragraph>");
          var xml = XamlReader.Parse(xmlStr) as FlowDocument;
          rich.Document = xml;
          MsgText.Visibility = Visibility.Collapsed;
          rich.Visibility = Visibility.Visible;
        } else {
          if (title.IsNullOrEmpty()) {
            MsgText.Text = msg;
          } else {
            MsgText.Text = $"{title}\n{msg}";
          }
        }

        MsgText.PreviewMouseDoubleClick += RichBox_OnPreviewMouseDoubleClick;
        MsgText.SelectionChanged += RichBox_OnSelectionChanged;
      }

      return this;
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

    static CornerRadius cornerRadius0 = new CornerRadius(0, 0, 0, 0);
    static CornerRadius cornerRadius1 = new CornerRadius(8, 0, 0, 0);

    /// <summary>Updates popup stack edges, keeping the bottom line above a reserved taskbar area.</summary>
    public static void setMsgBorderRadius() {
      var screen = Screen.PrimaryScreen;
      var hasTaskbar = screen.WorkingArea != screen.Bounds;
      foreach (var msgBox in MsgBox.allMsgBoxes) {
        var isTop = msgBox == allMsgBoxes[allMsgBoxes.Count - 1];
        var isBottom = msgBox == allMsgBoxes[0];
        var cornerRadius = isTop ? cornerRadius1 : cornerRadius0;
        var margin = new Thickness(12, isTop ? 12 : 0, 0, 0);
        msgBox.BottomBorder.Visibility = isBottom && !hasTaskbar ? Visibility.Collapsed : Visibility.Visible;
        msgBox.BottomBorder.SetResourceReference(Border.BackgroundProperty,
          isBottom ? "ConsoleWindowBorderBrush" : "ConsoleDividerBrush");
        msgBox.MainBorder.CornerRadius = cornerRadius;
        msgBox.MainBorder.Margin = margin;
        msgBox.ShadowBorder.CornerRadius = cornerRadius;
        msgBox.ShadowBorder.Margin = margin;
      }
    }


    private void Window_Closed(object sender, EventArgs e) {
      temporaryCloseTimer.Stop();
      AfterClose?.Invoke();
      allMsgBoxes.Remove(this);
      allMsgBoxesWillShow.Remove(this);
      DisplayWindows();
      setMsgBorderRadius();
      if (allMsgBoxes.Count == 0) {
        minWidth = 0;
        minLeft = int.MaxValue;
      }
    }

    static DateTime timeDisplay = DateTime.MinValue;
    const int delay = 200;

    /// <summary>Settles the popup stack after message updates and pending shows finish.</summary>
    public void DisplayWindows() {
      var time = DateTime.Now;
      timeDisplay = time;
      F.Debounce(delay, () => {
        Dispatcher.BeginInvoke(new Action(() => {
          if (time != timeDisplay) return;
          if (allMsgBoxesWillShow.Any(msgBox => !msgBox.IsVisible)) return;

          DisplayWindows_(time);
        }), DispatcherPriority.Background);
      });
    }

    int minLeft = int.MaxValue;

    /// <summary>Measures shared content widths before committing the final window layout.</summary>
    public void DisplayWindows_(DateTime time) {
      var availableSize = new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity);
      var newMinWidth = minWidth;
      minLeft = int.MaxValue;
      setMsgBorderRadius();

      // 先测量 Viewbox 内部内容, 避免中间尺寸触发整窗布局和原生窗口缩放。
      for (int i = 0; i < allMsgBoxes.Count; i++) {
        if (time < timeDisplay) return;
        var msgBox = allMsgBoxes[i];
        msgBox._isMovingInternally = true;
        msgBox.MGrid.MaxHeight = Convert.ToInt32(1080 / App.screenScale / scaleManual *
                                                App.screenScaleSys);

        if (!msgBox.MainBorder.MinWidth.Equals((double)minWidth)) {
          msgBox.MainBorder.MinWidth = minWidth;
        }

        msgBox.MGrid.InvalidateMeasure();
        msgBox.MGrid.Measure(availableSize);
        msgBox.MGrid.Arrange(new Rect(0, 0, msgBox.MGrid.DesiredSize.Width, msgBox.MGrid.DesiredSize.Height));
        newMinWidth = Convert.ToInt32(Math.Max(newMinWidth, msgBox.MainBorder.ActualWidth));
      }

      minWidth = newMinWidth;
      for (int i = 0; i < allMsgBoxes.Count; i++) {
        if (time < timeDisplay) return;
        var msgBox = allMsgBoxes[i];
        if (!msgBox.MainBorder.MinWidth.Equals((double)minWidth)) {
          msgBox.MainBorder.MinWidth = minWidth;
        }

        // MinWidth 变更尚未传递到父级时, Measure 会沿用缓存尺寸, 需要显式失效。
        msgBox.MGrid.InvalidateMeasure();
        msgBox.MGrid.Measure(availableSize);
        msgBox.MGrid.Arrange(new Rect(0, 0, msgBox.MGrid.DesiredSize.Width, msgBox.MGrid.DesiredSize.Height));
        var ww = Convert.ToInt32(msgBox.MGrid.ActualWidth / App.screenScaleSys * App.screenScale * scaleManual);
        if (!msgBox.Viewbox.Width.Equals((double)ww)) {
          msgBox.Viewbox.Width = ww;
        }
      }

      // 公共宽度和缩放都已确定, 只提交一轮整窗布局再读取原生尺寸定位。
      for (int i = 0; i < allMsgBoxes.Count; i++) {
        if (time < timeDisplay) return;
        allMsgBoxes[i].UpdateLayout();
      }

      for (int i = 0; i < allMsgBoxes.Count; i++) {
        if (time < timeDisplay) return;
        var msgBox = allMsgBoxes[i];
        var rect = new WindowApi.RECT();
        WindowApi.GetWindowRect(msgBox.Hwnd, ref rect);
        var w = rect.Right - rect.Left;
        var l = Convert.ToInt32((Screen.PrimaryScreen.WorkingArea.Right - w) / App.screenScaleSys);
        if (minLeft > l) minLeft = l;
      }

      for (int i = 0; i < allMsgBoxes.Count; i++) {
        if (time < timeDisplay) return;
        var msgBox = allMsgBoxes[i];

        msgBox._isMovingInternally = false;

        msgBox.Opacity = 1;
        msgBox.left = minLeft;
        if (i > 0) {
          msgBox.top = Convert.ToInt32(allMsgBoxes[i - 1].Top - msgBox.ActualHeight + 1);
        } else {
          var rect = new WindowApi.RECT();
          if (msgBox.BottomBorder.Visibility == Visibility.Visible && WindowApi.GetWindowRect(msgBox.Hwnd, ref rect)) {
            // Anchor in physical pixels so DIP rounding cannot cover the taskbar's top edge.
            msgBox.top = (Screen.PrimaryScreen.WorkingArea.Bottom - (rect.Bottom - rect.Top) - 1) /
                         VisualTreeHelper.GetDpi(msgBox).DpiScaleY;
          } else {
            msgBox.top = Convert.ToInt32(Screen.PrimaryScreen.WorkingArea.Bottom / App.screenScaleSys -
                                         msgBox.ActualHeight);
            if (allMsgBoxes.Count == 1 && msgBox.BottomBorder.Visibility == Visibility.Collapsed) {
              msgBox.top += 2;
            }
          }

          // if (Settings.withoutBackupPointProcess.Contains(App.topProcess)) {
          //   allMsgBoxes[i].top -= 20;
          // }
        }

        // if (Settings.withoutBackupPointProcess.Contains(App.topProcess)) {
        //   allMsgBoxes[i].left -= 20;
        // }
      }

      setMsgBorderRadius();
    }

    private void MsgBox_OnMouseDoubleClick(object sender, MouseButtonEventArgs e) {
      if (!isMouseDoubleClickOnMsg) {
        // Close();
      }

      if (Image.Source != null) {
        Cmd.RunCmd("start " + imagePath);
        Close();
      }

      isMouseDoubleClickOnMsg = false;
    }

    private bool isMouseDoubleClickOnMsg;

    private void MsgText_OnMouseDoubleClick(object sender, MouseButtonEventArgs e) {
      isMouseDoubleClickOnMsg = true;
    }


    #region 文本选择

    DateTime doubleClickTime = DateTime.Now;
    DateTime autoSelectTime = DateTime.MinValue;
    DateTime lastSelectTime = DateTime.MinValue;

    private void RichBox_OnSelectionChanged(object sender, RoutedEventArgs e) {
      OnBoxSelect(sender);
    }

    DateTime timeLastFunInfo = DateTime.MinValue;

    private void OnBoxSelect(object sender) {
      var isDoubleClick = DateTime.Now.Subtract(doubleClickTime).TotalMilliseconds < 500;
      var isAutoSelect = DateTime.Now.Subtract(autoSelectTime).TotalMilliseconds < 150;
      if (!(isDoubleClick && !isAutoSelect)) return;

      // {
      //   box = sender as TextBox;
      //   if (box != null) {
      //     var selectText = box.SelectedText;
      //     var t = selectText.Trim();
      //     if (!t.IsNullOrEmpty()) {
      //       selectText = t;
      //     }
      //
      //     if (Regex.IsMatch(selectText, F.sep_)) {
      //       selectText = Regex.Split(selectText, F.sep_)[0];
      //     }
      //
      //
      //     int index_;
      //     string text_;
      //
      //     var wordRe = F.GetWordRe(selectText);
      //     foreach (Match match in wordRe.Matches(box.Text)) {
      //       if (match.Index <= box.SelectionStart && box.SelectionStart <= match.Index + match.Value.Length) {
      //         if (lastSelectText == match.Value &&
      //             DateTime.Now.Subtract(autoSelectTime).TotalMilliseconds < 1000) {
      //           break; //  ➞ line
      //         }
      //
      //         text_ = match.Value;
      //         lastSelectTextIndex = match.Index;
      //         lastSelectText = text_;
      //         focusSelectText = text_;
      //         lastSelectTime = DateTime.Now;
      //         if (box.SelectedText != text_) {
      //           index_ = match.Index;
      //           autoSelectTime = DateTime.Now;
      //           box.Select(index_, text_.Length);
      //         }
      //
      //         return;
      //       }
      //     }
      //
      //     if (DateTime.Now.Subtract(timeLastFunInfo).TotalMilliseconds > 2000) {
      //       var lineRe = new Regex("[^\\n]*(" + F.sep + Regex.Escape(selectText) + F.sep + ")[^\\n]*");
      //       foreach (Match match in lineRe.Matches(box.Text)) {
      //         if (match.Index <= box.SelectionStart && box.SelectionStart <= match.Index + match.Value.Length) {
      //           text_ = match.Value;
      //           lastSelectText = text_;
      //           index_ = match.Index;
      //
      //           autoSelectTime = DateTime.Now;
      //           box.Select(index_, text_.Length);
      //           break;
      //         }
      //       }
      //     }
      //   }
      // }
      App.mainWindow.clipSelection(sender);
    }

    private void RichBox_OnPreviewMouseDoubleClick(object sender, MouseButtonEventArgs e) {
      doubleClickTime = DateTime.Now;
    }

    #endregion

    DateTime getFocusTime = DateTime.MinValue;

    private void OnGotFocus(object sender, RoutedEventArgs e) {
      getFocusTime = DateTime.Now;
    }


    private void MsgBox_OnActivated(object sender, EventArgs e) {
      showTime = DateTime.Now;

      // Run.aThread = () => {
      //   Thread.Sleep(200);
      //   if (box != null && focusSelectText.IsNotEmpty() &&
      //       DateTime.Now.Subtract(lastSelectTime).TotalMilliseconds > 1000) {
      //     Dispatcher.Invoke(() => {
      //       box.Select(lastSelectTextIndex, focusSelectText.Length);
      //       focusSelectText = "";
      //     });
      //   } else if (DateTime.Now.Subtract(getFocusTime).TotalMilliseconds < 300) {
      //   } else if (!hasSelect && (box == null || focusSelectText.IsEmpty())) {
      //     WindowApi.SetForeground(App.mainWindow.IsVisible
      //       ? App.mainWindow.Hwnd
      //       : new IntPtr(long.Parse(App.topWindow.hwnd)));
      //   }
      // };
    }

    static DateTime lastCloseTime = DateTime.MinValue;

    private void Close_OnMouseMove(object sender, MouseEventArgs e) {
      if (InputHook.rightDownTime > InputHook.rightUpTime &&
          DateTime.Now.Subtract(lastCloseTime).TotalMilliseconds > 50) {
        lastCloseTime = DateTime.Now;
        Close();
      }
    }

    private static void CopyAllVisibleMessages() {
      CopyMessages(allMsgBoxes.Where(msgBox => msgBox.IsVisible));
    }

    private static void CopyMessages(IEnumerable<MsgBox> msgBoxes) {
      var text = string.Join("\r\n", msgBoxes
        .OrderBy(msgBox => msgBox.Top)
        .Select(msgBox => msgBox.GetCopyText())
        .Where(msg => !string.IsNullOrWhiteSpace(msg))
        .Select(msg => msg.TrimEnd('\r', '\n')));

      if (!string.IsNullOrEmpty(text)) {
        WindowApi.copy(text, true);
      }
    }

    /// <summary>Returns rendered message text without the generated trailing-whitespace indicator.</summary>
    private string GetCopyText() {
      var text = rich.Visibility == Visibility.Visible
        ? new TextRange(rich.Document.ContentStart, rich.Document.ContentEnd).Text
        : MsgText.Text;
      if (hasTrailingWhitespaceTip) {
        var markerIndex = text.LastIndexOf('\'');
        if (markerIndex >= 0)
          text = text.Remove(markerIndex, 1);
      }
      return text;
    }

    /// <summary>
    /// Applies the main-window text color to the popup context menu.
    /// </summary>
    private void PopupContextMenu_OnLoaded(object sender, RoutedEventArgs e) {
      ((System.Windows.Controls.ContextMenu)sender).SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "ConsoleTextBrush");
    }

    /// <summary>
    /// Disables code navigation when this popup has no source file.
    /// </summary>
    private void PopupContextMenu_OnOpened(object sender, RoutedEventArgs e) {
      var menu = (System.Windows.Controls.ContextMenu)sender;
      var goToCode = (System.Windows.Controls.MenuItem)menu.Items[0];
      goToCode.Header = I18n.T("Go to code");
      goToCode.InputGestureText = I18n.T("Ctrl+left click");
      goToCode.IsEnabled = !string.IsNullOrWhiteSpace(fromFile);
      ((System.Windows.Controls.MenuItem)menu.Items[1]).Header = I18n.T("Copy all");
      var copySelected = (System.Windows.Controls.MenuItem)menu.Items[2];
      copySelected.Header = I18n.T("Copy selection");
      copySelected.InputGestureText = I18n.T("Shift+left click");
      ((System.Windows.Controls.MenuItem)menu.Items[3]).Header = I18n.T("Close all popups");
    }

    /// <summary>
    /// Navigates to this popup's source file from the context menu.
    /// </summary>
    private void GoToCode_OnClick(object sender, RoutedEventArgs e) {
      if (!string.IsNullOrWhiteSpace(fromFile)) F.gotoFile(fromFile);
    }

    /// <summary>
    /// Copies all visible popup messages from the context menu.
    /// </summary>
    private void CopyAllVisibleMessages_OnClick(object sender, RoutedEventArgs e) {
      CopyAllVisibleMessages();
      F.showOk();
    }

    /// <summary>
    /// Lets the user drag a screen rectangle and copies the intersecting popup messages.
    /// </summary>
    private void CopySelectedMessages_OnClick(object sender, RoutedEventArgs e) {
      BeginMessageSelection();
    }

    /// <summary>
    /// Starts message selection directly when Shift and the left mouse button are pressed.
    /// </summary>
    private void MsgBox_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
      if (!System.Windows.Input.Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
      e.Handled = true;
      BeginMessageSelection(PointToScreen(e.GetPosition(this)));
    }

    /// <summary>
    /// Displays the selection overlay and copies messages intersecting the dragged rectangle.
    /// </summary>
    private static void BeginMessageSelection(Point? screenStart = null) {
      SelectScreenArea(screenStart, selectedArea => {
        var selected = allMsgBoxes.Where(msgBox => msgBox.IsVisible && selectedArea.IntersectsWith(
          new Rect(msgBox.PointToScreen(new Point()),
            msgBox.PointToScreen(new Point(msgBox.ActualWidth, msgBox.ActualHeight))))).ToList();
        CopyMessages(selected);
        if (selected.Count > 0) F.showOk();
      });
    }

    /// <summary>
    /// Lets the user drag a screen rectangle and returns the selected screen area.
    /// </summary>
    internal static void SelectScreenArea(Point? screenStart, Action<Rect> onSelected) {
      lock (screenSelectionLock) {
        if (IsSelectingScreenArea) return;
        IsSelectingScreenArea = true;
      }

      var selector = new Window {
        Owner = App.mainWindow != null && App.mainWindow.IsVisible ? App.mainWindow : null,
        WindowStyle = WindowStyle.None,
        AllowsTransparency = true,
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
        Topmost = true,
        ShowInTaskbar = false,
        WindowState = WindowState.Maximized,
        Cursor = System.Windows.Input.Cursors.Cross
      };
      var canvas = new Canvas();
      var selection = new Border {
        Background = new SolidColorBrush(Color.FromArgb(40, 255, 140, 0)),
        BorderBrush = new SolidColorBrush(Color.FromRgb(255, 140, 0)),
        BorderThickness = new Thickness(1),
        Visibility = Visibility.Collapsed
      };
      canvas.Children.Add(selection);
      selector.Content = canvas;

      Point start = default(Point);
      selector.MouseLeftButtonDown += (_, args) => {
        start = args.GetPosition(canvas);
        selection.Visibility = Visibility.Visible;
        selector.CaptureMouse();
      };
      selector.MouseMove += (_, args) => {
        if (!selector.IsMouseCaptured) return;
        var current = args.GetPosition(canvas);
        Canvas.SetLeft(selection, Math.Min(start.X, current.X));
        Canvas.SetTop(selection, Math.Min(start.Y, current.Y));
        selection.Width = Math.Abs(current.X - start.X);
        selection.Height = Math.Abs(current.Y - start.Y);
      };
      selector.MouseLeftButtonUp += (_, args) => {
        if (!selector.IsMouseCaptured) return;
        var end = args.GetPosition(canvas);
        var first = selector.PointToScreen(start);
        var last = selector.PointToScreen(end);
        onSelected(new Rect(first, last));
        selector.Close();
      };
      selector.KeyDown += (_, args) => {
        if (args.Key == Key.Escape) selector.Close();
      };
      selector.Closed += (_, __) => ResumeAfterScreenAreaSelection();
      selector.Show();
      if (screenStart.HasValue) {
        start = selector.PointFromScreen(screenStart.Value);
        selection.Visibility = Visibility.Visible;
        selector.CaptureMouse();
      }
    }

    /// <summary>Runs an action after the active screen selection finishes.</summary>
    internal static void RunAfterScreenAreaSelection(Action action) {
      lock (screenSelectionLock) {
        if (IsSelectingScreenArea) {
          screenSelectionDeferred.Add(action);
          return;
        }
      }
      action();
    }

    /// <summary>Resumes display work deferred during screen selection.</summary>
    private static void ResumeAfterScreenAreaSelection() {
      Action[] actions;
      lock (screenSelectionLock) {
        IsSelectingScreenArea = false;
        actions = screenSelectionDeferred.ToArray();
        screenSelectionDeferred.Clear();
      }
      foreach (var action in actions) {
        try {
          action();
        } catch (Exception e) {
          Log.Error(e, "恢复框选期间暂停的消息失败");
        }
      }
    }

    /// <summary>
    /// Closes every open message window from the context menu.
    /// </summary>
    private void CloseAllMsgBoxes_OnClick(object sender, RoutedEventArgs e) {
      F.CloseAllMsgBox();
    }

    private void MsgBox_OnPreviewKeyDown(object sender, KeyEventArgs e) {
      var hasCtrl = e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Control);
      var hasShift = e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Shift);
      var hasAlt = e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Alt);

      if (hasCtrl && hasShift && !hasAlt && e.Key == Key.C) {
        e.Handled = true;
        CopyAllVisibleMessages();
        F.showOk();
      } else if ((!hasCtrl && !hasShift && !hasAlt &&
           (e.Key == Key.Back ||
            e.Key == Key.Up ||
            e.Key == Key.Down)) ||
          (hasCtrl && e.Key == Key.Back)
      ) {
        if (App.mainWindow.Visibility == Visibility.Visible) {
          App.mainWindow.CmdTextBox.Focus();
        }
      } else if (e.Key == Key.F3) {
        App.mainWindow.F3();
      } else if (hasCtrl && e.Key == Key.F) {
        var lastTimeShow = App.mainWindow.timeShow;
        if (App.mainWindow.Visibility != Visibility.Visible) {
          App.mainWindow.Open();
          App.mainWindow.isOpenPassive = false;
        }

        Runner.aThread = () => {
          DateTime t_ = DateTime.Now;
          while (lastTimeShow == App.mainWindow.timeShow) {
            if (DateTime.Now.Subtract(t_).TotalMilliseconds > 1_000) break;
            Thread.Sleep(60);
          }
          F.RunUI(() => {
            App.mainWindow.CtrlF();
            App.mainWindow.setCurrentFind(rich);
          });
        };
      }
    }

    /// <summary>
    /// Changes the message-box scale with Ctrl+mouse wheel.
    /// </summary>
    private void MsgBox_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e) {
      if (Control.ModifierKeys != Keys.Control) return;
      scaleManual += e.Delta > 0 ? 0.05f : -0.05f;
      if (scaleManual > scaleManualMax) scaleManual = scaleManualMax;
      if (scaleManual < scaleManualMin) scaleManual = scaleManualMin;
      DB.SetManualScale("msgBoxScaleManual", scaleManual);
      DisplayWindows();
      App.mainWindow.showToast($"{scaleManual * 100:0}%", false);
      e.Handled = true;
    }

    private void MsgBox_OnPreviewTextInput(object sender, TextCompositionEventArgs e) {
      if (App.mainWindow.Visibility == Visibility.Visible) {
        App.mainWindow.CmdTextBox.Focus();
      }
    }

    private void MainPanel_OnPreviewMouseUp(object sender, MouseButtonEventArgs e) {
      App.mainWindow.selectCurrentRichbox(sender, e);
    }
  }
}
