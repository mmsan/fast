# 可选沙箱专项测试清单

中文 | [English](privacy-test-environments.md)

先按[实际运行进程检查指南](privacy-ai-checks.zh-CN.md)查询当前设置. 下列测试使用合成数据复刻部分 Windows 限制, 不注入、替换或测试正在运行的 `FastGoToCore.exe` 的私有内部行为.

本页提供方法、对照条件和可审阅的源码示例. 不包含 Core 实现、密文或订阅授权设计、私有测试执行器或历史通过报告. 示例本身也是待审阅的测试, 不能作为应用安全的证明.

## 主动测试前

先说明将使用的进程、测试文件、网络监听、临时 AppContainer profile、测试对象 ACL 授权及清理方式, 取得用户授权. 不修改生产 profile、ACL、安全策略、句柄或应用文件. 不自动提权或绕过策略.

每项、每轮使用新的合成标记和独立可清理目录. 验证普通对照及受限 worker 内一个无害的允许操作. 启动错误、缺依赖、接收端错误、输入无效和无关异常都表示测试无效, 不能算成功拦截.

在系统允许时, 可用 64 位 Windows PowerShell 5.1 / 系统 .NET Framework 编译经独立审阅的 P/Invoke 代码. 独立 worker 应为 Windows 子系统程序 (`WinExe`); `CreateNoWindow` 不会改变可执行文件的子系统. `0xC0000142` 等初始化错误表示测试无效.

保留原始结果、错误和清理记录. 进程退出码或输出的 `PASS` 本身不足以证明通过. 要声称可重复, 就用新标记再次测试.

## 测试项与参考源码

| 测试项 | 普通对照 | 受限尝试及证据 | 参考 |
| --- | --- | --- | --- |
| 文件访问 | 读取两个合成文件. | 零 capability AppContainer 可以读明确授权的文件, 不能读未授权文件. 允许文件读取成功证明测试代码已执行. | [WindowsAccess.cs.txt](privacy-cases/sources/WindowsAccess.cs.txt) |
| 本地 TCP | 连接测试自有的 IPv4 loopback 监听端, 接收端观察到连接. | 用受限令牌执行相同操作, 同时记录发送端状态与实际接收情况. | [WindowsAccess.cs.txt](privacy-cases/sources/WindowsAccess.cs.txt) |
| 本地 UDP | 受限尝试前后, 均收到内容完全匹配的新标记. | 在接收端观察数据是否送达, send 返回成功不代表送达. | [WindowsAccess.cs.txt](privacy-cases/sources/WindowsAccess.cs.txt) |
| 子进程 | 无害 helper 创建自己的合成标记. | 在禁止创建子进程时, 已就绪 worker 无法启动 helper; 保留错误和标记观察. | [WindowsAccess.cs.txt](privacy-cases/sources/WindowsAccess.cs.txt) |
| 窗口像素 | 测试自有窗口显示已知颜色, 普通读取前后均匹配. | 非可见窗口站/独立桌面上的零 capability AppContainer, 配合 Job UI `0x43`, 尝试 `GetDC`/`GetPixel`; 同时核对允许文件读取及 worker 实际窗口站/桌面. | [WindowPixel.cs.txt](privacy-cases/sources/WindowPixel.cs.txt) |
| 剪贴板 | 仅在新建测试窗口站的剪贴板中放入标记, 前后均能普通读取. | 同一测试窗口站上, AppContainer 加 Job UI `0x43` 阻止读取, 明确授权的文件仍可读取. | [Clipboard.cs.txt](privacy-cases/sources/Clipboard.cs.txt) |
| Job 生命周期 | 未开启 kill-on-close 时, 关闭测试 Job 最后一个句柄后, 已就绪 worker 仍存活. | 开启 kill-on-close 后, 另一个已就绪 worker 在最后句柄关闭后退出. | [JobLifetime.cs.txt](privacy-cases/sources/JobLifetime.cs.txt) |

这四个参考源码只使用系统 .NET/Win32. 不加载 Core、Broker 或 Contracts, 不给应用插桩, 不依赖私有测试仓库, 不实现产品加密或授权. 以文本形式供审阅, 不是必须运行的可执行文件, 也不是保证一条命令完成的审计工具.

### 文件、TCP、UDP 与子进程细节

使用全新的零 capability AppContainer, 只给测试对象授权. 不用真实个人文件. 独立选择的相同操作必须先在普通对照中成功.

参考程序用位表示操作成功: `1` 未授权文件读取、`2` 允许文件读取、`4` TCP 发送路径、`8` helper 启动、`16` UDP send 返回成功. 普通预期掩码是 `31`; 受限掩码可能是 `2` 或 `18`, 前提是未观察到 TCP 连接、UDP 数据报或子进程标记. 位 `16` **不表示送达**.

