"use strict";

/**
 * room-ear.cjs — LAN UDP Room Ear Arbitration (port 47942) for Windows & Linux awdesk.
 *
 * Parity with Aitherium/aitheros-ui desktop/linux/awnix-fairy-voice `_RoomEarArbiter`:
 *   - Broadcasts {"node", "idle_s", "rms", "claiming", "ts"} on UDP 47942.
 *   - On wake-word / speech onset, broadcasts claiming=true, waits 80ms for peer claims,
 *     and elects ONE deterministic winner across all machines in the room:
 *       1. Active input device (idle_s < 15s) beats idle devices
 *       2. Lowest idle_s
 *       3. Highest mic RMS (closest mic)
 *       4. Lexical node name tie-break
 */

const dgram = require("node:dgram");
const os = require("node:os");

const DEFAULT_PORT = Number(process.env.AWNIX_ROOM_EAR_PORT || 47942);

function createRoomEar({
  node = process.env.AWNIX_NODE_NAME || os.hostname(),
  port = DEFAULT_PORT,
  getIdleSeconds = () => 0,
  log = () => {},
} = {}) {
  let sock = null;
  let hbTimer = null;
  const peers = new Map();

  function start() {
    if (sock) return { ok: true, port, node };
    try {
      const s = dgram.createSocket({ type: "udp4", reuseAddr: true });
      s.on("error", (err) => {
        log(`[room-ear] udp error: ${err && err.message}`);
      });
      s.on("message", (buf) => {
        try {
          const msg = JSON.parse(buf.toString("utf8"));
          const peer = String(msg && msg.node || "");
          if (!peer || peer === node) return;
          peers.set(peer, {
            node: peer,
            idle_s: Number(msg.idle_s ?? 999),
            rms: Number(msg.rms ?? -60),
            claiming: Boolean(msg.claiming),
            ts: Date.now(),
          });
        } catch { /* ignore malformed packet */ }
      });
      s.bind(port, () => {
        try { s.setBroadcast(true); } catch { /* ignore */ }
        broadcast(false, -60);
      });
      sock = s;
      // Broadcast idle_s presence every 1.5s so laptops in the room know which machine the owner is actively using.
      hbTimer = setInterval(() => broadcast(false, -60), 1500);
      if (hbTimer.unref) hbTimer.unref();
      return { ok: true, port, node };
    } catch (err) {
      return { ok: false, error: String((err && err.message) || err) };
    }
  }

  function broadcast(claiming, rms = -30) {
    if (!sock) return;
    let idle_s = 0;
    try { idle_s = Math.max(0, Number(getIdleSeconds()) || 0); } catch { idle_s = 0; }
    const payload = Buffer.from(JSON.stringify({
      node,
      idle_s: Math.round(idle_s * 100) / 100,
      rms: Math.round(Number(rms) * 10) / 10,
      claiming: Boolean(claiming),
      ts: Date.now() / 1000,
    }), "utf8");
    try {
      sock.send(payload, 0, payload.length, port, "255.255.255.255");
    } catch { /* ignore */ }
  }

  function tryClaim(rms = -30, waitMs = 80) {
    return new Promise((resolve) => {
      let myIdle = 0;
      try { myIdle = Math.max(0, Number(getIdleSeconds()) || 0); } catch { myIdle = 0; }
      broadcast(true, rms);
      setTimeout(() => {
        const now = Date.now();
        const cands = [{ bucket: myIdle < 15 ? 0 : 1, idle: myIdle, negRms: -rms, node }];
        for (const p of peers.values()) {
          if (now - p.ts <= 1200 && p.claiming) {
            cands.push({
              bucket: p.idle_s < 15 ? 0 : 1,
              idle: p.idle_s,
              negRms: -p.rms,
              node: p.node,
            });
          }
        }
        cands.sort((a, b) =>
          (a.bucket - b.bucket) ||
          (a.idle - b.idle) ||
          (a.negRms - b.negRms) ||
          a.node.localeCompare(b.node)
        );
        const winner = cands[0].node;
        resolve({ won: winner === node, winner, peers: peers.size });
      }, waitMs);
    });
  }

  function stop() {
    if (hbTimer) { clearInterval(hbTimer); hbTimer = null; }
    if (!sock) return;
    try { sock.close(); } catch { /* ignore */ }
    sock = null;
  }

  return { start, stop, broadcast, tryClaim, node, port };
}

module.exports = { createRoomEar, DEFAULT_PORT };
