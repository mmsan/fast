using fast.cmds;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "帮助 .help 快捷键", Tips = @"
`Ctrl`          显示命令窗口 | 执行选中的命令
`双击 Ctrl`　　　执行上一次命令
`Enter`         执行输入命令(非选中) | 无输入关闭窗口
`Ctrl + Enter`  快速网页搜索

| `F2`   编辑命令!!|!!定位命令 │ 键盘映射:              |
| `F3`   播放声音(单词发音)    | `F24`  `CapsLock`     | 自动处理选中(文本/文件)
| `F4`   定时执行命令(临时)    | `F21`  `RightAlt`     | 开发工具资源窗口
| `F5`   刷新缓存 重载命令     | `F22`  `RightCtrl`    | `Ctrl+W`
| `F11`  显示更多(放大窗口)    | `F20`  `Apps` (菜单键) | 提取变量
| `F12`  程序状态             | `F19`  `RightWin`     | 提取方法

`F24`       根据选中的文本或文件执行匹配命令 | 执行选中命令
`Shift`     1. 浏览器中查询 按钮 | 链接
            2. 临时开启**禅模式**(5秒无操作自动关闭)
            3. 执行选中命令
            4. 默认关闭, 需在配置中开启(可能会和输入法冲突)
      
            
按住 `Ctrl` 点击消息(有位置) ➞ 跳转到消息出处

`Ctrl + F24`             快速搜索 | 打开链接 | 定位路径
`Alt + F24`              应用窗口切换
`Ctrl + 3~6`             依次跳转到响应代码 3为最近一次
`Ctrl + Shift + Delete`  删除 
`Shift + F24`            开启**禅模式**
`Ctrl + F23(RightAlt)`   重启程序
=
=

| ! !      　　　　           |//╭// ` Y  ` | ! !        ` I  `         | `   P     `| 　 
| `[**F**](按住持续300ms+)` + |//╰// ` H  ` | ! ! ` J  ` ` K  ` `  L  ` | `   ;     `|
| ! !//以上组合件等价于 ➞ //  |//╭// `Home` | ! !        ` Up `         | `Page Up  `|
| ! !      　　　　           |//╰// `End ` | ! ! `Left` `Down` `Right` | `Page Down`|


| ! !      　　　　            | ! !     `E`     |    | 
| `[**J**](按住持续300ms+)` +  | ! ! `S` `D` `F` | ➞ | 组合键**禅模式**

### • **禅模式**
       `E`
   `S` `D` `F`
    │   └──── `S` `F` 向左|右 选中单词
    └──────── `E` `D` 向上|下 选中行(叠加)
                      当选中以下内容, 优先执行以下操作
                       1. 数值 增减 //长按步进*10//
                       2. 常用枚举 切换
                          ///
                          `一` `二` `三` ... `十二`
                          `周一` `周二` ... `周日`
                          `one` `two` ... `twelve`
                          `Jan` `Feb` ... `Dec`
                          `Mon` `Tue` ... `Sun`
                          ///
")]                                               
  public class HelpFastKeys {
  
  }
}          





