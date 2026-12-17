using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using fast.cmds;
using fast.common.utils;
using fast.loader;
using fast.tools;
using fast.utils;
using FastContracts;
using ServiceStack.Common;
using InputKeys = fast.utils.InputKeys;

namespace fast {
  /// <summary>Open execution bindings and context checks over the Core-owned command catalog.</summary>
  public partial class Search {
    [ThreadStatic] internal static bool DeferIndexWarmup;
    private static readonly Search defaultSearch = new Search();
    private static readonly Search browserSearch = new Search();
    private readonly object gate = new object();
    private readonly object profileWarmGate = new object();
    private int addTimingCount;
    private int profileWarmRequested;
    private int profileWarmScheduled;
    private int profileWarmRetryScheduled;
    private readonly List<Entry> catalog = new List<Entry>();
    private readonly HashSet<Entry> dirtyEntries = new HashSet<Entry>();
    private readonly HashSet<Entry> argumentEntries = new HashSet<Entry>();
    private Dictionary<int, CmdBean> bindingSnapshot = new Dictionary<int, CmdBean>();
    private readonly Dictionary<string, bool?> argumentMatches = new Dictionary<string, bool?>();
    private string matchedArgument;
    private bool membershipDirty = true;
    private bool indexesDirty = true;
    private long indexConfigurationRevision;
    private string indexedLocale;
    private int indexedRuleVersion;
    private bool clearResults;
    private SearchResult[] acceptedResults = Array.Empty<SearchResult>();
    // Core keeps independent keyword feedback in its resident and prepared indexes.
    private readonly Dictionary<int, string[]> residentMatches = new Dictionary<int, string[]>();
    private readonly Dictionary<int, string[]> preparedMatches = new Dictionary<int, string[]>();
    private string feedbackPreparedId;
    private ushort addIndex;
    private bool isFinding;
    private Action pendingFind;
    private CmdBean lastInVisibleCmd;

    private sealed class Entry {
      public CmdBean Command;
      public Action<CmdBean, string> Changed;
      public bool ConfigurationDisabled;
    }

    public static Search Default() {
      return defaultSearch;
    }

    public static Search Browser() {
      return browserSearch;
    }
    public bool isShowInCmd = true;
    public byte MaxResult = 6;

    /// <summary>Registers finalized models in Core and retains only open execution bindings.</summary>
    public void Add(List<CmdBean> commands) {
      if (commands == null) throw new ArgumentNullException(nameof(commands));
      var timingCall = AppUpdates.DiagnosticTimingEnabled ? Interlocked.Increment(ref addTimingCount) : 0;
      var timing = timingCall > 0 && timingCall <= 64 ? Stopwatch.StartNew() : null;
      var timingCatalog = ReferenceEquals(this, defaultSearch) ? "default" : ReferenceEquals(this, browserSearch) ? "browser" : "other";
      if (timing != null) AppUpdates.CatalogAddDiagnostic(timingCatalog, timingCall, commands.Count, "models", 0, "begin");
      ScriptConfigurationService.ApplyCachedAliases(commands);
      ushort batchIndex;
      lock (gate) {
        addIndex = addIndex > ushort.MaxValue - 10 ? (ushort)0 : (ushort)(addIndex + 1);
        batchIndex = addIndex;
      }
      var alreadySealed = new HashSet<CmdBean>(commands.Where(command => command.ModelToken != 0));
      var loading = commands.Where(command => !alreadySealed.Contains(command)).Distinct().ToArray();
      foreach (var command in loading) command.addIndex = batchIndex;
      for (var offset = 0; offset < loading.Length; offset += 64)
        CmdBean.SealModels(loading.Skip(offset).Take(64).ToArray());
      if (timing != null) {
        AppUpdates.CatalogAddDiagnostic(timingCatalog, timingCall, commands.Count, "models", timing.ElapsedMilliseconds);
        timing.Restart();
        AppUpdates.CatalogAddDiagnostic(timingCatalog, timingCall, commands.Count, "register", 0, "begin");
      }
      foreach (var command in commands) {
        try {
          // New loader models are not searchable yet; their IPC must not hold the search lock.
          var wasSealed = alreadySealed.Contains(command);
          if (!wasSealed) {
            command.addIndex = batchIndex;
            command.SealModel();
          }
          if (command.ModelToken == 0) throw new ArgumentException("Missing command name");
          lock (gate) {
            if (wasSealed) {
              command.addIndex = batchIndex;
              command.SyncModelFacts();
            }
            var entry = catalog.Find(v => ReferenceEquals(v.Command, command));
            if (entry == null) {
              entry = new Entry { Command = command, ConfigurationDisabled = ScriptConfigurationService.IsCachedDisabled(command) };
              var captured = entry;
              entry.Changed = (_, property) => MarkDirty(captured, property);
              command.SearchMetadataChanged += entry.Changed;
              catalog.Add(entry);
              membershipDirty = true; catalogRevision++;
            }
            MarkDirty(entry, null);
            dirtyEntries.Remove(entry);
          }
        } catch (Exception e) {
          Log.Error(e);
        }
      }
      if (timing != null) AppUpdates.CatalogAddDiagnostic(timingCatalog, timingCall, commands.Count, "register", timing.ElapsedMilliseconds);
      if (!DeferIndexWarmup) WarmIndexes();
      Interlocked.Exchange(ref pendingFind, null)?.Invoke();
    }

