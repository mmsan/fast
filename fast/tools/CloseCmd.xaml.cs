using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using fast.cmds;

namespace fast.tools {

  [Tool(Name = "关闭 所有 cmd 窗口", NameTranslations = nameof(CloseCmd.CommandNames))]
  public partial class CloseCmd : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "모든 cmd 창 닫기",
      ["en"] = "Close all cmd windows",
      ["zh-CN"] = "关闭 所有 cmd 窗口",
      ["zh-TW"] = "關閉 所有 cmd 視窗",
      ["es"] = "Cerrar todas las ventanas cmd",
      ["ja"] = "すべての cmd ウィンドウを閉じる",
      ["de"] = "Alle cmd Fenster schließen",
      ["fr"] = "Fermer toutes les fenêtres cmd",
    };

    public CloseCmd() {
      InitializeComponent();
      Loaded += mLoaded;
    }

    private void mLoaded(object sender, RoutedEventArgs e) {
      Hide();

      List<IntPtr> list = new List<IntPtr>();
      foreach (var hwnd in TaskThread.currentOpenWindows.Keys)
      {
        var keyValuePair = TaskThread.currentOpenWindows[hwnd];
        if (keyValuePair.Value== "cmd" || keyValuePair.Value== "WindowsTerminal")
        {
          list.Add(hwnd);
        }
      }

      foreach (var hwnd in list)
      {
          TaskThread.CloseWindow(hwnd);
      }

      Close();
    }
  }
}
