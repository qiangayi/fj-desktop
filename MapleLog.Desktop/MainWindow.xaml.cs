using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MapleLog.Desktop.Bridge;
using MapleLog.Desktop.Native;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using WindowInfo = MapleLog.Desktop.Native.WindowEnumerator.WindowInfo;

namespace MapleLog.Desktop;

public partial class MainWindow : Window
{
    // 在线方案(A): WebView2 直接加载 https://fj.need.run/，资源/图片/更新全部由真实站点提供。
    private const string SiteUrl = "https://fj.need.run/";

    private readonly SettingsStore _settings;
    private NativeBridge? _bridge;
    private WindowInfo? _pendingWindow;
    private bool _refreshingWindowList;
    private bool _closingWidgets;
    private bool _widgetsClosed;

    public MainWindow() : this(new SettingsStore()) { }

    internal MainWindow(SettingsStore settings)
    {
        _settings = settings;
        InitializeComponent();
        // 打开即自动扫描窗口，用户不用先点按钮。
        RefreshWindowList(openDropDown: false);
    }

    // 只配置本程序的 WebView2，不影响系统浏览器、WGC 和 DirectML。
    internal static Task<CoreWebView2Environment> CreateWebViewEnvironmentAsync(
        string directory, DesktopOptions preferences)
    {
        var options = preferences.WebViewGpu ? null : new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = "--disable-gpu"
        };
        return CoreWebView2Environment.CreateAsync(userDataFolder: directory, options: options);
    }

    private async void WebView_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MapleLog.Desktop", "WebView2");
            var env = await CreateWebViewEnvironmentAsync(userDataFolder, _settings.ActiveOptions);
            await WebView.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"WebView2 初始化失败: {ex.Message}", "枫记桌面端",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void WebView_CoreInitCompleted(object? sender, CoreWebView2InitializationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
        {
            MessageBox.Show($"CoreWebView2 初始化失败: {e.InitializationException?.Message}",
                "枫记桌面端", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var core = WebView.CoreWebView2!;
        _bridge = new NativeBridge(core, _settings, this);
        BridgeLog.Write(_settings.ActiveOptions.WebViewGpu ? "WebView2 使用默认渲染" : "WebView2 已请求软件渲染");

        // 必须 await 完成再 Navigate，确保脚本在文档创建时注入；
        // 用 await 而非 .GetAwaiter().GetResult()，避免在 UI 线程上死锁。
        try
        {
            await _bridge.InjectScriptAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"注入桥接脚本失败: {ex.Message}", "枫记桌面端",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        if (_bridge != null) core.Navigate(SiteUrl);
    }

    private void RefreshBtn_Click(object sender, RoutedEventArgs e) => RefreshWindowList(openDropDown: true);

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_settings) { Owner = this };
        if (dialog.ShowDialog() == true)
            StatusText.Text = "桌面设置已保存，重启程序后生效。";
    }

    private void WindowCombo_DropDownOpened(object? sender, EventArgs e)
    {
        if (!_refreshingWindowList)
            RefreshWindowList(openDropDown: false);
    }

    private void WindowCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingWindowList) return;
        _pendingWindow = WindowCombo.SelectedItem as WindowInfo;
        if (_pendingWindow != null && _pendingWindow != _settings.SelectedWindow)
            StatusText.Text = "点『选定游戏窗口』确认选择。";
    }

    /// <summary>
    /// 先显示"正在扫描…"让界面立即有反馈，再在后台优先级做枚举，
    /// 避免用户觉得点了没反应而反复点击。
    /// </summary>
    private void RefreshWindowList(bool openDropDown)
    {
        StatusText.Text = "正在扫描窗口…";
        Dispatcher.InvokeAsync(() =>
        {
            _refreshingWindowList = true;
            try
            {
                DoRefresh();
                if (openDropDown && WindowCombo.Items.Count > 0) WindowCombo.IsDropDownOpen = true;
            }
            catch (Exception ex)
            {
                StatusText.Text = "枚举窗口失败: " + ex.Message;
            }
            finally
            {
                _refreshingWindowList = false;
            }
        }, DispatcherPriority.Background);
    }

    private void DoRefresh()
    {
        var rows = WindowEnumerator.ListVisibleWindows()
            .OrderByDescending(IsMapleStory)
            .ThenBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var restored = _settings.RestoreSelection(rows);
        if (_pendingWindow is { } pending)
            _pendingWindow = rows.Find(w => w.Handle == pending.Handle && w.ProcessId == pending.ProcessId);

        WindowCombo.ItemsSource = rows;
        WindowCombo.SelectedItem = _pendingWindow ?? restored ?? rows.FirstOrDefault(IsMapleStory) ?? rows.FirstOrDefault();

        if (rows.Count == 0)
        {
            StatusText.Text = "未找到可见窗口。请确认游戏已启动、未最小化，然后重试。";
            return;
        }

        if (_pendingWindow != null && _pendingWindow != restored)
        {
            StatusText.Text = "点『选定游戏窗口』确认选择。";
        }
        else if (restored != null)
        {
            StatusText.Text = $"已选: {restored.Display}  ｜  共 {rows.Count} 个窗口";
        }
        else if (_settings.SelectedWindow != null)
        {
            StatusText.Text = "无法确认上次的窗口。请启动游戏后刷新，或重新选定窗口。";
        }
        else if (rows.Any(IsMapleStory))
        {
            StatusText.Text = $"已找到 {rows.Count} 个窗口，并已自动选中冒险岛；点『选定游戏窗口』确认";
        }
        else
        {
            StatusText.Text = $"已找到 {rows.Count} 个窗口，请在下拉中选择冒险岛后点『选定游戏窗口』";
        }
    }

    private static bool IsMapleStory(WindowInfo r)
    {
        var p = r.ProcessName ?? "";
        var t = r.Title ?? "";
        return p.Contains("maple", StringComparison.OrdinalIgnoreCase)
            || p.Contains("冒险岛", StringComparison.OrdinalIgnoreCase)
            || t.Contains("冒险岛", StringComparison.OrdinalIgnoreCase)
            || t.Contains("maple story", StringComparison.OrdinalIgnoreCase)
            || t.Contains("maplestory", StringComparison.OrdinalIgnoreCase);
    }

    private void SelectBtn_Click(object sender, RoutedEventArgs e)
    {
        if (WindowCombo.SelectedItem is not WindowInfo row)
        {
            StatusText.Text = "请先在下拉列表中选择一个窗口，再点『选定游戏窗口』。";
            return;
        }

        if (!WindowEnumerator.BelongsToProcess(row))
        {
            StatusText.Text = "窗口已关闭，请刷新窗口列表后重试。";
            return;
        }

        var saved = _settings.SetSelected(row);
        _pendingWindow = null;
        BridgeLog.Write($"界面选定窗口: 0x{row.Handle.ToInt64():X} \"{row.Title}\" [{row.ProcessName}]");
        StatusText.Text = saved
            ? $"已选窗口: {row.Display}（已记住）"
            : $"已选窗口: {row.Display}（保存失败，本次可用）";
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _widgetsClosed || _bridge == null) return;

        e.Cancel = true;
        if (_closingWidgets) return;
        _closingWidgets = true;
        _ = CloseAfterWidgetsAsync(_bridge);
    }

    private async Task CloseAfterWidgetsAsync(NativeBridge bridge)
    {
        // 让当前 Closing 回调先返回，再发起最终关闭。
        await Dispatcher.Yield();
        try
        {
            await bridge.CloseWidgetsAsync();
        }
        finally
        {
            _widgetsClosed = true;
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        try
        {
            _bridge?.Dispose();
        }
        finally
        {
            _bridge = null;
            try
            {
                WebView.Dispose();
            }
            finally
            {
                base.OnClosed(e);
            }
        }
    }
}
