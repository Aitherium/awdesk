"use strict";

/**
 * win-appbar.cjs — Native Windows 11 AppBar work-area reservation (SHAppBarMessage).
 *
 * Registers borderless Electron BrowserWindows on the left (ABE_LEFT = 0) and/or
 * right (ABE_RIGHT = 2) monitor edges so Windows DWM / Explorer / Maximize / Snap
 * automatically frames every native Windows application (Chrome, VS Code, Antigravity,
 * Terminal, Games) inside the center viewport with ZERO overlap.
 *
 * Unregisters cleanly via ABM_REMOVE on toggle-off, window close, or process exit.
 * Safe no-op on non-win32 platforms; injectable spawnImpl for unit tests.
 */

const { spawn } = require("node:child_process");
const readline = require("node:readline");

const ABE_LEFT = 0;
const ABE_TOP = 1;
const ABE_RIGHT = 2;
const ABE_BOTTOM = 3;

const PS_APPBAR_HELPER = `
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class AitherAppBar {
    public const uint ABM_NEW = 0x00000000;
    public const uint ABM_REMOVE = 0x00000001;
    public const uint ABM_QUERYPOS = 0x00000002;
    public const uint ABM_SETPOS = 0x00000003;
    public const uint ABM_WINDOWPOSCHANGED = 0x00000009;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct APPBARDATA {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public int lParam;
    }

    [DllImport("shell32.dll", CallingConvention = CallingConvention.StdCall)]
    public static extern uint SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

    public static string Register(long hwndVal, uint edge, int left, int top, int right, int bottom) {
        APPBARDATA abd = new APPBARDATA();
        abd.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
        abd.hWnd = new IntPtr(hwndVal);
        abd.uCallbackMessage = 0x0400 + 88;
        abd.uEdge = edge;
        abd.rc = new RECT { left = left, top = top, right = right, bottom = bottom };
        SHAppBarMessage(ABM_NEW, ref abd);
        SHAppBarMessage(ABM_QUERYPOS, ref abd);
        int w = right - left;
        int h = bottom - top;
        if (edge == 0) abd.rc.right = abd.rc.left + w;
        else if (edge == 2) abd.rc.left = abd.rc.right - w;
        else if (edge == 1) abd.rc.bottom = abd.rc.top + h;
        else if (edge == 3) abd.rc.top = abd.rc.bottom - h;
        SHAppBarMessage(ABM_SETPOS, ref abd);
        MoveWindow(abd.hWnd, abd.rc.left, abd.rc.top, abd.rc.right - abd.rc.left, abd.rc.bottom - abd.rc.top, true);
        return abd.rc.left + "," + abd.rc.top + "," + abd.rc.right + "," + abd.rc.bottom;
    }

    public static void Unregister(long hwndVal) {
        APPBARDATA abd = new APPBARDATA();
        abd.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
        abd.hWnd = new IntPtr(hwndVal);
        SHAppBarMessage(ABM_REMOVE, ref abd);
    }
}
"@

$registered = New-Object 'System.Collections.Generic.HashSet[long]'
[Console]::Out.WriteLine("READY")
[Console]::Out.Flush()

try {
    while ($true) {
        $line = [Console]::In.ReadLine()
        if ($null -eq $line) { break }
        $parts = $line.Trim().Split(' ')
        if ($parts.Length -eq 0 -or [string]::IsNullOrWhiteSpace($parts[0])) { continue }
        $cmd = $parts[0]
        try {
            if ($cmd -eq "REG" -and $parts.Length -ge 7) {
                $h = [long]$parts[1]
                $e = [uint32]$parts[2]
                $l = [int]$parts[3]; $t = [int]$parts[4]; $r = [int]$parts[5]; $b = [int]$parts[6]
                $rect = [AitherAppBar]::Register($h, $e, $l, $t, $r, $b)
                [void]$registered.Add($h)
                [Console]::Out.WriteLine("OK $rect")
            } elseif ($cmd -eq "UNREG" -and $parts.Length -ge 2) {
                $h = [long]$parts[1]
                [AitherAppBar]::Unregister($h)
                [void]$registered.Remove($h)
                [Console]::Out.WriteLine("OK")
            } elseif ($cmd -eq "QUIT") {
                break
            } else {
                [Console]::Out.WriteLine("ERR bad_cmd")
            }
        } catch {
            [Console]::Out.WriteLine("ERR " + ($_.Exception.Message -replace "[\\r\\n]+", " "))
        }
        [Console]::Out.Flush()
    }
} finally {
    foreach ($h in $registered) {
        try { [AitherAppBar]::Unregister($h) } catch {}
    }
}
`;

