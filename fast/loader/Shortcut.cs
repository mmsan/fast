using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using fast.cmds;
using fast.common.utils;
using fast.utils;
using ServiceStack.Net30.Collections.Concurrent;

namespace fast.loader {
  /// <summary>
  /// help ➞ ShortcutHelper.cs
  /// </summary>
  [Loader]
  public class Shortcut {
    //shortCuts[cmd] ➞ processName
    public static ConcurrentDictionary<CmdBean, string> MCmds = new ConcurrentDictionary<CmdBean, string>();

    public static List<string> processNames = new List<string>();

    // idea64 ➞ [pycharm, studio64]
    public static ConcurrentDictionary<string, List<string>>
      equalDic = new ConcurrentDictionary<string, List<string>>();

    // studio64 ➞ idea64
    public static ConcurrentDictionary<string, string> equalNames = new ConcurrentDictionary<string, string>();
    static string scsDataDir = F.dataDir + "scs\\";


    /// <summary>
    /// 检索快捷键
    /// </summary>
    /// <returns>false:找不到快捷键文件</returns>
    public static void InitTopPrecessNameShortcut() {
      var lastProccess = App.LastWindowsProcessName;
      if (!processNames.Contains(lastProccess)) {
        processNames.Add(lastProccess);
        var shortcutFile = App.binDirectory + "\\shortcut\\" + App.LastWindowsProcessName + ".scs";
        if (File.Exists(shortcutFile)) {
          ReadCmds(shortcutFile, lastProccess);
        }

        var cmdsNew = new List<CmdBean>();

        foreach (var cmdBean in MCmds.Keys) {
          if (MCmds[cmdBean].Equals(lastProccess)) {
            cmdsNew.Add(cmdBean);
          }
        }


        Search.Default().Add(cmdsNew);
      }
    }

    public static void Refresh() {
      F.Debounce(() => { RefreshCache(); });
    }

    /// <summary>Invalidates lazy shortcut bindings inside an existing refresh batch.</summary>
    internal static void RefreshCache() {
      bool has = false;
      foreach (var cmdBean in MCmds.Keys) {
        has = true;
        cmdBean.isInvalid = true;
      }

      MCmds.Clear();
      equalDic.Clear();
      processNames.Clear();
      ShiftSpace.clearTabPostions();
      CmdBean.resetIdIndex(CmdWhatEnum.Shortcut);
      if (has) {
        Search.Default().Refresh(true);
      }
    }


    static HashSet<string> excludes = new HashSet<string>();

    private static void ReadCmds(string shortcutFile, string proccess, ShortcutImportStack imports = null) {
      imports = imports ?? new ShortcutImportStack();
      if (!imports.TryEnter(shortcutFile, out var error)) {
        Log.Error(error);
        return;
      }
      try {
        ReadCmdsCore(shortcutFile, proccess, imports);
      } finally {
        imports.Exit(shortcutFile);
      }
    }

    private static void ReadCmdsCore(string shortcutFile, string proccess, ShortcutImportStack imports) {
      lastExecutor = null;
      var lastProccess = App.LastWindowsProcessName;

      var encode = EncodingType.GetType(shortcutFile);
      App.mainWindow.CurrentSearch.Refresh(true);
      List<CmdBean> cmds = new List<CmdBean>();


      // data/scs ➞ 反序列号
      Directory.CreateDirectory(scsDataDir);
      var md5 = typeof(CmdBean).Assembly.GetName().Name + "-" + MD5Code.GetMD5HashFromFile(shortcutFile);
      var dataFilePath = scsDataDir + md5 + "-" + proccess;
      bool has = false;
      if (new FileInfo(dataFilePath).Exists) {
        try {
          using (FileStream fs = File.Open(dataFilePath, FileMode.Open)) {
            BinaryFormatter bf = new BinaryFormatter();
            var ls = (List<CmdBean>)bf.Deserialize(fs);
            foreach (var cmd in ls) {
              cmd.EditEven += CmdBean_EditEven;
              cmd.IsVisible = IsVisible(cmd);
              MCmds[cmd] = lastProccess;
            }
          }

          has = true;
        } catch (Exception e) {
          Log.Error(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "scs 역직렬화 실패", ["en"] = "scs deserialization failed", ["zh-CN"] = "scs 反序列化失败",
            ["zh-TW"] = "scs 反序列化失敗", ["es"] = "Error de deserialización de scs",
            ["ja"] = "scs の逆シリアル化に失敗しました", ["de"] = "scs-Deserialisierung fehlgeschlagen",
            ["fr"] = "Échec de la désérialisation de scs"
          }) + ":\n" + e);
        }
      }

