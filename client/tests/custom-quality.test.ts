import assert from "node:assert/strict";
import { test } from "node:test";
import { DEFAULT_CUSTOM_QUALITY, normalizeCustomQuality } from "../src/lib/custom-quality.ts";
import fs from "node:fs";
import vm from "node:vm";
import { stripTypeScriptTypes } from "node:module";

test("custom quality preserves valid values and clamps to protocol limits", () => {
  const valid = { fps: 90, bitrateKbps: 18500, maxShort: 2160, adaptive: false };
  assert.deepEqual(normalizeCustomQuality(valid), valid);
  assert.deepEqual(normalizeCustomQuality({ fps: 200, bitrateKbps: 999999, maxShort: 999999, adaptive: false }),
    { fps: 120, bitrateKbps: 100000, maxShort: 65535, adaptive: false });
  assert.deepEqual(normalizeCustomQuality({ fps: 0, bitrateKbps: -5, maxShort: -3 }),
    { fps: 1, bitrateKbps: 100, maxShort: 0, adaptive: true });
});

test("corrupt persisted quality falls back to usable defaults", () => {
  for (const value of [null, undefined, [], "bad", { fps: NaN, bitrateKbps: Infinity, maxShort: "2160", adaptive: "no" }]) {
    assert.deepEqual(normalizeCustomQuality(value), DEFAULT_CUSTOM_QUALITY);
  }
});

test("custom connection settings deliver the saved values and selected codec", () => {
  const source = fs.readFileSync(new URL("../src/lib/presets.ts", import.meta.url), "utf8")
    .replace(/^import[^\n]+\r?\n/gm, "");
  const sandbox: any = { normalizeCustomQuality, t: (key: string) => key };
  vm.runInNewContext(stripTypeScriptTypes(source).replace(/\bexport\s+/g, "") + "\nglobalThis.settings = presetSettings;", sandbox);
  const custom = { fps: 90, bitrateKbps: 18500, maxShort: 2160, adaptive: false };
  const plain = (value: unknown) => JSON.parse(JSON.stringify(value));
  assert.deepEqual(plain(sandbox.settings("custom", "av1", custom)), { ...custom, codec: "av1" });
  assert.deepEqual(plain(sandbox.settings("balanced", "h264", custom)), { fps: 30, bitrateKbps: 4000, maxShort: 1080, adaptive: true, codec: "h264" });
});
