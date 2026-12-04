import { api, type NativeSurface, type NativeViewportLayout } from "./api";
import type { RemoteSession } from "./session";

import { nativeSurface } from "./native-geometry";
import type { OverlayBox } from "./native-geometry";

let requests = Promise.resolve();
function present(layout: NativeViewportLayout) {
  let applied = false;
  requests = requests.then(async () => {
    try { await api.layoutNativeSession?.(layout); applied = true; }
    catch (error) { console.warn("native viewport layout failed", {sid:layout.sid,label:layout.label,surfaces:layout.surfaces.length}, error); }
  });
  return requests.then(() => applied);
}

/** DOM owns the original layout and controls. Native child HWNDs own only video pixels and input. */
export function bindNativeViewport(root: HTMLElement, session: RemoteSession, interactive: boolean) {
  const doc = root.ownerDocument, win = doc.defaultView!;
  const label = win.location.hash.startsWith("#popout-") ? win.location.hash.slice(1) : null;
  let frame = 0, until = 0, previous = "", previousSid: number | null = null, disposed = false;
  let retry: number | undefined, failures = 0;
  const empty = (sid: number) => ({ sid, label, surfaces: [], settings: session.nativeSettings,
    relative: false, swapModifiers: false, interactive: false } satisfies NativeViewportLayout);
  const measure = () => {
    frame = 0;
    if (disposed) return;
    const sid = session.sid;
    if (previousSid !== null && previousSid !== sid) { void present(empty(previousSid)); previous = ""; }
    previousSid = sid;
    if (sid !== null) {
      const rect = root.getBoundingClientRect();
      const clip = { left: Math.max(0, rect.left + root.clientLeft), top: Math.max(0, rect.top + root.clientTop),
        right: Math.min(win.innerWidth, rect.left + root.clientLeft + root.clientWidth),
        bottom: Math.min(win.innerHeight, rect.top + root.clientTop + root.clientHeight) };
      const overlays: OverlayBox[] = [];
      for (const el of doc.querySelectorAll<HTMLElement>("[data-native-overlay],.app-popover,.popover,.notice,.files-bar,.lock-hint,.toast,.hot-edge,.modal-backdrop,.modal-mask,.modal-overlay,.drop-hint,[role=dialog]")) {
        // An opaque, clipped surface owns one stable HWND cutout. Its children
        // can change without queueing transient holes for outgoing menu pages.
        if (el.parentElement?.closest("[data-native-overlay-surface]")) continue;
        const style = win.getComputedStyle(el), box = el.getBoundingClientRect();
        if (style.display === "none" || style.visibility === "hidden" || Number(style.opacity) === 0 || box.width <= 0 || box.height <= 0) continue;
        // The native surface cannot composite WebView shadows. Cut only the
        // opaque DOM shape; expanded shadow bounds expose the empty black canvas.
        const radius = (value: string) => value.endsWith("%")
          ? Math.min(box.width, box.height) * (parseFloat(value) || 0) / 100 : parseFloat(value) || 0;
        overlays.push({ left: box.left, top: box.top, right: box.right, bottom: box.bottom,
          radii: [style.borderTopLeftRadius, style.borderTopRightRadius, style.borderBottomRightRadius, style.borderBottomLeftRadius].map(radius) as [number,number,number,number] });
      }
      const surfaces = session.state === "live" ? session.nativeCanvases(root)
        .map(({ stream, canvas, cursorScale }): NativeSurface | null => {
          const surface = nativeSurface(stream, canvas.getBoundingClientRect(), clip, overlays, win.devicePixelRatio || 1);
          return surface ? { ...surface, cursorScale } : null;
        })
        .filter((surface): surface is NativeSurface => surface !== null) : [];
      const layout: NativeViewportLayout = { sid, label, surfaces, settings: session.nativeSettings, localCursor: session.nativeLocalCursor,
        relative: session.nativeRelative, swapModifiers: session.hostPlatform === "mac" && session.swapCtrlCommand, interactive };
      const signature = JSON.stringify(layout);
      if (signature !== previous) {
        const first = previous === "";
        previous = signature;
        void present(layout).then((applied) => {
          if (!applied && !disposed) {
            // The DOM may measure before the native Hello handler registers its
            // HWND. A rejected first layout must not suppress identical retries.
            if (previous === signature) previous = "";
            win.clearTimeout(retry);
            if (++failures <= 6) retry = win.setTimeout(schedule, Math.min(1000, 80 * 2 ** failures));
            return;
          }
          failures = 0;
          if (first && interactive && !disposed && surfaces.length && (doc.activeElement === doc.body || root.contains(doc.activeElement))) session.focus();
        });
      }
    }
    if (win.performance.now() < until) frame = win.requestAnimationFrame(measure);
  };
  const schedule = () => {
    until = win.performance.now() + 220;
    if (!frame && !disposed) frame = win.requestAnimationFrame(measure);
  };
  const observerWindow = win as unknown as typeof globalThis;
  const resize = new observerWindow.ResizeObserver(schedule);
  resize.observe(root);
  const mutations = new observerWindow.MutationObserver(schedule);
  mutations.observe(doc.body, { subtree: true, childList: true, attributes: true, attributeFilter: ["class", "style", "hidden", "open"] });
  const unsubscribe = session.subscribe(schedule);
  win.addEventListener("resize", schedule);
  doc.addEventListener("scroll", schedule, true);
  const blur = (event: Event) => {
    // WebView2 may restore DOM focus to body when a sibling HWND receives focus.
    if (event.type === "focusin" && (event.target === doc.body || event.target === doc.documentElement)) return;
    if (!root.contains(event.target as Node)) session.blurNative();
  };
  doc.addEventListener("pointerdown", blur, true);
  doc.addEventListener("focusin", blur, true);
  schedule();
  return () => {
    disposed = true; if (frame) win.cancelAnimationFrame(frame);
    win.clearTimeout(retry);
    resize.disconnect(); mutations.disconnect(); unsubscribe();
    win.removeEventListener("resize", schedule); doc.removeEventListener("scroll", schedule, true);
    doc.removeEventListener("pointerdown", blur, true); doc.removeEventListener("focusin", blur, true);
    if (previousSid !== null) void present(empty(previousSid));
  };
}
