import { Button, Card, Input, Toggle, Spinner, Surface } from "./ui";
import { Slider } from "@heroui/react";
import {
  type ReactNode,
  type RefObject,
  useCallback,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
  useSyncExternalStore,
} from "react";
import { closeTab, fmtCode, toggleFullscreen } from "../lib/actions";
import { api, MOUSE_MODES, type MouseMode, type Platform, type WindowFrame } from "../lib/api";
import { WindowButtons } from "./TitleBar";
import { type MsgKey, t, useT } from "../lib/i18n";
import { LocalFiles } from "../lib/files";
import { gamepads } from "../lib/gamepad";
import { errorText, gamepadHint, noticeText, problemText, sessionStateText } from "../lib/messages";
import { CODEC_LABEL } from "../lib/presets";
import { SCROLL_STYLES } from "../lib/scroll-style";
import { bindNativeViewport } from "../lib/native-viewport";
import type { Popout } from "../lib/popout";
import { SCALE_MODES, ZOOM_LEVELS, type RemoteSession } from "../lib/session";
import { store, useSession, useSessionTitle, useStore, type Session } from "../lib/store";
import {
  IconChevron,
  IconCheck,
  IconClipboard,
  IconController,
  IconCpu,
  IconExpand,
  IconFit,
  IconGamepad,
  IconKeyboard,
  IconMonitor,
  IconMouse,
  IconPointer,
  IconPopIn,
  IconPopOut,
  IconPower,
  IconRefresh,
  IconShield,
  IconShrink,
  IconSliders,
  IconVolume,
  IconWarn,
} from "./Icons";
import { Popover } from "./Popover";
import { QualityPanel, fmtKbps } from "./QualityPanel";

/** 把会话的 canvas 挂到当前位置（同一时刻只会挂在一个地方） */
export function CanvasHost({ s, interactive }: { s: RemoteSession; interactive: boolean }) {
  const ref = useRef<HTMLDivElement>(null);
  const scrollStyle = useStore((st) => st.scrollStyle);
  useLayoutEffect(() => {
    const el = ref.current!;
    s.attach(el);
    s.setInteractive(interactive);
    const unbindNative = s.nativeWindow ? bindNativeViewport(el, s, interactive) : undefined;
    if (interactive && !s.nativeWindow) s.focus();
    return () => {
      unbindNative?.();
      s.setInteractive(false);
      s.detach();
    };
  }, [s, interactive]);
  const native = interactive && s.scaleMode === "native";
  // 自动滚动、边缘滚动时不显示滚动条（见 scroll-style.ts）
  return <div ref={ref} className={`canvas-host ${native ? "native" : ""} ${native && s.zoom === 1 && scrollStyle !== "bar" ? "auto-scroll" : ""}`} />;
}

type Combo = { label: MsgKey; keys: string[] };

const WINDOWS_COMBOS: Combo[] = [
  { label: "combo.winStart", keys: ["MetaLeft"] },
  { label: "combo.altTab", keys: ["AltLeft", "Tab"] },
  { label: "combo.winD", keys: ["MetaLeft", "KeyD"] },
  { label: "combo.winE", keys: ["MetaLeft", "KeyE"] },
  { label: "combo.winV", keys: ["MetaLeft", "KeyV"] },
  { label: "combo.winR", keys: ["MetaLeft", "KeyR"] },
  { label: "combo.taskManager", keys: ["ControlLeft", "ShiftLeft", "Escape"] },
  { label: "combo.altF4", keys: ["AltLeft", "F4"] },
  { label: "combo.printScreen", keys: ["PrintScreen"] },
];

// Linux 桌面（GNOME / KDE 等）的常用快捷键
const LINUX_COMBOS: Combo[] = [
  { label: "combo.super", keys: ["MetaLeft"] },
  { label: "combo.altTab", keys: ["AltLeft", "Tab"] },
  { label: "combo.superD", keys: ["MetaLeft", "KeyD"] },
  { label: "combo.terminal", keys: ["ControlLeft", "AltLeft", "KeyT"] },
  { label: "combo.altF2", keys: ["AltLeft", "F2"] },
  { label: "combo.superL", keys: ["MetaLeft", "KeyL"] },
  { label: "combo.altF4", keys: ["AltLeft", "F4"] },
  { label: "combo.printScreen", keys: ["PrintScreen"] },
];

// macOS 的常用快捷键（Command 键在对方那边就是 MetaLeft）
const MAC_COMBOS: Combo[] = [
  { label: "combo.cmdTab", keys: ["MetaLeft", "Tab"] },
  { label: "combo.spotlight", keys: ["MetaLeft", "Space"] },
  { label: "combo.missionControl", keys: ["ControlLeft", "ArrowUp"] },
  { label: "combo.forceQuit", keys: ["MetaLeft", "AltLeft", "Escape"] },
  { label: "combo.cmdQ", keys: ["MetaLeft", "KeyQ"] },
  { label: "combo.lockMac", keys: ["ControlLeft", "MetaLeft", "KeyQ"] },
  { label: "combo.screenshotMac", keys: ["MetaLeft", "ShiftLeft", "Digit5"] },
];

/** 被控端平台对应的快捷键。hello 之前不知道平台，按系统名称猜（Windows 报告 "Windows 11 ..."，macOS 报告 "macOS 15.3"） */
const combosFor = (platform: Platform | null, os: string) => {
  if (platform === "mac") return MAC_COMBOS;
  if (platform === "linux") return LINUX_COMBOS;
  if (platform === "windows") return WINDOWS_COMBOS;
  return os === "" || /windows/i.test(os) ? WINDOWS_COMBOS : /^macos/i.test(os) ? MAC_COMBOS : LINUX_COMBOS;
};

