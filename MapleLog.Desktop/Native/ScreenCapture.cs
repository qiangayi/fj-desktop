using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using MapleLog.Desktop.Bridge;

namespace MapleLog.Desktop.Native;

/// <summary>
/// 原生截屏（屏幕拷贝方案，稳定可用版）。
///
/// 背景：WGC 方案已攻克到"拿到帧"，但帧转像素(Surface→SoftwareBitmap)在
/// 冒险岛 Unity 窗口上返回 Invalid format，暂无法完成。相关代码保留在
/// ScreenCapture.WGC.cs.txt / WgcInterop.WGC.cs.txt / D3D11.D3D.cs.txt 供后续继续。
///
/// 本方案特性：
///   · PrintWindow 优先（对 GDI 窗口有效）
///   · 失败或全黑时回退屏幕拷贝（CopyFromScreen）
///   · **要求游戏窗口在前台且未被遮挡**
///   · 窗口最小化时无法截取（系统限制）
/// </summary>
public sealed class ScreenCapture : IDisposable
{
    private readonly object _lock = new();
    private Thread? _captureThread;
    private volatile bool _running;
    private IntPtr _hwnd;

    private Bitmap? _fullBitmap;
    private Bitmap? _outputBitmap;
    private Bitmap? _scaledBitmap;
    private MemoryStream? _pngStream;
    private bool? _lastUsedScreenCopy;
    private ulong _lastFrameHash;
    private bool _hasLastFrame;

    // 网页的普通采集档位为 0.25–8 FPS，拾取等事件最高请求 30 FPS。
    private volatile int _intervalMs = 2000;
    internal void SetFrameRate(double fps)
    {
        if (!double.IsFinite(fps) || fps <= 0) return;
        _intervalMs = (int)Math.Round(1000 / Math.Clamp(fps, 0.25, 30));
    }

    /// <summary>发送帧最大宽度（等比缩放）。</summary>
    private const int MaxSendWidth = 1600;

    /// <summary>Chromium 无关；此值仅用于黑屏判定阈值。</summary>
    private const double BlackRatioThreshold = 0.995;

    public event Action<byte[], int>? FrameAvailable;
    // 订阅者须在回调内同步取走像素，不得跨线程持有 Rust 句柄。
    internal event Action<RustCapture>? RgbaAvailable;
    internal volatile bool RequestRgba;
    public event Action<string>? CaptureFailed;

    public void Start(WindowEnumerator.WindowInfo window)
    {
        lock (_lock)
        {
            Stop();
            if (_captureThread?.IsAlive == true)
                throw new InvalidOperationException("上次截屏仍在退出，请稍后重试。");
            _hwnd = window.Handle;
            _running = true;
            _hasLastFrame = false;

            // 优先 Rust WGC（后台可截，不要求前台）
            var rust = new RustCapture();
            var interval = _intervalMs;
            if (rust.Start(_hwnd, interval))
            {
                BridgeLog.Write($"Rust WGC 截屏已启动 hwnd=0x{_hwnd.ToInt64():X}，间隔 {interval} ms");
                _captureThread = new Thread(() =>
                {
                    using (rust) RustCaptureLoop(rust, interval);
                }) { IsBackground = true, Name = "MapleRustCapture" };
                _captureThread.Start();
                return;
            }

            // Rust 不可用 → 回退屏幕拷贝
            var err = rust.GetError() ?? "模块加载失败";
            BridgeLog.Write($"Rust WGC 不可用({err})，回退屏幕拷贝");
            rust.Dispose();

            _captureThread = new Thread(() =>
            {
                try { CaptureLoop(window); }
                finally { ReleaseGdiBuffers(); }
            }) { IsBackground = true, Name = "MapleCapture" };
            _captureThread.Start();
        }
    }

