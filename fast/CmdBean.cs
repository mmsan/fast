using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Security.Permissions;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FastBroker;
using FastContracts;
using fast.utils;
using FastGrpc;
using JiebaNet.Segmenter.Common;
using ServiceStack.Common;
using static System.Net.Mime.MediaTypeNames;
using ResultBean = fast.utils.ResultBean;

namespace fast {
  /// <summary>
  /// CmdHelper.cs
  /// </summary>
  [Serializable]
  public class CmdBean : IComparable, ISerializable {
    private static readonly object batchSealGate = new object();
    [NonSerialized] private CommandState loadingModel = new CommandState();
    [NonSerialized] private int modelToken;
    private string executionChild;
    private string sourceName;
    private string[][] executionKeys;
    [NonSerialized] private string configuredAlias;
    [NonSerialized] internal NodeContentSources.Binding ContentBinding;
    [NonSerialized] internal volatile ItemSearch.Entry InventoryEntry;

    /// <summary>Present inventory labels literally without parsing them as executable command syntax.</summary>
    internal static CmdBean ForInventory(ItemSearch.Entry entry, string[] indexes) {
      var command = new CmdBean { InventoryEntry = entry, WhatEnum = CmdWhatEnum.Default };
      command.sourceName = entry.Name;
      var model = command.loadingModel;
      model.Name = model.NameSimple = model.NameNonHide = model.NameOrigin = model.Name1 = entry.Name;
      model.NameLower = entry.Name.ToLowerInvariant();
      model.SearchLocale = Settings.Locale;
      // A quantity applies only after the label matched. Never index every item under the number wildcard.
      model.Words = new[] { model.NameLower, "/d" };
      model.Indexes = indexes;
      model.IcoString = "";
      return command;
    }
    internal bool IsContentItem;
    internal void InitializeContentSearchName(string value, string[] keywords) => SetName(value, true, keywords);
    internal void SetContentSearchName(string value, string[] keywords) => SetName(value, false, keywords);
    [NonSerialized] private readonly object modelGate = new object();

    /// <summary>Identifies this open execution binding without exposing its executor to Core.</summary>
    internal int ModelToken => modelToken;

    /// <summary>Reads one whole snapshot from the bounded shared display/execution cache.</summary>
    private CommandState Model {
      get {
        var state = modelToken == 0 ? loadingModel : CoreClient.GetCommand(modelToken);
        GC.KeepAlive(this);
        return state ?? throw new InvalidOperationException("Command metadata is no longer registered.");
      }
    }

    /// <summary>Commits a business metadata edit without retaining a model in this execution handle.</summary>
    private void UpdateModel(Action<CommandState> update) {
      lock (modelGate) {
        var value = Model;
        update(value);
        if (modelToken != 0) {
          CopyBindingFacts(value);
          CoreClient.PutCommand(value);
        }
      }
    }

    /// <summary>Transfers finalized source metadata to Core and releases the loading instance.</summary>
    public void SealModel() {
      lock (modelGate) {
        if (modelToken != 0) return;
        if (loadingModel.Name == null) return;
        var token = CoreClient.AllocateCommandToken();
        loadingModel.Token = token;
        CopyBindingFacts(loadingModel);
        CoreClient.PutCommand(loadingModel);
        modelToken = token;
        loadingModel = null;
      }
    }

    /// <summary>Seals a bounded set while holding each loading model until Core acknowledges it.</summary>
    internal static void SealModels(CmdBean[] commands) {
      if (commands.Length > 64) throw new ArgumentException("Command batch exceeds limit.");
      var held = new List<CmdBean>();
      System.Threading.Monitor.Enter(batchSealGate);
      try {
        // Serialize batches so overlapping sets cannot acquire model locks in opposite order.
        foreach (var command in commands.Distinct()) {
          System.Threading.Monitor.Enter(command.modelGate);
          held.Add(command);
        }
        var pending = held.Where(command => command.modelToken == 0 && command.loadingModel.Name != null).ToArray();
        if (pending.Length == 0) return;
        foreach (var command in pending) {
          command.loadingModel.Token = CoreClient.AllocateCommandToken();
          command.CopyBindingFacts(command.loadingModel);
        }
        CoreClient.PutCommands(pending.Select(command => command.loadingModel).ToArray());
        foreach (var command in pending) {
          command.modelToken = command.loadingModel.Token;
          command.loadingModel = null;
        }
      } finally {
        for (var i = held.Count - 1; i >= 0; i--) System.Threading.Monitor.Exit(held[i].modelGate);
        System.Threading.Monitor.Exit(batchSealGate);
      }
    }

