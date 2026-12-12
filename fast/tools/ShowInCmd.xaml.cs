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
  /// <summary>
  /// Guid.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "[显示|隐藏] InCmd 快速输入", NameTranslations = nameof(ShowInCmd.CommandNames))]
  public partial class ShowInCmd : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "InCmd 빠른 입력 [표시|숨기기]",
      ["en"] = "[Show|Hide] InCmd quick input",
      ["zh-CN"] = "[显示|隐藏] InCmd 快速输入",
      ["zh-TW"] = "[顯示|隱藏] InCmd 快速輸入",
      ["es"] = "[Mostrar|Ocultar] InCmd entrada rápida",
      ["ja"] = "[表示|非表示] InCmd クイック入力",
      ["de"] = "[Anzeigen|Ausblenden] InCmd Schnelleingabe",
      ["fr"] = "[Afficher|Masquer] InCmd saisie rapide",
    };

    public ShowInCmd() {
      InitializeComponent();
      Loaded += Guid_Loaded;
    }

    private void Guid_Loaded(object sender, RoutedEventArgs e) {
      DB.Set(Channels.IsShowInCmd, !Search.Default().isShowInCmd, TimeSpan.FromHours(24 - DateTime.Now.Hour));
      Search.Default().isShowInCmd = !Search.Default().isShowInCmd;

      Close();
    }
  }
}
