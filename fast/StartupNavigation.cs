using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls.Primitives;
using fast.loader;
using fast.tools;
using FastBroker;
using FastContracts;

namespace fast {
  /// <summary>Displays startup links and the built-in help directory in the existing result panel.</summary>
  internal static class StartupNavigation {
    internal const string Prefix = MarkdownDocumentWriter.NavigationLinkPrefix;
    private const string StartupTag = "startup-navigation-bg";
    private const string SubscribeTarget = "subscribe";
    private static bool showSubscriptionOffer;
    private static int startupLicenseCheckRunning;
    private static readonly Type[] Tools = {
      typeof(EditSetting), typeof(ScriptConfigurationWindow), typeof(States), typeof(LogToday),
      typeof(HelpFastKeys), typeof(HelpHotkey), typeof(HelpShortcut), typeof(HelpInputScript),
      typeof(HelpInput), typeof(HelpCmd), typeof(HelpArg), typeof(HelpCode), typeof(HelpCopy),
      typeof(HelpAChar), typeof(HelpNeed)
    };

    /// <summary>Queues the compact navigation without opening or activating the main window.</summary>
    internal static void ShowStartup() {
      _ = LoadStartupAsync();
    }

    /// <summary>Checks local access and reconciles a signed-in Google account before choosing the link label.</summary>
    private static async Task LoadStartupAsync() {
      if (Interlocked.Exchange(ref startupLicenseCheckRunning, 1) != 0) return;
      bool offer;
      try {
        var access = await Task.Run(() => LicenseRuntime.Perform(LicenseSessionOperation.Inspect)).ConfigureAwait(false);
        if (AppUpdates.DiagnosticTimingEnabled)
          Log.log.Info("[license-recovery] startup status=" + access?.Status);
        if (access?.Status == LicenseAccessStatus.LoginRequired) {
          using (var timeout = new CancellationTokenSource(LicenseRuntime.GoogleRecoveryTimeout)) {
            try {
              var reconciled = await LicenseRuntime.ReconcileCurrentGoogleAuthorizationAsync(timeout.Token).ConfigureAwait(false);
              if (LicenseRuntime.ResolveRestrictionStatus(access.Status, reconciled) != access.Status) access = reconciled;
            } catch (OperationCanceledException) { }
            catch { }
          }
        }
        offer = ShouldOfferSubscription(access);
      } catch (Exception error) {
        LicenseRuntime.TraceLicenseRecovery("startup failed=" + error.GetType().Name);
        offer = true;
      }
      finally { Interlocked.Exchange(ref startupLicenseCheckRunning, 0); }
      LicenseRuntime.StartGoogleSubscriptionCacheRefresh();
      F.RunUIAsync(() => PublishStartup(offer));
    }

    /// <summary>Updates an existing startup card after a local license check or a committed subscription.</summary>
    internal static void UpdateSubscriptionOffer(LicenseSessionResponse subscription) {
      var offer = ShouldOfferSubscription(subscription);
      F.RunUIAsync(() => {
        if (offer == showSubscriptionOffer || App.mainWindow?.InfoPanel.Children.OfType<TextBoxBase>()
            .Any(box => Equals(box.Tag, StartupTag)) != true) return;
        PublishStartup(offer);
      });
    }

