using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Cmd = fast.utils.Cmd;

namespace fast
{
    /// <summary>
    /// CopyText.xaml 的交互逻辑
    /// </summary>
    public partial class CopyText : Window
    {
        public CopyText()
        {
            InitializeComponent();
            Loaded += CopyText_Loaded;

        }

        private void CopyText_Loaded(object sender, RoutedEventArgs e)
        {
            Text.Focus();
            Text.Select(0, 2);
            Cmd.RunCmd("a ctrl c");
            Cmd.RunCmd("a ctrl v");
            Cmd.RunCmd("a ctrl v");

        }

    }
}