    /// <summary>Reads authenticated metadata in bounded batches while retaining command order and identities.</summary>
    internal static IEnumerable<CmdBean> WarmModelBatches(CmdBean[] commands) {
      for (var offset = 0; offset < commands.Length; offset += 64) {
        var count = Math.Min(64, commands.Length - offset);
        var tokens = commands.Skip(offset).Take(count).Select(command => command.ModelToken)
          .Where(token => token != 0).Distinct().ToArray();
        if (tokens.Length != 0) CoreClient.WarmCommandStates(tokens);
        for (var index = offset; index < offset + count; index++) yield return commands[index];
      }
    }

    /// <summary>Synchronizes changed public eligibility facts only when a binding changes.</summary>
    internal void SyncModelFacts() {
      lock (modelGate) {
        if (modelToken == 0) { SealModel(); return; }
        var value = Model;
        CopyBindingFacts(value);
        CoreClient.PutCommand(value);
      }
    }

    /// <summary>Copies source-owned kind and context rules; execution bodies never cross this boundary.</summary>
    private void CopyBindingFacts(CommandState value) {
      value.Id = Id;
      value.WhatEnum = (SearchCommandKind)WhatEnum;
      value.IsUseForLastWindow = IsUseForLastWindow;
      value.argRegexp = argRegexp;
      value.argRegexpNot = argRegexpNot;
      value.argRegexpMust = argRegexpMust;
      value.argRegexpMustNot = argRegexpMustNot;
      value.hasSearchArg = hasSearchArg;
      value.HasTitleRule = !string.IsNullOrEmpty(titleRegexp);
      value.HasContextRule = !string.IsNullOrWhiteSpace(titleRegexp) ||
        !string.IsNullOrWhiteSpace(titleRegexpNot) || !string.IsNullOrWhiteSpace(OnlyForProcessName);
      value.canArgs = canArgs;
      value.addIndex = addIndex;
      value.IsRegexpChild = F.regexpMap.ContainsKey(value.ChildName ?? "");
    }

    /// <summary>Initializes task key slots in one model update rather than mutating a remote array.</summary>
    public void EnsureEmptyKeys() {
      if (Model.Keys[0] != null) return;
      UpdateModel(value => {
        for (var i = 0; i < value.Keys.Length; i++) value.Keys[i] = new List<string>();
      });
    }

    /// <summary>Queues metadata cleanup; the finalizer never performs IPC or file access.</summary>
    ~CmdBean() {
      if (modelToken != 0) CoreClient.ReleaseCommand(modelToken);
    }

    [field: NonSerialized]
    internal event Action<CmdBean, string> SearchMetadataChanged;

    /// <summary>Marks loaded command metadata dirty without sending per-property IPC.</summary>
    private void SetSearchValue<T>(ref T field, T value,
        [System.Runtime.CompilerServices.CallerMemberName] string property = null) {
      if (EqualityComparer<T>.Default.Equals(field, value)) return;
      field = value;
      SearchMetadataChanged?.Invoke(this, property);
    }

    static CmdBean() {
      // 保证CmdBeanHandler初始化完成  避免报初始化异常
      var whats = Enum.GetNames(typeof(CmdWhatEnum));

      // 不参与排序的
      CmdWhatEnum[] nonIds = {
        CmdWhatEnum.ShowMsgBox,
        CmdWhatEnum.StatusBarTool,
        CmdWhatEnum.Input,
        CmdWhatEnum.HotkeyToJs,
      };
      var per = int.MaxValue / (whats.Length - nonIds.Length);
      var i = 0;


      foreach (var what in whats) {
        CmdWhatEnum t;
        Enum.TryParse(what, out t);
        if (!nonIds.Contains(t)) {
          idIndexs[t] = i++ * per;
          idIndexsOld[t] = idIndexs[t];
        }
      }
    }

    public CmdBean() {
    }

    #region 序列化

