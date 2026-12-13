// 枫记 WGC 截屏模块
//
// 对外导出 C ABI，供 C# P/Invoke 调用。
// 默认输出 PNG。可选的 RGBA8 路径保留完整画幅，不经过图片编解码。
//
// C# 侧用法：
//   let h = ml_capture_start(hwnd);
//   loop {
//     let ptr = ml_capture_frame(h, &mut len);   // 返回 PNG 字节指针
//     if !ptr.is_null() { /* 消费 len 字节 */ ml_capture_free(ptr, len); }
//   }
//   ml_capture_stop(h);

use std::slice;
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::Arc;
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

use windows::core::Interface;
use windows::Graphics::Capture::{Direct3D11CaptureFramePool, GraphicsCaptureItem};
use windows::Graphics::DirectX::Direct3D11::IDirect3DDevice;
use windows::Graphics::DirectX::DirectXPixelFormat;
use windows::Win32::Foundation::HWND;
use windows::Win32::Graphics::Direct3D::D3D_DRIVER_TYPE_HARDWARE;
use windows::Win32::Graphics::Direct3D11::{
    D3D11CreateDevice, D3D11_CPU_ACCESS_READ, D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_MAP_READ,
    D3D11_SDK_VERSION, D3D11_TEXTURE2D_DESC, D3D11_USAGE_STAGING, ID3D11Device, ID3D11DeviceContext,
    ID3D11Texture2D,
};
use windows::Win32::Graphics::Dxgi::Common::{DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC};
use windows::Win32::Graphics::Dxgi::IDXGIDevice;
use windows::Win32::System::WinRT::Direct3D11::{
    CreateDirect3D11DeviceFromDXGIDevice, IDirect3DDxgiInterfaceAccess,
};
use windows::Win32::System::WinRT::Graphics::Capture::IGraphicsCaptureItemInterop;
use windows::Win32::System::WinRT::{RoGetActivationFactory, RoInitialize, RO_INIT_MULTITHREADED};

// ==================== 句柄与状态 ====================

enum Output {
    Png(Option<Vec<u8>>),
    Rgba { pixels: Vec<u8>, ready: bool },
}

impl Output {
    fn read_rgba(&mut self, dest: &mut [u8]) -> bool {
        if let Self::Rgba { pixels, ready } = self {
            if *ready && pixels.len() == dest.len() {
                dest.copy_from_slice(pixels);
                *ready = false;
                return true;
            }
        }
        false
    }
}

pub struct CaptureContext {
    stop: Arc<AtomicBool>,
    interval_ms: Arc<AtomicU32>,
    thread: Option<JoinHandle<()>>,
    latest: Arc<parking_lot::Mutex<Output>>,
    /// 最近一次错误信息（UTF-8）
    last_error: Arc<parking_lot::Mutex<Option<String>>>,
    /// 截取的帧数
    frame_count: Arc<std::sync::atomic::AtomicU64>,
    /// 目标尺寸
    width: Arc<std::sync::atomic::AtomicU32>,
    height: Arc<std::sync::atomic::AtomicU32>,
}

// ==================== 导出接口 ====================

/// 启动截屏。返回句柄（0 表示失败）。
#[no_mangle]
pub extern "C" fn ml_capture_start(hwnd: isize, interval_ms: u32) -> *mut CaptureContext {
    unsafe {
        let _ = RoInitialize(RO_INIT_MULTITHREADED);
    }

    let stop = Arc::new(AtomicBool::new(false));
    let latest = Arc::new(parking_lot::Mutex::new(Output::Png(None)));
    let last_error = Arc::new(parking_lot::Mutex::new(None));
    let frame_count = Arc::new(std::sync::atomic::AtomicU64::new(0));
    let width = Arc::new(std::sync::atomic::AtomicU32::new(0));
    let height = Arc::new(std::sync::atomic::AtomicU32::new(0));

    let interval_ms = Arc::new(AtomicU32::new(interval_ms.max(33)));
    let interval = interval_ms.clone();
    let stop2 = stop.clone();
    let latest2 = latest.clone();
    let err2 = last_error.clone();
    let fc2 = frame_count.clone();
    let w2 = width.clone();
    let h2 = height.clone();

    let thread = std::thread::spawn(move || {
        capture_loop(
            HWND(hwnd as *mut core::ffi::c_void),
            interval,
            stop2,
            latest2,
            err2,
            fc2,
            w2,
            h2,
        );
    });

    let ctx = Box::new(CaptureContext {
        stop,
        interval_ms,
        thread: Some(thread),
        latest,
        last_error,
        frame_count,
        width,
        height,
    });
    Box::into_raw(ctx)
}

