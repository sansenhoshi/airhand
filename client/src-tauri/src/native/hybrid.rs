//! Opt-in regression using the actual WebView2 console and authenticated local host.
//! Run with --features native-gui-tests so Cargo's test executable embeds its GUI manifest.
use super::*;
use serde_json::{Value, json};
use std::time::{Duration, Instant};

#[derive(Default)]
struct Evidence(Arc<Mutex<Vec<Value>>>);

static INPUT_TEST: AtomicBool = AtomicBool::new(false);
static INPUT_EVENTS: Mutex<Vec<InputEvent>> = Mutex::new(Vec::new());

pub(super) fn intercept(event: &InputEvent) -> bool {
    if !INPUT_TEST.load(Ordering::Acquire) {
        return false;
    }
    INPUT_EVENTS.lock().unwrap().push(event.clone());
    // Both endpoints are this desktop: do not execute the observed system shortcuts on the host.
    true
}

#[tauri::command]
async fn hybrid_input(sid: u32, phase: String, point: Option<[i32; 2]>) -> Result<Value, String> {
    tauri::async_runtime::spawn_blocking(move || {
        use windows::Win32::{
            Foundation::HWND,
            UI::{
                Input::KeyboardAndMouse::{
                    INPUT, INPUT_0, INPUT_KEYBOARD, KEYBD_EVENT_FLAGS, KEYBDINPUT, KEYEVENTF_KEYUP,
                    SendInput, VIRTUAL_KEY,
                },
                WindowsAndMessaging::{
                    GA_ROOT, GUITHREADINFO, GetAncestor, GetForegroundWindow, GetGUIThreadInfo,
                },
            },
        };
        let pointer = registry()
            .lock()
            .unwrap()
            .get(&(sid, 0))
            .ok_or("no native session")?
            .pointer;
        let screen = unsafe { HWND(av_video_window(pointer as *mut c_void)) };
        let inject = |edges: &[(u16, bool)]| -> Result<(), String> {
            let inputs: Vec<_> = edges
                .iter()
                .map(|&(key, down)| INPUT {
                    r#type: INPUT_KEYBOARD,
                    Anonymous: INPUT_0 {
                        ki: KEYBDINPUT {
                            wVk: VIRTUAL_KEY(key),
                            wScan: 0,
                            dwFlags: if down {
                                KEYBD_EVENT_FLAGS(0)
                            } else {
                                KEYEVENTF_KEYUP
                            },
                            time: 0,
                            dwExtraInfo: 0x41695254,
                        },
                    },
                })
                .collect();
            if unsafe { SendInput(&inputs, std::mem::size_of::<INPUT>() as i32) }
                != inputs.len() as u32
            {
                return Err("SendInput failed".into());
            }
            std::thread::sleep(Duration::from_millis(120));
            Ok(())
        };
        let focus = || -> Result<(), String> {
            unsafe { av_focus(pointer as *mut c_void) };
            eprintln!("hybrid input: waiting for test window foreground");
            let deadline = Instant::now() + Duration::from_secs(120);
            loop {
                let mut info = GUITHREADINFO {
                    cbSize: std::mem::size_of::<GUITHREADINFO>() as u32,
                    ..Default::default()
                };
                if unsafe { GetGUIThreadInfo(0, &mut info) }.is_ok()
                    && info.hwndFocus == screen
                    && unsafe { GetForegroundWindow() == GetAncestor(screen, GA_ROOT) }
                {
                    std::thread::sleep(Duration::from_millis(250));
                    if unsafe { av_input_state(pointer as *mut c_void) } & 7 == 7 {
                        return Ok(());
                    }
                }
                if Instant::now() > deadline {
                    return Err(format!(
                        "hybrid native viewport did not obtain actual keyboard focus; state={}",
                        unsafe { av_input_state(pointer as *mut c_void) }
                    ));
                }
                std::thread::sleep(Duration::from_millis(50));
            }
        };
        if phase == "capture" {
            INPUT_TEST.store(true, Ordering::Release);
            INPUT_EVENTS.lock().unwrap().clear();
            focus()?;
            for chord in [
                vec![0x5b, 0x56],
                vec![0x5b, 0xa0, 0x53],
                vec![0x2c],
                vec![0xa4, 0x09],
                vec![0x5b],
                vec![0xa4, 0x73],
            ] {
                let edges: Vec<_> = chord
                    .iter()
                    .map(|&key| (key, true))
                    .chain(chord.iter().rev().map(|&key| (key, false)))
                    .collect();
                inject(&edges)?;
            }
            let keys: Vec<_> = INPUT_EVENTS
                .lock()
                .unwrap()
                .iter()
                .filter_map(|e| {
                    if let InputEvent::Key { code, down } = e {
                        Some((code.clone(), *down))
                    } else {
                        None
                    }
                })
                .collect();
            let expected = [
                ("MetaLeft", true),
                ("KeyV", true),
                ("KeyV", false),
                ("MetaLeft", false),
                ("MetaLeft", true),
                ("ShiftLeft", true),
                ("KeyS", true),
                ("KeyS", false),
                ("ShiftLeft", false),
                ("MetaLeft", false),
                ("PrintScreen", true),
                ("PrintScreen", false),
                ("AltLeft", true),
                ("Tab", true),
                ("Tab", false),
                ("AltLeft", false),
                ("MetaLeft", true),
                ("MetaLeft", false),
                ("AltLeft", true),
                ("F4", true),
                ("F4", false),
                ("AltLeft", false),
            ];
            if keys != expected.map(|(code, down)| (code.to_owned(), down)) {
                return Err(format!(
                    "system shortcut edges escaped or changed: {keys:?}; input state={}",
                    unsafe { av_input_state(pointer as *mut c_void) }
                ));
            }
            inject(&[(0xa2, true)])?;
            Ok(json!({"capturedEdges":keys.len(),"heldCtrl":true}))
        } else if phase == "controls" {
            use windows::Win32::{
                Foundation::POINT,
                Graphics::Gdi::ClientToScreen,
                UI::{
                    Input::KeyboardAndMouse::{
                        INPUT_MOUSE, MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP, MOUSEINPUT,
                    },
                    WindowsAndMessaging::{GetParent, SetCursorPos},
                },
            };
            let [x, y] = point.ok_or("quality slider position missing")?;
            let mut at = POINT { x, y };
            unsafe {
                let _ = ClientToScreen(GetParent(screen).map_err(|e| e.to_string())?, &mut at);
                SetCursorPos(at.x, at.y).map_err(|e| e.to_string())?;
            }
            let clicks: Vec<_> = [MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP]
                .into_iter()
                .map(|flags| INPUT {
                    r#type: INPUT_MOUSE,
                    Anonymous: INPUT_0 {
                        mi: MOUSEINPUT {
                            dwFlags: flags,
                            dwExtraInfo: 0x41695254,
                            ..Default::default()
                        },
                    },
                })
                .collect();
            if unsafe { SendInput(&clicks, std::mem::size_of::<INPUT>() as i32) } != 2 {
                return Err("quality control click failed".into());
            }
            std::thread::sleep(Duration::from_millis(300));
            if !INPUT_EVENTS
                .lock()
                .unwrap()
                .iter()
                .any(|e| matches!(e, InputEvent::ReleaseAll))
            {
                return Err("HTML control focus did not release held remote keys".into());
            }
            let before = INPUT_EVENTS.lock().unwrap().len();
            inject(&[
                (0x25, true),
                (0x25, false),
                (0x41, true),
                (0x41, false),
                (0xa2, false),
            ])?;
            if INPUT_EVENTS.lock().unwrap()[before..]
                .iter()
                .any(|e| matches!(e, InputEvent::Key { .. }))
            {
                return Err("HTML quality controls leaked local keys to remote input".into());
            }
            Ok(json!({"released":true,"controlKeysIsolated":true}))
        } else if phase == "hover" {
            use windows::Win32::{
                Foundation::RECT,
                UI::WindowsAndMessaging::{GetWindowRect, SetCursorPos},
            };
            INPUT_TEST.store(true, Ordering::Release);
            INPUT_EVENTS.lock().unwrap().clear();
            let mut bounds = RECT::default();
            unsafe {
                GetWindowRect(screen, &mut bounds).map_err(|e| e.to_string())?;
            }
            let move_to = |x, y| -> Result<(), String> {
                unsafe {
                    SetCursorPos(x, y).map_err(|e| e.to_string())?;
                }
                std::thread::sleep(Duration::from_millis(250));
                Ok(())
            };
            let captured = || unsafe { av_input_state(pointer as *mut c_void) & 4 != 0 };
            move_to(bounds.left + 60, bounds.top + 60)?;
            inject(&[(0xa2, true)])?;
            let before = INPUT_EVENTS.lock().unwrap().len();
            move_to(bounds.left + 60, bounds.top - 8)?;
            if captured() {
                return Err("hover leave retained remote capture".into());
            }
            if !INPUT_EVENTS.lock().unwrap()[before..]
                .iter()
                .any(|e| matches!(e, InputEvent::ReleaseAll))
            {
                return Err("hover leave failed to release held Ctrl".into());
            }
            inject(&[(0xa2, false)])?;
            let before = INPUT_EVENTS.lock().unwrap().len();
            move_to(bounds.left + 90, bounds.top + 90)?;
            if !captured() {
                return Err("hover entry needed a click".into());
            }
            inject(&[(0x42, true), (0x42, false)])?;
            let events = INPUT_EVENTS.lock().unwrap();
            if events[before..]
                .iter()
                .any(|e| matches!(e, InputEvent::MouseButton { .. }))
            {
                return Err("hover test unexpectedly clicked".into());
            }
            if events[before..]
                .iter()
                .filter(|e| matches!(e, InputEvent::Key{code,..} if code=="KeyB"))
                .count()
                != 2
            {
                return Err("hover entry did not forward actual keyboard input".into());
            }
            drop(events);
            INPUT_TEST.store(false, Ordering::Release);
            Ok(json!({"hoverWithoutClick":true,"leaveReleasesCtrl":true}))
        } else {
            focus()?;
            let before = INPUT_EVENTS.lock().unwrap().len();
            inject(&[(0x42, true), (0x42, false)])?;
            let resumed = INPUT_EVENTS.lock().unwrap()[before..]
                .iter()
                .filter(|e| matches!(e,InputEvent::Key{code,..} if code=="KeyB"))
                .count();
            INPUT_TEST.store(false, Ordering::Release);
            if resumed != 2 {
                return Err("returning to native video did not resume forwarding".into());
            }
            Ok(json!({"resumed":true}))
        }
    })
    .await
    .map_err(|e| e.to_string())?
}

