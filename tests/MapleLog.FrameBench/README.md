# 完整画面传输对照测试

0.1.1 默认使用 RGBA，保留网页的识别位置、校准和预处理。Rust 从 WGC 纹理读取整帧，按实际行距转换为不透明的 RGBA8 像素。桌面端通过池化数组将数据复制到 WebView2 的只读共享缓冲区。网页同步执行 `putImageData` 后就释放缓冲区，仍然用原尺寸的 Canvas 和视频流。

开启截图诊断、使用旧截屏 DLL、没有共享缓冲区或使用 GDI 时继续发送 PNG。RGBA 绘制失败后下一帧改用 PNG。共享内存异常或应答超时会切回 PNG 的 Base64 通道。OCR 小图回传逻辑保持原样。

## 复测

使用 Windows x64、.NET 11 SDK、WebView2 Runtime 和带 Windows SDK 的 Rust MSVC 构建环境。在仓库根目录执行以下命令。

```powershell
$manifest = 'MapleLog.Rust/MapleLog.Capture/Cargo.toml'
cargo test --locked --release --manifest-path $manifest
cargo build --locked --release --manifest-path $manifest
dotnet build tests/MapleLog.FrameBench -c Debug
dotnet run --project tests/MapleLog.FrameBench -c Debug --no-build -- --rates
dotnet run --project tests/MapleLog.FrameBench -c Debug --no-build
dotnet run --project tests/MapleLog.FrameBench -c Debug --no-build -- --reverse
```

需在可用的交互式 Windows 桌面运行。基准程序创建独立的临时配置、日志和 WebView2 目录，拦截页面请求并返回本地测试页。测试源为固定随机纹理和彩色方格，右下角 40 × 40 像素定时翻转。测试窗口位于底层，不激活且鼠标穿透，桌面合成透明度为 1/255。完全移出屏幕可能使 Windows 跳过绘制，导致黑帧和失真的 PNG 耗时。

- `--rates` 单独检查首次使用的中档、手动切换后的设置保留，以及同一视频流内的调速。通过网页发回的绘制确认时间计算实际送达频率，覆盖每秒 0.5、8、1、0.25、4 帧。
- 传输格式对照显式请求每秒 2 帧，保持旧基准的采集频率。默认按 PNG、RGBA、RGBA、PNG 顺序启停，`--reverse` 交换顺序。每段预热 4 帧，随后测量 24 帧。使用 `--quick` 可缩短到 3 帧做功能检查。
- 每段结束检查视频流播放和分辨率。将 Canvas 读回，仅屏蔽右下角变化区域，与源图独立计算的 SHA-256 比对。最后强制一次 RGBA 绘制失败，检查自动回退后的视频流和像素。
- CPU 时间合计测试进程和该配置下的 WebView2 进程，包含测试源开销。网页时间从收到共享缓冲区事件算到画布绘制调用返回，包含 PNG 解码，不含 GPU 最终呈现。私有内存在每段测量起止时取样。
- 这里只测传帧。测试页不发起 OCR 识别或业务记录，也不测真实游戏帧率、GPU 占用及长时间运行的内存变化。

## 2026-12-13 真实游戏窗口的采集频率对照

本机单独做了四轮实测。临时测试程序加载桌面端主窗口、当前站点和独立的 WebView2 配置，使用真实的 2560 × 1440 冒险岛窗口。两组均使用 Rust WGC、RGBA 共享内存和网页「中」档。旧版使用 0.1.1 正式目录的桌面端程序集与截屏 DLL，新版使用开发构建与配套 Rust Release DLL。每轮重新启动，等待视频开始后预热约 10 秒，再统计约 60 秒。测试只把视频接到网页播放器，保留正常的原生 OCR 初始化，未启动识别、记录或事件采样。

