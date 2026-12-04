using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using fast.cmds;
using fast.common.utils;
using ServiceStack.Common;

namespace fast.loader {
  [Loader]
  public class Bat {
    public static ConcurrentBag<CmdBean> mCmds = new ConcurrentBag<CmdBean>();

    static Dictionary<string, CmdBean> fileNameCmds;
    static Dictionary<string, CmdBean> fileFullNameCmds = new Dictionary<string, CmdBean>();

    /// <summary>
    /// fileNameCmds[fineName]
    /// </summary>
    public static Dictionary<string, CmdBean> FileNameCmds {
      get {
        if (fileNameCmds == null) {
          fileNameCmds = new Dictionary<string, CmdBean>();

          foreach (var cmdBean in mCmds) {
            FileInfo fileInfo = new FileInfo(cmdBean.Executor);
            fileNameCmds[fileInfo.Name] = cmdBean;
          }
        }

        return fileNameCmds;
      }
    }

    public static void Init() {
      BatInit();
      TaskInit.Init();
    }

    /// <summary>Invalidates commands and lookups before loading the selected batch directory.</summary>
    public static void Refresh() {
      foreach (var command in mCmds) command.isInvalid = true;
      mCmds = new ConcurrentBag<CmdBean>();
      fileNameCmds = null;
      fileFullNameCmds.Clear();
      Init();
    }

    public static int Count() {
      return mCmds.Count;
    }

    private static void BatInit() {
      //读取bat文件信息
      var directory = new DirectoryInfo(Settings.BatchCommandRoot);
      if (!directory.Exists) directory.Create();

      foreach (var file in directory.GetFiles("*.bat")) // 按名字排序
      {
        var cmd = GetCmdBean(file);

        mCmds.Add(cmd);
      }


      Search.Default().Add(mCmds.ToList());
    }

    private static CmdBean GetCmdBean(FileInfo file) {
      var cmd = new CmdBean {
        FilePath = file.FullName,
        IcoString = IconFont.bat,
        WhatEnum = CmdWhatEnum.Bat,
        Executor = file.FullName
      };
      cmd.EditEven += Cmd_EditEven;

      var tipBuilder = new StringBuilder();

      var encode = Encoding.UTF8;
      using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
        encode = EncodingType.GetType(fs);
      }

      using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
        using (StreamReader streamReader = new StreamReader(fs, encode)) {
          string input;


          //cmd.Name  cmd.tips  只从批处理文件最上面注释读取（中间不能出现空行）
          var isStartReadCmd = false;

          var isEmptyStart = true;
          while ((input = streamReader.ReadLine()) != null) {
            if (isEmptyStart && input.IsNullOrEmpty()) {
              continue;
            }

            isEmptyStart = false;

            var isComment = !isStartReadCmd &&
                            (Regex.IsMatch(input, "^\\s*::.*") ||
                             Regex.IsMatch(input, "^\\s*rem .*"));
            if (isComment) {
              if (cmd.Name == null && Regex.IsMatch(input, "^\\s*:::\\s*")) // ::●name
              {
                cmd.Name = Regex.Replace(input, "^\\s*:::\\s*", "");
              } else if (cmd.OnlyForProcessName == null && Regex.IsMatch(input, "^\\s*::\\s>>\\s*")) {
                //:: → process
                cmd.OnlyForProcessName = Regex.Replace(input, "^\\s*::\\s>>\\s*", "");
              } else if (Regex.IsMatch(input, "^\\s*//\\s*!>>>\\s*")) { //:: → !title
                cmd.titleRegexpNot = Regex.Replace(input, "^\\s*//\\s*!>>>\\s*", "").Trim();
              }else if (Regex.IsMatch(input, "^\\s*//\\s*>>>\\s*")) { //:: → title
                cmd.titleRegexp = Regex.Replace(input, "^\\s*//\\s*>>>\\s*", "").Trim();
                cmd.IsUseForLastWindow = true;
              } else if (Regex.IsMatch(input, "^\\s*::\\s*@\\s*")) {
                // ::crontab * 12 * * *
                // 定时任务
                cmd.Crontab = Regex.Replace(input, "^\\s*::\\s*@\\s*", "").Trim();
                tipBuilder.AppendLine(Regex.Replace(input, "^\\s*::\\s*", ""));
              } else {
                tipBuilder.AppendLine(Regex.Replace(input, "^\\s*::\\s?", ""));
              }
            } else {
              isStartReadCmd = true;


              if (!cmd.canArgs && Regex.IsMatch(input, "((%1)|(%\\*))+")) {
                cmd.canArgs = true;
              }

              var regexStr = new StringBuilder();
              foreach (var propertyInfo in typeof(BatVar).GetProperties()) {
                if (regexStr.Length != 0) {
                  regexStr.Append("|");
                }

                regexStr.Append("%" + propertyInfo.Name + "%");
              }

              if (Regex.IsMatch(input, regexStr.ToString())) {
                cmd.IsUseForLastWindow = true;
              }
            }
          }

          cmd.Tips = tipBuilder.ToString();

          //命令名空  取文件名
          if (string.IsNullOrWhiteSpace(cmd.Name)) {
            cmd.Name = file.Name;
          }
        }
      }