      if (!has) {
        foreach (var file in new DirectoryInfo(scsDataDir).GetFiles("*-" + proccess,
          SearchOption.AllDirectories)) {
          file.Delete();
        }

        using (StreamReader streamReader = new StreamReader(shortcutFile, encode)) {
          ReadCmd(streamReader, null, shortcutFile, cmds, imports);
        }


        // 序列号 ➞ data/scs
        if (!excludes.Contains(proccess) && !imports.Failed) {
          using (FileStream fs = File.Create(dataFilePath)) {
            BinaryFormatter bf = new BinaryFormatter();
            bf.Serialize(fs, cmds);
          }
        }
      }
    }

    static string lastExecutor;

    private static void ReadCmd(StreamReader streamReader, string headString, string shortcutFile,
      List<CmdBean> cmds, ShortcutImportStack imports) {
      var lastProccess = App.LastWindowsProcessName;

      var cmd = new CmdBean {
        IcoString = IconFont.teaCup,
        WhatEnum = CmdWhatEnum.Shortcut,
        IsUseForLastWindow = true,
        FilePath = shortcutFile
      };
      if (headString != null) {
        cmd.Name = Regex.Replace(headString, "^\\s*///\\s*", "");
      }

      cmds.Add(cmd);

      var tipBuilder = new StringBuilder();
      var cmdExecutorStringBuilder = new StringBuilder();

      //cmd.Name  cmd.tips  只从批处理文件最上面注释读取（中间不出现命令）
      //var isStartReadIsUseForTopWindow = false;

      var isStartReadCmdCode = false;
      var isInPiece = false; //是一个块  `...`  (不是单引号)
      var numStartPiece = 0;
      var n = 0;
      var isInputStringLast = false;
      bool isInputString;

      string input;
      while ((input = streamReader.ReadLine()) != null) {
        n++;
        var isComment = !isInPiece &&
                        (
                          Regex.IsMatch(input, "^\\s*//") || Regex.IsMatch(input, "^\\s*$")
                        );

        if (isComment) {
          if (Regex.IsMatch(input, "^\\s*///\\s*")) //命令标题
          {
            if (cmd.Name != null) //新建一条命令
            {
              ReadCmd(streamReader, input, shortcutFile, cmds, imports); //递归
              break;
            }

            cmd.Name = Regex.Replace(input, "^\\s*///\\s*", "");
          } else {
            if (Regex.IsMatch(input, "^\\s*//\\s*>>(?!>)\\s*")) {
              // → process
              cmd.OnlyForProcessName = Regex.Replace(input, "^\\s*//\\s*>>\\s*", "");
              cmd.IsUseForLastWindow = true;
            } else if (Regex.IsMatch(input, "^\\s*//\\s*!>>>\\s*")) {
              // → !title
              cmd.titleRegexpNot = Regex.Replace(input, "^\\s*//\\s*!>>>\\s*", "").Trim();
              F.FormatCmdRegexp(cmd);
            }else if (Regex.IsMatch(input, "^\\s*//\\s*>>>\\s*")) {
              // → title
              cmd.titleRegexp = Regex.Replace(input, "^\\s*//\\s*>>>\\s*", "").Trim();
              F.FormatCmdRegexp(cmd);
              cmd.IsUseForLastWindow = true;
            } else if (Regex.IsMatch(input, "^\\s*//\\s*@tip(?:\\s+|$)")) {
              // @tip 输入提示
              cmd.Tip = Regex.Replace(input, "^\\s*//\\s*@tip(?:\\s+|$)", "").Trim();
            } else if (!Regex.IsMatch(input, @"^\s*//\s*language=")) {
              if (cmd.Tips == null) {
                cmd.Tips = tipBuilder.ToString();
                if (!string.IsNullOrWhiteSpace(cmd.Tips)) {
                  cmd.Tips += "\n\n";
                }
              }

              cmd.Tips += Regex.Replace(input, "^\\s*//\\s?", "") + '\n';
            } else if (!isStartReadCmdCode) {
              tipBuilder.Append(Regex.Replace(input, "^\\s*//\\s?", "") + "\n"); //命令提示
            }
          }
        } else {
          if (!isStartReadCmdCode && Regex.IsMatch(input, @"^\s*=\s*.+")) {
            excludes.Add(lastProccess);

            // = idea64 ➞ 与 idea64.scs 相同
            var equalProcessName = Regex.Replace(input, "^\\s*=\\s*", "");

            if (!processNames.Contains(equalProcessName) && equalProcessName != lastProccess) {
              ReadCmds(App.binDirectory + "\\shortcut\\" + equalProcessName + ".scs", equalProcessName, imports);
              if (imports.Failed) return;
            }

            if (!equalDic.ContainsKey(equalProcessName)) {
              equalDic[equalProcessName] = new List<string>();
            }

            equalDic[equalProcessName].Add(lastProccess);
            equalNames[lastProccess] = equalProcessName;
            return;
          }


          isStartReadCmdCode = true;


          var isSpecial = lastProccess == "devenv" || F.isIdea(lastProccess); //这两个开发工具特殊

          if (!isInPiece && Regex.IsMatch(input, "^\\s*`.*`\\s*$")) // 块就一行
          {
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

          if (!isInPiece && Regex.IsMatch(input, "^\\s*`")) {
            // 块开始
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
          } else if (isInPiece && Regex.IsMatch(input, "`\\s*$")) {
            // 块 结束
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
            isInputString = Regex.IsMatch(input, "^\\s*\'.*\'\\s*$") || Regex.IsMatch(input, "^\\s*\".*\"\\s*$");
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

            cmdExecutorStringBuilder.Append(input + "\uffff");
          }
        }
      }

      if (isInPiece) {
        Log.Error(string.Format(I18n.TLong(new Dictionary<string, string> {
          ["ko"] = "{0}의 {1}행에서 시작하는 블록에 종료 표시가 없습니다.", ["en"] = "Block in {0}, starting at line {1}, has no end marker.",
          ["zh-CN"] = "{0} 第 {1} 行定义的块缺少结束标记。", ["zh-TW"] = "{0} 第 {1} 行定義的區塊缺少結束標記。",
          ["es"] = "El bloque de {0} que comienza en la línea {1} no tiene marcador de cierre.",
          ["ja"] = "{0} の {1} 行目から始まるブロックに終了マーカーがありません。",
          ["de"] = "Der Block in {0} ab Zeile {1} hat keine Endmarkierung.",
          ["fr"] = "Le bloc dans {0}, commencé à la ligne {1}, n’a pas de marqueur de fin."
        }), shortcutFile, numStartPiece));
        return;
      }


      cmd.Tips = tipBuilder.ToString();
      cmd.Executor = cmdExecutorStringBuilder.ToString();


      if (string.IsNullOrWhiteSpace(cmd.Executor)) {
        cmd.Executor = lastExecutor;
      } else {
        lastExecutor = cmd.Executor;
      }


      var hasD1 = Regex.IsMatch(cmd.Name, @"\.?/d(\s|$)");
      var hasD2 = Regex.IsMatch(cmd.Name, @"\.?/d2(\s|$)");
      if (!hasD2) {
        var hasD2Sign = Regex.IsMatch(cmd.Executor, @"{d2[|}]");
        if (hasD2Sign) {
          if (!hasD1) {
            hasD1 = true;
            F.addD1(cmd);
          }

          F.addD2(cmd);
        }
      }
      if(!hasD1) {
        var hasD1Sign = Regex.IsMatch(cmd.Executor, @"{d[|}]");
        if (hasD1Sign) {
          F.addD1(cmd);
        }
      }


      if (Regex.IsMatch(cmd.Executor, @"(<>|\{\?)")) {
        cmd.canArgs = true;
      }

      cmd.EditEven += CmdBean_EditEven;
      cmd.IsVisible = IsVisible(cmd);
      MCmds[cmd] = lastProccess;
    }


    private static Func<bool> IsVisible(CmdBean cmdBean) {
      return () => {
        if (App.LastWindowsProcessName.Equals(MCmds[cmdBean])) {
          return true;
        }


        if (equalDic.ContainsKey(MCmds[cmdBean])) {
          if (equalDic[MCmds[cmdBean]].Contains(App.LastWindowsProcessName)) {
            return true;
          }
        }

        return false;
      };
    }

    public static void Init() {
    }

    public static int Count() {
      return MCmds.Count;
    }

    private static void CmdBean_EditEven(object sender, EventArgs e) {
      var cmd = (CmdBean)sender;
      var destFileName = cmd.FilePath;


      CodeEdit.Edit(
        destFileName,
        cmd.Name,
        (h, ee) => {
          var lastPro = App.LastWindowsProcessName;
          foreach (var cmdBean in MCmds.Keys) {
            if (MCmds[cmdBean].Equals(lastPro)) {
              cmdBean.isInvalid = true;
            }
          }

          processNames.Remove(lastPro);
          Search.Default().Refresh(true);
        }
      );
    }
  }
}
