using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;

namespace fast {
  /// <summary>Blocks normal startup until the selected data recovery has been verified.</summary>
  internal sealed class UsageRecoveryWindow : Window {
    internal static readonly I18nText StartupProblem = new I18nText(
      "Startup problem", "程序加载异常",
      "程式載入異常", "Error de inicio",
      "起動エラー", "Startproblem",
      "Problème de démarrage", "시작 오류");
    internal static readonly I18nText Saved = new I18nText(
      "Recovery was saved. Verify it again to continue.", "恢复结果已保存，请重新验证后继续。",
      "復原結果已儲存，請重新驗證後繼續。", "Se guardó la recuperación. Vuelve a verificarla para continuar.",
      "復旧結果を保存しました。もう一度確認してください。", "Die Wiederherstellung wurde gespeichert. Bitte erneut prüfen, um fortzufahren.",
      "La récupération a été enregistrée. Relancez la vérification pour continuer.", "복구 결과를 저장했습니다. 계속하려면 다시 확인하세요.");
    internal static readonly I18nText Retry = new I18nText(
      "Retry verification", "重新验证",
      "重新驗證", "Volver a verificar",
      "再確認", "Erneut prüfen",
      "Revérifier", "다시 확인");
    internal static readonly I18nText Failed = new I18nText(
      "Recovery did not finish. Please try again.", "恢复未完成，请重试。",
      "復原未完成，請重試。", "No se completó la recuperación. Inténtalo de nuevo.",
      "復旧が完了しませんでした。もう一度お試しください。", "Die Wiederherstellung wurde nicht abgeschlossen. Bitte erneut versuchen.",
      "La récupération n’a pas abouti. Réessayez.", "복구가 완료되지 않았습니다. 다시 시도하세요.");
    internal static readonly I18nText FreeAccount = new I18nText(
      "This account has no active subscription.", "当前账号没有有效订阅。",
      "目前帳號沒有有效訂閱。", "Esta cuenta no tiene una suscripción activa.",
      "このアカウントには有効なサブスクリプションがありません。", "Dieses Konto hat kein aktives Abo.",
      "Ce compte n’a pas d’abonnement actif.", "이 계정에 활성 구독이 없습니다.");
    internal static readonly I18nText Subscribe = new I18nText(
      "Subscribe", "订阅",
      "訂閱", "Suscribirse",
      "購読する", "Abonnieren",
      "S’abonner", "구독");
    internal static readonly I18nText SignIn = new I18nText(
      "Sign in to recover", "登录恢复",
      "登入以復原", "Iniciar sesión",
      "ログインして復旧", "Zur Wiederherstellung anmelden",
      "Se connecter", "로그인하여 복구");
    internal static readonly I18nText ResetAll = new I18nText(
      "Reset all data", "重置所有数据",
      "重設所有資料", "Restablecer todos los datos",
      "すべてのデータをリセット", "Alle Daten zurücksetzen",
      "Réinitialiser toutes les données", "모든 데이터 초기화");
    internal static readonly I18nText ResetQuestion = new I18nText(
      "Reset all data?", "确定重置所有数据吗？",
      "確定重設所有資料嗎？", "¿Restablecer todos los datos?",
      "すべてのデータをリセットしますか？", "Alle Daten zurücksetzen?",
      "Réinitialiser toutes les données ?", "모든 데이터를 초기화할까요?");
    internal static readonly I18nText ResetEffects = new I18nText(
      "Settings and script configuration return to defaults. A fresh free quota is available immediately after the reset.", "设置和脚本配置将恢复默认，重置后立即获得新的免费额度。",
      "設定與指令碼組態將恢復預設值，重設後立即取得新的免費額度。", "Los ajustes y la configuración de scripts volverán a sus valores predeterminados. Tendrás un nuevo cupo gratuito de inmediato.",
      "設定とスクリプト構成を初期値に戻します。リセット後はすぐに新しい無料利用枠を使えます。", "Einstellungen und Skriptkonfiguration werden zurückgesetzt. Das neue Gratiskontingent ist sofort verfügbar.",
      "Les réglages et la configuration des scripts reprendront leurs valeurs par défaut. Un nouveau quota gratuit sera disponible immédiatement.", "설정과 스크립트 구성이 기본값으로 돌아갑니다. 초기화 후 즉시 새 무료 한도를 사용할 수 있습니다.");
    internal static readonly I18nText SubscriptionAlternative = new I18nText(
      "Subscribe to continue without resetting.", "订阅后可继续使用，无需重置。",
      "訂閱後即可繼續使用，無須重設。", "Suscríbete para continuar sin restablecer los datos.",
      "購読すると、リセットせずに続けられます。", "Mit einem Abo können Sie ohne Zurücksetzen fortfahren.",
      "Abonnez-vous pour continuer sans réinitialiser les données.", "구독하면 초기화하지 않고 계속할 수 있습니다.");
    internal static readonly I18nText BackupEffects = new I18nText(
      "Full backup saved. Reset clears local sign-in and script permissions. Your vault and script files are kept.", "数据库已完整备份。重置会清除本机登录记录和脚本授权，保留密码库和脚本文件。",
      "資料庫已完整備份。重設會清除本機登入記錄與指令碼授權，保留密碼庫與指令碼檔案。", "Se ha guardado una copia de seguridad completa. Se borrarán el inicio de sesión local y los permisos de scripts. Se conservarán la bóveda y los archivos de scripts.",
      "完全バックアップを保存しました。リセットするとローカルのログイン情報とスクリプト権限が消去されます。保管庫とスクリプトファイルは保持されます。", "Die vollständige Sicherung wurde gespeichert. Lokale Anmeldedaten und Skriptberechtigungen werden gelöscht. Tresor und Skriptdateien bleiben erhalten.",
      "La sauvegarde complète a été enregistrée. La réinitialisation efface la connexion locale et les autorisations des scripts. Le coffre et les fichiers de scripts sont conservés.", "전체 백업을 저장했습니다. 초기화하면 로컬 로그인 정보와 스크립트 권한이 지워집니다. 보관함과 스크립트 파일은 유지됩니다.");
    internal static readonly I18nText ConfirmReset = new I18nText(
      "Confirm reset", "确认重置",
      "確認重設", "Confirmar restablecimiento",
      "リセットを確定", "Zurücksetzen bestätigen",
      "Confirmer la réinitialisation", "초기화 확인");
    internal static readonly I18nText ResetComplete = new I18nText(
      "Reset complete", "重置完成",
      "重設完成", "Restablecimiento completado",
      "リセットが完了しました", "Zurücksetzen abgeschlossen",
      "Réinitialisation terminée", "초기화 완료");
    internal static readonly I18nText FreeQuotaReady = new I18nText(
      "Your new free quota is available now.", "新的免费额度已可使用。",
      "新的免費額度已可使用。", "Tu nuevo cupo gratuito ya está disponible.",
      "新しい無料利用枠を利用できます。", "Ihr neues Gratiskontingent ist jetzt verfügbar.",
      "Votre nouveau quota gratuit est disponible.", "이제 새 무료 한도를 사용할 수 있습니다.");
    internal static readonly I18nText Continue = new I18nText(
      "Continue", "继续",
      "繼續", "Continuar",
      "続ける", "Weiter",
      "Continuer", "계속");
    internal static readonly I18nText Reason = new I18nText(
      "Saved usage or configuration could not be verified.", "无法验证已保存的用量或配置。",
      "無法驗證已儲存的用量或設定。", "No se pudieron verificar el uso o la configuración guardados.",
      "保存済みの使用量または設定を確認できませんでした。", "Die gespeicherten Nutzungsdaten oder Einstellungen konnten nicht überprüft werden.",
      "Les données d’utilisation ou la configuration enregistrées n’ont pas pu être vérifiées.", "저장된 사용량 또는 설정을 확인할 수 없습니다.");

