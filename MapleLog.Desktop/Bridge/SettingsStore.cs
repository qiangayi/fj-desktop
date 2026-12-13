using System.IO;
using System.Text.Json;
using MapleLog.Desktop.Native;
using WindowInfo = MapleLog.Desktop.Native.WindowEnumerator.WindowInfo;

namespace MapleLog.Desktop.Bridge;

/// <summary>
/// 持久化桌面侧设置，记录已确认的窗口及其身份信息。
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
    public WindowInfo? SelectedWindow { get; private set; }

    public SettingsStore() : this(DefaultPath) { }

    internal SettingsStore(string filePath)
    {
        _filePath = filePath;
        SelectedWindow = Load();
    }

    public bool SetSelected(WindowInfo window)
    {
        SelectedWindow = window;
        return Save(window);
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

    private bool Save(WindowInfo window)
    {
        var tempPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var model = new Model
            {
                WindowHandle = window.Handle.ToInt64(),
                WindowTitle = window.Title,
                ProcessName = window.ProcessName,
                ProcessId = window.ProcessId
            };
            File.WriteAllText(tempPath, JsonSerializer.Serialize(model));
            File.Move(tempPath, _filePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            BridgeLog.Write($"保存窗口设置失败: {ex.Message}");
            try { File.Delete(tempPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }
    }
}
