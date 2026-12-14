//! 记录当前 Windows 会话的息屏与亮屏切换。电源请求可能先于第一次采集生效，
//! 因此在被控端启动时订阅，不能等到 DuplicateOutput 返回后才查询。

use std::ffi::c_void;
use std::sync::Mutex;
use std::time::Instant;

use windows::Win32::Foundation::{ERROR_SUCCESS, HANDLE};
use windows::Win32::System::Power::{
    DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS, HPOWERNOTIFY, POWERBROADCAST_SETTING,
    PowerSettingRegisterNotification, PowerSettingUnregisterNotification,
};
use windows::Win32::System::SystemServices::{
    GUID_SESSION_DISPLAY_STATUS, MONITOR_DISPLAY_STATE, PowerMonitorDim as DIM,
    PowerMonitorOff as OFF, PowerMonitorOn as ON,
};
use windows::Win32::UI::WindowsAndMessaging::{DEVICE_NOTIFY_CALLBACK, PBT_POWERSETTINGCHANGE};

#[derive(Default)]
struct DisplayState {
    off: Option<bool>,
    wake: Option<Instant>,
}

impl DisplayState {
    fn changed(&mut self, state: MONITOR_DISPLAY_STATE, now: Instant) {
        match state {
            OFF if self.off != Some(true) => {
                self.off = Some(true);
                self.wake = None;
            }
            ON | DIM => {
                if self.off == Some(true) {
                    self.wake = Some(now);
                }
                self.off = Some(false);
            }
            _ => {}
        }
    }

    fn requested(&mut self, now: Instant) {
        // 注册失败或首个通知尚未送达时，也给本次连接一次启动检查。
        if self.off != Some(false)
            && self.wake.is_none_or(|at| {
                now.saturating_duration_since(at) >= std::time::Duration::from_secs(5)
            })
        {
            self.wake = Some(now);
        }
    }
}

static DISPLAY: Mutex<DisplayState> = Mutex::new(DisplayState {
    off: None,
    wake: None,
});

pub(super) fn note_wake_request() {
    let off = {
        let mut display = DISPLAY.lock().unwrap();
        display.requested(Instant::now());
        display.off
    };
    tracing::info!(display_off = ?off, "requesting the desktop display to wake");
}

pub(in crate::host) fn last_wake() -> Option<Instant> {
    DISPLAY.lock().unwrap().wake
}

unsafe extern "system" fn display_changed(
    _: *const c_void,
    event: u32,
    data: *const c_void,
) -> u32 {
    if event != PBT_POWERSETTINGCHANGE || data.is_null() {
        return 0;
    }
    // Windows 提供 POWERBROADCAST_SETTING，Data 是变长的字节数组。
    let setting = data.cast::<POWERBROADCAST_SETTING>();
    let state = unsafe {
        if (*setting).PowerSetting != GUID_SESSION_DISPLAY_STATUS || (*setting).DataLength != 4 {
            return 0;
        }
        std::ptr::addr_of!((*setting).Data)
            .cast::<i32>()
            .read_unaligned()
    };
    DISPLAY
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .changed(MONITOR_DISPLAY_STATE(state), Instant::now());
    0
}

pub(super) struct Notification(HPOWERNOTIFY);

impl Notification {
    pub(super) fn register() -> Option<Self> {
        *DISPLAY.lock().unwrap() = DisplayState::default();
        let mut subscription = DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS {
            Callback: Some(display_changed),
            Context: std::ptr::null_mut(),
        };
        let mut handle = std::ptr::null_mut();
        let result = unsafe {
            PowerSettingRegisterNotification(
                &GUID_SESSION_DISPLAY_STATUS,
                DEVICE_NOTIFY_CALLBACK,
                HANDLE(std::ptr::from_mut(&mut subscription).cast()),
                &mut handle,
            )
        };
        if result != ERROR_SUCCESS {
            tracing::warn!(code = result.0, "display status notification unavailable");
            return None;
        }
        Some(Self(HPOWERNOTIFY(handle as isize)))
    }
}

impl Drop for Notification {
    fn drop(&mut self) {
        unsafe {
            let _ = PowerSettingUnregisterNotification(self.0);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Duration;

    #[test]
    #[ignore = "listens for the initial Windows session display status; run alone"]
    fn windows_reports_the_current_display_status() {
        let _listener = Notification::register().expect("power setting registration");
        let deadline = Instant::now() + Duration::from_secs(3);
        while DISPLAY.lock().unwrap().off.is_none() {
            assert!(
                Instant::now() < deadline,
                "initial display status timed out"
            );
            std::thread::sleep(Duration::from_millis(10));
        }
    }

    #[test]
    fn only_a_resume_or_an_unconfirmed_display_arms_recovery() {
        let now = Instant::now();
        let mut display = DisplayState::default();
        display.changed(ON, now);
        display.requested(now);
        display.changed(DIM, now);
        display.changed(ON, now);
        assert_eq!(display.wake, None);
        display.changed(OFF, now);
        display.requested(now);
        assert_eq!(display.wake, Some(now));
        display.changed(OFF, now + Duration::from_millis(250));
        display.requested(now + Duration::from_millis(500));
        assert_eq!(
            display.wake,
            Some(now),
            "a second controller moved the recovery deadline"
        );
        let resumed = now + Duration::from_secs(3);
        display.changed(ON, resumed);
        display.changed(ON, resumed + Duration::from_secs(1));
        assert_eq!(display.wake, Some(resumed));
        let mut unknown = DisplayState::default();
        unknown.requested(now);
        assert_eq!(unknown.wake, Some(now));
    }
}
