"use strict";

/**
 * linux-hypr-adapter.cjs — Native Linux/Hyprland OS adapter for @aitherium/awkit-shell.
 *
 * Implements the EXACT same window, virtual desktop, volume, audio-playback,
 * and installed-app contract as win-appbar.cjs / encasing-shell.cjs on Win32,
 * allowing ONE shared @aitherium/awkit-shell UI codebase to run identically on
 * Windows (awdesk) and Linux (awnix0 / Hyprland).
 */

const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { execFile } = require("node:child_process");

const IGNORED_CLASSES = new Set([
  "chrome-hlmfknhcfhjjngckfpacgleffckpmphe__sidepanel.html-Default",
  "chrome-app.aitherium.com__embed_taskbar-Default",
  "Desk",
  "desk",
]);

const IGNORED_WORKSPACES = new Set([
  "special:awnix-right",
  "special:awnix-left",
  "special:desk-nudge-muted",
]);

function resolveHyprEnv(baseEnv = process.env) {
  const env = { ...baseEnv };
  const uid = typeof process.getuid === "function" ? process.getuid() : 1000;
  const rtDir = env.XDG_RUNTIME_DIR || `/run/user/${uid}`;
  env.XDG_RUNTIME_DIR = rtDir;
  if (!env.HYPRLAND_INSTANCE_SIGNATURE) {
    try {
      const hyprDir = path.join(rtDir, "hypr");
      const entries = fs.readdirSync(hyprDir)
        .map((name) => {
          const full = path.join(hyprDir, name);
          try { return { name, mtime: fs.statSync(full).mtimeMs }; } catch { return null; }
        })
        .filter(Boolean)
        .sort((a, b) => b.mtime - a.mtime);
      if (entries.length) env.HYPRLAND_INSTANCE_SIGNATURE = entries[0].name;
    } catch { /* ignore when not running under Hyprland */ }
  }
  return env;
}

function defaultExec(cmd, args, timeoutMs = 2000) {
  return new Promise((resolve) => {
    try {
      execFile(cmd, args, { timeout: timeoutMs, env: resolveHyprEnv() }, (err, stdout) => {
        if (err) return resolve("");
        resolve(String(stdout || ""));
      });
    } catch {
      resolve("");
    }
  });
}

function parseHyprClients(clientsRaw, activeRaw) {
  let clients = [];
  let active = {};
  try { clients = JSON.parse(clientsRaw || "[]"); } catch { clients = []; }
  try { active = JSON.parse(activeRaw || "{}"); } catch { active = {}; }
  if (!Array.isArray(clients)) return [];

  const activeAddr = String(active?.address || "");
  const out = [];
  for (const c of clients) {
    if (!c || typeof c !== "object") continue;
    const addr = String(c.address || "");
    const cls = String(c.class || "");
    const cl = cls.toLowerCase();
    const title = String(c.title || "");
    const ws = c.workspace && typeof c.workspace === "object" ? c.workspace : {};
    const wsId = Number(ws.id ?? 1);
    const wsName = String(ws.name || "");

    if (!addr || IGNORED_CLASSES.has(cls)) continue;
    if (IGNORED_WORKSPACES.has(wsName)) continue;
    if (cl.includes("copilot_sidepanel") || cl.includes("sidepanel.html")) continue;
    if (c.mapped === false && wsId > 0) continue;

    const minimized = wsId < 0;
    out.push({
      hwnd: addr,
      address: addr,
      title: title || cls || "Window",
      className: cls,
      process: cls,
      active: Boolean(activeAddr && addr === activeAddr && !minimized),
      minimized,
      docked: minimized,
      workspace: wsId,
      wsName,
    });
  }
  return out;
}

