using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using fast.cmds;
using fast.utils;
using ResultBean = fast.utils.ResultBean;

namespace fast.loader {
  [Loader]
  public class PathCmd {
    /// <summary>
    /// key：pinyin   value：cmd
    /// </summary>
    static List<CmdBean> mCmds = new List<CmdBean>();

    /// <summary>
    /// key：name   value：cmd
    /// </summary>
    static Dictionary<string, CmdBean> nCmds = new Dictionary<string, CmdBean>();

    /// <summary>
    /// 所有路径 → 用于判断是否重复
    /// </summary>
    static List<string> pathList = new List<string>();


    /// <summary>
    /// key：fullpath   value：pinyin
    /// </summary>
    static Dictionary<string, string> pinyinDictionary = new Dictionary<string, string>(); //  ↑


    public static void Init() {
      Init_();
    }

    public static int Count() {
      return mCmds.Count;
    }

    private static void Init_() {
      // ↑↑ 跟目录
      foreach (var path in Settings.SearchPathRoot) {
        if (Directory.Exists(path)) {
          try {
            AddDir(new DirectoryInfo(path), 1);
          } catch (Exception e) {
            Log.Error(e.Message);
          }

        }
      }

      foreach (var path in Settings.SearchPath) {
        if (Directory.Exists(path)) {
          try {
            AddDir(new DirectoryInfo(path));
          } catch (Exception e) {
            Log.Error(e.Message);
          }
        }
      }


      if (mCmds.Count > 5000) {
        Log.Warn(I18n.TLong(new Dictionary<string, string> {
          ["ko"] = "로드된 파일 경로 수: ", ["en"] = "Loaded file paths: ", ["zh-CN"] = "已加载的文件路径数: ",
          ["zh-TW"] = "已載入的檔案路徑數: ", ["es"] = "Rutas de archivo cargadas: ",
          ["ja"] = "読み込まれたファイルパス数: ", ["de"] = "Geladene Dateipfade: ",
          ["fr"] = "Chemins de fichiers chargés : "
        }) + mCmds.Count);
      }


      // 加载完清理
      nCmds.Clear();
      pathList.Clear();
      pinyinDictionary.Clear();

      Search.Default().Add(mCmds);

    }


    public static void Refresh() {
      lock (mCmds) {
        foreach (var cmdBean in mCmds) {
          cmdBean.isInvalid = true;
        }

        mCmds.Clear();
        Init();
      }
    }

    static int deepnessInit; // 目录初始深度
    const int deepnessDefault = 2; // 目录初始深度

    /// <summary>
    /// 将目录下的子目录 子文件添加到命令
    /// </summary>
    /// <param name="directory"></param>
    /// <param name="deepness">嵌套次数 → 第几次子目录</param>
    /// <param name="isAll">所有子目录</param>
    // private static void AddDir(DirectoryInfo directory, int deepness = deepnessDefault, bool isAll = false,
    //   bool isOutmost = true) {
    //   AddDirCmd(directory);
    //
    //   if (isOutmost) {
    //     deepnessInit = directory.FullName.Split('\\').Length;
    //   }
    //
    //
    //   var currentDeepness = directory.FullName.Split('\\').Length;
    //
    //   if ((isAll && deepness == deepnessDefault)
    //       || currentDeepness - deepnessInit < deepness) // 只到第三层子目录  文件少的目录全部子目录
    //   {
    //     // 子目录
    //     foreach (var dir in directory.GetDirectories()) {
    //       if (dir.Name == "$RECYCLE.BIN") continue;
    //
    //       if (currentDeepness - deepnessInit == 1) {
    //         var isBigDir = GetDirectoryInfosAll(dir.FullName).Length + GetFilesInfosAll(dir.FullName).Length < 50;
    //         try {
    //           AddDir(dir, deepness, isBigDir, false);
    //         }
    //         catch (Exception)
    //         {
    //           // ignored
    //         }
    //       } else {
    //         try {
    //           AddDir(dir, deepness, isAll, false);
    //         }
    //         catch (Exception)
    //         {
    //           // ignored
    //         }
    //       }
    //     }
    //
    //     // 子文件
    //     foreach (var fileInfo in directory.GetFiles()) {
    //       AddFileCmd(fileInfo);
    //     }
    //   }
    // }
    //
    // #region 遍历目录
    //
    // public static FileInfo[] GetFilesInfosAll(string sourcePath) {
    //   return new DirectoryInfo(sourcePath).GetFiles("*.*", SearchOption.AllDirectories);
    // }
    //
    // public static DirectoryInfo[] GetDirectoryInfosAll(string sourcePath) {
    //   return new DirectoryInfo(sourcePath).GetDirectories("*", SearchOption.AllDirectories);
    // }

    // #endregion


