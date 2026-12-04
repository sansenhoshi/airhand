import { useSyncExternalStore } from "react";

export const THEME_KEY = "airhand.theme";
export const THEME_MODES = ["system", "light", "dark"] as const;
export type ThemeMode = typeof THEME_MODES[number];
export type Appearance = "light" | "dark";

export function parseThemeMode(value: unknown): ThemeMode {
  return THEME_MODES.find((mode) => mode === value) ?? "system";
}

export function resolveTheme(mode: ThemeMode, systemDark: boolean): Appearance {
  return mode === "system" ? systemDark ? "dark" : "light" : mode;
}

function loadThemeMode(): ThemeMode {
  try { return parseThemeMode(globalThis.localStorage?.getItem(THEME_KEY)); }
  catch { return "system"; }
}

let mode = loadThemeMode();
const system = typeof matchMedia === "function" ? matchMedia("(prefers-color-scheme: dark)") : null;
const documents = new Set<Document>();
const listeners = new Set<() => void>();
const appearance = () => resolveTheme(mode, system?.matches ?? false);

function applyTheme(doc: Document) {
  const theme = appearance();
  // Commit the palette atomically; otherwise field backgrounds can transition
  // more slowly than their text and briefly become unreadable during a switch.
  const previous = doc.documentElement.dataset.theme;
  const suppression = previous && previous !== theme && doc.head ? doc.createElement("style") : null;
  if (suppression) {
    suppression.textContent = "*,*::before,*::after{transition:none!important}";
    doc.head.appendChild(suppression);
  }
  doc.documentElement.dataset.theme = theme;
  doc.documentElement.classList.toggle("dark", theme === "dark");
  doc.documentElement.classList.toggle("light", theme === "light");
  doc.documentElement.style.colorScheme = theme;
  if (suppression) {
    doc.defaultView?.getComputedStyle(doc.documentElement).getPropertyValue("color");
    suppression.remove();
  }
}

function update() {
  for (const doc of documents) applyTheme(doc);
  for (const notify of listeners) notify();
}

/** Pop-out displays share the main window's appearance and receive live updates. */
export function registerThemeDocument(doc: Document): () => void {
  documents.add(doc);
  applyTheme(doc);
  return () => { documents.delete(doc); };
}

export function setThemeMode(next: ThemeMode) {
  mode = parseThemeMode(next);
  try { globalThis.localStorage?.setItem(THEME_KEY, mode); }
  catch { /* Storage may be disabled; still apply the choice for this session. */ }
  update();
}

export function useThemeMode(): ThemeMode {
  return useSyncExternalStore((notify) => {
    listeners.add(notify);
    return () => { listeners.delete(notify); };
  }, () => mode, () => "system");
}

if (typeof document !== "undefined") registerThemeDocument(document);
system?.addEventListener("change", () => { if (mode === "system") update(); });
if (typeof window !== "undefined") window.addEventListener("storage", (event) => {
  if (event.key === THEME_KEY || event.key === null) {
    mode = loadThemeMode();
    update();
  }
});
