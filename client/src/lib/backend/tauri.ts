// 桌面版：控制台是 Tauri 窗口，控制端服务在同一个进程里（client/src-tauri）。
//
// 会话和网页版一样走 WebSocket（console.ts）：连的是本程序只监听 127.0.0.1 的服务，地址由 `console_url` 命令给出，
// 带着随机令牌（见 src-tauri/src/console.rs）。窗口、语言、我的设备这些还是 Tauri 的命令和事件。
// 剪贴板由 Rust 同步这台电脑的。
import { invoke } from "@tauri-apps/api/core";
import { listen, type UnlistenFn } from "@tauri-apps/api/event";
import { getCurrentWindow, Window as TauriWindow } from "@tauri-apps/api/window";
import type { Backend, HostSettings, LocalHostAction, LocalHostInfo, NativeViewportLayout, PopoutFrames, SavedDevice, ServerConfig, ServerSettings, UpdateStatus, Updates, WindowFrame } from "../api";
import { ConsoleLink } from "../console";
import type { Lang } from "../i18n";
import { getForceRelay, setForceRelay } from "../connection-policy";

/** 把异步注册的监听变成同步返回的取消函数 */
function unlistenLater(p: Promise<UnlistenFn>): () => void {
  return () => void p.then((f) => f());
}

function windowFrame(w = getCurrentWindow()): WindowFrame {
  return {
    startDragging: () => w.startDragging(),
    minimize: () => w.minimize(),
    toggleMaximize: () => w.toggleMaximize(),
    isMaximized: () => w.isMaximized(),
    onResized: (cb) => unlistenLater(w.onResized(() => cb())),
    close: () => w.close(),
    destroy: () => w.destroy(),
    onCloseRequested: (cb) =>
      unlistenLater(
        w.onCloseRequested((e) => {
          if (cb()) return;
          e.preventDefault();
          // 例如在任务栏上关闭最小化的窗口：先把窗口拿出来，用户才看得到询问
          void w.unminimize().then(() => w.setFocus());
        }),
      ),
  };
}

/** 弹出窗口（见 lib/popout.ts、src-tauri/src/popout.rs） */
const popoutFrames: PopoutFrames = {
  windowFrame: async (label) => { const win = await TauriWindow.getByLabel(label); return win ? windowFrame(win) : null; },
  onFocusChanged: (label, cb) => {
    let active = true, notified = false;
    const stop = TauriWindow.getByLabel(label).then(async (win) => {
      if (!win || !active) return;
      const unlisten = await win.onFocusChanged((event) => { if (active) { notified = true; cb(event.payload); } });
      if (!active) { unlisten(); return; }
      void win.isFocused().then((focused) => { if (active && !notified) cb(focused); }).catch(() => {});
      return unlisten;
    }).catch(() => undefined);
    return () => { active = false; void stop.then((unlisten) => unlisten?.()); };
  },
  setFullscreen: (label, on) => invoke<void>("popout_set_fullscreen", { label, on }),
  isFullscreen: (label) => invoke<boolean>("popout_fullscreen", { label }),
  focus: (label) => invoke<void>("popout_focus", { label }),
  close: (label) => invoke<void>("popout_close", { label }),
};

/** 自动更新（见 src-tauri/src/update/）：状态由 Rust 维护，托盘菜单里的操作也会发 update-changed */
const updates: Updates = {
  status: () => invoke<UpdateStatus>("update_status"),
  onChanged: (cb) => unlistenLater(listen<UpdateStatus>("update-changed", (e) => cb(e.payload))),
  check: () => invoke<void>("update_check"),
  install: () => invoke<void>("update_install"),
  openPage: () => invoke<void>("update_open_page"),
  setChannel: (channel) => invoke<void>("update_set_channel", { channel }),
  setAutoCheck: (on) => invoke<void>("update_set_auto_check", { on }),
};

/** 中转服务器的设置（见 src-tauri/src/config.rs 的 set_server）：保存后本机的被控端和控制台用新的设置重新连接 */
const serverSettings: ServerSettings = {
  get: () => invoke<ServerConfig>("server_config"),
  set: (server, fingerprint) => invoke<ServerConfig>("set_server_config", { server, fingerprint }),
};

