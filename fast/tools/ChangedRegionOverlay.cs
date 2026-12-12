using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using fast.utils;
using PixelRectangle = System.Drawing.Rectangle;

namespace fast.tools {
  /// <summary>Shows only a red outline without activating, blocking input, or covering window content.</summary>
  internal sealed class ChangedRegionOverlay : Window {
    private const int ExtendedStyle = -20;
    private const int ClickThrough = 0x20;
    private const int NoActivate = 0x08000000;
    private const uint PositionWithoutActivating = 0x10;
    private static ChangedRegionOverlay active;
    private readonly TaskCompletionSource<bool> closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Creates a transparent border on the Host's UI dispatcher.</summary>
    private ChangedRegionOverlay() {
      WindowStyle = WindowStyle.None;
      ResizeMode = ResizeMode.NoResize;
      AllowsTransparency = true;
      Background = Brushes.Transparent;
      ShowActivated = false;
      ShowInTaskbar = false;
      Topmost = true;
      Width = Height = 1;
      Content = new Border { BorderBrush = Brushes.Red, BorderThickness = new Thickness(2) };
      Closed += (_, _) => {
        Interlocked.CompareExchange(ref active, null, this);
        closed.TrySetResult(true);
      };
    }

    /// <summary>Waits for the existing Host mouse hook to dismiss the preview and honors RPC cancellation.</summary>
    internal static async Task<bool> ShowAsync(PixelRectangle bounds, Func<bool> canShow, CancellationToken cancellation) {
      var preview = await F.UIDispatcher.InvokeAsync(() => {
        if (!canShow()) return null;
        Volatile.Read(ref active)?.Close();
        var overlay = new ChangedRegionOverlay();
        Volatile.Write(ref active, overlay);
        try {
          overlay.ShowAt(bounds);
        } catch {
          overlay.Close();
          throw;
        }
        return overlay;
      }, DispatcherPriority.Normal, cancellation).Task.ConfigureAwait(false);

      if (preview == null) return false;
      using var registration = cancellation.Register(preview.QueueClose);
      await preview.closed.Task.ConfigureAwait(false);
      cancellation.ThrowIfCancellationRequested();
      return true;
    }

    /// <summary>Posts the close without waiting for WPF or consuming the original mouse event.</summary>
    internal static void DismissOnClick() {
      Volatile.Read(ref active)?.QueueClose();
    }

    /// <summary>Dismisses this exact preview on the UI dispatcher.</summary>
    private void QueueClose() {
      Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => {
        if (ReferenceEquals(Volatile.Read(ref active), this)) Close();
      }));
    }

    /// <summary>Places the outline in the same physical desktop pixels used by OCR.</summary>
    private void ShowAt(PixelRectangle bounds) {
      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      var handle = new WindowInteropHelper(this).EnsureHandle();
      int style = MsgBox.GetWindowLong(handle, ExtendedStyle);
      MsgBox.SetWindowLong(handle, ExtendedStyle, style | ClickThrough | NoActivate);
      Show();
      if (!SetWindowPos(handle, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, PositionWithoutActivating))
        throw new Win32Exception();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
  }
}
