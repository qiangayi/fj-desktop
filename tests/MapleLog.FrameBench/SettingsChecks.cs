using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MapleLog.Desktop;
using MapleLog.Desktop.Bridge;
using MapleLog.Desktop.Native;

internal static class SettingsChecks
{
    public static void Run(string[] args)
    {
        string[] keys = ["MAPLELOG_WEBVIEW2_GPU", "MAPLELOG_RGBA_FRAMES", "MAPLELOG_LAZY_NATIVE_OCR",
                         "MAPLELOG_LAZY_BROWSER_OCR", "MAPLELOG_SAVE_DIAGNOSTIC_IMAGES"];
        var previous = keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        var dir = Directory.CreateTempSubdirectory("MapleLog-SettingsTest-");
        var log = BridgeLog.LogPath;
        try
        {
            BridgeLog.LogPath = Path.Combine(dir.FullName, "bridge.log");
            foreach (var key in keys) Environment.SetEnvironmentVariable(key, null);
            var path = Path.Combine(dir.FullName, "settings.json");
            var optionsPath = Path.Combine(dir.FullName, "desktop-options.json");
            var window = new WindowEnumerator.WindowInfo(123, "Test", "Game", 456);
            var store = new SettingsStore(path);
            CheckEntry(store);
            Check(store.SetSelected(window), "窗口选择写入失败");
            var defaults = new DesktopOptions();
            bool saved = Edit(store, d =>
            {
                CheckDefaults(d);
                int preview = Array.IndexOf(args, "--preview");
                if (preview >= 0) Preview(d, args[preview + 1]);
                d.Gpu.IsChecked = true;
                d.NativeOcr.IsChecked = d.BrowserOcr.IsChecked = false;
                d.Diagnostics.IsChecked = true;
                Check(d.Png.IsChecked == true && !d.FormatSelector.IsEnabled &&
                      d.FormatHint.Text.Contains("诊断"), "诊断模式未切换至 PNG");
                d.Diagnostics.IsChecked = false;
                Check(d.Rgba.IsChecked == true && d.FormatSelector.IsEnabled, "未恢复 RGBA");
                d.Diagnostics.IsChecked = true;
                Click(d.SaveButton);
            });
            var diagnostic = defaults with { WebViewGpu = true, LazyNativeOcr = false,
                LazyBrowserOcr = false, SaveDiagnosticImages = true };
            Check(saved && store.Options == diagnostic && store.ActiveOptions == defaults,
                "保存设置影响了当前会话");
            store = new SettingsStore(path);
            Check(store.ActiveOptions == diagnostic && !store.ActiveOptions.UseRgba, "重启后诊断配置错误");
            Check(!Edit(store, d =>
            {
                Check(d.Diagnostics.IsChecked == true && d.Png.IsChecked == true && !d.Png.IsEnabled,
                    "诊断状态未保留");
                d.Diagnostics.IsChecked = false;
                Check(d.Rgba.IsChecked == true, "诊断覆盖了传输偏好");
                d.Png.IsChecked = true;
                d.Diagnostics.IsChecked = true;
                d.Diagnostics.IsChecked = false;
                Check(d.Png.IsChecked == true, "原本选择的 PNG 丢失");
                d.ResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                CheckDefaults(d);
                Click(d.CancelButton);
            }) && new SettingsStore(path).Options == diagnostic, "取消保存后磁盘配置发生变化");
            Check(Edit(store, d =>
            {
                d.Diagnostics.IsChecked = false;
                d.Png.IsChecked = true;
                Click(d.SaveButton);
            }) && !new SettingsStore(path).ActiveOptions.UseRgba, "手动选择 PNG 未生效");
            Check(Edit(store, d =>
            {
                d.ResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                CheckDefaults(d);
                Click(d.SaveButton);
            }), "恢复默认值未保存");
            foreach (var key in keys) Environment.SetEnvironmentVariable(key,
                key is "MAPLELOG_WEBVIEW2_GPU" or "MAPLELOG_SAVE_DIAGNOSTIC_IMAGES" ? "1" : "0");
            store = new SettingsStore(path);
            Check(store.ActiveOptions == (diagnostic with { RgbaFrames = false }) &&
                  store.Options == defaults && store.SelectedWindow == window, "环境覆盖或窗口配置异常");
            File.WriteAllText(optionsPath, "{");
            Check(new SettingsStore(path).Options == defaults, "损坏配置未回退到默认值");
            File.Delete(optionsPath);
            Directory.CreateDirectory(optionsPath);
            Check(!Edit(store, d =>
            {
                d.Gpu.IsChecked = true;
                d.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(d.IsVisible && d.Notice.Text.Contains("无法保存") && store.Options == defaults,
                    "写入失败时丢失了修改或误报已保存");
                Click(d.CancelButton);
            }), "写入失败时未保留对话框");
            Console.WriteLine("PASS WPF toolbar, settings, PNG diagnostics, restart, cancel, reset, overrides, write failure");
        }
        finally
        {
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
            BridgeLog.LogPath = log;
            dir.Delete(true);
        }
    }

    private static void CheckEntry(SettingsStore store)
    {
        var main = new MainWindow(store) { Left = -8000, Top = -8000, ShowActivated = false, ShowInTaskbar = false };
        // 实测主窗口按钮。先移除 WebView2，避免加载个人资料和在线站点。
        ((Grid)main.Content).Children.Remove(main.WebView);
        try
        {
            main.Width = main.MinWidth;
            main.Show();
            main.UpdateLayout();
            var button = main.SettingsBtn;
            var origin = button.TranslatePoint(new Point(), main);
            Check(button.IsVisible && button.ActualWidth > 0 &&
                  origin.X + button.ActualWidth <= main.ActualWidth, "窄窗口下设置按钮被遮挡");
            main.Width = 1280;
            main.UpdateLayout();
            bool opened = false;
            main.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                var dialog = main.OwnedWindows.OfType<SettingsWindow>().SingleOrDefault();
                if (dialog == null) return;
                dialog.MaxHeight = 400;
                dialog.UpdateLayout();
                opened = dialog.SaveButton.IsVisible && dialog.ActualHeight <= 401;
                dialog.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (dialog.IsVisible) dialog.Close();
            });
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(opened && main.StatusText.Text.Contains("已保存"), "主窗口设置入口或保存提示异常");
        }
        finally { main.Close(); }
    }

    private static bool Edit(SettingsStore store, Action<SettingsWindow> edit)
    {
        var dialog = new SettingsWindow(store)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Top = -8000, Left = -8000, ShowActivated = false
        };
        Exception? error = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        timer.Tick += (_, _) => { error = new TimeoutException("设置对话框没有关闭"); dialog.Close(); };
        dialog.ContentRendered += (_, _) =>
        {
            try { edit(dialog); }
            catch (Exception ex) { error = ex; dialog.Close(); }
        };
        timer.Start();
        bool result;
        try { result = dialog.ShowDialog() == true; }
        finally { timer.Stop(); }
        if (error != null) throw new InvalidOperationException("WPF 设置测试失败", error);
        return result;
    }

    private static void Preview(SettingsWindow dialog, string file)
    {
        var root = (FrameworkElement)dialog.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * 1.5),
            (int)Math.Ceiling(root.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(file);
        encoder.Save(output);
    }

    private static void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();

    private static void CheckDefaults(SettingsWindow d) =>
        Check(d.Gpu.IsChecked == false && d.Rgba.IsChecked == true && d.Rgba.IsEnabled &&
              d.NativeOcr.IsChecked == true && d.BrowserOcr.IsChecked == true &&
              d.Diagnostics.IsChecked == false, "默认设置错误");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