      fileFullNameCmds[cmd.Executor] = cmd;

      return cmd;
    }

    private static CmdBean UpdatNameFile(FileInfo file) {
      var cmd = new CmdBean {
        FilePath = file.FullName,
        IcoString = IconFont.bat,
        WhatEnum = CmdWhatEnum.Bat,
        Executor = file.FullName
      };
      cmd.EditEven += Cmd_EditEven;
      var encode = EncodingType.GetType(file.FullName);

      var sb = new StringBuilder();
      using (var streamReader = new StreamReader(file.FullName, encode)) {
        string input;


        while ((input = streamReader.ReadLine()) != null) {
          var isComment = Regex.IsMatch(input, "^ *::.*") || Regex.IsMatch(input, "^ *rem .*");
          if (isComment) {
            if (cmd.Name == null && Regex.IsMatch(input, "^ *::　* *●　* *")) // ::●name
            {
              cmd.Name = Regex.Replace(input, "^ *:: *●　* *", "::: ");
              sb.AppendLine(cmd.Name);
            } else if (cmd.OnlyForProcessName == null && Regex.IsMatch(input, "^ *::　* *→　* *")) //:: → process
            {
              cmd.OnlyForProcessName = Regex.Replace(input, "^ *:: *→　* *", "::>> ");
              sb.AppendLine(cmd.OnlyForProcessName);
            } else if (Regex.IsMatch(input, "^ *::　* *crontab　* *")) // ::crontab * 12 * * *
            {
              // 定时任务

              var cron = Regex.Replace(input, "^ *:: *crontab　* *", "::@ ").Trim();
              cmd.Crontab = cron;
              sb.AppendLine(cron);
            } else {
              sb.AppendLine(input);
            }
          } else {
            sb.AppendLine(input);
          }
        }
      }

      Write(file.FullName, sb.ToString());


      return cmd;
    }


    public static void Read(string path) {
      using (var sr = new StreamReader(path, Encoding.Default)) {
        string line;
        while ((line = sr.ReadLine()) != null) {
          Console.WriteLine(line);
        }
      }
    }

    public static void Write(string path, string text) {
      using (var fs = new FileStream(path, FileMode.Create)) {
        var data = Encoding.Default.GetBytes(text);
        fs.Write(data, 0, data.Length);
        fs.Flush();
      }
    }


    private static void Cmd_EditEven(object sender, EventArgs e) {
      var cmd = (CmdBean)sender;


      var batFullName = cmd.Executor;


      CodeEdit.Edit(batFullName, (h, ee) => {
        cmd = fileFullNameCmds[batFullName];

        cmd.isInvalid = true;
        Search.Default().Refresh();

        var cmdNew = GetCmdBean(new FileInfo(batFullName));
//        cmdNew.EditEven += cmd.EditEven;
        Search.Default().Add(new List<CmdBean> { cmdNew });
      });
    }
  }
}
