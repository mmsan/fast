using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;
using System.Text.RegularExpressions;
using fast.cmds;
using ServiceStack.Common;
using System.Data.Common;
using System.Windows.Markup;
using System.Threading;
using fast.common.utils;
using JiebaNet.Segmenter.Common;

namespace fast.loader {
  // <summary>
  // InputHelper.cs
  // </summary>
  [Loader]
  public class Input {
    private static readonly object initLock = new object();
    private static Dictionary<int, CmdBean> childNameBindings = new Dictionary<int, CmdBean>();
    /// <summary>Rebuilds one input script, including its host-owned JS execution aliases.</summary>
    internal static void ReloadFile(string file) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      lock (initLock) {
        childNameBindings = new Dictionary<int, CmdBean>();
        foreach (var command in mCmds.Concat(mCmdsForJscmd).Where(c => string.Equals(c.FilePath, file, StringComparison.OrdinalIgnoreCase))) command.isInvalid = true;
        mCmds.RemoveAll(c => string.Equals(c.FilePath, file, StringComparison.OrdinalIgnoreCase));
        mCmdsForJscmd.RemoveAll(c => string.Equals(c.FilePath, file, StringComparison.OrdinalIgnoreCase));
        cmdsOfFile.Remove(file);
        Search.Default().Refresh(true);
        if (File.Exists(file)) {
          var commands = GetCmd(new FileInfo(file), out _, true);
          Search.Default().Add(commands);
          var aliases = CmdBean.WarmModelBatches(commands.Where(c => c.IsInAndJscmd).ToArray()).Select(CreateJsAlias).ToList();
          mCmdsForJscmd.AddRange(aliases); Search.Default().Add(aliases);
        }
        ShiftSpace.clearTabPostions();
        SyncChildNameBindings();
      }
    }

    private static CmdBean CreateJsAlias(CmdBean cmd) {
      var alias = new CmdBean {
        Name = cmd.SourceName, IsInAndJscmd = true, FilePath = cmd.FilePath, IcoString = IconFont.js,
        WhatEnum = CmdWhatEnum.Js, Executor = cmd.Executor, OnlyForProcessName = cmd.OnlyForProcessName,
        IsUseForLastWindow = cmd.IsUseForLastWindow, titleRegexp = cmd.titleRegexp, Crontab = cmd.Crontab,
        Tip = cmd.Tip, Tips = cmd.Tips, doc = cmd.doc, canArgs = cmd.canArgs
      };
      alias.SetLocalizedName(cmd.Name,
        I18nResources.ScriptCommandName(cmd.FilePath, cmd.SourceName, cmd.ExecutionChild, "en"));
      alias.EditEven += Cmd_EditEven; return alias;
    }

    /// <summary>
    /// key：pinyin   value：cmd
    /// </summary>
    public static List<CmdBean> mCmds = new List<CmdBean>();

    public static List<CmdBean> mCmdsForJscmd = new List<CmdBean>();

    public static Dictionary<string, List<CmdBean>> cmdsOfFile = new Dictionary<string, List<CmdBean>>();

    public static void Init() {
      using var packageRead = ScriptPackageHostBarrier.Read();
      lock (initLock) {
        if (!inDirs.Any()) return;
        childNameBindings = new Dictionary<int, CmdBean>();
        mCmds.Clear();
        mCmdsForJscmd.Clear();
        cmdsOfFile.Clear();
        var nameCache = AppUpdates.MeasureStartup("input-name-cache-open", () => FastBroker.CoreClient.BeginNameParseCache(
          Path.Combine(App.binDirectory, "data", "input-name-parse-v1.gz"), Settings.Locale));
        var deferIndexWarmup = Search.DeferIndexWarmup;
        Search.DeferIndexWarmup = true;
        try {
          AppUpdates.MeasureStartup("input-files", InitJsFiles);

          AppUpdates.MeasureStartup("input-js-aliases", () => {
            mCmdsForJscmd = mCmds.FindAll(v => v.IsInAndJscmd).ToList();
            if (mCmdsForJscmd.Count > 0) {
              mCmdsForJscmd = CmdBean.WarmModelBatches(mCmdsForJscmd.ToArray()).Select(cmd => {
                var cmdBean = new CmdBean {
                  Name = cmd.SourceName,
                  IsInAndJscmd = true,
                  FilePath = cmd.FilePath,
                  IcoString = IconFont.js,
                  WhatEnum = CmdWhatEnum.Js,
                  Executor = cmd.Executor,
                  OnlyForProcessName = cmd.OnlyForProcessName,
                  IsUseForLastWindow = cmd.IsUseForLastWindow,
                  titleRegexp = cmd.titleRegexp,
                  Crontab = cmd.Crontab,
                  Tip = cmd.Tip,
                  Tips = cmd.Tips,
                  doc=cmd.doc,
                  canArgs = cmd.canArgs,
                };
                cmdBean.SetLocalizedName(cmd.Name,
                  I18nResources.ScriptCommandName(cmd.FilePath, cmd.SourceName, cmd.ExecutionChild, "en"));
                cmdBean.EditEven += Cmd_EditEven;
                return cmdBean;
              }).ToList();
              Search.Default().Add(mCmdsForJscmd);
            }
          });
        } finally {
          try { AppUpdates.MeasureStartup("input-name-cache-close", nameCache.Dispose); }
          finally { Search.DeferIndexWarmup = deferIndexWarmup; }
        }
        AppUpdates.MeasureStartup("input-child-bindings", SyncChildNameBindings);
        if (!deferIndexWarmup) AppUpdates.MeasureStartup("input-index-warm", Search.Default().WarmIndexes);
      }
    }

