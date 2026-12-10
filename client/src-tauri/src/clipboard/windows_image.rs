//! Windows image reader. Keep format failures visible,
//! continue through alternatives, and never infer an encoding from a save suffix.
use image::ImageDecoder;
use serde::Serialize;
use std::io::Cursor;
use std::time::Instant;
use windows::{
    Win32::{
        Foundation::{ERROR_SUCCESS, GetLastError, HGLOBAL, RPC_E_CHANGED_MODE, SetLastError},
        Graphics::{
            Gdi::{HBITMAP, HPALETTE},
            Imaging::*,
        },
        System::{
            Com::{
                CLSCTX_INPROC_SERVER, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx,
                CoUninitialize,
            },
            DataExchange::*,
            Memory::{GlobalLock, GlobalSize, GlobalUnlock},
        },
    },
    core::Interface,
};

const MAX_PIXELS: u64 = 16_777_216;
const MAX_SOURCE: usize = MAX_PIXELS as usize * 4 + 1024 * 1024;
pub(super) struct Pixels {
    pub width: u32,
    pub height: u32,
    pub rgba: Vec<u8>,
    pub png: Option<bytes::Bytes>,
    pub container: String,
}
#[derive(Clone, Serialize)]
pub(super) struct Format {
    pub id: u32,
    pub name: String,
}
#[derive(Serialize)]
pub(super) struct Attempt {
    pub id: u32,
    pub name: String,
    pub elapsed_ms: u128,
    pub result: String,
}
pub(super) struct Report {
    pub image: Option<Pixels>,
    pub selected: Option<Format>,
    pub attempts: Vec<Attempt>,
}

fn dimensions(w: u32, h: u32) -> Result<usize, String> {
    if w == 0 || h == 0 || w > 8192 || h > 8192 || u64::from(w) * u64::from(h) > MAX_PIXELS {
        return Err(format!("image dimensions rejected: {w}x{h}"));
    }
    Ok(w as usize * h as usize * 4)
}
fn win(error: windows::core::Error) -> String {
    format!("{} (0x{:08X})", error, error.code().0 as u32)
}
struct Com(bool);
impl Drop for Com {
    fn drop(&mut self) {
        if self.0 {
            unsafe { CoUninitialize() }
        }
    }
}
fn factory() -> Result<(Com, IWICImagingFactory), String> {
    unsafe {
        let initialized = CoInitializeEx(None, COINIT_MULTITHREADED);
        if initialized.is_err() && initialized != RPC_E_CHANGED_MODE {
            return Err(format!("CoInitializeEx 0x{:08X}", initialized.0 as u32));
        }
        let guard = Com(initialized.is_ok());
        let factory =
            CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER).map_err(win)?;
        Ok((guard, factory))
    }
}
fn rgba(factory: &IWICImagingFactory, source: &IWICBitmapSource) -> Result<Pixels, String> {
    unsafe {
        let (mut w, mut h) = (0, 0);
        source.GetSize(&mut w, &mut h).map_err(win)?;
        let count = dimensions(w, h)?;
        let convert = factory.CreateFormatConverter().map_err(win)?;
        convert
            .Initialize(
                source,
                &GUID_WICPixelFormat32bppRGBA,
                WICBitmapDitherTypeNone,
                None::<&IWICPalette>,
                0.0,
                WICBitmapPaletteTypeCustom,
            )
            .map_err(win)?;
        let mut bytes = vec![0; count];
        convert
            .CopyPixels(std::ptr::null(), w * 4, &mut bytes)
            .map_err(win)?;
        Ok(Pixels {
            width: w,
            height: h,
            rgba: bytes,
            png: None,
            container: "bitmap".into(),
        })
    }
}
pub(super) fn decode_encoded(bytes: &[u8]) -> Result<Pixels, String> {
    if bytes.is_empty() || bytes.len() > MAX_SOURCE {
        return Err("encoded image budget exceeded".into());
    }
    let (_com, factory) = factory()?;
    unsafe {
        let stream = factory.CreateStream().map_err(win)?;
        stream.InitializeFromMemory(bytes).map_err(win)?;
        let decoder = factory
            .CreateDecoderFromStream(&stream, std::ptr::null(), WICDecodeMetadataCacheOnDemand)
            .map_err(win)?;
        let frame = decoder.GetFrame(0).map_err(win)?;
        let mut image = rgba(&factory, &frame.cast().map_err(win)?)?;
        let container = decoder.GetContainerFormat().map_err(win)?;
        image.container = if container == GUID_ContainerFormatPng {
            "PNG".into()
        } else if container == GUID_ContainerFormatJpeg {
            "JPEG".into()
        } else if container == GUID_ContainerFormatBmp {
            "BMP".into()
        } else if container == GUID_ContainerFormatGif {
            "GIF".into()
        } else if container == GUID_ContainerFormatTiff {
            "TIFF".into()
        } else if container == GUID_ContainerFormatWebp {
            "WebP".into()
        } else if container == GUID_ContainerFormatHeif {
            "HEIF".into()
        } else {
            format!("{container:?}")
        };
        Ok(image)
    }
}
pub(super) fn validate_png_passthrough(bytes: &[u8]) -> Result<Pixels, String> {
    if bytes.is_empty() || bytes.len() > airhand_proto::session::MAX_CLIPBOARD_IMAGE {
        return Err("PNG image exceeds transfer budget".into());
    }
    if bytes.len() < 24 || &bytes[..8] != b"\x89PNG\r\n\x1a\n" {
        return Err("invalid PNG signature".into());
    }
    if u32::from_be_bytes(bytes[8..12].try_into().unwrap()) != 13 || &bytes[12..16] != b"IHDR" {
        return Err("invalid PNG IHDR chunk".into());
    }
    let w = u32::from_be_bytes(bytes[16..20].try_into().unwrap());
    let h = u32::from_be_bytes(bytes[20..24].try_into().unwrap());
    dimensions(w, h)?;
    Ok(Pixels {
        width: w,
        height: h,
        rgba: Vec::new(),
        png: Some(bytes::Bytes::copy_from_slice(bytes)),
        container: "PNG".into(),
    })
}