    // 反序列化
    [SecurityPermission(SecurityAction.Demand, SerializationFormatter = true)]
    public CmdBean(SerializationInfo info, StreamingContext context) {
      string serializedSourceName = null;
      bool hasHostSourceName = false;
      foreach (SerializationEntry entry in info) {
        switch (entry.Name) {
          case "IsContentItem":
            IsContentItem = (bool)entry.Value;
            break;
          case "ExecutionChild":
            executionChild = (string)entry.Value;
            break;
          case "HostSourceName":
            serializedSourceName = (string)entry.Value;
            hasHostSourceName = true;
            break;
          case "NameOrigin":
            // Name reparses the host source; cached Core metadata cannot restore source authority.
            break;
          case "NameNonHide":
            NameNonHide = (string)entry.Value;
            break;
          case "Name":
            Name = (string)entry.Value;
            break;
          case "IsNotChangeUI":
            IsNotChangeUI = (bool)entry.Value;
            break;
          case "Crontab":
            Crontab = (string)entry.Value;
            break;
          case "isNotAutoClose":
            isNotAutoClose = (bool)entry.Value;
            break;
          case "noArg":
            noArg = (bool)entry.Value;
            break;
          case "doc":
            doc = (string)entry.Value;
            break;
          case "canArgs":
            canArgs = (bool)entry.Value;
            break;
          case "canArgOld":
            canArgOld = (bool)entry.Value;
            break;
          case "FilePath":
            FilePath = (string)entry.Value;
            break;
          case "titleRegexp":
            titleRegexp = (string)entry.Value;
            break;
          case "titleRegexpNot":
            titleRegexpNot = (string)entry.Value;
            break;
          case "argRegexpMust":
            argRegexpMust = (string)entry.Value;
            break;
          case "argRegexp":
            argRegexp = (string)entry.Value;
            break;
          case "argRegexpMustNot":
            argRegexpMustNot = (string)entry.Value;
            break;
          case "argRegexpNot":
            argRegexpNot = (string)entry.Value;
            break;
          case "Executor":
            Executor = (string)entry.Value;
            break;
          case "WhatEnum":
            WhatEnum = (CmdWhatEnum)entry.Value;
            break;
          case "IcoString":
            IcoString = (string)entry.Value;
            break;
          case "RegionName":
            RegionName = (string)entry.Value;
            break;
          case "Lang":
            Lang = (string)entry.Value;
            break;
          case "hasSearchArg":
            hasSearchArg = (bool)entry.Value;
            break;
          case "Priority":
            Priority = (short)entry.Value;
            break;
          case "Tips":
            Tips = (string)entry.Value;
            break;
          case "Tip":
            Tip = (string)entry.Value;
            break;
          case "IsContinuousInput":
            IsContinuousInput = (bool)entry.Value;
            break;
          case "OnlyForProcessName":
            OnlyForProcessName = (string)entry.Value;
            break;
          case "IsUseForLastWindow":
            IsUseForLastWindow = (bool)entry.Value;
            break;
          case "IsInAndJscmd":
            IsInAndJscmd = (bool)entry.Value;
            break;
          case "CanEndSpace":
            CanEndSpace = (bool)entry.Value;
            break;
          case "CanEndDoubleSpace":
            CanEndDoubleSpace = (bool)entry.Value;
            break;
        }
      }
      // Old caches stored a Core display name as Name; reload those definitions from source.
      if (!hasHostSourceName || !string.Equals(serializedSourceName, sourceName, StringComparison.Ordinal) ||
          !string.Equals(executionChild ?? "", Regex.Match(sourceName ?? "", "(?<=\\[).+(?=\\])").Value,
            StringComparison.Ordinal))
        throw new SerializationException("Command cache lacks a valid host-owned name.");
    }

    public void GetObjectData(SerializationInfo info, StreamingContext context) {
      info.AddValue("IsContentItem", IsContentItem);
      info.AddValue("Name", SourceName);
      info.AddValue("HostSourceName", SourceName);
      info.AddValue("ExecutionChild", executionChild);
      info.AddValue("NameOrigin", NameOrigin);
      info.AddValue("NameNonHide", NameNonHide);
      info.AddValue("IsNotChangeUI", IsNotChangeUI);
      info.AddValue("Crontab", Crontab);
      info.AddValue("isNotAutoClose", isNotAutoClose);
      info.AddValue("noArg", noArg);
      info.AddValue("doc", doc);
      info.AddValue("canArgs", canArgs);
      info.AddValue("canArgOld", canArgOld);
      info.AddValue("FilePath", FilePath);
      info.AddValue("titleRegexp", titleRegexp);
      info.AddValue("argRegexpMust", argRegexpMust);
      info.AddValue("argRegexp", argRegexp);
      info.AddValue("titleRegexpNot", titleRegexpNot);
      info.AddValue("argRegexpMustNot", argRegexpMustNot);
      info.AddValue("argRegexpNot", argRegexpNot);
      info.AddValue("Executor", Executor);
      info.AddValue("WhatEnum", WhatEnum);
      info.AddValue("IcoString", IcoString);
      info.AddValue("RegionName", RegionName);
      info.AddValue("Priority", Priority);
      info.AddValue("Lang", Lang);
      info.AddValue("hasSearchArg", hasSearchArg);
      info.AddValue("Tips", Tips);
      info.AddValue("Tip", Tip);
      info.AddValue("IsContinuousInput", IsContinuousInput);
      info.AddValue("OnlyForProcessName", OnlyForProcessName);
      info.AddValue("IsUseForLastWindow", IsUseForLastWindow);
      info.AddValue("IsInAndJscmd", IsInAndJscmd);
      info.AddValue("CanEndSpace", CanEndSpace);
      info.AddValue("CanEndDoubleSpace", CanEndDoubleSpace);
    }

