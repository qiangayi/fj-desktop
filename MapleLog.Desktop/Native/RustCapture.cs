using System;
using System.Runtime.InteropServices;

namespace MapleLog.Desktop.Native;

/// <summary>
/// Rust WGC 截屏模块的 P/Invoke 包装。
///
/// 能力：后台截取指定窗口（不要求前台、不怕遮挡），输出 PNG 字节。
/// 模块：maplelog_capture.dll（Rust cdylib，由 MapleLog.Rust\MapleLog.Capture 编译）。
///
/// 生命周期：
///   Start(hwnd) → 轮询 TryGetFrame() → Stop()
/// 失败时 GetError() 提供原因。
/// </summary>
public sealed class RustCapture : IDisposable
{
    private IntPtr _ctx = IntPtr.Zero;

    // ===== 导入 =====
    private const string Dll = "maplelog_capture";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ml_capture_start(IntPtr hwnd, uint intervalMs);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ml_capture_frame(IntPtr ctx, out uint len);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ml_capture_free(IntPtr ptr, uint len);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ml_capture_stop(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ml_capture_error(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ml_string_free(IntPtr ptr, uint len);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint ml_capture_frames(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint ml_capture_width(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint ml_capture_height(IntPtr ctx);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint ml_string_len(IntPtr ptr);

    // ===== 公开 API =====

    public bool IsRunning => _ctx != IntPtr.Zero;
    public uint FrameCount => _ctx != IntPtr.Zero ? ml_capture_frames(_ctx) : 0;
    public uint Width => _ctx != IntPtr.Zero ? ml_capture_width(_ctx) : 0;
    public uint Height => _ctx != IntPtr.Zero ? ml_capture_height(_ctx) : 0;

    /// <summary>启动后台截屏。</summary>
    public bool Start(IntPtr hwnd, int intervalMs = 500)
    {
        if (_ctx != IntPtr.Zero) Stop();
        _ctx = ml_capture_start(hwnd, (uint)Math.Max(50, intervalMs));
        return _ctx != IntPtr.Zero;
    }

    /// <summary>取最新一帧 PNG；无新帧返回 null。</summary>
    public byte[]? TryGetFrame()
    {
        if (_ctx == IntPtr.Zero) return null;
        var len = 0u;
        var ptr = ml_capture_frame(_ctx, out len);
        if (ptr == IntPtr.Zero || len == 0) return null;
        try
        {
            var bytes = new byte[len];
            Marshal.Copy(ptr, bytes, 0, (int)len);
            return bytes;
        }
        finally
        {
            ml_capture_free(ptr, len);
        }
    }

    /// <summary>读取最近一次错误（可能有）。</summary>
    public string? GetError()
    {
        if (_ctx == IntPtr.Zero) return null;
        var ptr = ml_capture_error(_ctx);
        if (ptr == IntPtr.Zero) return null;
        var len = ml_string_len(ptr);
        try
        {
            if (len == 0) return null;
            var bytes = new byte[len];
            Marshal.Copy(ptr, bytes, 0, (int)len);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            ml_string_free(ptr, len);
        }
    }

    /// <summary>停止并释放。</summary>
    public void Stop()
    {
        if (_ctx != IntPtr.Zero)
        {
            ml_capture_stop(_ctx);
            _ctx = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }

    ~RustCapture() => Stop();
}