//! Windows DXGI Desktop Duplication 采集。
//!
//! * 只在桌面有变化时才产生新帧；
//! * 显卡支持视频处理器时（几乎都支持），画面复制进自己的纹理，留在显卡上（[`GpuFrame`]）：硬件编码器在同一个
//!   设备上缩放、转换颜色、编码（见 `encoder/mf.rs`），需要像素时才读回内存（[`GpuFrame::read_pixels`]）。
//!   不支持时每帧复制到 staging 纹理、读回内存；
//! * `DuplicateOutput1` 可直接交付 BGRA8 或 FP16 桌面纹理。FP16 在显卡上转成下游共用的 SDR BGRA8；
//! * 打开前先切到当前的输入桌面（见 [`crate::host::desktop`]）：UAC 确认框、锁屏出现时桌面复制会中断
//!   （`DXGI_ERROR_ACCESS_LOST`），重新打开时就跟着切过去了；
//! * 旋转了的显示器（竖屏）：桌面复制给出的是没有旋转的画面，复制时转成用户看到的方向（见 [`Rotation`]），
//!   画面的宽高、方向与 [`DisplayInfo`]（桌面坐标）一致，控制端的鼠标坐标才能对上；
//! * 双显卡电脑：DXGI 不管本进程的显卡偏好（[`ignore_gpu_preference`]），每块显示器留在真正接着它的显卡下面，
//!   在那块显卡上建设备复制它。

mod hdr;
mod hybrid;

pub use hybrid::ignore_gpu_preference;

use std::sync::{Arc, LazyLock, Mutex};
use std::time::{Duration, Instant};

use airhand_proto::session::{CursorShape, DisplayInfo};
use anyhow::{Context, Result, anyhow, bail};
use windows::Win32::Foundation::{HMODULE, HWND, POINT, RECT};
use windows::Win32::Graphics::Direct3D::{
    D3D_DRIVER_TYPE_UNKNOWN, D3D_FEATURE_LEVEL, D3D_FEATURE_LEVEL_10_0, D3D_FEATURE_LEVEL_10_1,
    D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_11_1,
};
use windows::Win32::Graphics::Direct3D11::{
    D3D11_BIND_RENDER_TARGET, D3D11_BIND_SHADER_RESOURCE, D3D11_CPU_ACCESS_READ,
    D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_CREATE_DEVICE_FLAG, D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
    D3D11_MAP_READ, D3D11_MAPPED_SUBRESOURCE, D3D11_SDK_VERSION, D3D11_TEXTURE2D_DESC,
    D3D11_USAGE_DEFAULT, D3D11_USAGE_STAGING, D3D11CreateDevice, ID3D11Device, ID3D11DeviceContext,
    ID3D11Multithread, ID3D11Texture2D, ID3D11VideoDevice,
};
use windows::Win32::Graphics::Dxgi::Common::{
    DXGI_FORMAT, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_MODE_ROTATION,
    DXGI_MODE_ROTATION_ROTATE90, DXGI_MODE_ROTATION_ROTATE180, DXGI_MODE_ROTATION_ROTATE270,
    DXGI_SAMPLE_DESC,
};
use windows::Win32::Graphics::Dxgi::{
    CreateDXGIFactory1, DXGI_ERROR_WAIT_TIMEOUT, DXGI_OUTDUPL_FRAME_INFO,
    DXGI_OUTDUPL_POINTER_SHAPE_INFO, DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR,
    DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME, DXGI_OUTPUT_DESC, IDXGIAdapter, IDXGIAdapter1,
    IDXGIDevice, IDXGIFactory1, IDXGIOutput1, IDXGIOutput5, IDXGIOutputDuplication, IDXGIResource,
};
use windows::Win32::Graphics::Gdi::{ClientToScreen, GetMonitorInfoW, MONITORINFO};
use windows::Win32::UI::WindowsAndMessaging::{
    CURSOR_SHOWING, CURSOR_SUPPRESSED, CURSORINFO, GA_ROOT, GWL_EXSTYLE, GetAncestor,
    GetClientRect, GetClipCursor, GetCursorInfo, GetCursorPos, GetForegroundWindow,
    GetSystemMetrics, GetWindowLongW, GetWindowThreadProcessId, IsIconic, IsWindowVisible,
    SM_CXVIRTUALSCREEN, SM_CYVIRTUALSCREEN, WS_EX_LAYERED, WS_EX_TOPMOST, WS_EX_TRANSPARENT,
    WindowFromPoint,
};
use windows::core::Interface;

use super::overlay::{self, CursorBitmap};
use super::{CaptureUpdate, Capturer, CursorVisibility, Frame, FramePool};

// ───────────────────────────── GPU 上的画面 ─────────────────────────────

/// 一次打开桌面复制所用的 D3D11 设备。GPU 上的画面属于它，编码器在同一个设备上处理这些画面。
///
/// 采集线程、各个会话的编码线程（视频处理器、读回）和硬件编码器都用这个设备的立即上下文，所以打开了多线程保护。
pub struct D3dSource {
    /// 见 [`super::next_source`]
    id: u64,
    device: ID3D11Device,
    ctx: ID3D11DeviceContext,
    /// 显卡的 LUID（硬件编码器要在同一块显卡上）
    luid: u64,
    /// 读回用的 staging 纹理
    staging: Mutex<Option<(ID3D11Texture2D, u32, u32)>>,
}

// D3D11 设备本身是线程安全的；立即上下文打开了多线程保护（见 `D3dSource::new`）
unsafe impl Send for D3dSource {}
unsafe impl Sync for D3dSource {}

impl D3dSource {
    /// 设备要带 `D3D11_CREATE_DEVICE_VIDEO_SUPPORT` 创建（视频处理器要用）
    pub(crate) fn new(device: ID3D11Device, ctx: ID3D11DeviceContext) -> Result<Self> {
        unsafe {
            device
                .cast::<ID3D11VideoDevice>()
                .context("the device has no video support")?;
            let mt: ID3D11Multithread = ctx.cast().context("ID3D11Multithread")?;
            let _ = mt.SetMultithreadProtected(true);
            let adapter = device.cast::<IDXGIDevice>()?.GetAdapter()?;
            Ok(Self {
                id: super::next_source(),
                luid: adapter_luid(&adapter)?,
                device,
                ctx,
                staging: Mutex::new(None),
            })
        }
    }

    pub fn device(&self) -> &ID3D11Device {
        &self.device
    }

    pub fn context(&self) -> &ID3D11DeviceContext {
        &self.ctx
    }

    pub fn luid(&self) -> u64 {
        self.luid
    }
}

/// 显卡的 LUID，按 `MFT_ENUM_ADAPTER_LUID` 的方式拼成 64 位（低 32 位是 LowPart）
pub(crate) fn adapter_luid(adapter: &IDXGIAdapter) -> Result<u64> {
    let desc = unsafe { adapter.GetDesc() }.context("IDXGIAdapter::GetDesc")?;
    let l = desc.AdapterLuid;
    Ok(((l.HighPart as u32 as u64) << 32) | l.LowPart as u64)
}

/// GPU 上的一帧画面：没有旋转过的 BGRA 纹理（桌面复制给出的方向），转成用户看到的方向由用的一方做
/// （视频处理器转，或者读回时转，见 [`Rotation`]）。
#[derive(Clone)]
pub struct GpuFrame {
    source: Arc<D3dSource>,
    texture: ID3D11Texture2D,
    width: u32,
    height: u32,
    rotation: Rotation,
}

// 纹理只在打开了多线程保护的设备上使用（见 D3dSource）
unsafe impl Send for GpuFrame {}
unsafe impl Sync for GpuFrame {}

impl GpuFrame {
    /// 在 `source` 的设备上新建一个 `w`×`h` 的纹理（还没有画面）
    pub(crate) fn new(source: Arc<D3dSource>, w: u32, h: u32, rotation: Rotation) -> Result<Self> {
        let desc = D3D11_TEXTURE2D_DESC {
            Width: w,
            Height: h,
            MipLevels: 1,
            ArraySize: 1,
            Format: DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc: DXGI_SAMPLE_DESC {
                Count: 1,
                Quality: 0,
            },
            Usage: D3D11_USAGE_DEFAULT,
            // 和桌面复制给出的纹理一样；视频处理器的输入视图要求其一
            BindFlags: (D3D11_BIND_RENDER_TARGET.0 | D3D11_BIND_SHADER_RESOURCE.0) as u32,
            CPUAccessFlags: 0,
            MiscFlags: 0,
        };
        let mut tex = None;
        unsafe { source.device.CreateTexture2D(&desc, None, Some(&mut tex)) }
            .context("CreateTexture2D")?;
        Ok(Self {
            texture: tex.ok_or_else(|| anyhow!("the texture is null"))?,
            source,
            width: w,
            height: h,
            rotation,
        })
    }

    /// 采集的编号（见 [`super::next_source`]）
    pub fn source(&self) -> u64 {
        self.source.id
    }

    pub fn d3d(&self) -> &Arc<D3dSource> {
        &self.source
    }

    pub fn texture(&self) -> &ID3D11Texture2D {
        &self.texture
    }

    /// 纹理的尺寸（没有旋转的）
    pub fn texture_size(&self) -> (u32, u32) {
        (self.width, self.height)
    }

    /// 要顺时针转多少度才是用户看到的方向（0、90、180、270）
    pub fn rotation_degrees(&self) -> u32 {
        match self.rotation {
            Rotation::None => 0,
            Rotation::R90 => 90,
            Rotation::R180 => 180,
            Rotation::R270 => 270,
        }
    }

    /// 这个纹理能不能装 `source` 下一帧 `w`×`h` 的画面
    fn reusable(&self, source: &D3dSource, w: u32, h: u32) -> bool {
        self.source.id == source.id && (self.width, self.height) == (w, h)
    }

    /// 读回内存：转成用户看到的方向、紧密排列的 BGRA（`out` 的大小是转过之后的宽 × 高 × 4）
    pub(super) fn read_pixels(&self, out: &mut [u8]) -> Result<()> {
        let src = &*self.source;
        let (w, h) = (self.width, self.height);
        let mut staging = src.staging.lock().unwrap();
        let tex = match &*staging {
            Some((t, sw, sh)) if (*sw, *sh) == (w, h) => t.clone(),
            _ => {
                let t = staging_texture(&src.device, w, h)?;
                *staging = Some((t.clone(), w, h));
                t
            }
        };
        unsafe {
            src.ctx.CopyResource(&tex, &self.texture);
            let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
            src.ctx
                .Map(&tex, 0, D3D11_MAP_READ, 0, Some(&mut mapped))
                .context("Map")?;
            copy_mapped(&mapped, w, h, self.rotation, out);
            src.ctx.Unmap(&tex, 0);
        }
        Ok(())
    }
}

fn staging_texture(device: &ID3D11Device, w: u32, h: u32) -> Result<ID3D11Texture2D> {
    let desc = D3D11_TEXTURE2D_DESC {
        Width: w,
        Height: h,
        MipLevels: 1,
        ArraySize: 1,
        Format: DXGI_FORMAT_B8G8R8A8_UNORM,
        SampleDesc: DXGI_SAMPLE_DESC {
            Count: 1,
            Quality: 0,
        },
        Usage: D3D11_USAGE_STAGING,
        BindFlags: 0,
        CPUAccessFlags: D3D11_CPU_ACCESS_READ.0 as u32,
        MiscFlags: 0,
    };
    let mut tex = None;
    unsafe { device.CreateTexture2D(&desc, None, Some(&mut tex)) }.context("CreateTexture2D")?;
    tex.ok_or_else(|| anyhow!("staging texture is null"))
}

/// 把映射出来的 `w`×`h` 原始画面转成用户看到的方向，紧密排列地写进 `dst`
///
/// # Safety
/// `mapped` 是一个 `w`×`h` 的 BGRA 纹理映射出来的、还没有 Unmap
unsafe fn copy_mapped(
    mapped: &D3D11_MAPPED_SUBRESOURCE,
    w: u32,
    h: u32,
    rotation: Rotation,
    dst: &mut [u8],
) {
    let row = w as usize * 4;
    let pitch = mapped.RowPitch as usize;
    let src = mapped.pData as *const u8;
    assert!(dst.len() >= row * h as usize);
    unsafe {
        if rotation != Rotation::None {
            let len = pitch * (h as usize - 1) + row;
            let src = std::slice::from_raw_parts(src, len);
            copy_rotated(src, w as usize, h as usize, pitch, rotation, dst);
        } else if pitch == row {
            std::ptr::copy_nonoverlapping(src, dst.as_mut_ptr(), row * h as usize);
        } else {
            for y in 0..h as usize {
                std::ptr::copy_nonoverlapping(
                    src.add(y * pitch),
                    dst.as_mut_ptr().add(y * row),
                    row,
                );
            }
        }
    }
}

/// 在 `adapter` 上创建 D3D11 设备：先要视频支持（视频处理器、画面留在显卡上），不行再不要
pub(crate) fn create_device(
    adapter: &IDXGIAdapter1,
) -> Result<(ID3D11Device, ID3D11DeviceContext, bool)> {
    let levels: [D3D_FEATURE_LEVEL; 4] = [
        D3D_FEATURE_LEVEL_11_1,
        D3D_FEATURE_LEVEL_11_0,
        D3D_FEATURE_LEVEL_10_1,
        D3D_FEATURE_LEVEL_10_0,
    ];
    let create = |flags: D3D11_CREATE_DEVICE_FLAG| unsafe {
        let mut device: Option<ID3D11Device> = None;
        let mut ctx: Option<ID3D11DeviceContext> = None;
        D3D11CreateDevice(
            adapter,
            D3D_DRIVER_TYPE_UNKNOWN,
            HMODULE::default(),
            flags,
            Some(&levels),
            D3D11_SDK_VERSION,
            Some(&mut device),
            None,
            Some(&mut ctx),
        )
        .context("D3D11CreateDevice")?;
        let device = device.ok_or_else(|| anyhow!("D3D11 device is null"))?;
        let ctx = ctx.ok_or_else(|| anyhow!("D3D11 context is null"))?;
        anyhow::Ok((device, ctx))
    };
    match create(D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT) {
        Ok((d, c)) => Ok((d, c, true)),
        Err(e) => {
            tracing::debug!("no D3D11 video support: {e:#}");
            let (d, c) = create(D3D11_CREATE_DEVICE_BGRA_SUPPORT)?;
            Ok((d, c, false))
        }
    }
}

