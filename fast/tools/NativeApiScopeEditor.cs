using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using Newtonsoft.Json.Linq;

namespace fast.tools {
  /// <summary>Native device list and scope editor in the API command's primary window.</summary>
  internal sealed class NativeApiScopeEditor : UserControl {
    private readonly Window window;
    private readonly ListBox devices = new ListBox();
    private readonly Expander dropdown = new Expander();
    private readonly StackPanel choices = new StackPanel();
    private readonly Button save = new Button();
    private readonly Button refresh = new Button();
    private readonly Button otherTools = new Button { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Grid pages = new Grid();
    private readonly Grid devicesPage;
    private EmbeddedApiDevicePanel toolsPage;
    private readonly TextBlock status = new TextBlock();
    private readonly TextBlock detailName = new TextBlock { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock category = new TextBlock();
    private readonly TextBlock accessState = new TextBlock();
    private readonly WrapPanel badges = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
    private readonly Dictionary<string, CheckBox> checks = new Dictionary<string, CheckBox>(StringComparer.Ordinal);
    private ConfigurationRuntimeBridge.NativeScopeEditorSession session;
    private ConfigurationRuntimeBridge.NativeScopeEditorSession.View view;
    private bool busy, closed, refreshing;
    private long selection;

    private sealed class Device {
      internal string Id, Name, Category;
      internal bool Paused;
      internal long Revision;
      public string DisplayName => Name + "  ·  " + Id.Substring(0, 8);
      public string FirstConnection { get; set; }
      internal HashSet<string> Scopes;
      public override string ToString() => DisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputSource {
      internal uint Device, Origin;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCurrentInputMessageSource(out InputSource source);

    /// <summary>Builds the inline device list and checkbox dropdown before loading any records.</summary>
    internal NativeApiScopeEditor(Window window) {
      this.window = window;
      AutomationProperties.SetName(devices, I18n.T("Authorized devices"));
      devices.ItemTemplate = MakeRowTemplate();
      badges.Children.Add(Badge(category, "SettingsValueCardBrush"));
      badges.Children.Add(Badge(accessState, "CardSurfaceBrush"));
      dropdown.Header = I18n.T("Allowed APIs");
      dropdown.Margin = new Thickness(0, 0, 0, 12);
      dropdown.Content = new ScrollViewer { Content = choices, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 270 };
      save.Content = I18n.T("Save permissions");
      refresh.Content = I18n.T("Refresh devices");
      otherTools.Content = I18n.T("Pairing and connection tools");
      save.Margin = refresh.Margin = otherTools.Margin = new Thickness(0, 0, 8, 8);
      status.Text = I18n.T("Loading devices");
      status.TextWrapping = TextWrapping.Wrap;
      status.Margin = new Thickness(0, 8, 0, 0);
      AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

      var controls = new WrapPanel();
      controls.Children.Add(save);
      controls.Children.Add(refresh);
      var form = new StackPanel { Margin = new Thickness(16, 0, 0, 0) };
      form.Children.Add(detailName);
      form.Children.Add(badges);
      form.Children.Add(dropdown);
      form.Children.Add(controls);
      form.Children.Add(status);
      var layout = new Grid { Margin = new Thickness(16) };
      layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
      layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
      layout.Children.Add(devices);
      var scroll = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
      Grid.SetColumn(scroll, 1);
      layout.Children.Add(scroll);
      devicesPage = layout;
      pages.Children.Add(devicesPage);
      var shell = new DockPanel();
      otherTools.Margin = new Thickness(16, 12, 16, 0);
      DockPanel.SetDock(otherTools, Dock.Top);
      shell.Children.Add(otherTools);
      shell.Children.Add(pages);
      Content = shell;

      devices.SelectionChanged += (_, __) => {
        if (refreshing) return;
        selection++;
        RenderSelection();
      };
      save.PreviewMouseLeftButtonUp += async (_, e) => {
        if (!save.IsMouseOver || !PhysicalInput(2)) return;
        e.Handled = true;
        await SaveCurrent();
      };
      save.PreviewKeyDown += async (_, e) => {
        if (!save.IsKeyboardFocused || e.IsRepeat || (e.Key != Key.Space && e.Key != Key.Enter) || !PhysicalInput(1)) return;
        e.Handled = true;
        await SaveCurrent();
      };
      refresh.Click += async (_, __) => { await Reload(null); };
      otherTools.Click += async (_, __) => { await OpenOtherTools(); };
      window.Closed += (_, __) => {
        closed = true;
        selection++;
        session?.Close();
        toolsPage?.Dispose();
      };
      RenderSelection();
      status.Text = I18n.T("Loading devices");
    }

    /// <summary>Shows the connection time under the device name only when the ledger recorded it.</summary>
    private static DataTemplate MakeRowTemplate() {
      var panel = new FrameworkElementFactory(typeof(StackPanel));
      var title = new FrameworkElementFactory(typeof(TextBlock));
      title.SetBinding(TextBlock.TextProperty, new Binding(nameof(Device.DisplayName)));
      var time = new FrameworkElementFactory(typeof(TextBlock), "FirstConnection");
      time.SetBinding(TextBlock.TextProperty, new Binding(nameof(Device.FirstConnection)));
      time.SetValue(OpacityProperty, 0.8);
      panel.AppendChild(title);
      panel.AppendChild(time);
      var template = new DataTemplate { VisualTree = panel };
      var missing = new DataTrigger { Binding = new Binding(nameof(Device.FirstConnection)), Value = null };
      missing.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed, "FirstConnection"));
      template.Triggers.Add(missing);
      return template;
    }

    /// <summary>Builds a compact themed label for device metadata.</summary>
    private static Border Badge(TextBlock text, string brush) {
      var badge = new Border { Child = text, Padding = new Thickness(10, 4, 10, 4),
        Margin = new Thickness(0, 0, 10, 4), CornerRadius = new CornerRadius(4) };
      badge.SetResourceReference(Border.BackgroundProperty, brush);
      return badge;
    }

    /// <summary>Displays a known device category with a localized fallback.</summary>
    private static string DeviceCategory(string value) {
      switch (value) {
        case "iphone": return "iPhone";
        case "ipad": return "iPad";
        case "android": return "Android";
        case "windows": return "Windows";
        case "macos": return "macOS";
        case "linux": return "Linux";
        default: return I18n.T("Unknown device");
      }
    }

    /// <summary>Formats a recorded first connection using the machine's date and local time.</summary>
    private static string FirstConnection(long? time) {
      return time.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(time.Value).ToLocalTime().ToString("g") : null;
    }

    /// <summary>Credits an actual OS hardware message while this window owns the foreground.</summary>
    private bool PhysicalInput(uint device) {
      try {
        var hwnd = new WindowInteropHelper(window).Handle;
        return !closed && window.IsActive && hwnd != IntPtr.Zero && utils.WindowApi.GetForegroundWindow() == hwnd &&
          GetCurrentInputMessageSource(out var current) && current.Origin == 1 && current.Device == device;
      } catch (EntryPointNotFoundException) { return false; }
    }

    /// <summary>Connects the control to the native search command after its existing preparation policy.</summary>
    internal async Task Connect(ConfigurationRuntimeEffects.NativeApiDeviceLaunch launch) {
      try {
        var opened = await Task.Run(launch.OpenScopeEditor);
        if (closed) { opened?.Close(); return; }
        if (opened == null) { window.Close(); return; }
        session = opened;
        await Reload(null);
      } catch (Exception error) {
        if (!closed) status.Text = ApiDeviceAuthorizationWindow.FailureMessage(ConfigurationRuntimeEffects.ClassifyApiOpenFailure(error));
      } finally { UpdateControls(); }
    }

    /// <summary>Refreshes the selected row by ID after a read without selecting another device by name.</summary>
    private async Task Reload(string keepId) {
      if (session == null || busy || closed) return;
      busy = true;
      UpdateControls();
      try {
        var current = await Task.Run(session.Load);
        if (!closed) Display(current, keepId);
      } catch {
        if (!closed) { view = null; status.Text = I18n.T("Reopen API device authorization to refresh permissions."); }
      } finally {
        busy = false;
        UpdateControls();
      }
    }

    /// <summary>Replaces the displayed projection while retaining the exact prior device when present.</summary>
    private void Display(ConfigurationRuntimeBridge.NativeScopeEditorSession.View current, string keepId) {
      view = current;
      var rows = current.Devices.OfType<JObject>().Select(row => new Device {
        Id = (string)row["id"], Name = (string)row["name"], Revision = (long)row["revision"],
        Category = (string)row["category"], Paused = (bool)row["paused"], FirstConnection = FirstConnection((long?)row["connectedAt"]),
        Scopes = new HashSet<string>(((JArray)row["apis"]).Values<string>(), StringComparer.Ordinal)
      }).ToArray();
      refreshing = true;
      try {
        devices.ItemsSource = rows;
        devices.SelectedItem = rows.FirstOrDefault(item => item.Id == keepId) ?? rows.FirstOrDefault();
      } finally { refreshing = false; }
      selection++;
      RenderSelection();
    }

    /// <summary>Shows the selected device's API checks immediately with no intermediate edit command.</summary>
    private void RenderSelection() {
      choices.Children.Clear();
      checks.Clear();
      var item = devices.SelectedItem as Device;
      var hasDevice = item != null && view != null;
      detailName.Visibility = badges.Visibility = hasDevice ? Visibility.Visible : Visibility.Collapsed;
      if (hasDevice) {
        detailName.Text = item.Name;
        category.Text = DeviceCategory(item.Category);
        accessState.Text = item.Paused ? I18n.T("Paused") : I18n.T("Active");
        foreach (var api in view.Catalog.OrderBy(pair => pair.Value, StringComparer.CurrentCulture).ThenBy(pair => pair.Key, StringComparer.Ordinal)) {
          var check = new CheckBox { Content = api.Value + "  ·  " + api.Key.Substring(0, 8), IsChecked = item.Scopes.Contains(api.Key),
            Margin = new Thickness(4, 5, 4, 5) };
          check.Checked += (_, __) => UpdateControls();
          check.Unchecked += (_, __) => UpdateControls();
          checks.Add(api.Key, check);
          choices.Children.Add(check);
        }
        status.Text = item.Scopes.Any(id => !checks.ContainsKey(id)) ? I18n.T("Unavailable APIs will be removed if you save.") : "";
      } else status.Text = I18n.T("No authorized devices");
      UpdateControls();
    }

    /// <summary>Returns the exact current draft and never uses a display name as the write target.</summary>
    private string[] SelectedScopes() => checks.Where(item => item.Value.IsChecked == true).Select(item => item.Key).ToArray();

    /// <summary>Disables the row, menu and Save while the captured write is in flight.</summary>
    private void UpdateControls() {
      var available = session != null && !busy && !closed;
      var item = devices.SelectedItem as Device;
      devices.IsEnabled = available && view != null;
      dropdown.IsEnabled = devices.IsEnabled && item != null;
      refresh.IsEnabled = available;
      otherTools.IsEnabled = available || toolsPage != null && !closed;
      var chosen = SelectedScopes();
      save.IsEnabled = dropdown.IsEnabled && chosen.Length <= 100 && !item.Scopes.SetEquals(chosen);
    }

    /// <summary>Submits one native Save, then reports the authoritative readback in the same pane.</summary>
    private async Task SaveCurrent() {
      if (busy || closed || view == null || !save.IsEnabled || !(devices.SelectedItem is Device item)) return;
      var epoch = selection;
      busy = true;
      dropdown.IsExpanded = false;
      status.Text = "";
      UpdateControls();
      try {
        var granted = session.CaptureSave(view, item.Id, item.Revision, SelectedScopes());
        var result = await Task.Run(() => {
          var matched = session.Apply(granted, out var current);
          return (matched, current);
        });
        if (!closed && selection == epoch) {
          Display(result.current, item.Id);
          status.Text = I18n.T(result.matched ? "Permissions saved" : "Review the current permissions before saving again.");
        }
      } catch {
        if (!closed && selection == epoch) {
          view = null;
          status.Text = I18n.T("Reopen API device authorization to refresh permissions.");
        }
      } finally {
        busy = false;
        UpdateControls();
      }
    }

    /// <summary>Switches between the native permission form and the protected tools in this window.</summary>
    private async Task OpenOtherTools() {
      if (closed) return;
      if (toolsPage != null) {
        ShowPermissions();
        var selected = devices.SelectedItem as Device;
        await Reload(selected?.Id);
        return;
      }
      if (session == null || busy) return;
      var panel = new EmbeddedApiDevicePanel(ShowToolsFailure);
      toolsPage = panel;
      devicesPage.Visibility = Visibility.Collapsed;
      pages.Children.Add(panel);
      otherTools.Content = I18n.T("Device permissions");
      UpdateControls();
      try { await panel.Open(session.OpenOtherTools); }
      catch {
        if (!closed && toolsPage == panel) ShowToolsFailure();
      }
    }

    /// <summary>Revokes the embedded browser before bringing the native permission form back.</summary>
    private void ShowPermissions() {
      var panel = toolsPage;
      toolsPage = null;
      panel?.Dispose();
      if (panel != null) pages.Children.Remove(panel);
      devicesPage.Visibility = Visibility.Visible;
      otherTools.Content = I18n.T("Pairing and connection tools");
      UpdateControls();
    }

    /// <summary>Reports the failure inside the existing management window.</summary>
    private void ShowToolsFailure() {
      if (closed) return;
      ShowPermissions();
      status.Text = I18n.T("Connection tools unavailable. Reopen API device authorization.");
    }
  }
}
