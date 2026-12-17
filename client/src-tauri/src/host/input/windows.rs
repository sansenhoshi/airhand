//! Windows `SendInput` 注入。
//!
//! 注入在一个专用线程上进行：`SendInput` 只对调用线程所在的桌面有效，这个线程每次注入前都切到当前的输入桌面
//!（UAC 确认框、锁屏所在的安全桌面也一样，见 [`crate::host::desktop`]）。所有会话共用这个线程，事件按顺序注入。

use std::collections::{HashMap, HashSet};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::mpsc;
use std::sync::{LazyLock, Mutex};
use std::time::{Duration, Instant};

use airhand_proto::session::{DisplayInfo, InputEvent, MouseButton};
use windows::Win32::Foundation::GetLastError;
use windows::Win32::UI::Input::KeyboardAndMouse::{
    INPUT, INPUT_0, INPUT_KEYBOARD, INPUT_MOUSE, KEYBD_EVENT_FLAGS, KEYBDINPUT,
    KEYEVENTF_EXTENDEDKEY, KEYEVENTF_KEYUP, KEYEVENTF_SCANCODE, KEYEVENTF_UNICODE,
    MOUSE_EVENT_FLAGS, MOUSEEVENTF_ABSOLUTE, MOUSEEVENTF_HWHEEL, MOUSEEVENTF_LEFTDOWN,
    MOUSEEVENTF_LEFTUP, MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP, MOUSEEVENTF_MOVE,
    MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP, MOUSEEVENTF_VIRTUALDESK, MOUSEEVENTF_WHEEL,
    MOUSEEVENTF_XDOWN, MOUSEEVENTF_XUP, MOUSEINPUT, SendInput, VIRTUAL_KEY,
};
use windows::Win32::UI::WindowsAndMessaging::{
    GetForegroundWindow, GetSystemMetrics, SM_CXVIRTUALSCREEN, SM_CYVIRTUALSCREEN,
    SM_XVIRTUALSCREEN, SM_YVIRTUALSCREEN,
};

use super::keymap::{self, Key};

/// 注入的每个事件都带着的记号（`dwExtraInfo`）：防窥模式挡住本机键盘鼠标时，只放过带着它的注入输入
/// （见 `host::virtual_display` 的 `block`）。别的程序也能注入输入（屏幕键盘、按键精灵），只看"是不是注入的"不够
pub(crate) const INJECTED: usize = 0x4169_7248; // "AirH"

static NEXT_INJECTOR_ID: AtomicU64 = AtomicU64::new(1);
static LAST_ABSOLUTE_MOVE: Mutex<Option<AbsoluteMove>> = Mutex::new(None);
// A hint can corroborate pointer motion, but cannot unlock a game by itself.
// Retain no key identity or text, just the window and time of a successful press.
static MENU_HINT: Mutex<Option<(usize, Instant)>> = Mutex::new(None);

fn possible_menu_key(code: &str) -> bool {
    matches!(
        code,
        "Escape"
            | "MetaLeft"
            | "MetaRight"
            | "OSLeft"
            | "OSRight"
            | "Tab"
            | "KeyB"
            | "KeyI"
            | "KeyM"
    )
}

pub(crate) fn recent_menu_hint(
    foreground: usize,
    game: usize,
    locked_at: Instant,
    now: Instant,
) -> bool {
    MENU_HINT.lock().is_ok_and(|hint| {
        hint.is_some_and(|(window, at)| {
            (window == foreground || window == game)
                && at >= locked_at
                && now.saturating_duration_since(at) < Duration::from_secs(1)
        })
    })
}

#[derive(Clone, Copy)]
struct AbsoluteMove {
    at: Instant,
    foreground: usize,
    target: (i32, i32),
}

pub(crate) fn recent_absolute_target(foreground: usize, now: Instant) -> Option<(i32, i32)> {
    LAST_ABSOLUTE_MOVE
        .lock()
        .ok()?
        .filter(|last| {
            last.foreground == foreground
                && now.saturating_duration_since(last.at) <= Duration::from_millis(150)
        })
        .map(|last| last.target)
}

pub struct WinInjector {
    id: u64,
    keys: HashSet<Key>,
    buttons: HashSet<MouseButton>,
    batch: Vec<INPUT>,
}

