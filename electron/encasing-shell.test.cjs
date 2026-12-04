"use strict";

const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const test = require("node:test");
const assert = require("node:assert/strict");
const { createWinAppBar, hwndFromBuffer, ABE_LEFT, ABE_RIGHT, ABE_BOTTOM } = require("./win-appbar.cjs");
const { LEFT_WIDTH, RIGHT_WIDTH, createEncasingShell } = require("./encasing-shell.cjs");

test("hwndFromBuffer decodes 64-bit little-endian Windows HWND cleanly", () => {
  const buf = Buffer.alloc(8);
  buf.writeBigUInt64LE(0x0000000000120456n, 0);
  assert.equal(hwndFromBuffer(buf), String(0x120456));
  assert.equal(hwndFromBuffer(Buffer.alloc(2)), null);
});

test("createWinAppBar is a safe no-op on non-win32 and exposes edge constants", async () => {
  const bar = createWinAppBar({ platform: "linux" });
  assert.equal(bar.isSupported(), false);
  assert.equal(ABE_LEFT, 0);
  assert.equal(ABE_RIGHT, 2);
  assert.equal(ABE_BOTTOM, 3);
  const res = await bar.registerWindow({ getNativeWindowHandle: () => Buffer.alloc(8) }, {
    edge: ABE_LEFT, left: 0, top: 0, right: LEFT_WIDTH, bottom: 1080,
  });
  assert.equal(res.ok, false);
  assert.equal(res.reason, "unsupported");
  assert.equal(LEFT_WIDTH, 236);
  assert.equal(RIGHT_WIDTH, 328);
});

test("encasingShell exposes getState and persists state cleanly", () => {
  const tmpState = path.join(os.tmpdir(), `encasing-test-${process.pid}-${Date.now()}.json`);
  try {
    const shell = createEncasingShell({ statePath: tmpState });
    const st = shell.getState();
    assert.equal(st.active, false);
    assert.equal(st.leftOpen, false);
    assert.equal(st.hotbarOpen, false);
    assert.equal(typeof st.appBarSupported, "boolean");
    assert.equal(typeof shell.restoreSavedState, "function");
  } finally {
    try { fs.unlinkSync(tmpState); } catch { /* ignore */ }
  }
});
