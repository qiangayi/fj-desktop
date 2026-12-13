# 枫记桌面端

枫记桌面端通过 WebView2 打开枫记网页，并在本机截取和识别冒险岛游戏窗口。

## 启动

- 本机正式版的启动目录是 `MapleLog.Desktop/bin/Optimized`，打开其中的 [MapleLog.Desktop.exe](MapleLog.Desktop/bin/Optimized/MapleLog.Desktop.exe)。
- 使用 [release 目录](release/) 中的发布 ZIP 时，先解压整包，再运行包内的 `MapleLog.Desktop.exe`。
- 运行环境需要 Windows x64、.NET Desktop Runtime 11 和 Microsoft Edge WebView2 Runtime。

窗口设置和 WebView2 历史记录保存在 `%LocalAppData%\MapleLog.Desktop`。从新版本启动时会继续使用这个数据目录。

## 开发与发布

[《方案-枫记桌面端》第 16 节「本机发布规范」](方案-枫记桌面端.md#16-本机发布规范)记录了当前正式构建、发布包、构建命令和核对步骤。默认开发输出在 `MapleLog.Desktop/bin/Debug` 或 `MapleLog.Desktop/bin/Release`。

## 完整画面传输实验

`test/rgba-frames` 分支默认仍使用 PNG。通过 `MAPLELOG_RGBA_FRAMES=1` 可以在开发版启用 RGBA 共享内存传帧。两种模式都保留完整画面，网页继续管理校准和识别区域。见[对照测试和启动方式](tests/MapleLog.FrameBench/README.md)。