    /// <summary>
    /// 将目录下的子目录 子文件添加到命令
    /// </summary>
    /// <param name="directory"></param>
    /// <param name="deepness">嵌套次数 → 第几次子目录</param>
    /// <param name="isAll">所有子目录</param>
    private static void AddDir(
      DirectoryInfo directory,
      int deepness = deepnessDefault,
      bool isAll = false,
      bool isOutmost = true,
      int commandCount = 0)
    {
      const int maxCommandCount = 10000;

      if (commandCount >= maxCommandCount)
        return;

      AddDirCmd(directory);
      commandCount++;

      if (commandCount >= maxCommandCount)
        return;

      if (isOutmost)
      {
        deepnessInit = directory.FullName.Split('\\').Length;
      }

      var currentDeepness = directory.FullName.Split('\\').Length;

      if ((isAll && deepness == deepnessDefault)
          || currentDeepness - deepnessInit < deepness)
      {
        foreach (var dir in directory.EnumerateDirectories())
        {
          if (commandCount >= maxCommandCount)
            return;

          if (dir.Name == "$RECYCLE.BIN")
            continue;

          try
          {
            if (currentDeepness - deepnessInit == 1)
            {
              var isSmallDir = IsSmallDirectory(dir.FullName);

              AddDir(dir, deepness, isSmallDir, false, commandCount);
            }
            else
            {
              AddDir(dir, deepness, isAll, false, commandCount);
            }
          }
          catch
          {
          }
        }

        foreach (var fileInfo in directory.EnumerateFiles())
        {
          if (commandCount >= maxCommandCount)
            return;

          AddFileCmd(fileInfo);
          commandCount++;
        }
      }
    }
    
    
    /// <summary>
    /// 判断目录是否为小目录
    /// 超过50个项目直接认为大目录
    /// </summary>
    private static bool IsSmallDirectory(string path)
    {
      const int limit = 50;

      int count = 0;

      foreach (var _ in Directory.EnumerateFileSystemEntries(
        path,
        "*",
        SearchOption.AllDirectories))
      {
        count++;

        if (count >= limit)
        {
          return false;
        }
      }

      return true;
    }

    private static void AddDirCmd(DirectoryInfo directory) {
      
    
      if (directory == null || pathList.Contains(directory.FullName)) {
        return;
      }

      var cmd = GetCmdBean();

      cmd.IcoString = IconFont.directory;
      cmd.FilePath = directory.FullName;

      cmd.Name = GetName(directory.FullName);
 
      cmd.Tips=directory.FullName;
      pathList.Add(directory.FullName);
      nCmds[cmd.NameOrigin] = cmd;
      mCmds.Add(cmd);
    }

    private static void AddFileCmd(FileInfo fileInfo) {
      var isMatch = Regex.IsMatch(fileInfo.Name, "^~\\$"); // word临时文件


      if (isMatch || pathList.Contains(fileInfo.FullName)) {
        return;
      }

      var cmd = GetCmdBean();

      switch (fileInfo.Extension.ToLower()) {
        case ".js":
        case ".cjs":
        case ".mjs":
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

      var has = pinyinDictionary.ContainsKey(fileInfo.FullName);


      cmd.Name = GetName(fileInfo.FullName);
      cmd.FilePath = fileInfo.FullName;


      cmd.Tips += fileInfo.FullName;
      pathList.Add(fileInfo.FullName);
      nCmds[cmd.Name] = cmd;
      mCmds.Add(cmd);
    }

    private static CmdBean GetCmdBean() {
      var cmd = new CmdBean() {
        WhatEnum = CmdWhatEnum.PathCmd,
      };
      // cmd.OnSelected += OnSelected;
      return cmd;
    }


    private static void OnSelected(object sender, EventArgs e) {
      var cmd = sender as CmdBean;

      if (cmd != null && cmd.Name.Contains("\\") && !cmd.Name.Equals(cmd.FilePath)) {
        Runner.ThreadUI(App.mainWindow, () => {
          // App.mainWindow.ResultHandler(new ResultBean() {
          //   Title = $"{cmd.IcoString} {cmd.Name}",
          //   Info = "   " + cmd.FilePath,
          //   Tag = "selectedPathCmd"
          // });

        });
      }
    }


    private static void CmdBean_EditEven(object sender, EventArgs e) {
      CodeEdit.Edit(
        ((CmdBean)sender).FilePath,
        (h, ee) => { }
      );
    }

    /// <summary>
    /// 根据绝对路径得到唯一名字
    /// </summary>
    /// <param name="fullName"></param>
    /// <param name="index"></param>
    /// <returns></returns>
    private static string GetName(string fullName, int index = 1) {
      var nameArray = fullName.Split('\\');

      var name = "";

      for (int i = index; i > 0; i--) {
        name += nameArray[nameArray.Length - i];
        if (i != 1) {
          name += '\\';
        }
      }

      if (nCmds.ContainsKey(name)) {
        // 将已经在map中重名的元素名字改成 上一级目录名 + 重名部分
        // 注意增加元素 以前的元素不删除

        // 重名部分
        var newNameArray = nCmds[name].FilePath.Split('\\');
        var newName = "";
        int i;
        for (i = index + 1; i > 0; i--) // 名字延长到上一个路径分隔符
        {
          newName += newNameArray[newNameArray.Length - i];


          if (i != 1) {
            newName += '\\';
          }
        }


        nCmds[newName] = nCmds[name];
        nCmds[newName].Name = newName;


        return GetName(fullName, index + 1);
      } else {
        return name;
      }
    }
  }
}
