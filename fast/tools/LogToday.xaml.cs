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
using fast.utils;
using Microsoft.Win32;

namespace fast.tools {
  /// <summary>
  /// Refresh.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "日志 Log", NameTranslations = nameof(LogToday.CommandNames), IsUseForTopWindow = false)]
  public partial class LogToday : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "로그 Log",
      ["en"] = "Logs Log",
      ["zh-CN"] = "日志 Log",
      ["zh-TW"] = "日誌 Log",
      ["es"] = "Registros Log",
      ["ja"] = "ログ Log",
      ["de"] = "Protokolle Log",
      ["fr"] = "Journaux Log",
    };

    public LogToday() {
      InitializeComponent();
      Loaded += Loaded_;
    }

    private void Loaded_(object sender, RoutedEventArgs e) {
      Hide();

      Runner.aThread = () => {
        var logTodayFile = System.IO.Path.Combine(App.LogDirectory, $"{DateTime.Now:yyyy-MM-dd}.log");
        F.WinRun("code " + logTodayFile);
      };
      Close();
    }
  }
}