/// 不重建 WGC 会话。打断低频档的长等待，由工作线程重新计算下一帧时间。
#[no_mangle]
pub extern "C" fn ml_capture_set_interval(ctx: *mut CaptureContext, interval_ms: u32) {
    if ctx.is_null() { return; }
    let ctx = unsafe { &*ctx };
    ctx.interval_ms.store(interval_ms.max(33), Ordering::Release);
    if let Some(t) = &ctx.thread { t.thread().unpark(); }
}

/// 切换时丢弃旧格式的待发送帧。旧版调用方无需调用，仍然读取 PNG。
#[no_mangle]
pub extern "C" fn ml_capture_set_rgba(ctx: *mut CaptureContext, enabled: u32) {
    if ctx.is_null() { return; }
    let ctx = unsafe { &*ctx };
    *ctx.latest.lock() = if enabled != 0 {
        Output::Rgba { pixels: Vec::new(), ready: false }
    } else {
        Output::Png(None)
    };
}

/// # Safety
/// ctx 必须保持有效，dest 指向由调用方提供的 len 字节可写空间。
#[no_mangle]
pub unsafe extern "C" fn ml_capture_read_rgba(
    ctx: *mut CaptureContext, dest: *mut u8, len: u32,
) -> u32 {
    if ctx.is_null() || dest.is_null() || len == 0 { return 0; }
    let ctx = unsafe { &*ctx };
    let pixels = unsafe { slice::from_raw_parts_mut(dest, len as usize) };
    ctx.latest.lock().read_rgba(pixels) as u32
}

/// 取最新一帧 PNG。返回字节指针（需调用 ml_capture_free 释放），长度写入 out_len。
/// 无新帧时返回 null。
#[no_mangle]
pub extern "C" fn ml_capture_frame(
    ctx: *mut CaptureContext,
    out_len: *mut u32,
) -> *mut u8 {
    if ctx.is_null() || out_len.is_null() {
        return core::ptr::null_mut();
    }
    let ctx = unsafe { &*ctx };

    let data = {
        let mut guard = ctx.latest.lock();
        match &mut *guard {
            Output::Png(frame) => frame.take(),
            Output::Rgba { .. } => None,
        }
    };

    match data {
        Some(v) if !v.is_empty() => {
            let boxed = v.into_boxed_slice();
            let len = boxed.len() as u32;
            let ptr = Box::into_raw(boxed) as *mut u8;
            unsafe { *out_len = len };
            ptr
        }
        _ => {
            unsafe { *out_len = 0 };
            core::ptr::null_mut()
        }
    }
}

/// 释放 ml_capture_frame 返回的缓冲区。
#[no_mangle]
pub extern "C" fn ml_capture_free(ptr: *mut u8, len: u32) {
    if ptr.is_null() || len == 0 {
        return;
    }
    unsafe {
        let slice = slice::from_raw_parts_mut(ptr, len as usize);
        let _ = Box::from_raw(slice as *mut [u8]);
    }
}

/// 停止截屏并释放句柄。
#[no_mangle]
pub extern "C" fn ml_capture_stop(ctx: *mut CaptureContext) {
    if ctx.is_null() {
        return;
    }
    let ctx = unsafe { Box::from_raw(ctx) };
    ctx.stop.store(true, Ordering::SeqCst);
    if let Some(t) = ctx.thread {
        t.thread().unpark();
        let _ = t.join();
    }
}

/// 读取最近一次错误（返回 UTF-8 指针，调用方用 ml_string_free 释放）。
#[no_mangle]
pub extern "C" fn ml_capture_error(ctx: *mut CaptureContext) -> *mut u8 {
    if ctx.is_null() {
        return core::ptr::null_mut();
    }
    let ctx = unsafe { &*ctx };
    let msg = { ctx.last_error.lock().clone() };
    export_string(msg)
}

