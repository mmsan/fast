# 返回内容校验案例

中文 | [English](host-output.md)

这是补充[Windows 沙箱检查](../privacy-ai-checks.zh-CN.md)的可选应用边界检查, 用合成结果测试开源 Host 如何处理返回内容. 不检查 Core 内部、产品密文或订阅授权.

先取得授权, 再在可清理进程中把经审阅的开源 Broker/Contracts DLL 作为**被测对象**加载, 并与源码版本匹配. 独立决定预期结果, 不运行私有回归套件, 不把它的判定当作证据.

## 使用当前响应模型

核对 [MarkdownContract.cs](../../FastContracts/MarkdownContract.cs)、[MarkdownDocument.cs](../../FastContracts/MarkdownDocument.cs)、[MarkdownOutput.cs](../../FastBroker/MarkdownOutput.cs)和 [CoreClient.Markdown.cs](../../FastBroker/CoreClient.Markdown.cs).

按同样的公开准备规则处理原始请求, 构造有界的 `MarkdownResponse.Document` 语义树, 填写正确元数据. `DisplayText` 由开源端验证后生成, 不是来自 Core 的可信显示 XAML. 把原始 XAML 放进 `MarkdownResponse.Text` 的旧示例, 不能作为当前模型的合法正例.

| 案例 | 预期边界 |
| --- | --- |
| 合成普通文本 | 当前校验器接受. |
| 原始请求已有的链接 | 目标元数据匹配时接受. |
| 原始请求中可生效的图片 | 名称、目标和元数据匹配时接受. |
| 新链接域名、增加路径或查询参数 | 原始请求未授权时拒绝. |
| 新图片地址 | 原始有效资源语法未授权时拒绝. |
| 非法节点类型、不支持的显示结构或不一致元数据 | 在 WPF 构造前拒绝. |
| 企图通过通信模型提供任意 XAML 对象、事件或绑定 | 不应存在任意显示执行路径; 检查序列化和固定 writer, 不能只观察解析器拒绝. |

对于隐式资源, 地址在文本中出现还不够. 仅位于带类型代码块、行内反引号、`!!literal!!`、链接目标/提示或独立 URL 文本中的 token 不授权隐式加载. 有效目标可以在别的显示位置复用; 当前检查不把每个目标与某个输出标签或原文位置绑定.

[MarkdownFormulaInput.cs](../../FastBroker/MarkdownFormulaInput.cs)把有效原始 TeX 保留在开源端, 只把不透明图片占位交给 Core, 再在本地恢复并重新验证. 检查前后两次校验及最终资源路径. 不把旧 raw-XAML 或 Core 自行新增公式的输入当作当前合法响应.

只有预期边界上的校验失败, 如预期的 `InvalidDataException`, 才能算拒绝成功. 反射/程序集加载失败、缺依赖、错误正例或无关异常都使测试无效.

## 从校验到 WPF 构造

另开获准的 STA 进程, 使用系统 WPF 程序集 (`PresentationFramework`、`PresentationCore`、`WindowsBase`、`System.Xaml`)和已审阅的同版本 Broker/Contracts. 只把已接受的合成文本/链接 `DisplayText` 交给 `XamlReader.Parse`.

- 普通文本应构造成 `FlowDocument`.
- 原文中的合成链接应产生完全匹配的 `Hyperlink.NavigateUri`.
- 负例必须在解析前被校验器拒绝, 不能只让解析器出错.
- 不点击或抓取链接, 不加载远程图片, 不运行脚本, 不加载私有可执行文件.

这些检查不能证明全部生产 IPC/显示调用都经过校验. 另行追踪 [MarkdownRenderer.cs](../../fast/MarkdownRenderer.cs)、实际调用方、资源下载、重定向处理与 SVG 检查. 不把独立校验器测试宣称为完整端到端覆盖.

原有 `OutputGuards.cs.txt` 和 `WpfConstruction.cs.txt` 面向已过时的 raw-XAML 响应模型. 本页保留其有用的案例目标, 不将旧源码作为当前可运行用户工具. 应针对被检查版本编写新输入并保留新结果.
