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
using fast;
using fast.cmds;
using fast.utils;
using Cmd = fast.utils.Cmd;
using Path = System.IO.Path;

namespace fast.tools {
  /// <summary>
  /// Confuse.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "压缩 js css", NameTranslations = nameof(JsMin.CommandNames), IsUseForTopWindow = true, OnlyForProcessName = "explorer")]
  public partial class JsMin : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "js css 압축",
      ["en"] = "Minify js css",
      ["zh-CN"] = "压缩 js css",
      ["zh-TW"] = "壓縮 js css",
      ["es"] = "Comprimir js css",
      ["ja"] = "js css 圧縮",
      ["de"] = "js css komprimieren",
      ["fr"] = "Compresser js css",
    };

    private int clipboardRetries = 50;

    public JsMin() {
      InitializeComponent();
      Loaded += GetPath_Loaded;
    }

    private void GetPath_Loaded(object sender, RoutedEventArgs e) {
      Hide();

      InputKeys.Input("ctrl c");

      Runner.aThread = () => {
        Mix();
      };
    }



    private void Mix() {
      Runner.ThreadUI(this, () => {
        string path = "";

        if (Clipboard.ContainsData(DataFormats.FileDrop)) {

          var d = Clipboard.GetData(DataFormats.FileDrop) as string[];
          if (d != null) {
            path = d[0];
          }



          if (!string.IsNullOrEmpty(path)) {
            if (Path.GetExtension(path) == ".js") {
              var sourceJsName = path.Substring(path.LastIndexOf('\\') + 1);

              var minName = sourceJsName.Substring(0, sourceJsName.Length - 3) + ".min.js";
              var dir = path.Substring(0, path.LastIndexOf('\\') + 1);




              Cmd.RunCmd("cd /d \"" + dir + "\"" +
                         "&&uglifyjs " +
                         sourceJsName + " -m -o " + minName);


              //var sourceJsName = path.Substring(dir.LastIndexOf('\\') + 1);

              //var minName = sourceJsName.Substring(0, sourceJsName.Length - 3) + ".min.js";
              //var dir = path.Substring(0, dir.LastIndexOf('\\') + 1);


              //Cmd.RunCmd("cd /d \"" + dir + "\"&&" + App.binDirectory + "\\jsmin.exe <" + sourceJsName + " >" + minName);

            } else if (Path.GetExtension(path) == ".css") {
              var sourceJsName = path.Substring(path.LastIndexOf('\\') + 1);

              var minName = sourceJsName.Substring(0, sourceJsName.Length - 4) + ".min.css";
              var dir = path.Substring(0, path.LastIndexOf('\\') + 1);



              Cmd.RunCmd("cd /d \"" + dir + "\"" +
                         "&&java -jar " + App.binDirectory + "\\yuicompressor-2.4.8.jar " +
                         sourceJsName + " -o " + minName + " --charset utf-8");
            } else {
              Log.Error(I18n.TLong(new Dictionary<string, string> { ["ko"] = "선택한 파일은 JavaScript 또는 CSS 파일이 아닙니다.\n",
                ["en"] = "The selected file is not a JavaScript or CSS file.\n",
                ["zh-CN"] = "所选文件不是 JavaScript 或 CSS 文件\n",
                ["zh-TW"] = "選取的檔案不是 JavaScript 或 CSS 檔案\n",
                ["es"] = "El archivo seleccionado no es un archivo JavaScript ni CSS.\n",
                ["ja"] = "選択したファイルは JavaScript または CSS ファイルではありません。\n",
                ["de"] = "Die ausgewählte Datei ist keine JavaScript- oder CSS-Datei.\n",
                ["fr"] = "Le fichier sélectionné n’est ni un fichier JavaScript ni CSS.\n"
              }) + path);
            }
          } else {
            Log.Error(I18n.TLong(new Dictionary<string, string> { ["ko"] = "압축하지 못했습니다. 선택한 파일 경로를 읽을 수 없습니다.",
              ["en"] = "Minification failed: could not read the selected file path.",
              ["zh-CN"] = "压缩失败: 无法读取所选文件路径!",
              ["zh-TW"] = "壓縮失敗: 無法讀取所選檔案路徑!",
              ["es"] = "Error de minificación: no se pudo leer la ruta del archivo seleccionado.",
              ["ja"] = "圧縮に失敗しました: 選択したファイルのパスを読み取れませんでした。",
              ["de"] = "Minifizierung fehlgeschlagen: Der Pfad der ausgewählten Datei konnte nicht gelesen werden.",
              ["fr"] = "Échec de la minification : impossible de lire le chemin du fichier sélectionné."
            }));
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
            Mix();
          };
        }
      });
    }
  }
}
