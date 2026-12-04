//! 系统托盘：连接提示、打开控制台、断开所有控制端、平台专用操作和退出。
//! 被控端一直运行，打开控制台也不停：菜单和图标显示的总是被控端的状态（控制台自己显示它和服务器的连接）。

use std::sync::OnceLock;

use tauri::image::Image;
use tauri::menu::CheckMenuItem;
use tauri::menu::{Menu, MenuItem, PredefinedMenuItem};
use tauri::tray::{MouseButton, MouseButtonState, TrayIcon, TrayIconBuilder, TrayIconEvent};
use tauri::{AppHandle, Wry};

use crate::status::{AppStatus, ServiceStatus};
use crate::update::UpdateState;
use airhand_link::ServerState;

const TRAY_ID: &str = "airhand";
static ICON_PNG: &[u8] = include_bytes!("../icons/tray.png");

fn icon_online() -> Image<'static> {
    static IMG: OnceLock<Image<'static>> = OnceLock::new();
    IMG.get_or_init(|| Image::from_bytes(ICON_PNG).expect("tray icon").to_owned())
        .clone()
}

/// 未连接时使用灰色图标（运行时由彩色图标去色生成，不需要额外资源文件）。
fn icon_offline() -> Image<'static> {
    static IMG: OnceLock<Image<'static>> = OnceLock::new();
    IMG.get_or_init(|| {
        let src = icon_online();
        let mut rgba = src.rgba().to_vec();
        for px in rgba.as_chunks_mut::<4>().0 {
            let l = (px[0] as u32 * 30 + px[1] as u32 * 59 + px[2] as u32 * 11) / 100;
            let l = (l * 3 / 4 + 40).min(255) as u8;
            px[0] = l;
            px[1] = l;
            px[2] = l;
            px[3] = (px[3] as u32 * 85 / 100) as u8;
        }
        Image::new_owned(rgba, src.width(), src.height())
    })
    .clone()
}

/// 能否显示托盘图标。
///
/// Linux 的托盘图标依赖 AppIndicator 库（运行时动态加载），没有安装时 tray-icon 会直接 panic
/// （发布版 panic 即退出），所以先检查一下：没有的话不显示托盘，被控端照常工作，控制码写在日志里。
pub fn available() -> bool {
    #[cfg(target_os = "linux")]
    {
        let names = [
            c"libayatana-appindicator3.so.1",
            c"libappindicator3.so.1",
            c"libayatana-appindicator3.so",
            c"libappindicator3.so",
        ];
        let found = names.iter().any(|n| unsafe {
            let h = libc::dlopen(n.as_ptr(), libc::RTLD_LAZY | libc::RTLD_LOCAL);
            if !h.is_null() {
                libc::dlclose(h);
            }
            !h.is_null()
        });
        if !found {
            tracing::warn!(
                "AppIndicator library not found, can't show the tray icon (install libayatana-appindicator3-1); the control code is logged below"
            );
        }
        found
    }
    #[cfg(not(target_os = "linux"))]
    true
}

pub fn create(app: &AppHandle) -> tauri::Result<TrayIcon> {
    let st = AppStatus::default();
    let builder = TrayIconBuilder::with_id(TRAY_ID);
    // Linux 的 AppIndicator 只接受图标文件：放到单独的临时目录里，退出时整个删掉
    #[cfg(target_os = "linux")]
    let builder = builder.temp_dir_path(crate::ephemeral::process_dir().join("tray"));
    builder
        .icon(icon_offline())
        .tooltip("Airhand")
        .menu(&build_menu(app, &st)?)
        // macOS 保留左键菜单；Windows 用左键双击打开控制台。
        .show_menu_on_left_click(cfg!(target_os = "macos"))
        .on_menu_event(|app, event| crate::on_menu(app, event.id().as_ref()))
        .on_tray_icon_event(|tray, event| {
            // macOS 上左键弹出的是菜单（菜单里有"打开控制台"），不再另外打开控制台
            if cfg!(target_os = "macos") {
                return;
            }
            match event {
                #[cfg(windows)]
                TrayIconEvent::DoubleClick {
                    button: MouseButton::Left,
                    ..
                } => crate::open_console(tray.app_handle()),
                TrayIconEvent::Click {
                    button: MouseButton::Left,
                    button_state: MouseButtonState::Up,
                    ..
                } => crate::on_tray_left_click(tray.app_handle()),
                _ => {}
            }
        })
        .build(app)
}

