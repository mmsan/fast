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
using WindowApi = fast.utils.WindowApi;

namespace fast.tools {

  [Tool(Name = "路径 当前目录", NameTranslations = nameof(GetDirPath.CommandNames), IsUseForTopWindow = true, OnlyForProcessName = "explorer")]
  public partial class GetDirPath : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "현재 폴더 경로",
      ["en"] = "Path current directory",
      ["zh-CN"] = "路径 当前目录",
      ["zh-TW"] = "路徑 目前目錄",
      ["es"] = "Ruta directorio actual",
      ["ja"] = "パス 現在のディレクトリ",
      ["de"] = "Pfad aktuelles Verzeichnis",
      ["fr"] = "Chemin répertoire actuel",
    };

    public GetDirPath() {
      InitializeComponent();
      Loaded += GetDirPath_Loaded;
    }

    private async void GetDirPath_Loaded(object sender, RoutedEventArgs e) {
      Hide();

      var path = await App.GetExplorerPathAsync();





      if (!string.IsNullOrEmpty(path)) {
        Thread.Sleep(100);


        for (int i = 0; i < 1000; i++) {
          try {
            WindowApi.copy(path, true);
            break;
          } catch (Exception) {
          }
          Thread.Sleep(20);
        }

      }




      Close();
    }
  }
}
