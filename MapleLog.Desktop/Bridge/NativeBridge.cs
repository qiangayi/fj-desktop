using System;
using System.Buffers;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using MapleLog.Desktop.Native;
using Microsoft.Web.WebView2.Core;

namespace MapleLog.Desktop.Bridge;

/// <summary>
/// 原生桥：
/// 1. 注入脚本覆盖 getDisplayMedia，把原生截屏帧经隐藏 canvas.captureStream 喂给站点；
/// 2. M3：拦截站点 OCR worker 的 predict 请求，改用原生 PP-OCRv6（DirectML）。
/// 页面侧校准/解析/上传逻辑零改动。
/// </summary>
public sealed class NativeBridge : IDisposable
{
    private readonly CoreWebView2 _core;
    private readonly Window _owner;
    private readonly ScreenCapture _capture;
    private readonly PerformanceLog _performance;
    private readonly SettingsStore _settings;
    private readonly DesktopOptions _options;
    private readonly Dispatcher _dispatcher;
    private readonly object _ocrUseLock = new();
    private static readonly string ModelDir = Path.Combine(AppContext.BaseDirectory, "Models");
    private readonly Lazy<OcrEngine?> _ocr = new(LoadOcr);
    private readonly Lazy<Task<string?>> _browserOcrInit = new(() =>
        Task.Run(() => BuildBrowserOcrInit(ModelDir)));
    private int _frameCount;
    private int _postPending;
    private volatile string? _captureId;
    private bool _sharedFrames;
    private long _nextSharedFrame;
    private long _awaitingSharedFrame;
    private long _sharedFrameSentAt;
    private bool _awaitingRgba;
    private int _ocrServed;
    private readonly Widget.WidgetDataProbe _widgetProbe;
    private readonly DispatcherTimer _pageTimer;
    private bool _pageTickPending;
    private readonly DispatcherTimer _widgetVisibilityTimer;
    private Widget.WidgetWindow? _widgetWindow;
    private string? _siteWidgetMarker;
    private (IntPtr Handle, uint BrowserPid, string Marker, int Left, int Top)? _hiddenSiteWidget;
    private bool _widgetDismissed;
    private bool _widgetsClosing;
    private string? _pendingWidgetAction;
    private int _widgetActionVersion;
    private volatile bool _disposed;
    private int _ocrQueueBusy;
    private readonly object _ocrQueueLock = new();
    private readonly LinkedList<OcrJob> _ocrQueue = new();

    /// <summary>启用截图诊断时，保存最近一张采样帧的位置。</summary>
    private static readonly string DebugFramePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MapleLog.Desktop", "last-frame.png");

    /// <summary>从 PNG 的 IHDR 读出宽高（不解码，开销可忽略）。</summary>
    private static (int Width, int Height) PngSize(byte[] png)
    {
        if (png.Length < 24) return (0, 0);
        var w = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        var h = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        return (w, h);
    }

    public NativeBridge(CoreWebView2 core, SettingsStore settings, Window owner)
    {
        _core = core;
        _owner = owner;
        _settings = settings;
        _options = settings.ActiveOptions;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _capture = new ScreenCapture();
        _capture.FrameAvailable += OnFrame;
        _capture.RgbaAvailable += OnRgbaFrame;
        _capture.CaptureFailed += OnCaptureFailed;

        _core.WebMessageReceived += OnWebMessage;
        _core.ContentLoading += OnWidgetDocumentLoading;
        _core.ProcessFailed += OnWidgetProcessFailed;

        _widgetProbe = new Widget.WidgetDataProbe(_core, m => BridgeLog.Write(m));
        _widgetProbe.SnapshotUpdated += OnWidgetSnapshot;
        _pageTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _pageTimer.Tick += PollPage;
        _widgetVisibilityTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _widgetVisibilityTimer.Tick += (_, _) => UpdateWidgetVisibility();

        BridgeLog.Reset();
        _performance = new PerformanceLog(core.Environment, _dispatcher, () => _frameCount);
        BridgeLog.Write($"NativeBridge 初始化完成；有窗口设置={_settings.SelectedWindow != null}");
        if (_settings.SelectedWindow is { } sw)
        {
            BridgeLog.Write($"  已存选择: 0x{sw.Handle.ToInt64():X} \"{sw.Title}\" [{sw.ProcessName}]");
        }

        if (!_options.LazyNativeOcr)
        {
            _ = Task.Run(() =>
            {
                lock (_ocrUseLock)
                    if (!_disposed) _ = _ocr.Value;
            });
        }
        else BridgeLog.Write("原生 OCR 按需加载，等待首次识别");
    }

    /// <summary>在文档创建时注入桥接脚本。返回 Task 以便 await，避免 UI 线程死锁。</summary>
    public async Task InjectScriptAsync()
    {
        var script = _options.LazyBrowserOcr
            ? BridgeScript.Replace("const lazyBrowserOcr = false;", "const lazyBrowserOcr = true;", StringComparison.Ordinal)
            : BridgeScript;
        await _core.AddScriptToExecuteOnDocumentCreatedAsync(script);
        // 小组件实时统计与结束记录检查
        await _widgetProbe.InjectAsync();
        if (!_disposed) _pageTimer.Start();
    }

    // 主窗口被游戏覆盖时 WebView2 可将 JS 计时器节流至每分钟一次。
    // 保持一次只有一个在途请求，浏览器卡顿时不积压轮询。
    private async void PollPage(object? sender, EventArgs args)
    {
        if (_pageTickPending || _disposed || _widgetsClosing) return;
        _pageTickPending = true;
        try
        {
            if (!IsCaptureSite(_core.Source)) return;
            var marker = _widgetWindow?.IsVisible == true && _hiddenSiteWidget is { } pip &&
                IsSiteWidgetWindow(pip.Handle, pip.BrowserPid, pip.Marker) &&
                GetWindowRect(pip.Handle, out var rect) && IsOffscreen(rect) ? pip.Marker : null;
            await _core.ExecuteScriptAsync($"window.__mapleWidgetTick?.({JsonSerializer.Serialize(marker)})");
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or OperationCanceledException)
        {
            if (!_disposed) BridgeLog.Write($"网页采样暂不可用：{ex.GetType().Name}");
        }
        finally { _pageTickPending = false; }
    }

    // ==================== OCR 引擎加载 ====================

    // 仅在后台 OCR 队列或显式预热时调用。失败也只尝试一次，让网页 Worker 接续。
    private static OcrEngine? LoadOcr()
    {
        BridgeLog.Write($"开始加载原生 OCR，模型目录={ModelDir}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var ocr = new OcrEngine(ModelDir);
            if (!ocr.IsReady)
            {
                BridgeLog.Write("原生 OCR 加载失败: " + ocr.LoadError);
                ocr.Dispose();
                return null;
            }
            BridgeLog.Write($"原生 OCR 就绪：字典 {ocr.DictSize} 字符，加载 {sw.ElapsedMilliseconds}ms");
            return ocr;
        }
        catch (Exception ex)
        {
            BridgeLog.Write("原生 OCR 初始化异常: " + ex);
            return null;
        }
    }

    // init 只需要网页协议的元数据。模型文件不存在或首次加载已失败时直接使用网页 Worker。
    private async Task ReplyOcrInitAsync(string id)
    {
        var config = await _browserOcrInit.Value;
        if (_disposed || !IsCaptureSite(_core.Source)) return;
        if (_ocr.IsValueCreated && _ocr.Value == null) config = null;
        Reply(new { type = "ocrInitProbeResult", id, config });
    }

