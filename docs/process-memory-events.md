# 进程内存过高事件

Host 在现有的约 10 秒维护流程中主动观测进程, 通过 `PublishRequest.of("processMemoryHigh", ...)` 发布事件. 不需要 Node 调用 `emit` 注册监控, 也不新增订阅接口. 沿用原维护流程的空闲暂停行为.

同名进程按不区分大小写汇总 `PrivateMemorySize64`. 达到物理内存的 37.5% 时发布事件, 同一进程名最多每 60 秒一次, 每轮最多 16 个事件. 无法读取的受保护或已退出进程会被跳过. 私有内存包含可分页的提交内存, 百分比可能超过 100%, 不等同于当前物理驻留内存占比.

主程序不再按固定 Chrome 窗口类名关闭窗口, 也不再按固定 Chrome 路径重启程序.

## Node 处理入口

现有 request 分发器将 `processMemoryHigh` 路由到私有应用 `request/process-memory-high.js` 的 `main({id, data, context})`. 处理策略由私有库维护, 公有运行库不提供同名处理器. 当前私有处理器默认只提醒, 返回 `true` 后由现有分发器回复请求. 处理器可以按 `data.processName` 定制处理行为; 不要将 `context` 的前台窗口误当成事件目标. 避免在两个库中创建同名处理器来假定覆盖关系; 应修改实际使用的功能文件或按既有身份迁移流程移动它.

`data` 包含:

| 字段 | 含义 |
| --- | --- |
| `processName` | 进程名, 不含 `.exe`; 同名进程合并 |
| `privateBytes` | 此次成功读取的同名进程私有内存总字节数 |
| `totalPhysicalBytes` | 本 Host 查询并缓存的物理内存字节数 |
| `memoryPercent` | `privateBytes / totalPhysicalBytes * 100` |
| `thresholdPercent` | Host 事件门槛, 当前为 `37.5` |
| `processCount` | 此次成功读取的同名进程数量 |
| `observedAtUtc` | 观测时间, UTC ISO 8601 字符串 |

Host 门槛决定是否发出事件. request 可提高特定进程的处理门槛, 或忽略某些进程; 低于 Host 门槛不会收到事件. 关闭或重启前应重新确认当前目标, 不要用过时事件关闭复用的 PID/HWND. 默认处理器不执行这些效果.

该事件复用现有认证消息链路、脚本启用状态和 request 执行检查; 不修改 Core 边界. 本次源码及构建检查不代表运行中的 Host/Node 已完成配套部署.
