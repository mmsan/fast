using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using fast.cmds;

namespace fast.tools {
  /// <summary>Collects and validates a recovery master password.</summary>
  public partial class RecoveryPasswordDialog : Window {
    private readonly bool _recovery;
    private bool _busy;
    private bool _closeWhenIdle;
    private static RecoveryPasswordDialog _activeBackupDialog;
    private string _operationError;
    private readonly Action<SecureString, SecureString> _submit;

    private RecoveryPasswordDialog(bool changing, bool recovery, Action<SecureString, SecureString> submit) {
      InitializeComponent(); _recovery = recovery; _submit = submit;
#if !FAST_RECOVERY_INPUT_TEST
      InputHook.RequireManualInput(this);
#endif
      Closing += (_, e) => { if (_busy) e.Cancel = true; };
      Title = TitleText.Text = recovery
        ? I18n.T("Recover password vault")
        : changing ? I18n.T("Change master password")
        : I18n.T("Set master password");
      PurposeText.Text = recovery
        ? I18n.TLong(new Dictionary<string, string> { { "ko", "자동 잠금 해제를 사용할 수 없습니다. 현재 Windows 설치에서 접근 권한을 복원하려면 복구용 마스터 비밀번호를 입력하세요." },
          { "en", "Automatic unlocking is unavailable. Enter the recovery master password to restore access on this Windows installation." },
          { "zh-CN", "自动解锁不可用。请输入恢复主密码，以便在当前 Windows 系统中恢复访问。" },
          { "zh-TW", "自動解鎖無法使用。請輸入恢復主密碼，以便在目前 Windows 系統中恢復存取。" },
          { "es", "El desbloqueo automático no está disponible. Introduzca la contraseña maestra de recuperación." },
          { "ja", "自動ロック解除を利用できません。復元用マスターパスワードを入力してください。" },
          { "de", "Automatisches Entsperren ist nicht verfügbar. Geben Sie das Wiederherstellungskennwort ein." },
          { "fr", "Le déverrouillage automatique est indisponible. Saisissez le mot de passe de récupération." }
        })
        : I18n.TLong(new Dictionary<string, string> {
          { "en", "This master password protects password recovery and new configuration backups. Existing backup files remain unchanged and still require the password used when they were created. Keep those passwords safe." },
          { "zh-CN", "此主密码用于密码恢复和之后新建的配置备份。已有备份文件保持不变，恢复时仍需使用创建备份时的主密码。请妥善保管这些密码。" },
          { "zh-TW", "此主密碼用於密碼復原及之後新建的設定備份。既有備份檔案保持不變，復原時仍須使用建立備份時的主密碼。請妥善保管這些密碼。" },
          { "es", "Esta contraseña maestra protege la recuperación de contraseñas y las nuevas copias de configuración. Las copias existentes no cambian y siguen requiriendo la contraseña con la que se crearon. Conserve esas contraseñas." },
          { "ja", "このマスターパスワードはパスワードの復元と今後作成する設定バックアップに使用します。既存のバックアップは変更されず、復元には作成時のパスワードが必要です。それぞれのパスワードを安全に保管してください。" },
          { "de", "Dieses Masterpasswort schützt die Passwortwiederherstellung und neue Konfigurationssicherungen. Bestehende Sicherungsdateien bleiben unverändert und benötigen weiterhin das bei ihrer Erstellung verwendete Passwort. Bewahren Sie diese Passwörter sicher auf." },
          { "fr", "Ce mot de passe maître protège la récupération des mots de passe et les nouvelles sauvegardes de configuration. Les sauvegardes existantes restent inchangées et nécessitent toujours le mot de passe utilisé lors de leur création. Conservez ces mots de passe en lieu sûr." },
          { "ko", "이 마스터 비밀번호는 비밀번호 복구와 앞으로 생성할 구성 백업을 보호합니다. 기존 백업 파일은 변경되지 않으며 복구하려면 생성 당시의 비밀번호가 필요합니다. 각 비밀번호를 안전하게 보관하세요." }
        });
      if (!recovery) _operationError = I18n.T("The password vault is unavailable or a backup/recovery operation is pending.");
      CurrentLabel.Text = I18n.T("Recovery master password");
      NewLabel.Text = I18n.T("New master password");
      ConfirmLabel.Text = I18n.T("Confirm master password");
      ConfirmButton.Content = recovery ? I18n.T("Recover") : I18n.T("Save");
      CancelButton.Content = I18n.T("Cancel");
      CurrentPanel.Visibility = recovery ? Visibility.Visible : Visibility.Collapsed;
      NewPanel.Visibility = ConfirmPanel.Visibility = recovery ? Visibility.Collapsed : Visibility.Visible;
      Loaded += (s, e) => { if (CurrentPanel.Visibility == Visibility.Visible) CurrentPassword.Focus(); else NewPassword.Focus(); };
    }

