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
using Cmd = fast.utils.Cmd;

namespace fast.tools {

  [Tool(Name = "运行 Cmd (管理员)", NameTranslations = nameof(CommandAdmin.CommandNames), IsUseForTopWindow = true, OnlyForProcessName = "explorer")]
  public partial class CommandAdmin : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "Cmd 실행 (관리자)",
      ["en"] = "Run Cmd (administrator)",
      ["zh-CN"] = "运行 Cmd (管理员)",
      ["zh-TW"] = "執行 Cmd (管理員)",
      ["es"] = "Ejecutar Cmd (administrador)",
      ["ja"] = "Cmd 実行 (管理者)",
      ["de"] = "Cmd ausführen (Administrator)",
      ["fr"] = "Exécuter Cmd (administrateur)",
    };

    public CommandAdmin() {
      InitializeComponent();
      Loaded += mLoaded;
    }

    private async void mLoaded(object sender, RoutedEventArgs e) {
      Hide();

      var path = await App.GetExplorerPathAsync();


      if (!string.IsNullOrEmpty(path))
      {
          Cmd.RunCmd("cd /d \"" + path + "\" && start");

      }



      Close();
    }
  }
}
