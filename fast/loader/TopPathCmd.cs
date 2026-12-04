using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using fast.cmds;
using fast.utils;
using ServiceStack.Common;

namespace fast.loader {
  /// <summary>
  /// 在当前文件夹中查找
  /// </summary>
  public static class TopPathCmd {
    //shortCuts[topPath][pinyin]
    public static ConcurrentDictionary<string, ConcurrentBag<CmdBean>>
      MCmds = new ConcurrentDictionary<string, ConcurrentBag<CmdBean>>();

    private static Dictionary<string, Stopwatch> watchs = new Dictionary<string, Stopwatch>();

    public static List<string> slowPaths = new List<string>();

    static TopPathCmd() {
      var list = DB.GetAllItemsFromList(Channels.KeyBigDirs);
      if (list.Count > 0) {
        slowPaths.AddRange(list);
      }
    }

    static bool isReadingDir;


    private static string lastTopPath;

    /// <summary>
    /// 将目录下的子目录 子文件添加到命令
    /// </summary>
    /// <param name="directory"></param>
    /// <param name="index">嵌套次数 → 第几次子目录</param>
    /// <param name="isAll">所有子目录</param>
    public static void AddDir(string topPath)
    {
      const int maxCmdCount = 10000;

      if (topPath == lastTopPath)
      {
        return;
      }

      RemoveOld();

      if (MCmds.ContainsKey(topPath) || isReadingDir)
      {
        return;
      }

      lastTopPath = topPath;
      isReadingDir = true;

      Runner.aThread = () =>
      {
        try
        {
          var startTime = DateTime.Now;

          var counter = new CmdCounter();

          AddDir_(topPath, maxCmdCount, counter);

          var time = DateTime.Now.Subtract(startTime).TotalMilliseconds;

          if (time > 1000 || counter.Count >= maxCmdCount)
          {
            AddSlowPath(topPath);
          }
        }
        catch (Exception error)
        {
          // Preserve the inner cause and allow this directory to be retried after a failed load.
          MCmds.TryRemove(topPath, out _);
          lastTopPath = null;
          Log.Error(error, "threadErr", null, true);
        }
        finally
        {
          isReadingDir = false;
        }
      };
    }    /// <summary>
    /// 删除 超过两分钟的命令
    /// </summary>
    private static void RemoveOld() {
      var rmList = new List<string>();
      foreach (var tp in watchs.Keys) {
        try {
          if (watchs[tp].ElapsedMilliseconds > 2 * 60 * 60) {
            rmList.Add(tp);
          }
        } catch (Exception) {
        }
      }

      foreach (var tp in rmList) {
        try {
          watchs.Remove(tp);
          foreach (var cmdBean in MCmds[tp]) {
            cmdBean.isInvalid = true;
          }

          ConcurrentBag<CmdBean> o;
          MCmds.TryRemove(tp, out o);
        } catch (Exception) {
        }
      }

      if (rmList.Count > 0) {
        Search.Default().Refresh();
      }
    }


    public static void Refresh() {
      foreach (var concurrentBag in MCmds.Values) {
        foreach (var cmdBean in concurrentBag) {
          cmdBean.isInvalid = true;
        }
      }

      MCmds.Clear();
    }