impl Default for WinInjector {
    fn default() -> Self {
        Self {
            id: NEXT_INJECTOR_ID.fetch_add(1, Ordering::Relaxed),
            keys: HashSet::new(),
            buttons: HashSet::new(),
            batch: Vec::new(),
        }
    }
}

fn mouse(flags: MOUSE_EVENT_FLAGS, dx: i32, dy: i32, data: u32) -> INPUT {
    INPUT {
        r#type: INPUT_MOUSE,
        Anonymous: INPUT_0 {
            mi: MOUSEINPUT {
                dx,
                dy,
                mouseData: data,
                dwFlags: flags,
                time: 0,
                dwExtraInfo: INJECTED,
            },
        },
    }
}

fn keybd(vk: u16, scan: u16, flags: KEYBD_EVENT_FLAGS) -> INPUT {
    INPUT {
        r#type: INPUT_KEYBOARD,
        Anonymous: INPUT_0 {
            ki: KEYBDINPUT {
                wVk: VIRTUAL_KEY(vk),
                wScan: scan,
                dwFlags: flags,
                time: 0,
                dwExtraInfo: INJECTED,
            },
        },
    }
}

fn key_input(k: Key, down: bool) -> INPUT {
    let up = if down {
        KEYBD_EVENT_FLAGS(0)
    } else {
        KEYEVENTF_KEYUP
    };
    match k {
        Key::Scan(sc, ext) => {
            let ext = if ext {
                KEYEVENTF_EXTENDEDKEY
            } else {
                KEYBD_EVENT_FLAGS(0)
            };
            keybd(0, sc, KEYEVENTF_SCANCODE | ext | up)
        }
        Key::Vk(vk) => keybd(vk, 0, up),
    }
}

fn button_flags(b: MouseButton, down: bool) -> (MOUSE_EVENT_FLAGS, u32) {
    match (b, down) {
        (MouseButton::Left, true) => (MOUSEEVENTF_LEFTDOWN, 0),
        (MouseButton::Left, false) => (MOUSEEVENTF_LEFTUP, 0),
        (MouseButton::Right, true) => (MOUSEEVENTF_RIGHTDOWN, 0),
        (MouseButton::Right, false) => (MOUSEEVENTF_RIGHTUP, 0),
        (MouseButton::Middle, true) => (MOUSEEVENTF_MIDDLEDOWN, 0),
        (MouseButton::Middle, false) => (MOUSEEVENTF_MIDDLEUP, 0),
        (MouseButton::Back, true) => (MOUSEEVENTF_XDOWN, 1),
        (MouseButton::Back, false) => (MOUSEEVENTF_XUP, 1),
        (MouseButton::Forward, true) => (MOUSEEVENTF_XDOWN, 2),
        (MouseButton::Forward, false) => (MOUSEEVENTF_XUP, 2),
        // 不会用到：不认识的按钮不注入（见 handle）
        (MouseButton::Unknown(_), _) => (MOUSE_EVENT_FLAGS(0), 0),
    }
}

/// 把显示器内的归一化坐标换算为 SendInput 使用的虚拟桌面绝对坐标（0..=65535）。
fn to_absolute(d: &DisplayInfo, x: f32, y: f32) -> ((i32, i32), (i32, i32)) {
    let (vx, vy, vw, vh) = crate::host::dpi_aware(|| unsafe {
        (
            GetSystemMetrics(SM_XVIRTUALSCREEN),
            GetSystemMetrics(SM_YVIRTUALSCREEN),
            GetSystemMetrics(SM_CXVIRTUALSCREEN).max(2),
            GetSystemMetrics(SM_CYVIRTUALSCREEN).max(2),
        )
    });
    let px = d.x as f64 + x.clamp(0.0, 1.0) as f64 * (d.width.max(1) - 1) as f64;
    let py = d.y as f64 + y.clamp(0.0, 1.0) as f64 * (d.height.max(1) - 1) as f64;
    let nx = ((px - vx as f64) * 65535.0 / (vw - 1) as f64).round() as i32;
    let ny = ((py - vy as f64) * 65535.0 / (vh - 1) as f64).round() as i32;
    (
        (nx.clamp(0, 65535), ny.clamp(0, 65535)),
        (px.round() as i32, py.round() as i32),
    )
}

