using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Manual, whole-catalog interchange. Local authority, icons, active picks and archives never leave the Host.</summary>
  internal static partial class ItemInventory {
    private const int PersonalHistoryLimit = 200;
    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

    /// <summary>Capture this token before the user reviews a replacement. The cloud counter has no local authority.</summary>
    internal static string PersonalRevision() {
      lock (Gate) {
        Load();
        return (string)current["revision"];
      }
    }

    /// <summary>Hide transport fingerprints while mapping the same physical cabinet back on its paired Host.</summary>
    private static string CatalogId(JObject device) {
      var id = (string)device["id"];
      if ((string)device["link"] == "local") return id;
      using var sha = SHA256.Create();
      var key = sha.ComputeHash(Encoding.ASCII.GetBytes("FastGoTo.Inventory.ManualBox.v1/" + id));
      return BitConverter.ToString(key, 0, 16).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>Project only user-editable inventory data, using the protected catalog rather than live device state.</summary>
    internal static JObject ExportPersonal(out string desktopRevision) {
      lock (Gate) {
        Load();
        desktopRevision = (string)current["revision"];
        var devices = current["devices"].Children<JObject>().ToDictionary(d => (string)d["id"], CatalogId);
        RequirePersonal(devices.Values.Distinct().Count() == devices.Count);
        var boxes = new JArray(current["devices"].Select(d => new JObject {
          ["id"] = devices[(string)d["id"]], ["name"] = d["name"], ["link"] = "local"
        }));
        var items = new JArray();
        foreach (var item in current["items"]) {
          var icon = (string)item["icon"];
          items.Add(new JObject {
            ["id"] = item["id"], ["device"] = devices[(string)item["device"]], ["code"] = item["code"],
            ["name"] = item["name"], ["alias"] = item["alias"], ["memo"] = item["memo"], ["qty"] = item["qty"],
            ["unit"] = item["unit"], ["color"] = item["color"],
            ["icon"] = icon.StartsWith("custom:", StringComparison.Ordinal) ? ItemIcons.Default : icon
          });
        }
        return new JObject {
          ["revision"] = ((long?)current["personalRevision"] ?? 0).ToString(CultureInfo.InvariantCulture),
          ["devices"] = boxes, ["items"] = items, ["history"] = PersonalHistory(current).DeepClone()
        };
      }
    }

    /// <summary>Store the latest movements independently from detailed local logs, including rows for deleted items.</summary>
    private static void RecordMovement(JObject data, JObject item, int delta, string unit, string reason) {
      var history = PersonalHistory(data);
      if (data["personalHistory"] == null) data["personalHistory"] = history;
      history.Insert(0, new JObject {
        ["id"] = item["id"], ["name"] = item["name"], ["unit"] = unit, ["delta"] = delta,
        ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["reason"] = reason
      });
      if (history.Count > PersonalHistoryLimit) history.RemoveAt(PersonalHistoryLimit);
    }

    /// <summary>Read earlier desktop logs once, including the old and new balances of a unit change.</summary>
    private static JArray PersonalHistory(JObject data) {
      if (data["personalHistory"] is JArray saved) return saved;
      var rows = new List<JObject>();
      foreach (var item in data["items"]) {
        int retained = 0;
        foreach (var log in item["log"]) {
          var balance = ((string)log["balance"]).Split(new[] { ' ' }, 2);
          var change = ((string)log["change"]).Split(' ')[0];
          int delta = int.Parse(change, CultureInfo.InvariantCulture);
          if ((string)log["type"] == "adjust") delta = int.Parse(balance[0], CultureInfo.InvariantCulture) - delta;
          if (delta == 0) continue;
          var time = DateTimeOffset.ParseExact((string)log["time"], "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal);
          rows.Add(new JObject {
            ["id"] = item["id"], ["name"] = item["name"], ["unit"] = balance[1], ["delta"] = delta,
            ["time"] = time.ToUnixTimeMilliseconds(), ["reason"] = log["reason"]
          });
          if (++retained == PersonalHistoryLimit) break;
        }
      }
      return new JArray(rows.OrderByDescending(row => (long)row["time"]).Take(PersonalHistoryLimit));
    }

    /// <summary>Fail closed on an ambiguous field, extra metadata, duplicate identifier or unsupported format.</summary>
    private static void RequirePersonal(bool valid) {
      if (!valid) throw new InvalidOperationException("INVALID_ITEM");
    }

    /// <summary>Only explicitly enumerated fields can be part of a personal backup record.</summary>
    private static JObject PersonalRecord(JToken token, params string[] fields) {
      var row = token as JObject;
      RequirePersonal(row != null && row.Count == fields.Length && fields.All(key => row[key] != null));
      return row;
    }

    /// <summary>Do not silently trim, reinterpret or accept malformed transferred text.</summary>
    private static string PersonalText(JObject row, string key, int max, bool empty = false) {
      var value = Field(row, key, max, empty);
      RequirePersonal(row[key].Type == JTokenType.String && value == (string)row[key]);
      StrictUtf8.GetByteCount(value);
      return value;
    }

    /// <summary>Only a mobile sequence number or opaque desktop ID can be used as a catalog key.</summary>
    private static string PersonalId(JObject row, string field, long revision, bool box = false) {
      var id = PersonalText(row, field, 32);
      if (Regex.IsMatch(id, @"\A[a-f0-9]{32}\z")) return id;
      RequirePersonal(id[0] == (box ? 'd' : 'i') && Regex.IsMatch(id, @"\A[di][1-9][0-9]{0,15}\z") &&
        long.Parse(id.Substring(1), CultureInfo.InvariantCulture) <= revision);
      return id;
    }

    /// <summary>Validate history without requiring deleted items to reappear in the catalog.</summary>
    private static JArray ReadMovements(JArray rows, long revision) {
      RequirePersonal(rows.Count <= PersonalHistoryLimit);
      var result = new JArray();
      foreach (var token in rows) {
        var row = PersonalRecord(token, "id", "name", "unit", "delta", "time", "reason");
        var delta = Number(row, "delta", -Limit);
        var reason = PersonalText(row, "reason", 8);
        RequirePersonal(delta != 0 && (reason == "盘点" ||
          (delta > 0 ? reason == "首次入库" || reason == "入库" : reason == "出库" || reason == "确认取出")));
        long time = 0;
        RequirePersonal(row["time"].Type == JTokenType.Integer && long.TryParse(row["time"].ToString(), out time) &&
          time > 0 && time <= 253402300799999L);
        result.Add(new JObject {
          ["id"] = PersonalId(row, "id", revision), ["name"] = PersonalText(row, "name", 80),
          ["unit"] = PersonalText(row, "unit", 6), ["delta"] = delta, ["time"] = time, ["reason"] = reason
        });
      }
      return result;
    }

    /// <summary>Recreate per-item display rows, retaining the full local tail when the imported history overlaps it.</summary>
    private static JArray PersonalLog(JObject item, JObject old, JToken[] incoming, JToken[] previous) {
      int balance = (int)item["qty"];
      var result = new JArray();
      for (int i = 0; i < incoming.Length; i++) {
        if (old != null && balance == (int)old["qty"] && previous.Length >= incoming.Length - i &&
            incoming.Skip(i).Zip(previous, JToken.DeepEquals).All(equal => equal)) {
          foreach (var prior in old["log"]) result.Add(prior);
          return result;
        }
        var entry = incoming[i];
        int delta = (int)entry["delta"];
        var unit = (string)entry["unit"];
        var stamp = DateTimeOffset.FromUnixTimeMilliseconds((long)entry["time"]).ToLocalTime();
        result.Add(new JObject {
          ["reason"] = entry["reason"], ["time"] = stamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
          ["change"] = (delta > 0 ? "+" : "") + delta + " " + unit, ["balance"] = balance + " " + unit,
          ["type"] = delta > 0 ? "in" : "out"
        });
        balance -= delta;
        RequirePersonal(balance >= 0 && balance <= Limit);
      }
      if (incoming.Length == 0 && old != null && balance == (int)old["qty"]) return (JArray)old["log"].DeepClone();
      return result;
    }

    /// <summary>Replace a confirmed snapshot atomically. Only original physical item bindings may address local devices.</summary>
    internal static string ImportPersonal(JObject inventory, string expectedDesktopRevision, bool confirmed) {
      if (!confirmed) throw new InvalidOperationException("CONFIRM_REQUIRED");
      JObject snapshot;
      lock (Gate) {
        Load();
        if (stopped || expectedDesktopRevision != (string)current["revision"])
          throw new InvalidOperationException("STALE_REVISION");
        if (current["batch"].HasValues || Lights.Count != 0) throw new InvalidOperationException("ITEM_IN_BATCH");
        snapshot = current;
      }
      // Building a Chinese search index can involve Core RPCs. Keep the inventory usable during validation.
      var next = PreparePersonal(inventory, snapshot);
      lock (Gate) {
        if (stopped || current != snapshot || expectedDesktopRevision != (string)current["revision"])
          throw new InvalidOperationException("STALE_REVISION");
        if (current["batch"].HasValues || Lights.Count != 0) throw new InvalidOperationException("ITEM_IN_BATCH");
        Commit(next);
        return (string)current["revision"];
      }
    }

    /// <summary>Build a detached replacement from the frozen desktop state and bounded transfer DTO.</summary>
    private static JObject PreparePersonal(JObject inventory, JObject snapshot) {
      PersonalRecord(inventory, "revision", "devices", "items", "history");
      RequirePersonal(inventory["devices"] is JArray && inventory["items"] is JArray && inventory["history"] is JArray &&
        StrictUtf8.GetByteCount(inventory.ToString(Formatting.None)) <= 6 * 1024 * 1024);
      var generation = PersonalText(inventory, "revision", 16);
      RequirePersonal(Regex.IsMatch(generation, @"\A(0|[1-9][0-9]{0,15})\z"));
      var revision = long.Parse(generation, CultureInfo.InvariantCulture);
      RequirePersonal(revision < 9007199254740990L);

      var next = (JObject)snapshot.DeepClone();
      next["personalRevision"] = Math.Max(revision, (long?)snapshot["personalRevision"] ?? 0);
      var history = ReadMovements((JArray)inventory["history"], revision);
      next["personalHistory"] = history;
      var previous = PersonalHistory(snapshot).ToLookup(row => (string)row["id"]);
      var incoming = history.ToLookup(row => (string)row["id"]);
      var originals = snapshot["items"].Children<JObject>().ToDictionary(item => (string)item["id"]);
      var bindings = snapshot["devices"].Children<JObject>().Where(d => (string)d["link"] != "local")
        .ToDictionary(CatalogId, d => (string)d["id"]);
      var physical = new HashSet<string>(bindings.Values);
      var devices = new Dictionary<string, string>();
      next["devices"] = new JArray();
      foreach (var token in inventory["devices"]) {
        var box = PersonalRecord(token, "id", "name", "link");
        var id = PersonalId(box, "id", revision, true);
        RequirePersonal(PersonalText(box, "link", 5) == "local" && !devices.ContainsKey(id));
        bool bound = bindings.TryGetValue(id, out var hardware);
        devices.Add(id, hardware ?? id);
        AddDevice(next, hardware ?? id, PersonalText(box, "name", 64), !bound);
      }
      if (bindings.Keys.Any(id => !devices.ContainsKey(id))) throw new InvalidOperationException("DEVICE_BINDING_CONFLICT");

      var items = new JArray();
      long indexBytes = 0;
      var codes = new HashSet<string>();
      var ids = new HashSet<string>();
      var custom = new HashSet<string>(snapshot["icons"].Select(icon => (string)icon["id"]));
      foreach (var token in inventory["items"]) {
        var row = PersonalRecord(token, "id", "device", "code", "name", "alias", "memo", "qty", "unit", "icon", "color");
        var id = PersonalId(row, "id", revision);
        var box = PersonalId(row, "device", revision, true);
        var code = PersonalText(row, "code", 96);
        RequirePersonal(ids.Add(id) && devices.ContainsKey(box) && Regex.IsMatch(code, @"\A[a-zA-Z0-9_.:/-]+\z") &&
          codes.Add(box + ":" + code));
        var device = devices[box];
        originals.TryGetValue(id, out var old);
        bool match = old != null && (string)old["device"] == device && (string)old["code"] == code;
        if (!match && (physical.Contains(device) || old != null && physical.Contains((string)old["device"])))
          throw new InvalidOperationException("DEVICE_BINDING_CONFLICT");
        var name = PersonalText(row, "name", 80, true);
        var alias = PersonalText(row, "alias", 160, true);
        var memo = PersonalText(row, "memo", 500, true);
        var unit = PersonalText(row, "unit", 6);
        var qty = Number(row, "qty", 0);
        RequirePersonal(name.Length > 0 || alias == "" && memo == "" && qty == 0);
        var icon = PersonalText(row, "icon", 80);
        var color = PersonalText(row, "color", 7);
        RequirePersonal(ItemIcons.Valid(icon, color, Array.Empty<string>()));
        if (match && icon == ItemIcons.Default && ((string)old["icon"]).StartsWith("custom:", StringComparison.Ordinal) &&
            ItemIcons.Valid((string)old["icon"], color, custom)) icon = (string)old["icon"];
        var item = new JObject {
          ["id"] = id, ["device"] = device, ["code"] = code, ["name"] = name, ["alias"] = alias,
          ["memo"] = memo, ["unit"] = unit, ["qty"] = qty, ["icon"] = icon, ["color"] = color,
          ["pinyin"] = ItemSearch.BuildPinyin(name, alias)
        };
        indexBytes += StrictUtf8.GetByteCount(item["pinyin"].ToString(Formatting.None));
        if (indexBytes > 6 * 1024 * 1024) throw new InvalidOperationException("LIMIT_EXCEEDED");
        item["log"] = PersonalLog(item, match ? old : null, incoming[id].ToArray(), previous[id].ToArray());
        items.Add(item);
      }
      if (originals.Any(pair => physical.Contains((string)pair.Value["device"]) && !ids.Contains(pair.Key)))
        throw new InvalidOperationException("DEVICE_BINDING_CONFLICT");
      next["items"] = items;
      return next;
    }
  }
}
