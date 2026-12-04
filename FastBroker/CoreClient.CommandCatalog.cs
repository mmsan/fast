using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Globalization;
using System.Text.RegularExpressions;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    private sealed class CommandJournalEntry {
      public long Offset;
      public int Length;
      public byte[] Hash;
    }

    private static readonly Dictionary<int, CommandJournalEntry> commandJournal = new Dictionary<int, CommandJournalEntry>();
    private static readonly Dictionary<int, CommandState> commandCache = new Dictionary<int, CommandState>();
    private static readonly Queue<int> commandCacheOrder = new Queue<int>();
    private static readonly Dictionary<int, int[]> commandMembers = new Dictionary<int, int[]>();
    private static readonly Dictionary<int, PinyinRequest> commandIndexes = new Dictionary<int, PinyinRequest>();
    private static readonly ConcurrentQueue<int> pendingCommandReleases = new ConcurrentQueue<int>();
    private static Dictionary<int, int> childNameMembers = new Dictionary<int, int>();
    private static int[] childNameOrder = Array.Empty<int>();
    private static string childNameCulture;
    private static FileStream commandSpool;
    private static CoreSession commandSession;
    private static int nextCommandToken;
    private static long commandLiveBytes;

    /// <summary>Allocates an opaque token that is never recycled within this broker lifetime.</summary>
    public static int AllocateCommandToken() {
      lock (Gate) { return checked(++nextCommandToken); }
    }

    /// <summary>Commits one bounded state to Core and its local recovery journal.</summary>
    public static void PutCommand(CommandState value) {
      lock (Gate) {
        var coreMayHaveChanged = false;
        try {
          if (value == null || !value.IsValid()) throw new ArgumentException("Invalid command state.", nameof(value));
          DrainCommandReleases();
          DropCachedCommand(value.Token);
          var bytes = ContractJson.Encode(value);
          EnsureCommandSpool();
          var offset = commandSpool.Position = commandSpool.Length;
          commandSpool.Write(bytes, 0, bytes.Length);
          commandSpool.Flush();
          EnsureCommandSession();
          coreMayHaveChanged = true;
          var reply = Call<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog,
            new CommandCatalogRequest { Operation = "put", State = value });
          if (reply == null || !reply.Applied) throw new InvalidDataException("Core did not store command state.");
          if (commandJournal.TryGetValue(value.Token, out var previous)) commandLiveBytes -= previous.Length;
          commandJournal[value.Token] = new CommandJournalEntry { Offset = offset, Length = bytes.Length, Hash = HashCommand(bytes) };
          commandLiveBytes += bytes.Length;
          commandSession = session;
          CacheCommand(ContractJson.Decode<CommandState>(bytes));
          CompactCommandSpool();
        } catch {
          if (value != null) DropCachedCommand(value.Token);
          commandSession = null;
          if (coreMayHaveChanged && session != null) {
            session.Dispose();
            if (!session.ScratchCleaned) cleanupFailed = true;
            session = null;
          }
          throw;
        }
      }
    }

    /// <summary>Commits a bounded batch with one IPC acknowledgement and journal flush.</summary>
    public static void PutCommands(CommandState[] values) {
      if (values == null || values.Length == 0 || values.Length > 64 ||
          values.Any(value => value == null || !value.IsValid()) ||
          values.Select(value => value.Token).Distinct().Count() != values.Length)
        throw new ArgumentException("Invalid command batch.", nameof(values));
      // Check frame size before touching Core or the journal; split oversized batches.
      var request = new CommandCatalogRequest { Operation = "putBatch", Batch = values };
      try { ContractJson.Encode(request); }
      catch (InvalidDataException) when (values.Length > 1) {
        var middle = values.Length / 2;
        PutCommands(values.Take(middle).ToArray());
        PutCommands(values.Skip(middle).ToArray());
        return;
      }
      lock (Gate) {
        var coreMayHaveChanged = false;
        try {
          DrainCommandReleases();
          EnsureCommandSession();
          EnsureCommandSpool();
          var entries = new CommandJournalEntry[values.Length];
          for (var i = 0; i < values.Length; i++) {
            var bytes = ContractJson.Encode(values[i]);
            var offset = commandSpool.Position = commandSpool.Length;
            commandSpool.Write(bytes, 0, bytes.Length);
            entries[i] = new CommandJournalEntry { Offset = offset, Length = bytes.Length, Hash = HashCommand(bytes) };
          }
          commandSpool.Flush();
          coreMayHaveChanged = true;
          var reply = Call<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog, request);
          if (reply == null || !reply.Applied) throw new InvalidDataException("Core did not store command batch.");
          for (var i = 0; i < values.Length; i++) {
            if (commandJournal.TryGetValue(values[i].Token, out var previous)) commandLiveBytes -= previous.Length;
            commandJournal[values[i].Token] = entries[i];
            commandLiveBytes += entries[i].Length;
            DropCachedCommand(values[i].Token);
          }
          commandSession = session;
          CompactCommandSpool();
        } catch {
          commandSession = null;
          if (coreMayHaveChanged && session != null) {
            session.Dispose();
            if (!session.ScratchCleaned) cleanupFailed = true;
            session = null;
          }
          throw;
        }
      }
    }

    /// <summary>Gets a shared bounded snapshot, checking Core data against the authorized journal on a miss.</summary>
    public static CommandState GetCommand(int token) {
      lock (Gate) {
        if (!commandJournal.TryGetValue(token, out var entry)) return null;
        if (commandCache.TryGetValue(token, out var cached)) return cached;
        EnsureCommandSession();
        var reply = Call<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog,
          new CommandCatalogRequest { Operation = "get", Token = token });
        var state = reply?.State;
        if (state == null || state.Token != token || !state.IsValid() ||
            !HashCommand(ContractJson.Encode(state)).SequenceEqual(entry.Hash))
          throw new InvalidDataException("Core returned changed command state.");
        CacheCommand(state);
        return state;
      }
    }

    /// <summary>Removes one registered token from Core and the recovery journal.</summary>
    public static void RemoveCommand(int token) {
      lock (Gate) {
        DrainCommandReleases();
        RemoveStoredCommand(token);
      }
    }

    /// <summary>Queues a dead command token without performing IPC on a finalizer thread.</summary>
    public static void ReleaseCommand(int token) {
      if (token >= 0) pendingCommandReleases.Enqueue(token);
    }

    /// <summary>Warms at most 64 selected states in one Core request, authenticating each one.</summary>
    public static void WarmCommandStates(int[] tokens) {
      if (tokens == null || tokens.Length > 64 || tokens.Distinct().Count() != tokens.Length)
        throw new ArgumentException("Invalid command warm set.", nameof(tokens));
      lock (Gate) {
        if (tokens.Any(token => !commandJournal.ContainsKey(token)))
          throw new ArgumentException("Unknown command token.", nameof(tokens));
        var missing = tokens.Where(token => !commandCache.ContainsKey(token)).ToArray();
        if (missing.Length == 0) return;
        EnsureCommandSession();
        var reply = Call<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog,
          new CommandCatalogRequest { Operation = "get", Members = missing });
        if (reply?.States == null || reply.States.Length != missing.Length) throw new InvalidDataException("Invalid Core command batch.");
        var seen = new HashSet<int>();
        foreach (var state in reply.States) {
          if (state == null || !seen.Add(state.Token) || !missing.Contains(state.Token) || !state.IsValid() ||
              !HashCommand(ContractJson.Encode(state)).SequenceEqual(commandJournal[state.Token].Hash))
            throw new InvalidDataException("Core returned changed command state.");
        }
        foreach (var state in reply.States) CacheCommand(state);
      }
    }

    /// <summary>Removes a token from Core and the local recovery index.</summary>
    private static void RemoveStoredCommand(int token, bool finalizerRelease = false) {
        if (warmingCatalog || preparedPins.ContainsKey(token)) { deferredPreparedReleases.Add(token); return; }
      if (!commandJournal.TryGetValue(token, out var entry)) return;
      if (!finalizerRelease) EnsureCommandSession();
      var active = session;
      if (!finalizerRelease || active != null && !active.IsClosed) {
        try {
          var reply = CallCore<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog,
            new CommandCatalogRequest { Operation = "remove", Token = token }, requiredSession: active);
          if (reply?.Applied != true) throw new InvalidDataException("Core did not remove command state.");
        } catch (CoreRequestException) when (finalizerRelease && active.IsClosed) {
          // The old session is gone. Rebuild from the remaining live definitions when a caller needs Core.
        }
      }
      commandLiveBytes -= entry.Length;
        commandJournal.Remove(token);
        DropCachedCommand(token);
        foreach (var key in commandMembers.Keys.ToArray())
        if (Array.IndexOf(commandMembers[key], token) >= 0)
          commandMembers[key] = commandMembers[key].Where(member => member != token).ToArray();
        if (childNameMembers.Remove(token)) childNameOrder = childNameOrder.Where(member => member != token).ToArray();
    }

    /// <summary>Reclaims a bounded batch before catalog mutations and searches.</summary>
    private static void DrainCommandReleases() {
      foreach (var tokenToRelease in warmingCatalog ? Array.Empty<int>() : deferredPreparedReleases.Where(x => !preparedPins.ContainsKey(x)).ToArray()) {
        deferredPreparedReleases.Remove(tokenToRelease); pendingCommandReleases.Enqueue(tokenToRelease);
      }
      for (var released = 0; released < 64 && pendingCommandReleases.TryDequeue(out var token); released++) {
        try { RemoveStoredCommand(token, finalizerRelease: true); }
        catch {
          pendingCommandReleases.Enqueue(token);
          throw;
        }
      }
    }

    /// <summary>Searches a caller-selected catalog and validates every returned opaque token.</summary>
    public static SearchResponse SearchCommands(CommandCatalogRequest request, bool waitForWarmup = false) {
      if (request?.Search == null) throw new ArgumentException("Missing command search request.", nameof(request));
      if (request.Search.Query == "" && request.Search.MaxResult == 0) {
        request.Search.License = null;
        return SearchCommandsCore(request, waitForWarmup);
      }
      // Take the storage transaction before Gate, matching the order used by dynamic-script grouping.
      var timer = request.Search.MeasureTimings ? Stopwatch.StartNew() : null;
      try {
        return WithLicense(context => {
          request.Search.License = context;
          return SearchCommandsCore(request, waitForWarmup);
        }, response => response.License, measureSearch: request.Search.MeasureTimings);
      } finally {
        if (timer != null) MeasurePerformance("search-broker-total", timer.ElapsedMilliseconds);
      }
    }

    /// <summary>Runs catalog search or synchronization while holding the broker's command-session lock.</summary>
    private static SearchResponse SearchCommandsCore(CommandCatalogRequest request, bool waitForWarmup) {
      ValidateCommandSearchRequest(request);
      var measureSearch = request.Search.MeasureTimings && (request.Search.Query != "" || request.Search.MaxResult != 0);
      var timer = measureSearch ? Stopwatch.StartNew() : null;
      lock (Gate) {
        while (waitForWarmup && warmingCatalog && request.PreparedId == null) {
          if (!System.Threading.Monitor.Wait(Gate, 180000))
            throw new TimeoutException("Search catalog warmup did not finish.");
        }
        if (warmingCatalog && request.PreparedId == null) throw new CatalogWarmingException();
        return SearchCommandsLocked(request, measureSearch, timer);
      }
    }

    /// <summary>Checks the shared bounded catalog request shape before either synchronous or background work.</summary>
    private static void ValidateCommandSearchRequest(CommandCatalogRequest request) {
      if (request == null || request.Search == null || request.CatalogId < 0 ||
          !SearchLocaleRules.IsValid(request.Search.SearchLocale, request.Search.SearchRuleVersion) ||
          request.Search.Commands != null && request.Search.Commands.Count != 0 ||
          request.Search.KeyIndexes != null && request.Search.KeyIndexes.Count != 0 ||
          request.Search.Query == null || request.Search.Query.Length > 8192 ||
          string.IsNullOrEmpty(request.Search.Mode) || request.Search.Mode.Length > 64 ||
          request.Search.MaxResult < 0 || request.Search.MaxResult > 255 ||
          request.Members != null && request.Members.Length > 100000 ||
          request.Arguments != null && request.Arguments.Length > 100000 ||
          request.AcceptedResults != null && request.AcceptedResults.Length > 100000 ||
          request.IndexConfiguration != null && (!request.IndexConfiguration.Validate() ||
            request.IndexConfiguration.Action != PinyinAction.Indexes ||
            (request.IndexConfiguration.SearchLocale ?? "zh-CN") != (request.Search.SearchLocale ?? "zh-CN") ||
            request.IndexConfiguration.SearchRuleVersion != request.Search.SearchRuleVersion))
        throw new ArgumentException("Invalid command search request.", nameof(request));
    }

    /// <summary>Retains ordinary authorization, recovery and response validation under the decision gate.</summary>
    private static SearchResponse SearchCommandsLocked(CommandCatalogRequest request, bool measureSearch, Stopwatch timer) {
        if (timer != null) {
          MeasurePerformance("search-broker-gate", timer.ElapsedMilliseconds);
          timer.Restart();
        }
        DrainCommandReleases();
        if (request.Members != null && (request.Members.Distinct().Count() != request.Members.Length ||
            request.Members.Any(token => !commandJournal.ContainsKey(token))))
          throw new ArgumentException("Unknown catalog member.", nameof(request));
        PreparedCatalog preparedView = null;
        if (request.PreparedId != null && (!preparedCatalogs.TryGetValue(request.PreparedId, out preparedView) || preparedView.Disposed || !ReferenceEquals(preparedView.Session, session) || request.Members != null || request.IndexConfiguration != null))
          throw new InvalidOperationException("Prepared catalog is stale.");
        var members = preparedView?.Members ?? request.Members ?? (commandMembers.TryGetValue(request.CatalogId, out var saved) ? saved : null);
        var memberSet = members == null ? null : new HashSet<int>(members);
        if (memberSet == null || request.Arguments != null && request.Arguments.Any(fact => fact == null ||
            !memberSet.Contains(fact.Token)) || request.AcceptedResults != null &&
            request.AcceptedResults.Any(result => result == null || !memberSet.Contains(result.Token) ||
              result.TipSearch != null || result.TipSearchInfo != null ||
              result.KeywordsMatch != null && (result.KeywordsMatch.Length > 4096 ||
                result.KeywordsMatch.Any(word => word == null || word.Length > 8192))))
          throw new ArgumentException("Invalid catalog membership or facts.", nameof(request));
        if (preparedView == null && request.IndexConfiguration == null && commandIndexes.TryGetValue(request.CatalogId, out var previousConfig) &&
            ((previousConfig.SearchLocale ?? "zh-CN") != (request.Search.SearchLocale ?? "zh-CN") ||
             previousConfig.SearchRuleVersion != request.Search.SearchRuleVersion))
          throw new ArgumentException("Changed search locale requires refreshed indexes.", nameof(request));
        EnsureCommandSession();
        var wire = new CommandCatalogRequest {
          Operation = "search", PreparedId = request.PreparedId, CatalogId = request.CatalogId, Members = request.Members,
          Search = request.Search, Arguments = request.Arguments, AcceptedResults = request.AcceptedResults,
          IndexConfiguration = request.IndexConfiguration, ClearResults = request.ClearResults
        };
        if (timer != null) MeasurePerformance("search-broker-prepare", timer.ElapsedMilliseconds, members.Length);
        // Index construction may load a language dictionary; ordinary queries retain the short deadline.
        var reply = CallCore<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog, wire,
          timeoutMilliseconds: wire.IndexConfiguration != null || wire.Members != null ? 60000 : 5000,
          measureSearch: measureSearch);
        timer?.Restart();
        if (request.PreparedId != null && reply?.PreparedId != request.PreparedId) throw new InvalidDataException("Changed catalog version.");
        ValidateSearchResponse(request.Search, reply?.Search, memberSet,
          request.Search.Query == "" && request.Search.MaxResult == 0);
        if (request.Members != null) commandMembers[request.CatalogId] = (int[])request.Members.Clone();
        if (request.IndexConfiguration != null)
          commandIndexes[request.CatalogId] = ContractJson.Decode<PinyinRequest>(ContractJson.Encode(request.IndexConfiguration));
        commandSession = session;
        if (timer != null) MeasurePerformance("search-broker-validate", timer.ElapsedMilliseconds, reply.Search.Results.Count);
        return reply.Search;
    }

    /// <summary>Replaces the authorized input bindings and their original order only when inputs change.</summary>
    public static void SetChildNameMembers(int[] tokens, string culture) {
      if (tokens == null || tokens.Length > 100000 || tokens.Distinct().Count() != tokens.Length)
        throw new ArgumentException("Invalid child-name membership.", nameof(tokens));
      CultureInfo.GetCultureInfo(culture);
      lock (Gate) {
        DrainCommandReleases();
        if (tokens.Any(token => !commandJournal.ContainsKey(token)))
          throw new ArgumentException("Unknown child-name token.", nameof(tokens));
        EnsureCommandSession();
        var reply = Call<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog,
          new CommandCatalogRequest { Operation = "childNamesSync", Members = tokens, ChildNameCulture = culture });
        if (reply == null || !reply.Applied) throw new InvalidDataException("Core child-name synchronization failed.");
        childNameOrder = (int[])tokens.Clone();
        childNameMembers = tokens.Select((token, index) => new { token, index }).ToDictionary(item => item.token, item => item.index);
        childNameCulture = culture;
      }
    }

    /// <summary>Queries the resident child-name index and authenticates only its bounded selected states.</summary>
    public static int[] FindChildNames(string[] keys) {
      if (keys == null || keys.Length == 0 || keys.Length > 256 ||
          keys.Any(key => key == null || key.Length > 8192) || keys.Sum(key => (long)key.Length) > 8192)
        throw new ArgumentException("Invalid child-name query.", nameof(keys));
      lock (Gate) {
        DrainCommandReleases();
        if (childNameCulture == null) return Array.Empty<int>();
        EnsureCommandSession();
        var reply = Call<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog,
          new CommandCatalogRequest { Operation = "childNames", ChildNameKeys = keys });
        var tokens = reply?.ChildNameTokens;
        if (reply?.Applied != true || tokens == null || tokens.Length > 16 ||
            tokens.Distinct().Count() != tokens.Length || tokens.Any(token => !childNameMembers.ContainsKey(token)) ||
            !tokens.Select(token => childNameMembers[token]).SequenceEqual(tokens.Select(token => childNameMembers[token]).OrderBy(index => index)))
          throw new InvalidDataException("Invalid Core child-name selection.");
        var culture = CultureInfo.GetCultureInfo(childNameCulture);
        var patterns = keys.Select(key => "^\\[" + Regex.Escape(key.ToLower(culture)) + "\\b").ToArray();
        foreach (var token in tokens) {
          // Journal bytes authenticate names before a selected token becomes a script binding.
          var state = ContractJson.Decode<CommandState>(ReadCommand(token));
          if (state.ChildName == null || state.NameOrigin == null ||
              !patterns.Any(pattern => Regex.IsMatch(state.NameOrigin.ToLower(culture), pattern)))
            throw new InvalidDataException("Core selected an unrelated child command.");
          CacheCommand(state);
        }
        return tokens;
      }
    }

    /// <summary>Replays authorized states and catalog membership after a Core session loss.</summary>
    private static void EnsureCommandSession() {
      if (session != null && !session.IsClosed && ReferenceEquals(commandSession, session)) return;
      var recoveryTimer = traceCalls ? Stopwatch.StartNew() : null;
      TraceCoreCall(ProtocolOperation.CommandCatalog, "recovery-begin", 0);
      if (session == null || session.IsClosed) StartSession();
      foreach (var value in preparedCatalogs.Values.Where(x => !x.IsCurrent).ToArray()) value.Dispose();
      foreach (var token in commandJournal.Keys.OrderBy(token => token)) {
        var bytes = ReadCommand(token);
        var state = ContractJson.Decode<CommandState>(bytes);
        var reply = Call<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog,
          new CommandCatalogRequest { Operation = "put", State = state });
        if (reply == null || !reply.Applied) throw new InvalidDataException("Core command recovery failed.");
      }
      foreach (var pair in commandMembers) {
        var reply = CallCore<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog,
          new CommandCatalogRequest { Operation = "search", CatalogId = pair.Key, Members = pair.Value,
            IndexConfiguration = commandIndexes.TryGetValue(pair.Key, out var config) ? config : null,
            Search = new SearchRequest { Commands = new List<SearchCommand>(), Query = "", Mode = "Normal", MaxResult = 0,
              SearchLocale = config?.SearchLocale ?? "zh-CN",
              SearchRuleVersion = config?.SearchRuleVersion ?? SearchLocaleRules.CurrentVersion } },
          timeoutMilliseconds: 180000);
        if (reply == null || !reply.Applied) throw new InvalidDataException("Core catalog recovery failed.");
      }
      if (childNameCulture != null) {
        var reply = Call<CommandCatalogRequest, CommandCatalogResponse>(ProtocolOperation.CommandCatalog,
          new CommandCatalogRequest { Operation = "childNamesSync", Members = childNameOrder, ChildNameCulture = childNameCulture });
        if (reply == null || !reply.Applied) throw new InvalidDataException("Core child-name recovery failed.");
      }
      commandSession = session;
      if (recoveryTimer != null) TraceCoreCall(ProtocolOperation.CommandCatalog, "recovery", recoveryTimer.ElapsedMilliseconds);
    }

    /// <summary>Reads and authenticates one original authorized state without loading the catalog.</summary>
    private static byte[] ReadCommand(int token) {
      var entry = commandJournal[token];
      var bytes = new byte[entry.Length];
      commandSpool.Position = entry.Offset;
      var count = 0;
      while (count < bytes.Length) {
        var read = commandSpool.Read(bytes, count, bytes.Length - count);
        if (read == 0) throw new EndOfStreamException("Incomplete command journal.");
        count += read;
      }
      if (!HashCommand(bytes).SequenceEqual(entry.Hash)) throw new InvalidDataException("Changed command journal.");
      return bytes;
    }

    /// <summary>Creates a private, delete-on-close journal in the process temp directory.</summary>
    private static void EnsureCommandSpool() {
      if (commandSpool != null) return;
      commandSpool = NewCommandSpool();
    }

    /// <summary>Opens one private spool that the OS deletes when its handle closes.</summary>
    private static FileStream NewCommandSpool() {
      var path = Path.Combine(Path.GetTempPath(), "fast-command-" + Guid.NewGuid().ToString("N") + ".tmp");
      return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
        FileOptions.DeleteOnClose);
    }

    /// <summary>Compacts superseded records when journal size exceeds twice the live data.</summary>
    private static void CompactCommandSpool() {
      if (commandSpool == null || commandSpool.Length <= Math.Max(16L * 1024 * 1024, commandLiveBytes * 2)) return;
      var replacement = NewCommandSpool();
      var next = new Dictionary<int, CommandJournalEntry>();
      try {
        foreach (var pair in commandJournal) {
          var bytes = ReadCommand(pair.Key);
          var offset = replacement.Position;
          replacement.Write(bytes, 0, bytes.Length);
          next.Add(pair.Key, new CommandJournalEntry { Offset = offset, Length = bytes.Length, Hash = pair.Value.Hash });
        }
        replacement.Flush();
      } catch {
        replacement.Dispose();
        throw;
      }
      var old = commandSpool;
      commandSpool = replacement;
      commandJournal.Clear();
      foreach (var pair in next) commandJournal.Add(pair.Key, pair.Value);
      old.Dispose();
    }

    /// <summary>Computes the recovery digest for a serialized state.</summary>
    private static byte[] HashCommand(byte[] bytes) {
      using (var hash = SHA256.Create()) return hash.ComputeHash(bytes);
    }

    /// <summary>Retains at most 64 whole states across all catalog handles.</summary>
    private static void CacheCommand(CommandState state) {
      DropCachedCommand(state.Token);
      commandCacheOrder.Enqueue(state.Token);
      commandCache[state.Token] = state;
      while (commandCache.Count > 64) commandCache.Remove(commandCacheOrder.Dequeue());
    }

    /// <summary>Discards one mutable snapshot and its cache-order entry.</summary>
    private static void DropCachedCommand(int token) {
      commandCache.Remove(token);
      if (!commandCacheOrder.Contains(token)) return;
      var remaining = commandCacheOrder.Where(value => value != token).ToArray();
      commandCacheOrder.Clear();
      foreach (var value in remaining) commandCacheOrder.Enqueue(value);
    }

    /// <summary>Releases only this broker's command recovery state at normal shutdown.</summary>
    internal static void ShutdownCommandCatalog() {
      lock (Gate) {
        commandSpool?.Dispose();
        commandSpool = null;
        commandSession = null;
        commandJournal.Clear();
        commandLiveBytes = 0;
        commandCache.Clear();
        commandCacheOrder.Clear();
        foreach (var value in preparedCatalogs.Values) value.Disposed = true;
        preparedCatalogs.Clear(); preparedPins.Clear(); deferredPreparedReleases.Clear();
        commandMembers.Clear();
        commandIndexes.Clear();
        childNameMembers.Clear();
        childNameOrder = Array.Empty<int>();
        childNameCulture = null;
        while (pendingCommandReleases.TryDequeue(out _)) { }
      }
    }
  }
}
