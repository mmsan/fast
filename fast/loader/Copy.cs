using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;
using System.Text.RegularExpressions;
using fast.cmds;
using System.Data.Common;
using System.Linq;
using System.Windows.Markup;
using fast.common.utils;
using ServiceStack.Common;

namespace fast.loader {
  // <summary>
  // CopyHelper.cs
  // </summary>
  [Loader]
  public class Copy {
    private static readonly object reloadLock = new object();
    /// <summary>Rebuilds one copy script and replaces only its searchable execution bindings.</summary>
    internal static void ReloadFile(string file) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      lock (reloadLock) {
        foreach (var command in mCmds.Where(c => string.Equals(c.FilePath, file, StringComparison.OrdinalIgnoreCase))) command.isInvalid = true;
        mCmds.RemoveAll(c => string.Equals(c.FilePath, file, StringComparison.OrdinalIgnoreCase));
        cmdsOfFile.Remove(file);
        Search.Default().Refresh(true);
        if (File.Exists(file)) Search.Default().Add(GetCmd(new FileInfo(file), out _, true));
        ShiftSpace.clearTabPostions();
      }
    }

    /// <summary>
    /// key：pinyin   value：cmd
    /// </summary>
    public static List<CmdBean> mCmds = new List<CmdBean>();

    public static Dictionary<string, List<CmdBean>> cmdsOfFile = new Dictionary<string, List<CmdBean>>();

    public static void Init() {
      using var packageRead = ScriptPackageHostBarrier.Read();
      if (!copyDirs.Any()) return;
      mCmds.Clear();
      cmdsOfFile.Clear();
      InitJsFiles();
    }

    public static int Count() {
      return mCmds.Count;
    }

    public static void Refresh() {
      using var packageRead = ScriptPackageHostBarrier.Read();
      foreach (var cmdBean in mCmds) {
        cmdBean.isInvalid = true;
      }

      CmdBean.resetIdIndex(CmdWhatEnum.In);
      ShiftSpace.clearTabPostions();

      if (copyDirs.Any()) Init();
      else { mCmds.Clear(); cmdsOfFile.Clear(); }
    }

    #region init

