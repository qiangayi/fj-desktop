using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using MapleLog.Desktop.Bridge;

namespace MapleLog.Desktop.Widget;

/// <summary>
/// 原生小组件窗口（自绘），由 WidgetDataProbe 读取站点实时统计，
/// 窗口完全由原生控制——可拖动、可置顶、无黑边、无地址栏、尺寸精确。
/// </summary>
public partial class WidgetWindow : Window
{
    // 位置记忆
    private static double _lastLeft = double.NaN;
    private static double _lastTop = double.NaN;
    private static readonly Brush PositiveBrush = MakeBrush(0x3D, 0xD5, 0x6A);
    private static readonly Brush NegativeBrush = MakeBrush(0xED, 0x4A, 0x4A);
    private static readonly Brush NeutralBrush = MakeBrush(0x8A, 0x90, 0xA0);
    private IReadOnlyList<double> _trendPoints = Array.Empty<double>();
    private string _recordingStatus = "";
    private string? _actionFeedback;

    /// <summary>请求站点执行动作（由宿主转发到页面）。</summary>
    public event Action<string>? ActionRequested;   // "start" | "stop"

    /// <summary>窗口关闭时通知宿主（用于关闭站点 PiP）。</summary>
    public event Action? CloseRequested;

    public WidgetWindow()
    {
        InitializeComponent();

        // 恢复上次位置，否则放在屏幕右上角
        if (!double.IsNaN(_lastLeft) && !double.IsNaN(_lastTop))
        {
            Left = _lastLeft;
            Top = _lastTop;
        }
        else
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 24;
            Top = wa.Top + 80;
        }

        LocationChanged += (_, _) =>
        {
            _lastLeft = Left;
            _lastTop = Top;
        };

        UpdateButtons(WidgetSnapshot.Empty, actionPending: false);

        // 关键：绝不抢焦点。截屏是屏幕拷贝模式，一旦本窗口抢走前台，
        // 游戏就被遮挡 → 截到错误画面 → 站点报「无法获取经验」。
        SourceInitialized += (_, _) => MakeNonActivating();
    }

    /// <summary>加上 WS_EX_NOACTIVATE / WS_EX_TOOLWINDOW，使窗口显示与点击都不夺取前台。</summary>
    private void MakeNonActivating()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            ex |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            SetWindowLong(hwnd, GWL_EXSTYLE, ex);
        }
        catch { }
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr h, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr h, int index, int value);

    /// <summary>用最新快照刷新界面（UI 线程）。</summary>
    public void Apply(WidgetSnapshot s, bool actionPending)
    {
        ExpAvgText.Text = s.ExpPerHour;
        ExpRtText.Text = s.ExpRealtime;
        MesosRateText.Text = s.MesosPerHour;
        MesosNetText.Text = s.MesosNet;
        ExpGainedText.Text = s.ExpGained;
        EtaText.Text = s.EtaToLevel;
        ElapsedText.Text = s.Elapsed;
        _recordingStatus = s.Status;
        StatusText.Text = _actionFeedback ?? _recordingStatus;

        // 趋势箭头
        if (s.ExpTrend > 0)
        {
            ExpTrendText.Text = "▲ 上升";
            ExpTrendText.Foreground = PositiveBrush;
        }
        else if (s.ExpTrend < 0)
        {
            ExpTrendText.Text = "▼ 下降";
            ExpTrendText.Foreground = NegativeBrush;
        }
        else
        {
            ExpTrendText.Text = "";
        }

        // 净金币颜色
        var amount = s.MesosNet.AsSpan().Trim();
        var negative = amount.StartsWith("-", StringComparison.Ordinal) || amount.StartsWith("−", StringComparison.Ordinal);
        var digits = amount.TrimStart('+').TrimStart('-').TrimStart('−');
        MesosNetText.Foreground = digits.IsEmpty || !char.IsDigit(digits[0])
            ? NeutralBrush
            : negative ? NegativeBrush : PositiveBrush;

        TrendHint.Visibility = s.Status == "记录中" && s.TrendPoints.Count < 2
            ? Visibility.Visible : Visibility.Collapsed;
        if (!_trendPoints.SequenceEqual(s.TrendPoints))
        {
            _trendPoints = s.TrendPoints;
            DrawTrend(_trendPoints);
        }
        UpdateButtons(s, actionPending);
    }

    public void SetActionFeedback(string? feedback)
    {
        _actionFeedback = feedback;
        StatusText.Text = feedback ?? _recordingStatus;
    }

    private void UpdateButtons(WidgetSnapshot s, bool actionPending)
    {
        var canPrimary = !actionPending && s.CanPrimary;
        var paused = s.PrimaryAction == "resume";
        StartBtn.IsEnabled = canPrimary && s.PrimaryAction == "start";
        PauseBtn.IsEnabled = canPrimary && s.PrimaryAction == "pause";
        PauseBtn.Visibility = paused ? Visibility.Collapsed : Visibility.Visible;
        ResumeBtn.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        ResumeBtn.IsEnabled = canPrimary && paused;
        StopBtn.IsEnabled = !actionPending && s.CanStop;
    }

    private static Brush MakeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>把趋势采样画成迷你折线。</summary>
    private void DrawTrend(IReadOnlyList<double> points)
    {
        TrendLine.Points.Clear();
        if (points.Count < 2)
        {
            TrendLine.Visibility = Visibility.Collapsed;
            return;
        }
        TrendLine.Visibility = Visibility.Visible;

        var w = TrendCanvas.ActualWidth > 0 ? TrendCanvas.ActualWidth : TrendCanvas.Width;
        var h = TrendCanvas.ActualHeight > 0 ? TrendCanvas.ActualHeight : TrendCanvas.Height;
        if (w <= 0 || h <= 0) return;

        var min = points.Min();
        var max = points.Max();
        var span = max - min;
        if (span <= 0) span = 1;

        var pad = 2.0;
        var usableH = Math.Max(1, h - pad * 2);
        var step = points.Count > 1 ? (w - pad * 2) / (points.Count - 1) : 0;

        for (var i = 0; i < points.Count; i++)
        {
            var x = pad + i * step;
            // SVG y 轴向下：值越大 → y 越小（画在上方）
            var y = pad + usableH - (points[i] - min) / span * usableH;
            TrendLine.Points.Add(new Point(x, y));
        }
    }

    // ===== 交互 =====

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 只拖动空白区域（按钮在各自 handler 里处理）
        if (e.OriginalSource is DependencyObject d && IsInsideButton(d)) return;
        try { DragMove(); } catch { /* 拖动中被释放 */ }
    }

    private static bool IsInsideButton(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is System.Windows.Controls.Button) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    private void StartBtn_Click(object sender, RoutedEventArgs e) => ActionRequested?.Invoke("start");

    private void StopBtn_Click(object sender, RoutedEventArgs e) => ActionRequested?.Invoke("stop");
    private void PauseBtn_Click(object sender, RoutedEventArgs e) => ActionRequested?.Invoke("pause");

    private void ResumeBtn_Click(object sender, RoutedEventArgs e) => ActionRequested?.Invoke("resume");

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        CloseRequested?.Invoke();
        Close();
    }
}