function parseHyprWorkspaces(workspacesRaw, activeRaw) {
  let list = [];
  let active = {};
  try { list = JSON.parse(workspacesRaw || "[]"); } catch { list = []; }
  try { active = JSON.parse(activeRaw || "{}"); } catch { active = {}; }

  const activeId = Math.max(1, Number(active?.id || 1));
  const ids = new Set([1, activeId]);
  if (Array.isArray(list)) {
    for (const w of list) {
      const id = Number(w?.id || 0);
      if (id > 0) ids.add(id);
    }
  }
  const maxId = Math.max(...ids);
  const desktops = [];
  for (let i = 1; i <= Math.min(12, Math.max(2, maxId)); i++) {
    const found = Array.isArray(list) ? list.find((w) => Number(w?.id) === i) : null;
    desktops.push({
      index: i - 1,
      id: i,
      guid: `hypr-ws-${i}`,
      name: String(found?.name || i),
    });
  }
  return {
    ok: true,
    count: desktops.length,
    activeIndex: Math.max(0, activeId - 1),
    current: `hypr-ws-${activeId}`,
    desktops,
  };
}

function parseWpctlVolume(raw) {
  const s = String(raw || "").trim();
  const m = s.match(/Volume:\s*([0-9.]+)/i);
  if (!m) return { ok: false, volume: null, muted: false };
  const vol = Math.max(0, Math.min(150, Math.round(parseFloat(m[1]) * 100)));
  const muted = /\[MUTED\]/i.test(s);
  return { ok: true, volume: Math.min(100, vol), muted };
}

