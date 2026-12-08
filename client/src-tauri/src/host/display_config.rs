//! 被控端显示器的系统输出分辨率与 DPI 缩放查询、动态修改及远控结束自动恢复。
//!
//! * **不落盘修改分辨率**：Windows 上使用 `ChangeDisplaySettingsExW(..., CDS_TYPE(0), ...)` 仅在当前内存会话中动态切换分辨率，
//!   绝不带 `CDS_UPDATEREGISTRY` 写进系统显示数据库，因此即使断电或进程崩溃重启也不会永久改变用户显示器的分辨率；
//! * **每显示器 DPI 缩放**：通过 Windows CCD 的 `DisplayConfigGetDeviceInfo` / `DisplayConfigSetDeviceInfo`（`-3` / `-4`）
//!   读取系统推荐缩放、支持档位并实时生效；当被控端以 `--agent`（SYSTEM 身份）运行在控制台会话时，临时模拟当前交互登录用户令牌，
//!   确保读写的是实际登录用户的缩放设置；
//! * **远控结束自动还原**：首次修改某块显示器前记录其原始分辨率和原始缩放百分比；控制端选“跟随被控端”或最后一个远控会话结束
//!   （[`super::ending`]）时自动恢复原样。

use airhand_proto::session::DisplayInfo;
#[cfg(not(windows))]
use airhand_proto::session::DisplayResolution;
use anyhow::Result;

#[cfg(windows)]
pub const WINDOWS_DPI_SCALES: [u16; 12] =
    [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];

/// 将 `min_scale_rel` / `cur_scale_rel` / `max_scale_rel`（相对于系统推荐档位的偏移）换算为 `(当前%, 推荐%, 可选列表)`
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn parse_dpi_ladder(
    min_rel: i32,
    cur_rel: i32,
    max_rel: i32,
) -> Option<(u16, u16, Vec<u16>)> {
    const SCALES: [u16; 12] = [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];
    if min_rel > 0 {
        return None;
    }
    let rec_idx = (-min_rel) as usize;
    if rec_idx >= SCALES.len() {
        return None;
    }
    let max_idx = (rec_idx as i32 + max_rel).clamp(0, SCALES.len() as i32 - 1) as usize;
    let cur_idx = (rec_idx as i32 + cur_rel).clamp(0, max_idx as i32) as usize;
    Some((
        SCALES[cur_idx],
        SCALES[rec_idx],
        SCALES[..=max_idx].to_vec(),
    ))
}

#[cfg(windows)]
mod imp {
    use std::collections::HashMap;
    use std::sync::{LazyLock, Mutex};

    use airhand_proto::session::{DisplayInfo, DisplayResolution};
    use anyhow::{Context, Result, ensure};
    use tracing::{info, warn};
    use windows::Win32::Devices::Display::{
        DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
        DISPLAYCONFIG_DEVICE_INFO_HEADER, DISPLAYCONFIG_DEVICE_INFO_TYPE, DISPLAYCONFIG_PATH_INFO,
        DISPLAYCONFIG_SOURCE_DEVICE_NAME, DISPLAYCONFIG_TARGET_DEVICE_NAME,
        DisplayConfigGetDeviceInfo, DisplayConfigSetDeviceInfo, GetDisplayConfigBufferSizes,
        QDC_ONLY_ACTIVE_PATHS, QueryDisplayConfig,
    };
    use windows::Win32::Foundation::{CloseHandle, ERROR_INSUFFICIENT_BUFFER, HANDLE, LUID};
    use windows::Win32::Graphics::Gdi::{
        CDS_TYPE, ChangeDisplaySettingsExW, DEVMODEW, DISP_CHANGE_SUCCESSFUL,
        DISPLAYCONFIG_PATH_ACTIVE, DM_DISPLAYFREQUENCY, DM_PELSHEIGHT, DM_PELSWIDTH,
        ENUM_CURRENT_SETTINGS, ENUM_DISPLAY_SETTINGS_FLAGS, ENUM_DISPLAY_SETTINGS_MODE,
        EnumDisplaySettingsExW, EnumDisplaySettingsW,
    };
    use windows::Win32::Security::{ImpersonateLoggedOnUser, RevertToSelf};
    use windows::Win32::System::RemoteDesktop::{ProcessIdToSessionId, WTSQueryUserToken};
    use windows::Win32::System::Threading::GetCurrentProcessId;
    use windows::core::HSTRING;