    private static string? BuildBrowserOcrInit(string modelDir)
    {
        try
        {
            if (!OcrEngine.HasModels(modelDir)) return null;
            var dict = OcrEngine.ReadBrowserCharDict(modelDir);
            if (dict.Count != 18709 || dict.Contains("")) return null;

            // 网页 tiny 检测器的协议元数据。原生推理仍沿用原来的 small 检测器。
            return JsonSerializer.Serialize(new
            {
                det = new
                {
                    resizeLong = 960, limitType = "max", maxSideLimit = 4000,
                    normalize = new { mean = new[] { 0.485, 0.456, 0.406 }, std = new[] { 0.229, 0.224, 0.225 }, scale = 1.0 / 255 },
                    postprocess = new { thresh = 0.2, boxThresh = 0.4, maxCandidates = 3000, unclipRatio = 1.4 }
                },
                rec = new { imageShape = new[] { 3, 48, 320 }, charDict = dict }
            });
        }
        catch (Exception ex)
        {
            BridgeLog.Write("网页 OCR 配置不可用: " + ex.Message);
            return null;
        }
    }

    // ==================== 页面消息 ====================

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? raw = null;
        try { raw = e.TryGetWebMessageAsString(); } catch { }
        if (string.IsNullOrEmpty(raw))
        {
            try { raw = e.WebMessageAsJson; } catch { }
        }
        if (string.IsNullOrEmpty(raw)) return;

        JsonElement msg;
        try { msg = JsonSerializer.Deserialize<JsonElement>(raw); }
        catch { return; }
        if (msg.ValueKind != JsonValueKind.Object) return;
        if (!msg.TryGetProperty("type", out var typeProp)) return;
        var type = typeProp.GetString();