fn fast_decode_dib32(bytes: &[u8]) -> Option<Result<Pixels, String>> {
    if bytes.len() < 40 {
        return None;
    }
    let u32_at = |at: usize| u32::from_le_bytes(bytes[at..at + 4].try_into().unwrap());
    let i32_at = |at: usize| i32::from_le_bytes(bytes[at..at + 4].try_into().unwrap());
    let u16_at = |at: usize| u16::from_le_bytes(bytes[at..at + 2].try_into().unwrap());
    let header = u32_at(0) as usize;
    if !matches!(header, 40 | 52 | 56 | 108 | 124) || header > bytes.len() {
        return None;
    }
    let bpp = u16_at(14);
    let compression = u32_at(16);
    if bpp != 32 {
        return None;
    }
    let has_alpha = if compression == 0 {
        header >= 56 && u32_at(52) == 0xff000000
    } else if compression == 3 && header >= 52 {
        let r = u32_at(40);
        let g = u32_at(44);
        let b = u32_at(48);
        let a = if header >= 56 { u32_at(52) } else { 0 };
        if r != 0x00ff0000 || g != 0x0000ff00 || b != 0x000000ff || (a != 0 && a != 0xff000000) {
            return None;
        }
        a == 0xff000000
    } else {
        return None;
    };
    let w_i = i32_at(4);
    let h_i = i32_at(8);
    if w_i <= 0 || h_i == 0 || h_i == i32::MIN {
        return None;
    }
    let w = w_i as u32;
    let h = h_i.unsigned_abs();
    let count = match dimensions(w, h) {
        Ok(c) => c,
        Err(e) => return Some(Err(e)),
    };
    let masks = if header == 40 && compression == 3 { 12 } else { 0 };
    let used = u32_at(32) as usize;
    let mut offset = header.checked_add(masks)?.checked_add(used.checked_mul(4)?)?;
    if header == 124 {
        let profile = u32_at(112) as usize;
        let psize = u32_at(116) as usize;
        if psize > 0 && profile == offset {
            offset = offset.checked_add(psize)?;
        }
    }
    let src = bytes.get(offset..offset.checked_add(count)?)?;
    let row_bytes = w as usize * 4;
    let mut rgba = vec![0u8; count];
    let bottom_up = h_i > 0;
    for y in 0..h as usize {
        let src_y = if bottom_up { h as usize - 1 - y } else { y };
        let srow = &src[src_y * row_bytes..(src_y + 1) * row_bytes];
        let drow = &mut rgba[y * row_bytes..(y + 1) * row_bytes];
        for (spx, dpx) in srow.chunks_exact(4).zip(drow.chunks_exact_mut(4)) {
            dpx[0] = spx[2];
            dpx[1] = spx[1];
            dpx[2] = spx[0];
            dpx[3] = if has_alpha { spx[3] } else { 255 };
        }
    }
    Some(Ok(Pixels {
        width: w,
        height: h,
        rgba,
        png: None,
        container: "DIB".into(),
    }))
}

