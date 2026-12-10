//! Read-only live QQ/WeChat investigation. Never serializes clipboard contents.
use super::*;
#[cfg(test)]
use std::io::Write;
use windows::Win32::{
    Foundation::{ERROR_SUCCESS, GetLastError, HGLOBAL, SetLastError},
    Graphics::Gdi::{BITMAP, GetObjectW, HGDIOBJ},
    System::{
        DataExchange::*,
        Memory::{GlobalLock, GlobalSize, GlobalUnlock},
    },
    UI::WindowsAndMessaging::GetWindowThreadProcessId,
};

fn error(error: impl std::fmt::Display) -> serde_json::Value {
    serde_json::json!({"ok":false,"error":error.to_string()})
}

fn declared_dib_header_covers(prefix: &[u8], end: usize) -> bool {
    if prefix.len() < 4 || prefix.len() < end {
        return false;
    }
    let declared = u32::from_le_bytes(prefix[..4].try_into().unwrap()) as usize;
    matches!(declared, 12 | 40 | 52 | 56 | 108 | 124) && declared >= end
}

#[test]
fn metadata_never_interprets_pixels_after_a_short_dib_header() {
    let mut bytes = vec![0xabu8; 124];
    bytes[..4].copy_from_slice(&40u32.to_le_bytes());
    assert!(declared_dib_header_covers(&bytes, 40));
    assert!(!declared_dib_header_covers(&bytes, 124));
    bytes[..4].copy_from_slice(&12u32.to_le_bytes());
    assert!(declared_dib_header_covers(&bytes, 12));
    assert!(!declared_dib_header_covers(&bytes, 40));
    bytes[..4].copy_from_slice(&124u32.to_le_bytes());
    assert!(declared_dib_header_covers(&bytes, 124));
    assert!(!declared_dib_header_covers(&bytes[..40], 124));
}

fn metadata(read_data: bool) -> serde_json::Value {
    use serde_json::json;
    unsafe {
        let before = GetClipboardSequenceNumber();
        let owner = GetClipboardOwner().unwrap_or_default();
        let mut pid = 0;
        if !owner.is_invalid() {
            GetWindowThreadProcessId(owner, Some(&mut pid));
        }
        if let Err(e) = OpenClipboard(None) {
            return error(e);
        }
        struct Close;
        impl Drop for Close {
            fn drop(&mut self) {
                let _ = unsafe { CloseClipboard() };
            }
        }
        let _close = Close;
        let mut formats = Vec::new();
        let mut enumeration_error = None;
        let mut id = 0;
        for _ in 0..128 {
            SetLastError(ERROR_SUCCESS);
            id = EnumClipboardFormats(id);
            if id == 0 {
                let error = GetLastError();
                if error.0 != 0 {
                    enumeration_error = Some(format!("0x{:08X}", error.0));
                }
                break;
            }
            let mut name = [0u16; 256];
            let n = GetClipboardFormatNameW(id, &mut name) as usize;
            let name = if n > 0 {
                String::from_utf16_lossy(&name[..n])
            } else {
                match id {
                    1 => "CF_TEXT",
                    2 => "CF_BITMAP",
                    8 => "CF_DIB",
                    13 => "CF_UNICODETEXT",
                    15 => "CF_HDROP",
                    17 => "CF_DIBV5",
                    _ => "standard",
                }
                .into()
            };
            let mut value = json!({"id":id,"name":name});
            if read_data
                && (id == 2
                    || id == 8
                    || id == 17
                    || name == "PNG"
                    || name == "image/png"
                    || name == "image/bmp")
            {
                match GetClipboardData(id) {
                    Ok(handle) if id == 2 => {
                        let mut bitmap = BITMAP::default();
                        let got = GetObjectW(
                            HGDIOBJ(handle.0),
                            std::mem::size_of::<BITMAP>() as i32,
                            Some((&mut bitmap as *mut BITMAP).cast()),
                        );
                        value["bitmap"] = json!({"ok":got!=0,"width":bitmap.bmWidth,"height":bitmap.bmHeight,"bpp":bitmap.bmBitsPixel});
                    }
                    Ok(handle) => {
                        let mem = HGLOBAL(handle.0);
                        let size = GlobalSize(mem);
                        let pointer = GlobalLock(mem);
                        let mut payload = json!({"ok":!pointer.is_null(),"bytes":size});
                        if !pointer.is_null() {
                            let prefix =
                                std::slice::from_raw_parts(pointer.cast::<u8>(), size.min(124));
                            if (id == 8 || id == 17) && declared_dib_header_covers(prefix, 12) {
                                let declared = u32::from_le_bytes(prefix[..4].try_into().unwrap());
                                payload["headerBytes"] = json!(declared);
                                if declared == 12 {
                                    payload["width"] =
                                        json!(u16::from_le_bytes(prefix[4..6].try_into().unwrap()));
                                    payload["height"] =
                                        json!(u16::from_le_bytes(prefix[6..8].try_into().unwrap()));
                                    payload["bpp"] = json!(u16::from_le_bytes(
                                        prefix[10..12].try_into().unwrap()
                                    ));
                                }
                            }
                            if (id == 8 || id == 17) && declared_dib_header_covers(prefix, 40) {
                                payload["headerBytes"] =
                                    json!(u32::from_le_bytes(prefix[0..4].try_into().unwrap()));
                                payload["width"] =
                                    json!(i32::from_le_bytes(prefix[4..8].try_into().unwrap()));
                                payload["height"] =
                                    json!(i32::from_le_bytes(prefix[8..12].try_into().unwrap()));
                                payload["bpp"] =
                                    json!(u16::from_le_bytes(prefix[14..16].try_into().unwrap()));
                                if prefix.len() >= 40 {
                                    for (name, offset) in [
                                        ("compression", 16),
                                        ("imageBytes", 20),
                                        ("colorsUsed", 32),
                                    ] {
                                        payload[name] = json!(u32::from_le_bytes(
                                            prefix[offset..offset + 4].try_into().unwrap()
                                        ));
                                    }
                                }
                                if declared_dib_header_covers(prefix, 124) {
                                    for (name, offset) in [
                                        ("redMask", 40),
                                        ("greenMask", 44),
                                        ("blueMask", 48),
                                        ("alphaMask", 52),
                                        ("colorSpace", 56),
                                        ("profileOffset", 112),
                                        ("profileBytes", 116),
                                    ] {
                                        payload[name] = json!(format!(
                                            "0x{:08X}",
                                            u32::from_le_bytes(
                                                prefix[offset..offset + 4].try_into().unwrap()
                                            )
                                        ));
                                    }
                                }
                            }
                            if prefix.len() >= 24 && prefix[..8] == *b"\x89PNG\r\n\x1a\n" {
                                payload["pngWidth"] =
                                    json!(u32::from_be_bytes(prefix[16..20].try_into().unwrap()));
                                payload["pngHeight"] =
                                    json!(u32::from_be_bytes(prefix[20..24].try_into().unwrap()));
                            }
                            let _ = GlobalUnlock(mem);
                        }
                        value["data"] = payload;
                    }
                    Err(e) => value["data"] = error(e),
                }
            }
            formats.push(value);
        }
        json!({"ok":enumeration_error.is_none(),"enumerationError":enumeration_error,"nativeSequence":before,"ownerPid":pid,"ownerWindow":owner.0 as usize,"formats":formats})
    }
}

