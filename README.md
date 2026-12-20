# FastGoTo

[中文](README.md) | [English](README.en.md)

[FastGoTo 官网](https://fastgoto.com) · [安装与快速上手](https://github.com/mmsan/fastjs/blob/main/docs/foundation/setup.md)

这里是 FastGoTo 的 Windows 主程序与安装器源码，不含 Fast Core 源码。FastGoTo 支持快速找文件、打开应用、使用自定义快捷键执行命令，以及用脚本自动完成桌面操作。它还支持文本处理、截图、OCR、图像匹配和 Markdown 显示。

**开始使用和编写自己的命令，请前往 [fastjs](https://github.com/mmsan/fastjs)。** 本仓库介绍 Windows 主程序的源码范围、隐私边界和审查方法。

**源码版本：[V1.0.0](https://github.com/mmsan/fast/tree/V1.0.0)**。复核正式安装包时，请按该标签和构建说明核对文件哈希。

## 这里公开什么？

本仓库负责 Windows 主程序、辅助程序、主程序与 Core 之间的通信和共享接口，以及安装器与独立工具。文件、剪贴板、屏幕、网络和实际系统操作由主程序处理，方便检查这些能力怎样使用、哪些数据会被交给其他部分。

闭源 Core 负责部分业务计算和界面决策，在受 Windows 限制的独立进程中运行。主程序发起具体操作，提供该操作所需的数据，检查返回结果并执行获准的效果。Core 源码和原生加密实现不在本仓库中；Node.js 和 Python 在各自仓库维护。

**本仓库公开的是 Windows 主程序等组件的源码，不含 Fast Core 的源码。** 构建和哈希核对见下文。组件职责及尚未完成的迁移见[主程序与 Core 边界](docs/closed-default-migration.md)。

## 隐私和公开审查

公开源码让隐私相关行为可以被检查，本身不等于安全保证。闭源进程的隔离和主程序对返回结果的检查也需要一起审查。

- [隐私与隔离说明](PRIVACY.md) / [English](PRIVACY.en.md)：哪些部分接触数据、Core 受到哪些限制，以及如何自行或借助可信工具、AI 检查。
- [用户独立验证](docs/privacy-verification-request.zh-CN.md)：可复制的 AI 请求、实际 Core 进程检查、合成沙箱对照案例与参考源码，不需要私有测试工程。
- [构建与文件比对](docs/build-and-audit.md)：从对应源码构建本仓库中的组件，核对程序文件，并了解现有验证的限制。
- [Core 部署要求](docs/core-deployment.md)：完整产品的隔离和运行要求。

源码可以单独编译本仓库中的组件，但完整运行还需要兼容的 Core 二进制包、运行资源和配置。发布文件哈希一致与源码构建一致是两种检查；当前记录不能证明任意发布版本都与源码对应。

## 开发资料

- [在线安装与更新](docs/online-installation.md)：安装器、签名发布流程及尚未完成的分发验证。
- [登录与订阅使用说明](docs/license-authorization.md)：用户可执行的操作、状态提示和注意事项。
- [脚本包候选方案](docs/script-packages.md)：`.fast` 导出和静态预览；安装及覆盖尚未实现或启用。
- [独立工具](fast-tools/README.md)：显式执行的回收站清理工具。
