using System;
using System.Windows;
using System.Windows.Controls;

namespace fast.controls {
  /// <summary>Reusable minimize, maximize, and close actions for borderless windows.</summary>
  public partial class WindowTitleButtons : UserControl {
    private Window window;
    private string locale;
    public event EventHandler CloseRequested;

    /// <summary>Creates the window controls and follows the owning window's state.</summary>
    public WindowTitleButtons() {
      InitializeComponent();

      Loaded += (_, __) => {
        if (locale == null) locale = Settings.Locale;
        window = Window.GetWindow(this);
        if (window != null) window.StateChanged += Window_StateChanged;
        UpdateTooltips();
      };
      Unloaded += (_, __) => {
        if (window != null) window.StateChanged -= Window_StateChanged;
        window = null;
      };
    }

    /// <summary>Sets the language used by the three action tooltips.</summary>
    public string Locale {
      get => locale;
      set { locale = value; UpdateTooltips(); }
    }

    /// <summary>Refreshes the maximize tooltip after the owning window changes state.</summary>
    private void Window_StateChanged(object sender, EventArgs e) {
      UpdateTooltips();
    }

    /// <summary>Sets localized names for the window actions.</summary>
    private void UpdateTooltips() {
      var index = Array.IndexOf(new[] { "en", "zh-CN", "zh-TW", "es", "ja", "de", "fr", "ko" }, I18n.NormalizeLocale(locale));
      if (index < 0) index = 0;
      MinimizeButton.ToolTip = new[] { "Minimize", "最小化", "最小化", "Minimizar", "最小化", "Minimieren", "Réduire", "최소화" }[index];
      CloseButton.ToolTip = new[] { "Close", "关闭", "關閉", "Cerrar", "閉じる", "Schließen", "Fermer", "닫기" }[index];
      MaximizeButton.ToolTip = (window?.WindowState == WindowState.Maximized
        ? new[] { "Restore", "还原", "還原", "Restaurar", "元に戻す", "Wiederherstellen", "Restaurer", "이전 크기로" }
        : new[] { "Maximize", "最大化", "最大化", "Maximizar", "最大化", "Maximieren", "Agrandir", "최대화" })[index];
    }

    /// <summary>Minimizes the owning window.</summary>
    private void Minimize_Click(object sender, RoutedEventArgs e) {
      if (window != null) window.WindowState = WindowState.Minimized;
    }

    /// <summary>Toggles the owning window between maximized and normal size.</summary>
    private void Maximize_Click(object sender, RoutedEventArgs e) {
      if (window != null) window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    /// <summary>Lets the owner approve closing, or closes directly when no handler is registered.</summary>
    private void Close_Click(object sender, RoutedEventArgs e) {
      if (CloseRequested != null) CloseRequested(this, EventArgs.Empty);
      else window?.Close();
    }
  }
}