fn sample(phase: &str, started: Instant) -> serde_json::Value {
    use serde_json::json;
    let before = metadata(false);
    let ours = crate::clipfiles::is_ours();
    let at = Instant::now();
    let legacy = match with_clipboard(|clipboard| clipboard.get_image()) {
        Ok(image) => {
            json!({"ok":true,"width":image.width,"height":image.height,"rgbaBytes":image.bytes.len(),"elapsedMs":at.elapsed().as_millis()})
        }
        Err(e) => error(e),
    };
    let at = Instant::now();
    let local = match read_local_clip() {
        Ok(Some(Clip::Image(png))) => {
            json!({"kind":"image","bytes":png.len(),"elapsedMs":at.elapsed().as_millis()})
        }
        Ok(Some(Clip::Text(text))) => json!({"kind":"text","characters":text.chars().count()}),
        Ok(Some(Clip::Files(paths))) => json!({"kind":"files","count":paths.len()}),
        Ok(None) => json!({"kind":"empty"}),
        Err(e) => error(e),
    };
    let candidate = match super::windows_image::read() {
        Ok(report) => {
            json!({"status":if report.image.is_some(){"decoded"}else if report.attempts.is_empty(){"no-supported-image-format"}else{"all-image-reads-failed"},"selected":report.selected,"attempts":report.attempts,
            "image":report.image.map(|image|json!({"width":image.width,"height":image.height,"rgbaBytes":image.rgba.len(),"container":image.container}))})
        }
        Err(e) => error(e),
    };
    json!({"phase":phase,"elapsedMs":started.elapsed().as_millis(),"before":before,"airhandFilesMarker":ours,"legacyArboard":legacy,"currentReader":local,"candidateReader":candidate,"after":metadata(true)})
}

#[cfg_attr(not(feature = "clipboard-diagnostics"), allow(dead_code))]
pub(super) fn snapshot(read: bool) -> serde_json::Value {
    if read {
        sample("manual-read", Instant::now())
    } else {
        serde_json::json!({"phase":"formats-only","metadata":metadata(false),"airhandFilesMarker":crate::clipfiles::is_ours()})
    }
}

