using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MapleLog.Desktop.Native;

/// <summary>
/// 枚举当前桌面可见窗口，供用户手动选择游戏窗口。
/// </summary>
public static class WindowEnumerator
{
    public record WindowInfo(IntPtr Handle, string Title, string ProcessName, int ProcessId)
    {
        public string Display => $"{Title}   [{ProcessName}]";
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    /// <summary>
    /// 列出可见的、有标题的顶层窗口（过滤掉工具条/空标题）。
    /// </summary>
    public static List<WindowInfo> ListVisibleWindows()
    {
        var sw = Stopwatch.StartNew();
        var result = new List<WindowInfo>();
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            var len = GetWindowTextLength(hWnd);
            if (len <= 0) return true;

            var sb = new StringBuilder(len + 1);
            GetWindowText(hWnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (string.IsNullOrEmpty(title)) return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            string procName = "";
            try
            {
                using var proc = Process.GetProcessById(unchecked((int)pid));
                procName = proc.ProcessName;
            }
            catch { /* 进程可能已退出 */ }

            // 过滤掉我们自己的窗口与常见无关注窗口
            if (procName.Equals("MapleLog.Desktop", StringComparison.OrdinalIgnoreCase)) return true;

            result.Add(new WindowInfo(hWnd, title, procName, (int)pid));
            return true;
        }, IntPtr.Zero);

        sw.Stop();
        Bridge.BridgeLog.Write($"枚举窗口 {result.Count} 个，耗时 {sw.ElapsedMilliseconds}ms");
        return result;
    }

    public static WindowInfo? FindMatchingWindow(WindowInfo saved, IReadOnlyList<WindowInfo> windows)
    {
        var sameProcess = windows
            .Where(w => w.ProcessName.Equals(saved.ProcessName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        bool SameTitle(WindowInfo w) => w.Title.Equals(saved.Title, StringComparison.OrdinalIgnoreCase);
        bool SameInstance(WindowInfo w) => saved.ProcessId != 0 && w.ProcessId == saved.ProcessId;

        // HWND 会被系统复用，只有窗口标题或进程实例也匹配才沿用。
        var sameHandle = sameProcess.Find(w =>
            w.Handle == saved.Handle && (saved.ProcessId == 0 ? SameTitle(w) : SameInstance(w)));
        if (sameHandle != null || saved.ProcessName.Length == 0) return sameHandle;

        var sameInstance = sameProcess.Where(SameInstance).ToList();
        var sameTitleInInstance = sameInstance.Where(SameTitle).ToList();
        if (sameTitleInInstance.Count == 1) return sameTitleInInstance[0];
        if (sameTitleInInstance.Count > 1) return null;

        var sameTitle = sameProcess.Where(SameTitle).ToList();
        if (sameTitle.Count == 1) return sameTitle[0];
        if (sameTitle.Count > 1) return null;

        // 仍在同一进程中的窗口可能重建并改名。
        return sameInstance.Count == 1 ? sameInstance[0] : null;
    }

    public static bool BelongsToProcess(WindowInfo window) =>
        GetWindowThreadProcessId(window.Handle, out var pid) != 0 && pid == (uint)window.ProcessId;
}
