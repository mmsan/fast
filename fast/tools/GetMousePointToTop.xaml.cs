using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using fast.cmds;
using fast.sys;
using fast.utils;
using Point = System.Drawing.Point;
using ResultBean = fast.utils.ResultBean;
using WindowApi = fast.utils.WindowApi;

namespace fast.tools {
  /// <summary>
  /// GetMousePoint.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "鼠标 坐标 (相对当前窗口) .sb", Tip = "按住拖动 ➞ 区域")]
  public partial class GetMousePointToTop : Window {
    public GetMousePointToTop() {
      InitializeComponent();


      Closed += _Closed;
      Loaded += _Load;


    }


    private void _Closed(object sender, EventArgs e) {
      mh.UnHook();
    }

    MouseHook mh;

    private void _Load(object sender, EventArgs e) {
      var point = System.Windows.Forms.Control.MousePosition;
      Left = (point.X / App.screenScaleSys - Width / 2.0);
      Top = (point.Y / App.screenScaleSys - Height / 2.0);

      View.Margin = new Thickness((Width - Ellipse.Width) / 2.0 ,
        (Height - Ellipse.Height) / 2.0 , 0,
        0);


      mh = new MouseHook();
      mh.SetHook();
      mh.MouseMoveEvent += Mh_MouseMoveEvent;
    }
    private void Mh_MouseMoveEvent(object sender, System.Windows.Forms.MouseEventArgs e) {
      F.Throttle(() => {
        F.RunUI(() => {
          double s = App.screenScaleSys;
          double x = e.Location.X, y = e.Location.Y;
    
          Left = x / s - Width / 2.0;
          Top  = y / s - Height / 2.0;
    
          View.Margin = new Thickness((Width - Ellipse.Width) / 2.0, (Height - Ellipse.Height) / 2.0, 0, 0);
    
          if (xDown != 0 || yDown != 0) {
            Border.Visibility = Visibility.Visible;
    
            double lx = Math.Min(xDown, x), rx = Math.Max(xDown, x);
            double ty = Math.Min(yDown, y), by = Math.Max(yDown, y);
    
            Border.Width  = (rx - lx) / s;
            Border.Height = (by - ty) / s;
    
            Border.Margin = new Thickness(
              (lx - x) / s + Ellipse.Width  / 2.0,
              (ty - y) / s + Ellipse.Height / 2.0,
              0, 0
            );
          }
        });
      }, 20);

    }



    private void GetMousePoint_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
      var point = System.Windows.Forms.Control.MousePosition;


      Runner.ThreadPoolUI(App.mainWindow, () => {
        Thread.Sleep(88);

        WindowApi.SetForeground(WindowApi.WindowFromPoint(point));
        Thread.Sleep(88);

        var topHwnd = WindowApi.GetForegroundWindow();


        WindowApi.RECT topWindowRect = new WindowApi.RECT();
        WindowApi.GetWindowRect(topHwnd, ref topWindowRect);

        var isRange = Math.Abs(xDown - point.X) > 5 || Math.Abs(yDown - point.Y) > 5;
        if (isRange) {
          var msg = "" + (xDown - topWindowRect.Left) + ", " + (yDown - topWindowRect.Top) + ", " +
                    (point.X - topWindowRect.Left) + ", " + (point.Y - topWindowRect.Top) + "";
          var msg_ = "" + (xDown - topWindowRect.Right) + ", " + (yDown - topWindowRect.Bottom) + ", " +
                     (point.X - topWindowRect.Right) + ", " + (point.Y - topWindowRect.Bottom) + "";
          copy(msg);
          App.mainWindow.ResultHandler(new ResultBean() {
            Info = msg+" "+MarkdownRenderer.copyUi(msg) + "\n" + msg_+" "+MarkdownRenderer.copyUi(msg_),
            IsLaterDisplay = true
          });
        } else {
          var msg = "" + (point.X - topWindowRect.Left) + ", " + (point.Y - topWindowRect.Top) + "";
          var msg_ = "" + (point.X - topWindowRect.Right) + ", " + (point.Y - topWindowRect.Bottom) + "";

          copy(msg);
          App.mainWindow.ResultHandler(new ResultBean() {
            Info = msg + "\n" + msg_,
            IsLaterDisplay = true
          });
        }
      });

      Close();
    }


    void copy(string t) {
      WindowApi.copy(t, true);

      Runner.aThread = () => {
        Thread.Sleep(800);
        WindowApi.copy(t, true);
      };
   
    }

    int xDown = 0;
    int yDown = 0;

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
      var point = System.Windows.Forms.Control.MousePosition;
      xDown = point.X;
      yDown = point.Y;
      Ellipse.Stroke = System.Windows.Media.Brushes.LimeGreen;
    }
  }
}
