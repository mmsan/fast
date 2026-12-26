using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Windows.Forms;
using fast.utils;
using Microsoft.Win32;

namespace fast {
  /// <summary>Opens only the authenticated local configuration bootstrap in an installed browser.</summary>
  internal static class ConfigurationBrowserLauncher {
    private static readonly object InitialPlacementGate = new object();
    private static int initialPlacementGeneration;

    private static string Hash(string value) {
      using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
    }
    private static string ScopeProperty(string scope) => "FastGoTo.ConfigurationWindow." + Hash(WindowsIdentity.GetCurrent().User.Value + "\n" + scope);
    private static string LeaseProperty(string id) => "FastGoTo.ConfigurationLease." + id;
    private static string CurrentScope() => NodeProcessIdentity.CanonicalPath(Path.Combine(Settings.NodeProjectRoot, "fast.js")).ToUpperInvariant();

    // Window properties survive Host replacement and disappear when this exact HWND is destroyed.
    private static IntPtr OwnedWindow(string scope, string id = null) {
      var browsers = new[] { FindInstalledBrowser("chrome.exe"), FindInstalledBrowser("msedge.exe") };
      var candidate = IntPtr.Zero; var multiple = false;
      if (WindowApi.EnumWindows((window, state) => {
        if (GetProp(window, ScopeProperty(scope)) != new IntPtr(1) ||
            (id != null && GetProp(window, LeaseProperty(id)) != new IntPtr(1)) ||
            WindowApi.GetClassName(window) != "Chrome_WidgetWin_1" ||
            !Array.Exists(browsers, executable => executable != null && IsBrowserProcess(window, executable))) return true;
        if (candidate != IntPtr.Zero) multiple = true;
        candidate = window; return true;
      }, IntPtr.Zero) == 0 || multiple) throw new InvalidDataException("Configuration window identity is ambiguous.");
      return candidate;
    }
    internal static bool IsOwnedLeaseWindow(string scope, string id) {
      if (id == null || !System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-f0-9]{64}$")) return false;
      try { return EmbeddedApiDeviceLease.Owns(scope, id) || OwnedWindow(scope, id) != IntPtr.Zero; } catch { return false; }
    }
    private static void ActivateOwnedWindow(IntPtr window) {
      if (IsIconic(window)) ShowWindowAsync(window, 9);
      else if (!WindowApi.IsWindowVisible(window)) ShowWindowAsync(window, 5);
      SetForegroundWindow(window);
    }