impl WinInjector {
    pub fn handle(&mut self, events: &[InputEvent], display: &DisplayInfo) {
        self.batch.clear();
        let mut absolute_target = None;
        let mut menu_hint = None;
        for ev in events {
            match ev {
                InputEvent::MouseMove { x, y, .. } => {
                    let ((nx, ny), target) = to_absolute(display, *x, *y);
                    absolute_target = Some((self.batch.len(), target));
                    self.batch.push(mouse(
                        MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                        nx,
                        ny,
                        0,
                    ));
                }
                // 相对移动：和真鼠标一样注入（游戏读原始输入或者光标的位移都对得上），
                // 光标的移动按系统的指针速度 / 加速设置走
                InputEvent::MouseDelta { dx, dy } => {
                    self.batch.push(mouse(MOUSEEVENTF_MOVE, *dx, *dy, 0));
                }
                InputEvent::MouseButton { button, down } => {
                    // 不认识的按钮（对方版本新增的）HostStreams 已经滤掉了，这里再防一手
                    if !button.is_known() {
                        continue;
                    }
                    if *down {
                        self.buttons.insert(*button);
                    } else {
                        self.buttons.remove(button);
                    }
                    let (f, data) = button_flags(*button, *down);
                    self.batch.push(mouse(f, 0, 0, data));
                }
                InputEvent::Wheel { dx, dy } => {
                    if *dy != 0 {
                        self.batch
                            .push(mouse(MOUSEEVENTF_WHEEL, 0, 0, *dy as i32 as u32));
                    }
                    if *dx != 0 {
                        self.batch
                            .push(mouse(MOUSEEVENTF_HWHEEL, 0, 0, *dx as i32 as u32));
                    }
                }
                InputEvent::Key { code, down } => {
                    let Some(k) = keymap::lookup(code) else {
                        continue;
                    };
                    if *down {
                        if self.keys.insert(k) && possible_menu_key(code) {
                            menu_hint = Some(self.batch.len());
                        }
                    } else if !self.keys.remove(&k) {
                        // 没按下过的键不发送抬起，避免干扰本地用户
                        continue;
                    }
                    self.batch.push(key_input(k, *down));
                }
                InputEvent::Text { text } => {
                    for unit in text.encode_utf16() {
                        self.batch.push(keybd(0, unit, KEYEVENTF_UNICODE));
                        self.batch
                            .push(keybd(0, unit, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
                    }
                }
                InputEvent::ReleaseAll => self.push_release_all(),
                // 桌面被控端不声明触摸和系统操作（HostHello），控制端不会发；手柄由会话交给虚拟手柄（见 gamepad），不到这里
                InputEvent::Touch { .. }
                | InputEvent::System { .. }
                | InputEvent::Gamepad { .. }
                | InputEvent::GamepadRemoved { .. } => {}
            }
        }
        self.flush(absolute_target, menu_hint);
    }

    fn push_release_all(&mut self) {
        for k in std::mem::take(&mut self.keys) {
            self.batch.push(key_input(k, false));
        }
        for b in std::mem::take(&mut self.buttons) {
            let (f, data) = button_flags(b, false);
            self.batch.push(mouse(f, 0, 0, data));
        }
    }

    pub fn release_all(&mut self) {
        self.batch.clear();
        self.push_release_all();
        self.flush(None, None);
    }

    fn flush(&mut self, absolute_target: Option<(usize, (i32, i32))>, menu_hint: Option<usize>) {
        if self.batch.is_empty() {
            return;
        }
        let _ = INJECTOR.send(InjectorBatch {
            owner: self.id,
            inputs: std::mem::take(&mut self.batch),
            absolute_target,
            menu_hint,
        });
    }
}

struct InjectorBatch {
    owner: u64,
    inputs: Vec<INPUT>,
    absolute_target: Option<(usize, (i32, i32))>,
    menu_hint: Option<usize>,
}

/// 当高权限前台窗口（例如管理员运行的截图工具）触发 Windows UIPI 时，`KEYUP` / `BUTTONUP` 可能在 `KEYDOWN` 成功后
/// 被 `SendInput` 静默拒绝（返回 0），导致系统修饰键（如 `Ctrl`）卡死。每隔此间隔尝试补发待释放的按键，平时无待释放项时线程完全休眠。
const PENDING_RETRY_INTERVAL: Duration = Duration::from_millis(100);
/// 连续超过此时长仍无法注入释放事件时放弃后台轮询，避免数分钟后突然补发过期的按键抬起。
const PENDING_GIVE_UP: Duration = Duration::from_secs(60);
/// `SendInput` 注入失败日志的节流间隔，避免鼠标移动期间高频刷屏。
const WARN_INTERVAL: Duration = Duration::from_secs(5);

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
enum HeldTarget {
    Key { vk: u16, scan: u16, flags: u32 },
    Mouse { up_flags: u32, data: u32 },
}

impl HeldTarget {
    fn release_input(self) -> INPUT {
        match self {
            Self::Key { vk, scan, flags } => {
                keybd(vk, scan, KEYBD_EVENT_FLAGS(flags | KEYEVENTF_KEYUP.0))
            }
            Self::Mouse { up_flags, data } => mouse(MOUSE_EVENT_FLAGS(up_flags), 0, 0, data),
        }
    }
}

fn classify(input: &INPUT) -> Option<(HeldTarget, bool)> {
    if input.r#type == INPUT_KEYBOARD {
        let ki = unsafe { input.Anonymous.ki };
        if (ki.dwFlags.0 & KEYEVENTF_UNICODE.0) != 0 {
            return None;
        }
        let flags = ki.dwFlags.0 & (KEYEVENTF_SCANCODE.0 | KEYEVENTF_EXTENDEDKEY.0);
        let down = (ki.dwFlags.0 & KEYEVENTF_KEYUP.0) == 0;
        return Some((
            HeldTarget::Key {
                vk: ki.wVk.0,
                scan: ki.wScan,
                flags,
            },
            down,
        ));
    }
    if input.r#type == INPUT_MOUSE {
        let mi = unsafe { input.Anonymous.mi };
        let f = mi.dwFlags.0;
        return if (f & MOUSEEVENTF_LEFTDOWN.0) != 0 {
            Some((
                HeldTarget::Mouse {
                    up_flags: MOUSEEVENTF_LEFTUP.0,
                    data: 0,
                },
                true,
            ))
        } else if (f & MOUSEEVENTF_LEFTUP.0) != 0 {
            Some((
                HeldTarget::Mouse {
                    up_flags: MOUSEEVENTF_LEFTUP.0,
                    data: 0,
                },
                false,
            ))
        } else if (f & MOUSEEVENTF_RIGHTDOWN.0) != 0 {
            Some((
                HeldTarget::Mouse {
                    up_flags: MOUSEEVENTF_RIGHTUP.0,
                    data: 0,
                },
                true,
            ))
        } else if (f & MOUSEEVENTF_RIGHTUP.0) != 0 {
            Some((
                HeldTarget::Mouse {
                    up_flags: MOUSEEVENTF_RIGHTUP.0,
                    data: 0,
                },
                false,
            ))
        } else if (f & MOUSEEVENTF_MIDDLEDOWN.0) != 0 {
            Some((
                HeldTarget::Mouse {
                    up_flags: MOUSEEVENTF_MIDDLEUP.0,
                    data: 0,
                },
                true,
            ))
        } else if (f & MOUSEEVENTF_MIDDLEUP.0) != 0 {
            Some((
                HeldTarget::Mouse {
                    up_flags: MOUSEEVENTF_MIDDLEUP.0,
                    data: 0,
                },
                false,
            ))
        } else if (f & MOUSEEVENTF_XDOWN.0) != 0 {
            Some((
                HeldTarget::Mouse {
                    up_flags: MOUSEEVENTF_XUP.0,
                    data: mi.mouseData,
                },
                true,
            ))
        } else if (f & MOUSEEVENTF_XUP.0) != 0 {
            Some((
                HeldTarget::Mouse {
                    up_flags: MOUSEEVENTF_XUP.0,
                    data: mi.mouseData,
                },
                false,
            ))
        } else {
            None
        };
    }
    None
}

