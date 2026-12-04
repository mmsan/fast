using fast.cmds;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "帮助 .help 命令名 .命名", Tips = @"
命令名特殊标识:

  //•// **!!*!!**xx ➞ 必须匹配关键字
  //•// xx **-** yy ➞ 之后为参数(yy)
  //•// xx**-**yy ➞ 可连可拆: xx yy | xxyy
  //•// **(**xx**|**yy**)**zz ➞ 或组合: xxzz | yyzz
  //•// **↑** ➞ 出现一个优先级 +1
  //•// **↓** ➞ 出现一个优先级 -1
  //•// 2个空格 参数分组 ➞ 分组在命令名中换行显示
  //•// **.**xx **.**yy 点后为别名 只用于过滤 命令名中不显示
  //•// scs //快捷输入//: 
      <> //参数||光标位置//
      {<>|1} //默认值: 1//
  //•// /d  /d2 ➞ 数值通配 (执行语句中包含以下标识会自动添加)
      js: f.d  f.d2  f.dStr  f.d2Str
          f.ds2 ➞ 在编号为2的关键字后输入的数值
      scs: {d} {d2} 
           {d|1} ➞ 默认值: 1
  //•// xx**1** yy**2** ➞ 是否匹配对应关键字:
      js: f.has1  f.has2
          匹配优先级: 未编号关键字 > xxx1 > xxx2 > //...//
          //如: for forRight1//
              //.for ➞ f.has1=''//
              //.forr ➞ f.has1='forRight'//
      
              //log. long1// 
                 //└── 跳过优先级 .lo ➞ f.has1='long'//
      
      scs: {1?xxx}{2?yyy} //可选输入//
           {1&&(!2||!3)?xx} //组合//
           {?xx} //有参数//
           {!?xx} //没有参数//
           {!xxx} //else//
")]
  public class HelpCmd {
  }
}