// ───────────────────────────── 桌面复制 ─────────────────────────────

struct Output {
    adapter: IDXGIAdapter1,
    output: IDXGIOutput1,
    desc: DXGI_OUTPUT_DESC,
}

fn outputs() -> Result<Vec<Output>> {
    // 被控端一启动就已经换掉了（见调用处），这里是保险：DXGI 按显卡偏好搬过的显示器复制不了
    ignore_gpu_preference();
    let mut list = Vec::new();
    unsafe {
        let factory: IDXGIFactory1 = CreateDXGIFactory1().context("CreateDXGIFactory1")?;
        let mut ai = 0;
        while let Ok(adapter) = factory.EnumAdapters1(ai) {
            ai += 1;
            let mut oi = 0;
            while let Ok(output) = adapter.EnumOutputs(oi) {
                oi += 1;
                let Ok(desc) = output.GetDesc() else { continue };
                if !desc.AttachedToDesktop.as_bool() {
                    continue;
                }
                let Ok(output) = output.cast::<IDXGIOutput1>() else {
                    continue;
                };
                list.push(Output {
                    adapter: adapter.clone(),
                    output,
                    desc,
                });
            }
        }
    }
    // 主显示器排第一，其余按桌面坐标从左到右
    list.sort_by_key(|o| {
        let r = o.desc.DesktopCoordinates;
        (!is_primary(&o.desc), r.left, r.top)
    });
    Ok(list)
}

fn is_primary(desc: &DXGI_OUTPUT_DESC) -> bool {
    let mut mi = MONITORINFO {
        cbSize: std::mem::size_of::<MONITORINFO>() as u32,
        ..Default::default()
    };
    unsafe {
        if GetMonitorInfoW(desc.Monitor, &mut mi).as_bool() {
            return mi.dwFlags & 1 != 0; // MONITORINFOF_PRIMARY
        }
    }
    let r = desc.DesktopCoordinates;
    r.left == 0 && r.top == 0
}

pub fn displays() -> Result<Vec<DisplayInfo>> {
    Ok(outputs()?
        .iter()
        .enumerate()
        .map(|(i, o)| {
            let r = o.desc.DesktopCoordinates;
            let raw = String::from_utf16_lossy(&o.desc.DeviceName);
            let name = raw
                .trim_end_matches('\0')
                .trim_start_matches(r"\\.\")
                .to_string();
            DisplayInfo {
                index: i as u8,
                name,
                x: r.left,
                y: r.top,
                width: (r.right - r.left) as u32,
                height: (r.bottom - r.top) as u32,
                primary: is_primary(&o.desc),
                ..Default::default()
            }
        })
        .collect())
}

const DESKTOP_FORMATS: [DXGI_FORMAT; 2] =
    [DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_FORMAT_R16G16B16A16_FLOAT];

pub struct DxgiCapturer {
    device: ID3D11Device,
    ctx: ID3D11DeviceContext,
    dup: IDXGIOutputDuplication,
    pixels: hdr::DesktopPixels,
    /// 画面留在显卡上（显卡支持视频处理器时）；`None` 时每帧读回内存
    gpu: Option<Arc<D3dSource>>,
    staging: Option<(ID3D11Texture2D, u32, u32)>,
    first_frame_by: Option<Instant>,
    last_present: i64,
    shape_buf: Vec<u8>,
    /// 桌面复制上一次报告的硬件光标是否可见。系统光标的实际状态见 [`cursor_visibility`]。
    hw_cursor: bool,
    /// 这块显示器在桌面上的范围（物理像素）
    desktop: RECT,
    /// 显示器的旋转方向（旋转方向变了桌面复制会中断，重新打开时更新）
    rotation: Rotation,
    /// 硬件光标：带光标的画面把它画上去（见 `super` 的"带光标的画面"）
    pointer: Pointer,
    /// 最新的原始画面：只有光标动了的时候，带光标的画面画在它上面
    last: Option<Arc<Frame>>,
    /// 上一帧带光标的画面是按现在的画面和光标画的（不要带光标的画面时不再跟着更新）
    drawn_fresh: bool,
    cursor_retry_at: Option<Instant>,
    /// 把光标那一块读回来用的 staging 纹理
    pointer_staging: PointerStaging,
}

/// 纯 GPU 着色器异步光标合成器（按形状哈希缓存光标纹理，在独立延迟上下文上局部视口绘制，彻底消除 `D3D11_MAP_READ` 回读停顿）
#[derive(Default)]
struct PointerStaging(Option<GpuCursorPainter>);

struct CachedCursorSrv {
    hash: u64,
    width: u32,
    height: u32,
    mode: i32,
    srv: windows::Win32::Graphics::Direct3D11::ID3D11ShaderResourceView,
}

struct GpuCursorPainter {
    source_id: u64,
    commands: ID3D11DeviceContext,
    vertex: windows::Win32::Graphics::Direct3D11::ID3D11VertexShader,
    pixel: windows::Win32::Graphics::Direct3D11::ID3D11PixelShader,
    params: windows::Win32::Graphics::Direct3D11::ID3D11Buffer,
    cursor: Option<CachedCursorSrv>,
}

const CURSOR_HLSL: &[u8] = br#"
cbuffer Params : register(b0) {
    int2 cursor_pos;
    int2 cursor_size;
    int2 tex_size;
    int rot;
    int mode;
};
Texture2D<float4> desktop_tex : register(t0);
Texture2D<uint4> cursor_tex : register(t1);

float4 vertex(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
}

float4 pixel(float4 sv_pos : SV_Position) : SV_Target {
    int tx = int(sv_pos.x);
    int ty = int(sv_pos.y);
    int ux, uy;
    if (rot == 1) {
        ux = tex_size.y - 1 - ty;
        uy = tx;
    } else if (rot == 2) {
        ux = tex_size.x - 1 - tx;
        uy = tex_size.y - 1 - ty;
    } else if (rot == 3) {
        ux = ty;
        uy = tex_size.x - 1 - tx;
    } else {
        ux = tx;
        uy = ty;
    }
    int cx = ux - cursor_pos.x;
    int cy = uy - cursor_pos.y;
    float4 base_px = desktop_tex.Load(int3(tx, ty, 0));
    if (cx < 0 || cy < 0 || cx >= cursor_size.x || cy >= cursor_size.y) {
        return base_px;
    }
    uint3 bg = uint3(base_px.rgb * 255.0 + 0.5);
    uint4 c = cursor_tex.Load(int3(cx, cy, 0));
    uint3 out_rgb = bg;
    if (mode == 0) {
        if (c.a == 0u) return base_px;
        if (c.a == 255u) out_rgb = c.rgb;
        else out_rgb = (c.rgb * c.a + bg * (255u - c.a) + 127u) / 255u;
    } else if (mode == 1) {
        if (c.a == 0u) out_rgb = c.rgb;
        else out_rgb = bg ^ c.rgb;
    } else {
        out_rgb = (bg & c.rrr) ^ c.ggg;
    }
    return float4(float3(out_rgb) / 255.0, base_px.a);
}
"#;

impl GpuCursorPainter {
    fn compile(entry: windows::core::PCSTR, profile: windows::core::PCSTR) -> Result<Vec<u8>> {
        use windows::Win32::Graphics::Direct3D::Fxc::{D3DCOMPILE_OPTIMIZATION_LEVEL3, D3DCompile};
        let mut code = None;
        unsafe {
            D3DCompile(
                CURSOR_HLSL.as_ptr().cast(),
                CURSOR_HLSL.len(),
                windows::core::s!("cursor.hlsl"),
                None,
                None,
                entry,
                profile,
                D3DCOMPILE_OPTIMIZATION_LEVEL3,
                0,
                &mut code,
                None,
            )
            .context("compile GPU cursor shader")?;
            let code = code.context("empty cursor shader bytecode")?;
            Ok(
                std::slice::from_raw_parts(code.GetBufferPointer().cast(), code.GetBufferSize())
                    .to_vec(),
            )
        }
    }

    fn new(source_id: u64, device: &ID3D11Device) -> Result<Self> {
        use windows::Win32::Graphics::Direct3D11::{
            D3D11_BIND_CONSTANT_BUFFER, D3D11_BUFFER_DESC, D3D11_CPU_ACCESS_WRITE,
            D3D11_USAGE_DYNAMIC,
        };
        let (mut commands, mut vertex, mut pixel, mut params) = (None, None, None, None);
        let cb_desc = D3D11_BUFFER_DESC {
            ByteWidth: 32,
            Usage: D3D11_USAGE_DYNAMIC,
            BindFlags: D3D11_BIND_CONSTANT_BUFFER.0 as u32,
            CPUAccessFlags: D3D11_CPU_ACCESS_WRITE.0 as u32,
            ..Default::default()
        };
        unsafe {
            device
                .CreateDeferredContext(0, Some(&mut commands))
                .context("cursor deferred context")?;
            device
                .CreateVertexShader(
                    &Self::compile(windows::core::s!("vertex"), windows::core::s!("vs_4_0"))?,
                    None,
                    Some(&mut vertex),
                )
                .context("cursor vertex shader")?;
            device
                .CreatePixelShader(
                    &Self::compile(windows::core::s!("pixel"), windows::core::s!("ps_4_0"))?,
                    None,
                    Some(&mut pixel),
                )
                .context("cursor pixel shader")?;
            device
                .CreateBuffer(&cb_desc, None, Some(&mut params))
                .context("cursor constant buffer")?;
        }
        Ok(Self {
            source_id,
            commands: commands.context("null cursor deferred context")?,
            vertex: vertex.context("null cursor vertex shader")?,
            pixel: pixel.context("null cursor pixel shader")?,
            params: params.context("null cursor constant buffer")?,
            cursor: None,
        })
    }

    fn ensure_cursor(
        &mut self,
        device: &ID3D11Device,
        bitmap: &CursorBitmap,
    ) -> Result<(
        windows::Win32::Graphics::Direct3D11::ID3D11ShaderResourceView,
        u32,
        u32,
        i32,
    )> {
        use std::hash::{Hash, Hasher};
        use windows::Win32::Graphics::Direct3D11::D3D11_SUBRESOURCE_DATA;
        use windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT_R8G8B8A8_UINT;

        let mut hasher = std::collections::hash_map::DefaultHasher::new();
        let (w, h, mode) = match bitmap {
            CursorBitmap::Rgba {
                width,
                height,
                rgba,
            } => {
                0u8.hash(&mut hasher);
                width.hash(&mut hasher);
                height.hash(&mut hasher);
                rgba.hash(&mut hasher);
                (*width, *height, 0i32)
            }
            CursorBitmap::MaskedColor {
                width,
                height,
                bgrm,
            } => {
                1u8.hash(&mut hasher);
                width.hash(&mut hasher);
                height.hash(&mut hasher);
                bgrm.hash(&mut hasher);
                (*width, *height, 1i32)
            }
            CursorBitmap::Monochrome {
                width,
                height,
                pitch,
                bits,
            } => {
                2u8.hash(&mut hasher);
                width.hash(&mut hasher);
                height.hash(&mut hasher);
                pitch.hash(&mut hasher);
                bits.hash(&mut hasher);
                (*width, *height, 2i32)
            }
        };
        let hash = hasher.finish();
        if let Some(cached) = &self.cursor
            && cached.hash == hash
            && cached.width == w
            && cached.height == h
            && cached.mode == mode
        {
            return Ok((cached.srv.clone(), w, h, mode));
        }

        let mut converted = Vec::new();
        let sys_mem_ptr = match bitmap {
            CursorBitmap::Rgba { rgba, .. } => rgba.as_ptr(),
            CursorBitmap::MaskedColor { bgrm, .. } => {
                let total = (w as usize) * (h as usize) * 4;
                converted.resize(total, 0u8);
                for (s, d) in bgrm[..total]
                    .chunks_exact(4)
                    .zip(converted.chunks_exact_mut(4))
                {
                    d[0] = s[2];
                    d[1] = s[1];
                    d[2] = s[0];
                    d[3] = s[3];
                }
                converted.as_ptr()
            }
            CursorBitmap::Monochrome {
                height,
                pitch,
                bits,
                ..
            } => {
                converted.resize((w as usize) * (h as usize) * 4, 0u8);
                for cy in 0..h as usize {
                    for cx in 0..w as usize {
                        let bit = |row: usize| {
                            (bits[row * (*pitch as usize) + cx / 8] >> (7 - cx % 8)) & 1
                        };
                        let and_v = if bit(cy) == 1 { 0xFF } else { 0 };
                        let xor_v = if bit(cy + *height as usize) == 1 {
                            0xFF
                        } else {
                            0
                        };
                        let idx = (cy * (w as usize) + cx) * 4;
                        converted[idx] = and_v;
                        converted[idx + 1] = xor_v;
                    }
                }
                converted.as_ptr()
            }
        };

        let desc = D3D11_TEXTURE2D_DESC {
            Width: w,
            Height: h,
            MipLevels: 1,
            ArraySize: 1,
            Format: DXGI_FORMAT_R8G8B8A8_UINT,
            SampleDesc: DXGI_SAMPLE_DESC {
                Count: 1,
                Quality: 0,
            },
            Usage: D3D11_USAGE_DEFAULT,
            BindFlags: D3D11_BIND_SHADER_RESOURCE.0 as u32,
            ..Default::default()
        };
        let init = D3D11_SUBRESOURCE_DATA {
            pSysMem: sys_mem_ptr.cast(),
            SysMemPitch: w * 4,
            SysMemSlicePitch: 0,
        };
        let (mut tex, mut srv) = (None, None);
        unsafe {
            device
                .CreateTexture2D(&desc, Some(&init), Some(&mut tex))
                .context("create GPU cursor texture")?;
            let tex = tex.context("null GPU cursor texture")?;
            device
                .CreateShaderResourceView(&tex, None, Some(&mut srv))
                .context("create GPU cursor SRV")?;
        }
        let srv = srv.context("null GPU cursor SRV")?;
        self.cursor = Some(CachedCursorSrv {
            hash,
            width: w,
            height: h,
            mode,
            srv: srv.clone(),
        });
        Ok((srv, w, h, mode))
    }
}

impl PointerStaging {
    fn painter<'a>(&'a mut self, source: &D3dSource) -> Result<&'a mut GpuCursorPainter> {
        let needs_init = self.0.as_ref().is_none_or(|p| p.source_id != source.id);
        if needs_init {
            self.0 = Some(GpuCursorPainter::new(source.id, &source.device)?);
        }
        Ok(self.0.as_mut().expect("initialized"))
    }
}

