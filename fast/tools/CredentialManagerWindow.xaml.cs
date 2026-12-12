using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using fast.cmds;
using Microsoft.Win32;

namespace fast.tools {
  [Tool(Name = "Password manager .Manage passwords .Credential manager")]
  public partial class CredentialManagerWindow : Window {
    internal static IntPtr Hwnd;
    private List<CredentialInfo> _credentials = new List<CredentialInfo>();
    private string _selectedId;
    private string _selectedAppId = "";
    private ConfigurationRuntimeEffects.CredentialEdit _credentialEdit;
    private bool _credentialBusy, _scopedEditing, _metadataLoaded, _formDirty;
    private Point? headerDragStart;

    public CredentialManagerWindow() {
      InitializeComponent(); ApplyTranslations(); ApplyIcons();
      fast.controls.FormActions.FadeIconOnHover(CopyNameButton, CopyNameIcon);
      fast.controls.FormActions.FadeIconOnHover(ToggleSecretButton, SeeIcon);
      fast.controls.FormActions.FadeIconOnHover(CopySecretButton, CopySecretIcon);
      InputHook.RequireManualInput(this);
      Header.PreviewMouseMove += Header_MouseMove;
      Header.PreviewMouseLeftButtonUp += Header_MouseLeftButtonUp;
      Header.LostMouseCapture += (_, __) => headerDragStart = null;
      TitleActions.CloseRequested += (_, __) => Close();
      TitleActions.Locale = Settings.Locale;
      StateChanged += (_, __) => UpdateMaximizeButton();
      Closing += (s, e) => { if (_credentialBusy) e.Cancel = true; };
      Closed += (s, e) => { Hwnd = IntPtr.Zero; CancelCredentialDraft(); SetSecret(""); };
      Activated += (s, e) => {
        if (!_metadataLoaded || _credentialBusy || _scopedEditing) return;
        Reload(string.IsNullOrEmpty(_selectedAppId) ? null : _selectedId, _selectedAppId);
      };
      Loaded += (s, e) => {
        Hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var targetHwnd = App.LastWindowHwnd != IntPtr.Zero ? App.LastWindowHwnd : fast.utils.WindowApi.GetForegroundWindow();
        var targetScreen = System.Windows.Forms.Screen.FromHandle(targetHwnd);
        F.toMidOfScreen(this, targetScreen);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
          new Action(() => {
            F.toMidOfScreen(this, targetScreen);
            Opacity = 1;
            F.bringToFrontOnce(this);
            var vault = CredentialVault.Instance;
            UpdateRecoveryPasswordButton();
            if (vault.HasRecoveryPassword && !vault.IsAutomaticUnlockAvailable && !RecoveryPasswordDialog.ShowRecovery(this, vault)) return;
            Reload();
            Keyboard.Focus(SearchText);
          }));
      };
    }

