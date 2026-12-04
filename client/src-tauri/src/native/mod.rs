//! The Windows presenter owns the authenticated session's video and input.
//! Clipboard, files, encryption and reconnect credentials stay in airhand-link.
use std::collections::HashMap;
use std::ffi::{CStr, CString, c_char, c_void};
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::{Arc, Mutex, OnceLock, Weak};

use airhand_link::controller::{
    Command, ConnectOptions, ControllerService, SessionEvent, SessionUi, UiClosed,
};
use airhand_proto::{
    media,
    session::{Codec, InputEvent, QualitySettings},
};
use tauri::{AppHandle, Manager, WebviewWindow};

type Callback = unsafe extern "C" fn(*mut c_void, u32, u32, u32, *const c_char);
unsafe extern "C" {
    #[cfg(test)]
    fn av_open(
        title: *const c_char,
        callback: Callback,
        context: *mut c_void,
        codec: u32,
        fps: u32,
        bitrate: u32,
        short: u32,
    ) -> *mut c_void;
    fn av_open_embedded(
        title: *const c_char,
        callback: Callback,
        context: *mut c_void,
        codec: u32,
        fps: u32,
        bitrate: u32,
        short: u32,
    ) -> *mut c_void;
    fn av_embed(
        window: *mut c_void,
        parent: *mut c_void,
        bounds: *const NativeRect,
        crop: *const f32,
        holes: *const NativeHole,
        count: usize,
        visible: bool,
    );
    fn av_blur(window: *mut c_void);
    fn av_detach(window: *mut c_void);
    fn av_push(
        window: *mut c_void,
        data: *const u8,
        len: usize,
        codec: u32,
        width: u32,
        height: u32,
        seq: u32,
        key: bool,
        timestamp: u64,
    ) -> bool;
    fn av_update(window: *mut c_void, kind: u32, text: *const c_char, a: u32, b: u32);
    fn av_close(window: *mut c_void);
    fn av_capabilities() -> u32;
    fn av_focus(window: *mut c_void);
    fn av_cursor(window: *mut c_void, packet: *const u8, len: usize);
    #[cfg(test)]
    fn av_video_window(window: *mut c_void) -> windows::Win32::Foundation::HWND;
    #[cfg(test)]
    fn av_processor_creations(window: *mut c_void) -> u64;
    #[cfg(test)]
    fn av_cursor_state(window: *mut c_void) -> u64;
    #[cfg(test)]
    fn av_frame_timing(window: *mut c_void, values: *mut f64, reset: bool) -> bool;
    #[cfg(test)]
    fn av_presented(window: *mut c_void) -> u64;
    #[cfg(test)]
    fn av_readback(window: *mut c_void) -> u64;
}

fn text(value: &str) -> CString {
    CString::new(value.replace('\0', "")).unwrap()
}
struct Entry {
    pointer: usize,
    owner: Option<String>,
    bridge: Arc<Bridge>,
}
fn registry() -> &'static Mutex<HashMap<(u32, u8), Entry>> {
    static WINDOWS: OnceLock<Mutex<HashMap<(u32, u8), Entry>>> = OnceLock::new();
    WINDOWS.get_or_init(Mutex::default)
}