    /// <summary>Shows the setup or change dialog.</summary>
    internal static bool Show(Window owner, CredentialVault vault) {
      var changing = vault.HasRecoveryPassword;
      var dialog = new RecoveryPasswordDialog(changing, false, (ignored, value) => vault.SetRecoveryPassword(value)) { Owner = owner };
      return dialog.ShowDialog() == true;
    }

    /// <summary>Shows the recovery dialog.</summary>
    internal static bool ShowRecovery(Window owner, CredentialVault vault) {
      var dialog = new RecoveryPasswordDialog(false, true, (password, ignored) => vault.Recover(password)) { Owner = owner };
      return dialog.ShowDialog() == true;
    }

    /// <summary>Existing recovery UI with a session-checked submit action owned by the Host.</summary>
    internal static bool ShowRecovery(Window owner, Action<SecureString> submit) {
      var dialog = new RecoveryPasswordDialog(false, true, (password, ignored) => submit(password)) { Owner = owner };
      return dialog.ShowDialog() == true;
    }

    /// <summary>Prompts for one migration password and runs the supplied protected action.</summary>
    internal static bool ShowPassword(Window owner, string title, string purpose, string confirmText, Action<SecureString> submit, string operationError = null) {
      var dialog = new RecoveryPasswordDialog(false, true, (password, ignored) => submit(password)) { Owner = owner, _operationError = operationError };
      dialog.Title = dialog.TitleText.Text = title;
      dialog.PurposeText.Text = purpose;
      dialog.CurrentLabel.Text = I18n.T("Migration password");
      dialog.ConfirmButton.Content = confirmText;
      return dialog.ShowDialog() == true;
    }

    /// <summary>Prompts for and confirms a new password without creating a managed string.</summary>
    internal static bool ShowNewPassword(Window owner, string title, string purpose, string confirmText, Action<SecureString> submit, string operationError = null) {
      var dialog = new RecoveryPasswordDialog(false, false, (ignored, password) => submit(password)) { Owner = owner, _operationError = operationError };
      dialog.Title = dialog.TitleText.Text = title;
      dialog.PurposeText.Text = purpose;
      dialog.NewLabel.Text = I18n.T("Migration password");
      dialog.ConfirmLabel.Text = I18n.T("Confirm migration password");
      dialog.ConfirmButton.Content = confirmText;
      return dialog.ShowDialog() == true;
    }

    /// <summary>Shows the shared two-field master-password editor for an authorized backup request.</summary>
    internal static bool ShowBackupPasswordManagement(Window owner, bool changing, Action<SecureString, SecureString> submit, CancellationToken cancellation) {
      var dialog = new RecoveryPasswordDialog(changing, false, submit) { Owner = owner };
      return ShowBackupDialog(dialog, cancellation);
    }

