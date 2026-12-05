"use strict";

const { contextBridge, ipcRenderer, webFrame } = require("electron");

// Electron's partial MV3 extension runtime omits chrome.identity; shim it before sidepanel.html executes.
try {
  void webFrame.executeJavaScript(`(() => {
    window.chrome = window.chrome || {};
    if (!window.chrome.identity) {
      window.chrome.identity = {
        getRedirectURL: (p) => "https://aitherium.com/callback/" + String(p || ""),
        launchWebAuthFlow: async () => "",
      };
    }
    if (!window.chrome.tabs) {
      window.chrome.tabs = {
        query: async () => [],
        create: async ({ url } = {}) => { if (url) window.open(url, "_blank"); return {}; },
        onActivated: { addListener() {}, removeListener() {} },
        onUpdated: { addListener() {}, removeListener() {} },
      };
    }
  })();`);
} catch { /* ignore */ }

contextBridge.exposeInMainWorld("aitherShell", {
  run: (cmd, arg) => ipcRenderer.send("aither-shell:run", { cmd: String(cmd || ""), arg }),
});
