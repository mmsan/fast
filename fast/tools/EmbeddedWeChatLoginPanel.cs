using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Web;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace fast.tools {
  /// <summary>Hosts the provider's scannable login page in an isolated renderer owned by one login attempt.</summary>
  internal sealed class EmbeddedWeChatLoginPanel : ContentControl, IDisposable {
    private const int ScanCodePixels = 320;
    private const int ScanCodeStride = ScanCodePixels * 3;
    private const int ScanCodeBytes = ScanCodePixels * ScanCodeStride;
    private const int EncodedScanCodeLength = (ScanCodeBytes + 2) / 3 * 4;

    private static readonly string ReadScanCode = @"(includeImage => {
      const visible = el => el.getClientRects().length && getComputedStyle(el).visibility === 'visible';
      if (Array.from(document.querySelectorAll('.js_wx_after_scan')).some(visible)) return 'scanned';
      if (!includeImage) return null;
      const qr = Array.from(document.querySelectorAll('img.js_qrcode_img, img.qrcode')).find(el => {
        if (!el.complete || el.naturalWidth < 150 || el.naturalWidth !== el.naturalHeight || !visible(el)) return false;
        const image = new URL(el.currentSrc || el.src, location.href);
        return image.origin === location.origin && /^\/(connect\/)?qrcode\//.test(image.pathname);
      });
      if (!qr) return null;
      const size = " + ScanCodePixels.ToString(CultureInfo.InvariantCulture) + @";
      const canvas = document.createElement('canvas');
      canvas.width = canvas.height = size;
      const context = canvas.getContext('2d');
      if (!context) return null;
      context.fillStyle = 'white';
      context.fillRect(0, 0, size, size);
      context.imageSmoothingEnabled = false;
      context.drawImage(qr, 0, 0, size, size);
      const rgba = context.getImageData(0, 0, size, size).data;
      let pixels = '';
      for (let i = 0; i < rgba.length; i += 4)
        pixels += String.fromCharCode(rgba[i + 2], rgba[i + 1], rgba[i]);
      return btoa(pixels);
    })";

    private readonly WebView2CompositionControl browser = new WebView2CompositionControl {
      Width = 320,
      Height = 290,
      Focusable = false,
      IsHitTestVisible = false
    };
    private readonly Image scanCode = new Image {
      MaxWidth = 148,
      MaxHeight = 148,
      HorizontalAlignment = HorizontalAlignment.Center,
      VerticalAlignment = VerticalAlignment.Center,
      Stretch = Stretch.Uniform,
      SnapsToDevicePixels = true,
      IsHitTestVisible = false
    };
    private bool disposed;
    private bool callbackReached;
    internal string LoadPhase { get; private set; } = "renderer-environment";

    /// <summary>Creates the empty panel without initiating browser navigation.</summary>
    internal EmbeddedWeChatLoginPanel() {
      HorizontalContentAlignment = HorizontalAlignment.Stretch;
      VerticalContentAlignment = VerticalAlignment.Stretch;
      RenderOptions.SetBitmapScalingMode(scanCode, BitmapScalingMode.NearestNeighbor);
      var browserViewport = new Canvas { Opacity = 0, IsHitTestVisible = false, ClipToBounds = true };
      browserViewport.Children.Add(browser);
      var surface = new Grid();
      surface.Children.Add(browserViewport);
      surface.Children.Add(scanCode);
      Content = surface;
    }

    /// <summary>Loads only the QR from the validated WeChat authorization page and permits its registered callback.</summary>
    internal async Task OpenAsync(Uri authorization, Action onReady, Action onScanned, Action onCallback, Action<string> onFailure) {
      if (!LicenseServiceClient.ValidLoginUri(authorization, "wechat"))
        throw new InvalidOperationException("LicenseLoginUnavailable");
      var query = HttpUtility.ParseQueryString(authorization.Query);
      var callback = new Uri(query["redirect_uri"]);
      var state = query["state"];
      var folder = Path.Combine(Path.GetTempPath(), "FastGoTo-WeChatLogin-" + System.Guid.NewGuid().ToString("N"));
      var options = new CoreWebView2EnvironmentOptions {
        AllowSingleSignOnUsingOSPrimaryAccount = false,
        AreBrowserExtensionsEnabled = false,
        ExclusiveUserDataFolderAccess = true
      };
      var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: folder, options: options);
      if (disposed) { RemoveProfile(folder); return; }
      if (!string.Equals(Path.GetFullPath(environment.UserDataFolder), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("WeChatLoginProfileUnavailable");
      environment.BrowserProcessExited += (_, __) => RemoveProfile(folder);
      LoadPhase = "renderer-controller";
      var controller = environment.CreateCoreWebView2ControllerOptions();
      controller.IsInPrivateModeEnabled = true;
      await browser.EnsureCoreWebView2Async(environment, controller);
      if (disposed) return;
      var core = browser.CoreWebView2;
      if (!core.Profile.IsInPrivateModeEnabled) throw new InvalidOperationException("WeChatLoginProfileUnavailable");
      Configure(core);
      core.NavigationStarting += (_, args) => {
        if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var destination)) {
          if (!callbackReached && destination == authorization) return;
          if (IsRegisteredCallback(destination, callback, state)) {
            callbackReached = true;
            scanCode.Source = null;
            Dispatcher.BeginInvoke(onCallback);
            return;
          }
        }
        args.Cancel = true;
      };
      core.NavigationCompleted += (_, args) => {
        if (disposed || callbackReached) return;
        if (args.IsSuccess) {
          LoadPhase = "image";
          _ = WatchScanAsync(core, authorization, onReady, onScanned, onFailure);
        }
        else if (args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
          QueueFailure(onFailure, "navigation code=" + args.WebErrorStatus);
      };
      core.ProcessFailed += (_, args) => QueueFailure(onFailure, "process code=" + args.ProcessFailedKind);
      LoadPhase = "navigation";
      core.Navigate(authorization.AbsoluteUri);
    }

    /// <summary>Shows the provider's image and watches its visible scan confirmation without reading account information.</summary>
    private async Task WatchScanAsync(CoreWebView2 core, Uri authorization, Action onReady, Action onScanned, Action<string> onFailure) {
      var showingCode = false;
      try {
        while (!disposed && !callbackReached && IsAuthorizationPage(core.Source, authorization)) {
          var result = await core.ExecuteScriptAsync(ReadScanCode + (showingCode ? "(false)" : "(true)"));
          if (disposed || callbackReached || !IsAuthorizationPage(core.Source, authorization)) return;
          if (result == "\"scanned\"") {
            scanCode.Source = null;
            onScanned();
            return;
          }
          if (!showingCode && DecodeScanCode(result) is BitmapSource bitmap) {
            scanCode.Source = bitmap;
            showingCode = true;
            onReady();
          }
          await Task.Delay(showingCode ? 500 : 250);
        }
      } catch (Exception error) {
        if (!disposed) QueueFailure(onFailure, $"image code=0x{error.HResult:X8}");
      }
    }

    /// <summary>Accepts only one fixed-size raster returned by the private renderer.</summary>
    private static BitmapSource DecodeScanCode(string result) {
      if (result?.Length != EncodedScanCodeLength + 2 || result[0] != '"' || result[result.Length - 1] != '"') return null;
      byte[] pixels;
      try { pixels = Convert.FromBase64String(result.Substring(1, EncodedScanCodeLength)); }
      catch (FormatException) { return null; }
      if (pixels.Length != ScanCodeBytes) return null;
      var bitmap = BitmapSource.Create(ScanCodePixels, ScanCodePixels, 96, 96, PixelFormats.Bgr24, null, pixels, ScanCodeStride);
      bitmap.Freeze();
      return bitmap;
    }

    /// <summary>Recognizes the validated authorization page despite browser URL normalization.</summary>
    private static bool IsAuthorizationPage(string source, Uri authorization) {
      return Uri.TryCreate(source, UriKind.Absolute, out var current) && current == authorization;
    }

    /// <summary>Restricts top-level callbacks to the registered URL and the original state, including WeChat's literal plus signs.</summary>
    internal static bool IsRegisteredCallback(Uri destination, Uri callback, string state) {
      if (destination.Scheme != Uri.UriSchemeHttps || destination.UserInfo.Length != 0 || destination.Fragment.Length != 0 ||
          destination.GetLeftPart(UriPartial.Path) != callback.GetLeftPart(UriPartial.Path) || destination.Query.Length > 4096)
        return false;
      string received = null;
      foreach (var field in destination.Query.TrimStart('?').Split('&')) {
        var delimiter = field.IndexOf('=');
        if (delimiter < 0 || field.Substring(0, delimiter) != "state") continue;
        if (received != null) return false;
        received = Uri.UnescapeDataString(field.Substring(delimiter + 1));
      }
      return received == state && !string.IsNullOrEmpty(state);
    }

    /// <summary>Disables privileged browser features before loading any remote document.</summary>
    private static void Configure(CoreWebView2 core) {
      var settings = core.Settings;
      settings.AreHostObjectsAllowed = false;
      settings.IsWebMessageEnabled = false;
      settings.AreDefaultContextMenusEnabled = false;
      settings.AreBrowserAcceleratorKeysEnabled = false;
      settings.AreDevToolsEnabled = false;
      settings.AreDefaultScriptDialogsEnabled = false;
      settings.IsBuiltInErrorPageEnabled = false;
      settings.IsGeneralAutofillEnabled = false;
      settings.IsPasswordAutosaveEnabled = false;
      settings.IsStatusBarEnabled = false;
      settings.IsSwipeNavigationEnabled = false;
      core.NewWindowRequested += (_, args) => args.Handled = true;
      core.FrameNavigationStarting += (_, args) => args.Cancel = true;
      core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
      core.DownloadStarting += (_, args) => { args.Handled = true; args.Cancel = true; };
      core.PermissionRequested += (_, args) => { args.SavesInProfile = false; args.State = CoreWebView2PermissionState.Deny; };
      core.BasicAuthenticationRequested += (_, args) => args.Cancel = true;
      core.ServerCertificateErrorDetected += (_, args) => args.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
      core.ClientCertificateRequested += (_, args) => { args.Handled = true; args.Cancel = true; };
    }

    /// <summary>Reports renderer failure after the COM event has returned.</summary>
    private void QueueFailure(Action<string> onFailure, string reason) {
      Dispatcher.BeginInvoke(new Action(() => {
        if (!disposed && !callbackReached) onFailure(reason);
      }));
    }

    /// <summary>Removes the isolated profile when Chromium releases it.</summary>
    private static void RemoveProfile(string folder) {
      try {
        if (Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0)
          Directory.Delete(folder, recursive: true);
      } catch (IOException) { }
      catch (UnauthorizedAccessException) { }
    }

    /// <summary>Closes the renderer and releases the private profile for this attempt.</summary>
    public void Dispose() {
      if (disposed) return;
      disposed = true;
      scanCode.Source = null;
      browser.Dispose();
    }
  }
}