    /// <summary>Publishes a content replacement atomically; preparation cannot expose partial search entries.</summary>
    internal void ReplaceContentBatch(IEnumerable<CmdBean> removed, List<CmdBean> added, Action publishBindings) {
      ushort batchIndex;
      lock (gate) {
        addIndex = addIndex > ushort.MaxValue - 10 ? (ushort)0 : (ushort)(addIndex + 1);
        batchIndex = addIndex;
      }
      var additions = new List<Entry>();
      // All fallible Core metadata work precedes catalog membership changes.
      foreach (var command in added) {
        if (command.ModelToken == 0) throw new InvalidOperationException("Unsealed content command.");
        command.addIndex = batchIndex;
        command.SyncModelFacts();
        var entry = new Entry { Command = command };
        entry.Changed = (_, property) => MarkDirty(entry, property);
        additions.Add(entry);
      }
      var removals = removed.ToArray();
      lock (gate) {
        // Registry publication and legacy invalidation use no RPC, file access, or UI waits.
        // Search readers cannot observe either half of this replacement.
        publishBindings();
        foreach (var command in removals) command.isInvalid = true;
        foreach (var entry in catalog.Where(value => value.Command.isInvalid))
          entry.Command.SearchMetadataChanged -= entry.Changed;
        catalog.RemoveAll(value => value.Command.isInvalid);
        dirtyEntries.RemoveWhere(entry => !catalog.Contains(entry));
        argumentEntries.RemoveWhere(entry => !catalog.Contains(entry));
        foreach (var entry in additions) {
          entry.Command.SearchMetadataChanged += entry.Changed;
          catalog.Add(entry);
          // New content metadata is already sealed and has no argument rules.
        }
        membershipDirty = indexesDirty = clearResults = true; catalogRevision++; indexConfigurationRevision++;
        argumentMatches.Clear();
      }
      // Never warm or run pending searches before the complete catalog and registry agree.
      if (!DeferIndexWarmup) WarmIndexes();
      Interlocked.Exchange(ref pendingFind, null)?.Invoke();
    }

    /// <summary>Builds pending Core indexes during loading without ranking, displaying, or executing commands.</summary>
    internal void WarmIndexes() {
      Interlocked.Exchange(ref profileWarmRequested, 1);
      if (Volatile.Read(ref profileWarmRetryScheduled) != 0) return;
      if (App.Current?.Dispatcher.CheckAccess() == true) {
        if (Interlocked.CompareExchange(ref profileWarmScheduled, 1, 0) == 0)
          System.Threading.Tasks.Task.Run(() => {
            try { WarmIndexes(); }
            finally {
              Interlocked.Exchange(ref profileWarmScheduled, 0);
              if (Volatile.Read(ref profileWarmRequested) != 0) ScheduleIndexWarmup();
            }
          });
        return;
      }
      if (!Monitor.TryEnter(profileWarmGate)) return;
      bool ready;
      try {
        Interlocked.Exchange(ref profileWarmRequested, 0);
        ready = WarmCoreIndexes();
      } catch (Exception error) {
        Log.Error(error);
        return;
      } finally {
        Monitor.Exit(profileWarmGate);
      }
      TaskThread.RequestStartupHealthConfirmation();
      if (!ready || Volatile.Read(ref profileWarmRequested) != 0) ScheduleIndexWarmup();
      if (ready && Volatile.Read(ref pendingFind) != null) F.RunUIAsync(() => {
        if (AreIndexesReady) Interlocked.Exchange(ref pendingFind, null)?.Invoke();
        else ScheduleIndexWarmup();
      });
    }

    /// <summary>Coalesces retries until catalog and locale changes have paused, without blocking a worker thread.</summary>
    internal void ScheduleIndexWarmup() {
      if (Interlocked.CompareExchange(ref profileWarmRetryScheduled, 1, 0) != 0) return;
      System.Threading.Tasks.Task.Run(async () => {
        try {
          while (true) {
            long revision;
            string locale;
            lock (gate) { revision = catalogRevision; locale = Settings.Locale; }
            await System.Threading.Tasks.Task.Delay(250).ConfigureAwait(false);
            lock (gate) if (revision == catalogRevision && locale == Settings.Locale) break;
          }
        } finally {
          Interlocked.Exchange(ref profileWarmRetryScheduled, 0);
        }
        WarmIndexes();
      });
    }

    /// <summary>Tries at most three snapshots, returning false on continued changes and leaving failed indexes dirty.</summary>
    private bool WarmCoreIndexes() {
      for (var attempt = 0; attempt < 3; attempt++) {
        SearchCore("", "Normal", false, true);
        lock (gate) if (indexedLocale == Settings.Locale && indexedRuleVersion == SearchLocaleRules.CurrentVersion &&
            !membershipDirty && !indexesDirty && dirtyEntries.Count == 0) return true;
      }
      return false;
    }

    /// <summary>Refreshes changed display aliases without holding the catalog lock across model updates.</summary>
    internal void RefreshDisplayAliases(HashSet<string> files) {
      CmdBean[] commands;
      lock (gate) commands = catalog.Select(entry => entry.Command)
        .Where(command => files.Contains(command.FilePath) && !command.isInvalid).ToArray();
      ScriptConfigurationService.ApplyCachedAliases(commands);
      var disabled = commands.ToDictionary(command => command, ScriptConfigurationService.IsCachedDisabled);
      lock (gate) {
        var changed = false;
        foreach (var entry in catalog) {
          if (!disabled.TryGetValue(entry.Command, out var value) || entry.ConfigurationDisabled == value) continue;
          entry.ConfigurationDisabled = value;
          changed = true;
        }
        if (changed) {
          membershipDirty = clearResults = true;
          catalogRevision++;
          contentPublication++;
        }
      }
    }