type Menu =
  | null
  | "quality"
  | "mouse"
  | "scale"
  | "keys"
  | "display"
  | "clipboard"
  | "audio"
  | "mic"
  | "privacy"
  | "gamepad"
  | "sessions";

/** 鼠标模式的图标（工具栏的鼠标按钮显示现在的） */
const MOUSE_ICONS: Record<MouseMode, typeof IconMouse> = { auto: IconMouse, desktop: IconPointer, game: IconGamepad };

/** 顶端热区的高度（和 .hot-edge 一致） */
const HOT_EDGE = 6;
/** 鼠标从这个高度以内移出网页，也算移到了顶端（例如 macOS 的菜单栏常驻、带刘海的屏幕，网页顶端上面还有一条） */
const LEAVE_TOP = 48;
/**
 * 工具栏周围这一圈内不收起：跨过热区和工具栏之间的空隙；macOS 上的网页版全屏时鼠标碰到顶端，
 * 系统菜单栏和浏览器的工具栏会滑下来盖住工具栏，鼠标往下移出它们时还在这一圈里
 * （桌面版全屏时菜单栏不出现，见 src-tauri/src/fullscreen.rs）
 */
const KEEP_NEAR = 32;

/**
 * 全屏时悬浮工具栏的显示 / 收起。不用 CSS :hover：macOS 的系统菜单栏盖住顶端时网页就不算悬停了，
 * 工具栏会马上收起。这里只在鼠标明确离开（在网页里移到了工具栏附近以外）时才收起。
 * `win`：工具栏在哪个窗口里（弹出窗口的工具栏也用它，见 PopoutView）
 */
export function useToolbarReveal(active: boolean, toolbar: RefObject<HTMLElement | null>, win: Window = window) {
  // 全屏中切换到别的连接时会重新挂载，这时鼠标还在工具栏上：先显示
  const [revealed, setRevealed] = useState(active);
  const shown = useRef(active);
  useEffect(() => {
    const set = (v: boolean) => {
      shown.current = v;
      setRevealed(v);
    };
    if (!active) {
      set(false);
      return;
    }
    const near = (x: number, y: number) => {
      const r = toolbar.current?.getBoundingClientRect();
      return !!r && x >= r.left - KEEP_NEAR && x <= r.right + KEEP_NEAR && y <= r.bottom + KEEP_NEAR;
    };
    const onPointer = (e: PointerEvent) => {
      // 按着键拖动时（例如把远程的窗口拖到顶端）不弹出；触摸屏点一下顶端也能弹出
      if (e.clientY <= HOT_EDGE && (e.buttons === 0 || e.type === "pointerdown")) set(true);
      else if (shown.current && !near(e.clientX, e.clientY)) set(false);
    };
    const onLeave = (e: MouseEvent) => {
      if (e.relatedTarget) return; // 还在网页里
      set(e.clientY <= LEAVE_TOP && e.buttons === 0);
    };
    const doc = win.document;
    win.addEventListener("pointermove", onPointer);
    win.addEventListener("pointerdown", onPointer);
    doc.addEventListener("mouseout", onLeave);
    return () => {
      win.removeEventListener("pointermove", onPointer);
      win.removeEventListener("pointerdown", onPointer);
      doc.removeEventListener("mouseout", onLeave);
    };
  }, [active, toolbar, win]);
  return revealed;
}