    internal static Uri ValidateBootstrap(string address, int expectedPort) {
      if (address == null || address.Length > 1024 || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
          uri.Scheme != "http" || uri.Host != "127.0.0.2" || uri.Port != expectedPort ||
          uri.UserInfo.Length != 0 || uri.AbsolutePath != "/config/bootstrap" || uri.Query.Length != 0 ||
          !uri.Fragment.StartsWith("#ticket=", StringComparison.Ordinal) || uri.Fragment.Length < 30)
        throw new InvalidDataException("Invalid configuration page.");
      for (var i = 8; i < uri.Fragment.Length; i++) {
        var c = uri.Fragment[i];
        if (!(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') &&
            !(c >= '0' && c <= '9') && c != '_' && c != '-')
          throw new InvalidDataException("Invalid configuration page.");
      }
      return uri;
    }

    internal static ProcessStartInfo ApplicationStartInfo(Uri uri, string executable) =>
      ApplicationStartInfo(uri, executable, InitialBrowserBounds());

    internal static ProcessStartInfo ApplicationStartInfo(Uri uri, string executable, Rectangle bounds) {
      if (uri == null || executable == null || !Path.IsPathRooted(executable) ||
          executable.StartsWith(@"\\", StringComparison.Ordinal) ||
          executable.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0 ||
          !(string.Equals(Path.GetFileName(executable), "chrome.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileName(executable), "msedge.exe", StringComparison.OrdinalIgnoreCase)))
        throw new InvalidDataException("Invalid configuration browser.");
      // The URL was validated by ValidateBootstrap. Only these fixed switches are supplied.
      return new ProcessStartInfo {
        FileName = executable,
        Arguments = "--app=\"" + uri.AbsoluteUri + "\"" + string.Format(CultureInfo.InvariantCulture,
          " --window-size={0},{1} --window-position={2},{3}", bounds.Width, bounds.Height, bounds.X, bounds.Y),
        UseShellExecute = false,
        CreateNoWindow = true
      };
    }

    /// <summary>Captures Chromium geometry without changing the calling thread's DPI context permanently.</summary>
    private static Rectangle InitialBrowserBounds() {
      return InitialBrowserBounds(out _, out _);
    }

    /// <summary>Captures both browser DIPs and physical placement on the same selected work area.</summary>
    private static Rectangle InitialBrowserBounds(out Rectangle physicalBounds, out Rectangle workArea) {
      return InitialBrowserBounds(IntPtr.Zero, out physicalBounds, out workArea, out _);
    }

    /// <summary>Captures fresh monitor geometry for an explicit owner when supplied.</summary>
    private static Rectangle InitialBrowserBounds(IntPtr targetWindow, out Rectangle physicalBounds, out Rectangle workArea, out double selectedScale) {
      using (new MonitorDpiHelper.PhysicalDpiScope()) {
        var foreground = targetWindow != IntPtr.Zero ? targetWindow : WindowApi.GetForegroundWindow();
        var windowClass = foreground == IntPtr.Zero ? "" : WindowApi.GetClassName(foreground);
        var desktop = windowClass == "Progman" || windowClass == "WorkerW" || windowClass == "#32769";
        var target = targetWindow != IntPtr.Zero ? Screen.FromHandle(targetWindow) :
          foreground == IntPtr.Zero || desktop ? Screen.FromPoint(Cursor.Position) : Screen.FromHandle(foreground);
        // AllScreens can retain virtualized bounds captured before this physical DPI scope.
        var screens = new List<Screen>();
        if (!DisplayMonitorInfo.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr monitor, IntPtr dc, ref DisplayMonitorInfo.RECT area, IntPtr state) => {
              screens.Add(Screen.FromPoint(new Point(area.left + 1, area.top + 1)));
              return true;
            }, IntPtr.Zero) || screens.Count == 0)
          throw new Win32Exception("Unable to capture configuration display bounds.");
        var physical = new Rectangle[screens.Count];
        var scales = new double[screens.Count];
        var selected = -1;
        for (var i = 0; i < screens.Count; i++) {
          physical[i] = screens[i].Bounds;
          scales[i] = MonitorDpiHelper.GetEffectiveScaleForScreen(screens[i]);
          if (screens[i].DeviceName == target.DeviceName) selected = i;
        }
        if (selected < 0) throw new InvalidDataException("Selected configuration monitor is unavailable.");
        var work = screens[selected].WorkingArea;
        if (work.Width <= 0 || work.Height <= 0) throw new InvalidDataException("Invalid configuration work area.");
        selectedScale = scales[selected];
        workArea = work;
        var bounds = BrowserBounds(physical, scales, selected, work);
        physicalBounds = PhysicalBrowserBounds(work, scales[selected], bounds.Size);
        return bounds;
      }
    }

    /// <summary>Returns a validated settings size on the original target monitor.</summary>
    internal static Size SettingsWindowSize(IntPtr targetWindow) {
      var bounds = InitialBrowserBounds(targetWindow, out _, out var work, out var scale);
      var minimumWidth = Math.Min(820, Math.Floor(work.Width / scale));
      var minimumHeight = Math.Min(560, Math.Floor((long)work.Height * 7.0 / 8 / scale));
      if (minimumWidth < 1 || minimumHeight < 1 || bounds.Width < minimumWidth || bounds.Height < minimumHeight)
        throw new InvalidDataException("Invalid settings window dimensions.");
      return bounds.Size;
    }

    // Chromium uses monitor-relative DIPs, with touching displays laid out from the primary.
    // Dividing global (possibly negative) physical coordinates by one DPI is incorrect.
    internal static Rectangle BrowserBounds(Rectangle[] screens, double[] scales, int selected, Rectangle work) {
      var logical = new Rectangle[screens.Length];
      var placed = new bool[screens.Length];
      var parents = new Stack<int>();
      for (var i = 0; i < screens.Length; i++) {
        var r = screens[i]; var s = scales[i];
        if (s < 1 || double.IsNaN(s) || double.IsInfinity(s)) throw new ArgumentOutOfRangeException(nameof(scales));
        logical[i] = Rectangle.FromLTRB((int)Math.Floor(r.Left / s), (int)Math.Floor(r.Top / s),
          (int)Math.Ceiling(r.Right / s), (int)Math.Ceiling(r.Bottom / s));
        if (r.Location == Point.Empty) { placed[i] = true; parents.Push(i); }
      }
      while (parents.Count != 0) {
        var parent = parents.Pop(); var p = screens[parent]; var lp = logical[parent];
        for (var i = 0; i < screens.Length; i++) {
          if (placed[i]) continue;
          var c = screens[i]; var lc = logical[i];
          var verticalEdge = Math.Max(p.Left, c.Left) == Math.Min(p.Right, c.Right) && p.Top <= c.Bottom && c.Top <= p.Bottom;
          var horizontalEdge = Math.Max(p.Top, c.Top) == Math.Min(p.Bottom, c.Bottom) && p.Left <= c.Right && c.Left <= p.Right;
          if (!verticalEdge && !horizontalEdge) continue;
          // At a corner Chromium chooses bottom, then left, then top.
          var below = horizontalEdge && p.Bottom == c.Top;
          var left = verticalEdge && c.Right == p.Left && !below;
          var above = horizontalEdge && c.Bottom == p.Top && !left;
          var horizontal = below || above;
          var offset = BrowserEdgeOffset(horizontal ? p.Left : p.Top, horizontal ? p.Width : p.Height,
            horizontal ? c.Left : c.Top, horizontal ? c.Width : c.Height,
            horizontal ? lp.Width : lp.Height, horizontal ? lc.Width : lc.Height, scales[parent], scales[i]);
          logical[i] = new Rectangle(horizontal ? lp.Left + offset : left ? lp.Left - lc.Width : lp.Right,
            horizontal ? below ? lp.Bottom : lp.Top - lc.Height : lp.Top + offset, lc.Width, lc.Height);
          placed[i] = true; parents.Push(i);
        }
      }
      var scale = scales[selected]; var native = screens[selected]; var dip = logical[selected];
      // Start at seven eighths of the selected work area; the native placement below also handles reused processes.
      var height = Math.Max(1, (int)((long)work.Height * 7 / 8));
      var top = work.Top + (work.Height - height) / 2;
      var leftDip = dip.Left + (int)Math.Ceiling((work.Left - native.Left) / scale);
      var rightDip = dip.Left + (int)Math.Floor((work.Right - native.Left) / scale);
      var topDip = dip.Top + (int)Math.Ceiling((top - native.Top) / scale);
      var bottomDip = dip.Top + (int)Math.Floor((top + height - native.Top) / scale);
      var width = Math.Max(1, Math.Min(1280, rightDip - leftDip));
      return new Rectangle(leftDip + Math.Max(0, (rightDip - leftDip - width) / 2), topDip,
        width, Math.Max(1, bottomDip - topDip));
    }

    /// <summary>Centers the captured DIP size in physical pixels, independently of other monitors' origins.</summary>
    internal static Rectangle PhysicalBrowserBounds(Rectangle work, double scale, Size dipSize) {
      var width = Math.Max(1, Math.Min(work.Width, (int)Math.Floor(dipSize.Width * scale)));
      var height = Math.Max(1, Math.Min(work.Height, (int)Math.Floor(dipSize.Height * scale)));
      return new Rectangle(work.Left + (work.Width - width) / 2, work.Top + (work.Height - height) / 2, width, height);
    }

    /// <summary>Uses seven eighths of the work area for the visible height and centers the DWM frame.</summary>
    internal static Rectangle MeasuredBrowserBounds(Rectangle work, Rectangle original, Rectangle frame, int requestedWidth) {
      var left = Math.Max(0, frame.Left - original.Left);
      var right = Math.Max(0, original.Right - frame.Right);
      var top = Math.Max(0, frame.Top - original.Top);
      var bottom = Math.Max(0, original.Bottom - frame.Bottom);
      var availableWidth = Math.Max(1, work.Width - Math.Abs(right - left));
      var availableHeight = Math.Max(1, work.Height - Math.Abs(bottom - top));
      var width = Math.Max(1, Math.Min(availableWidth, requestedWidth));
      var visibleHeight = Math.Max(1, (int)((long)work.Height * 7 / 8));
      // Native outer bounds include invisible resize borders; the visible top and bottom margins remain equal.
      var height = Math.Max(1, Math.Min(availableHeight, visibleHeight + top + bottom));
      return new Rectangle(work.Left + (work.Width - width + right - left) / 2,
        work.Top + (work.Height - height + bottom - top) / 2, width, height);
    }

    private static int BrowserEdgeOffset(int parentStart, int parentLength, int childStart, int childLength,
      int parentDipLength, int childDipLength, double parentScale, double childScale) {
      var start = childStart - parentStart; var end = start + childLength;
      if (end == parentLength && start != 0) return parentDipLength - childDipLength;
      if (start >= 0 && start <= parentLength) return (int)Math.Floor(start / parentScale);
      if (end >= 0 && end <= parentLength) return parentDipLength - childDipLength - (int)Math.Floor((parentLength - end) / parentScale);
      return (int)Math.Floor(start / childScale);
    }

    internal static ProcessStartInfo DefaultStartInfo(Uri uri) =>
      new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true };

    internal static void Open(string address, int expectedPort, string entry = null,
        Action<Action> nativeLaunchGuard = null, string nativeScope = null, Action<string, string> verifiedApiWindow = null) {
      if (entry != null && entry != "apiDevices" && entry != "items") throw new InvalidDataException("Invalid page entry.");
      var uri = ValidateBootstrap(address, expectedPort);
      var baseScope = nativeScope ?? CurrentScope();
      var scope = entry == null ? baseScope : baseScope + "\n" + entry;
      using (var single = new Mutex(false, @"Local\" + ScopeProperty(scope))) {
        var held = false;
        try {
          try { held = single.WaitOne(15000); } catch (AbandonedMutexException) { held = true; }
          if (!held) throw new InvalidOperationException("Configuration window is opening.");
          var leaseId = entry == "apiDevices" ? ConfigurationBrowserSessionBridge.Shared.ActiveApiWindow(baseScope, uri.GetLeftPart(UriPartial.Authority)) : null;
          var owned = entry == "apiDevices" ? (leaseId == null ? IntPtr.Zero : OwnedWindow(scope, leaseId)) : OwnedWindow(scope);
          if (owned != IntPtr.Zero) {
            Action activate = () => {
              if (entry == "apiDevices" && ConfigurationBrowserSessionBridge.Shared.ActiveApiWindow(baseScope, uri.GetLeftPart(UriPartial.Authority)) != leaseId)
                throw new InvalidOperationException("API window lease changed");
              ActivateOwnedWindow(owned);
              if (entry == "apiDevices" && nativeLaunchGuard != null && verifiedApiWindow != null) {
                // Windows may decline a foreground request; do not mint approval for a background window.
                if (WindowApi.GetForegroundWindow() != owned || OwnedWindow(scope, leaseId) != owned)
                  throw new InvalidOperationException("API_TLS_SESSION_EXPIRED");
                verifiedApiWindow(uri.GetLeftPart(UriPartial.Authority), leaseId);
              }
            };
            if (nativeLaunchGuard == null) activate(); else nativeLaunchGuard(activate);
            return;
          }
          OpenNew(uri, scope, nativeLaunchGuard);
          if (entry == "apiDevices" && nativeLaunchGuard != null && verifiedApiWindow != null)
            nativeLaunchGuard(() => verifiedApiWindow(uri.GetLeftPart(UriPartial.Authority), Hash(uri.Fragment.Substring(8))));
        } finally { if (held) single.ReleaseMutex(); }
      }
    }
    private static void OpenNew(Uri uri, string scope, Action<Action> nativeLaunchGuard) {
      foreach (var executableName in new[] { "chrome.exe", "msedge.exe" }) {
        var executable = FindInstalledBrowser(executableName);
        if (executable == null) continue;
        try {
          var bounds = InitialBrowserBounds(out var physicalBounds, out var workArea);
          lock (InitialPlacementGate) {
            var existing = CaptureBrowserWindows();
            if (existing == null) throw new InvalidOperationException("Configuration windows unavailable.");
            Action launch = () => { using (var process = Process.Start(ApplicationStartInfo(uri, executable, bounds))) { } };
            if (nativeLaunchGuard == null) launch(); else nativeLaunchGuard(launch);
            var marker = Hash(uri.Fragment.Substring(8));
            var deadline = Stopwatch.StartNew(); var attached = IntPtr.Zero; var ambiguous = false;
            while (deadline.ElapsedMilliseconds < 10000 && attached == IntPtr.Zero) {
              WindowApi.EnumWindows((window, state) => {
                if (existing.Contains(window) || WindowApi.GetClassName(window) != "Chrome_WidgetWin_1" || !IsBrowserProcess(window, executable)) return true;
                var title = new StringBuilder(256); GetWindowText(window, title, title.Capacity);
                if (title.ToString() != "FastGoTo configuration [" + marker + "]") return true;
                if (attached != IntPtr.Zero) ambiguous = true;
                attached = window; return true;
              }, IntPtr.Zero);
              if (attached == IntPtr.Zero) Thread.Sleep(50);
            }
            if (ambiguous || attached == IntPtr.Zero || !SetProp(attached, LeaseProperty(marker), new IntPtr(1)) ||
                !SetProp(attached, ScopeProperty(scope), new IntPtr(1))) throw new InvalidOperationException("Configuration window attachment failed.");
            {
              var generation = ++initialPlacementGeneration;
              ThreadPool.QueueUserWorkItem(_ => ApplyInitialBrowserBounds(existing, executable, physicalBounds, workArea, generation, scope));
            }
          }
          return;
        } catch (Win32Exception) { }
          catch (FileNotFoundException) { }
          catch (DirectoryNotFoundException) { }
      }
      throw new InvalidOperationException("An installed Chrome or Edge application window is required.");
    }

    /// <summary>Snapshots all Chromium top-level handles so an existing window is never resized.</summary>
    private static HashSet<IntPtr> CaptureBrowserWindows() {
      var windows = new HashSet<IntPtr>();
      return WindowApi.EnumWindows((window, state) => {
        if (WindowApi.GetClassName(window) == "Chrome_WidgetWin_1") windows.Add(window);
        return true;
      }, IntPtr.Zero) != 0 ? windows : null;
    }

    /// <summary>Finds one new configuration window owned by the selected installed browser; ambiguity fails closed.</summary>
    private static IntPtr NewConfigurationWindow(HashSet<IntPtr> existing, string executable, string scope, out bool ambiguous) {
      var candidate = IntPtr.Zero;
      var multiple = false;
      var enumerated = WindowApi.EnumWindows((window, state) => {
        if (existing.Contains(window) || !WindowApi.IsWindowVisible(window) ||
            WindowApi.GetClassName(window) != "Chrome_WidgetWin_1") return true;
        // Initial placement accepts only a window attached by this Host launch.
        if ((GetProp(window, ScopeProperty(scope)) != new IntPtr(1)) ||
            !IsBrowserProcess(window, executable)) return true;
        if (candidate != IntPtr.Zero) multiple = true;
        candidate = window;
        return true;
      }, IntPtr.Zero);
      ambiguous = multiple || enumerated == 0;
      return ambiguous ? IntPtr.Zero : candidate;
    }

    /// <summary>Finishes the initial monitor DPI transition before sizing the browser's visible frame.</summary>
    private static void ApplyInitialBrowserBounds(HashSet<IntPtr> existing, string executable, Rectangle bounds, Rectangle workArea, int generation, string scope) {
      try {
        var deadline = Stopwatch.StartNew();
        var timeout = 5000;
        var movingWindow = IntPtr.Zero;
        var targetDpi = 0u;
        Rectangle? previousBounds = null;
        Rectangle? pendingBounds = null;
        var stableSamples = 0;
        while (deadline.ElapsedMilliseconds < timeout) {
          lock (InitialPlacementGate) {
            if (generation != initialPlacementGeneration) return;
            var window = NewConfigurationWindow(existing, executable, scope, out var ambiguous);
            if (ambiguous) return;
            if (window != IntPtr.Zero) {
              // Respect a user who has already minimized or maximized the newly opened window.
              if (WindowApi.IsIconic(window) || IsZoomed(window) ||
                  WindowApi.GetGuiThreadInfo(window)?.hwndMoveSize == window ||
                  (movingWindow != IntPtr.Zero && movingWindow != window)) return;
              using (new MonitorDpiHelper.PhysicalDpiScope()) {
                var native = new WindowApi.RECT();
                if (!WindowApi.GetWindowRect(window, ref native)) return;
                var original = Rectangle.FromLTRB(native.Left, native.Top, native.Right, native.Bottom);
                if (original.Width <= 0 || original.Height <= 0) return;
                // No activation or Z-order change; queue the operation without blocking the browser thread.
                const uint flags = 0x0004 | 0x0010 | 0x0200 | 0x4000;
                if (movingWindow == IntPtr.Zero) {
                  var target = Screen.FromPoint(new Point(workArea.Left + workArea.Width / 2, workArea.Top + workArea.Height / 2));
                  targetDpi = (uint)Math.Round(MonitorDpiHelper.GetEffectiveScaleForScreen(target) * 96);
                  // Chromium applies WM_DPICHANGED's scaled rectangle when moving between monitors.
                  if (!SetWindowPos(window, IntPtr.Zero, bounds.X, bounds.Y, 0, 0, flags | 0x0001)) return;
                  movingWindow = window;
                  timeout = 2000;
                  deadline.Restart();
                } else if (MainWindow.GetDpiForWindow(window) == targetDpi) {
                  stableSamples = previousBounds == original ? stableSamples + 1 : 0;
                  previousBounds = original;
                  if (pendingBounds.HasValue) {
                    // Read back the queued placement; never correct a later user move or resize.
                    if (original == pendingBounds.Value && stableSamples >= 2) return;
                  } else if (stableSamples >= 2) {
                    var visible = native;
                    if (DwmGetWindowAttribute(window, 9, out visible, Marshal.SizeOf(typeof(WindowApi.RECT))) != 0 ||
                        visible.Right <= visible.Left || visible.Bottom <= visible.Top) visible = native;
                    var frame = Rectangle.FromLTRB(visible.Left, visible.Top, visible.Right, visible.Bottom);
                    var placement = MeasuredBrowserBounds(workArea, original, frame, bounds.Width);
                    if (!SetWindowPos(window, IntPtr.Zero, placement.X, placement.Y, placement.Width, placement.Height, flags)) return;
                    pendingBounds = placement;
                    previousBounds = null;
                    stableSamples = 0;
                  }
                } else {
                  previousBounds = null;
                  stableSamples = 0;
                }
              }
            }
          }
          Thread.Sleep(50);
        }
      } catch (Win32Exception) { }
        catch (InvalidOperationException) { }
    }

    /// <summary>Verifies the window's process image using query-only access, without reading process memory or arguments.</summary>
    private static bool IsBrowserProcess(IntPtr window, string executable) {
      GetWindowThreadProcessId(window, out var processId);
      var process = OpenProcess(0x1000, false, processId); // PROCESS_QUERY_LIMITED_INFORMATION
      if (process == IntPtr.Zero) return false;
      try {
        var path = new StringBuilder(32768);
        var length = path.Capacity;
        return QueryFullProcessImageName(process, 0, path, ref length) &&
          string.Equals(path.ToString(), executable, StringComparison.OrdinalIgnoreCase);
      } finally {
        CloseHandle(process);
      }
    }

    /// <summary>Reads only the public top-level page caption.</summary>
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder title, int length);

    /// <summary>Retrieves the process owning a browser window.</summary>
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    /// <summary>Detects a maximized window without changing its state.</summary>
    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr window);

