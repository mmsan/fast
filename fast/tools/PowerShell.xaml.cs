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

    [Tool(Name = "运行 PowerShell", NameTranslations = nameof(PowerShell.CommandNames), IsUseForTopWindow = true, OnlyForProcessName = "explorer")]
    public partial class PowerShell : Window
    {
        internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "PowerShell 실행",
          ["en"] = "Run PowerShell",
          ["zh-CN"] = "运行 PowerShell",
          ["zh-TW"] = "執行 PowerShell",
          ["es"] = "Ejecutar PowerShell",
          ["ja"] = "PowerShell 実行",
          ["de"] = "PowerShell ausführen",
          ["fr"] = "Exécuter PowerShell",
        };

        public PowerShell()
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
                Cmd.RunCmd("cd /d \"" + path + "\" && start powershell");
            }



            Close();
        }
    }
}