export function SessionView({ s, sessionWindow, captionFrame }: { s: RemoteSession; sessionWindow?: Popout; captionFrame?: WindowFrame }) {
  // 订阅语言切换（文案直接用导入的 t）
  useT();
  useSession(s);
  const consoleImmersive = useStore((st) => st.immersive);
  const immersive = sessionWindow ? sessionWindow.fullscreen : consoleImmersive;
  const multi = useStore((st) => !sessionWindow && st.sessions.length > 1);
  const title = useSessionTitle(s);
  const frame = captionFrame ?? sessionWindow?.frame ?? undefined;
  const [menu, setMenu] = useState<Menu>(null);
  const [controlCenterOpen, setControlCenterOpen] = useState(false);
  const [toast, setToast] = useState<string | null>(null);
  // 这里接着的手柄（接上、拔掉时刷新）
  useSyncExternalStore(gamepads.subscribe, gamepads.getVersion);
  const pads = gamepads.pads;
  /** 正在往画面上拖文件 */
  const [dropping, setDropping] = useState(false);
  // 对方要求配对码、或者对方的身份变了（要重新配对）时输入的配对码
  const [pairing, setPairing] = useState("");
  const needsPairing =
    s.state === "closed" &&
    (s.closedReason?.kind === "pairingRequired" ||
      s.closedReason?.kind === "pairingFailed" ||
      s.closedReason?.kind === "pairingUnavailable" ||
      s.closedReason?.kind === "hostKeyChanged");
  const toolbarRef = useRef<HTMLElement>(null);
  const hoverMenuTimer = useRef<number | undefined>(undefined);
  useEffect(() => () => window.clearTimeout(hoverMenuTimer.current), []);
  const revealed = useToolbarReveal(immersive, toolbarRef, sessionWindow?.win);
  // 菜单关掉后键盘回到远程画面（例如按 Esc 关掉画质面板后接着打字）
  const closeMenu = useCallback(() => {
    window.clearTimeout(hoverMenuTimer.current);
    setMenu(null);
    setControlCenterOpen(false);
    s.focus();
  }, [s]);
  const toggleMenu = (m: Menu) => setMenu((cur) => (cur === m ? null : m));

  useEffect(() => {
    if (!toast) return;
    const t = window.setTimeout(() => setToast(null), 2400);
    return () => clearTimeout(t);
  }, [toast]);

  // 第一次锁定鼠标时（自动模式里被控端隐藏光标、进入游戏模式）提示怎么放开：
  // 全屏时 Esc 发给了对方，指针也碰不到顶端叫出工具栏
  const pointerLocked = s.pointerLocked;
  const lockHinted = useRef(false);
  useEffect(() => {
    if (!pointerLocked || lockHinted.current) return;
    lockHinted.current = true;
    setToast(t("session.mouseLocked"));
  }, [pointerLocked]);

  const fullscreen = async () => {
    setMenu(null);
    setControlCenterOpen(false);
    if (sessionWindow) await sessionWindow.setFullscreen(!sessionWindow.fullscreen);
    else await toggleFullscreen();
    s.focus();
  };

  const typeClipboard = async () => {
    try {
      const text = await api.localClipboardText();
      if (!text) return setToast(t("session.noClipboard"));
      s.sendText(text);
      setToast(t("session.typed", { n: text.length }));
    } catch (e) {
      setToast(errorText(e));
    }
    s.focus();
  };

  const st = s.stats;
  const live = s.state === "live";
  // 同时看着好几个显示器（多屏）
  const showingAll = s.allDisplays && s.shown.length > 1;
  const rtt = st.rttMs != null ? Math.round(st.rttMs) : null;
  const rttClass = rtt == null ? "" : rtt < 60 ? "good" : rtt < 150 ? "ok" : "bad";

  const controlRow = (panel: Exclude<Menu, null>, icon: ReactNode, label: string, disabled = false) => (
    <div className="control-center-row-anchor" onPointerEnter={(event) => {
      window.clearTimeout(hoverMenuTimer.current);
      // Narrow windows use explicit forward/back pages. Hovering the row that
      // appears under Back must not immediately open another page again.
      const owner = event.currentTarget.ownerDocument.defaultView;
      if (event.pointerType === "mouse" && !disabled && owner && owner.innerWidth > 760)
        hoverMenuTimer.current = window.setTimeout(() => setMenu(panel), 200);
    }} onPointerLeave={() => window.clearTimeout(hoverMenuTimer.current)}>
      <Button className={`control-center-row ${menu === panel ? "active" : ""}`} variant="ghost" disabled={disabled}
        title={label} aria-expanded={menu === panel} onPress={() => { window.clearTimeout(hoverMenuTimer.current); setMenu(panel); }}
        onKeyDown={(event) => {
          if (event.key !== "ArrowRight") return;
          event.preventDefault(); setMenu(panel);
          const doc = event.currentTarget.ownerDocument;
          doc.defaultView?.requestAnimationFrame(() => {
            const button = doc.querySelector(".control-center-submenus .app-popover button") as HTMLButtonElement | null;
            button?.focus();
          });
        }}>
        {icon}<span>{label}</span><IconChevron size={14} className="control-center-arrow" />
      </Button>
    </div>
  );

  const displayMenu = s.displays.length > 0 && (
      <div className="menu-anchor">
        <Button className="tb-btn icon" onPress={() => toggleMenu("display")} title={t("session.switchDisplay")} aria-label={t("session.switchDisplay")} aria-expanded={menu === "display"}>
          <IconMonitor size={17} />
          {immersive && <IconChevron size={14} />}
        </Button>
        {menu === "display" && (
          <Dropdown onClose={closeMenu} className="display-menu">
            {s.displays.map((d) => {
              const popped = s.isPopped(d.index);
              const canPop = s.canPopOut(d.index);
              return (
                <div key={d.index} className="dd-row">
                  <Button
                    className={`dd-item ${(showingAll ? s.shown.includes(d.index) : d.index === s.currentDisplay) ? "active" : ""}`}
                    onPress={() => {
                      // 点一个显示器：只看它；它在单独的窗口里时切到那个窗口
                      if (popped) {
                        setMenu(null);
                        s.focusPopout(d.index);
                        return;
                      }
                      s.selectDisplay(d.index);
                      closeMenu();
                    }}
                  >
                    <span>
                      {t("session.display", { n: d.index + 1 })}
                      {d.primary ? t("session.primary") : ""}
                      {popped && <span className="muted small block">{t("session.inWindow")}</span>}
                    </span>
                    <span className="muted small">
                      {d.width}×{d.height}
                    </span>
                  </Button>
                  {(popped || canPop) && (
                    // 放到单独的窗口里 / 放回来（要在点击里开窗口：浏览器只在用户操作里让开）
                    <Button
                      className="dd-icon"
                      title={popped ? t("session.popIn") : t("session.popOut")}
                      onPress={() => {
                        if (popped) {
                          s.dockDisplay(d.index);
                          closeMenu();
                        } else {
                          setMenu(null);
                          if (!s.popOut(d.index)) setToast(t("session.popOutFailed"));
                        }
                      }}
                    >
                      {popped ? <IconPopIn size={16} /> : <IconPopOut size={16} />}
                    </Button>
                  )}
                </div>
              );
            })}
            {s.canShowAll && (
              <>
                <div className="dd-sep" />
                <MenuToggle label={t("session.showAll")} description={t("session.showAllHint")}
                  detail={s.displays.length > s.maxStreams ? t("session.showAllLimit", { n: s.maxStreams }) : undefined}
                  checked={s.allDisplays} onChange={(value) => { s.setAllDisplays(value); s.focus(); }} />
                <div className="dd-foot muted small">{t("session.popOutHint")}</div>
              </>
            )}
          </Dropdown>
        )}
      </div>
  );
  return (
    <div className={`session-view control-center-session ${immersive ? "immersive" : ""} ${s.nativeWindow ? "native-session" : ""}`}>
      {immersive && <div className="hot-edge" />}
      <header ref={toolbarRef} data-native-overlay className={`toolbar session-caption ${revealed ? "revealed" : ""}`}
        onMouseDown={(event) => {
          if (!frame || event.button !== 0 || (event.target as Element).closest("button,input,[role=slider],.app-popover")) return;
          if (event.detail === 2) void frame.toggleMaximize(); else void frame.startDragging?.();
        }}>
        {/* 像浏览器的地址栏：连的是哪台、现在怎么样 */}
        <div className="addr">
          {immersive && multi ? (
            // 全屏时看不到标签栏：在这里切换到其它连接
            <div className="menu-anchor addr-switch">
              <Button
                className={`addr-title switcher ${menu === "sessions" ? "on" : ""}`}
                title={t("session.switchSession")}
                onPress={() => toggleMenu("sessions")}
              >
                <span className={`dot ${s.state}`} />
                <span className="host">{title}</span>
                <IconChevron size={14} />
              </Button>
              {menu === "sessions" && <SessionSwitcher current={s} onClose={closeMenu} />}
            </div>
          ) : (
            <div className="addr-title" title={`${s.hostName} · ${s.hostOs}`}>
              <span className={`dot ${s.state}`} />
              <span className="host">{title}</span>
            </div>
          )}
          <span
            className="addr-code"
            title={s.safety ? `${t("session.safety", { code: s.safety })} · ${t("session.safetyHint")}` : undefined}
          >
            {fmtCode(s.code)}
          </span>

          <div className="addr-stats">
            {live ? (
              <>
                <span>{Math.round(st.fps)} fps</span>
                <span className="stat-bandwidth" title={`${t("session.statsTotalRate")}${st.videoKbps != null ? ` · ${t("session.statsVideoRate")} ${fmtKbps(st.videoKbps)}` : ""}`}>{fmtKbps(st.kbps)}</span>
                <span className={`rtt ${rttClass}`}>{rtt != null ? `${rtt} ms` : "— ms"}</span>
                {st.width > 0 && (
                  <span className="muted stat-path" title={t("session.pathTitle")}>
                    {st.direct ? t("session.direct") : t("session.relayed")}
                  </span>
                )}
                {s.syncActive && s.syncStats.videoDelayMs >= 5 && (
                  <span className="muted" title={t("session.syncTitle")}>
                    {t("session.sync", { ms: Math.round(s.syncStats.videoDelayMs) })}
                  </span>
                )}
                {st.width > 0 && (
                  <span className="muted stat-res">
                    {st.width}×{st.height}
                  </span>
                )}
              </>
            ) : (
              <span className="muted">{sessionStateText(s)}</span>
            )}
          </div>
          {s.encoder && live && (
            <span className={`tag ${s.encoder.hardware ? "hw" : ""}`} title={s.encoder.name}>
              <IconCpu size={13} />
              <span className="tag-text">
                {CODEC_LABEL[s.encoder.codec]} · {s.encoder.hardware ? t("session.hwEncoding") : t("session.swEncoding")}
              </span>
            </span>
          )}
        </div>

        {s.displays.length > 1 && <div className="caption-display-tabs" role="group" aria-label={t("session.switchDisplay")}>
          {s.displays.map((display) => <Button key={display.index} className="caption-display-tab"
            aria-pressed={!s.allDisplays && display.index === s.targetDisplay}
            aria-busy={s.switchingDisplay && display.index === s.targetDisplay}
            title={`${display.name} · ${display.width}×${display.height}`} onPress={() => {
              if (s.isPopped(display.index)) s.focusPopout(display.index); else s.selectDisplay(display.index);
            }}>
            {s.switchingDisplay && display.index === s.targetDisplay ? <Spinner size="sm" color="current" /> : <IconMonitor size={14} />}
            <span>{t("session.display", {n:display.index+1})}{display.primary ? t("session.primary") : ""}</span>
          </Button>)}
        </div>}
        <div className="tb-right">
          <div className="menu-anchor control-center-anchor">
            <Button className={`tb-btn control-center-trigger ${controlCenterOpen ? "on" : ""}`} aria-expanded={controlCenterOpen}
              onPress={() => { setControlCenterOpen(!controlCenterOpen); setMenu(null); }}>
              <IconSliders size={17} /><span>{t("control.title")}</span>
            </Button>
            {controlCenterOpen && <Popover className={`control-center-menu ${menu ? "has-panel" : ""}`} onClose={closeMenu}>
              <div className="control-center-navigation">
                {controlRow("display", <IconMonitor size={17} />, s.displays.length ? `${t("session.display", { n: s.targetDisplay + 1 })} · ${s.displays[s.targetDisplay]?.name ?? ""}` : t("session.switchDisplay"), !s.displays.length)}
                {s.displays.length > 1 && <Button className="control-center-row" variant="ghost" onPress={() => {
                  s.selectDisplay((s.targetDisplay + 1) % s.displays.length); closeMenu();
                }}><IconRefresh size={17} /><span>{t("control.nextDisplay")}</span></Button>}
                <div className="control-center-divider" />
                {controlRow("quality", <IconSliders size={17} />, t("session.quality"))}
                {controlRow("scale", <IconFit size={17} />, t("control.window"))}
                {controlRow("audio", s.audioError !== null || micProblem(s) ? <IconWarn size={17} /> : <IconVolume size={17} />, t("control.sound"))}
                {s.privacyState !== null && controlRow("privacy", <IconShield size={17} />, t("control.security"))}
                {s.hostPlatform !== "android" && s.hostPlatform !== "ios" && controlRow("mouse", <IconMouse size={17} />, t("control.peripherals"))}
                {controlRow("clipboard", <IconClipboard size={17} />, t("session.clipboard"))}
                {controlRow("keys", <IconKeyboard size={17} />, t("control.tools"))}
                <div className="control-center-divider" />
                <Button className="control-center-row" variant="ghost" title={immersive ? t("session.exitFullscreen") : t("session.fullscreen")} onPress={fullscreen}>
                  {immersive ? <IconShrink size={17} /> : <IconExpand size={17} />}<span>{t(immersive ? "session.exitFullscreen" : "session.fullscreen")}</span>
                </Button>
                <div className="control-center-divider" />
                <Button className="control-center-row control-center-disconnect" variant="ghost" title={t("session.disconnect")} onPress={() => closeTab(s.id)}>
                  <IconPower size={17} /><span>{t("session.disconnect")}</span>
                </Button>
              </div>
              <div className="control-center-back"><Button variant="ghost" onPress={() => setMenu(null)}><IconChevron size={14}/>{t("control.back")}</Button></div>
              <Surface className="control-center-submenus" data-open={menu !== null || undefined}
                data-native-overlay data-native-overlay-surface
                onKeyDown={(event) => { if(event.key === "ArrowLeft") { event.preventDefault(); setMenu(null); } }}>
          {displayMenu}

          <div className="menu-anchor">

            {menu === "quality" && <QualityPanel s={s} onClose={closeMenu} />}
          </div>

          <div className="menu-anchor">

            {menu === "keys" && (
              <Dropdown onClose={closeMenu}>
                <div className="dd-title pop-title">{t("session.shortcuts")}</div>
                {s.hostActions.length > 0
                  ? // 手机：系统操作（返回、主页……），对方列出了哪些就显示哪些
                    s.hostActions.map((a) => (
                      <Button
                        key={a}
                        className="dd-item"
                        onPress={() => {
                          s.sendSystem(a);
                          closeMenu();
                          s.focus();
                        }}
                      >
                        {t(`action.${a}` as const)}
                      </Button>
                    ))
                  : combosFor(s.hostPlatform, s.hostOs).map((c) => (
                      <Button
                        key={c.label}
                        className="dd-item"
                        onPress={() => {
                          s.sendCombo(c.keys);
                          closeMenu();
                          s.focus();
                        }}
                      >
                        {t(c.label)}
                      </Button>
                    ))}
                {s.hostPlatform === "mac" && (
                  <>
                    <div className="dd-sep" />
                    <MenuToggle label={t("session.swapCtrlCommand")} checked={s.swapCtrlCommand}
                      onChange={(value) => { s.setSwapCtrlCommand(value); closeMenu(); s.focus(); }} />
                  </>
                )}
              </Dropdown>
            )}
          </div>

          <div className="menu-anchor">

            {menu === "clipboard" && (
              <Dropdown onClose={closeMenu} className="clipboard-menu">
                <div className="clipboard-sync-section">
                  <div className="clipboard-sync-row">
                    <span className="clipboard-label">{t("session.clipSync")}</span>
                    <Toggle label={t("session.clipSync")}
                      checked={s.clipboardSync}
                      onChange={(value) => s.setClipboardSync(value)}
                    />
                  </div>
                  <p className="clipboard-description">{t(api.kind === "web" ? "session.clipSyncHintWeb" : "session.clipSyncHint")}</p>
                  <p className="clipboard-description">{t(api.kind === "web" ? "session.clipFilesHintWeb" : "session.clipFilesHint")}</p>
                </div>
                <div className="clipboard-action-section">
                <Button
                  className="clipboard-send-action" variant="ghost" fullWidth
                  onPress={() => {
                    closeMenu();
                    void typeClipboard();
                  }}
                >
                  <IconKeyboard size={18} />
                  <span className="clipboard-action-copy">
                    <span className="clipboard-label">{t("session.clipType")}</span>
                    <span className="clipboard-description">{t("session.clipTypeHint")}</span>
                  </span>
                </Button>
                </div>
              </Dropdown>
            )}
          </div>
          <div className="menu-anchor">

            {menu === "audio" && (
              <Dropdown onClose={closeMenu} className="audio-menu">
                <MenuToggle label={t("session.playSound")} description={audioHint(s)} checked={s.audioEnabled}
                  onChange={(value) => s.setAudioEnabled(value)} />
                <div className="session-audio-volume">
                  <div><span>{t("control.volume")}</span><output>{Math.round(s.audioVolume * 100)}%</output></div>
                  <Slider aria-label={t("control.volume")} minValue={0} maxValue={100} step={1} value={Math.round(s.audioVolume * 100)}
                    isDisabled={!s.audioEnabled} onChange={(value) => s.setAudioVolume((Array.isArray(value) ? value[0] : value) / 100)}>
                    <Slider.Track><Slider.Fill /><Slider.Thumb /></Slider.Track>
                  </Slider>
                  <p className="session-menu-description">{t("control.volumeHint")}</p>
                </div>
                <MenuToggle label={t("session.avSync")} description={t("session.avSyncHint")} detail={syncHint(s)}
                  checked={s.avSync} disabled={!s.audioEnabled} onChange={(value) => s.setAvSync(value)} />
                {s.micState !== null && s.micState !== "unsupported" && <>
                  <div className="dd-sep" />
                  <MenuToggle label={t("mic.send")} description={micHint(s)} checked={s.micEnabled} onChange={(value) => s.setMicEnabled(value)} />
                </>}
              </Dropdown>
            )}
          </div>
          {s.privacyState !== null && (
            // 防窥模式：对方说了它的状态才显示（Windows、macOS 被控端）；开不了的也显示，在菜单里说明为什么
            <div className="menu-anchor">

              {menu === "privacy" && (
                <Dropdown onClose={closeMenu} className="audio-menu">
                  <MenuToggle label={t("privacy.toggle")} description={privacyHint(s)} checked={privacyActive(s)}
                    disabled={!privacyUsable(s)} onChange={(value) => s.setPrivacy(value)} />
                  {privacyUsable(s) && (
                    <>
                      <div className="dd-sep" />
                      <div className="dd-foot muted small">{t("privacy.note")}</div>
                    </>
                  )}
                </Dropdown>
              )}
            </div>
          )}
          {s.gamepadState !== null && pads.length > 0 && (
            // 手柄：对方说了它能不能接、这里也接着手柄（浏览器在手柄上按过键之后才说）时才显示
            <div className="menu-anchor">
              <button
                className={`tb-btn icon ${menu === "gamepad" ? "on" : ""}`}
                title={s.gamepadSendable ? t("session.gamepadOn") : t("session.gamepad")}
                onClick={() => toggleMenu("gamepad")}
              >
                <IconController size={17} />
                {s.gamepadEnabled && s.gamepadState !== "ready" ? (
                  <span className="tb-dot warn" />
                ) : (
                  s.gamepadSendable && <span className="tb-dot" />
                )}
              </button>
              {menu === "gamepad" && (
                <Dropdown onClose={closeMenu} className="audio-menu">
                  <label className="dd-item toggle">
                    <span>
                      {t("gamepad.send")}
                      <span className="muted small block">
                        {gamepadHint(s.gamepadState, s.hostPlatform, s.gamepadDetail)}
                      </span>
                    </span>
                    <input
                      type="checkbox"
                      className="switch"
                      checked={s.gamepadEnabled}
                      onChange={(e) => s.setGamepadEnabled(e.target.checked)}
                    />
                  </label>
                  <div className="dd-sep" />
                  <div className="dd-foot muted small">{t("gamepad.pads")}</div>
                  {pads.map((p) => (
                    <div key={p.pad} className="dd-foot small">
                      {t("gamepad.pad", { n: p.pad + 1, name: p.name })}
                      {!p.rumble && <span className="muted"> {t("gamepad.noRumble")}</span>}
                    </div>
                  ))}
                  <div className="dd-sep" />
                  <div className="dd-foot muted small">{t("gamepad.note")}</div>
                </Dropdown>
              )}
            </div>
          )}
          {s.hostPlatform !== "android" && s.hostPlatform !== "ios" && (
            // 鼠标：自动 / 桌面 / 游戏（见 input.ts），还有画面里有光标时显不显示本机光标。手机是点触屏的，没有这些
            <div className="menu-anchor">

              {menu === "mouse" && <MouseMenu s={s} onClose={closeMenu} />}
            </div>
          )}
          <div className="menu-anchor">

            {menu === "scale" && <ScaleMenu s={s} onClose={closeMenu} />}
          </div>

              </Surface>
            </Popover>}
          </div>
        </div>
        {frame && !immersive && <WindowButtons frame={frame} ownerDocument={sessionWindow?.doc ?? document} closeLabel={t("session.close")} />}
      </header>

      <div
        className={`stage ${dropping ? "dropping" : ""}`}
        // 拖到画面上的文件（文件夹也行）：放进对方的剪贴板，在对方那里粘贴（见 files.ts）。桌面版的窗口里拖放由 Tauri 接管
        onDragOver={(e) => {
          if (api.kind !== "web" || !live || !e.dataTransfer.types.includes("Files")) return;
          e.preventDefault();
          e.dataTransfer.dropEffect = "copy";
          if (!dropping) setDropping(true);
        }}
        onDragLeave={(e) => {
          if (e.currentTarget === e.target) setDropping(false);
        }}
        onDrop={(e) => {
          if (api.kind !== "web" || !live) return;
          e.preventDefault();
          setDropping(false);
          const files = LocalFiles.fromDataTransfer(e.dataTransfer);
          if (files && s.offerFiles(files)) setToast(t("session.filesOffered"));
        }}
      >
        <CanvasHost s={s} interactive={s.state === "live" && !s.switchingDisplay} />
        {s.switchingDisplay && <div className="display-switch-feedback" data-native-overlay role="status">
          <Spinner size="sm" color="current" /><span>{t("session.switchingDisplay", { n: s.targetDisplay + 1 })}</span>
        </div>}
        {dropping && <div className="drop-hint">{t("session.dropFiles")}</div>}

        {s.state !== "live" && (
          <div className="stage-overlay">
            {s.state === "closed" ? (
              <Card className="overlay-card">
                <IconWarn size={28} />
                <div className="overlay-title">{s.retries > 0 ? t("session.reconnectFailed") : t("session.lost")}</div>
                <div className="muted">{s.closedReason ? problemText(s.closedReason) : t("session.ended")}</div>
                {needsPairing && (
                  <Input
                    className="pairing-input"
                    value={pairing}
                    inputMode="numeric"
                    autoComplete="off"
                    placeholder="000 000"
                    aria-label={t("connect.pairing")}
                    autoFocus
                    onChange={(e) => setPairing(e.target.value.replace(/\D/g, "").slice(0, 6))}
                    onKeyDown={(e) => {
                      if (e.key === "Enter" && pairing.length === 6) s.pairWith(pairing);
                    }}
                  />
                )}
                <div className="overlay-actions">
                  {needsPairing ? (
                    <Button className="primary-btn small" disabled={pairing.length !== 6} onPress={() => s.pairWith(pairing)}>
                      <IconRefresh size={16} />
                      {t("session.pairAndReconnect")}
                    </Button>
                  ) : (
                    <Button className="primary-btn small" onPress={() => s.reconnect()}>
                      <IconRefresh size={16} />
                      {t("session.reconnect")}
                    </Button>
                  )}
                  <Button className="ghost-btn" onPress={() => closeTab(s.id)}>
                    {t("session.close")}
                  </Button>
                </div>
              </Card>
            ) : s.state === "waiting" ? (
              <Card className="overlay-card">
                <Spinner size="md" color="current" />
                <div className="overlay-title">{t("session.waiting")}</div>
                <div className="muted small">{t("session.waitingHint")}</div>
                <div className="overlay-actions">
                  <Button className="ghost-btn" onPress={() => closeTab(s.id)}>
                    {t("session.close")}
                  </Button>
                </div>
              </Card>
            ) : (
              <Card className="overlay-card">
                <Spinner size="md" color="current" />
                <div className="overlay-title">
                  {s.state === "reconnecting" ? t("session.reconnecting") : t("session.connecting")}
                </div>
                {s.closedReason && <div className="muted small">{problemText(s.closedReason)}</div>}
                {s.retries > 0 && <div className="muted small">{t("session.attempt", { n: s.retries })}</div>}
              </Card>
            )}
          </div>
        )}

        {s.notice && (
          <div className="notice" onClick={() => s.dismissNotice()}>
            <IconWarn size={16} />
            <span>{noticeText(s.notice)}</span>
          </div>
        )}
        {live && s.gamePaused && <div className="lock-hint">{t("session.clickToLock")}</div>}
        {s.remoteFiles && (
          <div className="files-bar">
            <span className="files-bar-text">
              {s.download
                ? t("session.downloading", {
                    pct: s.download.total > 0 ? Math.floor((s.download.done * 100) / s.download.total) : 0,
                  })
                : t("session.remoteFiles", {
                    n: s.remoteFiles.items.length,
                    names: s.remoteFiles.items
                      .slice(0, 3)
                      .map((i) => i.path[0])
                      .join("、")
                      .concat(s.remoteFiles.items.length > 3 ? "…" : ""),
                  })}
            </span>
            <Button className="primary-btn small" disabled={s.download !== null} onPress={() => void s.downloadRemoteFiles()}>
              {t("session.download")}
            </Button>
            <Button className="ghost-btn small" disabled={s.download !== null} onPress={() => s.dismissRemoteFiles()}>
              ✕
            </Button>
          </div>
        )}
        {toast && <div className="toast">{toast}</div>}
      </div>
    </div>
  );
}