    /// <summary>Synchronizes input membership once after loading, retaining only host execution bindings.</summary>
    private static void SyncChildNameBindings() {
      childNameBindings = new Dictionary<int, CmdBean>();
      var bindings = mCmds.ToDictionary(command => command.ModelToken);
      FastBroker.CoreClient.SetChildNameMembers(mCmds.Select(command => command.ModelToken).ToArray(),
        System.Globalization.CultureInfo.CurrentCulture.Name);
      childNameBindings = bindings;
    }

    /// <summary>Maps bounded Core selections without scanning or materializing the input catalog.</summary>
    public static CmdBean[] FindChildNameCommands(string[] keys) {
      Dictionary<int, CmdBean> bindings;
      if (!Monitor.TryEnter(initLock)) return Array.Empty<CmdBean>();
      try { bindings = childNameBindings; }
      finally { Monitor.Exit(initLock); }
      if (bindings.Count == 0) return Array.Empty<CmdBean>();
      var tokens = FastBroker.CoreClient.FindChildNames(keys);
      if (!Monitor.TryEnter(initLock)) return Array.Empty<CmdBean>();
      try {
        if (!ReferenceEquals(bindings, childNameBindings) || tokens.Any(token => !bindings.ContainsKey(token)))
          return Array.Empty<CmdBean>();
        return tokens.Select(token => bindings[token]).ToArray();
      } finally { Monitor.Exit(initLock); }
    }

    /// <summary>Returns complete bindings only; editor queries never wait for startup loading.</summary>
    public static CmdBean[] GetCommandsSnapshot() {
      if (!Monitor.TryEnter(initLock)) return Array.Empty<CmdBean>();
      try { return mCmds.ToArray(); }
      finally { Monitor.Exit(initLock); }
    }

    public static int Count() {
      return mCmds.Count;
    }

    public static void Refresh() {
      using var packageRead = ScriptPackageHostBarrier.Read();
      lock (initLock) {
        if (!inDirs.Any()) return;
        foreach (var cmdBean in mCmds) {
          cmdBean.isInvalid = true;
        }

        foreach (var v in mCmdsForJscmd) {
          v.isInvalid = true;
        }

        CmdBean.resetIdIndex(CmdWhatEnum.In);
        ShiftSpace.clearTabPostions();

        Init();
      }
    }

    #region init

    public static DirectoryInfo inDir => new DirectoryInfo(System.IO.Path.Combine(Settings.NodeProjectRoot, "input"));
    public static IEnumerable<DirectoryInfo> inDirs => Settings.GetNodeProjectDirectories("input");

