using fast.cmds;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "帮助 .help input cmd", Tips = @"
### • **调用 cmd** //命令窗口输入//
//文件目录: fast/cmd//
命令结构: [关键字.参数 ]
　　　　   　　　│　　│
　　　　   　　　│　　└────── 尾部空格 切换额外版本(空格多 ➞ 复杂)
　　　　   　　　└ㅡㅡ─────── 点分隔 或 双空格
如: `idea.fast` ➞ 用 idea 打开 fast 项目
`ctrl` 执行

### • **调用 input** //任意可输入窗口//
//文件目录: fast/input//
命令结构: [参数. 关键字  查询参数 ]  //如: xxx.if  ➞ if(xxx){...}//
　　　　   　　││　　　│ 　　　　│
　　　　   　　││　　　│ 　　　　└──────── 尾部空格 切换额外版本(空格多 ➞ 复杂)
　　　　   　　││　　　│ 　　　　          //如: a//`//.if//` //➞ if(a)//
　　　　   　　││　　　│ 　　　　      　      //a//`//.if //` //➞ if(!a)//
　　　　   　　││　　　│ 　　　　      　      //a//`//.if  //` //➞ if(a){...}else{...}//
　　　　   　　││　　　│ 　　　　 
　　　　   　　││　　　└─ㅡㅡㅡㅡ───────── 双空格 (关键字为单字符时, 只需一个空格)
　　　　   　　│└ㅡㅡㅡ──ㅡㅡㅡㅡ───────── 有空格 扩大匹配范围 ➞ 运算式
　　　　   　　│ 　　　  　　　　            //a+b//`//.int//`// ➞ a+int(b)//
　　　　   　　│ 　　　  　　　　            //a+b//`//. int//`// ➞ int(a+b)//
　　　　   　　│ 　　　  　　　　 
　　　　   　　└─ㅡㅡㅡ──ㅡㅡㅡㅡ───────── `.`   命令分隔符, 默认为点, 如下情况可省略(会自动补点):
　　　　   　　  　　　  　　　　      　         //1. 非连续输入, 如: 鼠标点击后输入 使用方向键后输入//
　　　　   　　  　　　  　　　　      　         //2. 大部分标点后可省略, 如: }e ➞ }.e//
　　　　   　　  　　　  　　　　          `..`  移到行尾执行 `.`
　　　　   　　  　　　  　　　　          `,`   辅助输入 
                                               ///
                                               如: arr`,i` ➞ arr[i]
                                               　  has`,f ` ➞ let has = false
                                               　  ls`,,1 2 3 ` ➞ ls = [1, 2, 3]
                                               　  (xx`,str`) ➞ (xx, 'str')
                                               　  ls = [`,,abc`]  ➞ ls = ['a', 'b', 'c']
                                               ///
　　　　   　　  　　　  　　　　          `;`   快捷跳转|选择|替换
　　　　   　　  　　　  　　　　                ///
　　　　   　　  　　　  　　　　                如: `;if` ➞ 选中 if 的条件部分
　　　　   　　  　　　  　　　　                　  xx(a, 'b')`; c` ➞ xx(a, 'c')
　　　　   　　  　　　  　　　　                　              └──── 空格 替换
　　　　   　　  　　　  　　　　                　  xx(a, 1)`; b` ➞ xx(a, b)
　　　　   　　  　　　  　　　　                ///

如: `100.str` ➞ 输入100个字符
`shift+space`  执行代码输入
`tab`          跳到下一个输入位置 

### • **属性** 以`//`注释并置顶
@noArg     命令只匹配没有参数的情况
!!>>!!         进程匹配 支持正则
!!>>>|!>>>!!   标题匹配 支持正则 //!:排除//
@cron      定时执行 crontab (仅 jsCmd)
            //如: @cron 0 1 * * * (每天 01:00)//
            //格式 [* * * * * 2017]// 
            // 　　           └──── 年份可省略//
@cmd       生成一个 jsCmd 副本 (仅 input)
@notCmd    与上面相反  (仅 input)
<<|!<<     参数优先匹配 支持正则 (仅 input) //!:排除//
            //匹配提升优先级, 不匹配不影响优先级//
<<<|!<<<   参数严格匹配 支持正则 (仅 input) //!:排除//
            //匹配提升优先级, 不匹配降低优先级//
@canArgOld 命令无参数时使用上一次参数
            //ls.ad ➞ ls.add()//
            //ad ➞ ls.add()//
'js
/// 命令名
// >> cmd          ╮
// @cron 0 1 * * * ├─ 命令属性
// @noArg          ╯
// xx ➞ 非属性注释 ➞ 命令提示
  
function main ({argStr, child}) {
  switch (child) {
    case '子命令1':
    case '子命令2':
      // >>> .*\.js\b     ╮
      // @cmd             ├─ 子命令属性 (子命令1和子命令2共用属性)
      // << Regexp        ╯
      // a.b ➞ c   [input 专属输入提示]
      // xx ➞ 非属性注释 ➞ 命令提示
      ...
      break
  }
}
'
'
条件: js 文件 须格式化
input 专属输入提示: //输入后命令窗口查看// 
|//!!//!!// //a//**.**//b// **➞** //c// │ a`.b` ➞ c │ 自动套用胶囊标签
|//!!//!!// //a//**[.**//b// **] ➞** //c// | a`.b ` ➞ c | 空格结尾加中括号
'


### • **参数 cmd**
idea.fast         
│  │││  │
│  ││└──┴──── f.argStr=`fast`
│  │└──────── 参数分隔符 `.`或`两个空格`
└──┴───────── f.search=`idea` **命令**


### • **参数 input**
a + b`.len`+ c
│   │  │ │ │ │
│   │  │ │ └─┴─── f.argStrEnd=`+ c`
│   │  └─┴─────── f.search=`len` **命令**
└───┴──────────── f.argStr=`a + b`

f.argStr 分解:
'
f.lastExpression=`b`
f.surplusNoLastExpression=`a + `
'

a + b`. len`
       └──── 空格 ➞ f.lastExpression=`a + b`


a b`.switch`
 └─────────── f.args=[`a`, `b`] //空格或逗号分隔//


### • **cmd 与命令窗口交互**
**onInput**({argStr, child, cmdStr}){} 有输入时触发该事件 //参数与main()一致//
**onSelected**({argStr, child, cmdStr}){} 选中命令时触发该事件 //参数与main()一致//
**f.tip**('xx') 命令输入提示 //f.tip('example') 如果之前输入了 ex 按//`//tab//`//可补全//
**f.msg**('xxx', isError=true) 显示消息
")]
  public class HelpInput { 

  }
}
