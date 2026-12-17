using System;
using System.Collections.Generic;
using System.Threading;
using fast.cmds;
using fast.utils;
using Json = fast.utils.Json;

namespace fast.loader {
  [Loader]
  public class ClipboardCmd {
    /// <summary>
    /// key：pinyin   value：cmd
    /// </summary>
    public static List<CmdBean> mCmds = new List<CmdBean>();


    public static void Init() {
      StartJsServer();
    }

    public static int Count() {
      return mCmds.Count;
    }

    public static void Clean() {
      // 以前的失效
      foreach (var cmdBean in mCmds) {
        cmdBean.isInvalid = true;
      }

      mCmds.Clear();
    }


    public static void Init(List<ClipboardReturntBean> cmds, bool isShowLater) {
      F.RunUI(() => {
        try {
          Init_(cmds, isShowLater);
        } catch (Exception e) {
          Log.Warn(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "클립보드 명령 경고: ", ["en"] = "Clipboard command warning: ", ["zh-CN"] = "剪贴板命令警告: ",
            ["zh-TW"] = "剪貼簿命令警告: ", ["es"] = "Advertencia del comando del portapapeles: ",
            ["ja"] = "クリップボードコマンドの警告: ", ["de"] = "Warnung zum Zwischenablagebefehl: ",
            ["fr"] = "Avertissement de commande du presse-papiers : "
          }) + e.Message + "\n" + e.StackTrace);
        }
      });
    }

    public static void Init_(List<ClipboardReturntBean> cmds, bool isShowLater) {
      var defaultCmds = new List<CmdBean>();
      defaultCmds.Clear();
      foreach (var clipboardReturntCmd in cmds) {
        var tip = clipboardReturntCmd.tip;
        var cmd = new CmdBean() {
          Name = clipboardReturntCmd.name,
          canArgs = clipboardReturntCmd.canArgs,
          NeedsEncryptionPassword = clipboardReturntCmd.needsEncryptionPassword,
          Tips = clipboardReturntCmd.tips,
          IsUseForLastWindow = true,
          Tip = tip,
          Executor = clipboardReturntCmd.id,
          FilePath = clipboardReturntCmd.filePath,
          IcoString = IconFont.scissors,
          WhatEnum = CmdWhatEnum.Clipboard,
        };
        switch (clipboardReturntCmd.icon) {
          case "js":
            cmd.IcoString = IconFont.js;
            break;
          case "in":
            cmd.IcoString = IconFont.code;
            break;
          case "py":
            cmd.IcoString = IconFont.python;
            break;
          case "cmd":
            cmd.IcoString = IconFont.bat;
            break;
          case "fast":
            cmd.IcoString = IconFont.fastLogo;
            break;
        }

        cmd.EditEven += Cmd_EditEven;
        mCmds.Add(cmd);

        if (clipboardReturntCmd.icon == "focus") {
          cmd.IcoString = IconFont.focus;
        }

        if (clipboardReturntCmd.filePath != null
            && clipboardReturntCmd.filePath.Contains("fast\\watch")) {
          // 监听命令
          cmd.IcoString = IconFont.auto;
          defaultCmds.Add(cmd);
        } else if (clipboardReturntCmd.isDefault && !MainWindow.isFromMsgBox) {
          defaultCmds.Add(cmd);
        }
      }


      if (mCmds.Count > 0) {
        Runner.aThread = () => {
          Thread.Sleep(200);
          if (!isShowLater && DateTime.Now.Subtract(App.mainWindow.lastHasPerfectMatchTime).TotalMilliseconds > 800) {
            F.RunUI(() => {
              // Classify the automatic opening when it happens, without changing an already-open window.
              if (!App.mainWindow.IsVisible) App.mainWindow.isOpenPassive = true;
              App.mainWindow.Open();
            });
          }
        };


        Search.Default().Add(mCmds);
        Search.Default().Refresh(true);
      }

      if (defaultCmds.Count > 0) {
        App.mainWindow.AddSelectableCmds(defaultCmds);
      }
    }


    private static void Cmd_EditEven(object sender, EventArgs e) {
      var cmd = (CmdBean)sender;
      var file = cmd.FilePath;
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
      });
    }

    // 订阅模式  要使用新的客户端
    static GrpcMessageSubscription sub = GrpcMessageBus.CreateSubscription();

    public static void StartJsServer() {
      var thread = new Thread(() => {
        Runner.aThread = () => {
          sub.OnMessage += (channel, msg) => {
            switch (channel) {
              case Channels.ListenClipboardReturnCmd:
                try {
                  var cmds = Json.ToList<ClipboardReturntBean>(msg);
                  var isShowLater = false;

                  foreach (var e in cmds) {
                    if (e.isShowLater) {
                      isShowLater = true;
                      break;
                    }
                  }

                  if(App.mainWindow.lastClipboardCmd?.WhatEnum==CmdWhatEnum.Clipboard) {
                    var last = cmds.Find(v => v.filePath==App.mainWindow.lastClipboardCmd.FilePath);
                    if(last != null) {
                      last.isDefault = true;
                      cmds.Remove(last);
                      cmds.Insert(0, last);
                    }
                  }
                  Init(cmds, isShowLater);
                } catch (Exception e) {
                  Log.Error(I18n.TLong(new Dictionary<string, string> {
                    ["ko"] = "클립보드 명령 오류: ", ["en"] = "Clipboard command error: ", ["zh-CN"] = "剪贴板命令异常: ",
                    ["zh-TW"] = "剪貼簿命令發生錯誤: ", ["es"] = "Error en el comando del portapapeles: ",
                    ["ja"] = "クリップボードコマンドのエラー: ", ["de"] = "Fehler im Zwischenablagebefehl: ",
                    ["fr"] = "Erreur dans la commande du presse-papiers : "
                  }) + e.Message + "\n" + e.StackTrace);
                }

                break;
            }
          };
          sub.SubscribeToChannels(Channels.ListenClipboardReturnCmd);
        };
      });
      thread.Start();
    }
  }
}