#[derive(Clone, Copy, serde::Deserialize)]
#[repr(C)]
struct NativeRect {
    left: i32,
    top: i32,
    right: i32,
    bottom: i32,
}
#[derive(Clone, serde::Deserialize)]
#[repr(C)]
struct NativeHole {
    left: i32,
    top: i32,
    right: i32,
    bottom: i32,
    #[serde(default)]
    radii: [i32; 4],
}
#[derive(Clone, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct Surface {
    stream: u8,
    x: i32,
    y: i32,
    width: u32,
    height: u32,
    crop: [f32; 4],
    holes: Vec<NativeHole>,
    #[serde(default)]
    cursor_scale: Option<f32>,
}
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct Layout {
    sid: u32,
    label: Option<String>,
    surfaces: Vec<Surface>,
    relative: bool,
    swap_modifiers: bool,
    interactive: bool,
    settings: QualitySettings,
    #[serde(default = "enabled")]
    local_cursor: bool,
}
fn enabled() -> bool {
    true
}
#[derive(Clone)]
struct Placement {
    parent: usize,
    owner: String,
    surface: Surface,
    mode: u32,
}
fn placements() -> &'static Mutex<HashMap<(u32, u8), Placement>> {
    static LAYOUTS: OnceLock<Mutex<HashMap<(u32, u8), Placement>>> = OnceLock::new();
    LAYOUTS.get_or_init(Mutex::default)
}
fn apply_placement(pointer: usize, placement: &Placement) {
    let surface = &placement.surface;
    let bounds = NativeRect {
        left: surface.x,
        top: surface.y,
        right: surface.x.saturating_add(surface.width as i32),
        bottom: surface.y.saturating_add(surface.height as i32),
    };
    unsafe {
        av_update(
            pointer as *mut c_void,
            7,
            text("").as_ptr(),
            placement.mode,
            0,
        );
        av_update(
            pointer as *mut c_void,
            8,
            text("").as_ptr(),
            (surface.cursor_scale.unwrap_or(1.0) * 1000.0).round() as u32,
            u32::from(placement.mode & 8 != 0),
        );
        av_embed(
            pointer as *mut c_void,
            placement.parent as *mut c_void,
            &bounds,
            surface.crop.as_ptr(),
            surface.holes.as_ptr(),
            surface.holes.len(),
            true,
        );
    }
}
pub fn set_layout(
    app: AppHandle,
    caller: WebviewWindow,
    value: serde_json::Value,
) -> Result<(), airhand_link::Problem> {
    let layout: Layout = serde_json::from_value(value).map_err(airhand_link::Problem::failed)?;
    let target = match layout.label.as_deref() {
        None => caller,
        Some(label) if label.starts_with("popout-") => app
            .get_webview_window(label)
            .ok_or(airhand_link::Problem::NoSession)?,
        Some(_) => {
            return Err(airhand_link::Problem::failed(
                "invalid native viewport owner",
            ));
        }
    };
    if layout.surfaces.len() > airhand_proto::MAX_STREAMS as usize
        || layout.surfaces.iter().any(|surface| {
            surface.stream >= airhand_proto::MAX_STREAMS
                || surface.width > 32768
                || surface.height > 32768
                || surface.width == 0
                || surface.height == 0
                || surface.holes.len() > 128
                || surface
                    .crop
                    .iter()
                    .any(|v| !v.is_finite() || !(0.0..=1.0).contains(v))
                || surface.crop[0] >= surface.crop[2]
                || surface.crop[1] >= surface.crop[3]
                || surface
                    .cursor_scale
                    .is_some_and(|scale| !scale.is_finite() || !(0.01..=16.0).contains(&scale))
        })
    {
        return Err(airhand_link::Problem::failed(
            "invalid native viewport geometry",
        ));
    }
    let parent = target.hwnd().map_err(airhand_link::Problem::failed)?.0 as usize;
    let owner = target.label().to_owned();
    let mut windows = registry().lock().unwrap();
    if !windows.keys().any(|(sid, _)| *sid == layout.sid) {
        return Err(airhand_link::Problem::NoSession);
    }
    let mut pending = placements().lock().unwrap();
    pending.retain(|&(sid, stream), placement| {
        sid != layout.sid
            || placement.owner != owner
            || layout
                .surfaces
                .iter()
                .any(|surface| surface.stream == stream)
    });
    for (&(sid, stream), entry) in windows.iter_mut() {
        if sid == layout.sid
            && entry.owner.as_deref() == Some(&owner)
            && !layout
                .surfaces
                .iter()
                .any(|surface| surface.stream == stream)
        {
            unsafe { av_detach(entry.pointer as *mut c_void) };
            entry.owner = None;
            pending.remove(&(sid, stream));
        }
    }
    for surface in layout.surfaces {
        let key = (layout.sid, surface.stream);
        let placement = Placement {
            parent,
            owner: owner.clone(),
            surface,
            mode: u32::from(layout.relative)
                | u32::from(layout.swap_modifiers) << 1
                | u32::from(layout.interactive) << 2
                | u32::from(layout.local_cursor) << 3,
        };
        if let Some(entry) = windows.get_mut(&key) {
            entry.owner = Some(owner.clone());
            *entry.bridge.settings.lock().unwrap() = layout.settings;
            apply_placement(entry.pointer, &placement);
        }
        pending.insert(key, placement);
    }
    Ok(())
}
pub fn blur(sid: u32) {
    for (&(session, _), entry) in registry().lock().unwrap().iter() {
        if sid == session {
            unsafe { av_blur(entry.pointer as *mut c_void) };
        }
    }
}
pub fn detach_owner(owner: &str) {
    let mut windows = registry().lock().unwrap();
    let mut pending = placements().lock().unwrap();
    pending.retain(|_, placement| placement.owner != owner);
    for (&key, entry) in windows.iter_mut() {
        if entry.owner.as_deref() == Some(owner) {
            unsafe { av_detach(entry.pointer as *mut c_void) };
            entry.owner = None;
            pending.remove(&key);
        }
    }
}

#[cfg(test)]
pub(crate) fn test_metrics(sid: u32) -> Option<(u64, u64)> {
    registry()
        .lock()
        .unwrap()
        .get(&(sid, 0))
        .map(|entry| unsafe {
            (
                av_presented(entry.pointer as *mut c_void),
                av_readback(entry.pointer as *mut c_void),
            )
        })
}

#[cfg(test)]
pub(crate) fn test_embedded_presenter(sid: u32) -> bool {
    use windows::Win32::UI::WindowsAndMessaging::{GetAncestor, IsWindowVisible, GA_ROOT};
    registry().lock().unwrap().get(&(sid, 0)).is_some_and(|entry| unsafe {
        let video = av_video_window(entry.pointer as *mut c_void);
        let root = GetAncestor(video, GA_ROOT);
        entry.owner.is_some() || !IsWindowVisible(root).as_bool()
    })
}

pub fn native_decoders() -> Vec<Codec> {
    let mask = unsafe { av_capabilities() };
    [Codec::H264, Codec::H265, Codec::AV1]
        .into_iter()
        .filter(|codec| mask & (1 << codec.code()) != 0)
        .collect()
}

pub fn native_focus(_app: AppHandle, sid: u32, stream: u8) {
    if let Some(entry) = registry().lock().unwrap().get(&(sid, stream)) {
        unsafe { av_focus(entry.pointer as *mut c_void) };
    }
}


struct Bridge {
    service: Weak<ControllerService>,
    ui: Arc<dyn SessionUi>,
    sid: AtomicU32,
    settings: Arc<Mutex<QualitySettings>>,
    closed: Arc<AtomicBool>,
    stream: u8,
}

impl Bridge {
    fn send(&self, command: Command) {
        if let Some(service) = self.service.upgrade() {
            if let Err(error) = service.command(command) {
                tracing::debug!(?error, "native command ended");
            }
        }
    }
    fn settings(&self, settings: QualitySettings) {
        *self.settings.lock().unwrap() = settings;
        self.send(Command::Settings {
            sid: self.sid.load(Ordering::Acquire),
            settings,
        });
        let _ = self.ui.event(SessionEvent::NativeSettings { settings });
    }
    fn combo(&self, codes: &[&str]) {
        let events = codes
            .iter()
            .map(|code| InputEvent::Key {
                code: (*code).into(),
                down: true,
            })
            .chain(codes.iter().rev().map(|code| InputEvent::Key {
                code: (*code).into(),
                down: false,
            }))
            .collect();
        self.send(Command::Input {
            sid: self.sid.load(Ordering::Acquire),
            events,
        });
    }
}