unsafe extern "C" {
    fn av_video_window(window: *mut c_void) -> *mut c_void;
    fn av_input_state(window: *mut c_void) -> u32;
}

#[tauri::command]
fn hybrid_report(app: AppHandle, state: tauri::State<'_, Evidence>, report: Value) -> Value {
    use windows::Win32::{
        Foundation::{HWND, POINT, RECT},
        Graphics::Gdi::{CreateRectRgn, DeleteObject, GetWindowRgn, PtInRegion, ScreenToClient},
        UI::WindowsAndMessaging::{GetParent, GetWindowRect},
    };
    let sid = report["sid"].as_u64().unwrap_or(0) as u32;
    if let Some(size) = report["resize"].as_array() {
        app.get_webview_window(report["label"].as_str().unwrap_or("main"))
            .unwrap()
            .set_size(tauri::LogicalSize::new(
                size[0].as_f64().unwrap(),
                size[1].as_f64().unwrap(),
            ))
            .unwrap();
    }
    let mut result = json!({"attached": false});
    if let Some(entry) = registry().lock().unwrap().get(&(sid, 0)) {
        unsafe {
            let screen = HWND(av_video_window(entry.pointer as *mut c_void));
            let parent = GetParent(screen).unwrap();
            let mut bounds = RECT::default();
            GetWindowRect(screen, &mut bounds).unwrap();
            let mut top = POINT {
                x: bounds.left,
                y: bounds.top,
            };
            let _ = ScreenToClient(parent, &mut top);
            let webview_parent = entry.owner.as_deref().and_then(|label| app.get_webview_window(label))
                .and_then(|window| window.hwnd().ok()).is_some_and(|hwnd| hwnd == parent);
            result = json!({"attached": entry.owner, "webviewParent": webview_parent, "presented": av_presented(entry.pointer as *mut c_void),
                "rgbSum": av_readback(entry.pointer as *mut c_void), "inputState": av_input_state(entry.pointer as *mut c_void), "x": top.x, "y": top.y,
                "width": bounds.right-bounds.left, "height": bounds.bottom-bounds.top});
            if let (Some(x), Some(y)) = (report["x"].as_i64(), report["y"].as_i64()) {
                let region = CreateRectRgn(0, 0, 0, 0);
                GetWindowRgn(screen, region);
                result["nativeAtPoint"] =
                    json!(PtInRegion(region, x as i32 - top.x, y as i32 - top.y).as_bool());
                let _ = DeleteObject(region.into());
            }
        }
    }
    if report.get("stage").is_some()
        || report.get("done").is_some()
        || report.get("error").is_some()
    {
        eprintln!("hybrid UI evidence: {report} native={result}");
        state.0.lock().unwrap().push(report.clone());
    }
    if report.get("done").is_some() || report.get("error").is_some() {
        std::thread::spawn(move || {
            let hold = std::env::var("AIRHAND_HYBRID_HOLD_MS")
                .ok()
                .and_then(|s| s.parse().ok())
                .unwrap_or(1000);
            std::thread::sleep(Duration::from_millis(hold));
            app.exit(0);
        });
    }
    result
}

