using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using Emgu.CV;
using Emgu.CV.CvEnum;
using Emgu.CV.Ocl;
using Emgu.CV.Reg;
using fast.cmds;
using fast.utils;
using FastContracts;
using ServiceStack.Text;
using Point = System.Drawing.Point;
using ResultBean = fast.utils.ResultBean;
using Size = System.Drawing.Size;
using WindowApi = fast.utils.WindowApi;

namespace fast.tools {
  /// <summary>
  /// GetMousePoint.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "fast 状态", Tips = @"状态 [//F12//](快捷键)")]
  public partial class States : Window {

    public States() {
      InitializeComponent();

      Closed += _Closed;
      Loaded += _Load;
    }
    

    private void _Closed(object sender, EventArgs e) {
    }


    private void _Load(object sender, EventArgs e) {
      ShowStatus(Close);
    }

    private static readonly I18nText CommandsLabel = new I18nText("Loaded commands", "命令加载统计", "命令載入統計", "Comandos cargados", "コマンド読込件数", "Geladene Befehle", "Commandes chargées", "로드된 명령");

    /// <summary>Displays fixed local diagnostics without executing a command or charging the free meter.</summary>
    internal static void ShowStatus(Action completed = null, WindowHelper.InputMethodDiagnostics inputMethod = null) {
      var overview = "|" + I18n.T("版本: ") + AppUpdates.StatusVersion(MainWindow.version) + "|\n|---|\n";
      overview += "|" + string.Format(I18n.T("距上次休息: {0} 分钟"),
        (TaskThread.restStopwatch.ElapsedMilliseconds + TaskThread.pastBeforeRestart) / 1000 / 60) + "|\n";
      overview += "|" + TaskThread.StatusUsageDuration() + "|\n";
      var cachedHotkeys = MainWindow.CachedHotkeyDisabledForStatus;
      var overviewBeforeHotkeys = overview;
      var overviewAfterHotkeys = WindowHelper.IsAdministrator()
        ? "|" + I18n.T("当前以**管理员权限**运行") + "|\n" : "";
      overview += HotkeyOverview(cachedHotkeys) + overviewAfterHotkeys;
      var commands = TaskThread.StatusCmdsInfos(out var total);
      var commandInfo = "\n### " + CommandsLabel + " //" + TaskThread.StatusCmdsTotal(total) + "//\n\n" + string.Join("\n", commands);

      F.RunUI(() => App.mainWindow.BeginFastStatus(overview, commandInfo, "",
        StatusChecking.ToString(), "\n" + ServicesChecking + "\n", LicenseUnavailable.ToString(),
        "\n" + ServicesUnavailable + "\n", IconFont.fastLogo + " " + I18n.T("fast 状态"), completed,
        request => {
          if (!cachedHotkeys.HasValue)
            request.StartOverview(() => overviewBeforeHotkeys + HotkeyOverview(MainWindow.ReadHotkeyDisabledForStatus()) + overviewAfterHotkeys,
              overviewBeforeHotkeys + "|" + HotkeysUnavailable + "|\n" + overviewAfterHotkeys);
          request.StartChecks(LicenseUsageInfo, () => {
          // Keep diagnostics paired with this one authenticated RPC response.
          var editors = JsGrpcClient.TryEditorServiceStatus(out var rpcDiagnostics);
          return ServiceEndpoints.Describe(rpcDiagnostics) + ServiceEndpoints.DescribeEditors(editors);
          });
        }));
    }

    private static string HotkeyOverview(bool? disabled) => disabled.HasValue
      ? (disabled.Value ? "|" + I18n.T("热键 : **关闭**") + "|\n" : "")
      : "|" + HotkeysChecking + "|\n";

    private static readonly I18nText HotkeysChecking = new I18nText("Reading hotkey status…", "正在读取热键状态…", "正在讀取快速鍵狀態…", "Consultando el estado de los atajos…", "ホットキーの状態を取得中…", "Hotkey-Status wird gelesen…", "Lecture de l’état des raccourcis…", "단축키 상태 확인 중…");
    private static readonly I18nText HotkeysUnavailable = new I18nText("Hotkey status unavailable", "热键状态暂时不可用", "快速鍵狀態暫時不可用", "Estado de los atajos no disponible", "ホットキーの状態を取得できません", "Hotkey-Status nicht verfügbar", "État des raccourcis indisponible", "단축키 상태를 확인할 수 없습니다");

