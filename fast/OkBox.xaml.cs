using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using fast.utils;
using ServiceStack.Common.Extensions;
//using Control = System.Windows.Forms.Control;
using DataFormats = System.Windows.DataFormats;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace fast {
  public enum OkBoxColor {
    Green,
    OrangeRed
  }


  /// <summary>
  /// MsgBox.xaml 的交互逻辑
  /// </summary>
  public partial class OkBox : Window {

    public OkBox(string icon = null, OkBoxColor color = OkBoxColor.Green) {
      InitializeComponent();

      //为了不出现横向滚动条
      MsgText.MaxWidth = 200;

      Loaded += MLoaded;
      Loaded += LoseFocus;
      IsVisibleChanged += MsgBox_IsVisibleChanged;
      MouseLeftButtonDown += delegate {
        try {
          DragMove();
        } catch (Exception) {
        }
      };
      MsgText.Text = " " + (icon??IconFont.ok);
      MsgText.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty,
        color == OkBoxColor.OrangeRed ? "AccentBrush" : "ConsoleSuccessBrush");
    }

    private void MLoaded(object sender, RoutedEventArgs e) {
      Left = Screen.PrimaryScreen.WorkingArea.Width / App.screenScaleSys - Width - 10;
    }

    bool inited = false;

    private void MsgBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) {
      if (IsVisible) {
        if (!inited) {
          inited = true;
          Width = 200;
          Top = Screen.PrimaryScreen.WorkingArea.Height / App.screenScaleSys - 80;
        }
        App.mainWindow.lastMsgBosShowTime = DateTime.Now;
        LoseFocus(sender, null);
      } 
    }

    #region 焦点处理

    [DllImport("user32.dll")]
    public static extern int SetWindowLong(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern UInt32 GetWindowLong(IntPtr hWnd, int nIndex);

    private UInt32 defaultFocus;
    IntPtr HWND = IntPtr.Zero;
    int GWL_EXSTYLE = -20;

    private void LoseFocus(object sender, RoutedEventArgs e) {
      //以下代码不能放到构造函数里，否则窗体丙柄为0
      WindowInteropHelper wndHelper = new WindowInteropHelper(this);
      HWND = wndHelper.Handle;

      defaultFocus = GetWindowLong(HWND, GWL_EXSTYLE);

      SetWindowLong(HWND, GWL_EXSTYLE, (IntPtr)(0x8000000)); //让当前窗体不获取输入焦点
    }


    private void MsgBox_OnPreviewMouseDown(object sender, MouseButtonEventArgs e) {
      GetFocus();
    }

    private void MsgText_OnSelectionChanged(object sender, RoutedEventArgs e) {
      GetFocus();
    }


    Stopwatch watch = Stopwatch.StartNew();

    private void GetFocus() {
      var interval = watch.ElapsedMilliseconds;
      if (!IsFocused && interval > 500) {
        // 恢复焦点
        Runner.ThreadUI(this, () => {
          SetWindowLong(HWND, GWL_EXSTYLE, (IntPtr)(defaultFocus));
          Activate();
          Focus();
          Activate();
        });
      }
    }

    #endregion

  }
}
