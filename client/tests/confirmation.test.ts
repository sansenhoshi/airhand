import assert from "node:assert/strict";
import { test } from "node:test";
import { confirmAction, confirmations } from "../src/lib/confirmation.ts";

test("confirmation requests are queued and cancellation never executes an action", async () => {
  let notifications = 0;
  const unsubscribe = confirmations.subscribe(() => notifications++);
  const first = confirmAction({ title: "First", description: "First action", confirmLabel: "Confirm" });
  const second = confirmAction({ title: "Second", description: "Second action", confirmLabel: "Confirm" });
  assert.equal(confirmations.get()?.title, "First");
  confirmations.answer(false);
  assert.equal(await first, false);
  assert.equal(confirmations.get()?.title, "Second");
  confirmations.answer(true);
  assert.equal(await second, true);
  assert.equal(confirmations.get(), null);
  assert.equal(notifications, 4);
  unsubscribe();
  confirmations.answer(false);
  assert.equal(notifications, 4);
});