/// 帧计数。
#[no_mangle]
pub extern "C" fn ml_capture_frames(ctx: *mut CaptureContext) -> u64 {
    if ctx.is_null() {
        return 0;
    }
    unsafe { &*ctx }.frame_count.load(Ordering::Relaxed)
}

/// 截取尺寸（宽）。0 表示尚未就绪。
#[no_mangle]
pub extern "C" fn ml_capture_width(ctx: *mut CaptureContext) -> u32 {
    if ctx.is_null() { return 0; }
    unsafe { &*ctx }.width.load(Ordering::Relaxed)
}

#[no_mangle]
pub extern "C" fn ml_capture_height(ctx: *mut CaptureContext) -> u32 {
    if ctx.is_null() { return 0; }
    unsafe { &*ctx }.height.load(Ordering::Relaxed)
}

/// 释放字符串。
#[no_mangle]
pub extern "C" fn ml_string_free(ptr: *mut u8, len: u32) {
    ml_capture_free(ptr, len);
}

/// 取错误字符串长度（配合 ml_capture_error 使用）。
#[no_mangle]
pub extern "C" fn ml_string_len(ptr: *mut u8) -> u32 {
    if ptr.is_null() {
        return 0;
    }
    unsafe {
        let c = std::ffi::CStr::from_ptr(ptr as *const i8);
        c.to_bytes().len() as u32
    }
}

// ==================== 内部实现 ====================

fn export_string(s: Option<String>) -> *mut u8 {
    match s {
        Some(v) if !v.is_empty() => {
            let mut bytes = v.into_bytes();
            bytes.push(0); // NUL 结尾，便于 CStr
            let boxed = bytes.into_boxed_slice();
            Box::into_raw(boxed) as *mut u8
        }
        _ => core::ptr::null_mut(),
    }
}

// 从上次取帧的起点计时，避免把像素转换和编码耗时叠加到每个间隔。
fn wait_for_frame(last: Instant, interval_ms: &AtomicU32, stop: &AtomicBool) -> bool {
    while !stop.load(Ordering::Acquire) {
        let period = Duration::from_millis(interval_ms.load(Ordering::Acquire) as u64);
        let Some(remaining) = period.checked_sub(last.elapsed()) else { return true };
        std::thread::park_timeout(remaining);
    }
    false
}

