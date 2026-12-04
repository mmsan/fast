using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using fast;
using fast.cmds;
using fast.tools;
using fast.utils;
using ServiceStack.Common;
using ServiceStack.Text;
using ResultBean = fast.utils.ResultBean;

namespace fast.loader {
  /// <summary>
  /// 数据保存在笔记目录的 links 子目录中，每条链接对应一个 Markdown 文件。
  /// </summary>
  [Loader]
  public class Link {
    public static List<CmdBean> list = new List<CmdBean>();

    private static readonly Encoding utf8 = new UTF8Encoding(false);
    private static string DirectoryPath => Path.Combine(Settings.NotePath, "links");

    /// <summary>读取指定标题的链接内容。</summary>
    public static string Read(string title) {
      try {
        var file = GetFile(title);
        return File.Exists(file) ? File.ReadAllText(file, utf8) : "";
      } catch (Exception e) {
        Log.Error(e, "链接读取失败");
        return "";
      }
    }

    /// <summary>保存指定标题的链接内容。</summary>
    public static bool Write(string title, string content) {
      try {
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(GetFile(title), content ?? "", utf8);
        return true;
      } catch (Exception e) {
        Log.Error(e, "链接保存失败");
        return false;
      }
    }

    /// <summary>写入新标题后删除旧链接，目标已存在时保留两者。</summary>
    public static bool Rename(string oldTitle, string title, string content) {
      var file = GetFile(title);
      var created = false;
      try {
        Directory.CreateDirectory(DirectoryPath);
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
        using (var writer = new StreamWriter(stream, utf8)) {
          created = true;
          writer.Write(content ?? "");
        }
        if (!Delete(oldTitle)) {
          File.Delete(file);
          return false;
        }
        return true;
      } catch (Exception e) {
        if (created) {
          try { File.Delete(file); } catch (Exception cleanupError) { Log.Error(cleanupError, "链接重命名清理失败"); }
        }
        Log.Error(e, "链接重命名失败");
        return false;
      }
    }

    /// <summary>删除指定标题的链接文件。</summary>
    public static bool Delete(string title) {
      try {
        var file = GetFile(title);
        if (File.Exists(file)) File.Delete(file);
        return true;
      } catch (Exception e) {
        Log.Error(e, "链接删除失败");
        return false;
      }
    }

    private static string GetFile(string title) {
      return Path.Combine(DirectoryPath, title + ".md");
    }

    private static void MigrateFromDb() {
      foreach (var key in DB.GetHashKeys(Channels.KeyFastLink)) {
        if (!IsValidFileName(key)) continue;
        var file = GetFile(key);
        if (!File.Exists(file)) Write(key, DB.GetValueFromHash(Channels.KeyFastLink, key));
      }
    }

    /// <summary>判断标题能否直接用作 Windows 文件名。</summary>
    private static bool IsValidFileName(string title) {
      Note.NormalizeTitle(title, out var changed);
      return !changed;
    }

    public static void Init() {
      Directory.CreateDirectory(DirectoryPath);
      MigrateFromDb();
      foreach (var cmdBean in list) {
        cmdBean.isInvalid = true;
      }

      list.Clear();

      foreach (var key in Directory.GetFiles(DirectoryPath, "*.md").Select(Path.GetFileNameWithoutExtension)) {
        list.Add(GetCmd(key));
      }

      Search.Default().Add(list);
    }

    public static int Count() {
      return list.Count;
    }

    public static void Add(string linlKey) {
      var cmd = GetCmd(linlKey);
      list.Add(cmd);
      var ls = new List<CmdBean> { cmd };

      Search.Default().Add(ls);
      Search.Default().Refresh();
    }

    private static void Cmd_EditEven(object sender, EventArgs e) {
      var cmdBean = sender as CmdBean;
      if (cmdBean == null) {
        return;
      }

      Runner.aThread = () => {
        var text = Read(cmdBean.Executor);


        Runner.ThreadUI(fast.App.mainWindow, () => {
          var editer = new LinkEditer(cmdBean.Executor, text);

          editer.Show();
        });
      };
    }


    private static CmdBean GetCmd(string linkKey) {
      var text = Read(linkKey);

      var isHttp = text != null && new Regex("^\\s*http").IsMatch(text);

      var cmd = new CmdBean {
        WhatEnum = CmdWhatEnum.Link,
        IcoString = isHttp ? IconFont.link : IconFont.shortcutArrow,
        Name = Note.DisplayTitle(linkKey),
        Executor = linkKey,
      };
      if (isHttp) {
        if (Regex.IsMatch(text, @"=\S*$")) {
          cmd.canArgs = true;
        }
      }

      cmd.EditEven += Cmd_EditEven;
      return cmd;
    }
  }
}
