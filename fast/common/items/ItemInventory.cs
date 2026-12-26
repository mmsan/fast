using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>One durable catalog shared by native search, physical receipts and authorized browser edits.</summary>
  internal static partial class ItemInventory {
    private const string Key = "items:inventory:v1";
    private const int Limit = 999999999;
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("FastGoTo.Inventory.v1");
    private static readonly object Gate = new object();
    private static readonly Dictionary<string, long> Lights = new Dictionary<string, long>();
    private static JObject current;
    private static byte[] version;
    private static volatile bool stopped;

    /// <summary>Load without blocking startup. A failed read never initializes a replacement catalog.</summary>
    internal static void Start() {
      try {
        lock (Gate) {
          Load();
          if (!stopped) DeviceHub.Start(Receive);
          if (stopped) DeviceHub.Stop();
        }
      } catch (Exception) {
        Log.log.Warn("Item inventory unavailable");
      }
    }

    /// <summary>Cancel polling on every application exit path, including update handoff.</summary>
    internal static void Stop() {
      stopped = true;
      DeviceHub.Stop();
    }

    /// <summary>Only opening the authorized manager requests discovery of unpaired devices.</summary>
    internal static void Discover() {
      Start();
      DeviceHub.Discover();
    }

    /// <summary>Use opaque IDs so a reused hardware code cannot redirect an older search result.</summary>
    private static string NewId() {
      return Guid.NewGuid().ToString("N");
    }

    /// <summary>Read the protected record with automatic date conversion disabled for user labels.</summary>
    private static void Load() {
      if (current != null) return;
      version = SqliteStore.ProtectedTransaction((db, tx) => SqliteStore.ReadProtectedBlob(db, tx, Key));
      if (version == null) {
        current = new JObject {
          ["revision"] = NewId(), ["devices"] = new JArray(), ["items"] = new JArray(),
          ["batch"] = new JArray(), ["batchNumber"] = 1, ["archives"] = new JArray(), ["icons"] = new JArray()
        };
      } else {
        var bytes = ProtectedData.Unprotect(version, Entropy, DataProtectionScope.CurrentUser);
        try {
          using var reader = new JsonTextReader(new StringReader(Encoding.UTF8.GetString(bytes))) {
            DateParseHandling = DateParseHandling.None, MaxDepth = 12
          };
          var data = JObject.Load(reader);
          if (reader.Read() || data["revision"]?.Type != JTokenType.String ||
              data["batchNumber"]?.Type != JTokenType.Integer ||
              new[] {"devices","items","batch","archives","icons"}.Any(k => !(data[k] is JArray)))
            throw new InvalidDataException();
          current = data;
        } finally { Array.Clear(bytes, 0, bytes.Length); }
      }
      ItemSearch.Publish(current);
    }

    /// <summary>Commit stock, its audit entry and the batch transition together, comparing the prior ciphertext.</summary>
    private static void Commit(JObject next) {
      next["revision"] = NewId();
      next["personalRevision"] = checked(((long?)next["personalRevision"] ?? 0) + 1);
      var bytes = Encoding.UTF8.GetBytes(next.ToString(Formatting.None));
      byte[] encrypted;
      try {
        if (bytes.Length > 6 * 1024 * 1024) throw new InvalidOperationException("LIMIT_EXCEEDED");
        encrypted = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
      } finally { Array.Clear(bytes, 0, bytes.Length); }
      try {
        SqliteStore.ProtectedTransaction((db, tx) => {
          var prior = SqliteStore.ReadProtectedBlob(db, tx, Key);
          if (prior == null ? version != null : version == null || !prior.SequenceEqual(version))
            throw new InvalidOperationException("STALE_REVISION");
          SqliteStore.WriteProtectedBlob(db, tx, Key, encrypted);
          return true;
        });
      } catch {
        current = null;
        Lights.Clear();
        ItemSearch.Publish(null);
        throw;
      }
      current = next;
      version = encrypted;
      ItemSearch.Publish(next);
    }

    /// <summary>Reject malformed values rather than coercing strings, decimals or null into stock.</summary>
    private static int Number(JObject request, string key, int minimum) {
      var value = request[key];
      if (value?.Type != JTokenType.Integer || !int.TryParse(value.ToString(), out var n) || n < minimum || n > Limit)
        throw new InvalidOperationException("INVALID_QUANTITY");
      return n;
    }

    /// <summary>Keep identifiers and display strings bounded and free of control characters.</summary>
    private static string Field(JObject request, string key, int max, bool optional = false) {
      if (optional && request[key] == null) return "";
      var value = request[key]?.Type == JTokenType.String ? ((string)request[key]).Trim() : null;
      if (value == null || value.Length > max || !optional && value.Length == 0 ||
          value.Any(c => char.IsControl(c) && !(key == "memo" && (c == '\n' || c == '\r' || c == '\t'))))
        throw new InvalidOperationException("INVALID_ITEM");
      return value;
    }

    /// <summary>Look up only stable opaque keys, never names or indexes from the browser.</summary>
    private static JObject Find(JObject data, string table, string id) {
      return data[table].Children<JObject>().FirstOrDefault(x => (string)x["id"] == id);
    }

    /// <summary>Copy the durable state before overlaying verified connection and lighting status.</summary>
    internal static JObject State() {
      lock (Gate) {
        Load();
        var data = (JObject)current.DeepClone();
        data.Remove("personalRevision");
        data.Remove("personalHistory");
        var devices = (JArray)data["devices"];
        var live = DeviceHub.Snapshot().ToDictionary(d => d.Id);
        foreach (var peer in live.Values) {
          var d = Find(data, "devices", peer.Id);
          if (d == null) {
            d = new JObject { ["id"] = peer.Id, ["name"] = peer.Name };
            devices.Add(d);
          }
          d["link"] = peer.Link;
          d["online"] = peer.Online;
          d["paired"] = peer.Paired;
        }
        foreach (var line in data["batch"]) {
          if ((string)line["status"] == "done") continue;
          var id = (string)line["id"];
          var device = (string)Find(data, "items", id)["device"];
          var online = live.TryGetValue(device, out var peer) && peer.Online;
          if (!online || !Lights.TryGetValue(id, out var epoch) || peer.Epoch != epoch) Lights.Remove(id);
          line["status"] = !online ? "offline" : Lights.ContainsKey(id) ? "on" : "ready";
        }
        return data;
      }
    }

    /// <summary>Record an identifier once even if a device repeats a notification after a lost receipt.</summary>
    private static void Receive(string device, string code) {
      lock (Gate) {
        if (stopped) throw new OperationCanceledException();
        Load();
        if (!DeviceProtocol.ValidCode(code)) throw new InvalidOperationException("INVALID_ITEM");
        if (Exists(current, device, code)) return;
        var next = (JObject)current.DeepClone();
        if (Find(next, "devices", device) == null) {
          var peer = DeviceHub.Snapshot().Single(d => d.Paired && d.Id == device);
          AddDevice(next, peer.Id, peer.Name, false);
        }
        AddItem(next, device, code);
        Commit(next);
      }
    }

    /// <summary>Resolve duplicate codes within a single physical or manual box.</summary>
    private static bool Exists(JObject data, string device, string code) {
      return data["items"].Any(x => (string)x["device"] == device && (string)x["code"] == code);
    }

    /// <summary>Save a local label, never persisting a connected flag.</summary>
    private static void AddDevice(JObject data, string id, string name, bool local) {
      var devices = (JArray)data["devices"];
      if (devices.Count >= 256) throw new InvalidOperationException("LIMIT_EXCEEDED");
      devices.Add(new JObject { ["id"] = id, ["name"] = name, ["online"] = false,
        ["link"] = local ? "local" : "", ["paired"] = true });
    }

    /// <summary>New labels are pending until the user names and counts them.</summary>
    private static void AddItem(JObject data, string device, string code) {
      if (Exists(data, device, code)) throw new InvalidOperationException("DUPLICATE_CODE");
      ((JArray)data["items"]).Insert(0, new JObject {
        ["id"] = NewId(), ["device"] = device, ["code"] = code, ["name"] = "", ["alias"] = "",
        ["memo"] = "", ["qty"] = 0, ["unit"] = "件", ["icon"] = ItemIcons.Default,
        ["color"] = ItemIcons.DefaultColor, ["log"] = new JArray(), ["pinyin"] = new JArray()
      });
    }

    /// <summary>Format a local timestamp for stock records and completed batches.</summary>
    private static string Stamp() {
      return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>Store both the signed movement and the new balance, including changes of unit.</summary>
    private static void Adjust(JObject data, JObject item, int quantity, string unit, string reason) {
      if (quantity < 0) throw new InvalidOperationException("INSUFFICIENT_STOCK");
      if (quantity > Limit) throw new InvalidOperationException("INVALID_QUANTITY");
      int old = (int)item["qty"], delta = quantity - old;
      var previousUnit = (string)item["unit"];
      if (delta == 0 && unit == previousUnit) return;
      if (delta != 0) RecordMovement(data, item, delta, unit, reason);
      bool changed = previousUnit != unit && reason != "首次入库";
      var balance = quantity + " " + unit;
      var log = (JArray)item["log"];
      log.Insert(0, new JObject {
        ["reason"] = reason, ["time"] = Stamp(), ["balance"] = balance,
        ["change"] = changed ? old + " " + previousUnit + " → " + balance : (delta > 0 ? "+" : "") + delta + " " + unit,
        ["type"] = changed ? "adjust" : delta > 0 ? "in" : "out"
      });
      item["qty"] = quantity;
      item["unit"] = unit;
    }

    /// <summary>Validate all editable fields before publishing a stocktake.</summary>
    private static void Save(JObject data, JObject item, JObject request) {
      var initial = (string)item["name"] == "";
      var icon = Field(request, "icon", 80, true);
      var color = Field(request, "color", 7, true);
      if (icon == "") icon = ItemIcons.Default;
      if (color == "") color = ItemIcons.DefaultColor;
      if (!ItemIcons.Valid(icon, color, data["icons"].Select(x => (string)x["id"])))
        throw new InvalidOperationException("INVALID_ICON");
      var name = Field(request, "name", 80);
      var alias = Field(request, "alias", 160, true);
      if ((string)item["name"] != name || (string)item["alias"] != alias || item["pinyin"] == null)
        item["pinyin"] = ItemSearch.BuildPinyin(name, alias);
      item["name"] = name;
      item["alias"] = alias;
      item["memo"] = Field(request, "memo", 500, true);
      item["icon"] = icon;
      item["color"] = color;
      Adjust(data, item, Number(request, "qty", initial ? 1 : 0), Field(request, "unit", 6), initial ? "首次入库" : "盘点");
    }

    /// <summary>Resolve the item again at execution time, independent of any general command executor.</summary>
    internal static JObject Pick(string id, string name, int? amount = null, string unit = null) {
      lock (Gate) {
        Load();
        var item = Find(current, "items", id);
        if ((string)item?["name"] != name || unit != null && (string)item["unit"] != unit)
          throw new InvalidOperationException("STALE_REVISION");
        var request = new JObject { ["revision"] = current["revision"], ["action"] = "take", ["id"] = id };
        if (amount.HasValue) request["amount"] = amount.Value;
        return Change(request);
      }
    }

    /// <summary>Only the inventory writer takes Gate. Hardware callbacks arrive on independent status polls.</summary>
    internal static JObject Change(JObject body) {
      lock (Gate) {
        Load();
        if (Field(body, "revision", 32) != (string)current["revision"]) throw new InvalidOperationException("STALE_REVISION");
        var action = Field(body, "action", 24);
        var data = (JObject)current.DeepClone();
        var batch = (JArray)data["batch"];
        if (action == "finish") {
          if (batch.Count == 0 || batch.Any(x => (string)x["status"] != "done"))
            throw new InvalidOperationException("ITEM_IN_BATCH");
          var number = (int)data["batchNumber"];
          ((JArray)data["archives"]).Insert(0, new JObject { ["id"] = number, ["time"] = Stamp(), ["entries"] = batch });
          data["batchNumber"] = checked(number + 1);
          data["batch"] = new JArray();
        } else if (action == "importIcon") {
          var icons = (JArray)data["icons"];
          var src = ItemIcons.Normalize(Field(body, "src", 137000));
          var found = icons.FirstOrDefault(x => (string)x["src"] == src);
          var key = found == null ? NewId() : (string)found["id"];
          if (found == null) {
            if (icons.Count >= 256) throw new InvalidOperationException("LIMIT_EXCEEDED");
            icons.Add(new JObject { ["id"] = key, ["src"] = src, ["name"] = Field(body, "name", 64) });
            Commit(data);
          }
          var result = State();
          result["importedIconId"] = key;
          return result;
        } else if (action == "addDevice") {
          AddDevice(data, NewId(), Field(body, "name", 64), true);
        } else if (action == "pair" || action == "store" || action == "add") {
          var device = Field(body, "device", 64);
          var peer = DeviceHub.Snapshot().FirstOrDefault(d => d.Id == device);
          var saved = Find(data, "devices", device);
          if (action == "pair") {
            if (saved != null || peer == null) throw new InvalidOperationException("DEVICE_UNAVAILABLE");
            AddDevice(data, device, Field(body, "name", 64), false);
            if (!DeviceHub.Pair(device)) throw new InvalidOperationException("DEVICE_UNCONFIRMED");
          } else {
            bool local = (string)saved?["link"] == "local";
            if (!local && peer?.Online != true) throw new InvalidOperationException("DEVICE_OFFLINE");
            if (action == "store") {
              if (local) throw new InvalidOperationException("DEVICE_OFFLINE");
              if (!DeviceHub.Send(device, "", "store")) throw new InvalidOperationException("DEVICE_UNCONFIRMED");
              return State();
            }
            if (saved == null) AddDevice(data, device, peer.Name, false);
            var code = Field(body, "code", 96);
            if (local ? !Regex.IsMatch(code, @"\A[A-Za-z0-9_.:/-]+\z") : !DeviceProtocol.ValidCode(code))
              throw new InvalidOperationException("INVALID_ITEM");
            AddItem(data, device, code);
          }
        } else {
          return ChangeItem(data, body, action);
        }
        Commit(data);
        return State();
      }
    }

    /// <summary>Separate stock effects from lamp effects. No pending command is replayed on reconnection.</summary>
    private static JObject ChangeItem(JObject data, JObject body, string action) {
      var id = Field(body, "id", 32);
      var item = Find(data, "items", id) ?? throw new InvalidOperationException("INVALID_ITEM");
      var device = (string)item["device"];
      var code = (string)item["code"];
      var peer = DeviceHub.Snapshot().FirstOrDefault(x => x.Id == device && x.Online);
      var local = (string)Find(data, "devices", device)?["link"] == "local";
      var line = Find(data, "batch", id);
      var done = (string)line?["status"] == "done";
      bool lit = peer != null && Lights.TryGetValue(id, out var epoch) && epoch == peer.Epoch;
      if (!lit) Lights.Remove(id);
      var stock = (int)item["qty"];
      var unit = (string)item["unit"];
      if (peer == null && !local && (action == "save" || action == "delete"))
        throw new InvalidOperationException("DEVICE_OFFLINE");
      if ((string)item["name"] == "" && action != "save" && action != "flash" && action != "delete")
        throw new InvalidOperationException("INVALID_ITEM");

      switch (action) {
        case "delete":
          if (line != null) throw new InvalidOperationException("ITEM_IN_BATCH");
          item.Remove();
          break;
        case "save":
          if (line != null && !done && (string)body["unit"] != unit)
            throw new InvalidOperationException("ITEM_IN_BATCH");
          Save(data, item, body);
          break;
        case "move":
          var delta = Number(body, "delta", -Limit);
          if (delta == 0) throw new InvalidOperationException("INVALID_QUANTITY");
          if (delta > 0 && !local && peer == null) throw new InvalidOperationException("DEVICE_OFFLINE");
          if (delta < 0 && line != null && !done) throw new InvalidOperationException("ITEM_IN_BATCH");
          Adjust(data, item, stock + delta, unit, delta > 0 ? "入库" : "出库");
          break;
        case "flash":
          if (peer == null) throw new InvalidOperationException("DEVICE_OFFLINE");
          if (!DeviceHub.Send(device, code, "flash")) throw new InvalidOperationException("DEVICE_UNCONFIRMED");
          return State();
        case "take":
          if (done) return State();
          var planned = body["amount"] == null ? (int?)null : Number(body, "amount", 1);
          if (stock <= 0 || planned > stock) throw new InvalidOperationException("INSUFFICIENT_STOCK");
          if (line == null) {
            ((JArray)data["batch"]).Add(new JObject { ["id"] = id, ["name"] = item["name"],
              ["amount"] = planned ?? 1, ["unit"] = unit, ["status"] = "ready", ["time"] = Stamp() });
            Commit(data);
          } else if (planned.HasValue && planned.Value != (int)line["amount"]) {
            line["amount"] = planned.Value;
            Commit(data);
          }
          if (lit || peer == null) return State();
          if (!DeviceHub.Send(device, code, "locate")) return Unconfirmed();
          Lights[id] = peer.Epoch;
          return State();
        case "confirm":
        case "remove":
          if (line == null || done) throw new InvalidOperationException("ITEM_IN_BATCH");
          if (action == "remove") line.Remove();
          else {
            if ((string)line["unit"] != unit) throw new InvalidOperationException("INVALID_ITEM");
            var amount = Number(body, "amount", 1);
            Adjust(data, item, stock - amount, unit, "确认取出");
            line["amount"] = amount;
            line["name"] = item["name"];
            line["time"] = Stamp();
            line["status"] = "done";
          }
          Commit(data);
          Lights.Remove(id);
          if (lit && !DeviceHub.Send(device, code, "stop")) return Unconfirmed();
          return State();
        default:
          throw new InvalidOperationException("UNKNOWN_ACTION");
      }
      Commit(data);
      return State();
    }

    /// <summary>A failed device acknowledgement cannot undo an already committed local change.</summary>
    private static JObject Unconfirmed() {
      var result = State();
      result["warning"] = "DEVICE_UNCONFIRMED";
      return result;
    }
  }
}
