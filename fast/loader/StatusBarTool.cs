using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using fast.cmds;
using fast.utils;
using WindowApi = fast.utils.WindowApi;

namespace fast.loader {
  public class StatusBarTool {
    // mCmd[cmdName]
    public static Dictionary<string, CmdBean> mCmds = new Dictionary<string, CmdBean>();

    /// <summary>
    /// [pinyin]
    /// </summary>
    public static Dictionary<CmdBean, HashSet<string>> pinyins = new Dictionary<CmdBean, HashSet<string>>();

    public static Dictionary<string, MethodInfo> methodInfos = new Dictionary<string, MethodInfo>();

    static StatusBarTool() {
      var methods = typeof(StatusBarTool).GetMethods();
      foreach (var methodInfo in methods) {
        var cmd = new CmdBean();
        foreach (var attribute in methodInfo.GetCustomAttributes(false)) {
          var statusBarToolAttribute = attribute as StatusBarToolAttribute;
          if (statusBarToolAttribute != null) {
            pinyins[cmd] = new HashSet<string>();
            if (methodInfo.Name == "CtrlEnterRun") {
              cmd.Name = "执行";
            } else {
              cmd.Name = statusBarToolAttribute.Name;
              pinyins[cmd] = PinyinConvert.GetIndexes(cmd.Name);
            }

            cmd.WhatEnum = CmdWhatEnum.StatusBarTool;
            methodInfos.Add(cmd.SourceName, methodInfo);
            mCmds[cmd.SourceName] = cmd;
            cmd.SealModel();
          }
        }
      }
    }

    /// <summary>
    /// 需要使用Ctrl+Enter执行命令
    /// </summary>
    [StatusBarTool(Name = "CtrlEnterRun")]
    public static void CtrlEnterRun() {
      var arg = App.mainWindow.CmdTextBox.Text.Substring(App.mainWindow.CmdTextBox.Text.IndexOf('\n'));


        if (App.mainWindow.SelectedCmd != null) {
          App.mainWindow.SelectedCmd.Arguments = arg;

          App.mainWindow.SelectedCmd.Run();
        }
        else if (App.mainWindow.lastSelectCmd != null) {
          App.mainWindow.lastSelectCmd.Arguments = arg;
          App.mainWindow.lastSelectCmd.Run();
        }  

    }


    public static CmdBean SelectedCmdForEdit;
    [StatusBarTool(Name = "编辑")] // 已修改为快捷键 F2
    public static void EditCmdFile() {
      SelectedCmdForEdit?.Edit();
    }

    [StatusBarTool(Name = "定位")] // F3
    public static void OpenFolderAndSelectFile() {
      var cmd = App.mainWindow.lastSelectCmd;
      if (cmd != null) {
        var fileFullName = cmd.FilePath;
        if (!string.IsNullOrEmpty(fileFullName)) {
          var lastTopHwnd = App.LastWindowHwnd;
          var closePrevious = cmd.WhatEnum == CmdWhatEnum.PathCmd && cmd.IsUseForLastWindow;
          Runner.aThread = () => {
            try {
              InputKeys.RevealInExplorer(fileFullName);
              if (!closePrevious || lastTopHwnd != App.LastWindowHwnd) return;
              // Shell selection can reuse the previous folder window.
              if (WindowApi.GetClassName(lastTopHwnd) == "CabinetWClass") {
                var folder = App.GetExplorerPath(lastTopHwnd);
                var parent = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(fileFullName));
                if (string.IsNullOrEmpty(folder) || string.Equals(folder.TrimEnd('\\'), parent?.TrimEnd('\\'),
                    System.StringComparison.OrdinalIgnoreCase)) return;
              }
              WindowApi.PostMessage(lastTopHwnd, WindowApi.WM_SYSCOMMAND, WindowApi.SC_CLOSE, 0);
            } catch (System.Exception error) {
              Log.Error(error);
            }
          };
        }
      }
    }

    [StatusBarTool(Name = "计划")] // F4
    public static void RunAtTime() {
      var cmd = App.mainWindow.lastSelectCmd;
      if (cmd != null) {
        var fileFullName = cmd.FilePath;
        if (!string.IsNullOrEmpty(fileFullName)) {
        // DB.SetEntryInHash("tasks", "")


        }
      }
    }