    private static readonly I18nText StatusChecking = new I18nText("Checking subscription and usage…", "正在读取订阅与用量…", "正在讀取訂閱與用量…", "Consultando suscripción y uso…", "契約と使用量を確認中…", "Abonnement und Nutzung werden geprüft…", "Vérification de l’abonnement et de l’utilisation…", "구독 및 사용량 확인 중…");
    private static readonly I18nText LicenseUnavailable = new I18nText("Subscription and usage status unavailable", "订阅与用量状态暂时不可用", "訂閱與用量狀態暫時無法取得", "Estado de suscripción y uso no disponible", "契約と使用量の状態を取得できません", "Abonnement- und Nutzungsstatus nicht verfügbar", "État de l’abonnement et de l’utilisation indisponible", "구독 및 사용량 상태를 확인할 수 없습니다");
    private static readonly I18nText ServicesChecking = new I18nText("Checking service ports, RPC and IDE bridges…", "正在读取服务端口、RPC 与 IDE 插件状态…", "正在讀取服務連接埠、RPC 與 IDE 外掛程式狀態…", "Consultando puertos, RPC y puentes IDE…", "ポート・RPC・IDE プラグインを確認中…", "Ports, RPC und IDE-Erweiterungen werden geprüft…", "Vérification des ports, RPC et extensions IDE…", "서비스 포트, RPC 및 IDE 브리지 확인 중…");
    private static readonly I18nText ServicesUnavailable = new I18nText("Service diagnostics unavailable", "服务诊断暂时不可用", "服務診斷暫時不可用", "Diagnóstico de servicios no disponible", "サービス診断を取得できません", "Dienstdiagnose nicht verfügbar", "Diagnostic des services indisponible", "서비스 진단을 사용할 수 없습니다");

    private static readonly I18nText Subscribed = new I18nText("Subscribed", "已订阅", "已訂閱", "Suscrito", "契約中", "Abonniert", "Abonné", "구독 중");
    private static readonly I18nText SubscriptionExpired = new I18nText("Subscription expired; grace access", "订阅已到期，宽限期内可用", "訂閱已到期，寬限期內可用", "Suscripción vencida; acceso de gracia", "契約期限切れ・猶予期間中", "Abgelaufen; Kulanzzugang", "Abonnement expiré ; accès temporaire", "구독 만료됨. 유예 기간 동안 이용 가능");
    private static readonly I18nText TemporaryAuthorization = new I18nText("Authorization temporarily unavailable; temporary access", "授权暂时无法确认，临时访问有效", "授權暫時無法確認，臨時存取有效", "Autorización no disponible; acceso temporal", "認証を確認できません・一時アクセス中", "Autorisierung nicht verfügbar; vorläufiger Zugang", "Autorisation indisponible ; accès temporaire", "인증을 일시적으로 확인할 수 없음. 임시 이용 가능");
    private static readonly I18nText LoginNeeded = new I18nText("Authorization unavailable; log in again", "授权不可用，请重新登录", "授權不可用，請重新登入", "Autorización no disponible; vuelva a iniciar sesión", "認証が無効です・再ログインしてください", "Autorisierung ungültig; erneut anmelden", "Autorisation indisponible ; reconnectez-vous", "인증을 사용할 수 없습니다. 다시 로그인하세요");
    private static readonly I18nText OnlineNeeded = new I18nText("Connect to verify authorization", "请联网验证授权", "請連網驗證授權", "Conéctese para verificar la autorización", "オンラインで認証してください", "Autorisierung online prüfen", "Connectez-vous pour vérifier l’autorisation", "인증을 확인하려면 인터넷에 연결하세요");
    private static readonly I18nText MeterUnverified = new I18nText("Could not authenticate the stored usage", "未能验证已保存的用量", "未能驗證已儲存的用量", "No se pudo autenticar el uso guardado", "保存された使用量を検証できません", "Gespeicherte Nutzung konnte nicht verifiziert werden", "Impossible de vérifier l’utilisation enregistrée", "저장된 사용량을 검증할 수 없습니다");
    private static readonly I18nText RestartToVerifyUsage = new I18nText("Restart and verify again", "重启并重新验证", "重新啟動並驗證", "Reiniciar y verificar de nuevo", "再起動して再確認", "Neu starten und erneut prüfen", "Redémarrer et revérifier", "다시 시작하고 재확인");