unsafe extern "C" fn callback(
    context: *mut c_void,
    kind: u32,
    a: u32,
    b: u32,
    value: *const c_char,
) {
    // No unwinding may cross the native window procedure.
    let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let bridge = unsafe { &*(context as *const Bridge) };
        let sid = bridge.sid.load(Ordering::Acquire);
        let value = if value.is_null() {
            ""
        } else {
            unsafe { CStr::from_ptr(value) }.to_str().unwrap_or("")
        };
        match kind {
            1 => {
                if let Some(service) = bridge.service.upgrade() {
                    let _ = service.ack(sid, bridge.stream, a);
                }
            }
            2 => bridge.send(Command::Keyframe {
                sid,
                stream: bridge.stream,
            }),
            3 => {
                if let Ok(mut event) = serde_json::from_str::<InputEvent>(value) {
                    if let InputEvent::MouseMove { stream, .. } = &mut event {
                        *stream = bridge.stream;
                    }
                    #[cfg(all(test, feature = "native-gui-tests"))]
                    if hybrid::intercept(&event) {
                        return;
                    }
                    bridge.send(Command::Input {
                        sid,
                        events: vec![event],
                    });
                }
            }
            4 => match a {
                104 => {
                    if let Ok(settings) = serde_json::from_str(value) {
                        bridge.settings(settings);
                    }
                }
                105 => match b {
                    0 => bridge.combo(&["MetaLeft", "KeyV"]),
                    1 => bridge.combo(&["MetaLeft", "ShiftLeft", "KeyS"]),
                    2 => bridge.combo(&["PrintScreen"]),
                    3 => bridge.combo(&["AltLeft", "Tab"]),
                    _ => bridge.combo(&["ControlLeft", "ShiftLeft", "Escape"]),
                },
                106 => {
                    bridge.send(Command::ClipboardSync {
                        sid,
                        enabled: b != 0,
                    });
                    let _ = bridge.ui.event(SessionEvent::NativeAction {
                        action: "clipboard".into(),
                        enabled: b != 0,
                    });
                }
                107 | 108 => {
                    let _ = bridge.ui.event(SessionEvent::NativeAction {
                        action: if a == 107 { "audio" } else { "mic" }.into(),
                        enabled: b != 0,
                    });
                }
                109 => {
                    bridge.send(Command::Privacy { sid, on: b != 0 });
                    let _ = bridge.ui.event(SessionEvent::NativeAction {
                        action: "privacy".into(),
                        enabled: b != 0,
                    });
                }
                114 => {
                    if !bridge.closed.swap(true, Ordering::AcqRel) {
                        bridge.send(Command::Disconnect { sid });
                        let _ = bridge.ui.event(SessionEvent::Closed {
                            reason: airhand_link::Problem::SessionEnded,
                            retry: false,
                        });
                    }
                }
                120 => bridge.send(Command::Display {
                    sid,
                    index: b as u8,
                }),
                121 => {
                    let _ = bridge.ui.event(SessionEvent::NativeAction {
                        action: "activate".into(),
                        enabled: true,
                    });
                }
                122 => {
                    let _ = bridge.ui.event(SessionEvent::NativeAction {
                        action: "capture".into(),
                        enabled: b != 0,
                    });
                }
                123 | 124 => {
                    let _ = bridge.ui.event(SessionEvent::NativeAction {
                        action: if a == 123 { "foreground" } else { "relativeMouse" }.into(),
                        enabled: b != 0,
                    });
                }
                _ => {}
            },
            6 => {
                if let Ok([x, y]) = serde_json::from_str::<[i32; 2]>(value) {
                    let _ = bridge.ui.event(SessionEvent::NativePointer {
                        stream: bridge.stream,
                        kind: match a {
                            1 => "down",
                            2 => "leave",
                            _ => "move",
                        }
                        .into(),
                        x,
                        y,
                        buttons: b as u8,
                    });
                }
            }
            5 => {
                tracing::warn!(codec = a, detail = value, "native decoder failed");
                if a != Codec::H264.code() {
                    let mut settings = *bridge.settings.lock().unwrap();
                    settings.codec = Codec::H264;
                    bridge.settings(settings);
                    bridge.send(Command::Keyframe { sid, stream: 0 });
                }
            }
            _ => {}
        }
    }));
}

struct Window {
    pointer: usize,
    bridge: Arc<Bridge>,
}
impl Window {
    fn update(&self, kind: u32, value: &str, a: u32, b: u32) {
        unsafe {
            av_update(
                self.pointer as *mut c_void,
                kind,
                text(value).as_ptr(),
                a,
                b,
            )
        };
    }
}
impl Drop for Window {
    fn drop(&mut self) {
        {
            let sid = self.bridge.sid.load(Ordering::Acquire);
            let mut windows = registry().lock().unwrap();
            windows.remove(&(sid, self.bridge.stream));
            let mut pending = placements().lock().unwrap();
            pending.remove(&(sid, self.bridge.stream));
            if !windows.keys().any(|(session, _)| *session == sid) {
                pending.retain(|(session, _), _| *session != sid);
            }
        }
        unsafe { av_close(self.pointer as *mut c_void) };
    }
}

struct NativeUi {
    bridge: Arc<Bridge>,
    code: String,
    initial_flags: u32,
    window: Mutex<Option<Window>>,
    extra: Mutex<HashMap<u8, Arc<NativeUi>>>,
    hello: Arc<Mutex<Option<SessionEvent>>>,
    cursor: Arc<Mutex<CursorCache>>,
}

