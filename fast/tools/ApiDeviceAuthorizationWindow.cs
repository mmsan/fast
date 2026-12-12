using System.Windows;
using fast.cmds;

namespace fast.tools {
  /// <summary>Launches the existing authenticated configuration application, not a public API route.</summary>
  [Tool(Name = "API device authorization", IsUseForTopWindow = false, AllowMultiple = true, canArgs = true, Tips = @"Manage encrypted HTTPS connections and API permissions. Run without arguments to open the device authorization page

HTTPS API address: `https://<LAN IP address>:9073`

`--ca replace` - Replace the local CA. Devices will need to trust the new certificate again
`--ca recover` - Repair or restore the existing CA connection (for interruptions, missing state and similar recovery needs)

Recovery offers the previous certificate or revocation when needed. All changes require confirmation")]
  public sealed class ApiDeviceAuthorizationWindow : Window {
    public ApiDeviceAuthorizationWindow() : this(null) {
    }

    /// <summary>Only the native search dispatcher supplies this non-serializable, one-use authority.</summary>
    internal ApiDeviceAuthorizationWindow(ConfigurationRuntimeEffects.NativeApiDeviceLaunch nativeApiLaunch) {
      Width = 1; Height = 1; ShowInTaskbar = false; ShowActivated = false;
      WindowStyle = WindowStyle.None; Opacity = 0;
      Loaded += (_, __) => {
        Close();
        System.Threading.Tasks.Task.Run(() => {
          var pagePending = false;
          var failure = "failed";
          if (!ConfigurationRuntimeEffects.Open(entry: "apiDevices", nativeApiLaunch: nativeApiLaunch, apiPagePending: () => pagePending = true, apiFailure: category => failure = category))
            if (failure != "cancelled") F.RunUIAsync(() => Log.Error(pagePending ?
              I18n.T("The API device page is still opening. If it failed, close that page and open API device authorization from FastGoTo again.") :
              FailureMessage(failure), isShow: true));
        });
      };
    }
    /// <summary>Displays fixed guidance without exposing exception payloads or suggesting mutation retries.</summary>
    internal static string FailureMessage(string category) {
      switch (category) {
        case "unavailable": return I18n.T("Configuration runtime is unavailable. Reconnect Node and retry.");
        case "expired": return I18n.T("Native authorization expired or changed. Select the API device command again.");
        case "parameters": return I18n.T("Use a supported parameter from the command tips and select this command in FastGoTo.");
        default: return I18n.T("The operation failed. Check current CA, HTTPS and backup status before continuing. Do not repeat replacement or recovery blindly.");
      }
    }
  }
}
