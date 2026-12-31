"use strict";

/**
 * genesis-url.cjs -- canonical Genesis URL & MCP-gateway host guard for AitherDesk.
 *
 * Mirrors `awdk/adk/control_plane.py` so every desk surface agrees on how Genesis
 * is reached and never silently sends Genesis HTTP calls to an MCP-only gateway
 * (`mcp.aitherium.com`, `gateway.aitherium.com`, or loopback `:8182`).
 */

const DEFAULT_CONTROL_PLANE = "https://api.aitherium.com";
const GENESIS_PROXY_PREFIX = "/api/genesis";
const GENESIS_BRIDGE_PREFIX = "/api/bridge/genesis";
const MCP_GATEWAY_HOSTS = Object.freeze(new Set(["mcp.aitherium.com", "gateway.aitherium.com"]));
const MCP_GATEWAY_LOCAL_PORT = 8182;

function namesMcpGateway(url, env = process.env) {
  const raw = String(url || "").trim();
  if (!raw) return false;
  let parsed;
  try {
    parsed = new URL(raw);
  } catch {
    return false;
  }
  const host = String(parsed.hostname || "").toLowerCase();
  const port = parsed.port ? Number(parsed.port) : null;
  if (!host) return false;

  const hosts = new Set(MCP_GATEWAY_HOSTS);
  for (const key of ["AITHER_MCP_URL", "AITHER_MCP_GATEWAY_URL"]) {
    const val = String((env && env[key]) || "").trim();
    if (!val) continue;
    try {
      const other = new URL(val);
      const otherHost = String(other.hostname || "").toLowerCase();
      const otherPort = other.port ? Number(other.port) : null;
      if (otherHost) {
        hosts.add(otherHost);
        if (otherPort !== null && host === otherHost && port === otherPort) {
          return true;
        }
      }
    } catch {
      continue;
    }
  }
  if (host === "127.0.0.1" || host === "localhost" || host === "::1" || host === "[::1]") {
    return port === MCP_GATEWAY_LOCAL_PORT;
  }
  return hosts.has(host);
}

function controlPlaneUrl(env = process.env) {
  const candidate = String((env && (env.AITHER_PORTAL_URL || env.AITHER_ELYSIUM_URL)) || "").trim();
  if (candidate && !namesMcpGateway(candidate, env)) {
    return candidate.replace(/\/+$/, "");
  }
  return DEFAULT_CONTROL_PLANE;
}

function genesisOverride(env = process.env) {
  for (const key of ["AITHER_GENESIS_URL", "AITHER_API_URL", "AITHER_GATEWAY_URL"]) {
    const explicit = String((env && env[key]) || "").trim();
    if (explicit && !namesMcpGateway(explicit, env)) {
      return explicit.replace(/\/+$/, "");
    }
  }
  return "";
}

function genesisApiBase(env = process.env) {
  return genesisOverride(env) || `${controlPlaneUrl(env)}${GENESIS_PROXY_PREFIX}`;
}

function genesisDataBase(env = process.env) {
  return genesisOverride(env) || `${controlPlaneUrl(env)}${GENESIS_BRIDGE_PREFIX}`;
}

module.exports = {
  DEFAULT_CONTROL_PLANE,
  GENESIS_PROXY_PREFIX,
  GENESIS_BRIDGE_PREFIX,
  MCP_GATEWAY_HOSTS,
  MCP_GATEWAY_LOCAL_PORT,
  namesMcpGateway,
  controlPlaneUrl,
  genesisOverride,
  genesisApiBase,
  genesisDataBase,
};
