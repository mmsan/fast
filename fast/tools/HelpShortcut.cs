using fast.cmds;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "帮助 .help 快捷输入 .自动按键", Tips = @"
1. 命令名: /// xxx
2. 命令语句: 命令名之间的内容
   命令脚本参照: [帮助 按键脚本](@帮助 按键脚本)
3. 输入多行字符串
   'xx
   `
   if (isOK){
     return true;
   }
   `
   '
4. <> ➞ 自动光标位置
   xshell|cmd: Arguments 以空格结尾 ➞ 自动文件名补全
5. 共用方法体 (别名)
   /// name1
   /// name2
   ...
6. 与其他程序相同
   = idea64
7. 添加快捷命令 命令名`创建 快捷`


示例.scs
  'xx
  /// 命令1
  alt f                                             
  o
  /// 命令2
  ctrl o
  ""d:\123.txt\""
  sleep 100
  `
  if (isOK){
      return true;
  }
  `
  '
")]
  public class HelpShortcut {
  }
}