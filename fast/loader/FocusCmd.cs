using System;
using System.Collections.Generic;
using System.Threading;
using fast.cmds;
using fast.utils;
using Json = fast.utils.Json;

namespace fast.loader {
  [Loader]
  class FocusCmd {
    /// <summary>
    /// key��pinyin   value��cmd
    /// </summary>
    public static List<CmdBean> mCmds = new List<CmdBean>();

    public static List<CmdBean> cmdsFocue = new List<CmdBean>();


    public static void Init() {
      StartJsServer();
    }

    public static int Count() {
      return mCmds.Count;
    }

    static IntPtr lastHwnd = new(0);

    public static void Init(List<FocusCmdReturnBean> cmds) {
      if (lastHwnd != App.topHwnd) {
        lastHwnd = App.topHwnd;
        foreach (var cmdBean in mCmds) {
          cmdBean.isInvalid = true;
        }

        mCmds.Clear();
        cmdsFocue.Clear();
      }

      foreach (var focusCmdReturnCmd in cmds) {
        if (string.IsNullOrWhiteSpace(focusCmdReturnCmd.name)) {
          continue;
        }

        var cmd = new CmdBean {
          Name = focusCmdReturnCmd.name,
          Executor = focusCmdReturnCmd.id,
          IcoString = IconFont.focus,
          Tip = focusCmdReturnCmd.tip,
          IsUseForLastWindow = true,
          WhatEnum = CmdWhatEnum.Focus,
          FilePath = focusCmdReturnCmd.filePath,
          canArgs = true
        };
        cmd.EditEven += Cmd_EditEven;
        if (focusCmdReturnCmd.isDefault != false) {
          cmdsFocue.Add(cmd);
        }

        mCmds.Add(cmd);
      }

      if (F.size(mCmds) > 0) {
        Search.Default().Add(mCmds);
        Search.Default().Refresh(true);
      }
    }


    private static void Cmd_EditEven(object sender, EventArgs e) {
      var file = ((CmdBean)sender).FilePath;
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


    public static void StartJsServer() {
      Runner.aThread = () => {
        // ����ģʽ  Ҫʹ���µĿͻ���
        var sub = GrpcMessageBus.CreateSubscription();

        sub.OnMessage += (channel, msg) => {
          switch (channel) {
            case Channels.ListenFocusReturnCmd:
              try {
                var cmds = Json.ToList<FocusCmdReturnBean>(msg);
                
                var browserCmds = new List<FocusCmdReturnBean>();
                var focusCmds = new List<FocusCmdReturnBean>();
                foreach (var e in cmds) {
                  if (e.type == "browser") {
                    browserCmds.Add(e);
                  } else {
                    focusCmds.Add(e);
                  }
                }

                // �б���ʱ���Ĭ������
                BrowserCmd.Init(browserCmds);
                if (browserCmds.Count > 0) {
                  // �򿪲�ѯ����
                  Runner.aThread = () => {
                    Thread.Sleep(300);
                    if (InputHook.lastShiftDownTime < InputHook.lastUpShiftTime) {
                      F.timeOpenShiftCmd = DateTime.Now;
                      F.RunUI(() => {
                        try {
                          App.mainWindow.Open(Search.Browser());
                        } catch (Exception e) {
                          Log.Error(I18n.TLong(new Dictionary<string, string> {
                            ["ko"] = "브라우저 명령 결과를 열지 못했습니다: ", ["en"] = "Failed to open browser command results: ", ["zh-CN"] = "打开浏览器命令结果失败: ",
                            ["zh-TW"] = "無法開啟瀏覽器命令結果: ", ["es"] = "No se pudieron abrir los resultados de comandos del navegador: ",
                            ["ja"] = "ブラウザーコマンドの結果を開けませんでした: ", ["de"] = "Browser-Befehlergebnisse konnten nicht geöffnet werden: ",
                            ["fr"] = "Impossible d’ouvrir les résultats des commandes du navigateur : "
                          }) + e.Message + "\n" + e.StackTrace);
                        }
                      });
                    }
                  };
                }

                Init(focusCmds);
              } catch (Exception e) {
                Log.Error(I18n.TLong(new Dictionary<string, string> {
                  ["ko"] = "FocusCmd 실행 실패: ", ["en"] = "FocusCmd failed: ", ["zh-CN"] = "FocusCmd 执行失败: ",
                  ["zh-TW"] = "FocusCmd 執行失敗: ", ["es"] = "Error al ejecutar FocusCmd: ",
                  ["ja"] = "FocusCmd の実行に失敗しました: ", ["de"] = "FocusCmd konnte nicht ausgeführt werden: ",
                  ["fr"] = "Échec de l’exécution de FocusCmd : "
                }) + e.Message + "\n" + e.StackTrace);
              }

              break;
            default:
              break;
          }
        };

        sub.SubscribeToChannels(Channels.ListenFocusReturnCmd);
      };
    }
  }
}