/// 拿掉托盘图标（在主线程上调用）：
/// * macOS 卸载时：AppKit 移除图标时会改写 App 自己的偏好设置（清掉图标的位置等），要在删偏好设置之前做，
///   删完之后再移除会留下一个空的偏好设置文件（见 `uninstall::remove_preferences`）；
/// * Windows 仅为当前用户安装的那一份让开时：被控端已经停了，菜单里的控制码、连接状态都不对了
#[cfg(any(target_os = "macos", windows))]
pub fn remove(app: &AppHandle) {
    drop(app.remove_tray_by_id(TRAY_ID));
}

/// 菜单栏程序没有前台窗口，把选目录面板、提示和卸载确认带到用户面前。
#[cfg(target_os = "macos")]
pub fn front_panel(mtm: objc2::MainThreadMarker, window: &objc2_app_kit::NSWindow) {
    #[allow(deprecated)]
    objc2_app_kit::NSApplication::sharedApplication(mtm).activateIgnoringOtherApps(true);
    window.setLevel(objc2_app_kit::NSModalPanelWindowLevel);
}

fn label(app: &AppHandle, text: impl AsRef<str>) -> tauri::Result<MenuItem<Wry>> {
    MenuItem::new(app, text, false, None::<&str>)
}

fn build_menu(app: &AppHandle, st: &AppStatus) -> tauri::Result<Menu<Wry>> {
    let menu = Menu::new(app)?;
    menu.append(&item(app, "console", tr!("打开控制台", "Open console"))?)?;

    match st.service {
        Some(svc) => service_items(app, &menu, st, svc)?,
        // 被控端在本进程里（macOS、Linux，Windows 仅为当前用户安装、调试构建）：和服务里的一样一直运行，
        // 打开控制台也不停
        None => {
            host_items(app, &menu, st)?;
            #[cfg(target_os = "macos")]
            if let Some(s) = st.login_item {
                menu.append(&login_item_entry(app, s)?)?;
            }
        }
    }
    // 允许远程终端（见 host::terminal）：同上
    if let Some(on) = st.host.remote_terminal {
        menu.append(&CheckMenuItem::with_id(
            app,
            "remote_terminal",
            tr!("允许远程终端", "Allow remote terminal"),
            true,
            on,
            None::<&str>,
        )?)?;
    }
    // 不自动睡眠（macOS，见 host::power）：同上，只在知道现在的设置时才有
    #[cfg(target_os = "macos")]
    if let Some(on) = st.host.prevent_sleep {
        menu.append(&CheckMenuItem::with_id(
            app,
            "prevent_sleep",
            tr!("不自动睡眠", "Prevent automatic sleeping"),
            true,
            on,
            None::<&str>,
        )?)?;
    }
    // 远程控制时暂停隔空投送（macOS，见 crate::awdl）：本机被控制、控制别人都算
    #[cfg(target_os = "macos")]
    awdl_items(app, &menu)?;
    #[cfg(target_os = "macos")]
    {
        let (id, title, enabled) = crate::clipfiles::macos::menu_item();
        menu.append(&MenuItem::with_id(app, id, title, enabled, None::<&str>)?)?;
    }
    menu.append(&PredefinedMenuItem::separator(app)?)?;
    // macOS 的 App 没有卸载程序：在这里一次清理干净（见 crate::uninstall）。直接运行可执行文件（开发时）不提供
    #[cfg(target_os = "macos")]
    if crate::login_item::bundle().is_some() {
        menu.append(&item(
            app,
            "uninstall",
            tr!("卸载 Airhand…", "Uninstall Airhand…"),
        )?)?;
    }
    menu.append(&item(app, "quit", tr!("退出", "Quit"))?)?;
    Ok(menu)
}

/// Windows 安装版：被控端在系统服务里一直运行，控制台随时可以打开
fn service_items(
    app: &AppHandle,
    menu: &Menu<Wry>,
    st: &AppStatus,
    svc: ServiceStatus,
) -> tauri::Result<()> {
    if svc.connected {
        host_items(app, menu, st)?;
    } else if !svc.running {
        menu.append(&label(
            app,
            tr!("被控端服务：未运行", "Host service: not running"),
        )?)?;
        menu.append(&item(
            app,
            "start_service",
            tr!("启动被控端服务", "Start the host service"),
        )?)?;
    } else if svc.elsewhere {
        menu.append(&label(
            app,
            tr!(
                "被控端在屏幕前的另一个用户那里运行",
                "The host runs for the other user at the screen"
            ),
        )?)?;
    } else {
        menu.append(&label(
            app,
            tr!("被控端服务：正在启动…", "Host service: starting…"),
        )?)?;
    }
    Ok(())
}