function hwndFromBuffer(buf) {
  if (!Buffer.isBuffer(buf) || buf.length < 4) return null;
  if (buf.length >= 8) {
    return buf.readBigUInt64LE(0).toString(10);
  }
  return String(buf.readUInt32LE(0));
}

function createWinAppBar({ platform = process.platform, spawnImpl = spawn } = {}) {
  let child = null;
  let readyPromise = null;
  let waiters = [];
  const registered = new Set();

  function ensureStarted() {
    if (platform !== "win32") return Promise.resolve(false);
    if (readyPromise) return readyPromise;
    readyPromise = new Promise((resolve) => {
      try {
        const b64 = Buffer.from(PS_APPBAR_HELPER, "utf16le").toString("base64");
        child = spawnImpl(
          "powershell.exe",
          ["-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-EncodedCommand", b64],
          { stdio: ["pipe", "pipe", "pipe"], windowsHide: true },
        );
        const rl = readline.createInterface({ input: child.stdout });
        let settled = false;
        rl.on("line", (line) => {
          const s = String(line || "").trim();
          if (!settled && s === "READY") {
            settled = true;
            resolve(true);
            return;
          }
          const next = waiters.shift();
          if (next) next(s);
        });
        child.on("exit", () => {
          child = null;
          readyPromise = null;
          registered.clear();
          while (waiters.length) {
            const w = waiters.shift();
            if (w) w("ERR exited");
          }
          if (!settled) {
            settled = true;
            resolve(false);
          }
        });
        child.on("error", () => {
          child = null;
          readyPromise = null;
          if (!settled) {
            settled = true;
            resolve(false);
          }
        });
      } catch {
        resolve(false);
      }
    });
    return readyPromise;
  }

  async function send(cmdLine) {
    const ok = await ensureStarted();
    if (!ok || !child || !child.stdin) return { ok: false, raw: "unavailable" };
    return new Promise((resolve) => {
      const timer = setTimeout(() => resolve({ ok: false, raw: "timeout" }), 3000);
      waiters.push((line) => {
        clearTimeout(timer);
        resolve({ ok: line.startsWith("OK"), raw: line });
      });
      try {
        child.stdin.write(cmdLine + "\n");
      } catch {
        clearTimeout(timer);
        resolve({ ok: false, raw: "write_failed" });
      }
    });
  }

  async function registerWindow(win, { edge, left, top, right, bottom }) {
    if (platform !== "win32" || !win || win.isDestroyed?.()) return { ok: false, reason: "unsupported" };
    const hwnd = hwndFromBuffer(win.getNativeWindowHandle());
    if (!hwnd) return { ok: false, reason: "no_hwnd" };
    const res = await send(
      `REG ${hwnd} ${edge} ${Math.round(left)} ${Math.round(top)} ${Math.round(right)} ${Math.round(bottom)}`,
    );
    if (res.ok) registered.add(hwnd);
    return { ...res, hwnd };
  }

  async function unregisterWindow(win) {
    if (platform !== "win32" || !win || win.isDestroyed?.()) return { ok: true };
    const hwnd = hwndFromBuffer(win.getNativeWindowHandle());
    if (!hwnd || !registered.has(hwnd)) return { ok: true };
    registered.delete(hwnd);
    return send(`UNREG ${hwnd}`);
  }

  async function unregisterAll() {
    if (!child) return;
    for (const hwnd of Array.from(registered)) {
      await send(`UNREG ${hwnd}`);
      registered.delete(hwnd);
    }
    try {
      child.stdin?.write("QUIT\n");
    } catch { /* ignore */ }
  }

  return {
    ABE_LEFT,
    ABE_TOP,
    ABE_RIGHT,
    ABE_BOTTOM,
    hwndFromBuffer,
    registerWindow,
    unregisterWindow,
    unregisterAll,
    isSupported: () => platform === "win32",
  };
}

module.exports = {
  ABE_LEFT,
  ABE_TOP,
  ABE_RIGHT,
  ABE_BOTTOM,
  hwndFromBuffer,
  createWinAppBar,
};