    /// <summary>Rust WGC 数据泵。只有抓帧线程切换格式和读取像素。</summary>
    private void RustCaptureLoop(RustCapture rust, int interval)
    {
        var frameCount = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var lastErr = "";
        var raw = RequestRgba && RgbaAvailable != null && rust.TrySetRgba(true);
        if (RequestRgba && !raw) BridgeLog.Write("当前截屏模块不支持 RGBA，使用 PNG");
        uint lastRaw = 0;
        while (_running && rust.IsRunning)
        {
            try
            {
                // 仅在拥有 Rust 句柄的线程改速，避免 UI 停止截屏时并发释放。
                var requested = _intervalMs;
                if (requested != interval)
                {
                    interval = requested;
                    BridgeLog.Write(rust.TrySetInterval(interval)
                        ? $"Rust WGC 截屏间隔调整为 {interval} ms"
                        : "旧版截屏 DLL 不支持动态调速，重新选择窗口后生效");
                }
                if (raw && !RequestRgba)
                {
                    rust.TrySetRgba(false);
                    raw = false;
                    BridgeLog.Write("Rust WGC 恢复 PNG");
                }
                var current = raw ? rust.FrameCount : 0;
                if (raw && current != lastRaw)
                {
                    lastRaw = current;
                    frameCount++;
                    RgbaAvailable?.Invoke(rust);
                }
                else if (!raw && rust.TryGetFrame() is { Length: > 0 } png)
                {
                    if (sw.ElapsedMilliseconds > 0 && frameCount == 0)
                    {
                        BridgeLog.Write($"Rust WGC 首帧 {png.Length} 字节（{rust.Width}x{rust.Height}）");
                    }
                    frameCount++;
                    FrameAvailable?.Invoke(png, png.Length);
                }
                else
                {
                    var err = rust.GetError();
                    if (!string.IsNullOrEmpty(err) && err != lastErr)
                    {
                        lastErr = err;
                        BridgeLog.Write("Rust WGC 错误: " + err);
                        CaptureFailed?.Invoke(err);
                    }
                }
            }
            catch (Exception ex)
            {
                BridgeLog.Write("Rust 泵异常: " + ex.Message);
            }
            Thread.Sleep(Math.Min(interval / 3, 50));
        }
        BridgeLog.Write($"Rust WGC 数据泵退出（共 {frameCount} 帧）");
    }

    public void Stop()
    {
        lock (_lock)
        {
            _running = false;
            if (_captureThread?.Join(1500) == true) _captureThread = null;
        }
    }

    private void CaptureLoop(WindowEnumerator.WindowInfo window)
    {
        int okFrames = 0, consecutiveFail = 0, skipped = 0;
        string? lastError = null;
        BridgeLog.Write($"抓帧线程启动 hwnd=0x{_hwnd.ToInt64():X} IsWindow={IsWindow(_hwnd)}");

        while (_running)
        {
            var started = Environment.TickCount64;
            try
            {
                // 句柄失效则自动找回（游戏重启后旧句柄无效）
                if (!WindowEnumerator.BelongsToProcess(window))
                {
                    var recovered = WindowEnumerator.FindMatchingWindow(window, WindowEnumerator.ListVisibleWindows());
                    if (recovered == null)
                    {
                        var msg = "游戏窗口已失效（游戏可能已关闭）。请在桌面端重新选择窗口。";
                        if (lastError != msg)
                        {
                            lastError = msg;
                            BridgeLog.Write(msg);
                            CaptureFailed?.Invoke(msg);
                        }
                        Thread.Sleep(1000);
                        continue;
                    }
                    window = recovered;
                    _hwnd = window.Handle;
                    BridgeLog.Write($"游戏窗口句柄已自动找回: 0x{_hwnd.ToInt64():X}");
                }

                var error = CaptureToPng(out var buffer, out var length);
                if (error == null && buffer != null)
                {
                    if (okFrames == 0) BridgeLog.Write($"截屏首帧成功：{length} 字节");
                    okFrames++;
                    if (consecutiveFail > 0) BridgeLog.Write($"截屏恢复（此前失败 {consecutiveFail} 次）");
                    consecutiveFail = 0;
                    lastError = null;

                    // 同帧去重
                    var hash = Fnv1a(buffer, length);
                    if (!_hasLastFrame || hash != _lastFrameHash)
                    {
                        _lastFrameHash = hash;
                        _hasLastFrame = true;
                        FrameAvailable?.Invoke(buffer, length);
                    }
                    else
                    {
                        skipped++;
                        if (skipped % 60 == 0) BridgeLog.Write($"画面无变化，跳过 {skipped} 帧");
                    }
                }
                else
                {
                    consecutiveFail++;
                    var msg = error ?? "截取失败";
                    if (msg != lastError)
                    {
                        lastError = msg;
                        BridgeLog.Write("截取不可用: " + msg);
                        CaptureFailed?.Invoke(msg);
                    }
                    else if (consecutiveFail % 20 == 0)
                    {
                        BridgeLog.Write($"截取仍不可用（{consecutiveFail} 次）: {msg}");
                    }
                }
            }
            catch (Exception ex)
            {
                consecutiveFail++;
                if (consecutiveFail == 1 || consecutiveFail % 20 == 0)
                    BridgeLog.Write($"截屏异常（{consecutiveFail}）: {ex.Message}");
            }

            while (_running)
            {
                var remaining = _intervalMs - (Environment.TickCount64 - started);
                if (remaining <= 0) break;
                Thread.Sleep((int)Math.Min(20, remaining));
            }
        }
        BridgeLog.Write("抓帧线程退出");
    }

