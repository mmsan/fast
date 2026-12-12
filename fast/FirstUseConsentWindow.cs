using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FastInstaller;

namespace fast {
  /// <summary>Collects explicit consent before opening the desktop application's normal features.</summary>
  internal sealed class FirstUseConsentWindow : Window {
    private readonly InstallLegal legal;
    private readonly Button agree, reject;
    private readonly TextBlock error;
    private readonly ComboBox region;
    private bool saving;

    private static readonly I18nText Heading = new I18nText(
      "Before you get started", "使用前请阅读", "使用前請閱讀", "Antes de empezar", "ご利用の前に",
      "Vor dem Start", "Avant de commencer", "시작하기 전에");
    private static readonly I18nText Intro = new I18nText(
      "Read and agree to the following documents to continue.", "继续使用前，请阅读并同意以下文件。",
      "繼續使用前，請閱讀並同意以下文件。", "Lee y acepta estos documentos para continuar.",
      "続行するには、次の文書を読み、同意してください。", "Lies und akzeptiere die folgenden Dokumente, um fortzufahren.",
      "Lisez et acceptez les documents suivants pour continuer.", "계속하려면 다음 문서를 읽고 동의해 주세요.");
    private static readonly I18nText Privacy = new I18nText(
      "Privacy Policy", "隐私政策", "隱私政策", "Política de privacidad", "プライバシーポリシー",
      "Datenschutzerklärung", "Politique de confidentialité", "개인정보 처리방침");
    private static readonly I18nText Terms = new I18nText(
      "Terms of Use", "使用协议", "使用協議", "Condiciones de uso", "利用規約", "Nutzungsbedingungen", "Conditions d’utilisation", "이용약관");
    private static readonly I18nText Warning = new I18nText(
      "Important", "重要提醒", "重要提醒", "Importante", "重要", "Wichtig", "Important", "중요 안내");
    private static readonly I18nText WarningBody = new I18nText(
      "Automatic recognition can make mistakes. For high-risk actions such as trading or payments, check the details and complete the action yourself. Do not automate these actions with scripts.",
      "自动识别可能出错。交易、付款等高风险操作，请自行核对并手动完成，不要交给脚本自动执行。",
      "自動辨識可能出錯。交易、付款等高風險操作，請自行核對並手動完成，不要交給指令碼自動執行。",
      "El reconocimiento automático puede equivocarse. Comprueba y realiza manualmente las operaciones de riesgo, como transacciones o pagos. No las automatices con scripts.",
      "自動認識が誤る場合があります。取引や支払いなどリスクの高い操作は、ご自身で確認して手動で行い、スクリプトで自動化しないでください。",
      "Die automatische Erkennung kann Fehler machen. Prüfe und erledige riskante Vorgänge wie Transaktionen oder Zahlungen selbst. Automatisiere sie nicht mit Skripten.",
      "La reconnaissance automatique peut se tromper. Vérifiez et effectuez vous-même les opérations à risque, comme les transactions et les paiements. Ne les automatisez pas avec des scripts.",
      "자동 인식은 틀릴 수 있습니다. 거래나 결제 등 위험이 큰 작업은 직접 확인하고 수동으로 진행해 주세요. 스크립트로 자동화하지 마세요.");
    private static readonly I18nText Agree = new I18nText(
      "Agree and continue", "同意并继续", "同意並繼續", "Aceptar y continuar", "同意して続行", "Zustimmen und fortfahren", "Accepter et continuer", "동의하고 계속");
    private static readonly I18nText Reject = new I18nText(
      "Decline and exit", "不同意并退出", "不同意並結束", "Rechazar y salir", "同意せず終了", "Ablehnen und beenden", "Refuser et quitter", "동의하지 않고 종료");
    private static readonly I18nText SaveError = new I18nText(
      "Could not save your consent. Close and reopen FastGoTo to try again.",
      "未能保存同意记录，请关闭并重新打开 FastGoTo 后重试。",
      "未能儲存同意記錄，請關閉並重新開啟 FastGoTo 後重試。",
      "No se pudo guardar tu consentimiento. Cierra y vuelve a abrir FastGoTo para reintentar.",
      "同意を保存できませんでした。FastGoTo を閉じてから開き直してください。",
      "Die Zustimmung konnte nicht gespeichert werden. Schließe FastGoTo und öffne es erneut.",
      "Impossible d’enregistrer votre accord. Fermez et rouvrez FastGoTo pour réessayer.",
      "동의를 저장하지 못했습니다. FastGoTo를 닫았다가 다시 열어 주세요.");
    /// <summary>Shows the documents authenticated by the installed release.</summary>
    internal FirstUseConsentWindow(InstallLegal legal) {
      this.legal = legal;
      Title = "FastGoTo";
      Width = Math.Min(510, SystemParameters.WorkArea.Width);
      MaxHeight = SystemParameters.WorkArea.Height;
      SizeToContent = SizeToContent.Height;
      ResizeMode = ResizeMode.NoResize;
      WindowStartupLocation = WindowStartupLocation.CenterScreen;
      Icon = ReadHostIcon();
      SetResourceReference(BackgroundProperty, "WindowSurfaceBrush");
      AutomationProperties.SetAutomationId(this, "FastGoTo.FirstUseConsent");
      var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
      Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
      root.Children.Add(Text(Heading, 23, FontWeights.SemiBold));
      root.Children.Add(Text(Intro, 14, FontWeights.Normal, 9));
      if (legal.RequiresRegionChoice) {
        var prompt = InstallLegal.RegionPrompt(Locale);
        var label = new TextBlock { Text = prompt, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        root.Children.Add(label);
        region = new ComboBox { Margin = new Thickness(0, 5, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 164 };
        AutomationProperties.SetName(region, prompt);
        AutomationProperties.SetAutomationId(region, "FastGoTo.FirstUseRegion");
        foreach (var choice in new[] { InstallLegal.China, InstallLegal.Global })
          region.Items.Add(new ComboBoxItem { Content = InstallLegal.RegionLabel(choice, Locale), Tag = choice });
        root.Children.Add(region);
      }
      var links = new TextBlock { Margin = new Thickness(0, 10, 0, 0), FontSize = 14, TextWrapping = TextWrapping.Wrap };
      root.Children.Add(links);
      var caution = new Border { Margin = new Thickness(0, 16, 0, 0), Padding = new Thickness(12),
        CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
      caution.SetResourceReference(Border.BackgroundProperty, "CardSurfaceBrush");
      caution.SetResourceReference(Border.BorderBrushProperty, "InputSurfaceBorderBrush");
      var warning = new StackPanel();
      warning.Children.Add(Text(Warning, 14, FontWeights.SemiBold));
      warning.Children.Add(Text(WarningBody, 13, FontWeights.Normal, 5));
      caution.Child = warning;
      root.Children.Add(caution);
      error = Text(SaveError, 13, FontWeights.Normal, 10);
      error.Visibility = Visibility.Collapsed;
      root.Children.Add(error);
      var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
      root.Children.Add(actions);
      reject = new Button { Content = Label(Reject), Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0) };
      agree = new Button { Content = Label(Agree), Padding = new Thickness(14, 7, 14, 7),
        Background = new SolidColorBrush(Color.FromRgb(0xBD, 0x48, 0x24)), Foreground = Brushes.White,
        FontWeight = FontWeights.SemiBold };
      AutomationProperties.SetAutomationId(reject, "FastGoTo.DeclineFirstUse");
      AutomationProperties.SetAutomationId(agree, "FastGoTo.AcceptFirstUse");
      actions.Children.Add(reject);
      actions.Children.Add(agree);
      reject.Click += (_, __) => Close();
      agree.Click += async (_, __) => await SaveConsent();
      agree.SetResourceReference(StyleProperty, "PrimaryActionButtonStyle");
      reject.SetResourceReference(StyleProperty, "SecondaryActionButtonStyle");
      UpdateDocuments();
      if (region != null) region.SelectionChanged += (_, __) => UpdateDocuments();
      // Neither an unhandled Enter key nor a close gesture may imply consent.
      PreviewKeyDown += (_, ev) => { if (ev.Key == Key.Escape) { ev.Handled = true; Close(); } };
      Loaded += (_, __) => Keyboard.Focus((IInputElement)region ?? links.Inlines.FirstInline as Hyperlink);
      Closing += (_, ev) => { if (saving) ev.Cancel = true; };

      // Changing the region replaces both document links before consent can be recorded.
      void UpdateDocuments() {
        var documents = legal.GetDocuments(SelectedRegion, Locale);
        links.Inlines.Clear();
        agree.IsEnabled = !saving && documents != null;
        if (documents == null) return;
        links.Inlines.Add(PolicyLink(Privacy, documents.Privacy));
        links.Inlines.Add(new Run("     "));
        links.Inlines.Add(PolicyLink(Terms, documents.Terms));
      }
    }

    private string SelectedRegion => legal.DefaultReceiptRegion ?? (region?.SelectedItem as ComboBoxItem)?.Tag as string;

    private static string Locale => I18n.NormalizeLocale(CultureInfo.CurrentUICulture.Name);
    private static string Label(I18nText label) => label.Get(Locale);
    private static TextBlock Text(I18nText label, double size, FontWeight weight, double top = 0) {
      var block = new TextBlock { Text = Label(label), FontSize = size, FontWeight = weight,
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
      block.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
      return block;
    }

    /// <summary>Opens the exact signed plain text in a selectable document reader.</summary>
    private Hyperlink PolicyLink(I18nText caption, InstallLegalDocument document) {
      var title = Label(caption) + " " + document.Version;
      var link = new Hyperlink(new Run(title));
      link.SetResourceReference(Hyperlink.ForegroundProperty, "StartupLinkBrush");
      link.Click += (_, __) => {
        var body = new TextBox { Text = document.Text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
          VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 14, Padding = new Thickness(16) };
        var window = new Window { Owner = this, Title = title, ShowInTaskbar = false,
          WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = body,
          Width = Math.Min(660, SystemParameters.WorkArea.Width), Height = Math.Min(540, SystemParameters.WorkArea.Height) };
        window.PreviewKeyDown += (sender, key) => { if (key.Key == Key.Escape) window.Close(); };
        window.ShowDialog();
      };
      return link;
    }

    private static ImageSource ReadHostIcon() {
      try {
        using (var icon = System.Drawing.Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetExecutingAssembly().Location)) {
          if (icon == null) return null;
          var image = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
          image.Freeze();
          return image;
        }
      } catch (Exception e) when (e is ArgumentException || e is System.ComponentModel.Win32Exception ||
          e is System.IO.IOException || e is UnauthorizedAccessException) { return null; }
    }

    /// <summary>Saves the region and date of the explicit click before allowing normal startup.</summary>
    private async Task SaveConsent() {
      var selectedRegion = SelectedRegion;
      if (saving || legal.GetDocuments(selectedRegion, Locale) == null) return;
      saving = true;
      agree.IsEnabled = reject.IsEnabled = false;
      if (region != null) region.IsEnabled = false;
      error.Visibility = Visibility.Collapsed;
      var accepted = false;
      try {
        var locale = Locale;
        var acceptedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await Task.Run(() => LicenseRuntime.RecordFirstUseConsent(legal, locale, selectedRegion, acceptedAtUtc));
        accepted = true;
      } catch (Exception e) {
        try { Log.ErrorOnlyLog("First-use consent could not be saved: " + e.GetType().Name); } catch { }
        error.Text = Label(SaveError);
        error.Visibility = Visibility.Visible;
      } finally {
        saving = false;
        reject.IsEnabled = true;
      }
      if (accepted) DialogResult = true;
    }
  }
}
