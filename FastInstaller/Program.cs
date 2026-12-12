using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Markup;
using System.Windows.Shell;
using FastBroker;
using static FastInstaller.InstallerText;

[assembly: AssemblyTitle("FastGoTo Setup")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace FastInstaller
{
    internal static class Program
    {
#if FAST_INSTALLER_INDEXED_RELEASE
        internal static readonly bool UsesIndexedRelease = true;
#else
        internal static readonly bool UsesIndexedRelease = false;
#endif
#if FAST_INSTALLER_BUILTIN_ADMIN_FALLBACK
        internal static readonly bool BuiltInAdministratorFallback = true;
#else
        internal static readonly bool BuiltInAdministratorFallback = false;
#endif
        internal static readonly bool CurrentUserOnly = UsesIndexedRelease && !BuiltInAdministratorFallback;

        /// <summary>Admits indexed effects only under the owning user's authorized Windows token.</summary>
        internal static void DemandConfiguredScope(InstallationScope scope, string root = null)
        {
            if (!UsesIndexedRelease) return;
            if (scope.IsCurrentUser) { scope.DemandToken(); return; }
            if (!BuiltInAdministratorFallback || !(root == null
                ? InstallationScope.IsInteractiveFullAdministrator()
                : InstallationScope.IsFullAdministratorMachineInstallation(root)))
                throw new UnauthorizedAccessException(T("当前用户的安装包不能用于系统安装。"));
        }

        /// <summary>Requires the authenticated release to match the chosen installation scope.</summary>
        internal static void DemandTargetManifestScope(InstallManifest manifest, InstallationScope scope)
        {
            if (UsesIndexedRelease && (manifest.SchemaVersion != 6 ||
                manifest.InstallationScope != "current-user"))
                throw new InvalidDataException("This FastGoTo package requires a signed current-user release manifest.");
            if (!scope.IsCurrentUser && (CurrentUserOnly || !manifest.AllowsMachineInstallation))
                throw new InvalidDataException(T("当前用户的安装包不能用于系统安装。"));
        }

        /// <summary>Starts automatic installation or a fixed updater/uninstaller command.</summary>
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                var machineInstall = InstallerConsent.RunMachineWorker(args);
                if (machineInstall.HasValue) return machineInstall.Value;
                if (args.Length == 0) args = new[] { ResolveDefaultInstallCommand() };
                if (CurrentUserOnly)
                {
                    if (args[0] == "--install" || args[0] == "--remove" ||
                        args[0] == "--remove-approved" || args[0] == "--uninstall-approved") return 2;
                    if (args[0] == "--update-elevated")
                    {
                        UpdateManager.ReportWorkerStartupFailure(UpdateManager.WorkerStartupPhase.Validate, "ScopeRejected");
                        return 2;
                    }
                }
                if (CurrentUserOnly || args[0] == "--install-user")
                {
                    var scope = InstallationScope.CurrentUser;
                    try { scope.DemandToken(); }
                    catch (UnauthorizedAccessException) { return ReportStartupTokenRejection(args, scope.InspectRejectedCurrentUserToken()); }
                    catch (Win32Exception error)
                    {
                        return ReportStartupTokenRejection(args, CurrentUserTokenRejection.Unknown, error.NativeErrorCode);
                    }
                }
                if (BuiltInAdministratorFallback && args[0] == "--install")
                    DemandConfiguredScope(InstallationScope.Machine, InstallationScope.MachineRoot);
                if (args.Length == 1 && args[0] == "--repair-installed-core")
                {
                    try
                    {
                        InstallerEngine.RequireSupportedPlatform();
                        new InstallerEngine(null, PublicKey(), null, null, true).RepairRunningInstallationCore();
                        return 0;
                    }
                    catch (Win32Exception error) when (error.NativeErrorCode == 5) { return 5; }
                    catch (Exception) { return 1; }
                }
                if ((args.Length == 1 || args.Length == 2 && args[1] == "--data-cleared") && args[0] == "--uninstall-approved")
                {
                    InstallationScope.Machine.DemandToken();
                    var root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                    DemandConfiguredScope(InstallationScope.Machine, root);
                    InstallationScope.Machine.DemandRoot(root);
                    InstallationScope.Machine.ValidateFile(typeof(Program).Assembly.Location);
                    using (var self = Process.GetCurrentProcess())
                    {
                        var removal = new[] { "--remove-approved", root, self.Id.ToString(), self.StartTime.ToUniversalTime().Ticks.ToString() };
                        if (args.Length == 2) Array.Resize(ref removal, 5);
                        if (args.Length == 2) removal[4] = "--data-cleared";
                        LaunchTemporaryCopy(removal, false);
                    }
                    return 0;
                }
                var approvedRemoval = (args.Length == 4 || args.Length == 5 && args[4] == "--data-cleared") &&
                    args[0] == "--remove-approved" && int.TryParse(args[2], out var launcherId) && launcherId > 0 &&
                    long.TryParse(args[3], out var launcherTicks) && launcherTicks > 0;
                if (approvedRemoval)
                {
                    DemandConfiguredScope(InstallationScope.Machine, args[1]);
                    InstallationScope.Machine.DemandToken();
                    InstallationScope.Machine.ValidateFile(typeof(Program).Assembly.Location);
                }
                // Background updater commands must keep their existing non-modal failure behavior.
                if (args.Length > 0 && args[0].StartsWith("--update-", StringComparison.Ordinal))
                {
                    try { InstallerEngine.RequireSupportedPlatform(); }
                    catch (Exception error)
                    {
                        if (UpdateManager.IsWorkerStartupCommand(args[0]))
                            UpdateManager.ReportWorkerStartupFailure(UpdateManager.WorkerStartupPhase.Validate,
                                error.GetType().Name, error is Win32Exception win32 ? win32.NativeErrorCode : 0);
                        return 1;
                    }
                }
                else if (!(args.Length == 1 && args[0] == "--uninstall") &&
                    !(args.Length == 2 && (args[0] == "--remove" || args[0] == "--remove-user")) && !approvedRemoval)
                    InstallerEngine.RequireSupportedPlatform();
                var updateResult = UpdateManager.Run(args);
                if (updateResult.HasValue) return updateResult.Value;
                if (args.Length == 1 && args[0] == "--uninstall")
                {
                    var root = AppDomain.CurrentDomain.BaseDirectory;
                    var scope = InstallationScope.FromRoot(root);
                    DemandConfiguredScope(scope, root);
                    if (scope.IsCurrentUser) scope.DemandToken();
                    using var profile = InstallerEngine.RetainProfile(root, retiringInstallation: true);
                    var installation = root.TrimEnd('\\');
                    try { scope.ValidateFile(typeof(Program).Assembly.Location); }
                    catch (Exception error) when (scope.IsCurrentUser &&
                        InstallationPathIssue.FromException(error) is InstallationPathIssue issue &&
                        issue.Code == "PATH_WRITERS_REJECTED" &&
                        string.Equals(issue.GetAbsoluteDirectory(), installation, StringComparison.OrdinalIgnoreCase))
                    {
                        scope.DemandRoot(installation);
                        using var verifiedCopy = InstallerEngine.OpenVerifiedUninstallBootstrap(installation, PublicKey());
                        LaunchUninstallerCopy(verifiedCopy);
                        return 0;
                    }
                    LaunchUninstallerCopy(null);
                    return 0;
                }
                var installing = TryParseInstallCommand(args, out var requestedLocale);
                if (args.Length != 0 && !installing &&
                    !(args.Length == 2 && (args[0] == "--remove" || args[0] == "--remove-user")) && !approvedRemoval)
                    throw new ArgumentException(T("不支持的安装器参数."));
                if (requestedLocale != null) args[2] = requestedLocale;
                if (installing &&
                    File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FastGoTo.install.json")))
                {
                    using var profile = InstallerEngine.RetainProfile(AppDomain.CurrentDomain.BaseDirectory);
                    InstallationScope.FromRoot(AppDomain.CurrentDomain.BaseDirectory).ValidateFile(typeof(Program).Assembly.Location);
                    LaunchTemporaryCopy(args, true);
                    return 0;
                }
                LocalRelease package = null;
                if (installing)
                {
                    var manifest = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "manifest.json");
                    if (File.Exists(manifest) || Directory.Exists(manifest))
                        package = LocalRelease.Open(AppDomain.CurrentDomain.BaseDirectory, PublicKey());
                }
                return new Application { ShutdownMode = ShutdownMode.OnLastWindowClose }.Run(
                    new InstallerWindow(args, package, requestedLocale));
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, "FastGoTo", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }

        /// <summary>Selects a machine installation only for an elevated-only local administrator's own desktop.</summary>
        private static string ResolveDefaultInstallCommand()
        {
            try
            {
                if (!CurrentUserOnly && InstallationScope.IsInteractiveFullAdministrator() &&
                    InstallationScope.FindExistingCurrentUserRoot() == null) return "--install";
            }
            catch (Exception error) when (error is UnauthorizedAccessException || error is IOException ||
                error is InvalidDataException) { }
            return "--install-user";
        }

        /// <summary>Shows recovery for an interactive launch and reports an updater rejection without opening a window.</summary>
        private static int ReportStartupTokenRejection(string[] args, CurrentUserTokenRejection reason, int nativeError = 0)
        {
            if (args[0].StartsWith("--update-", StringComparison.Ordinal))
            {
                UpdateManager.ReportWorkerStartupFailure(UpdateManager.WorkerStartupPhase.Validate, reason.ToString(), nativeError);
                return 1;
            }
            var installing = TryParseInstallCommand(args, out var locale);
            var installerPath = installing ? typeof(Program).Assembly.Location : null;
            var message = InstallerText.StartupTokenGuidance(reason, locale ?? Locale, installerPath);
            MessageBox.Show(message, "FastGoTo", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }

        /// <summary>Reads only the release public key embedded at build time.</summary>
        internal static string PublicKey()
        {
            using (var stream = typeof(Program).Assembly.GetManifestResourceStream("FastInstaller.PublicKey.xml"))
            using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
        }

        /// <summary>Accepts only fixed installer commands and normalizes the optional display language.</summary>
        private static bool TryParseInstallCommand(string[] args, out string locale)
        {
            locale = null;
            if (args == null || args.Length == 0 || (args[0] != "--install" && args[0] != "--install-user")) return false;
            return args.Length == 1 || args.Length == 3 && args[1] == "--locale" &&
                TryNormalizeLocaleArgument(args[2], out locale);
        }

        /// <summary>Captures the initiating user's advisory locale before any elevation request.</summary>
        internal static string CaptureEffectiveLocale()
        {
            var hint = JapaneseSearchPackage.ReadLocaleHint();
            return IsCanonicalLocale(hint) ? hint : InstallerText.Locale;
        }

        /// <summary>Checks the current token before requesting a single UAC elevation.</summary>
        internal static bool IsAdministrator()
        {
            return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        }

        /// <summary>Quotes fixed positional arguments for the Windows executable command line.</summary>
        internal static string Quote(string value)
        {
            if (value.Contains("\"") || value.EndsWith("\\") || value.Contains("\r") || value.Contains("\n"))
                throw new ArgumentException(T("参数包含不支持的字符."));
            return "\"" + value + "\"";
        }

        /// <summary>Elevates only the protected installed static uninstaller after normal-user cleanup has completed.</summary>
        internal static void RemoveMachineApproved(string root, bool dataCleared)
        {
            var executable = Path.Combine(root, "FastGoToSetup.exe");
            InstallationScope.Machine.ValidateFile(executable);
            using (var child = Process.Start(new ProcessStartInfo(executable,
                "--uninstall-approved" + (dataCleared ? " --data-cleared" : ""))
                { UseShellExecute = true, Verb = "runas", WorkingDirectory = root }))
            {
                if (child == null) throw new InvalidOperationException(T("未能完成卸载"));
            }
        }

        /// <summary>Waits for the exact protected installed launcher to release its executable before static removal.</summary>
        internal static void WaitForInstalledLauncher(string root, int processId, long ticks)
        {
            try
            {
                using (var parent = Process.GetProcessById(processId))
                {
                    if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != ticks) return;
                    if (!string.Equals(parent.MainModule.FileName, Path.Combine(root, "FastGoToSetup.exe"), StringComparison.OrdinalIgnoreCase) ||
                        !parent.WaitForExit(30000)) throw new InvalidOperationException(T("卸载程序必须从临时副本运行."));
                }
            }
            catch (ArgumentException) { }
        }

        /// <summary>Runs the trusted uninstaller outside its target so its own installed image can be deleted.</summary>
        private static void LaunchUninstallerCopy(Stream verifiedCopy)
        {
            var root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            LaunchTemporaryCopy(new[] { InstallationScope.FromRoot(root).IsCurrentUser ? "--remove-user" : "--remove", root }, false, verifiedCopy);
        }

        /// <summary>Leaves the installed image unlocked while a protected temporary setup copy performs the user action.</summary>
        private static void LaunchTemporaryCopy(string[] args, bool copySources, Stream verifiedCopy = null)
        {
            var elevated = IsAdministrator();
            var installed = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            var parent = Path.GetDirectoryName(installed);
            if (!elevated && string.Equals(installed, InstallationScope.CurrentUserRoot, StringComparison.OrdinalIgnoreCase))
            {
                parent = Path.Combine(parent, ".fastgoto-setup");
                PrepareTemporarySetupParent(parent);
            }
            else if (!elevated)
            {
                parent = Path.GetTempPath();
                try { SecureAssets.ValidateRoot(parent); }
                catch (CoreDeploymentException error) when (error.Code == "CORE_DIRECTORY_ACL_REJECTED" ||
                    error.Code == "CORE_DIRECTORY_REPARSE" || error.Code == "CORE_DIRECTORY_MISSING")
                {
                    var userParent = string.Equals(installed, InstallationScope.SystemCurrentUserRoot, StringComparison.OrdinalIgnoreCase)
                        ? Path.GetDirectoryName(InstallationScope.SystemCurrentUserRoot) : Path.GetDirectoryName(InstallationScope.CurrentUserRoot);
                    InstallationScope.CurrentUser.ValidateDirectory(userParent);
                    parent = Path.Combine(userParent, ".fastgoto-setup");
                    PrepareTemporarySetupParent(parent);
                }
            }
            var temporary = Path.Combine(parent, ".FastGoTo-setup-" + Guid.NewGuid().ToString("N"));
            (elevated ? InstallationScope.Machine : InstallationScope.CurrentUser).CreateDirectory(temporary, false);
            var executable = Path.Combine(temporary, "FastGoToSetup.exe");
            if (verifiedCopy == null) File.Copy(typeof(Program).Assembly.Location, executable);
            else
                using (var output = new FileStream(executable, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    verifiedCopy.CopyTo(output);
            if (copySources) File.WriteAllBytes(Path.Combine(temporary, "FastGoToSetup.sources.json"),
                Json.Write(SourceConfiguration.Load(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FastGoToSetup.sources.json"))));
            using (Process.Start(new ProcessStartInfo(executable, string.Join(" ", Array.ConvertAll(args, Quote)))
                { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = temporary }))
            { }
        }

        /// <summary>Repairs or safely replaces the fixed user setup workspace before launching a temporary copy.</summary>
        internal static void PrepareTemporarySetupParent(string parent)
        {
            var pinned = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
            try
            {
                var ancestor = Path.GetDirectoryName(parent);
                PhysicalAssetHandles.RetainWorkspaceChain(ancestor, pinned);
                InstallationScope.CurrentUser.ValidateDirectory(ancestor);
                CoreDeployment.RepairUnusedInstallationWorkspace(parent, "FastGoToSetup.exe");
                InstallationScope.CurrentUser.CreateDirectory(parent, false);
            }
            catch (Exception error) when (error is InvalidDataException || error is IOException ||
                error is UnauthorizedAccessException)
            {
                throw new InvalidDataException(T("无法保护卸载临时目录 {0}。请先关闭仍在运行的安装器或卸载程序；若问题仍在，请将该目录改名备份后重试。", parent), error);
            }
            finally { for (var i = pinned.Count - 1; i >= 0; i--) pinned[i].Dispose(); }
        }
    }

    /// <summary>Provides the fixed-size frame shared by the setup dialogs.</summary>
    internal abstract class SetupWindow : Window
    {
        private const int DwmWindowCornerPreference = 33;
        private const int DwmCornerRound = 2;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        protected Grid Frame { get; }
        protected Grid Body { get; }
        private readonly Grid caption;
        private readonly Button captionClose;
        private Button languagePicker;
        internal string UiLocale { get; private set; }
        protected string ManualUiLocale { get; private set; }
        internal event Action UiLanguageChanged;

        /// <summary>Creates the caption and the content area in device-independent units.</summary>
        protected SetupWindow(string manualLocale = null)
        {
            const double captionHeight = 38;
            Title = "FastGoTo";
            ManualUiLocale = manualLocale;
            UiLocale = manualLocale ?? Locale;
            Language = XmlLanguage.GetLanguage(UiLocale);
            Width = 480;
            Height = 302;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.None; WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = ColorBrush("#FBFCFE"); Foreground = ColorBrush("#17243B");
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
            UseLayoutRounding = true;
            // Keep the compositor in charge of the window silhouette.
            Template = new ControlTemplate(typeof(Window)) {
                VisualTree = new FrameworkElementFactory(typeof(ContentPresenter))
            };
            WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = captionHeight,
                ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(1),
                CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false });
            SourceInitialized += (_, __) => {
                var preference = DwmCornerRound;
                DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, DwmWindowCornerPreference, ref preference, sizeof(int));
            };

            using (var stream = typeof(SetupWindow).Assembly.GetManifestResourceStream("FastInstaller.ApplicationIcon.ico"))
                Icon = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            Frame = new Grid { Background = Background };
            Frame.RowDefinitions.Add(new RowDefinition { Height = new GridLength(captionHeight) });
            Frame.RowDefinitions.Add(new RowDefinition());
            caption = new Grid();
            Frame.Children.Add(new Border { Background = ColorBrush("#F3F5F8"), BorderBrush = ColorBrush("#DCE1E7"),
                BorderThickness = new Thickness(0, 0, 0, 1), Child = caption });
            var branding = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
            branding.Children.Add(new Image { Source = Icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 9, 0) });
            branding.Children.Add(new TextBlock { Text = "FastGoTo", FontSize = 14, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center });
            caption.Children.Add(branding);
            var close = captionClose = ModernButton("\u00D7", false);
            close.Width = 42; close.MinWidth = 0; close.FontSize = 20;
            close.BorderThickness = new Thickness(0); close.Padding = new Thickness(0);
            close.Background = Brushes.Transparent; close.HorizontalAlignment = HorizontalAlignment.Right;
            close.ToolTip = T("关闭"); AutomationProperties.SetName(close, T("关闭"));
            WindowChrome.SetIsHitTestVisibleInChrome(close, true);
            close.Click += (sender, e) => Close();
            caption.Children.Add(close);

            Body = new Grid { Margin = new Thickness(19, 22, 19, 16) };
            Grid.SetRow(Body, 1);
            Frame.Children.Add(Body);
            Content = Frame;
        }

        internal string TextForUi(string source, params object[] arguments) => InstallerText.Format(source, UiLocale, arguments);
        protected string T(string source, params object[] arguments) => TextForUi(source, arguments);

        /// <summary>Features an accessible language menu before and during agreement review only.</summary>
        protected void EnableLanguagePicker()
        {
            var picker = languagePicker = ModernButton("Language / \u8BED\u8A00", false);
            picker.MinWidth = 0;
            picker.FontSize = 12;
            picker.Padding = new Thickness(8, 2, 8, 2);
            picker.HorizontalAlignment = HorizontalAlignment.Right;
            picker.VerticalAlignment = VerticalAlignment.Center;
            picker.Margin = new Thickness(0, 0, 48, 0);
            AutomationProperties.SetAutomationId(picker, "FastGoTo.SetupLanguage");
            AutomationProperties.SetName(picker, "Language / \u8BED\u8A00");
            WindowChrome.SetIsHitTestVisibleInChrome(picker, true);
            var menu = new ContextMenu { PlacementTarget = picker, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            picker.ContextMenu = menu;
            foreach (var item in InstallerText.Languages)
            {
                var choice = new MenuItem { Header = item.Name, Tag = item.Locale, IsCheckable = true,
                    Language = XmlLanguage.GetLanguage(item.Locale) };
                AutomationProperties.SetAutomationId(choice, "FastGoTo.SetupLanguage." + item.Locale);
                choice.Click += (_, __) =>
                {
                    if (!picker.IsEnabled) return;
                    ManualUiLocale = item.Locale;
                    UiLocale = item.Locale;
                    Language = XmlLanguage.GetLanguage(UiLocale);
                    captionClose.ToolTip = T("\u5173\u95ED");
                    AutomationProperties.SetName(captionClose, T("\u5173\u95ED"));
                    UiLanguageChanged?.Invoke();
                };
                menu.Items.Add(choice);
            }
            menu.Opened += (_, __) =>
            {
                foreach (MenuItem item in menu.Items) item.IsChecked = (string)item.Tag == UiLocale;
            };
            picker.Click += (_, __) => menu.IsOpen = true;
            caption.Children.Add(picker);
        }

        /// <summary>Closes and hides the picker when language selection is no longer available.</summary>
        internal void LockLanguage()
        {
            if (languagePicker == null) return;
            languagePicker.ContextMenu.IsOpen = false;
            languagePicker.IsEnabled = false;
            languagePicker.Visibility = Visibility.Collapsed;
        }

        /// <summary>Creates a frozen brush from the setup palette.</summary>
        internal static SolidColorBrush ColorBrush(string color)
        {
            var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(color);
            brush.Freeze();
            return brush;
        }

        /// <summary>Uses a rounded button template with visible hover and keyboard focus states.</summary>
        internal static Button ModernButton(string text, bool primary)
        {
            var button = new Button { Content = text, MinWidth = 82, FontSize = 14, Padding = new Thickness(16, 7, 16, 7),
                Background = ColorBrush(primary ? "#9B492D" : "#FFFFFF"), Foreground = primary ? Brushes.White : ColorBrush("#34435C"),
                BorderBrush = ColorBrush(primary ? "#9B492D" : "#DCE3EE"), BorderThickness = new Thickness(1) };
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(content);
            var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
            var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(OpacityProperty, 0.85)); template.Triggers.Add(hover);
            var focus = new Trigger { Property = IsKeyboardFocusedProperty, Value = true };
            focus.Setters.Add(new Setter(Control.BorderBrushProperty, ColorBrush("#6E321E")));
            focus.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(2))); template.Triggers.Add(focus);
            button.Template = template;
            return button;
        }
    }

    /// <summary>Automatically installs to the fixed product directory with progress and a single close control.</summary>
    internal sealed class InstallerWindow : SetupWindow
    {
        private readonly LocalRelease package;
        private readonly string removalTarget;
        private readonly StackPanel statusPanel;
        private readonly DockPanel statusRow;
        private readonly TextBlock heading;
        private readonly Border successMark;
        private readonly ScrollViewer details;
        private readonly TextBlock detailText;
        private readonly Grid progressArea;
        private readonly ProgressBar progress;
        private readonly Button action;
        private readonly TextBlock launchHint;
        private readonly CheckBox deleteData;
        private readonly bool removing;
        private readonly bool currentUser;
        private readonly bool approvedRemoval;
        private readonly string effectiveLocale;
        private readonly int launcherId;
        private readonly long launcherTicks;
        private CancellationTokenSource cancellation;
        private bool completed;
        private bool closeRequested;
        private bool dataCleared;

        /// <summary>Builds the local installer screen without vendor SDKs or external UI resources.</summary>
        internal InstallerWindow(string[] args, LocalRelease package = null, string manualLocale = null) : base(manualLocale)
        {
            this.package = package;
            approvedRemoval = args.Length >= 4 && args[0] == "--remove-approved";
            removing = approvedRemoval || args.Length == 2 && (args[0] == "--remove" || args[0] == "--remove-user");
            currentUser = args.Length > 0 && (args[0] == "--install-user" || args[0] == "--remove-user");
            Title = T(removing ? "卸载 FastGoTo" : "安装 FastGoTo");
            effectiveLocale = manualLocale ?? (removing ? Locale : Program.CaptureEffectiveLocale());
            if (approvedRemoval)
            {
                launcherId = int.Parse(args[2]); launcherTicks = long.Parse(args[3]);
                dataCleared = args.Length == 5 && args[4] == "--data-cleared";
            }
            removalTarget = removing ? args[1] : null;
            Body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Body.RowDefinitions.Add(new RowDefinition());
            Body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            statusPanel = new StackPanel();
            Body.Children.Add(statusPanel);
            statusRow = new DockPanel();
            successMark = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11),
                Background = ColorBrush("#E6F3ED"), Margin = new Thickness(0, 0, 9, 0), Visibility = Visibility.Collapsed,
                Child = new System.Windows.Shapes.Path { Data = Geometry.Parse("M 0,5 L 4,9 L 11,0"),
                    Stroke = ColorBrush("#277658"), StrokeThickness = 1.5, HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center } };
            statusRow.Children.Add(successMark);
            heading = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center };
            statusRow.Children.Add(heading);
            statusPanel.Children.Add(statusRow);

            progressArea = new Grid { Margin = new Thickness(19, 0, 19, 0), IsHitTestVisible = false,
                Visibility = Visibility.Collapsed };
            progressArea.RowDefinitions.Add(new RowDefinition());
            progressArea.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            progressArea.RowDefinitions.Add(new RowDefinition());
            Grid.SetRowSpan(progressArea, Frame.RowDefinitions.Count);
            Frame.Children.Add(progressArea);

            progress = new ProgressBar { Height = 2, Minimum = 0, Maximum = 100,
                HorizontalAlignment = HorizontalAlignment.Stretch, Foreground = ColorBrush("#9B492D"),
                Background = ColorBrush("#E6DED9"), BorderThickness = new Thickness(0) };
            var track = new FrameworkElementFactory(typeof(Border), "PART_Track");
            track.SetValue(Border.CornerRadiusProperty, new CornerRadius(1));
            track.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            var indicator = new FrameworkElementFactory(typeof(Border), "PART_Indicator");
            indicator.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Left);
            indicator.SetValue(Border.CornerRadiusProperty, new CornerRadius(1));
            indicator.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.ForegroundProperty));
            track.AppendChild(indicator);
            progress.Template = new ControlTemplate(typeof(ProgressBar)) { VisualTree = track };
            Grid.SetRow(progress, 1);
            progressArea.Children.Add(progress);

            detailText = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = ColorBrush("#5B687C") };
            details = new ScrollViewer { Content = detailText, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 8, 0, 8), Visibility = Visibility.Collapsed };
            Grid.SetRow(details, 1);
            Body.Children.Add(details);

            var footer = new DockPanel();
            Grid.SetRow(footer, 2);
            Body.Children.Add(footer);
            action = ModernButton(T(removing ? "卸载" : "关闭"), true);
            action.IsDefault = true; action.MinHeight = 35; action.HorizontalAlignment = HorizontalAlignment.Right;
            action.Click += ActionClicked;
            DockPanel.SetDock(action, Dock.Right);
            footer.Children.Add(action);
            if (removing)
            {
                var administrator = Program.IsAdministrator();
                deleteData = new CheckBox { IsChecked = dataCleared, IsEnabled = !administrator,
                    Foreground = ColorBrush("#34435C"), Background = Brushes.White, BorderBrush = ColorBrush("#7A8799"),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 14, 0),
                    Content = new TextBlock { Text = T("删除应用数据和设置"), TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                    Template = DeleteDataTemplate() };
                var cleanupDescription = T(administrator
                    ? "管理员模式仅卸载程序. 如需清理当前用户数据, 请以普通用户启动卸载程序."
                    : "将清除默认目录中的应用文件并重置普通设置. 凭据、恢复信息、授权、数据库中的脚本配置和历史、自选项目会保留.");
                if (!currentUser && !administrator)
                    cleanupDescription += Environment.NewLine + T("选择清理时, 数据清理会先于卸载程序的管理员授权执行.");
                deleteData.ToolTip = new TextBlock { Text = cleanupDescription, MaxWidth = 320, TextWrapping = TextWrapping.Wrap };
                ToolTipService.SetShowOnDisabled(deleteData, true);
                AutomationProperties.SetName(deleteData, T("删除应用数据和设置"));
                footer.Children.Add(deleteData);
            }
            else
            {
                launchHint = new TextBlock { Text = T("可以从开始菜单打开 FastGoTo."), FontSize = 13, TextWrapping = TextWrapping.Wrap,
                    Foreground = ColorBrush("#5B687C"), VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 0, 12, 0), Visibility = Visibility.Collapsed };
                footer.Children.Add(launchHint);
            }
            if (removing && !approvedRemoval)
            {
                heading.Text = T("卸载应用");
                progress.Visibility = Visibility.Collapsed;
                CenterStatusRow();
            }
            else if (removing) ShowOperationStart();
            else
            {
                EnableLanguagePicker();
                ShowReleaseCheck();
                UiLanguageChanged += () =>
                {
                    Title = T("安装 FastGoTo");
                    launchHint.Text = T("可以从开始菜单打开 FastGoTo.");
                    ShowReleaseCheck();
                };
            }
            Closing += OnClosing;
            if (!removing || approvedRemoval) Loaded += AutoInstall;
        }

        /// <summary>Keeps checked and unchecked cleanup choices distinguishable in the light setup palette.</summary>
        private static ControlTemplate DeleteDataTemplate()
        {
            var layout = new FrameworkElementFactory(typeof(DockPanel));
            layout.SetValue(Panel.BackgroundProperty, Brushes.Transparent);
            var box = new FrameworkElementFactory(typeof(Border), "Box");
            box.SetValue(WidthProperty, 16.0);
            box.SetValue(HeightProperty, 16.0);
            box.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            box.SetValue(MarginProperty, new Thickness(0, 0, 8, 0));
            box.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
            box.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            box.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            box.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            var mark = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path), "Mark");
            mark.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 0,4 L 3,7 L 9,0"));
            mark.SetValue(System.Windows.Shapes.Shape.StrokeProperty, ColorBrush("#9B492D"));
            mark.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, 1.5);
            mark.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            mark.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            mark.SetValue(VisibilityProperty, Visibility.Collapsed);
            box.AppendChild(mark);
            layout.AppendChild(box);
            var label = new FrameworkElementFactory(typeof(ContentPresenter));
            label.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            layout.AppendChild(label);

            var template = new ControlTemplate(typeof(CheckBox)) { VisualTree = layout };
            var selected = new Trigger { Property = CheckBox.IsCheckedProperty, Value = true };
            selected.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible, "Mark"));
            template.Triggers.Add(selected);
            var disabled = new Trigger { Property = IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(OpacityProperty, 0.75, "Box"));
            template.Triggers.Add(disabled);
            return template;
        }

        /// <summary>Starts release discovery or an already-authorized removal.</summary>
        private async void AutoInstall(object sender, RoutedEventArgs e)
        {
            await RunAsync();
        }

        /// <summary>Confirms or retries uninstallation, or closes a completed operation.</summary>
        private async void ActionClicked(object sender, RoutedEventArgs e)
        {
            if (completed || !removing && cancellation != null) { Close(); return; }
            await RunAsync();
        }

        /// <summary>Confirms the exact selected release before installing it, or runs the selected removal.</summary>
        private async Task RunAsync()
        {
            if (cancellation != null) return;
            SourceConfiguration config;
            string target;
            bool preserveSources;
            try
            {
                target = removing ? removalTarget : currentUser ? InstallationScope.SelectCurrentUserRoot() :
                    InstallationScope.MachineRoot;
                var installedSources = Path.Combine(target, "FastGoToSetup.sources.json");
                preserveSources = package != null && File.Exists(installedSources);
                config = removing ? null : SourceConfiguration.Load(preserveSources ? installedSources :
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FastGoToSetup.sources.json"));
                if (!removing && (string.IsNullOrWhiteSpace(Program.PublicKey()) ||
                    package == null && !Array.Exists(config.Sources, item => !string.IsNullOrWhiteSpace(item.ManifestUrl) && !string.IsNullOrWhiteSpace(item.AssetBaseUrl))))
                    throw new InvalidOperationException(T("安装服务尚未准备就绪, 请使用正式发布的安装程序."));
            }
            catch (Exception error) { ShowFailure(InstallerEngine.OperationFailure(error, removalTarget, UiLocale, out _)); return; }
            var operation = new CancellationTokenSource();
            cancellation = operation;
            var handedOff = false;
            var consentSaveFailed = false;
            try
            {
                var publicKey = Program.PublicKey();
                Action<double> reportProgress = value => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (cancellation == operation && !completed && !closeRequested) progress.Value = value;
                }));
                Action payloadReady = () => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (cancellation == operation && !completed && !closeRequested) ShowInstalling();
                }));
                var engine = new InstallerEngine(preserveSources ? null : config, publicKey, null, reportProgress, currentUser);
                engine.PayloadReady += payloadReady;
                var token = operation.Token;
                if (removing)
                {
                    ShowOperationStart();
                    var clearData = deleteData.IsChecked == true && !dataCleared;
                    await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (clearData) { engine.ClearUserData(target); dataCleared = true; }
                        token.ThrowIfCancellationRequested();
                        if (!currentUser && !Program.IsAdministrator())
                        {
                            Program.RemoveMachineApproved(target, dataCleared);
                            handedOff = true;
                        }
                        else
                        {
                            if (approvedRemoval) Program.WaitForInstalledLauncher(target, launcherId, launcherTicks);
                            engine.Uninstall(target);
                        }
                    });
                }
                else
                {
                    using (var source = package == null ? new SourceClient(config, publicKey, null) : null)
                    {
                        var release = package?.Release ?? await ResolveOnlineReleaseAsync(source, token);
                        Program.DemandTargetManifestScope(release.Manifest, InstallationScope.FromRoot(target));
                        var requiresAgreement = await Task.Run(() => InstallerConsent.RequiresAgreement(target, release, publicKey), token);
                        (string Region, string Locale, long AcceptedAtUtc) decision = default;
                        if (requiresAgreement)
                        {
                            var suggestion = source != null && release.Manifest.Legal.RequiresRegionChoice
                                ? await source.GetAgreementRegionAsync(token) : null;
                            decision = await ConfirmAgreementAsync(release.Manifest, suggestion, token);
                        }
                        token.ThrowIfCancellationRequested();
                        if (requiresAgreement && decision.AcceptedAtUtc == 0)
                        {
                            closeRequested = true;
                            return;
                        }
                        LockLanguage();
                        var payloadLocale = ManualUiLocale ?? effectiveLocale;
                        ShowOperationStart();
                        if (!currentUser && !Program.IsAdministrator())
                            await Task.Run(() => InstallerConsent.InstallMachineAsync(target, release, payloadLocale,
                                token, package != null, reportProgress, payloadReady));
                        else if (source != null)
                            await Task.Run(() => engine.InstallOnlineAsync(target, token, release, source, payloadLocale));
                        else
                            await Task.Run(() => engine.InstallAsync(target, token, release, package.Root, effectiveLocale: payloadLocale));

                        if (decision.AcceptedAtUtc > 0 && !token.IsCancellationRequested)
                        {
                            heading.Text = T("正在保存同意记录…");
                            consentSaveFailed = !await Task.Run(() => InstallerConsent.SaveAsync(target, release,
                                decision.AcceptedAtUtc, decision.Locale, decision.Region, publicKey));
                        }
                    }
                }
                if (handedOff) { closeRequested = true; return; }
                ShowCompleted(consentSaveFailed, engine.RetiredInstallationPath);
            }
            catch (Win32Exception error) when (error.NativeErrorCode == 1223)
            {
                ShowFailure(T(!removing ? "管理员授权已取消. 你可以重试安装." : dataCleared ?
                    "管理员授权已取消. 数据清理已完成, 程序尚未卸载, 可以重试卸载." :
                    "管理员授权已取消. 程序尚未卸载, 可以重试."));
            }
            catch (OperationCanceledException)
            {
                ShowFailure(T(removing ? dataCleared ? "数据清理已完成, 程序尚未卸载, 可以重试卸载." :
                    "卸载已取消." : "安装已取消. 你可以稍后重试."));
            }
            catch (InstallManifest.ExistingInstallationManifestException error)
            {
                ShowFailure(error.Message, offerRetry: false);
            }
            catch (Exception error)
            {
                var message = InstallerEngine.OperationFailure(error, target, UiLocale, out var hasPathGuidance);
                ShowFailure(message + (removing && dataCleared ? Environment.NewLine +
                    T("数据清理已完成, 程序尚未卸载, 可以重试卸载.") : ""), offerRetry: !hasPathGuidance);
            }
            finally
            {
                operation.Dispose(); cancellation = null;
                if (deleteData != null) deleteData.IsEnabled = !Program.IsAdministrator() && !dataCleared && !completed;
                if (closeRequested) Close();
                else if (removing && !completed) action.Visibility = Visibility.Visible;
            }
            if (!removing && completed && !closeRequested && !consentSaveFailed)
            {
                await Task.Delay(TimeSpan.FromSeconds(10));
                if (IsVisible) Close();
            }
        }

        /// <summary>Resolves the online release once and verifies the metadata used by the downloads and confirmation.</summary>
        private static async Task<ReleaseDownload> ResolveOnlineReleaseAsync(SourceClient source, CancellationToken token)
        {
            var release = await source.LoadReleaseAsync(token).ConfigureAwait(false);
            release.Manifest = source.VerifyOnlineInstallerManifest(release);
            return release;
        }

        /// <summary>Shows the signed documents in the setup window and captures the explicit click time.</summary>
        private async Task<(string Region, string Locale, long AcceptedAtUtc)> ConfirmAgreementAsync(InstallManifest manifest,
            string suggestedRegion, CancellationToken token)
        {
            var agreement = new InstallerAgreementPanel(this, manifest, suggestedRegion);
            statusRow.Visibility = Visibility.Collapsed;
            action.Visibility = Visibility.Collapsed;
            var height = Height;
            Height = Math.Max(height, Math.Min(manifest.Legal.RequiresRegionChoice ? 440 : 385, SystemParameters.WorkArea.Height));
            Grid.SetRowSpan(agreement, Body.RowDefinitions.Count);
            Body.Children.Add(agreement);
            UiLanguageChanged += agreement.RefreshLanguage;
            try { return await agreement.WaitAsync(token); }
            finally
            {
                UiLanguageChanged -= agreement.RefreshLanguage;
                Body.Children.Remove(agreement);
                Height = height;
                statusRow.Visibility = Visibility.Visible;
            }
        }

        /// <summary>Shows metadata retrieval separately from payload download and installation.</summary>
        private void ShowReleaseCheck()
        {
            heading.Text = T("正在检查可用版本…");
            CenterStatusRow();
            action.Content = T("取消");
            action.IsDefault = false;
        }

        /// <summary>Shows only the status and progress while an operation is running.</summary>
        private void ShowOperationStart()
        {
            heading.Text = T(removing ? "正在卸载…" : package == null ? "正在下载安装文件..." : "正在安装…");
            progress.Value = 0;
            progress.Visibility = Visibility.Visible;
            progressArea.Visibility = Visibility.Visible;
            MoveStatusTo(progressArea);
            Grid.SetRowSpan(statusRow, 1);
            statusRow.HorizontalAlignment = HorizontalAlignment.Stretch;
            statusRow.VerticalAlignment = VerticalAlignment.Bottom;
            statusRow.Margin = new Thickness(0, 0, 0, 14);
            details.Visibility = Visibility.Collapsed;
            action.Visibility = Visibility.Collapsed;
            if (deleteData != null)
            {
                deleteData.IsEnabled = false;
                deleteData.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>Updates the single status line once the installer no longer needs downloads.</summary>
        private void ShowInstalling()
        {
            heading.Text = T("正在安装…");
        }

        /// <summary>Displays success in place, preserving the window geometry and the cleanup choice.</summary>
        private void ShowCompleted(bool consentSaveFailed, string retiredInstallation)
        {
            if (completed) return;
            completed = true;
            progress.Value = 100;
            heading.Text = T(removing ? "卸载完成" : "安装完成");
            progressArea.Visibility = Visibility.Collapsed;
            progress.Visibility = Visibility.Collapsed;
            CenterStatusRow();
            action.Content = T("关闭");
            action.IsDefault = true;
            action.Visibility = Visibility.Visible;
            if (!removing)
            {
                if (consentSaveFailed || retiredInstallation != null)
                {
                    MoveStatusTo(statusPanel);
                    Grid.SetRowSpan(statusRow, 1);
                    statusRow.HorizontalAlignment = HorizontalAlignment.Stretch;
                    var consentNotice = consentSaveFailed ? T("未能保存同意记录。首次启动 FastGoTo 时可以再次确认。") : null;
                    var retainedNotice = retiredInstallation == null ? null : T("原安装目录中剩余的文件已保留在 {0}。", retiredInstallation);
                    detailText.Text = string.Join(Environment.NewLine, new[] { consentNotice, retainedNotice }.Where(text => text != null));
                    details.Visibility = Visibility.Visible;
                }
                launchHint.Visibility = Visibility.Visible;
                return;
            }

            successMark.Visibility = Visibility.Visible;
            deleteData.IsEnabled = false;
            deleteData.Visibility = Visibility.Collapsed;
            deleteData.ToolTip = null;
            if (retiredInstallation != null)
            {
                MoveStatusTo(statusPanel);
                Grid.SetRowSpan(statusRow, 1);
                statusRow.HorizontalAlignment = HorizontalAlignment.Stretch;
                detailText.Text = T("原安装目录中剩余的文件已保留在 {0}。", retiredInstallation);
                details.Visibility = Visibility.Visible;
            }
        }

        /// <summary>Shows a useful retry state without exposing installation location or mirror selection controls.</summary>
        private void ShowFailure(string message, bool offerRetry = true)
        {
            LockLanguage();
            heading.Text = T(removing ? "未能完成卸载" : "未能完成安装");
            detailText.Text = removing || !offerRetry ? message :
                message + Environment.NewLine + T("关闭后重新打开安装程序即可重试.");
            details.ScrollToTop();
            details.Visibility = Visibility.Visible;
            if (!removing) action.Visibility = Visibility.Collapsed;
            progressArea.Visibility = Visibility.Collapsed;
            progress.Visibility = Visibility.Collapsed;
            MoveStatusTo(statusPanel);
            Grid.SetRowSpan(statusRow, 1);
            statusRow.HorizontalAlignment = HorizontalAlignment.Stretch;
            statusRow.VerticalAlignment = VerticalAlignment.Top;
            statusRow.Margin = new Thickness(0);
            if (removing)
            {
                deleteData.Visibility = Visibility.Visible;
                action.Visibility = Visibility.Visible;
            }
        }

        /// <summary>Uses the same centered status position for the confirmation and completion pages.</summary>
        private void CenterStatusRow()
        {
            MoveStatusTo(Frame);
            Grid.SetRowSpan(statusRow, Frame.RowDefinitions.Count);
            statusRow.HorizontalAlignment = HorizontalAlignment.Center;
            statusRow.VerticalAlignment = VerticalAlignment.Center;
            statusRow.Margin = new Thickness(0);
        }

        /// <summary>Reuses the status row as the window moves between progress, completion and error layouts.</summary>
        private void MoveStatusTo(Panel parent)
        {
            if (statusRow.Parent == parent) return;
            ((Panel)statusRow.Parent).Children.Remove(statusRow);
            parent.Children.Insert(0, statusRow);
        }

        /// <summary>Keeps the window alive until an in-flight installation safely completes or cancels.</summary>
        private void OnClosing(object sender, CancelEventArgs e)
        {
            if (cancellation == null) return;
            closeRequested = true;
            cancellation.Cancel(); e.Cancel = true;
            if (!completed) heading.Text = T("正在结束当前操作, 请稍候...");
        }
    }
}