UDP 接收端绑定 `127.0.0.1`, 使用不同的 before/restricted/after 标记. 先检查普通数据内容完全匹配, 再等待受限尝试, 最后检查新的普通数据内容完全匹配. 明确观察窗口, 如两秒. 只有接收超时表示该窗口内未收到, 其他接收错误会使测试无效. 任何意外数据报都需要调查.

参考 TCP 检查观察 pending connection, 不验证完整负载交换. 若要声称负载级验证, 应独立添加接收端内容检查, 并重新验证对照. 部分 worker 异常被捕获后没有保留独立错误码, 因此仅凭位掩码无法判断精确拒绝原因.

这些案例只覆盖本地 IPv4, 不覆盖远程联网、DNS 或 IPv6. 其设置没有复刻全部生产 Job UI 限制. 用来清理的 Job 本身也不等于独立验证了 kill-on-close 行为.

### 窗口与剪贴板细节

窗口案例的普通对照需要解锁的交互会话. 使用系统 `System.Drawing` 与 `System.Windows.Forms`, 短暂显示一个不抢焦点的合成色块. 不用真实用户窗口或桌面截图替代.

窗口和剪贴板控制程序会创建/选取非交互测试窗口站与桌面. 仅有新的登录上下文还不够. 在线程拥有 UI 对象之前, 用新线程绑定桌面. 示例使用 `CreateWindowStation(NULL, ...)`, 不修改生产 `WinSta0` ACL. 示例中的 `CreateProcessWithLogonW` 使用 `LOGON_NETCREDENTIALS_ONLY` 和随机占位值, 不是用户密码; 它建立不验证该网络凭据的登录会话, 不创建账户, 也不代表不同身份的本地认证用户. 设备策略可能不允许. 不要为了运行示例索取或嵌入真实密码.

检查剪贴板时, 锁定返回的全局内存句柄, 只读取合成标记, 然后解锁; 不释放剪贴板拥有的内存. 不清空或覆盖用户真实剪贴板.

参考窗口退出位 `6` 表示允许文件读取成功、worker 非可见窗口站/桌面已确认, 且没有读到匹配的外部像素. 剪贴板普通位 `3`、受限位 `2` 表示允许文件仍可读取, 标记读取失败. 应根据源码独立核对这些含义, 不能只看最终数字.

窗口案例仅覆盖指定的像素访问路径, 不覆盖 `PrintWindow`、UI Automation、全部截图 API 或所有线程绑定. 剪贴板结果反映组合限制, 不单独归因于某一标志.

参考: [CreateWindowStation](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-createwindowstationw)、[剪贴板操作](https://learn.microsoft.com/en-us/windows/win32/dataxchg/clipboard-operations)、[CreateProcessWithLogonW](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-createprocesswithlogonw).

### Job 生命周期细节

只创建测试自有 worker 与 Job. 挂起启动 worker, 分配 Job, 恢复执行并等待新的就绪标记. 关闭唯一 Job 句柄前, 确认 worker 仍存活.

用相同观察窗口比较标志关闭/开启的情况. 参考程序采用两秒: 普通 worker 应仍存活, kill-on-close worker 应退出. 清理时明确终止并等待普通对照结束. 此项独立验证 Windows Job 生命周期, 不验证 AppContainer, 更不授权关闭应用正在使用的 Job.

## 参考源码的限制与清理

- 每个示例都会在可执行文件旁写入或替换 `last-run.txt`; WindowPixel 还会删除已有同名文件. 只在本次测试新建的自有目录编译/运行, 不在安装目录或有重要文件的目录运行. 每轮分开保存, 避免日志被覆盖.
- WindowsAccess、Clipboard、WindowPixel 会创建临时 profile、文件及测试 ACL 授权, 启动自有 worker 并尝试清理. 授权前审阅完整源码. 它们不创建用户账户, 不配置产品凭据.
- 部分清理返回值只记录或未检查, 部分异常缺少细节. 退出码为零仍可能清理不完整. 独立确认 profile 删除、所属 worker 停止、测试对象关闭及临时文件移除; 保留并报告清理失败. 不降低权限或删除不熟悉的资源来掩盖问题.
- JobLifetime 会终止自己的普通对照. 清理本身失败时, 后续清理步骤可能没有完成. 应检查失败, 不宣称全部通过.
- 这些源码快照不能代替在当前 Windows 版本、会话及策略下的验证. 无法安全执行或前提不具备时, 停止该项并报告**未确认**.

报告需区分**已观察到设置**、**在明确测试条件下拦截操作**及**未确认**, 并说明实际目标和覆盖范围. 本地日志、标识和路径应保留在本机. 本清单不能证明完整应用 IPC、最终用户操作、所有间接泄露路径或所有 Windows 绕过方式.
