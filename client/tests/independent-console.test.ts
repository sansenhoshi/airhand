import assert from "node:assert/strict";
import fs from "node:fs";
import vm from "node:vm";
import { stripTypeScriptTypes } from "node:module";
import { test } from "node:test";
import { normalizeCustomQuality } from "../src/lib/custom-quality.ts";

function harness(independent = true) {
  const calls: unknown[][] = [];
  let nextId = 0;
  class Session {
    readonly kind = "desktop";
    id = `s${++nextId}`; independentWindow = independent; sid = null;
    state = "live"; hostName = "device"; hostOs = "Windows";
    sessionWindow: { closed: boolean } | null = null;
    onConnected = null; onSettingsChange = null; onInputSettingsChange = null;
    readonly code: string; readonly settings: unknown;
    constructor(code: string, settings: unknown) { this.code = code; this.settings = settings; }
    open() { calls.push(["connect", this.code]); return Promise.resolve(); }
    openSessionWindow() { if (independent) this.sessionWindow = { closed: false }; return true; }
    focus() { calls.push(["focus", this.code]); }
    reconnect() { calls.push(["reconnect", this.code]); }
    dispose() { calls.push(["dispose", this.code]); this.state = "closed"; }
    setVisible(value: boolean) { calls.push(["visible", this.code, value]); }
    setForeground(value: boolean) { calls.push(["foreground", this.code, value]); }
  }
  const sandbox: any = { console, setTimeout, clearTimeout, normalizeCustomQuality,
    ENHANCE_LEVELS: ["off"], SCROLL_STYLES: ["auto"], DEFAULT_PRESET: "balanced", PRESETS: [{ id: "balanced" }],
    api: { independentSessions: independent }, RemoteSession: Session, OS: "win", toProblem: (error: unknown) => error,
  };
  const source = (name: string) => stripTypeScriptTypes(fs.readFileSync(new URL(`../src/lib/${name}.ts`, import.meta.url), "utf8")
    .replace(/^import[\s\S]*?from "[^"]+";\r?\n/gm, "")
    .replace(/^export\s*\{[^}]+\}\s*from[^\n]+\n/gm, ""))
    .replace(/\bexport\s+/g, "");
  vm.runInNewContext(source("store") + "\nglobalThis.store = store; globalThis.emptyDraft = emptyDraft;", sandbox);
  vm.runInNewContext(`(function(){${source("actions")}\nglobalThis.openSession = openSession;})()`, sandbox);
  return { store: sandbox.store, open: sandbox.openSession, calls };
}

test("opening several independent sessions retains the console and a ready connection form", async () => {
  const h = harness();
  await h.open("123456", {});
  await h.open("234567", {});
  assert.equal(h.store.get().sessions.length, 2);
  assert.equal(h.store.get().view, "new");
  assert.equal(h.store.get().draft.busy, false);
  assert.equal(h.store.get().draft.digits.join(""), "");
  assert.equal(h.calls.some(([kind]) => kind === "foreground"), false, "console navigation must not mute independent windows");
  assert.equal(h.calls.some(([kind, , value]) => kind === "visible" && value === false), false);
});

test("opening an active device focuses its existing window and keeps the next connection draft", async () => {
  const h = harness();
  await h.open("123456", {});
  h.store.patchDraft({ digits: "234567".split("") });
  await h.open("123456", {});
  assert.equal(h.store.get().sessions.length, 1);
  assert.equal(h.store.get().draft.digits.join(""), "234567");
  assert.equal(h.store.get().view, "new");
  assert.equal(h.calls.filter(([kind]) => kind === "connect").length, 1);
  assert.deepEqual(h.calls.filter(([kind]) => kind === "focus"), [["focus", "123456"]]);
});

test("disconnecting one window leaves the console and other device sessions available", async () => {
  const h = harness();
  await h.open("123456", {}); await h.open("234567", {});
  h.store.remove(h.store.get().sessions[0].id);
  assert.equal(h.store.get().sessions.length, 1);
  assert.equal(h.store.get().sessions[0].code, "234567");
  assert.equal(h.store.get().sessions[0].state, "live");
  assert.equal(h.store.get().view, "new"); assert.ok(h.store.get().draft);
});

test("embedded sessions on other platforms still activate their original session view", async () => {
  const h = harness(false);
  await h.open("123456", {});
  assert.equal(h.store.get().view, h.store.get().sessions[0].id);
  assert.equal(h.store.get().draft, null);
});

test("terminal tabs remain accessible alongside independent desktop windows", async () => {
  const h = harness();
  await h.open("123456", {});
  const terminal = {
    kind: "terminal", id: "terminal-1", code: "123456", hostName: "device", state: "live",
    setVisible() {}, setForeground() {}, dispose() {},
  };
  h.store.add(terminal);
  assert.equal(h.store.get().view, terminal.id);
  assert.equal(h.store.get().draft, null);
  assert.equal(h.store.get().sessions.length, 2);
  h.store.newTab();
  assert.equal(h.store.get().view, "new");
  assert.equal(h.store.get().sessions.length, 2);
});
