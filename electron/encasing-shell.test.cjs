"use strict";

const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const test = require("node:test");
const assert = require("node:assert/strict");
const { createWinAppBar, hwndFromBuffer, ABE_LEFT, ABE_RIGHT, ABE_BOTTOM } = require("./win-appbar.cjs");
const { LEFT_WIDTH, RIGHT_WIDTH, SPIRIT_URLS, STRATAGEM_WIN_COMMANDS, loadStratagems, shapeGenesisExpeditions, createEncasingShell } = require("./encasing-shell.cjs");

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
  assert.equal(RIGHT_WIDTH, 416);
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

test("spirit.atlas routes directly to Atlas PM board (not generic chat)", () => {
  assert.equal(SPIRIT_URLS["spirit.atlas"], "https://app.aitherium.com/solo?app=atlas-pm");
});

test("shapeGenesisExpeditions prioritizes owner expeditions over discord alert captures and adds deep links", () => {
  const shaped = shapeGenesisExpeditions([
    {
      id: "183722aa-e283-41b2-bc10-83af0d5b1e4c",
      title: "atlas:task_938d Investigate alert",
      owner: "discord:capture",
      status: "active",
      pending_gates: 0,
      updated_at: "2026-12-05T00:20:00Z",
    },
    {
      id: "6c4f824d-38cd-43ef-b7f1-3712d828556f",
      title: "Codegeist 2026 — AitherContext",
      owner: "david",
      status: "active",
      pending_gates: 1,
      updated_at: "2026-12-05T00:15:00Z",
    },
  ]);
  assert.equal(shaped.length, 2);
  assert.equal(shaped[0].fullId, "6c4f824d-38cd-43ef-b7f1-3712d828556f");
  assert.equal(shaped[0].status, "active · 1 gate");
  assert.equal(shaped[0].url, "https://app.aitherium.com/expeditions/6c4f824d-38cd-43ef-b7f1-3712d828556f");
  assert.equal(shaped[1].owner, "discord:capture");
});

test("toggleRadial shows synchronously before slow telemetry resolves and handles rapid show->hide->show + blur guard", async () => {
  const { EventEmitter } = require("node:events");
  const created = [];
  class FakeBrowserWindow extends EventEmitter {
    constructor(opts) {
      super();
      this.opts = opts;
      this.visible = opts.show !== false;
      this.destroyed = false;
      this.bounds = { x: opts.x, y: opts.y, width: opts.width, height: opts.height };
      this.setBoundsCalls = 0;
      this.sent = [];
      this.webContents = {
        isLoading: () => false,
        once: () => {},
        send: (ch, payload) => this.sent.push([ch, payload]),
      };
      created.push(this);
    }
    setAlwaysOnTop() {}
    loadFile() {}
    setBounds(b) { this.bounds = b; this.setBoundsCalls += 1; }
    isDestroyed() { return this.destroyed; }
    isVisible() { return this.visible; }
    show() { this.visible = true; }
    hide() { this.visible = false; }
    focus() {}
    close() { this.destroyed = true; }
  }
  const fakeElectron = {
    BrowserWindow: FakeBrowserWindow,
    ipcMain: { on() {}, handle() {} },
    screen: {
      getCursorScreenPoint: () => ({ x: 960, y: 540 }),
      getPrimaryDisplay: () => ({ bounds: { x: 0, y: 0, width: 1920, height: 1080 }, workArea: { x: 0, y: 0, width: 1920, height: 1040 } }),
      getDisplayNearestPoint: () => ({ bounds: { x: 0, y: 0, width: 1920, height: 1080 }, workArea: { x: 0, y: 0, width: 1920, height: 1040 } }),
    },
    shell: { openExternal() {} },
  };
  let resolveTelem;
  const slowTelem = new Promise((r) => { resolveTelem = r; });
  const tmpState = path.join(os.tmpdir(), `encasing-radial-test-${process.pid}-${Date.now()}.json`);
  try {
    const sh = createEncasingShell({
      electron: fakeElectron,
      readTelemetry: () => slowTelem,
      statePath: tmpState,
    });
    // 1. Show synchronously BEFORE slowTelem resolves
    sh.toggleRadial(-1);
    assert.equal(created.length, 1);
    const rw = created[0];
    assert.equal(rw.isVisible(), true, "radial window must show immediately without awaiting telemetry");
    // 2. Blur within 180ms guard must NOT eat the immediate summon
    rw.emit("blur");
    assert.equal(rw.isVisible(), true, "blur within 180ms grace period must not hide radial");
    // 3. Rapid hide -> show toggles cleanly without recreating window or redundant setBounds
    sh.toggleRadial(-1);
    assert.equal(rw.isVisible(), false, "second toggle hides instantly");
    sh.toggleRadial(-1);
    assert.equal(rw.isVisible(), true, "third toggle re-shows instantly");
    assert.equal(created.length, 1, "reuses single pre-created radial window");
    assert.equal(rw.setBoundsCalls, 0, "does not call setBounds when monitor bounds unchanged");
    // 4. Async telemetry resolution silently pushes telemetryOnly update while visible
    resolveTelem({ gpuName: "RTX 5090", vramUsed: 8000, vramTot: 32000, gpuUtil: 25 });
    await new Promise((r) => setTimeout(r, 20));
    const telemMsg = rw.sent.find(([ch, p]) => ch === "aither-radial:state" && p && p.telemetryOnly);
    assert.ok(telemMsg, "async telemetry update sent to visible radial");
    assert.match(telemMsg[1].gpuLabel, /RTX 5090/);
  } finally {
    try { fs.unlinkSync(tmpState); } catch { /* ignore */ }
  }
});

