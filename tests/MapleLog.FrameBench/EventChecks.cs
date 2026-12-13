using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Text.Json;
using MapleLog.Desktop.Bridge;
using Microsoft.Web.WebView2.Core;

// 固定画面序列走实际 WGC、WebView2 共享画布和原生 OCR。合成样本只验证画面和数字，
// 不模拟线上拾取识别器的定位、滚动和去重策略。
internal static class EventChecks
{
    private const int Regular = 12, Burst = 20, Short = 12;
    private const int Total = Regular + Burst + Short;
    private static string Amount(int i) => (123450 + i).ToString();

    private static void Paint(Graphics g, Font font, int i)
    {
        g.FillRectangle(Brushes.White, 0, 0, 340, 96);
        if (i == 0) return;
        g.DrawString(Amount(i), font, Brushes.Black, 25, 12);
        // 标记在 OCR 区域之外，仅用于区分漏帧和识别错误。
        using var marker = new SolidBrush(Color.FromArgb(0, 255, i));
        g.FillRectangle(marker, 324, 0, 16, 16);
    }

    internal static async Task Run(CoreWebView2 core, CoreWebView2Environment env, IntPtr source, bool reverse, bool monitor)
    {
        await OcrChecks.Initialize(core);
        using var g = Graphics.FromHwnd(source);
        using var font = new Font("Arial", 56, FontStyle.Bold, GraphicsUnit.Pixel);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        await core.ExecuteScriptAsync("""
            const put = CanvasRenderingContext2D.prototype.putImageData;
            window.eventsTest = null;
            CanvasRenderingContext2D.prototype.putImageData = function(image, ...args) {
              const result = put.call(this, image, ...args);
              const test = window.eventsTest;
              if (!test || image.width !== 2560 || image.height !== 1440) return result;
              test.frames++;
              const p = 4 * 330, data = image.data, id = data[p+2];
              if (data[p] !== 0 || data[p+1] !== 255 || !id || id in test.values) return result;
              test.values[id] = 'pending';
              createImageBitmap(this.canvas,0,0,320,96)
                .then(imageBitmap => send(++window.eventJob,'predict',{sources:[{imageBitmap}]}))
                .then(payload => test.values[id] = payload[0].items.map(x=>x.text).join('').replace(/\s/g,''))
                .catch(() => test.values[id]='error');
              return result;
            };
            window.eventJob=10;
            predict(2,'123456').then(x=>window.warm=x);
            beginTest('rgba',0.5);
            """);
        for (int i = 0; i < 100; i++)
        {
            if (await core.ExecuteScriptAsync("window.warm==='123456' && !!video().srcObject") == "true") break;
            if (i == 99) throw new Exception("画面或 OCR 预热失败");
            await Task.Delay(100);
        }

        foreach (int fps in reverse ? new[] { 10, 20, 30 } : new[] { 30, 20, 10 })
        {
            await core.ExecuteScriptAsync($"video().srcObject.getVideoTracks()[0].applyConstraints({{frameRate:{fps}}})");
            await Task.Delay(1500);
            await core.ExecuteScriptAsync("window.eventsTest={frames:0,values:{}}");
            var before = Program.Sample(env);
            var clock = Stopwatch.StartNew();
            long deadline = 0;
            async Task Hold(int ms)
            {
                deadline += ms;
                await Task.Delay(Math.Max(1, (int)(deadline - clock.ElapsedMilliseconds)));
            }
            for (int i = 1; i <= Total; i++)
            {
                Paint(g, font, i);
                if (i <= Regular) await Hold(600);
                else if (i <= Regular + Burst) await Hold(250);
                else
                {
                    await Hold(80);
                    Paint(g, font, 0);
                    await Hold(220);
                }
            }
            Paint(g, font, 0);
            var after = Program.Sample(env);
            var seconds = clock.Elapsed.TotalSeconds;
            await core.ExecuteScriptAsync("window.completedTest=window.eventsTest;window.eventsTest=null");
            await Task.Delay(650);
            var report = JsonSerializer.Deserialize<JsonElement>(await core.ExecuteScriptAsync("window.completedTest"));
            var values = report.GetProperty("values").Deserialize<Dictionary<int, string>>()!;
            int Correct(int first, int count) =>
                Enumerable.Range(first, count).Count(i => values.GetValueOrDefault(i) == Amount(i));
            var frames = report.GetProperty("frames").GetInt32();
            var cpu = (after.Cpu - before.Cpu) / (seconds * 10 * Environment.ProcessorCount);
            Console.WriteLine($"event target={fps} actual={frames/seconds:F2} fps CPU={cpu:F3}% " +
                $"private={before.MiB:F1}->{after.MiB:F1} MiB seen={values.Count}/{Total} " +
                $"OCR regular={Correct(1, Regular)}/{Regular} burst={Correct(Regular+1, Burst)}/{Burst} " +
                $"short={Correct(Regular+Burst+1, Short)}/{Short}");
            if (values.Any(x => x.Value != Amount(x.Key)))
                Console.WriteLine("OCR mismatch " + string.Join(", ", values.Where(x => x.Value != Amount(x.Key))));
            if (frames <= 0 || Correct(1, Regular + Burst) != Regular + Burst ||
                values.Values.Any(v => v is "pending" or "error"))
                throw new Exception("事件采样或 OCR 回传异常");
        }
        var path = Path.Combine(Path.GetDirectoryName(BridgeLog.LogPath)!, "performance.log");
        if (monitor)
        {
            for (int i = 0; i < 90; i++)
            {
                if (File.Exists(path) && File.ReadAllText(path).Contains("定时")) break;
                await Task.Delay(200);
            }
        }
        await core.ExecuteScriptAsync("video().srcObject.getVideoTracks()[0].stop(); worker.terminate()");
        for (int i = 0; i < 60 && (!File.Exists(path) || !File.ReadAllText(path).Contains("停截")); i++)
            await Task.Delay(50);
        var lines = File.ReadAllLines(path);
        foreach (var line in lines) Console.WriteLine(line);
        if (!lines.Any(l => l.Contains("停截")) || (monitor && !lines.Any(l => l.Contains("定时") &&
            l.Contains("WebView2CPU=") && l.Contains("私有内存=") && l.Contains("帧数=") && !l.Contains("截图=0.00fps"))))
            throw new Exception("缺少性能日志");
    }
}
