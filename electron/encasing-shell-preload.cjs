"use strict";

const { contextBridge, ipcRenderer } = require("electron");

contextBridge.exposeInMainWorld("aitherShell", {
  run: (cmd, arg) => ipcRenderer.send("aither-shell:run", { cmd: String(cmd || ""), arg }),
  ask: (prompt, speak) => ipcRenderer.invoke("aither-shell:ask", { prompt: String(prompt || ""), speak: Boolean(speak) }),
  dictateSubmit: (wavB64, aiPolish = true) => ipcRenderer.invoke("aither-shell:dictate-submit", { wavB64: String(wavB64 || ""), aiPolish: Boolean(aiPolish) }),
  getTelemetry: () => ipcRenderer.invoke("aither-shell:telemetry"),
  getVolume: (force = false) => ipcRenderer.invoke("aither-shell:volume", Boolean(force)),
  getPulse: () => ipcRenderer.invoke("aither-shell:pulse"),
  getInbox: () => ipcRenderer.invoke("aither-shell:inbox"),
  answerCard: (id, key) => ipcRenderer.invoke("aither-shell:answer-card", { id: String(id || ""), key: String(key || "") }),
  getExpeditions: () => ipcRenderer.invoke("aither-shell:expeditions"),
  getExpeditionDetail: (id) => ipcRenderer.invoke("aither-shell:expedition-detail", String(id || "")),
  expeditionGateRespond: (gateId, approved, note = "") => ipcRenderer.invoke("aither-shell:expedition-gate", { gateId: String(gateId || ""), approved: Boolean(approved), note: String(note || "") }),
  expeditionSteer: (id, instruction) => ipcRenderer.invoke("aither-shell:expedition-steer", { id: String(id || ""), instruction: String(instruction || "") }),
  expeditionAction: (id, action) => ipcRenderer.invoke("aither-shell:expedition-action", { id: String(id || ""), action: String(action || "") }),
  getInstalledApps: () => ipcRenderer.invoke("aither-shell:installed-apps"),
  getInputState: () => ipcRenderer.invoke("aither-shell:input-state"),
  listWindows: () => ipcRenderer.invoke("aither-shell:list-windows"),
  focusWindow: (hwnd) => ipcRenderer.invoke("aither-shell:focus-window", String(hwnd || "")),
  closeWindow: (hwnd) => ipcRenderer.invoke("aither-shell:close-window", String(hwnd || "")),
  loadNotes: () => ipcRenderer.invoke("aither-shell:notes-load"),
  saveNotes: (text) => ipcRenderer.invoke("aither-shell:notes-save", String(text || "")),
  getAvatarUrl: () => ipcRenderer.invoke("aither-shell:avatar-url"),
  getTheme: () => ipcRenderer.invoke("aither-shell:theme-get"),
  setTheme: (palette) => ipcRenderer.invoke("aither-shell:theme-set", palette || {}),
  onTheme: (cb) => ipcRenderer.on("aither-shell:theme", (_e, palette) => cb(palette)),
  onTab: (cb) => ipcRenderer.on("aither-shell:tab", (_e, tab) => cb(tab)),
  onDictateMode: (cb) => ipcRenderer.on("aither-shell:dictate-mode", (_e, mode) => cb(mode)),
  onBubble: (cb) => ipcRenderer.on("aither-shell:bubble", (_e, payload) => cb(payload)),
  onHotbarLayer: (cb) => ipcRenderer.on("aither-shell:hotbar-layer", (_e, layer) => cb(layer)),
});
