using System;
using System.Collections.Generic;

namespace fast.cmds
{
  /// <summary>
  /// 剪切板内容
  /// </summary>
  [Serializable]
  public class ClipbaordContent
  {
    public string type { get; set; } // 内容的内别 如:text,files
    public List<string> files { get; set; }
    public string id { get; set; } // 内容id
    public string text { get; set; } // 内容 内容太大,通过ID去找
    public string html { get; set; }
    public string imagePngBase64 { get; set; }
    public string imageName { get; set; }
    public string lastId { get; set; } // 继续执行上一次选中的命令
    public string fromWindow { get; set; } // 复制内容来自窗口 句柄
    public string fromWindowTitle { get; set; } // 复制内容来自窗口 标题
    public string fromWindowProcess { get; set; } // 复制内容来自窗口 进程
    public DateTime time { get; set; } // 复制时间
    public bool disable { get; set; } // 不可编辑
    public bool isFromLink { get; set; }
    public bool isSearch { get; set; }
    public bool isForCode { get; set; } // 代码补全
    public bool isForCodeOnly { get; set; } // 代码补全 不含 clipboardCmd
  }
}