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

## 网页性能档位（0.1.2 起）

在网页的「识别性能」中调整「识别负载」。普通采集的低、中、默认、高、超高五档分别请求 0.25、0.5、1、4、8 帧/秒。当前站点切换档位后，桌面端会在同一截图会话中调整间隔。拾取、聊天和快捷消耗等功能可以单独请求更高频率，最高 30 帧/秒。实际送达速度还受窗口更新速度、硬件和网页绘制影响。

新用户初始为「中」，每两秒取一帧。旧网页会自动保存「默认」，首次升级时将该档位迁移为「中」，保留其他档位及事件采样设置。之后手动选择「默认」也会保留。已经用过本次测试版的配置不会重复迁移。仅影响桌面端的 WebView2 配置。

升级请使用完整发布包，旧版 Rust DLL 不支持在截图过程中切换间隔。自行构建时按[构建步骤](tests/MapleLog.FrameBench/README.md)更新 Rust DLL 和桌面端。

## 内存优化（0.1.2 起）

- WebView2 默认请求软件渲染，仅作用于本程序的网页。Rust WGC 截屏和原生 OCR 的 DirectML 配置保持不变。`--disable-gpu` 属于浏览器启动参数，运行时更新后需重新验证。
- 首次收到有效的识别图片时，后台线程加载原生 OCR 模型。同一窗口复用已加载的模型，关闭窗口时释放。网页初始化所需的字典单独读取。第一次识别可能稍慢，模型不可用时交给网页 Worker 处理。
- 若需恢复原来的设置，关闭桌面端后，从项目根目录使用以下 PowerShell 命令启动正式版。两个开关只对本次进程生效，可按需保留其中一行。

  ```powershell
  $exe = Resolve-Path 'MapleLog.Desktop/bin/Optimized/MapleLog.Desktop.exe'
  $start = [System.Diagnostics.ProcessStartInfo]::new($exe.Path)
  $start.UseShellExecute = $false
  $start.Environment['MAPLELOG_WEBVIEW2_GPU'] = '1'       # 恢复 WebView2 默认渲染
  $start.Environment['MAPLELOG_LAZY_NATIVE_OCR'] = '0'    # 启动时预加载原生模型
  [System.Diagnostics.Process]::Start($start)
  ```

详见[测试结果与复测步骤](tests/MapleLog.FrameBench/README.md)。普通启动沿用已有的个人配置和窗口选择。
