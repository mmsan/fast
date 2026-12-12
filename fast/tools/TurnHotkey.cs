using fast.cmds;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "(开启|关闭)热键", Tips = @"切换热键状态 [//F9//](快捷键)")]
  public partial class TurnHotkey : ITool{
    public void Main() {
      MainWindow.isOffHotkey = !MainWindow.isOffHotkey;
    }
  }
} 