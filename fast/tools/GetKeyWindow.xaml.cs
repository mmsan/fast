using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using fast.cmds;
using fast.utils;
using WpfMath;
using WpfMath.Controls;
using WpfMath.Parsers;
using WpfMath.Rendering;
using XamlMath;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;

namespace fast.tools {
  /// <summary>
  ///  GetKeyWindow.xaml 的交互逻辑
  ///  </summary>
  [Tool(Name = "获取按键名 .键盘 .按键名 .键盘名")]
  public partial class GetKeyWindow : Window {
    DateTime openTime;
    bool isClosed = false;

    public GetKeyWindow() {
      InitializeComponent();
      Title = I18n.T("Get key name");
      KeyPrompt.Text = I18n.T("Press a key...");

      Loaded += GetKeyWindow_Loaded;

      openTime = DateTime.Now;
      Runner.aThread = () => {
        while (true) {
          if (isClosed) break;
          F.RunUI(() => {
            Activate();
            Focus();
            Activate();
          });

          Thread.Sleep(300);
        }
      };
    }

    private void GetKeyWindow_Loaded(object sender, RoutedEventArgs e) {
      F.toMidOfScreen(this);
    }



    private void GetKeyWindow_OnKeyUp(object sender, KeyEventArgs e) {
      if (DateTime.Now.Subtract(openTime).TotalMilliseconds < 2000) return;

      Hide();
      isClosed = true;

      Runner.ThreadPoolUI(this, () => {
        Thread.Sleep(100);

        InputKeys.Input(App.LastWindowHwnd, "\"" + e.Key + "\"");
        Close();
      });
    }


  }
}