/** 鼠标菜单：三种模式（点了马上生效，游戏模式马上锁定指针），画面里有光标时显不显示本机光标，怎么放开鼠标 */
function MouseMenu({ s, onClose }: { s: RemoteSession; onClose: () => void }) {
  const localCursor = useStore((st) => st.localCursor);
  const game = s.mouseMode === "game";
  return (
    <Dropdown onClose={onClose} className="mouse-menu">
      <div className="dd-title pop-title">{t("mouse.title")}</div>
      {MOUSE_MODES.map((m) => {
        const Icon = MOUSE_ICONS[m];
        return (
          <Button
            key={m}
            className={`dd-item mode ${s.mouseMode === m ? "active" : ""}`}
            aria-pressed={s.mouseMode === m}
            onPress={() => {
              // 在点击里换：游戏模式要马上锁定指针，浏览器只在用户操作里让锁定
              s.setMouseMode(m);
              onClose();
            }}
          >
            <Icon size={18} />
            <span>
              {t(`mouse.${m}`)}
              <span className="muted small block">{t(`mouse.${m}.hint`)}</span>
            </span>
            {s.mouseMode === m && <IconCheck size={15} className="menu-selection-check" />}
          </Button>
        );
      })}
      <div className="dd-sep" />
      <MenuToggle label={t("mouse.localCursor")} description={t(game ? "mouse.localCursor.game" : "mouse.localCursor.hint")}
        checked={localCursor} disabled={game} onChange={(value) => store.setLocalCursor(value)} />
      <div className="dd-sep" />
      <div className="dd-foot muted small">{t("mouse.footer")}</div>
    </Dropdown>
  );
}