/// Replay session-wide cursor slots when an additional display creates its HWND.
/// Keep the active slot even when a visibility-only packet has no shape field.
#[derive(Default)]
struct CursorCache {
    slots: HashMap<u8, Vec<u8>>,
    current: Option<Vec<u8>>,
}
impl CursorCache {
    fn update(&mut self, packet: &[u8]) -> bool {
        if media::Kind::of(packet) != Some(media::Kind::Cursor) {
            return false;
        }
        let flags = packet[1];
        if flags & 6 != 0 && packet[2] >= airhand_proto::session::CURSOR_SLOTS {
            return false;
        }
        if flags & 2 != 0 {
            let word = |i| u16::from_le_bytes([packet[i], packet[i + 1]]) as usize;
            let (w, h, hx, hy) = (word(8), word(10), word(12), word(14));
            if w == 0
                || h == 0
                || w > 256
                || h > 256
                || hx >= w
                || hy >= h
                || media::payload(packet).map_or(0, |p| p.len()) != w * h * 4
            {
                return false;
            }
            self.slots.insert(packet[2], packet.to_vec());
        }
        let previous = self
            .current
            .as_ref()
            .filter(|p| p[1] & 4 != 0)
            .map(|p| p[2]);
        let selected = if flags & 6 != 0 && self.slots.contains_key(&packet[2]) {
            Some(packet[2])
        } else {
            previous
        };
        let mut current = packet[..media::header_len(packet).unwrap()].to_vec();
        current[1] &= !6;
        if let Some(slot) = selected {
            current[1] |= 4;
            current[2] = slot;
        }
        self.current = Some(current);
        true
    }
    fn replay(&self, pointer: usize) {
        for packet in self.slots.values().chain(self.current.iter()) {
            unsafe {
                av_cursor(pointer as *mut c_void, packet.as_ptr(), packet.len());
            }
        }
    }
}

pub fn wrap(
    service: Arc<ControllerService>,
    ui: Arc<dyn SessionUi>,
    code: &str,
    options: &mut ConnectOptions,
    clipboard: bool,
) -> Arc<dyn SessionUi> {
    let supported = native_decoders();
    if !supported.contains(&options.settings.codec) {
        options.settings.codec = Codec::H264;
    }
    Arc::new(NativeUi {
        bridge: Arc::new(Bridge {
            service: Arc::downgrade(&service),
            ui,
            sid: AtomicU32::new(0),
            settings: Arc::new(Mutex::new(options.settings)),
            closed: Arc::new(AtomicBool::new(false)),
            stream: 0,
        }),
        code: code.into(),
        initial_flags: u32::from(options.audio)
            | (u32::from(clipboard) << 1)
            | (u32::from(options.privacy) << 2),
        window: Mutex::new(None),
        extra: Mutex::default(),
        hello: Arc::default(),
        cursor: Arc::default(),
    })
}

