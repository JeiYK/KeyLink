# KeyLink

KeyLink 是一款**完全由 AI 开发**的局域网协同工具。用同一套键盘和鼠标在 Windows 与 Mac 之间切换，并在两台电脑间同步剪贴板和传输文件。日常使用无需注册账号或连接云服务。

## 下载

| 平台 | 直接下载 | 启动方式 |
| --- | --- | --- |
| Windows 11 x64 | **[下载 KeyLink.exe](https://github.com/JeiYK/KeyLink/releases/latest/download/KeyLink.exe)** | 双击运行。 |
| macOS Apple Silicon（M 系列） | **[下载 KeyLink-macOS-arm64.zip](https://github.com/JeiYK/KeyLink/releases/latest/download/KeyLink-macOS-arm64.zip)** | 解压，将 `KeyLink.app` 拖入「应用程序」后打开。 |

两个发布包都内含 .NET 10 运行时。[查看当前版本与发布说明](https://github.com/JeiYK/KeyLink/releases/latest)。

## 界面截图

以下截图来自 KeyLink 客户端，设备和剪贴板内容均为演示数据。

### 控制台

查看 Windows 主屏、扩展屏与 Mac 屏幕的相对位置，拖动整组屏幕来设置跨屏方向。

![KeyLink 控制台与屏幕布局](screenshots/console.png)

### 设备列表

查看已配对设备和待配对设备，也可以在这里添加搜索网段。

![KeyLink 设备列表与搜索网段](screenshots/devices.png)

### 剪贴板

查看文本、图片和文件清单的同步记录，点击「复制本机」即可重新使用该条内容。

![KeyLink 剪贴板历史与同步设置](screenshots/clipboard.png)

## 主要功能

- **键鼠跨屏**。设备配对后，沿相邻屏幕边缘移动鼠标即可切换。主屏和扩展屏按设备成组，可拖动并同步布局。
- **局域网发现与配对**。同网段自动发现，也可添加 IPv4 搜索网段。配对时两端核对六位验证码，连接使用双向 TLS 1.3。
- **剪贴板与文件**。双向同步文本、图片和文件清单，保留最近 20 条剪贴板记录。文件由接收端确认，支持完整性校验和断点续传。
- **截图与标注**。用 `Alt + Q`（Mac 为 `Option + Q`）框选截图，可画框、划线、加文字，完成后复制到剪贴板。

## 快速上手

1. 在同一局域网的两台电脑上打开 KeyLink。在 Mac 按应用提示授予「辅助功能」和「输入监控」。
2. 在一端的「设备列表」发起配对，另一端接受请求，并在两端确认相同的六位配对码。
3. 在「控制台」拖动屏幕组，让两台设备的屏幕边缘相邻，再把鼠标移向相邻边缘。需要同步剪贴板时，在两端开启剪贴板同步。

## 文档与开发

- [最终设计稿目录](../最终设计稿/docs/00-文档导航.md)包含需求、架构、接口、安全、测试和交付文档。
- [用户手册](../最终设计稿/docs/13-用户手册.md)和[发布与运维手册](../最终设计稿/docs/12-发布与运维手册.md)提供操作与打包步骤。
- [开发说明](../KeyLink/README.md)、[解决方案](../KeyLink/KeyLink.slnx)和[协议及数据库定义](../最终设计稿/contracts/)对应客户端实现。界面使用 Avalonia UI。

安装 .NET 10 SDK 后，在仓库根目录执行以下命令。

```powershell
dotnet build KeyLink/KeyLink.slnx -c Release
```

## 联系方式

- QQ：842025484
- QQ 群：659222212
- 邮箱：[842025484@qq.com](mailto:842025484@qq.com)