/// 桌面复制报的硬件光标。按微软的文档，位置就是形状左上角的位置（画的时候不用热点），
/// 是用户看到的方向、这块显示器的画面坐标。光标在别的显示器上、隐藏了、改用了软件光标（已经在画面里了）
/// 时都是不可见
#[derive(Default)]
struct Pointer {
    visible: bool,
    pos: (i32, i32),
    bitmap: Option<Arc<CursorBitmap>>,
}

// D3D11 设备只在采集线程内使用
unsafe impl Send for DxgiCapturer {}

impl DxgiCapturer {
    pub fn open(index: u8) -> Result<Self> {
        // 没有权限打开安全桌面时（不是以 SYSTEM 运行）留在原来的桌面上，DuplicateOutput 会报 E_ACCESSDENIED
        crate::host::desktop::follow();
        let outs = outputs()?;
        let o = outs
            .get(index as usize)
            .ok_or_else(|| anyhow!("display {index} doesn't exist"))?;
        let (device, ctx, video) = create_device(&o.adapter)?;
        let gpu = if video {
            match D3dSource::new(device.clone(), ctx.clone()) {
                Ok(s) => Some(Arc::new(s)),
                Err(e) => {
                    tracing::info!("frames will be read back from the GPU: {e:#}");
                    None
                }
            }
        } else {
            tracing::info!("no D3D11 video support, frames will be read back from the GPU");
            None
        };
        unsafe {
            let dup = match o.output.cast::<IDXGIOutput5>() {
                Ok(o5) => match o5.DuplicateOutput1(&device, 0, &DESKTOP_FORMATS) {
                    Ok(d) => d,
                    Err(e) => {
                        tracing::debug!(
                            "DuplicateOutput1 failed ({}), trying DuplicateOutput",
                            e.code()
                        );
                        o.output
                            .DuplicateOutput(&device)
                            .context("DuplicateOutput")?
                    }
                },
                Err(_) => o
                    .output
                    .DuplicateOutput(&device)
                    .context("DuplicateOutput")?,
            };
            let desc = dup.GetDesc();
            if !DESKTOP_FORMATS.contains(&desc.ModeDesc.Format) {
                let format = desc.ModeDesc.Format;
                bail!("unsupported desktop pixel format: {format:?}");
            }
            let rotation = Rotation::from_dxgi(desc.Rotation);
            if rotation != Rotation::None {
                tracing::info!(index, ?rotation, "the display is rotated");
            }
            Ok(Self {
                device,
                ctx,
                dup,
                pixels: hdr::DesktopPixels::new(o.desc.DeviceName),
                gpu,
                staging: None,
                first_frame_by: Some(Instant::now() + FIRST_FRAME_TIMEOUT),
                last_present: 0,
                shape_buf: Vec::new(),
                hw_cursor: true,
                desktop: o.desc.DesktopCoordinates,
                rotation,
                pointer: Pointer::default(),
                last: None,
                drawn_fresh: false,
                cursor_retry_at: None,
                pointer_staging: PointerStaging::default(),
            })
        }
    }

    fn staging(&mut self, w: u32, h: u32) -> Result<ID3D11Texture2D> {
        if let Some((t, sw, sh)) = &self.staging
            && *sw == w
            && *sh == h
        {
            return Ok(t.clone());
        }
        let tex = staging_texture(&self.device, w, h)?;
        self.staging = Some((tex.clone(), w, h));
        Ok(tex)
    }

    /// 把桌面复制给出的纹理复制一份：显卡上的复制进帧缓冲池里的纹理，否则复制进 staging 纹理（之后读回）
    fn copy(&mut self, tex: &ID3D11Texture2D, pool: &mut FramePool) -> Result<Copied> {
        let mut desc = D3D11_TEXTURE2D_DESC::default();
        unsafe { tex.GetDesc(&mut desc) };
        let (w, h) = (desc.Width, desc.Height);
        let Some(source) = &self.gpu else {
            let staging = self.staging(w, h)?;
            self.pixels
                .copy(&self.device, &self.ctx, tex, &desc, &staging, true)?;
            return Ok(Copied::Staging(staging, w, h));
        };
        let (fw, fh) = self.rotation.rotated_size(w, h);
        let mut frame = pool.checkout_with(fw, fh, |g| g.reusable(source, w, h));
        let f = Arc::get_mut(&mut frame).expect("unique frame");
        if f.gpu.is_none() {
            f.gpu = Some(GpuFrame::new(source.clone(), w, h, self.rotation)?);
        }
        let g = f.gpu.as_mut().expect("just set");
        g.rotation = self.rotation;
        self.pixels
            .copy(&self.device, &self.ctx, tex, &desc, &g.texture, false)?;
        // 马上交给显卡去复制，不等用的一方提交
        unsafe { self.ctx.Flush() };
        Ok(Copied::Gpu(frame))
    }
}

/// 这一帧复制到哪里了
enum Copied {
    Gpu(Arc<Frame>),
    Staging(ID3D11Texture2D, u32, u32),
}

const FIRST_FRAME_TIMEOUT: Duration = Duration::from_secs(2);
const WAKE_REFRESH_WAIT: Duration = Duration::from_millis(650);
const RECENT_WAKE: Duration = Duration::from_secs(5);

/// 唤醒时 DXGI 可能只返回一张旧桌面，随后一直超时或只返回鼠标更新。
/// 探测属于一次共享采集，重开 DuplicateOutput 时保留重试次数。
#[derive(Default)]
pub(super) struct WakeCheck {
    wake: Option<Instant>,
    deadline: Option<Instant>,
    has_texture: bool,
    retried: bool,
}

impl WakeCheck {
    pub(super) fn should_reopen(
        &mut self,
        wake: Option<Instant>,
        now: Instant,
        update: &CaptureUpdate,
    ) -> bool {
        if update.first_texture {
            self.has_texture = true;
        }
        if self.wake != wake {
            self.wake = wake;
            self.retried = false;
            // 新会话与唤醒通知可能先后到达。已经稳定亮屏时正常静止不需要探测。
            self.deadline = wake
                .filter(|&at| now.saturating_duration_since(at) <= RECENT_WAKE)
                .map(|_| now + WAKE_REFRESH_WAIT);
        }
        let Some(due) = self.deadline else {
            return false;
        };
        if update.first_texture {
            // 第一张纹理可能在显示器启动后较晚才到，给这次采集完整的刷新时间。
            let wait = if self.retried {
                FIRST_FRAME_TIMEOUT
            } else {
                WAKE_REFRESH_WAIT
            };
            self.deadline = Some(now + wait);
            return false;
        }
        if update.frame.is_some() {
            self.deadline = None;
            return false;
        }
        if !self.has_texture || now < due {
            return false;
        }
        self.has_texture = false;
        self.deadline = (!self.retried).then_some(now + FIRST_FRAME_TIMEOUT);
        self.retried = true;
        true
    }
}

fn check_first_frame_timeout(deadline: Option<Instant>, now: Instant) -> Result<()> {
    if deadline.is_some_and(|deadline| now >= deadline) {
        bail!("desktop duplication timed out before the first frame");
    }
    Ok(())
}

impl Capturer for DxgiCapturer {
    fn next(
        &mut self,
        timeout: Duration,
        pool: &mut FramePool,
        draw: bool,
    ) -> Result<CaptureUpdate> {
        if !draw {
            self.drawn_fresh = false;
            self.cursor_retry_at = None;
        } else if !self.drawn_fresh
            && let Some(base) = self.last.clone()
        {
            // 刚开始要带光标的画面：用最新的画面马上给一帧，不等画面变化
            let drawn = self.draw_pointer(&base, Instant::now(), pool);
            self.drawn_fresh = true;
            return Ok(CaptureUpdate {
                drawn: Some(drawn),
                ..Default::default()
            });
        }
        let mut info = DXGI_OUTDUPL_FRAME_INFO::default();
        let mut res: Option<IDXGIResource> = None;
        if let Err(e) = unsafe {
            self.dup
                .AcquireNextFrame(timeout.as_millis() as u32, &mut info, &mut res)
        } {
            if e.code() == DXGI_ERROR_WAIT_TIMEOUT {
                // An idle desktop can legitimately stop producing updates after
                // the first frame. Before that, reopen the capture on timeout.
                check_first_frame_timeout(self.first_frame_by, Instant::now())?;
                let mut update = CaptureUpdate::default();
                self.update_cursor_visibility(&mut update);
                if draw
                    && self.cursor_retry_at.is_some_and(|at| Instant::now() >= at)
                    && let Some(base) = self.last.clone()
                {
                    let drawn = self.draw_pointer(&base, Instant::now(), pool);
                    if self.cursor_retry_at.is_none() {
                        update.drawn = Some(drawn);
                    }
                }
                return Ok(update);
            }
            return Err(anyhow!("AcquireNextFrame: {e}"));
        }
        let mut update = CaptureUpdate::default();

        // 光标：位置由控制端本地光标负责，这里只同步可见性与形状。
        // 硬件光标不可见时可能是改成了画进画面里的软件光标（见 cursor_visibility）。
        // 带光标的画面要不要重画：光标动了、出现 / 隐藏了、换了形状
        let mut pointer_changed = false;
        if info.LastMouseUpdateTime != 0 {
            self.hw_cursor = info.PointerPosition.Visible.as_bool();
            let pos = (
                info.PointerPosition.Position.x,
                info.PointerPosition.Position.y,
            );
            pointer_changed = self.hw_cursor != self.pointer.visible
                || (self.hw_cursor && pos != self.pointer.pos);
            self.pointer.visible = self.hw_cursor;
            self.pointer.pos = pos;
        }
        self.update_cursor_visibility(&mut update);
        if info.PointerShapeBufferSize > 0 {
            update.cursor_shape = self.pointer_shape(info.PointerShapeBufferSize);
            pointer_changed = true;
        }

        // 第一个鼠标更新也能带回一张可用纹理，之后只复制真正变化的桌面。
        let desktop_changed =
            info.LastPresentTime != 0 && info.LastPresentTime != self.last_present;
        let copied = if !desktop_changed && self.first_frame_by.is_none() {
            Ok(None)
        } else {
            res.take()
                .ok_or_else(|| anyhow!("desktop resource is null"))
                .and_then(|r| Ok(r.cast::<ID3D11Texture2D>()?))
                .and_then(|tex| self.copy(&tex, pool))
                .map(Some)
        };
        drop(res);
        // 尽早释放，让 DWM 继续合成
        let _ = unsafe { self.dup.ReleaseFrame() };
        let Some(copied) = copied? else {
            // 画面没变：光标动了的话，把它画在最新的画面上
            if draw
                && (pointer_changed || !self.drawn_fresh)
                && let Some(base) = self.last.clone()
            {
                update.drawn = Some(self.draw_pointer(&base, Instant::now(), pool));
                self.drawn_fresh = true;
            }
            return Ok(update);
        };
        let mut frame = match copied {
            Copied::Gpu(frame) => frame,
            Copied::Staging(staging, w, h) => {
                let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
                unsafe {
                    self.ctx
                        .Map(&staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped))
                }
                .context("Map")?;
                let (fw, fh) = self.rotation.rotated_size(w, h);
                let mut frame = pool.checkout(fw, fh);
                let f = Arc::get_mut(&mut frame).expect("unique frame");
                unsafe {
                    copy_mapped(&mapped, w, h, self.rotation, f.pixels_mut());
                    self.ctx.Unmap(&staging, 0);
                }
                frame
            }
        };
        // 采集时间用画面真正呈现的时刻（LastPresentTime），比"复制完成的时刻"更准，
        // 声音包也用同一个时钟（QPC），音画同步就靠这两个时间戳对齐
        if let Some(t) = crate::host::clock::from_qpc(info.LastPresentTime) {
            Arc::get_mut(&mut frame).expect("unique frame").captured = t;
        }
        pool.keep(&frame);
        self.last_present = info.LastPresentTime;
        update.first_texture = self.last.is_none();
        self.last = Some(frame.clone());
        self.first_frame_by = None;
        if draw {
            update.drawn = Some(self.draw_pointer(&frame, frame.captured, pool));
            self.drawn_fresh = true;
        }
        update.frame = Some(frame);
        Ok(update)
    }
}

impl DxgiCapturer {
    /// 带光标的画面：把硬件光标画在 `base` 上（另外一帧，`base` 不动：只有光标动了的时候还要画在它上面，
    /// 不要光标的会话也在用它）。光标不可见、不在画面里时就是 `base` 本身。`captured`：这一帧的采集时间
    fn draw_pointer(
        &mut self,
        base: &Arc<Frame>,
        captured: Instant,
        pool: &mut FramePool,
    ) -> Arc<Frame> {
        let pointer = &self.pointer;
        let staging = &mut self.pointer_staging;
        cursor_frame_or_base(base, &mut self.cursor_retry_at, Instant::now(), || {
            Self::composite_pointer(pointer, staging, base, captured, pool)
        })
    }

