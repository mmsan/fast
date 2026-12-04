using System.Linq;
using System.Windows;
using System.Windows.Input;

namespace fast {
  /// <summary>Displays a themed confirmation dialog.</summary>
  public partial class ConfirmDialog : Window {
    private ConfirmDialog(string title, string message, string confirmText, string cancelText) {
      InitializeComponent();
      Title = TitleText.Text = title;
      MessageText.Text = message;
      ConfirmButton.Content = confirmText;
      CancelButton.Content = cancelText;
    }

    /// <summary>Shows a modal confirmation dialog and returns true when confirmed.</summary>
    public static bool Show(Window owner, string title, string message, string confirmText, string cancelText, bool confirmIsDefault = true, bool focusCancel = false) {
      var dialog = new ConfirmDialog(title, message, confirmText, cancelText) { Owner = owner };
      dialog.ConfirmButton.IsDefault = confirmIsDefault && !focusCancel;
      dialog.CancelButton.IsDefault = !confirmIsDefault || focusCancel;
      if (focusCancel) {
        if (owner == null) dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Loaded += (_, __) => {
          FocusManager.SetFocusedElement(dialog, dialog.CancelButton);
          dialog.CancelButton.Focus();
          Keyboard.Focus(dialog.CancelButton);
        };
        dialog.PreviewKeyDown += (_, e) => {
          if (e.Key == Key.Escape) { e.Handled = true; dialog.DialogResult = false; }
        };
      }
      InputHook.RequireManualInput(dialog);
      return dialog.ShowDialog() == true;
    }

    /// <summary>Shows a localized Yes/No prompt, initially focused on No.</summary>
    internal static bool ShowYesNo(string title, string message) {
      return CreateMessage(title, message, I18n.T("Yes"), I18n.T("No")).ShowDialog() == true;
    }

    /// <summary>Shows a localized, modal acknowledgement.</summary>
    internal static void ShowNotice(string title, string message) {
      CreateMessage(title, message, I18n.T("OK"), null).ShowDialog();
    }

    /// <summary>Keeps the active modal owner and bounds the height of long reviews.</summary>
    private static ConfirmDialog CreateMessage(string title, string message, string confirmText, string cancelText) {
      var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive);
      var dialog = new ConfirmDialog(title, message, confirmText, cancelText) {
        Owner = owner,
        WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
      };
      dialog.MessageScroll.MaxHeight = SystemParameters.WorkArea.Height * 0.6;
      if (cancelText == null) {
        dialog.CancelButton.Visibility = Visibility.Collapsed;
        dialog.ConfirmButton.IsCancel = true;
      } else {
        dialog.ConfirmButton.IsDefault = false;
        dialog.CancelButton.IsDefault = true;
        InputHook.RequireManualInput(dialog);
      }
      FocusManager.SetFocusedElement(dialog, cancelText == null ? dialog.ConfirmButton : dialog.CancelButton);
      return dialog;
    }

    private void ConfirmButton_OnClick(object sender, RoutedEventArgs e) { DialogResult = true; }
    private void CancelButton_OnClick(object sender, RoutedEventArgs e) { DialogResult = false; }
  }
}
