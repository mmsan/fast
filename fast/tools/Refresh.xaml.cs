using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using System.Xml;
using fast.cmds;
using fast.loader;
using Microsoft.Win32;

namespace fast.tools
{
    /// <summary>
    /// Refresh.xaml 的交互逻辑
    /// </summary>
    [Tool(Name = "刷新 refresh (F5)", NameTranslations = nameof(Refresh.CommandNames), IsUseForTopWindow = false)]
    public partial class Refresh : Window
    {
        internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "새로 고침 refresh (F5)",
          ["en"] = "Refresh refresh (F5)",
          ["zh-CN"] = "刷新 refresh (F5)",
          ["zh-TW"] = "重新整理 refresh (F5)",
          ["es"] = "Actualizar refresh (F5)",
          ["ja"] = "更新 refresh (F5)",
          ["de"] = "Aktualisieren refresh (F5)",
          ["fr"] = "Actualiser refresh (F5)",
        };

        public Refresh()
        {
            InitializeComponent();
            Loaded += mLoaded;
        }

        private void mLoaded(object sender, RoutedEventArgs e)
        {
            Hide();

         

            CmdBeanHandler.RequestRefreshCmds();

            Close();
        }
    }
}