        switch (type)
        {
            case "startCapture":
                if (IsCaptureSite(e.Source) && ReadCaptureId(msg) is { } startedId)
                    HandleStart(startedId, msg.TryGetProperty("sharedFrames", out var shared) &&
                        shared.ValueKind == JsonValueKind.True, ReadFrameRate(msg) ?? 0.5);
                break;
            case "setCaptureRate":
                if (IsCaptureSite(e.Source) && ReadCaptureId(msg) is { } rateId &&
                    rateId == _captureId && ReadFrameRate(msg) is { } fps)
                {
                    _capture.SetFrameRate(fps);
                    _performance.SetTarget(fps);
                }
                break;
            case "stopCapture":
                if (IsCaptureSite(e.Source) && ReadCaptureId(msg) is { } stoppedId && stoppedId == _captureId)
                {
                    StopCapture();
                    Reply(new { type = "captureStopped", captureId = stoppedId, ok = true });
                }
                break;
            case "sharedFrameDone":
                if (IsCaptureSite(e.Source) && msg.TryGetProperty("id", out var id) &&
                    id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var frameId) &&
                    frameId != 0 && frameId == _awaitingSharedFrame)
                {
                    _awaitingSharedFrame = 0;
                    if (!msg.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
                    {
                        if (_awaitingRgba)
                        {
                            _capture.RequestRgba = false;
                            BridgeLog.Write("网页绘制 RGBA 失败，下一帧改用 PNG");
                        }
                        else _sharedFrames = false;
                    }
                }
                break;
            case "listWindows":
            {
                var wins = WindowEnumerator.ListVisibleWindows();
                BridgeLog.Write($"列出窗口 {wins.Count} 个");
                Reply(new
                {
                    type = "windowList",
                    windows = wins.ConvertAll(w => new
                    {
                        handle = w.Handle.ToInt64(),
                        title = w.Title,
                        process = w.ProcessName
                    })
                });
                break;
            }
            case "setWindow":
                if (IsCaptureSite(e.Source) && msg.TryGetProperty("handle", out var h) &&
                    h.ValueKind == JsonValueKind.Number && h.TryGetInt64(out var handle))
                {
                    var window = WindowEnumerator.ListVisibleWindows().Find(w => w.Handle.ToInt64() == handle);
                    var saved = window != null && _settings.SetSelected(window);
                    if (window != null)
                        BridgeLog.Write($"页面设置窗口: 0x{handle:X} {window.Display}");
                    Reply(new { type = "windowSet", ok = window != null, saved });
                }
                break;
            case "debug":
                if (msg.TryGetProperty("msg", out var dm)) BridgeLog.Write("页面调试: " + dm.GetString());
                break;
            case "widgetData":
                if (IsCaptureSite(e.Source)) _widgetProbe.HandleMessage(msg);
                break;
            case "widgetUnavailable":
                if (IsCaptureSite(e.Source)) ResetWidget();
                break;
            case "ocrRequest":
                if (IsCaptureSite(e.Source)) HandleOcrRequest(msg);
                break;
            case "ocrInitProbe":
                if (_options.LazyBrowserOcr && IsCaptureSite(e.Source) &&
                    msg.TryGetProperty("id", out var probeId) && probeId.ValueKind == JsonValueKind.String)
                {
                    _ = ReplyOcrInitAsync(probeId.GetString()!);
                }
                break;
            case "ocrCancel":
                if (msg.TryGetProperty("jobId", out var cancelled) && cancelled.ValueKind == JsonValueKind.String)
                {
                    var cancelledId = cancelled.GetString();
                    lock (_ocrQueueLock)
                    {
                        var job = _ocrQueue.First;
                        while (job != null && job.Value.Id != cancelledId) job = job.Next;
                        if (job != null) _ocrQueue.Remove(job);
                    }
                }
                break;
        }
    }

    /// <summary>
    /// 小组件快照更新（WebView2 UI 线程）。
    /// </summary>
    private void OnWidgetSnapshot(Widget.WidgetSnapshot snap, string marker)
    {
        if (_disposed || _widgetsClosing || _widgetDismissed) return;

        if (_pendingWidgetAction != null)
        {
            var expected = _pendingWidgetAction switch
            {
                "start" or "resume" => "pause",
                "pause" => "resume",
                "stop" => "start",
                _ => null
            };
            if (snap.PrimaryAction == expected) ClearWidgetAction();
        }

        _widgetWindow?.Apply(snap, _pendingWidgetAction != null);
        if (_siteWidgetMarker != marker)
        {
            _siteWidgetMarker = marker;
            UpdateWidgetVisibility();
            _widgetVisibilityTimer.Start();
        }
    }

    private void UpdateWidgetVisibility()
    {
        if (_siteWidgetMarker is not { } marker || _disposed || _widgetsClosing || _widgetDismissed) return;
        if (!HideOwnedSiteWidget(marker))
        {
            _widgetWindow?.Close();
            return;
        }
        if (_widgetWindow != null) return;

        var widget = new Widget.WidgetWindow { Owner = _owner };
        widget.ActionRequested += SendWidgetAction;
        widget.CloseRequested += CloseSiteWidget;
        widget.Closed += (_, _) => _widgetWindow = null;
        widget.Apply(_widgetProbe.Current, _pendingWidgetAction != null);
        _widgetWindow = widget;
        widget.Show();
    }

    private async void SendWidgetAction(string action)
    {
        if (_disposed || _widgetWindow == null || _pendingWidgetAction != null) return;
        _pendingWidgetAction = action;
        var request = ++_widgetActionVersion;
        _widgetWindow.Apply(_widgetProbe.Current, actionPending: true);
        _widgetWindow.SetActionFeedback("正在执行…");
        try
        {
            var script = $"window.__mapleWidgetAction?.({JsonSerializer.Serialize(action)})";
            var result = await _core.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(5));
            if (request != _widgetActionVersion) return;
            if (result == "true")
            {
                await Task.Delay(TimeSpan.FromSeconds(12));
                if (request != _widgetActionVersion) return;
                CompleteWidgetAction("状态未更新，请在主页面确认");
                return;
            }

            CompleteWidgetAction("操作当前不可用");
        }
        catch (Exception ex)
        {
            BridgeLog.Write($"小组件操作 {action} 失败: {ex.Message}");
            if (request == _widgetActionVersion) CompleteWidgetAction("操作失败，请在主页面重试");
        }
    }

    private void ClearWidgetAction()
    {
        if (_pendingWidgetAction == null) return;
        _pendingWidgetAction = null;
        _widgetActionVersion++;
        _widgetWindow?.SetActionFeedback(null);
    }

    private void CompleteWidgetAction(string feedback)
    {
        ClearWidgetAction();
        _widgetWindow?.Apply(_widgetProbe.Current, actionPending: false);
        _widgetWindow?.SetActionFeedback(feedback);
    }

    private async void CloseSiteWidget()
    {
        _widgetDismissed = true;
        _widgetVisibilityTimer.Stop();
        ClearWidgetAction();
        var hidden = _hiddenSiteWidget;
        if (!await TryCloseSiteWidgetAsync() && _hiddenSiteWidget == hidden)
            RestoreOwnedSiteWidget();
    }

    public async Task CloseWidgetsAsync()
    {
        _widgetsClosing = true;
        _widgetVisibilityTimer.Stop();
        ClearWidgetAction();
        _widgetWindow?.Close();
        await TryCloseSiteWidgetAsync();
    }

    private async Task<bool> TryCloseSiteWidgetAsync()
    {
        try
        {
            const string script = "(() => { const pip = window.documentPictureInPicture?.window;" +
                                  " if (!pip || pip.closed) return true; pip.close(); return pip.closed; })()";
            return await _core.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(2)) == "true";
        }
        catch (Exception ex)
        {
            BridgeLog.Write($"关闭站点小组件失败: {ex.Message}");
            return false;
        }
    }

    private void OnWidgetDocumentLoading(object? sender, CoreWebView2ContentLoadingEventArgs e)
    {
        StopCapture();
        lock (_ocrQueueLock) { _ocrQueue.Clear(); }
        ResetWidget();
    }

    private void OnWidgetProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or
            CoreWebView2ProcessFailedKind.RenderProcessExited)
        {
            StopCapture();
            ResetWidget();
        }
    }

    private void ResetWidget()
    {
        _widgetDismissed = false;
        _siteWidgetMarker = null;
        _widgetVisibilityTimer.Stop();
        ClearWidgetAction();
        _widgetProbe.Reset();
        _widgetWindow?.Close();
        RestoreOwnedSiteWidget();
    }

    private const uint MoveWithoutActivating = 0x0001 | 0x0004 | 0x0010;
    private const int OffscreenPosition = -32000;

    private bool HideOwnedSiteWidget(string marker)
    {
        var browserPid = _core.BrowserProcessId;
        if (browserPid == 0) return false;

        if (_hiddenSiteWidget is { } hidden && hidden.Marker == marker &&
            IsSiteWidgetWindow(hidden.Handle, browserPid, marker))
            return MoveSiteWidgetOffscreen(hidden.Handle);

        RestoreOwnedSiteWidget();

        var candidate = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || !IsSiteWidgetWindow(hwnd, browserPid, marker)) return true;
            candidate = hwnd;
            return false;
        }, IntPtr.Zero);

        if (candidate == IntPtr.Zero || !GetWindowRect(candidate, out var bounds)) return false;

        _hiddenSiteWidget = (candidate, browserPid, marker, bounds.Left, bounds.Top);
        return MoveSiteWidgetOffscreen(candidate);
    }

    private static bool MoveSiteWidgetOffscreen(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var bounds)) return false;
        if (IsOffscreen(bounds)) return true;
        return SetWindowPos(hwnd, IntPtr.Zero, OffscreenPosition, OffscreenPosition, 0, 0, MoveWithoutActivating) &&
            GetWindowRect(hwnd, out bounds) && IsOffscreen(bounds);
    }

    // Chromium 可能把 -32000 修正为虚拟桌面外的其他坐标。按实际相交区域判断，
    // 避免对已经隐藏的窗口反复移动。只有带本实例随机标记的窗口会进入此路径。
    private static bool IsOffscreen(WindowBounds bounds) =>
        bounds.Right <= GetSystemMetrics(76) || bounds.Bottom <= GetSystemMetrics(77);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index); // SM_XVIRTUALSCREEN / SM_YVIRTUALSCREEN

    private void RestoreOwnedSiteWidget()
    {
        if (_hiddenSiteWidget is not { } hidden) return;
        _hiddenSiteWidget = null;
        if (IsSiteWidgetWindow(hidden.Handle, hidden.BrowserPid, hidden.Marker) &&
            GetWindowRect(hidden.Handle, out var bounds) && IsOffscreen(bounds))
            SetWindowPos(hidden.Handle, IntPtr.Zero, hidden.Left, hidden.Top, 0, 0, MoveWithoutActivating);
    }

    private static bool IsSiteWidgetWindow(IntPtr hwnd, uint browserPid, string marker)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != browserPid) return false;

        var className = new StringBuilder(64);
        GetClassName(hwnd, className, className.Capacity);
        if (className.ToString() != "Chrome_WidgetWin_1") return false;

        var title = new StringBuilder(GetWindowTextLength(hwnd) + 1);
        GetWindowText(hwnd, title, title.Capacity);
        return title.ToString().EndsWith(marker, StringComparison.Ordinal);
    }

    private delegate bool EnumProc(IntPtr hwnd, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc callback, IntPtr data);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder result, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder result, int capacity);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out WindowBounds bounds);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowBounds { public int Left, Top, Right, Bottom; }

    private static string? ReadCaptureId(JsonElement msg) =>
        msg.TryGetProperty("captureId", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString() : null;

    private static double? ReadFrameRate(JsonElement msg) =>
        msg.TryGetProperty("fps", out var fps) && fps.ValueKind == JsonValueKind.Number &&
        fps.TryGetDouble(out var value) && double.IsFinite(value) && value > 0 ? value : null;

    private void StopCapture()
    {
        _captureId = null;
        _sharedFrames = false;
        _awaitingSharedFrame = 0;
        _capture.Stop();
        _performance.StopCapture();
        _capture.RequestRgba = false;
    }

    private void HandleStart(string captureId, bool sharedFrames, double fps)
    {
        if (_disposed || captureId.Length == 0 || captureId == _captureId) return;
        StopCapture();
        BridgeLog.Write($"收到 startCapture；有窗口设置={_settings.SelectedWindow != null}");
        if (_settings.SelectedWindow == null)
        {
            Reply(new { type = "captureStarted", captureId, ok = false, error = "未选择游戏窗口，请先在桌面端列表中选择冒险岛窗口并点『选定游戏窗口』" });
            return;
        }
        try
        {
            var window = _settings.RestoreSelection(WindowEnumerator.ListVisibleWindows());
            if (window == null)
            {
                Reply(new { type = "captureStarted", captureId, ok = false, error = "无法确认上次选定的窗口，请确认游戏已打开，或在桌面端重新选定窗口。" });
                return;
            }

            BridgeLog.Write($"  -> 启动截屏 hwnd=0x{window.Handle.ToInt64():X} title=\"{window.Title}\"");
            _sharedFrames = sharedFrames;
            _capture.RequestRgba = sharedFrames && _settings.ActiveOptions.UseRgba;
            _captureId = captureId;
            _capture.SetFrameRate(fps);
            _performance.StartCapture(fps);
            _capture.Start(window);
            Reply(new { type = "captureStarted", captureId, ok = true });
        }
        catch (Exception ex)
        {
            StopCapture();
            BridgeLog.Write("  -> 启动失败: " + ex.Message);
            Reply(new { type = "captureStarted", captureId, ok = false, error = ex.Message });
        }
    }

    private static bool IsCaptureSite(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.IdnHost.Equals("fj.need.run", StringComparison.OrdinalIgnoreCase);

    private void OnFrame(byte[] buffer, int length) => QueueFrame(buffer, length, null);

    private void OnRgbaFrame(RustCapture rust) => QueueFrame(null, 0, rust);

    private async void QueueFrame(byte[]? buffer, int length, RustCapture? rust)
    {
        _performance.CountFrame();
        var captureId = _captureId;
        if (_disposed || captureId == null || Interlocked.CompareExchange(ref _postPending, 1, 0) != 0) return;

        byte[]? copy = null;
        try
        {
            int width = 0, height = 0;
            if (rust != null)
            {
                width = checked((int)rust.Width);
                height = checked((int)rust.Height);
                length = checked(width * height * 4);
                if (length == 0) return;
            }
            // 派发前同步取走像素。RGBA 直接从 Rust 写入池化数组，不分配整帧托管数组。
            copy = ArrayPool<byte>.Shared.Rent(length);
            if (rust != null)
            {
                if (!rust.TryCopyRgba(copy, length)) return;
            }
            else buffer.AsSpan(0, length).CopyTo(copy);
            await _dispatcher.InvokeAsync(() => PostFrame(copy, length, captureId, width, height),
                DispatcherPriority.Background);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (rust != null && captureId == _captureId) _capture.RequestRgba = false;
            BridgeLog.Write("推帧失败: " + ex.Message);
        }
        finally
        {
            if (copy != null) ArrayPool<byte>.Shared.Return(copy);
            Interlocked.Exchange(ref _postPending, 0);
        }
    }

    private void PostFrame(byte[] buffer, int length, string captureId, int width, int height)
    {
        if (_disposed || captureId != _captureId || !IsCaptureSite(_core.Source)) return;
        var rgba = width > 0;
        if (rgba && !_capture.RequestRgba) return;
        if (_awaitingSharedFrame != 0)
        {
            if (Environment.TickCount64 - _sharedFrameSentAt < 2000) return;
            _awaitingSharedFrame = 0;
            _sharedFrames = false;
            _capture.RequestRgba = false;
            BridgeLog.Write("共享帧等待超时，回退 Base64 传输");
        }

        if (_sharedFrames)
        {
            try
            {
                using var shared = _core.Environment.CreateSharedBuffer((ulong)length);
                using (var stream = shared.OpenStream()) stream.Write(buffer, 0, length);
                var frameId = ++_nextSharedFrame;
                var metadata = JsonSerializer.Serialize(new
                {
                    type = "captureFrame", id = frameId, captureId,
                    format = rgba ? "rgba" : "png", width, height
                });
                _core.PostSharedBufferToScript(shared, CoreWebView2SharedBufferAccess.ReadOnly, metadata);
                _awaitingSharedFrame = frameId;
                _awaitingRgba = rgba;
                _sharedFrameSentAt = Environment.TickCount64;
            }
            catch (Exception ex)
            {
                _sharedFrames = false;
                _capture.RequestRgba = false;
                BridgeLog.Write("共享帧不可用，回退 Base64 传输: " + ex.Message);
            }
        }

        if (!_sharedFrames)
        {
            // Base64 通道只认 PNG，跳过已经在途的原始帧。
            if (rgba) return;
            var prefix = "{\"type\":\"frame\",\"captureId\":" + JsonSerializer.Serialize(captureId) + ",\"data\":\"";
            const string suffix = "\"}";
            var encodedLength = ((length + 2) / 3) * 4;
            var json = string.Create(prefix.Length + encodedLength + suffix.Length, (buffer, length, prefix),
                static (destination, frame) =>
                {
                    frame.prefix.AsSpan().CopyTo(destination);
                    Convert.TryToBase64Chars(frame.buffer.AsSpan(0, frame.length), destination[frame.prefix.Length..], out var written);
                    suffix.AsSpan().CopyTo(destination[(frame.prefix.Length + written)..]);
                });
            _core.PostWebMessageAsJson(json);
        }

        _frameCount++;
        if (_frameCount == 1 || _frameCount % 40 == 0)
        {
            var (w, h) = rgba ? (width, height) : PngSize(buffer);
            BridgeLog.Write($"已推送 {_frameCount} 帧，当前 {w}x{h}，{(rgba ? "RGBA" : "PNG")} {length} 字节，{(_sharedFrames ? "共享内存" : "Base64")}");
        }

        if (!rgba && _options.SaveDiagnosticImages && (_frameCount <= 3 || _frameCount % 60 == 0))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DebugFramePath)!);
                using var fs = File.Create(DebugFramePath);
                fs.Write(buffer, 0, length);
            }
            catch { }
        }
    }

    /// <summary>截取不可用（最小化/黑屏）时明确告知页面。</summary>
    private void OnCaptureFailed(string message)
    {
        var captureId = _captureId;
        void Do()
        {
            if (_disposed || captureId == null || captureId != _captureId) return;
            BridgeLog.Write("上报页面错误: " + message);
            Reply(new { type = "captureStarted", captureId, ok = false, error = message });
        }
        try
        {
            if (_dispatcher.CheckAccess()) Do();
            else _dispatcher.BeginInvoke(new Action(Do));
        }
        catch { }
    }

    // ==================== M3：服务站点的 OCR 请求 ====================

    /// <summary>
    /// 页面把站点 OCR 请求转给原生。图片是 base64 PNG；
    /// 原生跑 PP-OCRv6，返回与站点 worker 同形状的 payload。
    /// jobId 是页面侧全局唯一 ID（与站点 requestId 解耦），原样回传用于配对。
    /// </summary>
    private void HandleOcrRequest(JsonElement msg)
    {
        var jobId = msg.TryGetProperty("jobId", out var rid) && rid.ValueKind == JsonValueKind.String
            ? rid.GetString() : null;
        if (string.IsNullOrEmpty(jobId)) return;
        if (!msg.TryGetProperty("images", out var imgs) || imgs.ValueKind != JsonValueKind.Array ||
            imgs.GetArrayLength() == 0)
        {
            ReplyOcrFailure(jobId, "缺少 OCR 图片");
            return;
        }

        var payloads = new List<(int W, int H, string B64)>();
        foreach (var im in imgs.EnumerateArray())
        {
            var w = im.TryGetProperty("w", out var ew) ? ew.GetInt32() : 0;
            var h = im.TryGetProperty("h", out var eh) ? eh.GetInt32() : 0;
            var b64 = im.TryGetProperty("b64", out var eb) ? eb.GetString() ?? "" : "";
            payloads.Add((w, h, b64));
        }

        // ===== 优化 1：请求去重 =====
        // 挂机时画面大部分时间静止，站点仍每秒多次送图。
        // 对整张图算 FNV 哈希：与上次完全相同 → 直接复用上次结果，不跑 OCR。
        var requestHash = ComputeRequestHash(payloads);
        lock (_ocrResultCacheLock)
        {
            if (_lastRequestHash == requestHash && _lastResultJson != null)
            {
                _ocrDedupHits++;
                if (_ocrDedupHits <= 3 || _ocrDedupHits % 100 == 0)
                    BridgeLog.Write($"OCR 去重命中 #{_ocrDedupHits}（画面未变化，复用上次结果）");
                ReplyOcrSuccess(jobId, _lastResultJson);
                return;
            }
        }

        // 串行推理，限制等待队列。淘汰的请求也要通知网页释放资源。
        OcrJob? dropped = null;
        lock (_ocrQueueLock)
        {
            if (_ocrQueue.Count == 4)
            {
                dropped = _ocrQueue.First!.Value;
                _ocrQueue.RemoveFirst();
            }
            _ocrQueue.AddLast(new OcrJob(jobId, payloads, requestHash));
        }
        if (dropped != null) ReplyOcrFailure(dropped.Id, "原生 OCR 队列繁忙");
        DrainOcrQueue();
    }

    private static ulong ComputeRequestHash(List<(int W, int H, string B64)> payloads)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offset;
        foreach (var (w, h, b64) in payloads)
        {
            hash = (hash ^ (uint)w) * prime;
            hash = (hash ^ (uint)h) * prime;
            hash = (hash ^ (uint)b64.Length) * prime;
            foreach (var c in b64)
            {
                hash ^= c;
                hash *= prime;
            }
        }
        return hash;
    }

    private ulong _lastRequestHash;
    private string? _lastResultJson;
    private int _ocrDedupHits;
    private readonly object _ocrResultCacheLock = new();

    /// <summary>串行处理 OCR 请求，保证同一时刻只有一个识别任务。</summary>
    private void DrainOcrQueue()
    {
        if (Interlocked.CompareExchange(ref _ocrQueueBusy, 1, 0) != 0) return;

        Task.Run(() =>
        {
            try
            {
                while (true)
                {
                    OcrJob? job;
                    lock (_ocrQueueLock)
                    {
                        if (_ocrQueue.Count == 0) break;
                        job = _ocrQueue.First!.Value;
                        _ocrQueue.RemoveFirst();
                    }
                    lock (_ocrUseLock)
                    {
                        if (_disposed) break;
                        ProcessOcrJob(job);
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _ocrQueueBusy, 0);
                bool more;
                lock (_ocrQueueLock) { more = _ocrQueue.Count > 0; }
                if (more) DrainOcrQueue();
            }
        });
    }

    private void ProcessOcrJob(OcrJob job)
    {
        try
        {
            var results = new List<object>();
            var sw = System.Diagnostics.Stopwatch.StartNew();

            foreach (var (w, h, b64) in job.Images)
            {
                if (string.IsNullOrEmpty(b64))
                {
                    results.Add(new
                    {
                        image = new { width = w, height = h },
                        items = Array.Empty<object>(),
                        metrics = new { detMs = 0, recMs = 0, totalMs = 0, detectedBoxes = 0, recognizedCount = 0 },
                        runtime = NativeRuntimeInfo()
                    });
                    continue;
                }

                var png = Convert.FromBase64String(b64);
                using var ms = new MemoryStream(png);
                using var bmp = new Bitmap(ms);
                var ocr = _ocr.Value;
                if (_disposed) return;
                if (ocr == null)
                {
                    ReplyOcrFailure(job.Id, "原生 OCR 加载失败");
                    return;
                }
                var items = ocr.Recognize(bmp);

                // 诊断：记录站点送来识别的图片尺寸与识别文字
                if (_ocrServed < 6 || _ocrServed % 40 == 0)
                {
                    var joined = string.Join(" | ", items.Select(x => $"{x.Text}({x.Score:F2})").Take(8));
                    BridgeLog.Write($"    识别 {w}x{h} -> {joined}");
                    // 前 3 次把图片落盘，便于人工核对
                    if (_options.SaveDiagnosticImages && _ocrServed <= 3)
                    {
                        try
                        {
                            var dir = Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                "MapleLog.Desktop", "ocr-samples");
                            Directory.CreateDirectory(dir);
                            File.WriteAllBytes(Path.Combine(dir, $"ocr-{_ocrServed}-{w}x{h}.png"), png);
                        }
                        catch { }
                    }
                }

                results.Add(new
                {
                    image = new { width = w, height = h },
                    items = items.Select(it => new
                    {
                        // 站点 poly 是四点数组（左上→右上→右下→左下），由矩形转换而来
                        poly = new[]
                        {
                            new[] { it.Box[0], it.Box[1] },
                            new[] { it.Box[2], it.Box[1] },
                            new[] { it.Box[2], it.Box[3] },
                            new[] { it.Box[0], it.Box[3] }
                        },
                        text = it.Text,
                        score = it.Score
                    }).ToArray(),
                    metrics = new
                    {
                        detMs = 0,
                        recMs = 0,
                        totalMs = sw.ElapsedMilliseconds,
                        detectedBoxes = items.Count,
                        recognizedCount = items.Count
                    },
                    runtime = NativeRuntimeInfo()
                });
            }

            var json = JsonSerializer.Serialize(results);
            _ocrServed++;

            // 缓存本次结果（供去重命中时复用）
            lock (_ocrResultCacheLock)
            {
                _lastRequestHash = job.RequestHash;
                _lastResultJson = json;
            }

            if (_ocrServed <= 5 || _ocrServed % 40 == 0)
            {
                var sb = new StringBuilder();
                foreach (var (w0, h0, _) in job.Images) sb.Append($"[{w0}x{h0}]");
                BridgeLog.Write($"【原生OCR服务 #{_ocrServed}】{results.Count} 张图 {sb}，总耗 {sw.ElapsedMilliseconds}ms");
            }

            ReplyOcrSuccess(job.Id, json);
        }
        catch (Exception ex)
        {
            BridgeLog.Write("原生 OCR 服务失败: " + ex.Message);
            ReplyOcrFailure(job.Id, ex.Message);
        }
    }

    private static int items0(List<object> results) => 0;

    private object NativeRuntimeInfo() => new
    {
        requestedBackend = "native",
        detProvider = "onnxruntime-directml",
        recProvider = "onnxruntime-directml",
        webgpuAvailable = false
    };

    private void ReplyOcrSuccess(string jobId, string payloadJson)
    {
        void Do()
        {
            try
            {
                var js = "window.__mapleOcrResult && window.__mapleOcrResult(" +
                         JsonSerializer.Serialize(jobId) + ",true," +
                         JsonSerializer.Serialize(payloadJson) + ")";
                _ = _core.ExecuteScriptAsync(js);
            }
            catch (Exception ex) { BridgeLog.Write("回传 OCR 结果失败: " + ex.Message); }
        }
        if (_dispatcher.CheckAccess()) Do();
        else _dispatcher.BeginInvoke(new Action(Do));
    }

    private void ReplyOcrFailure(string jobId, string error)
    {
        void Do()
        {
            try
            {
                var js = "window.__mapleOcrResult && window.__mapleOcrResult(" +
                         JsonSerializer.Serialize(jobId) + ",false,null," +
                         JsonSerializer.Serialize(error) + ")";
                _ = _core.ExecuteScriptAsync(js);
            }
            catch { }
        }
        if (_dispatcher.CheckAccess()) Do();
        else _dispatcher.BeginInvoke(new Action(Do));
    }

    private sealed record OcrJob(string Id, List<(int W, int H, string B64)> Images, ulong RequestHash);

    private void Reply(object obj)
    {
        try { _core.PostWebMessageAsJson(JsonSerializer.Serialize(obj)); }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pageTimer.Stop();
        _pageTimer.Tick -= PollPage;
        lock (_ocrQueueLock) { _ocrQueue.Clear(); }
        _widgetProbe.SnapshotUpdated -= OnWidgetSnapshot;
        ResetWidget();
        _capture.Dispose();
        _performance.Dispose();
        _core.WebMessageReceived -= OnWebMessage;
        _core.ContentLoading -= OnWidgetDocumentLoading;
        _core.ProcessFailed -= OnWidgetProcessFailed;
        // 和首轮加载及推理互斥。关闭未使用识别的窗口不能触发 Lazy 初始化。
        _ = Task.Run(() =>
        {
            lock (_ocrUseLock)
                if (_ocr.IsValueCreated) _ocr.Value?.Dispose();
        });
    }

    // ==================== 注入脚本 ====================
    // 1) 覆盖 getDisplayMedia → 原生截屏流；
    // 2) hook Worker：只接管 worker-entry（ONNX 推理），把 predict 请求转给原生；
    //    辅助 worker（layout/automatic-preset）保持原样。
    private const string BridgeScript = @"
