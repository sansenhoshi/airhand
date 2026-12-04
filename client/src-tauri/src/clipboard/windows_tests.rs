//! Native regression in a child process with a private window station/clipboard.
//! No user clipboard/history, screenshot UI, or paste action is involved.
use super::*;
use std::sync::atomic::AtomicU32;
use windows::{
    Win32::{
        Foundation::{HANDLE, HWND, LPARAM, LRESULT, WPARAM},
        System::{
            DataExchange::*,
            LibraryLoader::GetModuleHandleW,
            Memory::{GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalUnlock},
            StationsAndDesktops::*,
        },
        UI::WindowsAndMessaging::*,
    },
    core::{HSTRING, PCWSTR, w},
};

const PUBLISH: u32 = WM_APP + 21;
static RENDERS: AtomicU32 = AtomicU32::new(0);
struct Owner {
    png: Vec<u8>,
    format: u32,
    mode: u32,
    ready: Instant,
}

unsafe fn put(format: u32, bytes: &[u8]) {
    unsafe {
        let mem = GlobalAlloc(GMEM_MOVEABLE, bytes.len()).unwrap();
        let target = GlobalLock(mem);
        assert!(!target.is_null());
        std::ptr::copy_nonoverlapping(bytes.as_ptr(), target.cast::<u8>(), bytes.len());
        let _ = GlobalUnlock(mem);
        SetClipboardData(format, Some(HANDLE(mem.0))).unwrap();
    }
}
unsafe extern "system" fn owner_proc(
    window: HWND,
    message: u32,
    wp: WPARAM,
    lp: LPARAM,
) -> LRESULT {
    unsafe {
        if message == WM_NCCREATE {
            let create = &*(lp.0 as *const CREATESTRUCTW);
            SetWindowLongPtrW(window, GWLP_USERDATA, create.lpCreateParams as isize);
        }
        let pointer = GetWindowLongPtrW(window, GWLP_USERDATA) as *mut Owner;
        if !pointer.is_null() {
            let state = &mut *pointer;
            if message == PUBLISH {
                state.mode = wp.0 as u32;
                state.ready = Instant::now()
                    + if state.mode == 2 {
                        Duration::from_millis(900)
                    } else {
                        Duration::ZERO
                    };
                OpenClipboard(Some(window)).unwrap();
                EmptyClipboard().unwrap();
                // Win32 reports null for a successfully advertised delayed format.
                let _ = SetClipboardData(state.format, None);
                if state.mode != 2 {
                    let text: Vec<u8> = if state.mode == 0 {
                        vec![0, 0]
                    } else {
                        "screenshot description\0"
                            .encode_utf16()
                            .flat_map(u16::to_le_bytes)
                            .collect()
                    };
                    put(13, &text);
                }
                CloseClipboard().unwrap();
                return LRESULT(0);
            }
            if message == WM_RENDERFORMAT && wp.0 as u32 == state.format {
                RENDERS.fetch_add(1, Ordering::AcqRel);
                if Instant::now() >= state.ready {
                    put(state.format, &state.png);
                }
                return LRESULT(0);
            }
        }
        if message == WM_CLOSE {
            DestroyWindow(window).unwrap();
            return LRESULT(0);
        }
        if message == WM_DESTROY {
            PostQuitMessage(0);
            return LRESULT(0);
        }
        DefWindowProcW(window, message, wp, lp)
    }
}

