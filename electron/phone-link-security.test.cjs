"use strict";

/**
 * Regression tests for P0-01 (awdesk Phone Link):
 *  - Default bind host is 127.0.0.1 (LAN/mesh bind requires explicit opt-in env)
 *  - Request-bound Ed25519 signature covers method + path + sha256(rawBody)
 *    (blocks legacy unsigned-body headers, active MitM body swapping, and cross-route replay)
 *  - Pre-auth body buffering is strictly capped to 64 KB (instead of 24 MB), while
 *    authenticated large payloads with signed body_sha256 still work and verify digest
 */

const test = require("node:test");
const assert = require("node:assert/strict");
const nodeCrypto = require("node:crypto");
const fs = require("node:fs");
const http = require("node:http");
const os = require("node:os");
const path = require("node:path");

const {
  MAX_PREAUTH_BODY,
  audienceOf,
  bodySha256Hex,
  createPhoneLink,
  helloMessage,
  resolveMeshListenHost,
} = require("./phone-link.cjs");

const DESK = "desk-sec-test";

function phoneKey() {
  const { privateKey, publicKey } = nodeCrypto.generateKeyPairSync("ed25519");
  const der = publicKey.export({ type: "spki", format: "der" });
  return { privateKey, pub: der.subarray(der.length - 32).toString("hex") };
}

function signRequest(key, deviceId, { method = "POST", route = "/link/do", rawBody = "{}", includeDigest = false } = {}) {
  const relay = audienceOf(DESK);
  const ts = Math.floor(Date.now() / 1000);
  const nonce = nodeCrypto.randomBytes(12).toString("base64url");
  const bodyHash = bodySha256Hex(rawBody);
  const sig = nodeCrypto.sign(
    null,
    helloMessage(relay, deviceId, ts, nonce, method, route, bodyHash),
    key.privateKey,
  ).toString("base64");
  const payload = { auth: "device", device_id: deviceId, relay, ts, nonce, sig };
  if (includeDigest) payload.body_sha256 = bodyHash;
  return Buffer.from(JSON.stringify(payload)).toString("base64url");
}

function legacyUnsignedBodyHello(key, deviceId) {
  const relay = audienceOf(DESK);
  const ts = Math.floor(Date.now() / 1000);
  const nonce = nodeCrypto.randomBytes(12).toString("base64url");
  const sig = nodeCrypto.sign(null, helloMessage(relay, deviceId, ts, nonce), key.privateKey).toString("base64");
  return Buffer.from(JSON.stringify({ auth: "device", device_id: deviceId, relay, ts, nonce, sig })).toString("base64url");
}

async function setupPinned(actions = {}) {
  const k = phoneKey();
  const dataDir = fs.mkdtempSync(path.join(os.tmpdir(), "phone-link-sec-"));
  const link = createPhoneLink({
    dataDir,
    deskId: () => DESK,
    deskName: "PC",
    enrollment: async (id) => (id === "phone-1" ? { status: "enrolled", pub: k.pub } : { status: "unknown" }),
    approve: async () => true,
    actions: {
      state: async () => ({ ok: true, desktop: "ready" }),
      "command.run": async (args) => ({ ok: true, ran: args.cmd }),
      "file.send": async (args) => ({ ok: true, size: String(args.data || "").length }),
      ...actions,
    },
  });
  // Pair via QR on loopback mesh server
  const port = await link.openMesh(undefined, 0);
  const pair = link.issuePairCode({ ttlMs: 60_000 });
  const pairRaw = JSON.stringify({ code: pair.code, model: "Pixel 9" });
  const res = await fetch(`http://127.0.0.1:${port}/link/pair-qr`, {
    method: "POST",
    headers: {
      "content-type": "application/json",
      "x-aither-device-hello": signRequest(k, "phone-1", { route: "/link/pair-qr", rawBody: pairRaw }),
    },
    body: pairRaw,
  });
  assert.equal(res.status, 200);
  return { k, link, port };
}