    /// <summary>Loads both Node input libraries in relative-path order with separate caches.</summary>
    private static void InitJsFiles() {
      //读取文件信息
      var cacheRoot = Path.Combine(App.binDirectory, "data", "in");
      Directory.CreateDirectory(cacheRoot);
      var allowCache = AppUpdates.MeasureStartup("input-license-cache", LicenseRuntime.CanUseCommandCache);
      foreach (var legacyCache in new DirectoryInfo(cacheRoot).GetFiles()) legacyCache.Delete();
      var directories = inDirs.ToArray();
      var oldCacheFiles = new Dictionary<string, HashSet<string>>();
      foreach (var inDirectory in directories) {
        var dataDir = Path.Combine(cacheRoot, Settings.GetNodeProjectName(inDirectory.FullName));
        Directory.CreateDirectory(dataDir);
        oldCacheFiles[dataDir] = new HashSet<string>(
          new DirectoryInfo(dataDir).GetFiles().Select(v => v.Name));
      }

      foreach (var file in Js.GetOrderedScriptFiles(directories)) {
        if (file.DirectoryName.Contains("comma") || file.DirectoryName.Contains("semicolon")) {
          continue;
        }

        // data/in ➞ 反序列号
        var resourcePath = Path.ChangeExtension(file.FullName, ".i18n.yml");
        var cacheKey = typeof(CmdBean).Assembly.GetName().Name + "-3-" + Settings.Locale + "-" + MD5Code.GetMD5HashFromFile(file.FullName)
          + (File.Exists(resourcePath) ? "-" + MD5Code.GetMD5HashFromFile(resourcePath) : "");
        var dataDir = Path.Combine(cacheRoot, Settings.GetNodeProjectName(file.FullName));
        var dataFilePath = Path.Combine(dataDir, cacheKey);
        oldCacheFiles[dataDir].Remove(cacheKey);
        if (allowCache && new FileInfo(dataFilePath).Exists) {
          bool isChangedPath = false;
          try {
            using (FileStream fs = File.Open(dataFilePath, FileMode.Open)) {
              BinaryFormatter bf = new BinaryFormatter();
              var ls = (List<CmdBean>)bf.Deserialize(fs);

              foreach (var cmd in ls) {
                if (cmd.FilePath != file.FullName) {
                  isChangedPath = true;
                  break;
                }

                cmd.SetLocalizedName(I18nResources.ScriptCommandName(file.FullName, cmd.SourceName, cmd.ExecutionChild, Settings.Locale),
                  I18nResources.ScriptCommandName(file.FullName, cmd.SourceName, cmd.ExecutionChild, "en"));
                mCmds.Add(cmd);
                if (!cmdsOfFile.ContainsKey(cmd.FilePath)) {
                  cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
                }

                cmd.EditEven += Cmd_EditEven;
              }
            }

            if (!isChangedPath) {
              continue;
            }
          } catch (Exception e) {
            Log.Error(I18n.TLong(new Dictionary<string, string> {
              ["ko"] = "in 역직렬화 실패", ["en"] = "in deserialization failed", ["zh-CN"] = "in 反序列化失败",
              ["zh-TW"] = "in 反序列化失敗", ["es"] = "Error de deserialización de in",
              ["ja"] = "in の逆シリアル化に失敗しました", ["de"] = "in-Deserialisierung fehlgeschlagen",
              ["fr"] = "Échec de la désérialisation de in"
            }) + ":\n" + e);
          }
        }

        var cmds = GetCmd(file);


        // 序列号 ➞ data/in
        using (FileStream fs = File.Create(dataFilePath)) {
          BinaryFormatter bf = new BinaryFormatter();
          bf.Serialize(fs, cmds);
        }
      }

      foreach (var cache in oldCacheFiles) {
        foreach (var v in cache.Value) {
          new FileInfo(Path.Combine(cache.Key, v)).Delete();
        }
      }

      AppUpdates.MeasureStartup("input-license-cache-commit", LicenseRuntime.CommitCommandCache);
      AppUpdates.MeasureStartup("input-commands-add", () => Search.Default().Add(mCmds));
    }

    private static List<CmdBean> GetCmd(FileInfo file) {
      return GetCmd(file, out _, true);
    }

    public static List<CmdBean> GetCmd(FileInfo file, out bool isChanged, bool isInit = false) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      if (isInit) {
        isChanged = true;
      } else {
        isChanged = false;
      }

      var cmds = new List<CmdBean>();

      var cmd = new CmdBean {
        Name = "",
        FilePath = file.FullName,
        IcoString = IconFont.code,
        WhatEnum = CmdWhatEnum.In,
        doc = "",
        Executor = file.FullName,
        IsUseForLastWindow = true,
        canArgs = true,
        Tips = "",
      };
      var parentCommand = cmd;



      cmd.EditEven += Cmd_EditEven;
      var encode = EncodingType.GetType(file.FullName);

