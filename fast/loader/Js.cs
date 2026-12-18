using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using fast.cmds;
using ServiceStack.Common;
using Cmd = fast.utils.Cmd;
using Json = fast.utils.Json;
using ResultBean = fast.utils.ResultBean;
using WindowApi = fast.utils.WindowApi;
using fast.utils;
using System.Windows.Shapes;
using static System.Windows.Forms.VisualStyles.VisualStyleElement.TaskbarClock;
using System.Windows.Markup;
using fast.common.utils;
using static System.Net.Mime.MediaTypeNames;
using fast.tools;

namespace fast.loader {
  [Loader]
  public class Js {
    const string jsPidKey = "__fastJsPid";
    const int jsReconnectSeconds = 6;
    private static readonly object initLock = new object();
    private static readonly object jsLaunchLock = new object();
    private static readonly object rememberedJsLock = new object();
    private static string credentialSession;
    private const string jsConnectionTag = "node-service-connection-bg";
    private static int jsConnectionPending;

    /// <summary>Updates the single background status record only while switching Node project locations.</summary>
    private static void ReportJsConnectionStatus(string message) {
      if (Volatile.Read(ref jsConnectionPending) == 0) return;
      Log.Info(I18n.T(message), jsConnectionTag);
    }

    internal static bool IsCredentialSession(string value) {
      return NodeServiceSession.MatchesCredential(value);
    }

    /// <summary>Persists process identity immediately after launch and after registration.</summary>
    internal static void RememberJsPid(int pid) {
      try {
        using (var process = Process.GetProcessById(pid)) {
          var identity = $"{pid}|{process.StartTime.ToUniversalTime().Ticks}";
          identity += "|" + NodeProcessIdentity.ExecutablePath(process) + "|" + NodeProcessIdentity.EntryScript(process);
          lock (rememberedJsLock) {
            using (var db = F.GetDbClient()) db.Set(jsPidKey + "Identity", identity);
          }
        }
      } catch (Exception e) {
        Log.Error(e);
      }
    }

    /// <summary>Only the exact launched or protected remembered instance may pause launch recovery.</summary>
    internal static bool IsManagedNodeInstance(int pid, long created) {
      try {
        var launched = App.nodejsProcess;
        if (launched != null) return !launched.HasExited && launched.Id == pid &&
          launched.StartTime.ToUniversalTime().Ticks == created;
        using (var db = F.GetDbClient()) {
          var identity = (db.Get<string>(jsPidKey + "Identity") ?? "").Split('|');
          return (identity.Length == 2 || identity.Length == 4) && identity[0] == pid.ToString() && identity[1] == created.ToString();
        }
      } catch { return false; }
    }

    /// <summary>Forgets a record only after Windows proves its process is gone or its PID was reused.</summary>
    static bool HasRunningRememberedJs(out int pid) {
      pid = 0;
      try {
        lock (rememberedJsLock) {
          using (var db = F.GetDbClient()) {
            var identity = (db.Get<string>(jsPidKey + "Identity") ?? "").Split('|');
            if ((identity.Length != 2 && identity.Length != 4) || !int.TryParse(identity[0], out pid) || pid <= 0 ||
                !long.TryParse(identity[1], out var started) || started <= 0) return false;
            var running = NodeProcessIdentity.IsRecordedProcessRunning(pid, started, out var nativeError);
            if (running == false) {
              db.Remove(jsPidKey + "Identity");
              return false;
            }
            if (!running.HasValue)
              NodeServiceSession.RecordRememberedProcessFailure(new System.ComponentModel.Win32Exception(nativeError));
            return true;
          }
        }
      } catch (Exception e) {
        NodeServiceSession.RecordRememberedProcessFailure(e);
        return pid > 0;
      }
    }

    /// <summary>
    /// key：pinyin   value：cmd
    /// </summary>
    public static List<CmdBean> mCmds = new List<CmdBean>();

    public static Dictionary<string, List<CmdBean>> cmdsOfFile = new Dictionary<string, List<CmdBean>>();
    public static List<CmdBean> cmdsRunImmediate = new List<CmdBean>();
    private static IntPtr ideaRuntimeHwnd;
    private static IntPtr ideaProjectHwnd;

    public static void Init() {
      using var packageRead = ScriptPackageHostBarrier.Read();
      lock (initLock) {
        if (!cmdDirs.Any()) {
          return;
        }

        InitJsFiles();

        TaskInit.Init();
        RunStartupCommands();
      }
    }


    public static int Count() {
      return mCmds.Count;
    }

    /// <summary>Captures schedule sources without racing command discovery or file reloads.</summary>
    internal static CmdBean[] GetScheduleCommands() {
      using var packageRead = ScriptPackageHostBarrier.Read();
      lock (initLock) return mCmds.ToArray();
    }

    #region init

    public static void Refresh(bool runImmediate = true) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      lock (initLock) {
        foreach (var cmdBean in mCmds) cmdBean.isInvalid = true;
        CmdBean.resetIdIndex(CmdWhatEnum.Js);
        cmdsRunImmediate.Clear();
        mCmds.Clear();
        cmdsOfFile.Clear();
        ShiftSpace.clearTabPostions();
        if (cmdDirs.Any()) InitJsFiles();

        if (runImmediate) RunImmediateCommands();

        TaskInit.Init();
      }
    }

    public static DirectoryInfo cmdDir => new DirectoryInfo(System.IO.Path.Combine(Settings.NodeProjectRoot, "cmd"));
    /// <summary>Replaces one file's host index without restarting Node or re-running unrelated commands.</summary>
    internal static void ReloadFile(string file) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      lock (initLock) {
        var old = mCmds.Where(c => string.Equals(c.FilePath, file, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var command in old) command.isInvalid = true;
        mCmds.RemoveAll(c => string.Equals(c.FilePath, file, StringComparison.OrdinalIgnoreCase));
        cmdsRunImmediate.RemoveAll(c => string.Equals(c.FilePath, file, StringComparison.OrdinalIgnoreCase));
        cmdsOfFile.Remove(file);
        Search.Default().Refresh(true);
        if (File.Exists(file)) Search.Default().Add(GetCmd(new FileInfo(file), out _, true));
        ShiftSpace.clearTabPostions();
        TaskInit.Init();
        if (TaskInit.LastScheduleError != null) throw new InvalidOperationException(TaskInit.LastScheduleError);
      }
    }
    public static IEnumerable<DirectoryInfo> cmdDirs => Settings.GetNodeProjectDirectories("cmd");

    public static IEnumerable<FileInfo> GetScriptFiles(DirectoryInfo directory) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      return directory.GetFiles("*.*", SearchOption.AllDirectories)
        .Where(file => file.Extension.Equals(".js", StringComparison.OrdinalIgnoreCase) ||
                       file.Extension.Equals(".cjs", StringComparison.OrdinalIgnoreCase) ||
                       file.Extension.Equals(".mjs", StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    /// <summary>Combines script roots and sorts by relative path, preserving root order for ties.</summary>
    public static IEnumerable<FileInfo> GetOrderedScriptFiles(IEnumerable<DirectoryInfo> directories) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      return directories.SelectMany(directory => GetScriptFiles(directory).Select(file => new {
        File = file,
        RelativePath = file.FullName.Substring(directory.FullName.Length + 1)
      })).OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase).Select(item => item.File).ToArray();
    }

