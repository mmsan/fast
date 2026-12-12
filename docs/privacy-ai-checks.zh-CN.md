# 独立核实正在运行的 FastGoToCore.exe

中文 | [English](privacy-ai-checks.md)

本指南面向用户, 由 FastGoTo 主程序仓库维护. 可以先读[隐私与隔离说明](../PRIVACY.md), 或直接使用[可复制的 AI 核验请求](privacy-verification-request.zh-CN.md). 不需要访问 Core 源码、私有回归套件、插桩构建或历史测试报告.

通过 Windows 的实际查询确定当前进程启用了哪些保护. 程序源码和二进制文件都是被检查的对象, 不能靠自己的“通过”报告证明安全.

## 证据分类

- **已确认设置开启:** 从目标进程, 或已确认包含该进程的系统对象读取到设置.
- **对照测试中拦截:** 普通对照成功, 受限操作在明确条件下失败.
- **仅源码可见:** 已追踪对应版本的源码, 尚未在当前安装中证实.
- **未确认:** 查询失败、API 不支持或证据不足. 不等于开启, 也不等于未开启.
- **发现问题:** 说明实际观察到的问题及影响范围.

复刻的沙箱不是正在运行的程序, 结果必须分开汇报. [可选专项测试清单](privacy-test-environments.zh-CN.md)说明对照条件和限制, 不是项目测试执行器或通过报告.

## 工具与安全范围

优先使用 64 位 Windows PowerShell 5.1 和系统自带 .NET Framework. 先检查环境:

```powershell
$PSVersionTable.PSVersion
[Environment]::Is64BitProcess
$ExecutionContext.SessionState.LanguageMode
```

下文 API 方法以 64 位检查进程为前提; 编译声明时需要 `FullLanguage` 模式. 可通过 `Add-Type` 编译独立编写的 P/Invoke 声明, 无需 Visual Studio、Python 或 Windows SDK. 原生查询在不同 Windows 版本和受管理设备上可能不同.

默认只读. 不停止、注入或修改程序, 不读取真实私人内容, 不修改 ACL, 不关闭程序原有句柄. 主动测试、下载或构建前先取得授权, 说明范围、影响及清理方式, 并使用合成数据.

系统策略不允许编译或查询时, 如实报告, 不绕过策略, 不自动要求管理员权限. 区分检查工具自身的沙箱限制、Windows 拒绝访问、API 不支持与测试环境无效.

## 1. 确认实际进程

```powershell
Get-CimInstance Win32_Process -Filter "Name='FastGoToCore.exe'" |
    Select-Object ProcessId, ParentProcessId, ExecutablePath, CreationDate
```

列出所有匹配进程. 记录 PID、创建时间、完整路径, 结束时再次核对, 防止重启或 PID 重用. 如果路径不可用, 可尝试 `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` 与 `QueryFullProcessImageNameW`. 不猜安装路径, 不只相信程序自报的 PID. 没有匹配的运行进程时, 说明无法检查当前运行设置, 不自行启动或重启程序.

## 2. 核对发布身份; 重建是可选项

计算相关开源组件及实际运行 Core 可执行文件的 SHA-256. 下例由用户输入文件路径, 不预设安装位置:

```powershell
$FileToCheck = Read-Host '请输入要检查文件的完整路径'
Get-FileHash -LiteralPath $FileToCheck -Algorithm SHA256
```

与**可信渠道提供的同版本发布清单**比较, 同时核对构建配置、打包及签名状态. 没有可信清单就明确报告缺失. 两份本地文件相同, 只能说明文件一致, 不能证明来源、加载后内存完整性或行为安全.

从对应源码重建开源部分是进阶可选检查, 见[构建与文件比对](build-and-audit.md). 不要为了执行本指南而运行私有回归、发布或部署命令, 不替换安装文件. 源码审查应使用与安装程序对应的版本.

## 3. 查询令牌与进程设置

独立声明 Windows API, 根据返回长度分配缓冲区, 核对指针对齐, 保留实际返回值和错误码. 只关闭检查程序自己打开的句柄.

