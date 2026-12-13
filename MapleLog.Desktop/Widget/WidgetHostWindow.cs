using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using MapleLog.Desktop.Bridge;

namespace MapleLog.Desktop.Widget;

/// <summary>
/// 小组件原生宿主窗口（原型/正式共用）。
///
/// 思路：站点照常生成小组件（Document PiP 窗口），我们不重做任何渲染，
/// 而是创建自己的无边框 WPF 窗口，用 SetParent 把站点的 Chrome_WidgetWin_1
/// 嵌进来并铺满宿主客户区。这样：
///   · 内容 100% 站点原样（同一份 Vue 组件、同一套数据算法）
///   · 窗口尺寸/置顶/位置完全由我们控制
///   · 无地址栏、不进任务栏、可置顶游戏
/// </summary>
public sealed class WidgetHostWindow : Window
{
    private const int GWL_STYLE = -16;
    private const int WS_CHILD = 0x40000000;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_THICKFRAME = 0x00040000;

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    private IntPtr _hostHwnd;
    private IntPtr _childHwnd = IntPtr.Zero;
    private System.Windows.Threading.DispatcherTimer? _attachTimer;

    /// <summary>小组件设计尺寸（CSS px）。</summary>
    public double DesignWidth { get; set; } = 388;
    public double DesignHeight { get; set; } = 320;

    public WidgetHostWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = false;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Background = new SolidColorBrush(Color.FromRgb(0x15, 0x17, 0x1c));
        Title = "枫记小组件";

        // DPI 换算：WPF 的 Width/Height 是 DIP，与 CSS px 一致，无需额外缩放
        Width = DesignWidth;
        Height = DesignHeight;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var helper = new WindowInteropHelper(this);
        _hostHwnd = helper.Handle;
        // 宿主窗口无边框、不进 Alt+Tab
        var ex = GetWindowLong(_hostHwnd, -20);
        SetWindowLong(_hostHwnd, -20, ex | 0x00000080 /*WS_EX_TOOLWINDOW*/);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        BridgeLog.Write($"小组件宿主窗口已创建 {Width:F0}x{Height:F0}");
        // 每秒查找站点小组件窗口并嵌入，最多 15 秒
        var tries = 0;
        _attachTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _attachTimer.Tick += (_, _) =>
        {
            tries++;
            if (_childHwnd != IntPtr.Zero || tries > 50)
            {
                _attachTimer?.Stop();
                if (_childHwnd == IntPtr.Zero)
                    BridgeLog.Write("小组件宿主：未找到站点小组件窗口（可能未打开）");
                return;
            }
            var hwnd = FindSiteWidgetWindow();
            if (hwnd != IntPtr.Zero)
            {
                Attach(hwnd);
            }
        };
        _attachTimer.Start();
    }

    /// <summary>把站点小组件窗口设为宿主窗口的子窗口并铺满。</summary>
    private void Attach(IntPtr child)
    {
        try
        {
            // 1) 去掉标题栏/边框，加上 WS_CHILD
            var style = GetWindowLong(child, GWL_STYLE);
            style &= ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME);
            style |= WS_CHILD;
            SetWindowLong(child, GWL_STYLE, style);

            // 2) 设置父子关系
            SetParent(child, _hostHwnd);
            _childHwnd = child;

            // 3) 铺满宿主客户区
            ResizeChild();
            BridgeLog.Write($"小组件已嵌入宿主窗口 child=0x{child.ToInt64():X}");
        }
        catch (Exception ex)
        {
            BridgeLog.Write("小组件嵌入失败: " + ex.Message);
        }
    }

    private void ResizeChild()
    {
        if (_childHwnd == IntPtr.Zero) return;
        GetClientRect(_hostHwnd, out var rc);
        var hostW = rc.Right - rc.Left;
        var hostH = rc.Bottom - rc.Top;

        // Chromium 的 PiP 窗口自带自绘标题栏（“枫记” + 地址栏），WS_CAPTION 去不掉。
        // 做法：子窗口保持“内容区”宽度铺满，并向上偏移把标题栏推出可视范围，
        // 同时高度加回被遮掉的部分，保证底部内容完整。
        var dpi = GetDpiForWindow(_hostHwnd);
        if (dpi == 0) dpi = 96;
        var scale = dpi / 96.0;
        var chromeBarHeight = (int)Math.Round(ChromeBarCss * scale);

        SetWindowPos(_childHwnd, IntPtr.Zero,
            0, -chromeBarHeight,
            hostW, hostH + chromeBarHeight,
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    /// <summary>
    /// Chromium PiP 窗口自绘 chrome 高度（CSS px）：标题栏(~32) + 地址栏(~24)。
    /// 实测需 56 才能把两条都推出去；内容顶部由站点自行留白，无需额外补偿。
    /// </summary>
    private const double ChromeBarCss = 56;

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ResizeChild();
    }

    /// <summary>找站点的小组件窗口：类名 Chrome_WidgetWin_1、标题“枫记”、尺寸偏小。</summary>
    private static IntPtr FindSiteWidgetWindow()
    {
        var found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (found != IntPtr.Zero) return true;
            if (!IsWindowVisible(h)) return true;
            var cls = new StringBuilder(64);
            GetClassName(h, cls, 64);
            if (cls.ToString() != "Chrome_WidgetWin_1") return true;
            var title = new StringBuilder(64);
            GetWindowText(h, title, 64);
            if (!title.ToString().Contains("枫记")) return true;
            if (!GetWindowRect(h, out var r)) return true;
            var w = r.Right - r.Left;
            var hgt = r.Bottom - r.Top;
            if (w < 200 || w > 900 || hgt < 150 || hgt > 1400) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _attachTimer?.Stop();
        // 关闭宿主时，把小组件窗口还原为顶层窗口并关掉，避免残留
        if (_childHwnd != IntPtr.Zero)
        {
            try
            {
                SetParent(_childHwnd, IntPtr.Zero);
                var style = GetWindowLong(_childHwnd, GWL_STYLE);
                style &= ~WS_CHILD;
                style |= WS_POPUP;
                SetWindowLong(_childHwnd, GWL_STYLE, style);
                PostMessage(_childHwnd, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
            _childHwnd = IntPtr.Zero;
        }
    }

    // ===== Win32 =====

    private delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc cb, IntPtr l);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr h);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr h, StringBuilder s, int n);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr h, StringBuilder s, int n);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr h, out RECT r);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr h, out RECT r);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr h, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr h, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr child, IntPtr parent);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr h);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
}