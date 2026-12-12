using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using fast.cmds;
using fast.utils;
using JiebaNet.Segmenter.Common;
using ServiceStack.Common;
using static Google.Protobuf.WellKnownTypes.Field.Types;
using WindowApi = fast.utils.WindowApi;

namespace fast.tools {
  [Tool(Name = "收藏 选中 .↑↑↑", NameTranslations = nameof(LinkFocus.CommandNames), IsUseForTopWindow = true, OnlyForProcessName = "explorer")]
  public partial class LinkFocus : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "선택 항목 북마크 .↑↑↑",
      ["en"] = "Bookmark selected .↑↑↑",
      ["zh-CN"] = "收藏 选中 .↑↑↑",
      ["zh-TW"] = "收藏 選取 .↑↑↑",
      ["es"] = "Marcador seleccionado .↑↑↑",
      ["ja"] = "ブックマーク 選択 .↑↑↑",
      ["de"] = "Lesezeichen ausgewählt .↑↑↑",
      ["fr"] = "Favori sélectionné .↑↑↑",
    };


    String clipBackup = "";

    public LinkFocus() {
      Loaded += MLoaded;
    }

    private void MLoaded(object sender, RoutedEventArgs e) {
      Hide();

      // 备份 剪切板
      clipBackup = Clipboard.GetText();                        

      Runner.aThread = () => {
        ToClipboard();
      };


    }

    short maxCount = 5;

    private void ToClipboard() {
      if (maxCount-- < 0) {
        F.RunUI(() => { Close(); });
        Log.Error(I18n.TLong(new Dictionary<string, string> { ["ko"] = "선택한 폴더나 파일이 없습니다",
          ["en"] = "No directory or file selected", ["zh-CN"] = "未选中 目录 / 文件",
          ["zh-TW"] = "未選取目錄 / 檔案", ["es"] = "No se seleccionó ningún directorio ni archivo",
          ["ja"] = "フォルダーまたはファイルが選択されていません", ["de"] = "Kein Verzeichnis oder keine Datei ausgewählt",
          ["fr"] = "Aucun dossier ni fichier sélectionné"
        }));
        return;
      }

      MainWindow.LastClipTime = DateTime.MinValue;
    
      Runner.ThreadUI(this, () => {
        string paths = "";
        App.mainWindow.ctrlC(true);

        if (Clipboard.ContainsData(DataFormats.FileDrop)) {

          var d = Clipboard.GetData(DataFormats.FileDrop) as string[];

          // 快捷方式 → 原路径
          var d_ = d.Select((s) => {
            if (s.EndsWith(".lnk")) {
              using (var sr = new StreamReader(s, Encoding.Default)) {
                string line;
                while ((line = sr.ReadLine()) != null) {

                  var regexp = new Regex(".:\\\\[^:\\*\\?><\"]+\\.[\\w]+");
                  var ms = regexp.Match(line).Value;

                  if (File.Exists(ms)) {
                    return ms;
                  }
                }
              }
            }
            return s;
          });


          paths = d_.Join("\n");


          if (!string.IsNullOrEmpty(d[0])) {

            var t = d[0].Substring(d[0].LastIndexOf("\\") + 1);

            t = Regex.Replace(t, @"\.lnk$", "");

            new LinkEditer(t, paths).Show();

            // 还原 剪切板
            if (!clipBackup.IsNullOrEmpty())
              Dispatcher.Invoke(() => {
                MainWindow.LastClipTime = DateTime.MinValue;
                WindowApi.copy(clipBackup);
                Clipboard.GetText();
              });
          }

          Close();
        } else {
          Runner.aThread = () => {
            Thread.Sleep(100);
            ToClipboard();
          };
        }

      });
    }





    public void SetArgs(string[] args) {
      Hide();

      try {
        var key = "args[0]";

        var value = args[1];
        DbNote.Set(key, value);
      } catch (Exception e) {
        Log.Error(I18n.TLong(new Dictionary<string, string> { ["ko"] = "노트 저장 실패: ",
          ["en"] = "Failed to save note: ", ["zh-CN"] = "笔记保存失败:",
          ["zh-TW"] = "筆記儲存失敗:", ["es"] = "Error al guardar la nota: ",
          ["ja"] = "ノートの保存に失敗しました: ", ["de"] = "Notiz konnte nicht gespeichert werden: ",
          ["fr"] = "Impossible d’enregistrer la note : "
        }) + e.StackTrace);
      }
    }
  }
}

