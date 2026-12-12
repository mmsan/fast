using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using fast.cmds;
using fast.utils;

namespace fast.tools {
  /// <summary>Opens the current day's FastGoTo log from the startup menu.</summary>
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
        var logTodayFile = Path.Combine(App.LogDirectory, $"{DateTime.Now:yyyy-MM-dd}.log");
        if (File.Exists(logTodayFile)) {
          if (!CodeEdit.TryOpenLog(logTodayFile))
            Process.Start(new ProcessStartInfo(logTodayFile) { UseShellExecute = true })?.Dispose();
        } else if (Directory.Exists(App.LogDirectory)) {
          Process.Start(new ProcessStartInfo(App.LogDirectory) { UseShellExecute = true })?.Dispose();
        }
      };
      Close();
    }
  }
}
