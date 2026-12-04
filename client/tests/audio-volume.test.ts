import assert from "node:assert/strict";
import { test } from "node:test";
import fs from "node:fs";
import vm from "node:vm";
import { stripTypeScriptTypes } from "node:module";

function harness() {
  const gains: any[] = [], nodes: any[] = [];
  const source = fs.readFileSync(new URL("../src/lib/audio.ts", import.meta.url), "utf8")
    .replace(/^import[^\n]+\r?\n/gm, "");
  const sandbox: any = { console, CHANNELS: 2, OPUS: {}, SAMPLE_RATE: 48000, workletUrl: "test-worklet",
    window: { addEventListener() {} }, AudioDecoder: { isConfigSupported: async () => ({ supported: true }) },
    AudioContext: class {
      currentTime = 17; destination = { name: "speakers" }; state = "running";
      audioWorklet = { addModule: async () => {} };
      createGain() {
        const gain = { targets: [] as unknown[], gain: { value: 1, setTargetAtTime(value: number, time: number, ramp: number) { gain.targets.push([value,time,ramp]); } },
          connected: null as unknown, disconnected: false, connect(target: unknown) { this.connected = target; }, disconnect() { this.disconnected = true; } };
        gains.push(gain); return gain;
      }
    },
    AudioWorkletNode: class { port = { postMessage() {} }; connected: unknown; constructor() { nodes.push(this); } connect(value: unknown) { this.connected = value; } disconnect() {} },
    MessageChannel: class { port1 = {}; port2 = {}; },
  };
  vm.runInNewContext(stripTypeScriptTypes(source).replace(/\bexport\s+/g, "") + "\nglobalThis.AudioOutput=AudioOutput", sandbox);
  return { create: () => new sandbox.AudioOutput(() => {}), gains, nodes };
}
const flush = () => new Promise<void>((resolve) => setImmediate(resolve));

test("remote audio volume is applied after decoding, stays independent and survives mute cycles", async () => {
  const h = harness(), first = h.create(), second = h.create();
  first.setVolume(0.35); first.enable(); second.enable(); await flush();
  assert.equal(h.gains[0].gain.value, 0.35); assert.equal(h.gains[1].gain.value, 1);
  assert.equal(h.nodes[0].connected, h.gains[0]);
  assert.equal(h.gains[0].connected.name, "speakers");
  first.setVolume(0.5);
  assert.deepEqual(h.gains[0].targets.at(-1), [0.5,17,0.015]);
  assert.equal(h.gains[1].targets.length, 0);
  first.disable(); assert.equal(h.gains[0].disconnected, true);
  first.enable(); await flush(); assert.equal(h.gains[2].gain.value, 0.5);
  first.disable(); second.disable();
});

test("volume clamps to zero and full scale without changing the audio transport", async () => {
  const h = harness(), output = h.create(); output.enable(); await flush();
  for (const [input,expected] of [[-1,0],[2,1],[NaN,1],[0,0]] as const) {
    output.setVolume(input); assert.equal(h.gains[0].targets.at(-1)[0], expected);
  }
  assert.equal(h.nodes.length, 1, "changing gain must not recreate or reconnect the decoder");
  output.disable();
});
