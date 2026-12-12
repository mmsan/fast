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
using WindowApi = fast.utils.WindowApi;

namespace fast.tools {

  [Tool(Name = "路径 选中 .↑↑↑", NameTranslations = nameof(GetPath.CommandNames), IsUseForTopWindow = true, OnlyForProcessName = "explorer")]
  public partial class GetPath : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "선택한 경로 .↑↑↑",
      ["en"] = "Path selected .↑↑↑",
      ["zh-CN"] = "路径 选中 .↑↑↑",
      ["zh-TW"] = "路徑 選取 .↑↑↑",
      ["es"] = "Ruta seleccionada .↑↑↑",
      ["ja"] = "パス 選択 .↑↑↑",
      ["de"] = "Pfad ausgewählt .↑↑↑",
      ["fr"] = "Chemin sélectionné .↑↑↑",
    };

    private int clipboardRetries = 50;

    public GetPath() {
      InitializeComponent();
      Loaded += GetPath_Loaded;
    }


    private void GetPath_Loaded(object sender, RoutedEventArgs e) {
      Hide();

      MainWindow.LastClipTime = DateTime.MinValue;
      InputKeys.Input("ctrl c");
      Runner.aThread = () => {
        ToClipboard();
      };
    }

    private void ToClipboard() {
      Runner.ThreadUI(this, () => {
        string path = "";

        if (Clipboard.ContainsData(DataFormats.FileDrop)) {

          var d = Clipboard.GetData(DataFormats.FileDrop) as string[];
          if (d != null) {
            path = d[0];
          }

          if (!string.IsNullOrEmpty(path)) {

            for (int i = 0; i < 100; i++) {
              try {
                MainWindow.LastClipTime = DateTime.MinValue;
                WindowApi.copy(path, true);

                break;
              } catch (Exception) {
              }
              Thread.Sleep(50);
            }
          }

          Close();
        } else {
          if (clipboardRetries-- == 0) {
            Close();
            Log.Error(I18n.TLong(new Dictionary<string, string> { ["ko"] = "선택한 폴더나 파일이 없습니다",
              ["en"] = "No directory or file selected", ["zh-CN"] = "未选中 目录 / 文件",
              ["zh-TW"] = "未選取目錄 / 檔案", ["es"] = "No se seleccionó ningún directorio ni archivo",
              ["ja"] = "フォルダーまたはファイルが選択されていません", ["de"] = "Kein Verzeichnis oder keine Datei ausgewählt",
              ["fr"] = "Aucun dossier ni fichier sélectionné"
            }));
            return;
          }
          Runner.aThread = () => {
            Thread.Sleep(100);
            ToClipboard();
          };
        }

      });
    }
  }
}
