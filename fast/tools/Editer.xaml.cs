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
using Cmd = fast.utils.Cmd;
using WindowApi = fast.utils.WindowApi;

namespace fast.tools {
  /// <summary>
  /// VsCode.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "编辑", NameTranslations = nameof(Editer.CommandNames), IsUseForTopWindow = true, OnlyForProcessName = "explorer")]
  public partial class Editer : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "편집",
      ["en"] = "Edit",
      ["zh-CN"] = "编辑",
      ["zh-TW"] = "編輯",
      ["es"] = "Editar",
      ["ja"] = "編集",
      ["de"] = "Bearbeiten",
      ["fr"] = "Modifier",
    };

    public Editer() {
      InitializeComponent();
      Loaded += GetPath_Loaded;
    }


    string oldText = "";
    private int clipboardRetries = 50;

    private void GetPath_Loaded(object sender, RoutedEventArgs e) {
      Hide();
      oldText = Clipboard.GetData(DataFormats.Text) as string;

      Cmd.RunCmd("echo clear|clip");

      InputKeys.Input("ctrl c");

      Runner.aThread = () => { ToClipboard(); };
    }


    private void ToClipboard() {
      Runner.ThreadUI(this, () => {
        MainWindow.LastClipTime = DateTime.MinValue;

        string path = "";

        if (Clipboard.ContainsData(DataFormats.FileDrop)) {
          var d = Clipboard.GetData(DataFormats.FileDrop) as string[];
          if (d != null) {
            path = d[0];
          }

          if (!string.IsNullOrEmpty(path)) {
            CodeEdit.Edit(path);
          }

          if (!string.IsNullOrEmpty(oldText)) {
            WindowApi.copy(oldText);
          }

          Close();
        } else {
          if (clipboardRetries-- == 0) {
            Close();
            if (!string.IsNullOrEmpty(oldText)) {
              WindowApi.copy(oldText);
            }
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
