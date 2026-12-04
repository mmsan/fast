using fast.cmds;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "帮助 .help 环境配置", Tips = $@"
输入法:
　搜索框每次打开会自动请求英文输入模式, 通常可直接使用已有中文输入法
　若中文输入法不支持系统模式切换, 无法自动切换到英文, 请额外安装英语(美国)键盘
　保留中文输入法, 在 Fast 设置中启用 Ctrl+Space, 使用 Ctrl+Space 切换中英文输入

IDEA:
 {IconFont.checkboxChecked} Don't select the copied line after invoking the Copy action with no selection
    勾选此项: 未选中时复制, 不选中当前行

编辑器插件:
　安装对应的桥接插件, 让 Fast 与编辑器配合使用:
　IDEA / JetBrains: Fast Idea Bridge
　　Settings → Plugins → Marketplace, 搜索 Fast Idea Bridge 并安装, 按提示重启
　Visual Studio: Fast Visual Studio Bridge
　　扩展 → 管理扩展, 搜索 Fast Visual Studio Bridge 并安装, 按提示关闭并重新打开
　VS Code: fast-bridge
　　扩展, 搜索 fast-bridge 并安装, 按提示重新加载窗口
　使用插件默认连接配置, 并保持 Fast 运行
")]
  public class HelpNeed {
  }
}