#[test]
#[ignore = "requires Vite on localhost:1420, a local relay, and an interactive Windows desktop"]
fn hybrid_webview_original_components_and_native_video() {
    run_hybrid("/tests/hybrid-driver.ts");
}

#[test]
#[ignore = "requires Vite on localhost:1420, a local relay, and an interactive Windows desktop"]
fn independent_webview_embeds_native_video_and_retains_console() {
    run_hybrid("/tests/independent-hybrid-driver.ts");
}

fn run_hybrid(driver: &str) {
    let runtime = tokio::runtime::Runtime::new().unwrap();
    tauri::async_runtime::set(runtime.handle().clone());
    let _enter = runtime.enter();
    crate::host::ending::set_lock_on_end(false);
    let hub = crate::status::new_hub();
    let host = crate::host::HostService::start(hub.clone(), crate::host::HostCode::default());
    let start = Instant::now();
    let (code, pairing) = loop {
        let status = hub.borrow();
        if let Some(code) = status.host.code {
            break (code.to_string(), status.host.pairing.clone());
        }
        assert!(
            start.elapsed() < Duration::from_secs(20),
            "local relay not available"
        );
        drop(status);
        std::thread::sleep(Duration::from_millis(50));
    };
    let args = json!({"code": code, "pairing": pairing,
        "layoutOnly": std::env::var_os("AIRHAND_HYBRID_LAYOUT_ONLY").is_some()});
    let script = format!(
        "if (!window.__hybridStarted) {{ window.__hybridStarted=true; import('{driver}').then(m=>m.run({args})).catch(e=>window.__TAURI_INTERNALS__.invoke('hybrid_report',{{report:{{error:String(e),stack:e.stack}}}})); }}"
    );
    let app = tauri::Builder::default()
        .any_thread()
        .device_event_filter(tauri::DeviceEventFilter::Always)
        .manage(Evidence::default())
        .manage(crate::AppState {
            hub,
            services: Mutex::new(crate::Services {
                host: Some(crate::Hosting::InProcess(host)),
                controller: None,
            }),
            console_opening: AtomicBool::new(false),
            webview_dirs: Mutex::default(),
            service_mode: false,
            console: Default::default(),
            updater: Default::default(),
        })
        .invoke_handler(tauri::generate_handler![
            hybrid_report,
            hybrid_input,
            crate::native_decoders,
            crate::native_focus,
            crate::native_layout,
            crate::native_blur,
            crate::console_url,
            crate::local_host_info,
            crate::host_settings,
            crate::set_language,
            crate::clipboard_text,
            crate::set_fullscreen,
            crate::window_fullscreen,
            crate::warp_pointer,
            crate::popout_set_fullscreen,
            crate::popout_fullscreen,
            crate::popout_focus,
            crate::popout_close,
            crate::devices_load,
            crate::devices_save,
            crate::server_config,
            crate::connection_force_relay,
            crate::set_connection_force_relay,
            crate::update_status
        ])
        .on_page_load(move |webview, payload| {
            if webview.label() == "main"
                && matches!(payload.event(), tauri::webview::PageLoadEvent::Finished)
            {
                let _ = webview.eval(&script);
            }
        })
        .on_window_event(|window, event| {
            if matches!(
                event,
                tauri::WindowEvent::CloseRequested { .. } | tauri::WindowEvent::Destroyed
            ) {
                detach_owner(window.label());
            }
        })
        .setup(|app| {
            crate::open_console(app.handle());
            let handle = app.handle().clone();
            std::thread::spawn(move || {
                std::thread::sleep(Duration::from_secs(180));
                handle.exit(99);
            });
            Ok(())
        })
        .build(tauri::generate_context!())
        .unwrap();
    let reports = app.state::<Evidence>().0.clone();
    app.run_return(move |app, event| {
        if matches!(event, tauri::RunEvent::Exit) {
            detach_owner("main");
            let state = app.state::<crate::AppState>();
            state.hub.send_modify(|status| status.console = false);
            state.services.lock().unwrap().host = None;
        }
    });
    drop(_enter);
    runtime.shutdown_background();
    let reports = reports.lock().unwrap();
    assert!(
        !reports.iter().any(|r| r.get("error").is_some()),
        "hybrid UI failed: {reports:?}"
    );
    assert!(
        reports.iter().any(|r| r["done"] == true),
        "hybrid UI did not finish: {reports:?}"
    );
}
