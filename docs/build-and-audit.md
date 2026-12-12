# 构建与文件比对

[中文](build-and-audit.md) | [English](build-and-audit.en.md)

本页说明如何从对应源码重建主程序, 并核对发布目录或实际安装目录中的文件是否与该次构建一致. 开始使用 FastGoTo 或编写命令, 请前往 [fastjs](https://github.com/mmsan/fastjs). 组件职责见[开源端与 Core 边界](closed-default-migration.md); 构建成功不代表整个仓库已完成公开审查.

## 复核 FastGoTo 1.0.0

检出 `V1.0.0` 后，在仓库根目录使用 Release x64 构建。以下公开输入与 1.0.0 签名安装包的构建一致。使用 MSBuild `18.9.1+a81b43525` 和固定依赖独立重建时，下面四个 SHA-256 均与签名安装包中的文件匹配。请将比较目录换成所核对的同版安装目录。

本次发布的 `manifest.json` 的 SHA-256 为 `7f9a161d20425b8a5c8727634e9192b36a88daecfa45eb12a8177f7d7b6c8eb6`。可用它区分同为 1.0.0 的不同发布批次。

~~~powershell
$publicKey = (Resolve-Path .\docs\rebuild-v1.0.0\installer-public-key.xml).Path
$installerSources = (Resolve-Path .\docs\rebuild-v1.0.0\installer-sources.json).Path
$previousInstallerScope = $env:FastInstallerScope
try {
    $env:FastInstallerScope = 'IndexedWithAdministrator'
    .\build.ps1 -Configuration Release -Restore -Rebuild -InstallerPublicKeyPath $publicKey -InstallerSourceConfigurationPath $installerSources
} finally {
    $env:FastInstallerScope = $previousInstallerScope
}
.\compare-open.ps1 -Configuration Release -Directory 'C:\path\to\matching-product'
~~~

| 文件 | SHA-256 |
| --- | --- |
| FastGoTo.exe | cbb838b539a614287df49025e487d0f437c118ceb753e8b38e1f90a2c464f566 |
| fastHelper.exe | a86fe069779966ce1878f1567139aa5db8543a54ef241fc9a8e9327312857780 |
| FastBroker.dll | aa7ebbb10d148e7213fc13c13b7dfa6c1f156ef18b5f31509d336fb7d2b0d9d3 |
| FastContracts.dll | bf4ba5cd9494109dea7dafd0cd8262d72f56291583cb83bad8dbd606047bb707 |


## 编译开源部分

需要 Windows、Visual Studio/MSBuild 的 WPF 工具和 .NET Framework 4.8 targeting pack. 工具链记录见 [build-toolchain.json](../build-toolchain.json); 包版本固定在各项目的 `packages.config`, NuGet 包哈希记录见 [nuget-packages.sha256.json](../nuget-packages.sha256.json).

在仓库根目录执行:

```powershell
.\build.ps1 -Configuration Debug -Restore
```

依赖已经还原到 `packages/` 时可以省略 `-Restore`. [build.ps1](../build.ps1) 编译 [fast-open.sln](../fast-open.sln), 成功后生成开源程序集的哈希清单. 此命令不自动运行回归套件, 兼容参数 `-SkipTests` 不改变这一点. 编译结果、测试结果和运行验收应分别记录; 本指南不要求使用内部测试工程或发布工具.

开源解决方案包含主程序、FastHelper、FastBroker、FastContracts、FastInstaller 和 fast-tools. 四个开源主程序程序集的编译不需要私有源码、Core 包或原生私有二进制. 主程序 Debug x64 输出位于 `fast/bin/x64/Debug`; 独立工具见 [fast-tools](../fast-tools/README.md). `fast.sln` 是本地跨仓库聚合方案, 不用于证明独立开源构建.

完整运行还需要兼容的 Core 二进制包、运行资源和配置. `dependencies/core/` 中的运行输入不属于开源编译输入. 源码构建不是完整产品安装包; 运行隔离要求见 [Core 部署要求](core-deployment.md).

FastInstaller 输出位于 `FastInstaller/bin/x64/Debug/FastGoToSetup.exe`, 主程序构建也会复制更新器. 生成可执行文件不代表已安装、已发布或已通过真实 Windows 运行验收. 本指南不执行这些操作, 也不替换现有安装文件.

## 重建和比较文件

```powershell
.\build.ps1 -Configuration Debug -Rebuild
.\hash-open.ps1 -Configuration Debug
.\compare-open.ps1 -Configuration Debug -Directory 'C:\path\to\matching-product'
```

将示例路径替换为需要比对的同版本、同配置程序目录. `compare-open.ps1` 读取两边文件的哈希, 不覆盖目标文件.

构建会生成哈希清单; 单独运行 [hash-open.ps1](../hash-open.ps1) 可重新记录现有输出. Debug 清单为 `artifacts/open-Debug-sha256.json`. 它记录本地构建结果, 不自动成为可信发布清单.

比对范围是 `FastGoTo.exe`、`fastHelper.exe`、`FastBroker.dll` 和 `FastContracts.dll`. 必须使用相同源码版本、构建配置、依赖、编译器和非秘密构建输入, 并确认打包保留原始开源构建输出. 如果该版本使用了 `InstallerPublicKeyPath` 或 `InstallerSourceConfigurationPath` 等公开构建配置覆盖项, 重建时也应取得并使用匹配输入; 不需要发布私钥. 默认值和参数见 [Directory.Build.props](../Directory.Build.props) 与 `build.ps1`. 配置差异引起的不匹配也需要解释, 不能直接当作篡改. 不拿 Debug 与 Release 互相比较并据此下安全结论.

固定程序集版本、确定性编译、源路径映射和 `.gitattributes` 的字节保留规则共同支持重现构建. `fast-tools` 固定 Shell32 interop 依赖以避免 TlbImp 的随机 MVID, 但不在这四个文件的清单中.

当前程序不做代码签名. 这里直接比较未做代码签名的原始文件, 脚本没有剥离签名、忽略字段或归一化 PE 文件的步骤. 打包应保留开源程序集的原始字节, 不混淆或任意改写它们. 发布清单的签名是另一件事, 不表示主程序文件经过代码签名, 也不替代源码构建比对. Core 及第三方运行文件具有独立来源, 不在这四个文件的源码构建比对范围内.

本页不是当前源码、任意发布版本或第二台机器已实现字节重现的证明. 修改源码、资源、工具链或依赖后需要重新比较, 并报告不匹配及尚未验证的范围.

## 对应到发布文件和正在运行的主程序

1. 从可信发布信息取得该版本的源码提交、Debug/Release 配置和工具链/依赖记录. 本仓库工具链记录不能自动代表所有历史或未来发布版本; 信息缺失时应明确报告, 不猜测对应关系.
2. 构建对应提交, 将 `compare-open.ps1` 的 `-Configuration` 设为一致配置, `-Directory` 设为待验证发布包解包目录或实际安装目录. 比较不同配置或其他安装副本不能回答当前版本是否匹配.
3. 若要对应到正在运行的主程序, 先在任务管理器的详细信息或 Process Explorer 中确认目标 PID 和完整映像路径, 再对该路径所在目录执行比对. 存在多个实例时逐一记录, 不只凭进程名选择目标. 不为此停止或替换正在使用的程序.
4. 四项均为 `Match = True` 且脚本成功退出, 表明这四个磁盘文件的 SHA-256 与该次源码构建输出一致. 保留源码提交、工具链、构建配置、PID/路径、时间与结果, 才能说明具体核验了哪个版本/安装副本. 任一文件不同或缺失都会报错, 需调查原因, 不能跳过后仍称通过.

这是限定于四个磁盘文件的源码到产物比对，不检查进程内存、已加载的其他模块，也不检查磁盘文件在进程启动后是否被替换。因此，单凭此项不能证明当前进程的所有运行字节、全部安装文件或所有运行时行为均来自该源码。文件和进程路径比对可以与下述沙箱检查分别提供证据。

## 发布身份与沙箱检查

普通用户可以将本机文件与可信发布渠道提供的同版本 SHA-256 清单比较. 这只确认文件与发布内容一致; 没有可信清单时应报告缺失. 两份本地文件相同不能替代发布来源验证, 哈希相同也不证明运行时行为安全.

源码构建比对和 Windows 沙箱检查是不同步骤. 见[隐私与隔离说明](../PRIVACY.md)、[实际进程检查](privacy-ai-checks.zh-CN.md)及[专项测试清单](privacy-test-environments.zh-CN.md). 主动测试或构建前说明范围和影响, 获得用户授权; 不读取真实私人内容或修改生产沙箱来让测试通过.

## 接口与构建模式

FastContracts 源码由本仓库维护. 主程序、Broker、Contracts 与 Core 包须使用兼容版本及匹配的契约字节; 不通过跨仓库源码依赖来替代正常二进制接口. 传递必要请求、保存返回的不透明状态、核对结果与原请求的绑定, 都是可审查的宿主职责, 不能仅因涉及授权或存储就移除.

仅支持 Debug 和 Release. 本指南示例使用命令行 Debug 构建, 不启动发布或部署. 编译成功不能替代测试、来源验证或运行验收; 详细内部测试和发布操作另行维护.
