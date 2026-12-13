using System.Windows;
using MapleLog.Desktop.Bridge;

namespace MapleLog.Desktop;

public partial class SettingsWindow : Window
{
    private readonly SettingsStore _settings;
    private bool _preferredRgba;

    internal SettingsWindow(SettingsStore settings)
    {
        _settings = settings;
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        MaxWidth = SystemParameters.WorkArea.Width - 24;
        ShowOptions(settings.Options);
        if (settings.Options != settings.Options.WithEnvironmentOverrides())
            ShowNotice("当前启动参数覆盖了部分选项。这里显示和保存的是你的个人设置。");
    }

    private void ShowOptions(DesktopOptions options)
    {
        Gpu.IsChecked = options.WebViewGpu;
        NativeOcr.IsChecked = options.LazyNativeOcr;
        BrowserOcr.IsChecked = options.LazyBrowserOcr;
        Rgba.IsChecked = _preferredRgba = options.RgbaFrames;
        Png.IsChecked = !options.RgbaFrames;
        Diagnostics.IsChecked = options.SaveDiagnosticImages;
    }

    private void Diagnostics_Changed(object sender, RoutedEventArgs e)
    {
        // PNG 仅在诊断期间强制使用，保存时保留用户选择的传输格式。
        bool diagnostics = Diagnostics.IsChecked == true;
        FormatSelector.IsEnabled = !diagnostics;
        if (diagnostics)
        {
            _preferredRgba = Rgba.IsChecked == true;
            Png.IsChecked = true;
        }
        else if (_preferredRgba) Rgba.IsChecked = true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var options = new DesktopOptions
        {
            WebViewGpu = Gpu.IsChecked == true,
            RgbaFrames = Diagnostics.IsChecked == true ? _preferredRgba : Rgba.IsChecked == true,
            LazyNativeOcr = NativeOcr.IsChecked == true,
            LazyBrowserOcr = BrowserOcr.IsChecked == true,
            SaveDiagnosticImages = Diagnostics.IsChecked == true
        };
        if (_settings.SaveOptions(options)) DialogResult = true;
        else ShowNotice("无法保存设置。请检查本机配置目录的写入权限或可用空间，然后重试。");
    }

    private void ShowNotice(string message)
    {
        Notice.Text = message;
        Notice.Visibility = Visibility.Visible;
    }

    private void Reset_Click(object sender, RoutedEventArgs e) => ShowOptions(new DesktopOptions());
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
