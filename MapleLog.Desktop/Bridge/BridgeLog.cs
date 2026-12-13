using System;
using System.IO;
using System.Text;

namespace MapleLog.Desktop.Bridge;

/// <summary>
/// 极简诊断日志：把桥接/截屏关键事件追加到
/// %LocalAppData%\MapleLog.Desktop\bridge.log，便于定位"流没建起来"的原因。
/// 任何异常都吞掉，绝不影响主流程。
/// </summary>
public static class BridgeLog
{
    private static readonly object Gate = new();
    internal static string LogPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MapleLog.Desktop", "bridge.log");

    /// <summary>启动时调用：清空旧日志，写入会话分隔。</summary>
    public static void Reset()
    {
        try
        {
            var dir = Path.GetDirectoryName(LogPath)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(LogPath, $"===== session {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====\n", Encoding.UTF8);
        }
        catch { /* ignore */ }
    }

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff}  {message}\n", Encoding.UTF8);
            }
        }
        catch { /* ignore */ }
    }

    public static string Path_ => LogPath;
}
