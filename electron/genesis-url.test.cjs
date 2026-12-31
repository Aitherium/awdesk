"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const { spawnSync } = require("node:child_process");
const path = require("node:path");

const genesis = require("./genesis-url.cjs");
const relayMessenger = require("./relay-messenger.cjs");
const browserContextPush = require("./browser-context-push.cjs");

test("genesis-url: defaults to canonical control-plane /api/genesis and /api/bridge/genesis", () => {
  assert.equal(genesis.controlPlaneUrl({}), "https://api.aitherium.com");
  assert.equal(genesis.genesisApiBase({}), "https://api.aitherium.com/api/genesis");
  assert.equal(genesis.genesisDataBase({}), "https://api.aitherium.com/api/bridge/genesis");
});

test("genesis-url: honors explicit override precedence and strips trailing slashes", () => {
  assert.equal(
    genesis.genesisApiBase({
      AITHER_GENESIS_URL: "https://direct.genesis.test///",
      AITHER_API_URL: "https://api.override.test",
      AITHER_PORTAL_URL: "https://portal.override.test",
    }),
    "https://direct.genesis.test",
  );
  assert.equal(
    genesis.genesisApiBase({ AITHER_API_URL: "https://api.override.test/" }),
    "https://api.override.test",
  );
  assert.equal(
    genesis.genesisApiBase({ AITHER_PORTAL_URL: "https://portal.override.test/" }),
    "https://portal.override.test/api/genesis",
  );
});

test("genesis-url: rejects MCP-only gateways (mcp.aitherium.com, gateway.aitherium.com, loopback :8182, AITHER_MCP_URL)", () => {
  for (const mcpUrl of [
    "https://mcp.aitherium.com",
    "https://mcp.aitherium.com/mcp",
    "https://gateway.aitherium.com",
    "http://127.0.0.1:8182",
    "http://localhost:8182/mcp",
    "http://[::1]:8182",
  ]) {
    assert.equal(genesis.namesMcpGateway(mcpUrl, {}), true, mcpUrl);
    assert.equal(
      genesis.genesisApiBase({ AITHER_GENESIS_URL: mcpUrl }),
      "https://api.aitherium.com/api/genesis",
      `must not route Genesis through ${mcpUrl}`,
    );
    assert.equal(
      genesis.controlPlaneUrl({ AITHER_PORTAL_URL: mcpUrl }),
      "https://api.aitherium.com",
      `must not route control plane through ${mcpUrl}`,
    );
  }
  assert.equal(genesis.namesMcpGateway("https://api.aitherium.com", {}), false);
  assert.equal(genesis.namesMcpGateway("http://127.0.0.1:9001", {}), false);
  assert.equal(
    genesis.genesisApiBase({
      AITHER_MCP_URL: "https://custom-mcp.internal:9443",
      AITHER_API_URL: "https://custom-mcp.internal:9443",
    }),
    "https://api.aitherium.com/api/genesis",
  );
});

test("relay-messenger.resolveGenesisUrl never falls back to MCP-only :8182", () => {
  assert.equal(relayMessenger.resolveGenesisUrl({}, {}), "https://api.aitherium.com/api/genesis");
  assert.equal(
    relayMessenger.resolveGenesisUrl({ genesisUrl: "http://127.0.0.1:8182" }, {}),
    "https://api.aitherium.com/api/genesis",
  );
  assert.equal(
    relayMessenger.resolveGenesisUrl({ genesisUrl: "http://127.0.0.1:19999/" }, {}),
    "http://127.0.0.1:19999",
  );
});

test("browser-context-push supports https:// URLs without throwing ERR_INVALID_PROTOCOL", async () => {
  // Using an unroutable loopback TLS port verifies node:https was chosen rather than
  // failing synchronously with ERR_INVALID_PROTOCOL from node:http.
  const res = await browserContextPush.postPush(
    { url: "https://example.com/" },
    { url: "https://127.0.0.1:1/api/bridge/genesis/browser/agent-context/push", token: "tok", mirrorHarness: false },
  );
  assert.equal(res.ok, false);
  assert.equal(res.status, 0);
  assert.doesNotMatch(String(res.reason || ""), /Protocol "https:" not supported/i);
});

test("voice-chat.py resolves canonical Genesis URL, rejects MCP hosts, and defaults desk bridge to :47931", (t) => {
  const py = spawnSync("python3", [
    "-c",
    [
      "import importlib.util, json, sys",
      `spec = importlib.util.spec_from_file_location("voice_chat", ${JSON.stringify(path.join(__dirname, "..", "voice-chat.py"))})`,
      "mod = importlib.util.module_from_spec(spec)",
      "spec.loader.exec_module(mod)",
      "print(json.dumps({",
      "  'default_genesis': mod.resolve_genesis_url({}),",
      "  'mcp_blocked': mod.resolve_genesis_url({'AITHER_API_URL': 'https://mcp.aitherium.com'}),",
      "  'local_mcp_blocked': mod.resolve_genesis_url({'AITHER_GENESIS_URL': 'http://127.0.0.1:8182'}),",
      "  'direct': mod.resolve_genesis_url({'AITHER_GENESIS_URL': 'https://genesis.example.com/'}),",
      "  'default_events': mod.resolve_persona_events_url({}),",
      "  'bridge_override': mod.resolve_persona_events_url({'AWDESK_BRIDGE_URL': 'http://127.0.0.1:47951/'}),",
      "}))",
    ].join("\n"),
  ], { encoding: "utf8" });
  if (py.error && py.error.code === "ENOENT") {
    t.skip("python3 unavailable");
    return;
  }
  assert.equal(py.status, 0, py.stderr);
  const out = JSON.parse(py.stdout);
  assert.equal(out.default_genesis, "https://api.aitherium.com/api/genesis");
  assert.equal(out.mcp_blocked, "https://api.aitherium.com/api/genesis");
  assert.equal(out.local_mcp_blocked, "https://api.aitherium.com/api/genesis");
  assert.equal(out.direct, "https://genesis.example.com");
  assert.equal(out.default_events, "http://127.0.0.1:47931/events");
  assert.equal(out.bridge_override, "http://127.0.0.1:47951/events");
});
