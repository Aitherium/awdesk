"use strict";

const { contextBridge, ipcRenderer, webFrame } = require("electron");

const DESK_SESSION_IPC = "aither-shell:desk-session";

async function fetchDeskSession() {
  try {
    const res = await ipcRenderer.invoke(DESK_SESSION_IPC);
    return res && typeof res === "object" ? res : {};
  } catch {
    return {};
  }
}

contextBridge.exposeInMainWorld("aitherShell", {
  run: (cmd, arg) => ipcRenderer.send("aither-shell:run", { cmd: String(cmd || ""), arg }),
  deskSession: fetchDeskSession,
});

function installAwcopilotShim(deskSessionBridge) {
  const c = (window.chrome = window.chrome || {});
  const aitherDeskSession = async () => {
    try {
      const fn = typeof deskSessionBridge === "function"
        ? deskSessionBridge
        : (window.aitherShell && typeof window.aitherShell.deskSession === "function"
          ? window.aitherShell.deskSession
          : null);
      if (!fn) return {};
      const res = await fn();
      return res && typeof res === "object" ? res : {};
    } catch {
      return {};
    }
  };
  const fallbackIdentity = {
    getRedirectURL: (p) => "https://aitherium.com/callback/" + String(p || ""),
    launchWebAuthFlow: async () => "",
    aitherDeskSession,
  };
  if (!c.identity) {
    c.identity = fallbackIdentity;
  } else {
    try {
      if (typeof c.identity.getRedirectURL !== "function") {
        c.identity.getRedirectURL = fallbackIdentity.getRedirectURL;
      }
      if (typeof c.identity.launchWebAuthFlow !== "function") {
        c.identity.launchWebAuthFlow = fallbackIdentity.launchWebAuthFlow;
      }
      c.identity.aitherDeskSession = aitherDeskSession;
    } catch {
      try {
        c.identity = Object.assign({}, c.identity, { aitherDeskSession });
      } catch { /* ignore */ }
    }
  }
  if (!c.tabs) {
    c.tabs = {
      query: async () => [],
      create: async ({ url } = {}) => { if (url) window.open(url, "_blank"); return {}; },
      onActivated: { addListener() {}, removeListener() {} },
      onUpdated: { addListener() {}, removeListener() {} },
    };
  }
}

// Electron's partial MV3 extension runtime omits chrome.identity; install synchronously before sidepanel.html executes.
let installedSync = false;
if (typeof contextBridge.executeInMainWorld === "function") {
  try {
    contextBridge.executeInMainWorld({ func: installAwcopilotShim, args: [fetchDeskSession] });
    installedSync = true;
  } catch { /* fallback below */ }
}
if (!installedSync) {
  try {
    void webFrame.executeJavaScript(`(${installAwcopilotShim.toString()})();`);
  } catch { /* ignore */ }
}
