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

    [Tool(Name = "运行 Cmd with Ruby", NameTranslations = nameof(CommandRuby.CommandNames), IsUseForTopWindow = true, OnlyForProcessName = "explorer")]
    public partial class CommandRuby : Window
    {
        internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "Ruby와 함께 Cmd 실행",
          ["en"] = "Run Cmd with Ruby",
          ["zh-CN"] = "运行 Cmd with Ruby",
          ["zh-TW"] = "執行 Cmd with Ruby",
          ["es"] = "Ejecutar Cmd con Ruby",
          ["ja"] = "Ruby で Cmd 実行",
          ["de"] = "Cmd mit Ruby ausführen",
          ["fr"] = "Exécuter Cmd avec Ruby",
        };

        public CommandRuby()
        {
            InitializeComponent();
            Loaded += mLoaded;
        }

        private async void mLoaded(object sender, RoutedEventArgs e)
        {
            Hide();

            var path = await App.GetExplorerPathAsync();


            if (!string.IsNullOrEmpty(path))
            {
                Runner.aThreadInPool = () =>
                {
                    Cmd.RunCmd("cd /d \"" + path + "\" && start \"ruby\" \"cmd /E:ON /K C:\\Ruby25-x64\\bin\\setrbvars.cmd\"");
                };
            }


            Close();
        }
    }
}