/// macOS：登录时自动启动（见 [`crate::login_item`]）。不在"应用程序"文件夹里时不能点，说明怎么做；
/// 要在系统设置里允许时，点一下打开系统设置
#[cfg(target_os = "macos")]
fn login_item_entry(
    app: &AppHandle,
    s: crate::login_item::State,
) -> tauri::Result<CheckMenuItem<Wry>> {
    use crate::login_item::State;
    let text = match s {
        State::NotInstalled => tr!(
            "登录时自动启动（先把 Airhand 拖进“应用程序”文件夹）",
            "Open at login (move Airhand to the Applications folder first)"
        ),
        State::NeedsApproval => tr!(
            "登录时自动启动（要在系统设置里允许，点击打开）",
            "Open at login (allow it in System Settings, click to open)"
        ),
        State::On | State::Off => tr!("登录时自动启动", "Open at login"),
    };
    CheckMenuItem::with_id(
        app,
        "autostart",
        text,
        s != State::NotInstalled,
        s == State::On,
        None::<&str>,
    )
}

/// macOS：远程控制时暂停隔空投送（见 [`crate::awdl`]）。打开着的话下面再说现在怎么样：暂停着，
/// 或者没做成（助手没有了、旧了、连不上，点一下重新安装）
#[cfg(target_os = "macos")]
fn awdl_items(app: &AppHandle, menu: &Menu<Wry>) -> tauri::Result<()> {
    use crate::awdl::Installed;
    let v = crate::awdl::view();
    menu.append(&CheckMenuItem::with_id(
        app,
        "pause_awdl",
        tr!(
            "远程控制时暂停隔空投送（Wi-Fi 更流畅）",
            "Pause AirDrop during remote control (smoother Wi-Fi)"
        ),
        !v.busy,
        v.enabled,
        None::<&str>,
    )?)?;
    if v.busy {
        menu.append(&label(
            app,
            tr!(
                "    正在安装组件（在弹出的对话框里输入管理员密码）…",
                "    Installing the helper (enter an administrator password in the dialog)…"
            ),
        )?)?;
        return Ok(());
    }
    if !v.enabled {
        return Ok(());
    }
    let repair = match (v.installed, &v.error) {
        (Installed::No, _) => Some(tr!(
            "⚠ 暂停隔空投送的组件不见了（点击重新安装）",
            "⚠ The helper that pauses AirDrop is missing (click to reinstall)"
        )),
        (Installed::Outdated, _) => Some(tr!(
            "⚠ 暂停隔空投送的组件要更新（点击更新）",
            "⚠ The helper that pauses AirDrop needs an update (click to update)"
        )),
        (Installed::Yes, Some(_)) => Some(tr!(
            "⚠ 没能暂停隔空投送（点击重新安装组件）",
            "⚠ Couldn't pause AirDrop (click to reinstall the helper)"
        )),
        (Installed::Yes, None) => None,
    };
    if let Some(text) = repair {
        menu.append(&item(app, "repair_awdl", text)?)?;
    } else if v.paused {
        menu.append(&label(
            app,
            tr!(
                "    隔空投送已暂停，远程控制结束后恢复",
                "    AirDrop is paused until the remote control ends"
            ),
        )?)?;
    }
    Ok(())
}

/// 正在控制本机的控制端，以及平台专用提示
fn host_items(app: &AppHandle, menu: &Menu<Wry>, st: &AppStatus) -> tauri::Result<()> {
    {
        #[cfg(target_os = "macos")]
        permission_items(app, menu)?;
        #[cfg(windows)]
        windows_to_go_items(app, menu)?;
        if !st.host.controllers.is_empty() {
            menu.append(&PredefinedMenuItem::separator(app)?)?;
            menu.append(&label(
                app,
                format!("⚠ {}", controlled_by(st.host.controllers.len())),
            )?)?;
            for c in st.host.controllers.iter().take(5) {
                let name = if c.peer.name.is_empty() {
                    tr!("未知设备", "Unknown device")
                } else {
                    c.peer.name.clone()
                };
                // 开的是远程终端（不看画面）
                let name = if c.terminal {
                    tr!("{name}（终端）", "{name} (terminal)")
                } else {
                    name
                };
                // 安全码：控制端显示的是同一个，两边的人可以对一下（见 airhand_proto::handshake）
                let line = match &c.safety {
                    Some(s) => tr!(
                        "    {name} ({ip}) · 安全码 {s}",
                        "    {name} ({ip}) · safety code {s}",
                        ip = c.peer.ip
                    ),
                    None => format!("    {name} ({})", c.peer.ip),
                };
                menu.append(&label(app, line)?)?;
            }
            menu.append(&item(
                app,
                "kick_all",
                tr!("断开所有控制端", "Disconnect all controllers"),
            )?)?;
        }
    }
    Ok(())
}

