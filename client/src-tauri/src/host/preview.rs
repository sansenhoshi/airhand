//! Cached system-wallpaper thumbnails. Never captures application windows.
use airhand_proto::presence::Preview;
use anyhow::{Result, bail};

pub fn permitted() -> bool {
    #[cfg(windows)]
    if !super::desktop::input_is_default() {
        return false;
    }
    !super::virtual_display::preview_blocked()
}
pub fn capture() -> Result<Preview> {
    if !permitted() {
        bail!("desktop preview unavailable");
    }
    let small = wallpaper()?.thumbnail(320, 180);
    let width = small.width() as u16;
    let height = small.height() as u16;
    let mut png = std::io::Cursor::new(Vec::new());
    small.write_to(&mut png, image::ImageFormat::Png)?;
    if !permitted() {
        bail!("desktop preview became unavailable");
    }
    let preview = Preview {
        width,
        height,
        captured_ms: airhand_link::presence::now_ms(),
        png: png.into_inner(),
    };
    airhand_link::presence::validate_preview(&preview)?;
    Ok(preview)
}

#[cfg(windows)]
fn wallpaper() -> Result<image::DynamicImage> {
    use std::os::windows::ffi::OsStringExt;
    use windows::Win32::UI::WindowsAndMessaging::{
        SystemParametersInfoW, SPI_GETDESKWALLPAPER, SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS,
    };
    // The installed host agent runs as SYSTEM on the interactive user's
    // desktop. Resolve that user's cached wallpaper instead of SYSTEM's profile.
    if crate::winsvc::is_agent() {
        use windows::Win32::{Foundation::{CloseHandle, HANDLE}, System::{
            Com::CoTaskMemFree,
            RemoteDesktop::{ProcessIdToSessionId, WTSQueryUserToken},
            Threading::GetCurrentProcessId,
        }, UI::Shell::{SHGetKnownFolderPath, FOLDERID_RoamingAppData, KF_FLAG_DEFAULT}};
        let path = unsafe {
            let mut session = 0;
            ProcessIdToSessionId(GetCurrentProcessId(), &mut session)?;
            let mut token = HANDLE::default();
            WTSQueryUserToken(session, &mut token)?;
            let folder = SHGetKnownFolderPath(&FOLDERID_RoamingAppData, KF_FLAG_DEFAULT, Some(token));
            let _ = CloseHandle(token);
            let folder = folder?;
            let path = folder.to_string().map(std::path::PathBuf::from);
            CoTaskMemFree(Some(folder.0.cast()));
            path?.join("Microsoft/Windows/Themes/TranscodedWallpaper")
        };
        return Ok(image::ImageReader::open(path)?.with_guessed_format()?.decode()?);
    }
    let mut path = vec![0u16; 32768];
    unsafe {
        SystemParametersInfoW(SPI_GETDESKWALLPAPER, path.len() as u32,
            Some(path.as_mut_ptr().cast()), SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS(0))?;
    }
    let end = path.iter().position(|&unit| unit == 0).unwrap_or(path.len());
    if end == 0 { bail!("system wallpaper is not configured"); }
    let path = std::path::PathBuf::from(std::ffi::OsString::from_wide(&path[..end]));
    // TranscodedWallpaper may have no filename extension, so inspect the bytes.
    Ok(image::ImageReader::open(path)?.with_guessed_format()?.decode()?)
}

#[cfg(not(windows))]
fn wallpaper() -> Result<image::DynamicImage> {
    bail!("system wallpaper preview is unavailable on this platform")
}