| 轮次 | 截图策略 | 网页确认帧数 | 实测帧/秒 | 平均 CPU 占用 | 平均私有内存（MiB） | 平均工作集之和（MiB） |
|---|---|---:|---:|---:|---:|---:|
| 1 | 固定 500 ms | 119 | 1.980 | 0.546% | 1132.7 | 1248.8 |
| 2 | 跟随中档 2000 ms | 30 | 0.499 | 0.342% | 1029.3 | 1229.3 |
| 3 | 跟随中档 2000 ms | 30 | 0.499 | 0.362% | 1131.6 | 1238.8 |
| 4 | 固定 500 ms | 119 | 1.980 | 0.590% | 1134.3 | 1246.6 |

每轮统计主进程及专属 WebView2 子进程，共 6 个进程，全程成员不变。用进程 CPU 时间增量除以实测时长和 24 个逻辑处理器得到整机占比。每秒取一次内存，工作集求和可能重复计算共享页。游戏进程不计入结果。

按两轮均值，CPU 从 0.568% 降至 0.352%，下降 0.216 个百分点。平均私有内存从 1133.5 MiB 降到 1080.5 MiB，新版两轮间的波动超过平均降幅，长期内存收益尚不确定。网页另行请求高频事件采样时，实际负载会改变。

## 2026-12-13 合成窗口的传输格式对照

Windows x64，24 个逻辑处理器，WebView2 158.0.4370.61，桌面端 Debug 和 Rust Release。使用 2560 × 1440 合成窗口，WGC 间隔 500 ms。两个顺序分别启动独立进程，每种模式共测 96 帧。以下数据排除预热和故障注入。

| 顺序 | 格式 | 帧/秒 | CPU 毫秒/帧 | 网页绘制耗时中位数（毫秒） | 起止私有内存（MiB） |
|---|---|---:|---:|---:|---:|
| 1.1 | PNG | 1.920 | 91.15 | 29.50 | 1106.2 → 1407.7 |
| 1.2 | RGBA | 1.966 | 51.43 | 5.35 | 1557.7 → 1496.1 |
| 1.3 | RGBA | 1.966 | 42.32 | 5.25 | 1420.9 → 1323.4 |
| 1.4 | PNG | 1.923 | 89.19 | 29.40 | 1467.6 → 1410.3 |
| 2.1 | RGBA | 1.977 | 59.24 | 5.25 | 1045.7 → 960.8 |
| 2.2 | PNG | 1.916 | 86.59 | 29.45 | 1203.9 → 1545.8 |
| 2.3 | PNG | 1.916 | 90.49 | 29.75 | 1442.8 → 1393.9 |
| 2.4 | RGBA | 1.966 | 45.57 | 5.30 | 1514.5 → 1373.8 |

四段均值显示，每帧 CPU 时间从 89.4 ms 降至 49.6 ms，减少约 44.4%。按本次采样频率和 24 个逻辑处理器折算，测试进程组约占整机 CPU 的 0.71% 和 0.41%。每帧传输量从约 4.89 MiB 增加到 14.06 MiB。各段私有内存受运行顺序、缓冲区复用和回收时机影响，本次无法确定长期内存差异。

所有段末的画布校验与源图一致，SHA-256 为 `210d2341ff5ae90dae869e925b71d699a28d50f0735293582a18dfb492cca80c`。两次强制绘制失败均恢复了 PNG，视频流继续播放并通过相同校验。仍需在实际游戏中比较帧时间、GPU 负载、长时间内存和 OCR 读数。

## 手动切换到 PNG 对照组

完成上述构建后，可用 PowerShell 单独启动使用 PNG 的开发版。环境变量只传给该进程，不修改系统设置。

```powershell
$exe = Resolve-Path 'MapleLog.Desktop/bin/Debug/net11.0-windows10.0.19041.0/MapleLog.Desktop.exe'
$start = [System.Diagnostics.ProcessStartInfo]::new($exe.Path)
$start.UseShellExecute = $false
$start.Environment['MAPLELOG_RGBA_FRAMES'] = '0'
[System.Diagnostics.Process]::Start($start)
```

手动运行桌面端会使用平时的个人数据目录，运行前先关闭其他实例。连接游戏后可在 `%LocalAppData%\MapleLog.Desktop\bridge.log` 中核对传输格式。默认启动时应看到 `RGBA` 和 `共享内存`，以上对照组应看到 `PNG`。