    private void ApplyTranslations() {
      Title = HeadingText.Text = I18n.T("Password manager");
      SecuritySummaryText.Text = I18n.TLong(new Dictionary<string, string> { { "ko", "로컬에만 저장되며 서버에 정보를 업로드하지 않습니다\n앱 및 자동화에 사용됩니다\n중요한 비밀번호는 별도로 보관하세요" },
        { "en", "Saved locally only; no information is uploaded to a server\nFor apps and automation\nKeep a separate copy of important passwords" },
        { "zh-CN", "仅本机保存，不会向服务器上传任何信息\n用于应用及自动化调用\n重要密码请另行保存" },
        { "zh-TW", "僅在本機保存，不會向伺服器上傳任何資訊\n用於應用程式及自動化呼叫\n重要密碼請另行保存" },
        { "es", "Solo se guarda localmente; no se envía información a ningún servidor\nPara aplicaciones y automatización\nGuarde aparte las contraseñas importantes" },
        { "ja", "ローカル保存のみ、サーバーへの情報送信なし\nアプリと自動化で使用\n重要なパスワードは別途保存してください" },
        { "de", "Nur lokal gespeichert; keine Daten werden an Server übertragen\nFür Anwendungen und Automatisierung\nWichtige Passwörter separat sichern" },
        { "fr", "Enregistrement local uniquement ; aucune information n’est envoyée à un serveur\nPour les applications et l’automatisation\nConservez séparément les mots de passe importants" }
      });
      SearchHintText.Text = I18n.T("Search..."); NameLabel.Text = I18n.T("Name");
      DescriptionLabel.Text = I18n.T("Description (optional)"); SecretLabel.Text = I18n.T("Password / API Key");
      DescriptionHintText.Text = I18n.T("Not encrypted do not enter sensitive information");
      NewButtonText.Text = I18n.T("New password"); SaveButton.Content = I18n.T("Save");
      SaveButton.ToolTip = I18n.T("Save (Ctrl+S)");
      ExportVaultButton.Content = IconFont.exportIcon + " " + I18n.T("Export");
      ImportVaultButton.Content = IconFont.importIcon + " " + I18n.T("Import");
      CopyNameButton.ToolTip = I18n.T("Copy name");
      ToggleSecretButton.ToolTip = I18n.T("Show password");
      CopySecretButton.ToolTip = I18n.T("Copy password");
      EditScriptCredentialButton.Content = I18n.T("Edit");
      EditScriptCredentialButton.ToolTip = I18n.T("Replace this saved script password");
      ScriptSecretHintText.Text = I18n.T("The saved value stays hidden. Click Edit and enter a new value, then Save to replace it.");
      CancelScriptCredentialButton.Content = I18n.T("Cancel");
      UpdateScope();
    }

    private void ApplyIcons() {
      SearchIcon.Text = IconFont.find; AddIcon.Text = IconFont.add;
      CopyNameIcon.Text = CopySecretIcon.Text = IconFont.copy; SeeIcon.Text = IconFont.visible;
    }

    private void UpdateRecoveryPasswordButton() {
      var configured = CredentialVault.Instance.HasRecoveryPassword;
      RecoveryPasswordText.Text = configured
        ? I18n.T("Change master password")
        : I18n.T("Set master password");
      RecoveryPasswordButton.SetResourceReference(Control.ForegroundProperty, configured ? "TextDisabledBrush" : "InputFocusBorderBrush");
      RecoveryPasswordButton.Opacity = configured ? 0.8 : 0.9;
    }

    private void RecoveryPasswordButton_OnClick(object sender, RoutedEventArgs e) {
      if (RecoveryPasswordDialog.Show(this, CredentialVault.Instance)) UpdateRecoveryPasswordButton();
    }

    /// <summary>Exports all global and app-scoped credentials as an encrypted portable package.</summary>
    private void ExportVaultButton_OnClick(object sender, RoutedEventArgs e) {
      var vault = CredentialVault.Instance;
      if (!vault.HasRecoveryPassword && !RecoveryPasswordDialog.Show(this, vault)) return;
      UpdateRecoveryPasswordButton();
      var file = new SaveFileDialog {
        Title = I18n.T("Export password vault"),
        Filter = I18n.T("Fast password vault (*.fastvault)|*.fastvault"),
        DefaultExt = ".fastvault", AddExtension = true, FileName = "fast-passwords.fastvault"
      };
      if (file.ShowDialog(this) != true) return;
      var exportedCount = 0;
      var exported = RecoveryPasswordDialog.ShowNewPassword(this,
        I18n.T("Set migration password"),
        I18n.TLong(new Dictionary<string, string> { { "ko", "이번 내보내기를 위한 별도의 마이그레이션 비밀번호를 설정하세요. 가져올 때 필요합니다. 마이그레이션 비밀번호 유출로 전체 보관함까지 노출되지 않도록 복구용 마스터 비밀번호를 재사용하지 마세요." },
          { "en", "Set a separate migration password for this export; it will be required during import. Do not reuse your recovery master password, so a leaked migration password cannot also expose the entire vault." },
          { "zh-CN", "请为本次导出单独设置迁移密码，导入时需要使用。不要与恢复主密码相同，以免迁移密码泄露后连带影响整个密码库。" },
          { "zh-TW", "請為本次匯出單獨設定遷移密碼，匯入時需要使用。不要與恢復主密碼相同，以免遷移密碼洩露後連帶影響整個密碼庫。" },
          { "es", "Defina una contraseña de migración distinta para esta exportación; será necesaria al importar. No reutilice la contraseña maestra de recuperación para evitar exponer también toda la bóveda." },
          { "ja", "このエクスポート専用の移行パスワードを設定してください。インポート時に必要です。漏えい時に保管庫全体へ影響しないよう、復元用マスターパスワードは使い回さないでください。" },
          { "de", "Legen Sie für diesen Export ein eigenes Migrationskennwort fest; es wird beim Import benötigt. Verwenden Sie nicht das Wiederherstellungskennwort, damit ein Leck nicht zugleich den gesamten Tresor gefährdet." },
          { "fr", "Définissez un mot de passe de migration distinct pour cet export ; il sera requis lors de l’import. Ne réutilisez pas le mot de passe principal de récupération afin qu’une fuite ne compromette pas aussi tout le coffre-fort." }
        }),
        I18n.T("Export"),
        password => exportedCount = vault.ExportPortable(file.FileName, password));
      if (exported) ToastNotification.Show(this,
        string.Format(I18n.T("Exported {0} passwords."), exportedCount), NotificationKind.Success);
    }