    use super::{WINDOWS_DPI_SCALES, parse_dpi_ladder};

    #[derive(Debug, Default, Clone)]
    struct SavedDisplayState {
        original_resolution: Option<(u32, u32, u32)>,
        original_scale_percent: Option<u16>,
    }

    impl SavedDisplayState {
        fn is_empty(&self) -> bool {
            self.original_resolution.is_none() && self.original_scale_percent.is_none()
        }
    }

    static APPLY_LOCK: Mutex<()> = Mutex::new(());
    static OVERRIDES: LazyLock<Mutex<HashMap<String, SavedDisplayState>>> =
        LazyLock::new(Mutex::default);

    #[repr(C)]
    struct DisplayConfigSourceDpiScaleGet {
        header: DISPLAYCONFIG_DEVICE_INFO_HEADER,
        min_scale_rel: i32,
        cur_scale_rel: i32,
        max_scale_rel: i32,
    }

    #[repr(C)]
    struct DisplayConfigSourceDpiScaleSet {
        header: DISPLAYCONFIG_DEVICE_INFO_HEADER,
        scale_rel: i32,
    }

    #[derive(Clone)]
    struct CcdSourceInfo {
        source_adapter: LUID,
        source_id: u32,
        label: String,
    }

    struct ImpersonationGuard {
        token: Option<HANDLE>,
        impersonating: bool,
    }

    impl ImpersonationGuard {
        fn enter_if_agent() -> Self {
            if !crate::winsvc::is_agent() {
                return Self {
                    token: None,
                    impersonating: false,
                };
            }
            unsafe {
                let mut session = 0u32;
                if ProcessIdToSessionId(GetCurrentProcessId(), &mut session).is_err() {
                    return Self {
                        token: None,
                        impersonating: false,
                    };
                }
                let mut token = HANDLE::default();
                if WTSQueryUserToken(session, &mut token).is_err() {
                    return Self {
                        token: None,
                        impersonating: false,
                    };
                }
                let impersonating = ImpersonateLoggedOnUser(token).is_ok();
                Self {
                    token: Some(token),
                    impersonating,
                }
            }
        }
    }

    impl Drop for ImpersonationGuard {
        fn drop(&mut self) {
            unsafe {
                if self.impersonating {
                    let _ = RevertToSelf();
                }
                if let Some(token) = self.token.take() {
                    let _ = CloseHandle(token);
                }
            }
        }
    }

    fn wide_str(w: &[u16]) -> String {
        let len = w.iter().position(|&c| c == 0).unwrap_or(w.len());
        String::from_utf16_lossy(&w[..len]).trim().to_string()
    }