    fn composite_pointer(
        p: &Pointer,
        staging: &mut PointerStaging,
        base: &Arc<Frame>,
        captured: Instant,
        pool: &mut FramePool,
    ) -> Result<Arc<Frame>> {
        let (w, h) = (base.width, base.height);
        let Some(bitmap) = p.bitmap.clone().filter(|b| p.visible && b.valid()) else {
            return Ok(base.clone());
        };
        let Some(rect) = overlay::bounds(&bitmap, p.pos, (w, h)) else {
            return Ok(base.clone());
        };
        let pos = p.pos;
        let mut frame = match &base.gpu {
            Some(g) => draw_on_gpu(staging, g, &bitmap, pos, rect, pool)?,
            None => {
                let mut frame = pool.checkout(w, h);
                let f = Arc::get_mut(&mut frame).expect("unique frame");
                let dst = f.pixels_mut();
                dst.copy_from_slice(base.pixels()?);
                overlay::draw(&bitmap, pos, (w, h), dst, |x, y| {
                    Some((y as usize * w as usize + x as usize) * 4)
                });
                frame
            }
        };
        Arc::get_mut(&mut frame).expect("unique frame").captured = captured;
        pool.keep(&frame);
        Ok(frame)
    }
}

// A failed optional cursor operation must not tear down desktop duplication or
// withhold a successfully captured frame from either kind of subscriber.
fn cursor_frame_or_base(
    base: &Arc<Frame>,
    retry_at: &mut Option<Instant>,
    now: Instant,
    composite: impl FnOnce() -> Result<Arc<Frame>>,
) -> Arc<Frame> {
    if retry_at.is_some_and(|at| now < at) {
        return base.clone();
    }
    match composite() {
        Ok(frame) => {
            *retry_at = None;
            frame
        }
        Err(error) => {
            if retry_at.is_none() {
                tracing::warn!(%error, "cursor composition failed; continuing with the captured desktop");
            }
            *retry_at = Some(now + Duration::from_millis(250));
            base.clone()
        }
    }
}

/// 显卡上的画面画上光标：在显卡内部纯异步复制纹理并用局部视口像素着色器合成光标（支持 RGBA Alpha、带掩码反色及黑白 XOR），
/// 彻底消除 `D3D11_MAP_READ` 同步 PCIe 回读停顿。
fn draw_on_gpu(
    staging: &mut PointerStaging,
    src: &GpuFrame,
    bitmap: &CursorBitmap,
    pos: (i32, i32),
    (x0, y0, x1, y1): (u32, u32, u32, u32),
    pool: &mut FramePool,
) -> Result<Arc<Frame>> {
    use windows::Win32::Graphics::Direct3D::D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST;
    use windows::Win32::Graphics::Direct3D11::{D3D11_MAP_WRITE_DISCARD, D3D11_VIEWPORT};

    let source = src.source.clone();
    let (tw, th) = src.texture_size();
    let rot = src.rotation;
    let size = rot.rotated_size(tw, th);
    let mut frame = pool.checkout_with(size.0, size.1, |g| g.reusable(&source, tw, th));
    let f = Arc::get_mut(&mut frame).expect("unique frame");
    if f.gpu.is_none() {
        f.gpu = Some(GpuFrame::new(source.clone(), tw, th, rot)?);
    }
    let dst = f.gpu.as_mut().expect("just set");
    dst.rotation = rot;
    // 光标那一块在未旋转纹理上的局部视口范围：两个角换算过去
    let (ax, ay) = rot.texel((x0, y0), size);
    let (bx, by) = rot.texel((x1 - 1, y1 - 1), size);
    let (sx0, sy0) = (ax.min(bx), ay.min(by));
    let (rw, rh) = (ax.max(bx) - sx0 + 1, ay.max(by) - sy0 + 1);

    let painter = staging.painter(&source)?;
    let (cursor_srv, cw, ch, mode) = painter.ensure_cursor(&source.device, bitmap)?;
    let rot_code = match rot {
        Rotation::None => 0i32,
        Rotation::R90 => 1,
        Rotation::R180 => 2,
        Rotation::R270 => 3,
    };
    let cb_data: [i32; 8] = [
        pos.0, pos.1, cw as i32, ch as i32, tw as i32, th as i32, rot_code, mode,
    ];

    unsafe {
        let mut desktop_srv = None;
        source
            .device
            .CreateShaderResourceView(&src.texture, None, Some(&mut desktop_srv))
            .context("cursor desktop SRV")?;
        let mut dst_rtv = None;
        source
            .device
            .CreateRenderTargetView(&dst.texture, None, Some(&mut dst_rtv))
            .context("cursor destination RTV")?;

        let cmd = &painter.commands;
        cmd.CopyResource(&dst.texture, &src.texture);
        let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
        cmd.Map(
            &painter.params,
            0,
            D3D11_MAP_WRITE_DISCARD,
            0,
            Some(&mut mapped),
        )
        .context("map cursor constant buffer")?;
        std::ptr::copy_nonoverlapping(
            cb_data.as_ptr().cast::<u8>(),
            mapped.pData.cast::<u8>(),
            std::mem::size_of_val(&cb_data),
        );
        cmd.Unmap(&painter.params, 0);

        cmd.IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        cmd.RSSetViewports(Some(&[D3D11_VIEWPORT {
            TopLeftX: sx0 as f32,
            TopLeftY: sy0 as f32,
            Width: rw as f32,
            Height: rh as f32,
            MinDepth: 0.0,
            MaxDepth: 1.0,
        }]));
        cmd.VSSetShader(&painter.vertex, None);
        cmd.PSSetShader(&painter.pixel, None);
        cmd.PSSetConstantBuffers(0, Some(&[Some(painter.params.clone())]));
        cmd.PSSetShaderResources(0, Some(&[desktop_srv, Some(cursor_srv)]));
        cmd.OMSetRenderTargets(Some(&[dst_rtv]), None);
        cmd.Draw(3, 0);

        let mut list = None;
        cmd.FinishCommandList(false, Some(&mut list))
            .context("record GPU cursor composite")?;
        source
            .context()
            .ExecuteCommandList(&list.context("null cursor command list")?, true);
    }
    Ok(frame)
}

/// 显示器的旋转方向（`DXGI_OUTDUPL_DESC::Rotation`）。
///
/// 显示器旋转后，桌面复制给出的画面仍然是没有旋转的方向（例如 1080×1920 的竖屏给出 1920×1080 的画面），
/// 需要自己转过来。对应关系与微软的 DXGIDesktopDuplication 示例（DisplayManager::SetDirtyVert）相同。
/// 光标的形状和位置已经是用户看到的方向，不用转。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Rotation {
    None,
    R90,
    R180,
    R270,
}

impl Rotation {
    fn from_dxgi(r: DXGI_MODE_ROTATION) -> Self {
        match r {
            DXGI_MODE_ROTATION_ROTATE90 => Self::R90,
            DXGI_MODE_ROTATION_ROTATE180 => Self::R180,
            DXGI_MODE_ROTATION_ROTATE270 => Self::R270,
            _ => Self::None,
        }
    }

    /// `w`×`h` 的原始画面转过来之后的尺寸
    fn rotated_size(self, w: u32, h: u32) -> (u32, u32) {
        match self {
            Self::R90 | Self::R270 => (h, w),
            Self::None | Self::R180 => (w, h),
        }
    }

    /// 用户看到的画面（`dw`×`dh`）上的 (x, y) 是没有旋转的原始画面上的哪个像素（和 [`copy_rotated`] 一样的对应）
    fn texel(self, (x, y): (u32, u32), (dw, dh): (u32, u32)) -> (u32, u32) {
        match self {
            Self::None => (x, y),
            Self::R90 => (y, dw - 1 - x),
            Self::R180 => (dw - 1 - x, dh - 1 - y),
            Self::R270 => (dh - 1 - y, x),
        }
    }
}

/// 把 `sw`×`sh` 的原始 BGRA 画面（每行 `pitch` 字节）转成用户看到的方向，紧密排列地写进 `dst`。
///
/// 按 32×32 的小块处理：转 90° 时读源图是按列跳着读的，分块后读到的缓存行能在块内用完。
fn copy_rotated(src: &[u8], sw: usize, sh: usize, pitch: usize, rot: Rotation, dst: &mut [u8]) {
    let (dw, dh) = match rot {
        Rotation::R90 | Rotation::R270 => (sh, sw),
        Rotation::None | Rotation::R180 => (sw, sh),
    };
    assert!(sw > 0 && sh > 0 && pitch >= sw * 4);
    assert!(src.len() >= pitch * (sh - 1) + sw * 4 && dst.len() >= dw * dh * 4);
    // 目标像素 (dx, dy) 来自源图的哪个像素（字节偏移）
    let source = |dx: usize, dy: usize| -> usize {
        let (sx, sy) = match rot {
            Rotation::None => (dx, dy),
            Rotation::R90 => (dy, dw - 1 - dx),
            Rotation::R180 => (sw - 1 - dx, sh - 1 - dy),
            Rotation::R270 => (dh - 1 - dy, dx),
        };
        sy * pitch + sx * 4
    };
    // 目标向右走一个像素时，源图的字节偏移怎么变
    let step: isize = match rot {
        Rotation::None => 4,
        Rotation::R90 => -(pitch as isize),
        Rotation::R180 => -4,
        Rotation::R270 => pitch as isize,
    };
    const TILE: usize = 32;
    for ty in (0..dh).step_by(TILE) {
        for tx in (0..dw).step_by(TILE) {
            let tw = TILE.min(dw - tx);
            for dy in ty..(ty + TILE).min(dh) {
                let mut s = source(tx, dy) as isize;
                let row = &mut dst[(dy * dw + tx) * 4..(dy * dw + tx + tw) * 4];
                for px in row.as_chunks_mut::<4>().0 {
                    let i = s as usize;
                    px.copy_from_slice(&src[i..i + 4]);
                    s += step;
                }
            }
        }
    }
}

impl DxgiCapturer {
    fn pointer_shape(&mut self, size: u32) -> Option<CursorShape> {
        self.shape_buf.resize(size as usize, 0);
        let mut required = 0u32;
        let mut si = DXGI_OUTDUPL_POINTER_SHAPE_INFO::default();
        unsafe {
            self.dup
                .GetFramePointerShape(
                    size,
                    self.shape_buf.as_mut_ptr().cast(),
                    &mut required,
                    &mut si,
                )
                .ok()?;
        }
        // 画进画面用原样的（反色的部分真的和画面异或），控制端的本地光标用转成 RGBA 的
        self.pointer.bitmap = pointer_bitmap(&self.shape_buf, &si).map(Arc::new);
        convert_pointer(&self.shape_buf, &si)
    }
}

/// 桌面复制的光标形状 → 画进画面用的图像（见 [`overlay`]）
fn pointer_bitmap(buf: &[u8], si: &DXGI_OUTDUPL_POINTER_SHAPE_INFO) -> Option<CursorBitmap> {
    let (w, pitch) = (si.Width as usize, si.Pitch as usize);
    let ty = si.Type as i32;
    let bitmap = if ty == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME.0 {
        let h = si.Height as usize / 2;
        CursorBitmap::Monochrome {
            width: w as u32,
            height: h as u32,
            pitch: pitch as u32,
            bits: buf.get(..pitch * h * 2)?.to_vec(),
        }
    } else {
        let h = si.Height as usize;
        if pitch < w * 4 || buf.len() < pitch * h {
            return None;
        }
        // 每行去掉填充，紧密排列
        let mut px = Vec::with_capacity(w * h * 4);
        for row in buf.chunks(pitch).take(h) {
            px.extend_from_slice(&row[..w * 4]);
        }
        if ty == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR.0 {
            CursorBitmap::MaskedColor {
                width: w as u32,
                height: h as u32,
                bgrm: px,
            }
        } else {
            // 彩色：BGRA，和 convert_pointer 一样当成非预乘的
            for p in px.as_chunks_mut::<4>().0 {
                p.swap(0, 2);
            }
            CursorBitmap::Rgba {
                width: w as u32,
                height: h as u32,
                rgba: px,
            }
        }
    };
    (w > 0 && w <= 256 && bitmap.valid()).then_some(bitmap)
}

// HWND can be recycled while a game is in the background.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct CursorWindow {
    hwnd: usize,
    pid: u32,
}

fn client_center(client: &RECT) -> POINT {
    POINT {
        x: client.left + (client.right - client.left) / 2,
        y: client.top + (client.bottom - client.top) / 2,
    }
}

// Only treat a topmost, click-through layered window as a passive HUD when
// Windows still routes clicks through it to the previously confirmed game.
// Never change focus, redirect input, or exempt an interactive settings panel.
fn passive_overlay(style: u32, game: CursorWindow, hit: Option<CursorWindow>) -> bool {
    let mask = (WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST).0;
    style & mask == mask && hit == Some(game)
}

fn game_under_overlay(foreground: HWND, tracker: &HiddenCursorTracker) -> Option<CursorWindow> {
    let game = tracker.foreground?;
    if !tracker.locked || game.hwnd == foreground.0 as usize || foreground.is_invalid() {
        return None;
    }
    let style = unsafe { GetWindowLongW(foreground, GWL_EXSTYLE) } as u32;
    if style & WS_EX_TRANSPARENT.0 == 0 {
        return None;
    }
    let hwnd = HWND(game.hwnd as _);
    if !unsafe { IsWindowVisible(hwnd) }.as_bool() || unsafe { IsIconic(hwnd) }.as_bool() {
        return None;
    }
    let center = client_center(&client_bounds(hwnd)?);
    let hit = unsafe { GetAncestor(WindowFromPoint(center), GA_ROOT) };
    passive_overlay(style, game, CursorWindow::identify(hit)).then_some(game)
}

