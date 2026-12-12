using fast.cmds;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "清理-缓存 .清空-缓存 ", Tip = @"清空 bin/data/xx/*")]
  public partial class ClearCache : ITool{
    /// <summary>
    /// 清空应用缓存文件
    /// </summary>
    public static void Clear() {
      foreach (var file in new DirectoryInfo(F.dataDir).GetFiles("*",
        SearchOption.AllDirectories)) {
        file.Delete();
      }
    }

    public void Main() {
      Clear();
      F.Restart();
    }
  }
}