    #endregion


    #region 属性

    public string NameSimple {
      get => Model.NameSimple;
      set => UpdateModel(model => model.NameSimple = value);
    } // xxx1 yyy2 ➞ xxx yyy
    public string NameLower {
      get => Model.NameLower;
      set => UpdateModel(model => model.NameLower = value);
    } // 全小写

    public string ChildName {
      get => Model.ChildName;
      set => UpdateModel(model => model.ChildName = value);
    } // 子命令
    public string ChildName1 {
      get => Model.ChildName1;
      set => UpdateModel(model => model.ChildName1 = value);
    } // [xxx  (第一个单词)
    public string Name1 {
      get => Model.Name1;
      set => UpdateModel(model => model.Name1 = value);
    } // xxx, ] xxx (第一个单词) 单个中文词拼音缩写
    public bool isOneZhWord {
      get => Model.isOneZhWord;
      set => UpdateModel(model => model.isOneZhWord = value);
    } // 单个中文词名
    public string NameOrigin {
      get => Model.NameOrigin;
      set => UpdateModel(model => model.NameOrigin = value);
    } // 原始名
    public string NameNonHide {
      get => Model.NameNonHide;
      set => UpdateModel(model => model.NameNonHide = value);
    }
    public string[] Words {
      get => Model.Words;
      set => UpdateModel(model => model.Words = value);
    } // 英文单词
    internal bool NeedsEncryptionPassword { get; set; }
    public string TipSearch { get; set; } //  ↑<<  ↓*
    public string TipSearchInfo { get; set; } //  ↑<<  ↓*


    /// <summary>
    /// xxx - yyy zzz ➞ xxx(主体) yyy(属性) zzz(属性)
    ///   1. 主体名(没有属性时为空)
    ///   2. 只匹配属性 没有匹配主体 ➞ 排到最后面
    /// </summary>
    public List<string> KeysWithoutProp {
      get => Model.KeysWithoutProp;
      set => UpdateModel(model => model.KeysWithoutProp = value);
    }

    /// <summary>
    /// xxx *yyy ➞ yyy为必须匹配的词
    ///   1. 必须要匹配的词
    ///   2. 没有匹配(必须匹配的词/方法名) ➞ 排到最后面
    /// </summary>
    public List<string> MustWords {
      get => Model.MustWords;
      set => UpdateModel(model => model.MustWords = value);
    }


    /// <summary>Host-owned child selector from the original command definition.</summary>
    internal string ExecutionChild => executionChild ?? "";

    /// <summary>Original host command name, independent of Core display metadata.</summary>
    internal string SourceName => sourceName;

    /// <summary>Original parsed key choices retained outside Core's catalog snapshots.</summary>
    internal string[][] ExecutionKeys => executionKeys?.Select(items => items?.ToArray()).ToArray() ??
      new string[30][];

    public string Name {
      get => Model.Name;
      set => SetName(value, true);
    }

