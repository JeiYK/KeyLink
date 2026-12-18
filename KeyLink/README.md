# KeyLink

KeyLink 是 Windows 与 macOS 的局域网键鼠协同客户端。Avalonia 桌面端包含七个模块与六套主题，支持局域网设备发现、双端确认配对、键鼠跨屏、双向剪贴板同步与文件接收。开发顺序见[最终设计的实施衔接](../最终设计稿/docs/19-合并记录与实施衔接.md)，历史验证见 [M0 技术验证记录](../docs/M0-Technical-Validation.md)。

## 构建与运行

以下命令在本目录（`KeyLink/`）执行。需要正式版 .NET 10 SDK。`global.json` 允许使用正式的 .NET 10 功能版本。

```shell
dotnet build KeyLink.slnx -c Release
dotnet run --project src/KeyLink.Desktop -c Release
```

桌面程序将本机设备 ID 保存在当前用户的应用数据目录中。Windows 上的数据库位置为 `%LOCALAPPDATA%\KeyLink\keylink.db`。新数据库使用 V2 结构与 UUIDv7。升级已部署的 M0 V1 数据库时保留原 DeviceId，升级前的 SQLite 快照和 SHA-256 校验文件保存在数据库旁的 `backup-v1-*` 目录。

构建输出和中间文件位于 [../artifacts/build/](../artifacts/build/)。

窗口默认和最小尺寸以 2560 × 1440 显示器上的 1400 × 900 为基准，取显示器宽、高缩放比例中较小的一项，再取最接近的整数像素 14:9 尺寸。1920 × 1080 对应 1050 × 675，3840 × 2160 对应 2100 × 1350。启动时按所在显示器设置默认尺寸，移到另一台显示器时更新最小尺寸。尺寸以物理像素计。拖动缩放保持 14:9，最大化填满系统工作区。

## 代码结构

| 项目 | 主要职责 |
| --- | --- |
| `KeyLink.Core` | `Devices` 保存本机身份和可信设备模型。 |
| `KeyLink.Topology` | `Geometry` 负责屏幕几何、设备组吸附和跨屏落点换算所需的坐标操作。 |
| `KeyLink.Network` | `Discovery` 负责 UDP 发现与网段查询，`Pairing` 负责配对和身份验证，`Transport` 负责 TLS 与帧读写，`Connections` 管理可信通道，`Protocol` 保存共用编码。 |
| `KeyLink.Storage` | `Database` 负责 SQLite 初始化、迁移、备份和信任记录，`Secrets` 负责 Windows DPAPI 与 macOS 钥匙串。 |
| `KeyLink.Desktop` | `Application` 启动客户端和托盘，`Views` 包含主窗口、七个页面、对话框和公共控件，`Collaboration` 处理键鼠、剪贴板、文件传输和布局同步，`Platform` 对接操作系统，`Preferences` 读写本机设置，`Diagnostics` 处理日志与导出。 |
| `KeyLink.TechnicalChecks` | 按桌面、网络、存储、拓扑、诊断和发布组织技术检查。 |

`KeyLink.Desktop` 装配网络、存储和拓扑。网络和存储共用 `KeyLink.Core` 的设备模型。拓扑算法只依赖 .NET，桌面层将显示器坐标转换为几何类型。协同服务通过 `INativeInput` 和 `IClipboardPort` 访问平台能力。Avalonia 主窗口预览入口为 `src/KeyLink.Desktop/Views/Shell/MainWindow.axaml`。

## 局域网发现

在两台设备上打开 KeyLink，然后进入「设备列表」。同网段设备通过 UDP 53535 广播和组播自动发现。跨网段时，在「搜索网段」添加目标设备所在的私有 IPv4 网段，例如 `192.168.2.0/24`。如果只搜索一台设备，可添加 `192.168.2.76/32`。网段保存在本机，可随时移除。支持 /22 到 /32，最多 8 个网段、合计 2,048 个不同地址。

KeyLink 启动后会搜索保存的网段，也可点「刷新发现」请求搜索。跨网段时，目标设备需要运行支持该功能的 KeyLink，并允许 UDP 53535 接收入站请求及返回回复。仅发起搜索的一端需要维护列表。同网段发现结果 8 秒过期，跨网段结果 65 秒过期。mDNS 和手动 IP 连接在后续阶段接入。

## 设备配对

