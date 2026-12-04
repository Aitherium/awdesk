// DeskMouseHook.cs -- AitherOS low-level desktop + 3-Mode Held-Chord Mouse Hand hook.
//
// Modes (instant switch via M4+M5 chord, tray menu, Left Rail pill, or stdin `mode <browse|touchpad|off>`):
//   - "browse" (DEFAULT): ZERO plain single clicks stolen!
//       * Plain Left / Right / Middle / M4 / M5 clicks pass through 100% natively (links open in new tab,
//         M4/M5 Back/Forward work normally).
//       * Held-button + movement/wheel gestures give exact parity with awnix0 touchpad gestures:
//           - Hold Middle + Drag (>=16px)  -> 2-Finger Trackpad 2D Pan (HWHEEL + WHEEL)
//           - Hold Right  + Wheel          -> Horizontal Scroll (HWHEEL) anywhere (suppresses context menu)
//           - Hold M4     + Swipe L/R      -> Switch Virtual Desktop / App (Win+Ctrl+Left/Right)
//           - Hold M4     + Swipe Up/Down  -> Radial Constellation / Toggle MMO Hotbar
//           - Hold M4     + Wheel          -> Switch MMO Hotbar Category
//           - Hold M5     + Swipe U/D/L/R  -> Dictate / Vision Snip / Left Rail / awcopilot Sidecar
//           - Hold M5     + Wheel          -> Pinch-to-Zoom (Ctrl+Wheel)
//           - Hold M4+M5  (chord)          -> Cycle Mode (Browse -> Touchpad -> Off)
//   - "touchpad": everything in "browse", PLUS quick Middle-Click tap toggles Horizontal <-> Vertical
//       wheel scroll lock (Shift+Middle still opens link in new tab).
//   - "off": all mouse-hand chords disabled (only empty-desktop right-click -> fairy ring stays active).
//
// Hold Shift with any button at any time for instant native OS pass-through.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class DeskMouseHook
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;

    private const int VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_LEFT = 0x25;
    private const ushort VK_RIGHT = 0x27;

    private const int GA_ROOT = 2;
    private const uint LVM_HITTEST = 0x1000 + 18;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XDOWN = 0x0080;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint XBUTTON1 = 0x0001;
    private const uint XBUTTON2 = 0x0002;

    private static readonly IntPtr AITHER_EXTRA = new IntPtr(0x41495448);

    private const int DRAG_DEADZONE = 56;
    private const int PAN_DEADZONE = 16;
    private const int PAN_STEP_PX = 18;

    // 0 = off, 1 = browse (chords+drag only, native clicks!), 2 = touchpad (adds mid-click H/V toggle)
    private static volatile int _mode = 1;
    private static volatile bool _horizScrollLock = false;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LVHITTESTINFO { public POINT pt; public uint flags; public int iItem; public int iSubItem; public int iGroup; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, ref LVHITTESTINFO lParam);
    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private static readonly ConcurrentQueue<string> OutQueue = new ConcurrentQueue<string>();
    private static readonly ConcurrentQueue<Action> InputQueue = new ConcurrentQueue<Action>();
    private static readonly AutoResetEvent InputSignal = new AutoResetEvent(false);
    private static readonly object StatsLock = new object();
    private static long _rights, _qualifying, _calls;
    private static double _totalMs, _maxMs;

    private static bool _swallowRightUp;
    private static bool _midDown, _midUsed;
    private static POINT _midStart, _midLast;
    private static int _midAccX, _midAccY;

    private static bool _x1Down, _x1Used;
    private static POINT _x1Start;

    private static bool _x2Down, _x2Used;
    private static POINT _x2Start;

    private static bool _rDown, _rChorded;
    private static LowLevelMouseProc _proc;

    private static string ModeName(int m)
    {
        if (m == 2) return "touchpad";
        if (m == 1) return "browse";
        return "off";
    }

    private static void Emit(string line) { OutQueue.Enqueue(line); }

    private static void EnqueueInput(Action act)
    {
        InputQueue.Enqueue(act);
        InputSignal.Set();
    }

    private static void InputWorkerLoop()
    {
        while (true)
        {
            Action act;
            while (InputQueue.TryDequeue(out act))
            {
                try { act(); } catch { }
            }
            InputSignal.WaitOne(25);
        }
    }

    private static void SendMouseWheel(bool horizontal, int delta)
    {
        var inp = new INPUT[1];
        inp[0].type = INPUT_MOUSE;
        inp[0].u.mi.dwFlags = horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL;
        inp[0].u.mi.mouseData = unchecked((uint)delta);
        inp[0].u.mi.dwExtraInfo = AITHER_EXTRA;
        SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
    }

    private static void SendMouseClick(uint downFlag, uint upFlag, uint mouseData)
    {
        var inp = new INPUT[2];
        inp[0].type = INPUT_MOUSE;
        inp[0].u.mi.dwFlags = downFlag;
        inp[0].u.mi.mouseData = mouseData;
        inp[0].u.mi.dwExtraInfo = AITHER_EXTRA;
        inp[1].type = INPUT_MOUSE;
        inp[1].u.mi.dwFlags = upFlag;
        inp[1].u.mi.mouseData = mouseData;
        inp[1].u.mi.dwExtraInfo = AITHER_EXTRA;
        SendInput(2, inp, Marshal.SizeOf(typeof(INPUT)));
    }

    private static void SendCtrlWheel(int delta)
    {
        var inp = new INPUT[3];
        inp[0].type = INPUT_KEYBOARD;
        inp[0].u.ki.wVk = VK_CONTROL;
        inp[0].u.ki.dwExtraInfo = AITHER_EXTRA;

        inp[1].type = INPUT_MOUSE;
        inp[1].u.mi.dwFlags = MOUSEEVENTF_WHEEL;
        inp[1].u.mi.mouseData = unchecked((uint)delta);
        inp[1].u.mi.dwExtraInfo = AITHER_EXTRA;

        inp[2].type = INPUT_KEYBOARD;
        inp[2].u.ki.wVk = VK_CONTROL;
        inp[2].u.ki.dwFlags = KEYEVENTF_KEYUP;
        inp[2].u.ki.dwExtraInfo = AITHER_EXTRA;

        SendInput(3, inp, Marshal.SizeOf(typeof(INPUT)));
    }

    private static void SendKeyCombo(params ushort[] vks)
    {
        int n = vks.Length;
        var inp = new INPUT[n * 2];
        for (int i = 0; i < n; i++)
        {
            inp[i].type = INPUT_KEYBOARD;
            inp[i].u.ki.wVk = vks[i];
            inp[i].u.ki.dwExtraInfo = AITHER_EXTRA;
        }
        for (int i = 0; i < n; i++)
        {
            inp[n + i].type = INPUT_KEYBOARD;
            inp[n + i].u.ki.wVk = vks[n - 1 - i];
            inp[n + i].u.ki.dwFlags = KEYEVENTF_KEYUP;
            inp[n + i].u.ki.dwExtraInfo = AITHER_EXTRA;
        }
        SendInput((uint)inp.Length, inp, Marshal.SizeOf(typeof(INPUT)));
    }

    private static void FlushQueue()
    {
        string line;
        var stdout = Console.Out;
        while (OutQueue.TryDequeue(out line))
        {
            stdout.WriteLine(line);
        }
        stdout.Flush();
    }

    private static void WriterLoop()
    {
        var stdout = Console.Out;
        while (true)
        {
            string line;
            if (OutQueue.TryDequeue(out line))
            {
                stdout.WriteLine(line);
                stdout.Flush();
            }
            else
            {
                Thread.Sleep(5);
            }
        }
    }

    private static string ClassOf(IntPtr h)
    {
        if (h == IntPtr.Zero) return "";
        var sb = new StringBuilder(256);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private static bool ListViewHasIconAt(IntPtr listView, POINT screenPoint)
    {
        if (listView == IntPtr.Zero) return false;
        var client = screenPoint;
        if (!ScreenToClient(listView, ref client)) return false;
        var hit = new LVHITTESTINFO();
        hit.pt = client;
        SendMessage(listView, LVM_HITTEST, IntPtr.Zero, ref hit);
        return hit.iItem >= 0;
    }

    private static bool IsEmptyDesktop(POINT p)
    {
        IntPtr h = WindowFromPoint(p);
        if (h == IntPtr.Zero) return false;
        string cls = ClassOf(h);
        IntPtr root = GetAncestor(h, GA_ROOT);
        string rootCls = ClassOf(root);

        if (cls == "Progman" || cls == "WorkerW" || rootCls == "Progman" || rootCls == "WorkerW")
            return true;

        if (cls == "SysListView32") return !ListViewHasIconAt(h, p);

        if (cls == "SHELLDLL_DefView")
        {
            IntPtr listView = FindWindowEx(h, IntPtr.Zero, "SysListView32", null);
            return !ListViewHasIconAt(listView, p);
        }
        return false;
    }

    private static void SetMode(int nextMode)
    {
        _mode = nextMode;
        if (_mode != 2) _horizScrollLock = false;
        Emit("{\"type\":\"hand\",\"gesture\":\"mode\",\"mode\":\"" + ModeName(_mode) + "\",\"enabled\":" + (_mode > 0 ? "true" : "false") + "}");
    }

    private static void CycleMode()
    {
        // browse (1) -> touchpad (2) -> off (0) -> browse (1)
        int next = (_mode == 1) ? 2 : (_mode == 2 ? 0 : 1);
        SetMode(next);
    }

    private static void ToggleHorizAxis()
    {
        _horizScrollLock = !_horizScrollLock;
        Emit("{\"type\":\"hand\",\"gesture\":\"scroll_axis\",\"axis\":\"" + (_horizScrollLock ? "horizontal" : "vertical") + "\"}");
    }

    private static IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
            if (info.dwExtraInfo == AITHER_EXTRA)
            {
                return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
            }

            int msg = wParam.ToInt32();
            bool shift = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
            int mode = _mode;

            // --- Middle button ---
            // Browse mode: Middle-hold + drag = 2D Trackpad pan; plain tap replays native Middle-Click!
            // Touchpad mode: Middle-hold + drag = 2D pan; plain tap toggles Horizontal <-> Vertical scroll lock!
            if (msg == WM_MBUTTONDOWN && mode > 0 && !shift)
            {
                _midDown = true;
                _midUsed = false;
                _midStart = info.pt;
                _midLast = info.pt;
                _midAccX = 0;
                _midAccY = 0;
                return (IntPtr)1;
            }
            if (msg == WM_MBUTTONUP && _midDown)
            {
                _midDown = false;
                if (!_midUsed)
                {
                    if (mode == 2) ToggleHorizAxis();
                    else EnqueueInput(() => SendMouseClick(MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP, 0));
                }
                return (IntPtr)1;
            }

            // --- Mouse 4 & Mouse 5 ---
            // Hold M4+M5 together = Cycle Mode (Browse -> Touchpad -> Off)!
            // Hold M4 + Drag = 3F Swipe parity (Desktop L/R, Radial Up, Hotbar Down). Plain M4 tap -> native Back!
            // Hold M5 + Drag = 4F Swipe parity (Dictate Up, Snip Down, Left Rail Left, Copilot Right). Plain M5 tap -> native Forward!
            if (msg == WM_XBUTTONDOWN && mode > 0 && !shift)
            {
                int btn = (int)((info.mouseData >> 16) & 0xFFFF);
                if (btn == 1)
                {
                    _x1Down = true;
                    _x1Used = false;
                    _x1Start = info.pt;
                    if (_x2Down)
                    {
                        _x1Used = true;
                        _x2Used = true;
                        CycleMode();
                    }
                    return (IntPtr)1;
                }
                if (btn == 2)
                {
                    _x2Down = true;
                    _x2Used = false;
                    _x2Start = info.pt;
                    if (_x1Down)
                    {
                        _x1Used = true;
                        _x2Used = true;
                        CycleMode();
                    }
                    return (IntPtr)1;
                }
            }
            if (msg == WM_XBUTTONUP)
            {
                int btn = (int)((info.mouseData >> 16) & 0xFFFF);
                if (btn == 1 && _x1Down)
                {
                    _x1Down = false;
                    if (!_x1Used)
                    {
                        int dx = info.pt.X - _x1Start.X;
                        int dy = info.pt.Y - _x1Start.Y;
                        if (Math.Abs(dx) >= DRAG_DEADZONE && Math.Abs(dx) > Math.Abs(dy))
                        {
                            if (dx > 0)
                            {
                                EnqueueInput(() => SendKeyCombo(VK_LWIN, VK_CONTROL, VK_RIGHT));
                                Emit("{\"type\":\"hand\",\"gesture\":\"m4_right\"}");
                            }
                            else
                            {
                                EnqueueInput(() => SendKeyCombo(VK_LWIN, VK_CONTROL, VK_LEFT));
                                Emit("{\"type\":\"hand\",\"gesture\":\"m4_left\"}");
                            }
                        }
                        else if (Math.Abs(dy) >= DRAG_DEADZONE && Math.Abs(dy) >= Math.Abs(dx))
                        {
                            Emit("{\"type\":\"hand\",\"gesture\":\"" + (dy < 0 ? "m4_up" : "m4_down") + "\"}");
                        }
                        else
                        {
                            // Zero stolen single clicks: replay native OS Browser Back!
                            EnqueueInput(() => SendMouseClick(MOUSEEVENTF_XDOWN, MOUSEEVENTF_XUP, XBUTTON1));
                        }
                    }
                    return (IntPtr)1;
                }
                if (btn == 2 && _x2Down)
                {
                    _x2Down = false;
                    if (!_x2Used)
                    {
                        int dx = info.pt.X - _x2Start.X;
                        int dy = info.pt.Y - _x2Start.Y;
                        if (Math.Abs(dx) >= DRAG_DEADZONE && Math.Abs(dx) > Math.Abs(dy))
                        {
                            Emit("{\"type\":\"hand\",\"gesture\":\"" + (dx < 0 ? "m5_left" : "m5_right") + "\"}");
                        }
                        else if (Math.Abs(dy) >= DRAG_DEADZONE && Math.Abs(dy) >= Math.Abs(dx))
                        {
                            Emit("{\"type\":\"hand\",\"gesture\":\"" + (dy < 0 ? "m5_up" : "m5_down") + "\"}");
                        }
                        else
                        {
                            // Zero stolen single clicks: replay native OS Browser Forward!
                            EnqueueInput(() => SendMouseClick(MOUSEEVENTF_XDOWN, MOUSEEVENTF_XUP, XBUTTON2));
                        }
                    }
                    return (IntPtr)1;
                }
            }

            // --- Middle-Hold + Drag = 2-Finger Trackpad 2D Pan ---
            if (msg == WM_MOUSEMOVE && _midDown && mode > 0)
            {
                int dx = info.pt.X - _midLast.X;
                int dy = info.pt.Y - _midLast.Y;
                _midLast = info.pt;
                _midAccX += dx;
                _midAccY += dy;
                if (!_midUsed && (Math.Abs(info.pt.X - _midStart.X) >= PAN_DEADZONE || Math.Abs(info.pt.Y - _midStart.Y) >= PAN_DEADZONE))
                {
                    _midUsed = true;
                }
                if (_midUsed)
                {
                    if (Math.Abs(_midAccX) >= PAN_STEP_PX)
                    {
                        int ticks = _midAccX / PAN_STEP_PX;
                        _midAccX -= ticks * PAN_STEP_PX;
                        int hd = ticks * 120;
                        EnqueueInput(() => SendMouseWheel(true, hd));
                    }
                    if (Math.Abs(_midAccY) >= PAN_STEP_PX)
                    {
                        int ticks = _midAccY / PAN_STEP_PX;
                        _midAccY -= ticks * PAN_STEP_PX;
                        int vd = -ticks * 120;
                        EnqueueInput(() => SendMouseWheel(false, vd));
                    }
                }
                return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
            }

            // --- Wheel chords ---
            if (msg == WM_MOUSEWHEEL && mode > 0 && !shift)
            {
                int delta = (short)((info.mouseData >> 16) & 0xFFFF);
                if (delta != 0)
                {
                    if (_midDown)
                    {
                        _midUsed = true;
                        int hd = -delta;
                        EnqueueInput(() => SendMouseWheel(true, hd));
                        return (IntPtr)1;
                    }
                    if (_rDown)
                    {
                        // Right-Hold + Wheel = Horizontal Scroll anywhere (suppresses right-click menu on release!)
                        _rChorded = true;
                        int hd = -delta;
                        EnqueueInput(() => SendMouseWheel(true, hd));
                        return (IntPtr)1;
                    }
                    if (_x1Down)
                    {
                        _x1Used = true;
                        Emit("{\"type\":\"hand\",\"gesture\":\"m4_wheel\",\"delta\":" + (delta > 0 ? "-1" : "1") + "}");
                        return (IntPtr)1;
                    }
                    if (_x2Down)
                    {
                        _x2Used = true;
                        int zd = delta;
                        EnqueueInput(() => SendCtrlWheel(zd));
                        return (IntPtr)1;
                    }
                    if (mode == 2 && _horizScrollLock)
                    {
                        int hd = -delta;
                        EnqueueInput(() => SendMouseWheel(true, hd));
                        return (IntPtr)1;
                    }
                }
            }

            // --- Right-click: empty desktop -> fairy ring; chorded right-up -> swallow context menu ---
            if (msg == WM_RBUTTONUP)
            {
                bool wasChord = _rChorded;
                _rDown = false;
                _rChorded = false;
                if (_swallowRightUp)
                {
                    _swallowRightUp = false;
                    return (IntPtr)1;
                }
                if (wasChord)
                {
                    return (IntPtr)1;
                }
            }
            if (msg == WM_RBUTTONDOWN)
            {
                var watch = Stopwatch.StartNew();
                bool ours = !shift && IsEmptyDesktop(info.pt);
                watch.Stop();
                double ms = watch.Elapsed.TotalMilliseconds;
                lock (StatsLock)
                {
                    _rights++;
                    _calls++;
                    _totalMs += ms;
                    if (ms > _maxMs) _maxMs = ms;
                    if (ours) _qualifying++;
                }
                if (ours)
                {
                    _swallowRightUp = true;
                    Emit("{\"type\":\"right\",\"x\":" + info.pt.X + ",\"y\":" + info.pt.Y + "}");
                    return (IntPtr)1;
                }
                if (mode > 0 && !shift)
                {
                    _rDown = true;
                    _rChorded = false;
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static string StatsJson()
    {
        double avg, max; long rights, qualifying, calls;
        lock (StatsLock)
        {
            avg = _calls > 0 ? _totalMs / _calls : 0;
            max = _maxMs;
            rights = _rights;
            qualifying = _qualifying;
            calls = _calls;
        }
        double cpuMs = Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds;
        return "{\"type\":\"stats\",\"rights\":" + rights + ",\"qualifying\":" + qualifying
            + ",\"calls\":" + calls + ",\"mode\":\"" + ModeName(_mode) + "\""
            + ",\"axis\":\"" + (_horizScrollLock ? "horizontal" : "vertical") + "\""
            + ",\"avgMs\":" + avg.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
            + ",\"maxMs\":" + max.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
            + ",\"cpuMs\":" + cpuMs.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "}";
    }

    private static void StdinLoop(uint threadId)
    {
        try
        {
            string line;
            while ((line = Console.In.ReadLine()) != null)
            {
                string what = line.Trim().ToLowerInvariant();
                if (what == "stats") Emit(StatsJson());
                else if (what == "mode browse" || what == "hand on") SetMode(1);
                else if (what == "mode touchpad") SetMode(2);
                else if (what == "mode off" || what == "hand off") SetMode(0);
                else if (what == "mode cycle") CycleMode();
                else if (what == "axis toggle") ToggleHorizAxis();
                else if (what.StartsWith("probe "))
                {
                    string[] parts = what.Split(' ');
                    int px, py;
                    if (parts.Length >= 3 && int.TryParse(parts[1], out px) && int.TryParse(parts[2], out py))
                    {
                        var pt = new POINT(); pt.X = px; pt.Y = py;
                        IntPtr h = WindowFromPoint(pt);
                        string cls = ClassOf(h);
                        Emit("{\"type\":\"probe\",\"x\":" + px + ",\"y\":" + py
                            + ",\"class\":\"" + cls.Replace("\"", "'") + "\",\"empty\":" + (IsEmptyDesktop(pt) ? "true" : "false") + "}");
                    }
                    else Emit("{\"type\":\"error\",\"error\":\"probe needs x y\"}");
                }
                else if (what == "quit")
                {
                    PostThreadMessage(threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
                    return;
                }
            }
        }
        catch { }
    }

    private static int Main()
    {
        try
        {
            var writer = new Thread(WriterLoop);
            writer.IsBackground = true;
            writer.Start();

            var inputWorker = new Thread(InputWorkerLoop);
            inputWorker.IsBackground = true;
            inputWorker.Start();

            _proc = HookProc;
            IntPtr hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, IntPtr.Zero, 0);
            if (hook == IntPtr.Zero)
            {
                Emit("{\"type\":\"error\",\"error\":\"the mouse hook was refused\"}");
                FlushQueue();
                return 2;
            }
            uint mainThread = GetCurrentThreadId();
            var reader = new Thread(delegate() { StdinLoop(mainThread); });
            reader.IsBackground = true;
            reader.Start();
            Emit("{\"type\":\"ready\",\"mode\":\"browse\"}");
            MSG msg;
            while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            UnhookWindowsHookEx(hook);
            FlushQueue();
            return 0;
        }
        catch (Exception error)
        {
            Emit("{\"type\":\"error\",\"error\":\"" + error.Message.Replace("\\", "/").Replace("\"", "'") + "\"}");
            FlushQueue();
            return 1;
        }
    }
}