(function(){
  if (window.__mapleHooked) return; window.__mapleHooked = true;
  const webview = window.chrome?.webview;
  const canReceiveSharedFrames = window.top === window && typeof webview?.releaseBuffer === 'function';
  let capture = null;

  // 普通识别和事件采样各自初始化。保留网页明确保存的采样率（包括 30），不限制后续调速。
  const performanceKey = 'maple-log:performance';
  if (webview && window.top === window && location.origin === 'https://fj.need.run') {
    try {
      const marker = 'maple-log:desktop-medium-v1';
      const pref = JSON.parse(localStorage.getItem(performanceKey));
      if (pref === null || pref?.version === 1) {
        const next = pref ? {...pref} : {version:1, tier:'medium'};
        if (!localStorage.getItem(marker) && next.tier === 'default') next.tier = 'medium';
        if (next.eventCaptureFps == null) next.eventCaptureFps = 20;
        if (pref?.tier !== next.tier || pref?.eventCaptureFps !== next.eventCaptureFps)
          localStorage.setItem(performanceKey, JSON.stringify(next));
        localStorage.setItem(marker, '1');
      }
    } catch (e) {} // 禁用存储或站点格式变化时仍可共享。
  }

  function frameRate(rate) {
    const valid = n => Number.isFinite(n) && n > 0;
    const fps = [rate, rate?.exact, rate?.ideal, rate?.max, rate?.min].find(valid);
    if (fps === undefined) return null;
    return Math.max(0.25, Math.min(30, fps, valid(rate?.max) ? rate.max : 30));
  }

  function setRate(session, fps) {
    if (capture !== session || fps === null || fps === session.fps) return;
    webview.postMessage(JSON.stringify({type:'setCaptureRate', captureId:session.id, fps}));
    session.fps = fps;
  }

  // 当前站点的档位修改不一定触发 applyConstraints。仅在统计档位控制采集时
  // 跟随站点自己的配置，独立的高频事件请求仍由站点合并后传入。
  function observeTier(session) {
    const app = window.Pinia?.getActivePinia?.()?._s?.get?.('app');
    const tier = () => frameRate(app?.performanceConfig?.captureFpsLimit);
    session.tierFps = tier() ?? 0.5;
    if (!app || typeof window.Vue?.watch !== 'function') return;
    session.unwatch = window.Vue.watch(tier, fps => {
      if (fps === null || capture !== session) return;
      session.tierFps = fps;
      if (session.followsTier) {
        setRate(session, fps);
        session.rateConstraint = {ideal:fps, max:fps};
      }
    });
  }

  function endCapture(session, reason, notifyHost = true) {
    if (capture !== session) return;
    capture = null;
    window.__mapleStream = null;
    clearTimeout(session.timer);
    session.unwatch?.();
    session.unwatchEnding?.();
    if (session.stream) {
      for (const track of session.stream.getTracks()) {
        if (track.readyState !== 'ended') track.stop();
      }
      session.stream = null;
    } else {
      session.reject(new DOMException(reason, 'NotAllowedError'));
    }
    session.canvas.width = session.canvas.height = 0;
    if (notifyHost) {
      try { webview.postMessage(JSON.stringify({type:'stopCapture', captureId:session.id})); }
      catch (e) {}
    }
  }

  function drawFrame(session, source) {
    if (capture !== session) return;
    const canvas = session.canvas;
    if (canvas.width !== source.width) canvas.width = source.width;
    if (canvas.height !== source.height) canvas.height = source.height;
    const ctx = canvas.getContext('2d');
    if (source instanceof ImageData) ctx.putImageData(source, 0, 0);
    else ctx.drawImage(source, 0, 0);
    if (session.stream) return;

    // 每次画布更新即送帧。节流只放在图像源，避免浏览器二次限速。
    session.stream = canvas.captureStream();
    const track = session.stream.getVideoTracks()[0];
    const apply = track.applyConstraints.bind(track);
    const constraints = track.getConstraints.bind(track);
    track.applyConstraints = async function(options = {}) {
      const {frameRate:rate, ...other} = options;
      await apply(other);
      if (capture !== session) return;
      const requested = frameRate(rate);
      session.followsTier = requested === null || requested === session.tierFps;
      setRate(session, requested ?? session.tierFps);
      session.rateConstraint = rate == null ? null : structuredClone(rate);
    };
    track.getConstraints = function() {
      const current = constraints();
      if (session.rateConstraint != null) current.frameRate = structuredClone(session.rateConstraint);
      return current;
    };
    const stopTrack = track.stop.bind(track);
    track.stop = function() {
      stopTrack();
      endCapture(session, '截屏已停止');
    };
    track.addEventListener('ended', () => endCapture(session, '截屏已结束'), {once:true});
    const getSettings = track.getSettings.bind(track);
    track.getSettings = function() {
      const settings = getSettings();
      settings.frameRate = session.fps;
      settings.displaySurface = 'window';
      settings.logicalSurface = true;
      settings.cursor = 'never';
      return settings;
    };
    try { Object.defineProperty(track, 'label', {get: () => 'window:0', configurable:true}); } catch(e) {}
    window.__mapleStream = session.stream;
    clearTimeout(session.timer);
    session.resolve(session.stream);
  }

  async function consumeFrame(session, blob) {
    session.decoding = true;
    try {
      const bitmap = await createImageBitmap(blob);
      try { drawFrame(session, bitmap); } finally { bitmap.close(); }
    }
    finally { session.decoding = false; }
  }

  if (navigator.mediaDevices && webview) {
    navigator.mediaDevices.getDisplayMedia = function(options) {
      if (capture) return capture.ready;

      const canvas = document.createElement('canvas');
      canvas.width = canvas.height = 0;
      const session = {
        id: crypto.getRandomValues(new Uint32Array(4)).join('-'),
        canvas: canvas, stream: null, decoding: false
      };
      observeTier(session);
      watchEnding(session);
      session.fps = frameRate(options?.video?.frameRate) ?? session.tierFps;
      session.followsTier = session.fps === session.tierFps;
      session.ready = new Promise((resolve, reject) => {
        session.resolve = resolve;
        session.reject = reject;
      });
      capture = session;
      session.timer = setTimeout(() => endCapture(session,
        '原生截屏未启动：请先在桌面端选定游戏窗口，并确保该窗口可见、未最小化'), 15000);
      try {
        webview.postMessage(JSON.stringify({type:'startCapture', captureId:session.id, sharedFrames:canReceiveSharedFrames, fps:session.fps}));
      } catch (e) {
        endCapture(session, String(e), false);
      }
      return session.ready;
    };
    window.addEventListener('pagehide', () => {
      if (capture) endCapture(capture, '页面已离开');
    });
  }

  function decodeFrame(data) {
    if (typeof Uint8Array.fromBase64 === 'function') return Uint8Array.fromBase64(data);
    const bin = atob(data);
    const bytes = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
    return bytes;
  }
  if (window.chrome && window.chrome.webview) {
    if (canReceiveSharedFrames) {
      window.chrome.webview.addEventListener('sharedbufferreceived', async function(e) {
        const data = e.additionalData;
        if (data?.type !== 'captureFrame') return;
        const session = capture;
        let ok = false;
        try {
          const buffer = e.getBuffer();
          let blob;
          try {
            if (session?.id === data.captureId && !session.decoding) {
              if (data.format === 'rgba') {
                const {width, height} = data;
                if (!Number.isSafeInteger(width) || !Number.isSafeInteger(height) ||
                    width <= 0 || height <= 0 || width * height * 4 !== buffer.byteLength)
                  throw new Error('RGBA 尺寸错误');
                // 在 releaseBuffer 之前同步绘制，不把共享内存视图留给异步任务。
                drawFrame(session, new ImageData(new Uint8ClampedArray(buffer), width, height));
              } else {
                blob = new Blob([buffer], {type:'image/png'});
              }
            }
          }
          finally { window.chrome.webview.releaseBuffer(buffer); }
          if (blob) await consumeFrame(session, blob);
          ok = true;
        } catch(e) {}
        finally {
          window.chrome.webview.postMessage(JSON.stringify({type:'sharedFrameDone', id:data.id, ok:ok}));
        }
      });
    }
    window.chrome.webview.addEventListener('message', function(e){
      const d = e.data;
      const session = capture;
      if (!d || !session || d.captureId !== session.id) return;
      if (d.type === 'frame' && d.data && !session.decoding) {
        try {
          const blob = new Blob([decodeFrame(d.data)], {type:'image/png'});
          consumeFrame(session, blob).catch(() => {});
        } catch(e) {}
      } else if (d.type === 'captureStarted' && d.ok === false && !session.stream) {
        endCapture(session, d.error || '未选择游戏窗口');
      } else if (d.type === 'captureStopped') {
        endCapture(session, '截屏已停止', false);
      }
    });
  }

  function watchEnding(session) {
    const live = window.Pinia?.getActivePinia?.()?._s?.get('live');
    if (!live || typeof window.Vue?.watch !== 'function' || session.unwatchEnding) return;
    session.unwatchEnding = window.Vue.watch(() => live.isEnding, (ending, wasEnding) => {
      if (session !== capture) return;
      if (ending === true) {
        session.savedId = null;
        session.endingId = live.session?.id;
      }
      if (ending === false && wasEnding === true && session.endingId &&
          live.session?.id === session.endingId && live.session.status === 'ended')
        session.savedId = session.endingId;
    }, {flush:'sync'});
  }

  // 只复用站点已加载的 live 模块。接口、录制身份或画面使用方不明确时保留手动停止。
  (function watchRecordFinalization() {
    if (window.top !== window || !webview || location.origin !== 'https://fj.need.run' ||
        typeof PerformanceObserver !== 'function') return;

    let moduleUrl;
    function log(message) {
      try { webview.postMessage(JSON.stringify({type:'debug', msg:message})); } catch (e) {}
    }

    function hasVisiblePreview(captureVideo) {
      return Array.from(document.querySelectorAll('video')).some(video => {
        // 站点会把后台 OCR 的视频挂到页面角落，以维持浏览器播放。
        if (video === captureVideo) return false;
        if (!video.srcObject?.getVideoTracks?.().some(track => track.readyState === 'live')) return false;
        const bounds = video.getBoundingClientRect();
        const style = getComputedStyle(video);
        return bounds.width >= 16 && bounds.height >= 16 &&
          style.display !== 'none' && style.visibility === 'visible' && style.opacity !== '0';
      });
    }

    const resources = new PerformanceObserver(list => {
      for (const entry of list.getEntries()) {
        const url = new URL(entry.name, location.href);
        if (url.origin === location.origin && /^\/assets\/live-[\w-]+\.js$/.test(url.pathname))
          moduleUrl = url.href;
      }
    });
    resources.observe({type:'resource', buffered:true});

    window.__mapleCheckFinalization = async function(mirroredPiP) {
      const session = capture;
      if (!session?.stream) return;
      watchEnding(session);
      const live = window.Pinia?.getActivePinia?.()?._s?.get('live');
      if (!session.savedId || !live || live.isEnding || live.hasPendingFinalization) return;
      const id = session.savedId;
      session.savedId = null;
      if (live.session?.id !== id || live.session.status !== 'ended') return;
      try {
        if (!moduleUrl) return log('未找到已加载的 live 模块，保留截屏');
        const mod = await import(moduleUrl);
        // 校验 store、实际 video 和统计消费者，不能把压缩后的任意同名导出当作查询函数。
        const hasConsumer = mod.W?.video === live.video ? mod.B :
          mod.D?.video === live.video ? mod.C : null;
        if (!live.video || mod.t?.$id !== 'live' || mod.t() !== live ||
            typeof hasConsumer !== 'function' || hasConsumer('statistics') !== true ||
            typeof live.stopCapture !== 'function') return log('画面使用方接口未确认，保留截屏');
        const pip = window.documentPictureInPicture?.window;
        if (capture !== session || location.pathname !== '/' || live.session?.id !== id ||
            live.session.status !== 'ended' || live.hasPendingFinalization !== false ||
            live.isEnding !== false || live.isStarting !== false || live.isSelectingWindow !== false ||
            live.isPreparingForReload !== false || live.isInitializingCalibration ||
            live.firstUseCalibrationBlocking || live.isCapturing !== true ||
            (pip && pip !== mirroredPiP) || document.pictureInPictureElement ||
            hasVisiblePreview(live.video) || hasConsumer('buffs') !== false ||
            hasConsumer('world-navigation') !== false) return log('页面仍在使用画面，保留截屏');
        await live.stopCapture();
        if (capture !== session) log('记录保存完成，已自动停止截屏');
      } catch (e) {
        log('自动停止截屏未完成: ' + e.message);
      }
    };
  })();

  // ===== M3：拦截站点 OCR worker 的 predict 请求，改用原生 OCR =====  // 站点契约（dist-BOVO4DKv.js 实证）：
  //   请求 { kind:'worker-transport-request', type:'predict', payload:{sources:[...]}, requestId }
  //   响应 { kind:'worker-transport-response', requestId, status:'success', payload:[...] }
  // 注意：站点每个 worker 实例的 requestId 都从 1 重新计数，所以不能用 requestId 做
  // 全局路由 key（会互相覆盖）；这里用全局唯一 jobId，响应时站点按自己的 requestId 配对。
  (function hookOcr(){
    if (window.__mapleOcrHooked) return;
    window.__mapleOcrHooked = true;

    const REQ_KIND = 'worker-transport-request';
    const RES_KIND = 'worker-transport-response';
    const lazyBrowserOcr = false;
    const canDeferWorker = lazyBrowserOcr && window.top === window && !!webview &&
      location.origin === 'https://fj.need.run';
    let handled = 0;

    function report(msg){
      try { window.chrome.webview.postMessage(JSON.stringify({type:'debug', msg: msg})); } catch(e){}
    }

    const pending = new Map();
    const documentId = crypto.getRandomValues(new Uint32Array(2)).join('-');
    let jobSeq = 0;
    const initProbes = new Map();
    if (canDeferWorker) {
      webview.addEventListener('message', event => {
        const data = event.data;
        if (data?.type !== 'ocrInitProbeResult') return;
        initProbes.get(data.id)?.(data.config);
      });
    }

    function probeNativeOcr() {
      return new Promise(resolve => {
        const id = documentId + ':init:' + (++jobSeq);
        const complete = config => {
          clearTimeout(timer);
          initProbes.delete(id);
          try { resolve(config ? JSON.parse(config) : null); }
          catch (e) { resolve(null); }
        };
        const timer = setTimeout(() => complete(null), 1000);
        initProbes.set(id, complete);
        try { webview.postMessage(JSON.stringify({type:'ocrInitProbe', id})); }
        catch (e) { complete(null); }
      });
    }

    function isSupportedInit(msg) {
      const p = msg.payload?.options?.pipelineConfig;
      const models = p?.modelSelection;
      const localAsset = value => typeof value === 'string' && value.startsWith('blob:' + location.origin + '/');
      return p?.pipelineName === 'OCR' && p.raw?.use_doc_preprocessor === false &&
        p.raw?.use_textline_orientation === false && p.pipelineBatchSize === 1 &&
        p.textDetectionBatchSize === 1 && p.textRecognitionBatchSize === 1 &&
        models?.textDetectionModelName === 'PP-OCRv6_tiny_det' &&
        models.textRecognitionModelName === 'PP-OCRv6_small_rec' &&
        localAsset(p.assets?.det?.url) && localAsset(p.assets?.rec?.url);
    }

    function createLazyWorker(create) {
      const w = new EventTarget();
      for (const type of ['message', 'messageerror', 'error']) {
        let handler = null;
        Object.defineProperty(w, 'on' + type, {
          get: () => handler,
          set(value) {
            if (handler) w.removeEventListener(type, handler);
            handler = typeof value === 'function' ? value : null;
            if (handler) w.addEventListener(type, handler);
          }
        });
      }
      let real = null;
      let init = null;
      let mode = 'waiting';
      let revision = 0;
      let webReady = null;
      let finishWebInit = null;
      const emit = data => w.dispatchEvent(new MessageEvent('message', {data}));

      function getReal() {
        if (real) return real;
        const worker = real = create();
        worker.addEventListener('message', e => {
          if (real !== worker) return;
          if (finishWebInit && e.data?.kind === RES_KIND && e.data.requestId === init?.requestId) {
            finishWebInit(e.data.status === 'success' ? null : new Error('网页 OCR 初始化失败'));
          } else {
            emit(e.data);
          }
        });
        worker.addEventListener('error', e => {
          if (real !== worker) return;
          if (finishWebInit) finishWebInit(new Error(e.message || '网页 OCR Worker 启动失败'));
          else w.dispatchEvent(new ErrorEvent('error', {message:e.message}));
        });
        worker.addEventListener('messageerror', () => {
          if (real === worker) w.dispatchEvent(new Event('messageerror'));
        });
        return worker;
      }

      async function initialize(msg, rest) {
        const generation = ++revision;
        const config = isSupportedInit(msg) ? await probeNativeOcr() : null;
        if (generation !== revision) return;
        if (!config) {
          mode = 'legacy';
          getReal().postMessage(msg, ...rest);
          return;
        }
        init = msg;
        mode = 'native';
        const p = msg.payload.options.pipelineConfig;
        const summary = {
          backend:'native', detProvider:'native', recProvider:'native',
          webgpuAvailable:!!navigator.gpu, assets:[], elapsedMs:0,
          pipelineConfigWarnings:p.warnings || []
        };
        report('[hook] 原生 OCR 已接管初始化，网页 Worker 延迟启动');
        emit({kind:RES_KIND, requestId:msg.requestId, status:'success', payload:{summary, modelConfig:config}});
      }

      function ensureWebReady() {
        if (webReady) return webReady;
        if (!init) return Promise.reject(new Error('网页 OCR 尚未初始化'));
        mode = 'fallback';
        report('[hook] 开始初始化网页 OCR Worker');
        webReady = new Promise((resolve, reject) => {
          const timer = setTimeout(() => finishWebInit?.(new Error('网页 OCR 初始化超时')), 20000);
          finishWebInit = error => {
            clearTimeout(timer);
            finishWebInit = null;
            if (error) reject(error);
            else resolve();
          };
          try { getReal().postMessage(init); }
          catch (e) { finishWebInit(e); }
        });
        return webReady;
      }

      function closeReal() {
        revision++;
        finishWebInit?.(new Error('OCR Worker 已关闭'));
        real?.terminate();
        real = null;
        init = null;
        webReady = null;
      }

      w.terminate = () => {
        mode = 'closed';
        closeReal();
      };
      return {
        worker:w,
        mayIntercept:() => mode === 'native' || mode === 'legacy',
        forward(msg, ...rest) {
          if (mode === 'closed') throw new Error('OCR Worker 已关闭');
          if (mode === 'legacy') return getReal().postMessage(msg, ...rest);
          if (msg?.kind === REQ_KIND && msg.type === 'dispose') {
            closeReal();
            mode = 'waiting';
            return Promise.resolve().then(() => emit({kind:RES_KIND, requestId:msg.requestId, status:'success', payload:{}}));
          }
          if (msg?.kind === REQ_KIND && msg.type === 'init') {
            closeReal();
            mode = 'waiting';
            return initialize(msg, rest);
          }
          const generation = revision;
          return ensureWebReady().then(() => {
            if (generation !== revision) throw new Error('OCR Worker 已关闭');
            real.postMessage(msg, ...rest);
          });
        }
      };
    }

    function takeJob(jobId) {
      const h = pending.get(jobId);
      if (!h) return null;
      pending.delete(jobId);
      clearTimeout(h.timer);
      return h;
    }
    window.__mapleOcrResult = function(jobId, ok, payloadJson, error){
      const h = takeJob(jobId);
      if (!h) return;
      if (ok) {
        let payload;
        try { payload = payloadJson ? JSON.parse(payloadJson) : []; }
        catch(e) { h.reject('原生 OCR 返回格式无效'); return; }
        h.resolve(payload);
      }
      else h.reject(error || 'native ocr failed');
    };

    try {
      const OrigWorker = window.Worker;
      window.Worker = function(url, opts){
        const urlStr = String(url);
        const create = () => new OrigWorker(url, opts);
        if (!urlStr.includes('worker-entry')) return create();

        const knownWorker = location.origin + '/assets/worker-entry-C9UNuyOJ-EhIzhVdm.js';
        const lazy = canDeferWorker && new URL(urlStr, document.baseURI).href === knownWorker
          ? createLazyWorker(create) : null;
        const w = lazy?.worker ?? create();

        report('[hook] 已接管 OCR worker: ' + urlStr.slice(-45));

        const origPost = lazy ? lazy.forward : w.postMessage.bind(w);
        const terminate = w.terminate.bind(w);
        const respond = data => setTimeout(() => w.dispatchEvent(new MessageEvent('message', {data})), 0);
        const cancelJobs = () => {
          for (const [id, job] of pending) {
            if (job.worker !== w) continue;
            takeJob(id);
            job.abort();
            try { webview.postMessage(JSON.stringify({type:'ocrCancel', jobId:id})); } catch (e) {}
          }
        };
        w.terminate = () => { cancelJobs(); terminate(); };

        w.postMessage = function(msg, ...rest){
          if (msg?.kind === REQ_KIND && msg.type === 'dispose') cancelJobs();
          try {
            if (msg && msg.kind === REQ_KIND && msg.type === 'predict' && pending.size < 8 &&
                (!lazy || lazy.mayIntercept())) {
              handled++;
              const reqId = msg.requestId;
              const jobId = documentId + ':' + (++jobSeq);
              const srcs = (msg.payload && msg.payload.sources) || [];
              const releaseSources = () => { for (const s of srcs) s?.imageBitmap?.close(); };

              const deliver = function(payloadArr){
                releaseSources();
                respond({kind:RES_KIND, requestId:reqId, status:'success', payload:payloadArr});
              };
              const fallback = function(reason) {
                report('[hook] 原生OCR失败，回落站点: ' + reason);
                Promise.resolve().then(() => origPost(msg, ...rest)).catch(e => {
                  releaseSources();
                  respond({kind:RES_KIND, requestId:reqId, status:'error', error:String(e)});
                });
              };
              const timer = setTimeout(function() {
                const job = takeJob(jobId);
                if (!job) return;
                try { window.chrome.webview.postMessage(JSON.stringify({type:'ocrCancel', jobId:jobId})); }
                catch(e) {}
                job.reject('原生 OCR 超时');
              }, 5000);
              pending.set(jobId, {worker:w, resolve:deliver, reject:fallback, abort:releaseSources, timer});

              Promise.all(srcs.map(function(s){
                const bmp = s && s.imageBitmap;
                if (!bmp) return Promise.resolve({w:0, h:0, b64:null});
                const cv = document.createElement('canvas');
                const w = cv.width = bmp.width;
                const h = cv.height = bmp.height;
                cv.getContext('2d').drawImage(bmp, 0, 0);
                return new Promise(function(res, reject){
                  cv.toBlob(function(blob){
                    cv.width = cv.height = 0;
                    if (!pending.has(jobId)) { res(null); return; }
                    if (!blob) { reject(new Error('OCR 图片编码失败')); return; }
                    const fr = new FileReader();
                    fr.onload = function(){
                      const s2 = String(fr.result);
                      res({w:w, h:h, b64:s2.slice(s2.indexOf(',') + 1)});
                    };
                    fr.onerror = function(){ reject(new Error('OCR 图片读取失败')); };
                    fr.readAsDataURL(blob);
                  }, 'image/png');
                });
              })).then(function(imgs){
                if (!pending.has(jobId)) return;
                window.chrome.webview.postMessage(JSON.stringify({type:'ocrRequest', jobId:jobId, images:imgs}));
              }).catch(function(e){ takeJob(jobId)?.reject(e); });

              if (handled === 1) report('[hook] 首次拦截 predict，已转原生 OCR');
              return;
            }
          } catch(e) {
            report('[hook] 拦截异常，回落站点 worker: ' + e.message);
          }
          if (!lazy) return origPost(msg, ...rest);
          Promise.resolve().then(() => origPost(msg, ...rest)).catch(e => {
            for (const s of msg?.payload?.sources || []) s?.imageBitmap?.close();
            respond({kind:RES_KIND, requestId:msg?.requestId, status:'error', error:String(e)});
          });
        };

        return w;
      };
      window.Worker.prototype = OrigWorker.prototype;
    } catch(e) { report('[hook] 安装失败: ' + e.message); }
  })();
})();
";
}