| 检查项 | API | 如何解释 |
| --- | --- | --- |
| AppContainer | `OpenProcessToken(TOKEN_QUERY)`、`GetTokenInformation(TokenIsAppContainer)` | 非零表示令牌属于 AppContainer. |
| 沙箱身份 | `GetTokenInformation(TokenAppContainerSid)`、`ConvertSidToStringSidW` | 记录实际 SID, 不用源码或命令行里的 profile 名称代替. |
| Capabilities | `GetTokenInformation(TokenCapabilities)` | 读取数量及 SID/属性条目. 空列表不代表已经测试所有文件或网络路径. |
| 完整性级别 | `GetTokenInformation(TokenIntegrityLevel)` | 记录 SID. `S-1-16-4096` 表示 Low; Low 本身不能证明隔离. |
| 子进程限制 | `GetProcessMitigationPolicy(ProcessChildProcessPolicy)` | 读取 4 字节策略, 区分禁止与仅审计; `0x1` 位表示禁止. |
| Job 成员关系 | `IsProcessInJob(target, NULL)` | 只能确认属于某个 Job, 不能证明其具体限制. |

令牌查询先取得所需缓冲区长度. `TokenCapabilities` 包含需对齐的 SID/属性条目, 不把 32 位布局用于 64 位检查进程. 查询实际进程策略, 不用按文件名设置的注册表默认值替代.

