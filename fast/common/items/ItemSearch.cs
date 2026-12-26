using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Publish named items into the default catalog and retain execution authority in the native binding.</summary>
  internal static class ItemSearch {
    private static readonly object PublishGate = new object();
    private static long revision;
    private static Dictionary<string, CmdBean> commands = new Dictionary<string, CmdBean>();

    internal sealed class Entry {
      internal string Id, Name, Detail, Code, Alias, Icon, Color, Src;
      internal int Stock;
      internal string Unit;
      private ImageSource image;

      /// <summary>Decode only visible results and share frozen images across successive filters.</summary>
      internal ImageSource Image {
        get {
          if (image == null) {
            try { image = ItemIcons.Render(Icon ?? ItemIcons.Default, Color ?? ItemIcons.DefaultColor, Src); }
            catch (Exception) { image = ItemIcons.Render(ItemIcons.Default, ItemIcons.DefaultColor, null); }
          }
          return image;
        }
      }

      /// <summary>Read a single trailing whole number. Digits within a model name or code stay literal.</summary>
      internal int? Quantity(string input) {
        var text = input.Trim();
        if (text.Equals(Name, StringComparison.OrdinalIgnoreCase) || text.Equals(Code, StringComparison.OrdinalIgnoreCase))
          return null;
        var match = Regex.Match(text, @"\s+([+-]?\d[\d.,]*)$");
        if (!match.Success) return null;
        var prefix = text.Substring(0, match.Index);
        if (!prefix.Equals(Name, StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(prefix, @"\s+[+-]?\d[\d.,]*$"))
          return 0;
        return int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.None,
          System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
      }

      /// <summary>Keep the stock and requested amount visible without posting a stock movement.</summary>
      internal string Hint(int? amount) {
        if (Stock == 0) return I18n.T("Out of stock · F2 details");
        if (amount.HasValue && (amount < 1 || amount > Stock))
          return string.Format(I18n.T("Enter 1–{0} {1} · F2 details"), Stock, Unit);
        if (amount.HasValue) return string.Format(I18n.T("Take {0} {1} · {2} in stock · F2 details"), amount, Unit, Stock);
        return string.Format(I18n.T("{0} {1} in stock · Space + quantity · F2 details"), Stock, Unit);
      }

      /// <summary>Only a native selection may ask for the exact saved item, never a label from Core.</summary>
      internal void Execute(int? amount) {
        try {
          var state = ItemInventory.Pick(Id, Name, amount, Unit);
          var line = state["batch"].First(x => (string)x["id"] == Id);
          if (state["warning"] != null || (string)line["status"] == "done")
            ConfigurationRuntimeEffects.OpenItems(true);
        } catch (Exception) {
          F.RunUIAsync(() => Log.Error(I18n.T("Check the item and stock in item management."), isShow: true));
        }
      }
    }

    /// <summary>Queue immutable committed data outside database, device, and browser-session locks.</summary>
    internal static void Publish(JObject state) {
      var version = System.Threading.Interlocked.Increment(ref revision);
      System.Threading.Tasks.Task.Run(() => {
        lock (PublishGate) {
          if (version != System.Threading.Interlocked.Read(ref revision)) return;
          try { Reconcile(state); }
          catch (Exception) { Log.log.Warn("Could not update the item search catalog"); }
        }
      });
    }

    /// <summary>Only new, renamed or deleted items change search membership. Counts and icons stay local.</summary>
    private static void Reconcile(JObject state) {
      var next = new Dictionary<string, CmdBean>();
      var added = new List<CmdBean>();
      if (state != null) {
        var boxes = state["devices"].ToDictionary(x => (string)x["id"], x => (string)x["name"]);
        var icons = state["icons"].ToDictionary(x => "custom:" + (string)x["id"], x => (string)x["src"]);
        foreach (var item in state["items"]) {
          var name = (string)item["name"];
          if (string.IsNullOrEmpty(name)) continue;
          var id = (string)item["id"];
          var alias = (string)item["alias"];
          var code = (string)item["code"];
          var icon = (string)item["icon"];
          var color = (string)item["color"];
          var stock = (int)item["qty"];
          var unit = (string)item["unit"];
          boxes.TryGetValue((string)item["device"], out var box);
          var detail = box + " · " + code + " · " + stock + " " + unit;
          commands.TryGetValue(id, out var cmd);
          var old = cmd?.InventoryEntry;
          var same = old != null && !cmd.isInvalid && old.Name == name && old.Alias == alias && old.Code == code;
          if (same && old.Detail == detail && old.Icon == icon && old.Color == color) {
            next.Add(id, cmd);
            continue;
          }
          icons.TryGetValue(icon, out var src);
          var entry = new Entry { Id = id, Name = name, Code = code, Alias = alias, Detail = detail,
            Stock = stock, Unit = unit, Icon = icon, Src = src, Color = color };
          if (same) cmd.InventoryEntry = entry;
          else {
            var labels = new[] { name, code, code.Replace(".", "") }
              .Concat(Regex.Split(alias, @"[,，、;；\s]+")).Where(t => t.Length != 0);
            var indexes = labels.Concat(item["pinyin"].Values<string>()).Distinct(StringComparer.OrdinalIgnoreCase)
              .Take(4096).ToArray();
            cmd = CmdBean.ForInventory(entry, indexes);
            added.Add(cmd);
          }
          next.Add(id, cmd);
        }
      }
      var removed = commands.Where(pair => !next.TryGetValue(pair.Key, out var cmd) || cmd != pair.Value)
        .Select(pair => pair.Value).ToArray();
      if (added.Count == 0 && removed.Length == 0) return;
      for (var i = 0; i < added.Count; i += 64) CmdBean.SealModels(added.Skip(i).Take(64).ToArray());
      Search.Default().ReplaceContentBatch(removed, added, () => commands = next);
    }

    /// <summary>Build the shared list once on rename, preserving Core's segmented and mixed-form variants.</summary>
    internal static JArray BuildPinyin(string name, string alias) {
      var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      var labels = new[] { name }.Concat(Regex.Split(alias, @"[,，、;；\s]+")).Distinct();
      foreach (var label in labels) {
        var compact = Regex.Replace(label, @"[^a-zA-Z0-9\u4e00-\u9fff]", "");
        if (!Regex.IsMatch(compact, @"[\u4e00-\u9fff]")) continue;
        // Keep model numbers literal. The command index treats leading digits as syntax.
        var full = new System.Text.StringBuilder();
        var initials = new System.Text.StringBuilder();
        foreach (Match part in Regex.Matches(compact, @"[A-Za-z0-9]+|[\u4e00-\u9fff]+")) {
          if (part.Value[0] < '\u4e00') {
            full.Append(part.Value);
            initials.Append(part.Value);
            continue;
          }
          terms.UnionWith(PinyinConvert.GetIndexes(part.Value, true, false, "zh-CN"));
          var readings = PinyinConvert.GetPinyin(part.Value, PinyinType.Full);
          var abbreviations = PinyinConvert.GetPinyin(part.Value, PinyinType.Abbr);
          terms.UnionWith(readings);
          terms.UnionWith(abbreviations);
          full.Append(readings.FirstOrDefault());
          initials.Append(abbreviations.FirstOrDefault());
        }
        terms.Add(full.ToString());
        terms.Add(initials.ToString());
      }
      var values = terms.Where(x => !string.IsNullOrWhiteSpace(x) && Regex.IsMatch(x, @"\A[a-zA-Z0-9]+\z"))
        .Select(x => x.ToLowerInvariant()).OrderBy(x => x, StringComparer.Ordinal).ToArray();
      if (values.Length + Regex.Split(alias, @"[,，、;；\s]+").Length + 3 > 4096 || values.Sum(x => x.Length) > 128 * 1024) throw new InvalidOperationException("LIMIT_EXCEEDED");
      return new JArray(values);
    }
  }
}