#[derive(Default)]
struct InjectorState {
    /// 已被 Windows `SendInput` 实际接受按下、尚未成功注入抬起的键 / 鼠标键
    os_held: Vec<HeldTarget>,
    /// 各会话当前希望保持按下的键 / 鼠标键（按 `WinInjector::id` 去重，自动重复按下不会累积计数）
    wanted_down: HashMap<HeldTarget, HashSet<u64>>,
    pending_since: Option<Instant>,
    last_warn: Option<Instant>,
}

impl InjectorState {
    fn pending_targets(&self) -> Vec<HeldTarget> {
        self.os_held
            .iter()
            .rev()
            .copied()
            .filter(|t| self.wanted_down.get(t).is_none_or(HashSet::is_empty))
            .collect()
    }

    fn pending_count(&self) -> usize {
        self.os_held
            .iter()
            .filter(|t| self.wanted_down.get(t).is_none_or(HashSet::is_empty))
            .count()
    }

    fn has_pending(&self) -> bool {
        self.pending_count() > 0
    }

    fn should_warn(&mut self, now: Instant) -> bool {
        if self
            .last_warn
            .is_some_and(|prev| now.saturating_duration_since(prev) < WARN_INTERVAL)
        {
            return false;
        }
        self.last_warn = Some(now);
        true
    }