/// macOS：没有授予的权限各占一行，点击打开系统设置里对应的页面。
#[cfg(target_os = "macos")]
fn permission_items(app: &AppHandle, menu: &Menu<Wry>) -> tauri::Result<()> {
    let p = crate::host::macos::permissions();
    if !p.screen {
        menu.append(&item(
            app,
            "perm_screen",
            tr!(
                "⚠ 需要“屏幕与系统录音”权限（点击打开设置）",
                "⚠ Needs Screen & System Audio Recording permission (click to open Settings)"
            ),
        )?)?;
    }
    if !p.input {
        menu.append(&item(
            app,
            "perm_input",
            tr!(
                "⚠ 需要“辅助功能”权限才能操作本机（点击打开设置）",
                "⚠ Needs Accessibility permission to be controlled (click to open Settings)"
            ),
        )?)?;
    }
    if !p.screen || !p.input {
        menu.append(&PredefinedMenuItem::separator(app)?)?;
    }
    Ok(())
}

/// Windows：本机被标记成了 Windows To Go，用不了硬件编码（见 `host::encoder::windows_to_go`，控制端也会提示）。
/// 要改的是系统的注册表、还要重启，Airhand 不替用户改：只说明怎么办
#[cfg(windows)]
fn windows_to_go_items(app: &AppHandle, menu: &Menu<Wry>) -> tauri::Result<()> {
    if !crate::host::encoder::windows_to_go() {
        return Ok(());
    }
    menu.append(&label(
        app,
        tr!(
            "⚠ 本机被标记成了 Windows To Go，用不了硬件编码，远程画面帧率低",
            "⚠ Windows is marked as Windows To Go: no hardware encoding, low frame rate"
        ),
    )?)?;
    menu.append(&label(
        app,
        tr!(
            r"    不是从 U 盘启动的话：把注册表 HKLM\SYSTEM\CurrentControlSet\Control 的 PortableOperatingSystem 改成 0，再重启",
            r"    Not booting from a USB drive? Set PortableOperatingSystem in HKLM\SYSTEM\CurrentControlSet\Control to 0, then restart"
        ),
    )?)?;
    menu.append(&PredefinedMenuItem::separator(app)?)?;
    Ok(())
}

fn item(app: &AppHandle, id: &str, text: String) -> tauri::Result<MenuItem<Wry>> {
    MenuItem::with_id(app, id, text, true, None::<&str>)
}

fn controlled_by(n: usize) -> String {
    match n {
        1 => tr!("正在被 1 个控制端控制", "Being controlled by 1 controller"),
        _ => tr!(
            "正在被 {n} 个控制端控制",
            "Being controlled by {n} controllers"
        ),
    }
}

pub fn refresh(app: &AppHandle, st: &AppStatus) {
    let Some(tray) = app.tray_by_id(TRAY_ID) else {
        return;
    };
    if let Ok(menu) = build_menu(app, st) {
        let _ = tray.set_menu(Some(menu));
    }
    // Windows 安装版：没连上服务里的被控端时，被控端的状态没有意义
    let host_known = st.service.is_none_or(|s| s.connected);
    let online = host_known && st.host.server == ServerState::Connected;
    let _ = tray.set_icon(Some(if online {
        icon_online()
    } else {
        icon_offline()
    }));
    let code_line = |code: u32| {
        let code = airhand_proto::format_code(code);
        tr!("控制码 {code}", "Control code {code}")
    };
    let controllers = st.host.controllers.len();
    let tip = match (&st.host.server, st.host.code) {
        _ if !host_known => match st.service {
            Some(s) if s.running => tr!("Airhand · 被控端", "Airhand · Host"),
            _ => tr!(
                "Airhand · 被控端服务未运行",
                "Airhand · Host service not running"
            ),
        },
        (ServerState::Connected, Some(code)) if controllers > 0 => {
            format!(
                "Airhand · {}\n{}",
                controlled_by(controllers),
                code_line(code)
            )
        }
        (ServerState::Connected, Some(code)) => {
            format!("Airhand · {}\n{}", tr!("被控端", "Host"), code_line(code))
        }
        (ServerState::Connected, None) => tr!("Airhand · 被控端", "Airhand · Host"),
        (ServerState::Connecting, _) => tr!(
            "Airhand · 正在连接服务器…",
            "Airhand · Connecting to server…"
        ),
        (ServerState::Disconnected { .. }, _) => tr!(
            "Airhand · 未连接服务器",
            "Airhand · Not connected to server"
        ),
    };
    // 找到了新版本：鼠标停在图标上就看得到
    let tip = match &st.update.state {
        UpdateState::Available { release } if st.update.enabled => {
            let v = &release.version;
            format!("{tip}\n{}", tr!("有新版本 v{v}", "Update available: v{v}"))
        }
        _ => tip,
    };
    let _ = tray.set_tooltip(Some(tip));
}
