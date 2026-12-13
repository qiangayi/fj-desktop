# 枫记桌面端

枫记桌面端通过 WebView2 打开枫记网页，并在本机截取和识别冒险岛游戏窗口。

## 启动

- 本机正式版的启动目录是 `MapleLog.Desktop/bin/Optimized`，打开其中的 [MapleLog.Desktop.exe](MapleLog.Desktop/bin/Optimized/MapleLog.Desktop.exe)。
- 使用 [release 目录](release/) 中的发布 ZIP 时，先解压整包，再运行包内的 `MapleLog.Desktop.exe`。
- 运行环境需要 Windows x64、.NET Desktop Runtime 11 和 Microsoft Edge WebView2 Runtime。

窗口设置和 WebView2 历史记录保存在 `%LocalAppData%\MapleLog.Desktop`。从新版本启动时会继续使用这个数据目录。

## 开发与发布

[《方案-枫记桌面端》第 16 节「本机发布规范」](方案-枫记桌面端.md#16-本机发布规范)记录了当前正式构建、发布包、构建命令和核对步骤。默认开发输出在 `MapleLog.Desktop/bin/Debug` 或 `MapleLog.Desktop/bin/Release`。

## 完整画面传输

从 0.1.1 起，桌面端默认通过共享内存传输完整的 RGBA 画面，网页继续管理校准和识别区域。无法使用 RGBA 时自动回退到 PNG。如需手动切回 PNG，可在启动时设置 `MAPLELOG_RGBA_FRAMES=0`。见[对照测试和启动方式](tests/MapleLog.FrameBench/README.md)。

## 网页性能档位（开发分支）

在网页的「识别性能」中调整「识别负载」。普通采集的低、中、默认、高、超高五档分别请求 0.25、0.5、1、4、8 帧/秒。当前站点切换档位后，桌面端会在同一截图会话中调整间隔。拾取、聊天和快捷消耗等功能可以单独请求更高频率，最高 30 帧/秒。实际送达速度还受窗口更新速度、硬件和网页绘制影响。

新用户初始为「中」，每两秒取一帧。旧网页会自动保存「默认」，首次使用此分支时将该档位迁移为「中」，保留其他档位及事件采样设置。之后手动选择「默认」也会保留。仅影响桌面端的 WebView2 配置。

运行开发版前按[构建步骤](tests/MapleLog.FrameBench/README.md)更新 Rust DLL 和桌面端。旧 DLL 不支持在截图过程中切换间隔。
