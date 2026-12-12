using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using fast.cmds;
using fast.utils;
using FastContracts;
using QRCoder;

namespace fast.tools {
  /// <summary>Shows a preferred sign-in method and switches to the WeChat code within the same window.</summary>
  [Tool(Name = "登录 FastGoTo", IsUseForTopWindow = false)]
  public partial class LoginWindow : Window {
    private static readonly TimeSpan GoogleCheckoutPollDuration = TimeSpan.FromMinutes(10);
    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    private LoginProviderSelection providers;
    private bool closed;
    private bool probing;
    private bool initialProbeStarted;
    private bool startingLogin;
    private bool accountRead;
    private bool initialAccountReadPending = true;
    private bool providerChosen;
    private bool weChatLayout;
    private bool settlingLogin;
    private string lastLoginProvider;
    private string loginProvider;
    private Task loginTask;
    private CancellationTokenSource loginAttempt;
    private Uri weChatLoginUri;
    private EmbeddedWeChatLoginPanel weChatLoginView;
    private bool committingRecovery;
    private readonly LicenseResetPreparation recovery;
    private bool recoveryPurchaseOffered;
    internal LicenseRecoveryLoginResult RecoveryResult { get; private set; } = LicenseRecoveryLoginResult.Cancelled;
    private bool subscriptionMode;
    private bool refreshingSubscription;
    private bool openingGoogleSubscription;
    private CancellationTokenSource googleCheckoutPolling;
    private ForegroundStatusPoll loginStatusPoll;
    private ForegroundStatusPoll googleCheckoutStatusPoll;
    private ForegroundStatusPoll googleManagementStatusPoll;
    private ForegroundStatusPoll weChatPaymentStatusPoll;
    private bool checkingWeChatPayment;
    private bool weChatPaymentAvailable;
    private LicenseRuntime.AccountStatus weChatPaymentAfterLogin;
    private bool choosingSubscriptionLogin;
    private CancellationTokenSource weChatPaymentCancellation;
    private LicenseRuntime.WeChatCheckoutStatus weChatCheckout;
    private readonly DispatcherTimer weChatQrTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer refundDeadlineTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
    private Uri renderedWeChatCode;
    private string weChatPaymentNotice;
    private bool weChatPaymentComplete;
    private LicenseRuntime.AccountStatus refundAccount;
    private LicenseServiceClient.WeChatRefundStatus weChatRefund;
    private bool checkingWeChatRefund;
    private bool submittingWeChatRefund;
    private string weChatRefundNotice;
    private LicenseRuntime.AccountStatus googleSubscriptionAccount;
    private LicenseServiceClient.GoogleSubscriptionDetails googleSubscriptionDetails;
    private LicenseSessionResponse subscriptionInfo;
    private LicenseRuntime.AccountStatus account;
    private readonly LicenseAccessStatus? restriction;
    private readonly bool previouslySubscribed;
    private LoginStatus status = LoginStatus.Loading;

    private enum LoginStatus {
      Loading, Available, Unavailable, Starting, Browser, WeChatLoading, WeChatScan, WeChatAwaitingPhone, WeChatConfirming, WeChatLoadFailed,
      WeChatCancelled, WeChatSessionEnded, GoogleLoginTimedOut, LoginUnavailable, LoginFailed, PreviousSignOutPending,
      Success, AccountExpired, AccountActionFailed, SignOutUnconfirmed, SignOutLocalCleanupFailed, SignOutKeyMissing, SubscriptionRequired,
      SubscriptionLinkFailed, SubscriptionBrowserFailed, SubscriptionUnavailable
    }

    /// <summary>Creates the single-instance manual-input window using the existing physical sizing and monitor centering.</summary>
    public LoginWindow() : this(restriction: null) {
    }

    /// <summary>Creates the subscription window for a caller-selected starting display.</summary>
    internal LoginWindow(System.Windows.Forms.Screen initialScreen) : this(restriction: null, initialScreen: initialScreen) {
    }

