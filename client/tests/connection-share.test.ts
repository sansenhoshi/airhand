import assert from "node:assert/strict";
import { test } from "node:test";
import { connectionShare, MAX_SHARE_BYTES, parseConnectionShare, shareText } from "../src/lib/connection-share.ts";

test("shared text preserves both codes including leading zeroes", () => {
  const share = connectionShare("123456", "001234");
  const link = parseConnectionShare(shareText(share));
  assert.equal(link.code, "123456"); assert.equal(link.pairing, "001234");
  assert.equal(parseConnectionShare("123 456 001 234").pairing, "001234");
  assert.equal(parseConnectionShare("123-456").pairing, null);
});

test("a code-only import has no pairing or saved trust", () => {
  assert.deepEqual(parseConnectionShare("123456"), { code: "123456", pairing: null });
  assert.equal(shareText(connectionShare("123456", null)), "airhand://connect?code=123456");
});

test("malformed, ambiguous, oversized and unsupported invitations are rejected", () => {
  for (const input of ["", "012345", "12345", "1234567", "123456abcdef654321", "{" ,
    "airhand://connect?code=123456&code=654321", "airhand://connect?code=123456&pairing=1",
    "airhand://other?code=123456", "airhand://connect?code=123456&server=evil",
    "airhand://connect?code=123456#ignored", "x".repeat(MAX_SHARE_BYTES + 1),
    JSON.stringify({ code: "123456", pairing: "654321" })]) {
    assert.throws(() => parseConnectionShare(input), input.slice(0, 100));
  }
});