      using (var sourceReader = new StreamReader(file.FullName, encode)) {
        var source = sourceReader.ReadToEnd();
        var commandHeader = ScriptFeatureMetadata.ReadCommandHeader(source);
        using var streamReader = new StringReader(source);
        string input;
        // Command metadata may precede main across declarations; prose stays adjacent to its /// label.
        var isStartReadCmd = false;
        var isStartReadDefaultCmd = false;
        var isEmptyStart = true;
        var isStartDefault = false; // switch default
        var hasDefaultCode = false;
        var isStartChild = false;
        var isStartMain = false;
        string regionName = null;
        string regionName2 = null;
        var spaceBeforeSwitchString = ""; // 空格+case
        var spaceBeforeCaseString = ""; // 空格+case
        var count = 0;
        bool hasBodyLast = false;
        bool hasNonEmptyLineChild = false;
        CmdBean lastChild = null;
        List<CmdBean> empties = new List<CmdBean>(); // 共用属性
        List<CmdBean> emptiesByBody = new List<CmdBean>(); // 共用 body
        bool isOverLastChild=false;
        StringBuilder body = new StringBuilder();
        List<CmdBean> cmdsSameBody = new List<CmdBean>();
        string lastInput = ""; // 非空 非注释
        int indexChild = -1;
        bool isEndMain = false;
        int row = 0;
        int indexLastDoc = -1;
        bool hasD1Main = false;
        bool hasD2Main = false;
        while ((input = streamReader.ReadLine()) != null) {
          row++;
          if (Regex.IsMatch(input, @"^\s*//\s*@(id|i18n|config|label|desc)(?:\s|$)")) continue;
          if (isEmptyStart && input.IsNullOrEmpty()) {
            continue;
          }

          isEmptyStart = false;
          bool isDoc = false;
          if ((!isStartChild || isStartDefault) &&
              (commandHeader == null || isStartMain || isStartDefault || commandHeader.DescriptionLines.Contains(row))) {
            if (Regex.IsMatch(input, "^\\s*//.* ?➞")) {
              isDoc=getDoc(input, cmd, indexLastDoc==row-1);
              indexLastDoc = row;
            }
          }

          var isComment = Regex.IsMatch(input, "^\\s*//.*");
          if (isComment) {
            var trim = input.Trim();
            if (Regex.IsMatch(trim, @"^//\s*@?region\s+")) {
              trim = Regex.Replace(trim, @"^//\s*@?region\s+", "");
              trim = Regex.Replace(trim, @"\-{2,}", "");
              if (regionName != null) {
                regionName2 = trim;
              } else {
                regionName = trim;
              }
            } else if (Regex.IsMatch(trim, @"^//\s*@?endregion(?:\s|$)")) {
              if (regionName2 != null) {
                regionName2 = null;
              } else {
                regionName = null;
              }
            }
          }


          var isHeadComment = isComment &&
            (commandHeader != null ? commandHeader.Contains(row) : !isStartReadCmd);
          var isHeadDefaultComment = isComment && isStartDefault && !isStartReadDefaultCmd;
          if (isHeadComment || isHeadDefaultComment) {
            if (Regex.IsMatch(input, "^\\s*///\\s*")) { // name
              cmd.Name = Regex.Replace(input, "^\\s*///\\s*", "") + " " + cmd.SourceName;
              if (cmd.SourceName.Contains(F.ftypesStr)) {
                cmd.Name = cmd.SourceName.ReplaceAll(F.ftypesStr, F.GetTypes());
              }

              cmd.Name = cmd.SourceName.Trim();
            } else if (Regex.IsMatch(input, "^\\s*//\\s*>>(?!>)\\s*")) { // process
              cmd.OnlyForProcessName = Regex.Replace(input, "^\\s*//\\s*>>\\s*", "");
              cmd.IsUseForLastWindow = true;
            } else if (Regex.IsMatch(input, "^\\s*//\\s*!>>>\\s*")) { // → !title
              cmd.titleRegexpNot = Regex.Replace(input, "^\\s*//\\s*!>>>\\s*", "").Trim();
              // js java cs c#...
              F.FormatCmdRegexp(cmd);
            } else if (Regex.IsMatch(input, "^\\s*//\\s*>>>\\s*")) { // → title
              cmd.titleRegexp = Regex.Replace(input, "^\\s*//\\s*>>>\\s*", "").Trim();
              // js java cs c#...
              F.FormatCmdRegexp(cmd);
              cmd.IsUseForLastWindow = true;
            } else if (Regex.IsMatch(input, "^\\s*//\\s*!<<<\\s*")) { // → arg
              var t = Regex.Replace(input, "^\\s*//\\s*!<<<\\s*", "").Trim();
              if (!string.IsNullOrWhiteSpace(t)) {
                cmd.argRegexpMustNot = t;
              }
            }else if (Regex.IsMatch(input, "^\\s*//\\s*<<<\\s*")) { // → arg
              var t = Regex.Replace(input, "^\\s*//\\s*<<<\\s*", "").Trim();
              if (!string.IsNullOrWhiteSpace(t)) {
                cmd.argRegexpMust = t;
              }
            } else if (Regex.IsMatch(input, "^\\s*//\\s*!<<\\s*")) { // → arg
              var t = Regex.Replace(input, "^\\s*//\\s*!<<\\s*", "").Trim();
              if (!string.IsNullOrWhiteSpace(t)) {
                cmd.argRegexpNot = t;
              }
            }else if (Regex.IsMatch(input, "^\\s*//\\s*<<\\s*")) { // → arg
              var t = Regex.Replace(input, "^\\s*//\\s*<<\\s*", "").Trim();
              if (!string.IsNullOrWhiteSpace(t)) {
                cmd.argRegexp = t;
              }
            } else if (Regex.IsMatch(input, "^\\s*//\\s*@noArg\\s*")) { // → noArg
              cmd.canArgs = false;
              cmd.isManualCanArgs = true;
            } else if (Regex.IsMatch(input, "^\\s*//\\s*@canArgOld\\s*")) {
              cmd.canArgOld = true;
            } else if (Regex.IsMatch(input, "^\\s*//\\s*@cmd\\s*")) {
              cmd.IsInAndJscmd = true;
            } else if (Regex.IsMatch(input, "^\\s*//\\s*@tip(?:\\s+|$)")) {
              cmd.Tip = Regex.Replace(input, "^\\s*//\\s*@tip(?:\\s+|$)", "").Trim();
            } else if (!isDoc && (isHeadDefaultComment || commandHeader == null || commandHeader.DescriptionLines.Contains(row)) &&
                       !Regex.IsMatch(input, @"^\s*//\s*(language=|@?(?:region|endregion)\b)")) {
              var t = Regex.Replace(input, @"^\s*// ?", "");
              cmd.Tips += (string.IsNullOrWhiteSpace(cmd.Tips) ? "" : "\n") + t;
            }
          } else if (!isComment) {
            isStartReadCmd = true;
            if(isStartDefault) isStartReadDefaultCmd = true;
            if (!isStartChild) {
              body.Append(input);
              body.Append('\n');
            }
          }

          // Declarations before the real top-level main cannot start child/default parsing.
          if (commandHeader != null && row < commandHeader.MainLine) continue;

          var isStartCase = Regex.IsMatch(input, @"^\s*case\s*");
          if (isStartChild && !isStartCase && !string.IsNullOrWhiteSpace(input)) {
            if (lastChild != null) hasBodyLast = true;
            if (!isComment) hasNonEmptyLineChild = true;
          }

          // 读子命令
          // switch(child){...}
          if (isComment && isStartChild && cmds.Count > 0) {
            if (Regex.IsMatch(input, "^\\s*//.* ?➞")) {
              var lastCmd = cmds[cmds.Count - 1];
              isDoc=getDoc(input, lastCmd, indexLastDoc==row-1);
              indexLastDoc = row;
              if (!isChanged && lastCmd.doc != cmd.doc) {
                var hasSame = false;
                foreach (var cmdBean in cmdsOfFile[cmd.FilePath]) {
                  if (F.isSameCmd(cmdBean, lastCmd)) {
                    hasSame = true;
                    break;
                  }
                }

                if (!hasSame) {
                  isChanged = true;
                }
              }

              foreach (var e in emptiesByBody) {
                e.doc = lastCmd.doc;
              }
            }
          }


          if (!hasNonEmptyLineChild && isComment) {
            if (isStartChild) {
              // 子命令 >> process, >>> titleRegexp
              if (cmds.Count > 0) {
                var lastCmd = cmds[cmds.Count - 1];

                if (lastCmd.OnlyForProcessName == cmd.OnlyForProcessName &&
                    Regex.IsMatch(input, "^\\s*//\\s*>>(?!>)\\s*")) { // → process
                  lastCmd.OnlyForProcessName = Regex.Replace(input, "^\\s*//\\s*>>\\s*", "");
                  if (cmd.titleRegexp == lastCmd.titleRegexp) {
                    lastCmd.titleRegexp = null;
                  }

                  lastCmd.IsUseForLastWindow = true;
                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.OnlyForProcessName = lastCmd.OnlyForProcessName;
                      e.IsUseForLastWindow = true;
                      if (cmd.titleRegexp == lastCmd.titleRegexp) {
                        e.titleRegexp = null;
                      }
                    }
                  }
                } else if (Regex.IsMatch(input, "^\\s*//\\s*!>>>\\s*")) { // → !title
                  lastCmd.titleRegexpNot = Regex.Replace(input, "^\\s*//\\s*!>>>\\s*", "").Trim();
                  F.FormatCmdRegexp(lastCmd);
                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.titleRegexpNot = lastCmd.titleRegexpNot;
                    }
                  }
                }else if (Regex.IsMatch(input, "^\\s*//\\s*>>>\\s*")) { // → title
                  lastCmd.titleRegexp = Regex.Replace(input, "^\\s*//\\s*>>>\\s*", "").Trim();
                  F.FormatCmdRegexp(lastCmd);
                  lastCmd.IsUseForLastWindow = true;
                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.titleRegexp = lastCmd.titleRegexp;
                      e.IsUseForLastWindow = true;
                    }
                  }
                } else if (Regex.IsMatch(input, "^\\s*//\\s*!<<<\\s*")) { // !<<<
                  var t = Regex.Replace(input, "^\\s*//\\s*!<<<\\s*", "").Trim();
                  if (!string.IsNullOrWhiteSpace(t)) {
                    lastCmd.argRegexpMustNot = t;
                  } else {
                    lastCmd.argRegexpMustNot = null;
                  }

                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.argRegexpMustNot = lastCmd.argRegexpMustNot;
                    }
                  }
                }else if (Regex.IsMatch(input, "^\\s*//\\s*<<<\\s*")) { // <<<
                  var t = Regex.Replace(input, "^\\s*//\\s*<<<\\s*", "").Trim();
                  if (!string.IsNullOrWhiteSpace(t)) {
                    lastCmd.argRegexpMust = t;
                  } else {
                    lastCmd.argRegexpMust = null;
                  }

                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.argRegexpMust = lastCmd.argRegexpMust;
                    }
                  }
                } else if (Regex.IsMatch(input, "^\\s*//\\s*!<<\\s*")) { // !<<
                  var t = Regex.Replace(input, "^\\s*//\\s*!<<\\s*", "").Trim();
                  if (!string.IsNullOrWhiteSpace(t)) {
                    lastCmd.argRegexpNot = t;
                  } else {
                    lastCmd.argRegexpNot = null;
                  }

                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.argRegexpNot = lastCmd.argRegexpNot;
                    }
                  }
                }else if (Regex.IsMatch(input, "^\\s*//\\s*<<\\s*")) { // <<
                  var t = Regex.Replace(input, "^\\s*//\\s*<<\\s*", "").Trim();
                  if (!string.IsNullOrWhiteSpace(t)) {
                    lastCmd.argRegexp = t;
                  } else {
                    lastCmd.argRegexp = null;
                  }

                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.argRegexp = lastCmd.argRegexp;
                    }
                  }
                } else if (Regex.IsMatch(input, "^\\s*//\\s*@noArg\\s*")) { // → noArg
                  lastCmd.canArgs = false;
                  lastCmd.isManualCanArgs = true;
                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.canArgs = lastCmd.canArgs;
                      e.isManualCanArgs = true;
                    }
                  }
                } else if (Regex.IsMatch(input, "^\\s*//\\s*@canArgOld\\s*")) {
                  lastCmd.canArgOld = true;
                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.canArgOld = lastCmd.canArgOld;
                    }
                  }
                } else if (!cmd.IsInAndJscmd && Regex.IsMatch(input, "^\\s*//\\s*@cmd\\s*")) {
                  lastCmd.IsInAndJscmd = true;
                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.IsInAndJscmd = true;
                    }
                  }
                } else if (Regex.IsMatch(input, "^\\s*//\\s*@notCmd\\s*")) {
                  lastCmd.IsInAndJscmd = false;
                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.IsInAndJscmd = false;
                    }
                  }
                } else if (Regex.IsMatch(input, "^\\s*//\\s*@tip(?:\\s+|$)")) {
                  var t = Regex.Replace(input, "^\\s*//\\s*@tip(?:\\s+|$)", "").Trim();
                  lastCmd.Tip = t;
                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.Tip = t;
                    }
                  }
                } else if (!isDoc && !Regex.IsMatch(input, @"^\s*//\s*(language=|@?(?:region|endregion)\b)")) {
                  var t = Regex.Replace(input, @"^\s*// ?", "");
                  lastCmd.Tips += (string.IsNullOrWhiteSpace(lastCmd.Tips) ? "" : "\n") + t;
                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.Tips += string.IsNullOrWhiteSpace(e.Tips) ? "" : "\n" + t;
                    }
                  }
                }
              }
            }

            continue;
          }

          if (isStartChild) {
            if (input.TrimEnd() == "}") {
              isEndMain = true;
              continue;
            }

            if (isEndMain && Regex.IsMatch(input, @"^\s*(async\s+|export\s+)*function ")) break;
          }

          if (!isStartMain && Regex.IsMatch(input, @"^\s*(async\s+|export\s+)*function\s+main\s*\(")) {
            isStartMain = true;
            continue;
          }

          if (isStartMain && !isStartChild) {
            if (!cmd.CanEndDoubleSpace && Regex.IsMatch(input, @"\bf\.isEndDoubleSpace\b")) {
              cmd.CanEndDoubleSpace = true;
            }

            if (!cmd.CanEndSpace && Regex.IsMatch(input, @"\bf\.isEndSpace\b")) {
              cmd.CanEndSpace = true;
            }

            if (!cmd.hasSearchArg && Regex.IsMatch(input, @"\bf\.searchArgs(tr)?\b")) {
              cmd.hasSearchArg = true;
            }
          }
          

          if (!isStartChild && Regex.IsMatch(input, @"^\s*switch\s*\(\s*(f\.)?child\s*\)\s*")) {
            spaceBeforeSwitchString = Regex.Match(input, @"^\s*").Value;

            F.addDigitalSignToMain(body, cmd, ref hasD1Main, ref hasD2Main);
            isStartChild = true;
            continue;
          }

          if (!isStartChild) continue;
          if (!isComment) {
            body.Append(input);
            body.Append("\n");
          }

          if (lastChild != null) {
            if (!lastChild.CanEndDoubleSpace && Regex.IsMatch(input, @"\bf\.isEndDoubleSpace\b")) {
              lastChild.CanEndDoubleSpace = true;
              foreach (var e in emptiesByBody) {
                e.CanEndDoubleSpace = true;
              }
            }

            if (!lastChild.CanEndSpace && Regex.IsMatch(input, @"\bf\.isEndSpace\b")) {
              lastChild.CanEndSpace = true;
              foreach (var e in emptiesByBody) {
                e.CanEndSpace = true;
              }
            }

            if (!lastChild.hasSearchArg && Regex.IsMatch(input, @"\bf\.searchArgs(tr)?\b")) {
              lastChild.hasSearchArg = true;
              foreach (var e in emptiesByBody) {
                e.hasSearchArg = true;
              }
            }
          }

          if(!string.IsNullOrEmpty(spaceBeforeCaseString)) {
            var spaces = spaceBeforeCaseString;
            for (int i = 0, n = spaceBeforeCaseString.Length-spaceBeforeSwitchString.Length; i < n; i++) {
              spaces += " ";
            }
            isOverLastChild = isOverLastChild || Regex.IsMatch(input, $@"^{spaces}break;?\s*$");
          }


          if (isStartCase && isStartMain) {
            if (cmds.Count == 0) {
              spaceBeforeCaseString = Regex.Match(input, @"^\s*").Value;
            }

            var hasNew = input.StartsWith(spaceBeforeCaseString + "case");
            if (!hasNew) continue;
            // 顶层 break
            if (isOverLastChild) F.addDigitalSignToChildren(cmdsSameBody, body, hasD1Main, hasD2Main);


            var childCmd = new CmdBean {
              FilePath = cmd.FilePath,
              IcoString = cmd.IcoString,
              WhatEnum = cmd.WhatEnum,
              Executor = cmd.Executor + ':' + row,
              canArgs = cmd.canArgs,
              canArgOld = cmd.canArgOld,
              hasSearchArg = cmd.hasSearchArg,
              titleRegexp = cmd.titleRegexp,
              argRegexp = cmd.argRegexp,
              argRegexpMust = cmd.argRegexpMust,
              titleRegexpNot = cmd.titleRegexpNot,
              argRegexpNot = cmd.argRegexpNot,
              argRegexpMustNot = cmd.argRegexpMustNot,
              Tips = cmd.Tips,
              Tip = cmd.Tip,
              OnlyForProcessName = cmd.OnlyForProcessName,
              IsUseForLastWindow = cmd.IsUseForLastWindow,
              RegionName = regionName,
              doc = cmd.doc,
            };

            if (lastChild != null) {
              if (!hasBodyLast) {
                empties.Add(lastChild);
              } else {
                empties.Clear();
              }
              if(isOverLastChild) {
                isOverLastChild = false;
                emptiesByBody.Clear();
              } else {
                emptiesByBody.Add(lastChild);
              }
            }

            lastChild = childCmd;
            hasBodyLast = false;
            cmdsSameBody.Add(childCmd);
            hasNonEmptyLineChild = false;
            childCmd.EditEven += Cmd_EditEven;


            var childName = Regex.Match(input, "(?<=('|`|\")).+(?=\\1)").Value;
 
            if(input.Contains("//")) {
              var regex = new Regex(@"^\s*case\s*(?<r>['""`])(?:(?=(?<rr>\\?))\k<rr>.)*?\k<r>\s*:\s*//\s*(?<tips>.*)");
              var match = regex.Match(input);
              while (match.Success) {
                var tips = match.Groups["tips"].Value;
                if(!string.IsNullOrWhiteSpace(tips)) {
                  childCmd.Tips += string.IsNullOrWhiteSpace(childCmd.Tips) ? "" : "\n" + tips;
                }
                break;
              }
            
            }
            if (childName.Contains(F.ftypesStr)) {
              childName = childName.ReplaceAll(F.ftypesStr, F.GetTypes());
            }

            childCmd.Name = $"[{childName}] {cmd.SourceName}";

            if (!isChanged) {
              var hasSame = false;
              foreach (var cmdBean in cmdsOfFile[cmd.FilePath]) {
                if (F.isSameCmd(cmdBean, childCmd)) {
                  hasSame = true;
                  break;
                }
              }

              if (!hasSame) {
                isChanged = true;
              }
            }


            count++;
            if (isInit) {
              if (!cmdsOfFile.ContainsKey(cmd.FilePath)) {
                cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
              }

              cmdsOfFile[cmd.FilePath].Add(childCmd);
            }

            bool isLangChildName = false;
            // 子命令名为: js java cs c#...
            if (F.regexpMap.ContainsKey(childName)) {
              childCmd.titleRegexp = F.regexpMap[childName];
              childCmd.IsUseForLastWindow = true;
              isLangChildName = true;
            }


            if (cmd.IsInAndJscmd) {
              childCmd.IsInAndJscmd = true;
            }

            if (isInit) {
              if (indexChild == -1) {
                indexChild = cmds.Count;
              }

              mCmds.Add(childCmd);
              if (isLangChildName) {
                cmds.Insert(indexChild, childCmd);
                indexChild++;
              } else {
                cmds.Add(childCmd);
              }
            }
          }

          lastInput = input;


          // hasDefaultCode?
          if (isStartDefault && Regex.IsMatch(input, @"^\s*break")) {
            isStartDefault = false;
          }

          if (isStartDefault && Regex.IsMatch(input, @"^\s*[a-zA-Z_$]")) {
            hasDefaultCode = true;
          }

          if (spaceBeforeCaseString != "" &&
              Regex.IsMatch(input, @"^\s*default") &&
              input.StartsWith(spaceBeforeCaseString)) {
            isStartDefault = true;
          }
        }


        if (!isStartChild) {
          F.addDigitalSignToMain(body, cmd, ref hasD1Main, ref hasD2Main);
        } else if (cmdsSameBody.Count > 0) {
          F.addDigitalSignToChildren(cmdsSameBody, body, hasD1Main, hasD2Main);
        }

        // 有子命令 且 default 为空 不添加父命令
        if (!(count > 0 && !hasDefaultCode)) {
          // 有子命令 父命令+[default]
          if (isStartChild) {
            var nameDefault = $"[_default] {cmd.SourceName}";
            cmd = new CmdBean() {
              Name = nameDefault,
              FilePath = cmd.FilePath,
              IcoString = cmd.IcoString,
              WhatEnum = cmd.WhatEnum,
              Executor = cmd.Executor + ':' + row,
              canArgs = cmd.canArgs,
              Tips = cmd.Tips,
              OnlyForProcessName = cmd.OnlyForProcessName,
              IsUseForLastWindow = cmd.IsUseForLastWindow,
              doc = cmd.doc,
              titleRegexp = cmd.titleRegexp,
              argRegexp = cmd.argRegexp,
              argRegexpMust = cmd.argRegexpMust,
              titleRegexpNot = cmd.titleRegexpNot,
              argRegexpNot = cmd.argRegexpNot,
              argRegexpMustNot = cmd.argRegexpMustNot,
            };

          }

          if (isInit) {
            if (indexChild != -1) {
              cmds.Insert(indexChild, cmd);
            } else {
              cmds.Add(cmd);
            }

            mCmds.Add(cmd);
            if (!cmdsOfFile.ContainsKey(cmd.FilePath)) cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
          }

          if (!isChanged) {
            var hasSame = false;
            if (!cmdsOfFile.ContainsKey(cmd.FilePath)) cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
            foreach (var cmdBean in cmdsOfFile[cmd.FilePath]) {
              if (F.isSameCmd(cmdBean, cmd)) {
                hasSame = true;
                break;
              }
            }

            if (!hasSame) {
              isChanged = true;
            }
          }

          count++;
          if (isInit) {
            cmdsOfFile[cmd.FilePath].Add(cmd);
          }
        }

        if (cmdsOfFile[cmd.FilePath].Count != count) {
          isChanged = true;
        }
      }

      var baseLang = getLang(cmd.titleRegexp);
      foreach (var e in cmds) {
        if (e.titleRegexp == cmd.titleRegexp) {
          e.Lang = baseLang;
        } else {
          setLang(e);
        }
      }

      if (isInit) I18nResources.LocalizeScriptCommands(file.FullName, parentCommand.SourceName, parentCommand.Tip, parentCommand.Tips, cmds, Settings.Locale);
      return cmds;
    }

    private static bool getDoc(string input, CmdBean cmd, bool isJoinLast) {
      if (!input.Contains(".")) return false;
      // x.xx ] ➞ xxx
      var doc = F.handleDoc(input);

      if (!cmd.doc.Contains(doc) && !Regex.IsMatch(doc, @"^\s*➞")) {
        cmd.doc += string.IsNullOrWhiteSpace(cmd.doc) ? doc : ((isJoinLast ? "\n" : "\n\n") + doc);
      }
      return true;
    }
    

    private static void setLang(CmdBean cmd) {
      if (!string.IsNullOrWhiteSpace(cmd.titleRegexp)) {
        cmd.Lang = getLang(cmd.titleRegexp);
      }
    }

    private static string getLang(string titleRegexp) {
      if (titleRegexp == null) {
        return null;
      }

      List<string> ls = new List<string>();

      if (Regex.IsMatch(titleRegexp, @"\.\S*\bjava\b")) {
        ls.Add("java");
      }

      if (Regex.IsMatch(titleRegexp, @"\.\S*\bcs\b")) {
        ls.Add("cs");
      }

      if (Regex.IsMatch(titleRegexp, @"\.\S*\bgo\b")) {
        ls.Add("go");
      }

      if (Regex.IsMatch(titleRegexp, @"\.\S*\bc\b")) {
        ls.Add("c");
      }

      if (Regex.IsMatch(titleRegexp, @"\.\S*\bcpp\b")) {
        ls.Add("cpp");
      }

      if (Regex.IsMatch(titleRegexp, @"\.\S*\bpy\b")) {
        ls.Add("py");
      }

      if (Regex.IsMatch(titleRegexp, @"\.\S*\brs\b")) {
        ls.Add("rs");
      }

      if (Regex.IsMatch(titleRegexp, @"\.\S*\bjs\b")) {
        ls.Add("js");
      }

      if (Regex.IsMatch(titleRegexp, @"\.\S*\bts\b")) {
        ls.Add("ts");
      }

      if (Regex.IsMatch(titleRegexp, @"\.\S*\bvue\b")) {
        ls.Add("vue");
      }

      if (ls.Count > 0) {
        return ls.Join("|");
      }

      return null;
    }


    private static void Cmd_EditEven(object sender, EventArgs e) {
      var cmd = (CmdBean)sender;
      var file = cmd.Executor;

      if (F.vsCodeFastHwnd == IntPtr.Zero && F.ideaFastHwnd != IntPtr.Zero) {
        var map = new Dictionary<string, string>();
        map["process"] = F.ideaProcess;
        map["file"] = file;
        map["title"] = $"^{Settings.GetNodeProjectName(file)} ";
        PublishRequest.of("gotoFile", map.ToJson());
        return;
      }

      CodeEdit.Edit(file, (h, ee) => {
        // 向 NodeJS 服务发送清理对应文件缓存
        GrpcMessageBus.Publish(Channels.ToRefreshJsServer, file);
        lock (initLock) {
          childNameBindings = new Dictionary<int, CmdBean>();
          cmd.isInvalid = true;
          var list = cmdsOfFile[file];
          foreach (var cmd2 in list) {
            cmd2.isInvalid = true;
          }
          list.Clear();
          Search.Default().Refresh();
          Search.Default().Add(GetCmd(new FileInfo(file)));
          SyncChildNameBindings();
        }
      });
    }

    #endregion
  }
}