    fn retry_pending(&mut self, now: Instant, send: &mut impl FnMut(&[INPUT]) -> usize) {
        let pending = self.pending_targets();
        if pending.is_empty() {
            self.pending_since = None;
            return;
        }
        let releases: Vec<INPUT> = pending
            .iter()
            .copied()
            .map(HeldTarget::release_input)
            .collect();
        let sent = send(&releases).min(releases.len());
        for released in &pending[..sent] {
            self.os_held.retain(|t| t != released);
        }
        if !self.has_pending() {
            self.pending_since = None;
        } else if self
            .pending_since
            .is_some_and(|since| now.saturating_duration_since(since) >= PENDING_GIVE_UP)
        {
            let stale = self.pending_targets();
            self.os_held.retain(|t| !stale.contains(t));
            self.pending_since = None;
        }
    }

    fn submit(
        &mut self,
        owner: u64,
        batch: &[INPUT],
        now: Instant,
        mut send: impl FnMut(&[INPUT]) -> usize,
    ) -> usize {
        self.retry_pending(now, &mut send);
        if batch.is_empty() {
            return 0;
        }
        for input in batch {
            if let Some((target, down)) = classify(input) {
                if down {
                    self.wanted_down.entry(target).or_default().insert(owner);
                } else if let Some(owners) = self.wanted_down.get_mut(&target) {
                    owners.remove(&owner);
                    if owners.is_empty() {
                        self.wanted_down.remove(&target);
                    }
                }
            }
        }
        let sent = send(batch).min(batch.len());
        for input in &batch[..sent] {
            if let Some((target, down)) = classify(input) {
                if down {
                    if !self.os_held.contains(&target) {
                        self.os_held.push(target);
                    }
                } else {
                    self.os_held.retain(|t| *t != target);
                }
            }
        }
        if self.has_pending() {
            self.pending_since.get_or_insert(now);
        } else {
            self.pending_since = None;
        }
        sent
    }
}

/// 注入线程（第一次使用时启动，随进程退出）
static INJECTOR: LazyLock<mpsc::Sender<InjectorBatch>> = LazyLock::new(|| {
    let (tx, rx) = mpsc::channel::<InjectorBatch>();
    std::thread::Builder::new()
        .name("airhand-input".into())
        .spawn(move || {
            let mut state = InjectorState::default();
            loop {
                let next = if state.has_pending() {
                    match rx.recv_timeout(PENDING_RETRY_INTERVAL) {
                        Ok(batch) => Some(batch),
                        Err(mpsc::RecvTimeoutError::Timeout) => None,
                        Err(mpsc::RecvTimeoutError::Disconnected) => break,
                    }
                } else {
                    match rx.recv() {
                        Ok(batch) => Some(batch),
                        Err(_) => break,
                    }
                };
                let now = Instant::now();
                crate::host::desktop::follow();
                crate::host::dpi_aware(|| {
                    if let Some(batch) = next {
                        let total = batch.inputs.len();
                        let foreground = (batch.absolute_target.is_some() || batch.menu_hint.is_some())
                            .then(|| unsafe { GetForegroundWindow().0 as usize });
                        let mut last_err = 0u32;
                        let sent = state.submit(batch.owner, &batch.inputs, now, |inputs| unsafe {
                            let n = SendInput(inputs, std::mem::size_of::<INPUT>() as i32) as usize;
                            if n < inputs.len() {
                                last_err = GetLastError().0;
                            }
                            n
                        });
                        if let (Some(foreground), Some((index, target))) =
                            (foreground, batch.absolute_target)
                            && index < sent
                            && let Ok(mut last) = LAST_ABSOLUTE_MOVE.lock()
                        {
                            *last = Some(AbsoluteMove { at: now, foreground, target });
                        }
                        if let Some(foreground) = foreground
                            && batch.menu_hint.is_some_and(|index| index < sent)
                            && let Ok(mut hint) = MENU_HINT.lock()
                        {
                            *hint = Some((foreground, now));
                        }
                        if sent < total {
                            if last_err == 5 || sent == 0 {
                                record_uipi_blocked();
                            }
                            if state.should_warn(now) {
                                tracing::warn!(
                                    sent,
                                    total,
                                    win32_error = last_err,
                                    pending_releases = state.pending_count(),
                                    "SendInput was blocked or partially rejected (likely Windows UIPI from an elevated foreground window)"
                                );
                            }
                        }
                    } else {
                        state.retry_pending(now, &mut |inputs| unsafe {
                            SendInput(inputs, std::mem::size_of::<INPUT>() as i32) as usize
                        });
                    }
                });
            }
        })
        .expect("spawn input thread");
    tx
});