    /// <summary>Searches and displays commands through the restricted Core.</summary>
    public void Find(string keyWords, Action onApplied = null) {
      Find(keyWords, App.mainWindow.CaptureCommandSearchResults(this, onApplied), MaxResult);
    }

    /// <summary>Keeps the original input revision when a busy search queues its newest request.</summary>
    private void Find(string keyWords, Action<List<CmdBean>, FastBroker.LicenseAccessException> publish, byte maxResult) {
      InvalidateStalePrepared();
      keyWords = Regex.Replace(keyWords, @"['""`]", "");
      if (isFinding) {
        Interlocked.Exchange(ref pendingFind, () => Find(keyWords, publish, maxResult));
        return;
      }
      isFinding = true;
      bool needsWarmup;
      lock (gate) needsWarmup = RequiresWarmup();
      if (needsWarmup) {
        System.Threading.Tasks.Task.Run(() => {
          var ready = false;
          var retry = false;
          try {
            if (Volatile.Read(ref profileWarmRetryScheduled) == 0)
              lock (profileWarmGate) ready = WarmCoreIndexes();
            retry = !ready;
          } catch (Exception error) {
            Log.Error(error);
          } finally {
            if (Volatile.Read(ref profileWarmRequested) != 0) ScheduleIndexWarmup();
            TaskThread.RequestStartupHealthConfirmation();
            F.RunUIAsync(() => {
              isFinding = false;
              var pending = Interlocked.Exchange(ref pendingFind, null);
              if (ready) (pending ?? (() => Find(keyWords, publish, maxResult)))();
              else if (retry) {
                Interlocked.CompareExchange(ref pendingFind, pending ?? (() => Find(keyWords, publish, maxResult)), null);
                ScheduleIndexWarmup();
              }
            });
          }
        });
        return;
      }
      var previousMaxResult = MaxResult;
      try {
        MaxResult = maxResult;
        var publication = Volatile.Read(ref contentPublication);
        var results = SearchCoreInternal(keyWords, "Normal", false, false, true);
        if (results == null) {
          Interlocked.CompareExchange(ref pendingFind, () => Find(keyWords, publish, maxResult), null);
          return;
        }
        if (publication != Volatile.Read(ref contentPublication)) {
          Interlocked.CompareExchange(ref pendingFind, () => Find(keyWords, publish, maxResult), null);
          return;
        }
        publish(results, null);
      }
      catch (FastBroker.LicenseAccessException e) { publish(null, e); }
      catch (FastBroker.CoreClient.CatalogWarmingException) {
        Interlocked.CompareExchange(ref pendingFind, () => Find(keyWords, publish, maxResult), null);
      }
      catch (Exception e) { Log.Error(e); }
      finally {
        MaxResult = previousMaxResult;
        isFinding = false;
        Interlocked.Exchange(ref pendingFind, null)?.Invoke();
      }
    }

    /// <summary>Displays ordered results only while the requesting input revision is current.</summary>
    public void Find__(string keyWords) {
      var publish = App.mainWindow.CaptureCommandSearchResults(this);
      try {
        var publication = Volatile.Read(ref contentPublication);
        var results = FindOnly(keyWords);
        if (publication != Volatile.Read(ref contentPublication)) { Find(keyWords, publish, MaxResult); return; }
        publish(results, null);
      }
      catch (FastBroker.LicenseAccessException e) { publish(null, e); }
    }

    /// <summary>Returns visible commands after closed ranking and public context filtering.</summary>
    public List<CmdBean> FindOnly(string keyWords, bool isOnlyIntersect = false) {
      return SearchCore(keyWords, "Normal", isOnlyIntersect);
    }

    /// <summary>Searches explicitly entered input command names.</summary>
    public List<CmdBean> FindIn(string keyWords) {
      if (string.IsNullOrEmpty(keyWords)) return new List<CmdBean>();
      return SearchCore(Regex.Replace(keyWords, @"-", " "), "In", false);
    }

    /// <summary>Searches explicitly entered copy command names.</summary>
    public List<CmdBean> FindCopy(string keyWords) {
      if (string.IsNullOrEmpty(keyWords)) return new List<CmdBean>();
      return SearchCore(keyWords, "Copy", false);
    }

    /// <summary>Checks under gate whether a UI query must wait asynchronously for the current catalog.</summary>
    private bool RequiresWarmup() {
      return indexedLocale != Settings.Locale || indexedRuleVersion != SearchLocaleRules.CurrentVersion ||
        membershipDirty || indexesDirty || dirtyEntries.Count != 0 || FastBroker.CoreClient.IsCatalogWarming;
    }

    /// <summary>Observes a committed current profile and live Core without initiating recovery or index work.</summary>
    internal bool AreIndexesReady {
      get {
        lock (gate) return !RequiresWarmup() && FastBroker.CoreClient.IsCommandSessionCurrent &&
          (preparedCatalog == null || preparedCatalog.IsCurrent);
      }
    }

    /// <summary>Retains the synchronous entry used by command callers and existing diagnostics.</summary>
    private List<CmdBean> SearchCore(string query, string mode, bool onlyIntersect, bool warmOnly = false) {
      return SearchCoreInternal(query, mode, onlyIntersect, warmOnly, false);
    }