    /// <summary>Shows subscription or authorization status, and shows usage only for free access.</summary>
    internal static string LicenseStatusInfo(LicenseSessionResponse usage, LicenseUsageInspectionResponse meter) {
      var googleExpiry = usage?.RegisteredRegion == LicenseRegion.Global &&
        (usage.Status == LicenseAccessStatus.Paid || usage.Status == LicenseAccessStatus.SubscriptionGrace ||
         usage.Status == LicenseAccessStatus.NetworkGrace)
          ? LicenseRuntime.ReadCachedGoogleSubscriptionDisplayExpiry() : null;
      var subscription = SubscriptionInfo(usage, googleExpiry);
      if (subscription != null) return subscription;

      var isFree = usage?.Status == LicenseAccessStatus.Free || usage?.Status == LicenseAccessStatus.FreeLimitReached;
      if (meter == null || !meter.Authenticated) {
        var message = meter != null ? MeterUnverified.ToString() :
          isFree ? I18n.T("当前免费用量: 无法读取") : LicenseUnavailable.ToString();
        return message + " · [" + RestartToVerifyUsage + "](" + MainWindow.FastStatusUsageRecoveryLink + ")";
      }
      // An authenticated meter can still identify anonymous usage when transport is unreadable.
      if (!isFree && (usage != null || meter.HasAccountHistory)) return LicenseUnavailable.ToString();

      var used = (meter.ActiveTenths + 9) / 10;
      var limit = LicenseSessionResponse.UsageLimitTenths / 10;
      return string.Format(I18n.T("当前免费用量(滚动两小时): **{0} / {1}** 次, 剩余 {2} 次"),
        used, limit, Math.Max(0, limit - used));
    }

    /// <summary>Formats Core-assessed access and selects the expiration displayed for its provider.</summary>
    private static string SubscriptionInfo(LicenseSessionResponse usage, long? cachedGoogleExpiry) {
      if (usage == null) return null;
      string status;
      switch (usage.Status) {
        case LicenseAccessStatus.Paid: status = Subscribed.ToString(); break;
        case LicenseAccessStatus.SubscriptionGrace: status = SubscriptionExpired.ToString(); break;
        case LicenseAccessStatus.NetworkGrace: status = TemporaryAuthorization.ToString(); break;
        case LicenseAccessStatus.LoginRequired: return LoginNeeded.ToString();
        case LicenseAccessStatus.OnlineRequired: return OnlineNeeded.ToString();
        default: return null;
      }
      var expiryText = LoginWindow.FormatSubscriptionDate(cachedGoogleExpiry ?? usage.SubscriptionExpiresAt);
      if (expiryText.Length > 0)
        status += " · " + LoginWindow.SubscriptionExpiryLabel(Settings.Locale) + ": " + expiryText;
      return status;
    }

    /// <summary>Reads the original usage independently, then queries subscription only with readable transport.</summary>
    private static string LicenseUsageInfo() {
      LicenseUsageInspectionResponse meter = null;
      LicenseSessionResponse subscription = null;
      try {
        meter = LicenseRuntime.InspectExistingUsage(out var transportReadable);
        if (transportReadable) subscription = LicenseRuntime.Perform(LicenseSessionOperation.Inspect);
      } catch {
        Log.ErrorOnlyLog(new InvalidOperationException("License status diagnostics unavailable."));
      }
      return LicenseStatusInfo(subscription, meter);
    }

  }
}
