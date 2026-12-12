using fast.cmds;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "帮助 单字母命令", Tips = @"
优先级最高 单字母锁定命令 单空格接参数
`[r] DB` //本地 DB 工具//
  └──── 单字母关键字 `r //key//`

input 示例:
**a** `&&` `arguments//(js)//` `and//(python)//` `+=`
**b** `break`
**c** `continue`
**d** ""xx""`.d` //➞// 'xx'
**e** `==`
**f** `false`
**g** //提取变量定义到代码块外//
**i** `if(xx){}`
**j** `${} //字符串拼接//`
**l** `log()`
**m** `arr.map() -> newArr`
**n** `null` `None`
**o** `||` `or//(python)//` `x = x || y//(js)//` 
**p** `[[xx]]//(fast)//`
**r** `return`
**s** `show()//(fast)//` `log()`
**t** `true`
**u** `undefined//(js)//` `unwrap//(rust)//` `unsafe//(rust)//`
**v** 1`.v` //➞// var xx=1
**w** `while(){}`
**y** xx`.y` //➞// 'xx'
**z** xx `.z aa` yy //➞// xx yy
                　  └─── aa
")]
  public class HelpAChar {
  }
}
