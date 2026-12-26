using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Newtonsoft.Json.Linq;
using QRCoder;

namespace fast.tools {
  /// <summary>Native consent, pairing and review for one manual transfer at a time.</summary>
  public sealed partial class ItemPersonalWindow {
    private readonly StackPanel panel = new StackPanel { Margin = new Thickness(24, 18, 24, 18) };
    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    private ItemPersonalClient client;
    private ItemPersonalClient.Backup head;
    private JObject local;
    private string revision;
    private bool committing;
    private bool closed;

    /// <summary>Opening the command does not read inventory, initiate a login or contact the network.</summary>
    public ItemPersonalWindow() {
      Title = Names.TryGetValue(Settings.Locale, out var title) ? title : Names["en"];
      WindowStartupLocation = WindowStartupLocation.CenterScreen;
      Width = 500;
      Height = 510;
      MinWidth = 390;
      MinHeight = 300;
      ApiDeviceAuthorizationNative.ApplyDialogTheme(this);
      InputHook.RequireManualInput(this);
      Content = new ScrollViewer {
        Content = panel,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
      };
      Closing += (_, e) => { if (committing) e.Cancel = true; };
      Closed += (_, __) => {
        closed = true;
        lifetime.Cancel();
        lifetime.Dispose();
        client?.Dispose();
        local = null;
        panel.Children.Clear();
      };
      StartPage();
    }

    /// <summary>Use Chinese for both Chinese locales and English fallback for other locales.</summary>
    private static string Label(string zh, string en) {
      return Settings.Locale?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true ? zh : en;
    }

    /// <summary>Keep the screen and focusable actions consistent at every transition.</summary>
    private void Page(string heading) {
      panel.Children.Clear();
      var title = Line(heading);
      title.FontSize = 20;
      title.FontWeight = FontWeights.SemiBold;
      title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
      ((ScrollViewer)Content).ScrollToTop();
    }

