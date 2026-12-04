using fast.cmds;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "帮助 .help 按键脚本 .自动按键", Tips = @"
### • 脚本
1. 按键
   'xx
   a // 点击 a 键
   press(a)|release(a) // 按下|释放
   downLeft|upLeft // 按下|释放 鼠标左键
   downRight|upRight // 按下|释 鼠标右键GetColor.cs
   scroll(-1|1) // 滚动鼠标 向下|向上
   '
2. 组合键
   'xx
   ctrl shift alt c d  // ctrl + shift + alt + C  最后的'd'将被忽略
   '
3. 输入文字
   'xx
   ""xxx"" // 在焦点处输入字符串: xxx
   '
4. 自定义语法
   'xx 
   sleep 200             // 等待200ms
   waitClose(查找)　　　　// 等待名为'查找'的窗口关闭
   waitShow(查找)  　　　 // 等待名为'查找'的窗口显示最前面(参数:可以是窗口名|类名, 支持正则表达式)

   moveto(100,100)       // 将鼠标移动到坐标处(绝对坐标)
   move(100,100)         // 将鼠标移动到坐标处(相对顶端窗口的坐标)
   clickLeft             // 点击鼠标左键
   clickRight            // 点击鼠标右键
   click(100,100)        // moveto + clickLeft

   copy(内容)       　　　// 将括号内的字符复制到剪切板
   copyFromRedis()       // 将括号内的字符复制到剪切板 key: ●clipboard (不在这里实现 在fast中实现)
   xxx (2)               // xxx 执行2次
   '

其他:
  优先级：4 > 3 > 2 > 1
  不区分大小写

辅助命令 
  `鼠标 坐标`
  `键盘 按键名`

### • 示例
'js
// language=HTML
await f.scriptSync(`
  copy(${str})
  ctrl v
  sleep 100
  shift left (${_.size(str)})
`)
'
`.script`快捷输入

//快捷.scs//
'scs
/// 卸载 npm - 全局1
"":: npm uninstall{1? -g} vue""
return
""npm uninstall{1? -g} ""
'

### • 特殊符号
`\uffff` 分隔指令
`\ufffe` 换行符 `\n` `copy('line1 **\ufffe** line2')`
`\ufffd` 分隔位置中的指令  `[[< line1 **\ufffd** line2 >]]`
")]

  public class HelpInputScript {
  }
}