        internal static bool ShowBackupSetup(Window owner, Action<SecureString, SecureString> submit, CancellationToken cancellation = default(CancellationToken)) {
      var dialog = new RecoveryPasswordDialog(false, false, submit) { Owner = owner };
      dialog.PurposeText.Text = I18n.TLong(new Dictionary<string, string> {
        { "en", "Set the password manager’s master recovery password. Configuration backups reuse this master password; no separate backup password is created." },
        { "zh-CN", "设置密码管理器的主恢复密码。配置备份复用此主密码，不会创建另一个备份密码。" },
        { "zh-TW", "設定密碼管理器的主要復原密碼。設定備份會重用此主密碼，不會建立另一個備份密碼。" },
        { "es", "Defina la contraseña maestra de recuperación del gestor de contraseñas. Las copias de configuración reutilizan esta contraseña; no se crea otra contraseña de copia." },
        { "ja", "パスワード管理の復元用マスターパスワードを設定してください。設定のバックアップにもこのパスワードを使用し、別のバックアップ用パスワードは作成しません。" },
        { "de", "Legen Sie das Master-Wiederherstellungspasswort der Passwortverwaltung fest. Konfigurationssicherungen verwenden dasselbe Masterpasswort; es wird kein separates Sicherungspasswort erstellt." },
        { "fr", "Définissez le mot de passe maître de récupération du gestionnaire de mots de passe. Les sauvegardes de configuration réutilisent ce mot de passe ; aucun mot de passe de sauvegarde distinct n’est créé." },
        { "ko", "비밀번호 관리자의 마스터 복구 비밀번호를 설정하세요. 구성 백업에도 이 마스터 비밀번호를 사용하며 별도의 백업 비밀번호는 생성하지 않습니다." }
      });
      return ShowBackupDialog(dialog, cancellation);
    }

    internal static bool ShowBackupRecovery(Window owner, Action<SecureString> submit, CancellationToken cancellation) {
      var dialog = new RecoveryPasswordDialog(false, true, (password, ignored) => submit(password)) { Owner = owner };
      return ShowBackupDialog(dialog, cancellation);
    }

    /// <summary>Uses the existing master password to restore settings directly from the retained database.</summary>
    internal static bool ShowAutomaticSettingsRecovery(Window owner, Action<SecureString> submit, CancellationToken cancellation, bool enrolling = false, Action selectBackup = null) {
      var dialog = new RecoveryPasswordDialog(false, true, (password, ignored) => submit(password)) { Owner = owner };
      dialog.Title = dialog.TitleText.Text = enrolling ? I18n.T("Verify recovery master password") : I18n.T("Recover settings automatically");
      dialog.PurposeText.Text = enrolling
        ? I18n.T("Verify your existing master password once to enable automatic settings recovery for this database.")
        : I18n.T("Enter your master password to restore settings and unlock script passwords from this database.");
      if (!enrolling && selectBackup != null) {
        dialog.AlternativeButton.Content = I18n.TLong(new Dictionary<string, string> {
          { "en", "Choose backup file" }, { "zh-CN", "选择备份文件" }, { "zh-TW", "選擇備份檔案" },
          { "es", "Elegir copia" }, { "ja", "バックアップを選択" }, { "de", "Sicherung wählen" },
          { "fr", "Choisir une sauvegarde" }, { "ko", "백업 파일 선택" }
        });
        dialog.AlternativeButton.Visibility = Visibility.Visible;
        dialog.AlternativeButton.Click += (_, __) => { selectBackup(); dialog.DialogResult = false; };
      }
      return ShowBackupDialog(dialog, cancellation);
    }