    /// <summary>Wrap messages at the available width for smaller windows and larger fonts.</summary>
    private TextBlock Line(string text) {
      var line = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) };
      line.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
      panel.Children.Add(line);
      return line;
    }

    /// <summary>Attach actions to the current page only, keeping Enter from silently accepting a transfer.</summary>
    private void ActionButton(string caption, Action click, bool primary = false) {
      var button = new Button { Content = caption, MinHeight = 36, Margin = new Thickness(0, 6, 0, 2) };
      if (primary) button.SetResourceReference(StyleProperty, "PrimaryActionButtonStyle");
      button.Click += (_, __) => {
        if (!closed && panel.Children.Contains(button)) click();
      };
      panel.Children.Add(button);
    }

    /// <summary>Explain the consent boundary before creating even a public login ticket.</summary>
    private void StartPage() {
      client?.Dispose();
      client = null;
      head = null;
      local = null;
      Page(Label("亮灯找物 · 个人同步", "亮灯找物 · Personal sync"));
      Line(Label("默认关闭。用微信小程序扫码授权本次连接，昆明数冠科技有限公司在 AWS 北京区保存个人备份。关闭窗口即断开，最长连接 1 小时。",
        "Off by default. Authorize this session in the WeChat mini program. 昆明数冠科技有限公司 stores backups in AWS China (Beijing). Closing this window disconnects you, with a one-hour maximum."));
      Line(Label("同步内容包括设备编号和名称（硬件编号已脱敏）、物品资料（含备注）、库存数量和近期出入库记录。不含企业数据、配对凭据、自定义图片、在线或亮灯状态。",
        "Includes box IDs and names (hardware IDs are masked), item details (including notes), quantities and recent movements. Excludes business data, credentials, custom images and live device or lamp status."));
      Line(Label("扫码只建立连接。请在核对账号和数量后选择传输方向，双方数据不会自动合并。",
        "Scanning only connects the account. Review the counts and choose a direction. Inventories are not merged."));
      Line(Label("最近 7 个备份日各保留最后一份。关闭窗口不会删除备份。申请删除请联系 mmsan@126.com。",
        "Only the last copy on each of the 7 latest backup dates is kept. Closing this window does not delete backups. For deletion, contact mmsan@126.com."));
      if (ItemPersonalClient.Configured)
        ActionButton(Label("同意并生成二维码", "Agree and create QR code"), () => Run(PairAsync), true);
      else Line(Label("个人云端服务尚未配置，本机库存可正常使用。", "Personal sync is not configured. The local inventory remains available."));
      ActionButton(Label("关闭", "Close"), Close);
    }

    /// <summary>Expose no secrets or service error payloads. Interrupted writes are never automatically replayed.</summary>
    private async void Run(Func<Task> work) {
      try {
        await work();
      } catch (Exception error) {
        if (closed) return;
        Page(Label("请核对同步状态", "Check sync status"));
        switch (error.Message) {
          case "STALE_REVISION":
            Line(Label("电脑或云端已有更新，请重新核对后再选择方向。", "A newer version exists. Refresh before choosing a direction."));
            break;
          case "ITEM_IN_BATCH":
            Line(Label("请先在物品管理中结束当前取物批次。", "Finish the active pick list first."));
            break;
          case "DEVICE_BINDING_CONFLICT":
            Line(Label("云端记录会改变已绑定的硬件位置，已阻止替换。", "The backup would change bound hardware locations. Restore blocked."));
            break;
          case "EXPIRED":
            Line(Label("二维码或授权已过期，请重新扫码。", "The QR code or session expired. Scan again."));
            break;
          case "RATE_LIMIT":
            Line(Label("请求过于频繁，请稍后重试。", "Too many requests. Please wait."));
            break;
          case "LIMIT_EXCEEDED":
          case "TOO_LARGE":
            Line(Label("数据超过容量限制，压缩文件不得超过 4 MB。", "Capacity exceeded. Compressed backups must be at most 4 MB."));
            break;
          default:
            Line(Label("连接中断或数据校验失败。请先核对电脑和云端记录，避免重复操作。",
              "Connection or data validation failed. Check both versions before trying again."));
            break;
        }
        if (client?.Connected == true && error.Message != "EXPIRED")
          ActionButton(Label("重新核对", "Refresh"), () => Run(ReviewAsync), true);
        ActionButton(Label("断开并返回", "Disconnect and go back"), StartPage);
      }
    }

    /// <summary>Render the public challenge locally. The polling secret never enters visual or clipboard content.</summary>
    private static BitmapImage CreateQr(string ticket) {
      using var generator = new QRCodeGenerator();
      using var data = generator.CreateQrCode("fast-items-personal:" + ticket, QRCodeGenerator.ECCLevel.M);
      using var qr = new PngByteQRCode(data);
      using var stream = new MemoryStream(qr.GetGraphic(6));
      var image = new BitmapImage();
      image.BeginInit();
      image.CacheOption = BitmapCacheOption.OnLoad;
      image.StreamSource = stream;
      image.EndInit();
      image.Freeze();
      return image;
    }

    /// <summary>Poll one challenge until approval, timeout or window close.</summary>
    private async Task PairAsync() {
      Page(Label("正在生成二维码…", "Creating QR code…"));
      client = new ItemPersonalClient();
      var ticket = await client.StartAsync();
      if (closed) return;
      Page(Label("用「亮灯找物」小程序扫码", "Scan in the 亮灯找物 mini program"));
      panel.Children.Add(new Image { Source = CreateQr(ticket), Width = 196, Height = 196 });
      var counter = Line("");
      counter.TextAlignment = TextAlignment.Center;
      var code = new TextBox { Text = ticket, IsReadOnly = true, HorizontalContentAlignment = HorizontalAlignment.Center };
      panel.Children.Add(code);
      ActionButton(Label("复制连接码", "Copy connection code"), () => {
        try {
          Clipboard.SetText(ticket);
          code.SelectAll();
        } catch (Exception) {
          code.Focus();
          code.SelectAll();
        }
      });
      while (!closed) {
        counter.Text = string.Format(Label("请在 {0} 秒内确认，本次连接码请勿转发", "Confirm within {0} s. Keep the code private."), client.Remaining);
        await Task.Delay(2000, lifetime.Token);
        if (closed) return;
        if (await client.PollAsync()) break;
      }
      if (!closed) await ReviewAsync();
    }

    /// <summary>Freeze both revisions and the exact desktop data presented for this round of review.</summary>
    private async Task ReviewAsync() {
      Page(Label("正在核对两个版本…", "Checking both versions…"));
      head = await client.ListAsync();
      if (closed) return;
      var result = await Task.Run(() => {
        var value = ItemInventory.ExportPersonal(out var stamp);
        return Tuple.Create(value, stamp);
      });
      if (closed) return;
      local = result.Item1;
      revision = result.Item2;
      Choose();
    }

    /// <summary>Display the account marker and both data sets before choosing or confirming a direction.</summary>
    private void Counts() {
      Line(Label("请核对小程序中的微信账号标识尾号  ", "Check the account suffix in the mini program  ") + client.Account);
      Line(string.Format(Label("本机　{0} 个储物盒 · {1} 条物品", "PC   {0} boxes · {1} items"),
        ((JArray)local["devices"]).Count, ((JArray)local["items"]).Count));
      Line(head == null ? Label("云端　暂无备份", "Cloud   No backup yet") :
        string.Format(Label("云端　{0} 个储物盒 · {1} 条物品　{2:yyyy-MM-dd HH:mm}", "Cloud   {0} boxes · {1} items   {2:yyyy-MM-dd HH:mm}"),
          head.Boxes, head.Items, head.Time));
    }

    /// <summary>Only present restore if there is an actual cloud version.</summary>
    private void Choose() {
      Page(Label("选择同步方向", "Choose a direction"));
      Counts();
      ActionButton(Label("电脑 → 云端", "PC → Cloud"), () => Confirm(true));
      if (head != null) ActionButton(Label("云端 → 电脑", "Cloud → PC"), () => Confirm(false));
      ActionButton(Label("刷新版本", "Refresh"), () => Run(ReviewAsync));
      ActionButton(Label("断开连接", "Disconnect"), StartPage);
    }

    /// <summary>Review replacement consequences on a separate screen with a safe way back.</summary>
    private void Confirm(bool upload) {
      Page(upload ? Label("电脑 → 云端", "PC → Cloud") : Label("云端 → 电脑", "Cloud → PC"));
      Counts();
      Line(upload
        ? Label("本机完整快照将成为云端最新版本。云端独有的记录不会合并。请在小程序中恢复最新备份后再编辑。",
          "The PC snapshot becomes the latest backup. Cloud-only changes will not be merged. Restore the latest backup in the mini program before editing.")
        : Label("将用云端最新备份替换本机个人库存。本机独有的物品和记录可能丢失，无法在此撤销。",
          "The latest backup will replace your PC inventory. Local-only items and movements can be lost. This cannot be undone here."));
      ActionButton(Label("返回", "Back"), Choose);
      ActionButton(upload ? Label("确认上传完整快照", "Upload entire snapshot") : Label("确认替换本机库存", "Replace PC inventory"),
        () => Run(() => TransferAsync(upload)), true);
    }

    /// <summary>Run exactly one confirmed transfer. Desktop import checks the same revision inside its transaction.</summary>
    private async Task TransferAsync(bool upload) {
      Page(upload ? Label("正在上传…", "Uploading…") : Label("正在校验备份…", "Validating backup…"));
      if (!client.Connected) throw new InvalidOperationException("EXPIRED");
      if (upload) {
        await Task.Run(() => client.PublishAsync(local, revision, head));
      } else {
        var data = await client.FetchAsync(head);
        if (closed) return;
        if (!client.Connected) throw new InvalidOperationException("EXPIRED");
        Page(Label("正在更新本机库存…", "Updating PC inventory…"));
        committing = true;
        try { await Task.Run(() => ItemInventory.ImportPersonal(data, revision, true)); }
        finally { committing = false; }
      }
      if (closed) return;
      Page(upload ? Label("已上传到云端", "Uploaded to cloud") : Label("本机库存已更新", "PC inventory updated"));
      if (upload) Line(Label("请在小程序中选择恢复最新备份。", "Restore the latest backup in the mini program."));
      ActionButton(Label("完成并断开", "Done and disconnect"), Close, true);
    }
  }
}
