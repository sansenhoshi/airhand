import assert from "node:assert/strict";
import { test } from "node:test";
import { parseThemeMode, registerThemeDocument, resolveTheme, setThemeMode, THEME_KEY } from "../src/lib/theme.ts";

test("theme preference validates persisted values and defaults to the system", () => {
  for (const value of [null, undefined, "", "automatic", {}, 1]) assert.equal(parseThemeMode(value), "system");
  for (const value of ["light", "dark", "system"] as const) assert.equal(parseThemeMode(value), value);
});

test("explicit light and dark preferences override the system", () => {
  for (const dark of [false, true]) {
    assert.equal(resolveTheme("light", dark), "light");
    assert.equal(resolveTheme("dark", dark), "dark");
    assert.equal(resolveTheme("system", dark), dark ? "dark" : "light");
  }
});

test("theme persists and updates all registered documents; closing a popout unsubscribes", () => {
  const descriptor = Object.getOwnPropertyDescriptor(globalThis, "localStorage");
  const saved = new Map<string, string>();
  Object.defineProperty(globalThis, "localStorage", { configurable: true, value: { setItem: (key: string, value: string) => saved.set(key, value) } });
  const fakeDocument = () => ({ documentElement: { dataset: {} as Record<string, string>, style: { colorScheme: "" }, classList: { toggle: () => {} } } });
  const main = fakeDocument(), popout = fakeDocument();
  const removeMain = registerThemeDocument(main as unknown as Document);
  const removePopout = registerThemeDocument(popout as unknown as Document);
  try {
    setThemeMode("dark");
    assert.equal(saved.get(THEME_KEY), "dark");
    assert.equal(main.documentElement.dataset.theme, "dark");
    assert.equal(popout.documentElement.style.colorScheme, "dark");
    removePopout();
    setThemeMode("light");
    assert.equal(main.documentElement.dataset.theme, "light");
    assert.equal(popout.documentElement.dataset.theme, "dark");
    Object.defineProperty(globalThis, "localStorage", { configurable: true, value: { setItem: () => { throw new Error("Storage disabled"); } } });
    assert.doesNotThrow(() => setThemeMode("dark"));
    assert.equal(main.documentElement.dataset.theme, "dark");
  } finally {
    removeMain(); removePopout(); setThemeMode("system");
    if (descriptor) Object.defineProperty(globalThis, "localStorage", descriptor);
    else Reflect.deleteProperty(globalThis, "localStorage");
  }
});