    /// <summary>Parses display names without changing the execution target during alias updates.</summary>
    private void SetName(string value, bool updateExecutionBinding, string[] searchAliases = null) {
      if (value == null) return;
      CommandModelResponse parsed = null;
      var locale = Settings.Locale;
      UpdateModel(model => {
        parsed = CoreClient.ParseCommandName(new CommandModelRequest {
          Name = value, Kind = (int)WhatEnum, Types = F.types,
          SearchLocale = locale, SearchRuleVersion = SearchLocaleRules.CurrentVersion,
          WordsWithNum = F.WordsWithNum.ToArray(), RegexpNames = F.regexpMap.Keys.ToArray(),
          Synonyms = F.synonym, ExistingMustWords = model.MustWords?.ToArray(),
          ExistingKeysWithoutProp = model.KeysWithoutProp?.ToArray(),
          ExistingKeys = executionKeys?.Select(items => items?.ToArray()).ToArray() ??
            model.Keys.Select(items => items?.ToArray()).ToArray(),
          ExistingIsOneZhWord = model.isOneZhWord
        });
        model.SearchLocale = locale;
        model.SearchRuleVersion = SearchLocaleRules.CurrentVersion;
        model.SearchAliases = searchAliases;
        model.Name = parsed.Name;
        model.NameOrigin = parsed.NameOrigin;
        model.NameLower = parsed.NameLower;
        model.NameNonHide = parsed.NameNonHide;
        model.ChildName = parsed.ChildName;
        model.ChildName1 = parsed.ChildName1;
        model.Name1 = parsed.Name1;
        model.isOneZhWord = parsed.IsOneZhWord;
        model.Words = parsed.Words;
        model.KeysWithoutProp = parsed.KeysWithoutProp?.ToList();
        model.MustWords = parsed.MustWords?.ToList();
        model.Keys = parsed.Keys.Select(items => items?.ToList()).ToArray();
        model.Priority = parsed.Priority;
      });
      if (updateExecutionBinding) {
        sourceName = value;
        executionChild = Regex.Match(value, "(?<=\\[).+(?=\\])").Value;
        executionKeys = parsed.Keys.Select(items => items?.ToArray()).ToArray();
      }
    }

    /// <summary>Updates the searchable name while retaining the original execution binding.</summary>
    internal void SetLocalizedName(string value, string englishName = null, IEnumerable<string> legacyAliases = null) {
      if (string.IsNullOrWhiteSpace(value)) return;
      var locale = Settings.Locale;
      var aliases = new List<string>();
      if (locale != "zh-CN" && locale != "en" && !string.IsNullOrWhiteSpace(englishName) &&
          !string.Equals(value, englishName, StringComparison.Ordinal)) aliases.Add(englishName);
      if (legacyAliases != null) foreach (var alias in legacyAliases) {
        if (!string.IsNullOrWhiteSpace(alias) && !string.Equals(value, alias, StringComparison.Ordinal) &&
            !aliases.Contains(alias, StringComparer.Ordinal)) aliases.Add(alias);
      }
      var searchAliases = aliases.Count == 0 ? null : aliases.ToArray();
      var model = Model;
      if (string.Equals(model.Name, value, StringComparison.Ordinal) && model.SearchLocale == locale &&
          model.SearchRuleVersion == SearchLocaleRules.CurrentVersion &&
          (model.SearchAliases ?? Array.Empty<string>()).SequenceEqual(searchAliases ?? Array.Empty<string>(), StringComparer.Ordinal)) return;
      SetName(value, false, searchAliases);
    }

    /// <summary>Refreshes only locale-derived ranking facts for an existing host-owned command binding.</summary>
    internal void EnsureSearchProfile(string locale, int ruleVersion) {
      lock (modelGate) {
        var current = Model;
        if (current.SearchLocale == locale && current.SearchRuleVersion == ruleVersion) return;
        if (InventoryEntry != null) {
          UpdateModel(model => {
            model.SearchLocale = locale;
            model.SearchRuleVersion = ruleVersion;
          });
          return;
        }
        UpdateModel(model => {
          var parsed = CoreClient.ParseCommandName(new CommandModelRequest {
            Name = model.NameOrigin ?? model.Name, Kind = (int)WhatEnum, Types = F.types,
            SearchLocale = locale, SearchRuleVersion = ruleVersion,
            WordsWithNum = F.WordsWithNum.ToArray(), RegexpNames = F.regexpMap.Keys.ToArray(),
            Synonyms = F.synonym, ExistingMustWords = model.MustWords?.ToArray(),
            ExistingKeysWithoutProp = model.KeysWithoutProp?.ToArray(),
            ExistingKeys = executionKeys?.Select(items => items?.ToArray()).ToArray() ??
              model.Keys.Select(items => items?.ToArray()).ToArray(),
            ExistingIsOneZhWord = model.isOneZhWord
          });
          model.SearchLocale = locale;
          model.SearchRuleVersion = ruleVersion;
          model.Name1 = parsed.Name1;
          model.ChildName1 = parsed.ChildName1;
          model.isOneZhWord = parsed.IsOneZhWord;
        });
      }
    }