pub(super) fn decode_dib(bytes: &[u8]) -> Result<Pixels, String> {
    if bytes.len() > MAX_SOURCE {
        return Err("DIB byte budget exceeded".into());
    }
    if let Some(res) = fast_decode_dib32(bytes) {
        return res;
    }
    // Packed clipboard V4/V5 DIBs already contain masks in their header.
    // image 0.25.10's no-file-header BITFIELDS path incorrectly adds 12 more
    // bytes for these masks. An explicit BMP pixel offset avoids that path.
    let bitmap = packed_dib_bitmap(bytes)?;
    let mut decoder =
        image::codecs::bmp::BmpDecoder::new(Cursor::new(bitmap)).map_err(|e| e.to_string())?;
    let (w, h) = decoder.dimensions();
    dimensions(w, h)?;
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(8192);
    limits.max_image_height = Some(8192);
    limits.max_alloc = Some(128 * 1024 * 1024);
    decoder.set_limits(limits).map_err(|e| e.to_string())?;
    let image = image::DynamicImage::from_decoder(decoder)
        .map_err(|e| e.to_string())?
        .into_rgba8();
    Ok(Pixels {
        width: w,
        height: h,
        rgba: image.into_raw(),
        png: None,
        container: "DIB".into(),
    })
}
fn packed_dib_bitmap(bytes: &[u8]) -> Result<Vec<u8>, String> {
    if bytes.len() < 12 {
        return Err("DIB header is truncated".into());
    }
    let u16_at = |at: usize| u16::from_le_bytes(bytes[at..at + 2].try_into().unwrap()) as usize;
    let u32_at = |at: usize| u32::from_le_bytes(bytes[at..at + 4].try_into().unwrap()) as usize;
    let header = u32_at(0);
    if !matches!(header, 12 | 40 | 52 | 56 | 108 | 124) || header > bytes.len() {
        return Err(format!("unsupported DIB header size: {header}"));
    }
    let (bpp, colors, color_bytes, compression) = if header == 12 {
        let bpp = u16_at(10);
        (
            bpp,
            if bpp <= 8 { 1usize << bpp } else { 0 },
            3usize,
            0usize,
        )
    } else {
        let bpp = u16_at(14);
        let used = u32_at(32);
        (
            bpp,
            if used != 0 {
                used
            } else if bpp <= 8 {
                1usize << bpp
            } else {
                0
            },
            4usize,
            u32_at(16),
        )
    };
    if !matches!(bpp, 1 | 2 | 4 | 8 | 16 | 24 | 32) {
        return Err(format!("unsupported DIB bit depth: {bpp}"));
    }
    let masks = if header == 40 {
        match compression {
            3 => 12,
            6 => 16,
            _ => 0,
        }
    } else {
        0
    };
    let mut offset = header
        .checked_add(masks)
        .and_then(|at| {
            colors
                .checked_mul(color_bytes)
                .and_then(|n| at.checked_add(n))
        })
        .ok_or("DIB metadata size overflow")?;
    if header == 124 {
        let profile = u32_at(112);
        let size = u32_at(116);
        if size > 0 && profile == offset {
            offset = offset
                .checked_add(size)
                .ok_or("DIB profile size overflow")?;
        }
    }
    if offset > bytes.len() {
        return Err("DIB metadata extends beyond its allocation".into());
    }
    let total = bytes
        .len()
        .checked_add(14)
        .filter(|n| *n <= u32::MAX as usize)
        .ok_or("BMP size overflow")?;
    let mut bitmap = vec![0; 14];
    bitmap[0..2].copy_from_slice(b"BM");
    bitmap[2..6].copy_from_slice(&(total as u32).to_le_bytes());
    bitmap[10..14].copy_from_slice(&((offset + 14) as u32).to_le_bytes());
    bitmap.extend_from_slice(bytes);
    // Preserve the alpha mask for common Windows 32-bit BI_RGB V3/V4/V5 data.
    if header >= 56 && bpp == 32 && compression == 0 && u32_at(52) == 0xff000000 {
        bitmap[14 + 16..14 + 20].copy_from_slice(&3u32.to_le_bytes());
        if u32_at(40) == 0 && u32_at(44) == 0 && u32_at(48) == 0 {
            for (at, mask) in [(40, 0x00ff0000u32), (44, 0x0000ff00), (48, 0x000000ff)] {
                bitmap[14 + at..14 + at + 4].copy_from_slice(&mask.to_le_bytes());
            }
        }
    }
    Ok(bitmap)
}
pub(super) fn decode_bitmap(bitmap: HBITMAP) -> Result<Pixels, String> {
    let mut description = windows::Win32::Graphics::Gdi::BITMAP::default();
    let got = unsafe {
        windows::Win32::Graphics::Gdi::GetObjectW(
            bitmap.into(),
            std::mem::size_of_val(&description) as i32,
            Some((&mut description as *mut windows::Win32::Graphics::Gdi::BITMAP).cast()),
        )
    };
    if got == 0 {
        return Err(win(windows::core::Error::from_thread()));
    }
    let w = u32::try_from(description.bmWidth).map_err(|_| "negative bitmap width")?;
    let h = u32::try_from(description.bmHeight).map_err(|_| "negative bitmap height")?;
    dimensions(w, h)?;
    let (_com, factory) = factory()?;
    unsafe {
        let source = factory
            .CreateBitmapFromHBITMAP(bitmap, HPALETTE::default(), WICBitmapIgnoreAlpha)
            .map_err(win)?;
        rgba(&factory, &source.cast().map_err(win)?)
    }
}

