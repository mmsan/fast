using fast.cmds;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "帮助 .help copy命令 代码块整理", Tips = @"
### • 调用
//文件目录: fast/copy//
命令结构: [xxx**jie**(yyy)] ➞ 去除方法 ➞ yyy
  　　　　    │ │
  　　　　    └─┴────── 命令关键字: **jie**
  　　　　                　`Ctrl+C` 执行之前5秒内有(字母|数值 含.-|空格|back)输入 ➞ 作为命令过滤关键字
  　　　　                　有其他按键或鼠标左键输入, 取消之前关键字
  　　　　                　关键字输入间隔超过5秒, 取消之前关键字
`Ctrl+C` 执行:
　 `Ctrl+W` 获取的代码块 ➞ 命令参数 ➞ 匹配命令
　 逐渐扩大块, 重复上一步, 直到匹配命令有: 输入响应 | 返回 true
   匹配命令返回 false ➞ 该命令响应不了该代码块 ➞ 换下一个匹配的命令
### • 实现
命令实现类似 In 命令
")]
  public class HelpCopy {
  }
}