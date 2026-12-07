"use strict";

const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const test = require("node:test");

const registry = require("./command-registry.cjs");
const { createEncasingShell } = require("./encasing-shell.cjs");

function normalizeAccel(raw) {
  return String(raw || "")
    .trim()
    .replace(/CommandOrControl/gi, "Ctrl")
    .split("+")
    .map((p) => p.trim().toLowerCase())
    .sort()
    .join("+");
}

test("encasing-shell-hotbar.html advertised hotkeys have ZERO collisions with command-registry.cjs and are registered in main.cjs", () => {
  const html = fs.readFileSync(path.join(__dirname, "encasing-shell-hotbar.html"), "utf8");
  const mainSrc = fs.readFileSync(path.join(__dirname, "main.cjs"), "utf8");

  const registryAccels = new Map();
  for (const cmd of registry.COMMANDS || []) {
    if (cmd.accel) registryAccels.set(normalizeAccel(cmd.accel), cmd.id);
    if (cmd.accelFallback) registryAccels.set(normalizeAccel(cmd.accelFallback), `${cmd.id}(fallback)`);
  }

  const hotbarMatches = [...html.matchAll(/Hotkey:\s*([A-Za-z0-9+]+)/g)].map((m) => m[1]);
  assert.ok(hotbarMatches.length >= 10, `expected >= 10 advertised hotbar hotkeys, got ${hotbarMatches.length}`);

  const seenHotbar = new Set();
  for (const hk of hotbarMatches) {
    const norm = normalizeAccel(hk);
    assert.equal(seenHotbar.has(norm), false, `duplicate hotbar hotkey advertised: ${hk}`);
    seenHotbar.add(norm);

    const collision = registryAccels.get(norm);
    assert.equal(collision, undefined, `hotbar hotkey ${hk} collides with command-registry.cjs (${collision})`);

    // Every Ctrl+Alt hotkey advertised on the hotbar must actually be registered in main.cjs
    if (/^Ctrl\+/i.test(hk)) {
      const electronChord = hk.replace(/^Ctrl\+/i, "CommandOrControl+");
      assert.ok(
        mainSrc.includes(`"${electronChord}"`),
        `hotbar hotkey ${hk} (${electronChord}) is not registered in main.cjs`,
      );
    }
  }
});

test("ink overlay supports floating selection pill, Delete/Backspace/Esc, left-click drag release, and ink:delete-selected IPC", () => {
  const inkHtml = fs.readFileSync(path.join(__dirname, "ink.html"), "utf8");
  const inkWin = fs.readFileSync(path.join(__dirname, "ink-window.cjs"), "utf8");
  const inkPreload = fs.readFileSync(path.join(__dirname, "ink-preload.cjs"), "utf8");

  assert.ok(inkHtml.includes('id="selpill"'), "ink.html must render floating #selpill toolbar");
  assert.ok(inkHtml.includes('data-sel="delete"') && inkHtml.includes('data-sel="clear"') && inkHtml.includes('data-sel="done"'));
  assert.ok(!inkHtml.includes("if (drag && e.button === 1)"), "onUp must release left-click drag too, not only middle-click");
  assert.ok(inkHtml.includes('e.key === "Delete" || e.key === "Backspace"'));
  assert.ok(inkWin.includes('"ink:delete-selected"'), "ink-window.cjs must expose ink:delete-selected IPC");
  assert.ok(inkPreload.includes("deleteSelected:"), "ink-preload.cjs must expose deleteSelected");
});

test("hotbar applyManifest merges without wiping hk badges, uses crisp Windows key notation (no Mac glyphs), and rails clamp above hotbar", () => {
  const html = fs.readFileSync(path.join(__dirname, "encasing-shell-hotbar.html"), "utf8");
  const shellSrc = fs.readFileSync(path.join(__dirname, "encasing-shell.cjs"), "utf8");
  const appbarSrc = fs.readFileSync(path.join(__dirname, "win-appbar.cjs"), "utf8");
  const preloadSrc = fs.readFileSync(path.join(__dirname, "awcopilot-preload.cjs"), "utf8");

  // No Mac option/shift/command symbols in Windows key badges
  assert.equal(/[⌥⇧⌘]/.test(html), false, "Windows hotbar must not render macOS glyphs (⌥⇧⌘) in key badges");
  // applyManifest must merge onto existing LEFT_WING_SLOTS rather than dropping hk
  assert.ok(html.includes("existingById = new Map(LEFT_WING_SLOTS"), "applyManifest must preserve LEFT_WING_SLOTS hk metadata");
  assert.ok(html.includes("hk: prev.hk || s.win_hk"), "applyManifest must preserve hk on merged left_wing slots");
  // Rails must clamp above workArea / hotbarWin so they never overlap wing badges
  assert.ok(shellSrc.includes("hotbarWin.getBounds()"), "railVerticalBand must clamp above hotbarWin");
  assert.ok(appbarSrc.includes("BottomBarTop > top + 200"), "win-appbar PinWindow must clamp side rails above shifted bottom hotbar");
  // awdesk embedded awcopilot must auto-seed scoped awc_harness_token
  assert.ok(shellSrc.includes("aither-shell:awcopilot-harness-token"), "encasing-shell must expose awcopilot-harness-token IPC");
  assert.ok(preloadSrc.includes('HARNESS_KEY = "awc_harness_token"'), "awcopilot-preload must seed awc_harness_token");
});

test("encasingShell shutdown() preserves active=true in encasing-shell-state.json across restart", async () => {
  const tmpState = path.join(os.tmpdir(), `encasing-shutdown-test-${process.pid}-${Date.now()}.json`);
  try {
    fs.writeFileSync(tmpState, JSON.stringify({ active: true, hotbarOpen: true, autoHideLeft: false, leftOverlay: false }), "utf8");
    const sh = createEncasingShell({ statePath: tmpState });
    await sh.shutdown();
    const after = JSON.parse(fs.readFileSync(tmpState, "utf8"));
    assert.equal(after.active, true, "shutdown() must NOT overwrite active:true to false");
  } finally {
    try { fs.unlinkSync(tmpState); } catch { /* ignore */ }
  }
});