    /// <summary>
    /// 将目录下的子目录 子文件添加到命令
    /// </summary>
    /// <param name="directory"></param>
    /// <param name="index">嵌套次数 → 第几次子目录</param>
    /// <param name="isAll">所有子目录</param>
    private static void AddDir_(
      string topPath,
      int maxCmdCount,
      CmdCounter counter)
    {
      if (!Directory.Exists(topPath))
      {
        return;
      }

      watchs[topPath] = Stopwatch.StartNew();

      var directory = new DirectoryInfo(topPath);

      if (!MCmds.TryAdd(topPath, new ConcurrentBag<CmdBean>()))
      {
        return;
      }
    
      // Name parsing now uses one serialized Core channel. Parallel workers only contend with searches.
      foreach (var dir in directory.EnumerateDirectories()) {
        if (counter.Count >= maxCmdCount) break;
        AddDirCmd(topPath, dir);
        counter.Count++;
      }

      foreach (var fileInfo in directory.EnumerateFiles()) {
        if (counter.Count >= maxCmdCount) break;
        AddFileCmd(topPath, fileInfo);
        counter.Count++;
      }

      var cmds = MCmds[topPath];

      if (!cmds.IsEmpty)
      {
        var list = cmds.ToList();

        Search.Default().Refresh();
        Search.Default().Add(list);
      }
    }    /// <summary>
    /// 将目录下的子目录 子文件添加到命令
    /// </summary>
    /// <param name="directory"></param>
    /// <param name="index">嵌套次数 → 第几次子目录</param>
    /// <param name="isAll">所有子目录</param>
    private static void AddSlowPath(string path) {
      var isChanged = false;

      // 最新的放list最后
      if (slowPaths.Contains(path)) {
        slowPaths.Remove(path); // 删除老的
        slowPaths.Add(path); // 加入新的在最后
        isChanged = true;
      }

      // 删除失效路径
      var tempList = new List<string>();
      foreach (var slowPath in slowPaths) {
        if (String.IsNullOrEmpty(slowPath) || !Directory.Exists(slowPath)) {
          tempList.Add(slowPath);
        }
      }

      foreach (var s in tempList) {
        slowPaths.Remove(s);
        isChanged = true;
      }

      if (!slowPaths.Contains(path)) {
        slowPaths.Add(path);
      }

      // 上限
      if (slowPaths.Count > 20) {
        slowPaths.RemoveAt(0);
        isChanged = true;
      }

      if (isChanged) {
        DB.RemoveAllFromList(Channels.KeyBigDirs);
        DB.AddRangeToList(Channels.KeyBigDirs, slowPaths);
      } else {
        DB.AddItemToList(Channels.KeyBigDirs, path);
      }
    }


    private static void AddDirCmd(string topPath, DirectoryInfo directory) {
      var cmd = new CmdBean() {
        WhatEnum = CmdWhatEnum.TopPathCmd,
        IcoString = IconFont.directory,
        IsUseForLastWindow = true,
        FilePath = directory.FullName
      };
      cmd.IsVisible = IsVisible(cmd);
      cmd.Name = directory.Name;
      MCmds[topPath].Add(cmd);
    }


    private static void AddFileCmd(string topPath, FileInfo fileInfo) {
      var cmd = new CmdBean() {
        WhatEnum = CmdWhatEnum.TopPathCmd,
        IsUseForLastWindow = true,
        FilePath = fileInfo.FullName
      };

      switch (fileInfo.Extension.ToLower()) {
        case ".js":
        case ".cjs":
        case ".mjs":
        case ".py":
        case ".txt":
        case ".html":
        case ".htm":
        case ".css":
        case ".xml":
        case ".ini":
          cmd.EditEven += CmdBean_EditEven;
          cmd.IcoString = IconFont.text;
          break;
        case ".exe":
          cmd.IcoString = IconFont.playOutline;
          break;
        case ".bat":
        case ".cmd":
          cmd.IcoString = IconFont.playOutline;
          cmd.EditEven += CmdBean_EditEven;
          break;
        case ".xlsx":
        case ".xls":
          cmd.IcoString = IconFont.excel;
          break;
        case ".doc":
        case ".docx":
          cmd.IcoString = IconFont.word;
          break;
        case ".jpeg":
        case ".jpg":
        case ".png":
        case ".gif":
          cmd.IcoString = IconFont.image;
          break;
        case ".avi":
        case ".mp4":
        case ".rmvb":
          cmd.IcoString = IconFont.video;
          break;
        case ".mp3":
        case ".wav":
          cmd.IcoString = IconFont.audioFile;
          break;
        case ".ppt":
        case ".pptx":
          cmd.IcoString = IconFont.ppt;
          break;
        case ".lnk":
          cmd.IcoString = IconFont.shortcutArrow;
          break;
        case ".zip":
        case ".rar":
        case ".7z":
          cmd.IcoString = IconFont.zip;
          break;
        default:
          cmd.IcoString = IconFont.file;
          break;
      }


      cmd.Name = fileInfo.Name;
      cmd.IsVisible = IsVisible(cmd);
      MCmds[topPath].Add(cmd);
    }


    private static Func<bool> IsVisible(CmdBean cmdBean) {
      return () => {
        // 此回调可能在 UI 线程频繁执行，只读取后台刷新后的缓存。
        var explorerPath = App.GetCachedExplorerPath();
        return !explorerPath.IsNullOrEmpty() &&
               cmdBean.FilePath.StartsWith(explorerPath) &&
               !cmdBean.FilePath.Equals(explorerPath);
      };
    }


    private static void CmdBean_EditEven(object sender, EventArgs e) {
      CodeEdit.Edit(
        ((CmdBean)sender).FilePath,
        (h, ee) => { }
      );
    }
    private class CmdCounter
    {
      public int Count;
    }
  }

}