/** 显示方式：适应窗口 / 原始大小 / 本地放大，以及原始大小时的滚屏方式（见 scroll-style.ts） */
function ScaleMenu({ s, onClose }: { s: RemoteSession; onClose: () => void }) {
  const scrollStyle = useStore((st) => st.scrollStyle);
  // 放大时只用滚动条（自动滚动、边缘滚动只用在 1:1）：滚屏方式先不能选，原因写在 title 里
  const zoomed = s.scaleMode === "native" && s.zoom !== 1;
  return (
    <Dropdown onClose={onClose} className="scale-menu">
      <div className="dd-title pop-title">{t("scale.title")}</div>
      {SCALE_MODES.map((m) => (
        <Button
          key={m}
          className={`dd-item ${s.scaleMode === m && (m === "fit" || s.zoom === 1) ? "active" : ""}`}
          aria-pressed={s.scaleMode === m && (m === "fit" || s.zoom === 1)}
          onPress={() => {
            s.setScaleMode(m);
            onClose();
          }}
        >
          {t(`scale.${m}`)}
          {s.scaleMode === m && (m === "fit" || s.zoom === 1) && <IconCheck size={15} />}
        </Button>
      ))}
      <div className="dd-sep" />
      <div className="dd-title pop-title">{t("scale.zoomTitle")}</div>
      <div className="scale-zoom-options" role="group" aria-label={t("scale.zoomTitle")}>
      {ZOOM_LEVELS.map((zoom) => (
        <Button
          key={zoom}
          className={`dd-item ${s.scaleMode === "native" && s.zoom === zoom ? "active" : ""}`}
          aria-pressed={s.scaleMode === "native" && s.zoom === zoom}
          aria-label={t("scale.zoomPercent", { percent: zoom * 100 })}
          onPress={() => {
            s.setScaleMode("native", zoom);
            onClose();
          }}
        >
          {zoom * 100}%
          {s.scaleMode === "native" && s.zoom === zoom && <IconCheck size={15} />}
        </Button>
      ))}
      </div>
      <div className="dd-sep" />
      <div className="dd-title pop-title">{t("scale.scrollStyle")}</div>
      {SCROLL_STYLES.map((m) => (
        <Button
          key={m}
          className={`dd-item ${scrollStyle === m ? "active" : ""}`}
          aria-pressed={scrollStyle === m}
          disabled={zoomed}
          title={zoomed ? t("scale.zoomScrollbar") : undefined}
          onPress={() => {
            store.setScrollStyle(m);
            onClose();
          }}
        >
          {t(`scroll.${m}`)}
          {scrollStyle === m && <IconCheck size={15} />}
        </Button>
      ))}
      {zoomed && <div className="dd-foot muted small">{t("scale.zoomScrollbar")}</div>}
    </Dropdown>
  );
}

