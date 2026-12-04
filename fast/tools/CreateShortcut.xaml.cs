using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using fast.cmds;
using fast.loader;

namespace fast {
  /// <summary>
  /// CreateShortcut.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "创建 快捷",Tip = "当前程序的自动输入命令",IsUseForTopWindow = true)]
  public partial class CreateShortcut : Window {
    public CreateShortcut() {
      InitializeComponent();
      Loaded += CreateShortcut_Loaded;
    }

    private void CreateShortcut_Loaded(object sender, RoutedEventArgs e) {
      var destFileName = App.binDirectory + "\\shortcut\\" + App.LastWindowsProcessName + ".scs";
      if (!File.Exists(destFileName)) {
        var file = File.CreateText(destFileName);
        file.Close();
      } else {
        if (Shortcut.equalNames.ContainsKey(App.LastWindowsProcessName)) {
          destFileName = App.binDirectory + "\\shortcut\\" + Shortcut.equalNames[App.LastWindowsProcessName] + ".scs";
        }
      }
      CodeEdit.Edit(destFileName, (h, ee) => {
        Shortcut.processNames.Remove(App.LastWindowsProcessName);
      });

      Close();
    }
  }
}