    /// <summary>Reads the visible native frame so invisible resize borders do not skew centering.</summary>
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out WindowApi.RECT frame, int size);

    /// <summary>Sets the initial native browser geometry without activation.</summary>
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    /// <summary>Opens a query-only handle to the candidate browser process.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    /// <summary>Retrieves an executable image path without reading browser arguments or memory.</summary>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int length);

    /// <summary>Releases the query-only process handle.</summary>
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetProp(IntPtr window, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetProp(IntPtr window, string name, IntPtr value);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);

    internal static string FindInstalledBrowser(string executableName) {
      if (executableName != "chrome.exe" && executableName != "msedge.exe")
        throw new InvalidDataException("Invalid configuration browser.");
      foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine }) {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 }) {
          try {
            using (var root = RegistryKey.OpenBaseKey(hive, view))
            using (var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + executableName, false)) {
              var found = InstalledPath(key?.GetValue(null, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string, executableName);
              if (found != null) return found;
            }
          } catch (System.Security.SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
      }
      var relative = executableName == "chrome.exe" ? @"Google\Chrome\Application\chrome.exe" : @"Microsoft\Edge\Application\msedge.exe";
      foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData }) {
        var root = Environment.GetFolderPath(folder);
        if (string.IsNullOrWhiteSpace(root)) continue;
        var found = InstalledPath(Path.Combine(root, relative), executableName);
        if (found != null) return found;
      }
      return null;
    }

    private static string InstalledPath(string value, string executableName) {
      if (string.IsNullOrWhiteSpace(value)) return null;
      value = value.Trim();
      if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
        value = value.Substring(1, value.Length - 2);
      try {
        value = Environment.ExpandEnvironmentVariables(value);
        if (!Path.IsPathRooted(value) || value.StartsWith(@"\\", StringComparison.Ordinal) ||
            value.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0 ||
            !string.Equals(Path.GetFileName(value), executableName, StringComparison.OrdinalIgnoreCase)) return null;
        var full = Path.GetFullPath(value);
        return File.Exists(full) ? full : null;
      } catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (IOException) { return null; }
        catch (System.Security.SecurityException) { return null; }
    }
  }
}
