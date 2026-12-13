using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
using System.Windows.Threading;
using fast.utils;
using ServiceStack.Common.Extensions;
//using Control = System.Windows.Forms.Control;
using DataFormats = System.Windows.DataFormats;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace fast {
  /// <summary>
  /// MsgBox.xaml 的交互逻辑
  /// </summary>
  public partial class StateBox : Window {
    private readonly DispatcherTimer topmostTimer;

    public StateBox() {
      InitializeComponent();

      topmostTimer = new DispatcherTimer {
        Interval = TimeSpan.FromMilliseconds(100)
      };
      topmostTimer.Tick += (_, __) => KeepTopmost();

      //为了不出现横向滚动条
      MsgText.MaxWidth = 200;

      Width = 224;

      Loaded += MLoaded;
      Loaded += LoseFocus;
      LoseFocus(null, null);
    }

    /// <summary>Shows usage help only for the active Shift+F24 selection indicator.</summary>
    private void SelectionToolTipOpening(object sender, ToolTipEventArgs e) {
      if (MsgText.Text != IconFont.shipWheel || !GlobalHook.isFromShiftF13lastUDLR ||
          GlobalHook.lastUDLRTime == DateTime.MinValue) {
        e.Handled = true;
        return;
      }

      SelectionTipTitle.Text = I18n.T("Continuous word and line selection (Shift+F24)");
      SelectionTipBody.Text = I18n.T("Continuous selection keys and exit");
    }

    bool inited = false;

    private void MLoaded(object sender, RoutedEventArgs e) {
      if (IsVisible) {
        if (!inited) {
          Left = Screen.PrimaryScreen.WorkingArea.Width / App.screenScaleSys - Width - 10;
          Top = Screen.PrimaryScreen.WorkingArea.Height / App.screenScaleSys - 80;
        }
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


    Stopwatch watch = Stopwatch.StartNew();

    #endregion

    private void StateBox_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) {
      if (Visibility == Visibility.Visible) {
        KeepTopmost();
        topmostTimer.Start();
      } else {
        topmostTimer.Stop();
      }
    }

    private void KeepTopmost() {
      if (Visibility != Visibility.Visible) {
        topmostTimer.Stop();
        return;
      }

      Topmost = false;
      Topmost = true;
    }
  }
}