    private readonly StackPanel body = new StackPanel { Margin = new Thickness(24) };
    private readonly Func<Task> prepare;
    private readonly Func<Task> reset;
    private readonly Func<Window, bool, Task<LicenseRecoveryLoginOutcome>> login;
    private readonly bool loginOnly;
    private bool verifiedFree;
    private readonly string reason;
    private bool busy, completed;
    internal Func<bool> HasCommittedRecovery { private get; set; }
    internal static volatile UsageRecoveryWindow CurrentRecovery;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string message);

    /// <summary>Builds a settings-themed window without touching the affected settings store.</summary>
    internal UsageRecoveryWindow(string reason, Func<Task> prepare, Func<Task> reset,
      Func<Window, bool, Task<LicenseRecoveryLoginOutcome>> login, bool loginOnly = false) {
      this.reason = reason;
      this.prepare = prepare;
      this.reset = reset;
      this.login = login;
      this.loginOnly = loginOnly;
      Title = Label(StartupProblem);
      using (var logo = System.Drawing.Icon.ExtractAssociatedIcon(typeof(App).Assembly.Location)) {
        if (logo != null)
          Icon = Imaging.CreateBitmapSourceFromHIcon(logo.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
      }
      Width = Math.Min(554, SystemParameters.WorkArea.Width);
      MaxHeight = SystemParameters.WorkArea.Height;
      SizeToContent = SizeToContent.Height;
      WindowStyle = WindowStyle.None;
      ResizeMode = ResizeMode.NoResize;
      WindowStartupLocation = WindowStartupLocation.CenterScreen;
      AllowsTransparency = true;
      Background = Brushes.Transparent;
      // Standalone recovery can open before the ordinary App dictionaries have been merged.
      var themeRoot = "/" + typeof(UsageRecoveryWindow).Assembly.GetName().Name + ";component/themes/";
      if (TryFindResource("WindowSurfaceBrush") == null)
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(themeRoot + "Theme.Dark.xaml", UriKind.Relative) });
      if (TryFindResource("PrimaryActionButtonStyle") == null)
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(themeRoot + "Controls.xaml", UriKind.Relative) });
      Resources["AppFontFamily"] = FontManager.GetStartupFontFamily(I18n.NormalizeLocale(CultureInfo.CurrentUICulture.Name), out var fontLease);
      Closed += (_, __) => fontLease?.Dispose();
      SetResourceReference(FontFamilyProperty, "AppFontFamily");
      SetResourceReference(FontSizeProperty, "UiFontSizeNormal");
      var frame = new Grid();
      var shadow = new Border { Margin = new Thickness(12), CornerRadius = new CornerRadius(8), IsHitTestVisible = false };
      shadow.SetResourceReference(Border.BackgroundProperty, "WindowSurfaceBrush");
      shadow.SetResourceReference(UIElement.EffectProperty, "FloatingWindowShadowEffect");
      frame.Children.Add(shadow);
      var surface = new Border { Margin = new Thickness(12), CornerRadius = new CornerRadius(8),
        Child = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
          HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false } };
      surface.SetResourceReference(Border.BackgroundProperty, "WindowSurfaceBrush");
      frame.Children.Add(surface);
      Content = frame;
      AutomationProperties.SetAutomationId(this, "FastGoTo.UsageRecovery");
      var show = RegisterWindowMessage("FastGoTo.ShowMain.v1");
      var settings = RegisterWindowMessage("FastGoTo.OpenSettings.v1");
      var exit = RegisterWindowMessage("FastGoTo.Exit.v1");
      SourceInitialized += (_, __) => ((HwndSource)PresentationSource.FromVisual(this)).AddHook(
        (IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) => {
          if (msg == 0 || (msg != show && msg != settings && msg != exit) || w != IntPtr.Zero || l != IntPtr.Zero) return IntPtr.Zero;
          if (msg == exit) {
            if (busy) return IntPtr.Zero;
            sessionEnding = true;
            Dispatcher.BeginInvoke(new Action(() => Application.Current.Shutdown()));
          } else QueueActivation();
          handled = true;
          return new IntPtr(1);
        });
      if (loginOnly) {
        ShowInTaskbar = false;
        Opacity = 0;
        ContentRendered += OpenAccountLogin;
      } else ShowChoices();
    }

    /// <summary>Shows only the owned sign-in dialog when an existing account was recognized.</summary>
    private async void OpenAccountLogin(object sender, EventArgs e) {
      ContentRendered -= OpenAccountLogin;
      busy = true;
      try { await LoginAsync(); }
      catch (Exception error) {
        Log.ErrorOnlyLog("Account recovery failed: " + error.GetType().Name);
        ShowRecoveryFailure(() => LoginAsync());
        Opacity = 1;
        ShowInTaskbar = true;
      } finally { busy = false; }
    }

    /// <summary>Uses the system language while the saved locale may be unreadable.</summary>
    internal static string Label(I18nText text) {
      return text.Get(I18n.NormalizeLocale(CultureInfo.CurrentUICulture.Name));
    }

    /// <summary>Reactivates the current recovery step without interrupting the external browser on focus loss.</summary>
    internal void QueueActivation() {
      Dispatcher.BeginInvoke(new Action(() => {
        if (!IsVisible) return;
        var target = OwnedWindows.Cast<Window>().LastOrDefault(w => w.IsVisible) ?? this;
        if (target.WindowState == WindowState.Minimized) target.WindowState = WindowState.Normal;
        target.Activate();
      }));
    }

    /// <summary>Allows application shutdown, but never dismisses recovery through an ordinary close.</summary>
    protected override void OnClosing(CancelEventArgs e) {
      base.OnClosing(e);
      if (!completed && !Dispatcher.HasShutdownStarted && !sessionEnding) e.Cancel = true;
    }
    private bool sessionEnding;

    /// <summary>Leaves Windows session termination available during recovery.</summary>
    internal void AllowSessionEnd(object sender, SessionEndingCancelEventArgs e) {
      sessionEnding = true;
    }

    /// <summary>Adds a readable message using the settings theme.</summary>
    private void Message(string value, bool heading = false, bool showLogo = false) {
      var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 12) };
      if (heading) {
        text.SetResourceReference(TextBlock.FontSizeProperty, "UiFontSizeDialogTitle");
        text.FontWeight = FontWeights.SemiBold;
      }
      text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
      if (showLogo && Icon != null) {
        var titleRow = new DockPanel { Margin = text.Margin };
        text.Margin = new Thickness(0);
        text.VerticalAlignment = VerticalAlignment.Center;
        titleRow.Children.Add(new Image { Source = Icon, Width = 24, Height = 24, Margin = new Thickness(0, 0, 10, 0) });
        titleRow.Children.Add(text);
        body.Children.Add(titleRow);
      } else body.Children.Add(text);
    }

    /// <summary>Runs exactly one user action and leaves the window open after a failure.</summary>
    private Button ActionButton(Panel row, string value, Func<Task> action, bool primary = false) {
      var button = new Button { Content = value, Padding = new Thickness(12, 7, 12, 7), MinHeight = 34,
        Margin = new Thickness(row.Children.Count == 0 ? 0 : 8, 2, 0, 4) };
      button.SetResourceReference(StyleProperty, primary ? "PrimaryActionButtonStyle" : "SecondaryActionButtonStyle");
      button.Click += async (_, __) => {
        if (busy) return;
        busy = true;
        body.IsEnabled = false;
        try { await action(); }
        catch (Exception error) {
          Log.ErrorOnlyLog("Usage recovery failed: " + error.GetType().Name);
          ShowRecoveryFailure(action);
        } finally { body.IsEnabled = true; busy = false; }
      };
      row.Children.Add(button);
      return button;
    }

    /// <summary>Retries only readback after a committed change; an unused grant must be obtained again after failure.</summary>
    private void ShowRecoveryFailure(Func<Task> retry) {
      verifiedFree = false;
      if (HasCommittedRecovery?.Invoke() == true) {
        body.Children.Clear();
        Message(Label(Saved));
        ActionButton(AddActionRow(), Label(Retry), retry, primary: true);
      } else {
        ShowChoices();
        Message(Label(Failed));
      }
    }

    /// <summary>Keeps related actions together and allows wrapping on narrow displays.</summary>
    private Panel AddActionRow() {
      var row = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
      body.Children.Add(row);
      return row;
    }

    /// <summary>Displays the two recovery routes without starting a login or writing any data.</summary>
    private void ShowChoices() {
      body.Children.Clear();
      Message(Title, heading: true, showLogo: true);
      Message(verifiedFree ? Label(FreeAccount) : reason);
      var row = AddActionRow();
      ActionButton(row, verifiedFree ? Label(Subscribe) : Label(SignIn),
        () => LoginAsync(verifiedFree), primary: true);
      if (!loginOnly || verifiedFree)
        ActionButton(row, Label(ResetAll), async () => { await prepare(); ShowConfirmation(); });
    }

    /// <summary>Explains the loss and the subscription alternative before an explicit second click.</summary>
    private void ShowConfirmation() {
      body.Children.Clear();
      Message(Label(ResetQuestion), heading: true, showLogo: true);
      Message(Label(ResetEffects));
      Message(Label(SubscriptionAlternative));
      Message(Label(BackupEffects));
      var row = AddActionRow();
      var subscribe = ActionButton(row, Label(Subscribe), () => LoginAsync(true), primary: true);
      var confirm = ActionButton(row, Label(ConfirmReset), async () => {
        await reset();
        body.Children.Clear();
        Message(Label(ResetComplete), heading: true);
        Message(Label(FreeQuotaReady));
        ActionButton(AddActionRow(), Label(Continue), () => { Finish(); return Task.CompletedTask; }, primary: true);
      });
      confirm.SetResourceReference(StyleProperty, "DestructiveActionButtonStyle");
      Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() => {
        System.Windows.Input.FocusManager.SetFocusedElement(this, subscribe);
        if (IsActive) subscribe.Focus();
      }));
    }

    /// <summary>Continues only when the paid recovery action verifies the committed state.</summary>
    private async Task LoginAsync(bool openSubscription = false) {
      var outcome = await login(this, openSubscription);
      if (outcome == LicenseRecoveryLoginOutcome.Paid) Finish();
      else if (outcome == LicenseRecoveryLoginOutcome.VerifiedFree) {
        verifiedFree = true;
        ShowChoices();
        Opacity = 1;
        ShowInTaskbar = true;
        Activate();
      } else if (loginOnly && !verifiedFree) {
        completed = true;
        DialogResult = false;
      }
    }

    /// <summary>Releases the modal startup gate after recovery completed.</summary>
    private void Finish() {
      completed = true;
      DialogResult = true;
    }
  }

  /// <summary>Displays startup diagnostics without opening protected settings or starting normal services.</summary>
  internal sealed class StartupRecoveryWindow : Window {
    /// <summary>Shows the bounded identifiers supplied by the startup failure handler.</summary>
    internal StartupRecoveryWindow(string stage, string code, string source,
      FastBroker.InstallationPathIssue pathIssue = null, string issueStage = null) {
      var locale = I18n.NormalizeLocale(CultureInfo.CurrentUICulture.Name);
      var heading = new I18nText("FastGoTo could not start", "FastGoTo 启动失败", "FastGoTo 啟動失敗",
        "FastGoTo no pudo iniciarse", "FastGoTo を起動できませんでした", "FastGoTo konnte nicht starten",
        "FastGoTo n’a pas pu démarrer", "FastGoTo를 시작할 수 없습니다").Get(locale);
      var details = new I18nText("Stage: {0}\nError code: {1}\nSource: {2}", "阶段: {0}\n错误码: {1}\n来源: {2}",
        "階段: {0}\n錯誤碼: {1}\n來源: {2}", "Etapa: {0}\nCódigo de error: {1}\nOrigen: {2}",
        "段階: {0}\nエラーコード: {1}\n発生元: {2}", "Phase: {0}\nFehlercode: {1}\nQuelle: {2}",
        "Étape : {0}\nCode d’erreur : {1}\nSource : {2}", "단계: {0}\n오류 코드: {1}\n출처: {2}").Get(locale);
      var help = new I18nText(
        "Close this window and reopen FastGoTo. If startup fails again, keep your data and the logs below. Give support the error code before changing permissions or replacing files.",
        "关闭此窗口, 重新打开 FastGoTo. 如果仍无法启动, 请保留用户数据和下方目录中的日志, 并将错误码提供给支持人员. 请勿自行更改权限或替换文件.",
        "關閉此視窗後重新開啟 FastGoTo. 若仍無法啟動, 請保留使用者資料與下方目錄中的記錄, 並將錯誤碼提供給支援人員. 請勿自行變更權限或取代檔案.",
        "Cierra esta ventana y abre FastGoTo de nuevo. Si vuelve a fallar, conserva los datos y los registros de la carpeta indicada. Envía el código a soporte antes de cambiar permisos o sustituir archivos.",
        "このウィンドウを閉じて FastGoTo を起動し直してください。再び失敗した場合は、データと以下のフォルダーのログを保存し、権限の変更やファイルの置き換えを行う前にエラーコードをサポートへ伝えてください。",
        "Schließen Sie dieses Fenster und öffnen Sie FastGoTo erneut. Schlägt der Start wieder fehl, bewahren Sie Ihre Daten und die Protokolle im angegebenen Ordner auf. Melden Sie den Fehlercode dem Support, bevor Sie Berechtigungen ändern oder Dateien ersetzen.",
        "Fermez cette fenêtre et relancez FastGoTo. Si le démarrage échoue encore, conservez vos données et les journaux du dossier indiqué. Communiquez le code au support avant de modifier les autorisations ou de remplacer des fichiers.",
        "이 창을 닫고 FastGoTo를 다시 여세요. 다시 실패하면 사용자 데이터와 아래 폴더의 로그를 보존하세요. 권한을 변경하거나 파일을 교체하기 전에 지원팀에 오류 코드를 알려 주세요.").Get(locale);
      Title = heading;
      Style = null;
      FontFamily = SystemFonts.MessageFontFamily;
      Width = 520;
      SizeToContent = SizeToContent.Height;
      WindowStartupLocation = WindowStartupLocation.CenterScreen;
      ShowInTaskbar = true;
      var panel = new StackPanel { Margin = new Thickness(20) };
      var logDirectory = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FastGoTo", "Logs");
      var content = string.Format(details, stage, code, source) + "\n\n" + RepairGuidance(stage, code).Get(locale) +
        "\n\n" + help + "\n\n" + new I18nText("Diagnostic logs: ", "诊断日志: ", "診斷記錄: ",
          "Registros de diagnóstico: ", "診断ログ: ", "Diagnoseprotokolle: ", "Journaux de diagnostic : ", "진단 로그: ").Get(locale) +
        logDirectory;
      var issueDirectory = pathIssue?.GetAbsoluteDirectory();
      if (issueDirectory != null) {
        var pathDetails = new I18nText(
          "Stage: {0}\nDirectory: {1}\nError code: {2}\nReason: {3}\nAction: {4}",
          "阶段: {0}\n目录: {1}\n错误码: {2}\n原因: {3}\n处理方法: {4}",
          "階段: {0}\n目錄: {1}\n錯誤碼: {2}\n原因: {3}\n處理方式: {4}",
          "Etapa: {0}\nDirectorio: {1}\nCódigo de error: {2}\nMotivo: {3}\nAcción: {4}",
          "段階: {0}\nディレクトリ: {1}\nエラーコード: {2}\n原因: {3}\n対処: {4}",
          "Phase: {0}\nVerzeichnis: {1}\nFehlercode: {2}\nGrund: {3}\nMaßnahme: {4}",
          "Étape : {0}\nDossier : {1}\nCode d’erreur : {2}\nCause : {3}\nAction : {4}",
          "단계: {0}\n디렉터리: {1}\n오류 코드: {2}\n원인: {3}\n조치: {4}").Get(locale);
        var pathStage = FastBroker.InstallationPathIssue.StepName(issueStage ?? stage, locale);
        var pathGuidance = pathIssue.Guidance(locale);
        if ((issueStage ?? stage) == "shared-data") {
          if (source == "shared-data-host-lock") pathStage += " (host.lock)";
          pathGuidance = new I18nText(
            "Keep this data directory and its database. Open Security > Advanced for the path shown and verify the owning account and its access. If other accounts had write access, review the data before restoring access.",
            "请保留共享数据目录和数据库。在所示目录的“安全 > 高级”里核对所属账户及其权限。若其他账户曾有写权限，请先核查数据，再恢复权限。",
            "請保留共用資料目錄和資料庫。在所示目錄的「安全性 > 進階」中核對所屬帳戶及其權限。若其他帳戶曾有寫入權限，請先檢查資料，再恢復權限。",
            "Conserva la carpeta de datos y la base de datos. Abre Seguridad > Opciones avanzadas para comprobar el propietario y sus permisos. Si otras cuentas podían escribir, revisa primero los datos.",
            "共有データのフォルダーとデータベースを保持してください。表示されたパスの「セキュリティ > 詳細設定」で所有者とアクセス権を確認してください。他のアカウントに書き込み権限があった場合は、先にデータを確認してください。",
            "Bewahren Sie den Datenordner und die Datenbank auf. Prüfen Sie unter Sicherheit > Erweitert den Besitzer und seine Zugriffsrechte. Falls andere Konten Schreibzugriff hatten, prüfen Sie zuerst die Daten.",
            "Conservez le dossier de données et la base de données. Dans Sécurité > Avancé, vérifiez le propriétaire et ses autorisations. Si d’autres comptes pouvaient écrire, vérifiez d’abord les données.",
            "공유 데이터 폴더와 데이터베이스를 보존하세요. 표시된 경로의 보안 > 고급에서 소유자와 접근 권한을 확인하세요. 다른 계정에 쓰기 권한이 있었다면 먼저 데이터를 확인하세요.").Get(locale);
        }
        content = string.Format(pathDetails, pathStage, issueDirectory, pathIssue.Code, pathIssue.Reason(locale), pathGuidance);
      }
      panel.Children.Add(new TextBox {
        Style = null, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
        Text = content
      });
      var close = new Button {
        Style = null, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(12, 4, 12, 4),
        Margin = new Thickness(0, 16, 0, 0),
        Content = new I18nText("Close", "关闭", "關閉", "Cerrar", "閉じる", "Schließen", "Fermer", "닫기").Get(locale)
      };
      close.Click += (sender, args) => Close();
      panel.Children.Add(close);
      Content = panel;
    }

    /// <summary>Provides manual recovery steps for the failed boundary without changing machine state.</summary>
    private static I18nText RepairGuidance(string stage, string code) {
      switch (code) {
        case "CURRENT_USER_TOKEN_REQUIRED":
          return new I18nText("This copy was installed for the current user and requires a normal Windows token. For the built-in Administrator in this session, run the official installer and open the copy in Program Files.",
            "此版本安装给当前用户，启动需要普通权限令牌。当前的内置 Administrator 会话请运行官网安装器，然后打开 Program Files 中的 FastGoTo。",
            "此版本安裝給目前使用者，啟動需要一般權限權杖。目前的內建 Administrator 工作階段請執行官網安裝程式，再開啟 Program Files 裡的 FastGoTo。",
            "Esta copia requiere un token normal de Windows. En esta sesión del Administrador integrado, ejecuta el instalador oficial y abre FastGoTo desde Program Files.",
            "このコピーには通常の Windows トークンが必要です。組み込み Administrator のこのセッションでは、公式インストーラーを実行し、Program Files の FastGoTo を開いてください。",
            "Diese Kopie benötigt ein normales Windows-Token. Führen Sie in dieser Sitzung des integrierten Administrators das offizielle Setup aus und öffnen Sie FastGoTo aus Program Files.",
            "Cette copie nécessite un jeton Windows standard. Dans cette session de l’administrateur intégré, lancez l’installateur officiel, puis ouvrez FastGoTo depuis Program Files.",
            "이 복사본에는 일반 Windows 토큰이 필요합니다. 현재 기본 제공 Administrator 세션에서는 공식 설치 프로그램을 실행한 다음 Program Files의 FastGoTo를 여세요.");
        case "CORE_DIRECTORY_ACL_REJECTED":
        case "CORE_FILE_ACL_REJECTED":
        case "PATH_WRITERS_REJECTED":
          return new I18nText("An untrusted account can modify a protected file or folder. Ask your administrator to inspect its Security tab and inherited write permissions, then restore the permissions required by the signed installation.",
            "其他账户可写入受保护的文件或目录. 请让管理员检查其“安全”选项卡及继承的写入权限, 按签名安装程序的要求恢复权限.",
            "其他帳戶可寫入受保護的檔案或資料夾. 請讓管理員檢查其「安全性」索引標籤與繼承的寫入權限, 依簽署安裝程式的要求還原權限.");
        case "PATH_OWNER_REJECTED":
          return new I18nText("The protected path has an unexpected owner. Ask your administrator to verify the owner under Security > Advanced and restore the installation using its trusted installer.",
            "受保护路径的所有者不符合要求. 请让管理员在“安全 > 高级”中核对所有者, 使用可信安装程序修复安装.",
            "受保護路徑的擁有者不符要求. 請讓管理員在「安全性 > 進階」中核對擁有者, 使用可信的安裝程式修復安裝.");
        case "PATH_WORKSPACE_REJECTED":
          return new I18nText("Close other FastGoTo installers and updaters, then retry. Keep any pending update and its backup intact. If the error persists, use the trusted installer for recovery.",
            "请关闭其他 FastGoTo 安装器和更新程序后重试. 请保留待恢复的更新及备份. 如果仍报错, 请使用可信安装器修复.",
            "請關閉其他 FastGoTo 安裝程式和更新程式後重試. 請保留待復原的更新及備份. 如果仍出現錯誤, 請使用可信的安裝程式修復.");
        case "CORE_DIRECTORY_MISSING":
          return new I18nText("The required Core folder could not be found. Have the administrator restore the complete installation from its signed package.",
            "找不到必需的 Core 目录. 请让管理员使用签名安装包恢复完整安装.", "找不到必要的 Core 資料夾. 請讓管理員使用簽署的安裝套件還原完整安裝.");
        case "CORE_DIRECTORY_REPARSE":
          return new I18nText("The protected Core path contains a link or junction. Use the trusted installer to restore it in a real directory.",
            "受保护的 Core 路径含符号链接或目录联接. 请用可信安装程序将其恢复到实际目录.", "受保護的 Core 路徑含符號連結或目錄接合點. 請用可信的安裝程式將其還原到實際資料夾.");
        case "CORE_DEPLOYMENT_OWNED":
          return new I18nText("A Core deployment lease is already held. Wait for any active update or installation to finish before retrying.",
            "Core 部署已被占用. 请等待正在进行的更新或安装结束后重试.", "Core 部署已被占用. 請等待進行中的更新或安裝完成後重試.");
        case "CORE_REPAIR_FAILED":
          return new I18nText("Automatic Core repair did not complete. Reopen FastGoTo and, if it still fails, give support the error code and logs below.",
            "自动修复 Core 未完成. 请重新打开 FastGoTo; 如仍失败, 请将错误码和下方日志提供给支持人员.",
            "自動修復 Core 未完成. 請重新開啟 FastGoTo; 若仍失敗, 請將錯誤碼和下方日誌提供給支援人員.");
      }
      if (stage == "desktop-isolation")
        return new I18nText("Windows could not prepare desktop isolation. Sign in to your normal interactive Windows session and reopen FastGoTo there. If it persists, ask your administrator to check desktop access policies.",
          "Windows 无法建立桌面隔离. 请登录日常使用的 Windows 交互会话, 再打开 FastGoTo. 如仍失败, 请让管理员检查桌面访问策略.",
          "Windows 無法建立桌面隔離. 請登入平常使用的 Windows 互動工作階段, 再開啟 FastGoTo. 若仍失敗, 請讓管理員檢查桌面存取原則.");
      if (code == "ACCESS_DENIED")
        return new I18nText("Windows denied access during this stage. Reopen FastGoTo under the account that owns the installation data. If access still fails, ask your administrator to check that account’s permissions on the affected path.",
          "Windows 在此阶段拒绝访问. 请使用拥有安装数据的账户重新打开 FastGoTo. 如仍失败, 请让管理员检查该账户对相关路径的权限.",
          "Windows 在此階段拒絕存取. 請使用擁有安裝資料的帳戶重新開啟 FastGoTo. 若仍失敗, 請讓管理員檢查該帳戶對相關路徑的權限.");
      return new I18nText("Startup stopped during the stage shown above.", "启动在上述阶段中止.", "啟動於上述階段中止.");
    }
  }
}