#[test]
#[ignore = "runs real Win32 clipboard APIs in an isolated child/window station"]
fn delayed_screenshot_without_history_or_paste() {
    const CHILD: &str = "AIRHAND_ISOLATED_CLIPBOARD_CHILD";
    if std::env::var_os(CHILD).is_none() {
        let output = std::process::Command::new(std::env::current_exe().unwrap())
            .args([
                "--exact",
                "clipboard::windows_tests::delayed_screenshot_without_history_or_paste",
                "--ignored",
                "--nocapture",
            ])
            .env(CHILD, "1")
            .output()
            .unwrap();
        eprintln!(
            "{}{}",
            String::from_utf8_lossy(&output.stdout),
            String::from_utf8_lossy(&output.stderr)
        );
        assert!(
            output.status.success(),
            "isolated screenshot regression failed"
        );
        return;
    }
    // Attach before any clipboard/window API; the child can only alter its private clipboard.
    let station_name = HSTRING::from(format!("Airhand.Clipboard.Test.{}", std::process::id()));
    let station = unsafe { CreateWindowStationW(&station_name, 0, 0x10000000, None).unwrap() };
    unsafe {
        SetProcessWindowStation(station).unwrap();
    }
    let desktop = unsafe {
        CreateDesktopW(
            w!("ClipboardTest"),
            PCWSTR::null(),
            None,
            DESKTOP_CONTROL_FLAGS(0),
            0x10000000,
            None,
        )
        .unwrap()
    };
    unsafe {
        SetThreadDesktop(desktop).unwrap();
    }
    assert_eq!(unsafe { GetProcessWindowStation().unwrap() }, station);
    assert_eq!(unsafe { CountClipboardFormats() }, 0);
    let runtime = tokio::runtime::Builder::new_multi_thread()
        .enable_all()
        .build()
        .unwrap();
    let pixels = [20, 100, 220, 255].repeat(64);
    let png = encode_image(arboard::ImageData {
        width: 8,
        height: 8,
        bytes: (&pixels[..]).into(),
    })
    .unwrap();
    let (ready, wait) = std::sync::mpsc::channel();
    let source = png.to_vec();
    let desktop_id = desktop.0 as usize;
    let owner = std::thread::spawn(move || unsafe {
        SetThreadDesktop(HDESK(desktop_id as *mut _)).unwrap();
        let module = GetModuleHandleW(None).unwrap();
        let class = WNDCLASSW {
            lpfnWndProc: Some(owner_proc),
            hInstance: module.into(),
            lpszClassName: w!("Airhand.Delayed.Screenshot.Test"),
            ..Default::default()
        };
        assert_ne!(RegisterClassW(&class), 0);
        let format = RegisterClipboardFormatW(w!("PNG"));
        let mut state = Box::new(Owner {
            png: source,
            format,
            mode: 0,
            ready: Instant::now(),
        });
        let window = CreateWindowExW(
            WINDOW_EX_STYLE(0),
            class.lpszClassName,
            w!(""),
            WINDOW_STYLE(0),
            0,
            0,
            0,
            0,
            Some(HWND_MESSAGE),
            None,
            Some(module.into()),
            Some((&mut *state as *mut Owner).cast()),
        )
        .unwrap();
        ready.send(window.0 as usize).unwrap();
        let mut msg = MSG::default();
        while GetMessageW(&mut msg, None, 0, 0).0 > 0 {
            DispatchMessageW(&msg);
        }
    });
    let window = HWND(wait.recv_timeout(Duration::from_secs(3)).unwrap() as *mut _);
    runtime.block_on(async {
        for mode in 0..3 {
            let mut sync = ClipSync::new();
            let renders_before = RENDERS.load(Ordering::Acquire);
            unsafe { SendMessageW(window, PUBLISH, Some(WPARAM(mode)), None); }
            let received = tokio::time::timeout(Duration::from_secs(8), async {
                loop { if let Some(clip) = sync.poll() { break clip; } tokio::time::sleep(Duration::from_millis(40)).await; }
            }).await.expect("image required a history click or another clipboard change");
            let Clip::Image(image) = received else { panic!("text placeholder hid screenshot: {received:?}"); };
            assert_eq!(decode_image(&image).unwrap().bytes.as_ref(), &pixels);
            assert!(RENDERS.load(Ordering::Acquire) > renders_before);
            eprintln!("private clipboard screenshot mode={mode}: WM_RENDERFORMAT requested, exact RGBA received without history/paste");
        }
        assert!(super::windows_watch::notifications() > 0, "WM_CLIPBOARDUPDATE listener did not run");
        let mut random = 0x91e10da5u32;
        let mut pixels = Vec::with_capacity(1024*768*4);
        for _ in 0..1024*768 { random ^= random << 13; random ^= random >> 17; random ^= random << 5;
            let value = random.to_le_bytes(); pixels.extend_from_slice(&[value[0], value[1], value[2], 255]); }
        let image = encode_image(arboard::ImageData { width: 1024, height: 768, bytes: (&pixels[..]).into() }).unwrap();
        assert!(image.len() > 2*1024*1024);
        crate::winsvc::clip::test_user_image_pipe(Clip::Image(image)).await;
    });
    unsafe {
        SendMessageW(window, WM_CLOSE, None, None);
    }
    owner.join().unwrap();
    // The process exits with its private window station; do not switch back to the user's.
}