class DesktopConsole extends ConsoleLink implements Backend {
  private readonly networkReady: Promise<void>;
  readonly connectionPolicy = {
    get: async () => { await this.networkReady; return getForceRelay(); },
    set: async (on: boolean) => {
      await this.networkReady;
      await invoke<void>("set_connection_force_relay", { on });
      setForceRelay(on);
    },
  };
  readonly nativeSessions = /Win/.test(navigator.platform || navigator.userAgent);
  readonly independentSessions = this.nativeSessions;
  focusNativeSession(sid: number, stream = 0) { return invoke<void>("native_focus", { sid, stream }); }
  layoutNativeSession(layout: NativeViewportLayout) { return invoke<void>("native_layout", { layout }); }
  blurNativeSession(sid: number) { return invoke<void>("native_blur", { sid }); }
  readonly kind = "desktop" as const;
  readonly frame = windowFrame();
  readonly popouts = popoutFrames;
  readonly updates = updates;
  readonly serverSettings = serverSettings;
  readonly hostSettings: NonNullable<Backend["hostSettings"]> = {
    get: () => invoke<HostSettings>("host_settings"),
    set: (setting, on) => invoke<boolean>("set_host_setting", { setting, on }),
    onChanged: (cb) => unlistenLater(listen<HostSettings>("host-settings-changed", (e) => cb(e.payload))),
  };

  constructor() {
    super(() => invoke<string>("console_url"));
    this.networkReady = invoke<boolean>("connection_force_relay").then(setForceRelay);
    // 设置页和 connect 会处理错误；尚未打开它们时避免未处理的拒绝。
    void this.networkReady.catch(() => {});
  }

  override async connect(...args: Parameters<ConsoleLink["connect"]>) {
    // WebView 的数据目录会清理，必须在第一次连接前恢复正式配置中的开关。
    await this.networkReady;
    args[1] = { ...args[1], forceRelay: getForceRelay() };
    return super.connect(...args);
  }

  localClipboardText() {
    return invoke<string>("clipboard_text");
  }

  localHostInfo(revealPairing: boolean) {
    return invoke<LocalHostInfo>("local_host_info", { revealPairing });
  }

  localHostAction(action: LocalHostAction) {
    return invoke<void>("local_host_action", { action });
  }

  revokePairing(key: string, since: number) {
    return invoke<void>("revoke_pairing", { key, since });
  }

  loadDevices() {
    return invoke<SavedDevice[]>("devices_load");
  }

  saveDevices(devices: SavedDevice[]) {
    return invoke<void>("devices_save", { devices });
  }

  setLanguage(lang: Lang) {
    return invoke<void>("set_language", { lang });
  }

  onLangChanged(cb: (lang: Lang) => void) {
    return unlistenLater(listen<Lang>("lang-changed", (e) => cb(e.payload)));
  }

  // 换成物理像素交给 Rust：各系统怎么移、移不了时报错，见 src-tauri/src/pointer.rs
  readonly warpPointer = (x: number, y: number) => {
    const dpr = devicePixelRatio || 1;
    return invoke<void>("warp_pointer", { x: Math.round(x * dpr), y: Math.round(y * dpr) });
  };

  // 不直接用 setFullscreen：无边框窗口全屏时还要停用拖动边缘改大小（见 src-tauri/src/fullscreen.rs）
  setWindowFullscreen(on: boolean) {
    return invoke<void>("set_fullscreen", { on });
  }

  // 不用 isFullscreen：macOS 上的全屏是自己把窗口铺满屏幕（见 src-tauri/src/fullscreen.rs），它不知道，进全屏时窗口一变大就会被当成退出了
  onWindowFullscreenExit(cb: () => void) {
    return unlistenLater(
      getCurrentWindow().onResized(async () => {
        if (!(await invoke<boolean>("window_fullscreen"))) cb();
      }),
    );
  }
}

export function tauriBackend(): Backend {
  return new DesktopConsole();
}
