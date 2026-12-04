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

namespace fast.tools
{

    [Tool(Name = "运行 Node -cmder", NameTranslations = nameof(Cmder.CommandNames), IsUseForTopWindow = true, OnlyForProcessName = "explorer")]
    public partial class Cmder : Window
    {
        internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "Node -cmder 실행",
          ["en"] = "Run Node -cmder",
          ["zh-CN"] = "运行 Node -cmder",
          ["zh-TW"] = "執行 Node -cmder",
          ["es"] = "Ejecutar Node -cmder",
          ["ja"] = "Node 実行 -cmder",
          ["de"] = "Node ausführen -cmder",
          ["fr"] = "Exécuter Node -cmder",
        };

        public Cmder()
        {
            InitializeComponent();
            Loaded += mLoaded;
        }


        public static void Init()
        {
            
        }
        private async void mLoaded(object sender, RoutedEventArgs e)
        {
            Hide();

            var path = await App.GetExplorerPathAsync();

            if (!string.IsNullOrEmpty(path))
            {
                Cmd.RunCmd("start \"\" \"D:\\Program Files (x86)\\cmder\\Cmder.exe\" \"" + path+"\"");
            }




            Close();
        }
    }
}