    /// <summary>截取窗口 → PNG。成功返回 null，失败返回原因。</summary>
    private string? CaptureToPng(out byte[]? buffer, out int length)
    {
        buffer = null;
        length = 0;

        if (_hwnd == IntPtr.Zero || !IsWindow(_hwnd))
            return "游戏窗口已关闭，请重新选择窗口";

        if (!IsWindowVisible(_hwnd))
            return "游戏窗口不可见（已隐藏），请把窗口显示出来";

        if (IsIconic(_hwnd))
            return "游戏窗口处于最小化状态，无法截取；请先恢复窗口再截屏";

        // 真实边框（优先 DWM，排除阴影）
        var frame = new RECT();
        var dwmOk = DwmGetWindowAttribute(_hwnd, DWMWA_EXTENDED_FRAME_BOUNDS,
            out frame, Marshal.SizeOf<RECT>()) == 0;
        if (!dwmOk || frame.Right <= frame.Left || frame.Bottom <= frame.Top)
        {
            if (!GetWindowRect(_hwnd, out frame)) return "无法获取窗口尺寸";
        }

        var frameW = frame.Right - frame.Left;
        var frameH = frame.Bottom - frame.Top;
        if (frameW <= 0 || frameH <= 0) return "窗口尺寸为 0";

        // 整窗位图（32bppRgb 避免 alpha=0 导致全透明）
        if (_fullBitmap == null || _fullBitmap.Width != frameW || _fullBitmap.Height != frameH)
        {
            _fullBitmap?.Dispose();
            _fullBitmap = new Bitmap(frameW, frameH, PixelFormat.Format32bppRgb);
        }

        // 1) 先试 PrintWindow
        var printed = false;
        using (var g = Graphics.FromImage(_fullBitmap))
        {
            var hdc = g.GetHdc();
            try { printed = PrintWindow(_hwnd, hdc, PW_RENDERFULLCONTENT); }
            finally { g.ReleaseHdc(hdc); }
        }

        // 2) 失败或黑屏 → 屏幕拷贝（要求窗口在前台）
        var usedScreenCopy = false;
        if (!printed || IsNearlyBlank(_fullBitmap))
        {
            if (GetForegroundWindow() != _hwnd && _lastUsedScreenCopy != true)
                BridgeLog.Write("注意：游戏窗口不在前台，屏幕拷贝可能截到其他窗口");

            try
            {
                using var g = Graphics.FromImage(_fullBitmap);
                g.CopyFromScreen(frame.Left, frame.Top, 0, 0,
                    new Size(frameW, frameH), CopyPixelOperation.SourceCopy);
                usedScreenCopy = true;
                if (_lastUsedScreenCopy != true)
                    BridgeLog.Write("已切换到屏幕拷贝模式（请保持游戏窗口在前台、未被遮挡）");
                _lastUsedScreenCopy = true;
            }
            catch (Exception ex)
            {
                return "截取失败（PrintWindow 与屏幕拷贝均不可用）: " + ex.Message;
            }
        }
        else if (_lastUsedScreenCopy == true)
        {
            BridgeLog.Write("已恢复 PrintWindow 模式");
            _lastUsedScreenCopy = false;
        }

        // 3) 客户区裁剪（合理性校验）
        var outX = 0; var outY = 0; var outW = frameW; var outH = frameH;
        if (GetClientRect(_hwnd, out var client))
        {
            var clientW = client.Right - client.Left;
            var clientH = client.Bottom - client.Top;
            if (clientW > 0 && clientH > 0)
            {
                var pt = new POINT { X = 0, Y = 0 };
                if (ClientToScreen(_hwnd, ref pt))
                {
                    var offX = pt.X - frame.Left;
                    var offY = pt.Y - frame.Top;
                    var plausible = clientW >= frameW * 0.4 && clientH >= frameH * 0.4
                                    && offX >= 0 && offY >= 0
                                    && offX + clientW <= frameW && offY + clientH <= frameH;
                    if (plausible) { outX = offX; outY = offY; outW = clientW; outH = clientH; }
                }
            }
        }

        // 4) 裁到输出位图
        if (_outputBitmap == null || _outputBitmap.Width != outW || _outputBitmap.Height != outH)
        {
            _outputBitmap?.Dispose();
            _outputBitmap = new Bitmap(outW, outH, PixelFormat.Format32bppRgb);
        }
        using (var g = Graphics.FromImage(_outputBitmap))
        {
            g.DrawImage(_fullBitmap,
                new Rectangle(0, 0, outW, outH),
                new Rectangle(outX, outY, outW, outH),
                GraphicsUnit.Pixel);
        }

        // 5) 仍全黑则报错
        if (IsNearlyBlank(_outputBitmap))
        {
            return usedScreenCopy
                ? "截到全黑画面：游戏窗口可能被其他窗口遮挡。请把游戏切到最前面再截屏"
                : "截到全黑画面（常见于全屏独占）。请改为窗口/无边框全屏模式，或让游戏显示在最前";
        }

        // 6) 缩放 + 编码 PNG
        var sendW = outW;
        var sendH = outH;
        if (outW > MaxSendWidth)
        {
            sendW = MaxSendWidth;
            sendH = Math.Max(1, (int)Math.Round(outH * (double)MaxSendWidth / outW));
        }

        Bitmap final = _outputBitmap;
        if (sendW != outW || sendH != outH)
        {
            if (_scaledBitmap == null || _scaledBitmap.Width != sendW || _scaledBitmap.Height != sendH)
            {
                _scaledBitmap?.Dispose();
                _scaledBitmap = new Bitmap(sendW, sendH, PixelFormat.Format32bppRgb);
            }
            using var g = Graphics.FromImage(_scaledBitmap);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(_outputBitmap, new Rectangle(0, 0, sendW, sendH),
                new Rectangle(0, 0, outW, outH), GraphicsUnit.Pixel);
            final = _scaledBitmap;
        }

        _pngStream ??= new MemoryStream(1 << 20);
        _pngStream.SetLength(0);
        final.Save(_pngStream, ImageFormat.Png);
        buffer = _pngStream.GetBuffer();
        length = (int)_pngStream.Length;
        return null;
    }

