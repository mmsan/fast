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

namespace fast.tools
{

    [Tool(Name = "运行 git", NameTranslations = nameof(Git.CommandNames), IsUseForTopWindow = true, OnlyForProcessName = "explorer")]
    public partial class Git : Window
    {
        internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "git 실행",
          ["en"] = "Run git",
          ["zh-CN"] = "运行 git",
          ["zh-TW"] = "執行 git",
          ["es"] = "Ejecutar git",
          ["ja"] = "git 実行",
          ["de"] = "git ausführen",
          ["fr"] = "Exécuter git",
        };

        public Git()
        {
            InitializeComponent();
            Loaded += GetDirPath_Loaded;
        }

        private async void GetDirPath_Loaded(object sender, RoutedEventArgs e)
        {
            Hide();

            var path = await App.GetExplorerPathAsync();


            if (!string.IsNullOrEmpty(path))
            {
                Runner.aThread = () =>
                {
                    Cmd.RunCmd("cd /d \"" + path + "\" && \"C:\\Program Files\\Git\\git-bash.exe\"");
                };
            }




            Close();
        }
    }
}
