using System.IO;
using System.Text.Json;
using MapleLog.Desktop.Native;
using WindowInfo = MapleLog.Desktop.Native.WindowEnumerator.WindowInfo;

namespace MapleLog.Desktop.Bridge;

/// <summary>
/// 桌面选项与窗口身份分开保存，避免旧版本恢复窗口时覆盖新选项。
/// </summary>
public sealed class SettingsStore
{
    private static readonly string DefaultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MapleLog.Desktop", "settings.json");

    private class Model
    {
        public long WindowHandle { get; set; }
        public string? WindowTitle { get; set; }
        public string? ProcessName { get; set; }
        public int ProcessId { get; set; }
    }

    private readonly string _filePath;
    private readonly string _optionsPath;
    private readonly DesktopOptions _startup;
    internal DesktopOptions Options { get; private set; }
    internal DesktopOptions ActiveOptions => _startup.WithEnvironmentOverrides();
    public WindowInfo? SelectedWindow { get; private set; }

    public SettingsStore() : this(DefaultPath) { }

    internal SettingsStore(string filePath)
    {
        _filePath = Path.GetFullPath(filePath);
        _optionsPath = Path.Combine(Path.GetDirectoryName(_filePath)!, "desktop-options.json");
        Options = _startup = LoadOptions();
        SelectedWindow = Load();
    }

    private DesktopOptions LoadOptions()
    {
        try
        {
            if (File.Exists(_optionsPath))
                return JsonSerializer.Deserialize<DesktopOptions>(File.ReadAllText(_optionsPath)) ?? new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            BridgeLog.Write($"读取桌面设置失败，使用默认值。{ex.Message}");
        }
        return new();
    }

    internal bool SaveOptions(DesktopOptions options)
    {
        if (!WriteJson(_optionsPath, options)) return false;
        Options = options;
        return true;
    }

    public bool SetSelected(WindowInfo window)
    {
        SelectedWindow = window;
        return WriteJson(_filePath, new Model
        {
            WindowHandle = window.Handle.ToInt64(),
            WindowTitle = window.Title,
            ProcessName = window.ProcessName,
            ProcessId = window.ProcessId
        });
    }

    public WindowInfo? RestoreSelection(IReadOnlyList<WindowInfo> windows)
    {
        if (SelectedWindow is not { } saved) return null;

        var current = WindowEnumerator.FindMatchingWindow(saved, windows);
        if (current != null && current != saved)
            SetSelected(current);
        return current;
    }

    private WindowInfo? Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return null;
            var model = JsonSerializer.Deserialize<Model>(File.ReadAllText(_filePath));
            if (model == null || model.WindowHandle == 0) return null;
            return new WindowInfo((IntPtr)model.WindowHandle, model.WindowTitle ?? "", model.ProcessName ?? "", model.ProcessId);
        }
        catch (Exception ex)
        {
            BridgeLog.Write($"读取窗口设置失败: {ex.Message}");
            return null;
        }
    }

    private static bool WriteJson<T>(string path, T value)
    {
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(tempPath, JsonSerializer.Serialize(value));
            File.Move(tempPath, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            BridgeLog.Write($"保存 {Path.GetFileName(path)} 失败。{ex.Message}");
            try { File.Delete(tempPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }
    }
}
