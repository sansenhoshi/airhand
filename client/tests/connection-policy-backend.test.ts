import assert from "node:assert/strict";
import { test } from "node:test";
import fs from "node:fs";
import vm from "node:vm";
import { stripTypeScriptTypes } from "node:module";

/** A fresh WebView has no storage; the native config must win before any dial. */
function harness() {
  const source = fs.readFileSync(new URL("../src/lib/backend/tauri.ts", import.meta.url), "utf8")
    .replace(/^import[^\n]*\r?\n/gm, "");
  const js = stripTypeScriptTypes(source).replace(/\bexport\s+/g, "") + "\nglobalThis.createBackend = tauriBackend;";
  let load!: (on: boolean) => void;
  let failLoad!: (error: Error) => void;
  const loaded = new Promise<boolean>((resolve, reject) => { load = resolve; failLoad = reject; });
  let forceRelay = false;
  let failSave = false;
  const connections: any[][] = [];
  const invokes: any[] = [];
  const sandbox: any = {
    navigator: { platform: "Win32", userAgent: "" },
    getCurrentWindow: () => ({}),
    getForceRelay: () => forceRelay,
    setForceRelay: (on: boolean) => { forceRelay = on; },
    ConsoleLink: class {
      async connect(...args: any[]) { connections.push(args); return { sid: 7 }; }
    },
    invoke: async (command: string, args: any) => {
      invokes.push([command, args]);
      if (command === "connection_force_relay") return loaded;
      if (command === "set_connection_force_relay" && failSave) throw new Error("service unavailable");
    },
  };
  vm.runInNewContext(js, sandbox);
  return { backend: sandbox.createBackend(), load, failLoad, connections, invokes,
    failSave: (on: boolean) => { failSave = on; }, current: () => forceRelay };
}

test("saved force-relay config is restored before connecting from a fresh WebView", async () => {
  const h = harness();
  const connecting = h.backend.connect("123456", { forceRelay: false }, {}, () => {}, true);
  await Promise.resolve();
  assert.equal(h.connections.length, 0);
  h.load(true);
  await connecting;
  assert.equal(h.connections.length, 1);
  assert.equal(h.connections[0][1].forceRelay, true);
  assert.equal(await h.backend.connectionPolicy.get(), true);
});

test("native save failures preserve the active policy; successful saves apply live", async () => {
  const h = harness();
  h.load(true);
  await h.backend.connectionPolicy.get();
  h.failSave(true);
  await assert.rejects(h.backend.connectionPolicy.set(false), /service unavailable/);
  assert.equal(h.current(), true);
  h.failSave(false);
  await h.backend.connectionPolicy.set(false);
  assert.equal(h.current(), false);
  assert.ok(h.invokes.some(([command, args]) => command === "set_connection_force_relay" && args.on === false));
});

test("a failed policy load cannot silently start a direct connection", async () => {
  const h = harness();
  h.failLoad(new Error("config unavailable"));
  await assert.rejects(h.backend.connect("123456", {}, {}, () => {}, true), /config unavailable/);
  assert.equal(h.connections.length, 0);
});