fn capture_loop(
    hwnd: HWND,
    interval_ms: Arc<AtomicU32>,
    stop: Arc<AtomicBool>,
    latest: Arc<parking_lot::Mutex<Output>>,
    last_error: Arc<parking_lot::Mutex<Option<String>>>,
    frame_count: Arc<std::sync::atomic::AtomicU64>,
    width: Arc<std::sync::atomic::AtomicU32>,
    height: Arc<std::sync::atomic::AtomicU32>,
) {
    let set_err = |e: String| {
        *last_error.lock() = Some(e);
    };

    unsafe {
        // D3D11 设备
        let mut device: Option<ID3D11Device> = None;
        let mut context: Option<ID3D11DeviceContext> = None;
        let mut level = windows::Win32::Graphics::Direct3D::D3D_FEATURE_LEVEL_11_0;
        let hr = D3D11CreateDevice(
            None,
            D3D_DRIVER_TYPE_HARDWARE,
            None,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            None,
            D3D11_SDK_VERSION,
            Some(&mut device),
            Some(&mut level),
            Some(&mut context),
        );
        let (device, context) = match (device, context) {
            (Some(d), Some(c)) => (d, c),
            _ => {
                set_err(format!("D3D11CreateDevice 失败: {hr:?}"));
                return;
            }
        };

        let dxgi: IDXGIDevice = match device.cast() {
            Ok(d) => d,
            Err(e) => { set_err(format!("cast IDXGIDevice 失败: {e:?}")); return; }
        };
        let inspectable = match CreateDirect3D11DeviceFromDXGIDevice(&dxgi) {
            Ok(i) => i,
            Err(e) => { set_err(format!("CreateDirect3D11Device 失败: {e:?}")); return; }
        };
        let winrt_device: IDirect3DDevice = match inspectable.cast() {
            Ok(d) => d,
            Err(e) => { set_err(format!("cast IDirect3DDevice 失败: {e:?}")); return; }
        };

        // 捕获项
        let factory: IGraphicsCaptureItemInterop =
            match RoGetActivationFactory(&windows::core::HSTRING::from(
                "Windows.Graphics.Capture.GraphicsCaptureItem",
            )) {
                Ok(f) => f,
                Err(e) => { set_err(format!("拿捕获工厂失败: {e:?}")); return; }
            };
        let item: GraphicsCaptureItem = match factory.CreateForWindow(hwnd) {
            Ok(i) => i,
            Err(e) => { set_err(format!("CreateForWindow 失败: {e:?}")); return; }
        };

        let size = match item.Size() {
            Ok(s) => s,
            Err(e) => { set_err(format!("get_Size 失败: {e:?}")); return; }
        };
        if size.Width <= 0 || size.Height <= 0 {
            set_err(format!("捕获尺寸无效: {}x{}", size.Width, size.Height));
            return;
        }
        width.store(size.Width as u32, Ordering::Relaxed);
        height.store(size.Height as u32, Ordering::Relaxed);

        let pool = match Direct3D11CaptureFramePool::CreateFreeThreaded(
            &winrt_device,
            DirectXPixelFormat::B8G8R8A8UIntNormalized,
            2,
            size,
        ) {
            Ok(p) => p,
            Err(e) => { set_err(format!("FramePool 创建失败: {e:?}")); return; }
        };
        let session = match pool.CreateCaptureSession(&item) {
            Ok(s) => s,
            Err(e) => { set_err(format!("Session 创建失败: {e:?}")); return; }
        };
        if let Err(e) = session.StartCapture() {
            set_err(format!("StartCapture 失败: {e:?}"));
            return;
        }

        // 关闭捕获边框（Win11 录屏时系统默认给被捕获窗口画橙色边框）
        // IsBorderRequired=false 需要先通过 GraphicsCaptureAccess 请求 AllowWithoutBorder 权限
        // 关闭捕获边框（Win11 录屏时系统默认给被捕获窗口画橙色边框）
        // 直接尝试 SetIsBorderRequired(false)；若系统要求权限，会失败但不影响截屏
        if let Err(e) = session.SetIsBorderRequired(false) {
            println!("SetIsBorderRequired(false) 失败（边框仍会显示）: {e:?}");
        }
        // 顺便关掉鼠标指针捕获（游戏画面不需要鼠标）
        if let Err(e) = session.SetIsCursorCaptureEnabled(false) {
            let _ = e;
        }

        // staging 纹理
        let desc = D3D11_TEXTURE2D_DESC {
            Width: size.Width as u32,
            Height: size.Height as u32,
            MipLevels: 1,
            ArraySize: 1,
            Format: DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            Usage: D3D11_USAGE_STAGING,
            BindFlags: 0,
            CPUAccessFlags: D3D11_CPU_ACCESS_READ.0 as u32,
            MiscFlags: 0,
        };
        let mut staging_opt: Option<ID3D11Texture2D> = None;
        let hr = device.CreateTexture2D(&desc, None, Some(&mut staging_opt));
        let staging = match staging_opt {
            Some(t) => t,
            None => { set_err(format!("staging 纹理创建失败: {hr:?}")); return; }
        };

        *last_error.lock() = None;

        let w = size.Width as usize;
        let h = size.Height as usize;
        let mut rgba = Vec::new();
        // 第一帧无需等待整个采样周期，帧池刚创建时短暂重试。
        let mut last = None;
        while !stop.load(Ordering::Acquire) {
            if let Some(at) = last {
                if !wait_for_frame(at, &interval_ms, &stop) { break; }
            }
            let now = Instant::now();
            let frame = match pool.TryGetNextFrame() {
                Ok(f) => f,
                Err(_) => {
                    if last.is_none() {
                        std::thread::park_timeout(Duration::from_millis(33));
                    } else {
                        last = Some(now);
                    }
                    continue;
                }
            };
            last = Some(now);
            let surface = match frame.Surface() {
                Ok(s) => s,
                Err(_) => continue,
            };

            // Surface → DxgiInterfaceAccess → Texture2D
            let access: IDirect3DDxgiInterfaceAccess = match surface.cast() {
                Ok(a) => a,
                Err(_) => continue,
            };
            let texture: ID3D11Texture2D = match access.GetInterface() {
                Ok(t) => t,
                Err(_) => continue,
            };

            context.CopyResource(&staging, &texture);

            let mut mapped = Default::default();
            let hr = context.Map(&staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped));
            if hr.is_err() {
                continue;
            }

            let stride = mapped.RowPitch as usize;
            let raw = slice::from_raw_parts(mapped.pData as *const u8, stride * h);
            // RGBA 直接写入复用的最近帧。PNG 编码耗时较长，在锁外执行。
            if let Output::Rgba { pixels, ready } = &mut *latest.lock() {
                pixels.resize(w * h * 4, 0);
                copy_bgra_to_rgba(raw, stride, w * 4, pixels);
                context.Unmap(&staging, 0);
                *ready = true;
                frame_count.fetch_add(1, Ordering::Relaxed);
                continue;
            }
            rgba.resize(w * h * 4, 0);
            copy_bgra_to_rgba(raw, stride, w * 4, &mut rgba);
            context.Unmap(&staging, 0);

            if let Some(bytes) = encode_png(&rgba, w as u32, h as u32) {
                if let Output::Png(frame) = &mut *latest.lock() {
                    *frame = Some(bytes);
                    frame_count.fetch_add(1, Ordering::Relaxed);
                }
            }
        }
    }
}