impl CursorWindow {
    fn identify(hwnd: HWND) -> Option<Self> {
        let mut pid = 0;
        if hwnd.is_invalid() || unsafe { GetWindowThreadProcessId(hwnd, Some(&mut pid)) } == 0 {
            return None;
        }
        Some(Self {
            hwnd: hwnd.0 as usize,
            pid,
        })
    }
}

/// 识别游戏限制指针或将它拉回中心的行为，包括使用准心浮层的情况。
///
/// 桌面复制的 `PointerPosition.Visible` 说的是**硬件光标**：拖动窗口、改变窗口大小时（还有放大镜、
/// 某些显卡驱动和虚拟显示器）系统改用软件光标，直接画进桌面画面里，这时它也是 FALSE，光标却没有隐藏。
/// 把它当成隐藏，控制端就会改发相对移动、锁定指针，每拖一次窗口锁一次（浏览器每次都提示"按 Esc 显示光标"）。
/// 用 `GetCursorInfo` 区分：
///
/// * 钉住指针或持续把远控已注入的移动拉回窗口中心：相对输入。系统光标可见时须验证不同移动目标；
/// * 系统光标隐藏、指针仍能正常移动：截图等应用可自绘光标，保持绝对输入；
/// * 持续显示可操作的指针时恢复绝对坐标。中心静止的可见准心不能单独建立或解除捕获；
/// * 显示着、在别的显示器上（这块显示器的硬件光标也是不可见）：控制端照常显示本地光标、发绝对坐标，
///   一动就回到这块屏幕上。
///
/// 采集线程跟着输入桌面走（见 [`crate::host::desktop`]），看到的是用户正在用的那个桌面的光标；
/// 线程按每显示器 DPI 感知运行，坐标和 `DesktopCoordinates` 一样是物理像素
#[derive(Default)]
struct HiddenCursorTracker {
    foreground: Option<CursorWindow>,
    mismatch_since: Option<Instant>,
    first_visible_target: Option<(i32, i32)>,
    visible_since: Option<Instant>,
    confined_since: Option<Instant>,
    released_clip_at: Option<Instant>,
    last_game: Option<(CursorWindow, Instant)>,
    free_motion: Option<FreeMotion>,
    software_menu: bool,
    placed_at_center: bool,
    locked: bool,
    locked_at: Option<Instant>,
    overlay: bool,
    signal: &'static str,
    last_transition: &'static str,
    transitions: u64,
}

// All DXGI outputs see the same system cursor. Keep its input state when the
// selected display changes or an output's duplication session is reopened.
static HIDDEN_CURSOR: LazyLock<Mutex<HiddenCursorTracker>> =
    LazyLock::new(|| Mutex::new(HiddenCursorTracker::default()));

#[derive(Clone, Copy, Debug, PartialEq)]
enum CursorSample {
    Uncertain,
    Visible,
    VisibleCenter,
    VisibleRecentering((i32, i32)),
    Pinned,
    Hidden,
    Free(POINT),
    Confined,
    Centered,
    AtAbsoluteTarget,
    Recentering,
}

impl CursorSample {
    fn name(self) -> &'static str {
        match self {
            Self::Uncertain => "unknown",
            Self::Visible => "visible",
            Self::VisibleCenter => "visible-center",
            Self::VisibleRecentering(_) => "visible-recenter",
            Self::Pinned => "pinned",
            Self::Hidden => "hidden",
            Self::Free(_) => "free",
            Self::Confined => "confined",
            Self::Centered => "center",
            Self::AtAbsoluteTarget => "absolute-target",
            Self::Recentering => "recenter",
        }
    }
}

// The sampler runs outside capture. Never export HWNDs, PIDs, coordinates,
// window titles, key data, or the contents of cursor images.
pub(in crate::host) fn cursor_diagnostics() -> Option<serde_json::Value> {
    let tracker = HIDDEN_CURSOR.try_lock().ok()?;
    Some(serde_json::json!({
        "relative": tracker.locked,
        "signal": tracker.signal,
        "passiveOverlay": tracker.overlay,
        "changes": tracker.transitions,
        "lastChange": tracker.last_transition,
    }))
}

const CURSOR_VISIBLE_CONFIRM: Duration = Duration::from_millis(200);
const GAME_RETURN_WINDOW: Duration = Duration::from_secs(5 * 60);

// A game can draw its own inventory pointer while Windows still reports a
// hidden cursor. Aiming with raw input also moves the OS pointer and can
// stop anywhere. Only look for a drag/pause after a separate menu signal.
struct FreeMotion {
    position: POINT,
    last_move: Instant,
    positions: u8,
}

impl FreeMotion {
    fn settled(&mut self, point: POINT, now: Instant) -> bool {
        let elapsed = now.saturating_duration_since(self.last_move);
        if self.position.x.abs_diff(point.x) > 4 || self.position.y.abs_diff(point.y) > 4 {
            self.positions = if elapsed > Duration::from_millis(500) {
                1
            } else {
                self.positions.saturating_add(1)
            };
            self.position = point;
            self.last_move = now;
            return false;
        }
        self.positions >= 3 && elapsed >= Duration::from_millis(120)
    }
}

impl HiddenCursorTracker {
    fn relative(
        &mut self,
        foreground: Option<CursorWindow>,
        sample: CursorSample,
        now: Instant,
    ) -> bool {
        self.observe(foreground, sample, now, false)
    }

    fn observe(
        &mut self,
        foreground: Option<CursorWindow>,
        sample: CursorSample,
        now: Instant,
        menu_hint: bool,
    ) -> bool {
        let previous = self.locked;
        let switched = foreground.is_some() && self.foreground != foreground;
        self.signal = sample.name();
        let relative = self.update(foreground, sample, now, menu_hint);
        if previous != self.locked || switched {
            self.locked_at = self.locked.then_some(now);
        }
        if previous != self.locked {
            self.transitions += 1;
            self.last_transition = if switched && previous {
                "foreground"
            } else {
                self.signal
            };
        }
        relative
    }

    fn update(
        &mut self,
        foreground: Option<CursorWindow>,
        sample: CursorSample,
        now: Instant,
        menu_hint: bool,
    ) -> bool {
        let Some(window) = foreground else {
            // The foreground may be unavailable briefly during activation.
            self.visible_since = None;
            self.mismatch_since = None;
            self.first_visible_target = None;
            self.free_motion = None;
            self.confined_since = None;
            self.released_clip_at = None;
            return self.locked || matches!(sample, CursorSample::Pinned);
        };
        // Win / Alt+Tab ends capture immediately. Keep only the most recently
        // confirmed game, never its active lock or a pending transition.
        if self.foreground != foreground {
            *self = Self {
                foreground,
                last_game: self.last_game,
                signal: self.signal,
                last_transition: self.last_transition,
                transitions: self.transitions,
                ..Self::default()
            };
        }
        let returning = self.last_game.is_some_and(|(game, seen)| {
            game == window && now.saturating_duration_since(seen) < GAME_RETURN_WINDOW
        });
        if !matches!(sample, CursorSample::Visible) {
            self.visible_since = None;
        }
        if !matches!(sample, CursorSample::VisibleRecentering(_)) {
            self.first_visible_target = None;
        }
        if matches!(sample, CursorSample::Pinned | CursorSample::Confined) {
            self.confined_since.get_or_insert(now);
            self.released_clip_at = None;
        } else if let Some(since) = self.confined_since.take() {
            // A brief clip while the game starts is not a menu opening.
            if self.locked && now.saturating_duration_since(since) >= Duration::from_millis(200) {
                self.released_clip_at = Some(now);
            }
        }
        if matches!(
            sample,
            CursorSample::Recentering
                | CursorSample::VisibleRecentering(_)
                | CursorSample::Uncertain
                | CursorSample::Visible
        ) {
            self.released_clip_at = None;
        }
        let menu_possible = menu_hint
            || self
                .released_clip_at
                .is_some_and(|at| now.saturating_duration_since(at) < Duration::from_millis(1500));
        if !menu_possible || !matches!(sample, CursorSample::Free(_)) {
            self.free_motion = None;
        }
        if !matches!(sample, CursorSample::Centered | CursorSample::Uncertain) {
            self.placed_at_center = matches!(sample, CursorSample::AtAbsoluteTarget);
        }
        match sample {
            // On return from a menu, don't wait for an absolute movement
            // to prove recentering in the same game a second time.
            CursorSample::Centered | CursorSample::Recentering | CursorSample::Confined
                if returning && !self.software_menu && !self.placed_at_center =>
            {
                self.locked = true;
                self.mismatch_since = None;
            }
            CursorSample::Pinned => {
                self.locked = true;
                self.mismatch_since = None;
            }
            CursorSample::VisibleRecentering(target) if !self.locked => {
                // Dialogs may snap the visible cursor to a default button
                // once. Repeated samples of that same warp are not aiming.
                if self.first_visible_target.is_none() {
                    self.first_visible_target = Some(target);
                    self.mismatch_since = Some(now);
                }
                self.locked = self.first_visible_target != Some(target)
                    && self.mismatch_since.is_some_and(|since| {
                        now.saturating_duration_since(since) >= Duration::from_millis(32)
                    });
            }
            CursorSample::Recentering if !self.locked => {
                // Give asynchronous SendInput time to place the cursor before
                // interpreting a sustained mismatch as recentering.
                let since = *self.mismatch_since.get_or_insert(now);
                self.locked = now.saturating_duration_since(since) >= Duration::from_millis(16);
            }
            CursorSample::Centered if self.software_menu && returning && !self.placed_at_center => {
                // Crossing the center while dragging an item is not recapture.
                let since = *self.mismatch_since.get_or_insert(now);
                self.locked = now.saturating_duration_since(since) >= Duration::from_millis(50);
            }
            CursorSample::Free(point) if self.locked && menu_possible => {
                self.mismatch_since = None;
                let motion = self.free_motion.get_or_insert(FreeMotion {
                    position: point,
                    last_move: now,
                    positions: 1,
                });
                if motion.settled(point, now) {
                    self.locked = false;
                    self.software_menu = true;
                    self.free_motion = None;
                }
            }
            CursorSample::Visible if self.locked => {
                self.mismatch_since = None;
                let since = *self.visible_since.get_or_insert(now);
                if now.saturating_duration_since(since) >= CURSOR_VISIBLE_CONFIRM {
                    self.locked = false;
                    self.visible_since = None;
                }
            }
            CursorSample::Visible => {
                self.software_menu = false;
                self.mismatch_since = None;
            }
            _ => self.mismatch_since = None,
        }
        if self.locked {
            self.last_game = Some((window, now));
            self.software_menu = false;
        }
        self.locked
    }
}

impl DxgiCapturer {
    fn update_cursor_visibility(&mut self, update: &mut CaptureUpdate) {
        let mut tracker = HIDDEN_CURSOR
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        let (visibility, here) = cursor_visibility(&self.desktop, self.hw_cursor, &mut tracker);
        update.cursor_visibility = Some(visibility);
        update.cursor_here = Some(here);
    }
}

fn contains_point(desktop: &RECT, x: i32, y: i32) -> bool {
    (desktop.left..desktop.right).contains(&x) && (desktop.top..desktop.bottom).contains(&y)
}

fn client_bounds(hwnd: HWND) -> Option<RECT> {
    let mut rect = RECT::default();
    unsafe { GetClientRect(hwnd, &mut rect) }.ok()?;
    let mut origin = POINT::default();
    if rect.right <= 0
        || rect.bottom <= 0
        || !unsafe { ClientToScreen(hwnd, &mut origin) }.as_bool()
    {
        return None;
    }
    Some(RECT {
        left: origin.x,
        top: origin.y,
        right: origin.x + rect.right,
        bottom: origin.y + rect.bottom,
    })
}

fn cursor_clip() -> Option<RECT> {
    let mut clip = RECT::default();
    unsafe { GetClipCursor(&mut clip) }.ok().map(|_| clip)
}

fn pinned(clip: &RECT) -> bool {
    (0..=2).contains(&(clip.right - clip.left)) && (0..=2).contains(&(clip.bottom - clip.top))
}

fn confined_to_client(clip: &RECT, client: &RECT, desktop: (i32, i32)) -> bool {
    // GetClipCursor also succeeds when there is no constraint at all.
    let width = clip.right - clip.left;
    let height = clip.bottom - clip.top;
    width > 2
        && height > 2
        && (width < desktop.0 || height < desktop.1)
        && clip.left.abs_diff(client.left) <= 2
        && clip.top.abs_diff(client.top) <= 2
        && clip.right.abs_diff(client.right) <= 2
        && clip.bottom.abs_diff(client.bottom) <= 2
}

fn pointer_sample(
    shown: bool,
    point: POINT,
    clip: &RECT,
    client: &RECT,
    target: Option<(i32, i32)>,
    menu_hint: bool,
) -> CursorSample {
    if pinned(clip) {
        return CursorSample::Pinned;
    }
    let center = client_center(client);
    let dx = center.x.abs_diff(point.x);
    let dy = center.y.abs_diff(point.y);
    if dx.max(dy) <= 2 {
        return match target {
            Some((x, y)) if x.abs_diff(point.x) > 8 || y.abs_diff(point.y) > 8 => {
                if shown {
                    CursorSample::VisibleRecentering((x, y))
                } else {
                    CursorSample::Recentering
                }
            }
            // A visible cursor at rest can maintain a confirmed lock but
            // cannot acquire it. Menus can spawn right at the aiming point.
            _ if shown && menu_hint => CursorSample::Visible,
            _ if shown => CursorSample::VisibleCenter,
            Some(_) => CursorSample::AtAbsoluteTarget,
            None => CursorSample::Centered,
        };
    }
    // Inventories may keep a visible pointer clipped to the game window.
    if shown {
        return CursorSample::Visible;
    }
    let desktop = unsafe {
        (
            GetSystemMetrics(SM_CXVIRTUALSCREEN),
            GetSystemMetrics(SM_CYVIRTUALSCREEN),
        )
    };
    if confined_to_client(clip, client, desktop) {
        return CursorSample::Confined;
    }
    // Hitting the edge of the screen during a turn also stops the pointer.
    if dx.max(dy) > 12
        && point.x > client.left + 4
        && point.x < client.right - 4
        && point.y > client.top + 4
        && point.y < client.bottom - 4
        && (clip.right - clip.left, clip.bottom - clip.top) == desktop
    {
        return CursorSample::Free(point);
    }
    CursorSample::Hidden
}