impl SessionUi for NativeUi {
    fn connected(&self, sid: u32) {
        self.bridge.sid.store(sid, Ordering::Release);
    }
    fn native_window(&self) -> bool {
        true
    }
    fn packet(&self, packet: Vec<u8>) -> Result<(), UiClosed> {
        if media::Kind::of(&packet) == Some(media::Kind::Cursor) {
            if !self.cursor.lock().unwrap().update(&packet) {
                return Ok(());
            }
            if let Some(window) = self.window.lock().unwrap().as_ref() {
                unsafe {
                    av_cursor(window.pointer as *mut c_void, packet.as_ptr(), packet.len());
                }
            }
            for child in self.extra.lock().unwrap().values() {
                if let Some(window) = child.window.lock().unwrap().as_ref() {
                    unsafe {
                        av_cursor(window.pointer as *mut c_void, packet.as_ptr(), packet.len());
                    }
                }
            }
            // The existing UI still needs visibility for automatic relative mode.
            return self.bridge.ui.packet(packet);
        }
        if let Some(header) = media::VideoHeader::decode_any(&packet) {
            if !header.codec.is_known() {
                if let Some(service) = self.bridge.service.upgrade() {
                    let _ = service.ack(
                        self.bridge.sid.load(Ordering::Acquire),
                        header.stream,
                        header.seq,
                    );
                }
                let mut settings = *self.bridge.settings.lock().unwrap();
                settings.codec = Codec::H264;
                self.bridge.settings(settings);
                return Ok(());
            }
            if header.stream != self.bridge.stream {
                if header.stream >= airhand_proto::MAX_STREAMS {
                    return Err(UiClosed);
                }
                let child = {
                    let mut extra = self.extra.lock().unwrap();
                    extra
                        .entry(header.stream)
                        .or_insert_with(|| {
                            Arc::new(NativeUi {
                                bridge: Arc::new(Bridge {
                                    service: self.bridge.service.clone(),
                                    ui: self.bridge.ui.clone(),
                                    sid: AtomicU32::new(self.bridge.sid.load(Ordering::Acquire)),
                                    settings: self.bridge.settings.clone(),
                                    closed: self.bridge.closed.clone(),
                                    stream: header.stream,
                                }),
                                code: self.code.clone(),
                                initial_flags: self.initial_flags,
                                window: Mutex::new(None),
                                extra: Mutex::default(),
                                hello: self.hello.clone(),
                                cursor: self.cursor.clone(),
                            })
                        })
                        .clone()
                };
                if child.window.lock().unwrap().is_none() {
                    let hello = self.hello.lock().unwrap().clone().ok_or(UiClosed)?;
                    child.event(hello)?;
                }
                return child.packet(packet);
            }
            let window = self.window.lock().unwrap();
            if let Some(window) = window.as_ref() {
                let payload = media::payload(&packet).ok_or(UiClosed)?;
                let accepted = unsafe {
                    av_push(
                        window.pointer as *mut c_void,
                        payload.as_ptr(),
                        payload.len(),
                        header.codec.code(),
                        header.width.into(),
                        header.height.into(),
                        header.seq,
                        header.key,
                        header.capture_us,
                    )
                };
                if !accepted {
                    if let Some(service) = self.bridge.service.upgrade() {
                        let _ = service.ack(
                            self.bridge.sid.load(Ordering::Acquire),
                            header.stream,
                            header.seq,
                        );
                    }
                    self.bridge.send(Command::Keyframe {
                        sid: self.bridge.sid.load(Ordering::Acquire),
                        stream: header.stream,
                    });
                }
                return Ok(());
            }
            return Err(UiClosed);
        }
        // Existing audio, microphone and file workers remain attached to this session.
        self.bridge.ui.packet(packet)
    }
    fn event(&self, event: SessionEvent) -> Result<(), UiClosed> {
        match &event {
            SessionEvent::Hello {
                hostname,
                displays,
                current,
                codecs,
                ..
            } => {
                *self.hello.lock().unwrap() = Some(event.clone());
                let mut window = self.window.lock().unwrap();
                if window.is_none() {
                    let settings = *self.bridge.settings.lock().unwrap();
                    let title = text(&format!("{hostname} · {} · Airhand", self.code));
                    let pointer = unsafe {
                        av_open_embedded(
                            title.as_ptr(),
                            callback,
                            Arc::as_ptr(&self.bridge) as *mut c_void,
                            settings.codec.code(),
                            settings.fps.into(),
                            settings.bitrate_kbps,
                            settings.max_short.into(),
                        )
                    };
                    if pointer.is_null() {
                        tracing::error!("native session window initialization failed");
                        return Err(UiClosed);
                    }
                    let key = (self.bridge.sid.load(Ordering::Acquire), self.bridge.stream);
                    let mut windows = registry().lock().unwrap();
                    let pending = placements().lock().unwrap();
                    let placement = pending.get(&key);
                    windows.insert(
                        key,
                        Entry {
                            pointer: pointer as usize,
                            bridge: self.bridge.clone(),
                            owner: placement.map(|p| p.owner.clone()),
                        },
                    );
                    if let Some(placement) = placement {
                        apply_placement(pointer as usize, placement);
                    }
                    *window = Some(Window {
                        pointer: pointer as usize,
                        bridge: self.bridge.clone(),
                    });
                    self.cursor.lock().unwrap().replay(pointer as usize);
                }
                let window = window.as_ref().unwrap();
                window.update(9, "", u32::from(self.bridge.settings.lock().unwrap().adaptive), 0);
                window.update(4, "", self.initial_flags, 0);
                window.update(
                    0,
                    &format!("{}|{}", hostname.replace('|', " "), self.code),
                    0,
                    0,
                );
                let names = displays
                    .iter()
                    .map(|display| format!("{}:{}", display.index, display.name.replace('|', " ")))
                    .collect::<Vec<_>>()
                    .join("|");
                window.update(2, &names, u32::from(*current), 0);
                let mask = codecs
                    .iter()
                    .fold(0u32, |mask, codec| mask | 1 << codec.code());
                window.update(3, "", mask, 0);
                let mut settings = *self.bridge.settings.lock().unwrap();
                let local = native_decoders();
                if !codecs.contains(&settings.codec) || !local.contains(&settings.codec) {
                    settings.codec = [Codec::AV1, Codec::H265, Codec::H264]
                        .into_iter()
                        .find(|codec| local.contains(codec) && codecs.contains(codec))
                        .unwrap_or(Codec::H264);
                    self.bridge.settings(settings);
                }
            }
            SessionEvent::Displays {
                displays, current, ..
            } => {
                if let Some(window) = self.window.lock().unwrap().as_ref() {
                    let names = displays
                        .iter()
                        .map(|display| {
                            format!("{}:{}", display.index, display.name.replace('|', " "))
                        })
                        .collect::<Vec<_>>()
                        .join("|");
                    window.update(2, &names, u32::from(*current), 0);
                }
            }
            SessionEvent::Stats {
                fps,
                kbps,
                rtt_ms,
                direct,
                ..
            } => {
                if let Some(window) = self.window.lock().unwrap().as_ref() {
                    window.update(
                        1,
                        &format!(
                            "{fps:.0} fps  {kbps:.0} kbps  {:.0} ms  {}",
                            rtt_ms.unwrap_or(0.0),
                            if *direct { "直连" } else { "中转" }
                        ),
                        0,
                        0,
                    );
                }
            }
            SessionEvent::Mic { state, detail } => {
                if let Some(window) = self.window.lock().unwrap().as_ref() {
                    window.update(5, detail.as_deref().unwrap_or(""), state.code(), 0);
                }
            }
            SessionEvent::Privacy { state, detail } => {
                if let Some(window) = self.window.lock().unwrap().as_ref() {
                    window.update(6, detail.as_deref().unwrap_or(""), state.code(), 0);
                }
            }
            SessionEvent::Closed { .. } => {
                self.window.lock().unwrap().take();
                self.extra.lock().unwrap().clear();
            }
            _ => {}
        }
        if self.bridge.stream == 0 {
            self.bridge.ui.event(event)
        } else {
            Ok(())
        }
    }
}