test("vendor/stratagems.json has 32 prefix-free sequences across 4 banks, all mapped to Windows actions, and toggleStratagem is instant", () => {
  const { EventEmitter } = require("node:events");
  const m = loadStratagems(path.join(__dirname, ".."));
  assert.equal(m.banks.length, 4);
  assert.equal(m.stratagems.length, 32);

  // Prefix-free within each bank + every stratagem ID mapped in STRATAGEM_WIN_COMMANDS
  const byBank = new Map();
  for (const s of m.stratagems) {
    assert.ok(STRATAGEM_WIN_COMMANDS[s.id], `missing Windows mapping for stratagem ${s.id}`);
    const key = s.seq.join("");
    const arr = byBank.get(s.bank) || [];
    for (const prev of arr) {
      assert.equal(prev.startsWith(key) || key.startsWith(prev), false, `prefix collision in ${s.bank}: ${prev} vs ${key}`);
    }
    arr.push(key);
    byBank.set(s.bank, arr);
  }

  // Hotbar HTML carries [⚡↑↓] button + hotkey micro-badges
  const hb = fs.readFileSync(path.join(__dirname, "encasing-shell-hotbar.html"), "utf8");
  assert.match(hb, /id="stratagemBtn"/);
  assert.match(hb, /⚡↑↓/);
  assert.match(hb, /class="hk-badge"/);

  // toggleStratagem instant show/hide + deployStratagem dispatch
  const created = [];
  class FakeBrowserWindow extends EventEmitter {
    constructor(opts) {
      super();
      this.opts = opts;
      this.visible = opts.show !== false;
      this.destroyed = false;
      this.webContents = { isLoading: () => false, once: () => {}, send: () => {} };
      created.push(this);
    }
    setAlwaysOnTop() {}
    loadFile() {}
    setBounds() {}
    isDestroyed() { return this.destroyed; }
    isVisible() { return this.visible; }
    show() { this.visible = true; }
    hide() { this.visible = false; }
    focus() {}
    close() { this.destroyed = true; }
  }
  const ran = [];
  const tmpState = path.join(os.tmpdir(), `encasing-strat-test-${process.pid}-${Date.now()}.json`);
  try {
    const sh = createEncasingShell({
      electron: {
        BrowserWindow: FakeBrowserWindow,
        ipcMain: { on() {}, handle() {} },
        screen: {
          getCursorScreenPoint: () => ({ x: 960, y: 540 }),
          getDisplayNearestPoint: () => ({ bounds: { x: 0, y: 0, width: 1920, height: 1080 }, workArea: { x: 0, y: 0, width: 1920, height: 1040 } }),
        },
        shell: { openExternal() {} },
      },
      runCommand: (cmd) => ran.push(cmd),
      statePath: tmpState,
    });
    sh.toggleStratagem();
    assert.equal(created.length, 1);
    assert.equal(created[0].isVisible(), true);
    sh.toggleStratagem();
    assert.equal(created[0].isVisible(), false);
    const res = sh.deployStratagem("cap_snip");
    assert.equal(res.ok, true);
    assert.equal(res.cmd, "snip.region");
    assert.ok(ran.includes("snip.region"));
  } finally {
    try { fs.unlinkSync(tmpState); } catch { /* ignore */ }
  }
});

test("leftOverlay defaults to false (Push) and persists toggleLeftOverlay / setLeftOverlay cleanly", async () => {
  const tmpState = path.join(os.tmpdir(), `encasing-overlay-test-${process.pid}-${Date.now()}.json`);
  try {
    const sh = createEncasingShell({ statePath: tmpState });
    assert.equal(sh.getState().leftOverlay, false);
    assert.equal(sh.getState().leftMode, "push");

    const st1 = await sh.toggleLeftOverlay();
    assert.equal(st1.leftOverlay, true);
    assert.equal(st1.leftMode, "overlay");
    const persisted1 = JSON.parse(fs.readFileSync(tmpState, "utf8"));
    assert.equal(persisted1.leftOverlay, true);

    const st2 = await sh.setLeftOverlay(false);
    assert.equal(st2.leftOverlay, false);
    assert.equal(st2.leftMode, "push");
    const persisted2 = JSON.parse(fs.readFileSync(tmpState, "utf8"));
    assert.equal(persisted2.leftOverlay, false);
  } finally {
    try { fs.unlinkSync(tmpState); } catch { /* ignore */ }
  }
});