namespace fast {
  public partial class App {
    /// <summary>Requires recovery of confirmed protected-data damage before normal windows or services are created.</summary>
    private bool CheckUsageBeforeStartup(Action enableHandoff) {
      var state = LicenseRuntime.InspectRecoveryState();
      if (state == LicenseRecoveryState.InfrastructureUnavailable)
        throw new InvalidOperationException("UsageRecoveryInspectionUnavailable");
      var loginOnly = state == LicenseRecoveryState.LoginOnly;
      if (!loginOnly && state != LicenseRecoveryState.ProtectedStateUnreadable && state != LicenseRecoveryState.AuthenticationUnavailable) return true;
      var oldMode = ShutdownMode;
      ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
      startupRecovery = true;
      LicenseResetPreparation prepared = null;
      LicenseResetPreparation verifiedFreePreparation = null;
      bool resetCommitted = false;
      bool paidCommitted = false;
      void VerifyCommittedRecovery() {
        if (!FastBroker.CoreClient.StopForRecoveryReadback()) throw new InvalidOperationException("UsageRecoveryShutdownFailed");
        InitializeCore();
        if (LicenseRuntime.InspectRecoveryState() != LicenseRecoveryState.Available)
          throw new InvalidOperationException("UsageRecoveryVerificationFailed");
      }
      var recovery = new UsageRecoveryWindow(UsageRecoveryWindow.Label(UsageRecoveryWindow.Reason),
        async () => {
          if (paidCommitted) throw new InvalidOperationException("UsageRecoveryAlreadyCommitted");
          if (!resetCommitted) prepared = verifiedFreePreparation ?? await Task.Run(() => LicenseRuntime.PrepareFreeReset());
        },
        async () => {
          if (!resetCommitted) {
            try {
              await Task.Run(() => LicenseRuntime.CommitFreeReset(prepared));
              resetCommitted = true;
            }
            finally { verifiedFreePreparation = null; prepared = null; }
          }
          VerifyCommittedRecovery();
        }, async (owner, openSubscription) => {
          if (resetCommitted) throw new InvalidOperationException("UsageRecoveryAlreadyCommitted");
          if (!paidCommitted) {
            var result = await LicensePaidRecovery.ShowAsync(owner, openSubscription, prepared);
            if (result.Outcome == LicenseRecoveryLoginOutcome.VerifiedFree) {
              verifiedFreePreparation = result.FreePreparation ?? throw new InvalidOperationException("RecoveryProofUnavailable");
              prepared = null;
            }
            if (result.Outcome != LicenseRecoveryLoginOutcome.Paid) return result.Outcome;
            paidCommitted = true;
          }
          VerifyCommittedRecovery();
          if (LicenseRuntime.Perform(FastContracts.LicenseSessionOperation.Inspect).Status != FastContracts.LicenseAccessStatus.Paid)
            throw new InvalidOperationException("PaidRecoveryVerificationFailed");
          return LicenseRecoveryLoginOutcome.Paid;
        }, loginOnly) { HasCommittedRecovery = () => resetCommitted || paidCommitted };
      UsageRecoveryWindow.CurrentRecovery = recovery;
      SessionEnding += recovery.AllowSessionEnd;
      try {
        enableHandoff?.Invoke();
        var recovered = recovery.ShowDialog() == true;
        startupRecovery = !recovered;
        if (recovered) OpenAfterRelease = true;
        return recovered;
      } finally {
        SessionEnding -= recovery.AllowSessionEnd;
        UsageRecoveryWindow.CurrentRecovery = null;
        if (startupRecovery) {
          InstanceHandoff.Stop();
          FastBroker.CoreClient.Shutdown();
        }
        MainWindow = null;
        ShutdownMode = oldMode;
      }
    }

  }
}
