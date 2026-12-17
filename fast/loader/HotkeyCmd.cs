using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using fast.cmds;
using fast.common.utils;
using fast.sys;
using fast.utils;
using JiebaNet.Segmenter.Common;
using ServiceStack.Common;
using ServiceStack.Text;
using InputKeys = fast.utils.InputKeys;

namespace fast.loader {
  /// <summary>
  /// 热键
  /// HotkeyHelper.cs
  /// </summary>
  [Loader]
  public static class HotkeyCmd {
    // [process]
    public static Dictionary<string, List<Hotkey>> ProcessHotkeys = new Dictionary<string, List<Hotkey>>();
    public static Dictionary<string, List<CmdBean>> cmdsOfFile = new Dictionary<string, List<CmdBean>>();

    const string mouseRightHotkey = "mouse-right";

    /// <summary>Gets the localized explanation that Windows reserves F12.</summary>
    private static string ReservedF12Message() {
      return I18n.TLong(new Dictionary<string, string> {
        ["ko"] = "F12는 Windows에서 디버거용으로 예약되어 있어 등록할 수 없습니다. 다른 단축키를 선택하세요.", ["en"] = "Cannot register F12: Windows reserves it for the debugger. Choose another hotkey.",
        ["zh-CN"] = "无法注册热键 F12：Windows 将 F12 保留给调试器，请更换其他热键。",
        ["zh-TW"] = "無法註冊 F12：Windows 將 F12 保留給偵錯工具，請更換其他快速鍵。",
        ["es"] = "No se puede registrar F12: Windows lo reserva para el depurador. Elija otra tecla de acceso rápido.",
        ["ja"] = "F12 を登録できません。Windows ではデバッガー用に予約されています。別のホットキーを選んでください。",
        ["de"] = "F12 kann nicht registriert werden: Windows reserviert die Taste für den Debugger. Wähle einen anderen Hotkey.",
        ["fr"] = "Impossible d’enregistrer F12 : Windows la réserve au débogueur. Choisissez un autre raccourci clavier."
      });
    }

    /// <summary>
    /// 注册后的热键对应命令 [Hotkey][进程名]
    /// </summary>
    public static Dictionary<Hotkey, Dictionary<string, List<CmdBean>>> HotkeyCmds =
      new Dictionary<Hotkey, Dictionary<string, List<CmdBean>>>();

    public static Dictionary<Hotkey, Dictionary<string, List<CmdBean>>> WindowHotkeyCmds =
      new Dictionary<Hotkey, Dictionary<string, List<CmdBean>>>();

    public static HashSet<string> names = new HashSet<string>();
    public static Dictionary<string, CmdBean> mouseRightCmds = new Dictionary<string, CmdBean>();
    private static int initialized;

    /// <summary>Activates hotkeys once after background configuration discovery completes.</summary>
    public static void Init() {
      using var packageRead = ScriptPackageHostBarrier.Read();
      if (ScriptConfigurationService.DeferUntilReady(Init)) return;
      if (Interlocked.CompareExchange(ref initialized, 1, 0) != 0) return;
      try { InitCore(cmdDirs.Any() ? ScriptConfigurationService.AllowedHotkeyFiles() : null); }
      catch { Interlocked.Exchange(ref initialized, 0); throw; }
    }

    /// <summary>Loads and registers the current authorized hotkey rules.</summary>
    private static void InitCore(HashSet<string> allowed) {
      if (cmdDirs.Any()) {
        ReadJsCmds(allowed);
      }


      //读取热键文件信息
      var directory = new DirectoryInfo(Path.Combine(App.binDirectory, "hotkey"));
      foreach (var file in directory.Exists ? directory.GetFiles("*.scs", SearchOption.AllDirectories) : Array.Empty<FileInfo>()) {
        var upperName = file.Name.Substring(0, file.Name.Length - 4).ToUpper();
        var keys = upperName.Split('+');


        var hasCtrl = upperName.Contains("CTRL");
        var hasShift = upperName.Contains("SHIFT");
        var hasAlt = upperName.Contains("ALT");
        var hasWin = upperName.Contains("WIN");

        Keys? firstKey = null;

        foreach (var key in keys) {
          if (!key.Contains("CTRL")
              && !key.Contains("SHIFT")
              && !key.Contains("ALT")
              && !key.Contains("WIN")) {
            var o = InputKeys.GetKeys(key);


            if (o != null) {
              firstKey = (Keys)o;
            }

            break;
          }
        }

        if (firstKey != null) {
          Hotkey hotkey = GetOrCreateHotkey(
            (uint)((hasAlt ? 1 : 0) | (hasCtrl ? 2 : 0) | (hasShift ? 4 : 0) | (hasWin ? 8 : 0)),
            (Keys)firstKey);


          names.Add(Regex.Replace(upperName, @"\+", " ").ToLower());

          ReadCmds(file.FullName, hotkey);
        }
      }

      foreach (var command in HotkeyCmds.Values
                 .Concat(WindowHotkeyCmds.Values)
                 .SelectMany(groups => groups.Values)
                 .SelectMany(commands => commands)
                 .Concat(mouseRightCmds.Values)
                 .Concat(cmdsOfFile.Values.SelectMany(commands => commands))
                 .Distinct()) command.SealModel();
      App.mainWindow.RegistHotkeys();
    }


