using System.Windows;
using fast.cmds;

namespace fast.tools {
  /// <summary>Opens the authenticated local inventory page from the native command catalog.</summary>
  [Tool(Name = "Item management", SearchAliases = new[] { "items" }, IsUseForTopWindow = false, AllowMultiple = true)]
  public class ItemInventoryWindow : Window {
    /// <summary>Start in the inventory editor.</summary>
    public ItemInventoryWindow() : this(false) { }

    /// <summary>Release the transient launcher before waiting for the web runtime.</summary>
    protected ItemInventoryWindow(bool picking) {
      Width = 1;
      Height = 1;
      ShowInTaskbar = false;
      ShowActivated = false;
      WindowStyle = WindowStyle.None;
      Opacity = 0;
      Loaded += (_, __) => {
        Close();
        ConfigurationRuntimeEffects.OpenItems(picking);
      };
    }
  }

  /// <summary>Open the active batch through the ordinary tool catalog.</summary>
  [Tool(Name = "Pick list", NameTranslations = nameof(ItemPickListWindow.Names),
    SearchAliases = new[] { "picks" }, IsUseForTopWindow = false, AllowMultiple = true)]
  public sealed class ItemPickListWindow : ItemInventoryWindow {
    internal static readonly System.Collections.Generic.Dictionary<string, string> Names =
      new System.Collections.Generic.Dictionary<string, string> {
        ["en"] = "Pick list", ["zh-CN"] = "取物清单", ["zh-TW"] = "取物清單", ["ja"] = "取り出しリスト",
        ["es"] = "Lista de recogida", ["de"] = "Entnahmeliste", ["fr"] = "Liste de prélèvement", ["ko"] = "출고 목록"
      };

    /// <summary>Show the current pick list without changing any quantities.</summary>
    public ItemPickListWindow() : base(true) { }
  }

  /// <summary>Opt-in personal sync has a separate native command, never a manager or mobile action.</summary>
  [Tool(Name = "Personal item sync", NameTranslations = nameof(ItemPersonalWindow.Names),
    SearchAliases = new[] { "物品同步", "亮灯找物同步", "item sync" }, IsUseForTopWindow = false)]
  public sealed partial class ItemPersonalWindow : Window {
    internal static readonly System.Collections.Generic.Dictionary<string, string> Names =
      new System.Collections.Generic.Dictionary<string, string> {
        ["en"] = "Personal item sync", ["zh-CN"] = "个人物品同步", ["zh-TW"] = "個人物品同步",
        ["ja"] = "個人の物品を同期", ["ko"] = "개인 물품 동기화", ["de"] = "Persönliche Artikel synchronisieren",
        ["fr"] = "Synchroniser mes articles", ["es"] = "Sincronizar artículos personales"
      };
  }
}
