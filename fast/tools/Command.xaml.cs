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
using fast.utils;
using Keyboard = fast.utils.Keyboard;

namespace fast.tools {
  [Tool(Name = "运行 Cmd .↑↑↑", NameTranslations = nameof(Command.CommandNames), IsUseForTopWindow = true, OnlyForProcessName = "explorer")]
  public partial class Command : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "Cmd 실행 .↑↑↑",
      ["en"] = "Run Cmd .↑↑↑",
      ["zh-CN"] = "运行 Cmd .↑↑↑",
      ["zh-TW"] = "執行 Cmd .↑↑↑",
      ["es"] = "Ejecutar Cmd .↑↑↑",
      ["ja"] = "Cmd 実行 .↑↑↑",
      ["de"] = "Cmd ausführen .↑↑↑",
      ["fr"] = "Exécuter Cmd .↑↑↑",
    };

    public Command() {
      InitializeComponent();
      Loaded += mLoaded;
    }

    private async void mLoaded(object sender, RoutedEventArgs e) {
      Hide();

      var path = await App.GetExplorerPathAsync();


      if (!string.IsNullOrEmpty(path)) {
        if (path.EndsWith(":")) {
          path += "\\";
        }


        Runner.aThread = () => {
          F.WinR();

            InputKeys.Input("'" + App.binDirectory + "\\start_.bat \"" + path + "\"'");
            InputKeys.Input("sleep 100");
            InputKeys.Input("return");
     
        };
      }


      Close();
    }
  }
}
