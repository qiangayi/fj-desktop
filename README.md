# 枫记桌面端

枫记桌面端通过 WebView2 打开枫记网页，并在本机截取和识别冒险岛游戏窗口。

## 启动

- 本机正式版的启动目录是 `MapleLog.Desktop/bin/Optimized`，打开其中的 [MapleLog.Desktop.exe](MapleLog.Desktop/bin/Optimized/MapleLog.Desktop.exe)。
- 使用 [release 目录](release/) 中的发布 ZIP 时，先解压整包，再运行包内的 `MapleLog.Desktop.exe`。
- 运行环境需要 Windows x64、.NET Desktop Runtime 11 和 Microsoft Edge WebView2 Runtime。

窗口设置和 WebView2 历史记录保存在 `%LocalAppData%\MapleLog.Desktop`。从新版本启动时会继续使用这个数据目录。

## 桌面端设置（0.1.3 起）

在顶部「选定游戏窗口」右侧点击「设置」，打开原生 WPF 窗口。「保存设置」后下次启动生效，当前采集不受影响。「恢复默认」只重置窗口中的选项，点击「取消」或按 Esc 可以放弃本次修改。网页的「识别性能」仍然负责调整采集频率。

| 选项 | 默认值 | 作用 | 环境变量 |
| --- | --- | --- | --- |
| 网页硬件加速 | 关 | 关闭时请求 WebView2 软件渲染，开启时使用 WebView2 默认渲染 | `MAPLELOG_WEBVIEW2_GPU` |
| 截图传输格式 | RGBA | 保留完整画面，兼容性问题可选 PNG | `MAPLELOG_RGBA_FRAMES` |
| 原生 OCR 按需加载 | 开 | 首次识别时加载，关闭后启动时预加载 | `MAPLELOG_LAZY_NATIVE_OCR` |
| 网页 OCR 按需加载 | 开 | 支持的网页模型在需要回退时加载，关闭后由网页自行初始化 | `MAPLELOG_LAZY_BROWSER_OCR` |
| 保存诊断图片 | 关 | 临时使用 PNG 采样，关闭后恢复原来的传输格式 | `MAPLELOG_SAVE_DIAGNOSTIC_IMAGES` |

个人设置保存在 `%LocalAppData%\MapleLog.Desktop\desktop-options.json`，与记录游戏窗口的 `settings.json` 分开。启动时环境变量 `1` 或 `0` 优先于个人设置，分别代表开或关（传输格式分别代表 RGBA 和 PNG），不会改写个人设置。

诊断图片可能包含游戏内聊天等信息。启用后会在同一数据目录中更新 `last-frame.png` 并将前几张识别样本写入 `ocr-samples`。关闭并重启后停止保存，已保存的图片会保留。

## 开发与发布

[《方案-枫记桌面端》第 16 节「本机发布规范」](方案-枫记桌面端.md#16-本机发布规范)记录了当前正式构建、发布包、构建命令和核对步骤。默认开发输出在 `MapleLog.Desktop/bin/Debug` 或 `MapleLog.Desktop/bin/Release`。

## 完整画面传输

从 0.1.1 起，桌面端默认通过共享内存传输完整的 RGBA 画面，网页继续管理校准和识别区域。无法使用 RGBA 时自动回退到 PNG。如需手动切回 PNG，可在启动时设置 `MAPLELOG_RGBA_FRAMES=0`。见[对照测试和启动方式](tests/MapleLog.FrameBench/README.md)。

## 网页性能档位（0.1.2 起）

在网页的「识别性能」中调整「识别负载」。普通采集的低、中、默认、高、超高五档分别请求 0.25、0.5、1、4、8 帧/秒。当前站点切换档位后，桌面端会在同一截图会话中调整间隔。拾取、聊天和快捷消耗等功能可以单独请求更高频率，最高 30 帧/秒。实际送达速度还受窗口更新速度、硬件和网页绘制影响。

普通识别初始为「中」，每两秒取一帧。旧网页自动保存的「默认」只在首次迁移时改为「中」。之后手动选择「默认」也会保留。仅影响桌面端的 WebView2 配置。

从 0.1.4 起，桌面端为尚未设置「事件采样（拾取/聊天/消耗）」的用户选用每秒 20 帧。网页已保存的 4、8、10、20、30 帧选择均保留。活动中的功能共享一路画面，网页会按最高请求频率采集。想降低负载或提高短提示的捕获率，可以在网页「识别性能」中单独调整事件采样，按网页提示在当前取样结束后生效。

升级请使用完整发布包，旧版 Rust DLL 不支持在截图过程中切换间隔。自行构建时按[构建步骤](tests/MapleLog.FrameBench/README.md)更新 Rust DLL 和桌面端。

## 小组件和自动停截（0.1.5 起）

打开网页小组件后，桌面端每秒读取一次网页的实时统计。即使游戏盖住了主窗口，经验数值和趋势图也能随网页数据更新。识别频率仍由网页性能档位控制。记录开始时会显示「趋势采样中」，收到两个有效的时速数据点后显示折线。

从 0.1.6 起，趋势图固定显示最近 5 分钟。新数据从右侧进入，旧数据向左移动。记录刚开始时，左侧没有数据的区域留空。

记录保存完成后，桌面端会检查当前记录和画面的使用情况。只有统计功能还在用画面时，桌面端才会请求网页停止截屏，同时关闭对应的小组件。预览、可见网页画中画、BUFF 或地图导航还在用画面时会保留截屏。若网页改版导致无法确认使用情况，仍可在主页面手动停止截屏。

## 性能日志（0.1.4 起）

`%LocalAppData%\MapleLog.Desktop\performance.log` 每分钟追加一行，开始采集前、停截和退出时也会结算当前区间。每次启动保留历史记录，文件达到 2 MiB 后轮换，保留一份 `performance.previous.log`。

- CPU 为区间内占整机处理能力的平均百分比，私有内存为采样时的数值。日志分别列出桌面进程和当前 WebView2 环境的进程合计，不包含游戏。区间内进程变化时会标注统计不完整。
- 「末次目标」为采样时最后一次收到的帧率请求。「截图」为桌面端收到的画面频率，「推送」为发往网页的频率。「帧数」依次列出二者在该区间内的总数。区间内切换档位可能使平均帧率与末次目标不同。
- 性能日志只写时间、进程号和运行指标，不记录图片或 OCR 文本。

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