    fn active_paths() -> Result<Vec<DISPLAYCONFIG_PATH_INFO>> {
        loop {
            let (mut np, mut nm) = (0u32, 0u32);
            unsafe { GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &mut np, &mut nm) }
                .ok()
                .context("GetDisplayConfigBufferSizes")?;
            let mut paths = vec![DISPLAYCONFIG_PATH_INFO::default(); np as usize];
            let mut modes = vec![Default::default(); nm as usize];
            let r = unsafe {
                QueryDisplayConfig(
                    QDC_ONLY_ACTIVE_PATHS,
                    &mut np,
                    paths.as_mut_ptr(),
                    &mut nm,
                    modes.as_mut_ptr(),
                    None,
                )
            };
            if r == ERROR_INSUFFICIENT_BUFFER {
                continue;
            }
            r.ok().context("QueryDisplayConfig")?;
            paths.truncate(np as usize);
            paths.retain(|p| p.flags & DISPLAYCONFIG_PATH_ACTIVE != 0);
            return Ok(paths);
        }
    }

    fn query_ccd_sources() -> HashMap<String, CcdSourceInfo> {
        let Ok(paths) = active_paths() else {
            return HashMap::new();
        };
        let mut map = HashMap::new();
        for p in paths {
            let mut src = DISPLAYCONFIG_SOURCE_DEVICE_NAME::default();
            src.header.r#type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
            src.header.size = size_of::<DISPLAYCONFIG_SOURCE_DEVICE_NAME>() as u32;
            src.header.adapterId = p.sourceInfo.adapterId;
            src.header.id = p.sourceInfo.id;
            if unsafe { DisplayConfigGetDeviceInfo(&mut src.header) } != 0 {
                continue;
            }
            let gdi = wide_str(&src.viewGdiDeviceName)
                .trim_start_matches(r"\\.\")
                .to_string();
            if gdi.is_empty() || map.contains_key(&gdi) {
                continue;
            }
            let mut target = DISPLAYCONFIG_TARGET_DEVICE_NAME::default();
            target.header.r#type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
            target.header.size = size_of::<DISPLAYCONFIG_TARGET_DEVICE_NAME>() as u32;
            target.header.adapterId = p.targetInfo.adapterId;
            target.header.id = p.targetInfo.id;
            let mut label = String::new();
            if unsafe { DisplayConfigGetDeviceInfo(&mut target.header) } == 0 {
                label = wide_str(&target.monitorFriendlyDeviceName);
                if label.is_empty() {
                    let path = wide_str(&target.monitorDevicePath).to_ascii_uppercase();
                    if path.contains("AIRHANDVIRTUALDISPLAY") || path.contains("MTTVDD") {
                        label = "虚拟显示器".into();
                    }
                }
            }
            map.insert(
                gdi,
                CcdSourceInfo {
                    source_adapter: p.sourceInfo.adapterId,
                    source_id: p.sourceInfo.id,
                    label,
                },
            );
        }
        map
    }

    fn raw_dpi_scale(adapter: LUID, source_id: u32) -> Option<(i32, i32, i32)> {
        let mut pkt = DisplayConfigSourceDpiScaleGet {
            header: DISPLAYCONFIG_DEVICE_INFO_HEADER {
                r#type: DISPLAYCONFIG_DEVICE_INFO_TYPE(-3),
                size: size_of::<DisplayConfigSourceDpiScaleGet>() as u32,
                adapterId: adapter,
                id: source_id,
            },
            min_scale_rel: 0,
            cur_scale_rel: 0,
            max_scale_rel: 0,
        };
        let r = unsafe { DisplayConfigGetDeviceInfo(&mut pkt.header) };
        (r == 0).then_some((pkt.min_scale_rel, pkt.cur_scale_rel, pkt.max_scale_rel))
    }

    fn get_dpi_scale(adapter: LUID, source_id: u32) -> Option<(u16, u16, Vec<u16>)> {
        let (min_rel, cur_rel, max_rel) = raw_dpi_scale(adapter, source_id)?;
        parse_dpi_ladder(min_rel, cur_rel, max_rel)
    }

    fn set_dpi_scale(adapter: LUID, source_id: u32, target_percent: u16) -> Result<()> {
        let (min_rel, _cur_rel, max_rel) = raw_dpi_scale(adapter, source_id)
            .context("unable to read current monitor DPI scale")?;
        ensure!(min_rel <= 0, "invalid monitor DPI scale baseline");
        let rec_idx = (-min_rel) as usize;
        ensure!(
            rec_idx < WINDOWS_DPI_SCALES.len(),
            "monitor DPI baseline out of range"
        );
        let max_idx =
            (rec_idx as i32 + max_rel).clamp(0, WINDOWS_DPI_SCALES.len() as i32 - 1) as usize;
        let target_idx = WINDOWS_DPI_SCALES[..=max_idx]
            .iter()
            .position(|&s| s == target_percent)
            .with_context(|| format!("unsupported DPI scale {target_percent}%"))?;
        let pkt = DisplayConfigSourceDpiScaleSet {
            header: DISPLAYCONFIG_DEVICE_INFO_HEADER {
                r#type: DISPLAYCONFIG_DEVICE_INFO_TYPE(-4),
                size: size_of::<DisplayConfigSourceDpiScaleSet>() as u32,
                adapterId: adapter,
                id: source_id,
            },
            scale_rel: target_idx as i32 - rec_idx as i32,
        };
        let r = unsafe { DisplayConfigSetDeviceInfo(&pkt.header) };
        ensure!(r == 0, "DisplayConfigSetDeviceInfo(DPI) failed ({r})");
        Ok(())
    }

    fn enumerate_resolutions(
        gdi_name: &str,
        current_w: u32,
        current_h: u32,
        native: DisplayResolution,
    ) -> Vec<DisplayResolution> {
        let full = HSTRING::from(format!(r"\\.\{gdi_name}"));
        let landscape = current_w >= current_h;
        let mut modes = Vec::new();
        let mut i = 0u32;
        loop {
            let mut dm = DEVMODEW {
                dmSize: size_of::<DEVMODEW>() as u16,
                ..Default::default()
            };
            let ok = unsafe {
                EnumDisplaySettingsExW(
                    &full,
                    ENUM_DISPLAY_SETTINGS_MODE(i),
                    &mut dm,
                    ENUM_DISPLAY_SETTINGS_FLAGS(0),
                )
            }
            .as_bool();
            if !ok {
                break;
            }
            i += 1;
            let (w, h) = (dm.dmPelsWidth, dm.dmPelsHeight);
            if w >= 800 && h >= 600 && (w >= h) == landscape {
                modes.push(DisplayResolution {
                    width: w,
                    height: h,
                });
            }
        }
        if current_w > 0 && current_h > 0 {
            modes.push(DisplayResolution {
                width: current_w,
                height: current_h,
            });
        }
        if native.width > 0 && native.height > 0 {
            modes.push(native);
        }
        modes.sort_by(|a, b| {
            let area_a = a.width as u64 * a.height as u64;
            let area_b = b.width as u64 * b.height as u64;
            (area_b, b.width, b.height).cmp(&(area_a, a.width, a.height))
        });
        modes.dedup();
        modes
    }

    fn current_devmode(full_device: &HSTRING) -> Result<DEVMODEW> {
        let mut dm = DEVMODEW {
            dmSize: size_of::<DEVMODEW>() as u16,
            ..Default::default()
        };
        let ok = unsafe { EnumDisplaySettingsW(full_device, ENUM_CURRENT_SETTINGS, &mut dm) }
            .as_bool();
        ensure!(ok, "EnumDisplaySettingsW(ENUM_CURRENT_SETTINGS) failed");
        Ok(dm)
    }

    fn apply_resolution(full_device: &HSTRING, width: u32, height: u32, preferred_hz: Option<u32>) -> Result<()> {
        let mut dm = DEVMODEW {
            dmSize: size_of::<DEVMODEW>() as u16,
            dmPelsWidth: width,
            dmPelsHeight: height,
            dmFields: DM_PELSWIDTH | DM_PELSHEIGHT,
            ..Default::default()
        };
        if let Some(hz) = preferred_hz.filter(|&hz| hz > 1) {
            dm.dmDisplayFrequency = hz;
            dm.dmFields |= DM_DISPLAYFREQUENCY;
            let r = unsafe {
                ChangeDisplaySettingsExW(full_device, Some(&dm), None, CDS_TYPE(0), None)
            };
            if r == DISP_CHANGE_SUCCESSFUL {
                return Ok(());
            }
            dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT;
        }
        let r =
            unsafe { ChangeDisplaySettingsExW(full_device, Some(&dm), None, CDS_TYPE(0), None) };
        ensure!(
            r == DISP_CHANGE_SUCCESSFUL,
            "ChangeDisplaySettingsExW({width}x{height}) failed ({})",
            r.0
        );
        Ok(())
    }

    pub fn enrich(displays: &mut [DisplayInfo]) {
        if displays.is_empty() {
            return;
        }
        let ccd = query_ccd_sources();
        let saved = OVERRIDES.lock().unwrap().clone();
        let _user = ImpersonationGuard::enter_if_agent();
        for d in displays.iter_mut() {
            let native = saved
                .get(&d.name)
                .and_then(|s| s.original_resolution)
                .map(|(w, h, _)| DisplayResolution {
                    width: w,
                    height: h,
                })
                .unwrap_or(DisplayResolution {
                    width: d.width,
                    height: d.height,
                });
            d.native_mode = Some(native);
            d.modes = enumerate_resolutions(&d.name, d.width, d.height, native);
            if let Some(info) = ccd.get(&d.name) {
                d.label = info.label.clone();
                if let Some((cur, rec, scales)) =
                    get_dpi_scale(info.source_adapter, info.source_id)
                {
                    d.scale_percent = cur;
                    d.recommended_scale_percent = rec;
                    d.scales = scales;
                }
            }
        }
    }

    pub fn configure(
        index: u8,
        width: Option<u32>,
        height: Option<u32>,
        scale_percent: Option<u16>,
    ) -> Result<()> {
        #[cfg(feature = "winui-host")]
        ensure!(
            !crate::windows_client::isolated_mode(),
            "isolated validation cannot modify host display settings"
        );
        let _serial = APPLY_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        super::super::dpi_aware(|| {
            crate::host::desktop::follow();
            let list = crate::host::capture::raw_displays();
            let target = list
                .get(index as usize)
                .with_context(|| format!("display {index} does not exist"))?;
            let gdi_name = target.name.clone();
            ensure!(!gdi_name.is_empty(), "display device name is empty");
            let full = HSTRING::from(format!(r"\\.\{gdi_name}"));
            let mut changed = false;

            if let (Some(w), Some(h)) = (width, height) {
                let cur = current_devmode(&full)?;
                if w == 0 && h == 0 {
                    let orig = OVERRIDES
                        .lock()
                        .unwrap()
                        .get(&gdi_name)
                        .and_then(|s| s.original_resolution);
                    if let Some((ow, oh, ohz)) = orig {
                        if (cur.dmPelsWidth, cur.dmPelsHeight) != (ow, oh) {
                            info!(display = %gdi_name, ow, oh, "restoring host display resolution");
                            apply_resolution(&full, ow, oh, Some(ohz))?;
                            changed = true;
                        }
                        let mut map = OVERRIDES.lock().unwrap();
                        if let Some(entry) = map.get_mut(&gdi_name) {
                            entry.original_resolution = None;
                            if entry.is_empty() {
                                map.remove(&gdi_name);
                            }
                        }
                    }
                } else {
                    ensure!(
                        (640..=16384).contains(&w) && (480..=16384).contains(&h),
                        "requested display resolution {w}x{h} is out of bounds"
                    );
                    if (cur.dmPelsWidth, cur.dmPelsHeight) != (w, h) {
                        {
                            let mut map = OVERRIDES.lock().unwrap();
                            let entry = map.entry(gdi_name.clone()).or_default();
                            if entry.original_resolution.is_none() {
                                entry.original_resolution = Some((
                                    cur.dmPelsWidth,
                                    cur.dmPelsHeight,
                                    cur.dmDisplayFrequency,
                                ));
                            }
                        }
                        info!(display = %gdi_name, w, h, "applying remote display resolution");
                        apply_resolution(&full, w, h, Some(cur.dmDisplayFrequency))?;
                        changed = true;
                    }
                    let mut map = OVERRIDES.lock().unwrap();
                    if let Some(entry) = map.get_mut(&gdi_name)
                        && entry
                            .original_resolution
                            .is_some_and(|(ow, oh, _)| (ow, oh) == (w, h))
                    {
                        entry.original_resolution = None;
                        if entry.is_empty() {
                            map.remove(&gdi_name);
                        }
                    }
                }
            }

            if let Some(target_scale) = scale_percent {
                let ccd = query_ccd_sources();
                let info = ccd
                    .get(&gdi_name)
                    .with_context(|| format!("active display source {gdi_name} not found"))?;
                let _user = ImpersonationGuard::enter_if_agent();
                let (cur_scale, _, _) = get_dpi_scale(info.source_adapter, info.source_id)
                    .context("monitor DPI scale is unavailable")?;
                if target_scale == 0 {
                    let orig = OVERRIDES
                        .lock()
                        .unwrap()
                        .get(&gdi_name)
                        .and_then(|s| s.original_scale_percent);
                    if let Some(orig_scale) = orig {
                        if cur_scale != orig_scale {
                            info!(display = %gdi_name, orig_scale, "restoring host display DPI scale");
                            set_dpi_scale(info.source_adapter, info.source_id, orig_scale)?;
                            changed = true;
                        }
                        let mut map = OVERRIDES.lock().unwrap();
                        if let Some(entry) = map.get_mut(&gdi_name) {
                            entry.original_scale_percent = None;
                            if entry.is_empty() {
                                map.remove(&gdi_name);
                            }
                        }
                    }
                } else {
                    if cur_scale != target_scale {
                        {
                            let mut map = OVERRIDES.lock().unwrap();
                            let entry = map.entry(gdi_name.clone()).or_default();
                            if entry.original_scale_percent.is_none() {
                                entry.original_scale_percent = Some(cur_scale);
                            }
                        }
                        info!(display = %gdi_name, target_scale, "applying remote display DPI scale");
                        set_dpi_scale(info.source_adapter, info.source_id, target_scale)?;
                        changed = true;
                    }
                    let mut map = OVERRIDES.lock().unwrap();
                    if let Some(entry) = map.get_mut(&gdi_name)
                        && entry.original_scale_percent == Some(target_scale)
                    {
                        entry.original_scale_percent = None;
                        if entry.is_empty() {
                            map.remove(&gdi_name);
                        }
                    }
                }
            }

            if changed {
                crate::host::virtual_display::notify_displays_changed();
            }
            Ok(())
        })
    }

    pub fn restore_all() {
        #[cfg(feature = "winui-host")]
        if crate::windows_client::isolated_mode() {
            return;
        }
        if cfg!(test) {
            return;
        }
        let _serial = APPLY_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let pending: HashMap<String, SavedDisplayState> =
            std::mem::take(&mut *OVERRIDES.lock().unwrap());
        if pending.is_empty() {
            return;
        }
        super::super::dpi_aware(|| {
            crate::host::desktop::follow();
            let mut changed = false;
            for (gdi_name, saved) in &pending {
                if let Some((ow, oh, ohz)) = saved.original_resolution {
                    let full = HSTRING::from(format!(r"\\.\{gdi_name}"));
                    info!(display = %gdi_name, ow, oh, "restoring display resolution at session end");
                    match apply_resolution(&full, ow, oh, Some(ohz)) {
                        Ok(()) => changed = true,
                        Err(e) => warn!(display = %gdi_name, "failed to restore display resolution: {e:#}"),
                    }
                }
            }
            let ccd = query_ccd_sources();
            let _user = ImpersonationGuard::enter_if_agent();
            for (gdi_name, saved) in &pending {
                if let Some(orig_scale) = saved.original_scale_percent
                    && let Some(info) = ccd.get(gdi_name)
                {
                    info!(display = %gdi_name, orig_scale, "restoring display DPI scale at session end");
                    match set_dpi_scale(info.source_adapter, info.source_id, orig_scale) {
                        Ok(()) => changed = true,
                        Err(e) => warn!(display = %gdi_name, "failed to restore display DPI scale: {e:#}"),
                    }
                }
            }
            if changed {
                crate::host::virtual_display::notify_displays_changed();
            }
        });
    }
}