    /// <summary>Shows a fixed restriction reason without exposing decrypted grants or server diagnostics.</summary>
    internal LoginWindow(LicenseAccessStatus? restriction, bool previouslySubscribed = false, LicenseResetPreparation recovery = null,
      bool openSubscription = false, System.Windows.Forms.Screen initialScreen = null) {
      this.recovery = recovery;
      recoveryPurchaseOffered = recovery != null && openSubscription;
      this.restriction = restriction;
      this.previouslySubscribed = previouslySubscribed;
      var target = App.LastWindowHwnd != IntPtr.Zero ? App.LastWindowHwnd : WindowApi.GetForegroundWindow();
      var screen = initialScreen ?? System.Windows.Forms.Screen.FromHandle(target);
      InitializeComponent();
      LayoutUpdated += (_, __) => {
        CenterSubscriptionStatusText(ManagedSubscriptionStatus);
        CenterSubscriptionStatusText(GoogleSubscriptionStatus);
        CenterSubscriptionStatusText(WeChatSubscriptionStatus);
      };
      InputHook.RequireManualInput(this);
      if (recovery == null) {
        if (initialScreen?.Primary == true) {
          var workArea = SystemParameters.WorkArea;
          WindowStartupLocation = WindowStartupLocation.Manual;
          Left = workArea.Left + Math.Max(0, (workArea.Width - Width) / 2);
          Top = workArea.Top + Math.Max(0, (workArea.Height - Height) / 2);
        }
        PhysicalDpiWindowScaler.Enable(this, Width, Height);
      } else WindowStartupLocation = WindowStartupLocation.CenterScreen;
      Icon = BitmapFrame.Create(new Uri(Path.Combine(App.appPath, "ico.ico"), UriKind.Absolute));
      TitleActions.MaximizeButton.Visibility = Visibility.Collapsed;
      if (recovery == null) Settings.LocalizedCommandsRefreshed += OnLocalizedCommandsRefreshed;
      RefreshText();
      weChatQrTimer.Tick += (_, __) => RenderWeChatCheckout();
      Activated += (_, __) => {
        if (subscriptionMode && !choosingSubscriptionLogin && account?.Provider == "google")
          LicenseRuntime.RequestGoogleManagementActivationCheck(account);
      };
      Closed += (_, __) => ObserveStatusPoll(ref googleManagementStatusPoll, null);
      refundDeadlineTimer.Tick += (_, __) => {
        if (!EligibleWeChatRefund() && !EligibleGoogleRefund()) RenderState();
      };
      Closing += (_, e) => { if (committingRecovery) e.Cancel = true; };
      Loaded += async (sender, args) => {
        if (recovery == null) F.toMidOfScreen(this, screen);
        if (openSubscription && recovery != null) {
          openSubscription = false;
          if (!IsWeChatRecoveryPurchase() && LicenseServiceClient.TryGetSubscriptionUri(out _)) OpenSubscriptionWebsite();
        }
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => {
          if (recovery == null && !closed) F.toMidOfScreen(this, screen);
        }));
        if (subscriptionMode && recovery == null) await LicenseRuntime.AwaitInteractiveAccountUseAsync();
        if (closed) return;
        if (recovery == null) await ReadConnectedAccountAsync();
        if (subscriptionMode) await RefreshSubscriptionAsync(false);
        initialAccountReadPending = false;
        if (closed) return;
        RefreshText();
        TryStartDefaultWeChat();
        if (subscriptionMode) _ = ProbeWeChatPaymentAsync();
        _ = UpdateWeChatRefundAsync();
        if (!initialProbeStarted && !closed) await ProbeAsync();
      };
      Closed += (_, __) => {
        closed = true;
        CloseWeChatLoginView();
        weChatQrTimer.Stop();
        refundDeadlineTimer.Stop();
        WeChatQrImage.Source = null;
        if (recovery == null) Settings.LocalizedCommandsRefreshed -= OnLocalizedCommandsRefreshed;
        lifetime.Cancel();
        lifetime.Dispose();
      };
    }

    /// <summary>Opens subscription information and reconnects an available saved account session.</summary>
    internal async Task ShowSubscriptionAsync() {
      var wasSubscription = subscriptionMode;
      subscriptionMode = true;
      RefreshText();
      // A new window's Loaded handler checks the account after the caller shows it.
      if (!IsLoaded) return;
      await LicenseRuntime.AwaitInteractiveAccountUseAsync();
      if (closed) return;
      if (!IsLoaded || initialAccountReadPending) return;
      if (!wasSubscription && !providerChosen && IsWeChatWaiting) {
        await StopWeChatAsync();
        weChatLayout = false;
      }
      await RefreshSubscriptionAsync(false, readConnectedAccount: true);
      if (closed) return;
      _ = ProbeWeChatPaymentAsync();
      _ = UpdateWeChatRefundAsync();
    }

    /// <summary>Formats a valid expiry as a local calendar date for both subscription views.</summary>
    internal static string FormatSubscriptionDate(long seconds) {
      return FormatSubscriptionTimestamp(seconds, "yyyy-MM-dd");
    }

    /// <summary>Formats a valid subscription timestamp in local time.</summary>
    private static string FormatSubscriptionTimestamp(long seconds, string format) {
      if (seconds <= 0 || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds()) return "";
      return DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime()
        .ToString(format, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Shares the subscription window's expiration label with F12.</summary>
    internal static string SubscriptionExpiryLabel(string locale) {
      return TranslateForLocale("Expiration date", locale);
    }

    /// <summary>Centers the drawn glyphs inside the pill across localized and user-selected fonts.</summary>
    private static void CenterSubscriptionStatusText(TextBlock status) {
      if (!status.IsVisible) return;
      var ink = VisualTreeHelper.GetContentBounds(status);
      if (ink.IsEmpty) return;
      var y = (status.ActualHeight - ink.Top - ink.Bottom) / 2;
      if (!(status.RenderTransform is TranslateTransform offset) || Math.Abs(offset.Y - y) > 0.01)
        status.RenderTransform = new TranslateTransform(0, y);
    }

    /// <summary>Projects the date shown for an active Google subscription, including its first annual term.</summary>
    internal static long GoogleSubscriptionDisplayExpiry(LicenseRuntime.AccountStatus connected,
      LicenseServiceClient.GoogleSubscriptionDetails google, long now) {
      if (google == null || !HasGoogleSubscription(connected, google, now)) return 0;
      if (!google.RenewalOff && google.CanCancel && google.TrialUntil > now)
        return DateTimeOffset.FromUnixTimeSeconds(google.TrialUntil).AddYears(1).ToUnixTimeSeconds();
      return google.SubscriptionExpiresAt ?? 0;
    }

    /// <summary>Reads local status or explicitly refreshes the connected account and its signed authorization.</summary>
    private async Task RefreshSubscriptionAsync(bool verify, bool readConnectedAccount = false) {
      if (closed || !subscriptionMode || refreshingSubscription || openingGoogleSubscription || startingLogin ||
          weChatPaymentCancellation != null) return;
      var connected = account;
      refreshingSubscription = true;
      RenderState();
      var token = lifetime.Token;
      try {
        if (readConnectedAccount) {
          await ReadConnectedAccountAsync();
          if (closed) return;
          connected = account;
        }
        var confirmGoogle = verify && connected?.Provider == "google";
        if (!verify && connected == null) await LicenseRuntime.CheckDueAsync();
        await UpdateGoogleSubscriptionDetailsAsync(token, allowMirror: true);
        if (!IsSubscriptionAccountCurrent(connected)) return;
        var confirmed = await CheckSubscriptionWithRetryAsync(
          () => ReadSubscriptionStatusAsync(verify, connected, token),
          () => confirmGoogle && IsSubscriptionAccountCurrent(connected), token);
        if (!IsSubscriptionAccountCurrent(connected)) return;
        if (confirmGoogle && (!confirmed || CurrentGoogleSubscriptionDetails == null)) status = LoginStatus.AccountActionFailed;
        if (verify) StartupNavigation.UpdateSubscriptionOffer(subscriptionInfo);
      } catch (LicenseServiceClient.AccountSessionEndedException) {
        if (!closed) {
          await ReadConnectedAccountAsync();
          if (!closed && account == null) {
            status = LoginStatus.AccountExpired;
            if (verify) StartupNavigation.UpdateSubscriptionOffer(subscriptionInfo);
          }
        }
      } catch (OperationCanceledException) {
      } catch {
        if (IsSubscriptionAccountCurrent(connected) && verify) status = LoginStatus.AccountActionFailed;
        Log.ErrorOnlyLog(new InvalidOperationException("Subscription status is unavailable."));
      } finally {
        refreshingSubscription = false;
        if (!closed) {
          RefreshText();
          TryStartDefaultWeChat();
          TryContinueWeChatPayment();
        }
      }
    }

    /// <summary>Allows one more device authorization check while the same Google session is current.</summary>
    private static async Task<bool> CheckSubscriptionWithRetryAsync(Func<Task<bool>> check, Func<bool> canRetry, CancellationToken token) {
      var confirmed = await check();
      if (confirmed || !canRetry()) return confirmed;
      await Task.Delay(400, token);
      return canRetry() && await check();
    }

    /// <summary>Reads or refreshes the current subscription and resolves a missing grant against the connected account.</summary>
    private async Task<bool> ReadSubscriptionStatusAsync(bool verify, LicenseRuntime.AccountStatus connected, CancellationToken token) {
      try {
        var google = CurrentGoogleSubscriptionDetails;
        if (!verify && google?.MirrorCheckedAt > 0) return true;
        var googleExpiry = google?.SubscriptionExpiresAt;
        var result = await Task.Run(async () => verify ?
          await LicenseRuntime.RefreshAuthorizationAsync(token).ConfigureAwait(false) :
          LicenseRuntime.Perform(LicenseSessionOperation.Inspect), token);
        if (!IsSubscriptionAccountCurrent(connected)) return false;
        subscriptionInfo = result;
        var readAccount = verify && connected != null && NeedsAccountSubscriptionCheck(result.Status);
        if (readAccount) {
          result = await LicenseRuntime.RestoreAccountSubscriptionAsync(token, connected) ?? result;
          if (!IsSubscriptionAccountCurrent(connected)) return false;
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var confirmedNoEntitlement = connected?.Provider == "google" &&
          HasConfirmedGoogleNoEntitlement(CurrentGoogleSubscriptionDetails, now);
        if (result.Status == LicenseAccessStatus.LoginRequired && confirmedNoEntitlement) {
          result = await LicenseRuntime.ReconcileGoogleAuthorizationAsync(connected, token) ?? result;
          if (!IsSubscriptionAccountCurrent(connected)) return false;
          if (result.Status == LicenseAccessStatus.Free || result.Status == LicenseAccessStatus.FreeLimitReached)
            readAccount = true;
        }
        subscriptionInfo = result;
        if (readAccount) await ReadConnectedAccountAsync();
        return IsSubscriptionAccountCurrent(connected) &&
          (googleExpiry.HasValue || HasConfirmedSubscriptionStatus(subscriptionInfo, readAccount && account?.HasSubscription == false));
      } catch (Exception error) when (verify && connected?.Provider == "google" && !token.IsCancellationRequested &&
          (error is HttpRequestException || error is OperationCanceledException || error is LicenseServiceClient.AccountServiceUnavailableException)) {
        return false;
      }
    }

    /// <summary>Rejects results from a sign-in replaced while refresh was running.</summary>
    private bool IsSubscriptionAccountCurrent(LicenseRuntime.AccountStatus connected) {
      return !closed && (connected == null ? account == null : connected.MatchesAccount(account));
    }

    /// <summary>Accepts a signed active grant or a successful account check reporting no subscription.</summary>
    private static bool HasConfirmedSubscriptionStatus(LicenseSessionResponse info, bool noSubscriptionConfirmed) {
      return info?.Status == LicenseAccessStatus.Paid && info.HasAuthorization || noSubscriptionConfirmed;
    }

    /// <summary>Checks whether explicit refresh needs the connected account to resolve a missing or retired grant.</summary>
    private static bool NeedsAccountSubscriptionCheck(LicenseAccessStatus status) {
      return status == LicenseAccessStatus.LoginRequired || status == LicenseAccessStatus.Free ||
        status == LicenseAccessStatus.FreeLimitReached || status == LicenseAccessStatus.SubscriptionGrace;
    }

    /// <summary>Updates billing details for the current Google account and authorization.</summary>
    private async Task UpdateGoogleSubscriptionDetailsAsync(CancellationToken token, bool allowMirror = false) {
      googleSubscriptionDetails = null;
      googleSubscriptionAccount = null;
      var connected = account;
      if (closed || connected?.Provider != "google") return;
      try {
        var details = allowMirror
          ? await LicenseRuntime.GetGoogleSubscriptionDisplayDetailsAsync(connected, token)
          : await LicenseRuntime.GetGoogleSubscriptionDetailsAsync(connected, token);
        if (IsSubscriptionAccountCurrent(connected)) {
          googleSubscriptionAccount = connected;
          googleSubscriptionDetails = details;
        }
      } catch (OperationCanceledException) {
      } catch (LicenseServiceClient.AccountSessionEndedException) {
      } catch {
        Log.ErrorOnlyLog(new InvalidOperationException("Google subscription details are unavailable."));
      }
    }

    /// <summary>Reconnects the subscription provider or offers the other sign-in method.</summary>
    private async void SwitchSubscriptionLogin_Click(object sender, RoutedEventArgs e) {
      if (!CanSwitchSubscriptionLogin) return;
      googleCheckoutPolling?.Cancel();
      var provider = SubscriptionLoginProvider;
      weChatPaymentAfterLogin = null;
      weChatPaymentNotice = null;
      choosingSubscriptionLogin = true;
      providerChosen = true;
      weChatLayout = false;
      status = probing ? LoginStatus.Loading : LoginStatus.Available;
      RenderState();
      if (account == null && sender != ManagedSwitchProvider) {
        loginTask = RunLoginAsync(provider);
        await loginTask;
      } else if (providers?.IsAvailable(provider) != true || account != null && !providers.IsAvailable(account.Provider)) {
        await ProbeAsync();
      }
    }

    /// <summary>Leaves the provider picker and settles any pending sign-in before restoring subscription actions.</summary>
    private async void ReturnFromSubscriptionLogin_Click(object sender, RoutedEventArgs e) {
      if (closed || !choosingSubscriptionLogin || settlingLogin) return;
      if (loginAttempt != null) {
        settlingLogin = true;
        try {
          loginAttempt.Cancel();
          RenderState();
          await loginTask;
          if (closed) return;
          await ReadConnectedAccountAsync();
        } finally { settlingLogin = false; }
      }
      choosingSubscriptionLogin = false;
      weChatLayout = false;
      status = LoginStatus.Available;
      if (!closed) RenderState();
    }

    /// <summary>Refreshes only existing authorization after the user chooses the subscription action.</summary>
    private async void RefreshSubscription_Click(object sender, RoutedEventArgs e) {
      if (!CanUseLoginAlternatives) return;
      if (!await PrepareInteractiveSubscriptionActionAsync()) return;
      var resumeWeChat = IsWeChatWaiting;
      await StopWeChatAsync();
      if (closed) return;
      weChatPaymentNotice = null;
      if (account != null) status = LoginStatus.Available;
      await RefreshSubscriptionAsync(true);
      if (resumeWeChat && account == null && CanUseLoginAlternatives && !startingLogin && HasWeChatLogin)
        loginTask = RunLoginAsync("wechat");
      await ProbeWeChatPaymentAsync();
      await UpdateWeChatRefundAsync();
    }

    /// <summary>Loads the ordinary account and preferred layout independently of the Core subscription status.</summary>
    private async Task ReadConnectedAccountAsync() {
      try {
        var identity = await Task.Run(() => {
          var connected = LicenseRuntime.ReadAccountStatus();
          return (Connected: connected, LastProvider: connected?.Provider ?? LicenseRuntime.ReadLastLoginProvider());
        }, lifetime.Token);
        if (!closed) {
          SetConnectedAccount(identity.Connected);
          lastLoginProvider = identity.LastProvider;
          accountRead = true;
        }
      } catch (OperationCanceledException) { }
      catch { Log.ErrorOnlyLog(new InvalidOperationException("Account session is unavailable.")); }
      if (!closed) RefreshText();
    }

    /// <summary>Signs out of the ordinary account session through the same regional service.</summary>
    private async void SignOut_Click(object sender, RoutedEventArgs e) {
      if (!CanUseLoginAlternatives || startingLogin || account == null) return;
      googleCheckoutPolling?.Cancel();
      startingLogin = true;
      status = LoginStatus.Available;
      weChatPaymentNotice = null;
      RenderState();
      try {
        var connected = account;
        var token = lifetime.Token;
        var access = await Task.Run(() => LicenseRuntime.LogoutAccountAsync(connected, token), token);
        StartupNavigation.UpdateSubscriptionOffer(access);
        if (!IsSubscriptionAccountCurrent(connected)) return;
        subscriptionInfo = access;
        SetConnectedAccount(null);
        weChatLayout = false;
        providerChosen = false;
        status = providers?.HasAvailable == true ? LoginStatus.Available : LoginStatus.Unavailable;
      } catch (AccountDeviceKey.UnavailableException) {
        if (!closed) {
          await ReadConnectedAccountAsync();
          providerChosen = true;
          status = LoginStatus.SignOutKeyMissing;
        }
      } catch (LicenseServiceClient.AccountSessionEndedException) {
        if (!closed) {
          await ReadConnectedAccountAsync();
          if (account == null) status = LoginStatus.AccountExpired;
        }
      } catch (Exception error) {
        if (!closed) status = Equals(error.Data["FastGoTo.AccountLogoutStage"], "local-cleanup")
          ? LoginStatus.SignOutLocalCleanupFailed : LoginStatus.SignOutUnconfirmed;
      } finally {
        startingLogin = false;
        if (!closed) {
          RefreshText();
          TryStartDefaultWeChat();
        }
      }
    }

    private string DialogLocale => recovery == null ? Settings.Locale : I18n.NormalizeLocale(System.Globalization.CultureInfo.CurrentUICulture.Name);

    /// <summary>Shows the subscription view after sign-in and clears details from earlier sessions.</summary>
    private void SetConnectedAccount(LicenseRuntime.AccountStatus connected) {
      if (weChatPaymentAfterLogin != null && connected?.MatchesAccount(weChatPaymentAfterLogin) != true)
        weChatPaymentAfterLogin = null;
      if (account?.MatchesAccount(connected) != true) {
        googleCheckoutPolling?.Cancel();
        googleSubscriptionDetails = null;
        googleSubscriptionAccount = null;
      }
      account = connected;
      ObserveStatusPoll(ref googleManagementStatusPoll, LicenseRuntime.ReadGoogleManagementPoll(connected));
      if (recovery == null && connected != null) subscriptionMode = true;
    }

    /// <summary>Copies the current account's local database lookup key without sharing its credential.</summary>
    private async void CopyAccountLookupKey_Click(object sender, RoutedEventArgs e) {
      if (!HasAccountForSubscription || !CanUseLoginAlternatives || startingLogin) return;
      if (!await PrepareInteractiveSubscriptionActionAsync()) return;
      try {
        var key = LicenseRuntime.ReadAccountLookupKey(account);
        if (key == null) {
          SetConnectedAccount(null);
          RefreshText();
          return;
        }
        Clipboard.SetText(key);
      } catch {
        ToastNotification.Show(this, Translate("Could not copy the account lookup code"), NotificationKind.Error);
        return;
      }
      ToastNotification.Show(this, Translate("Account lookup code copied"));
    }

    /// <summary>Uses the startup UI language until the protected settings can be safely opened.</summary>
    private string Translate(string source, [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "") {
      return TranslateForLocale(source, DialogLocale, sourceFile);
    }

    /// <summary>Looks up labels in the window's companion translations for the specified locale.</summary>
    private static string TranslateForLocale(string source, string locale,
      [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "") {
      return I18nResources.Text(sourceFile, source, locale);
    }

    /// <summary>Updates every caption using the application's previously selected locale.</summary>
    private void RefreshText() {
      if (closed) return;
      Title = subscriptionMode ? Translate("Subscription") : Translate("Log in to FastGoTo");
      Subtitle.Text = recovery != null ? Translate("Sign in with an active subscription to recover your settings.") :
        restriction == LicenseAccessStatus.FreeLimitReached && previouslySubscribed ?
        Translate("Your subscription has expired and the free limit is reached. Try again later or renew your subscription.") :
        restriction == LicenseAccessStatus.FreeLimitReached ?
        Translate("Your free usage limit has been reached. Try again later or log in and subscribe to continue.") :
        restriction == LicenseAccessStatus.OnlineRequired ? Translate("Connect to the authorization service to continue.") :
        restriction == LicenseAccessStatus.LoginRequired ? Translate("Please log in again to restore authorization.") :
        Translate("Sign in to continue");
      FreeUsageText.Text = string.Format(Translate("Free usage: {0} uses in a rolling two-hour window. Log in and subscribe to unlock all features. Login alone does not reset usage."),
        LicenseSessionResponse.UsageLimitTenths / 10);
      RetryButton.Content = Translate("Retry");
      LoginStatusCheckButton.Content = Translate("Check sign-in status");
      WeChatPaymentStatusCheckButton.Content = Translate("Check payment status");
      LoginStatusCheckNote.Text = GoogleStatusCheckNote.Text = ManagedGoogleStatusCheckNote.Text = WeChatPaymentStatusCheckNote.Text =
        Translate("Automatic status checks are paused.");
      OtherLoginOptions.Text = Translate("Other sign-in options");
      GoogleSubscriptionAccount.Text = Translate("Google account connected");
      GoogleSubscriptionStatusLabel.Text = Translate("Subscription status");
      GoogleSubscriptionPeriod.Text = Translate("Annual subscription");
      GoogleSubscriptionPrice.Text = Translate("$ 7 / year");
      GoogleCheckoutBrowserHint.Text = Translate("Creem checkout stuck? Copy its URL into another browser.");
      GoogleSubscriptionRefresh.Content = Translate("Refresh subscription status");
      ManagedCopyAccountLookupKey.Content = GoogleCopyAccountLookupKey.Content = WeChatCopyAccountLookupKey.Content =
        Translate("Copy account lookup code");
      GoogleSubscriptionSignOut.Content = Translate("Sign out");
      SubscribeButton.ToolTip = Translate("Continue on the website. You may need to sign in again with the same Google account.");
      SwitchGoogleSubscriptionLoginIcon.Text = IconFont.switchArrows;
      SwitchGoogleSubscriptionLoginLabel.Text = Translate("Switch sign-in method");
      WeChatSubscriptionAccount.Text = Translate("WeChat account connected");
      SwitchSubscriptionLoginIcon.Text = IconFont.switchArrows;
      SwitchSubscriptionLoginLabel.Text = Translate("Switch sign-in method");
      ReturnFromSubscriptionLogin.Content = Translate("Back");
      WeChatSubscriptionStatusLabel.Text = Translate("Subscription status");
      WeChatSubscriptionStatus.Text = Translate("Not subscribed");
      WeChatSubscriptionPeriod.Text = Translate("Annual subscription");
      WeChatSubscriptionPrice.Text = Translate("¥ 39 / year");
      WeChatSubscriptionPayIcon.Text = IconFont.scanFrame;
      WeChatSubscriptionPayLabel.Text = Translate("Pay with WeChat");
      WeChatSubscriptionRefreshLabel.Text = Translate("Refresh subscription status");
      ManagedSubscriptionStatusLabel.Text = Translate("Subscription status");
      ManagedSwitchIcon.Text = IconFont.switchArrows;
      ManagedSwitchLabel.Text = Translate("Switch sign-in method");
      ManagedSubscriptionRefreshLabel.Text = Translate("Refresh subscription status");
      ManagedSignOutButton.Content = Translate("Sign out");
      ManagedCancelButton.Content = Translate("Cancel subscription");
      ManagedRefundButton.Content = Translate("Request refund");
      WeChatCheckoutHeading.Text = Translate("WeChat Pay");
      WeChatCheckoutSubtitle.Text = Translate("Start your FastGoTo annual subscription");
      WeChatCheckoutPrice.Text = Translate("CNY 39 per year");
      ReturnFromWeChatPay.Content = Translate("Back");
      WeChatPaymentCompleteTitle.Text = Translate("Your subscription is active.");
      DismissWeChatPaymentComplete.Content = Translate("Back");
      TitleActions.Locale = DialogLocale;
      RenderState();
    }

    /// <summary>Checks the permitted providers in parallel and keeps the preference independent of response order.</summary>
    private async Task ProbeAsync() {
      if (closed || probing || startingLogin) return;
      probing = true;
      initialProbeStarted = true;
      providers = null;
      status = LoginStatus.Loading;
      RenderState();
      var token = lifetime.Token;
      try {
        providers = new LoginProviderSelection(LicenseServiceClient.PreferredProvider);
        var names = new[] { "wechat", "google" }.Where(providers.Allows);
        var pending = names.ToDictionary(name => name, name => ProbeProviderAsync(name, token));
        RenderState();
        while (pending.Count != 0) {
          var completed = await Task.WhenAny(pending.Values);
          var provider = pending.First(item => ReferenceEquals(item.Value, completed)).Key;
          pending.Remove(provider);
          var available = await completed;
          if (closed || token.IsCancellationRequested) return;
          if (providers.Accept(provider, available)) {
            if (status == LoginStatus.Loading && providers.HasAvailable) status = LoginStatus.Available;
            RenderState();
            TryStartDefaultWeChat();
          }
        }
        if (status == LoginStatus.Loading) status = LoginStatus.Unavailable;
      } catch (OperationCanceledException) {
        if (!closed) status = LoginStatus.Unavailable;
      } catch {
        status = LoginStatus.Unavailable;
        Log.ErrorOnlyLog(new InvalidOperationException("Login availability configuration is unavailable."));
      } finally {
        probing = false;
        if (!closed) RenderState();
      }
    }

    /// <summary>Converts connectivity failures to unavailable results without exposing request or identity data in logs.</summary>
    private static async Task<bool> ProbeProviderAsync(string provider, CancellationToken token) {
      try {
        var available = await LicenseServiceClient.ProbeLoginAsync(provider, token);
        if (available || provider != "wechat") return available;
        await Task.Delay(750, token);
        return await LicenseServiceClient.ProbeLoginAsync(provider, token);
      }
      catch (OperationCanceledException) { return false; }
      catch {
        Log.ErrorOnlyLog(new InvalidOperationException("Login availability check failed."));
        return false;
      }
    }

    /// <summary>Applies provider visibility and localized loading, retry, or browser instructions.</summary>
    private void RenderState() {
      var paying = weChatPaymentCancellation != null || weChatPaymentComplete;
      var showSubscription = !paying && HasAccountForSubscription;
      var managedProvider = ManagedSubscriptionProvider;
      var showManaged = !paying && !choosingSubscriptionLogin &&
        (managedProvider != null || showSubscription && account.Provider != "google" && account.HasSubscription);
      var checkingLocalSubscription = subscriptionMode && initialAccountReadPending && recovery == null && account == null;
      var showLogin = !paying && !HasAccountForSubscription && !showManaged && !checkingLocalSubscription;
      var scanning = showLogin && weChatLayout;
      var preferred = providerChosen && loginProvider == "google" ? "google" : lastLoginProvider;
      var featured = providers?.Featured(preferred);
      if (choosingSubscriptionLogin && providers?.Allows(SubscriptionLoginProvider) != false) featured = SubscriptionLoginProvider;
      else if (providers == null && status == LoginStatus.Loading) featured = preferred == "google" ? "google" : "wechat";
      var primary = showLogin && !scanning ? featured : null;
      var secondary = showLogin ? providers?.OtherAvailable(scanning ? "wechat" : featured) : null;
      Heading.Text = showLogin && recovery == null ? Translate("Welcome to FastGoTo") : Title;
      Heading.Visibility = paying ? Visibility.Collapsed : Visibility.Visible;
      Subtitle.Visibility = showLogin && (!scanning || recovery != null || restriction != null) ? Visibility.Visible : Visibility.Collapsed;
      FreeUsageText.Visibility = showLogin && !subscriptionMode && recovery == null ? Visibility.Visible : Visibility.Collapsed;
      WeChatLoginPanel.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
      if (scanning) RenderWeChatLogin();
      else OpenWeChatLoginInBrowser.Visibility = RetryWeChatLogin.Visibility = CancelWeChatLogin.Visibility = Visibility.Collapsed;
      RenderProviderButton(PrimaryLogin, PrimaryLoginLabel, PrimaryLoginBadge, PrimaryLoginIcon, primary);
      RenderProviderButton(SecondaryLogin, SecondaryLoginLabel, SecondaryLoginBadge, SecondaryLoginIcon, secondary);
      ProviderDivider.Visibility = secondary == null ? Visibility.Collapsed : Visibility.Visible;
      ReturnFromSubscriptionLogin.Visibility = choosingSubscriptionLogin ? Visibility.Visible : Visibility.Collapsed;
      ReturnFromSubscriptionLogin.IsEnabled = !settlingLogin;
      var showWeChatSubscription = showSubscription && CanOfferWeChatPurchase();
      var showGoogleSubscription = showSubscription && !showManaged && CanOfferAccountPurchase("google");
      ManagedCopyAccountLookupKey.Visibility = showManaged && managedProvider != null && managedProvider == account?.Provider
        ? Visibility.Visible : Visibility.Collapsed;
      GoogleCopyAccountLookupKey.Visibility = showGoogleSubscription ? Visibility.Visible : Visibility.Collapsed;
      WeChatCopyAccountLookupKey.Visibility = showWeChatSubscription ? Visibility.Visible : Visibility.Collapsed;
      ManagedCopyAccountLookupKey.IsEnabled = GoogleCopyAccountLookupKey.IsEnabled = WeChatCopyAccountLookupKey.IsEnabled =
        CanUseLoginAlternatives && !startingLogin;
      var weChatRecovery = IsWeChatRecoveryPurchase();
      var showRecoveryOffer = !paying && recoveryPurchaseOffered && !weChatRecovery;
      var showOffer = showGoogleSubscription || showRecoveryOffer;
      var websiteAvailable = showGoogleSubscription || showRecoveryOffer && LicenseServiceClient.TryGetSubscriptionUri(out _);
      WeChatCheckoutPanel.Visibility = paying && !weChatPaymentComplete ? Visibility.Visible : Visibility.Collapsed;
      WeChatPaymentCompletePanel.Visibility = weChatPaymentComplete ? Visibility.Visible : Visibility.Collapsed;
      if (WeChatCheckoutPanel.Visibility == Visibility.Visible) RenderWeChatCheckout();
      SubscriptionOffer.Visibility = showOffer ? Visibility.Visible : Visibility.Collapsed;
      GoogleSubscriptionDetails.Visibility = showOffer ? Visibility.Visible : Visibility.Collapsed;
      GoogleSubscriptionIdentity.Visibility = GoogleSubscriptionActions.Visibility = showGoogleSubscription ? Visibility.Visible : Visibility.Collapsed;
      var googleDetails = CurrentGoogleSubscriptionDetails;
      var subscriptionRequest = initialAccountReadPending || refreshingSubscription ? "Checking subscription status…" : null;
      const string openingWebsite = "Opening the subscription website…";
      var googleRequest = openingGoogleSubscription ? openingWebsite : subscriptionRequest;
      RenderSubscriptionProgress(GoogleSubscriptionStatusBadge, GoogleSubscriptionSpinner, googleRequest);
      GoogleSubscriptionStatus.Text = GoogleSubscriptionStatusText();
      GoogleSubscriptionStatus.ToolTip = GoogleSubscriptionMirrorNote(googleDetails);
      // The billing service reports renewal off for a canceled trial even when no payment was made.
      var showTrial = showGoogleSubscription &&
        HasConfirmedGoogleNoEntitlement(googleDetails, DateTimeOffset.UtcNow.ToUnixTimeSeconds()) &&
        googleDetails.MirrorCheckedAt == 0 && !googleDetails.RenewalOff && !previouslySubscribed &&
        subscriptionInfo?.PreviouslySubscribed != true;
      SubscribeButton.Content = showTrial ? Translate("Start free trial") : Translate("Subscribe");
      GoogleSubscriptionNotice.Text = showTrial || !showGoogleSubscription ? Translate("Eligible first subscriptions get 30 days free, then renew annually.") :
        Translate("Renews automatically every year.");
      GoogleSubscriptionRefresh.IsEnabled = GoogleSubscriptionSignOut.IsEnabled = CanUseLoginAlternatives && !startingLogin;
      SwitchGoogleSubscriptionLoginButton.IsEnabled = CanSwitchSubscriptionLogin;
      SubscribeButton.IsEnabled = websiteAvailable && !startingLogin && CanUseLoginAlternatives &&
        googleCheckoutStatusPoll == null && status != LoginStatus.SubscriptionUnavailable && !(googleDetails?.MirrorCheckedAt > 0);
      GoogleCheckoutBrowserHint.Visibility = status == LoginStatus.SubscriptionUnavailable ? Visibility.Collapsed : Visibility.Visible;
      PurchaseUnavailableText.Text = weChatRecovery ? Translate("WeChat Pay is not available yet.") :
        Translate("Subscription purchase is not available yet.");
      PurchaseUnavailableText.Visibility = !paying && (weChatRecovery || showRecoveryOffer && !websiteAvailable) ?
        Visibility.Visible : Visibility.Collapsed;
      var alternateUnavailable = choosingSubscriptionLogin && !probing && !startingLogin && status == LoginStatus.Available &&
        providers?.IsAvailable(featured) != true;
      var weChatUnavailable = !choosingSubscriptionLogin && !probing && !startingLogin && status == LoginStatus.Available &&
        providers?.Allows("wechat") == true && !providers.IsAvailable("wechat") && providers.IsAvailable("google");
      RetryButton.Content = Translate(weChatUnavailable ? "Retry WeChat login" : "Retry");
      RetryButton.Visibility = showLogin && !scanning && (status == LoginStatus.Unavailable || alternateUnavailable || weChatUnavailable)
        ? Visibility.Visible : Visibility.Collapsed;
      RetryButton.IsEnabled = !startingLogin && !refreshingSubscription;
      string requestStatus = null;
      switch (status) {
        case LoginStatus.Loading: StatusText.Text = ""; requestStatus = checkingLocalSubscription
          ? "Checking subscription status…" : "Checking login availability…"; break;
        case LoginStatus.Unavailable: StatusText.Text = Translate("Unable to connect to the login service. Please retry."); break;
        case LoginStatus.Starting: StatusText.Text = ""; requestStatus = "Starting login…"; break;
        case LoginStatus.Browser: StatusText.Text = Translate("Continue login in your browser."); break;
        case LoginStatus.WeChatCancelled: StatusText.Text = Translate("WeChat login was cancelled. Select WeChat to try again."); break;
        case LoginStatus.WeChatSessionEnded: StatusText.Text = Translate("This WeChat login session has ended. Select WeChat to get a new code."); break;
        case LoginStatus.GoogleLoginTimedOut: StatusText.Text = Translate("Google sign-in timed out. Select Google to try again."); break;
        case LoginStatus.LoginUnavailable: StatusText.Text = Translate("Login is not available yet."); break;
        case LoginStatus.PreviousSignOutPending: StatusText.Text = Translate("The previous sign-out is still pending. Try signing in again to finish it."); break;
        case LoginStatus.LoginFailed: StatusText.Text = Translate("Unable to start login. Please retry."); break;
        case LoginStatus.SubscriptionRequired: StatusText.Text = Translate("Recovery requires an active subscription. Your settings were kept."); break;
        case LoginStatus.Success: StatusText.Text = Translate("Login completed."); break;
        case LoginStatus.AccountExpired: StatusText.Text = Translate("Your account session expired. Please sign in again."); break;
        case LoginStatus.SignOutKeyMissing: StatusText.Text = Translate("The device key is unavailable. Remote sign-out could not be confirmed. The old login will expire. Please sign in again."); break;
        case LoginStatus.SignOutUnconfirmed: StatusText.Text = Translate("Sign-out could not be confirmed. Select Sign out to retry."); break;
        case LoginStatus.SignOutLocalCleanupFailed: StatusText.Text = Translate("The service confirmed sign-out. Select Sign out again to finish on this device."); break;
        case LoginStatus.AccountActionFailed: StatusText.Text = Translate("The account service did not complete the request. Please retry."); break;
        case LoginStatus.SubscriptionLinkFailed: StatusText.Text = Translate("Could not get a subscription link. Please try again."); break;
        case LoginStatus.SubscriptionBrowserFailed: StatusText.Text = Translate("Unable to open the subscription website. Please retry."); break;
        case LoginStatus.SubscriptionUnavailable: StatusText.Text = Translate("Subscription purchase is not available yet."); break;
        default: StatusText.Text = ""; break;
      }
      var checkingChoice = showLogin && !scanning && probing && !startingLogin && featured != null && providers?.IsAvailable(featured) != true;
      if (checkingChoice) {
        StatusText.Text = "";
        requestStatus = "Checking login availability…";
      }
      if (!probing && providers?.Preferred == "wechat" && status == LoginStatus.Unavailable)
        StatusText.Text = Translate("WeChat login is currently unavailable. Select Retry to check again.");
      if (alternateUnavailable) StatusText.Text = featured == "wechat"
        ? Translate("WeChat login is currently unavailable. Select Retry to check again.")
        : Translate("Unable to connect to the login service. Please retry.");
      var signingOut = showSubscription && startingLogin && status == LoginStatus.Available;
      if (paying || scanning && loginProvider == "wechat" && (startingLogin || status == LoginStatus.WeChatCancelled ||
          status == LoginStatus.WeChatSessionEnded || status == LoginStatus.LoginUnavailable || status == LoginStatus.LoginFailed ||
          status == LoginStatus.PreviousSignOutPending)) {
        StatusText.Text = "";
        requestStatus = null;
      } else if (showSubscription && (openingGoogleSubscription || signingOut)) {
        StatusText.Text = "";
        requestStatus = openingGoogleSubscription
          ? (showGoogleSubscription || showManaged ? null : openingWebsite)
          : "Sign out";
      } else if (showSubscription && weChatPaymentNotice != null) StatusText.Text = Translate(weChatPaymentNotice);
      var showGoogleProgress = showLogin && loginProvider == "google" && (status == LoginStatus.Starting || status == LoginStatus.Browser);
      var primaryGoogleProgress = showGoogleProgress && primary == "google";
      var secondaryGoogleProgress = showGoogleProgress && secondary == "google";
      RenderRequestProgress(PrimaryGoogleLoginSpinner, primaryGoogleProgress ? requestStatus : null);
      RenderRequestProgress(SecondaryGoogleLoginSpinner, secondaryGoogleProgress ? requestStatus : null);
      PrimaryGoogleLoginProgress.Text = SecondaryGoogleLoginProgress.Text = StatusText.Text;
      PrimaryGoogleLoginProgress.Visibility = primaryGoogleProgress && requestStatus == null ? Visibility.Visible : Visibility.Collapsed;
      SecondaryGoogleLoginProgress.Visibility = secondaryGoogleProgress && requestStatus == null ? Visibility.Visible : Visibility.Collapsed;
      var showGoogleFeedback = openingGoogleSubscription || signingOut || status == LoginStatus.AccountActionFailed ||
        status == LoginStatus.SignOutKeyMissing || status == LoginStatus.SignOutUnconfirmed || status == LoginStatus.SignOutLocalCleanupFailed ||
        status == LoginStatus.SubscriptionLinkFailed || status == LoginStatus.SubscriptionBrowserFailed ||
        status == LoginStatus.SubscriptionUnavailable;
      var showStatusPanel = !paying && !primaryGoogleProgress && !secondaryGoogleProgress &&
        (!showWeChatSubscription || signingOut) && (!(showGoogleSubscription || showManaged) || showGoogleFeedback);
      RenderRequestProgress(LoginStatusSpinner, showStatusPanel ? requestStatus : null);
      StatusText.Visibility = requestStatus == null ? Visibility.Visible : Visibility.Collapsed;
      LoginStatusPanel.Visibility = showStatusPanel && (requestStatus != null || StatusText.Text.Length > 0)
        ? Visibility.Visible : Visibility.Collapsed;
      RenderWeChatSubscription(showWeChatSubscription, subscriptionRequest);
      RenderManagedSubscription(managedProvider, showManaged, managedProvider == "google" ? googleRequest : subscriptionRequest);
      RenderWeChatRefundNotice(showSubscription);
      RenderStatusCheckControls();
      RenderProviderIcon(StatusProviderBadge, StatusProviderIcon, status == LoginStatus.Browser ? loginProvider : null);
    }

    /// <summary>Connects status updates to this dialog without giving the worker UI authority.</summary>
    private void ObserveStatusPoll(ref ForegroundStatusPoll observed, ForegroundStatusPoll current) {
      if (ReferenceEquals(observed, current)) return;
      if (observed != null) observed.StateChanged -= OnStatusPollChanged;
      observed = current;
      if (current != null) current.StateChanged += OnStatusPollChanged;
    }

    /// <summary>Refreshes the current controls when the scheduler changes state.</summary>
    private void OnStatusPollChanged() {
      if (Dispatcher.HasShutdownStarted) return;
      _ = Dispatcher.BeginInvoke(new Action(() => {
        if (closed) return;
        ObserveStatusPoll(ref googleManagementStatusPoll, LicenseRuntime.ReadGoogleManagementPoll(account));
        if (weChatPaymentStatusPoll != null) RenderWeChatCheckout();
        if (loginStatusPoll != null && WeChatLoginPanel.Visibility == Visibility.Visible) RenderWeChatLogin();
        RenderStatusCheckControls();
      }));
    }

    /// <summary>Shows one action for the pending sign-in, payment or Google management operation.</summary>
    private void RenderStatusCheckControls() {
      var loginCheck = startingLogin && loginAttempt != null && !committingRecovery && weChatPaymentCancellation == null &&
        status != LoginStatus.Starting ? loginStatusPoll : null;
      var googleCheck = subscriptionMode && account?.Provider == "google" && !choosingSubscriptionLogin &&
        !startingLogin && weChatPaymentCancellation == null ? googleCheckoutStatusPoll ?? googleManagementStatusPoll : null;
      var managed = ManagedSubscriptionPanel.Visibility == Visibility.Visible;
      GoogleStatusCheckButton.Content = ManagedGoogleStatusCheckButton.Content =
        Translate(googleCheckoutStatusPoll != null ? "Check payment status" : "Check subscription status");
      RenderStatusCheck(LoginStatusCheckNote, LoginStatusCheckButton, loginCheck);
      RenderStatusCheck(WeChatPaymentStatusCheckNote, WeChatPaymentStatusCheckButton,
        WeChatCheckoutPanel.Visibility == Visibility.Visible ? weChatPaymentStatusPoll : null);
      RenderStatusCheck(ManagedGoogleStatusCheckNote, ManagedGoogleStatusCheckButton, managed ? googleCheck : null);
      RenderStatusCheck(GoogleStatusCheckNote, GoogleStatusCheckButton, managed ? null : googleCheck);
      LoginActionRow.Visibility = LoginActionRow.Children.OfType<Button>().Any(button => button.Visibility == Visibility.Visible)
        ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Shows the same link throughout the attempt and indicates when automatic checks pause.</summary>
    private static void RenderStatusCheck(TextBlock note, Button button, ForegroundStatusPoll poll) {
      button.Visibility = poll == null ? Visibility.Collapsed : Visibility.Visible;
      note.Visibility = poll?.IsAutomaticPaused == true ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Requests one read of the current operation without starting a new sign-in or order.</summary>
    private void CheckStatus_Click(object sender, RoutedEventArgs e) {
      if (closed || !(sender is Button button) || !button.IsVisible || !button.IsEnabled) return;
      if ((button == GoogleStatusCheckButton || button == ManagedGoogleStatusCheckButton) && !CanUseLoginAlternatives) return;
      var poll = sender == LoginStatusCheckButton ? loginStatusPoll : sender == WeChatPaymentStatusCheckButton
        ? weChatPaymentStatusPoll : googleCheckoutStatusPoll ?? googleManagementStatusPoll;
      poll?.RequestCheck();
    }

    /// <summary>Shows an indeterminate request with a localized accessible description.</summary>
    private void RenderRequestProgress(ProgressBar spinner, string message) {
      spinner.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
      if (message != null) AutomationProperties.SetName(spinner, Translate(message));
    }

    /// <summary>Switches between the status pill and a spinner centered in the same space.</summary>
    private void RenderSubscriptionProgress(Grid badge, ProgressBar spinner, string message) {
      badge.Visibility = message == null ? Visibility.Visible : Visibility.Hidden;
      RenderRequestProgress(spinner, message);
    }

    /// <summary>Selects Google management from the connected account and other management from the signed authorization.</summary>
    private string ManagedSubscriptionProvider {
      get {
        if (!subscriptionMode || recovery != null) return null;
        if (account?.Provider == "google") return GoogleAccountHasSubscription ? "google" : null;
        if (subscriptionInfo?.Status != LicenseAccessStatus.Paid ||
            !subscriptionInfo.HasAuthorization || subscriptionInfo.SubscriptionExpiresAt <= 0) return null;
        switch (subscriptionInfo.RegisteredRegion) {
          case LicenseRegion.China: return "wechat";
          case LicenseRegion.Global: return "google";
          default: return null;
        }
      }
    }

    /// <summary>Shows the subscription date and the active account's eligible billing actions.</summary>
    private void RenderManagedSubscription(string activeProvider, bool visible, string request) {
      ManagedSubscriptionPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
      var active = activeProvider != null;
      var provider = activeProvider ?? account?.Provider;
      var matchingAccount = visible && account?.Provider == provider;
      var matchingGoogle = matchingAccount && provider == "google";
      var google = active && matchingGoogle ? CurrentGoogleSubscriptionDetails : null;
      var confirmed = active && (!matchingGoogle || google != null);
      var showRefund = active && matchingAccount && (provider == "wechat"
        ? !checkingWeChatRefund && EligibleWeChatRefund() && weChatRefundNotice == null
        : EligibleGoogleRefund());
      ManagedCancelButton.Visibility = google?.CanCancel == true && !showRefund ? Visibility.Visible : Visibility.Collapsed;
      ManagedRefundButton.Visibility = ManagedRefundHint.Visibility = showRefund ? Visibility.Visible : Visibility.Collapsed;
      refundDeadlineTimer.IsEnabled = showRefund && IsLoaded;
      if (!visible) return;
      var renewalOff = google?.RenewalOff == true;
      var expiresAt = !active ? 0L : matchingGoogle
        ? GoogleSubscriptionDisplayExpiry(account, google, DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        : subscriptionInfo.SubscriptionExpiresAt;
      var expiryText = FormatSubscriptionDate(expiresAt);
      RenderSubscriptionProgress(ManagedSubscriptionStatusBadge, ManagedSubscriptionSpinner, request);
      ManagedSubscriptionStatus.Text = renewalOff ? Translate("Auto-renewal is off") :
        confirmed ? Translate("Active subscription") : Translate("Unconfirmed");
      ManagedSubscriptionStatus.ToolTip = GoogleSubscriptionMirrorNote(google);
      ManagedSubscriptionExpiresLabel.Text = SubscriptionExpiryLabel(DialogLocale);
      ManagedSubscriptionStatus.SetResourceReference(TextBlock.ForegroundProperty,
        confirmed && !renewalOff ? "NotificationSuccessBrush" : "StatusWarningBrush");
      ManagedSubscriptionDivider.Visibility = ManagedSubscriptionExpiresLabel.Visibility = ManagedSubscriptionExpires.Visibility =
        expiryText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
      ManagedRefundHint.Text = showRefund ? (provider == "wechat" ? Translate("Refunds are available within 7 days of payment.") :
        Translate("Refunds are available within 14 days of payment.")) : "";
      RenderProviderIcon(ManagedProviderBadge, ManagedProviderIcon, provider);
      var reconnect = account == null;
      ManagedSubscriptionAccount.Visibility =
        reconnect ? Visibility.Collapsed : Visibility.Visible;
      ManagedLoginSuffix.Text = Translate(" to manage your subscription");
      ManagedReconnectProvider.Content = ProviderLabel(provider);
      ManagedReconnectProvider.Visibility = ManagedLoginSuffix.Visibility = reconnect ? Visibility.Visible : Visibility.Collapsed;
      ManagedSubscriptionAccount.Text = matchingAccount
        ? (provider == "wechat" ? Translate("WeChat account connected") : Translate("Google account connected")) :
        string.Format(Translate("Sign in with {0} to manage this subscription."), provider == "wechat" ? Translate("WeChat") : Translate("Google"));
      ManagedSubscriptionExpires.Text = expiryText;
      ManagedSwitchLabel.Text = Translate("Switch account");
      ManagedReconnectProvider.IsEnabled = ManagedSwitchProvider.IsEnabled = CanSwitchSubscriptionLogin;
      ManagedSignOutButton.Visibility = account != null ? Visibility.Visible : Visibility.Collapsed;
      ManagedSubscriptionRefresh.IsEnabled = ManagedSignOutButton.IsEnabled = ManagedCancelButton.IsEnabled =
        ManagedRefundButton.IsEnabled = CanUseLoginAlternatives;
    }

    /// <summary>Shows the confirmed outcome of a WeChat refund after it has been requested.</summary>
    private void RenderWeChatRefundNotice(bool showSubscription) {
      var visible = showSubscription && subscriptionMode && account?.Provider == "wechat" && ReferenceEquals(refundAccount, account);
      var message = "";
      RenderRequestProgress(WeChatRefundSpinner, visible && submittingWeChatRefund ? "Submitting refund request…" : null);
      if (visible && !submittingWeChatRefund) {
        if (weChatRefundNotice != null) message = Translate(weChatRefundNotice);
        else switch (weChatRefund?.Status) {
          case "pending": message = Translate("WeChat Pay is processing your refund. The result will update automatically."); break;
          case "refunded": message = Translate("WeChat Pay has refunded this order."); break;
          case "failed": message = Translate("WeChat Pay could not complete this refund. Contact FastGoTo support."); break;
        }
      }
      WeChatRefundText.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
      WeChatRefundText.Text = message;
    }

    /// <summary>Blocks a stale confirmation once its displayed eligibility window has passed or its account changed.</summary>
    private bool EligibleWeChatRefund() {
      return account?.Provider == "wechat" && ReferenceEquals(refundAccount, account) && weChatRefund?.Status == "eligible" &&
        weChatRefund.RefundUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    /// <summary>Checks the server-confirmed deadline for the current Google account.</summary>
    private bool EligibleGoogleRefund() {
      var deadline = CurrentGoogleSubscriptionDetails?.RefundUntil ?? 0;
      return deadline > 0 && deadline >= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    private LicenseServiceClient.GoogleSubscriptionDetails CurrentGoogleSubscriptionDetails =>
      account?.Provider == "google" && googleSubscriptionAccount?.MatchesAccount(account) == true
        ? googleSubscriptionDetails : null;

    /// <summary>Confirms an expired or absent subscription only when the same billing response also excludes an active trial.</summary>
    private static bool HasConfirmedGoogleNoEntitlement(LicenseServiceClient.GoogleSubscriptionDetails details, long now) {
      return details?.SubscriptionExpiresAt is long expiry && expiry <= now && details.TrialUntil <= now;
    }

    /// <summary>Does not label missing, unsupported, or active-trial billing data as an unsubscribed account.</summary>
    private string GoogleSubscriptionStatusText() {
      var details = CurrentGoogleSubscriptionDetails;
      if (details == null) return Translate("Subscription status unavailable");
      var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
      if (HasConfirmedGoogleNoEntitlement(details, now)) return Translate("Not subscribed");
      if (details.SubscriptionExpiresAt is long expiry && expiry > now) return Translate("Active subscription");
      return Translate("Unconfirmed");
    }

    /// <summary>Labels the snapshot time when the displayed expiry came from the China mirror.</summary>
    private string GoogleSubscriptionMirrorNote(LicenseServiceClient.GoogleSubscriptionDetails details) {
      return details?.MirrorCheckedAt > 0
        ? string.Format(Translate("Subscription status synced at {0}."), FormatSubscriptionTimestamp(details.MirrorCheckedAt, "yyyy-MM-dd HH:mm zzz"))
        : null;
    }

    private bool GoogleAccountHasSubscription =>
      HasGoogleSubscription(account, CurrentGoogleSubscriptionDetails, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    /// <summary>Uses account billing status when available and the connected account flag for legacy responses.</summary>
    private static bool HasGoogleSubscription(LicenseRuntime.AccountStatus connected,
      LicenseServiceClient.GoogleSubscriptionDetails google, long now) {
      return connected?.Provider == "google" &&
        (google?.SubscriptionExpiresAt is long expiry ? expiry > now : connected.HasSubscription);
    }

    /// <summary>Opens billing for the current Google account so the user can stop renewal.</summary>
    private async void ManagedCancel_Click(object sender, RoutedEventArgs e) {
      if (!await PrepareInteractiveSubscriptionActionAsync()) return;
      if (!CanUseLoginAlternatives || choosingSubscriptionLogin || ManagedSubscriptionProvider != "google" ||
          CurrentGoogleSubscriptionDetails?.CanCancel != true || EligibleGoogleRefund()) return;
      await OpenGoogleBillingAsync(reviewRefund: false, watchManagement: true);
    }

    /// <summary>Uses the authenticated management path for the active subscription's payment provider.</summary>
    private async void ManagedRefund_Click(object sender, RoutedEventArgs e) {
      if (!await PrepareInteractiveSubscriptionActionAsync()) return;
      if (!CanUseLoginAlternatives || choosingSubscriptionLogin) return;
      if (ManagedSubscriptionProvider == "wechat") await ConfirmWeChatRefundAsync();
      else if (ManagedSubscriptionProvider == "google" && EligibleGoogleRefund()) await OpenGoogleBillingAsync(reviewRefund: true);
      else RenderState();
    }

    /// <summary>Submits only the same refund order displayed before and after the explicit confirmation.</summary>
    private async Task ConfirmWeChatRefundAsync() {
      if (!CanUseLoginAlternatives || checkingWeChatRefund || weChatRefundNotice != null) return;
      if (!EligibleWeChatRefund()) {
        RenderState();
        return;
      }
      var selected = weChatRefund;
      var selectedAccount = account;
      var amount = (selected.AmountFen / 100m).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
      if (!ConfirmDialog.Show(this, Translate("Request refund"),
          string.Format(Translate("Refund CNY {0} to the original payment method? Access paid for by this order will end when the refund succeeds."), amount),
          Translate("Confirm refund"), Translate("Cancel"), confirmIsDefault: false, focusCancel: true)) return;
      if (!CanUseLoginAlternatives || checkingWeChatRefund || weChatRefundNotice != null || !EligibleWeChatRefund() ||
          ManagedSubscriptionProvider != "wechat" ||
          !ReferenceEquals(account, selectedAccount) || !ReferenceEquals(weChatRefund, selected)) return;
      await UpdateWeChatRefundAsync(selected.OrderNumber);
    }

    /// <summary>Reads the current refund or submits once, then verifies signed authorization after a confirmed refund.</summary>
    private async Task UpdateWeChatRefundAsync(string orderNumber = null) {
      if (closed || checkingWeChatRefund || !subscriptionMode || choosingSubscriptionLogin || startingLogin || settlingLogin ||
          weChatPaymentCancellation != null || account?.Provider != "wechat") return;
      var connected = account;
      var previous = ReferenceEquals(refundAccount, connected) ? weChatRefund : null;
      var showFailure = orderNumber != null || previous != null && previous.Status != "unavailable" ||
        ReferenceEquals(refundAccount, connected) && weChatRefundNotice != null;
      refundAccount = connected;
      weChatRefund = previous;
      weChatRefundNotice = null;
      checkingWeChatRefund = true;
      submittingWeChatRefund = orderNumber != null;
      RenderState();
      var token = lifetime.Token;
      try {
        LicenseServiceClient.WeChatRefundStatus result = null;
        try {
          result = await LicenseRuntime.GetWeChatRefundAsync(connected, orderNumber, token);
        } catch (Exception error) when (orderNumber != null && !(error is LicenseServiceClient.AccountSessionEndedException)) {
          // The submission may have reached the provider. Only the read endpoint may be retried.
        }
        if (!closed && ReferenceEquals(account, connected)) {
          weChatRefund = result;
          submittingWeChatRefund = false;
          if (result == null) weChatRefundNotice = "Unable to confirm your refund status. Refresh before requesting a refund again.";
          RenderState();
        }
        if (result != null && result.Status != "pending" && result.Status != "refunded") return;
        if (closed || !IsSubscriptionAccountCurrent(connected)) return;
        var settled = await LicenseRuntime.ReconcileWeChatRefundAsync(connected, orderNumber ?? result.OrderNumber, result, token);
        if (closed || !ReferenceEquals(account, connected)) return;
        weChatRefund = settled.Refund;
        if (settled.Access != null) {
          var current = await Task.Run(LicenseRuntime.ReadAccountStatus, token);
          if (closed || !ReferenceEquals(account, connected) || !connected.MatchesAccount(current)) return;
          account = refundAccount = current;
          subscriptionInfo = settled.Access;
          weChatPaymentNotice = null;
        }
        if (settled.Refund != null) weChatRefundNotice = null;
      } catch (LicenseServiceClient.AccountSessionEndedException) {
        if (!closed && ReferenceEquals(account, connected)) {
          account = null;
          status = LoginStatus.AccountExpired;
        }
      } catch (OperationCanceledException) when (token.IsCancellationRequested) {
      } catch {
        if (!closed && ReferenceEquals(account, connected)) {
          if (weChatRefund?.Status == "refunded")
            weChatRefundNotice = "Refund completed. Refresh to update your subscription access.";
          else {
            weChatRefund = null;
            if (showFailure) weChatRefundNotice = "Unable to confirm your refund status. Refresh before requesting a refund again.";
          }
        }
      } finally {
        submittingWeChatRefund = checkingWeChatRefund = false;
        if (!closed) RefreshText();
      }
    }

    /// <summary>Shows subscription actions for the connected WeChat account outside checkout.</summary>
    private void RenderWeChatSubscription(bool visible, string request) {
      WeChatSubscriptionPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
      if (!visible) return;
      var canAct = CanUseLoginAlternatives;
      SwitchSubscriptionLoginButton.IsEnabled = CanSwitchSubscriptionLogin;
      WeChatSubscriptionRefresh.IsEnabled = canAct;
      WeChatSubscriptionPayButton.IsEnabled = CanStartWeChatPayment && weChatPaymentAfterLogin == null;
      var checkingPayment = checkingWeChatPayment && !weChatPaymentAvailable;
      RenderSubscriptionProgress(WeChatSubscriptionStatusBadge, WeChatSubscriptionSpinner,
        request ?? (checkingPayment ? "Checking WeChat Pay availability…" : null));
      WeChatSubscriptionNotice.Text = weChatPaymentNotice != null ||
        status == LoginStatus.AccountActionFailed || status == LoginStatus.SignOutUnconfirmed || status == LoginStatus.SignOutLocalCleanupFailed ||
        status == LoginStatus.LoginFailed || status == LoginStatus.LoginUnavailable
        ? StatusText.Text
        : request == null && !checkingPayment && !weChatPaymentAvailable ? Translate("WeChat Pay is not available yet.") : "";
      WeChatSubscriptionNotice.Visibility = WeChatSubscriptionNotice.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Displays an available provider as an actionable native button with its official mark.</summary>
    private void RenderProviderButton(Button button, TextBlock label, Border badge, Image icon, string provider) {
      button.Tag = provider;
      button.Visibility = provider == null ? Visibility.Collapsed : Visibility.Visible;
      button.IsEnabled = CanUseLoginAlternatives && providers?.IsAvailable(provider) == true;
      label.Text = ProviderLabel(provider);
      RenderProviderIcon(badge, icon, provider);
    }

    /// <summary>Uses the same packaged provider image for choices and loading states.</summary>
    private void RenderProviderIcon(Border badge, Image icon, string provider) {
      var resource = provider == "wechat" ? "LoginWeChatIcon" : provider == "google" ? "LoginGoogleIcon" : null;
      badge.Visibility = resource == null ? Visibility.Collapsed : Visibility.Visible;
      icon.Source = resource == null ? null : (ImageSource)FindResource(resource);
    }

    /// <summary>Uses the fixed login provider when recovery has no readable subscription account.</summary>
    private bool IsWeChatRecoveryPurchase() {
      if (!recoveryPurchaseOffered) return false;
      try { return LicenseServiceClient.PreferredProvider == "wechat"; }
      catch (InvalidOperationException) { return false; }
    }

    /// <summary>Offers mainland checkout only in the subscription view of an unpaid WeChat account.</summary>
    private bool CanOfferWeChatPurchase() {
      return subscriptionMode && recovery == null && CanOfferAccountPurchase("wechat") && ManagedSubscriptionProvider == null;
    }

    /// <summary>Limits new purchase offers to the connected account and its latest subscription status.</summary>
    private bool CanOfferAccountPurchase(string provider) {
      return HasAccountForSubscription && account.Provider == provider &&
        !(provider == "google" ? GoogleAccountHasSubscription : account.HasSubscription);
    }

    private bool HasAccountForSubscription => account != null && !choosingSubscriptionLogin;
    private bool CanStartWeChatPayment => CanUseLoginAlternatives && !startingLogin && weChatPaymentAvailable && CanOfferWeChatPurchase();

    /// <summary>Checks the fixed China payment route without creating a login or payment order.</summary>
    private async Task ProbeWeChatPaymentAsync() {
      if (closed || !CanOfferWeChatPurchase() || checkingWeChatPayment || weChatPaymentCancellation != null) return;
      checkingWeChatPayment = true;
      RenderState();
      try { weChatPaymentAvailable = await LicenseRuntime.ProbeWeChatPaymentAsync(lifetime.Token); }
      catch (OperationCanceledException) { }
      finally {
        checkingWeChatPayment = false;
        if (!closed) {
          if (!weChatPaymentAvailable) weChatPaymentAfterLogin = null;
          TryContinueWeChatPayment();
          RenderState();
        }
      }
    }

    /// <summary>Starts one checkout for the WeChat session just authenticated from the subscription window.</summary>
    private void TryContinueWeChatPayment() {
      var connected = weChatPaymentAfterLogin;
      if (connected == null || checkingWeChatPayment) return;
      if (account?.MatchesAccount(connected) != true || !CanOfferWeChatPurchase()) {
        weChatPaymentAfterLogin = null;
        return;
      }
      if (!CanStartWeChatPayment) return;
      weChatPaymentAfterLogin = null;
      _ = RunWeChatPaymentAsync(connected);
    }

    /// <summary>Starts or resumes checkout explicitly after an unavailable, closed, or dismissed payment screen.</summary>
    private async void WeChatPay_Click(object sender, RoutedEventArgs e) {
      if (!await PrepareInteractiveSubscriptionActionAsync()) return;
      if (!CanStartWeChatPayment) return;
      weChatPaymentAfterLogin = null;
      await RunWeChatPaymentAsync(account);
    }

    /// <summary>Shows the payment QR for the verified account and waits for an authenticated paid authorization.</summary>
    private async Task RunWeChatPaymentAsync(LicenseRuntime.AccountStatus connected) {
      using (var payment = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token)) {
        var poll = new ForegroundStatusPoll();
        ObserveStatusPoll(ref weChatPaymentStatusPoll, poll);
        weChatPaymentCancellation = payment;
        weChatPaymentNotice = null;
        RenderState();
        try {
          var result = await LicenseRuntime.PurchaseWeChatAsync(uri => Dispatcher.Invoke(() => {
            if (!closed && !payment.IsCancellationRequested) LicenseServiceClient.OpenLoginUri(uri);
          }), update => Dispatcher.Invoke(() => {
            if (closed || payment.IsCancellationRequested) return;
            weChatCheckout = update;
            RenderWeChatCheckout();
          }), payment.Token, connected, poll: poll);
          if (closed || payment.IsCancellationRequested) return;
          subscriptionInfo = result;
          StartupNavigation.UpdateSubscriptionOffer(result);
          if (connected != null) await ReadConnectedAccountAsync();
          if (!closed && !payment.IsCancellationRequested) weChatPaymentComplete = true;
        } catch (LicenseServiceClient.AccountSessionEndedException) {
          if (!closed) {
            account = null;
            status = LoginStatus.AccountExpired;
          }
        } catch (LicenseRuntime.LoginCancelledException) {
          weChatPaymentNotice = "WeChat login was cancelled. Select WeChat to try again.";
        } catch (LicenseRuntime.WeChatPaymentClosedException) {
          weChatPaymentNotice = "This payment order is closed. Start a new WeChat payment to try again.";
        } catch (LicenseRuntime.LoginSessionEndedException) {
          weChatPaymentNotice = "Payment session ended. Select WeChat Pay to check the order again.";
        } catch (OperationCanceledException) when (payment.IsCancellationRequested) {
        } catch {
          weChatPaymentNotice = "Unable to confirm payment. Select WeChat Pay to check the order again.";
          Log.ErrorOnlyLog(new InvalidOperationException("WeChat payment could not be confirmed."));
        } finally {
          ObserveStatusPoll(ref weChatPaymentStatusPoll, null);
          weChatPaymentCancellation = null;
          weChatCheckout = null;
          renderedWeChatCode = null;
          WeChatQrImage.Source = null;
          weChatQrTimer.Stop();
          if (!closed) RefreshText();
        }
      }
      await UpdateWeChatRefundAsync();
    }

    /// <summary>Returns to subscription status without cancelling or recreating the server order.</summary>
    private void ReturnFromWeChatPay_Click(object sender, RoutedEventArgs e) {
      if (weChatPaymentComplete) {
        weChatPaymentComplete = false;
        RenderState();
        return;
      }
      weChatPaymentCancellation?.Cancel();
    }

    /// <summary>Shows only the active checkout's validated payment QR, within its expiry.</summary>
    private void RenderWeChatCheckout() {
      var code = weChatCheckout?.CodeUrl;
      var expired = weChatCheckout != null && weChatCheckout.ExpiresAt > 0 &&
        weChatCheckout.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
      if (expired) code = null;
      if (!string.Equals(code?.OriginalString, renderedWeChatCode?.OriginalString, StringComparison.Ordinal)) {
        WeChatQrImage.Source = code == null ? null : BuildWeChatQr(code);
        renderedWeChatCode = code;
      }
      WeChatQrFrame.Visibility = code == null ? Visibility.Collapsed : Visibility.Visible;
      if (code != null && !weChatQrTimer.IsEnabled) weChatQrTimer.Start();
      if (code == null) weChatQrTimer.Stop();
      var paused = weChatPaymentStatusPoll?.IsAutomaticPaused == true;
      WeChatCheckoutText.Text = Translate(expired ? "The payment QR code has expired." :
        "Scan the code with WeChat and complete the payment on your phone.");
      WeChatCheckoutText.Visibility = code != null || paused && expired ? Visibility.Visible : Visibility.Collapsed;
      RenderRequestProgress(WeChatCheckoutSpinner, code != null || paused ? null : expired
        ? "The QR code expired. Checking whether the order was paid…" : "Checking the WeChat payment order…");
    }

    /// <summary>Renders the validated WeChat payment payload locally as a scannable image.</summary>
    private static BitmapImage BuildWeChatQr(Uri code) {
      using (var generator = new QRCodeGenerator()) using (var data = generator.CreateQrCode(code.OriginalString, QRCodeGenerator.ECCLevel.M))
      using (var renderer = new PngByteQRCode(data)) {
        var png = renderer.GetGraphic(7);
        try {
          using (var stream = new MemoryStream(png)) {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
          }
        } finally { Array.Clear(png, 0, png.Length); }
      }
    }

    /// <summary>Opens checkout bound to the current Google sign-in, or the public information page.</summary>
    private async void Subscribe_Click(object sender, RoutedEventArgs e) {
      if (!await PrepareInteractiveSubscriptionActionAsync()) return;
      if (!CanUseLoginAlternatives || startingLogin || choosingSubscriptionLogin || googleCheckoutStatusPoll != null) return;
      if (recoveryPurchaseOffered) {
        if (!IsWeChatRecoveryPurchase()) OpenSubscriptionWebsite();
        return;
      }
      if (!CanOfferAccountPurchase("google") || CurrentGoogleSubscriptionDetails?.MirrorCheckedAt > 0) return;
      googleCheckoutPolling?.Cancel();
      var connected = account;
      var handoff = await OpenGoogleBillingAsync(reviewRefund: false);
      if (handoff != null && IsSubscriptionAccountCurrent(connected))
        await WatchGoogleCheckoutAsync(connected, handoff);
    }

    /// <summary>Joins any foreground credential renewal before acting on the account selected by this click.</summary>
    private async Task<bool> PrepareInteractiveSubscriptionActionAsync() {
      var selected = account;
      if (selected == null) return !closed;
      if (!CanUseLoginAlternatives || startingLogin) return false;
      await LicenseRuntime.AwaitInteractiveAccountUseAsync();
      return CanUseLoginAlternatives && !startingLogin && IsSubscriptionAccountCurrent(selected);
    }

    /// <summary>Opens the same-account billing page and rechecks an eligible refund before showing its review.</summary>
    private async Task<LicenseServiceClient.GoogleBillingHandoff> OpenGoogleBillingAsync(bool reviewRefund,
      bool watchManagement = false) {
      var connected = account;
      var token = lifetime.Token;
      openingGoogleSubscription = true;
      status = LoginStatus.Available;
      RenderState();
      var launchingBrowser = false;
      var browserOpened = false;
      LicenseServiceClient.GoogleBillingHandoff handoff = null;
      Task<bool> management = null;
      try {
        if (reviewRefund) {
          await UpdateGoogleSubscriptionDetailsAsync(token);
          if (closed || ManagedSubscriptionProvider != "google" || !EligibleGoogleRefund()) return null;
        }
        handoff = await LicenseRuntime.OpenGoogleSubscriptionAsync(connected, uri => Dispatcher.Invoke(() => {
          token.ThrowIfCancellationRequested();
          if (reviewRefund && (ManagedSubscriptionProvider != "google" || !EligibleGoogleRefund())) return;
          launchingBrowser = true;
          var address = reviewRefund ? uri.AbsoluteUri + "~refund" : uri.AbsoluteUri;
          System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address) { UseShellExecute = true });
          browserOpened = true;
          if ((reviewRefund || watchManagement) && CurrentGoogleSubscriptionDetails is { } before) {
            management = LicenseRuntime.WatchGoogleSubscriptionManagementAsync(connected, before);
            ObserveStatusPoll(ref googleManagementStatusPoll, LicenseRuntime.ReadGoogleManagementPoll(connected));
          }
        }), token);
      } catch (OperationCanceledException) when (closed) {
      } catch (LicenseServiceClient.GoogleBillingNotReadyException) when (!reviewRefund) {
        if (!closed) status = LoginStatus.SubscriptionUnavailable;
      } catch (Exception error) {
        if (!closed) {
          status = launchingBrowser ? LoginStatus.SubscriptionBrowserFailed : LoginStatus.SubscriptionLinkFailed;
          var operation = launchingBrowser ? "browser launch" : "link request";
          Log.ErrorOnlyLog($"Google subscription {operation} failed ({error.GetType().Name}).");
        }
      } finally {
        openingGoogleSubscription = false;
        if (!closed) RenderState();
      }
      if (management != null && !closed)
        _ = RefreshAfterGoogleManagementAsync(new WeakReference<LoginWindow>(this), connected, management);
      return browserOpened ? handoff : null;
    }

    /// <summary>Updates an open subscription window when its original account's background reconciliation completes.</summary>
    private static async Task RefreshAfterGoogleManagementAsync(WeakReference<LoginWindow> window,
      LicenseRuntime.AccountStatus connected, Task<bool> management) {
      if (!await management || !window.TryGetTarget(out var target) || !target.IsSubscriptionAccountCurrent(connected)) return;
      await target.ReadConnectedAccountAsync();
      if (target.IsSubscriptionAccountCurrent(connected)) await target.RefreshSubscriptionAsync(false);
    }

    /// <summary>Watches the one browser checkout opened for the captured Google sign-in.</summary>
    private async Task WatchGoogleCheckoutAsync(LicenseRuntime.AccountStatus connected,
      LicenseServiceClient.GoogleBillingHandoff handoff) {
      googleCheckoutPolling?.Cancel();
      using var polling = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
      googleCheckoutPolling = polling;
      var poll = new ForegroundStatusPoll();
      ObserveStatusPoll(ref googleCheckoutStatusPoll, poll);
      RenderState();
      try {
        await PollGoogleCheckoutStatusAsync(token => CheckGoogleCheckoutStatusAsync(connected, handoff, token),
          poll, GoogleCheckoutPollDuration, polling.Token);
      } finally {
        if (ReferenceEquals(googleCheckoutPolling, polling)) {
          googleCheckoutPolling = null;
          ObserveStatusPoll(ref googleCheckoutStatusPoll, null);
          if (!closed) RenderState();
        }
      }
    }

    /// <summary>Checks the same browser checkout until completion or its original deadline.</summary>
    private static async Task PollGoogleCheckoutStatusAsync(Func<CancellationToken, Task<bool>> check, ForegroundStatusPoll poll,
      TimeSpan duration, CancellationToken cancellationToken) {
      using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      deadline.CancelAfter(duration);
      var token = deadline.Token;
      try {
        while (true) {
          await poll.WaitForCheckAsync(token);
          try {
            token.ThrowIfCancellationRequested();
            if (await check(token)) return;
          } finally { poll.CompleteCheck(); }
        }
      } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
      finally { poll.Finish(); }
    }

    /// <summary>Restores signed access for this checkout and returns to this window after confirmed access.</summary>
    private async Task<bool> CheckGoogleCheckoutStatusAsync(LicenseRuntime.AccountStatus connected,
      LicenseServiceClient.GoogleBillingHandoff handoff, CancellationToken token) {
      if (!IsSubscriptionAccountCurrent(connected) || !subscriptionMode || choosingSubscriptionLogin) return true;
      if (!CanUseLoginAlternatives) return false;
      var refreshingCheckout = false;
      var returnToSubscription = false;
      try {
        var checkout = await LicenseRuntime.GetGoogleCheckoutStatusAsync(connected, handoff, token);
        token.ThrowIfCancellationRequested();
        if (!IsSubscriptionAccountCurrent(connected) || checkout == LicenseServiceClient.GoogleCheckoutStatus.Ended) return true;
        if (checkout == LicenseServiceClient.GoogleCheckoutStatus.Pending || !CanUseLoginAlternatives || choosingSubscriptionLogin)
          return false;
        refreshingSubscription = refreshingCheckout = true;

        var details = await LicenseRuntime.GetGoogleSubscriptionDetailsAsync(connected, token);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!(details.SubscriptionExpiresAt is long expiry) || expiry <= now ||
            checkout == LicenseServiceClient.GoogleCheckoutStatus.Trial && details.TrialUntil <= now) return false;
        var restored = await LicenseRuntime.RestoreAccountSubscriptionAsync(token, connected);
        if (!HasConfirmedSubscriptionStatus(restored, false)) return false;
        var confirmed = await LicenseRuntime.GetGoogleCheckoutStatusAsync(connected, handoff, token);
        var current = await Task.Run(LicenseRuntime.ReadAccountStatus, token);
        token.ThrowIfCancellationRequested();
        if (!IsSubscriptionAccountCurrent(connected) || !connected.MatchesAccount(current) ||
            confirmed == LicenseServiceClient.GoogleCheckoutStatus.Ended) return true;
        if (confirmed != checkout) return false;

        SetConnectedAccount(current);
        googleSubscriptionAccount = current;
        googleSubscriptionDetails = details;
        subscriptionInfo = restored;
        StartupNavigation.UpdateSubscriptionOffer(restored);
        status = LoginStatus.Available;
        returnToSubscription = true;
        return true;
      } catch (LicenseServiceClient.AccountSessionEndedException) {
        return true;
      } catch (OperationCanceledException) when (token.IsCancellationRequested) {
        throw;
      } catch {
        return false;
      } finally {
        if (refreshingCheckout) {
          refreshingSubscription = false;
          if (IsSubscriptionAccountCurrent(connected)) {
            RefreshText();
            if (returnToSubscription && !token.IsCancellationRequested) ReturnToFastGoTo(this, Title);
          }
        }
      }
    }

    /// <summary>Opens the configured purchase page while keeping the sign-in dialog available.</summary>
    private void OpenSubscriptionWebsite() {
      try { LicenseServiceClient.OpenSubscriptionPage(); }
      catch {
        Log.ErrorOnlyLog(new InvalidOperationException("Subscription website could not be opened."));
        MessageBox.Show(this, Translate("Unable to open the subscription website. Please retry."), Title,
          MessageBoxButton.OK, MessageBoxImage.Information);
      }
    }

    /// <summary>Returns the localized action label for a validated provider.</summary>
    private string ProviderLabel(string provider) {
      return provider == "wechat" ? Translate("Log in with WeChat") : provider == "google" ? Translate("Log in with Google") : "";
    }

    private bool IsWeChatWaiting => weChatLayout && loginAttempt != null && loginProvider == "wechat";
    private bool CanUseLoginAlternatives => !closed && !settlingLogin && !refreshingSubscription && !openingGoogleSubscription &&
      !submittingWeChatRefund &&
      weChatPaymentCancellation == null && !weChatPaymentComplete && (!startingLogin || IsWeChatWaiting);
    private string SubscriptionLoginProvider => account == null ? ManagedSubscriptionProvider :
      account.Provider == "google" ? "wechat" : "google";
    private bool CanSwitchSubscriptionLogin => CanUseLoginAlternatives && !startingLogin && subscriptionMode && !choosingSubscriptionLogin &&
      SubscriptionLoginProvider is string provider && providers?.Allows(provider) != false;

    /// <summary>Opens a code only when a manually opened account window prefers reachable WeChat.</summary>
    private void TryStartDefaultWeChat() {
      if (recovery != null || restriction != null || initialAccountReadPending || !accountRead || account != null ||
          ManagedSubscriptionProvider != null || weChatLayout || providerChosen ||
          startingLogin || !CanUseLoginAlternatives || !HasWeChatLogin || providers.Featured(lastLoginProvider) != "wechat") return;
      loginTask = RunLoginAsync("wechat");
    }

    private bool HasWeChatLogin => providers?.IsAvailable("wechat") == true;

    /// <summary>Settles the pending attempt before an explicit alternative can take over the window.</summary>
    private async Task StopWeChatAsync() {
      if (!IsWeChatWaiting) return;
      settlingLogin = true;
      try {
        loginAttempt.Cancel();
        RenderState();
        await loginTask;
      } finally {
        settlingLogin = false;
        if (!closed) RenderState();
      }
    }

    /// <summary>Shows the current scan instructions and offers the same login attempt in a browser.</summary>
    private void RenderWeChatLogin() {
      WeChatLoginTitle.Text = Translate("Log in with WeChat");
      WeChatLoginInstructions.Text = Translate("Scan this code with WeChat and confirm on your phone.");
      var scanStatus = loginProvider == "wechat" ? status : LoginStatus.Available;
      var loading = scanStatus == LoginStatus.Starting || scanStatus == LoginStatus.WeChatLoading;
      var ready = scanStatus == LoginStatus.WeChatScan;
      var awaitingPhone = scanStatus == LoginStatus.WeChatAwaitingPhone;
      // Keep the provider renderer active so its callback can reach the authorization service.
      WeChatLoginFrame.Visibility = loading || ready || awaitingPhone ? Visibility.Visible : Visibility.Collapsed;
      WeChatLoginFrame.MaxHeight = awaitingPhone ? 0 : double.PositiveInfinity;
      WeChatLoginFrame.Background = ready ? Brushes.White : Brushes.Transparent;
      RenderRequestProgress(WeChatLoadingIndicator, loading ? "Loading the WeChat QR code…" : null);
      RenderRequestProgress(WeChatConfirmingSpinner, scanStatus == LoginStatus.WeChatConfirming && loginStatusPoll?.IsAutomaticPaused != true
        ? "Confirming your WeChat login…" : null);
      WeChatLoginInstructions.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
      switch (scanStatus) {
        case LoginStatus.WeChatAwaitingPhone: WeChatLoginPlaceholder.Text = Translate("Code scanned. Confirm login in WeChat on your phone."); break;
        case LoginStatus.WeChatLoadFailed: WeChatLoginPlaceholder.Text = Translate("Unable to show the WeChat QR code."); break;
        case LoginStatus.Browser: WeChatLoginPlaceholder.Text = Translate("Scan the code in your browser with WeChat and confirm on your phone."); break;
        case LoginStatus.WeChatCancelled: WeChatLoginPlaceholder.Text = Translate("WeChat login was cancelled."); break;
        case LoginStatus.WeChatSessionEnded: WeChatLoginPlaceholder.Text = Translate("This WeChat login session has ended."); break;
        case LoginStatus.LoginUnavailable: WeChatLoginPlaceholder.Text = Translate("Login is not available yet."); break;
        case LoginStatus.PreviousSignOutPending:
          WeChatLoginPlaceholder.Text = Translate("The previous sign-out is still pending. Try signing in again to finish it."); break;
        case LoginStatus.LoginFailed: WeChatLoginPlaceholder.Text = Translate("Unable to start login. Please retry."); break;
        default: WeChatLoginPlaceholder.Text = ""; break;
      }
      WeChatLoginPlaceholder.Visibility = WeChatLoginPlaceholder.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
      OpenWeChatLoginInBrowser.Content = Translate("Open in browser");
      OpenWeChatLoginInBrowser.Visibility = CanOpenWeChatLoginInBrowser ? Visibility.Visible : Visibility.Collapsed;
      RetryWeChatLogin.Content = Translate("Get a new QR code");
      RetryWeChatLogin.Visibility = !startingLogin && HasWeChatLogin ? Visibility.Visible : Visibility.Collapsed;
      RetryWeChatLogin.IsEnabled = CanUseLoginAlternatives;
      CancelWeChatLogin.Content = Translate("Cancel");
      CancelWeChatLogin.Visibility = IsWeChatWaiting && (recovery != null || providers?.IsAvailable("google") != true) ?
        Visibility.Visible : Visibility.Collapsed;
      WeChatLoginPlaceholderPanel.Visibility = WeChatLoginPlaceholder.Visibility == Visibility.Visible ||
        WeChatConfirmingSpinner.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Starts one embedded WeChat page using the same verified OAuth attempt as the server poll.</summary>
    private async Task ShowWeChatLoginAsync(Uri uri) {
      EmbeddedWeChatLoginPanel view = null;
      weChatLoginUri = uri;
      status = LoginStatus.WeChatLoading;
      RenderState();
      try {
        view = new EmbeddedWeChatLoginPanel();
        weChatLoginView = view;
        WeChatLoginSurface.Content = view;
        _ = WaitForWeChatRendererAsync(view, loginAttempt.Token);
        await view.OpenAsync(uri, () => {
          if (closed || weChatLoginView != view || status != LoginStatus.WeChatLoading) return;
          status = LoginStatus.WeChatScan;
          RenderState();
        }, () => {
          if (closed || weChatLoginView != view || loginAttempt?.IsCancellationRequested != false ||
              (status != LoginStatus.WeChatLoading && status != LoginStatus.WeChatScan)) return;
          status = LoginStatus.WeChatAwaitingPhone;
          RenderState();
        }, () => {
          if (closed || weChatLoginView != view || !IsWeChatWaiting) return;
          status = LoginStatus.WeChatConfirming;
          RenderState();
        }, reason => ShowWeChatLoginFailure(view, reason));
      } catch (Exception error) {
        ShowWeChatLoginFailure(view, $"{view?.LoadPhase ?? "renderer-start"} code=0x{error.HResult:X8}");
      }
    }

    /// <summary>Offers the existing browser fallback if a real QR image cannot be presented promptly.</summary>
    private async Task WaitForWeChatRendererAsync(EmbeddedWeChatLoginPanel view, CancellationToken token) {
      try { await Task.Delay(TimeSpan.FromSeconds(20), token); }
      catch (OperationCanceledException) { return; }
      if (status == LoginStatus.WeChatLoading) ShowWeChatLoginFailure(view, view.LoadPhase + " code=timeout");
    }

    /// <summary>Leaves the same account attempt available for the user to open in their browser.</summary>
    private void ShowWeChatLoginFailure(EmbeddedWeChatLoginPanel view, string reason) {
      if (closed || weChatLoginUri == null || weChatLoginView != view) return;
      Log.ErrorOnlyLog("WeChat QR unavailable: " + reason);
      CloseWeChatLoginView();
      status = LoginStatus.WeChatLoadFailed;
      RenderState();
    }

    /// <summary>Removes the isolated browser before changing login attempts or closing the host window.</summary>
    private void CloseWeChatLoginView() {
      var view = weChatLoginView;
      weChatLoginView = null;
      WeChatLoginSurface.Content = null;
      view?.Dispose();
    }

    /// <summary>Allows browser handoff while a verified WeChat attempt is loading or after renderer failure.</summary>
    private bool CanOpenWeChatLoginInBrowser => !closed && !settlingLogin && loginProvider == "wechat" &&
      (status == LoginStatus.WeChatLoading || status == LoginStatus.WeChatLoadFailed) &&
      weChatLoginUri != null && loginAttempt?.IsCancellationRequested == false;

    /// <summary>Opens the same verified WeChat attempt externally only when the user requests the fallback.</summary>
    private void OpenWeChatLoginInBrowser_Click(object sender, RoutedEventArgs e) {
      if (!CanOpenWeChatLoginInBrowser) return;
      try {
        LicenseServiceClient.OpenLoginUri(weChatLoginUri);
      } catch (Exception error) {
        Log.ErrorOnlyLog($"WeChat browser login unavailable: code=0x{error.HResult:X8}");
        MessageBox.Show(this, Translate("Unable to start login. Please retry."), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        return;
      }
      CloseWeChatLoginView();
      status = LoginStatus.Browser;
      RenderState();
    }

    /// <summary>Cancels the current poll and closes the QR panel without committing an account.</summary>
    private void CancelWeChatLogin_Click(object sender, RoutedEventArgs e) {
      loginAttempt?.Cancel();
    }

    /// <summary>Starts a new code explicitly after the previous inline attempt ended.</summary>
    private async void RetryWeChatLogin_Click(object sender, RoutedEventArgs e) {
      if (!weChatLayout || account != null && !choosingSubscriptionLogin || startingLogin || !CanUseLoginAlternatives || !HasWeChatLogin) return;
      providerChosen = true;
      loginTask = RunLoginAsync("wechat");
      await loginTask;
    }

    /// <summary>Lets the user select a provider, settling any inline scan first.</summary>
    private async void Login_Click(object sender, RoutedEventArgs e) {
      if (!CanUseLoginAlternatives || !((sender as Button)?.Tag is string provider) || providers?.IsAvailable(provider) != true) return;
      providerChosen = true;
      await StopWeChatAsync();
      if (closed || account != null && !choosingSubscriptionLogin || startingLogin) return;
      loginTask = RunLoginAsync(provider);
      await loginTask;
    }

    /// <summary>Runs a single authorization flow and updates the window after the server returns an account.</summary>
    private async Task RunLoginAsync(string provider) {
      var reconnectingSubscription = account == null && choosingSubscriptionLogin;
      weChatPaymentNotice = null;
      startingLogin = true;
      loginProvider = provider;
      weChatLayout = provider == "wechat";
      status = LoginStatus.Starting;
      using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
      loginAttempt = attempt;
      var poll = new ForegroundStatusPoll();
      ObserveStatusPoll(ref loginStatusPoll, poll);
      var token = attempt.Token;
      LicenseRuntime.AccountStatus verifiedGoogle = null;
      var keepSubscriptionOpen = false;
      try {
        RenderState();
        Action<Uri> openBrowser = uri => Dispatcher.Invoke(() => {
          if (closed || token.IsCancellationRequested) return;
          if (provider == "wechat") _ = ShowWeChatLoginAsync(uri);
          else {
            LicenseServiceClient.OpenLoginUri(uri);
            status = LoginStatus.Browser;
            RenderState();
          }
        });
        if (recovery != null) {
          var recoveryResult = await LicenseRuntime.RecoverPaidAsync(recovery, provider, openBrowser, () =>
            Dispatcher.Invoke(() => {
              token.ThrowIfCancellationRequested();
              committingRecovery = true;
            }), token, poll: poll);
          if (closed || token.IsCancellationRequested) return;
          RecoveryResult = recoveryResult;
          committingRecovery = false;
          if (provider == "google" && recoveryResult.Outcome != LicenseRecoveryLoginOutcome.Cancelled)
            CompleteGoogleLogin(closeLogin: true);
          else Close();
          return;
        }
        var connected = await LicenseRuntime.LoginAsync(provider, openBrowser, token, poll: poll);
        if (closed || token.IsCancellationRequested) return;
        var openedForSubscription = subscriptionMode;
        SetConnectedAccount(connected);
        lastLoginProvider = connected.Provider;
        choosingSubscriptionLogin = false;
        status = LoginStatus.Success;
        weChatPaymentAfterLogin = openedForSubscription && !reconnectingSubscription && CanOfferWeChatPurchase() ? connected : null;
        if (provider == "google") {
          verifiedGoogle = connected;
          keepSubscriptionOpen = openedForSubscription;
        }
      } catch (LicenseRuntime.LoginCancelledException) {
        status = LoginStatus.WeChatCancelled;
      } catch (LicenseRuntime.LoginSessionEndedException) {
        status = provider == "wechat" ? LoginStatus.WeChatSessionEnded : LoginStatus.GoogleLoginTimedOut;
      } catch (LicenseRuntime.AccountLogoutPendingException) {
        status = LoginStatus.PreviousSignOutPending;
      } catch (OperationCanceledException) {
        if (token.IsCancellationRequested) status = LoginStatus.Available;
        else status = provider == "wechat" ? LoginStatus.LoginUnavailable : LoginStatus.GoogleLoginTimedOut;
      } catch (InvalidOperationException error) {
        if (provider == "wechat") LicenseRuntime.TraceLicenseRecovery($"wechat-login stage=flow code={error.GetType().Name}");
        status = LoginStatus.LoginUnavailable;
      } catch {
        Log.ErrorOnlyLog(new InvalidOperationException("Login initiation failed."));
        status = LoginStatus.LoginFailed;
      } finally {
        ObserveStatusPoll(ref loginStatusPoll, null);
        loginAttempt = null;
        weChatLoginUri = null;
        if (!closed) CloseWeChatLoginView();
        committingRecovery = false;
        startingLogin = false;
        if (!closed) RefreshText();
      }
      if (!closed && status == LoginStatus.Success && CanOfferWeChatPurchase()) {
        if (weChatPaymentAfterLogin != null || !weChatPaymentAvailable) await ProbeWeChatPaymentAsync();
        TryContinueWeChatPayment();
      }
      if (!closed && status == LoginStatus.Success && subscriptionMode && account != null)
        await RefreshSubscriptionAsync(true);
      if (verifiedGoogle != null && !token.IsCancellationRequested && IsSubscriptionAccountCurrent(verifiedGoogle))
        CompleteGoogleLogin(closeLogin: !keepSubscriptionOpen);
      await UpdateWeChatRefundAsync();
    }

    /// <summary>Closes the sign-in view and resumes the window that owns this flow.</summary>
    private void CompleteGoogleLogin(bool closeLogin) {
      var target = closeLogin ? Owner ?? App.mainWindow : this;
      var message = Translate("Login completed.");
      if (closeLogin) Close();
      ReturnToFastGoTo(target, message);
    }

    /// <summary>Requests foreground once and uses the taskbar or tray if Windows declines.</summary>
    private static void ReturnToFastGoTo(Window target, string notice) {
      if (target == null || target.Dispatcher.HasShutdownStarted || target.Dispatcher.HasShutdownFinished) return;
      if (target is MainWindow main) {
        if (!main.TryResumeAfterLogin()) Notify.ShowAccountReturnNotice(notice);
        return;
      }
      var hwnd = new WindowInteropHelper(target).Handle;
      if (hwnd == IntPtr.Zero) return;
      if (target.WindowState == WindowState.Minimized) target.WindowState = WindowState.Normal;
      if (target.IsActive || target.Activate()) return;
      if (target.IsVisible && target.ShowInTaskbar)
        WindowApi.flashTaskBar(hwnd, WindowApi.falshType.FLASHW_TIMERNOFG);
      else Notify.ShowAccountReturnNotice(notice);
    }

    /// <summary>Retries availability without allowing overlapping probe operations.</summary>
    private async void Retry_Click(object sender, RoutedEventArgs e) {
      await ProbeAsync();
    }

    /// <summary>Refreshes the login captions when another settings window changes the application language.</summary>
    private void OnLocalizedCommandsRefreshed(bool succeeded) {
      RefreshText();
    }

    /// <summary>Allows normal native dragging from the title area while leaving interactive controls alone.</summary>
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
      if (TitleActions.IsMouseOver) return;
      if (e.OriginalSource is TextBlock || e.OriginalSource is Image || ReferenceEquals(e.OriginalSource, sender)) DragMove();
    }
  }

  /// <summary>Keeps provider reachability separate from preference and any explicit configuration restriction.</summary>
  internal sealed class LoginProviderSelection {
    private bool? weChatAvailable;
    private bool? googleAvailable;
    public string Preferred { get; }
    internal bool HasAvailable => weChatAvailable == true || googleAvailable == true;

    /// <summary>Restricts a fixed account to its provider, or permits either provider for an unfixed account.</summary>
    internal LoginProviderSelection(string preferred) {
      Preferred = preferred == "wechat" || preferred == "google" ? preferred : "";
    }

    /// <summary>Rejects unsupported providers and preserves the configured provider restriction.</summary>
    internal bool Allows(string provider) {
      return (provider == "wechat" || provider == "google") && (Preferred.Length == 0 || provider == Preferred);
    }

    /// <summary>Applies each allowed reachability result once per probe.</summary>
    internal bool Accept(string provider, bool available) {
      if (!Allows(provider) || Availability(provider).HasValue) return false;
      if (provider == "wechat") weChatAvailable = available;
      else googleAvailable = available;
      return true;
    }

    /// <summary>Reports whether the user's choice can be started with the current probe results.</summary>
    internal bool IsAvailable(string provider) {
      return Availability(provider) == true;
    }

    /// <summary>Uses the last successful provider or defaults to WeChat, falling back after a negative probe.</summary>
    internal string Featured(string lastProvider) {
      var first = Preferred.Length != 0 ? Preferred : lastProvider == "google" ? "google" : "wechat";
      if (Availability(first) != false) return first;
      var other = first == "wechat" ? "google" : "wechat";
      return Availability(other) != false ? other : null;
    }

    /// <summary>Offers the other provider only after its availability has been confirmed.</summary>
    internal string OtherAvailable(string featured) {
      var other = featured == "wechat" ? "google" : featured == "google" ? "wechat" : null;
      return IsAvailable(other) ? other : null;
    }

    /// <summary>Returns null only while an allowed provider is still being checked.</summary>
    private bool? Availability(string provider) {
      if (!Allows(provider)) return false;
      return provider == "wechat" ? weChatAvailable : googleAvailable;
    }
  }
}