    /// <summary>Creates a bounded request, optionally deferring UI queries before a dirty index can block them.</summary>
    private List<CmdBean> SearchCoreInternal(string query, string mode, bool onlyIntersect, bool warmOnly, bool deferWarmup) {
      var inputTimingPhase = InputTiming.Point("search-enter");
      if (query == null || query.Length > 8192) throw new ArgumentException("Search query is too long");
      var timingWindow = !warmOnly && MainWindow.IsSearchTimingEnabled && App.mainWindow?.IsSearchTimingActive == true
        ? App.mainWindow : null;
      var searchStartedAt = timingWindow == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
      var timingSequence = timingWindow == null ? -1 : timingWindow.ActiveSearchTimingSequence;
      long rpcStartedAt = 0, rpcEndedAt = 0;
      var locale = Settings.Locale;
      if (locale == "zh-CN" || locale == "zh-TW") TaskThread.EnsureChineseSearchDictionary();
      Dictionary<int, CmdBean> bindings;
      SearchResponse ranked;
      Dictionary<int, string[]> queryMatches = null;
      long publication;
      lock (gate) {
        inputTimingPhase = InputTiming.Point("search-lock-acquired", inputTimingPhase);
        if (catalog.Any(entry => entry.Command.isInvalid)) Refresh();
        if (deferWarmup && RequiresWarmup()) return null;
        var ruleVersion = SearchLocaleRules.CurrentVersion;
        var replaceProfile = indexedLocale != locale || indexedRuleVersion != ruleVersion;
        var dirty = dirtyEntries.ToArray();
        var profileCommands = replaceProfile || membershipDirty || dirty.Length != 0
          ? catalog.Where(entry => !entry.ConfigurationDisabled && (replaceProfile || dirtyEntries.Contains(entry) ||
            !bindingSnapshot.ContainsKey(entry.Command.ModelToken))).Select(entry => entry.Command).ToArray()
          : Array.Empty<CmdBean>();
        if (warmOnly && (profileCommands.Length != 0 || dirty.Length != 0)) {
          // Profile and eligibility IPC must not block dispatcher callbacks that need this catalog lock.
          var revision = catalogRevision;
          Monitor.Exit(gate);
          try {
            AppUpdates.MeasureStartup("startup-catalog-profile", () => {
              foreach (var command in CmdBean.WarmModelBatches(profileCommands)) command.EnsureSearchProfile(locale, ruleVersion);
            });
            AppUpdates.MeasureStartup("startup-catalog-bindings", () => {
              foreach (var command in CmdBean.WarmModelBatches(dirty.Select(entry => entry.Command).ToArray())) command.SyncModelFacts();
            });
          } finally {
            Monitor.Enter(gate);
          }
          if (revision != catalogRevision || locale != Settings.Locale) return new List<CmdBean>();
        }
        if (!warmOnly) foreach (var command in CmdBean.WarmModelBatches(profileCommands)) command.EnsureSearchProfile(locale, ruleVersion);
        if (replaceProfile) {
          indexesDirty = true;
          clearResults = true;
          acceptedResults = Array.Empty<SearchResult>();
        }
        if (preparedCatalog != null && (!preparedCatalog.IsCurrent || membershipDirty || indexesDirty)) {
          preparedCatalog.Dispose(); preparedCatalog = null;
          membershipDirty = indexesDirty = true; indexConfigurationRevision++;
        }
        bindings = membershipDirty ? catalog.Where(entry => !entry.ConfigurationDisabled)
          .ToDictionary(entry => entry.Command.ModelToken, entry => entry.Command) : bindingSnapshot;
        if (bindings.Count > 100000) throw new InvalidOperationException("Search catalog exceeds protocol limit");
        if (!warmOnly) foreach (var command in CmdBean.WarmModelBatches(dirty.Select(entry => entry.Command).ToArray())) command.SyncModelFacts();
        var argument = ShiftSpace.argStrForIn;
        if (matchedArgument != argument) {
          argumentMatches.Clear();
          matchedArgument = argument;
        }
        var facts = argumentEntries.Where(entry => bindings.ContainsKey(entry.Command.ModelToken)).Select(entry => {
          var cmd = entry.Command;
          return new CommandArgumentFact {
            Token = cmd.ModelToken,
            ArgRegexpMatch = MatchArg(cmd.argRegexp, argument, argumentMatches),
            ArgRegexpNotMatch = MatchArg(cmd.argRegexpNot, argument, argumentMatches),
            ArgRegexpMustMatch = MatchArg(cmd.argRegexpMust, argument, argumentMatches),
            ArgRegexpMustNotMatch = MatchArg(cmd.argRegexpMustNot, argument, argumentMatches)
          };
        }).ToArray();
        publication = contentPublication;
        var request = new CommandCatalogRequest {
          Operation = "search", PreparedId = preparedCatalog?.IdForHost, CatalogId = ReferenceEquals(this, browserSearch) ? 2 : 1,
          Members = membershipDirty ? bindings.Keys.ToArray() : null,
          AcceptedResults = acceptedResults.Where(item => bindings.ContainsKey(item.Token)).ToArray(),
          IndexConfiguration = indexesDirty ? new PinyinRequest {
            Action = PinyinAction.Indexes, Flag = true, HasSynonym = true,
            SearchLocale = locale, SearchRuleVersion = ruleVersion,
            WordsWithNum = F.WordsWithNum.ToArray(), Synonyms = F.synonym
          } : null,
          ClearResults = clearResults,
          Arguments = facts,
          Search = new SearchRequest {
            Query = query, Mode = mode, OnlyIntersect = onlyIntersect,
            MeasureTimings = MainWindow.IsSearchTimingEnabled || InputTiming.Capture() != null,
            SearchLocale = locale, SearchRuleVersion = ruleVersion,
            OpenByAltF13 = !warmOnly && App.mainWindow.isOpenByAltF13, MaxResult = warmOnly ? 0 : MaxResult,
            HasSearchArg = ShiftSpace.hasSearchArg, OkIcon = IconFont.ok,
            Commands = new List<SearchCommand>()
          }
        };
        rpcStartedAt = timingWindow == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        AppUpdates.BeginSearchTiming(timingSequence);
        inputTimingPhase = InputTiming.Point("search-core-begin", inputTimingPhase);
        try {
          // Mutate the same resident index off the decision channel, retaining ordinary update order and feedback.
          if (warmOnly && request.PreparedId == null) {
            var revision = catalogRevision;
            var configurationRevision = indexConfigurationRevision;
            Monitor.Exit(gate);
            try {
              ranked = FastBroker.CoreClient.WarmCatalog(request);
            } finally {
              Monitor.Enter(gate);
            }
            RecordSearchFeedback(request, bindings, replaceProfile);
            if (locale != Settings.Locale || publication != contentPublication ||
                configurationRevision != indexConfigurationRevision || !FastBroker.CoreClient.IsCommandSessionCurrent)
              return new List<CmdBean>();
            // Membership changes need a delta, not another successful full profile projection.
            indexedLocale = locale;
            indexedRuleVersion = ruleVersion;
            indexesDirty = false;
            if (revision != catalogRevision) {
              membershipDirty = true;
              return new List<CmdBean>();
            }
          }
          else {
            ranked = FastBroker.CoreClient.SearchCommands(request, waitForWarmup: !deferWarmup);
            RecordSearchFeedback(request, bindings, replaceProfile);
          }
        }
        finally { AppUpdates.EndSearchTiming(); }
        // Postfiltering runs outside the lock. Pin only feedback for the returned tokens.
        if (!warmOnly && ranked?.Results != null) {
          var feedback = request.PreparedId == null ? residentMatches : preparedMatches;
          queryMatches = new Dictionary<int, string[]>();
          foreach (var item in ranked.Results)
            if (item.KeywordsMatch != null && feedback.TryGetValue(item.Token, out var words)) queryMatches[item.Token] = words;
        }
        inputTimingPhase = InputTiming.Point("search-core-end", inputTimingPhase);
        rpcEndedAt = timingWindow == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        bindingSnapshot = bindings;
        dirtyEntries.Clear();
        indexedLocale = locale;
        indexedRuleVersion = ruleVersion;
        membershipDirty = indexesDirty = clearResults = false;
      }
      if (timingWindow != null) {
        timingWindow.TraceCommandSearchTiming("search-pre-rpc", searchStartedAt, bindings.Count,
          sequence: timingSequence, phaseEndedAt: rpcStartedAt);
        timingWindow.TraceCommandSearchTiming("core-search-rpc", rpcStartedAt, ranked?.Results?.Count,
          sequence: timingSequence, phaseEndedAt: rpcEndedAt);
      }
      var postfilterStartedAt = timingWindow == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
      if (warmOnly) return new List<CmdBean>();
      if (ranked == null || ranked.Results == null) throw new InvalidOperationException("Core returned no search results");
      lock(gate) {
        lastRankedCount=ranked.Results.Count;lastRankedContentCount=ranked.Results.Count(item=>bindings.TryGetValue(item.Token,out var value)&&value.IsContentItem);
        lastVisibleContentCount=0;lastQueryLicenseAllowed=ranked.License?.AllowsExecution()==true;
      }
      var configurationGeneration = ConfigurationRuntimeBridge.Generation;
      var displayBindings = new Dictionary<string, Newtonsoft.Json.Linq.JObject>(StringComparer.OrdinalIgnoreCase);
      var result = new List<CmdBean>();
      lastInVisibleCmd = null;
      var noTop = query.StartsWith(" ");
      var kwTrim = query.Trim();
      var selected = new List<SearchResult>();
      var browserContext = App.mainWindow.CommandBrowserContext;
      var browserUrl = browserContext == null ? "" : App.mainWindow.CommandBrowserUrl;
      var searchContext = browserContext ?? App.mainWindow.CommandWindowContext;
      var matchingProcesses = new Dictionary<string, string>();
      foreach (var item in ranked.Results) {
        if (!bindings.TryGetValue(item.Token, out var cmd)) throw new InvalidOperationException("Core returned invalid command token");
        if (cmd.isInvalid) continue;
        if (mode == "Normal") {
          bool visible;
          if (lastInVisibleCmd != null && lastInVisibleCmd.addIndex == cmd.addIndex &&
              cmd.IsVisible == lastInVisibleCmd.IsVisible && cmd.WhatEnum != CmdWhatEnum.ToWindow)
            visible = false;
          else visible = cmd.IsVisible == null || cmd.IsVisible();
          if (!visible) { lastInVisibleCmd = cmd; continue; }
        }
        if (mode == "Normal" && (cmd.isInvalid || result.Contains(cmd))) continue;
        if (mode == "Normal") {
          if (noTop && cmd.IsUseForLastWindow) continue;
          if (App.mainWindow.isStartInputArgs && !cmd.canArgs && !StatusBarTool.HasStatusCmd(cmd)) continue;
          if (cmd.WhatEnum == CmdWhatEnum.In && !isShowInCmd) continue;
          if (cmd.WhatEnum == CmdWhatEnum.ToWindow && kwTrim.Length == 1) continue;
        } else if (mode == "In") {
          if (cmd.WhatEnum != CmdWhatEnum.In && cmd.WhatEnum != CmdWhatEnum.Clip) continue;
        } else if (cmd.WhatEnum != CmdWhatEnum.Copy) continue;
        if (!(mode == "In" && cmd.WhatEnum == CmdWhatEnum.Clip) &&
            (!isProcessMatch(cmd, matchingProcesses) || !(searchContext == null ?
              isTitleMatch(cmd, matchingProcesses, allowUnscopedWithoutWindow: true) :
              IsTitleMatch(cmd, searchContext, browserUrl, matchingProcesses)))) continue;
        if (!ScriptConfigurationService.BindCandidate(cmd, configurationGeneration, displayBindings)) continue;
        var localizedTipInfo = queryMatches.TryGetValue(item.Token, out var history)
          ? ValidateCatalogResult(cmd, item, query, mode, history)
          : ValidateSearchResult(cmd, item, query, mode);
        cmd.TipSearch = item.TipSearch == "↑searchArg" ? "↑" + I18n.T("Search argument") : item.TipSearch;
        cmd.TipSearchInfo = localizedTipInfo;
        cmd.KeywordsMatch = item.KeywordsMatch == null ? null : new HashSet<string>(item.KeywordsMatch);
        result.Add(cmd);
        selected.Add(item);
        if (mode == "Normal" && result.Count > MaxResult) break;
      }
      lock (gate) {
        if (publication != contentPublication) return new List<CmdBean>();
        lastVisibleContentCount=result.Count(command=>command.IsContentItem);
        acceptedResults = selected.GroupBy(item => item.Token).Select(group => new SearchResult {
        Token = group.Key, KeywordsMatch = group.Last().KeywordsMatch?.ToArray()
      }).ToArray();
      }
      inputTimingPhase = InputTiming.Point("search-filter-config-end", inputTimingPhase);
      FastBroker.CoreClient.WarmCommandStates(selected.Select(item => item.Token).Distinct().Take(64).ToArray());
      InputTiming.Point("search-warm-states-end", inputTimingPhase);
      if (timingWindow != null) {
        timingWindow.TraceCommandSearchTiming("postfilter-config-warm", postfilterStartedAt, result.Count, sequence: timingSequence);
        timingWindow.TraceCommandSearchTiming("searchcore-end", searchStartedAt, result.Count, sequence: timingSequence);
      }
      if (mode == "Normal" && result.Count == 1 && App.mainWindow.isOpenByAltF13 &&
          result[0].WhatEnum == CmdWhatEnum.ToWindow) {
        Runner.aThread = () => {
          Thread.Sleep(1000);
          if (TaskThread.DurationLastInput() > 800) InputKeys.Input("f24");
        };
      }
      TaskThread.RequestStartupHealthConfirmation();
      return result;
    }