function audioHint(s: RemoteSession): string {
  if (!s.audioEnabled) return t("audio.muted");
  if (s.audioError !== null) return t("notice.audioFailed", { detail: s.audioError });
  const st = s.audio.stats;
  return st ? t("audio.jitter", { ms: Math.round(st.targetMs) }) : t("audio.remote");
}

/** 麦克风打开了、但声音没发过去（本机采集不了，或者对方现在接不了） */
function micProblem(s: RemoteSession): boolean {
  return s.micError !== null || (s.micEnabled && s.micState !== "ready");
}

function micHint(s: RemoteSession): string {
  if (s.micError !== null) return t(`mic.local.${s.micError}` as const);
  const device = s.hostPlatform === "windows" ? "Steam Streaming Microphone" : "Airhand Microphone";
  switch (s.micState) {
    case "noDevice":
      return t("mic.noDevice");
    case "steamMissing":
      return t("mic.steamMissing");
    case "preparing":
      return s.hostPlatform === "windows" ? t("mic.preparingSteam") : t("mic.preparing");
    case "setupFailed":
      return t("mic.setupFailed", { detail: s.micDetail ?? "—" });
    case "busy":
      return t("mic.busy");
    case "failed":
      return t("mic.failed", { device, detail: s.micDetail ?? "—" });
    default: {
      const hint = t(s.micLive ? "mic.live" : "mic.ready", { device });
      return s.hostPlatform === "mac" ? `${hint} ${t("mic.macPermission")}` : hint;
    }
  }
}