    public static DirectoryInfo copyDir => new DirectoryInfo(System.IO.Path.Combine(Settings.NodeProjectRoot, "copy"));
    public static IEnumerable<DirectoryInfo> copyDirs => Settings.GetNodeProjectDirectories("copy");
    /// <summary>Loads both Node copy libraries in relative-path order with separate caches.</summary>
    private static void InitJsFiles() {
      //读取文件信息
      var cacheRoot = Path.Combine(App.binDirectory, "data", "copy");
      Directory.CreateDirectory(cacheRoot);
      foreach (var legacyCache in new DirectoryInfo(cacheRoot).GetFiles()) legacyCache.Delete();
      var directories = copyDirs.ToArray();
      var oldCacheFiles = new Dictionary<string, HashSet<string>>();
      foreach (var copyDirectory in directories) {
        var dataDir = Path.Combine(cacheRoot, Settings.GetNodeProjectName(copyDirectory.FullName));
        Directory.CreateDirectory(dataDir);
        oldCacheFiles[dataDir] = new HashSet<string>(
          new DirectoryInfo(dataDir).GetFiles().Select(v => v.Name));
      }

      foreach (var file in Js.GetOrderedScriptFiles(directories)) {
        var dataDir = Path.Combine(cacheRoot, Settings.GetNodeProjectName(file.FullName));
        // data/copy ➞ 反序列号
        var md5 = typeof(CmdBean).Assembly.GetName().Name + "-region-1-" + MD5Code.GetMD5HashFromFile(file.FullName);
        var dataFilePath = Path.Combine(dataDir, md5);
        if (new FileInfo(dataFilePath).Exists) {
          oldCacheFiles[dataDir].Remove(md5);
          try {
            using (FileStream fs = File.Open(dataFilePath, FileMode.Open)) {
              BinaryFormatter bf = new BinaryFormatter();
              var ls = (List<CmdBean>)bf.Deserialize(fs);

              // Check the entire cache before exposing any command from a relocated library.
              if (ls != null && ls.All(cmd => cmd != null &&
                  string.Equals(cmd.FilePath, file.FullName, StringComparison.OrdinalIgnoreCase))) {
                foreach (var cmd in ls) {
                  mCmds.Add(cmd);
                  if (!cmdsOfFile.ContainsKey(cmd.FilePath)) {
                    cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
                  }

                  cmd.EditEven += Cmd_EditEven;
                }
                continue;
              }
            }
          } catch (Exception e) {
            Log.Error(I18n.TLong(new Dictionary<string, string> {
              ["ko"] = "Copy 역직렬화 실패:\n", ["en"] = "Copy deserialization failed:\n", ["zh-CN"] = "copy 反序列化失败:\n",
              ["zh-TW"] = "copy 反序列化失敗:\n", ["es"] = "Error al deserializar Copy:\n",
              ["ja"] = "Copy の逆シリアル化に失敗しました:\n", ["de"] = "Copy-Deserialisierung fehlgeschlagen:\n",
              ["fr"] = "Échec de la désérialisation de Copy :\n"
            }) + e);
          }
        }


        var cmds = GetCmd(file);


        // 序列号 ➞ data/copy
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

      Search.Default().Add(mCmds);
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
        IcoString = IconFont.codeBrackets,
        WhatEnum = CmdWhatEnum.Copy,
        Executor = file.FullName,
        IsUseForLastWindow = true,
        canArgs = true,
      };


      cmd.EditEven += Cmd_EditEven;
      var encode = EncodingType.GetType(file.FullName);

      var tipBuilder = new StringBuilder();
      using (StreamReader streamReader = new StreamReader(file.FullName, encode)) {
        string input;
        //cmd.Name  cmd.tips  只从批处理文件最上面注释读取（中间不出现命令）
        var isStartReadCmd = false;
        var isEmptyStart = true;
        var isStartDefault = false; // switch default
        var hasDefaultCode = false;
        var isStartChild = false;
        var isStartMain = false;
        string regionName = null;
        string regionName2 = null;
        var spaceBeforeCaseString = ""; // 空格+case
        var count = 0;
        bool hasBodyLast = false;
        bool hasNonEmptyLineChild = false;
        CmdBean lastChild = null;
        List<CmdBean> empties = new List<CmdBean>();
        StringBuilder body = new StringBuilder();
        List<CmdBean> cmdsSameBody = new List<CmdBean>();
        string lastInput = ""; // 非空 非注释
        bool hasD1Main = false;
        bool hasD2Main = false;

        while ((input = streamReader.ReadLine()) != null) {
          if (Regex.IsMatch(input, @"^\s*//\s*@(id|config|label|desc)(?:\s|$)")) continue;
          if (isEmptyStart && input.IsNullOrEmpty()) {
            continue;
          }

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

          var isHeadComment = !isStartReadCmd && isComment;
          if (isHeadComment) {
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
            }else if (Regex.IsMatch(input, "^\\s*//\\s*>>>\\s*")) { // → title
              cmd.titleRegexp = Regex.Replace(input, "^\\s*//\\s*>>>\\s*", "").Trim();
              // js java cs c#...
              F.FormatCmdRegexp(cmd);
              cmd.IsUseForLastWindow = true;
            } else if (Regex.IsMatch(input, "^\\s*//\\s*noArg\\s*")) { // → noArg
              cmd.canArgs = false;
            } else {
              tipBuilder.AppendLine(Regex.Replace(input, "^\\s*//\\s*", ""));
            }
          } else if (!isComment) {
            isStartReadCmd = true;

            if (!isStartChild) {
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

          // 读子命令
          // switch(child){...}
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
                } else if (Regex.IsMatch(input, "^\\s*//\\s*noArg\\s*")) { // → noArg
                  lastCmd.canArgs = false;
                  if (hasBodyLast) {
                    foreach (var e in empties) {
                      e.canArgs = lastCmd.canArgs;
                    }
                  }
                }
              }
            }

            continue;
          }

