using System;
using System.Collections.Generic;
using fast.cmds;

namespace fast.loader {
  [Loader]
  class BrowserCmd {
    /// <summary>
    /// key：pinyin   value：cmd
    /// </summary>
    public static List<CmdBean> mCmds = new List<CmdBean>();

    /// <summary>
    /// [name] ➞ cmd
    /// </summary>
    public static Dictionary<string, CmdBean> allCmds = new Dictionary<string, CmdBean>();




    public static void Init() {

    }
    public static int Count() {
      return mCmds.Count;
    }

    static object mlock=new Object();

    public static void Init(List<FocusCmdReturnBean> cmds) {
      lock (mlock)
      {
        foreach (var cmdBean in mCmds) {
          cmdBean.isInvalid = true;
        }

        mCmds.Clear();

        foreach (var focusCmdReturnCmd in cmds) {
          if (string.IsNullOrWhiteSpace(focusCmdReturnCmd.name)) {
            continue;
          }

          if (allCmds.ContainsKey(focusCmdReturnCmd.name)) {
            allCmds[focusCmdReturnCmd.name].Executor = focusCmdReturnCmd.id;
            allCmds[focusCmdReturnCmd.name].isInvalid = false;
          } else {
            var cmd = new CmdBean {
              Name = focusCmdReturnCmd.name,
              Executor = focusCmdReturnCmd.id,
              IcoString = IconFont.linkedShapes,
              IsUseForLastWindow = true,
              WhatEnum = CmdWhatEnum.Focus,
              canArgs = true
            };
            allCmds[cmd.Name] = cmd;

            mCmds.Add(cmd);
          }




        }

        Search.Browser().Add(mCmds);
        Search.Browser().clearOldReuslt();
      }
      
    }
  }
}