    /// <summary>Tracks acknowledged keyword feedback separately for each Core search index under the catalog lock.</summary>
    private void RecordSearchFeedback(CommandCatalogRequest request, Dictionary<int, CmdBean> bindings, bool replaceProfile) {
      var feedback = request.PreparedId == null ? residentMatches : preparedMatches;
      if (feedbackPreparedId != request.PreparedId) {
        preparedMatches.Clear();
        feedbackPreparedId = request.PreparedId;
      }
      if (replaceProfile) feedback.Clear();
      if (request.Members != null)
        foreach (var token in feedback.Keys.Where(token => !bindings.ContainsKey(token)).ToArray()) feedback.Remove(token);
      foreach (var accepted in request.AcceptedResults) {
        if (accepted.KeywordsMatch == null) feedback.Remove(accepted.Token);
        else feedback[accepted.Token] = accepted.KeywordsMatch;
      }
    }

    /// <summary>Records source changes locally; command metadata is synchronized only on the next query.</summary>
    private void MarkDirty(Entry entry, string property) {
      lock (gate) {
        dirtyEntries.Add(entry); catalogRevision++;
        var cmd = entry.Command;
        if (cmd.argRegexp != null || cmd.argRegexpNot != null ||
            cmd.argRegexpMust != null || cmd.argRegexpMustNot != null)
          argumentEntries.Add(entry);
        else argumentEntries.Remove(entry);
      }
    }

