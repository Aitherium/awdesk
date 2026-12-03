"use strict";

const { contextBridge, ipcRenderer } = require("electron");

contextBridge.exposeInMainWorld("aitherShell", {
  run: (cmd, arg) => ipcRenderer.send("aither-shell:run", { cmd: String(cmd || ""), arg }),
  ask: (prompt, speak) => ipcRenderer.invoke("aither-shell:ask", { prompt: String(prompt || ""), speak: Boolean(speak) }),
  getTelemetry: () => ipcRenderer.invoke("aither-shell:telemetry"),
  getPulse: () => ipcRenderer.invoke("aither-shell:pulse"),
  getInbox: () => ipcRenderer.invoke("aither-shell:inbox"),
  loadNotes: () => ipcRenderer.invoke("aither-shell:notes-load"),
  saveNotes: (text) => ipcRenderer.invoke("aither-shell:notes-save", String(text || "")),
  getAvatarUrl: () => ipcRenderer.invoke("aither-shell:avatar-url"),
  getTheme: () => ipcRenderer.invoke("aither-shell:theme-get"),
  setTheme: (palette) => ipcRenderer.invoke("aither-shell:theme-set", palette || {}),
  onTheme: (cb) => ipcRenderer.on("aither-shell:theme", (_e, palette) => cb(palette)),
  onTab: (cb) => ipcRenderer.on("aither-shell:tab", (_e, tab) => cb(tab)),
});
