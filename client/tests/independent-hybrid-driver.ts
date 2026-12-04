// Opt-in test loaded only by the real WebView2 desktop regression.
import { invoke } from "@tauri-apps/api/core";
import { openSession } from "../src/lib/actions";
import { store } from "../src/lib/store";
import { api } from "../src/lib/api";
import { t } from "../src/lib/i18n";

const pause = (ms = 250) => new Promise((resolve) => setTimeout(resolve, ms));
function check(value: unknown, message: string): asserts value { if (!value) throw new Error(message); }
async function until<T>(read: () => T | Promise<T>, message: string): Promise<NonNullable<T>> {
  const deadline = performance.now() + 25000;
  while (performance.now() < deadline) { const value = await read(); if (value) return value as NonNullable<T>; await pause(50); }
  throw new Error(message);
}

export async function run(options: { code: string; pairing: string | null; layoutOnly?: boolean }) {
  const originalLayout = api.layoutNativeSession;
  const layoutEvidence: unknown[] = [];
  let rejectedInitialLayout = false;
  api.layoutNativeSession = async (layout) => {
    try {
      if (!rejectedInitialLayout && layout.surfaces.length > 0) {
        rejectedInitialLayout = true;
        throw new Error("test: HWND registration has not completed yet");
      }
      const value = await originalLayout?.(layout);
      layoutEvidence.push({sid:layout.sid,label:layout.label,surfaces:layout.surfaces.map(({x,y,width,height})=>({x,y,width,height})),ok:true});
      return value;
    } catch (error) {
      layoutEvidence.push({sid:layout.sid,label:layout.label,surfaces:layout.surfaces.length,error});
      throw error;
    }
  };
  try {
    await until(() => store.get().server.state === "connected", "relay not connected");
    await openSession(options.code, { codec: "h265", fps: 60, bitrateKbps: 18000, maxShort: 1440, adaptive: false }, options);
    const s = await until(() => store.get().sessions.find((s) => s.state === "live"), "session did not connect");
    const p = await until(() => s.sessionWindow?.ready && s.sessionWindow, "independent WebView2 did not load");
    const doc = p.doc, win = p.win;
    const report = (extra: Record<string, unknown> = {}) => invoke<any>("hybrid_report", { report: { sid: s.sid, label: p.label, ...extra } });
    const checkPopupEdges = async (popup: HTMLElement) => {
      await pause();
      const box = popup.getBoundingClientRect(), canvas = doc.querySelector(".canvas-host canvas")!.getBoundingClientRect();
      const middleX = (box.left+box.right)/2, middleY = (box.top+box.bottom)/2;
      const probes: [string, number, number][] = [
        ["left edge",box.left-3,middleY], ["right edge",box.right+3,middleY],
        ["bottom edge",middleX,box.bottom+3], ["rounded bottom left",box.left+1,box.bottom-2],
        ["rounded bottom right",box.right-2,box.bottom-2], ["rounded top left",box.left+1,box.top+1],
      ];
      let checked = 0;
      for (const [name,x,y] of probes) {
        if (x <= canvas.left+1 || x >= canvas.right-1 || y <= canvas.top+1 || y >= canvas.bottom-1) continue;
        await until(async () => (await report({x:Math.round(x*p.dpr),y:Math.round(y*p.dpr)})).nativeAtPoint === true,
          `popup cutout exposed a black gutter at ${name}`);
        checked++;
      }
      check(checked >= 3, "not enough popup edges overlapped the native image for validation");
      check(win.getComputedStyle(popup).boxShadow === "none", "native popup must not reserve a CSS shadow gutter");
      await report({stage:`native image retained immediately outside ${checked} popup edges/corners; no black rectangular padding`});
    };
    try {
      await until(async () => { const r = await report(); return r.attached === p.label && r.webviewParent && r.presented > 3 && r.rgbSum > 0; }, "native video is not embedded in the independent WebView2");
    } catch (error) {
      const host = doc.querySelector<HTMLElement>(".canvas-host"), image = host?.querySelector("canvas");
      throw new Error(`${String(error)}; details=${JSON.stringify({sid:s.sid,state:s.state,native:s.nativeWindow,frame:!!p.frame,
        body:doc.body.getBoundingClientRect().toJSON(),root:doc.querySelector(".session-view")?.getBoundingClientRect().toJSON(),
        host:host?.getBoundingClientRect().toJSON(),canvas:image?.getBoundingClientRect().toJSON(),
        ui:p.ui.innerHTML.slice(0,500),layout:await report(),layoutEvidence:layoutEvidence.slice(-5)})}`);
    }
    check(store.get().view === "new" && store.get().draft && !store.get().draft!.busy, "console connection form was replaced");
    check(document.querySelector(".device-workspace") && !document.querySelector(".session-view"), "console no longer shows the device workspace");
    check(doc.querySelector(".session-view.native-session .canvas-host canvas"), "original canvas layout missing in session WebView2");
    const toolbar = doc.querySelector<HTMLElement>(".toolbar");
    check(toolbar && win.getComputedStyle(toolbar).display !== "none", "original WebView2 toolbar missing");
    const openCenter = async () => {
      win.dispatchEvent(new (win as unknown as typeof globalThis).PointerEvent("pointermove", {clientY:0,clientX:100,buttons:0}));
      const trigger = toolbar.querySelector<HTMLButtonElement>(".control-center-trigger");
      check(trigger, "control center trigger missing");
      if (!doc.querySelector(".control-center-menu")) trigger.click();
      await until(() => doc.querySelector(".control-center-menu"), "control center did not open");
    };
    check(doc.querySelectorAll(".session-caption .win-buttons button").length === 3, "session caption must own all three native window controls");
    check(!doc.querySelector(".toolbar-recall") && !doc.querySelector(".toolbar-collapse-button"), "obsolete toolbar collapse controls remain");
    check(Math.abs(toolbar.getBoundingClientRect().top) < 1, "session information and controls are not in the top caption");
    check(rejectedInitialLayout, "initial HWND-layout retry path was not exercised");
    await report({ stage: "independent WebView2 owns native HWND; actual HEVC pixels presented; console and original toolbar retained" });

    if (!options.layoutOnly) {
      s.focus(); await pause();
      await invoke("hybrid_input", { sid: s.sid, phase: "capture" });
    }
    await openCenter();
    const quality = [...toolbar.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent?.trim() === t("session.quality"));
    check(quality, "original quality button missing"); quality.click();
    const popup = await until(() => doc.querySelector<HTMLElement>(".quality-panel"), "original QualityPanel missing");
    await pause();
    const menu = popup.getBoundingClientRect(), canvas = doc.querySelector(".canvas-host canvas")!.getBoundingClientRect();
    const x = Math.max(menu.left, canvas.left) + 20, y = Math.max(menu.top, canvas.top) + 35;
    check(x < Math.min(menu.right, canvas.right) && y < Math.min(menu.bottom, canvas.bottom), "quality panel does not overlap native video");
    await until(async () => !(await report({ x: Math.round(x * p.dpr), y: Math.round(y * p.dpr) })).nativeAtPoint, "native child covers the HTML quality controls");
    const panel = doc.querySelector<HTMLElement>(".control-center-submenus");
    check(panel, "persistent control center surface missing");
    await checkPopupEdges(panel);
    const panelBounds = JSON.stringify(panel.getBoundingClientRect().toJSON());
    const layoutCount = layoutEvidence.length;
    const pages = [t("control.sound"), t("control.window"), t("session.clipboard"),
      t("control.security"), t("control.peripherals"), t("control.tools"), t("session.quality")];
    for (let round = 0; round < 3; round++) for (const title of pages) {
      const button = [...toolbar.querySelectorAll<HTMLButtonElement>(".control-center-row")].find((b) => b.title === title);
      if (!button) continue;
      button.click();
      await until(() => button.getAttribute("aria-expanded") === "true", `${title} did not become active`);
      await new Promise<void>((resolve) => win.requestAnimationFrame(() => win.requestAnimationFrame(() => resolve())));
      check(doc.querySelector(".control-center-submenus") === panel, "switching pages replaced the opaque backing surface");
      check(JSON.stringify(panel.getBoundingClientRect().toJSON()) === panelBounds, "switching pages resized the native cutout");
    }
    await pause();
    check(layoutEvidence.length === layoutCount, "switching control center pages queued transient native cutouts");
    await report({ stage: "21 control center page switches reuse one opaque surface; zero native cutout updates or uncovered outgoing panels" });
    const activePopup = doc.querySelector<HTMLElement>(".quality-panel")!;
    const slider = activePopup.querySelector<HTMLInputElement>('input[type="range"]');
    check(slider, "HTML bitrate slider missing"); slider.focus(); await pause();
    if (!options.layoutOnly) {
      const value = slider.value, box = slider.getBoundingClientRect();
      await invoke("hybrid_input", { sid: s.sid, phase: "controls", point: [Math.round((box.left + box.width / 2) * p.dpr), Math.round((box.top + box.height / 2) * p.dpr)] });
      check(slider.value !== value, "local slider keyboard input failed");
    }
    activePopup.dispatchEvent(new (win as unknown as typeof globalThis).KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    await until(() => !doc.querySelector(".quality-panel"), "Escape in session window did not dismiss its HTML popup");
    if (!options.layoutOnly) await invoke("hybrid_input", { sid: s.sid, phase: "resume" });
    await report({ stage: options.layoutOnly ? "control-center quality submenu exposes original HTML controls and preserves native video around its edges" : "HTML quality popup cuts native HWND region; 22 system key edges forwarded; local slider input isolated; Escape routed to the session window" });

    // Open the sound popover without changing any audio settings. Its shape
    // reproduced the reported large black rectangle around a rounded menu.
    await openCenter();
    const sound = [...toolbar.querySelectorAll<HTMLButtonElement>("button")]
      .find((button) => button.title === t("session.sound") || button.title === t("session.soundMuted"));
    check(sound, "sound menu trigger missing"); sound.click();
    const soundPopup = await until(() => doc.querySelector<HTMLElement>(".audio-menu"), "sound popover did not open");
    await checkPopupEdges(soundPopup.closest<HTMLElement>(".control-center-submenus")!);
    toolbar.querySelector<HTMLButtonElement>(".control-center-trigger")?.click();
    if (!options.layoutOnly) { s.focus(); await pause(); }
    await report({ stage: "frameless session caption owns host/connection information, control center and window controls; no duplicate toolbar or collapse operation" });

    if (!options.layoutOnly) {
    s.setMouseMode("game");
    await until(async () => ((await report()).inputState & 384) === 384, "embedded game mode did not confine native input");
    s.setMouseMode("desktop");
    await until(async () => ((await report()).inputState & 384) === 0, "desktop mouse did not release confinement");
    s.setMouseMode("auto");
    await report({ resize: [1050, 720] }); await pause(500);
    check((await report()).rgbSum > 0, "resizing independent WebView2 lost native video");
    await openCenter();
    const full = [...toolbar.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.title === t("session.fullscreen"));
    check(full, "original fullscreen control missing"); full.click();
    await until(() => p.fullscreen, "session fullscreen did not activate"); await pause(700);
    check(!store.get().immersive && (await report()).rgbSum > 0, "session fullscreen changed the console or lost native pixels");
    await openCenter();
    [...toolbar.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.title === t("session.exitFullscreen"))?.click();
    await until(() => !p.fullscreen, "session fullscreen did not restore"); await pause(700);
    await report({ stage: "embedded mouse game/desktop modes, independent resize/fullscreen/restore; console stayed available" });
    }

    s.updateSettings({ ...s.settings, codec: "h264" });
    await until(() => s.encoder?.codec === "h264", "H.264 switch failed");
    await until(async () => (await report()).rgbSum > 0, "H.264 native video missing");
    await api.command({ cmd: "disconnect", sid: s.sid! });
    // A locally requested disconnect removes the presenter without a remote
    // Closed event. Reconnect through the same normal session method.
    await until(async () => !(await report()).attached, "disconnect retained native child");
    s.reconnect(); await until(() => s.state === "live" && s.sid, "session resume failed");
    await until(async () => { const r = await report(); return r.attached === p.label && r.webviewParent && r.rgbSum > 0; }, "resume did not reattach native video to the same WebView2");
    await report({ stage: "H.264 switch and credential resume retained the original independent hybrid WebView2" });
    p.close();
    await until(() => !store.get().sessions.includes(s), "closing session window retained its session");
    check(document.querySelector(".device-workspace") && store.get().draft && store.get().view === "new", "closing the independent window removed the console");
    await invoke("hybrid_report", { report: { done: true, stage: "closing session WebView2 disconnects only that session; console remains ready for another device" } });
  } catch (error) {
    await invoke("hybrid_report", { report: { error: String(error), stack: (error as Error).stack,
      draftError: store.get().draft?.error,
      sessions: store.get().sessions.map((s) => ({ state: s.state, reason: s.closedReason })) } });
  } finally {
    api.layoutNativeSession = originalLayout;
  }
}
