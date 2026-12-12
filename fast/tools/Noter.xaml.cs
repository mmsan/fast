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
  [Tool(Name = "记录 笔记", Tips = @"
分组笔记: 标题以`.xx`开头 ➞ 自动生成 `xx ☷` 分组目录
")]
  public partial class Noter : Window, IArgs {
    public Noter() {
      InitializeComponent();
      Loaded += MLoaded;
    }

    private void MLoaded(object sender, RoutedEventArgs e) {
      // 可见不是通过SetArgs执行
      if (IsVisible) {
        Hide();
        new NoteEditer().Show();
      }

      Close();
    }


    public void SetArgs(string[] args) {
      Hide();

      try {
        var key = "args[0]";

        var value = args[1];
        DB.Set(key, value);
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