    /// <summary>Evaluates each distinct argument rule once per query, keeping its input in the open host.</summary>
    private static bool? MatchArg(string pattern, string argument, Dictionary<string, bool?> matches) {
      if (pattern == null) return null;
      if (matches.TryGetValue(pattern, out var result)) return result;
      try {
        result = Regex.IsMatch(argument, pattern);
      } catch (ArgumentException) {
        result = null;
      }
      matches.Add(pattern, result);
      return result;
    }
    /// <summary>Validates Core search annotations and returns host-localized detail for display.</summary>
    private static string ValidateSearchResult(CmdBean cmd, SearchResult item, string query, string mode) {
      return ValidateCatalogResult(cmd, item, query, mode, Array.Empty<string>());
    }

    /// <summary>Accepts only current query terms and feedback sent for this token in this index.</summary>
    private static string ValidateCatalogResult(CmdBean cmd, SearchResult item, string query, string mode, string[] history) {
      var tips = new[] { null, "↓ <<<", "↓ !<<<", "↓ - ", "↓*", "↑searchArg", "↑<<" };
      if (!tips.Contains(item.TipSearch)) throw new InvalidOperationException("Core returned invalid search tip");
      var info = new Dictionary<string, string> {
        ["只匹配了属性"] = I18n.T("Matched properties only"),
        ["未匹配任一必须词"] = I18n.T("No required word matched"),
        ["有查询参数 ➞ 优先"] = I18n.T("Search argument has priority")
      };
      if (cmd.argRegexpMust != null) {
        info[IconFont.ok + " 严格参数匹配: <<< " + cmd.argRegexpMust] =
          IconFont.ok + " " + I18n.T("Strict argument match:") + " <<< " + cmd.argRegexpMust;
        info["未严格匹配 " + cmd.argRegexpMust] = I18n.T("Strict argument did not match") + " " + cmd.argRegexpMust;
      }
      if (cmd.argRegexpMustNot != null) {
        info[IconFont.ok + " 严格参数匹配: !<<< " + cmd.argRegexpMustNot] =
          IconFont.ok + " " + I18n.T("Strict argument match:") + " !<<< " + cmd.argRegexpMustNot;
        info["未严格不匹配 " + cmd.argRegexpMustNot] = I18n.T("Excluded argument matched") + " " + cmd.argRegexpMustNot;
      }
      if (cmd.argRegexp != null) info[IconFont.ok + " 优先参数匹配: << " + cmd.argRegexp] =
        IconFont.ok + " " + I18n.T("Preferred argument match:") + " << " + cmd.argRegexp;
      if (cmd.argRegexpNot != null) info[IconFont.ok + " 优先参数匹配: << " + cmd.argRegexpNot] =
        IconFont.ok + " " + I18n.T("Preferred argument match:") + " << " + cmd.argRegexpNot;
      string localizedInfo = null;
      if (item.TipSearchInfo != null && !info.TryGetValue(item.TipSearchInfo, out localizedInfo))
        throw new InvalidOperationException("Core returned invalid search tip detail");
      var allowed = new HashSet<string>(history, StringComparer.Ordinal);
      var keys = mode == "Normal" ? query.Trim().Split(' ') :
        Regex.Split(Regex.Replace(query.Trim(), @"\s[A-Za-z0-9]\s", "  "), @"\s+");
      foreach (var key in keys) { allowed.Add(key); allowed.Add(key + "."); }
      if (item.KeywordsMatch != null && item.KeywordsMatch.Any(v => !allowed.Contains(v)))
        throw new InvalidOperationException("Core returned invalid matched keyword");
      return localizedInfo;
    }

