using System;
using System.Collections.Generic;
using System.Windows;
using fast.cmds;

namespace fast.tools {
  /// <summary>Preserves native manager/F1/pending entry discovery; the actual editor and all drafts live in Node.</summary>
  [Tool(Name = "Script configuration", IsUseForTopWindow = false)]
  public sealed class ScriptConfigurationWindow : Window {
    public ScriptConfigurationWindow() : this(null) { }
    internal ScriptConfigurationWindow(string file) {
      var sourceWindow = file == null ? ConfigurationRuntimeEffects.CommandEditorSourceWindow() : null;
      Width = 1; Height = 1; ShowInTaskbar = false; ShowActivated = false; WindowStyle = WindowStyle.None; Opacity = 0;
      Loaded += (_, __) => {
        // Close the compatibility launcher before beginning an asynchronous runtime request.
        Close(); System.Threading.Tasks.Task.Run(() => {
          if (!ConfigurationRuntimeEffects.Open(file, sourceWindow: sourceWindow))
            F.RunUIAsync(() => Log.Error(I18n.T("Configuration runtime is unavailable. Reconnect Node and retry."), isShow: true));
        });
      };
    }
    internal static void ReviewImported(string[] files) {
      // Merely opens pending review. No callback grants scripts or reuses the old native save implementation.
      System.Threading.Tasks.Task.Run(() => ConfigurationRuntimeEffects.Open());
    }
    internal static void ReviewInstalled(IEnumerable<ScriptInstallReceipt> installed) {
      var receipts = new List<ScriptInstallReceipt>(installed);
      System.Threading.Tasks.Task.Run(() => ScriptConfigurationService.ReviewInstalled(receipts));
    }
  }
}