    static void InitFromJs(List<CmdBean> cmdBeans, string hotkeyStr) {
      if (hotkeyStr == mouseRightHotkey) {
        foreach (var cmd in cmdBeans) {
          mouseRightCmds[cmd.SourceName] = cmd;
        }

        return;
      }

      Hotkey hotkey = getHotkey(hotkeyStr);
      if (hotkey != null) {
        if (hotkey.Keys == Keys.F12) {
          Log.Error(
            $"{ReservedF12Message()}\n  {MarkdownRenderer.gotoUi(cmdBeans.FirstOrDefault()?.FilePath)}");
          return;
        }

        if (!HotkeyCmds.ContainsKey(hotkey)) {
          HotkeyCmds[hotkey] = new Dictionary<string, List<CmdBean>>();
        }

        foreach (var cmd in cmdBeans) {
          foreach (var name in Regex.Split(cmd.SourceName, @"\s*\|\s*")) {
            var process = name.Trim().ToLower();
            if (process == ".*") process = "*";
            if (AddWindowHotkey(hotkey, process, cmd)) continue;
            if (!ProcessHotkeys.ContainsKey(process)) {
              ProcessHotkeys[process] = new List<Hotkey>();
            }

            ProcessHotkeys[process].Add(hotkey);

            if (!HotkeyCmds[hotkey].ContainsKey(process)) {
              HotkeyCmds[hotkey][process] = new List<CmdBean>();
            }

            HotkeyCmds[hotkey][process].Add(cmd);
          }

          names.Add(Regex.Replace(hotkeyStr.Trim().ToLower(), @"\s*\+\s*", " "));
        }
      } else {
        foreach (var cmd in cmdBeans) {
          if (cmd.Executor.Trim() == mouseRightHotkey) {
            List<string> processes = new List<string>();
            if (cmd.SourceName.Contains("|")) {
              foreach (var s in Regex.Split(cmd.SourceName, @"\s*\|\s*")) {
                processes.Add(s);
              }
            } else {
              processes.Add(cmd.SourceName);
            }

            foreach (var p in processes) {
              mouseRightCmds[p.Trim().ToLower()] = cmd;
            }

            continue;
          }


          Hotkey hot = getHotkey(cmd.Executor);
          if (hot != null) {
            if (hot.Keys == Keys.F12) {
              Log.Error($"{ReservedF12Message()}\n  {MarkdownRenderer.gotoUi(cmd.FilePath)}");
              continue;
            }

            if (!HotkeyCmds.ContainsKey(hot)) {
              HotkeyCmds[hot] = new Dictionary<string, List<CmdBean>>();
            }

            List<string> processes = new List<string>();
            if (cmd.SourceName.Contains("|")) {
              foreach (var s in Regex.Split(cmd.SourceName, @"\s*\|\s*")) {
                processes.Add(s);
              }
            } else {
              processes.Add(cmd.SourceName == ".*" ? "*" : cmd.SourceName);
            }

            foreach (var p in processes) {
              var process = p.Trim().ToLower();
              if (AddWindowHotkey(hot, process, cmd)) continue;
              if (!ProcessHotkeys.ContainsKey(process)) {
                ProcessHotkeys[process] = new List<Hotkey>();
              }

              ProcessHotkeys[process].Add(hot);

              if (!HotkeyCmds[hot].ContainsKey(process)) {
                HotkeyCmds[hot][process] = new List<CmdBean>();
              }

              HotkeyCmds[hot][process].Add(cmd);
            }

            names.Add(Regex.Replace(cmd.Executor.Trim().ToLower(), @"\s*\+\s*", " "));
          } else {
            Log.Error($"{cmd.Executor} {I18n.TLong(new Dictionary<string, string> {
              ["ko"] = "의 형식이 잘못되었습니다. 예:", ["en"] = "has an invalid format; example:", ["zh-CN"] = "格式无效，例如:",
              ["zh-TW"] = "格式無效，例如:", ["es"] = "tiene un formato no válido; por ejemplo:",
              ["ja"] = "の形式が無効です。例:", ["de"] = "hat ein ungültiges Format; Beispiel:",
              ["fr"] = "a un format non valide ; exemple :"
            })} ctrl+shift+f\n  {cmd.FilePath}");
          }
        }
      }
    }

    private static Hotkey getHotkey(string hotkeyStr) {
      if (string.IsNullOrWhiteSpace(hotkeyStr)) return null;

      var upperName = hotkeyStr.Trim().ToUpper();

      var keys = upperName.Split('+');


      var hasCtrl = upperName.Contains("CTRL");
      var hasShift = upperName.Contains("SHIFT");
      var hasAlt = upperName.Contains("ALT");
      var hasWin = upperName.Contains("WIN");

      Keys? firstKey = null;

      foreach (var key in keys) {
        if (!key.Contains("CTRL")
            && !key.Contains("SHIFT")
            && !key.Contains("ALT")
            && !key.Contains("WIN")) {
          var o = InputKeys.GetKeys(key);


          if (o != null) {
            firstKey = (Keys)o;
          }

          break;
        }

        // 单键 f11...
        if (keys.Length == 1) {
          if (Regex.IsMatch(key, @"^[Ff]\d{2,}$")) {
            var o = InputKeys.GetKeys(key);


            if (o != null) {
              firstKey = (Keys)o;
            }
          }
        }
      }

      Hotkey hotkey = null;
      if (firstKey != null) {
        hotkey = GetOrCreateHotkey(
          (uint)((hasAlt ? 1 : 0) | (hasCtrl ? 2 : 0) | (hasShift ? 4 : 0) | (hasWin ? 8 : 0)),
          (Keys)firstKey);
      }

      return hotkey;
    }

    /// <summary>Shares one native registration identity across command branches for the same chord.</summary>
    private static Hotkey GetOrCreateHotkey(uint modifiers, Keys key) {
      return HotkeyCmds.Keys.Concat(WindowHotkeyCmds.Keys)
               .FirstOrDefault(hotkey => hotkey.Ctrlkey == modifiers && hotkey.Keys == key)
             ?? new Hotkey { Ctrlkey = modifiers, Keys = key };
    }

    /// <summary>Routes exact host-process scopes to main-window shortcuts instead of native hotkeys.</summary>
    private static bool AddWindowHotkey(Hotkey hotkey, string process, CmdBean command) {
      if (!string.Equals(process, "FastGoTo", StringComparison.OrdinalIgnoreCase)) return false;
      if (!WindowHotkeyCmds.TryGetValue(hotkey, out var groups)) {
        groups = new Dictionary<string, List<CmdBean>>();
        WindowHotkeyCmds[hotkey] = groups;
      }
      if (!groups.TryGetValue("fastgoto", out var commands)) {
        commands = new List<CmdBean>();
        groups["fastgoto"] = commands;
      }
      commands.Add(command);
      return true;
    }


    public static int Count() {
      return ProcessHotkeys.Count;
    }

    private static void ReadCmds(string file, Hotkey hotkey) {
      lastExecutor = null;
      using (StreamReader streamReader = new StreamReader(file, EncodingType.GetType(file))) {
        ReadCmd(streamReader, null, hotkey, file);
      }
    }


    public static DirectoryInfo cmdDir => new DirectoryInfo(System.IO.Path.Combine(Settings.NodeProjectRoot, "hotkey"));
    public static IEnumerable<DirectoryInfo> cmdDirs => Settings.GetNodeProjectDirectories("hotkey");

    private static void ReadJsCmds(HashSet<string> allowed) {
      foreach (var file in cmdDirs.SelectMany(Js.GetScriptFiles))
        if (allowed.Contains(file.FullName)) ReadJsFile(file);
    }

    private static void ReadJsFile(FileInfo file) {
      var cmds = GetCmd(file, out _, true);
      var hotkeyStr = Path.GetFileNameWithoutExtension(file.Name);
      var useFilenameHotkey = hotkeyStr == mouseRightHotkey || getHotkey(hotkeyStr) != null;
      var childCommands = cmds.Where(cmd =>
        !string.Equals(cmd.Executor, file.FullName, StringComparison.OrdinalIgnoreCase)).ToList();
      var hasHotkeyCases = childCommands.Any() && childCommands.All(cmd =>
        cmd.Executor.Trim() != "*" &&
        (cmd.Executor.Trim() == mouseRightHotkey || getHotkey(cmd.Executor) != null));

      if (useFilenameHotkey && childCommands.Any() && !hasHotkeyCases) {
        var defaultCommand = cmds.FirstOrDefault(cmd =>
          string.Equals(cmd.Executor, file.FullName, StringComparison.OrdinalIgnoreCase));
        if (defaultCommand != null) {
          var childProcesses = new HashSet<string>(childCommands.Select(cmd => cmd.SourceName),
            StringComparer.OrdinalIgnoreCase);
          var defaultProcesses = string.IsNullOrWhiteSpace(defaultCommand.OnlyForProcessName)
            ? new[] { "*" }
            : Regex.Split(defaultCommand.OnlyForProcessName, @"\s*\|\s*")
              .Select(name => name == ".*" ? "*" : name)
              .Where(name => !childProcesses.Contains(name))
              .ToArray();
          defaultCommand.Name = string.Join("|", defaultProcesses);
          if (string.IsNullOrWhiteSpace(defaultCommand.SourceName)) cmds.Remove(defaultCommand);
        }
      } else {
        foreach (var cmd in cmds) {
          // Name ➞ process
          // Executor ➞ hotkey
          if (!string.IsNullOrWhiteSpace(cmd.OnlyForProcessName)) cmd.Name = cmd.OnlyForProcessName;
          else if (hasHotkeyCases || useFilenameHotkey) cmd.Name = "*";
        }

        if (hasHotkeyCases) hotkeyStr = null;
      }

      InitFromJs(cmds, hotkeyStr);
    }

    /// <summary>Replaces one script's hotkey bindings and re-registers existing in-memory rules without rescanning other files.</summary>
    internal static void ReloadFile(string file) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      var allowed = !File.Exists(file) || ScriptConfigurationService.AllowedHotkeyFiles().Contains(Path.GetFullPath(file));
      F.RunUI(() => {
        foreach (var id in App.mainWindow.hotKeyIds) HotKey.UnRegister(App.mainWindow, id);
        App.mainWindow.hotKeyIds.Clear();
        foreach (var hotkey in HotkeyCmds.Keys) hotkey.RegistValue = 0;
        foreach (var catalog in new[] { HotkeyCmds, WindowHotkeyCmds }) {
          foreach (var hotkey in catalog.Keys.ToArray()) {
            foreach (var scope in catalog[hotkey].Keys.ToArray()) {
              foreach (var command in catalog[hotkey][scope].Where(c => string.Equals(c.FilePath, file, StringComparison.OrdinalIgnoreCase))) command.isInvalid = true;
              catalog[hotkey][scope].RemoveAll(c => string.Equals(c.FilePath, file, StringComparison.OrdinalIgnoreCase));
              if (catalog[hotkey][scope].Count == 0) catalog[hotkey].Remove(scope);
            }
            if (catalog[hotkey].Count == 0) catalog.Remove(hotkey);
          }
        }
        foreach (var key in mouseRightCmds.Where(p => string.Equals(p.Value.FilePath, file, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToArray()) mouseRightCmds.Remove(key);
        cmdsOfFile.Remove(file);
        if (File.Exists(file) && allowed) ReadJsFile(new FileInfo(file));
        ProcessHotkeys.Clear();
        foreach (var hotkey in HotkeyCmds) foreach (var scope in hotkey.Value.Keys) {
          if (!ProcessHotkeys.TryGetValue(scope, out var list)) ProcessHotkeys[scope] = list = new List<Hotkey>();
          list.Add(hotkey.Key);
        }
        foreach (var command in HotkeyCmds.Values.Concat(WindowHotkeyCmds.Values).SelectMany(groups => groups.Values).SelectMany(commands => commands).Concat(mouseRightCmds.Values).Distinct()) command.SealModel();
        Search.Default().Refresh(true);
        App.mainWindow.RegistHotkeys();
      });
    }

    public static List<CmdBean> GetCmd(FileInfo file, out bool isChanged, bool isInit = false) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      if (isInit) {
        isChanged = true;
      } else {
        isChanged = false;
      }

      var cmds = new List<CmdBean>();
      var root = cmdDirs.First(v =>
        file.FullName.StartsWith(v.FullName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
      var name = Regex.Replace(file.DirectoryName.Replace(root.FullName, ""), @"\b[\d\-]+\b", "") +
                 '\\' + Regex.Replace(file.Name, @"^\d+\-?", "");
      var cmd = new CmdBean {
        Name = Regex.Replace(name, Regex.Escape(file.Extension) + "$", "", RegexOptions.IgnoreCase)
          .Split('\\').Reverse().Join(" "),
        FilePath = file.FullName,
        IcoString = IconFont.js,
        WhatEnum = CmdWhatEnum.HotkeyToJs,
        Executor = file.FullName,
      };
      cmd.EditEven += Cmd_EditEven;
      var tipBuilder = new StringBuilder();
      var encode = Encoding.UTF8;
      using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
        encode = EncodingType.GetType(file.FullName);
      }

      using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
        using (var streamReader = new StreamReader(fs, encode)) {
          string input;

          // cmd.Name  cmd.tips  只从批处理文件最上面注释读取（中间不出现命令）
          var isStartReadCmd = false;
          var isStartReadChildCmd = false;
          var isEmptyStart = true;
          var isStartMain = false;
          var spaceBeforeMainString = "";
          var isStartChild = false;
          var spaceBeforeCaseString = ""; // 空格+case
          var isStartDefault = false; // switch default
          var hasDefaultCode = false;
          var count = 0;
          bool hasBodyLast = false;
          bool hasNonEmptyLineChild = false;

          CmdBean lastChild = null;
          List<CmdBean> empties = new List<CmdBean>();

          while ((input = streamReader.ReadLine()) != null) {
          if (Regex.IsMatch(input, @"^\s*//\s*@(id|config|label|desc)(?:\s|$)")) continue;
            if (isEmptyStart && input.IsNullOrEmpty()) continue;

            isEmptyStart = false;

            var isComment = Regex.IsMatch(input, "^\\s*//.*");
            var isHeadComment = !isStartReadCmd && isComment;
            if (isHeadComment)
              if (Regex.IsMatch(input, "^\\s*///\\s*")) {
                // name
                cmd.Name = Regex.Replace(input, "^\\s*///\\s*", "");
                if (cmd.SourceName.Contains(F.ftypesStr)) {
                  cmd.Name = cmd.SourceName.ReplaceAll(F.ftypesStr, F.GetTypes());
                }
              } else if (Regex.IsMatch(input, "^\\s*//\\s*>>(?!>)\\s*")) {
                // → process
                cmd.OnlyForProcessName = Regex.Replace(input, "^\\s*//\\s*>>\\s*", "").Trim().ToLower();
              } else if (Regex.IsMatch(input, "^\\s*//\\s*!>>>\\s*")) {
                // → title
                cmd.titleRegexpNot = Regex.Replace(input, "^\\s*//\\s*!>>>\\s*", "").Trim();
                // js java cs c#...
                F.FormatCmdRegexp(cmd);
              } else if (Regex.IsMatch(input, "^\\s*//\\s*>>>\\s*")) {
                // → title
                cmd.titleRegexp = Regex.Replace(input, "^\\s*//\\s*>>>\\s*", "").Trim();
                // js java cs c#...
                if (F.regexpMap.ContainsKey(cmd.titleRegexp)) {
                  cmd.titleRegexp = F.regexpMap[cmd.titleRegexp];
                }
              } else if (Regex.IsMatch(input, "^\\s*//\\s*@continue\\s*")) {
                // @continue
                cmd.IsContinuousInput = true;
              } else if (Regex.IsMatch(input, "^\\s*//\\s*@cron\\s+")) {
                // @cron * 12 * * *
                // 定时任务
                var cron = Regex.Replace(input, "^\\s*//\\s*@cron\\s+", "").Trim();
                cmd.Crontab = cron;
                tipBuilder.AppendLine(Regex.Replace(input, "^\\s*//\\s*", ""));
              } else if (Regex.IsMatch(input, "^\\s*//\\s*@tip(?:\\s+|$)")) {
                // @tip 输入提示
                cmd.Tip = Regex.Replace(input, "^\\s*//\\s*@tip(?:\\s+|$)", "").Trim();
              } else {
                tipBuilder.AppendLine(Regex.Replace(input, "^\\s*//\\s?", ""));
              }
            else
              isStartReadCmd = true;


            var isStartCase = Regex.IsMatch(input, @"^\s*case\s*");
            if (isStartChild && !isStartCase) {
              if (lastChild != null) {
                hasBodyLast = true;
              }

              if (!isComment && !string.IsNullOrWhiteSpace(input)) {
                hasNonEmptyLineChild = true;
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
                    var inheritsTitleRegexp = cmd.titleRegexp == lastCmd.titleRegexp;
                    var inheritsTitleRegexpNot = cmd.titleRegexpNot == lastCmd.titleRegexpNot;
                    lastCmd.OnlyForProcessName = Regex.Replace(input, "^\\s*//\\s*>>\\s*", "").Trim().ToLower();
                    if (inheritsTitleRegexp) lastCmd.titleRegexp = null;
                    if (inheritsTitleRegexpNot) lastCmd.titleRegexpNot = null;

                    if (hasBodyLast) {
                      foreach (var e in empties) {
                        e.OnlyForProcessName = lastCmd.OnlyForProcessName;
                        if (inheritsTitleRegexp) e.titleRegexp = null;
                        if (inheritsTitleRegexpNot) e.titleRegexpNot = null;
                      }
                    }
                  } else if (Regex.IsMatch(input, "^\\s*//\\s*!>>>\\s*")) {
                    // → title
                    lastCmd.titleRegexpNot = Regex.Replace(input, "^\\s*//\\s*!>>>\\s*", "").Trim();

                    // js java cs c#...
                    F.FormatCmdRegexp(lastCmd);
                    if (hasBodyLast) {
                      foreach (var e in empties) {
                        e.titleRegexpNot = lastCmd.titleRegexpNot;
                      }
                    }
                  } else if (Regex.IsMatch(input, "^\\s*//\\s*>>>\\s*")) {
                    // → title
                    lastCmd.titleRegexp = Regex.Replace(input, "^\\s*//\\s*>>>\\s*", "").Trim();
                    F.FormatCmdRegexp(lastCmd);
                    if (hasBodyLast) {
                      foreach (var e in empties) {
                        e.titleRegexp = lastCmd.titleRegexp;
                      }
                    }
                  } else if (Regex.IsMatch(input, "^\\s*//\\s*@tip(?:\\s+|$)")) {
                    // @tip 输入提示
                    lastCmd.Tip = Regex.Replace(input, "^\\s*//\\s*@tip(?:\\s+|$)", "").Trim();
                  } else if (Regex.IsMatch(input, "^\\s*//\\s*@continue\\s*$")) {
                    // @continue
                    lastCmd.IsContinuousInput = true;
                    if (hasBodyLast) {
                      foreach (var e in empties) {
                        e.IsContinuousInput = lastCmd.IsContinuousInput;
                      }
                    }
                  } else if (!Regex.IsMatch(input, @"^\s*//\s*language=")) {
                    if (lastCmd.Tips == null) {
                      lastCmd.Tips = tipBuilder.ToString();
                      if (!string.IsNullOrWhiteSpace(lastCmd.Tips)) {
                        lastCmd.Tips += "\n\n";
                      }
                    }

                    lastCmd.Tips += Regex.Replace(input, "^\\s*//\\s?", "") + '\n';
                  }
                }

              continue;
            }

            if (!string.IsNullOrWhiteSpace(input)) {
              isStartReadChildCmd = true;
            }


            if (!isStartMain && Regex.IsMatch(input, @"^\s*(async\s+|export\s+)*function\s+main\s*\(")) {
              isStartMain = true;
              spaceBeforeMainString = Regex.Match(input, @"^\s*").Value;
              continue;
            }

            if (!isStartMain) continue;
            if (input == spaceBeforeMainString + "}") break;

            if (Regex.IsMatch(input, @"^\s*switch\s*\((child|.*?\bprocess\b.*?)\)\s*")) isStartChild = true;
            if (!isStartChild) continue;

            if (isStartCase) {
              if (count == 0) spaceBeforeCaseString = Regex.Match(input, @"^\s*").Value;

              if (!input.StartsWith(spaceBeforeCaseString + "case")) continue;

              var childCmd = new CmdBean {
                FilePath = cmd.FilePath,
                IcoString = cmd.IcoString,
                WhatEnum = cmd.WhatEnum,
                Executor = cmd.Executor,
                canArgs = cmd.canArgs,
                titleRegexp = cmd.titleRegexp,
                titleRegexpNot = cmd.titleRegexpNot,
                Tips = tipBuilder.ToString(),
                IsContinuousInput = cmd.IsContinuousInput,
                Tip = cmd.Tip,
                OnlyForProcessName = cmd.OnlyForProcessName,
                IsUseForLastWindow = cmd.IsUseForLastWindow,
              };
              isStartReadChildCmd = false;
              if (lastChild != null) {
                if (!hasBodyLast) {
                  empties.Add(lastChild);
                } else {
                  empties.Clear();
                }
              }

              lastChild = childCmd;
              hasBodyLast = false;
              hasNonEmptyLineChild = false;

              childCmd.EditEven += Cmd_EditEven;
              if (isInit) {
                cmds.Add(childCmd);
                if (!cmdsOfFile.ContainsKey(cmd.FilePath)) cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
              }


              var childName = Regex.Match(input, "(?<=('|`|\")).+(?=\\1)").Value;

              if (childName.Contains(F.ftypesStr)) {
                childName = childName.ReplaceAll(F.ftypesStr, F.GetTypes());
              }

              childCmd.Name = childName.ToLower().Trim();
              childCmd.Executor = childName;


              // 默认正则 如 js, py, java
              if (childName.Length > 1 && F.regexpMap.ContainsKey(childName)) {
                childCmd.titleRegexp = F.regexpMap[childName];
              }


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
                cmdsOfFile[cmd.FilePath].Add(childCmd);
              }
            }

            // hasDefaultCode?
            if (isStartDefault && Regex.IsMatch(input, @"^\s*break")) {
              isStartDefault = false;
            }

            if (isStartDefault && Regex.IsMatch(input, @"^\s*[a-zA-Z_$]")) {
              hasDefaultCode = true;
            }

            if (count > 0 && input.StartsWith(spaceBeforeCaseString + "default", StringComparison.Ordinal) &&
                Regex.IsMatch(input, @"^\s*default\s*:")) {
              isStartDefault = true;
            }
          }


          // 无 case 时使用文件名热键；有 case 时只为文件名热键保留有效的 default。
          var filenameHotkey = Path.GetFileNameWithoutExtension(file.Name);
          var includeParent = count == 0 ||
                              (hasDefaultCode &&
                               (filenameHotkey == mouseRightHotkey || getHotkey(filenameHotkey) != null));
          if (includeParent) {
            cmd.Tips = tipBuilder.ToString();
            if (isInit) {
              cmds.Insert(0, cmd);
              if (!cmdsOfFile.ContainsKey(cmd.FilePath)) cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
            }

            if (!isChanged) {
              var hasSame = false;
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

      return cmds;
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
        cmd.isInvalid = true;
        var list = cmdsOfFile[file];
        foreach (var cmd2 in list) cmd2.isInvalid = true;

        list.Clear();

        Search.Default().Refresh();
        Search.Default().Add(GetCmd(new FileInfo(file), out _, true));
      });
    }


    static string lastExecutor;

    private static void ReadCmd(StreamReader streamReader, string headString, Hotkey hotkey, string file) {
      var cmd = new CmdBean {
        IcoString = IconFont.teaCup,
        WhatEnum = CmdWhatEnum.Shortcut,
        IsUseForLastWindow = false,
        FilePath = file,
      };
      if (headString != null) {
        setName(hotkey, cmd, headString);
      }

      var tipBuilder = new StringBuilder();
      var cmdExecutorStringBuilder = new StringBuilder();

      //cmd.Name  cmd.tips  只从批处理文件最上面注释读取（中间不出现命令）
      //var isStartReadIsUseForTopWindow = false;

      var isStartReadCmdCode = false;
      var isInPiece = false; //是一个块  `...`  (不是单引号)
      var numStartPiece = 0;
      var n = 0;
      var isInputStringLast = false;
      string publishRequestCmd = null;

      string input;
      while ((input = streamReader.ReadLine()) != null) {
        n++;
        var isComment = !isInPiece &&
                        (Regex.IsMatch(input, "^\\s*//") ||
                         Regex.IsMatch(input, "^\\s*$"));

        if (isComment) {
          if (Regex.IsMatch(input, "^\\s*///\\s*")) { //命令标题
            if (cmd.SourceName != null) { // 新建一条命令
              ReadCmd(streamReader, input, hotkey, file); //递归
              break;
            }

            setName(hotkey, cmd, input);
          } else {
            if (!isStartReadCmdCode) {
              tipBuilder.AppendLine(Regex.Replace(input, "^\\s*//\\s*", "")); //命令提示
            }
          }
        } else {
          isStartReadCmdCode = true;

          var isSpecial = App.LastWindowsProcessName == "devenv" ||
                          F.isIdea(App.LastWindowsProcessName); //这两个开发工具特殊

          if (!isInPiece && Regex.IsMatch(input, "^\\s*`.*`\\s*$")) { // 块就一行
            numStartPiece = n;
            input = Regex.Replace(input, "^\\s*`", "");
            input = Regex.Replace(input, "`\\s*$", "");
            if (isSpecial) {
              cmdExecutorStringBuilder.Append("copy(" + input + ")" + "\uffff");
              cmdExecutorStringBuilder.Append("sleep 200" + "\uffff");
              cmdExecutorStringBuilder.Append("ctrl v" + "\uffff");
              continue;
            }

            input = "\"" + input + "\"";

            cmdExecutorStringBuilder.Append(input);
            continue;
          }

          // > publishRequest ➞ 转由广播处理
          if (!isInPiece && Regex.IsMatch(input, @"^\s*>\s*[A-Za-z0-9]+\s*$")) {
            publishRequestCmd = input;
          }

          if (!isInPiece && Regex.IsMatch(input, "^\\s*`")) { // 块开始
            numStartPiece = n;
            isInPiece = true;
            input = Regex.Replace(input, "^\\s*`", "");
            if (isSpecial) {
              cmdExecutorStringBuilder.Append("copy(" + input);
              continue;
            }

            input = "\"" + input;
            //当前行只是'  没有其他  那就不用换行
            if (input == "\"") {
              cmdExecutorStringBuilder.Append(input);
              continue;
            }
          } else if (isInPiece && Regex.IsMatch(input, "`\\s*$")) { // 块 结束
            isInPiece = false;
            input = Regex.Replace(input, "`\\s*$", "");
            if (isSpecial) {
              cmdExecutorStringBuilder.Append(input + ")" + "\uffff");
              cmdExecutorStringBuilder.Append("sleep 200" + "\uffff");
              cmdExecutorStringBuilder.Append("ctrl v" + "\uffff");
              continue;
            }


            cmdExecutorStringBuilder.Append(input + "\"" + "\uffff");
            continue;
          }


          if (isInPiece) {
            cmdExecutorStringBuilder.Append(input + "\n");
          } else {
            // 在字符串输入与模拟按键之间加入延时  提升输入成功率
            var isInputString = Regex.IsMatch(input, "^\\s*\'.*\'\\s*$") || Regex.IsMatch(input, "^\\s*\".*\"\\s*$");
            if (isInputString) {
              if (!isInputStringLast && cmdExecutorStringBuilder.Length != 0) // 排除在命令开始插入等待
              {
                cmdExecutorStringBuilder.Append("Sleep 300" + "\uffff");
              }

              isInputStringLast = true;
            } else {
              if (isInputStringLast && cmdExecutorStringBuilder.Length != 0) // 排除在命令开始插入等待
              {
                cmdExecutorStringBuilder.Append("Sleep 300" + "\uffff");
              }

              isInputStringLast = false;
            }

            // 可连续性输入
            if (Regex.IsMatch(input, @"^\s*//\s*@continue\s*$")) {
              cmd.IsContinuousInput = true;
            } else {
              cmdExecutorStringBuilder.Append(input + "\uffff");
            }
          }
        }
      }


      if (isInPiece) {
        Log.Error(string.Format(I18n.TLong(new Dictionary<string, string> {
          ["ko"] = "{1}행에서 시작하는 {0} 블록에 종료 표시가 없습니다.", ["en"] = "{0} block starting at line {1} has no end marker.",
          ["zh-CN"] = "{0} 第 {1} 行定义的块缺少结束标记。", ["zh-TW"] = "{0} 第 {1} 行定義的區塊缺少結束標記。",
          ["es"] = "El bloque de {0} que comienza en la línea {1} no tiene marcador de cierre.",
          ["ja"] = "{0} の {1} 行目から始まるブロックに終了マーカーがありません。",
          ["de"] = "Der Block von {0} ab Zeile {1} hat keine Endmarkierung.",
          ["fr"] = "Le bloc de {0}, commencé à la ligne {1}, n’a pas de marqueur de fin."
        }), hotkey != null ? hotkey.ToString() : mouseRightHotkey, numStartPiece));
        return;
      }

      cmd.Tips = tipBuilder.ToString();
      cmd.Executor = cmdExecutorStringBuilder.ToString();
      if (publishRequestCmd != null) {
        cmd.Executor = publishRequestCmd;
      }

      if (string.IsNullOrWhiteSpace(cmd.Executor)) {
        cmd.Executor = lastExecutor;
      } else {
        lastExecutor = cmd.Executor;
      }


      if (hotkey == null) {
        mouseRightCmds[cmd.SourceName] = cmd;
        return;
      }


      if (cmd.SourceName != null && AddWindowHotkey(hotkey, cmd.SourceName, cmd)) return;
      if (cmd.SourceName != null && !ProcessHotkeys.ContainsKey(cmd.SourceName)) {
        ProcessHotkeys[cmd.SourceName] = new List<Hotkey>();
      }

      if (cmd.SourceName != null) {
        ProcessHotkeys[cmd.SourceName].Add(hotkey);


        if (!HotkeyCmds.ContainsKey(hotkey)) {
          HotkeyCmds[hotkey] = new Dictionary<string, List<CmdBean>>();
        }

        if (!HotkeyCmds[hotkey].ContainsKey(cmd.SourceName)) {
          HotkeyCmds[hotkey][cmd.SourceName] = new List<CmdBean>();
        }

        HotkeyCmds[hotkey][cmd.SourceName].Add(cmd);
      }
    }

    private static void setName(Hotkey hotkey, CmdBean cmd, string input) {
      if (hotkey != null) {
        cmd.Name = Regex.Replace(input, "^\\s*///\\s*", "").ToLower().Trim();
      } else {
        cmd.Name = Regex.Replace(input, "^\\s*///\\s*", "").Trim();
      }
    }


    public static void Refresh() {
      using var packageRead = ScriptPackageHostBarrier.Read();
      var allowed = cmdDirs.Any() ? ScriptConfigurationService.AllowedHotkeyFiles() : null;
      F.RunUI(() => {
        foreach (var e in App.mainWindow.hotKeyIds) {
          HotKey.UnRegister(App.mainWindow, e);
        }
      });
      App.mainWindow.hotKeyIds.Clear();
      ProcessHotkeys.Clear();
      HotkeyCmds.Clear();
      WindowHotkeyCmds.Clear();
      names.Clear();
      Interlocked.Exchange(ref initialized, 1);
      try { InitCore(allowed); }
      catch { Interlocked.Exchange(ref initialized, 0); throw; }
    }

    /// <summary>
    /// 克隆一个对象
    /// </summary>
    /// <param name="sampleObject"></param>
    /// <returns></returns>
    public static object Clone(object sampleObject) {
      Type t = sampleObject.GetType();
      PropertyInfo[] properties = t.GetProperties();
      object p = t.InvokeMember("", BindingFlags.CreateInstance, null, sampleObject, null);
      foreach (PropertyInfo pi in properties) {
        if (pi.CanWrite) {
          object value = pi.GetValue(sampleObject, null);
          pi.SetValue(p, value, null);
        }
      }

      return p;
    }
  }


  public class Hotkey {
    public uint Ctrlkey { get; set; }
    public Keys Keys { get; set; }
    public int RegistValue { get; set; }
  }
}

