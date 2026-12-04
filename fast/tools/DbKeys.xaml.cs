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
using JiebaNet.Segmenter.Common;
using ServiceStack.Common;

namespace fast.tools {

  [Tool(Name = "查询 DB key", NameTranslations = nameof(DbKeys.CommandNames), canArgs = true)]
  public partial class DbKeys : Window, IArgs {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "DB 키 검색",
      ["en"] = "Query DB key",
      ["zh-CN"] = "查询 DB key",
      ["zh-TW"] = "查詢 DB key",
      ["es"] = "Consultar clave DB",
      ["ja"] = "DB キーを検索",
      ["de"] = "DB Schlüssel abfragen",
      ["fr"] = "Rechercher une clé DB",
    };

    public DbKeys() {
      InitializeComponent();
      Loaded += MLoaded;
    }

    private void MLoaded(object sender, RoutedEventArgs e) {
      if (IsVisible) {
        Hide();

        List<string> keys;
        if (App.mainWindow.Arguments.IsNotEmpty()) {
          keys = DB.SearchKeys("*" + App.mainWindow.Arguments + "*");
        } else {
          keys = DB.SearchKeys("*");
        }
        var msg = "";
        var n = 1;
        foreach (var key in keys) {
          msg += n++ + "\t" + key + "\n";
        }


        F.Show($"{IconFont.fastLogo} {I18n.TLong(new Dictionary<string, string> { ["ko"] = "DB 키 검색",
          ["en"] = "Search DB keys", ["zh-CN"] = "查询 DB key", ["zh-TW"] = "查詢 DB key",
          ["es"] = "Buscar claves de DB", ["ja"] = "DB キーを検索", ["de"] = "DB-Schlüssel suchen",
          ["fr"] = "Rechercher les clés DB"
        })}", msg);
      }

      Close();
    }

    public void SetArgs(string[] args) {
      Hide();

      // try {
      //   var keys = DB.SearchKeys("*" + args[0] + "*");
      //   var msg = "";
      //
      //   foreach (var key in keys) {
      //     msg += key + "\n";
      //   }
      //
      //
      //   App.mainWindow.ResultHandler(new ResultBean() {
      //     Info = msg + " → 已复制到剪切板",
      //     IsLaterDisplay = false
      //   });
      //
      // } catch (Exception e) {
      //   Log.Error("笔记保存失败:" + e.StackTrace);
      // }

    }
  }
}