    /// <summary>Imports an encrypted package after password and duplicate validation.</summary>
    private void ImportVaultButton_OnClick(object sender, RoutedEventArgs e) {
      var file = fast.controls.NativePathPicker.PickFile(this,
        I18n.T("Import password vault"),
        I18n.T("Fast password vault (*.fastvault)|*.fastvault"));
      if (file == null) return;
      CredentialImportPlan plan = null;
      var unlocked = RecoveryPasswordDialog.ShowPassword(this,
        I18n.T("Unlock import package"),
        I18n.T("Enter the migration password set when this package was exported."),
        I18n.T("Continue"),
        password => plan = CredentialVault.Instance.PreparePortableImport(file, password));
      if (!unlocked || plan == null) return;
      try {
        var conflicts = plan.Entries.Where(item => item.Exists).ToList();
        var choice = conflicts.Count == 0 ? CredentialImportChoice.NewOnly : CredentialImportConflictDialog.Show(this, conflicts);
        if (choice == CredentialImportChoice.Cancel) return;
        var importedCount = CredentialVault.Instance.CommitPortableImport(plan, choice == CredentialImportChoice.Selected);
        UpdateRecoveryPasswordButton(); Reload();
        ToastNotification.Show(this,
          string.Format(I18n.T("Imported {0} passwords."), importedCount), NotificationKind.Success);
      } finally { plan.Clear(); }
    }


    private string DialogTitle => I18n.T("Password manager");
    private string UnavailableText => I18n.T("The credential is unavailable.");