    /// <summary>Applies display-only configuration metadata without changing the execution binding.</summary>
    internal void SetConfiguredAlias(string value) {
      if (string.IsNullOrWhiteSpace(value)) value = null;
      if (value == null && configuredAlias == null) return;
      configuredAlias = value;
      SetLocalizedName(value ?? I18nResources.ScriptCommandName(FilePath, SourceName, ExecutionChild, Settings.Locale),
        I18nResources.ScriptCommandName(FilePath, SourceName, ExecutionChild, "en"));
    }

    /// <summary>
    /// 输入提示
    /// </summary>
    public string Tip {
      get => Model.Tip;
      set => UpdateModel(model => model.Tip = value);
    }

    /// <summary>
    /// 命令提示
    /// </summary>
    public string Tips {
      get => Model.Tips;
      set => UpdateModel(model => model.Tips = value);
    }

    /// <summary>
    /// 弹窗命令 同一 tag 只显示一个弹窗
    /// </summary>
    public string Tag { get; set; }

    /// <summary>
    /// 优先级 限于同 Lang
    ///   命令名中:
    ///     有一个  ↑  ➞ +1
    ///     有一个  ↓  ➞ -1
    /// </summary>
    public short Priority {
      get => Model.Priority;
      set => UpdateModel(model => model.Priority = value);
    }


    /// <summary>
    /// 语言
    /// js 单种
    /// java|py 多种
    /// </summary>
    public string Lang {
      get => Model.Lang;
      set => UpdateModel(model => model.Lang = value);
    }

    private bool searchhasSearchArg;
    public bool hasSearchArg {
      get => searchhasSearchArg;
      set => SetSearchValue(ref searchhasSearchArg, value);
    }

    /// <summary>
    /// 查询中的数值
    /// </summary>
    public double? d { get; set; }

    public double? d2 { get; set; }
    public Dictionary<int, string> ds { get; set; } // xx2 88 ➞ 2: 88

    /// <summary>
    /// xx1 yy2 ➞ 是否匹配对应关键字
    /// </summary>
    public List<string>[] Keys {
      get => Model.Keys;
    }

    private string[] has;
    private int[] matchIndexes;

    /// <summary>Allocates invocation match slots only for a displayed or executed command.</summary>
    public string[] Has {
      get => has ?? (has = new string[30]);
    }

    /// <summary>Allocates invocation positions only when command execution needs them.</summary>
    public int[] hasIndex {
      get => matchIndexes ?? (matchIndexes = Enumerable.Repeat(-1, 30).ToArray());
    }

    public HashSet<string> keysNoIndex { get; set; }

    /// <summary>
    /// 代码块
    /// </summary>
    public string RegionName { get; set; }


    /// <summary>
    /// 可连续输入 保持辅助键按下
    /// </summary>
    public bool IsContinuousInput { get; set; }

    public bool IsInAndJscmd { get; set; }
    private HashSet<string> searchKeywordsMatch;
    public HashSet<string> KeywordsMatch {
      get => searchKeywordsMatch;
      set => searchKeywordsMatch = value;
    }
    public bool CanEndSpace { get; set; }
    public bool CanEndDoubleSpace { get; set; }


    private CmdWhatEnum whatEnum;

    /// <summary>
    /// 类别
    /// </summary>
    public CmdWhatEnum WhatEnum {
      get { return whatEnum; }
      set {
        whatEnum = value;
        Id = GetId(whatEnum);
        SearchMetadataChanged?.Invoke(this, nameof(WhatEnum));
      }
    }

    /// <summary>
    /// 执行者
    /// </summary>
    public string Executor { get; set; }

    // 仅供开机 system-init 监督任务关联 JavaScript 完成回执。
    public string SystemInitRunId { get; set; }

    public string Search { get; set; }

    // let a = str.int + 1
    //               └── argStrEnd = ' + 1' 
    public string wordsMatch { get; set; }
    // 正则3      zz: 3
    public Dictionary<string, int> indexMatchBySearch { get; set; }
    // sl 3 sj 4 ➞ sl:3, sj:4
    public Dictionary<string, string> numbersBySearch { get; set; }


    /// <summary>
    /// 命令批次 
    /// 记录命令添加到Search的批次
    /// </summary>
    private ushort searchaddIndex;
    public ushort addIndex {
      get => searchaddIndex;
      set => SetSearchValue(ref searchaddIndex, value);
    }

    //public int UseCount { get; set; }

    /// <summary>
    /// 字符图标
    /// </summary>
    public string IcoString {
      get => ContentBinding?.IconGlyph ?? Model.IcoString;
      set => UpdateModel(model => model.IcoString = value);
    }