参考: [GetTokenInformation](https://learn.microsoft.com/en-us/windows/win32/api/securitybaseapi/nf-securitybaseapi-gettokeninformation)、[GetProcessMitigationPolicy](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-getprocessmitigationpolicy)、[子进程策略](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntddk/ns-ntddk-_process_mitigation_child_process_policy).

## 4. 读取实际 Job 的限制

`IsProcessInJob` 不返回 Job 句柄. 如果获准使用的只读检查工具能取得查询句柄, 先通过 `QueryInformationJobObject(JobObjectBasicProcessIdList)` 确认该 Job 包含实际目标 PID. PID 列表长度可变, 不得截断. 再读取 `JobObjectBasicUIRestrictions` 和 `JobObjectExtendedLimitInformation`.

| 标志 | 含义 |
| --- | --- |
| `JOB_OBJECT_UILIMIT_HANDLES`, `0x1` | 限制使用 Job 外的 USER 句柄, 受 Windows 例外规则约束. |
| `JOB_OBJECT_UILIMIT_READCLIPBOARD`, `0x2` | 限制读取剪贴板. |
| `JOB_OBJECT_UILIMIT_DESKTOP`, `0x40` | 限制创建和切换桌面. |
| `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`, `0x2000` | 最后一个 Job 句柄关闭时终止关联进程. |

对应版本的[启动代码](../FastBroker/CoreSandbox.cs)可说明预期标志. 不得把预期数值当成本次实际查询结果.

标准查询没有暴露 Job 时, 可考虑以下**可选且依赖系统版本的原生方法**:

1. 重新确认目标及持有其 Job 句柄的进程. 父进程只是候选, 不能直接当作证据. 仅在允许访问时以 `PROCESS_DUP_HANDLE` 打开持有者.
2. 调用 `NtQuerySystemInformation(SystemExtendedHandleInformation)`, 只筛选该持有者的条目.
3. 用 `DuplicateHandle` 取得本地 `JOB_OBJECT_QUERY` 句柄. 禁止使用 `DUPLICATE_CLOSE_SOURCE`.
4. 检查候选 Job, 只有其 PID 列表确实包含目标后才继续. 读取标志、保留原始结果、重复查询, 再核对进程身份.
5. 只关闭检查程序自己的副本. 不关闭应用的 Job, 不在实际应用上测试关闭清理效果.

原生结构不是稳定的公开契约. 按当前系统核对状态、返回长度、条目数、指针宽度和缓冲区边界. 历史 x64 布局中的 16 字节表头、40 字节条目或 144 字节扩展 Job 限制结构, 不能假定适用于所有系统. 任意扩大长度不能代替正确的固定结构大小, 并可能导致错误 24. `QueryInformationJobObject(NULL, ...)` 查询的是检查程序自身的 Job, 不是目标进程的 Job.

无法可靠确认权限或布局时, 报告**未确认**, 不降低目标保护来获得结果.

参考: [NtQuerySystemInformation 兼容性警告](https://learn.microsoft.com/en-us/windows/win32/api/winternl/nf-winternl-ntquerysysteminformation)、[QueryInformationJobObject](https://learn.microsoft.com/en-us/windows/win32/api/jobapi2/nf-jobapi2-queryinformationjobobject).

## 5. 检查目标持有的窗口站与桌面对象

桌面限制标志本身不能证明使用了非交互窗口站. 跨进程或安全边界调用 `GetThreadDesktop` 可能失败, 失败既不能证明隔离存在, 也不能证明隔离缺失.

可选原生检查沿用上一节的安全和版本要求:

1. 选取实际 `FastGoToCore.exe` 持有的句柄条目, 不使用检查程序或 Host 的对象代替.
2. 复制句柄, 不关闭原句柄. 用 `NtQueryObject(ObjectTypeInformation)` 读取类型; 仅对 `Desktop` 和 `WindowStation` 查询名称, 避免对任意文件或管道进行可能阻塞的名称查询.
3. 用 `GetUserObjectInformationW(UOI_NAME)` 读取名称, 用 `UOI_FLAGS` 读取标志. 对窗口站检查 `USEROBJECTFLAGS.dwFlags & WSF_VISIBLE` (`0x1`).
4. 同时保留失败和成功记录, 重复查询, 核对进程创建时间, 并按对象类型用适当 API 关闭本地副本.

观察到非可见窗口站和独立桌面, 只能证明持有这些对象, 不能证明所有线程的绑定、没有其他对象, 或所有截图路径均被阻止. 不单凭名称判断可见性.

参考: [NtQueryObject](https://learn.microsoft.com/en-us/windows/win32/api/winternl/nf-winternl-ntqueryobject)、[GetUserObjectInformationW](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getuserobjectinformationw)、[USEROBJECTFLAGS](https://learn.microsoft.com/en-us/windows/win32/api/winuser/ns-winuser-userobjectflags).

## 6. 检查开源端边界

Windows 设置不能证明启动流程与间接效果的全部安全性. 本次源码检查仅限沙箱启动及下列隐私边界, 使用对应版本源码; 不扩展到订阅授权、密文处理、加密设计或防回滚实现.

- [CoreSandbox.cs](../FastBroker/CoreSandbox.cs)、[CoreDeployment.cs](../FastBroker/CoreDeployment.cs)、[SecureAssets.cs](../FastBroker/SecureAssets.cs): 启动、允许访问的文件、继承句柄、完整性检查与失败路径. 确认失败时不会取消必要限制后启动 Core.
- 只检查这些隐私核验所需的非授权契约, 例如 [MarkdownContract.cs](../FastContracts/MarkdownContract.cs)、[MarkdownDocument.cs](../FastContracts/MarkdownDocument.cs), 以及下列沙箱/Markdown 调用方. 核实开源端决定具体操作和必要数据, 返回结果不能授予通用文件、命令、网络或凭据代理权限. 这不是要求审阅无关功能契约或授权实现文件.
- [CoreClient.Markdown.cs](../FastBroker/CoreClient.Markdown.cs)、[MarkdownOutput.cs](../FastBroker/MarkdownOutput.cs)、[MarkdownFormulaInput.cs](../FastBroker/MarkdownFormulaInput.cs)、[MarkdownRenderer.cs](../fast/MarkdownRenderer.cs): 有界语义结果、原文授权的资源与最终显示.

使用当前 Contracts 定义, 不沿用旧协议号或原始 XAML 测试输入. Core 的渲染结果使用 `MarkdownResponse.Document`, 开源端在验证后生成 `DisplayText`. 当前公式处理把原始 TeX 保留在开源端, 只让 Core 处理不透明图片占位, 然后在本地恢复公式并再次验证. 有效来源目标并不与某个输出标签或位置绑定. 另行追踪实际资源下载、重定向、SVG、点击和日志; 本地日志本身不等于已经向外泄露.

主动测试包括把已审阅的开源 DLL 作为被测对象, 详见[专项清单](privacy-test-environments.zh-CN.md). 不需要 Core 私有实现或内部测试工具.

## 7. 汇报结果

先给简短结论, 再列出: **保护项目 / 本次确认到什么 / 对用户意味着什么**. 分开呈现已确认 Windows 设置、对照测试、仅源码可见、未确认及问题.

例如: “Windows 已确认读取剪贴板的限制开启. 本次没有尝试从正在运行的进程中读取剪贴板.”

对象身份、API 返回值和错误码、对照与清理结果放在技术证据附录. 只列影响结论的缺项. 不宣称所有绕过均不可能, 不把查询失败判为通过或未通过, 不用历史观察代替用户当前安装结果. 本地路径、标识和日志应保留在本机, 除非用户选择分享脱敏报告.
