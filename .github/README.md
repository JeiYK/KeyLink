# KeyLink

KeyLink 是 Windows 与 macOS 的局域网键鼠协同客户端，使用 Avalonia 和 .NET 10。配对后可按屏幕布局触边切换设备，并共享剪贴板和文件。

- [客户端源码、测试和发布脚本](../KeyLink/README.md)
- [解决方案](../KeyLink/KeyLink.slnx)
- [Protobuf 协议、SQLite Schema 和默认参数](../最终设计稿/contracts/)

在仓库根目录使用 .NET 10 SDK 构建。

```powershell
dotnet build KeyLink/KeyLink.slnx -c Release
```