fn cursor_visibility(
    desktop: &RECT,
    hardware: bool,
    tracker: &mut HiddenCursorTracker,
) -> (CursorVisibility, bool) {
    let foreground = unsafe { GetForegroundWindow() };
    let underlying = game_under_overlay(foreground, tracker);
    tracker.overlay = underlying.is_some();
    let window = underlying.or_else(|| CursorWindow::identify(foreground));
    let now = Instant::now();
    let mut ci = CURSORINFO {
        cbSize: size_of::<CURSORINFO>() as u32,
        ..Default::default()
    };
    if unsafe { GetCursorInfo(&mut ci) }.is_err() || ci.flags.0 & CURSOR_SUPPRESSED.0 != 0 {
        // Pen or touch suppresses the system cursor. That is not a mouse lock.
        let mut point = POINT::default();
        let here = unsafe { GetCursorPos(&mut point) }.is_err()
            || contains_point(desktop, point.x, point.y);
        let relative = tracker.relative(window, CursorSample::Uncertain, now);
        return (visibility_for_output(here, relative, hardware), here);
    }
    let shown = ci.flags.0 & CURSOR_SHOWING.0 != 0 && !ci.hCursor.is_invalid();
    let mut point = ci.ptScreenPos;
    let located = shown || unsafe { GetCursorPos(&mut point) }.is_ok();
    let here = contains_point(desktop, point.x, point.y);
    let menu = window
        .zip(tracker.locked_at)
        .is_some_and(|(active, locked_at)| {
            crate::host::input::recent_menu_hint(foreground.0 as usize, active.hwnd, locked_at, now)
        });
    let sample = match (located, window, cursor_clip()) {
        (true, Some(_), Some(clip)) if pinned(&clip) => CursorSample::Pinned,
        (true, Some(active), Some(clip)) => {
            let raw = foreground.0 as usize;
            let target = crate::host::input::recent_absolute_target(raw, now);
            if shown && !tracker.locked && target.is_none() {
                CursorSample::Visible
            } else if let Some(client) = client_bounds(HWND(active.hwnd as _)) {
                pointer_sample(shown, point, &clip, &client, target, menu)
            } else {
                CursorSample::Uncertain
            }
        }
        _ => CursorSample::Uncertain,
    };
    let relative = tracker.observe(window, sample, now, menu);
    (
        visibility_for_output(here, relative, shown && hardware),
        here,
    )
}

fn visibility_for_output(here: bool, relative: bool, hardware: bool) -> CursorVisibility {
    if relative {
        CursorVisibility::Hidden
    } else if here && !hardware {
        CursorVisibility::InFrame
    } else {
        CursorVisibility::Shown
    }
}

/// DXGI 光标形状 → RGBA。
fn convert_pointer(buf: &[u8], si: &DXGI_OUTDUPL_POINTER_SHAPE_INFO) -> Option<CursorShape> {
    let (w, pitch) = (si.Width as usize, si.Pitch as usize);
    let ty = si.Type as i32;
    let h = if ty == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME.0 {
        si.Height as usize / 2
    } else {
        si.Height as usize
    };
    if w == 0 || h == 0 || w > 256 || h > 256 {
        return None;
    }
    let mut rgba = vec![0u8; w * h * 4];
    if ty == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME.0 {
        // AND 掩码在上半部分，XOR 掩码在下半部分，各 1bpp
        if buf.len() < pitch * h * 2 {
            return None;
        }
        let bit = |row: usize, x: usize| (buf[row * pitch + x / 8] >> (7 - (x % 8))) & 1;
        let mut invert = vec![false; w * h];
        for y in 0..h {
            for x in 0..w {
                let (and, xor) = (bit(y, x), bit(y + h, x));
                let o = (y * w + x) * 4;
                match (and, xor) {
                    (0, 0) => rgba[o..o + 4].copy_from_slice(&[0, 0, 0, 255]),
                    (0, _) => rgba[o..o + 4].copy_from_slice(&[255, 255, 255, 255]),
                    (_, 0) => {}
                    _ => invert[y * w + x] = true,
                }
            }
        }
        outline_inverted(&mut rgba, &invert, w, h);
    } else {
        if buf.len() < pitch * h {
            return None;
        }
        let masked = ty == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR.0;
        let mut invert = vec![false; w * h];
        let mut any_alpha = false;
        let mut any_rgb = false;
        for y in 0..h {
            for x in 0..w {
                let i = y * pitch + x * 4;
                let (b, g, r, a) = (buf[i], buf[i + 1], buf[i + 2], buf[i + 3]);
                let o = (y * w + x) * 4;
                if masked {
                    // alpha=0：直接显示颜色；alpha=0xFF：与屏幕异或（颜色为 0 则透明）
                    if a == 0 {
                        rgba[o..o + 4].copy_from_slice(&[r, g, b, 255]);
                    } else if r | g | b != 0 {
                        invert[y * w + x] = true;
                    }
                } else {
                    if a != 0 {
                        any_alpha = true;
                    }
                    if (r | g | b) != 0 {
                        any_rgb = true;
                    }
                    rgba[o..o + 4].copy_from_slice(&[r, g, b, a]);
                }
            }
        }
        if masked {
            outline_inverted(&mut rgba, &invert, w, h);
        } else if !any_alpha && any_rgb {
            for px in rgba.chunks_exact_mut(4) {
                if (px[0] | px[1] | px[2]) != 0 {
                    px[3] = 255;
                }
            }
        }
    }
    Some(CursorShape {
        width: w as u16,
        height: h as u16,
        hot_x: si.HotSpot.x.clamp(0, w as i32 - 1) as u16,
        hot_y: si.HotSpot.y.clamp(0, h as i32 - 1) as u16,
        rgba,
    })
}

