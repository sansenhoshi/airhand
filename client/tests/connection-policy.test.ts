import assert from "node:assert/strict";
import { test } from "node:test";
import { FORCE_RELAY_KEY, getForceRelay, setForceRelay, subscribeForceRelay } from "../src/lib/connection-policy.ts";

test("direct is the default; force relay persists, notifies live sessions and unsubscribes", () => {
  assert.equal(getForceRelay(), false);
  const descriptor = Object.getOwnPropertyDescriptor(globalThis, "localStorage");
  const saved = new Map<string, string>();
  Object.defineProperty(globalThis, "localStorage", { configurable: true, value: {
    setItem: (key: string, value: string) => saved.set(key, value),
  } });
  const values: boolean[] = [];
  const stop = subscribeForceRelay(() => values.push(getForceRelay()));
  try {
    setForceRelay(true);
    assert.equal(saved.get(FORCE_RELAY_KEY), "1");
    assert.deepEqual(values, [true]);
    setForceRelay(true);
    assert.deepEqual(values, [true], "unchanged preferences do not interrupt sessions");
    setForceRelay(false);
    assert.deepEqual(values, [true, false]);
    stop();
    setForceRelay(true);
    assert.deepEqual(values, [true, false]);
    Object.defineProperty(globalThis, "localStorage", { configurable: true, value: {
      setItem: () => { throw new Error("Storage disabled"); },
    } });
    assert.doesNotThrow(() => setForceRelay(false));
    assert.equal(getForceRelay(), false);
  } finally {
    stop();
    setForceRelay(false);
    if (descriptor) Object.defineProperty(globalThis, "localStorage", descriptor);
    else Reflect.deleteProperty(globalThis, "localStorage");
  }
});