两端打开新版 KeyLink。A 在设备列表找到 B 并点击「配对」，B 会弹出接受请求的界面。B 可以停留在任意页面，不需要发现 A 或配置 A 所在的搜索网段。B 接受后，在两台设备上核对相同的六位配对码并各自确认。成功后双方的可信设备列表会保留配对记录。

配对走 TCP 45870 和双向 TLS 1.3。跨网段时，A 到 B 的 TCP 45870 需要可达。私钥由 Windows 当前用户 DPAPI 或 macOS 钥匙串保护。双方使用新版时，任一端点击「撤销信任」会解除双方信任并断开键鼠、剪贴板和文件传输。离线端会在下次尝试连接时同步撤销。下次需要协同时，在「设备列表」手动发起配对，双方重新确认配对码。

双方开启剪贴板同步并允许该设备时，可在 B 复制文本或图片后在 A 粘贴，也可反向操作。文件复制先同步清单，文件本体通过文件传输接收。

## 剪贴板本次记录

开启剪贴板同步后，客户端按复制批次保留最近 20 条记录。文件名含后缀并按原顺序排列，预览最多两行。文本预览最多三行，图片缩略图最多一行，超出部分显示 `......`。记录保存在本次运行的内存中，可手动清空。

「复制本机」将完整内容写入系统剪贴板，并把原记录移到第一条。远端文件需先点击「接收文件」，接收并校验完成后才能复制文件。多图在新版 KeyLink 中按顺序保留。Windows 应用通过标准位图格式只能取得其中第一张。

## 截图

KeyLink 运行时，可按 Windows 的 `Alt + Q` 或 macOS 的 `Option + Q` 截图，也可使用托盘菜单「截图」。快捷键被占用时，到「设置 → 输入与快捷键」选择备用组合。macOS 首次使用需要授予屏幕录制权限。

在光标所在屏幕拖动框选，界面实时显示所选区域的实际像素尺寸，松手后继续显示。框选后可添加矩形、手绘线和文字，选择颜色或撤销最近一次标注。点「完成」把带标注的图片复制到系统剪贴板，可直接在支持图片粘贴的应用使用。按 `Esc` 或点「取消」保留原剪贴板。单次框选限一块屏幕。截图无需配对，本机复制也不依赖剪贴板同步开关。跨设备同步继续遵守现有图片开关、设备权限及大小限制。

## 文件传输

在资源管理器或 Finder 复制文件后，到另一台设备的「文件传输」页选择清单和接收目录。任务卡显示双方设备、当前文件、已传输大小、平均速度和预计剩余时间。接收完成后，客户端会在所选目录下创建 KeyLink 子目录并保存通过 SHA-256 校验的文件。

双方使用新版时，已开始接收的任务会保存已校验的进度。断网或重启后，双方重新连接且仍拥有文件传输权限时，接收端会从保存的进度自动继续。发送端会核对源文件内容，接收端完成后还会校验整个文件。建议保留原始文件和原接收目录，直到传输完成。

发送方可在提交文件前取消，接收方可在文件保存前取消。取消会通知对方并清理本次接收产生的临时文件。撤销信任也会停止传输并清理未完成任务。取消后如需重新发送，可在有效清单中再次点击「接收文件」开始新任务。

## 屏幕布局与跨屏

打开「控制台 → 屏幕布局」。每块屏幕的框内显示设备名称。拖动主屏或扩展屏会移动整台设备，保留各屏的尺寸比例与系统排列。松手时，设备按拖放方位贴靠最近的相邻屏幕，然后保存并同步给已配对设备。

鼠标朝相邻边缘移动就发起跨屏。在「设置 → 屏幕与跨屏 → 跨屏落点」可切换定位方式。默认「按当前坐标」，左右跨屏沿屏幕布局中的同一高度进入，上下跨屏沿同一横坐标进入。超出目标屏幕时落在最近的可用边缘位置。「按屏幕比例」按源屏边缘的相对位置进入，例如从源屏右边缘的 75% 高度离开，就从目标屏左边缘的 75% 高度进入。设置保存在本机，由发起跨屏的设备决定往返落点。

双方使用新版时，设备的屏幕布局独立于系统键鼠授权更新。暂时缺少系统授权的设备仍显示屏幕，并在选中该设备组时提示。Mac 在「设置 → 输入与快捷键」查看具体缺失的权限，在 macOS「系统设置 → 隐私与安全性」允许 KeyLink 使用「辅助功能」和「输入监控」。如果覆盖更新后仍提示缺少权限，确认当前运行的 `KeyLink.app` 已添加到对应列表，按系统提示退出并重新打开。等 KeyLink 显示「可用」后，沿布局中两台设备的相邻边缘跨屏。