    /// <summary>
    /// 命令所属进程名  为空将匹配所有进程 没有exe后缀 (支持正则)
    /// </summary>
    private string searchOnlyForProcessName;
    public string OnlyForProcessName {
      get => searchOnlyForProcessName;
      set => SetSearchValue(ref searchOnlyForProcessName, value);
    }

    /// <summary>
    /// 命令在匹配的标题显示 (支持正则)
    /// </summary>
    private string searchtitleRegexp;
    public string titleRegexp {
      get => searchtitleRegexp;
      set => SetSearchValue(ref searchtitleRegexp, value);
    }

    /// <summary>
    /// 命令在匹配的标题显示 (支持正则) 排除
    /// </summary>
    private string searchtitleRegexpNot;
    public string titleRegexpNot {
      get => searchtitleRegexpNot;
      set => SetSearchValue(ref searchtitleRegexpNot, value);
    }

    /// <summary>
    /// 参数严格匹配 for In (支持正则)
    /// </summary>
    private string searchargRegexpMust;
    public string argRegexpMust {
      get => searchargRegexpMust;
      set => SetSearchValue(ref searchargRegexpMust, value);
    }
    /// <summary>
    /// 参数严格匹配 for In (支持正则) 排除
    /// </summary>
    private string searchargRegexpMustNot;
    public string argRegexpMustNot {
      get => searchargRegexpMustNot;
      set => SetSearchValue(ref searchargRegexpMustNot, value);
    }

    /// <summary>
    /// 参数优先匹配 for In (支持正则)
    /// </summary>
    private string searchargRegexp;
    public string argRegexp {
      get => searchargRegexp;
      set => SetSearchValue(ref searchargRegexp, value);
    }

    /// <summary>
    /// 参数优先匹配 for In (支持正则) 排除
    /// </summary>
    private string searchargRegexpNot;
    public string argRegexpNot {
      get => searchargRegexpNot;
      set => SetSearchValue(ref searchargRegexpNot, value);
    }

    /// <summary>
    /// 命令所在文件路径
    /// </summary>
    public string FilePath { get; set; }

    /// <summary>
    /// 编辑命令事件
    /// </summary>
    public event EventHandler EditEven;

    /// <summary>
    /// 能否输入参数
    /// </summary>
    private bool searchCanArgs;
    public bool canArgs {
      get => searchCanArgs;
      set => SetSearchValue(ref searchCanArgs, value);
    }
    public bool isManualCanArgs;

    /// <summary>
    /// 无参数时使用老的参数
    /// </summary>
    public bool canArgOld;

    /// <summary>
    /// 没有参数
    /// </summary>
    public bool noArg;

    /// <summary>
    /// 文档(xx ➞ xxx)
    /// </summary>
    public string doc {
      get => Model.Doc;
      set => UpdateModel(model => model.Doc = value);
    }

    /// <summary>
    /// 命令被选中触发
    /// </summary>
    public event EventHandler OnSelected;

    /// <summary>
    /// 命令是否显示
    /// </summary>
    public Func<bool> IsVisible;

    /// <summary>
    /// 不是从命令窗口运行
    /// </summary>
    public bool IsRunFromHide;

    public bool IsRunFromClick;

    private bool searchIsUseForLastWindow;
    public bool IsUseForLastWindow {
      get => searchIsUseForLastWindow;
      set => SetSearchValue(ref searchIsUseForLastWindow, value);
    }

    /// <summary>
    /// 命令不是人为输入  不用跟输入界面交互(执行时不会关闭命令窗口)
    /// 例如: 弹窗命令|定时任务命令 不会关闭命令输入窗口
    /// </summary>
    public bool IsNotChangeUI { get; set; }

    /// <summary>
    /// 如: 定时执行
    /// </summary>
    public bool IsAuto { get; set; }

    public string Arguments { get; set; }


    /// <summary>
    /// 命令执行是否伴随提示音
    /// </summary>
    public bool hasSound { get; set; }

    /// <summary>
    /// 定时标识
    /// </summary>
    public String Crontab { get; set; }

    /// <summary>
    /// 是否自动关闭显示的窗口
    /// </summary>
    public bool isNotAutoClose { get; set; }

    #endregion


    public static void resetIdIndex(CmdWhatEnum what) {
      idIndexs[what] = idIndexsOld[what];
    }

    static ConcurrentDictionary<CmdWhatEnum, int> idIndexs = new ConcurrentDictionary<CmdWhatEnum, int>();
    static ConcurrentDictionary<CmdWhatEnum, int> idIndexsOld = new ConcurrentDictionary<CmdWhatEnum, int>();

