using System.Collections.Generic;
using System.Linq;
using System.Windows;
using fast.cmds;

namespace fast.tools {
  internal enum CredentialImportChoice { Cancel, NewOnly, Selected }

  /// <summary>Collects explicit overwrite choices for duplicate imported credentials.</summary>
  public partial class CredentialImportConflictDialog : Window {
    private readonly List<CredentialImportEntry> _conflicts;
    internal CredentialImportChoice Choice { get; private set; }

    private CredentialImportConflictDialog(List<CredentialImportEntry> conflicts) {
      InitializeComponent(); _conflicts = conflicts; ConflictList.ItemsSource = conflicts;
      Title = TitleText.Text = I18n.T("Duplicate passwords");
      MessageText.Text = I18n.TLong(new Dictionary<string, string> { { "ko", "덮어쓰기를 허용할 중복 항목을 선택하세요. 선택하지 않은 중복 항목은 변경되지 않습니다." },
        { "en", "Select the duplicate entries that may be overwritten. Unselected duplicates are never changed." },
        { "zh-CN", "请选择允许覆盖的重复项。未选中的重复项不会被修改。" },
        { "zh-TW", "請選擇允許覆蓋的重複項目。未選中的項目不會被修改。" },
        { "es", "Seleccione los duplicados que se pueden sobrescribir." },
        { "ja", "上書きを許可する重複項目を選択してください。" },
        { "de", "Wählen Sie die zu überschreibenden Duplikate aus." },
        { "fr", "Sélectionnez les doublons à remplacer." }
      });
      SelectAllCheckBox.Content = I18n.T("Select all");
      CancelButton.Content = I18n.T("Cancel");
      ImportButton.Content = I18n.T("Import");
    }

    /// <summary>Shows duplicate choices and returns the requested import mode.</summary>
    internal static CredentialImportChoice Show(Window owner, List<CredentialImportEntry> conflicts) {
      var dialog = new CredentialImportConflictDialog(conflicts) { Owner = owner };
      return dialog.ShowDialog() == true ? dialog.Choice : CredentialImportChoice.Cancel;
    }

    /// <summary>Selects or clears every duplicate without submitting the import.</summary>
    private void SelectAllCheckBox_OnClick(object sender, RoutedEventArgs e) {
      foreach (var item in _conflicts) item.IsSelected = SelectAllCheckBox.IsChecked == true;
      ConflictList.Items.Refresh();
    }

    /// <summary>Updates whether explicit overwrite is available.</summary>
    private void ConflictCheckBox_OnClick(object sender, RoutedEventArgs e) {
      SelectAllCheckBox.IsChecked = _conflicts.All(item => item.IsSelected);
    }

    /// <summary>Imports new entries and explicitly selected duplicates.</summary>
    private void ImportButton_OnClick(object sender, RoutedEventArgs e) {
      if (_conflicts.Any(item => item.IsSelected)) Choice = CredentialImportChoice.Selected;
      else {
        var confirmed = ConfirmDialog.Show(this, TitleText.Text,
          I18n.TLong(new Dictionary<string, string> { { "ko", "선택한 중복 항목이 없습니다. 모든 중복 항목을 무시하고 새 비밀번호만 가져올까요?" },
            { "en", "No duplicate entries are selected. Ignore all duplicates and import only new passwords?" },
            { "zh-CN", "没有选择任何重复项。是否忽略所有重复项，只导入未重复的密码？" },
            { "zh-TW", "沒有選擇任何重複項目。是否忽略所有重複項目，只匯入未重複的密碼？" },
            { "es", "No hay duplicados seleccionados. ¿Ignorar todos los duplicados e importar solo las contraseñas nuevas?" },
            { "ja", "重複項目が選択されていません。すべて無視して新しいパスワードだけをインポートしますか？" },
            { "de", "Es sind keine Duplikate ausgewählt. Alle Duplikate ignorieren und nur neue Passwörter importieren?" },
            { "fr", "Aucun doublon n’est sélectionné. Ignorer tous les doublons et importer uniquement les nouveaux mots de passe ?" }
          }),
          I18n.T("OK"),
          I18n.T("Cancel"));
        if (!confirmed) return;
        Choice = CredentialImportChoice.NewOnly;
      }
      DialogResult = true;
    }

    /// <summary>Cancels the complete import operation.</summary>
    private void CancelButton_OnClick(object sender, RoutedEventArgs e) { Choice = CredentialImportChoice.Cancel; DialogResult = false; }
  }
}
