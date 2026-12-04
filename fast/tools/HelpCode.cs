using fast.cmds;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "帮助 .help 代码块", Tips = @"
### • 示例
'js
// language=text
await f.inputSync(f.surplusNoLastExpression + `
  xx
`)
'
`.input`快捷调用
### • 位置
1. [[xx]]  输入位置 (tab 跳转)
           [[1]]  最先跳转
           [[end]]  最后跳转
           [[xx 1]] [[xx 2]]  
                └────────┴──── 标识跳转顺序
           [_[xx]]
            └─── 转义(非输入位置), 自动替换为 [[xx]]

2. [[xx(123)]]
       └───┴─── 默认值 tab ➞ 123

3. [[(123)]]
     └───┴─── 跳转后 替换为 123 并选中

4. [[<enter>]]
     └─────┴─── 跳转后 执行输入脚本(回车)
                限制: <> 须放在位置尾部

### • 特殊标识
f.keepSpace //保留之前或之后的空格//
f.emptyRemove|__emptyRemove__ //当前行空空白时, 删除当前行//
__indent__ //代码初始缩进//
")]
  public class HelpCode {
  }
}