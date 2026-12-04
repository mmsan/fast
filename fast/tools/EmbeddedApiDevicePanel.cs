using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace fast.tools {
  /// <summary>Hosts the existing protected connection page inside the native management window.</summary>
  internal sealed class EmbeddedApiDevicePanel : ContentControl, IDisposable {
    private readonly WebView2 browser = new WebView2();
    private readonly DispatcherTimer authorityTimer;
    private EmbeddedApiDeviceLease lease;
    private bool disposed, bootstrapStarted, toolsNavigationStarted;
    private readonly Action onUnavailable;

    /// <summary>Creates an empty panel, with no renderer navigation before native admission.</summary>
    internal EmbeddedApiDevicePanel(Action onUnavailable) {
      this.onUnavailable = onUnavailable;
      Content = browser;
      authorityTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
      authorityTimer.Tick += (_, __) => { if (lease != null && !lease.IsCurrent) Fail(); };
    }

    /// <summary>Starts a private renderer and issues the original protected bootstrap only once.</summary>
    internal async Task Open(Func<EmbeddedApiDeviceLease> issue) {
      var folder = Path.Combine(Path.GetTempPath(), "FastGoTo-ApiBrowser-" + System.Guid.NewGuid().ToString("N"));
      var options = new CoreWebView2EnvironmentOptions {
        AllowSingleSignOnUsingOSPrimaryAccount = false, AreBrowserExtensionsEnabled = false,
        ExclusiveUserDataFolderAccess = true
      };
      var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: folder, options: options);
      if (disposed) { RemoveFolder(folder); return; }
      if (!string.Equals(Path.GetFullPath(environment.UserDataFolder), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("The embedded profile path was replaced.");
      environment.BrowserProcessExited += (_, __) => RemoveFolder(folder);
      var controller = environment.CreateCoreWebView2ControllerOptions();
      controller.IsInPrivateModeEnabled = true;
      await browser.EnsureCoreWebView2Async(environment, controller);
      if (disposed) return;
      var core = browser.CoreWebView2;
      if (!core.Profile.IsInPrivateModeEnabled) throw new InvalidOperationException("The embedded profile is not private.");
      Configure(core, environment);
      var issued = await Task.Run(issue);
      if (disposed) { issued.Dispose(); return; }
      lease = issued;
      if (!lease.IsCurrent) { Fail(); return; }
      authorityTimer.Start();
      core.Navigate(lease.Bootstrap.AbsoluteUri);
    }

    /// <summary>Applies all restrictions before the controller sees a privileged document.</summary>
    private void Configure(CoreWebView2 core, CoreWebView2Environment environment) {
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
      core.NavigationStarting += Navigation;
      core.NavigationCompleted += (_, args) => {
        if (!args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled) QueueFailure();
      };
      core.ProcessFailed += (_, __) => QueueFailure();
      core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
      core.WebResourceRequested += (_, args) => {
        if (lease?.AllowsRequest(args.Request.Uri, args.Request.Method) == true) return;
        args.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", "Cache-Control: no-store");
      };
    }

    /// <summary>Allows only the issued bootstrap and then the exact connection-tools document.</summary>
    private void Navigation(object sender, CoreWebView2NavigationStartingEventArgs args) {
      var current = lease;
      if (current?.IsCurrent != true || args.IsRedirected) { args.Cancel = true; return; }
      if (!bootstrapStarted && current.IsBootstrap(args.Uri)) { bootstrapStarted = true; return; }
      if (bootstrapStarted && current.IsDevicePage(args.Uri) && !toolsNavigationStarted) {
        args.Cancel = true;
        toolsNavigationStarted = true;
        Dispatcher.BeginInvoke(new Action(() => {
          if (!disposed && current.IsCurrent) browser.CoreWebView2.Navigate(current.ToolsAddress);
        }));
        return;
      }
      args.Cancel = !toolsNavigationStarted || args.Uri != current.ToolsAddress;
    }

    /// <summary>Leaves the callback stack before shutting down a failed controller.</summary>
    private void QueueFailure() => Dispatcher.BeginInvoke(new Action(Fail));

    /// <summary>Revokes window authority and reports a local error to the native page.</summary>
    private void Fail() {
      if (disposed) return;
      Dispose();
      onUnavailable();
    }

    /// <summary>Clears the owned temporary renderer directory once Chromium releases its files.</summary>
    private static void RemoveFolder(string folder) {
      try {
        if (Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0)
          Directory.Delete(folder, recursive: true);
      } catch (IOException) { }
      catch (UnauthorizedAccessException) { }
    }

    /// <summary>Ends the lease before the browser closes so stale requests cannot retain admission.</summary>
    public void Dispose() {
      if (disposed) return;
      disposed = true;
      authorityTimer.Stop();
      lease?.Dispose();
      lease = null;
      browser.Dispose();
    }
  }
}

