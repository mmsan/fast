using System;
using System.Collections.Generic;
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

namespace fast.tools
{
    /// <summary>
    /// GetTopTitle.xaml 的交互逻辑
    /// </summary>
    [Tool(Name = "排除 自动关闭", NameTranslations = nameof(TopWindowWillNotAutoClose.CommandNames), IsUseForTopWindow = true)]
    public partial class TopWindowWillNotAutoClose : Window
    {
        internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "자동 닫기 제외",
          ["en"] = "Exclude auto-close",
          ["zh-CN"] = "排除 自动关闭",
          ["zh-TW"] = "排除 自動關閉",
          ["es"] = "Excluir cierre automático",
          ["ja"] = "除外 自動閉鎖",
          ["de"] = "Automatisches Schließen ausschließen",
          ["fr"] = "Exclure fermeture automatique",
        };

        public TopWindowWillNotAutoClose()
        {
            InitializeComponent();
            Loaded += AfterLoaded;
        }

        private void AfterLoaded(object sender, RoutedEventArgs e)
        {
            Hide();

            TaskThread.notAutoCloseWindows.Add(App.LastWindowHwnd);


            Close();
        }
    }
}
