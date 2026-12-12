using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class ConfigurationRuntimeBridge {
    /// <summary>Window-owned authority minted only by the captured native API command.</summary>
    internal sealed class NativeScopeEditorSession {
      private readonly ApiDeviceGrantLedger ledger;
      private readonly Action<Action> admit;
      private readonly Func<JObject> readCatalog;
      private readonly Func<Action<Action>, EmbeddedApiDeviceLease> openBrowser;
      private readonly object lifetime = new object();
      private bool closed;

      internal sealed class View {
        internal NativeScopeEditorSession Owner;
        internal ConfigurationScriptTrustSources.CopyInventory Inventory;
        internal Dictionary<string, string> Catalog;
        internal JArray Devices;
      }

      internal sealed class Save {
        internal readonly NativeScopeEditorSession Owner;
        internal readonly View View;
        internal readonly string Device;
        internal readonly long Revision;
        internal readonly IReadOnlyList<string> Scopes;
        internal readonly string Operation;
        internal readonly long Until;
        internal int Used;

        /// <summary>Freezes the selected device and API identifiers before a worker runs.</summary>
        internal Save(NativeScopeEditorSession owner, View view, string device, long revision, string[] scopes) {
          Owner = owner; View = view; Device = device; Revision = revision;
          Scopes = Array.AsReadOnly(scopes);
          Operation = Guid.NewGuid().ToString("D");
          Until = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 8;
        }
      }

      /// <summary>Retains the original native authority without handing a token to browser or Node.</summary>
      internal NativeScopeEditorSession(ApiDeviceGrantLedger ledger, Action<Action> admit, Func<JObject> readCatalog, Func<Action<Action>, EmbeddedApiDeviceLease> openBrowser) {
        this.ledger = ledger;
        this.admit = admit;
        this.readCatalog = readCatalog;
        this.openBrowser = openBrowser;
      }

      /// <summary>Ends the window lease and fences any commit that has not acquired it.</summary>
      internal void Close() {
        lock (lifetime) closed = true;
      }

      /// <summary>Runs short effects under both the original admission and the native window lifetime.</summary>
      private void Guard(Action effect) {
        admit(() => {
          lock (lifetime) {
            Require(!closed, "HOST_SESSION_EXPIRED");
            effect();
          }
        });
      }

      /// <summary>Issues the existing authenticated connection tools bootstrap under the same admission.</summary>
      internal EmbeddedApiDeviceLease OpenOtherTools() => openBrowser(Guard);

      /// <summary>Checks the same inventory instance on both sides of the read-only Runtime lookup.</summary>
      private Dictionary<string, string> Catalog(ConfigurationScriptTrustSources.CopyInventory inventory) {
        Guard(() => RequireApiDeviceInventory(inventory));
        var reply = readCatalog();
        var data = reply?["apis"] as JArray;
        Require(reply != null && reply.Count == 1 && data != null && data.Count <= 2048, "INVALID_TARGETS");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        Guard(() => {
          RequireApiDeviceInventory(inventory);
          var apiSourceIds = new HashSet<string>(inventory.Entries.OfType<JObject>()
            .Where(row => ((string)row["relativePath"] ?? "").StartsWith("api/", StringComparison.Ordinal)
              && Uuid((string)row["id"]))
            .Select(row => (string)row["id"]), StringComparer.Ordinal);
          var seen = new HashSet<string>(StringComparer.Ordinal);
          foreach (var token in data) {
            var row = token as JObject;
            Require(row != null && row.Count == 2, "INVALID_TARGETS");
            var id = Text(row, "id", 36);
            var label = Text(row, "label", 200);
            Require(Uuid(id) && seen.Add(id) && label.Length > 0 && !label.Any(char.IsControl), "INVALID_TARGETS");
            if (!apiSourceIds.Contains(id) || !inventory.EligibleIds.Contains(id)) continue;
            RequireResolvedIdentity(id);
            result.Add(id, label);
          }
        });
        return result;
      }

      /// <summary>Reads a detached display projection without holding Node locks across ledger storage.</summary>
      internal View Load() {
        ConfigurationScriptTrustSources.CopyInventory inventory = null;
        Guard(() => { inventory = copyInventory; RequireApiDeviceInventory(inventory); });
        var catalog = Catalog(inventory);
        Guard(() => RequireApiDeviceInventory(inventory));
        var value = ledger.Read(2, true);
        Guard(() => RequireApiDeviceInventory(inventory));
        return Project(inventory, catalog, value);
      }

      /// <summary>Copies only the fields used by the native editor.</summary>
      private View Project(ConfigurationScriptTrustSources.CopyInventory inventory, Dictionary<string, string> catalog, JObject value) {
        var views = new JArray();
        foreach (JObject row in (JArray)value["devices"]) {
          var projected = new JObject {
            ["id"] = row["id"].DeepClone(), ["name"] = row["name"].DeepClone(),
            ["revision"] = row["revision"].DeepClone(), ["apis"] = row["apis"].DeepClone(),
            ["paused"] = (bool?)row["paused"] == true
          };
          if (row["category"] != null) projected["category"] = row["category"].DeepClone();
          if (row["connectedAt"] != null) projected["connectedAt"] = row["connectedAt"].DeepClone();
          views.Add(projected);
        }
        return new View { Owner = this, Inventory = inventory, Catalog = catalog, Devices = views };
      }

      /// <summary>Captures one authorized native Save action with its exact immutable request.</summary>
      internal Save CaptureSave(View view, string device, long revision, IEnumerable<string> chosen) {
        var scopes = chosen.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Require(view != null && ReferenceEquals(view.Owner, this) && Uuid(device) && revision > 0 && scopes.Length <= 100 &&
          scopes.All(id => view.Catalog.ContainsKey(id)) &&
          view.Devices.OfType<JObject>().Any(row => (string)row["id"] == device && (long)row["revision"] == revision),
          "INVALID_TARGETS");
        return new Save(this, view, device, revision, scopes);
      }

      /// <summary>Consumes the captured Save once and verifies durable authority by readback.</summary>
      internal bool Apply(Save saved, out View readback) {
        Require(saved != null && ReferenceEquals(saved.Owner, this) && Interlocked.Exchange(ref saved.Used, 1) == 0,
          "NATIVE_ACTION_REQUIRED");
        var request = new JObject {
          ["action"] = "scopes", ["id"] = saved.Device,
          ["revision"] = saved.Revision.ToString(CultureInfo.InvariantCulture),
          ["apis"] = new JArray(saved.Scopes), ["operationId"] = saved.Operation, ["zeroScope"] = true
        };
        void Check() {
          Require(Stopwatch.GetTimestamp() < saved.Until, "HOST_SESSION_EXPIRED");
          RequireApiDeviceScopeSelection(request, saved.View.Inventory);
        }
        Guard(Check);
        var currentCatalog = Catalog(saved.View.Inventory);
        Require(currentCatalog.Count == saved.View.Catalog.Count &&
          currentCatalog.All(item => saved.View.Catalog.TryGetValue(item.Key, out var label) && label == item.Value),
          "INVALID_TARGETS");
        Guard(Check);
        var commitEntered = false;
        try {
          ledger.Change(request,
            summary => {
              Guard(Check);
              return (string)summary["action"] == "scopes" && (string)summary["id"] == saved.Device &&
                JToken.DeepEquals(summary["apis"], request["apis"]);
            }, (_, __) => { throw new InvalidDataException("Unexpected device secret."); },
            () => Guard(Check),
            commit => {
              try { Guard(() => { Check(); commitEntered = true; commit(); }); }
              catch when (!commitEntered) {
                // Revocation before entry leaves the ledger untouched and available to another window.
              }
            });
        } catch {
          // A commit can complete before an acknowledgement is observed. Never resend this request.
        }
        Guard(() => RequireApiDeviceInventory(saved.View.Inventory));
        var snapshot = ledger.ReadScopeSave(request, out var committed);
        Guard(() => RequireApiDeviceInventory(saved.View.Inventory));
        readback = Project(saved.View.Inventory, currentCatalog, snapshot);
        var device = readback.Devices.OfType<JObject>().SingleOrDefault(row => (string)row["id"] == saved.Device);
        return commitEntered && committed && device != null && (long)device["revision"] - 1 == saved.Revision &&
          new HashSet<string>(((JArray)device["apis"]).Values<string>(), StringComparer.Ordinal).SetEquals(saved.Scopes);
      }
    }
  }
}
