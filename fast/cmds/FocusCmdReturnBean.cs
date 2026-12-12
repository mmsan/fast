using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace fast.cmds {
  /// <summary>
  /// 由jsServer返回的命令信息, 执行命令时通知js执行对应id的命令
  /// </summary>
  [Serializable]
  public class FocusCmdReturnBean {
    public string name { get; set; }
    public string id { get; set; }
    public string filePath { get; set; }
    /// <summary>
    /// 如: browser ➞ 浏览器命令
    /// </summary>
    public string type { get; set; }
    public string tip { get; set; }
    public bool? isDefault { get; set; } // 不用过滤就显示
  }
}
