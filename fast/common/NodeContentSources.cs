using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Session-local content metadata. Targets remain Host bindings and never become executors.</summary>
  internal static partial class NodeContentSources {
    private static readonly object Gate = new object();
    private static long actionSequence;
    private static readonly Dictionary<string, Source> Sources = new Dictionary<string, Source>(StringComparer.Ordinal);
    private sealed class Source {
      internal string ScriptId, SourceId, Session, Generation;
      internal bool Hexo, Withdrawn;
      internal JArray Snapshot;
      internal long Version;
      internal int Bytes;
      internal Dictionary<string, Binding> Items = new Dictionary<string, Binding>(StringComparer.Ordinal);
    }
    internal sealed class Binding {
      internal string Id, Target, ScriptId;
      internal volatile string IconGlyph;
      internal JObject Metadata;
      internal CmdBean Command;
      internal string Key;
    }
    private static void Check(bool value) { if (!value) throw new InvalidDataException("CONTENT_ITEMS_INVALID"); }
    // Display metadata only. All values reuse the existing Host font; never load a resource.
    private static string ContentIcon(JToken value) {
      if (value?.Type != JTokenType.String) return IconFont.js;
      switch ((string)value) {
        case "markdown": return IconFont.markdown;
        case "text": return IconFont.text;
        case "file": return IconFont.file;
        case "directory": return IconFont.directory;
        case "link": return IconFont.link;
        case "code": return IconFont.code;
        case "python": return IconFont.python;
        case "image": return IconFont.image;
        case "video": return IconFont.video;
        case "audioFile": return IconFont.audioFile;
        case "zip": return IconFont.zip;
        case "word": return IconFont.word;
        case "excel": return IconFont.excel;
        case "ppt": return IconFont.ppt;
        default: return IconFont.js;
      }
    }
    private static bool SameContent(JObject left, JObject right) {
      if(JToken.DeepEquals(left,right))return true;
      return JToken.DeepEquals(new JObject(left.Properties().Where(p=>p.Name!="icon").Select(p=>new JProperty(p.Name,p.Value.DeepClone()))),
        new JObject(right.Properties().Where(p=>p.Name!="icon").Select(p=>new JProperty(p.Name,p.Value.DeepClone()))));
    }
    private static Action PreparePresentation(Source source,Dictionary<string,JObject> incoming) {
      var updates=incoming.Select(pair=>new {Binding=source.Items[pair.Key],Metadata=pair.Value,Glyph=ContentIcon(pair.Value["icon"])}).ToArray();
      return ()=>{foreach(var update in updates){update.Binding.Metadata=update.Metadata;update.Binding.IconGlyph=update.Glyph;}};
    }
    private static string Text(JObject value, string key, int limit) {
      var token = value[key]; Check(token?.Type == JTokenType.String);
      var text = (string)token; Check(!string.IsNullOrWhiteSpace(text) && text.Length <= limit && text.IndexOf('\0') < 0); return text;
    }
    private static string[] Strings(JToken token, int count, int length, bool optional = false) {
      if (optional && token == null) return Array.Empty<string>();
      var array = token as JArray; Check(array != null && array.Count <= count);
      Check(array.All(v => v.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string)v) && ((string)v).Length <= length && ((string)v).IndexOf('\0') < 0));
      var values = array.Select(v => (string)v).ToArray(); Check(values.Distinct(StringComparer.Ordinal).Count() == values.Length); return values;
    }
    internal static JObject Replace(JObject body, bool hexo, Func<Func<JObject>, JObject> commitGuard = null, System.Threading.CancellationToken cancellation = default(System.Threading.CancellationToken), PendingContent diagnosticRegistration = null) {
      cancellation.ThrowIfCancellationRequested();
      var script = Text(body, "scriptId", 36); Check(ConfigurationRuntimeBridge.Uuid(script));
      var sourceId = Text(body, "sourceId", 128); var key = script + "\n" + sourceId;
      Check(body["version"]?.Type == JTokenType.Integer);
      var version = (long)body["version"]; Check(version > 0 && version <= 9007199254740991L);
      var items = body["items"] as JArray; Check(items != null && items.Count <= 10000);
      Check(body["withdrawn"] == null || body["withdrawn"].Type == JTokenType.Boolean);
      var withdrawn = (bool?)body["withdrawn"] == true; Check(!withdrawn || items.Count == 0);
      var incoming = new Dictionary<string, JObject>(StringComparer.Ordinal);
      foreach (var value in items) {
        var item = value as JObject; Check(item != null);
        Check(item.Properties().All(p => new[] { "id", "name", "keywords", "target", "actions", "icon" }.Contains(p.Name)));
        var id = Text(item, "id", 256); Text(item, "name", 512); Text(item, "target", 32767);
        Strings(item["keywords"], 32, 256, true);
        var actions = Strings(item["actions"], 2, 4); Check(actions.Contains("open") && actions.All(a => a == "open" || a == "edit"));
        Check(!incoming.ContainsKey(id)); incoming.Add(id, (JObject)item.DeepClone());
      }
      var bytes = System.Text.Encoding.UTF8.GetByteCount(items.ToString(Formatting.None));
      using (AcquireBuild(cancellation)) {
        lock (Gate) Check(!HexoRollbackBlocked || !IsHexoProvider(script));
        Source old;
        lock (Gate) {
        Sources.TryGetValue(key, out old);
        Check(old == null || old.Session == (string)body["session"] && old.Generation == (string)body["generation"] && version >= old.Version);
        if (old != null && version == old.Version) {
          Check(old.Withdrawn == withdrawn && JToken.DeepEquals(old.Snapshot, items));
          return new JObject { ["version"] = version, ["count"] = old.Items.Count };
        }
        // Retain withdrawn version tombstones separately from active-source capacity.
        // Never evict a tombstone and accidentally re-admit an older in-flight registration.
        Check(old != null || Sources.Count < 4096);
        Check(Sources.Values.Count(value => !value.Withdrawn) - (old != null && !old.Withdrawn ? 1 : 0) + (withdrawn ? 0 : 1) <= 128);

        Check(Sources.Values.Sum(s => s.Items.Count) - (old?.Items.Count ?? 0) + items.Count <= 20000);
        Check(Sources.Values.Sum(s => s.Bytes) - (old?.Bytes ?? 0) + bytes <= 16 * 1024 * 1024);
        }
        var next = new Source { ScriptId = script, SourceId = sourceId, Session = (string)body["session"], Generation = (string)body["generation"], Version = version, Bytes = bytes, Hexo = hexo && !withdrawn, Withdrawn = withdrawn, Snapshot = (JArray)items.DeepClone() };
        if (old != null && old.Withdrawn == next.Withdrawn && old.Hexo == next.Hexo && old.Items.Count==incoming.Count &&
          incoming.All(pair=>old.Items.TryGetValue(pair.Key,out var prior)&&SameContent(prior.Metadata,pair.Value)) && Search.Default().CanRetainContentCatalog) {
          // A newer receipt for identical metadata retains the exact bindings and ranking state.
          // Publication still runs through the caller's fresh authenticated admission guard.
          next.Items = old.Items;
          var present=PreparePresentation(next,incoming);
          Func<JObject> acknowledge = () => {
            cancellation.ThrowIfCancellationRequested();
            lock (Gate) {
              Sources.TryGetValue(key, out var current); Check(ReferenceEquals(current, old));
              present(); Sources[key] = next;
              TraceRegistry(withdrawn?"withdraw":"publish-retained",version,next.Items.Count,old?.Items.Count??0);
              return new JObject { ["version"] = version, ["count"] = next.Items.Count };
            }
          };
          return commitGuard == null ? acknowledge() : commitGuard(acknowledge);
        }
        return Search.Default().PrepareContentRegistration(() => {
          var added = new List<CmdBean>();
          foreach (var pair in incoming) {
            if (old != null && old.Items.TryGetValue(pair.Key, out var previous) && SameContent(previous.Metadata, pair.Value)) {
              next.Items.Add(pair.Key, previous); continue;
            }
            var binding = new Binding { Id = pair.Key, Key = key, ScriptId = script, Target = (string)pair.Value["target"], Metadata = pair.Value, IconGlyph=ContentIcon(pair.Value["icon"]) };
            // No FilePath/Executor: generic JS selection/configuration paths cannot execute a provider file or target.
            var command = new CmdBean { WhatEnum = CmdWhatEnum.Js, IcoString = ContentIcon(pair.Value["icon"]), IsContentItem = true, ContentBinding = binding };
            command.InitializeContentSearchName((string)pair.Value["name"], Strings(pair.Value["keywords"], 32, 256, true));
            binding.Command = command;
            if (((JArray)pair.Value["actions"]).Any(a => (string)a == "edit")) command.EditEven += (_, __) => Dispatch(binding, "edit");
            next.Items.Add(pair.Key, binding); added.Add(command);
          }
          var presentation=PreparePresentation(next,incoming);
          // Fail before withdrawing the old snapshot if Core cannot accept new metadata.
          Search.Default().SealContentModels(added, cancellation);
          var removed = old == null ? Array.Empty<CmdBean>() : old.Items.Values
            .Where(entry => !next.Items.TryGetValue(entry.Id, out var retained) || !ReferenceEquals(entry, retained))
            .Select(entry => entry.Command).ToArray();
          TaskThread.WaitForInitialInputCatalog(cancellation);
          for (var attempt = 0; attempt < 3; attempt++) {
            cancellation.ThrowIfCancellationRequested();
            var retiredCommands = hexo ? removed.Concat(fast.loader.Notes.LegacyContentSnapshot()).Distinct().ToArray() : removed;
            using (var candidate = Search.Default().PrepareContentBatch(retiredCommands, added, cancellation)) {
              if (candidate == null) continue;
              Func<JObject> publish = () => {
                cancellation.ThrowIfCancellationRequested();
                lock (Gate) {
                  Sources.TryGetValue(key, out var current);
                  Check(ReferenceEquals(current, old));
                  Check(Sources.Values.Sum(value => value.Items.Count) - (old?.Items.Count ?? 0) + items.Count <= 20000);
                  Check(Sources.Values.Sum(value => value.Bytes) - (old?.Bytes ?? 0) + bytes <= 16 * 1024 * 1024);
                  if (!Search.Default().PublishContentBatch(candidate, () => {
                    presentation();
                    Sources[key] = next;
                    TraceRegistry(withdrawn?"withdraw":"publish",version,next.Items.Count,old?.Items.Count??0);
                    if (hexo || old?.Hexo == true) fast.loader.Notes.SetContentSourceActive(next.Hexo);
                  })) return null;
                  if(diagnosticRegistration!=null)diagnosticRegistration.DiagnosticRebuilt=true;
                  return new JObject { ["version"] = version, ["count"] = next.Items.Count };
                }
              };
              var receipt = commitGuard == null ? publish() : commitGuard(publish);
              if (receipt != null) return receipt;
            }
          }
          throw new CatalogChangedException();
        }, cancellation);
      }
    }
    internal static void Reset() {
      CancelPending(null);
      lock (Gate) {
        foreach (var binding in Sources.Values.SelectMany(s => s.Items.Values)) binding.Command.isInvalid = true;
        var hadHexo = Sources.Values.Any(s => s.Hexo);
        var removedItems=Sources.Values.Sum(s=>s.Items.Count);
        Sources.Clear(); TraceRegistry("session-reset",removed:removedItems); Search.Default().InvalidateContentBindings();
        if (hadHexo) fast.loader.Notes.SetContentSourceActive(false);
      }
    }
    internal static void RevokeSession(string session) {
      CancelPending(session);
      lock (Gate) {
        var removedItems=Sources.Values.Where(s=>s.Session==session).Sum(s=>s.Items.Count);
        var revoked = Sources.Where(pair => pair.Value.Session == session).Select(pair => pair.Key).ToArray();
        if (revoked.Length == 0) return;
        foreach (var key in revoked) {
          foreach (var binding in Sources[key].Items.Values) binding.Command.isInvalid = true;
          var hexo = Sources[key].Hexo; Sources.Remove(key);
          if (hexo) fast.loader.Notes.SetContentSourceActive(false);
        }
        TraceRegistry("session-revoked",removed:removedItems); Search.Default().InvalidateContentBindings();
      }
    }
    internal static void Dispatch(Binding binding, string action, fast.utils.Runner.Handler callback = null) {
      fast.utils.Runner.aThread = () => {
        try {
          JObject request; string epoch, session;
          lock (Gate) {
            if (binding.Command.isInvalid || !Sources.TryGetValue(binding.Key, out var source) ||
                !source.Items.TryGetValue(binding.Id, out var current) || !ReferenceEquals(current, binding) ||
                !((JArray)binding.Metadata["actions"]).Any(a => (string)a == action)) throw new InvalidOperationException("Content source is unavailable. Refresh the source and try again.");
            epoch = source.Generation; session = source.Session;
            var sequence = System.Threading.Interlocked.Increment(ref actionSequence);
            Check(sequence > 0 && sequence <= 9007199254740991L);
            request = new JObject { ["scriptId"] = source.ScriptId, ["sourceId"] = source.SourceId, ["version"] = source.Version,
              ["id"] = binding.Id, ["target"] = binding.Target, ["action"] = action, ["requestId"] = Guid.NewGuid().ToString("D"), ["actionSequence"] = sequence };
          }
          // No registry lock across Node RPC. Runtime rechecks current source version and authorization before effects.
          if (epoch != ConfigurationRuntimeBridge.Generation || !NodeServiceSession.MatchesCredential(session)) throw new InvalidOperationException("Content source is disconnected. Reconnect and try again.");
          ConfigurationRuntimeEffects.Invoke("contentItemAction", request, epoch);
        } catch (Exception error) { Log.Error("Content item action is unavailable: " + error.GetBaseException().Message); }
        finally { callback?.Invoke(); }
      };
    }
  }

  internal static partial class ConfigurationRuntimeBridge {
    private static JObject RegisterContentItems(JObject body, Func<bool, JObject> apply) {
      // This runs only inside the existing authenticated session lease + bridge Gate.
      var script = Text(body, "scriptId", 36); Require(Uuid(script), "INVALID_TARGETS");
      var items = body["items"] as JArray; Require(items != null, "INVALID_TARGETS");
      var hexo = false;
      // Withdrawal works after removal/disable; ordinary empty snapshots retain ownership.
      if ((bool?)body["withdrawn"] != true) using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
        var protection = ConfigurationProtectedDigest.Read(db, tx);
        LicenseRuntime.VerifyScriptTrust(db, tx, protection.TrustedSetHash);
        var identity = protection.IdentityObservations.OfType<JObject>().SingleOrDefault(row => (string)row["id"] == script);
        Require(identity != null && ((string)identity["relativePath"]).StartsWith("host-init/", StringComparison.Ordinal), "INVALID_TARGETS");
        hexo = script == "e748f0b9-ef17-4602-a03e-d687c12784da" && (string)body["sourceId"] == "hexo";
        var configured = protection.Rows.SingleOrDefault(row => row.Id == script);
        Require(configured == null || configured.State != "disabled", "CONTENT_SOURCE_DISABLED");
        var targets = new JArray(new JObject { ["id"] = script, ["libraryId"] = identity["libraryId"].DeepClone(), ["relativePath"] = identity["relativePath"].DeepClone() });
        using (var sources = new ConfigurationScriptTrustSources(targets, new[] { script }, false)) {
          var current = (JObject)sources.Inventory.Single();
          Require((string)current["canonicalRoot"] == (string)identity["canonicalRoot"] &&
            (string)current["rootIdentity"] == (string)identity["rootIdentity"], "CONTENT_SOURCE_CHANGED");
          // Entry bytes may legitimately change on hot reload. The live lease guards this publication;
          // a historical observation hash is not execution permission or source approval.
          if (hexo) {
            // The stable provider belongs to the configured application, never the shared runtime.
            // Library identity still comes from the protected observed binding and leased package.
            var applicationRoot = ScriptConfigurationService.PhysicalPath(Settings.NodeProjectRoot);
            Require((string)identity["relativePath"] == "host-init/hexo-content.js" &&
              string.Equals((string)current["canonicalRoot"], applicationRoot, StringComparison.OrdinalIgnoreCase) &&
              !string.Equals(applicationRoot, Settings.NodeRuntimeProjectRoot, StringComparison.OrdinalIgnoreCase), "CONTENT_SOURCE_CHANGED");
          }
          sources.Revalidate();
          return apply(hexo);
        }
      }
      return apply(hexo);
    }
  }
}