#[cfg(all(test, feature = "native-gui-tests"))]
mod hybrid;
#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{Duration, Instant};

    type Observed = Mutex<Vec<(u32, u32, String)>>;
    #[test]
    fn native_cursor_cache_retains_shape_across_visibility_and_rejects_bad_images() {
        use airhand_proto::session::{CursorShape, CursorVisibility};
        let mut cache = CursorCache::default();
        let packet = media::cursor_packet(&media::CursorState {
            visibility: CursorVisibility::Shown,
            shape: Some(media::CursorSlot {
                slot: 7,
                image: Some(CursorShape {
                    width: 2,
                    height: 3,
                    hot_x: 1,
                    hot_y: 2,
                    rgba: vec![255; 24],
                }),
            }),
        });
        assert!(cache.update(&packet));
        assert_eq!(cache.slots.len(), 1);
        assert_eq!(cache.current.as_ref().unwrap()[1..3], [5, 7]);
        let hidden = media::cursor_packet(&media::CursorState {
            visibility: CursorVisibility::Hidden,
            shape: None,
        });
        assert!(cache.update(&hidden));
        assert_eq!(cache.current.as_ref().unwrap()[1..3], [4, 7]);
        let mut malformed = packet.clone();
        malformed[12] = 2;
        assert!(!cache.update(&malformed));
        assert!(!cache.update(&packet[..packet.len() - 1]));
        let mut bad_slot = packet.clone();
        bad_slot[2] = 32;
        assert!(!cache.update(&bad_slot));
        assert_eq!(cache.slots[&7], packet);
    }
    unsafe extern "C" fn observe(
        context: *mut c_void,
        kind: u32,
        a: u32,
        _b: u32,
        value: *const c_char,
    ) {
        let observed = unsafe { &*(context as *const Observed) };
        let value = if value.is_null() {
            String::new()
        } else {
            unsafe { CStr::from_ptr(value) }
                .to_string_lossy()
                .into_owned()
        };
        observed.lock().unwrap().push((kind, a, value));
    }

    fn access_units(data: &[u8], hevc: bool) -> Vec<&[u8]> {
        let mut starts = Vec::new();
        let mut index = 0;
        while index + 5 < data.len() {
            let prefix = if data[index..].starts_with(&[0, 0, 0, 1]) {
                4
            } else if data[index..].starts_with(&[0, 0, 1]) {
                3
            } else {
                index += 1;
                continue;
            };
            let header = data[index + prefix];
            let aud = if hevc {
                (header >> 1) & 63 == 35
            } else {
                header & 31 == 9
            };
            if aud {
                starts.push(index);
            }
            index += prefix + 1;
        }
        assert!(
            !starts.is_empty(),
            "fixture must contain access-unit delimiters"
        );
        starts[0] = 0;
        starts.push(data.len());
        starts
            .windows(2)
            .map(|pair| &data[pair[0]..pair[1]])
            .collect()
    }

    fn exercise_native_window_input(window: *mut c_void, observed: &Observed) {
        use windows::Win32::Foundation::WPARAM;
        use windows::Win32::UI::Input::KeyboardAndMouse::{
            INPUT, INPUT_0, INPUT_KEYBOARD, KEYBD_EVENT_FLAGS, KEYBDINPUT, KEYEVENTF_KEYUP,
            SendInput, VIRTUAL_KEY,
        };
        use windows::Win32::UI::WindowsAndMessaging::{
            FindWindowW, GetForegroundWindow, MoveWindow, SendMessageW, WM_CLOSE, WM_COMMAND,
        };
        use windows::core::{PCWSTR, w};
        let inject = |edges: &[(u16, bool)]| {
            let inputs: Vec<_> = edges
                .iter()
                .map(|&(vk, down)| INPUT {
                    r#type: INPUT_KEYBOARD,
                    Anonymous: INPUT_0 {
                        ki: KEYBDINPUT {
                            wVk: VIRTUAL_KEY(vk),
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
            assert_eq!(
                unsafe { SendInput(&inputs, std::mem::size_of::<INPUT>() as i32) },
                inputs.len() as u32
            );
            std::thread::sleep(Duration::from_millis(100));
        };
        unsafe { av_focus(window) };
        std::thread::sleep(Duration::from_millis(100));
        let hwnd = unsafe { FindWindowW(w!("Airhand.Native.Session"), PCWSTR::null()) }.unwrap();
        let wait_ms = std::env::var("AIRHAND_NATIVE_FOCUS_WAIT_MS")
            .ok()
            .and_then(|value| value.parse().ok())
            .unwrap_or(15000);
        let deadline = Instant::now() + Duration::from_millis(wait_ms);
        eprintln!("native window ready for foreground input validation");
        while unsafe { GetForegroundWindow() } != hwnd && Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(100));
        }
        assert_eq!(
            unsafe { GetForegroundWindow() },
            hwnd,
            "native test window could not obtain focus"
        );
        // Physical Windows shortcuts pass through the real low-level hook.
        inject(&[(0x5b, true), (0x56, true), (0x56, false), (0x5b, false)]);
        inject(&[
            (0x5b, true),
            (0xa0, true),
            (0x53, true),
            (0x53, false),
            (0xa0, false),
            (0x5b, false),
        ]);
        inject(&[(0x2c, true), (0x2c, false)]);
        inject(&[(0xa4, true), (0x09, true), (0x09, false), (0xa4, false)]);
        assert_eq!(
            unsafe { GetForegroundWindow() },
            hwnd,
            "a system shortcut escaped the native window"
        );
        let events = observed.lock().unwrap();
        let keys: Vec<_> = events
            .iter()
            .filter(|event| event.0 == 3)
            .filter_map(|event| serde_json::from_str::<InputEvent>(&event.2).ok())
            .filter_map(|event| {
                if let InputEvent::Key { code, down } = event {
                    Some((code, down))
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
        ];
        assert_eq!(keys, expected.map(|(code, down)| (code.to_owned(), down)));
        drop(events);
        inject(&[(0xa2, true)]);
        let before = observed.lock().unwrap().len();
        unsafe { SendMessageW(hwnd, WM_COMMAND, Some(WPARAM(104)), None) };
        std::thread::sleep(Duration::from_millis(100));
        let quality = unsafe { FindWindowW(w!("Airhand.Native.Quality"), PCWSTR::null()) }.unwrap();
        inject(&[(0x41, true), (0x41, false), (0xa2, false)]);
        let events = observed.lock().unwrap();
        assert!(
            events[before..]
                .iter()
                .any(|event| event.0 == 3 && event.2.contains("releaseAll")),
            "toolbar focus did not release remote keys"
        );
        assert!(
            !events[before..]
                .iter()
                .any(|event| event.0 == 3 && event.2.contains("KeyA")),
            "quality controls leaked typing to the remote session"
        );
        drop(events);
        unsafe { SendMessageW(quality, WM_CLOSE, None, None) };
        unsafe { av_focus(window) };
        unsafe { MoveWindow(hwnd, 60, 60, 1100, 740, true) }.unwrap();
        assert!(
            unsafe { av_readback(window) } > 0,
            "resizing lost the displayed frame"
        );
        unsafe { SendMessageW(hwnd, WM_COMMAND, Some(WPARAM(112)), None) };
        assert!(
            unsafe { av_readback(window) } > 0,
            "fullscreen lost the displayed frame"
        );
        unsafe { SendMessageW(hwnd, WM_COMMAND, Some(WPARAM(112)), None) };
        assert!(
            unsafe { av_readback(window) } > 0,
            "leaving fullscreen lost the displayed frame"
        );
        eprintln!(
            "native input: Win+V, Win+Shift+S, PrintScreen, Alt+Tab captured; toolbar typing isolated; held Ctrl released; resize/fullscreen/restore retained actual frame"
        );
        if let Ok(hold) = std::env::var("AIRHAND_NATIVE_UI_HOLD_MS") {
            std::thread::sleep(Duration::from_millis(hold.parse().unwrap_or(0)));
        }
    }

    #[test]
    #[ignore = "requires an interactive Windows desktop and AIRHAND_NATIVE_TEST_DIR encoded fixtures"]
    fn native_window_decodes_and_presents_h264_and_hevc_1440p60() {
        let directory = std::path::PathBuf::from(
            std::env::var_os("AIRHAND_NATIVE_TEST_DIR").expect("fixture directory"),
        );
        let observed = Box::new(Observed::default());
        let window = unsafe {
            av_open(
                text("Airhand · MF + D3D11 验收").as_ptr(),
                observe,
                (&*observed as *const Observed).cast_mut().cast(),
                0,
                60,
                20000,
                0,
            )
        };
        assert!(!window.is_null(), "native window did not initialize");
        struct Close(*mut c_void);
        impl Drop for Close {
            fn drop(&mut self) {
                unsafe { av_close(self.0) };
            }
        }
        let _close = Close(window);
        eprintln!("native decoder capability mask = {:#x}", unsafe {
            av_capabilities()
        });
        for (codec, file) in [
            (0u32, "test-1440p60.h264"),
            (1, "test-1440p60.hevc"),
            (0, "test-1440p60.h264"),
        ] {
            let data = std::fs::read(directory.join(file)).unwrap();
            let frames = access_units(&data, codec == 1);
            assert!(frames.len() >= 120, "expected 120 actual encoded frames");
            let before = unsafe { av_presented(window) };
            let processors_before = unsafe { av_processor_creations(window) };
            let mut timing = [0.0; 4];
            unsafe {
                av_frame_timing(window, timing.as_mut_ptr(), true);
            }
            let start = Instant::now();
            for (index, frame) in frames.iter().take(120).enumerate() {
                let due = Duration::from_secs_f64(index as f64 / 60.0);
                if let Some(wait) = due.checked_sub(start.elapsed()) {
                    std::thread::sleep(wait);
                }
                assert!(
                    unsafe {
                        av_push(
                            window,
                            frame.as_ptr(),
                            frame.len(),
                            codec,
                            2560,
                            1440,
                            index as u32,
                            index % 60 == 0,
                            index as u64 * 16667,
                        )
                    },
                    "native video queue overflowed"
                );
            }
            let deadline = Instant::now() + Duration::from_secs(3);
            while unsafe { av_presented(window) } - before < 117 && Instant::now() < deadline {
                std::thread::sleep(Duration::from_millis(10));
            }
            let presented = unsafe { av_presented(window) } - before;
            let elapsed = start.elapsed();
            let readback = unsafe { av_readback(window) };
            let processors_created = unsafe { av_processor_creations(window) } - processors_before;
            assert!(unsafe { av_frame_timing(window, timing.as_mut_ptr(), false) });
            let errors: Vec<_> = observed
                .lock()
                .unwrap()
                .iter()
                .filter(|event| event.0 == 5)
                .cloned()
                .collect();
            eprintln!(
                "{file}: submitted=120 presented={presented} elapsed={:.3}s rate={:.2}fps actual_swapchain_rgb_sum={readback} errors={errors:?}",
                elapsed.as_secs_f64(),
                presented as f64 / elapsed.as_secs_f64()
            );
            assert!(
                errors.is_empty(),
                "Media Foundation or D3D11 failed: {errors:?}"
            );
            assert!(
                presented >= 117,
                "the actual decoder/presenter did not sustain delivery"
            );
            assert!(readback > 0, "actual swap-chain texture remained black");
            assert!(
                processors_created <= 1,
                "video processor was recreated per frame: {processors_created}"
            );
            eprintln!("video processor creations during stable playback: {processors_created}");
            eprintln!(
                "actual presentation intervals: mean={:.2}ms p95={:.2}ms max={:.2}ms samples={:.0}",
                timing[0], timing[1], timing[2], timing[3]
            );
            assert!(
                timing[1] < 35.0,
                "unstable local presentation pacing: {timing:?}"
            );
        }
        exercise_native_window_input(window, &observed);
        exercise_native_hover_and_cursor(window, &observed);
    }

    fn exercise_native_hover_and_cursor(window: *mut c_void, observed: &Observed) {
        use airhand_proto::session::{CursorShape, CursorVisibility};
        use windows::Win32::{
            Foundation::{HWND, LPARAM, RECT, WPARAM},
            UI::WindowsAndMessaging::{GetWindowRect, SendMessageW, SetCursorPos, WM_MOUSEMOVE},
        };
        unsafe {
            windows::Win32::UI::HiDpi::SetThreadDpiAwarenessContext(
                windows::Win32::UI::HiDpi::DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2,
            );
            av_focus(window);
        }
        std::thread::sleep(Duration::from_millis(250));
        unsafe extern "C" {
            fn av_video_window(window: *mut c_void) -> *mut c_void;
            fn av_input_state(window: *mut c_void) -> u32;
        }
        let screen = unsafe { HWND(av_video_window(window)) };
        let mut bounds = RECT::default();
        unsafe {
            GetWindowRect(screen, &mut bounds).unwrap();
        }
        let move_to = |x, y| {
            unsafe {
                SetCursorPos(x, y).unwrap();
            }
            std::thread::sleep(Duration::from_millis(180));
        };
        move_to(bounds.left + 60, bounds.top + 60);
        move_to(bounds.left + 30, bounds.top - 12);
        assert_eq!(
            unsafe { av_input_state(window) } & 4,
            0,
            "leaving video retained capture"
        );
        let before = observed.lock().unwrap().len();
        move_to(bounds.left + 60, bounds.top + 60);
        assert_eq!(
            unsafe { av_input_state(window) } & 7,
            7,
            "hover did not acquire input without clicking; full state={}",
            unsafe { av_input_state(window) }
        );
        let events = observed.lock().unwrap();
        assert!(
            events[before..]
                .iter()
                .any(|e| e.0 == 3 && e.2.contains("mouseMove"))
        );
        assert!(
            !events[before..]
                .iter()
                .any(|e| e.0 == 3 && e.2.contains("mouseButton"))
        );
        drop(events);
        let shape = media::cursor_packet(&media::CursorState {
            visibility: CursorVisibility::Shown,
            shape: Some(media::CursorSlot {
                slot: 4,
                image: Some(CursorShape {
                    width: 8,
                    height: 8,
                    hot_x: 2,
                    hot_y: 3,
                    rgba: [20, 140, 220, 255].repeat(64),
                }),
            }),
        });
        unsafe {
            av_cursor(window, shape.as_ptr(), shape.len());
        }
        std::thread::sleep(Duration::from_millis(150));
        let state = unsafe { av_cursor_state(window) };
        assert_eq!((state >> 8) & 4095, 2);
        assert_eq!((state >> 20) & 4095, 3);
        let cached = media::cursor_packet(&media::CursorState {
            visibility: CursorVisibility::Shown,
            shape: Some(media::CursorSlot {
                slot: 4,
                image: None,
            }),
        });
        unsafe {
            av_update(window, 8, text("").as_ptr(), 1500, 1);
            av_cursor(window, cached.as_ptr(), cached.len());
        }
        std::thread::sleep(Duration::from_millis(150));
        let state = unsafe { av_cursor_state(window) };
        assert_eq!((state >> 8) & 4095, 3);
        assert_eq!((state >> 20) & 4095, 5);
        let in_frame = media::cursor_packet(&media::CursorState {
            visibility: CursorVisibility::InFrame,
            shape: None,
        });
        unsafe {
            av_update(window, 8, text("").as_ptr(), 1500, 0);
            av_cursor(window, in_frame.as_ptr(), in_frame.len());
        }
        std::thread::sleep(Duration::from_millis(150));
        assert_eq!(
            unsafe { av_cursor_state(window) },
            0,
            "local cursor preference ignored"
        );
        unsafe {
            av_update(window, 8, text("").as_ptr(), 1000, 1);
        }
        // Dragging outside keeps capture until the physical button is released.
        use windows::Win32::UI::Input::KeyboardAndMouse::{
            INPUT_MOUSE, MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP, MOUSEINPUT,
        };
        let mouse_button = |down| {
            let event = INPUT {
                r#type: INPUT_MOUSE,
                Anonymous: INPUT_0 {
                    mi: MOUSEINPUT {
                        dwFlags: if down {
                            MOUSEEVENTF_LEFTDOWN
                        } else {
                            MOUSEEVENTF_LEFTUP
                        },
                        dwExtraInfo: 0x41695254,
                        ..Default::default()
                    },
                },
            };
            assert_eq!(
                unsafe { SendInput(&[event], std::mem::size_of::<INPUT>() as i32) },
                1
            );
            std::thread::sleep(Duration::from_millis(120));
        };
        mouse_button(true);
        move_to(bounds.left + 60, bounds.top - 12);
        let captured_while_dragging = unsafe { av_input_state(window) } & 4;
        mouse_button(false);
        assert_eq!(
            captured_while_dragging, 4,
            "edge crossing interrupted a held-button drag"
        );
        assert_eq!(
            unsafe { av_input_state(window) } & 4,
            0,
            "drag release outside did not restore local input"
        );
        // Grid previews cannot acquire input, even if physically hovered.
        unsafe {
            av_update(window, 7, text("").as_ptr(), 0, 0);
        }
        move_to(bounds.left + 30, bounds.top - 12);
        move_to(bounds.left + 70, bounds.top + 60);
        assert_eq!(unsafe { av_input_state(window) } & 4, 0);
        unsafe {
            av_update(window, 7, text("").as_ptr(), 4, 0);
        }
        move_to(bounds.left + 30, bounds.top - 12);
        move_to(bounds.left + 60, bounds.top + 60);
        assert_eq!(unsafe { av_input_state(window) } & 4, 4);
        // A real long Escape must not be recaptured by subsequent moves inside.
        use windows::Win32::UI::Input::KeyboardAndMouse::{
            INPUT, INPUT_0, INPUT_KEYBOARD, KEYBD_EVENT_FLAGS, KEYBDINPUT, KEYEVENTF_KEYUP,
            SendInput, VIRTUAL_KEY,
        };
        for down in [true, false] {
            let key = INPUT {
                r#type: INPUT_KEYBOARD,
                Anonymous: INPUT_0 {
                    ki: KEYBDINPUT {
                        wVk: VIRTUAL_KEY(0x1b),
                        dwFlags: if down {
                            KEYBD_EVENT_FLAGS(0)
                        } else {
                            KEYEVENTF_KEYUP
                        },
                        dwExtraInfo: 0x41695254,
                        ..Default::default()
                    },
                },
            };
            assert_eq!(
                unsafe { SendInput(&[key], std::mem::size_of::<INPUT>() as i32) },
                1
            );
            std::thread::sleep(Duration::from_millis(if down { 1200 } else { 100 }));
        }
        unsafe {
            SendMessageW(
                screen,
                WM_MOUSEMOVE,
                Some(WPARAM(0)),
                Some(LPARAM((70 << 16) | 70)),
            );
        }
        assert_eq!(
            unsafe { av_input_state(window) } & 4,
            0,
            "Escape bypass immediately recaptured"
        );
        move_to(bounds.left + 30, bounds.top - 12);
        move_to(bounds.left + 60, bounds.top + 60);
        assert_eq!(unsafe { av_input_state(window) } & 4, 4);
        eprintln!(
            "native hover: no-click enter, leave release, cross-edge dragging/release, preview isolation, long-Escape bypass/reentry; RGBA/cached cursor, physical scale/hotspots and local-cursor preference passed"
        );
    }
}