    /// <summary>Selects the purchase label when there is no current paid access or unexpired verified grant.</summary>
    private static bool ShouldOfferSubscription(LicenseSessionResponse subscription) {
      if (subscription == null || subscription.Status == LicenseAccessStatus.SubscriptionGrace) return true;
      if (subscription.Status == LicenseAccessStatus.Paid) return false;
      return !subscription.HasAuthorization || subscription.SubscriptionExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    /// <summary>Replaces the startup card in place when its subscription link changes.</summary>
    private static void PublishStartup(bool offer) {
      showSubscriptionOffer = offer;
      Log.Info(StartupLinks(offer), StartupTag, "");
    }

    /// <summary>Places the subscription link in the right column directly beneath logs.</summary>
    private static string StartupLinks(bool offer) {
      string CardLink(string target, string label) => Link(target, label, MarkdownDocumentWriter.StartupCardLinkPrefix);
      return TwoColumns(new[] {
        CardLink(nameof(EditSetting), IconFont.gear + " " + I18n.T("设置")),
        CardLink(nameof(ScriptConfigurationWindow), IconFont.code + " " + I18n.T("脚本配置")) + " //F1//",
        CardLink("help", IconFont.questionMark + " " + I18n.T("使用帮助")),
        CardLink(nameof(States), IconFont.gauge + " " + I18n.T("运行状态")) + " //F12//",
        CardLink(nameof(LogToday), IconFont.text + " " + I18n.T("查看日志")),
        CardLink(SubscribeTarget, IconFont.crown + " " + (offer ? I18n.T("开通订阅") : I18n.T("查看订阅")))
      });
    }

    /// <summary>Creates a link whose target is independent of translated names and search aliases.</summary>
    private static string Link(string target, string label, string prefix = Prefix) {
      return $"[{label}]({prefix}{target})";
    }

    /// <summary>Fills each column top to bottom using borderless Markdown without a header separator.</summary>
    private static string TwoColumns(string[] links) {
      var text = new StringBuilder();
      var rows = (links.Length + 1) / 2;
      for (var i = 0; i < rows; i++) {
        text.Append("| ").Append(links[i]).Append(" | ")
          .Append(i + rows < links.Length ? links[i + rows] : "! !").Append(" |\n");
      }
      return text.ToString();
    }

    /// <summary>Adds the help directory above earlier results, keeping the startup navigation available.</summary>
    private static void ShowHelp() {
      var links = new[] {
        Link(nameof(HelpFastKeys), I18n.T("快捷键说明")),
        Link(nameof(HelpHotkey), I18n.T("创建热键")),
        Link(nameof(HelpShortcut), I18n.T("快捷输入")),
        Link(nameof(HelpInputScript), I18n.T("自动按键脚本")),
        Link(nameof(HelpInput), I18n.T("命令与输入用法")),
        Link(nameof(HelpCmd), I18n.T("命令命名")),
        Link(nameof(HelpArg), I18n.T("命令参数")),
        Link(nameof(HelpCode), I18n.T("代码块")),
        Link(nameof(HelpCopy), I18n.T("复制与代码整理")),
        Link(nameof(HelpAChar), I18n.T("单字母命令")),
        Link(nameof(HelpNeed), I18n.T("环境配置"))
      };
      Log.Info(TwoColumns(links), "startup-help", IconFont.questionMark + " " + I18n.T("使用帮助"), true);
    }

    /// <summary>Handles only the fixed navigation targets; executable tools retain normal command authorization.</summary>
    internal static bool TryOpen(string target) {
      if (!target.StartsWith(Prefix, StringComparison.Ordinal)) return false;
      var prefix = target.StartsWith(MarkdownDocumentWriter.StartupCardLinkPrefix, StringComparison.Ordinal)
        ? MarkdownDocumentWriter.StartupCardLinkPrefix : Prefix;
      var name = target.Substring(prefix.Length);
      if (name == SubscribeTarget) {
        App.mainWindow.Hide(restorePreviousWindow: false);
        Notify.OpenSubscription();
        return true;
      }
      if (name == "help") {
        ShowHelp();
        return true;
      }
      var type = Tools.FirstOrDefault(item => item.Name == name);
      var command = type == null ? null : Tool.mCmds.FirstOrDefault(item => !item.isInvalid && item.Executor == type.Name);
      if (command == null) {
        Log.Error(I18n.T("此入口暂不可用, 请稍后重试."), isShow: true);
        return true;
      }
      if (name.StartsWith("Help", StringComparison.Ordinal)) {
        Log.Info(command.Tips.TrimStart('\r', '\n'), "startup-help-content", IconFont.questionMark + " " + command.NameSimple, true);
      } else if (type == typeof(States)) {
        States.ShowStatus();
      } else {
        App.mainWindow.Hide(restorePreviousWindow: false);
        command.Arguments = "";
        command.IsRunFromClick = true;
        command.Run(() => command.IsRunFromClick = false);
      }
      return true;
    }
  }
}