    /// <summary>
    /// 显示自带工具 → 状态栏
    /// </summary>
    /// <param name="keyWord"></param>
    /// <returns></returns>
    public static void FindCmds() {
      var hasStatusBarTool = App.mainWindow.SelectedCmd != null
                             && App.mainWindow.SelectedCmd.WhatEnum != CmdWhatEnum.Tool;

      if (!hasStatusBarTool) {
        // 取消已经选中的状态栏命令
        App.mainWindow.SelectStatusBarCmd(null);
        return;
      }

      Runner.ThreadUI(App.mainWindow, () => {
        var cmdText = App.mainWindow.CmdTextBox.Text;

        //状态栏命令
        CmdBean cmdBean = null;
        foreach (var cmd in mCmds.Values) {
          if (!pinyins.ContainsKey(cmd)) {
            continue;
          }

          foreach (var pinyin in pinyins[cmd]) {
            if (!string.IsNullOrEmpty(pinyin) && cmdText.TrimEnd().EndsWith(pinyin)) {
              cmdBean = cmd;
              App.mainWindow.inputStatusBarCmdString = pinyin;
            }
          }
        }

        // [弃用] 不能输入参数的命令 无法调用
        // 显示状态栏命令
        if (cmdBean != null && App.mainWindow.SelectedCmd != null) {
          switch (cmdBean.Name) {
            case "编辑":
              if (App.mainWindow.SelectedCmd.isEditable()) {
                App.mainWindow.SelectStatusBarCmd(cmdBean);
                return;
              }

              break;
            case "定位":
              if (!string.IsNullOrWhiteSpace(App.mainWindow.SelectedCmd.FilePath)) {
                App.mainWindow.SelectStatusBarCmd(cmdBean);
                return;
              }

              break;
            case "计划":
              if (cmdBean.WhatEnum == CmdWhatEnum.Js || cmdBean.WhatEnum == CmdWhatEnum.Python) {
                App.mainWindow.SelectStatusBarCmd(cmdBean);
                return;
              }

              break;
          }
        }

        App.mainWindow.SelectStatusBarCmd(null); // 取消 已经选中的状态栏命令
      });
    }

    /// <summary>
    /// 有无状态栏命令
    /// </summary>
    /// <returns></returns>
    public static bool HasCmd() {
      var cmdText = App.mainWindow.CmdTextBox.Text;

      //状态栏命令
      CmdBean cmdBean = null;
      foreach (var cmd in mCmds.Values) {
        if (!pinyins.ContainsKey(cmd)) {
          continue;
        }

        foreach (var pinyin in pinyins[cmd]) {
          if (!string.IsNullOrEmpty(pinyin) && cmdText.TrimEnd().EndsWith(pinyin)) {
            cmdBean = cmd;
            App.mainWindow.inputStatusBarCmdString = pinyin;
          }
        }
      }

      return cmdBean != null;
    }

    /// <summary>
    /// 有无状态栏命令
    /// </summary>
    /// <returns></returns>
    public static bool HasStatusCmd(CmdBean c) {
      string cmdText = "";
      F.RunUI(() => { cmdText = App.mainWindow.CmdTextBox.Text; });

      //状态栏命令
      CmdBean cmdBean = null;
      string actionName = null;
      foreach (var binding in mCmds) {
        var cmd = binding.Value;
        if (!pinyins.ContainsKey(cmd)) {
          continue;
        }

        foreach (var pinyin in pinyins[cmd]) {
          if (!string.IsNullOrEmpty(pinyin) && cmdText.TrimEnd().EndsWith(pinyin)) {
            cmdBean = cmd;
            actionName = binding.Key;
            App.mainWindow.inputStatusBarCmdString = pinyin;
          }
        }
      }

      if (cmdBean == null) {
        return false;
      }


      switch (actionName) {
        case "编辑":
          if (c.isEditable()) {
            return true;
          }

          break;
        case "定位":
          if (!string.IsNullOrWhiteSpace(c.FilePath)) {
            return true;
          }

          break;
      }


      return false;
    }
  }
}