    /// <summary>Reuses the existing manual SecureString entry; never asks for a second backup password.</summary>
    internal static bool ShowBackupMasterPassword(Window owner, bool historic, Action<SecureString> submit, CancellationToken cancellation = default(CancellationToken)) {
      var dialog = new RecoveryPasswordDialog(false, true, (password, ignored) => submit(password)) { Owner = owner };
      dialog.Title = dialog.TitleText.Text = historic ? "恢复配置备份" : "验证主恢复密码";
      dialog.PurposeText.Text = historic
        ? "请输入创建此备份时的主恢复密码。历史备份可能使用以前的主恢复密码；本次操作不会更改当前主密码。"
        : "首次准备本机备份，或本机备份密钥暂不可用时，需要验证已有主恢复密码。验证后会继续导出，正常情况下无需每次输入。";
      dialog.CurrentLabel.Text = historic ? "创建此备份时的主恢复密码" : "主恢复密码";
      dialog.ConfirmButton.Content = historic ? "解锁并预览" : "验证并导出";
      dialog._operationError = "主恢复密码不正确，或备份/本机保护不可用。操作未完成。";
      return ShowBackupDialog(dialog, cancellation);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>Keep a web-requested native prompt reachable and retire expired requests without interrupting protected work.</summary>
    private static bool ShowBackupDialog(RecoveryPasswordDialog dialog, CancellationToken cancellation) {
      cancellation.ThrowIfCancellationRequested();
      if (_activeBackupDialog != null && _activeBackupDialog.IsVisible) {
        _activeBackupDialog.Activate();
        return false;
      }
      if (dialog.Owner == null) {
        var foreground = GetForegroundWindow();
        if (foreground != IntPtr.Zero) new WindowInteropHelper(dialog).Owner = foreground;
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.ShowInTaskbar = true;
      }
      Action cancel = () => {
        if (!dialog.IsVisible) return;
        if (dialog._busy) dialog._closeWhenIdle = true;
        else dialog.DialogResult = false;
      };
      dialog.Loaded += (_, __) => {
        if (cancellation.IsCancellationRequested) { cancel(); return; }
        // A transient raise makes the requested prompt visible; never leave it globally topmost.
        dialog.Topmost = true;
        try { dialog.Activate(); } finally { dialog.Topmost = false; }
      };
      _activeBackupDialog = dialog;
      try {
        using (cancellation.Register(() => {
          if (!dialog.Dispatcher.HasShutdownStarted && !dialog.Dispatcher.HasShutdownFinished)
            dialog.Dispatcher.BeginInvoke(cancel);
        })) return dialog.ShowDialog() == true;
      } finally {
        if (ReferenceEquals(_activeBackupDialog, dialog)) _activeBackupDialog = null;
      }
    }

    public void ShowError(string message) { ErrorText.Text = message; ErrorText.Visibility = Visibility.Visible; }

    private async void ConfirmButton_OnClick(object sender, RoutedEventArgs e) {
      if (_busy) return;
      ErrorText.Visibility = Visibility.Collapsed;
      if (_recovery) { if (CurrentPassword.SecurePassword.Length == 0) { ShowError(I18n.T("Enter the recovery master password.")); return; } }
      else if (NewPassword.SecurePassword.Length == 0) { ShowError(I18n.T("Enter a master password.")); return; }
      else {
        using (var password = NewPassword.SecurePassword) using (var confirmation = ConfirmPassword.SecurePassword)
          if (!SamePassword(password, confirmation)) { ShowError(I18n.T("The passwords do not match.")); return; }
      }
      SetBusy(true);
      try {
        using (var current = CurrentPassword.SecurePassword) using (var password = NewPassword.SecurePassword)
          await Task.Run(() => _submit(current, password));
      }
      catch { ShowError(_operationError ?? I18n.T("The master password is incorrect or the password vault is unavailable.")); return; }
      finally { SetBusy(false); }
      if (_closeWhenIdle) return;
      CurrentPassword.Clear(); NewPassword.Clear(); ConfirmPassword.Clear();
      DialogResult = true;
    }

    /// <summary>Prevents editing, duplicate submission or dismissal while protected work runs.</summary>
    private void SetBusy(bool busy) {
      _busy = busy;
      BusyText.Text = _recovery ? I18n.T("Recovering… Please wait.") : I18n.T("Saving… Please wait.");
      BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
      ConfirmButton.IsEnabled = CancelButton.IsEnabled = !busy;
      AlternativeButton.IsEnabled = !busy;
      CurrentPassword.IsEnabled = NewPassword.IsEnabled = ConfirmPassword.IsEnabled = !busy;
      if (!busy && _closeWhenIdle) {
        CurrentPassword.Clear(); NewPassword.Clear(); ConfirmPassword.Clear();
        DialogResult = false;
      }
    }

    /// <summary>Compares two secure password buffers and clears their temporary unmanaged copies.</summary>
    private static bool SamePassword(SecureString left, SecureString right) {
      if (left.Length != right.Length) return false;
      var a = IntPtr.Zero; var b = IntPtr.Zero;
      try {
        a = Marshal.SecureStringToGlobalAllocUnicode(left); b = Marshal.SecureStringToGlobalAllocUnicode(right);
        var different = 0;
        for (var i = 0; i < left.Length; i++) different |= Marshal.ReadInt16(a, i * 2) ^ Marshal.ReadInt16(b, i * 2);
        return different == 0;
      } finally {
        if (a != IntPtr.Zero) Marshal.ZeroFreeGlobalAllocUnicode(a);
        if (b != IntPtr.Zero) Marshal.ZeroFreeGlobalAllocUnicode(b);
      }
    }
  }
}