          if (!isStartMain && Regex.IsMatch(input, @"^\s*(async\s+|export\s+)*function\s+main\s*\(")) {
            isStartMain = true;
            continue;
          }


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

          if (isStartCase && isStartMain) {
            if (lastChild != null && isStartReadCmd) {
            }

            if (count == 0) {
              spaceBeforeCaseString = Regex.Match(input, @"^\s*").Value;
            }

            var hasNew = input.StartsWith(spaceBeforeCaseString + "case");
            if (!hasNew) continue;
            var isOverLastChild = hasNew && Regex.IsMatch(lastInput, @"^\s*break\b");
            if (isOverLastChild) F.addDigitalSignToChildren(cmdsSameBody, body, hasD1Main, hasD2Main);

            var childCmd = new CmdBean {
              FilePath = cmd.FilePath,
              IcoString = cmd.IcoString,
              WhatEnum = cmd.WhatEnum,
              Executor = cmd.Executor,
              canArgs = cmd.canArgs,
              titleRegexp = cmd.titleRegexp,
              titleRegexpNot = cmd.titleRegexpNot,
              Tips = cmd.Tips,
              Tip = cmd.Tip,
              OnlyForProcessName = cmd.OnlyForProcessName,
              IsUseForLastWindow = cmd.IsUseForLastWindow,
              RegionName = regionName,
            };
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
            cmdsSameBody.Add(childCmd);

            childCmd.EditEven += Cmd_EditEven;
            if (isInit) {
              mCmds.Add(childCmd);
              cmds.Add(childCmd);
              if (!cmdsOfFile.ContainsKey(cmd.FilePath)) {
                cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
              }
            }


            var childName = Regex.Match(input, "(?<=('|`|\")).+(?=\\1)").Value;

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
              cmdsOfFile[cmd.FilePath].Add(childCmd);
            }

            // 子命令名为: js java cs c#...
            if (childName.Length>1 && F.regexpMap.ContainsKey(childName)) {
              F.FormatCmdRegexp(childCmd);
              childCmd.IsUseForLastWindow = true;
            }

            if (cmd.IsInAndJscmd) {
              childCmd.IsInAndJscmd = true;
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

        // 有子命令 且 default 为空 不添加父命令
        if (!(count > 0 && !hasDefaultCode)) {
          // 有子命令 父命令+[default]
          if (isStartChild) {
            cmd = new CmdBean() {
              Name = cmd.SourceName,
              FilePath = cmd.FilePath,
              IcoString = cmd.IcoString,
              WhatEnum = cmd.WhatEnum,
              Executor = cmd.Executor,
              canArgs = cmd.canArgs,
              titleRegexp = cmd.titleRegexp,
              titleRegexpNot = cmd.titleRegexpNot,
              Tips = cmd.Tips,
              OnlyForProcessName = cmd.OnlyForProcessName,
              IsUseForLastWindow = cmd.IsUseForLastWindow,
            };
            cmd.Name = $"[default] {cmd.SourceName}";
          }

          cmd.Tips = tipBuilder.ToString();

          if (isInit) {
            cmds.Add(cmd);
            mCmds.Add(cmd);
            if (!cmdsOfFile.ContainsKey(cmd.FilePath)) {
              cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
            }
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

      return cmds;
    }


    private static void Cmd_EditEven(object sender, EventArgs e) {
      var cmd = (CmdBean)sender;
      var file = cmd.FilePath;


      CodeEdit.Edit(file, (h, ee) => {
        // 向 NodeJS 服务发送清理对应文件缓存
        GrpcMessageBus.Publish(Channels.ToRefreshJsServer, file);
        cmd.isInvalid = true;
        var list = cmdsOfFile[file];
        foreach (var cmd2 in list) {
          cmd2.isInvalid = true;
        }

        list.Clear();

        Search.Default().Refresh();
        Search.Default().Add(GetCmd(new FileInfo(file)));
      });
    }

    #endregion
  }
}