    private static bool IsNearlyBlank(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        long sampled = 0, nonBlack = 0;
        unsafe
        {
            var p = (byte*)data.Scan0;
            for (var y = 0; y < bmp.Height; y += 4)
            {
                var row = p + y * data.Stride;
                for (var x = 0; x < bmp.Width; x += 4)
                {
                    sampled++;
                    if (row[x * 4] > 10 || row[x * 4 + 1] > 10 || row[x * 4 + 2] > 10) nonBlack++;
                }
            }
        }
        bmp.UnlockBits(data);
        return sampled > 0 && nonBlack < sampled * (1 - BlackRatioThreshold);
    }

    private static ulong Fnv1a(byte[] data, int length)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offset;
        for (var i = 0; i < length; i++) { hash ^= data[i]; hash *= prime; }
        return hash;
    }

    public void Dispose() => Stop();

    private void ReleaseGdiBuffers()
    {
        _fullBitmap?.Dispose();
        _outputBitmap?.Dispose();
        _scaledBitmap?.Dispose();
        _pngStream?.Dispose();
        _fullBitmap = _outputBitmap = _scaledBitmap = null;
        _pngStream = null;
    }

    // ===== Win32 =====
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const uint PW_RENDERFULLCONTENT = 0x2;

    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref POINT p);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }
}
