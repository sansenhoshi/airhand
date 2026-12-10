//! Delayed-rendered clipboard formats can change before the native sequence
//! advances. Track WM_CLIPBOARDUPDATE as well as the native sequence counter.
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Arc, Mutex, Once, OnceLock};
use windows::Win32::{
    Foundation::{HWND, LPARAM, LRESULT, WPARAM},
    System::{
        DataExchange::{AddClipboardFormatListener, GetClipboardSequenceNumber},
        LibraryLoader::GetModuleHandleW,
        StationsAndDesktops::{GetThreadDesktop, HDESK, SetThreadDesktop},
        Threading::GetCurrentThreadId,
    },
    UI::WindowsAndMessaging::{
        CreateWindowExW, DefWindowProcW, DispatchMessageW, GetMessageW, HWND_MESSAGE, MSG,
        RegisterClassW, WINDOW_EX_STYLE, WINDOW_STYLE, WM_CLIPBOARDUPDATE, WNDCLASSW,
    },
};
use windows::core::w;

static EVENTS: AtomicU32 = AtomicU32::new(0);
static START: Once = Once::new();
static REVISION: Mutex<(u32, u32, u32)> = Mutex::new((0, 0, 1));
static NOTIFY: OnceLock<Arc<tokio::sync::Notify>> = OnceLock::new();

pub(super) fn notify() -> Arc<tokio::sync::Notify> {
    NOTIFY.get_or_init(Default::default).clone()
}

pub(super) fn sequence() -> u32 {
    START.call_once(|| {
        let (ready, wait) = std::sync::mpsc::sync_channel(1);
        let desktop = unsafe { GetThreadDesktop(GetCurrentThreadId()) }
            .ok()
            .map(|desktop| desktop.0 as usize);
        let started = std::thread::Builder::new()
            .name("airhand-clipboard-watch".into())
            .spawn(move || {
                if let Some(desktop) = desktop {
                    let _ = unsafe { SetThreadDesktop(HDESK(desktop as *mut _)) };
                }
                let result = watch(ready);
                if let Err(error) = result {
                    tracing::warn!(
                        ?error,
                        "clipboard notifications unavailable; using native sequence"
                    );
                }
            });
        if started.is_ok() {
            let _ = wait.recv_timeout(std::time::Duration::from_secs(2));
        }
    });
    let native = unsafe { GetClipboardSequenceNumber() };
    let events = EVENTS.load(Ordering::Acquire);
    let mut state = REVISION.lock().unwrap();
    if (state.0, state.1) != (native, events) {
        *state = (native, events, state.2.wrapping_add(1));
    }
    state.2
}

#[cfg(test)]
pub(super) fn notifications() -> u32 {
    EVENTS.load(Ordering::Acquire)
}

unsafe extern "system" fn window_proc(hwnd: HWND, message: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    if message == WM_CLIPBOARDUPDATE {
        EVENTS.fetch_add(1, Ordering::AcqRel);
        if let Some(n) = NOTIFY.get() {
            n.notify_waiters();
        }
        return LRESULT(0);
    }
    unsafe { DefWindowProcW(hwnd, message, wp, lp) }
}

fn watch(ready: std::sync::mpsc::SyncSender<()>) -> windows::core::Result<()> {
    unsafe {
        let module = GetModuleHandleW(None)?;
        let class = WNDCLASSW {
            lpfnWndProc: Some(window_proc),
            hInstance: module.into(),
            lpszClassName: w!("Airhand.Clipboard.Notifications"),
            ..Default::default()
        };
        if RegisterClassW(&class) == 0 {
            return Err(windows::core::Error::from_thread());
        }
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
            None,
        )?;
        AddClipboardFormatListener(window)?;
        let _ = ready.send(());
        let mut message = MSG::default();
        while GetMessageW(&mut message, None, 0, 0).0 > 0 {
            DispatchMessageW(&message);
        }
    }
    Ok(())
}