fn priority(format: &Format) -> Option<u8> {
    let name = format.name.to_ascii_lowercase();
    if name == "png" || name == "image/png" {
        Some(0)
    } else if format.id == 17 {
        Some(1)
    } else if format.id == 8 {
        Some(2)
    } else if matches!(
        name.as_str(),
        "jpeg" | "jpg" | "jfif" | "image/jpeg" | "image/jpg"
    ) {
        Some(3)
    } else if format.id == 2 {
        Some(5)
    } else if name.starts_with("image/")
        || ["image", "bitmap", "picture", "screenshot"]
            .iter()
            .any(|part| name.contains(part))
        || matches!(
            name.as_str(),
            "gif" | "tiff" | "webp" | "bmp" | "heic" | "heif" | "avif"
        )
    {
        Some(4)
    } else {
        None
    }
}
fn select(formats: Vec<Format>, mut read: impl FnMut(&Format) -> Result<Pixels, String>) -> Report {
    let mut formats: Vec<_> = formats
        .into_iter()
        .filter_map(|f| priority(&f).map(|rank| (rank, f)))
        .collect();
    formats.sort_by_key(|(rank, _)| *rank);
    let mut attempts = Vec::new();
    for (_, format) in formats {
        let start = Instant::now();
        match read(&format) {
            Ok(image) => {
                attempts.push(Attempt {
                    id: format.id,
                    name: format.name.clone(),
                    elapsed_ms: start.elapsed().as_millis(),
                    result: "decoded".into(),
                });
                return Report {
                    image: Some(image),
                    selected: Some(format),
                    attempts,
                };
            }
            Err(error) => attempts.push(Attempt {
                id: format.id,
                name: format.name,
                elapsed_ms: start.elapsed().as_millis(),
                result: error,
            }),
        }
    }
    Report {
        image: None,
        selected: None,
        attempts,
    }
}
pub(super) fn read() -> Result<Report, String> {
    unsafe {
        OpenClipboard(None).map_err(win)?;
        struct Close;
        impl Drop for Close {
            fn drop(&mut self) {
                let _ = unsafe { CloseClipboard() };
            }
        }
        let _close = Close;
        let mut formats = Vec::new();
        let mut id = 0;
        for _ in 0..128 {
            SetLastError(ERROR_SUCCESS);
            id = EnumClipboardFormats(id);
            if id == 0 {
                let error = GetLastError();
                if error.0 != 0 {
                    return Err(format!("EnumClipboardFormats failed: 0x{:08X}", error.0));
                }
                break;
            }
            let mut name = [0u16; 256];
            let count = GetClipboardFormatNameW(id, &mut name) as usize;
            formats.push(Format {
                id,
                name: if count > 0 {
                    String::from_utf16_lossy(&name[..count])
                } else {
                    match id {
                        2 => "CF_BITMAP",
                        8 => "CF_DIB",
                        17 => "CF_DIBV5",
                        _ => "standard",
                    }
                    .into()
                },
            });
        }
        // Include advertised synthesized standard alternatives even when enumeration omits them.
        for (id, name) in [(17, "CF_DIBV5"), (8, "CF_DIB"), (2, "CF_BITMAP")] {
            if !formats.iter().any(|f| f.id == id) && IsClipboardFormatAvailable(id).is_ok() {
                formats.push(Format {
                    id,
                    name: name.into(),
                });
            }
        }
        Ok(select(formats, |format| {
            let handle = GetClipboardData(format.id).map_err(win)?;
            if format.id == 2 {
                return decode_bitmap(HBITMAP(handle.0));
            }
            let memory = HGLOBAL(handle.0);
            let size = GlobalSize(memory);
            if size == 0 || size > MAX_SOURCE {
                return Err(format!("global image size rejected: {size}"));
            }
            let pointer = GlobalLock(memory);
            if pointer.is_null() {
                return Err(win(windows::core::Error::from_thread()));
            }
            let slice = std::slice::from_raw_parts(pointer.cast::<u8>(), size);
            let decoded = if format.id == 8 || format.id == 17 {
                decode_dib(slice)
            } else if format.name.eq_ignore_ascii_case("png")
                || format.name.eq_ignore_ascii_case("image/png")
            {
                validate_png_passthrough(slice)
            } else {
                decode_encoded(slice)
            };
            let _ = GlobalUnlock(memory);
            decoded
        }))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn pixpin_rgb_v5_zero_size_header_compatibility() {
        // Header fields reproduced from metadata only, pixels are synthetic.
        let mut data = vec![0u8; 124 + 16];
        for (offset, value) in [
            (0, 124u32),
            (4, 2),
            (8, 2),
            (52, 0xff000000),
            (56, 0x57696e20),
            (108, 4),
        ] {
            data[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
        }
        data[12..14].copy_from_slice(&1u16.to_le_bytes());
        data[14..16].copy_from_slice(&32u16.to_le_bytes());
        data[124..].copy_from_slice(&[
            10, 20, 30, 128, 40, 50, 60, 255, 70, 80, 90, 255, 100, 110, 120, 64,
        ]);
        let native = decode_dib(&data).expect("valid BI_RGB V5 header must be readable");
        assert_eq!((native.width, native.height), (2, 2));
        assert_eq!(
            native.rgba,
            [
                90, 80, 70, 255, 120, 110, 100, 64, 30, 20, 10, 128, 60, 50, 40, 255
            ]
        );
        // Controlled experiment: arboard's BI_RGB -> BI_BITFIELDS normalization.
        let mut normalized = data;
        for (offset, value) in [
            (16, 3u32),
            (40, 0x00ff0000),
            (44, 0x0000ff00),
            (48, 0x000000ff),
        ] {
            normalized[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
        }
        let old = image::codecs::bmp::BmpDecoder::new_without_file_header(Cursor::new(&normalized))
            .unwrap();
        let failure = image::DynamicImage::from_decoder(old).unwrap_err();
        eprintln!(
            "old packed V5 path failed: {failure}; explicit offset path preserves all pixels"
        );
        assert_eq!(decode_dib(&normalized).unwrap().rgba, native.rgba);
    }
    #[test]
    fn dib24_padding_orientation_and_limits() {
        let mut data = vec![0; 48];
        data[0..4].copy_from_slice(&40u32.to_le_bytes());
        data[4..8].copy_from_slice(&1i32.to_le_bytes());
        data[8..12].copy_from_slice(&2i32.to_le_bytes());
        data[12..14].copy_from_slice(&1u16.to_le_bytes());
        data[14..16].copy_from_slice(&24u16.to_le_bytes());
        data[40..48].copy_from_slice(&[255, 0, 0, 0, 0, 0, 255, 0]);
        let image = decode_dib(&data).unwrap();
        assert_eq!((image.width, image.height), (1, 2));
        assert_eq!(image.rgba, [255, 0, 0, 255, 0, 0, 255, 255]);
        data[4..8].copy_from_slice(&100000i32.to_le_bytes());
        assert!(decode_dib(&data).is_err());
    }
    #[test]
    fn failed_preferred_format_continues_to_dib_and_jpeg_names_are_candidates() {
        for name in [
            "JPEG",
            "JPG",
            "JFIF",
            "image/jpeg",
            "image/jpg",
            "image/webp",
            "Custom Screenshot Image",
        ] {
            assert!(
                priority(&Format {
                    id: 50000,
                    name: name.into()
                })
                .is_some()
            );
        }
        assert!(
            priority(&Format {
                id: 50000,
                name: "FileContents".into()
            })
            .is_none()
        );
        let formats = vec![
            Format {
                id: 50000,
                name: "PNG".into(),
            },
            Format {
                id: 8,
                name: "CF_DIB".into(),
            },
        ];
        let got = select(formats, |f| {
            if f.id == 50000 {
                Err("provider not ready".into())
            } else {
                Ok(Pixels {
                    width: 1,
                    height: 1,
                    rgba: vec![0, 0, 0, 255],
                    png: None,
                    container: "fixture".into(),
                })
            }
        });
        assert_eq!(got.selected.unwrap().id, 8);
        assert_eq!(got.attempts.len(), 2);
    }
    #[test]
    fn wic_decodes_png_rgba_without_clipboard_access() {
        use image::ImageEncoder;
        let original = [20, 100, 220, 255, 240, 20, 60, 128];
        let mut png = Vec::new();
        image::codecs::png::PngEncoder::new(&mut png)
            .write_image(&original, 2, 1, image::ExtendedColorType::Rgba8)
            .unwrap();
        assert_eq!(decode_encoded(&png).unwrap().rgba, original);
        assert!(decode_encoded(b"invalid").is_err());
    }
    #[test]
    fn wic_decodes_jpeg_by_signature() {
        let image = decode_encoded(include_bytes!(
            "../../../tests/fixtures/clipboard-diagnostic-jpeg.jpg"
        ))
        .unwrap();
        assert_eq!((image.width, image.height), (17, 11));
        assert_eq!(image.container, "JPEG");
        for p in image.rgba.chunks_exact(4) {
            assert!(p[0].abs_diff(40) <= 5 && p[1].abs_diff(120) <= 5 && p[2].abs_diff(200) <= 5);
            assert_eq!(p[3], 255);
        }
    }
    #[test]
    fn native_bitmap_handle_decodes_opaque_pixels_without_clipboard() {
        use windows::Win32::Graphics::Gdi::*;
        let info = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: 2,
                biHeight: -1,
                biPlanes: 1,
                biBitCount: 32,
                biCompression: BI_RGB.0,
                ..Default::default()
            },
            ..Default::default()
        };
        let mut bits = std::ptr::null_mut();
        let bitmap =
            unsafe { CreateDIBSection(None, &info, DIB_RGB_COLORS, &mut bits, None, 0).unwrap() };
        struct Owned(HBITMAP);
        impl Drop for Owned {
            fn drop(&mut self) {
                let _ = unsafe { DeleteObject(self.0.into()) };
            }
        }
        let bitmap = Owned(bitmap);
        assert!(!bits.is_null());
        unsafe {
            std::ptr::copy_nonoverlapping(
                [200u8, 120, 40, 0, 60, 20, 240, 0].as_ptr(),
                bits.cast::<u8>(),
                8,
            );
        }
        let image = decode_bitmap(bitmap.0).unwrap();
        assert_eq!((image.width, image.height), (2, 1));
        assert_eq!(image.rgba, [40, 120, 200, 255, 240, 20, 60, 255]);
    }
}
