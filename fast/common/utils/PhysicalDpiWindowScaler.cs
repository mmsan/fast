using System;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;

namespace fast.utils {
  public static class PhysicalDpiWindowScaler {
    /// <summary>Makes a fixed-design WPF window follow the current monitor's physical DPI.</summary>
    public static void Enable(Window window, double baseWidth, double baseHeight) {
      if (window == null) throw new ArgumentNullException(nameof(window));
      if (baseWidth <= 0) throw new ArgumentOutOfRangeException(nameof(baseWidth));
      if (baseHeight <= 0) throw new ArgumentOutOfRangeException(nameof(baseHeight));

      string screenDeviceName = null;
      Action<Screen> apply = screen => {
        MonitorDpiHelper.GetRawDpiForScreen(screen, out var physicalDpi, out _);
        var decision = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
          Operation = FastContracts.LayoutOperation.FixedWindowScale,
          Dpi = physicalDpi, SystemScale = App.screenScaleSys > 0 ? App.screenScaleSys : 1,
          DesignWidth = baseWidth, DesignHeight = baseHeight
        });
        var width = decision.ScaledWidth;
        var height = decision.ScaledHeight;
        window.MinWidth = 0;
        window.MinHeight = 0;
        window.MaxWidth = width;
        window.MaxHeight = height;
        window.Width = width;
        window.Height = height;
        window.MinWidth = width;
        window.MinHeight = height;
        screenDeviceName = screen.DeviceName;
      };

      window.SourceInitialized += (sender, args) =>
        apply(Screen.FromHandle(new WindowInteropHelper(window).Handle));
      window.LocationChanged += (sender, args) => {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var screen = Screen.FromHandle(hwnd);
        if (screen.DeviceName != screenDeviceName) apply(screen);
      };
    }

  }
}
