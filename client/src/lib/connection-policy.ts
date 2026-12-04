/** 本控制中心发起的连接共用的网络偏好，默认直连优先。 */
export const FORCE_RELAY_KEY = "airhand.forceRelay";

function loadForceRelay(): boolean {
  try { return globalThis.localStorage?.getItem(FORCE_RELAY_KEY) === "1"; }
  catch { return false; }
}

let forceRelay = loadForceRelay();
const listeners = new Set<() => void>();

export function getForceRelay(): boolean { return forceRelay; }

export function subscribeForceRelay(notify: () => void): () => void {
  listeners.add(notify);
  return () => { listeners.delete(notify); };
}

function update(next: boolean) {
  if (next === forceRelay) return;
  forceRelay = next;
  for (const notify of listeners) notify();
}

export function setForceRelay(on: boolean) {
  try { globalThis.localStorage?.setItem(FORCE_RELAY_KEY, on ? "1" : "0"); }
  catch { /* 无法持久化时仍然作用于本次打开的控制中心。 */ }
  update(on);
}

if (typeof window !== "undefined") window.addEventListener("storage", (event) => {
  if (event.key === FORCE_RELAY_KEY || event.key === null) update(loadForceRelay());
});