/// "反色"像素无法用普通图片表示：画成黑色并加白色描边，在任何背景上都清晰可见。
fn outline_inverted(rgba: &mut [u8], invert: &[bool], w: usize, h: usize) {
    for y in 0..h {
        for x in 0..w {
            if !invert[y * w + x] {
                continue;
            }
            let o = (y * w + x) * 4;
            rgba[o..o + 4].copy_from_slice(&[0, 0, 0, 255]);
            for (dx, dy) in [(-1i32, 0i32), (1, 0), (0, -1), (0, 1)] {
                let (nx, ny) = (x as i32 + dx, y as i32 + dy);
                if nx < 0 || ny < 0 || nx >= w as i32 || ny >= h as i32 {
                    continue;
                }
                let n = ny as usize * w + nx as usize;
                if !invert[n] && rgba[n * 4 + 3] == 0 {
                    rgba[n * 4..n * 4 + 4].copy_from_slice(&[255, 255, 255, 255]);
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const GAME: Option<CursorWindow> = Some(CursorWindow { hwnd: 1, pid: 40 });
    const OTHER: Option<CursorWindow> = Some(CursorWindow { hwnd: 2, pid: 50 });

    #[test]
    fn dxgi_reopens_after_first_frame_timeout_and_allows_established_idle() {
        let opened = Instant::now();
        let deadline = opened + FIRST_FRAME_TIMEOUT;
        assert!(check_first_frame_timeout(Some(deadline), opened).is_ok());
        assert!(check_first_frame_timeout(Some(deadline), deadline).is_err());
        assert!(check_first_frame_timeout(None, deadline + FIRST_FRAME_TIMEOUT).is_ok());
    }

    #[test]
    fn a_single_wake_texture_and_cursor_updates_do_not_hide_a_stalled_desktop() {
        let now = Instant::now();
        let mut probe = WakeCheck::default();
        let mut update = CaptureUpdate {
            first_texture: true,
            frame: Some(Arc::new(Frame::from_pixels(1, 1, vec![0; 4], now))),
            ..Default::default()
        };
        assert!(!probe.should_reopen(Some(now), now, &update));
        let cursor = CaptureUpdate {
            drawn: update.frame.clone(),
            cursor_here: Some(true),
            ..Default::default()
        };
        let due = now + WAKE_REFRESH_WAIT;
        assert!(!probe.should_reopen(Some(now), due - Duration::from_millis(1), &cursor));
        assert!(probe.should_reopen(Some(now), due, &cursor));
        // 一次重开只有首帧，第二次仍允许恢复。之后长期静止也不能一直重建。
        assert!(!probe.should_reopen(Some(now), due, &update));
        let retry = due + FIRST_FRAME_TIMEOUT;
        assert!(probe.should_reopen(Some(now), retry, &CaptureUpdate::default()));
        assert!(!probe.should_reopen(Some(now), retry, &update));
        assert!(!probe.should_reopen(Some(now), retry + FIRST_FRAME_TIMEOUT, &cursor));
        // 真正的另一次屏幕唤醒有自己的探测预算。
        let later = retry + Duration::from_secs(10);
        assert!(!probe.should_reopen(Some(later), later, &update));
        assert!(probe.should_reopen(Some(later), later + WAKE_REFRESH_WAIT, &cursor));
        update.first_texture = false;
        assert!(!probe.should_reopen(Some(later), later + Duration::from_secs(1), &update));
        assert!(!probe.should_reopen(Some(later), later + Duration::from_secs(5), &cursor));
    }

    #[test]
    fn normal_idle_and_the_second_desktop_frame_cancel_wake_recovery() {
        let now = Instant::now();
        let idle = CaptureUpdate::default();
        let mut first = CaptureUpdate {
            first_texture: true,
            frame: Some(Arc::new(Frame::from_pixels(1, 1, vec![0; 4], now))),
            ..Default::default()
        };
        for wake in [None, now.checked_sub(RECENT_WAKE + Duration::from_secs(1))] {
            let mut probe = WakeCheck::default();
            assert!(!probe.should_reopen(wake, now, &first));
            assert!(!probe.should_reopen(wake, now + Duration::from_secs(60), &idle));
        }
        let mut probe = WakeCheck::default();
        assert!(!probe.should_reopen(Some(now), now, &first));
        first.first_texture = false;
        assert!(!probe.should_reopen(Some(now), now + WAKE_REFRESH_WAIT, &first));
        assert!(!probe.should_reopen(Some(now), now + Duration::from_secs(60), &idle));
    }

    #[test]
    fn wake_refresh_timeout_starts_when_the_first_texture_arrives() {
        let wake = Instant::now();
        let mut probe = WakeCheck::default();
        let empty = CaptureUpdate::default();
        assert!(!probe.should_reopen(Some(wake), wake, &empty));
        let later = wake + Duration::from_millis(1200);
        assert!(!probe.should_reopen(Some(wake), later, &empty));
        let first = CaptureUpdate {
            first_texture: true,
            frame: Some(Arc::new(Frame::from_pixels(1, 1, vec![0; 4], later))),
            ..Default::default()
        };
        assert!(!probe.should_reopen(Some(wake), later, &first));
        assert!(!probe.should_reopen(Some(wake), later + Duration::from_millis(100), &empty));
        assert!(probe.should_reopen(Some(wake), later + WAKE_REFRESH_WAIT, &empty));
    }

    #[test]
    fn only_a_pass_through_hud_over_the_live_game_preserves_capture() {
        let game = GAME.unwrap();
        let hud = (WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_LAYERED).0;
        assert!(passive_overlay(hud, game, GAME));
        // The same utility's settings window and a different app behind
        // the overlay must both trigger a real foreground change.
        assert!(!passive_overlay(hud & !WS_EX_TRANSPARENT.0, game, GAME));
        assert!(!passive_overlay(hud & !WS_EX_LAYERED.0, game, GAME));
        assert!(!passive_overlay(hud, game, OTHER));
        assert!(!passive_overlay(hud, game, None));
        let reused = CursorWindow {
            hwnd: game.hwnd,
            pid: game.pid + 1,
        };
        assert!(!passive_overlay(hud, game, Some(reused)));
    }

    #[test]
    #[ignore = "requires permission to create a private Win32 desktop"]
    fn layered_reticle_hit_test_on_private_desktop() {
        use windows::Win32::System::StationsAndDesktops::{
            CloseDesktop, CreateDesktopW, DESKTOP_CONTROL_FLAGS, HDESK, SetThreadDesktop,
        };
        use windows::Win32::UI::WindowsAndMessaging::{
            CreateWindowExW, DestroyWindow, LWA_ALPHA, SetLayeredWindowAttributes,
            WS_EX_NOACTIVATE, WS_POPUP, WS_VISIBLE,
        };
        use windows::core::{HSTRING, PCWSTR, w};

        // Never switch the input desktop, move the pointer, or inject events.
        let name = HSTRING::from(format!("Airhand.Reticle.{}", std::process::id()));
        let desktop = unsafe {
            CreateDesktopW(
                &name,
                PCWSTR::null(),
                None,
                DESKTOP_CONTROL_FLAGS(0),
                0x10000000,
                None,
            )
            .unwrap()
        };
        let id = desktop.0 as usize;
        let result = std::thread::spawn(move || unsafe {
            SetThreadDesktop(HDESK(id as _)).unwrap();
            let create = |style| {
                CreateWindowExW(
                    style,
                    w!("BUTTON"),
                    w!(""),
                    WS_POPUP | WS_VISIBLE,
                    20,
                    20,
                    480,
                    320,
                    None,
                    None,
                    None,
                    None,
                )
                .unwrap()
            };
            let game = create(WS_EX_NOACTIVATE);
            let owner = CursorWindow::identify(game).unwrap();
            let center = client_center(&client_bounds(game).unwrap());
            assert_eq!(
                WindowFromPoint(center),
                game,
                "isolated game must accept hits"
            );
            let mut tracker = HiddenCursorTracker::default();
            let now = Instant::now();
            assert!(tracker.relative(Some(owner), CursorSample::Pinned, now));
            let hud = create(WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE);
            SetLayeredWindowAttributes(hud, Default::default(), 200, LWA_ALPHA).unwrap();
            assert_eq!(
                WindowFromPoint(center),
                game,
                "layered window should pass hits through"
            );
            for i in 1..=50 {
                let fg = if i % 2 == 0 { hud } else { game };
                let active =
                    game_under_overlay(fg, &tracker).or_else(|| CursorWindow::identify(fg));
                assert_eq!(active, Some(owner));
                assert!(tracker.relative(
                    active,
                    CursorSample::VisibleCenter,
                    now + Duration::from_millis(i * 50)
                ));
            }
            assert_eq!(tracker.transitions, 1);
            let panel = create(WS_EX_TOPMOST);
            assert!(game_under_overlay(panel, &tracker).is_none());
            assert!(game_under_overlay(hud, &tracker).is_none());
            assert!(!tracker.relative(
                CursorWindow::identify(panel),
                CursorSample::Visible,
                now + Duration::from_secs(3)
            ));
            assert_eq!(tracker.last_transition, "foreground");
            for hwnd in [panel, hud, game] {
                DestroyWindow(hwnd).unwrap();
            }
        })
        .join();
        unsafe { CloseDesktop(desktop).unwrap() };
        result.unwrap();
    }

    #[test]
    fn visible_reticle_requires_distinct_recentered_moves_or_a_pin_to_enter() {
        let client = RECT {
            left: -1920,
            top: 0,
            right: 0,
            bottom: 1080,
        };
        let center = client_center(&client);
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        let at = |ms| now + Duration::from_millis(ms);
        let sample = |target| pointer_sample(true, center, &client, &client, target, false);
        assert!(!tracker.relative(GAME, sample(None), at(0)));
        assert!(!tracker.relative(GAME, sample(Some((-960, 540))), at(50)));
        for ms in [100, 116, 134, 155] {
            assert!(!tracker.relative(GAME, sample(Some((-1010, 540))), at(ms)));
        }
        assert!(tracker.relative(GAME, sample(Some((-1040, 540))), at(170)));
        assert!(tracker.relative(GAME, sample(None), at(600)));
        assert!(tracker.relative(GAME, sample(None), at(2200)));
        assert_eq!(tracker.last_transition, "visible-recenter");
        assert_eq!(tracker.transitions, 1);
        let pin = RECT {
            left: -960,
            right: -959,
            top: 540,
            bottom: 541,
        };
        let sample = pointer_sample(true, center, &pin, &client, None, true);
        assert_eq!(sample, CursorSample::Pinned);
        assert!(HiddenCursorTracker::default().relative(GAME, sample, at(0)));
    }

    #[test]
    fn reticle_allows_centered_escape_and_movable_inventory_inside_game_clip() {
        let client = RECT {
            left: 0,
            top: 0,
            right: 1920,
            bottom: 1080,
        };
        let center = client_center(&client);
        let now = Instant::now();
        let at = |ms| now + Duration::from_millis(ms);
        for (point, menu) in [(center, true), (POINT { x: 1050, y: 700 }, false)] {
            let mut tracker = HiddenCursorTracker::default();
            assert!(tracker.relative(GAME, CursorSample::Pinned, now));
            let reticle = pointer_sample(true, center, &client, &client, None, false);
            let menu_pointer = pointer_sample(true, point, &client, &client, None, menu);
            assert_eq!(reticle, CursorSample::VisibleCenter);
            assert_eq!(menu_pointer, CursorSample::Visible);
            assert!(tracker.relative(GAME, menu_pointer, at(10)));
            assert!(tracker.relative(GAME, reticle, at(80)));
            assert!(tracker.relative(GAME, menu_pointer, at(110)));
            assert!(tracker.relative(GAME, menu_pointer, at(309)));
            assert!(!tracker.relative(GAME, menu_pointer, at(310)));
            assert!(!tracker.relative(GAME, reticle, at(360)));
            assert!(tracker.relative(GAME, CursorSample::Pinned, at(400)));
        }
    }

    #[test]
    fn game_recenter_is_detected_even_when_each_capture_sees_the_same_position() {
        use CursorSample::{Hidden, Recentering};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        assert!(!tracker.relative(GAME, Hidden, now));
        assert!(!tracker.relative(GAME, Recentering, now));
        assert!(tracker.relative(GAME, Recentering, now + Duration::from_millis(17)));
        assert!(tracker.relative(GAME, Hidden, now + Duration::from_secs(1)));
        assert!(!tracker.relative(OTHER, Hidden, now + Duration::from_secs(1)));
    }

    #[test]
    fn software_cursor_can_pause_at_center_and_follow_a_drag() {
        use CursorSample::{Hidden, Recentering};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        assert!(!tracker.relative(GAME, Hidden, now));
        assert!(!tracker.relative(GAME, Hidden, now + Duration::from_secs(1)));
        assert!(!tracker.relative(GAME, Recentering, now + Duration::from_secs(2)));
        assert!(!tracker.relative(GAME, Hidden, now + Duration::from_secs(3)));
        assert!(!tracker.relative(GAME, Recentering, now + Duration::from_secs(4)));
    }

    #[test]
    fn released_clip_and_transient_visibility_do_not_unlock_the_game() {
        use CursorSample::{Hidden, Pinned, Uncertain, Visible};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        let at = |ms| now + Duration::from_millis(ms);
        assert!(tracker.relative(GAME, Pinned, at(0)));
        assert!(tracker.relative(GAME, Hidden, at(500)));
        assert!(tracker.relative(GAME, Visible, at(510)));
        assert!(tracker.relative(GAME, Uncertain, at(560)));
        assert!(tracker.relative(GAME, Visible, at(800)));
        assert!(tracker.relative(GAME, Visible, at(999)));
        assert!(!tracker.relative(GAME, Visible, at(1000)));
    }

    #[test]
    fn returning_from_game_menu_needs_no_absolute_probe() {
        use CursorSample::{Centered, Hidden, Pinned, Visible};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        assert!(!tracker.relative(GAME, Centered, now));
        assert!(tracker.relative(GAME, Pinned, now));
        assert!(tracker.relative(GAME, Visible, now));
        let later = now + CURSOR_VISIBLE_CONFIRM;
        assert!(!tracker.relative(GAME, Visible, later));
        assert!(!tracker.relative(GAME, Hidden, later));
        assert!(tracker.relative(GAME, Centered, later));
        assert!(!tracker.relative(OTHER, Centered, later));
    }

    #[test]
    fn win_key_and_alt_tab_remember_the_game_but_do_not_lock_its_menu() {
        use CursorSample::{Centered, Confined, Hidden, Pinned, Uncertain, Visible};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        assert!(tracker.relative(GAME, Pinned, now));
        assert!(tracker.relative(None, Uncertain, now));
        assert!(!tracker.relative(OTHER, Visible, now));
        assert!(!tracker.relative(OTHER, Centered, now));
        assert!(!tracker.relative(OTHER, Confined, now));
        let back = now + Duration::from_secs(10);
        assert!(!tracker.relative(GAME, Visible, back));
        assert!(!tracker.relative(GAME, Hidden, back));
        assert!(tracker.relative(GAME, Centered, back));
        assert!(!tracker.relative(OTHER, Visible, back));
        assert!(tracker.relative(GAME, Confined, back));
    }

    #[test]
    fn repeated_turn_and_pause_cannot_fake_a_hidden_inventory() {
        use CursorSample::{Centered, Free, Recentering};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        let at = |ms| now + Duration::from_millis(ms);
        assert!(!tracker.relative(GAME, Recentering, now));
        assert!(tracker.relative(GAME, Recentering, at(17)));
        // The old rule released on three positions and a 120 ms pause.
        for turn in 0..11 {
            let start = 100 + turn * 2200;
            for (delay, x) in [(0, 100), (40, 140), (80, 180), (200, 180), (1500, 180)] {
                assert!(tracker.relative(GAME, Free(POINT { x, y: 300 }), at(start + delay)));
            }
            assert!(tracker.relative(GAME, Centered, at(start + 1900)));
        }
        assert_eq!(tracker.transitions, 1);
        assert!(tracker.relative(GAME, CursorSample::Visible, at(25000)));
        assert!(!tracker.relative(GAME, CursorSample::Visible, at(25200)));
    }

    #[test]
    fn menu_hint_needs_fresh_free_movement_before_releasing() {
        use CursorSample::{Free, Pinned};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        let at = |ms| now + Duration::from_millis(ms);
        assert!(tracker.relative(GAME, Pinned, now));
        for (ms, x) in [(20, 100), (60, 130), (100, 160), (220, 160)] {
            assert!(tracker.relative(GAME, Free(POINT { x, y: 300 }), at(ms)));
        }
        for (ms, x) in [(300, 160), (500, 160), (540, 190), (580, 220)] {
            assert!(tracker.observe(GAME, Free(POINT { x, y: 300 }), at(ms), true));
        }
        assert!(!tracker.observe(GAME, Free(POINT { x: 220, y: 300 }), at(700), true));
    }

    #[test]
    fn inventory_can_draw_its_own_pointer_after_releasing_a_stable_clip() {
        use CursorSample::{Centered, Free, Pinned};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        let at = |ms| now + Duration::from_millis(ms);
        let away = |x| Free(POINT { x, y: 130 });
        assert!(tracker.relative(GAME, Pinned, now));
        assert!(tracker.relative(GAME, Pinned, at(300)));
        let at = |ms: u64| now + Duration::from_millis(300 + ms);
        assert!(tracker.relative(GAME, away(100), at(20)));
        assert!(tracker.relative(GAME, away(130), at(60)));
        assert!(tracker.relative(GAME, away(160), at(100)));
        assert!(tracker.relative(GAME, away(160), at(219)));
        assert!(!tracker.relative(GAME, away(160), at(220)));
        // Dragging an item across the middle cannot re-lock the view.
        assert!(!tracker.relative(GAME, Centered, at(510)));
        assert!(!tracker.relative(GAME, away(250), at(526)));
        assert!(!tracker.relative(GAME, Centered, at(800)));
        assert!(tracker.relative(GAME, Centered, at(855)));
    }

    #[test]
    fn placing_an_item_at_the_center_is_not_a_game_warp() {
        use CursorSample::{AtAbsoluteTarget, Centered, Pinned, Recentering, Visible};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        assert!(tracker.relative(GAME, Pinned, now));
        assert!(tracker.relative(GAME, Visible, now));
        assert!(!tracker.relative(GAME, Visible, now + CURSOR_VISIBLE_CONFIRM));
        assert!(!tracker.relative(GAME, AtAbsoluteTarget, now + Duration::from_secs(1)));
        assert!(!tracker.relative(GAME, Centered, now + Duration::from_secs(2)));
        assert!(tracker.relative(GAME, Recentering, now + Duration::from_secs(3)));
    }

    #[test]
    fn panning_or_a_brief_release_does_not_look_like_an_inventory() {
        use CursorSample::{Centered, Free, Pinned};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        assert!(tracker.relative(GAME, Pinned, now));
        let away = |x| Free(POINT { x, y: 400 });
        for frame in 1..=40 {
            let sample = if frame == 40 {
                Centered
            } else {
                away(frame * 8)
            };
            assert!(tracker.relative(GAME, sample, now + Duration::from_millis(frame as u64 * 16)));
        }
        assert!(tracker.relative(GAME, away(700), now + Duration::from_secs(1)));
        assert!(tracker.relative(GAME, away(700), now + Duration::from_secs(2)));
        assert!(tracker.relative(GAME, Pinned, now + Duration::from_secs(3)));
    }

    #[test]
    fn stale_game_identity_cannot_capture_a_reused_window() {
        use CursorSample::{Centered, Pinned, Visible};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        assert!(tracker.relative(GAME, Pinned, now));
        let reused = Some(CursorWindow { hwnd: 1, pid: 77 });
        assert!(!tracker.relative(reused, Centered, now));
        assert!(!tracker.relative(OTHER, Visible, now));
        assert!(!tracker.relative(GAME, Centered, now + GAME_RETURN_WINDOW));
    }

    #[test]
    fn default_virtual_desktop_clip_is_not_game_confinement() {
        let monitor = RECT {
            left: -1920,
            top: 0,
            right: 0,
            bottom: 1080,
        };
        let full = RECT {
            right: 1920,
            ..monitor
        };
        assert!(!confined_to_client(&full, &full, (3840, 1080)));
        assert!(!confined_to_client(&monitor, &full, (3840, 1080)));
        assert!(confined_to_client(&monitor, &monitor, (3840, 1080)));
        assert!(!confined_to_client(&monitor, &monitor, (1920, 1080)));
    }

    #[test]
    fn off_output_does_not_override_confirmed_relative_capture() {
        for hardware in [true, false] {
            assert_eq!(
                visibility_for_output(false, true, hardware),
                CursorVisibility::Hidden
            );
            assert_eq!(
                visibility_for_output(false, false, hardware),
                CursorVisibility::Shown
            );
        }
    }

    #[test]
    fn touch_suppression_or_query_failure_cannot_start_mouse_capture() {
        use CursorSample::{Pinned, Uncertain};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        assert!(!tracker.relative(GAME, Uncertain, now));
        assert_eq!(
            visibility_for_output(true, false, false),
            CursorVisibility::InFrame
        );
        assert!(tracker.relative(GAME, Pinned, now));
        assert!(tracker.relative(GAME, Uncertain, now));
        assert_eq!(
            visibility_for_output(false, true, false),
            CursorVisibility::Hidden
        );
    }

    #[test]
    fn temporary_foreground_loss_preserves_lock_until_another_window_is_known() {
        use CursorSample::{Pinned, Uncertain, Visible};
        let mut tracker = HiddenCursorTracker::default();
        let now = Instant::now();
        assert!(tracker.relative(GAME, Pinned, now));
        assert!(tracker.relative(GAME, Visible, now));
        assert!(tracker.relative(None, Uncertain, now + CURSOR_VISIBLE_CONFIRM));
        assert!(tracker.relative(GAME, Visible, now + CURSOR_VISIBLE_CONFIRM));
        assert!(!tracker.relative(OTHER, Visible, now + CURSOR_VISIBLE_CONFIRM));
    }

    #[test]
    fn cursor_composition_failure_keeps_video_and_recovers_on_static_desktop() {
        use crate::host::capture::FrameSlot;
        let now = Instant::now();
        let base = |v| Arc::new(Frame::from_pixels(1, 1, vec![v; 4], now));
        let slot = FrameSlot::new();
        let mut retry_at = None;
        for n in 0..2 {
            let raw = base(n);
            let drawn = cursor_frame_or_base(&raw, &mut retry_at, now, || {
                assert_eq!(n, 0, "no repeated GPU attempts during backoff");
                anyhow::bail!("simulated cursor staging failure")
            });
            slot.publish(CaptureUpdate {
                frame: Some(raw.clone()),
                drawn: Some(drawn),
                ..Default::default()
            });
            for drawn in [false, true] {
                let (seq, got) = slot.try_newer(u64::from(n), drawn).unwrap();
                assert_eq!(seq, u64::from(n) + 1);
                assert!(Arc::ptr_eq(&got, &raw));
            }
        }
        let raw = slot.try_newer(0, false).unwrap().1;
        let composed = base(99);
        let deadline = retry_at.unwrap();
        let drawn = cursor_frame_or_base(&raw, &mut retry_at, deadline, || Ok(composed.clone()));
        slot.publish(CaptureUpdate {
            drawn: Some(drawn),
            ..Default::default()
        });
        assert!(retry_at.is_none());
        assert!(slot.try_newer(2, false).is_none());
        assert!(Arc::ptr_eq(&slot.try_newer(2, true).unwrap().1, &composed));
    }

    /// `w`×`h` 的测试画面：每个像素记着自己的坐标，每行末尾有 `pad` 字节填充（模拟 RowPitch）
    fn image(w: usize, h: usize, pad: usize) -> (Vec<u8>, usize) {
        let pitch = w * 4 + pad;
        let mut v = vec![0xEE; pitch * h];
        for y in 0..h {
            for x in 0..w {
                v[y * pitch + x * 4..][..4].copy_from_slice(&[x as u8, y as u8, 0x5A, 0xFF]);
            }
        }
        (v, pitch)
    }

    fn rotate(
        src: &[u8],
        w: usize,
        h: usize,
        pitch: usize,
        rot: Rotation,
    ) -> (Vec<u8>, usize, usize) {
        let (dw, dh) = rot.rotated_size(w as u32, h as u32);
        let mut dst = vec![0; dw as usize * dh as usize * 4];
        copy_rotated(src, w, h, pitch, rot, &mut dst);
        (dst, dw as usize, dh as usize)
    }

    /// 目标图 (x, y) 处的像素来自原图的哪个坐标
    fn from(img: &[u8], w: usize, x: usize, y: usize) -> (u8, u8) {
        let p = &img[(y * w + x) * 4..][..4];
        (p[0], p[1])
    }

    /// 与微软示例的对应关系一致：转 90° 时画面顺时针转，原图左下角到左上角；转 270° 逆时针转
    #[test]
    fn corners() {
        let (w, h) = (3, 2);
        let (src, pitch) = image(w, h, 8);

        let (d, dw, dh) = rotate(&src, w, h, pitch, Rotation::R90);
        assert_eq!((dw, dh), (2, 3));
        assert_eq!(from(&d, dw, 0, 0), (0, 1));
        assert_eq!(from(&d, dw, 1, 0), (0, 0));
        assert_eq!(from(&d, dw, 0, 2), (2, 1));

        let (d, dw, dh) = rotate(&src, w, h, pitch, Rotation::R270);
        assert_eq!((dw, dh), (2, 3));
        assert_eq!(from(&d, dw, 0, 0), (2, 0));
        assert_eq!(from(&d, dw, 1, 2), (0, 1));

        let (d, dw, dh) = rotate(&src, w, h, pitch, Rotation::R180);
        assert_eq!((dw, dh), (3, 2));
        assert_eq!(from(&d, dw, 0, 0), (2, 1));
        assert_eq!(from(&d, dw, 2, 1), (0, 0));

        let (d, ..) = rotate(&src, w, h, pitch, Rotation::None);
        let (tight, _) = image(w, h, 0);
        assert_eq!(d, tight);
    }

    /// 跨多个分块、宽高不是分块大小的整数倍：90° 再 270° 回到原图，90° 两次等于 180°
    #[test]
    fn round_trip() {
        let (w, h) = (77, 45);
        let (src, pitch) = image(w, h, 12);
        let (tight, _) = image(w, h, 0);

        let (r90, w90, h90) = rotate(&src, w, h, pitch, Rotation::R90);
        let (back, ..) = rotate(&r90, w90, h90, w90 * 4, Rotation::R270);
        assert_eq!(back, tight);

        let (twice, ..) = rotate(&r90, w90, h90, w90 * 4, Rotation::R90);
        let (r180, ..) = rotate(&src, w, h, pitch, Rotation::R180);
        assert_eq!(twice, r180);
    }

    /// GPU 上的画面按需读回：和每帧读回一样转成用户看到的方向；只读回一次，帧缓冲池复用纹理和读回的缓冲
    #[test]
    fn gpu_frames_read_back_on_demand() {
        let factory: IDXGIFactory1 = unsafe { CreateDXGIFactory1() }.unwrap();
        let Ok(adapter) = (unsafe { factory.EnumAdapters1(0) }) else {
            return;
        };
        let Ok((device, ctx, true)) = create_device(&adapter) else {
            println!("no D3D11 video support, skipping");
            return;
        };
        let source = Arc::new(D3dSource::new(device, ctx).unwrap());
        let (w, h) = (77usize, 45usize);
        let (img, _) = image(w, h, 0);
        let mut pool = FramePool::default();
        for rot in [
            Rotation::None,
            Rotation::R90,
            Rotation::R180,
            Rotation::R270,
        ] {
            let (fw, fh) = rot.rotated_size(w as u32, h as u32);
            let mut frame = pool.checkout_with(fw, fh, |g| g.reusable(&source, w as u32, h as u32));
            let f = Arc::get_mut(&mut frame).unwrap();
            if f.gpu.is_none() {
                f.gpu = Some(GpuFrame::new(source.clone(), w as u32, h as u32, rot).unwrap());
            }
            let g = f.gpu.as_mut().unwrap();
            g.rotation = rot;
            unsafe {
                source.ctx.UpdateSubresource(
                    &g.texture,
                    0,
                    None,
                    img.as_ptr().cast(),
                    (w * 4) as u32,
                    0,
                );
            }
            let first = frame.pixels().unwrap().as_ptr();
            let (want, ..) = rotate(&img, w, h, w * 4, rot);
            assert_eq!(frame.pixels().unwrap(), want, "{rot:?}");
            assert_eq!(frame.pixels().unwrap().as_ptr(), first, "read back twice");
            pool.keep(&frame);
        }
        // 池里只有一帧：同一个纹理一直在用
        assert_eq!(pool.frames.len(), 1);
    }

    /// 真的采集第 0 个显示器（要有桌面，光标在这块显示器上、显示着；不会动鼠标）：带光标的画面只在光标那一块
    /// 和原始画面不一样。`cargo test --lib live_pointer -- --ignored --nocapture`
    #[test]
    #[ignore]
    fn live_pointer() {
        let mut cap = DxgiCapturer::open(0).unwrap();
        let mut pool = FramePool::default();
        let deadline = Instant::now() + Duration::from_secs(3);
        let mut drawn = None;
        while Instant::now() < deadline {
            let u = cap
                .next(Duration::from_millis(100), &mut pool, true)
                .unwrap();
            if u.drawn.is_some() {
                drawn = u.drawn;
            }
            if drawn.is_some() && cap.pointer.visible && cap.pointer.bitmap.is_some() {
                break;
            }
        }
        let (Some(drawn), Some(bitmap)) = (drawn, cap.pointer.bitmap.clone()) else {
            println!("the pointer isn't visible on display 0, skipping");
            return;
        };
        let base = cap.last.clone().unwrap();
        let (w, h) = (base.width, base.height);
        let Some((x0, y0, x1, y1)) = overlay::bounds(&bitmap, cap.pointer.pos, (w, h)) else {
            println!("the pointer is off the picture, skipping");
            return;
        };
        println!(
            "{w}x{h} on the GPU: {}, pointer {:?} at {:?}",
            base.gpu.is_some(),
            bitmap.size(),
            cap.pointer.pos
        );
        let (a, b) = (base.pixels().unwrap(), drawn.pixels().unwrap());
        let mut inside = 0;
        for y in 0..h {
            for x in 0..w {
                let i = ((y * w + x) * 4) as usize;
                let differs = a[i..i + 3] != b[i..i + 3];
                if (x0..x1).contains(&x) && (y0..y1).contains(&y) {
                    inside += differs as u32;
                } else {
                    assert!(!differs, "({x}, {y}) is outside the pointer");
                }
            }
        }
        println!("{inside} pixels changed under the pointer");
        assert!(inside > 0, "the pointer was drawn");
    }

    /// [`Rotation::texel`] 和 [`copy_rotated`] 的对应关系一样
    #[test]
    fn texel_matches_copy_rotated() {
        let (w, h) = (7usize, 4usize);
        let (src, pitch) = image(w, h, 0);
        for rot in [
            Rotation::None,
            Rotation::R90,
            Rotation::R180,
            Rotation::R270,
        ] {
            let (d, dw, dh) = rotate(&src, w, h, pitch, rot);
            for y in 0..dh {
                for x in 0..dw {
                    let (tx, ty) = rot.texel((x as u32, y as u32), (dw as u32, dh as u32));
                    assert_eq!(
                        from(&d, dw, x, y),
                        (tx as u8, ty as u8),
                        "{rot:?} ({x}, {y})"
                    );
                }
            }
        }
    }

    /// 显卡上的画面画上光标：和先转成用户看到的方向、再在内存里画的一样（显示器转过方向也一样）；
    /// 原来的那一帧不动，光标一半在画面外也行
    #[test]
    fn pointer_drawn_on_the_gpu() {
        let factory: IDXGIFactory1 = unsafe { CreateDXGIFactory1() }.unwrap();
        let Ok(adapter) = (unsafe { factory.EnumAdapters1(0) }) else {
            return;
        };
        let Ok((device, ctx, true)) = create_device(&adapter) else {
            println!("no D3D11 video support, skipping");
            return;
        };
        let source = Arc::new(D3dSource::new(device, ctx).unwrap());
        let (w, h) = (77usize, 45usize);
        let (img, _) = image(w, h, 0);
        // 半透明的白、不透明的红、反色：5×3
        let mut bgrm = Vec::new();
        for i in 0..15 {
            bgrm.extend_from_slice(if i % 2 == 0 {
                &[0xFF, 0xFF, 0xFF, 0xFF]
            } else {
                &[0, 0, 0xFF, 0]
            });
        }
        let cursors = [
            CursorBitmap::Rgba {
                width: 4,
                height: 3,
                rgba: [[255, 255, 255, 128], [255, 0, 0, 255], [0, 0, 0, 0]]
                    .concat()
                    .repeat(4),
            },
            CursorBitmap::MaskedColor {
                width: 5,
                height: 3,
                bgrm,
            },
        ];
        let mut pool = FramePool::default();
        let mut staging = PointerStaging::default();
        for rot in [
            Rotation::None,
            Rotation::R90,
            Rotation::R180,
            Rotation::R270,
        ] {
            let (fw, fh) = rot.rotated_size(w as u32, h as u32);
            let mut gpu = GpuFrame::new(source.clone(), w as u32, h as u32, rot).unwrap();
            gpu.rotation = rot;
            unsafe {
                source.ctx.UpdateSubresource(
                    &gpu.texture,
                    0,
                    None,
                    img.as_ptr().cast(),
                    (w * 4) as u32,
                    0,
                );
            }
            let mut base = Frame::empty(fw, fh);
            base.gpu = Some(gpu.clone());
            let base = Arc::new(base);
            let (user, ..) = rotate(&img, w, h, w * 4, rot);
            for cursor in &cursors {
                for pos in [(10, 20), (-2, -1), (fw as i32 - 3, fh as i32 - 2)] {
                    let rect = overlay::bounds(cursor, pos, (fw, fh)).unwrap();
                    let drawn =
                        draw_on_gpu(&mut staging, &gpu, cursor, pos, rect, &mut pool).unwrap();
                    let mut want = user.clone();
                    overlay::draw(cursor, pos, (fw, fh), &mut want, |x, y| {
                        Some((y as usize * fw as usize + x as usize) * 4)
                    });
                    assert_ne!(want, user, "{rot:?} {pos:?}: the cursor is on the picture");
                    assert_eq!(drawn.pixels().unwrap(), want, "{rot:?} {pos:?}");
                    assert_eq!(
                        Frame::uncached(&base).pixels().unwrap(),
                        user,
                        "the base frame is untouched"
                    );
                }
            }
        }
    }
}
