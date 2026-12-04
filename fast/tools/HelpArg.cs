using fast.cmds;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "参数", Tips = @"
### • **cmd | input**
child //子命令名//
this //其任意属性默认空字符串//
this.arr //默认空数组//
f.argStr //命令参数//
f.search //命令字符串//
f.has1 //是否匹配编号为1的关键字 范围0~29// 
f.lastExpression //最后一个表达式//
f.surplusNoLastExpression //除去最后一个表达式剩余//
f.funName //子命令第一个英语单词//
f.args //参数表达式数组//
f.surplusNoArgs //除去表达式数组剩余//
f.argStrEnd //命令之后的字符串//
f.searchArgStr //命令查询参数//
f.searchArgs //命令查询参数//
f.dStr //命令中的数值//
f.d2Str //命令中的第二个数值//

 ### • **clipboard**
text //当前选中文本//
textTrimEnd
isForCode //是否代码补全//
lines //text的行数组//

")]
  public class HelpArg { 
  }
}
