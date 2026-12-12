# host-init：主程序会话初始化

状态：2026-10-17 已完成本机配套激活与真实 Hexo 验收；尚未发布通用安装包。

`node-init` 建立跟随 Node 进程的监听器或状态，`host-init` 建立跟随已认证 Host 会话的资源。适用场景包括首次连接、Host 重启和 Node 晚于 Host 启动。Host 和本次 Node 初始化都就绪、脚本已启用且配置完整后，才调用 `main({signal})`。同一会话重复报告就绪，或消息订阅流短暂重连，都不会再次执行 `main`。

“同一会话”以当前认证凭据会话为准。消息流断开但认证未更换只恢复订阅；认证管道断开会撤销旧代次，恢复时发放的新凭据算新会话，即使 Host 进程未变。Host 启动 ID 用于区分主程序进程，不能替代执行授权。Node 重启是新进程，会建立一次新的初始化。

```js
// 放入应用的 host-init/example.js；首次使用存储或保存配置时由现有流程分配 ID。
export function main({signal}) {
  let disposed = false
  const unsubscribe = f.subscribeOnTopChanged(() => {
    if (signal.aborted || disposed) return
    // 在此处理本会话内明确需要的事件；不要阻塞初始化。
  })
  return {dispose() { disposed = true; unsubscribe() }}
}
```

必须返回带 `dispose()` 的控制器，或导出 `destroy`/`dispose`。清理应停止 watcher、定时器和订阅，并取消排队工作。框架会中止旧 signal、撤销旧内容、清理旧控制器，再建立同文件的新实例；迟到的旧 `main` 返回值会被清理，不能成为当前实例。脚本应主动响应取消；不响应取消且永不结束的 `main` 会阻塞本文件的替换，不阻塞其他文件。框架不能撤销脚本已经产生的外部效果，所以初始化应保持轻量、可清理，不应当作持久任务队列。

配置保存或源码热加载仅重建受影响脚本；禁用、删除停止该脚本。`host-init` 由静态功能发现驱动，支持 `.js`、`.cjs`、`.mjs`；静态扫描只读取元数据，不执行所有文件。打包分享、安装、配置发现和导入均沿用功能目录清单与脚本身份规则。

## 接入可搜索内容：Hexo

应用中安装 `host-init/hexo-content.js`，共享行为引用 `fastjs-runtime/utils/content-source-job.js` 和 `content-source-markdown.js`。配置 `hexoNote` 为文章目录（例如 `D:/ExampleBlog/source/_posts`）、`localBaseUrl` 为本地站点地址，`remoteBaseUrl` 可选作本地不可用时的回退。以上仅为示例，不是用户实际路径。

Hexo 使用 `startContentSourceJob()` 创建可取消任务，完整扫描后通过 `f.registerItems({sourceId, items})` 发布条目，随后用返回 receipt 的 `replace()` 更新。`onItemAction()` 处理 `open`、`edit`。这不是将文章正文复制进普通 Note，也不增加正文预览；主命令窗口查询标题、文件名和关键词，选中后按现有操作打开页面或用 F2 编辑源文件。

迁移保持脚本 `@id`、`hexoNote/localBaseUrl/remoteBaseUrl` 配置字段、图标和动作不变。先停止有关 watcher，再移动旧文件而非复制；通过完整唯一身份扫描和既有受保护身份移动事务将原配置绑定迁到新路径。不得直接改数据库、复制私有值到源码，或重做首次导入覆盖已有配置。旧 Hexo 回退收据仍保留原路径读取兼容。

## 验证边界

本机真实笔记、打开/F2、配置移动以及生产重连仍需协调激活后验收。隔离测试使用合成文章和配置，不读取个人数据库或博客；不会修改私有 Core 排序、加密/KDF 格式，或 Redis 并行工作。


## 本机激活状态（2026-10-17）

Host、配套 runtime 与私有 Hexo 路径移动已在本机完成，真实注册、代表笔记搜索/打开/F2、索引刷新及同 Node 的 Host 重启恢复验证通过。此前隔离候选段落属于历史记录，不表示本机仍未安装。仅抽验一个真实动作目标；其他个人流程与通用发行包仍有各自验收边界。官网由云端任务维护，本机激活不表示官网已发布；旧泛化桥接异常根因仍未查明。
