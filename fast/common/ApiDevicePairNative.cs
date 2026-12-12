using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using System.IO;
using System.Text.RegularExpressions;
using QRCoder;
namespace fast {
  internal static class ApiDevicePairNative {
    private static Window window;
    private static string publicId;
    private static TextBox codeBox;
    private static Image qrImage;
    /// <summary>Shows a public association URL containing only the nonsecret intent identifier.</summary>
    internal static void ShowLink(string code,string endpoint,string fingerprint,int ttl,Action cancel,Func<bool> expired) {
      if(!Regex.IsMatch(fingerprint??"","^[A-Fa-f0-9]{64}$"))throw new InvalidOperationException("API_PAIR_UNAVAILABLE");
      ShowWindow(code,endpoint,ttl,cancel,expired,fingerprint);
    }
    /// <summary>Renders only a public endpoint in the compatibility QR; the short code stays separate.</summary>
    internal static void Show(string code,string endpoint,int ttl,Action cancel,Func<bool> expired) {
      ShowWindow(code,endpoint,ttl,cancel,expired,null);
    }
    /// <summary>Shows the bounded native pairing window using only Host-owned endpoint data.</summary>
    private static void ShowWindow(string code,string endpoint,int ttl,Action cancel,Func<bool> expired,string fingerprint) {
      App.Current.Dispatcher.Invoke(new Action(()=>{
        if(expired())throw new InvalidOperationException("API_PAIR_EXPIRED");
        window?.Close();
        var current=new Window{Title=I18n.T("Pair device"),Width=430,Height=510,WindowStartupLocation=WindowStartupLocation.CenterScreen};
        ApiDeviceAuthorizationNative.ApplyDialogTheme(current);
        var panel=new StackPanel{Margin=new Thickness(20)};
        var uri=new Uri(endpoint,UriKind.Absolute);
        var link=uri.Scheme==Uri.UriSchemeHttp;
        if(!Regex.IsMatch(code??"","^[0-9]{4}$") || uri.Fragment.Length!=0 || (link ? uri.AbsolutePath!="/connect" || !Regex.IsMatch(uri.Query,"^\\?link=[a-f0-9]{32}$") :
          uri.Scheme!=Uri.UriSchemeHttps || uri.AbsolutePath!="/pair" || uri.Query.Length!=0)) throw new InvalidOperationException("API_PAIR_UNAVAILABLE");
        using(var generator=new QRCodeGenerator()) using(var data=generator.CreateQrCode(endpoint,QRCodeGenerator.ECCLevel.M)) using(var qr=new PngByteQRCode(data)) {
          var png=qr.GetGraphic(6);
          try { using(var stream=new MemoryStream(png)) { var bitmap=new BitmapImage();bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;bitmap.StreamSource=stream;bitmap.EndInit();bitmap.Freeze();qrImage=new Image{Source=bitmap,Width=200,Height=200,Margin=new Thickness(0,0,0,8)};panel.Children.Add(qrImage); } }
          finally { Array.Clear(png,0,png.Length); }
        }
        panel.Children.Add(new TextBlock{Text=I18n.T("Install and trust the certificate, then open HTTPS and enter the four-digit code shown here. Closing this window cancels pairing."),TextWrapping=TextWrapping.Wrap});
        panel.Children.Add(new TextBlock{Text=I18n.T("Valid for 5 minutes. After expiry, create a new connection on this computer."),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,0)});
        if(link){
          panel.Children.Add(new TextBlock{Text=I18n.T("Compare the certificate SHA-256 fingerprint before trusting HTTPS."),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,0)});
          panel.Children.Add(new TextBox{Text=fingerprint,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,0,0)});
          current.Height=600;
        }
        var value=new TextBox{Text=code,IsReadOnly=true,FontSize=32,Margin=new Thickness(0,15,0,0)};panel.Children.Add(value);codeBox=value;
        var timer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
        timer.Tick+=(_,__)=>{if(expired())current.Close();};
        current.Closing+=(_,__)=>cancel();
        current.Closed+=(_,__)=>{timer.Stop();value.Clear();if(qrImage!=null)qrImage.Source=null;cancel();if(ReferenceEquals(window,current)){window=null;publicId=null;}};
        current.Content=panel;window=current;publicId=link?uri.Query.Substring(6):null;current.Show();timer.Start();
      }));
    }
    internal static void Reserved(){var value=codeBox;App.Current.Dispatcher.BeginInvoke(new Action(()=>{if(value!=null && ReferenceEquals(codeBox,value)){if(qrImage!=null)qrImage.Source=null;value.Clear();value.Visibility=Visibility.Visible;value.FontSize=16;value.Text=I18n.T("Complete pairing on the device before the five-minute expiry.");}}));}
    /// <summary>Shows denial of the original intent without silently renewing it.</summary>
    internal static void Rejected(string id) {
      App.Current.Dispatcher.BeginInvoke(new Action(()=>{
        if(window==null || publicId!=id)return;
        var rejected=window;
        rejected.Close();
        ConfirmDialog.ShowNotice(I18n.T("Pair device"),
          I18n.T("Pairing was canceled or declined. Create a new connection on this computer to try again."));
      }));
    }
    internal static void Finish(bool success){
      var completed=window;
      App.Current.Dispatcher.BeginInvoke(new Action(()=>{
      completed?.Close();
      ConfirmDialog.ShowNotice(I18n.T("Pair device"),
        I18n.T(success?"Device authorization was created. Confirm the device received the code; if not, revoke it in the device list.":"Pairing delivery could not be confirmed. Check the device list and revoke any unused authorization before pairing again."));
    }));}
  }
}
