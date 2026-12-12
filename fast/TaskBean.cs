using System;
using System.Collections.Generic;

namespace fast {
  [Serializable]
  public class TaskBean {

    private string id;

    public string Id {
      get {
        if (string.IsNullOrEmpty(id)) {
          id = Guid.NewGuid().ToString("N");
          IsNewTask = true;
        }
        return id;
      }
      set { id = value; }
    }

    [NonSerialized]
    public bool IsNewTask;
    /// <summary>
    /// 频率
    /// </summary>
    public intervalEnum Interval { get; set; }



    /// <summary>
    /// 执行时间
    /// </summary>
    public DateTime Time { get; set; }


    public bool IsDone { get; set; }

    private CmdBean cmd;
    [NonSerialized]
    private bool commandKeysPrepared;

    public CmdBean Cmd {
      get {
        if (cmd == null) {
          cmd = new CmdBean() {
            IsNotChangeUI = true,
            hasSound = true,
          };
        }

        if (!commandKeysPrepared) {
          cmd.EnsureEmptyKeys();
          commandKeysPrepared = true;
        }
        if (cmd.ModelToken == 0 && !string.IsNullOrWhiteSpace(cmd.Name)) cmd.SealModel();
        return cmd;
      }
      set {
        cmd = value;
        commandKeysPrepared = false;
      }
    }



    public void Start() {
      TaskBeanHander.Start(this);
    }
  }

}
