using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FastContracts;
namespace FastBroker {
  public static partial class CoreClient {
    /// <summary>Identifies a retryable search while the shared resident index is owned by background warmup.</summary>
    public sealed class CatalogWarmingException : InvalidOperationException {
      /// <summary>Creates the fixed, content-free retry condition.</summary>
      public CatalogWarmingException() : base("Search catalog is warming.") { }
    }

    public sealed class PreparedCatalog : IDisposable {
      internal string Id;
      public string IdForHost => Id;
      public bool IsCurrent => !Disposed && !Session.IsClosed && ReferenceEquals(Volatile.Read(ref session), Session);
      internal CoreSession Session;
      internal int[] Members;
      internal PinyinRequest Configuration;
      internal volatile bool Disposed;
      internal void RequestCancellation() {
        lock (Gate) {
          if (Disposed || Session.IsClosed || !ReferenceEquals(session, Session)) return;
          var reply = CallCore<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog,
            new CommandCatalogRequest { Operation = "dropPrepared", PreparedId = Id });
          if (reply?.Applied != true || reply.PreparedId != Id) throw new InvalidDataException("Invalid catalog cancellation.");
        }
      }
      public void Dispose() {
        lock (Gate) {
          if (Disposed) return;
          Disposed = true;
          preparedCatalogs.Remove(Id);
          try {
            if (ReferenceEquals(session, Session)) {
              var reply = CallCore<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog,
                new CommandCatalogRequest { Operation = "dropPrepared", PreparedId = Id });
              if (reply?.Applied != true || reply.PreparedId != Id) throw new InvalidDataException("Invalid catalog release.");
            }
          } finally { foreach (var token in Members) if (--preparedPins[token] == 0) preparedPins.Remove(token); }
        }
      }
    }
    private static readonly Dictionary<string, PreparedCatalog> preparedCatalogs = new Dictionary<string, PreparedCatalog>();
    private static readonly Dictionary<int, int> preparedPins = new Dictionary<int, int>();
    private static readonly HashSet<int> deferredPreparedReleases = new HashSet<int>();
    private static bool warmingCatalog;
    private static bool stoppingCatalogWarmups;
    private static CoreSession warmSession;

    /// <summary>Reports a local index mutation so ordinary UI searches can retain their newest queued input.</summary>
    public static bool IsCatalogWarming => Volatile.Read(ref warmingCatalog);

    /// <summary>Checks the live recovered command session without starting Core or taking its decision gate.</summary>
    public static bool IsCommandSessionCurrent {
      get {
        var active = Volatile.Read(ref session);
        return active != null && ReferenceEquals(active, Volatile.Read(ref commandSession)) && !active.IsClosed;
      }
    }

    /// <summary>Warms the original resident catalog on the spare transport without holding the ordinary decision gate.</summary>
    public static SearchResponse WarmCatalog(CommandCatalogRequest request) {
      ValidateCommandSearchRequest(request);
      if ((request.CatalogId != 1 && request.CatalogId != 2) || request.PreparedId != null ||
          request.Search.Query != "" || request.Search.MaxResult != 0 || request.Search.License != null)
        throw new ArgumentException("Only catalog synchronization can run in the background.");
      var waitTimer = traceCalls ? System.Diagnostics.Stopwatch.StartNew() : null;
      lock (CatalogBuildGate) {
        if (waitTimer != null) MeasurePerformance("startup-catalog-gate", waitTimer.ElapsedMilliseconds);
        CoreSession active = null;
        var timer = traceCalls ? System.Diagnostics.Stopwatch.StartNew() : null;
        try {
          byte[] payload;
          HashSet<int> members;
          lock (Gate) {
            if (stoppingCatalogWarmups) throw new InvalidOperationException("Core is stopping.");
            DrainCommandReleases(); EnsureCommandSession();
            var tokens = request.Members ?? (commandMembers.TryGetValue(request.CatalogId, out var saved) ? saved : null);
            if (tokens == null || tokens.Distinct().Count() != tokens.Length || tokens.Any(token => !commandJournal.ContainsKey(token)))
              throw new ArgumentException("Unknown catalog member.");
            members = new HashSet<int>(tokens);
            if (request.Arguments != null && request.Arguments.Any(fact => fact == null || !members.Contains(fact.Token)) ||
                request.AcceptedResults != null && request.AcceptedResults.Any(result => result == null || !members.Contains(result.Token) ||
                  result.TipSearch != null || result.TipSearchInfo != null || result.KeywordsMatch != null &&
                  (result.KeywordsMatch.Length > 4096 || result.KeywordsMatch.Any(word => word == null || word.Length > 8192))))
              throw new ArgumentException("Invalid catalog synchronization facts.");
            if (request.IndexConfiguration == null && commandIndexes.TryGetValue(request.CatalogId, out var configuration) &&
                ((configuration.SearchLocale ?? "zh-CN") != (request.Search.SearchLocale ?? "zh-CN") ||
                  configuration.SearchRuleVersion != request.Search.SearchRuleVersion))
              throw new ArgumentException("Changed search locale requires refreshed indexes.");
            var wire = new CommandCatalogRequest {
              Operation = "warm", CatalogId = request.CatalogId, Members = request.Members,
              IndexConfiguration = request.IndexConfiguration, Search = request.Search,
              AcceptedResults = request.AcceptedResults, Arguments = request.Arguments, ClearResults = request.ClearResults
            };
            wire.Search.MeasureTimings |= traceCalls;
            payload = ContractJson.Encode(wire);
            active = session;
            warmingCatalog = true;
            Volatile.Write(ref warmSession, active);
          }
          TraceCoreCall(ProtocolOperation.CommandCatalog, "warm-begin", 0);
          // Large Japanese input catalogs can exceed the ordinary deadline; the spare slot stays finite and cancellable on shutdown.
          var reply = ContractJson.Decode<CommandCatalogResponse>(active.Call(ProtocolOperation.CommandCatalog, payload, 180000));
          lock (Gate) {
            if (!ReferenceEquals(session, active) || reply?.Applied != true) throw new InvalidDataException("Catalog warmup did not commit.");
            ValidateSearchResponse(request.Search, reply.Search, members, true);
            if (request.Members != null) commandMembers[request.CatalogId] = (int[])request.Members.Clone();
            if (request.IndexConfiguration != null)
              commandIndexes[request.CatalogId] = ContractJson.Decode<PinyinRequest>(ContractJson.Encode(request.IndexConfiguration));
            commandSession = active;
          }
          if (timer != null) TraceCoreCall(ProtocolOperation.CommandCatalog, "warm", timer.ElapsedMilliseconds);
          if (timer != null) MeasurePerformance("startup-catalog-warm", timer.ElapsedMilliseconds);
          return reply.Search;
        } catch {
          // In-place work has no disposable index snapshot; never recover from its partial mutation as a committed view.
          if (active != null) {
            active.Dispose();
            lock (Gate) {
              if (!active.ScratchCleaned) cleanupFailed = true;
              if (ReferenceEquals(session, active)) session = null;
            }
          }
          if (timer != null) TraceCoreCall(ProtocolOperation.CommandCatalog, "warm-failed", timer.ElapsedMilliseconds, false);
          throw;
        } finally {
          lock (Gate) {
            warmingCatalog = false;
            Volatile.Write(ref warmSession, null);
            Monitor.PulseAll(Gate);
          }
        }
      }
    }
    /// <summary>Builds one candidate without holding the ordinary decision gate; cancellation only discards this candidate.</summary>
    public static PreparedCatalog PrepareCatalog(int[] members, PinyinRequest configuration, CancellationToken cancellation) {
      if (members == null || members.Length > 100000 || members.Distinct().Count() != members.Length || configuration == null || !configuration.Validate())
        throw new ArgumentException("Invalid prepared catalog.");
      cancellation.ThrowIfCancellationRequested();
      // The single index builder has its own slot; OCR and ordinary requests remain independent.
      lock (CatalogBuildGate) {
        PreparedCatalog value;
        lock (Gate) {
          cancellation.ThrowIfCancellationRequested();
          DrainCommandReleases(); EnsureCommandSession();
          if (preparedCatalogs.Count >= 3 || members.Any(x => !commandJournal.ContainsKey(x))) throw new InvalidOperationException("Catalog unavailable.");
          value = new PreparedCatalog { Id = Guid.NewGuid().ToString("N"), Session = session, Members = (int[])members.Clone(),
            Configuration = ContractJson.Decode<PinyinRequest>(ContractJson.Encode(configuration)) };
          foreach (var token in value.Members) preparedPins[token] = preparedPins.TryGetValue(token, out var count) ? count + 1 : 1;
          preparedCatalogs.Add(value.Id, value);
        }
        var preparationTimer = traceCalls ? System.Diagnostics.Stopwatch.StartNew() : null;
        TraceCoreCall(ProtocolOperation.CommandCatalog, "prepare-begin", 0);
        try {
          var payload = ContractJson.Encode(new CommandCatalogRequest { Operation = "prepare", PreparedId = value.Id, CatalogId = 1,
            Members = value.Members, IndexConfiguration = value.Configuration,
            Search = new SearchRequest { Query = "", Mode = "Normal", MaxResult = 0, MeasureTimings = traceCalls,
              SearchLocale = value.Configuration.SearchLocale, SearchRuleVersion = value.Configuration.SearchRuleVersion,
              Commands = new List<SearchCommand>() } });
          // Do not pass cancellation to CoreSession.Call: that would terminate the shared process.
          CommandCatalogResponse reply;
          using (cancellation.Register(() => { try { value.RequestCancellation(); } catch { /* Session failure is observed by the outstanding call. */ } })) {
            cancellation.ThrowIfCancellationRequested();
            reply = ContractJson.Decode<CommandCatalogResponse>(value.Session.Call(ProtocolOperation.CommandCatalog, payload, 60000));
          }
          if (preparationTimer != null) TraceCoreCall(ProtocolOperation.CommandCatalog, "prepare", preparationTimer.ElapsedMilliseconds, reply?.Applied == true);
          lock (Gate) {
            if (!ReferenceEquals(session, value.Session) || reply == null || reply.PreparedId != value.Id)
              throw new InvalidDataException("Prepared catalog session changed.");
          }
          cancellation.ThrowIfCancellationRequested();
          if (!reply.Applied) { value.Dispose(); return null; }
          if (preparationTimer != null) MeasurePerformance("startup-catalog-prepare", preparationTimer.ElapsedMilliseconds);
          return value;
        } catch {
          if (preparationTimer != null) TraceCoreCall(ProtocolOperation.CommandCatalog, "prepare-failed", preparationTimer.ElapsedMilliseconds, false);
          try { value.Dispose(); } catch { /* Preserve the original build/transport failure. */ } throw;
        }
      }
    }

  }
}
