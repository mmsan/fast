using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using ServiceStack.Common.Extensions;
//using Control = System.Windows.Forms.Control;
using DataFormats = System.Windows.DataFormats;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace fast {
  /// <summary>
  /// MsgBox.xaml 的交互逻辑
  /// </summary>
  public partial class ClipThread : Window {


    public ClipThread() {
      InitializeComponent();

      Hide();

    }

  }
}