Mac 启动时会检查键鼠权限。缺少授权时，KeyLink 会打开「设置 → 输入与快捷键」并发起系统请求，优先申请辅助功能。若两项都缺，开通辅助功能并返回 KeyLink 后会继续申请输入监控。可用设置页的按钮直达相应系统设置，开关与身份验证由 macOS 确认。权限已就绪时正常进入控制台。

如果跨屏时显示「目标设备拒绝了输入会话」，查看两端「诊断」中的最新键鼠事件。接收端键鼠仍被按住、正在截图、系统输入未就绪、屏幕落点无效与系统注入失败会分别提示。Mac 的 Caps Lock 指示灯亮起时仍可接收跨屏输入。

## 日志与诊断

「诊断」显示可信连接、输入会话、剪贴板和文件传输状态，并记录本次运行中的重连、跨屏会话建立耗时和重同步次数。P50/P95 来自交互通道的心跳往返采样。要测量单个键鼠事件的端到端延迟，需在双机实测。

「复制诊断摘要」用于粘贴简要状态，「导出诊断包」将摘要、指标和本次运行最近 64 条结构化事件保存为 ZIP。导出仅包含预定义字段。结构化日志也保存在本机数据目录的 `logs` 子目录，最多 5 个文件，每个 10 MiB。

## 技术验证

```shell
dotnet run --project tests/KeyLink.TechnicalChecks -c Release
dotnet run --project tests/KeyLink.TechnicalChecks -c Release -- --discovery-lan
dotnet run --project tests/KeyLink.TechnicalChecks -c Release -- --collaboration-desktop
```

第二条命令需要启用 IPv4 网络，验证同机两个服务实例互相发现，以及其中一个停止后从另一实例的列表过期移除。

Windows 本地验证使用独立安装在 `%LOCALAPPDATA%\KeyLink\SDK` 的 .NET 10 SDK。如果系统 PATH 仍指向其他 SDK，PowerShell 中可用以下命令指定该安装。

```powershell
& (Join-Path $env:LOCALAPPDATA 'KeyLink/SDK/dotnet.exe') build KeyLink.slnx -c Release
```

## 发布 Windows 和 macOS

安装 .NET 10 SDK 和 PowerShell 7 后，在本目录运行脚本。默认同时发布 Windows x64 和 macOS Apple Silicon，也可以只指定一个平台。

```powershell
./scripts/publish-single-file.ps1
./scripts/publish-single-file.ps1 -Target windows
./scripts/publish-single-file.ps1 -Target macos
```

Windows 输出到 [../artifacts/win-x64-single/](../artifacts/win-x64-single/)，文件名为 `KeyLink.exe`。macOS Apple Silicon 输出到 [../artifacts/osx-arm64-app/](../artifacts/osx-arm64-app/)，文件名为 `KeyLink-macOS-arm64.zip`。在 Mac 用 Finder 解压，将 `KeyLink.app` 拖到「应用程序」，双击打开。两个平台都包含 .NET 10 运行时，原生依赖由运行时提取到可写缓存。

默认 Mac 构建使用临时签名。Windows 首次打包从固定版本的 apple-codesign 发布页下载签名工具并校验 SHA-256。打开可信来源的构建时，如果 macOS 提示无法验证开发者，先尝试打开，再从「系统设置 → 隐私与安全性」为 KeyLink 选择「仍要打开」。

KeyLink 启动时需要从「登录」钥匙串读取配对密钥。确认提示对应自己安装的 KeyLink 后，输入一次钥匙串密码并点「始终允许」。通常同一安装后续启动和登录自启都可直接读取。覆盖安装临时签名的新版后，应用身份变化可能触发重新授权。正式分发使用固定的 `CFBundleIdentifier` 和同一 Developer ID 签名身份。

面向分发的版本在装有 .NET 10 SDK、PowerShell 7、Xcode 命令行工具和 Developer ID Application 证书的 Mac 上构建。用 `xcrun notarytool store-credentials` 配置本机钥匙串凭据后运行：

```powershell
./scripts/publish-single-file.ps1 -Target macos `
    -MacSigningIdentity 'Developer ID Application: 发布者 (TEAMID)' `
    -MacNotaryProfile 'KeyLink-Notary'
```

脚本按顺序签名、提交 Apple 公证、附加并验证票据，再生成 ZIP。实机验收使用当前受 .NET 10 支持的 macOS 版本。