    /// <summary>Loads both Node command libraries in one relative-path order with separate caches.</summary>
    private static void InitJsFiles() {
      //读取文件信息
      var cacheRoot = System.IO.Path.Combine(App.binDirectory, "data", "js");
      Directory.CreateDirectory(cacheRoot);
      foreach (var legacyCache in new DirectoryInfo(cacheRoot).GetFiles()) legacyCache.Delete();
      var directories = cmdDirs.ToArray();
      var oldCacheFiles = new Dictionary<string, HashSet<string>>();
      foreach (var cmdDirectory in directories) {
        var dataDir = System.IO.Path.Combine(cacheRoot, Settings.GetNodeProjectName(cmdDirectory.FullName));
        Directory.CreateDirectory(dataDir);
        oldCacheFiles[dataDir] = new HashSet<string>(
          new DirectoryInfo(dataDir).GetFiles().Select(v => v.Name));
      }

      foreach (var file in GetOrderedScriptFiles(directories)) {
        var dataDir = System.IO.Path.Combine(cacheRoot, Settings.GetNodeProjectName(file.FullName));
        // data/js ➞ 反序列号
        var resourcePath = System.IO.Path.ChangeExtension(file.FullName, ".i18n.yml");
        var md5 = typeof(CmdBean).Assembly.GetName().Name + "-region-1-" + Settings.Locale + "-" + MD5Code.GetMD5HashFromFile(file.FullName)
          + (File.Exists(resourcePath) ? "-" + MD5Code.GetMD5HashFromFile(resourcePath) : "");
        var dataFilePath = System.IO.Path.Combine(dataDir, md5);
        if (new FileInfo(dataFilePath).Exists) {
          bool isChangedPath = false;
          oldCacheFiles[dataDir].Remove(md5);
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
                RunImmediate(cmd);
                if (!cmdsOfFile.ContainsKey(cmd.FilePath)) {
                  cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
                }
                cmdsOfFile[cmd.FilePath].Add(cmd);

                cmd.EditEven += Cmd_EditEven;
                cmd.OnSelected += OnSelected;
              }
            }

            if (!isChangedPath) continue;
          } catch (Exception e) {
            Log.Error(I18n.T("js deserialization failed") + ":\n" + e);
          }
        }

        var cmds = GetCmd(file);

        // 序列号 ➞ data/js
        using (FileStream fs = File.Create(dataFilePath)) {
          BinaryFormatter bf = new BinaryFormatter();
          bf.Serialize(fs, cmds);
        }
      }

      foreach (var cache in oldCacheFiles) {
        foreach (var v in cache.Value) {
          new FileInfo(System.IO.Path.Combine(cache.Key, v)).Delete();
        }
      }

      Search.Default().Add(mCmds);
      cmdsRunImmediate.Clear();
      foreach (var command in mCmds) RunImmediate(command);
    }

    private static List<CmdBean> GetCmd(FileInfo file) {
      return GetCmd(file, out _, true);
    }


    private static void RunImmediate(CmdBean cmd) {
      // 高频 立即执行一次
      if (cmd != null && cmd.Crontab != null &&
          Regex.IsMatch(cmd.Crontab, @"^\*/\d\s+\*\s+\*\s+\*\s+\*$")) {
        cmdsRunImmediate.Add(cmd);
      }
    }

    public static List<CmdBean> GetCmd(FileInfo file, out bool isChanged, bool isInit = false) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      if (!file.Exists) {
        isChanged = true;
        return new List<CmdBean>();
      }

      if (isInit) {
        isChanged = true;
      } else {
        isChanged = false;
      }

      var cmds = new List<CmdBean>();
      var root = cmdDirs.First(v => file.FullName.StartsWith(v.FullName + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
      var name = Regex.Replace(file.DirectoryName.Replace(root.FullName, ""), @"\b[\d\-]+\b", "") +
                 '\\' + Regex.Replace(file.Name, @"^\d+\-?", "");
      var cmd = new CmdBean {
        WhatEnum = CmdWhatEnum.Js,
        Name = Regex.Replace(name, Regex.Escape(file.Extension) + "$", "", RegexOptions.IgnoreCase)
          .Split('\\').Reverse().Join(". ") + ".",
        FilePath = file.FullName,
        IcoString = IconFont.js,
        Executor = file.FullName,
        Tips = "",
      };
      cmd.EditEven += Cmd_EditEven;
      cmd.OnSelected += OnSelected;
      var encode = Encoding.UTF8;
      using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
        encode = EncodingType.GetType(file.FullName);
      }

      using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
        using (var sourceReader = new StreamReader(fs, encode)) {
          var source = sourceReader.ReadToEnd();
          var commandHeader = ScriptFeatureMetadata.ReadCommandHeader(source);
          using var streamReader = new StringReader(source);
          string input;

          // Command metadata may precede main across declarations; prose stays adjacent to its /// label.
          var isStartReadCmd = false;
          var isStartReadDefaultCmd = false;
          var isStartReadChildCmd = false;
          var isEmptyStart = true;
          var isStartMain = false;
          var isStartChild = false;
          var spaceBeforeCaseString = ""; // 空格+case
          var isStartDefault = false; // switch default
          var hasDefaultCode = false;
          var argStrCount = 0; // argStr 出现 2 次 → 命令可输入参数
          var count = 0;
          bool hasBodyLast = false;
          bool hasNonEmptyLineChild = false;

          string regionName = null;
          string regionName2 = null;
          CmdBean lastChild = null;
          List<CmdBean> empties = new List<CmdBean>();
          StringBuilder body = new StringBuilder();
          List<CmdBean> cmdsSameBody = new List<CmdBean>();
          string lastInput = ""; // 非空 非注释
          bool isEndMain = false;
          bool hasD1Main = false;
          bool hasD2Main = false;
          int row = 0;
          while ((input = streamReader.ReadLine()) != null) {
            row++;
            if (Regex.IsMatch(input, @"^\s*//\s*@i18n(?:\s|$)")) continue;
            if (isEmptyStart && input.IsNullOrEmpty()) continue;

            isEmptyStart = false;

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
            var isHeadComment = isComment && !isStartChild &&
              (commandHeader != null ? commandHeader.Contains(row) : !isStartReadCmd);
            var isHeadDefaultComment = isComment && isStartDefault && !isStartReadDefaultCmd;
            if (isHeadComment || isHeadDefaultComment) {
              if (Regex.IsMatch(input, "^\\s*///\\s*")) {
                // name
                cmd.Name = Regex.Replace(input, "^\\s*///\\s*", "");
                if (cmd.SourceName.Contains(F.ftypesStr)) {
                  cmd.Name = cmd.SourceName.ReplaceAll(F.ftypesStr, F.GetTypes());
                }
              } else if (Regex.IsMatch(input, "^\\s*//\\s*>>(?!>)\\s*")) {
                // → process
                cmd.OnlyForProcessName = Regex.Replace(input, "^\\s*//\\s*>>\\s*", "");
                cmd.IsUseForLastWindow = true;
              } else if (Regex.IsMatch(input, "^\\s*//\\s*!>>>\\s*")) {
                // → title
                cmd.titleRegexpNot = Regex.Replace(input, "^\\s*//\\s*!>>>\\s*", "").Trim();
                // js java cs c#...
                F.FormatCmdRegexp(cmd);
              } else if (Regex.IsMatch(input, @"^\s*//\s*@(id|config|label|desc)(?:\s|$)")) {
                // Feature identity and configuration annotations are handled by the static host inventory.
              } else if (Regex.IsMatch(input, "^\\s*//\\s*@noArg\\s*")) { // → noArg
                cmd.canArgs = false;
                cmd.isManualCanArgs = true;
              } else if (Regex.IsMatch(input, "^\\s*//\\s*>>>\\s*")) {
                // → title
                cmd.titleRegexp = Regex.Replace(input, "^\\s*//\\s*>>>\\s*", "").Trim();
                // js java cs c#...
                F.FormatCmdRegexp(cmd);

                cmd.IsUseForLastWindow = true;
              } else if (Regex.IsMatch(input, "^\\s*//\\s*@[Tt]ip(?:\\s+|$)")) {
                // @tip 输入提示
                cmd.Tip = Regex.Replace(input, "^\\s*//\\s*@[Tt]ip(?:\\s+|$)", "").Trim();
              } else if (Regex.IsMatch(input, @"^\s*//\s*@canArgOld\s*")) {
                cmd.canArgOld = true;
              } else if (Regex.IsMatch(input, @"^\s*//\s*@cron\s+")) {
                // @cron * 12 * * *
                // 定时任务
                var cron = Regex.Replace(input, @"^\s*//\s*@cron\s+", "").Trim();
                cmd.Crontab = cron;
                RunImmediate(cmd);
              } else if ((isHeadDefaultComment || commandHeader == null || commandHeader.DescriptionLines.Contains(row)) &&
                         !Regex.IsMatch(input, @"^\s*//\s*(language=|@?(?:region|endregion)\b)")) {
                var t = Regex.Replace(input, @"^\s*//\s*", "");
                cmd.Tips += (string.IsNullOrWhiteSpace(cmd.Tips) ? "" : "\n") + t;
              }
            } else {
              isStartReadCmd = true;
              if (isStartDefault) isStartReadDefaultCmd = true;
              if (!isStartChild && !isComment) {
                body.Append(input);
                body.Append('\n');
              }
            }

            var isStartCase = Regex.IsMatch(input, @"^\s*case\s*");
            if (isStartChild && !isStartCase) {
              if (lastChild != null) {
                hasBodyLast = true;
              }

              if (!isComment && !string.IsNullOrWhiteSpace(input)) {
                hasNonEmptyLineChild = true;
              }
            }

            if (!isStartChild) {
              if (input.Contains("f.addSpider")) {
                cmd.IcoString = IconFont.cloudLink;
              }
            }

            // 读子命令
            // js文件 必须格式化
            // switch(child){...}
            if (!hasNonEmptyLineChild && isComment) {
              if (isStartChild && !isStartReadChildCmd)
                if (cmds.Count > 0) {
                  var lastCmd = cmds[cmds.Count - 1];
                  if (lastCmd.OnlyForProcessName == cmd.OnlyForProcessName &&
                      Regex.IsMatch(input, "^\\s*//\\s*>>(?!>)\\s*")) {
                    // → process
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
                  } else if (Regex.IsMatch(input, "^\\s*//\\s*>>>\\s*")) { // → title
                    lastCmd.titleRegexp = Regex.Replace(input, "^\\s*//\\s*>>>\\s*", "").Trim();
                    F.FormatCmdRegexp(lastCmd);
                    lastCmd.IsUseForLastWindow = true;
                    if (hasBodyLast) {
                      foreach (var e in empties) {
                        e.titleRegexp = lastCmd.titleRegexp;
                        e.IsUseForLastWindow = true;
                      }
                    }
                  } else if (Regex.IsMatch(input, "^\\s*//\\s*@[Tt]ip(?:\\s+|$)")) {
                    // @tip 输入提示
                    lastCmd.Tip = Regex.Replace(input, "^\\s*//\\s*@[Tt]ip(?:\\s+|$)", "").Trim();
                    if (hasBodyLast) {
                      foreach (var e in empties) {
                        e.Tip = lastCmd.Tip;
                      }
                    }
                  } else if (Regex.IsMatch(input, "^\\s*//\\s*@canArgOld\\s*")) {
                    lastCmd.canArgOld = true;
                    if (hasBodyLast) {
                      foreach (var e in empties) {
                        e.canArgOld = lastCmd.canArgOld;
                      }
                    }
                  } else if (Regex.IsMatch(input, "^\\s*//\\s*@noArg\\s*")) {
                    lastCmd.canArgs = false;
                    lastCmd.isManualCanArgs = true;
                    if (hasBodyLast) {
                      foreach (var e in empties) {
                        e.canArgs = false;
                        e.isManualCanArgs = true;
                      }
                    }
                  } else if (!Regex.IsMatch(input, @"^\s*//\s*(language=|@?(?:region|endregion)\b)")) {
                    var t = Regex.Replace(input, @"^\s*//\s*", "");
                    lastCmd.Tips += (string.IsNullOrWhiteSpace(lastCmd.Tips) ? "" : "\n") + t;
                    if (hasBodyLast) {
                      foreach (var e in empties) {
                        e.Tips = lastCmd.Tips;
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

              if (isEndMain && Regex.IsMatch(input, @"^^\s*(async\s+|export\s+)*function ")) break;
            }

            if (!string.IsNullOrWhiteSpace(input)) {
              isStartReadChildCmd = true;
            }

            
            if (Regex.IsMatch(input,
              @"\b(argStr|argsAll|beginSpaceStr|lastArg|surplusNoLastArg|lastExpression|surplusNoLastExpression|args|argsNoQuotes|surplusNoArgs|argStrTrim)\b"))
              argStrCount++;

            // Declarations before the real top-level main cannot start child/default parsing.
            if (commandHeader != null && row < commandHeader.MainLine) continue;

            if (!isStartMain && Regex.IsMatch(input, @"^\s*(async\s+|export\s+)*function\s+main\s*\(")) {
              isStartMain = true;
              continue;
            }

            if (!isStartMain) continue;

            if (!isStartChild && Regex.IsMatch(input, @"^\s*switch\s*\(\s*(f\.)?child\s*\)\s*")) {
              F.addDigitalSignToMain(body, cmd, ref hasD1Main, ref hasD2Main);

              isStartChild = true;
              continue;
            }

            if (!isStartChild) continue;
            if (!isComment) {
              body.Append(input);
              body.Append("\n");
            }

            if (isStartCase) {
              // 变更检测时 cmds 不会填充，仍以首个子命令的缩进为准。
              if (count == 0) spaceBeforeCaseString = Regex.Match(input, @"^\s*").Value;

              var hasNew = input.StartsWith(spaceBeforeCaseString + "case");
              if (!hasNew) continue;
              var isOverLastChild = hasNew && Regex.IsMatch(lastInput, @"^\s*break\b");
              if (isOverLastChild) F.addDigitalSignToChildren(cmdsSameBody, body, hasD1Main, hasD2Main);

              var childCmd = new CmdBean {
                RegionName = regionName,
                WhatEnum = cmd.WhatEnum,
                FilePath = cmd.FilePath,
                IcoString = cmd.IcoString,
                Executor = cmd.Executor + ':' + row,
                canArgs = cmd.canArgs,
                canArgOld = cmd.canArgOld,
                titleRegexp = cmd.titleRegexp,
                titleRegexpNot = cmd.titleRegexpNot,
                Tips = cmd.Tips,
                Tip = cmd.Tip,
                OnlyForProcessName = cmd.OnlyForProcessName,
                IsUseForLastWindow = cmd.IsUseForLastWindow,
              };
              isStartReadChildCmd = false;
              hasNonEmptyLineChild = false;
              if (lastChild != null) {
                if (!hasBodyLast) {
                  empties.Add(lastChild);
                } else {
                  empties.Clear();
                }
              }

              lastChild = childCmd;
              hasBodyLast = false;
              cmdsSameBody.Add(childCmd);
              childCmd.OnSelected += OnSelected;
              childCmd.EditEven += Cmd_EditEven;
              if (isInit) {
                mCmds.Add(childCmd);
                cmds.Add(childCmd);
                if (!cmdsOfFile.ContainsKey(cmd.FilePath)) cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
              }

              var childName = Regex.Match(input, "(?<=('|`|\")).+(?=\\1)").Value;

              if (childName.Contains(F.ftypesStr)) {
                childName = childName.ReplaceAll(F.ftypesStr, F.GetTypes());
              }

              childCmd.Name = $"[{childName}] {cmd.SourceName}";


              // 默认正则 如 js, py, java
              if (childName.Length > 1 && F.regexpMap.ContainsKey(childName)) {
                F.FormatCmdRegexp(childCmd);
              }

              if (!isChanged) {
                var hasSame = false;
                if (!cmdsOfFile.ContainsKey(cmd.FilePath)) cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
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
                cmdsOfFile[cmd.FilePath].Add(childCmd);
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

            // 只识别与子命令 case 同级的 default，忽略内层 switch。
            if (count > 0 && input.StartsWith(spaceBeforeCaseString + "default", StringComparison.Ordinal) &&
                Regex.IsMatch(input, @"^\s*default\s*:")) {
              isStartDefault = true;
            }
          }


          if (!isStartChild) {
            F.addDigitalSignToMain(body, cmd, ref hasD1Main, ref hasD2Main);
          } else if (cmdsSameBody.Count > 0) {
            F.addDigitalSignToChildren(cmdsSameBody, body, hasD1Main, hasD2Main);
          }

          if (argStrCount > 1)
            foreach (var e in cmds)
              if (!e.isManualCanArgs) {
                e.canArgs = true;
              }

          // 有子命令 且 default 为空 不添加父命令
          if (!(count > 0 && !hasDefaultCode)) {
            if (argStrCount > 1) cmd.canArgs = true;
            if (isInit) {
              cmds.Insert(0, cmd);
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
      }

      if (isInit) I18nResources.LocalizeScriptCommands(file.FullName, cmd.SourceName, cmd.Tip, cmd.Tips, cmds, Settings.Locale);
      return cmds;
    }


    /// <summary>Checks whether an IDEA window still belongs to a project</summary>
    /// <param name="hwnd">Window handle</param>
    /// <param name="projectName">IDEA project name</param>
    /// <returns>True when the visible IDEA window title belongs to the project</returns>
    private static bool IsIdeaProjectHwnd(IntPtr hwnd, string projectName) {
      try {
        if (hwnd != IntPtr.Zero && WindowApi.IsWindowVisible(hwnd) &&
            WindowApi.GetProcess(hwnd).ProcessName == F.ideaProcess &&
            WindowApi.GetTitle(hwnd).StartsWith(projectName + " ", StringComparison.OrdinalIgnoreCase)) {
          return true;
        }
      } catch { }
      return false;
    }

    /// <summary>
    /// Gets the visible IDEA window whose title belongs to the specified project
    /// </summary>
    /// <param name="projectName">IDEA project name</param>
    /// <returns>Matching window handle, or zero when the project is not open</returns>
    private static IntPtr GetIdeaProjectHwnd(string projectName) {
      if (string.IsNullOrWhiteSpace(projectName)) return IntPtr.Zero;

      var isRuntime = projectName.Equals(Settings.NodeRuntimeProjectName, StringComparison.OrdinalIgnoreCase);
      var hwnd = isRuntime ? ideaRuntimeHwnd : ideaProjectHwnd;
      if (IsIdeaProjectHwnd(hwnd, projectName)) return hwnd;

      hwnd = F.ideaFastHwnd;
      if (IsIdeaProjectHwnd(hwnd, projectName)) {
        if (isRuntime) ideaRuntimeHwnd = hwnd;
        else ideaProjectHwnd = hwnd;
        return hwnd;
      }

      hwnd = IntPtr.Zero;

      WindowApi.EnumWindows((window, _) => {
        if (IsIdeaProjectHwnd(window, projectName)) {
          hwnd = window;
          if (isRuntime) ideaRuntimeHwnd = hwnd;
          else ideaProjectHwnd = hwnd;
          return false;
        }
        return true;
      }, IntPtr.Zero);
      return hwnd;
    }

    private static void Cmd_EditEven(object sender, EventArgs e) {
      var cmd = (CmdBean)sender;
      var file = cmd.Executor;
      if (F.ideaFastHwnd != IntPtr.Zero) {
        var projectName = Settings.GetNodeProjectName(file);
        var hwnd = GetIdeaProjectHwnd(projectName);
        var map = new Dictionary<string, string>();
        map["process"] = F.ideaProcess;
        map["file"] = file;
        map["title"] = $"^{projectName} ";
        map["hwnd"] = hwnd.ToString();
        map["fallbackHwnd"] = F.ideaFastHwnd.ToString();
        PublishRequest.of("gotoFile", map.ToJson());
        return;
      }


      var ss = file.Split(':');
      if (ss.Length > 1) file = ss[0];

      CodeEdit.Edit(file, (h, ee) => {
        // 向 NodeJS 服务发送清理对应文件缓存
        GrpcMessageBus.Publish(Channels.ToRefreshJsServer, file);
        cmd.isInvalid = true;
        var list = cmdsOfFile[file];
        foreach (var cmd2 in list) cmd2.isInvalid = true;

        list.Clear();

        Search.Default().Refresh();
        Search.Default().Add(GetCmd(new FileInfo(file)));
      });
    }

    #endregion


    public static volatile bool isJsServerStart;

    public static void StartJsServer() {
      if (!HasNodeProject()) return;
      AppUpdates.MeasureStartup("node-session-listener", NodeServiceSession.Start);
      startupTime = DateTime.Now;
      Runner.aThread = () => { CreateSubscription(); };

      isJsServerStart = false;
      int rememberedPid = 0;
      var hasRunningJs = AppUpdates.MeasureStartup("node-remembered-process", () => HasRunningRememberedJs(out rememberedPid));
      var probeCount = 0;
      if (hasRunningJs) {
        bool entryChanged = false;
        using (var process = AppUpdates.MeasureStartup("node-remembered-identity", () => NodeServiceSession.OpenRememberedProcess(rememberedPid, out entryChanged, out _))) {
          if (process != null && entryChanged) Interlocked.Exchange(ref jsConnectionPending, 1);
          if (process != null && AppUpdates.MeasureStartup("node-runtime-freshness", () => IsRuntimeOutdated(process))) {
            RestartFastJs();
            return;
          }
          if (process == null) hasRunningJs = HasRunningRememberedJs(out _);
        }
      }
      if (hasRunningJs) {
        ReportJsConnectionStatus("Reconnecting to Node.js service...");
        var reconnectWatch = Stopwatch.StartNew();
        DateTime deadline = DateTime.Now.AddSeconds(jsReconnectSeconds);
        while (!isJsServerStart) {
          probeCount++;
          PublishHandshake();
          PublishRequest.of("isLiveJs", null);
          if (DateTime.Now >= deadline) break;
          Thread.Sleep(200);
        }
        AppUpdates.StartupDiagnostic("node-reconnect-wait", reconnectWatch.ElapsedMilliseconds,
          isJsServerStart ? "ok" : "failed", isJsServerStart ? "NONE" : "NODE_RECONNECT_TIMEOUT");
      }

      if (!isJsServerStart) {
        EnsureFastJsRun_();
      }
    }

    /// <summary>Detects updates to Node modules while preserving tasks across Host-only updates.</summary>
    private static bool IsRuntimeOutdated(Process process) {
      if (Settings.IsBundledNodeProject && !string.Equals(
          System.IO.Path.GetFullPath(NodeProcessIdentity.ExecutablePath(process)),
          System.IO.Path.GetFullPath(Settings.NodeExecutablePath), StringComparison.OrdinalIgnoreCase)) return true;
      var started = process.StartTime.ToUniversalTime();
      var runtime = Settings.NodeRuntimeProjectRoot;
      var files = new[] {
        System.IO.Path.Combine(Settings.NodeProjectRoot, "fast.js"),
        System.IO.Path.Combine(runtime, "fast.js"), System.IO.Path.Combine(runtime, "utils", "feature-runtime.js"),
        System.IO.Path.Combine(runtime, "utils", "feature-metadata.js"), System.IO.Path.Combine(runtime, "utils", "feature-manifest.js"),
        System.IO.Path.Combine(runtime, "utils", "node-resume.js"), System.IO.Path.Combine(runtime, "utils", "open-service-auth.js"),
        System.IO.Path.Combine(runtime, "utils", "session-deadline.js"),
        System.IO.Path.Combine(runtime, "utils", "js-grpc-server.js"),
        System.IO.Path.Combine(runtime, "utils", "service-endpoints.js"), System.IO.Path.Combine(runtime, "utils", "editor-service-status.js"), System.IO.Path.Combine(runtime, "utils", "f-state.js"),
        System.IO.Path.Combine(runtime, "utils", "f-message.js"), System.IO.Path.Combine(runtime, "utils", "socket-browser.js")
      };
      var configuration = System.IO.Path.Combine(runtime, "utils", "config-web");
      if (Directory.Exists(configuration)) files = files.Concat(Directory.EnumerateFiles(configuration, "*.js", SearchOption.AllDirectories)).ToArray();
      // shortcut: Uses modification times; use build fingerprints if releases preserve old timestamps.
      return files.Any(file => File.Exists(file) && File.GetLastWriteTimeUtc(file) > started);
    }

    /// <summary>Replaces an outdated service once and waits off the UI thread for its successor.</summary>
    internal static bool EnsureConfigurationRuntimeCurrent() {
      if (ServiceEndpoints.HostPort <= 0 || string.IsNullOrWhiteSpace(Settings.NodeProjectRoot)) return false;
      lock (jsLaunchLock) {
        if (HasRunningRememberedJs(out var pid)) {
          using (var process = NodeServiceSession.OpenRememberedProcess(pid, out var entryChanged, out _)) {
            if (process == null) {
              if (HasRunningRememberedJs(out _)) return false;
              EnsureFastJsRun_();
            } else if (entryChanged || IsRuntimeOutdated(process)) RestartFastJs();
          }
        } else EnsureFastJsRun_();
      }
      var wait = Stopwatch.StartNew();
      while (!isJsServerStart) {
        if (wait.ElapsedMilliseconds >= 45000) return false;
        Thread.Sleep(100);
      }
      return true;
    }

    static bool isFirstSartJs = true;
    /// <summary>Restores a verified existing service without rerunning its startup commands.</summary>
    internal static void AcceptResumedProcess(int pid) {
      isFirstSartJs = false;
      refreshTimeJsServer = DateTime.MinValue;
      lock (App.nodejsPidsLock) {
        if (!App.nodejsPids.Contains(pid.ToString())) App.nodejsPids.Add(pid.ToString());
      }
    }
    /// <summary>
    /// 订阅
    /// </summary>
    private static void CreateSubscription() {
      // 订阅模式  要使用新的客户端
      var sub = GrpcMessageBus.CreateSubscription();
      sub.OnMessage += (channel, msg) => {
        switch (channel) {
          case Channels.ListenIsJsServerStartResult:

            refreshTimeJsServer = DateTime.Now;
            if (msg != "false") {
              setJsRunning();
            } else {
              isJsServerStart = false;
              EnsureFastJsRun();
            }

            break;
          case Channels.ListenReturnOnInput:
            HandleOnInput(msg);

            break;
          case Channels.ListenCmdResult:
            HandleJsResult(msg);
            break;
          case Channels.ListenCopyText:
            MainWindow.setCopyTextManual(msg);
            F.ClipThread(() => WindowApi.copy(msg, true));
            break;
          case Channels.ListenRunCmd:
            Cmd.RunCmd(msg);

            break;
          case Channels.DefaultOpen:
            FastCmd(msg);

            break;
          // case Channels.HotkeyFromJs:
          //
          //   InitHotkeyFromJs(msg);
          //
          //   var topHwnd = TopWindowMsg.GetForegroundWindow();
          //   var TopWindow = new TopWindowMsg(topHwnd);
          //   App.mainWindow.OnTopHwndChange(TopWindow, true);
          //   break;
        }
      };
      sub.SubscribeToChannels(Channels.ListenIsJsServerStartResult,
        Channels.ListenReturnOnInput,
        Channels.ListenCmdResult,
        Channels.ListenCopyText,
        Channels.ListenRunCmd,
        // Channels.HotkeyFromJs,
        Channels.DefaultOpen);
    }

    /// <summary>Synchronizes the current UI locale with the connected JavaScript runtime.</summary>
    internal static void PublishHandshake() {
      if (App.mainWindow == null) return;
      GrpcMessageBus.Publish(Channels.ToIsJsServerStart, Json.ToJson(new {
        hwnd = App.mainWindow.Hwnd.ToString(),
        path = App.appPath,
        pythonExe = Python.ExecutablePath,
        locale = Settings.Locale,
        supportedLocales = I18n.SupportedLocales,
        version = MainWindow.version,
        hostStartupId = TaskThread.ContentStartupId,
        contentSourcesReady = TaskThread.ContentSourcesReady,
      }));
    }

    public static void setJsRunning() {
      var wasRunning = isJsServerStart;
      isJsServerStart = true;
      startupTime = DateTime.MinValue;
      refreshTimeJsServer = DateTime.Now;
      if (Interlocked.Exchange(ref jsConnectionPending, 0) != 0)
        Log.Info(I18n.T("Node.js service connected."), jsConnectionTag);
      if (!wasRunning) PublishHandshake();
      RunStartupCommands();
      TaskThread.ConfirmStartupAfterServicesReady();
    }

    /// <summary>Runs initial frequent schedules only after configuration discovery and command loading.</summary>
    internal static void RunStartupCommands() {
      using var packageRead = ScriptPackageHostBarrier.Read();
      if (ScriptConfigurationService.DeferUntilReady(RunStartupCommands)) return;
      var startupLock = Stopwatch.StartNew();
      lock (initLock) {
        if (isFirstSartJs && isJsServerStart && mCmds.Count > 0) {
          AppUpdates.StartupDiagnostic("js-startup-lock", startupLock.ElapsedMilliseconds);
          isFirstSartJs = false;
          AppUpdates.MeasureStartup("js-startup-commands", RunImmediateCommands);
        }
      }
    }

    /// <summary>Resolves configured schedules before running their initial occurrence.</summary>
    private static void RunImmediateCommands() {
      AppUpdates.MeasureStartup("js-startup-schedules", () => {
        cmdsRunImmediate.Clear();
        foreach (var command in mCmds.Where(command => !command.isInvalid && !string.IsNullOrEmpty(command.Crontab))) {
          var cron = ScriptConfigurationService.ResolveSchedule(command.FilePath, command.Crontab);
          if (cron != null && Regex.IsMatch(cron, @"^\*/\d\s+\*\s+\*\s+\*\s+\*$")) cmdsRunImmediate.Add(command);
        }
      });
      AppUpdates.MeasureStartup("js-startup-dispatch", () => {
        foreach (var command in cmdsRunImmediate) {
          command.IsAuto = true;
          command.Run();
        }
      });
    }


    // private static void InitHotkeyFromJs(string msg) {
    //   var ms = msg.Split(',');
    //   if (ms.Length > 0) {
    //     HotkeyCmd.InitFromJs(ms);
    //   }
    // }


    private static void FastCmd(string msg) {
      var ms = msg.Split(' ');
      if (ms.Length > 0)
        switch (ms[0]) {
          case "input":
            var sb = new StringBuilder();
            foreach (var s in ms)
              //\` (注意不是单引号是1旁边那个) → "
              sb.Append(s.Replace("\\`", "\"")).Append(" ");

            Log.Error(sb.ToString().Substring(5).Trim());
            fast.utils.InputKeys.Input(sb.ToString().Substring(5).Trim());

            break;
          default:

            // Legacy sidecar file opening is retired; keep other DefaultOpen commands.
            Log.Error(I18n.T("Cannot open this file type"));
            break;
        }
    }


    public static void EnsureFastJsRun() {
      if (!HasNodeProject() || NodeServiceSession.IsNodeProtocolBlocked()) return;
      if (DateTime.Now.Subtract(refreshTimeJsServer).TotalMilliseconds < timeout) return;

      Runner.aThread = () => {
        F.Debounce(() => {
          // fast.js正在运行, reStart 不会重启fast.js
          for (var i = 0; i < 6; i++) {
            // 发广播看jsServer有没有打开
            PublishHandshake();
            PublishRequest.of("isLiveJs", null);
            Thread.Sleep(1000);
            if (DateTime.Now.Subtract(refreshTimeJsServer).TotalMilliseconds < 2000) return;
          }

          isJsServerStart = false;
          Runner.aThread = () => { EnsureFastJsRun_(); };
        });
      };
    }

    const int normalTimeout = 15_000;
    const int startupGracePeriod = 2 * 60_000;
    const int startupTimeoutMultiplier = 3;
    static DateTime startupTime = DateTime.MinValue;
    static int timeout => startupTime != DateTime.MinValue &&
                          DateTime.Now.Subtract(startupTime).TotalMilliseconds < startupGracePeriod
      ? normalTimeout * startupTimeoutMultiplier
      : normalTimeout;
    public static DateTime refreshTimeJsServer = DateTime.MinValue;

    public static void RestartFastJs() {
      if (!HasNodeProject()) return;
      if (NodeServiceSession.IsNodeProtocolBlocked()) return;
      GrpcMessageBus.Publish(Channels.ToStopJsServer, ""); // 关闭 jsServer
      isJsServerStart = false;
      startupTime = DateTime.Now;
      refreshTimeJsServer = DateTime.MinValue;
      EnsureFastJsRun_(true);
    }

    /// <summary>Serializes launches so watchdog and manual restarts cannot create parallel candidates.</summary>
    private static void EnsureFastJsRun_(bool isSure = false) {
      if (ServiceEndpoints.HostPort <= 0) return;
      lock (jsLaunchLock) {
        StartFastJsProcess(isSure);
      }
    }

    /// <summary>Releases only this installation's verified bundled interpreter before a whole-package update.</summary>
    internal static bool StopBundledNodeForUpdate() {
      if (!Settings.IsBundledNodeProject || !HasRunningRememberedJs(out var pid)) return true;
      using (var process = NodeServiceSession.OpenRememberedProcess(pid, out _, out _)) {
        if (process == null) return !HasRunningRememberedJs(out _);
        if (!string.Equals(System.IO.Path.GetFullPath(NodeProcessIdentity.ExecutablePath(process)),
            System.IO.Path.GetFullPath(Settings.NodeExecutablePath), StringComparison.OrdinalIgnoreCase)) return true;
      }
      NodeServiceSession.Start();
      return StopRememberedJs(pid);
    }

    /// <summary>Replaces only the exact remembered Node process after a bounded graceful shutdown.</summary>
    private static bool StopRememberedJs(int pid) {
      using (var process = NodeServiceSession.OpenRememberedProcess(pid, out var entryChanged, out var created)) {
        if (process == null) {
          if (!HasRunningRememberedJs(out _)) return true;
          Log.ErrorOnlyLog(string.Format(
            I18n.T("Node replacement blocked because the remembered process identity could not be verified. {0}"),
            NodeServiceSession.ReconnectStatus(pid)));
          NodeServiceSession.WarnReplacementBlocked(pid);
          return false;
        }
        Log.ErrorOnlyLog(string.Format(
          I18n.T("Node reconnect timed out while replacing remembered process {0}. {1}"),
          pid, NodeServiceSession.ReconnectStatus(pid)));
        if (entryChanged) Interlocked.Exchange(ref jsConnectionPending, 1);
        ReportJsConnectionStatus("Stopping the previous Node.js service...");
        try {
          // A disconnected stream is recoverable here because exit is verified independently below.
          GrpcMessageBus.Publish(Channels.ToStopJsServer, "", backgroundRequest: true);
          if (process.WaitForExit(1000)) return true;
          NodeServiceSession.RequestRetirement(pid);
          if (process.WaitForExit(15000)) return true;
          Interlocked.Exchange(ref jsConnectionPending, 1);
          Log.Error(I18n.T("Node.js service did not respond to shutdown; terminating it and restarting."), jsConnectionTag);
          if (NodeProcessIdentity.TerminateRecordedProcess(pid, created, 3000)) return true;
          Log.Error(I18n.T("Remembered Node process did not exit; replacement was not started."));
        } catch (InvalidOperationException error) {
          if (NodeProcessIdentity.IsRecordedProcessRunning(pid, created, out _) == false) return true;
          Log.ErrorOnlyLog(error);
          Log.Error(I18n.T("Remembered Node process could not be stopped; replacement was not started."));
        } catch (Exception error) {
          Log.Error(error);
        }
        return false;
      }
    }

    /// <summary>Reports a missing installed interpreter without changing the optional-service or configuration rules.</summary>
    private static bool HasNodeProject() {
      if (!string.IsNullOrWhiteSpace(Settings.NodeProjectRoot)) return true;
      if (Settings.UsesBundledNodeExecutable && DateTime.Now.Subtract(refreshTimeJsServer).TotalMilliseconds >= timeout) {
        refreshTimeJsServer = DateTime.Now;
        Log.Error(new FileNotFoundException("Default Node.js service layout is missing or incomplete; verify the application-local fastjs entry/runtime and node.exe. No PATH fallback is permitted.", System.IO.Path.Combine(App.appPath, "fastjs", "fast.js")));
      }
      return false;
    }
    /// <summary>Builds a hidden Node launch and maps protected runtime assets to writable state only for bundled starters.</summary>
    internal static ProcessStartInfo CreateNodeStartInfo(string projectRoot, string executable, string runtimeRoot, string dataRoot) {
      var start = new ProcessStartInfo(executable) {
        Arguments = "--max-old-space-size=4906 --trace-deprecation \"" + System.IO.Path.Combine(projectRoot, "fast.js") + "\"",
        WorkingDirectory = projectRoot, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardError = true, RedirectStandardOutput = true,
        StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8
      };
      start.EnvironmentVariables["isRunFromFast"] = "1";
      if (!string.IsNullOrWhiteSpace(runtimeRoot) && !string.IsNullOrWhiteSpace(dataRoot)) {
        start.EnvironmentVariables["FASTJS_RUNTIME_ROOT"] = runtimeRoot;
        start.EnvironmentVariables["FASTJS_DATA_ROOT"] = dataRoot;
        start.EnvironmentVariables["PATH"] = System.IO.Path.GetDirectoryName(executable) + ";" + Environment.SystemDirectory;
        start.EnvironmentVariables["COMSPEC"] = System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe");
        start.EnvironmentVariables.Remove("NODE_OPTIONS");
        start.EnvironmentVariables.Remove("NODE_PATH");
      }
      return start;
    }

    /// <summary>Checks the selected interpreter without loading application code or inheriting Node hooks.</summary>
    internal static string CheckNodeRuntime(string executable, bool bundled) {
      if (bundled && (!System.IO.Path.IsPathRooted(executable) || !File.Exists(executable)))
        throw new FileNotFoundException("Bundled Node.js runtime is missing; no PATH fallback is permitted.", executable);
      var start = new ProcessStartInfo(executable) {
        Arguments = "--input-type=commonjs -p \"[process.version,process.execPath,process.arch,typeof require('node:module').registerHooks].join('\\n')\"",
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
      };
      start.EnvironmentVariables.Remove("NODE_OPTIONS");
      start.EnvironmentVariables.Remove("NODE_PATH");
      using (var process = Process.Start(start)) {
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(5000)) {
          process.Kill();
          process.WaitForExit(1000);
          throw new InvalidOperationException("Node.js runtime inspection timed out.");
        }
        var text = output.GetAwaiter().GetResult();
        error.GetAwaiter().GetResult();
        var lines = text.TrimEnd('\r', '\n').Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        Version version;
        if (process.ExitCode != 0 || text.Length > 4096 || lines.Length != 4 ||
            !Version.TryParse(lines[0].TrimStart('v'), out version) ||
            !System.IO.Path.IsPathRooted(lines[1]))
          throw new InvalidOperationException("Node.js runtime inspection returned invalid version/path information.");
        if (bundled && (version < new Version(24, 19, 0) || lines[2] != "x64" || lines[3] != "function" ||
            !string.Equals(System.IO.Path.GetFullPath(executable), System.IO.Path.GetFullPath(lines[1]), StringComparison.OrdinalIgnoreCase)))
          throw new InvalidOperationException("Bundled Node.js requires x64 Node >= 24.19.0 with registerHooks at the packaged executable path.");
        return "mode=" + (bundled ? "bundled" : "configured-project") + ";version=" + lines[0] + ";arch=" + lines[2] + ";executable=" + lines[1];
      }
    }

    /// <summary>Tracks the actual Node process even before its startup handshake succeeds.</summary>
    private static void StartFastJsProcess(bool isSure) {
      if (!HasNodeProject() || NodeServiceSession.IsNodeProtocolBlocked()) return;
      if (!isJsServerStart || isSure) {
        if (!isSure && DateTime.Now.Subtract(refreshTimeJsServer).TotalMilliseconds < timeout) {
          return;
        }

        var nodeExecutable = Settings.NodeExecutablePath;
        try {
          if (Settings.UsesBundledNodeExecutable && (!File.Exists(System.IO.Path.Combine(Settings.NodeProjectRoot, "fast.js")) ||
              !File.Exists(System.IO.Path.Combine(Settings.NodeRuntimePackageRoot, "fast.js"))))
            throw new FileNotFoundException("Default Node.js service entry or runtime library is missing; preserve and verify the existing application-local service directories.");
          var runtime = AppUpdates.MeasureStartup("node-interpreter-check", () => CheckNodeRuntime(nodeExecutable, Settings.UsesBundledNodeExecutable));
          if (AppUpdates.DiagnosticTimingEnabled) Log.log.Info("NODE-RUNTIME " + runtime);
        }
        catch (Exception error) { refreshTimeJsServer = DateTime.Now; Log.Error(error); return; }
        if ((!isSure && isJsServerStart) || NodeServiceSession.IsNodeProtocolBlocked()) return;
        if (HasRunningRememberedJs(out var rememberedPid) && !AppUpdates.MeasureStartup("node-retire-previous", () => StopRememberedJs(rememberedPid))) {
          refreshTimeJsServer = DateTime.Now;
          return;
        }

        if (NodeServiceSession.IsNodeProtocolBlocked()) return;
        if (refreshTimeJsServer != DateTime.MinValue && AppUpdates.DiagnosticTimingEnabled) {
          Log.log.Info("Node service did not respond; attempting recovery.");
        }

        isFirstSartJs = true;
        ReportJsConnectionStatus("Starting Node.js service...");

        refreshTimeJsServer = DateTime.Now;
        var jsDir = Settings.NodeProjectRoot;

        var previous = App.nodejsProcess;
        if (previous != null) {
          try {
            if (!previous.HasExited) {
              previous.Kill();
              if (!previous.WaitForExit(3000)) {
                Log.Error(I18n.T("Previous Fast Node process did not exit; replacement was not started."));
                return;
              }
            }
          } catch (InvalidOperationException) {
            // The tracked process has already exited.
          } catch (Exception error) {
            Log.Error(error);
            return;
          }
        }

        {
          List<string> nodejsPids;
          lock (App.nodejsPidsLock) {
            nodejsPids = App.nodejsPids.ToList();
          }

          foreach (var nodejsPid in nodejsPids) {
            if (!NodeServiceSession.IsKnownProcess(int.Parse(nodejsPid))) continue;
            if (!StopRememberedJs(int.Parse(nodejsPid))) return;
          }
          lock (App.nodejsPidsLock) App.nodejsPids.Clear();
        }

        var bundled = Settings.IsBundledNodeProject;
        if (!Settings.UsesBundledNodeExecutable) AppUpdates.UpdateProjectRuntime(jsDir, nodeExecutable);
        var proc = new Process { StartInfo = CreateNodeStartInfo(jsDir, nodeExecutable,
          bundled ? Settings.NodeRuntimeProjectRoot : null, bundled ? App.writableRoot : null) };
        if (Settings.UsesBundledNodeExecutable) {
          proc.StartInfo.EnvironmentVariables.Remove("NODE_OPTIONS");
          proc.StartInfo.EnvironmentVariables.Remove("NODE_PATH");
        }
        {
          proc.StartInfo.EnvironmentVariables.Remove(OpenServiceAuth.EnvironmentKey);
          proc.StartInfo.EnvironmentVariables.Remove("FAST_CREDENTIAL_SESSION");
          NodeServiceSession.PrepareLaunch(proc.StartInfo);
        }

        var output = new StringBuilder();
        var outputLock = new object();
        var captureStartup = true;
        Action<DataReceivedEventArgs, bool> drain = (args, isError) => {
          if (args.Data == null) return;
          if (Regex.IsMatch(args.Data, "\\A\\{\"operation\":\"startup\",\"phase\":\"node-bind\",\"thread\":\"node-event-loop\",\"elapsedMs\":\\d+,\"status\":\"READY\"\\}\\z")) return;
          var startup = Regex.Match(args.Data, "\\A\\{\"operation\":\"startup\",\"phase\":\"(runtime-entry|session-admission|grpc-ready|http-endpoint-publish|session-endpoint-timeout|session-handshake-timeout|initial-refresh|config-(?:first|second)-(?:inventory|host-state|feature-effects)|controller-(?:first|second)-(?:inventory|inspect|identities|snapshot|backup|observations)|host-inspect|bindings-first-wait|bindings-first-build|bindings-second-wait|bindings-second-build|browser-socket|socket-import|node-init|node-init-(?:[1-9]|[12][0-9]|3[0-2])-(?:admit|import|main|track)|f13-warmup|hotkey-publish|watcher-setup)\",\"thread\":\"node-event-loop\",\"elapsedMs\":([0-9]{1,10}),\"status\":\"(begin|ok|failed)\",\"code\":\"(NONE|HOST_SESSION_EXPIRED|CONFIGURATION_NOT_READY|PRODUCTION_BRIDGE_UNAVAILABLE|NODE_STARTUP_FAILED)\"\\}\\z");
          if (startup.Success) {
            AppUpdates.StartupDiagnostic("node-" + startup.Groups[1].Value, long.Parse(startup.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture),
              startup.Groups[3].Value, startup.Groups[4].Value);
            return;
          }
          // Preserve only fixed admission classifications after startup capture ends.
          var admission = Regex.Match(args.Data, "\\A\\{\"operation\":\"feature-module-resolve\",\"phase\":\"entry-admission\",\"thread\":\"node-event-loop\",\"status\":\"REJECTED\",\"role\":\"(own-entry|different-feature|no-active-invocation|invalid-invocation|missing-graph|outside-graph|static-target-mismatch|dynamic-target-not-admitted)\"\\}\\z");
          if (admission.Success) {
            Log.log.Info("NODE-ADMISSION operation=feature-module-resolve;phase=entry-admission;code=" + admission.Groups[1].Value);
            return;
          }
          var backup = isError ? Regex.Match(args.Data, "\\ABACKUP-STATUS stage=(begin|end|error);code=(BACKUP_RESTORE_RECOVERY_REQUIRED|BACKUP_RESTORE_PENDING|BACKUP_DATA_INVALID|BACKUP_CUSTODY_INVALID|BACKUP_STORAGE_UNAVAILABLE|BACKUP_PUBLISH_FAILED|BACKUP_STATE_CHANGED|BACKUP_NOT_CONFIGURED|IDENTITY_SCAN_INCOMPLETE|TRUST_REVIEW_PENDING|COMMIT_OUTCOME_UNKNOWN|BACKUP_WRITE_FAILED|BACKUP_INVALID|BACKUP_RECONCILE_FAILED|BACKUP_UNLOCK_REQUIRED|BACKUP_SETUP_REQUIRED|REVISION_CONFLICT|BACKUP_STATUS_READ_FAILED|HOST_SESSION_EXPIRED|PENDING|OK);category=(transport|validation|publisher|session|success);elapsedMs=([0-9]{1,5})\\z") : Match.Empty;
          if (backup.Success && int.Parse(backup.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture) <= 60000) {
            if (backup.Groups[1].Value == "error" || Environment.GetEnvironmentVariable("FAST_CONFIG_BACKUP_DIAGNOSTICS") == "1")
              Log.ErrorOnlyLog(args.Data);
            return;
          }
          lock (outputLock) {
            if (isError && captureStartup && output.Length < 60000) output.AppendLine(args.Data);
          }
        };
        proc.OutputDataReceived += (sender, args) => drain(args, false);
        proc.ErrorDataReceived += (sender, args) => drain(args, true);
        proc.Start();
        App.nodejsProcess = proc;
        RememberJsPid(proc.Id);
        // Drain both pipes for the full process lifetime, even after startup logging ends.
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        {
          try { NodeServiceSession.RememberLaunch(proc, System.IO.Path.Combine(jsDir, "fast.js")); }
          catch (Exception error) { Log.Error(I18n.T("Node service registration could not be saved; the process has been preserved.") + " " + error.GetType().Name); }
        }
        Runner.aThread = () => {
          Thread.Sleep(3000);
          string info;
          lock (outputLock) {
            captureStartup = false;
            info = output.ToString();
            output.Clear();
          }
          if (!string.IsNullOrWhiteSpace(info)) {
            Log.Error(info, "", IconFont.js + " " + I18n.T("Start JS service") + ":", true);
          } else if (ReferenceEquals(App.nodejsProcess, proc) && proc.HasExited && proc.ExitCode != 0) {
            Log.Error("Node service exited during startup with code " + proc.ExitCode + ".");
          }
        };
      }
    }


    /// <summary>
    /// 处理 js 返回
    /// </summary>
    /// <param name="msg"></param>
    private static void HandleJsResult(string msg) {
      if (msg == "{}") return;

      var isTemporary = false;
      try {
        var jsResult = Json.ToObject<JsResultBean>(msg);
        if (jsResult?.type == "autoDotAfterPositionComplete") {
          if (long.TryParse(jsResult.autoDotToken, out var positionToken) && PublishRequest.TakeCompletion(jsResult.autoDotResponseId, "afterPosition", positionToken, out var positionCompletion))
            positionCompletion.callback?.Invoke(jsResult.success ? new Dictionary<string, object>() : new Dictionary<string, object> { ["msg"] = "After-position callback failed" });
          return;
        }
        if (jsResult?.type == "autoDotComplete") {
          if (long.TryParse(jsResult.autoDotToken, out var completionToken) && PublishRequest.TakeCompletion(jsResult.autoDotResponseId, "autoDotCompletion", completionToken, out var completion))
            completion.callback?.Invoke(new Dictionary<string, object> { ["success"] = jsResult.success });
          return;
        }
        if (jsResult?.type == "inputTiming") {
          var timing = InputTiming.Resolve(jsResult.Tag ?? "");
          var point = Regex.Match(jsResult.content ?? "", @"\A(node-[a-z-]{1,64});phaseMs=([0-9]{1,6}\.[0-9]{3})\z");
          if (timing != null && point.Success)
            timing.Mark(point.Groups[1].Value, phaseMilliseconds: double.Parse(point.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
          return;
        }
        isTemporary = jsResult?.Tag == MainWindow.TemporaryInfoTag;
        if (isTemporary) {
          if (jsResult.type == "info") App.mainWindow.ResultHandler(new ResultBean {
            Info = jsResult.content, Tag = MainWindow.TemporaryInfoTag, IsPlainText = true, IsLaterDisplay = false
          });
          jsResult.content = null;
          return;
        }

        if (jsResult != null)
          switch (jsResult.type) {
            case "input":
              WindowsTerminalInput.RunResponse(jsResult.Tag, () =>
                InputTiming.Run(InputTiming.Resolve(jsResult.Tag ?? ""), () => {
                InputTiming.Point("node-input-received");
                return CmdBeanHandler.WithAutoDotToken(long.TryParse(jsResult.autoDotToken, out var token) ? token : 0, () => CmdBeanHandler.Run(new CmdBean() {
                  IsNotChangeUI = true,
                  WhatEnum = CmdWhatEnum.Input,
                  IcoString = IconFont.js,
                  Executor = jsResult.content,
                  FilePath = jsResult.filePath,
                  IsUseForLastWindow = true,
                }));
              }));
              break;
            case "scriptWithoutHotkey": // js 热键
              F.RunUI(() => { App.mainWindow.UnAllHotkey(); });
              CmdBeanHandler.isRunningScriptWithoutHotkey = true;
              CmdBeanHandler.WithAutoDotToken(long.TryParse(jsResult.autoDotToken, out var scriptToken) ? scriptToken : 0, () => CmdBeanHandler.Run(new CmdBean() {
                IsNotChangeUI = true,
                WhatEnum = CmdWhatEnum.Input,
                IcoString = IconFont.js,
                Executor = jsResult.content,
              }, () => {
                F.Debounce(1000, () => {
                  F.RunUI(() => {
                    CmdBeanHandler.isRunningScriptWithoutHotkey = false;
                    App.mainWindow.RegistHotkeys();
                  });
                });
              }));
              break;
            case "showMsg":
              Log.Show("", jsResult.content, jsResult.Tag, jsResult.isError == true);
              break;
            case "info":
              // 成功提示音
              if (!App.mainWindow.IsVisible &&
                  Regex.IsMatch(jsResult.content, "^\\s*(\\[ok]|\\[success])")) {
                Sound.msgSound?.Play();
              }


              var infoResult = new ResultBean() {
                Title = jsResult.title == null ? string.Empty : $"{IconFont.js} {jsResult.title}",
                Info = jsResult.content,
                IsLaterDisplay = jsResult.isLaterDisplay ?? false,
                Tag = jsResult.Tag,
              };
              if (jsResult.scriptLog == true) {
                Log.WithResultScriptIdentity(infoResult, jsResult.scriptId, jsResult.sourceId);
                Log.PersistScriptResultInfo(infoResult);
              }
              App.mainWindow.ResultHandler(infoResult);
              break;
            case "log":
              if (string.IsNullOrWhiteSpace(jsResult.title)) {
                var regex = new Regex(@"(?<firstLine>.+)(?<other>[\s\S]+$)");
                var match = regex.Match(jsResult.content);
                while (match.Success) {
                  var firstLine = match.Groups["firstLine"].Value;
                  var other = match.Groups["other"].Value;
                  if (F.HasIcon(firstLine)) {
                    jsResult.title = firstLine;
                    jsResult.content = other;
                  }

                  match = match.NextMatch();
                }
              }

              if (!string.IsNullOrWhiteSpace(jsResult.title)) {
                if (!F.HasIcon(jsResult.title)) {
                  jsResult.title = $"{IconFont.js} {jsResult.title}";
                }
              }

              App.mainWindow.ResultHandler(Log.WithResultScriptIdentity(new ResultBean() {
                Title = jsResult.title,
                Error = jsResult.content,
                Tag = jsResult.Tag,
                IsLaterDisplay = jsResult.isLaterDisplay ?? false
              }, jsResult.scriptId, jsResult.sourceId));


              break;
            case "hasPerfectMatch": // 有完美匹配命令  不用弹窗
              App.mainWindow.lastHasPerfectMatchTime = DateTime.Now;
              break;
            case "switchWindow": // 切换窗口
              if (Regex.IsMatch(jsResult.content, @"^\d+$")) {
                WindowApi.SetForeground(new IntPtr(long.Parse(jsResult.content)));
                break;
              }

              if (jsResult.content.StartsWith("{")) {
                var dict = Json.ToDict(jsResult.content);

                string process = (string)dict["process"];
                string title = (string)dict["title"];
                foreach (var info in TaskThread.WindowInfos.Values) {
                  if (process == WindowApi.GetProcess(info.hwnd).ProcessName) {
                    if (info.windowName.StartsWith(title)) {
                      WindowApi.SetForeground(info.hwnd);
                      break;
                    }
                  }
                }
              }

              break;

            default:
              Log.Error(msg);
              Log.Error(jsResult.type + " → HandleJsReuslt TODO");
              break;
          }
      } catch (Exception e) {
        if (isTemporary || (msg?.Contains(MainWindow.TemporaryInfoTag) ?? false)) return;
        Log.Error(e.Message + "\n" + e.StackTrace + "\n" + I18n.T("js returned malformed JSON") + ": " + msg);
      }
    }

    private static void OnSelected(object sender, EventArgs e) {
      var cmdBean = sender as CmdBean;
      utils.Runner.aThread = () => {
        if (cmdBean == null || !ScriptConfigurationService.AllowsExecution(cmdBean.FilePath)) return;
        var child = cmdBean.ExecutionChild;
        cmdBean.Arguments = App.mainWindow.Arguments;
        CmdBeanHandler.handleHas(cmdBean);
        var jsCmd = CmdBeanHandler.getJsCmdBean(cmdBean, child, true);
        jsCmd.typeEvent = "onSelected";
        GrpcMessageBus.Publish(Channels.ToRunJsCmd, Json.ToJson(jsCmd));
      };
    }

    /// <summary>
    /// 处理 onInput 返回
    /// </summary>
    /// <param name="msg"></param>
    private static void HandleOnInput(string msg) {
      var jsResult = Json.ToObject<JsResultBean>(msg);


      if (jsResult != null)
        switch (jsResult.type) {
          case "info":
            App.mainWindow.ResultHandler(new ResultBean() {
              Title = jsResult.title == null ? string.Empty : $"{IconFont.js} {jsResult.title}",
              Info = jsResult.content,
              IsLaterDisplay = true
            });
            break;

          default:
            Log.Error(jsResult.type + " → HandleOnInput TODO");
            break;
        }
    }
  }
}