/** 防窥模式开着或者正在打开 */
function privacyActive(s: RemoteSession): boolean {
  return s.privacyState === "on" || s.privacyState === "starting";
}

/** 对方能开防窥模式（Windows 装了虚拟显示器驱动、Mac 允许了辅助功能，设置也允许） */
function privacyUsable(s: RemoteSession): boolean {
  return s.privacyState !== "unavailable" && s.privacyState !== "notAllowed";
}

/** 防窥模式现在怎么样。对方是 Mac 时不换虚拟显示器，开不了的原因也不一样 */
function privacyHint(s: RemoteSession): string {
  const mac = s.hostPlatform === "mac";
  switch (s.privacyState) {
    case "unavailable":
      return t(mac ? "privacy.unavailableMac" : "privacy.unavailable");
    case "notAllowed":
      return t("privacy.notAllowed");
    case "starting":
      return t(mac ? "privacy.startingMac" : "privacy.starting");
    case "on":
      return t("privacy.on");
    case "failed":
      return t("privacy.failed", { detail: s.privacyDetail ?? "—" });
    default:
      return t(mac ? "privacy.offMac" : "privacy.off");
  }
}

function syncHint(s: RemoteSession): string {
  if (!s.audioEnabled) return t("sync.needSound");
  const { skewMs, videoDelayMs, extraMs } = s.syncStats;
  if (skewMs === null) return t("sync.waiting");
  const skew = Math.round(skewMs);
  if (!s.avSync) return skew >= 0 ? t("sync.audioLate", { ms: skew }) : t("sync.videoLate", { ms: -skew });
  const before = skew >= 0 ? t("sync.wasAudioLate", { ms: skew }) : t("sync.wasVideoLate", { ms: -skew });
  if (extraMs > 0) return t("sync.audioDelayed", { ms: Math.round(extraMs), before });
  return t("sync.videoDelayed", { ms: Math.round(videoDelayMs), before });
}

