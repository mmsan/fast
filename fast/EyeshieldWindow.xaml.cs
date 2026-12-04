using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using fast.sys;
using fast.utils;
using Cmd = fast.utils.Cmd;
using Keyboard = fast.utils.Keyboard;
using MessageBox = System.Windows.Forms.MessageBox;
using Mouse = System.Windows.Input.Mouse;
using Path = System.IO.Path;

namespace fast {
  /// <summary>
  /// EyeshieldWindow.xaml 的交互逻辑
  /// </summary>
  public partial class EyeshieldWindow : Window {
    const int ShowTime = 1000 * 60 * 8;
    //                        const int ShowTime = 1000 * 5;
    public static bool IsShowing;
    DateTime startTime;
    public EyeshieldWindow() {
      InitializeComponent();
      IsShowing = true;
      startTime = DateTime.Now;
      SourceInitialized += new EventHandler(LogonWindow_SourceInitialized);//屏蔽关闭按键
      Loaded += Eyeshield_Loaded;


      Closed += GetMousePoint_Closed;
      Loaded += getLocationForm_Load;
    }



    private void Eyeshield_Loaded(object sender, RoutedEventArgs e) {

      Mouse.OverrideCursor = Cursors.None;
      var point = System.Windows.Forms.Control.MousePosition;

      
      Left = (point.X - Width / 2.0);
      Top = (point.Y - Height / 2.0);

      Sound.msgSound?.Play();


      // 休息时 加载 rest.bat
      Cmd.RunCmd("if exist rest.bat (start rest.bat)");




      Runner.aThread = () => {
        var isOver = false;
        while (true) {
          var now = System.DateTime.Now;
          TimeSpan ts = now.Subtract(startTime);
          Dispatcher.Invoke(() => {
            //Keyboard.Press(Key.RightCtrl);
            Keyboard.Press(Key.RightShift);
            Keyboard.Release(Key.RightAlt);
            Focus();
            Activate();
            TimeTest.Text = now.Hour + ":" + now.Minute;

            CountDown.Text = (int)(ShowTime - ts.TotalMilliseconds) / 1000 + "";
            if (DateTime.Now.Subtract(startTime).TotalMilliseconds>ShowTime||CountDown.Text=="0") {
              Keyboard.Release(Key.RightCtrl);
              IsShowing = false;
              Sound.msgSound?.Play();
              Close();
              isOver = true;
            }
          });

          if (isOver) {
            Keyboard.Release(Key.RightShift);
            break;
          }

          Thread.Sleep(50);
        }

        Keyboard.Release(Key.RightShift);
        Keyboard.Release(Key.RightAlt);
        Keyboard.Release(Key.RightCtrl);

      };
    }

    private void GetMousePoint_Closed(object sender, EventArgs e) {
      Mouse.OverrideCursor = Cursors.Arrow;
      mh.UnHook();

      Keyboard.Release(Key.RightShift);
      Keyboard.Release(Key.RightAlt);
      Keyboard.Release(Key.RightCtrl);
    }
    MouseHook mh;
    private void getLocationForm_Load(object sender, EventArgs e) {
      mh = new MouseHook();
      mh.SetHook();
      mh.MouseMoveEvent += Mh_MouseMoveEvent;

    }


    SolidColorBrush transparentColor = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#01000000"));
    SolidColorBrush black = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#ff000000"));
    SolidColorBrush green = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#ff007800"));

    private void Mh_MouseMoveEvent(object sender, System.Windows.Forms.MouseEventArgs e) {
      Left = (e.Location.X - Width / 2.0);
      Top = (e.Location.Y - Height / 2.0);


      var midX = Left + Width / 2.0;
      var midY = Top + Height / 2.0;



      foreach (var screenRect in App.screenRects) {



        if (screenRect.Left <= midX && midX <= screenRect.Right) // 所在显示器
        {
          if ((screenRect.Left < midX && midX < screenRect.Right ) &&
              (screenRect.Top  < midY && midY < screenRect.Bottom )) {

            ellipse.Fill = black;
            ellipse.Stroke = green;
            Grid.Visibility = Visibility.Visible;

          }
          else // 在屏幕边上
          {
            ellipse.Fill = transparentColor;
            ellipse.Stroke = transparentColor;
            Grid.Visibility = Visibility.Collapsed;

          }
        }
      }





    }



    private void SetBackground() {
      if (!Directory.Exists(Settings.EyeshieldImageDir)) return;
      var ImageFiles = Directory.GetFiles(Settings.EyeshieldImageDir);
      //随机背景
      var random = new Random();
      while (true) {
        var randomIndex = random.Next(0, ImageFiles.Length - 1);
        var extension = Path.GetExtension(ImageFiles[randomIndex]);
        if (extension == ".jpg") {
          ImageBrush b = new ImageBrush();
          b.ImageSource = new BitmapImage(new Uri(ImageFiles[randomIndex]));
          b.Stretch = Stretch.Fill;
          this.Background = b;
          break;
        }
      }
    }

    #region 禁止 ctrl+F4  alt+space
    [DllImport("user32.dll", EntryPoint = "GetSystemMenu")]
    private static extern IntPtr GetSystemMenu(IntPtr hwnd, int revert);
    [DllImport("user32.dll", EntryPoint = "RemoveMenu")]
    private static extern int RemoveMenu(IntPtr hmenu, int npos, int wflags);
    [DllImport("user32.dll", EntryPoint = "GetMenuItemCount")]
    private static extern int GetMenuItemCount(IntPtr hmenu);

    private const int MF_BYPOSITION = 0x0400;
    private const int MF_DISABLED = 0x0002;

    void LogonWindow_SourceInitialized(object sender, EventArgs e) {
      IntPtr handle = new WindowInteropHelper(this).Handle;
      IntPtr hmenu = GetSystemMenu(handle, 0);
      int cnt = GetMenuItemCount(hmenu);
      for (int i = cnt - 1; i >= 0; i--) {
        RemoveMenu(hmenu, i, MF_DISABLED | MF_BYPOSITION);
      }

    }
    private bool AltDown;
    private void Eyeshield_OnPreviewKeyDown(object sender, KeyEventArgs e) {
      if (e.SystemKey == Key.LeftAlt || e.SystemKey == Key.RightAlt) {
        AltDown = true;
      }
      else if (e.SystemKey == Key.F4 && AltDown) {
        e.Handled = true;
      }

    }

    private void Eyeshield_OnPreviewKeyUp(object sender, KeyEventArgs e) {
      if (e.SystemKey == Key.LeftAlt || e.SystemKey == Key.RightAlt) {
        AltDown = false;
      }

    }
    #endregion

  }
}