test("bind host defaults strictly to 127.0.0.1 and requires opt-in env for LAN/tailnet", () => {
  assert.equal(resolveMeshListenHost({}, { tailscaleAddr: "100.64.0.10" }), "127.0.0.1");
  assert.equal(resolveMeshListenHost({ AWDESK_PHONE_LINK_LAN: "1" }, { tailscaleAddr: "100.64.0.10" }), "0.0.0.0");
  assert.equal(resolveMeshListenHost({ AWDESK_PHONE_LINK_TAILSCALE: "1" }, { tailscaleAddr: "100.64.0.10" }), "100.64.0.10");
  assert.equal(resolveMeshListenHost({ AWDESK_PHONE_LINK_BIND_HOST: "192.168.1.50" }), "192.168.1.50");

  // Verify electron/main.cjs no longer hardcodes `const listenHost = "0.0.0.0"`
  const mainSrc = fs.readFileSync(path.join(__dirname, "main.cjs"), "utf8");
  assert.ok(!/const\s+listenHost\s*=\s*["']0\.0\.0\.0["']/.test(mainSrc));
  assert.ok(mainSrc.includes("resolveMeshListenHost("));
});

test("MitM attack: legacy unsigned-body header, body swapping, and route swapping are rejected with 401", async () => {
  const executed = [];
  const { k, link, port } = await setupPinned({
    "command.run": async (args) => { executed.push(args); return { ok: true }; },
  });
  try {
    // 1. Legacy 5-field signature (does not cover method/path/body) -> rejected
    const legacyRaw = JSON.stringify({ action: "command.run", args: { cmd: "id" } });
    const legacyRes = await fetch(`http://127.0.0.1:${port}/link/do`, {
      method: "POST",
      headers: {
        "content-type": "application/json",
        "x-aither-device-hello": legacyUnsignedBodyHello(k, "phone-1"),
      },
      body: legacyRaw,
    });
    assert.equal(legacyRes.status, 401);

    // 2. MitM swaps body of a validly signed `state` call into `command.run` (without body_sha256)
    const benignRaw = JSON.stringify({ action: "state" });
    const benignHeader = signRequest(k, "phone-1", { route: "/link/do", rawBody: benignRaw });
    const swappedRaw = JSON.stringify({ action: "command.run", args: { cmd: "calc.exe" } });
    const mitm1 = await fetch(`http://127.0.0.1:${port}/link/do`, {
      method: "POST",
      headers: { "content-type": "application/json", "x-aither-device-hello": benignHeader },
      body: swappedRaw,
    });
    assert.equal(mitm1.status, 401);

    // 3. MitM swaps body when header carries signed body_sha256 -> digest mismatch (401)
    const benignHeaderWithDigest = signRequest(k, "phone-1", {
      route: "/link/do", rawBody: benignRaw, includeDigest: true,
    });
    const mitm2 = await fetch(`http://127.0.0.1:${port}/link/do`, {
      method: "POST",
      headers: { "content-type": "application/json", "x-aither-device-hello": benignHeaderWithDigest },
      body: swappedRaw,
    });
    assert.equal(mitm2.status, 401);

    // 4. Cross-route replay: signature for /link/hello replayed onto /link/do -> 401
    const wrongRouteHeader = signRequest(k, "phone-1", { route: "/link/hello", rawBody: benignRaw });
    const routeSwap = await fetch(`http://127.0.0.1:${port}/link/do`, {
      method: "POST",
      headers: { "content-type": "application/json", "x-aither-device-hello": wrongRouteHeader },
      body: benignRaw,
    });
    assert.equal(routeSwap.status, 401);

    // None of the attacks executed command.run
    assert.deepEqual(executed, []);

    // 5. Legitimate validly-signed request still succeeds
    const okHeader = signRequest(k, "phone-1", { route: "/link/do", rawBody: benignRaw });
    const ok = await fetch(`http://127.0.0.1:${port}/link/do`, {
      method: "POST",
      headers: { "content-type": "application/json", "x-aither-device-hello": okHeader },
      body: benignRaw,
    });
    assert.equal(ok.status, 200);
    assert.deepEqual(await ok.json(), { ok: true, desktop: "ready" });
  } finally {
    link.closeAll();
  }
});

test("pre-auth body buffering is capped at 64 KB while authenticated large uploads with signed digest work", async () => {
  assert.equal(MAX_PREAUTH_BODY, 64 * 1024);
  const { k, link, port } = await setupPinned();
  try {
    const oversizedPayload = JSON.stringify({
      action: "file.send",
      args: { name: "big.bin", data: "A".repeat(128 * 1024) },
    });

    // 1. Unauthenticated oversized POST (> 64 KB) with Content-Length -> rejected 413
    const unauthBig = await fetch(`http://127.0.0.1:${port}/link/do`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: oversizedPayload,
    });
    assert.equal(unauthBig.status, 413);

    // 2. Chunked (> 64 KB) POST without pre-authenticated body_sha256 -> rejected 413
    const forgedNoDigest = signRequest(phoneKey(), "phone-1", {
      route: "/link/do", rawBody: oversizedPayload, includeDigest: false,
    });
    const chunkedStatus = await new Promise((resolve, reject) => {
      const req = http.request({
        host: "127.0.0.1",
        port,
        path: "/link/do",
        method: "POST",
        headers: {
          "content-type": "application/json",
          "transfer-encoding": "chunked",
          "x-aither-device-hello": forgedNoDigest,
        },
      }, (res) => {
        res.resume();
        resolve(res.statusCode);
      });
      req.on("error", (err) => {
        // Connection close after 413 is acceptable if status not yet read, but normally we get 413
        reject(err);
      });
      req.write(oversizedPayload);
      req.end();
    });
    assert.equal(chunkedStatus, 413);

    // 3. Forged signature WITH body_sha256 on oversized payload -> rejected 401 before buffering
    const forgedWithDigest = signRequest(phoneKey(), "phone-1", {
      route: "/link/do", rawBody: oversizedPayload, includeDigest: true,
    });
    const forgedRes = await fetch(`http://127.0.0.1:${port}/link/do`, {
      method: "POST",
      headers: { "content-type": "application/json", "x-aither-device-hello": forgedWithDigest },
      body: oversizedPayload,
    });
    assert.equal(forgedRes.status, 401);

    // 4. Legitimate pinned phone sending > 64 KB file.send WITH signed body_sha256 -> succeeds 200
    const validWithDigest = signRequest(k, "phone-1", {
      route: "/link/do", rawBody: oversizedPayload, includeDigest: true,
    });
    const okLarge = await fetch(`http://127.0.0.1:${port}/link/do`, {
      method: "POST",
      headers: { "content-type": "application/json", "x-aither-device-hello": validWithDigest },
      body: oversizedPayload,
    });
    assert.equal(okLarge.status, 200);
    const body = await okLarge.json();
    assert.equal(body.ok, true);
    assert.equal(body.size, 128 * 1024);
  } finally {
    link.closeAll();
  }
});
