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

namespace fast.tools
{
    /// <summary>
    /// Guid.xaml 的交互逻辑
    /// </summary>
    [Tool(Name = "GUID UUID")]
    public partial class Guid : Window
    {
        public Guid()
        {
            InitializeComponent();
            Loaded += Guid_Loaded;
        }

        private void Guid_Loaded(object sender, RoutedEventArgs e)
        {

            var id = System.Guid.NewGuid().ToString("N");
            Hide();
            Thread.Sleep(300);
            InputKeys.Input(App.LastWindowHwnd, "\"" + id + "\"");
            Close();
        }
    }
}
