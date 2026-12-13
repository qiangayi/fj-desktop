namespace MapleLog.Desktop.Bridge;

/// <summary>保存用户的选择，启动参数和诊断模式不会反写首选项。</summary>
internal sealed record DesktopOptions
{
    public bool WebViewGpu { get; init; }
    public bool RgbaFrames { get; init; } = true;
    public bool LazyNativeOcr { get; init; } = true;
    public bool LazyBrowserOcr { get; init; } = true;
    public bool SaveDiagnosticImages { get; init; }

    internal bool UseRgba => RgbaFrames && !SaveDiagnosticImages;

    internal DesktopOptions WithEnvironmentOverrides()
    {
        static bool Read(string name, bool fallback) => Environment.GetEnvironmentVariable(name) switch
        {
            "1" => true,
            "0" => false,
            _ => fallback
        };

        return this with
        {
            WebViewGpu = Read("MAPLELOG_WEBVIEW2_GPU", WebViewGpu),
            RgbaFrames = Read("MAPLELOG_RGBA_FRAMES", RgbaFrames),
            LazyNativeOcr = Read("MAPLELOG_LAZY_NATIVE_OCR", LazyNativeOcr),
            LazyBrowserOcr = Read("MAPLELOG_LAZY_BROWSER_OCR", LazyBrowserOcr),
            SaveDiagnosticImages = Read("MAPLELOG_SAVE_DIAGNOSTIC_IMAGES", SaveDiagnosticImages)
        };
    }
}