    static int GetId(CmdWhatEnum what) {
      return idIndexs.ContainsKey(what) ? idIndexs.AddOrUpdate(what, 1, (_, id) => id + 1) - 1 : 0;
    }

    public int Id { get; private set; }

    public override int GetHashCode() {
      return Id.GetHashCode();
    }


    [NonSerialized] public bool isInvalid; // 失效

    #region 方法

    /// <summary>
    /// 运行命令
    /// </summary>
    /// <returns></returns>
    public ResultBean Run(Runner.Handler callback = null) {
      try {
        return CmdBeanHandler.Run(this, callback);
      } catch (Exception e) {
        Log.Error(e);
        return null;
      }
    }


    /// <summary>
    /// 编辑命令
    /// </summary>
    public void Edit() {
      EditEven?.Invoke(this, null);
    }

    /// <summary>
    /// 选中命令
    /// </summary>
    public void Select() {
      if (InventoryEntry != null) return;
      if (ScriptConfigurationService.SelectionBlocked(this, SelectAfterAuthorization)) return;
      SelectAfterAuthorization();
    }
    private void SelectAfterAuthorization() {
      OnSelected -= OnSelected_Default;
      OnSelected += OnSelected_Default;
      OnSelected?.Invoke(this, null);
    }

    string tip_;

    public void OnSelected_Default(object sender, EventArgs e) {
      if (tip_ == null) {
        tip_ = Tip ?? "";
      }
      if (WhatEnum == CmdWhatEnum.Shortcut ||
          WhatEnum == CmdWhatEnum.Js ||
          WhatEnum == CmdWhatEnum.Clipboard ||
          WhatEnum == CmdWhatEnum.Focus ||
          WhatEnum == CmdWhatEnum.Tool
      ) {
        if (!string.IsNullOrWhiteSpace(App.mainWindow.cmdString) && string.IsNullOrWhiteSpace(Search)) {
          Search = App.mainWindow.cmdString;
        }
        CmdBeanHandler.handleHas(this);
        Tip = tip_ + ' ' + wordsMatch;
        if(!string.IsNullOrWhiteSpace(wordsMatch)) {
          App.mainWindow.setCmdTip("　"+IconFont.checkCircle+" "+Tip.TrimStart(), isSelectionTip: true);
        } else {
          if(!string.IsNullOrWhiteSpace(Tip)) {
            App.mainWindow.setCmdTip("　"+Tip.TrimStart(), isSelectionTip: true);
          }
        }
      } else if(whatEnum == CmdWhatEnum.Link){
        var url = loader.Link.Read(Executor);
        var max = 60;
        if(url.Length>max+3) url = url.Sub(0, max)+"...";

        App.mainWindow.setCmdTip("　"+url, isSelectionTip: true);
        return ;
      }else if(whatEnum == CmdWhatEnum.PathCmd){
        App.mainWindow.setCmdTip("　"+Tips, isSelectionTip: true);
        return ;
      }
      var tips = Tips;

      if(!string.IsNullOrWhiteSpace(doc)) {
        if(string.IsNullOrWhiteSpace(tips)) {
          tips = "";
        }

        tips += "\n'\n"+doc+"\n'";
      }

      if (!tips.IsNullOrEmpty() && Regex.IsMatch(tips, "[^\\s\n\r]+")) {
        utils.Runner.ThreadUI(App.mainWindow, () => {
          App.mainWindow.ResultHandler(new ResultBean() {
            Title = $"{IcoString} {NameSimple ?? Name}",
            IsLaterDisplay = true,
            Info = "   " + Regex.Replace(Regex.Replace(tips, @"^\s*(\r?\n|\r(?!\n))", ""), @"(\r?\n|\r(?!\n))",
              "\n   "),       
            Tag = "cmdTip",
          });
        });
      }
    }

    /// <summary>
    /// 命令是否可编辑
    /// </summary>
    public bool isEditable() {
      return EditEven != null;
    }

    #endregion

    public int CompareTo(object obj) {
      var other = (CmdBean)obj;
      if (F.isSameLang(this, other) && Priority != other.Priority) {
        return Priority > other.Priority ? -1 : 1;
      }

      return Id.CompareTo(other.Id);
    }


    // public bool Equals(CmdBean other) {
    //   // if (isInvalid) {
    //   //   return true; //  → 失效命令在search被过滤
    //   // }
    //
    //   return other != null && Id == other.Id;
    // }
  }
}
