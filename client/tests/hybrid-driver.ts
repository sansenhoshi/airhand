// Only imported by the opt-in desktop integration test; never by the shipped application.
import { invoke } from "@tauri-apps/api/core";
import { openSession, toggleFullscreen } from "../src/lib/actions";
import { store } from "../src/lib/store";
import { api } from "../src/lib/api";
import { t } from "../src/lib/i18n";
import { Popout } from "../src/lib/popout";

const pause = (ms = 350) => new Promise(resolve => setTimeout(resolve, ms));
function check(value: unknown, message: string): asserts value { if (!value) throw new Error(message); }
async function until<T>(f: () => T | Promise<T>, message: string): Promise<NonNullable<T>> {
  const end = performance.now() + 20000;
  while (performance.now() < end) { const value = await f(); if (value) return value as NonNullable<T>; await pause(50); }
  throw new Error(message);
}

export async function run(options: { code: string; pairing: string | null }) {
  try {
    // This legacy regression still covers the embedded main-console layout.
    Object.assign(api, { independentSessions: false });
    store.newTab();
    await until(() => store.get().server.state === "connected", "console relay connection timed out");
    [...document.querySelectorAll<HTMLButtonElement>(".device-sidebar > button")].find((b) => b.textContent?.includes(t("common.thisComputer")))?.click();
    const cards = await until(() => document.querySelector<HTMLElement>(".device-code-cards"), "local code cards missing");
    await until(() => [...cards.querySelectorAll(".chip-btn")].every(b => !(b as HTMLButtonElement).disabled), "local codes not ready");
    const panels = [...cards.children] as HTMLElement[], outputs = [...cards.querySelectorAll("output")];
    const panelRects = panels.map(p => p.getBoundingClientRect()), outputRects = outputs.map(p => p.getBoundingClientRect());
    check(Math.abs(panelRects[0].width - panelRects[1].width) < 1 && Math.abs(panelRects[0].height - panelRects[1].height) < 1, "local code cards have unequal size");
    check(getComputedStyle(outputs[0]).fontSize === getComputedStyle(outputs[1]).fontSize && Math.abs(outputRects[0].top-outputRects[1].top)<1, "code typography/baselines differ");
    check(outputs[1].textContent?.includes("•"), "pairing code unexpectedly exposed");
    // Exercise real React buttons with a command spy; leave the user's clipboard intact.
    const copyAction = api.localHostAction, actions: string[] = [];
    try {
      api.localHostAction = async action => { actions.push(action); };
      for (const [i, action] of ["copyCode", "copyPairing"].entries()) {
        cards.querySelectorAll<HTMLButtonElement>(".chip-btn")[i].click();
        await until(() => cards.querySelectorAll(".chip-btn")[i].textContent?.includes(t("menu.copied")), "copy feedback missing");
        check(actions[i] === action, "code copied using the wrong command");
      }
      check(outputs[1].textContent?.includes("•"), "copy exposed hidden pairing code");
    } finally { api.localHostAction = copyAction; }
    await invoke("hybrid_report", { report: { stage: "actual React local cards equal width/height, matching type/baselines; both copy commands and hidden-pairing feedback verified with spy" } });
    document.querySelector<HTMLButtonElement>(".device-connect-link")?.click();
    await openSession(options.code, { codec: "h265", fps: 60, bitrateKbps: 18000, maxShort: 1440, adaptive: false }, options);
    const s = await until(() => store.get().sessions.find(s => s.state === "live"), "normal connection did not create a session");
    const report = (extra = {}) => invoke<any>("hybrid_report", { report: { sid: s.sid, ...extra } });
    await until(async () => { const p = await report(); return p.attached === "main" && p.presented > 3 && p.rgbSum > 0 && p; }, "native image not attached to WebView2");
    check(s.nativeWindow, "native session routing is disabled");
    const toolbar = document.querySelector<HTMLElement>(".toolbar")!;
    check(toolbar && getComputedStyle(toolbar).display !== "none", "original toolbar was hidden");
    check(document.querySelector(".canvas-host canvas"), "original canvas layout was removed");
    await report({ stage: "normal authenticated connect, original toolbar, actual native swapchain" });
    await invoke("hybrid_input", { sid: s.sid, phase: "capture" });
    const button = [...toolbar.querySelectorAll<HTMLButtonElement>("button")].find(b => b.textContent?.trim() === t("session.quality"));
    check(button, "original quality button is missing"); button.click();
    const popup = await until(() => document.querySelector<HTMLElement>(".quality-panel"), "original QualityPanel did not open");
    await pause();
    const p = popup.getBoundingClientRect(), c = document.querySelector(".canvas-host canvas")!.getBoundingClientRect();
    const x = Math.max(p.left, c.left) + 20, y = Math.max(p.top, c.top) + 35;
    check(x < Math.min(p.right, c.right) && y < Math.min(p.bottom, c.bottom), "quality panel does not overlap test video");
    const hole = await report({ x: Math.round(x * devicePixelRatio), y: Math.round(y * devicePixelRatio) });
    check(hole.nativeAtPoint === false, "native HWND covers the original quality popover");
    check(popup.querySelectorAll("input,select,button").length >= 4, "original quality settings are missing");
    const slider = popup.querySelector<HTMLInputElement>('input[type="range"]');
    check(slider, "original bitrate slider missing"); slider.focus(); await pause();
    const before = slider.value;
    const sliderBox=slider.getBoundingClientRect();
    await invoke("hybrid_input", { sid: s.sid, phase: "controls", point:[Math.round((sliderBox.left+sliderBox.width/2)*devicePixelRatio),Math.round((sliderBox.top+sliderBox.height/2)*devicePixelRatio)] });
    check(slider.value !== before, "local arrow key did not operate the original bitrate slider");
    await report({ stage: "original quality panel exposed through native region" });
    await pause(2500);
    button.click(); await pause();
    await invoke("hybrid_input", { sid: s.sid, phase: "resume" });
    await report({ stage: "22 system-key edges captured; HTML slider keys isolated; held Ctrl released; video input resumed" });
    await invoke("hybrid_input", { sid: s.sid, phase: "hover" });
    await until(() => Reflect.get(s, "nativeCaptured") === true, "hover reentry did not update original controls' input state");
    await report({ stage: "actual hover without clicking forwards keys; pointer leave releases held Ctrl" });
    try {
      s.setMouseMode("game");
      await until(async()=>((await report()).inputState&384)===384,"native relative mode did not confine input");
      check(!s.gamePaused, "original controls still show game input paused");
      s.setMouseMode("desktop");
      await until(async()=>((await report()).inputState&384)===0,"desktop mouse mode did not release native confinement");
    } finally { s.setMouseMode("auto"); }
    await report({stage:"native game and desktop mouse modes acquire and release confinement"});
    await report({ resize: [1100, 720] }); await pause(600);
    check((await report()).rgbSum > 0, "native window resize lost video");
    await report({ resize: [1360, 860] }); await pause(600);
    const original=await report();
    const detached=Popout.open("Airhand native child regression");
    check(detached, "normal WebView popout creation failed");
    await until(()=>detached.ready, "popout WebView did not become ready");
    const layout={sid:s.sid!,label:detached.label,settings:s.settings,relative:false,swapModifiers:false,interactive:true,
      surfaces:[{stream:0,x:0,y:0,width:600,height:338,crop:[0,0,1,1] as [number,number,number,number],holes:[]}]};
    await api.layoutNativeSession!(layout); await pause();
    check((await report()).attached===detached.label && (await report()).rgbSum>0, "same native child did not render in popout");
    detached.close(); await until(async()=>!(await report()).attached, "closing popout did not detach native child");
    await api.layoutNativeSession!({...layout,label:null,surfaces:[{...layout.surfaces[0],x:original.x,y:original.y,width:original.width,height:original.height}]});
    s.focus(); await pause();
    check((await report()).attached==="main" && (await report()).rgbSum>0, "native child did not reattach after popout close");
    await report({stage:"window resize; same authenticated native child reparented, detached on popout close, restored"});
    s.setScaleMode("native", 2); await pause(600);
    const cropped = await report();
    check(cropped.width <= innerWidth * devicePixelRatio && cropped.height <= innerHeight * devicePixelRatio, "zoom allocated an oversized native viewport");
    const host = document.querySelector<HTMLElement>(".canvas-host")!;
    host.scrollLeft = 300; host.scrollTop = 180; await pause();
    check((await report()).rgbSum > 0, "scrolling lost the native image");
    s.setScaleMode("fit"); await pause();
    await toggleFullscreen(); await pause(700);
    check(store.get().immersive, "original fullscreen flow failed");
    check((await report()).rgbSum > 0, "fullscreen lost native image");
    await toggleFullscreen(); await pause(700);
    check((await report()).rgbSum > 0, "restoring window lost native image");
    await report({ stage: "zoom crop, scroll, fullscreen and restore retained actual native image" });
    store.setView("grid"); await pause();
    check((await report()).rgbSum > 0, "grid thumbnail lost native image");
    store.setView(s.id); await pause();
    s.updateSettings({ ...s.settings, codec: "h264" });
    await until(() => s.encoder?.codec === "h264", "H.264 switch did not reach host");
    await until(async () => (await report()).rgbSum > 0, "H.264 fallback lost native video");
    await report({ stage: "grid and H.264 switch passed" });
    await api.command({ cmd: "disconnect", sid: s.sid! });
    await until(async () => !(await report()).attached, "disconnect retained native child");
    s.reconnect(); await until(() => s.state === "live" && s.sid, "resume failed");
    await until(async () => { const p = await report(); return p.attached === "main" && p.rgbSum > 0; }, "resume did not reattach native image");
    [...document.querySelectorAll<HTMLButtonElement>(".toolbar button")].find(b => b.textContent?.trim() === t("session.quality"))?.click(); await pause();
    await report({ done: true, stage: "resume used normal connection flow and original components" });
  } catch (error) {
    await invoke("hybrid_report", { report: { error: String(error), stack: (error as Error).stack } });
  }
}
