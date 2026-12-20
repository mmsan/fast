using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static class ApiDeviceAuthorizationNative {
    /// <summary>Applies the shared form theme while retaining the native window controls.</summary>
    internal static void ApplyDialogTheme(Window window) {
      window.SetResourceReference(Window.BackgroundProperty, "WindowSurfaceBrush");
      window.SetResourceReference(Window.ForegroundProperty, "TextPrimaryBrush");
      window.SetResourceReference(Window.FontFamilyProperty, "AppFontFamily");
      window.SetResourceReference(Window.FontSizeProperty, "UiFontSizeNormal");
      window.Resources.MergedDictionaries.Add(new ResourceDictionary {
        Source = new Uri("/FastGoTo;component/themes/Input.xaml", UriKind.Relative)
      });
      window.Resources[typeof(Button)] = window.FindResource("SecondaryActionButtonStyle");
      window.Resources[typeof(TextBox)] = window.FindResource("TextInputStyle");
      window.Resources[typeof(ComboBox)] = window.FindResource("MinimalComboBoxStyle");
      window.Resources[typeof(ScrollViewer)] = window.FindResource("ForScrollViewer");
    }

    private static string DescribeApis(JArray apis) {
      return apis.Count == 0 ? I18n.T("No APIs authorized. Grant permissions later on this computer.") : string.Join("\n", apis.Select(x => (string)x));
    }

    /// <summary>Approves one live HTTPS claim; closing, cancellation or stale authority always means No.</summary>
    internal static bool ConfirmLink(JObject summary,string verification,Func<bool> expired) {
      return (bool)App.Current.Dispatcher.Invoke(new Func<bool>(()=>{
        if(expired())return false;
        var accepted=false;
        var current=new Window{Title=(string)summary["action"]=="addToken"?I18n.T("Add authorization code"):I18n.T("Authorize device"),Width=540,Height=550,WindowStartupLocation=WindowStartupLocation.CenterScreen};
        ApplyDialogTheme(current);
        InputHook.RequireManualInput(current);
        var panel=new StackPanel();
        if(!string.IsNullOrEmpty(verification)) {
          panel.Children.Add(new TextBlock{Text=I18n.T("Compare this value with the requesting device. Approve only if both values match."),TextWrapping=TextWrapping.Wrap});
          panel.Children.Add(new TextBlock{Text=verification,FontSize=30,Margin=new Thickness(0,12,0,12)});
        }
        panel.Children.Add(new TextBlock{Text=(string)summary["name"],TextWrapping=TextWrapping.Wrap});
        panel.Children.Add(new TextBlock{Text=I18n.T("Device category is advisory and does not prove identity.")+" ("+(string)summary["category"]+")",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,8)});
        var scopes=new TextBox{Text="API:\n"+DescribeApis((JArray)summary["apis"]),IsReadOnly=true,TextWrapping=TextWrapping.Wrap,MaxHeight=170,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        panel.Children.Add(scopes);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,16,0,0)};
        var no=new Button{Content=I18n.T("Decline pairing"),IsDefault=true,IsCancel=true,MinWidth=110,Margin=new Thickness(0,0,12,0)};
        var yes=new Button{Content=I18n.T("Approve matching device"),MinWidth=160};
        no.Click+=(_,__)=>current.Close();
        yes.Click+=(_,__)=>{if(!expired())accepted=true;current.Close();};
        FocusManager.SetFocusedElement(current, no);
        buttons.Children.Add(no);buttons.Children.Add(yes);
        var layout=new DockPanel{Margin=new Thickness(20)};
        DockPanel.SetDock(buttons,Dock.Bottom);layout.Children.Add(buttons);
        layout.Children.Add(new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});current.Content=layout;
        var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(250)};
        timer.Tick+=(_,__)=>{if(expired())current.Close();};
        current.Closed+=(_,__)=>timer.Stop();
        timer.Start();
        try {current.ShowDialog();return accepted&&!expired();}
        finally {timer.Stop();scopes.Clear();}
      }));
    }
    internal static bool Confirm(JObject summary) => Confirm(summary, null);

    internal static bool Confirm(JObject summary, Func<bool> expired) {
      return (bool)App.Current.Dispatcher.Invoke(new Func<bool>(() => {
        if (expired?.Invoke() == true) return false;
        var action = (string)summary["action"];
        if (action == "dropToken") {
          var issuedAt = (long?)summary["createdAt"];
          var when = issuedAt.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(issuedAt.Value).ToLocalTime().ToString("g") : I18n.T("Unknown creation time");
          return ConfirmDialog.ShowYesNo(I18n.T("Delete authorization code"), (string)summary["name"] + "\n\n" + when);
        }
        var verb = action == "create" ? I18n.T("Authorize device") : action == "rotate" ? I18n.T("Replace authorization code") : action == "rename" ? I18n.T("Rename device") : action == "scopes" ? I18n.T("Change allowed APIs") : action == "pause" ? I18n.T("Pause device access") : action == "resume" ? I18n.T("Resume device access") : I18n.T("Revoke device");
        var text = verb + "\n\n" + (string)summary["name"] + (action == "pause" || action == "resume" ? "\n" + (string)summary["id"] : "") + (action == "scopes" ? "\n" + (string)summary["id"] + "\n\n" + I18n.T("Previously allowed APIs") + ":\n" +
          DescribeApis((JArray)summary["oldApis"]) + "\n\n" + I18n.T("New allowed APIs") + ":\n" : "\n\nAPI:\n") +
          DescribeApis((JArray)summary["apis"]);
        if (action == "scopes" && ((JArray)summary["oldApis"]).Count == 0 && ((JArray)summary["apis"]).Count > 0)
          text += "\n\n" + I18n.T("Confirm this is the intended device before granting the selected APIs. Device names and types do not prove identity.");
        if (action == "scopes" || action == "pause" || action == "resume") {
          var accepted = false;
          var window = new Window { Title = I18n.T("API device authorization"), Width = 620, Height = 580,
            WindowStartupLocation = WindowStartupLocation.CenterScreen };
          ApplyDialogTheme(window);
          InputHook.RequireManualInput(window);
          var review = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
          var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,12,0,0) };
          var no = new Button { Content = action == "scopes" ? I18n.T("Keep current APIs") : I18n.T("Keep current access state"), IsDefault = true, IsCancel = true, MinWidth = 140, Margin = new Thickness(0,0,12,0) };
          var yes = new Button { Content = verb, MinWidth = 140 };
          no.Click += (_,__) => window.Close();
          yes.Click += (_,__) => { if (expired?.Invoke() != true) accepted = true; window.Close(); };
          FocusManager.SetFocusedElement(window, no);
          buttons.Children.Add(no); buttons.Children.Add(yes);
          var layout = new DockPanel { Margin = new Thickness(20) };
          DockPanel.SetDock(buttons, Dock.Bottom); layout.Children.Add(buttons); layout.Children.Add(review); window.Content = layout;
          var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
          timer.Tick += (_,__) => { if (expired?.Invoke() == true) { timer.Stop(); window.Close(); } };
          window.Closed += (_,__) => timer.Stop();
          if (expired != null) timer.Start();
          try { window.ShowDialog(); return accepted && expired?.Invoke() != true; }
          finally { timer.Stop(); review.Clear(); }
        }
        return ConfirmDialog.ShowYesNo(I18n.T("API device authorization"), text);
      }));
    }
    internal static void Reveal(string name, string token) {
      App.Current.Dispatcher.Invoke(new Action(() => {
        var window = new Window { Title = I18n.T("Authorization code"), Width = 520, Height = 220,
          WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize };
        ApplyDialogTheme(window);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = name, Margin = new Thickness(0,0,0,12) });
        var value = new TextBox { Text = token, IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(value);
        panel.Children.Add(new TextBlock { Text = I18n.T("Save this code now. It will not be shown again."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,12,0,12) });
        var copy = new Button { Content = I18n.T("Copy authorization code"), HorizontalAlignment = HorizontalAlignment.Left };
        copy.Click += (_, __) => Clipboard.SetText(value.Text);
        panel.Children.Add(copy); window.Content = panel;
        try { window.ShowDialog(); } finally { value.Clear(); }
      }));
    }
  }
}
