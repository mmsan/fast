using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Xml;
using fast.cmds;
using Microsoft.Win32;

namespace fast.tools {
  /// <summary>
  /// Refresh.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "restart 重启", NameTranslations = nameof(Restart.CommandNames), IsUseForTopWindow = false)]
  public partial class Restart : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "restart 다시 시작",
      ["en"] = "restart Restart",
      ["zh-CN"] = "restart 重启",
      ["zh-TW"] = "restart 重啟",
      ["es"] = "restart Reiniciar",
      ["ja"] = "restart 再起動",
      ["de"] = "restart Neustart",
      ["fr"] = "restart Redémarrer",
    };

    public Restart() {
      InitializeComponent();
      Loaded += mLoaded;
    }

    private void mLoaded(object sender, RoutedEventArgs e) {
      Hide();
      F.Restart(showMain: true);
      Close();
    }

   
  }
}