    /// <summary>Removes invalid commands before the next Core catalog snapshot.</summary>
    public void Refresh(bool isClearAll = false) {
      lock (gate) {
        foreach (var entry in catalog.Where(v => v.Command.isInvalid))
          entry.Command.SearchMetadataChanged -= entry.Changed;
        catalog.RemoveAll(v => v.Command.isInvalid);
        dirtyEntries.RemoveWhere(entry => !catalog.Contains(entry));
        argumentEntries.RemoveWhere(entry => !catalog.Contains(entry));
        membershipDirty = true; catalogRevision++;
        argumentMatches.Clear();
        clearResults |= isClearAll;
        TraceContentSearch("refresh");
      }
    }

    /// <summary>Invalidates Core indexes and result caches without reconstructing an open catalog.</summary>
    public void clearOldReuslt() {
      lock (gate) {
        indexesDirty = true; catalogRevision++; indexConfigurationRevision++;
        clearResults = true;
        TraceContentSearch("index-invalidated");
      }
    }
    /// <summary>Matches process conditions for one command against the invoking window.</summary>
    public static bool isProcessMatch(CmdBean cmdBean) {
      return isProcessMatch(cmdBean, null);
    }

    /// <summary>Matches process conditions with query-local shell aliases and the existing invoking-window fallback.</summary>
    internal static bool isProcessMatch(CmdBean cmdBean, Dictionary<string, string> matchingProcesses) {
      if (cmdBean == null) return false;
      if (!cmdBean.OnlyForProcessName.IsNullOrEmpty()) {
        var window = App.topWindow;
        if (window == null) return false;
        var reg = new Regex(cmdBean.OnlyForProcessName);
        var process = window.process;
        var className = window.className;
        var hwnd = window.hwnd;
        if (string.Equals(process, App.ProcessName, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(App.LastWindowsProcessName)) {
          process = App.LastWindowsProcessName;
          hwnd = App.LastWindowHwnd.ToString();
          if (App.LastWindowHwnd != IntPtr.Zero) className = WindowApi.GetClassName(App.LastWindowHwnd);
        }
        if (!IsMatchingProcess(reg, process, hwnd, matchingProcesses) && !reg.IsMatch(className ?? "")) {
          return false;
        }
      }


      return true;
    }

    /// <summary>Matches title, URL and effective process rules for the current window.</summary>
    public static bool isTitleMatch(CmdBean cmdBean) {
      return isTitleMatch(cmdBean, null);
    }

    /// <summary>Matches title rules and optionally allows unscoped search results before the first window observation.</summary>
    internal static bool isTitleMatch(CmdBean cmdBean, Dictionary<string, string> matchingProcesses,
        bool allowUnscopedWithoutWindow = false) {
      if (cmdBean == null) return false;
      var window = App.topWindow;
      var hasTitleRule = !string.IsNullOrEmpty(cmdBean.titleRegexp) || !string.IsNullOrEmpty(cmdBean.titleRegexpNot);
      if (window == null) return allowUnscopedWithoutWindow && !hasTitleRule;
      var url = hasTitleRule && F.isBrowser() ? F.currentUrl : "";
      return IsTitleMatch(cmdBean, window, url, matchingProcesses);
    }

    /// <summary>Uses the invoking window for child-name suggestions while Fast has focus.</summary>
    internal static bool IsSearchTitleMatch(CmdBean cmdBean, Dictionary<string, string> matchingProcesses = null) {
      var source = App.mainWindow?.CommandWindowContext;
      if (source != null) return IsTitleMatch(cmdBean, source, "", matchingProcesses);
      var context = App.mainWindow?.CommandBrowserContext;
      return context == null ? isTitleMatch(cmdBean, matchingProcesses, allowUnscopedWithoutWindow: true) :
        IsTitleMatch(cmdBean, context, App.mainWindow.CommandBrowserUrl, matchingProcesses);
    }

    /// <summary>Matches the real process and resolves each Terminal shell alias once within a matching batch.</summary>
    private static bool IsMatchingProcess(Regex pattern, string process, string hwnd, Dictionary<string, string> matchingProcesses) {
      if (pattern.IsMatch(process ?? "")) return true;
      if (!string.Equals(process, "WindowsTerminal", StringComparison.OrdinalIgnoreCase) ||
          !long.TryParse(hwnd, out var handle) || handle == 0) return false;
      string resolved;
      if (matchingProcesses == null || !matchingProcesses.TryGetValue(hwnd, out resolved)) {
        resolved = WindowsTerminalInput.GetMatchingProcessName(new IntPtr(handle));
        if (matchingProcesses != null) matchingProcesses[hwnd] = resolved;
      }
      return resolved != null && pattern.IsMatch(resolved);
    }

    /// <summary>Matches public context rules against a live window or the invoking search-session browser.</summary>
    private static bool IsTitleMatch(CmdBean cmdBean, FocusCmdContentBean window, string url, Dictionary<string, string> matchingProcesses = null) {
      if (cmdBean == null || window == null) return false;

      
      if (!cmdBean.titleRegexp.IsNullOrEmpty() && !cmdBean.titleRegexpNot.IsNullOrEmpty()) {
        var titleRegexp = cmdBean.titleRegexp;
        var titleRegexpNot = cmdBean.titleRegexpNot;
        if (!((Regex.IsMatch(window.title, cmdBean.titleRegexp) &&
               !Regex.IsMatch(window.title, cmdBean.titleRegexpNot)
              ) ||
              (!string.IsNullOrEmpty(url) &&
               (Regex.IsMatch(url, cmdBean.titleRegexp) &&
                !Regex.IsMatch(url, cmdBean.titleRegexpNot)
               )))) {
          // 完整匹配进程 ➞ 算匹配
          if (Regex.IsMatch(titleRegexp, @".*\(.*\).*")) {
            titleRegexp = Regex.Replace(titleRegexp, @"(^\^|\$$)", "");
            if (IsMatchingProcess(new Regex("^" + titleRegexp + "$"), window.process, window.hwnd, matchingProcesses)) {
              if (Regex.IsMatch(titleRegexpNot, @".*\(.*\).*")) {
                titleRegexpNot = Regex.Replace(titleRegexpNot, @"(^\^|\$$)", "");
                if (IsMatchingProcess(new Regex("^" + titleRegexpNot + "$"), window.process, window.hwnd, matchingProcesses)) {
                  return false;
                }
              }

              return true;
            }
          }


          return false;
        }
      } else if (!cmdBean.titleRegexp.IsNullOrEmpty()) {
        var titleRegexp = cmdBean.titleRegexp;

        var titleReg = new Regex(titleRegexp);
        if (!(titleReg.IsMatch(window.title) ||
              (!string.IsNullOrEmpty(url) && titleReg.IsMatch(url)))) {
      
          // 完整匹配进程 ➞ 算匹配
          if (Regex.IsMatch(titleRegexp, @".*\(.*\).*")) {
            titleRegexp = Regex.Replace(titleRegexp, @"(^\^|\$$)", "");
            titleReg = new Regex("^" + titleRegexp + "$");
            if (IsMatchingProcess(titleReg, window.process, window.hwnd, matchingProcesses)) {
              return true;
            }
          }

          return false;
        }
      } else if (!cmdBean.titleRegexpNot.IsNullOrEmpty()) {


        var titleRegexpNot = cmdBean.titleRegexpNot;

        var titleRegNot = new Regex(titleRegexpNot);
        if (titleRegNot.IsMatch(window.title) ||
            (!string.IsNullOrEmpty(url) && titleRegNot.IsMatch(url))) {
          return false;
        }

        // 完整匹配进程 ➞ 算匹配
        if (Regex.IsMatch(titleRegexpNot, @".*\(.*\).*")) {
          titleRegexpNot = Regex.Replace(titleRegexpNot, @"(^\^|\$$)", "");
          titleRegNot = new Regex("^" + titleRegexpNot + "$");
          if (IsMatchingProcess(titleRegNot, window.process, window.hwnd, matchingProcesses)) {
            return false;
          }
        }
      }

      return true;
    }


    public static string GetChildName(string name1, out string surplus) {
      var start = name1.IndexOf('[');
      var end = name1.IndexOf(']');
      if (start == -1 || end == -1) {
        surplus = name1;
        return "";
      }

      var child = name1.Substring(start + 1, end - start - 1);
      surplus = name1.Substring(end + 1).TrimStart();
      return child.Trim();
    }


  }
}
