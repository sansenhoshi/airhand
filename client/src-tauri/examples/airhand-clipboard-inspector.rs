#![cfg_attr(windows, windows_subsystem = "windows")]

#[cfg(not(windows))]
fn main() {
    eprintln!("Windows only");
}
#[cfg(windows)]
fn main() {
    if let Err(error) = app::run() {
        eprintln!("{error}");
    }
}

#[cfg(windows)]
mod app {
    use std::{
        fs::{File, OpenOptions},
        io::Write,
        path::PathBuf,
        sync::{
            Arc,
            atomic::{AtomicBool, Ordering},
        },
        time::{SystemTime, UNIX_EPOCH},
    };
    use windows::{
        Win32::{
            Foundation::{HWND, LPARAM, LRESULT, WPARAM},
            Graphics::Gdi::{
                CLEARTYPE_QUALITY, CLIP_DEFAULT_PRECIS, COLOR_WINDOW, CreateFontW, DEFAULT_CHARSET,
                DEFAULT_PITCH, DeleteObject, FW_NORMAL, HFONT, OUT_DEFAULT_PRECIS,
            },
            System::{
                DataExchange::{AddClipboardFormatListener, RemoveClipboardFormatListener},
                LibraryLoader::GetModuleHandleW,
            },
            UI::{
                Input::KeyboardAndMouse::EnableWindow,
                HiDpi::{
                    DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2, SetProcessDpiAwarenessContext,
                },
                WindowsAndMessaging::*,
            },
        },
        core::{HSTRING, w},
    };
    const COMPLETE: u32 = WM_APP + 31;
    struct State {
        path: PathBuf,
        file: File,
        last: String,
        busy: Arc<AtomicBool>,
        status: HWND,
        log: HWND,
        read: HWND,
        close: HWND,
        instructions: HWND,
        font: HFONT,
        notifications: u64,
        lines: String,
        records: u64,
    }
    fn now() -> u128 {
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_millis()
    }
    fn log(state: &mut State, event: &str, snapshot: serde_json::Value) {
        let record = serde_json::json!({"unixMs":now(),"event":event,"notificationCount":state.notifications,"snapshot":snapshot});
        let _ = writeln!(state.file, "{record}");
        let _ = state.file.flush();
        state.records += 1;
        let summary = serde_json::to_string_pretty(&record).unwrap_or_default();
        state.lines = format!("{summary}\r\n\r\n{}", state.lines);
        if state.lines.len() > 24000 {
            state.lines = state.lines.chars().take(12000).collect();
        }
        unsafe {
            let _ = SetWindowTextW(state.log, &HSTRING::from(&state.lines));
            if !state.busy.load(Ordering::Acquire) {
                let _ = SetWindowTextW(
                    state.status,
                    &HSTRING::from(format!(
                        "已记录 {} 条；通知 {} 次。日志：{}",
                        state.records,
                        state.notifications,
                        state.path.display()
                    )),
                );
            }
        }
    }
    fn passive(state: &mut State, event: &str) {
        if state.busy.load(Ordering::Acquire) {
            return;
        }
        let snapshot = airhand_lib::clipboard_diagnostic_snapshot(false);
        let signature = snapshot.to_string();
        if signature != state.last || event == "clipboard-notification" {
            state.last = signature;
            log(state, event, snapshot);
        }
    }
    unsafe fn control(
        window: HWND,
        class: &windows::core::PCWSTR,
        text: &str,
        style: WINDOW_STYLE,
        id: usize,
        font: HFONT,
    ) -> HWND {
        unsafe {
            let module = GetModuleHandleW(None).ok().map(Into::into);
            let child = CreateWindowExW(
                WINDOW_EX_STYLE(0),
                *class,
                &HSTRING::from(text),
                WS_CHILD | WS_VISIBLE | style,
                0,
                0,
                1,
                1,
                Some(window),
                Some(HMENU(id as *mut _)),
                module,
                None,
            )
            .unwrap_or_default();
            SendMessageW(
                child,
                WM_SETFONT,
                Some(WPARAM(font.0 as usize)),
                Some(LPARAM(1)),
            );
            child
        }
    }
    unsafe fn layout(window: HWND, state: &State) {
        unsafe {
            let mut area = windows::Win32::Foundation::RECT::default();
            let _ = GetClientRect(window, &mut area);
            let width = (area.right - 32).max(100);
            let _ = MoveWindow(state.instructions, 16, 16, width, 76, true);
            let _ = MoveWindow(state.read, 16, 100, 190, 36, true);
            let _ = MoveWindow(state.close, width - 92, 100, 108, 36, true);
            let _ = MoveWindow(state.status, 16, 148, width, 54, true);
            let _ = MoveWindow(state.log, 16, 210, width, (area.bottom - 226).max(60), true);
        }
    }
    unsafe extern "system" fn proc(window: HWND, message: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
        unsafe {
            if message == WM_NCCREATE {
                let create = &*(lp.0 as *const CREATESTRUCTW);
                SetWindowLongPtrW(window, GWLP_USERDATA, create.lpCreateParams as isize);
            }
            let pointer = GetWindowLongPtrW(window, GWLP_USERDATA) as *mut State;
            if !pointer.is_null() {
                let state = &mut *pointer;
                match message {
                    WM_CREATE => {
                        state.font = CreateFontW(
                            -15,
                            0,
                            0,
                            0,
                            FW_NORMAL.0 as i32,
                            0,
                            0,
                            0,
                            DEFAULT_CHARSET,
                            OUT_DEFAULT_PRECIS,
                            CLIP_DEFAULT_PRECIS,
                            CLEARTYPE_QUALITY,
                            DEFAULT_PITCH.0 as u32,
                            w!("Microsoft YaHei UI"),
                        );
                        state.instructions = control(
                            window,
                            &w!("STATIC"),
                            "请在发生故障的控制机运行。\r\nQQ/微信截图后先点“尝试读取图片”，再在 Win+V 选择同一张图，再点一次。\r\n默认只枚举格式；不保存图片、文本内容，不上传数据，不修改剪贴板。",
                            WINDOW_STYLE(0),
                            0,
                            state.font,
                        );
                        state.read = control(
                            window,
                            &w!("BUTTON"),
                            "尝试读取图片",
                            WS_TABSTOP,
                            101,
                            state.font,
                        );
                        state.close =
                            control(window, &w!("BUTTON"), "关闭", WS_TABSTOP, 103, state.font);
                        state.status = control(
                            window,
                            &w!("STATIC"),
                            "正在监听剪贴板格式变化…",
                            WINDOW_STYLE(0),
                            0,
                            state.font,
                        );
                        state.log = control(
                            window,
                            &w!("EDIT"),
                            "",
                            WINDOW_STYLE(
                                ES_MULTILINE as u32 | ES_READONLY as u32 | ES_AUTOVSCROLL as u32,
                            ) | WS_VSCROLL
                                | WS_BORDER,
                            104,
                            state.font,
                        );
                        let _ = AddClipboardFormatListener(window);
                        SetTimer(Some(window), 1, 500, None);
                        layout(window, state);
                        log(
                            state,
                            "startup",
                            serde_json::json!({"diagnosticBuild":"20261203-dibv5-offset-fix","appVersion":env!("CARGO_PKG_VERSION"),"recordsContents":false,"usesNetwork":false}),
                        );
                        passive(state, "initial-formats");
                        return LRESULT(0);
                    }
                    WM_SIZE => {
                        layout(window, state);
                        return LRESULT(0);
                    }
                    WM_CLIPBOARDUPDATE => {
                        state.notifications += 1;
                        passive(state, "clipboard-notification");
                        return LRESULT(0);
                    }
                    WM_TIMER => {
                        if state.file.metadata().map_or(0, |m| m.len()) < 8 * 1024 * 1024 {
                            passive(state, "poll-format-change");
                        }
                        return LRESULT(0);
                    }
                    WM_COMMAND => {
                        match wp.0 & 0xffff {
                            101 => {
                                if !state.busy.swap(true, Ordering::AcqRel) {
                                    let _ = EnableWindow(state.read, false);
                                    let _ = SetWindowTextW(
                                        state.status,
                                        w!(
                                            "正在读取；窗口保持响应。源程序的延迟渲染可能需要等待。"
                                        ),
                                    );
                                    let target = window.0 as usize;
                                    let busy = state.busy.clone();
                                    std::thread::spawn(move || {
                                        let data = Box::new(
                                            airhand_lib::clipboard_diagnostic_snapshot(true),
                                        );
                                        let pointer = Box::into_raw(data);
                                        if PostMessageW(
                                            Some(HWND(target as *mut _)),
                                            COMPLETE,
                                            WPARAM(0),
                                            LPARAM(pointer as isize),
                                        )
                                        .is_err()
                                        {
                                            drop(Box::from_raw(pointer));
                                            busy.store(false, Ordering::Release);
                                        }
                                    });
                                }
                            }
                            103 => {
                                let _ = DestroyWindow(window);
                            }
                            _ => {}
                        }
                        return LRESULT(0);
                    }
                    COMPLETE => {
                        state.busy.store(false, Ordering::Release);
                        let _ = EnableWindow(state.read, true);
                        let value = Box::from_raw(lp.0 as *mut serde_json::Value);
                        log(state, "manual-image-read", *value);
                        return LRESULT(0);
                    }
                    WM_CLOSE => {
                        let _ = DestroyWindow(window);
                        return LRESULT(0);
                    }
                    WM_DESTROY => {
                        let _ = RemoveClipboardFormatListener(window);
                        let _ = KillTimer(Some(window), 1);
                        if !state.font.is_invalid() {
                            let _ = DeleteObject(state.font.into());
                        }
                        PostQuitMessage(0);
                        return LRESULT(0);
                    }
                    _ => {}
                }
            }
            DefWindowProcW(window, message, wp, lp)
        }
    }
    pub fn run() -> Result<(), Box<dyn std::error::Error>> {
        let directory = PathBuf::from(
            std::env::var_os("LOCALAPPDATA")
                .unwrap_or_else(|| std::env::temp_dir().into_os_string()),
        )
        .join("Airhand")
        .join("diagnostics");
        std::fs::create_dir_all(&directory)?;
        let path = directory.join(format!("clipboard-{}-{}.jsonl", now(), std::process::id()));
        let file = OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(&path)?;
        let mut state = Box::new(State {
            path,
            file,
            last: String::new(),
            busy: Arc::new(AtomicBool::new(false)),
            status: HWND::default(),
            log: HWND::default(),
            read: HWND::default(),
            close: HWND::default(),
            instructions: HWND::default(),
            font: HFONT::default(),
            notifications: 0,
            lines: String::new(),
            records: 0,
        });
        unsafe {
            let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            let module = GetModuleHandleW(None)?;
            let class = WNDCLASSW {
                lpfnWndProc: Some(proc),
                hInstance: module.into(),
                lpszClassName: w!("Airhand.Clipboard.Inspector"),
                hCursor: LoadCursorW(None, IDC_ARROW)?,
                hbrBackground: windows::Win32::Graphics::Gdi::HBRUSH(
                    (COLOR_WINDOW.0 + 1) as *mut _,
                ),
                ..Default::default()
            };
            if RegisterClassW(&class) == 0 {
                return Err(windows::core::Error::from_thread().into());
            }
            let window = CreateWindowExW(
                WINDOW_EX_STYLE(0),
                class.lpszClassName,
                w!("Airhand 剪贴板诊断 — 只记录格式和错误码"),
                WS_OVERLAPPEDWINDOW,
                CW_USEDEFAULT,
                CW_USEDEFAULT,
                1120,
                760,
                None,
                None,
                Some(module.into()),
                Some((&mut *state as *mut State).cast()),
            )?;
            let _ = ShowWindow(window, SW_SHOW);
            let mut message = MSG::default();
            while GetMessageW(&mut message, None, 0, 0).0 > 0 {
                let _ = TranslateMessage(&message);
                DispatchMessageW(&message);
            }
        }
        Ok(())
    }
}