function createLinuxHyprAdapter({ execFn = defaultExec } = {}) {
  async function listWindows() {
    const [clientsRaw, activeRaw] = await Promise.all([
      execFn("hyprctl", ["clients", "-j"], 1500),
      execFn("hyprctl", ["activewindow", "-j"], 1200),
    ]);
    return parseHyprClients(clientsRaw, activeRaw);
  }

  async function focusWindow(hwnd) {
    const addr = String(hwnd || "").trim();
    if (!addr) return false;
    const [clientsRaw, activeWsRaw] = await Promise.all([
      execFn("hyprctl", ["clients", "-j"], 1500),
      execFn("hyprctl", ["activeworkspace", "-j"], 1200),
    ]);
    let activeWs = 1;
    try { activeWs = Math.max(1, Number(JSON.parse(activeWsRaw || "{}").id || 1)); } catch { activeWs = 1; }
    let target = null;
    try {
      const arr = JSON.parse(clientsRaw || "[]");
      if (Array.isArray(arr)) target = arr.find((c) => String(c?.address || "") === addr) || null;
    } catch { target = null; }

    const cmds = [];
    const targetWsId = Number(target?.workspace?.id ?? 1);
    if (targetWsId < 0) {
      cmds.push(`dispatch movetoworkspacesilent ${activeWs},address:${addr}`);
      const sz = Array.isArray(target?.size) ? target.size : [999, 999];
      if (target?.floating && (Number(sz[0]) < 680 || Number(sz[1]) < 460)) {
        cmds.push(`dispatch settiled address:${addr}`);
      }
    }
    cmds.push(`dispatch focuswindow address:${addr}`);
    await execFn("hyprctl", ["--batch", cmds.join(";")], 1500);
    return true;
  }

  async function minimizeWindow(hwnd) {
    const addr = String(hwnd || "").trim();
    if (!addr) return false;
    await execFn("hyprctl", ["dispatch", "movetoworkspacesilent", `special:hotbar,address:${addr}`], 1500);
    return true;
  }

  async function maximizeWindow(hwnd) {
    const addr = String(hwnd || "").trim();
    if (!addr) return false;
    await execFn("hyprctl", ["--batch", `dispatch focuswindow address:${addr};dispatch fullscreen 1`], 1500);
    return true;
  }

  async function closeWindow(hwnd) {
    const addr = String(hwnd || "").trim();
    if (!addr) return false;
    await execFn("hyprctl", ["dispatch", "closewindow", `address:${addr}`], 1500);
    return true;
  }

  async function controlActiveWindow(action) {
    const raw = await execFn("hyprctl", ["activewindow", "-j"], 1200);
    let addr = "";
    try { addr = String(JSON.parse(raw || "{}").address || ""); } catch { addr = ""; }
    if (!addr) return false;
    const act = String(action || "").trim().toLowerCase();
    if (act === "minimize") return minimizeWindow(addr);
    if (act === "maximize") return maximizeWindow(addr);
    if (act === "close") return closeWindow(addr);
    return false;
  }

  async function readVirtualDesktops() {
    const [wsRaw, activeRaw] = await Promise.all([
      execFn("hyprctl", ["workspaces", "-j"], 1200),
      execFn("hyprctl", ["activeworkspace", "-j"], 1200),
    ]);
    return parseHyprWorkspaces(wsRaw, activeRaw);
  }

  async function switchDesktop(targetIdx) {
    const idx = Math.max(1, Number(targetIdx) || 1);
    await execFn("hyprctl", ["dispatch", "workspace", String(idx)], 1200);
    return readVirtualDesktops();
  }

  async function newDesktop() {
    await execFn("hyprctl", ["dispatch", "workspace", "emptynm"], 1200);
    return readVirtualDesktops();
  }

  async function readMasterVolume() {
    const out = await execFn("wpctl", ["get-volume", "@DEFAULT_AUDIO_SINK@"], 1200);
    return parseWpctlVolume(out);
  }

  async function playAudioBase64(audioBase64, format = "mp3") {
    if (!audioBase64 || typeof audioBase64 !== "string") return false;
    const buf = Buffer.from(audioBase64, "base64");
    if (!buf.length) return false;
    const isRiff = buf.length >= 4 && buf.subarray(0, 4).toString("ascii") === "RIFF";
    const ext = isRiff ? "wav" : (String(format || "mp3").toLowerCase().includes("wav") ? "wav" : "mp3");
    const tmp = path.join(os.tmpdir(), `aither-narrate-${Date.now()}-${Math.random().toString(16).slice(2)}.${ext}`);
    try {
      fs.writeFileSync(tmp, buf);
      const playerCmds = ext === "wav"
        ? [["pw-play", [tmp]], ["paplay", [tmp]], ["ffplay", ["-nodisp", "-autoexit", "-loglevel", "quiet", tmp]]]
        : [["ffplay", ["-nodisp", "-autoexit", "-loglevel", "quiet", tmp]], ["pw-play", [tmp]]];
      for (const [bin, args] of playerCmds) {
        const ok = await new Promise((resolve) => {
          try {
            execFile(bin, args, { timeout: 60000 }, (err) => resolve(!err));
          } catch {
            resolve(false);
          }
        });
        if (ok) return true;
      }
      return false;
    } catch {
      return false;
    } finally {
      try { fs.unlinkSync(tmp); } catch { /* ignore */ }
    }
  }

  function listInstalledApps() {
    const dirs = [
      path.join(os.homedir(), ".local", "share", "applications"),
      "/usr/local/share/applications",
      "/usr/share/applications",
    ];
    const byName = new Map();
    for (const dir of dirs) {
      let files = [];
      try { files = fs.readdirSync(dir); } catch { continue; }
      for (const f of files) {
        if (!f.endsWith(".desktop")) continue;
        try {
          const txt = fs.readFileSync(path.join(dir, f), "utf8");
          if (/^NoDisplay=true$/m.test(txt)) continue;
          const nm = (txt.match(/^Name=(.+)$/m) || [])[1]?.trim();
          const ex = (txt.match(/^Exec=(.+)$/m) || [])[1]?.trim();
          if (!nm || !ex) continue;
          const key = nm.toLowerCase();
          if (!byName.has(key)) {
            byName.set(key, { name: nm, kind: "desktop", target: ex.replace(/\s+%[a-zA-Z]/g, ""), sub: "Linux App" });
          }
        } catch { /* ignore unreadable desktop file */ }
      }
    }
    return Array.from(byName.values()).sort((a, b) => a.name.localeCompare(b.name));
  }

  return {
    listWindows,
    focusWindow,
    minimizeWindow,
    maximizeWindow,
    closeWindow,
    controlActiveWindow,
    readVirtualDesktops,
    switchDesktop,
    newDesktop,
    readMasterVolume,
    playAudioBase64,
    listInstalledApps,
  };
}

module.exports = {
  resolveHyprEnv,
  parseHyprClients,
  parseHyprWorkspaces,
  parseWpctlVolume,
  createLinuxHyprAdapter,
};
