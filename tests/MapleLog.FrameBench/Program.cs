using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Threading;
using MapleLog.Desktop.Bridge;
using MapleLog.Desktop.Native;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

internal static class Program
{
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint styleEx, string cls, string title, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr handle, uint key, byte alpha, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);

    private const int W = 2560, H = 1440;

    [STAThread]
    public static int Main(string[] args)
    {
        int count = args.Contains("--quick") ? 3 : 24;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try
            {
                if (args.Contains("--settings")) SettingsChecks.Run(args);
                else await Run(count, args);
                app.Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); app.Shutdown(1); }
        };
        return app.Run();
    }

    private static Window HiddenWindow(WebView2 content)
    {
        var window = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Title = "FrameBench WebView2",
            Left = -6000, Top = -10000, Width = 400, Height = 300, ShowInTaskbar = false,
            ShowActivated = false, Content = content
        };
        window.Show();
        return window;
    }

    // 固定随机种子，模拟纹理和大面积纯色并存。右下角小方块定时翻转，确保 WGC 有新帧。
    private static Bitmap Pattern(out string hash)
    {
        var pixels = new int[W * H];
        var random = new Random(20261213);
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                pixels[y * W + x] = x < 810 ? random.Next(1 << 24) :
                    ((x / 100 % 2 == 0 ? 0xCC3311 : 0x22CC77) ^ ((y / 100 % 2) * 0x111111));
        var image = new Bitmap(W, H, PixelFormat.Format32bppRgb);
        var data = image.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.WriteOnly, image.PixelFormat);
        Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        image.UnlockBits(data);
        // 由源图独立生成 RGBA 校验值，排除只用于驱动刷新的小方块。
        for (int i = 0; i < pixels.Length; i++)
        {
            int p = pixels[i];
            pixels[i] = i / W >= H - 40 && i % W >= W - 40 ? 0 :
                (255 << 24) | ((p & 255) << 16) | (p & 0xff00) | (p >> 16);
        }
        hash = Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(pixels.AsSpan())));
        return image;
    }

    private static async Task Run(int count, string[] args)
    {
        bool checkOcr = args.Contains("--ocr");
        bool checkEvents = args.Contains("--events");
        bool checkWidget = args.Contains("--widget");
        bool checkWidgetSite = args.Contains("--widget-site");
        var dir = Directory.CreateTempSubdirectory("MapleLog-FrameBench-");
        BridgeLog.LogPath = Path.Combine(dir.FullName, "bridge.log");
        Environment.SetEnvironmentVariable("MAPLELOG_SAVE_DIAGNOSTIC_IMAGES", "0");
        // 离屏的 WPF 窗口可能被裁成黑帧。使用底层、鼠标穿透、不激活的分层窗口，
        // 桌面合成透明度 1/255，按窗口捕获时仍读取完整的原图。
        var source = CreateWindowEx(0x080800A0, "STATIC", "FrameBench Test Pattern", 0x80000000,
            0, 0, W, H, 0, 0, 0, 0);
        if (source == 0 || !SetLayeredWindowAttributes(source, 0, 1, 2) ||
            !SetWindowPos(source, 1, 0, 0, W, H, 0x50)) throw new System.ComponentModel.Win32Exception();
        using var pattern = Pattern(out string expected);
        var step = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(checkEvents ? 16 : 100) };
        timer.Tick += (_, _) => {
            using var g = Graphics.FromHwnd(source);
            if (++step <= 4) g.DrawImageUnscaled(pattern, 0, 0);
            g.FillRectangle(step % 2 == 0 ? Brushes.Blue : Brushes.Red, W - 40, H - 40, 40, 40);
        };
        timer.Start();
        var web = new WebView2();
        var owner = HiddenWindow(web);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var settings = new SettingsStore(Path.Combine(dir.FullName, "settings.json"));
            settings.SetSelected(WindowEnumerator.ListVisibleWindows().Single(w =>
                w.Handle == source));
            var env = await MapleLog.Desktop.MainWindow.CreateWebViewEnvironmentAsync(
                Path.Combine(dir.FullName, "profile"), settings.ActiveOptions);
            env.BrowserProcessExited += (_, _) => exited.TrySetResult();
            await web.EnsureCoreWebView2Async(env);
            var core = web.CoreWebView2;
            Console.WriteLine($"WebView2 {env.BrowserVersionString}, {W}x{H}, {Environment.ProcessorCount} logical CPUs");
            // 默认只用本地测试页。站点兼容性检查另开临时配置，只允许读取首页和静态资源。
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                if (checkWidgetSite)
                {
                    var uri = new Uri(e.Request.Uri);
                    bool site = uri.Host == "fj.need.run" && (uri.AbsolutePath == "/" ||
                        uri.AbsolutePath.StartsWith("/assets/") || uri.AbsolutePath.StartsWith("/fonts/"));
                    bool library = uri.Host == "registry.npmmirror.com" &&
                        (uri.AbsolutePath.EndsWith(".js") || uri.AbsolutePath.EndsWith(".css"));
                    if (e.Request.Method == "GET" && uri.Scheme == "https" && (site || library)) return;
                    e.Response = env.CreateWebResourceResponse(null, 403, "Blocked", "");
                    return;
                }
                bool live = checkWidget && e.Request.Uri == WidgetChecks.LiveUrl;
                bool worker = (checkOcr || checkEvents) && e.Request.Uri == OcrChecks.WorkerUrl;
                var content = live ? WidgetChecks.Module :
                    worker ? OcrChecks.Worker : "<!doctype html><video muted autoplay></video>";
                var type = worker || live ? "application/javascript" : "text/html";
                e.Response = env.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(content)),
                    200, "OK", $"Content-Type: {type}\r\nCache-Control: no-store");
            };
            if (!checkOcr && !checkWidgetSite) await core.AddScriptToExecuteOnDocumentCreatedAsync(Probe);
            using var bridge = new NativeBridge(core, settings, owner);
            await bridge.InjectScriptAsync();
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            core.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess) loaded.TrySetResult();
                else loaded.TrySetException(new Exception(e.WebErrorStatus.ToString()));
            };
            core.Navigate("https://fj.need.run/");
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(12));
            if (checkWidgetSite)
            {
                await WidgetChecks.CheckSite(core);
                return;
            }
            if (checkWidget)
            {
                int preview = Array.IndexOf(args, "--preview");
                await WidgetChecks.Run(core, preview >= 0 ? args[preview + 1] : null);
                return;
            }
            if (checkEvents)
            {
                await EventChecks.Run(core, env, source, args.Contains("--reverse"), args.Contains("--monitor"));
                return;
            }
            if (checkOcr)
            {
                await OcrChecks.Run(core, args.Contains("--expect-fallback"));
                return;
            }
            if (args.Contains("--rates"))
            {
                await CheckRates(core);
                OcrChecks.AssertNoPreload();
                return;
            }
            var modes = args.Contains("--reverse") ? new[] { "rgba", "png", "png", "rgba", "reject" }
                                : new[] { "png", "rgba", "rgba", "png", "reject" };
            foreach (var mode in modes)
            {
                var hash = await Measure(core, env, mode, mode == "reject" ? 2 : count);
                if (hash != expected) throw new Exception($"画布像素校验失败 {hash} != {expected}");
            }
            Console.WriteLine("PASS canvas SHA-256 " + expected);
            OcrChecks.AssertNoPreload();
        }
        finally
        {
            timer.Stop();
            web.Dispose();
            owner.Close();
            DestroyWindow(source);
            await Task.WhenAny(exited.Task, Task.Delay(15000));
            if (File.Exists(BridgeLog.LogPath))
                foreach (var line in File.ReadLines(BridgeLog.LogPath).Where(s =>
                    s.Contains("已推送") || s.Contains("失败") || s.Contains("恢复 PNG") || s.Contains("异常") ||
                    s.Contains("截屏间隔") || s.Contains("数据泵退出")))
                    Console.WriteLine(line);
            for (int i = 0; i < 10; i++)
            {
                try { dir.Delete(true); break; }
                catch (IOException) when (i < 9) { await Task.Delay(300); }
            }
        }
    }

    private static async Task CheckRates(CoreWebView2 core)
    {
        const string key = "maple-log:performance";
        async Task CheckTier(string expected, int events)
        {
            var json = await core.ExecuteScriptAsync($"JSON.parse(localStorage.getItem('{key}'))");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.GetProperty("tier").GetString() != expected ||
                doc.RootElement.GetProperty("eventCaptureFps").GetInt32() != events)
                throw new Exception($"档位保存失败 {json}");
        }
        await CheckTier("medium", 20);
        // 模拟旧站点自动写入的默认档，随后手动选择的默认档必须保留。
        await core.ExecuteScriptAsync("localStorage.removeItem('maple-log:desktop-medium-v1')");
        foreach (var (tier, expected, events) in new[] {
            ("default", "medium", 10), ("high", "high", 30), ("default", "default", 4),
            ("medium", "medium", 0), ("low", "low", 8), ("ultra", "ultra", 20) })
        {
            await core.ExecuteScriptAsync($$"""
                localStorage.setItem('{{key}}', JSON.stringify({version:1,tier:'{{tier}}',eventCaptureFps:{{events}}||undefined}));
                """);
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoaded(object? sender, CoreWebView2NavigationCompletedEventArgs e) => loaded.TrySetResult();
            core.NavigationCompleted += OnLoaded;
            try { core.Reload(); await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { core.NavigationCompleted -= OnLoaded; }
            await CheckTier(expected, events == 0 ? 20 : events);
        }

        // 对实际到达的画面计时，不能只核对 track.getSettings() 中的请求值。
        var arrivals = new List<double>();
        var clock = Stopwatch.StartNew();
        void Received(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            using var msg = JsonDocument.Parse(e.TryGetWebMessageAsString());
            if (msg.RootElement.GetProperty("type").GetString() == "sharedFrameDone" &&
                msg.RootElement.GetProperty("ok").GetBoolean()) arrivals.Add(clock.Elapsed.TotalSeconds);
        }
        core.WebMessageReceived += Received;
        try
        {
            async Task Check(double target, int periods, string command)
            {
                arrivals.Clear();
                await core.ExecuteScriptAsync(command);
                // 测 N 个间隔需要 N+1 帧，降速后第一帧本身也可能等待完整周期。
                var deadline = clock.Elapsed.TotalSeconds + (periods + 1) / target + 2;
                while (arrivals.Count <= periods && clock.Elapsed.TotalSeconds < deadline) await Task.Delay(25);
                if (arrivals.Count <= periods) throw new Exception($"{target} FPS 等待超时，共 {arrivals.Count} 帧");
                var actual = periods / (arrivals[periods] - arrivals[0]);
                Console.WriteLine($"target={target} measured={actual:F2} fps");
                if (Math.Abs(actual - target) > target * 0.2) throw new Exception("实际帧率偏差超过 20%");
            }
            const string track = "video().srcObject.getVideoTracks()[0]";
            await Check(0.5, 2, "beginTest('rgba', 0.5)");
            await Check(8, 12, track + ".applyConstraints({frameRate:{ideal:8,max:8}})");
            await Check(1, 2, track + ".applyConstraints({frameRate:1})");
            await Check(0.25, 1, track + ".applyConstraints({frameRate:{max:0.25}})");
            await Check(4, 6, track + ".applyConstraints({frameRate:{ideal:4}})");
            await core.ExecuteScriptAsync(track + ".stop(); video().srcObject=null");
            Console.WriteLine("PASS performance tiers and live capture rates");
        }
        finally { core.WebMessageReceived -= Received; }
    }

    internal static (double Cpu, double MiB) Sample(CoreWebView2Environment env)
    {
        double cpu = 0, memory = 0;
        foreach (int id in env.GetProcessInfos().Select(p => p.ProcessId).Append(Environment.ProcessId).Distinct())
        {
            try
            {
                using var process = Process.GetProcessById(id);
                cpu += process.TotalProcessorTime.TotalMilliseconds;
                memory += process.PrivateMemorySize64 / 1048576.0;
            }
            catch (ArgumentException) { } // 子进程可能恰好已退出
        }
        return (cpu, memory);
    }

    private static async Task<string> Measure(CoreWebView2 core, CoreWebView2Environment env, string mode, int count)
    {
        // RGBA 组和故障注入组使用正式版的默认设置，只有 PNG 对照组显式关闭。
        Environment.SetEnvironmentVariable("MAPLELOG_RGBA_FRAMES", mode == "png" ? "0" : null);
        var watch = new Stopwatch();
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int frames = 0, rejected = 0;
        (double Cpu, double MiB) start = default, end = default;
        void Received(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            using var msg = JsonDocument.Parse(e.TryGetWebMessageAsString());
            if (msg.RootElement.GetProperty("type").GetString() != "sharedFrameDone") return;
            if (!msg.RootElement.GetProperty("ok").GetBoolean()) { rejected++; return; }
            if (++frames == 4) { start = Sample(env); watch.Start(); }
            if (frames != count + 4) return;
            watch.Stop();
            end = Sample(env);
            complete.TrySetResult();
        }
        core.WebMessageReceived += Received;
        try
        {
            await core.ExecuteScriptAsync($"beginTest('{mode}')");
            try { await complete.Task.WaitAsync(TimeSpan.FromSeconds(8 + count)); }
            catch (TimeoutException) { Console.WriteLine($"{mode}: {frames} ACK, {rejected} NACK"); throw; }
            var json = await core.ExecuteScriptAsync("endTest()");
            using var result = JsonDocument.Parse(json);
            var data = result.RootElement;
            Console.WriteLine($"{mode,-6} {count} frames  {count / watch.Elapsed.TotalSeconds:F3} fps  " +
                $"{(end.Cpu - start.Cpu) / count:F2} CPU ms/frame  {start.MiB:F1} -> {end.MiB:F1} MiB private  {json}");
            if (data.GetProperty("format").GetString() != (mode == "rgba" ? "rgba" : "png") ||
                data.GetProperty("w").GetInt32() != W || data.GetProperty("h").GetInt32() != H ||
                !data.GetProperty("valid").GetBoolean() || rejected != (mode == "reject" ? 1 : 0))
                throw new Exception("格式、分辨率、视频流或回退校验失败");
            for (int i = 0; i < 40; i++)
            {
                string hash = await core.ExecuteScriptAsync("window.digest");
                if (hash.Length == 66) return hash.Trim('"');
                await Task.Delay(50);
            }
            throw new Exception("SHA-256 生成失败");
        }
        finally { core.WebMessageReceived -= Received; }
    }

    private const string Probe = """
        let test, canvas, format, start, draws;
        const video = () => document.querySelector('video');
        window.chrome.webview.addEventListener('sharedbufferreceived', e => {
          start = performance.now();
          format = e.additionalData.format;
        });
        for (const method of ['putImageData','drawImage']) {
          const proto = CanvasRenderingContext2D.prototype, original = proto[method];
          proto[method] = function(...args) {
            if (test === 'reject' && method === 'putImageData') throw Error('forced failure');
            const result = original.apply(this, args);
            canvas = this.canvas;
            draws.push(performance.now() - start);
            return result;
          };
        }
        function beginTest(mode, fps = 2) {
          draws = []; test = mode; window.digest = '';
          navigator.mediaDevices.getDisplayMedia({video:{frameRate:{ideal:fps}}}).then(s => video().srcObject = s);
        }
        function endTest() {
          const v = video(), w = canvas.width, h = canvas.height;
          const stream = v.srcObject;
          const pixels = canvas.getContext('2d').getImageData(0,0,w,h).data;
          for (let y = h-40; y < h; y++) pixels.fill(0, 4*((y+1)*w-40), 4*(y+1)*w);
          const valid = v.videoWidth === w && v.videoHeight === h && v.currentTime > 0 &&
            stream.active && draws.length >= 6;
          crypto.subtle.digest('SHA-256', pixels).then(b =>
            window.digest = Array.from(new Uint8Array(b), x => x.toString(16).padStart(2,'0')).join(''));
          stream.getTracks().forEach(t => t.stop());
          v.srcObject = null;
          const sorted = draws.slice(4).sort((a,b) => a-b);
          const mid = Math.floor(sorted.length/2);
          const median = (sorted[mid] + sorted[Math.floor((sorted.length-1)/2)])/2;
          return {format,w,h,valid,drawMedianMs:+median.toFixed(2)};
        }
        """;
}