fn copy_bgra_to_rgba(raw: &[u8], stride: usize, row_bytes: usize, rgba: &mut [u8]) {
    for (src, dst) in raw.chunks_exact(stride).zip(rgba.chunks_exact_mut(row_bytes)) {
        for (bgra, rgba) in src.chunks_exact(4).zip(dst.chunks_exact_mut(4)) {
            rgba.copy_from_slice(&[bgra[2], bgra[1], bgra[0], 255]);
        }
    }
}

fn encode_png(rgba: &[u8], w: u32, h: u32) -> Option<Vec<u8>> {
    use image::{codecs::png::PngEncoder, ExtendedColorType, ImageEncoder};
    let mut out = Vec::new();
    PngEncoder::new(&mut out)
        .write_image(rgba, w, h, ExtendedColorType::Rgba8)
        .ok()?;
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::{copy_bgra_to_rgba, encode_png, Output};

    #[test]
    fn slow_capture_can_speed_up_and_stop_without_waiting_four_seconds() {
        use super::{wait_for_frame, AtomicBool, AtomicU32, Duration, Instant, Ordering};
        for stopping in [false, true] {
            let interval = AtomicU32::new(4000);
            let stop = AtomicBool::new(false);
            let now = Instant::now();
            std::thread::scope(|scope| {
                let waiter = scope.spawn(|| wait_for_frame(now, &interval, &stop));
                std::thread::sleep(Duration::from_millis(10));
                if stopping { stop.store(true, Ordering::Release); }
                else { interval.store(33, Ordering::Release); }
                waiter.thread().unpark();
                assert_eq!(waiter.join().unwrap(), !stopping);
            });
            if !stopping { assert!(now.elapsed() >= Duration::from_millis(33)); }
            assert!(now.elapsed() < Duration::from_secs(2));
        }
    }

    #[test]
    fn rgba_requires_exact_size_and_is_consumed_once() {
        let mut output = Output::Rgba { pixels: vec![12, 34, 56, 255], ready: true };
        let mut buf = [0; 4];
        assert!(!output.read_rgba(&mut buf[..3]));
        assert!(output.read_rgba(&mut buf));
        assert_eq!(buf, [12, 34, 56, 255]);
        assert!(!output.read_rgba(&mut buf));
        assert!(!Output::Png(Some(buf.to_vec())).read_rgba(&mut buf));
    }

    #[test]
    fn png_preserves_pixels_with_padded_capture_rows() {
        let bgra = [
            3, 2, 1, 0, 6, 5, 4, 9, 99, 99, 99, 99,
            9, 8, 7, 0, 12, 11, 10, 0, 99, 99, 99, 99,
        ];
        let mut rgba = [0; 16];
        copy_bgra_to_rgba(&bgra, 12, 8, &mut rgba);
        let png = encode_png(&rgba, 2, 2).unwrap();
        let decoded = image::load_from_memory(&png).unwrap().into_rgba8();
        assert_eq!(decoded.as_raw(), &rgba);
        assert_eq!(decoded.dimensions(), (2, 2));
        assert_eq!(decoded.as_raw(), &[1, 2, 3, 255, 4, 5, 6, 255, 7, 8, 9, 255, 10, 11, 12, 255]);
    }
}
