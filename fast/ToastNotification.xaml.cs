using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using fast.utils;

namespace fast {
  public enum NotificationKind { Normal, Success, Error }

  /// <summary>Shows a reusable non-blocking notification relative to an owner window.</summary>
  public partial class ToastNotification : Window {
    private readonly Window _owner;
    private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };

    private ToastNotification(Window owner, string message, NotificationKind kind) {
      InitializeComponent(); _owner = owner; Owner = owner; MessageText.Text = message;
      MessageText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, kind == NotificationKind.Success
        ? "NotificationSuccessBrush" : kind == NotificationKind.Error ? "NotificationErrorBrush" : "NotificationNormalBrush");
      Loaded += (sender, args) => { Reposition(); ToastSurface.Visibility = Visibility.Visible; };
      owner.LocationChanged += Owner_OnLayoutChanged;
      owner.SizeChanged += Owner_OnLayoutChanged;
      _timer.Tick += Timer_OnTick;
      Closed += ToastNotification_OnClosed;
    }

    /// <summary>Displays a notification above the center of the supplied window for five seconds.</summary>
    public static void Show(Window owner, string message, NotificationKind kind = NotificationKind.Normal) {
      if (owner == null || string.IsNullOrWhiteSpace(message)) return;
      var notification = new ToastNotification(owner, message, kind);
      notification.Show(); notification._timer.Start();
    }

    /// <summary>Keeps the notification positioned relative to its owner.</summary>
    private void Owner_OnLayoutChanged(object sender, EventArgs e) => Reposition();

    /// <summary>Centers the notification horizontally in the upper portion of its owner.</summary>
    private void Reposition() {
      var ownerRect = new WindowApi.RECT();
      var notificationRect = new WindowApi.RECT();
      var ownerHandle = new WindowInteropHelper(_owner).Handle;
      var notificationHandle = new WindowInteropHelper(this).Handle;
      if (ownerHandle == IntPtr.Zero || notificationHandle == IntPtr.Zero ||
          !WindowApi.GetWindowRect(ownerHandle, ref ownerRect) || !WindowApi.GetWindowRect(notificationHandle, ref notificationRect)) return;
      var width = notificationRect.Right - notificationRect.Left;
      var height = notificationRect.Bottom - notificationRect.Top;
      var left = ownerRect.Left + (ownerRect.Right - ownerRect.Left - width) / 2;
      var top = ownerRect.Top + (int)Math.Max(28, (ownerRect.Bottom - ownerRect.Top) * 0.18 - height / 2.0);
      SetWindowPos(notificationHandle, IntPtr.Zero, left, top, 0, 0, 0x0001 | 0x0004 | 0x0010);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    /// <summary>Closes the notification when its display time expires.</summary>
    private void Timer_OnTick(object sender, EventArgs e) { _timer.Stop(); Close(); }

    /// <summary>Releases owner event handlers when the notification closes.</summary>
    private void ToastNotification_OnClosed(object sender, EventArgs e) {
      _timer.Stop(); _owner.LocationChanged -= Owner_OnLayoutChanged; _owner.SizeChanged -= Owner_OnLayoutChanged;
    }
  }
}