    private void Reload(string selected = null, string appId = "") {
      try {
        _credentials = CredentialVault.Instance.ListAll(); _metadataLoaded = true; ApplyFilter();
        if (selected != null) {
          CredentialList.SelectedItem = _credentials.FirstOrDefault(item => item.Id == selected && item.AppId == appId);
          if (CredentialList.SelectedItem == null) NewButton_OnClick(null, null);
        }
      } catch { _credentials.Clear(); CredentialList.ItemsSource = null; MessageBox.Show(this, UnavailableText, DialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ApplyFilter() {
      var search = (SearchText.Text ?? "").Trim();
      CredentialList.ItemsSource = string.IsNullOrEmpty(search) ? _credentials : _credentials.Where(item => item.MatchesSearch(search)).ToList();
      UpdateSearchHint();
    }

    private void NewButton_OnClick(object sender, RoutedEventArgs e) {
      if (_credentialBusy) return;
      CancelCredentialDraft();
      CredentialList.SelectedItem = null; _selectedId = null; _selectedAppId = "";
      IdText.Clear(); DescriptionText.Clear(); SetSecret(""); UpdateScope(); ClearValidation(); IdText.Focus();
      _formDirty = false;
    }

    private void CredentialList_OnSelectionChanged(object sender, SelectionChangedEventArgs e) {
      var item = CredentialList.SelectedItem as CredentialInfo; if (item == null) return;
      CancelCredentialDraft();
      ClearValidation();
      _selectedId = item.Id; _selectedAppId = item.AppId ?? "";
      IdText.Text = item.Id; DescriptionText.Text = item.Description; UpdateScope();
      // Script selection never decrypts an old value; native replacements use the configuration transaction.
      if (!string.IsNullOrEmpty(_selectedAppId)) { SetSecret(""); _formDirty = false; return; }
      try { SetSecret(CredentialVault.Instance.Get(item.Id)); } catch { SetSecret(""); MessageBox.Show(this, UnavailableText, DialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning); }
      _formDirty = false;
    }

    private void UpdateScope() {
      var scoped = !string.IsNullOrEmpty(_selectedAppId);
      ScopeText.Text = scoped ? I18n.T("Script / app ID") + ": " + CredentialInfo.DisplayScopeId(_selectedAppId) : I18n.T("Global password");
      IdText.IsReadOnly = DescriptionText.IsReadOnly = scoped;
      IdText.IsEnabled = DescriptionText.IsEnabled = !_credentialBusy;
      SecretText.IsEnabled = VisibleSecretText.IsEnabled = !_credentialBusy && (!scoped || _scopedEditing);
      ToggleSecretButton.Visibility = scoped && !_scopedEditing ? Visibility.Collapsed : Visibility.Visible;
      CopySecretButton.Visibility = scoped ? Visibility.Collapsed : Visibility.Visible;
      ToggleSecretButton.IsEnabled = CopySecretButton.IsEnabled = !_credentialBusy;
      ScriptSecretHintText.Visibility = scoped ? Visibility.Visible : Visibility.Collapsed;
      EditScriptCredentialButton.Visibility = scoped && _credentialEdit == null ? Visibility.Visible : Visibility.Collapsed;
      CancelScriptCredentialButton.Visibility = scoped && _scopedEditing ? Visibility.Visible : Visibility.Collapsed;
      SaveButton.Visibility = !scoped || _credentialEdit != null ? Visibility.Visible : Visibility.Collapsed;
      SaveButton.IsEnabled = EditScriptCredentialButton.IsEnabled = CancelScriptCredentialButton.IsEnabled = !_credentialBusy;
    }

    private async void EditScriptCredentialButton_OnClick(object sender, RoutedEventArgs e) {
      if (_credentialBusy || string.IsNullOrEmpty(_selectedAppId) || string.IsNullOrEmpty(_selectedId)) return;
      var appId = _selectedAppId; var field = _selectedId;
      SetCredentialBusy(true);
      try {
        _credentialEdit = await Task.Run(() => ConfigurationRuntimeEffects.BeginCredentialEdit(appId, field));
        if (!_scopedEditing) { SetSecret(""); _formDirty = false; }
        _scopedEditing = true; ClearValidation();
      } catch { ShowSecretError(I18n.T("The original password field or unlocked vault is unavailable. No value was changed.")); }
      finally { SetCredentialBusy(false); }
      if (_credentialEdit != null) SecretText.Focus();
    }

    private void SetCredentialBusy(bool busy) {
      _credentialBusy = busy;
      CredentialList.IsEnabled = SearchText.IsEnabled = NewButton.IsEnabled = RecoveryPasswordButton.IsEnabled =
        ExportVaultButton.IsEnabled = ImportVaultButton.IsEnabled = !busy;
      UpdateScope();
    }

    private void CancelCredentialDraft() {
      var edit = _credentialEdit; _credentialEdit = null; _scopedEditing = false;
      if (edit != null) Task.Run(() => ConfigurationRuntimeEffects.CancelCredentialEdit(edit));
    }

    private void CancelScriptCredentialButton_OnClick(object sender, RoutedEventArgs e) {
      if (_credentialBusy) return;
      CancelCredentialDraft(); SetSecret(""); ClearValidation(); UpdateScope(); EditScriptCredentialButton.Focus();
      _formDirty = false;
    }

    private async Task SaveScriptCredential() {
      var edit = _credentialEdit;
      if (edit == null || edit.AppId != _selectedAppId || edit.Field != _selectedId) return;
      var secret = CurrentSecret();
      if (string.IsNullOrWhiteSpace(secret)) { ShowSecretError(I18n.T("Password is required.")); return; }
      if (secret.Length > 32768 || secret.IndexOf('\0') >= 0) { ShowSecretError(I18n.T("Enter a password of no more than 32768 characters.")); return; }
      SetCredentialBusy(true);
      try {
        var receipt = await Task.Run(() => ConfigurationRuntimeEffects.SaveCredentialEdit(edit, secret));
        _credentialEdit = null; _scopedEditing = false; SetSecret(""); SetCredentialBusy(false); Reload(edit.Field, edit.AppId);
        ToastNotification.Show(this, I18n.T("Saved successfully"), NotificationKind.Success);
        if (receipt.RequiresReload || receipt.RefreshWarning) MessageBox.Show(this,
          I18n.T("The password was saved. Runtime refresh is incomplete; check the script configuration before running it."),
          DialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
      } catch (ConfigurationRuntimeEffects.ConfigurationRuntimeException error) {
        _credentialEdit = null;
        if (error.Code == "COMMIT_OUTCOME_UNKNOWN") {
          _scopedEditing = false; SetSecret(""); SetCredentialBusy(false); Reload(edit.Field, edit.AppId);
          MessageBox.Show(this, I18n.T("The save result is unknown. Reload and check before editing again; this save will not be retried automatically."),
            DialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
        } else ShowSecretError(error.Code == "REVISION_CONFLICT"
          ? I18n.T("Configuration changed. Click Edit again before saving; your entered value is retained.")
          : I18n.T("Save failed. Click Edit again before saving; your entered value is retained."));
      } finally { secret = null; SetCredentialBusy(false); }
    }

    private async void SaveButton_OnClick(object sender, RoutedEventArgs e) {
      if (_credentialBusy || !_formDirty) return;
      if (!string.IsNullOrEmpty(_selectedAppId)) { await SaveScriptCredential(); return; }
      var id = (IdText.Text ?? "").Trim();
      try {
        ClearValidation();
        if (string.IsNullOrEmpty(id)) { ShowNameError(I18n.T("Name is required.")); return; }
        if (id.Length > 200) { ShowNameError(I18n.T("Enter a name of no more than 200 characters.")); return; }
        if ((_selectedId == null || !id.Equals(_selectedId, StringComparison.Ordinal)) && CredentialVault.Instance.Exists(id)) {
          ShowNameError(I18n.T("That name already exists.")); return;
        }
        var secret = CurrentSecret();
        if (string.IsNullOrWhiteSpace(secret)) { ShowSecretError(I18n.T("Password is required.")); return; }
        CredentialVault.Instance.Save(id, DescriptionText.Text, secret);
        if (_selectedId != null && !id.Equals(_selectedId, StringComparison.Ordinal)) CredentialVault.Instance.Delete(_selectedId);
        _selectedId = id; Reload(id);
        ToastNotification.Show(this,
          I18n.T("Saved successfully"), NotificationKind.Success);
      } catch (ArgumentException exception) {
        if (exception.ParamName == "secret") ShowSecretError(I18n.T("Password is required."));
        else ShowNameError(I18n.T("Enter a valid name."));
      } catch { MessageBox.Show(this, UnavailableText, DialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void DeleteItemButton_OnClick(object sender, RoutedEventArgs e) {
      e.Handled = true; var item = (sender as Button)?.Tag as CredentialInfo; if (item == null) return;
      if (_credentialBusy || !string.IsNullOrEmpty(item.AppId)) return;
      if (!ConfirmDialog.Show(this, DialogTitle,
        string.Format(I18n.T("Delete password “{0}”?"), item.Id),
        I18n.T("Delete"),
        I18n.T("Cancel"))) return;
      try { CredentialVault.Instance.Delete(item.Id); if (_selectedId == item.Id) NewButton_OnClick(sender, e); Reload(); } catch { MessageBox.Show(this, UnavailableText, DialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void SearchText_OnTextChanged(object sender, TextChangedEventArgs e) { if (CredentialList != null) ApplyFilter(); }
    private void UpdateSearchHint() => SearchHintText.Visibility = string.IsNullOrEmpty(SearchText.Text) ? Visibility.Visible : Visibility.Collapsed;
    private void DescriptionText_OnTextChanged(object sender, TextChangedEventArgs e) { _formDirty = true; if (DescriptionHintText != null) UpdateDescriptionHint(); }
    private void UpdateDescriptionHint() => DescriptionHintText.Visibility = string.IsNullOrEmpty(DescriptionText.Text) ? Visibility.Visible : Visibility.Collapsed;
    private void IdText_OnTextChanged(object sender, TextChangedEventArgs e) { _formDirty = true; if (NameErrorText != null) NameErrorText.Visibility = Visibility.Collapsed; }
    private void SecretText_OnPasswordChanged(object sender, RoutedEventArgs e) { _formDirty = true; if (SecretErrorText != null) SecretErrorText.Visibility = Visibility.Collapsed; }
    private void VisibleSecretText_OnTextChanged(object sender, TextChangedEventArgs e) { _formDirty = true; if (SecretErrorText != null) SecretErrorText.Visibility = Visibility.Collapsed; }
    private void ClearValidation() { NameErrorText.Visibility = SecretErrorText.Visibility = Visibility.Collapsed; }
    private void ShowNameError(string text) { NameErrorText.Text = text; NameErrorText.Visibility = Visibility.Visible; IdText.Focus(); }
    private void ShowSecretError(string text) { SecretErrorText.Text = text; SecretErrorText.Visibility = Visibility.Visible; if (VisibleSecretText.Visibility == Visibility.Visible) VisibleSecretText.Focus(); else SecretText.Focus(); }
    private void CopyNameButton_OnClick(object sender, RoutedEventArgs e) => Copy(IdText.Text);
    private void CopySecretButton_OnClick(object sender, RoutedEventArgs e) => Copy(CurrentSecret());
    private void Copy(string value) {
      if (string.IsNullOrEmpty(value)) return;
      Clipboard.SetText(value);
      ToastNotification.Show(this,
        I18n.T("Copied successfully"), NotificationKind.Success);
    }
    private string CurrentSecret() => VisibleSecretText.Visibility == Visibility.Visible ? VisibleSecretText.Text : SecretText.Password;
    private void SetSecret(string value) {
      SecretText.Password = value ?? ""; VisibleSecretText.Text = value ?? "";
      VisibleSecretText.Visibility = Visibility.Collapsed; SecretText.Visibility = Visibility.Visible;
      SeeIcon.Text = IconFont.visible;
      ToggleSecretButton.ToolTip = I18n.T("Show password");
    }
    private void ToggleSecretButton_OnClick(object sender, RoutedEventArgs e) {
      var dirty = _formDirty;
      if (SecretText.Visibility == Visibility.Visible) { VisibleSecretText.Text = SecretText.Password; SecretText.Visibility = Visibility.Collapsed; VisibleSecretText.Visibility = Visibility.Visible; VisibleSecretText.Focus(); VisibleSecretText.CaretIndex = VisibleSecretText.Text.Length; } else { SecretText.Password = VisibleSecretText.Text; VisibleSecretText.Visibility = Visibility.Collapsed; SecretText.Visibility = Visibility.Visible; SecretText.Focus(); }
      SeeIcon.Text = VisibleSecretText.Visibility == Visibility.Visible ? IconFont.hidden : IconFont.visible;
      ToggleSecretButton.ToolTip = VisibleSecretText.Visibility == Visibility.Visible ? I18n.T("Hide password") : I18n.T("Show password");
      _formDirty = dirty;
    }
    private void Window_OnKeyUp(object sender, KeyEventArgs e) {
      if (e.Key != Key.Escape || _credentialBusy) return;
      if (_scopedEditing) CancelScriptCredentialButton_OnClick(sender, e); else Close();
    }

    /// <summary>Navigates filtered credentials from search and moves through form actions.</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e) {
      if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) {
        e.Handled = true;
        SaveButton_OnClick(sender, new RoutedEventArgs());
        return;
      }
      if (SearchText.IsKeyboardFocused && Keyboard.Modifiers == ModifierKeys.None &&
          (e.Key == Key.Up || e.Key == Key.Down) && CredentialList.Items.Count > 0) {
        var selectedIndex = CredentialList.SelectedIndex;
        CredentialList.SelectedIndex = selectedIndex < 0 ? (e.Key == Key.Down ? 0 : CredentialList.Items.Count - 1)
          : Math.Max(0, Math.Min(CredentialList.Items.Count - 1, selectedIndex + (e.Key == Key.Down ? 1 : -1)));
        CredentialList.ScrollIntoView(CredentialList.SelectedItem);
        e.Handled = true;
        return;
      }
      if (e.Key != Key.Tab || (Keyboard.Modifiers & ~ModifierKeys.Shift) != ModifierKeys.None) return;
      var order = string.IsNullOrEmpty(_selectedAppId) ? new IInputElement[] { SearchText, NewButton, IdText,
        VisibleSecretText.Visibility == Visibility.Visible ? (IInputElement)VisibleSecretText : SecretText,
        DescriptionText, SaveButton } : _scopedEditing ? new IInputElement[] { SearchText, NewButton, IdText,
        VisibleSecretText.Visibility == Visibility.Visible ? (IInputElement)VisibleSecretText : SecretText, DescriptionText,
        CancelScriptCredentialButton, _credentialEdit == null ? (IInputElement)EditScriptCredentialButton : SaveButton }
        : new IInputElement[] { SearchText, NewButton, IdText, DescriptionText, EditScriptCredentialButton };
      var index = Array.IndexOf(order, Keyboard.FocusedElement);
      var next = index + (Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1);
      if (index < 0 || next < 0 || next >= order.Length) return;
      Keyboard.Focus(order[next]);
      e.Handled = true;
    }

    /// <summary>Matches the window shell to its maximized state.</summary>
    private void UpdateMaximizeButton() {
      var maximized = WindowState == WindowState.Maximized;
      CredentialShadow.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
      CredentialSurface.Margin = maximized ? new Thickness(0) : new Thickness(12);
      CredentialSurface.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(8);
      CredentialSidebar.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(8, 0, 0, 8);
      TitleActions.Margin = maximized ? new Thickness(0) : new Thickness(0, 12, 12, 0);
      ResizeHandles.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Resizes the window from its sides and corners.</summary>
    private void Resize_DragDelta(object sender, DragDeltaEventArgs e) {
      if (WindowState != WindowState.Normal) return;
      var edge = (string)((Thumb)sender).Tag;
      if (edge.Contains("L")) {
        var delta = Math.Min(e.HorizontalChange, ActualWidth - MinWidth);
        Left += delta; Width = ActualWidth - delta;
      } else if (edge.Contains("R")) Width = Math.Max(MinWidth, ActualWidth + e.HorizontalChange);
      if (edge.Contains("T")) {
        var delta = Math.Min(e.VerticalChange, ActualHeight - MinHeight);
        Top += delta; Height = ActualHeight - delta;
      } else if (edge.Contains("B")) Height = Math.Max(MinHeight, ActualHeight + e.VerticalChange);
    }

    /// <summary>Handles title dragging and double-click maximization.</summary>
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
      var header = (UIElement)sender;
      if (e.ClickCount == 2) {
        headerDragStart = null;
        header.ReleaseMouseCapture();
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
      } else if (e.LeftButton == MouseButtonState.Pressed) {
        headerDragStart = e.GetPosition(header);
        header.CaptureMouse();
      }
      e.Handled = true;
    }

    /// <summary>Starts moving after the pointer leaves the click threshold.</summary>
    private void Header_MouseMove(object sender, MouseEventArgs e) {
      if (headerDragStart == null || e.LeftButton != MouseButtonState.Pressed || WindowState != WindowState.Normal) return;
      var header = (UIElement)sender;
      var point = e.GetPosition(header);
      if (Math.Abs(point.X - headerDragStart.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
          Math.Abs(point.Y - headerDragStart.Value.Y) < SystemParameters.MinimumVerticalDragDistance) return;
      headerDragStart = null;
      header.ReleaseMouseCapture();
      DragMove();
      e.Handled = true;
    }

    /// <summary>Ends a title click without moving the window.</summary>
    private void Header_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
      headerDragStart = null;
      ((UIElement)sender).ReleaseMouseCapture();
      e.Handled = true;
    }


  }
}