/** 全屏时切换到其它连接（标签栏藏起来了），仍然保持全屏 */
function SessionSwitcher({ current, onClose }: { current: RemoteSession; onClose: () => void }) {
  const sessions = useStore((st) => st.sessions);
  return (
    <Dropdown onClose={onClose} className="left session-menu">
      {sessions.map((x) => (
        <SwitcherItem
          key={x.id}
          s={x}
          active={x === current}
          onPick={() => {
            onClose();
            store.setView(x.id);
          }}
        />
      ))}
    </Dropdown>
  );
}

function SwitcherItem({ s, active, onPick }: { s: Session; active: boolean; onPick: () => void }) {
  useSession(s);
  const title = useSessionTitle(s);
  return (
    <Button className={`dd-item ${active ? "active" : ""}`} onPress={onPick}>
      <span className="dd-main">
        <span className={`dot ${s.state}`} />
        <span className="ellipsis">{title}</span>
      </span>
      <span className="muted small">{s.state === "live" ? fmtCode(s.code) : sessionStateText(s)}</span>
    </Button>
  );
}

function MenuToggle({ label, description, detail, checked, disabled, onChange }: {
  label: string; description?: string; detail?: string; checked: boolean; disabled?: boolean; onChange: (value: boolean) => void;
}) {
  return <section className="session-menu-setting" data-disabled={disabled || undefined}>
    <div className="session-menu-setting-header"><span>{label}</span>
      <Toggle label={label} checked={checked} disabled={disabled} onChange={onChange} />
    </div>
    {description && <p className="session-menu-description">{description}</p>}
    {detail && <p className="session-menu-description session-menu-detail">{detail}</p>}
  </section>;
}

function Dropdown({ children, onClose, className = "" }: { children: ReactNode; onClose: () => void; className?: string }) {
  return (
    <Popover className={`dropdown toolbar-dropdown ${className}`} onClose={onClose}>
      {children}
    </Popover>
  );
}
