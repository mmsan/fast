using fast.cmds;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "帮助 .help 创建热键 .快捷键", Tips = @"
### • 示例
• ctrl+x.scs
  '
  !!///!! Code //进程名// 
  //...//
  '
  '
  命令格式: 参照`帮助 快捷输入`
  `> publishRequest` ➞ 由广播处理
  '
• ctrl+x.js
  'js
  async function main({context, child}) {
    let {title} = context
    switch (child) {
      case 'process':
        ...
        break
    }
  }
  '

• demo.js
  'js
  async function main({context, child}) {
    let {title} = context
    switch (child) {
      case 'ctrl+x':
        // >> process|p2
        ...
        break
    }
  }
  '
• 优先级: //hotkey.//js > //hotkey.//scs
• 特殊热键名:
  `mouse-right`鼠标右键
   
")]
  public class HelpHotkey {
  }
}