// DeskMouseHook.cs -- AitherOS native Windows Mouse Hand + Super/Alt+Space Parity Hook.
//
// Runs both WH_MOUSE_LL and WH_KEYBOARD_LL in one tiny .NET Framework helper (zero VS needed):
//   1. Empty-desktop right-click -> fairy ring.
//   2. 3-Mode Held-Chord Mouse Hand (Browse [default] | Touchpad | Off):
//      - M4 + M5 chord ALWAYS cycles mode (even when Off, so you never get stuck!).
//      - Plain clicks (Left / Right / Middle / M4 / M5) pass through natively in Browse mode.
//      - Held chords + movement mirror awnix0 touchpad gestures (Middle+Drag 2D pan,
//        Right+Wheel horizontal scroll, M4+Swipe L/R/U/D, M5+Swipe U/D/L/R, M5+Wheel zoom).
//   3. Windows Super / Super+Space / Alt+Space parity with awnix0 (controlled by awsettings):
//      - Bare Super (LWin/RWin) tap: suppresses Windows Start Menu cleanly via 0xE8 mask
//        without breaking Win+L / Win+E / Win+Arrow / Win+Shift+S / Win+Ctrl+Left/Right,
//        and emits `super_tap` (palette | radial | disabled | windows).
//      - Super+Space: suppresses language switcher & Start Menu, emits `super_space` (palette).
//      - Alt+Space: suppresses legacy Win32 window menu, emits `alt_space` (radial).
//      - Shift+Win or Ctrl+Esc still opens native Windows Start Menu anytime.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class DeskMouseHook
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;

    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;

    private const int VK_SHIFT = 0x10;
    private const int VK_CTRL_I = 0x11;
    private const int VK_ALT_I = 0x12;
    private const int VK_XBUTTON1_I = 0x05;
    private const int VK_XBUTTON2_I = 0x06;
    private const uint VK_SPACE = 0x20;
    private const uint VK_LWIN_U = 0x5B;
    private const uint VK_RWIN_U = 0x5C;
    private const ushort VK_MASK_NONE = 0xE8; // unassigned VK: cancels Windows Start Menu cleanly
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

    // 0 = off, 1 = browse, 2 = touchpad
    private static volatile int _mode = 1;
    private static volatile bool _horizScrollLock = false;

    // Keyboard parity settings (synced from awsettings / ~/.aither/input-bindings.json)
    private static volatile string _superAction = "palette";      // palette | radial | disabled | windows
    private static volatile string _superSpaceAction = "palette"; // palette | radial | off
    private static volatile string _altSpaceAction = "radial";    // radial | palette | off

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LVHITTESTINFO { public POINT pt; public uint flags; public int iItem; public int iSubItem; public int iGroup; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo;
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

    private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);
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

    private static bool _x1Down, _x1Used, _x1SwallowUp;
    private static POINT _x1Start;

    private static bool _x2Down, _x2Used, _x2SwallowUp;
    private static POINT _x2Start;

    private static bool _rDown, _rChorded;

    // Keyboard hook state
    private static bool _lwinDown, _rwinDown, _winChorded, _winShiftAtDown;
    private static bool _swallowSpaceUp;

    private static LowLevelHookProc _mouseProc;
    private static LowLevelHookProc _kbdProc;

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

    private static void SendMaskKeySync()
    {
        // Must happen synchronously before LWin/RWin UP reaches Explorer so Start Menu never triggers.
        var inp = new INPUT[2];
        inp[0].type = INPUT_KEYBOARD;
        inp[0].u.ki.wVk = VK_MASK_NONE;
        inp[0].u.ki.dwExtraInfo = AITHER_EXTRA;
        inp[1].type = INPUT_KEYBOARD;
        inp[1].u.ki.wVk = VK_MASK_NONE;
        inp[1].u.ki.dwFlags = KEYEVENTF_KEYUP;
        inp[1].u.ki.dwExtraInfo = AITHER_EXTRA;
        SendInput(2, inp, Marshal.SizeOf(typeof(INPUT)));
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
        while (OutQueue.TryDequeue(out line)) stdout.WriteLine(line);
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
            else Thread.Sleep(5);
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
        if (cls == "Progman" || cls == "WorkerW" || rootCls == "Progman" || rootCls == "WorkerW") return true;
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
        int next = (_mode == 1) ? 2 : (_mode == 2 ? 0 : 1);
        SetMode(next);
    }

    private static void ToggleHorizAxis()
    {
        _horizScrollLock = !_horizScrollLock;
        Emit("{\"type\":\"hand\",\"gesture\":\"scroll_axis\",\"axis\":\"" + (_horizScrollLock ? "horizontal" : "vertical") + "\"}");
    }

    // ------------------------------------------------------------------------
    // WH_KEYBOARD_LL: Super tap suppression/rebind + Super+Space + Alt+Space
    // ------------------------------------------------------------------------
    private static IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var kb = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
            if (kb.dwExtraInfo == AITHER_EXTRA)
            {
                return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
            }

            int msg = wParam.ToInt32();
            bool isDown = (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN);
            bool isUp = (msg == WM_KEYUP || msg == WM_SYSKEYUP);
            uint vk = kb.vkCode;
            bool shift = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
            bool ctrl = (GetAsyncKeyState(VK_CTRL_I) & 0x8000) != 0;
            bool alt = (GetAsyncKeyState(VK_ALT_I) & 0x8000) != 0 || ((kb.flags & 0x20) != 0);

            if (vk == VK_LWIN_U || vk == VK_RWIN_U)
            {
                if (isDown)
                {
                    if (vk == VK_LWIN_U)
                    {
                        if (!_lwinDown) { _lwinDown = true; _winChorded = false; _winShiftAtDown = shift; }
                    }
                    else
                    {
                        if (!_rwinDown) { _rwinDown = true; _winChorded = false; _winShiftAtDown = shift; }
                    }
                }
                else if (isUp)
                {
                    bool wasDown = (vk == VK_LWIN_U) ? _lwinDown : _rwinDown;
                    if (vk == VK_LWIN_U) _lwinDown = false; else _rwinDown = false;
                    bool anyWin = _lwinDown || _rwinDown;
                    string sa = _superAction;
                    if (wasDown && !anyWin && !_winChorded && !_winShiftAtDown && !shift && !ctrl && !alt && sa != "windows")
                    {
                        // Mask key prevents Windows 11 Start Menu while keeping Win+L/E/Arrow chords intact!
                        SendMaskKeySync();
                        Emit("{\"type\":\"key\",\"combo\":\"super_tap\",\"action\":\"" + sa + "\"}");
                    }
                }
                return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
            }

            bool winHeld = _lwinDown || _rwinDown;

            if (vk == VK_SPACE)
            {
                if (isUp && _swallowSpaceUp)
                {
                    _swallowSpaceUp = false;
                    return (IntPtr)1;
                }
                if (isDown)
                {
                    if (winHeld && _superSpaceAction != "off")
                    {
                        _winChorded = true;
                        _swallowSpaceUp = true;
                        SendMaskKeySync();
                        Emit("{\"type\":\"key\",\"combo\":\"super_space\",\"action\":\"" + _superSpaceAction + "\"}");
                        return (IntPtr)1;
                    }
                    if (alt && !ctrl && !winHeld && _altSpaceAction != "off")
                    {
                        _swallowSpaceUp = true;
                        // Mask Alt so legacy Win32 window system menu never pops up on Alt release
                        SendMaskKeySync();
                        Emit("{\"type\":\"key\",\"combo\":\"alt_space\",\"action\":\"" + _altSpaceAction + "\"}");
                        return (IntPtr)1;
                    }
                }
            }

            if (isDown && winHeld && vk != VK_MASK_NONE)
            {
                _winChorded = true;
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    // ------------------------------------------------------------------------
    // WH_MOUSE_LL: Empty desktop right-click + 3-mode Held-Chord Mouse Hand
    // ------------------------------------------------------------------------
    private static IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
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

            // --- ALWAYS detect M4 + M5 chord (even in OFF mode!) so mode switching never locks out ---
            if (msg == WM_XBUTTONDOWN && !shift)
            {
                int btn = (int)((info.mouseData >> 16) & 0xFFFF);
                if (mode == 0)
                {
                    // In OFF mode, only intercept if the OTHER thumb button is already physically held!
                    bool otherHeld = (btn == 1)
                        ? ((GetAsyncKeyState(VK_XBUTTON2_I) & 0x8000) != 0)
                        : (btn == 2 && (GetAsyncKeyState(VK_XBUTTON1_I) & 0x8000) != 0);
                    if (otherHeld)
                    {
                        if (btn == 1) _x1SwallowUp = true; else _x2SwallowUp = true;
                        CycleMode();
                        return (IntPtr)1;
                    }
                    return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                }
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
                if (btn == 1 && _x1SwallowUp) { _x1SwallowUp = false; return (IntPtr)1; }
                if (btn == 2 && _x2SwallowUp) { _x2SwallowUp = false; return (IntPtr)1; }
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
                            EnqueueInput(() => SendMouseClick(MOUSEEVENTF_XDOWN, MOUSEEVENTF_XUP, XBUTTON2));
                        }
                    }
                    return (IntPtr)1;
                }
            }

            // --- Middle button ---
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

            // --- Right-click ---
            if (msg == WM_RBUTTONUP)
            {
                bool wasChord = _rChorded;
                _rDown = false;
                _rChorded = false;
                if (_swallowRightUp) { _swallowRightUp = false; return (IntPtr)1; }
                if (wasChord) return (IntPtr)1;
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
            + ",\"super\":\"" + _superAction + "\",\"super_space\":\"" + _superSpaceAction
            + "\",\"alt_space\":\"" + _altSpaceAction + "\""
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
                else if (what.StartsWith("super "))
                {
                    string v = what.Substring(6).Trim();
                    if (v == "palette" || v == "radial" || v == "disabled" || v == "windows") _superAction = v;
                }
                else if (what.StartsWith("super_space "))
                {
                    string v = what.Substring(12).Trim();
                    if (v == "palette" || v == "radial" || v == "off") _superSpaceAction = v;
                }
                else if (what.StartsWith("alt_space "))
                {
                    string v = what.Substring(10).Trim();
                    if (v == "radial" || v == "palette" || v == "off") _altSpaceAction = v;
                }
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

            _mouseProc = MouseHookProc;
            _kbdProc = KeyboardHookProc;
            IntPtr mHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, IntPtr.Zero, 0);
            if (mHook == IntPtr.Zero)
            {
                Emit("{\"type\":\"error\",\"error\":\"the mouse hook was refused\"}");
                FlushQueue();
                return 2;
            }
            IntPtr kHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbdProc, IntPtr.Zero, 0);
            uint mainThread = GetCurrentThreadId();
            var reader = new Thread(delegate() { StdinLoop(mainThread); });
            reader.IsBackground = true;
            reader.Start();
            Emit("{\"type\":\"ready\",\"mode\":\"browse\",\"keyboard\":" + (kHook != IntPtr.Zero ? "true" : "false") + "}");
            MSG msg;
            while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            if (kHook != IntPtr.Zero) UnhookWindowsHookEx(kHook);
            UnhookWindowsHookEx(mHook);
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