static UIPI_BLOCKED_UNTIL_MS: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);

fn now_epoch_ms() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

fn record_uipi_blocked() {
    UIPI_BLOCKED_UNTIL_MS.store(
        now_epoch_ms().saturating_add(5000),
        std::sync::atomic::Ordering::Release,
    );
}

pub(crate) fn uipi_blocked() -> bool {
    let until = UIPI_BLOCKED_UNTIL_MS.load(std::sync::atomic::Ordering::Acquire);
    until > now_epoch_ms()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn inventory_hints_exclude_movement_keys() {
        for key in [
            "Tab",
            "KeyB",
            "KeyI",
            "KeyM",
            "Escape",
            "MetaLeft",
            "MetaRight",
        ] {
            assert!(possible_menu_key(key));
        }
        for key in [
            "KeyW",
            "KeyA",
            "KeyS",
            "KeyD",
            "Space",
            "ShiftLeft",
            "ControlLeft",
        ] {
            assert!(!possible_menu_key(key));
        }
    }

    #[test]
    fn menu_hint_expires_after_new_capture_or_foreground_change() {
        let press = Instant::now();
        *MENU_HINT.lock().unwrap() = Some((10, press));
        let seen = press + Duration::from_millis(250);
        assert!(recent_menu_hint(10, 10, press, seen));
        assert!(recent_menu_hint(11, 10, press, seen));
        assert!(!recent_menu_hint(11, 11, press, seen));
        assert!(!recent_menu_hint(10, 10, seen, seen));
        assert!(!recent_menu_hint(
            10,
            10,
            press,
            press + Duration::from_secs(1)
        ));
        *MENU_HINT.lock().unwrap() = None;
    }

    #[test]
    fn left_clicks_do_not_release_a_held_right_button() {
        let mut state = InjectorState::default();
        let now = Instant::now();
        let edge = |button, down| {
            let (flags, data) = button_flags(button, down);
            mouse(flags, 0, 0, data)
        };
        let aim = edge(MouseButton::Right, true);
        let right = classify(&aim).unwrap().0;
        state.submit(1, &[aim], now, |batch| batch.len());
        for _ in 0..2 {
            let shot = [
                edge(MouseButton::Left, true),
                edge(MouseButton::Left, false),
            ];
            state.submit(1, &shot, now, |batch| {
                assert_eq!(batch.len(), 2);
                assert_eq!(
                    unsafe { batch[0].Anonymous.mi.dwFlags },
                    MOUSEEVENTF_LEFTDOWN
                );
                assert_eq!(unsafe { batch[1].Anonymous.mi.dwFlags }, MOUSEEVENTF_LEFTUP);
                batch.len()
            });
            assert_eq!(state.os_held, [right]);
            assert!(!state.has_pending());
        }
        state.submit(1, &[edge(MouseButton::Right, false)], now, |batch| {
            batch.len()
        });
        assert!(state.os_held.is_empty() && state.wanted_down.is_empty());
    }

    #[test]
    fn side_buttons_map_to_native_xbuttons_and_release_all_releases_both() {
        for (button, data) in [(MouseButton::Back, 1), (MouseButton::Forward, 2)] {
            assert_eq!(button_flags(button, true), (MOUSEEVENTF_XDOWN, data));
            assert_eq!(button_flags(button, false), (MOUSEEVENTF_XUP, data));
        }
        let mut injector = WinInjector::default();
        injector
            .buttons
            .extend([MouseButton::Back, MouseButton::Forward]);
        injector.push_release_all();
        assert!(injector.buttons.is_empty());
        assert_eq!(injector.batch.len(), 2);
        let mut released = Vec::new();
        for input in &injector.batch {
            assert_eq!(input.r#type, INPUT_MOUSE);
            let mouse = unsafe { input.Anonymous.mi };
            assert_eq!(mouse.dwFlags, MOUSEEVENTF_XUP);
            assert_eq!(mouse.dwExtraInfo, INJECTED);
            released.push(mouse.mouseData);
        }
        released.sort_unstable();
        assert_eq!(released, [1, 2]);
    }

    #[test]
    fn uipi_blocked_keyup_keeps_pending_release_and_recovers_after_overlay_closes() {
        let mut state = InjectorState::default();
        let t0 = Instant::now();
        let ctrl = keymap::lookup("ControlLeft").unwrap();
        let home = keymap::lookup("Home").unwrap();

        // Ctrl+Home 按下时截图遮罩尚未弹出，SendInput 全部成功。
        let down_batch = [key_input(ctrl, true), key_input(home, true)];
        let mut delivered = Vec::new();
        assert_eq!(
            state.submit(1, &down_batch, t0, |inputs| {
                delivered.extend_from_slice(inputs);
                inputs.len()
            }),
            2
        );
        assert!(!state.has_pending());

        // 高权限截图遮罩抢占前台，抬起事件被 UIPI 拒绝（SendInput 返回 0）。
        let up_batch = [key_input(home, false), key_input(ctrl, false)];
        assert_eq!(
            state.submit(1, &up_batch, t0 + Duration::from_millis(50), |_| 0),
            0
        );
        assert_eq!(state.pending_count(), 2);

        // 遮罩仍在前台时后台重试继续返回 0，待释放状态不能丢失。
        state.retry_pending(t0 + Duration::from_millis(150), &mut |_| 0);
        assert_eq!(state.pending_count(), 2);

        // 即使会话已断开不再发新事件，遮罩关闭后的下一次后台重试也会补发 Home 与 Ctrl 的抬起（逆序释放）。
        let mut recovered = Vec::new();
        state.retry_pending(t0 + Duration::from_millis(250), &mut |inputs| {
            recovered.extend_from_slice(inputs);
            inputs.len()
        });
        assert!(!state.has_pending());
        assert_eq!(recovered.len(), 2);
        assert_eq!(classify(&recovered[0]), classify(&key_input(home, false)));
        assert_eq!(classify(&recovered[1]), classify(&key_input(ctrl, false)));
    }

    #[test]
    fn partial_send_and_auto_repeat_only_release_actually_held_targets() {
        let mut state = InjectorState::default();
        let t0 = Instant::now();
        let ctrl = keymap::lookup("ControlLeft").unwrap();
        let key_a = keymap::lookup("KeyA").unwrap();

        // 自动重复按下多次 Ctrl，随后同一批里 Ctrl 成功但 KeyA 被拒（返回 1）。
        state.submit(7, &[key_input(ctrl, true)], t0, |i| i.len());
        state.submit(
            7,
            &[key_input(ctrl, true), key_input(key_a, true)],
            t0 + Duration::from_millis(20),
            |_| 1,
        );
        // 随后抬起全部被拒：只有真正在 OS 按下过的 Ctrl 进入待释放，KeyA 不会多发伪抬起。
        state.submit(
            7,
            &[key_input(key_a, false), key_input(ctrl, false)],
            t0 + Duration::from_millis(40),
            |_| 0,
        );
        assert_eq!(state.pending_count(), 1);

        let mut recovered = Vec::new();
        state.retry_pending(t0 + Duration::from_millis(140), &mut |inputs| {
            recovered.extend_from_slice(inputs);
            inputs.len()
        });
        assert_eq!(recovered.len(), 1);
        assert_eq!(classify(&recovered[0]), classify(&key_input(ctrl, false)));
        assert!(!state.has_pending());

        // 超过上限仍被阻塞的待释放项自动过期清理，防止长时间后误触发。
        state.submit(7, &[key_input(ctrl, true)], t0, |i| i.len());
        state.submit(7, &[key_input(ctrl, false)], t0, |_| 0);
        assert!(state.has_pending());
        state.retry_pending(t0 + PENDING_GIVE_UP + Duration::from_secs(1), &mut |_| 0);
        assert!(!state.has_pending());
    }
}
