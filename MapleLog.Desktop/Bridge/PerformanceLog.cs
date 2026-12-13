using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace MapleLog.Desktop.Bridge;

/// <summary>随桥接实例采样，只统计桌面端和当前 WebView2 环境。帧回调不执行进程查询或文件操作。</summary>
internal sealed class PerformanceLog : IDisposable
{
    private readonly CoreWebView2Environment _environment;
    private readonly DispatcherTimer _timer;
    private readonly string _path;
    private readonly Func<int> _pushed;
    private Snapshot? _previous;
    private int _captured;
    private double _target;

    private sealed record Snapshot(long Timestamp, int Captured, int Pushed,
        Dictionary<(int Pid, long Started), double> Cpu, long DesktopBytes, long WebBytes, bool Partial);

    internal PerformanceLog(CoreWebView2Environment environment, Dispatcher dispatcher, Func<int> pushed)
    {
        _environment = environment;
        _pushed = pushed;
        _path = Path.Combine(Path.GetDirectoryName(BridgeLog.LogPath)!, "performance.log");
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMinutes(1) };
        _timer.Tick += OnTick;
        Sample("启动");
        _timer.Start();
    }

    public void CountFrame() => Interlocked.Increment(ref _captured);
    public void SetTarget(double fps) => _target = Math.Clamp(fps, 0.25, 30);

    public void StartCapture(double fps)
    {
        _timer.Stop();
        Sample("开始前");
        SetTarget(fps);
        _timer.Start();
    }

    public void StopCapture()
    {
        if (_target == 0) return;
        _timer.Stop();
        Sample("停截");
        _target = 0;
        _timer.Start();
    }

    private void OnTick(object? sender, EventArgs args) => Sample("定时");

    private Snapshot Read()
    {
        var cpu = new Dictionary<(int, long), double>();
        long desktop = 0, web = 0;
        bool partial = false;
        var pids = _environment.GetProcessInfos().Select(p => p.ProcessId).Append(Environment.ProcessId).Distinct();
        foreach (int pid in pids)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                var bytes = process.PrivateMemorySize64;
                cpu[(pid, process.StartTime.ToFileTimeUtc())] = process.TotalProcessorTime.TotalSeconds;
                if (pid == Environment.ProcessId) desktop = bytes;
                else web += bytes;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                partial = true; // 子进程可能在枚举后退出
            }
        }
        return new Snapshot(Stopwatch.GetTimestamp(), Volatile.Read(ref _captured), _pushed(), cpu, desktop, web, partial);
    }

    private void Sample(string reason)
    {
        try
        {
            var previous = _previous;
            var current = _previous = Read();
            if (previous == null) return;
            var seconds = Stopwatch.GetElapsedTime(previous.Timestamp, current.Timestamp).TotalSeconds;
            // 即使定时采样刚刚完成，也要留下本次采集的结束标记。
            if (seconds <= 0 || (seconds < 0.1 && _target == 0)) return;
            double desktopCpu = 0, webCpu = 0;
            bool partial = previous.Partial || current.Partial || current.Cpu.Count != previous.Cpu.Count;
            foreach (var (key, cpu) in current.Cpu)
            {
                // 只计同一进程两次采样间的增量。子进程重启时不把历史 CPU 计入本次。
                if (!previous.Cpu.TryGetValue(key, out double start)) { partial = true; continue; }
                double percent = 100 * Math.Max(0, cpu - start) / (seconds * Environment.ProcessorCount);
                if (key.Pid == Environment.ProcessId) desktopCpu += percent;
                else webCpu += percent;
            }
            var captured = current.Captured - previous.Captured;
            var pushed = current.Pushed - previous.Pushed;
            const double mib = 1048576;
            var line = string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {reason} PID={Environment.ProcessId} 时长={seconds:F3}s " +
                $"CPU={desktopCpu+webCpu:F3}% 桌面CPU={desktopCpu:F3}% WebView2CPU={webCpu:F3}% " +
                $"私有内存={(current.DesktopBytes+current.WebBytes)/mib:F1}MiB 桌面={current.DesktopBytes/mib:F1}MiB " +
                $"WebView2={current.WebBytes/mib:F1}MiB 末次目标={_target:0.##}fps " +
                $"截图={captured/seconds:F2}fps 推送={pushed/seconds:F2}fps 帧数={captured}/{pushed}");
            if (new FileInfo(_path) is { Exists: true, Length: >= 2 * 1024 * 1024 })
                File.Move(_path, Path.ChangeExtension(_path, "previous.log"), overwrite: true);
            File.AppendAllText(_path, line + (partial ? " 部分进程统计不完整" : "") + Environment.NewLine);
        }
        catch (Exception ex)
        {
            BridgeLog.Write($"性能采样跳过：{ex.GetType().Name}");
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= OnTick;
        Sample("退出");
    }
}