#[tokio::test(flavor = "multi_thread")]
#[ignore = "read-only live image proof; AIRHAND_CLIPBOARD_LIVE_TEST=1 required"]
async fn live_image_reaches_session_poll_without_history_or_paste() {
    assert_eq!(
        std::env::var("AIRHAND_CLIPBOARD_LIVE_TEST").as_deref(),
        Ok("1")
    );
    let expected = super::windows_image::read()
        .unwrap()
        .image
        .expect("current clipboard must contain an image");
    let sequence = unsafe { GetClipboardSequenceNumber() };
    let legacy = with_clipboard(|clipboard| clipboard.get_image())
        .map(|_| "decoded".to_owned())
        .unwrap_or_else(|error| error.to_string());
    let mut sync = ClipSync::new();
    airhand_link::controller::ClipboardSync::refresh(&mut sync);
    let actual = tokio::time::timeout(Duration::from_secs(10), async {
        loop {
            if let Some(clip) = sync.poll() {
                break clip;
            }
            tokio::time::sleep(Duration::from_millis(40)).await;
        }
    })
    .await
    .expect("image was not returned by the real session poll");
    let Clip::Image(png) = actual else {
        panic!("image was classified as another clipboard kind");
    };
    let decoded = decode_image(&png).unwrap();
    let expected_rgba = if let Some(exp_png) = &expected.png {
        decode_image(exp_png).unwrap().bytes.into_owned()
    } else {
        expected.rgba
    };
    assert!(
        decoded.bytes.as_ref() == expected_rgba.as_slice(),
        "PNG pixels differ from native read"
    );
    assert_eq!(
        unsafe { GetClipboardSequenceNumber() },
        sequence,
        "clipboard changed during proof; resample explicitly"
    );
    eprintln!(
        "{}",
        serde_json::json!({"nativeSequence":sequence,"legacyReader":legacy,"sessionPoll":"image","pngBytes":png.len(),"width":decoded.width,"height":decoded.height,"pixelsMatchNativeRead":true,"clipboardWritten":false,"historyOpened":false,"pasteGenerated":false})
    );
}

#[test]
#[ignore = "live read-only metadata probe; requires AIRHAND_CLIPBOARD_PROBE_DIR"]
fn live_qq_wechat_clipboard_probe() {
    let dir = std::path::PathBuf::from(
        std::env::var_os("AIRHAND_CLIPBOARD_PROBE_DIR").expect("probe directory"),
    );
    std::fs::create_dir_all(&dir).unwrap();
    let started = Instant::now();
    let mut seen = String::new();
    let initial = metadata(false);
    let plain_text_only = initial["formats"].as_array().is_some_and(|formats| {
        formats
            .iter()
            .all(|f| matches!(f["id"].as_u64(), Some(1 | 7 | 13 | 16)))
    });
    // Keep a plain-text original in memory only; never write it to a log/file.
    let original = plain_text_only.then(|| get_text().ok()).flatten();
    let original_image = if original.is_none() {
        with_clipboard(|clipboard| clipboard.get_image()).ok()
    } else {
        None
    };
    let mut last_sample_sequence = None;
    let mut log = std::fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(dir.join("events.jsonl"))
        .unwrap();
    writeln!(log,"{}",serde_json::json!({"phase":"ready","metadata":initial,"canRestoreOriginalText":original.is_some(),"canRestoreOriginalImage":original_image.is_some()})).unwrap();
    log.flush().unwrap();
    // A request file triggers one sample. No key presses, clipboard history, or writes.
    while started.elapsed() < Duration::from_secs(900) {
        if let Ok(request) = std::fs::read_to_string(dir.join("request.txt")) {
            if request != seen {
                seen = request.clone();
                let phase = request.trim();
                if phase == "stop" {
                    break;
                }
                if phase == "restore-and-stop" {
                    let unchanged =
                        last_sample_sequence == Some(unsafe { GetClipboardSequenceNumber() });
                    let restored = unchanged
                        && if let Some(text) = &original {
                            set_text(text).is_ok()
                        } else if let Some(image) = &original_image {
                            with_clipboard(|clipboard| clipboard.set_image(image.clone())).is_ok()
                        } else {
                            false
                        };
                    writeln!(log,"{}",serde_json::json!({"phase":"restore","originalRestored":restored,"clipboardUnchangedSinceLastSample":unchanged})).unwrap();
                    log.flush().unwrap();
                    break;
                }
                let result = sample(phase, started);
                last_sample_sequence = Some(unsafe { GetClipboardSequenceNumber() });
                writeln!(log, "{result}").unwrap();
                log.flush().unwrap();
                eprintln!("clipboard diagnostic phase={phase} recorded");
            }
        }
        std::thread::sleep(Duration::from_millis(100));
    }
}
