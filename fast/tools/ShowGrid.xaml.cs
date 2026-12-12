using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Xml;
using fast;
using fast.cmds;
using fast.utils;
using Microsoft.Win32;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace fast.tools {
  /// <summary>
  /// Refresh.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "屏幕网格 .网格", IsUseForTopWindow = false, Tip = "可以用鼠标框选区域")]
  public partial class ShowGrid : Window {
    public (int TopLeftId, int BottomRightId) Result { get; private set; }
    readonly int _grid;
    Point _start;
    bool _dragging;
    Rectangle _sel;

// Win32: 直接定位窗口(像素坐标)，绕开 WPF DIP
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
      int X, int Y, int cx, int cy, uint uFlags);

    const uint SWP_NOZORDER = 0x0004;
    const uint SWP_SHOWWINDOW = 0x0040;

    public ShowGrid() : this(10) {
    }

    public ShowGrid(int grid) {
      InitializeComponent();
      _grid = grid;

      Loaded += (_, __) => DrawGrid(); // 统一入口
      KeyDown += (s, e) => {
        if (e.Key == Key.Escape) {
          try {
            DialogResult = false;
          } catch {
          }

          Close();
        }
      };
    }

    void DrawGrid() {
      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      // 1) 与截图共用目标屏幕判定
      Screen scr = Images.GetCaptureScreen();

      // 2) 把窗口真正移到目标屏(像素)，避免 WindowState=Maximized 覆盖
      WindowState = WindowState.Normal; // 关键：不要最大化
      var hwnd = new WindowInteropHelper(this).EnsureHandle();
      SetWindowPos(hwnd, IntPtr.Zero,
        scr.Bounds.Left, scr.Bounds.Top, scr.Bounds.Width, scr.Bounds.Height,
        SWP_NOZORDER | SWP_SHOWWINDOW);

      // 3) 让布局完成后再按窗口实际大小画网格
      Dispatcher.BeginInvoke(new Action(() => {
        MainCanvas.Children.Clear();

        double w = ActualWidth; // 用窗口实际渲染宽高
        double h = ActualHeight;
        if (w <= 0 || h <= 0) {
          w = scr.Bounds.Width;
          h = scr.Bounds.Height;
        }

        double cw = w / _grid;
        double ch = h / _grid;

        // 灰色遮罩
        var overlay = new Rectangle {
          Width = w, Height = h,
          Fill = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0))
        };
        Canvas.SetLeft(overlay, 0);
        Canvas.SetTop(overlay, 0);
        MainCanvas.Children.Add(overlay);

        // 网格+编号
        int idx = 0;
        for (int gy = 0; gy < _grid; gy++) {
          for (int gx = 0; gx < _grid; gx++) {
            var r = new Rectangle {
              Width = cw, Height = ch,
              Stroke = Brushes.Green, StrokeThickness = 1
            };
            Canvas.SetLeft(r, gx * cw);
            Canvas.SetTop(r, gy * ch);
            MainCanvas.Children.Add(r);

            var tb = new TextBlock {
              Text = idx.ToString(),
              Foreground = Brushes.LightGreen,
              Background = new SolidColorBrush(Color.FromArgb(128, 50, 50, 50)), // 半透明灰色
              FontSize = 14
            };
            Canvas.SetLeft(tb, gx * cw + cw / 2 - 10);
            Canvas.SetTop(tb, gy * ch + ch / 2 - 10);
            MainCanvas.Children.Add(tb);
            idx++;
          }
        }
      }), System.Windows.Threading.DispatcherPriority.Loaded);


      Runner.aThread = () => {
        DateTime start = DateTime.Now;

        while (true) {
          if (DateTime.Now.Subtract(start).TotalMilliseconds > 2000) break;
          bool hasFocus =   WindowApi.GetForegroundWindow()==hwnd;
          if (!hasFocus) {
            F.RunUI(() => {
              Topmost = true;
              ShowWindow(hwnd, SW_SHOWNORMAL);
              Activate();
              Focus();
              SetForegroundWindow(hwnd);
            });
          }
          Thread.Sleep(200);
        }
      };
    }
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    const int SW_SHOWNORMAL = 1;
    void Window_MouseDown(object sender, MouseButtonEventArgs e) {
      if (e.LeftButton != MouseButtonState.Pressed) return;
      _dragging = true;
      _start = e.GetPosition(MainCanvas);
      _sel = new Rectangle { Stroke = Brushes.Red, StrokeThickness = 2 };
      MainCanvas.Children.Add(_sel);
      Canvas.SetLeft(_sel, _start.X);
      Canvas.SetTop(_sel, _start.Y);
    }
   

    void Window_MouseMove(object sender, MouseEventArgs e) {
      if (!_dragging || _sel == null) return;
      var p = e.GetPosition(MainCanvas);
      var x = Math.Min(p.X, _start.X);
      var y = Math.Min(p.Y, _start.Y);
      var w = Math.Abs(p.X - _start.X);
      var h = Math.Abs(p.Y - _start.Y);
      _sel.Width = w;
      _sel.Height = h;
      Canvas.SetLeft(_sel, x);
      Canvas.SetTop(_sel, y);
    }

    static int Clamp(int v, int min, int max) {
      if (v < min) return min;
      if (v > max) return max;
      return v;
    }

    void Window_MouseUp(object sender, MouseButtonEventArgs e) {
      if (!_dragging || e.ChangedButton != MouseButton.Left) return;
      _dragging = false;
      var end = e.GetPosition(MainCanvas);

      double w = ActualWidth, h = ActualHeight; // 实际尺寸
      int gx1 = (int)(Math.Min(_start.X, end.X) * _grid / w);
      int gy1 = (int)(Math.Min(_start.Y, end.Y) * _grid / h);
      int gx2 = (int)(Math.Max(_start.X, end.X) * _grid / w);
      int gy2 = (int)(Math.Max(_start.Y, end.Y) * _grid / h);

      gx1 = Clamp(gx1, 0, _grid - 1);
      gy1 = Clamp(gy1, 0, _grid - 1);
      gx2 = Clamp(gx2, 0, _grid - 1);
      gy2 = Clamp(gy2, 0, _grid - 1);

      Result = (gy1 * _grid + gx1, gy2 * _grid + gx2);
      var text = $"{Result.TopLeftId}, {Result.BottomRightId}";
      if(Result.TopLeftId == Result.BottomRightId) {
        text = $"{Result.TopLeftId}";
      }
      WindowApi.copy(text, true);
      var copiedLabel = I18n.TLong(new Dictionary<string, string> { ["ko"] = "복사됨: ",
        ["en"] = "Copied: ", ["zh-CN"] = "已复制: ", ["zh-TW"] = "已複製: ",
        ["es"] = "Copiado: ", ["ja"] = "コピーしました: ", ["de"] = "Kopiert: ",
        ["fr"] = "Copié: "
      });
      Log.Info($"""
      {copiedLabel}{text} {MarkdownRenderer.copyUi(text)}
      """, "", "", false);

      try {
        DialogResult = true;
      } catch {
      }

      Close();
    }

    private void ShowGrid_OnKeyDown(object sender, KeyEventArgs e) {
      try { DialogResult = false; } catch { }
      Close();
    }
  }
}