pub fn enrich(displays: &mut [DisplayInfo]) {
    #[cfg(windows)]
    imp::enrich(displays);
    #[cfg(not(windows))]
    for d in displays {
        if d.native_mode.is_none() && d.width > 0 && d.height > 0 {
            d.native_mode = Some(DisplayResolution {
                width: d.width,
                height: d.height,
            });
        }
    }
}

pub fn configure(
    index: u8,
    width: Option<u32>,
    height: Option<u32>,
    scale_percent: Option<u16>,
) -> Result<()> {
    #[cfg(windows)]
    {
        imp::configure(index, width, height, scale_percent)
    }
    #[cfg(not(windows))]
    {
        let _ = (index, width, height, scale_percent);
        Ok(())
    }
}

pub fn restore_all() {
    #[cfg(windows)]
    imp::restore_all();
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dpi_ladder_maps_relative_offsets_to_percentages() {
        // 推荐 125%（index 1）：min = -1（100%），cur = 0（125%），max = 3（200%）
        let (cur, rec, list) = parse_dpi_ladder(-1, 0, 3).unwrap();
        assert_eq!(cur, 125);
        assert_eq!(rec, 125);
        assert_eq!(list, vec![100, 125, 150, 175, 200]);

        // 推荐 150%（index 2），当前选了 100%（cur = -2），最高到 250%（max = 4 -> index 6）
        let (cur, rec, list) = parse_dpi_ladder(-2, -2, 4).unwrap();
        assert_eq!(cur, 100);
        assert_eq!(rec, 150);
        assert_eq!(list, vec![100, 125, 150, 175, 200, 225, 250]);

        // 非法的正数 min_rel 拒绝
        assert!(parse_dpi_ladder(1, 0, 2).is_none());
    }
}
