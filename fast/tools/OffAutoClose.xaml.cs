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
    [Tool(Name = "禁用|开启 自动关闭窗口", NameTranslations = nameof(OffAutoClose.CommandNames))]
    public partial class OffAutoClose : Window
    {
        internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "창 자동 닫기 비활성화|활성화",
          ["en"] = "Disable|Enable auto-close windows",
          ["zh-CN"] = "禁用|开启 自动关闭窗口",
          ["zh-TW"] = "停用|啟用 自動關閉視窗",
          ["es"] = "Desactivar|Activar cierre automático de ventanas",
          ["ja"] = "無効|有効 ウィンドウ自動閉鎖",
          ["de"] = "Deaktivieren|Aktivieren automatisches Fensterschließen",
          ["fr"] = "Désactiver|Activer fermeture automatique des fenêtres",
        };

        public OffAutoClose()
        {
            InitializeComponent();
            Loaded += Guid_Loaded;
        }

        private void Guid_Loaded(object sender, RoutedEventArgs e)
        {
            Hide();
            TaskThread.IsOffAutoClose = !TaskThread.IsOffAutoClose;
            Close();
        }
    }
}
