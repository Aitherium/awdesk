// DeskMouseHook.cs -- AitherOS native Windows Touchpad-on-Mouse (2F/3F/4F Chords + Super+Mouse)
// + Super/Super+Space/Alt+Space awnix0 parity hook.
//
// Finger-Count Chord Grammar (100% parity with awnix-gestures; ZERO single-click steals in BROWSE):
//   - 1 Finger (plain L/R/M/M4/M5): native Windows clicks (except empty-desktop Right -> fairy ring).
//   - 2 Fingers (hold Left + Right):
//       Swipe L/R     -> Switch Apps (Alt+Tab / Alt+Shift+Tab)
//       Wheel         -> In-App Zoom (Ctrl+Wheel, 2F pinch parity)
//       Super+2F L/R  -> Snap Left / Right Half (Win+Left / Win+Right)
//       Super+2F U/D  -> Maximize / Restore (Win+Up / Win+Down)
//       Super+2F Wheel-> Master Volume Up / Down
//   - 3 Fingers (hold Left + Right + Middle):
//       Swipe L/R     -> Switch Virtual Desktop (Win+Ctrl+Left/Right)
//       Swipe U/D     -> Full Screen / Restore-Minimize (Win+Up / Win+Down)
//       Wheel         -> Step 2D MMO Hotbar Category
//       Hold (>=420ms)-> Voice Dictate / Talk
//       Super+3F Up   -> Vision / Freeze-Frame Snip
//       Super+3F Hold -> Voice Dictate
//   - 4 Fingers (hold Left + Right + Middle + Mouse 4):
//       Swipe Up/Down -> Radial Constellation / Toggle 2D MMO Hotbar
//       Swipe L/R     -> Toggle Left Rail Auto-Hide / Toggle awcopilot Sidecar
//       Super+4F Down -> Toggle Encasing Shell <-> Plain Windows Desktop
//       Super+4F L/R  -> Cycle 2D MMO Hotbar Categories
//   - Super + 1F Mouse (Hyprland parity):
//       Super + Left-Drag  -> Smooth Move Window under cursor (from anywhere in window!)
//       Super + Right-Drag -> Smooth Resize Window under cursor
//       Super + Wheel      -> Switch Virtual Desktop (Win+Ctrl+Left/Right)
//   - Mode Switch: Press M4 + M5 together anytime -> cycles BROWSE -> TOUCHPAD -> OFF -> BROWSE.
//       TOUCHPAD mode adds Middle-Click tap -> Horizontal <-> Vertical wheel scroll lock.
//   - Keyboard Parity (synced from awsettings):
//       Bare Super tap -> Command Palette (cancels Windows Start Menu via 0xE8; Shift+Win = Start)
//       Super + Space  -> Command Palette | Alt + Space -> Radial Constellation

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
    private const int VK_CTRL_I = 0x11;
    private const int VK_ALT_I = 0x12;
    private const int VK_XBUTTON1_I = 0x05;
    private const int VK_XBUTTON2_I = 0x06;
    private const uint VK_SPACE = 0x20;
    private const uint VK_LWIN_U = 0x5B;
    private const uint VK_RWIN_U = 0x5C;
    private const ushort VK_MASK_NONE = 0xE8;
    private const ushort VK_TAB = 0x09;
    private const ushort VK_SHIFT_U = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_LEFT = 0x25;
    private const ushort VK_UP = 0x26;
    private const ushort VK_RIGHT = 0x27;
    private const ushort VK_DOWN = 0x28;
    private const ushort VK_VOLUME_DOWN = 0xAE;
    private const ushort VK_VOLUME_UP = 0xAF;

    private const int GA_ROOT = 2;
    private const uint LVM_HITTEST = 0x1000 + 18;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;

    private static readonly IntPtr AITHER_EXTRA = new IntPtr(0x41495448);

    private const int SWIPE_THRESHOLD = 58;
    private const int HOLD_MS = 420;
    private const int PAN_DEADZONE = 16;
    private const int PAN_STEP_PX = 18;

    // 0 = off, 1 = browse, 2 = touchpad
    private static volatile int _mode = 1;
    private static volatile bool _horizScrollLock = false;

    private static volatile string _superAction = "palette";
    private static volatile string _superSpaceAction = "palette";
    private static volatile string _altSpaceAction = "radial";

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int L, T, R, B; }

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
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);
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

    // Physical button state on hook thread
    private static bool _lDown, _rDown, _mDown, _x1Down, _x2Down;
    private static bool _swallowLUp, _swallowRUp, _swallowMUp, _swallowX1Up, _swallowX2Up;

    // Multi-finger chord state (2F = L+R, 3F = L+R+M, 4F = L+R+M+M4)
    private static bool _chordActive, _chordWheelUsed, _chordSuper;
    private static int _chordMaxFingers;
    private static POINT _chordStart;
    private static long _chordStartTick;

    // Middle-button pan / touchpad tap state (when NOT part of L+R chord)
    private static bool _midPanMode, _midPanUsed;
    private static POINT _midStart, _midLast;
    private static int _midAccX, _midAccY;

    // Right+Wheel quick horizontal scroll (when NOT in L+R chord)
    private static bool _rWheelUsed;

    // Super + 1F window move / resize (Hyprland parity)
    private static int _superDragKind; // 0=none, 1=move (Super+L), 2=resize (Super+R)
    private static IntPtr _superDragHwnd;
    private static POINT _superDragStartPt;
    private static RECT _superDragStartRect;

    // Keyboard hook state
    private static bool _lwinDown, _rwinDown, _winChorded, _winShiftAtDown, _swallowSpaceUp;

    private static LowLevelHookProc _mouseProc;
    private static LowLevelHookProc _kbdProc;

    private static string ModeName(int m) { return m == 2 ? "touchpad" : (m == 1 ? "browse" : "off"); }
    private static void Emit(string line) { OutQueue.Enqueue(line); }
    private static void EnqueueInput(Action act) { InputQueue.Enqueue(act); InputSignal.Set(); }

    private static void InputWorkerLoop()
    {
        while (true)
        {
            Action act;
            while (InputQueue.TryDequeue(out act)) { try { act(); } catch { } }
            InputSignal.WaitOne(25);
        }
    }

    private static void SendMaskKeySync()
    {
        var inp = new INPUT[2];
        inp[0].type = INPUT_KEYBOARD; inp[0].u.ki.wVk = VK_MASK_NONE; inp[0].u.ki.dwExtraInfo = AITHER_EXTRA;
        inp[1].type = INPUT_KEYBOARD; inp[1].u.ki.wVk = VK_MASK_NONE; inp[1].u.ki.dwFlags = KEYEVENTF_KEYUP; inp[1].u.ki.dwExtraInfo = AITHER_EXTRA;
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
        inp[0].type = INPUT_MOUSE; inp[0].u.mi.dwFlags = downFlag; inp[0].u.mi.mouseData = mouseData; inp[0].u.mi.dwExtraInfo = AITHER_EXTRA;
        inp[1].type = INPUT_MOUSE; inp[1].u.mi.dwFlags = upFlag; inp[1].u.mi.mouseData = mouseData; inp[1].u.mi.dwExtraInfo = AITHER_EXTRA;
        SendInput(2, inp, Marshal.SizeOf(typeof(INPUT)));
    }

    private static void SendCtrlWheel(int delta)
    {
        var inp = new INPUT[3];
        inp[0].type = INPUT_KEYBOARD; inp[0].u.ki.wVk = VK_CONTROL; inp[0].u.ki.dwExtraInfo = AITHER_EXTRA;
        inp[1].type = INPUT_MOUSE; inp[1].u.mi.dwFlags = MOUSEEVENTF_WHEEL; inp[1].u.mi.mouseData = unchecked((uint)delta); inp[1].u.mi.dwExtraInfo = AITHER_EXTRA;
        inp[2].type = INPUT_KEYBOARD; inp[2].u.ki.wVk = VK_CONTROL; inp[2].u.ki.dwFlags = KEYEVENTF_KEYUP; inp[2].u.ki.dwExtraInfo = AITHER_EXTRA;
        SendInput(3, inp, Marshal.SizeOf(typeof(INPUT)));
    }

    private static void SendKeyCombo(params ushort[] vks)
    {
        int n = vks.Length;
        var inp = new INPUT[n * 2];
        for (int i = 0; i < n; i++) { inp[i].type = INPUT_KEYBOARD; inp[i].u.ki.wVk = vks[i]; inp[i].u.ki.dwExtraInfo = AITHER_EXTRA; }
        for (int i = 0; i < n; i++) { inp[n + i].type = INPUT_KEYBOARD; inp[n + i].u.ki.wVk = vks[n - 1 - i]; inp[n + i].u.ki.dwFlags = KEYEVENTF_KEYUP; inp[n + i].u.ki.dwExtraInfo = AITHER_EXTRA; }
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
            if (OutQueue.TryDequeue(out line)) { stdout.WriteLine(line); stdout.Flush(); }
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
        var hit = new LVHITTESTINFO(); hit.pt = client;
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

    private static IntPtr DraggableWindowAt(POINT p)
    {
        IntPtr h = WindowFromPoint(p);
        if (h == IntPtr.Zero) return IntPtr.Zero;
        IntPtr root = GetAncestor(h, GA_ROOT);
        if (root == IntPtr.Zero) return IntPtr.Zero;
        string cls = ClassOf(root);
        if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd") return IntPtr.Zero;
        return root;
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

    private static void BeginOrUpgradeChord(int fingers, POINT pt)
    {
        _superDragKind = 0;
        _midPanMode = false;
        if (!_chordActive)
        {
            _chordActive = true;
            _chordWheelUsed = false;
            _chordSuper = _lwinDown || _rwinDown;
            if (_chordSuper) { _winChorded = true; SendMaskKeySync(); }
            _chordMaxFingers = fingers;
            _chordStart = pt;
            _chordStartTick = Environment.TickCount;
        }
        else if (fingers > _chordMaxFingers)
        {
            _chordMaxFingers = fingers;
            if (_lwinDown || _rwinDown) { _chordSuper = true; _winChorded = true; }
        }
    }

    private static void FinishChordIfDone(POINT pt)
    {
        if (!_chordActive) return;
        // Wait until core L+R pair is released
        if (_lDown || _rDown) return;
        int fingers = _chordMaxFingers;
        bool sup = _chordSuper;
        bool wheelUsed = _chordWheelUsed;
        int dx = pt.X - _chordStart.X;
        int dy = pt.Y - _chordStart.Y;
        int durMs = unchecked(Environment.TickCount - (int)_chordStartTick);

        _chordActive = false;
        _chordMaxFingers = 0;
        _chordWheelUsed = false;
        _chordSuper = false;

        if (wheelUsed) return;

        string dir = "";
        if (Math.Abs(dx) >= SWIPE_THRESHOLD && Math.Abs(dx) >= Math.Abs(dy))
            dir = dx > 0 ? "right" : "left";
        else if (Math.Abs(dy) >= SWIPE_THRESHOLD && Math.Abs(dy) > Math.Abs(dx))
            dir = dy < 0 ? "up" : "down";
        else if (durMs >= HOLD_MS)
            dir = "hold";
        else
            return;

        string prefix = sup ? "super_" : "";
        string gest = prefix + fingers + "f_" + dir;

        // Native OS keystrokes for zero-latency window/desktop/app actions (awnix0 parity)
        if (!sup && fingers == 2)
        {
            if (dir == "right") EnqueueInput(() => SendKeyCombo(VK_MENU, VK_TAB));
            else if (dir == "left") EnqueueInput(() => SendKeyCombo(VK_MENU, VK_SHIFT_U, VK_TAB));
        }
        else if (sup && fingers == 2)
        {
            if (dir == "left") EnqueueInput(() => SendKeyCombo(VK_LWIN, VK_LEFT));
            else if (dir == "right") EnqueueInput(() => SendKeyCombo(VK_LWIN, VK_RIGHT));
            else if (dir == "up") EnqueueInput(() => SendKeyCombo(VK_LWIN, VK_UP));
            else if (dir == "down") EnqueueInput(() => SendKeyCombo(VK_LWIN, VK_DOWN));
        }
        else if (!sup && fingers == 3)
        {
            if (dir == "right") EnqueueInput(() => SendKeyCombo(VK_LWIN, VK_CONTROL, VK_RIGHT));
            else if (dir == "left") EnqueueInput(() => SendKeyCombo(VK_LWIN, VK_CONTROL, VK_LEFT));
            else if (dir == "up") EnqueueInput(() => SendKeyCombo(VK_LWIN, VK_UP));
            else if (dir == "down") EnqueueInput(() => SendKeyCombo(VK_LWIN, VK_DOWN));
        }

        Emit("{\"type\":\"hand\",\"gesture\":\"" + gest + "\"}");
    }

    // ------------------------------------------------------------------------
    // WH_KEYBOARD_LL: Super tap suppression/rebind + Super+Space + Alt+Space
    // ------------------------------------------------------------------------
    private static IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var kb = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
            if (kb.dwExtraInfo == AITHER_EXTRA) return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);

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
                    if (vk == VK_LWIN_U) { if (!_lwinDown) { _lwinDown = true; _winChorded = false; _winShiftAtDown = shift; } }
                    else { if (!_rwinDown) { _rwinDown = true; _winChorded = false; _winShiftAtDown = shift; } }
                }
                else if (isUp)
                {
                    bool wasDown = (vk == VK_LWIN_U) ? _lwinDown : _rwinDown;
                    if (vk == VK_LWIN_U) _lwinDown = false; else _rwinDown = false;
                    bool anyWin = _lwinDown || _rwinDown;
                    string sa = _superAction;
                    if (wasDown && !anyWin && !_winChorded && !_winShiftAtDown && !shift && !ctrl && !alt && sa != "windows")
                    {
                        SendMaskKeySync();
                        Emit("{\"type\":\"key\",\"combo\":\"super_tap\",\"action\":\"" + sa + "\"}");
                    }
                }
                return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
            }

            bool winHeld = _lwinDown || _rwinDown;
            if (vk == VK_SPACE)
            {
                if (isUp && _swallowSpaceUp) { _swallowSpaceUp = false; return (IntPtr)1; }
                if (isDown)
                {
                    if (winHeld && _superSpaceAction != "off")
                    {
                        _winChorded = true; _swallowSpaceUp = true; SendMaskKeySync();
                        Emit("{\"type\":\"key\",\"combo\":\"super_space\",\"action\":\"" + _superSpaceAction + "\"}");
                        return (IntPtr)1;
                    }
                    if (alt && !ctrl && !winHeld && _altSpaceAction != "off")
                    {
                        _swallowSpaceUp = true; SendMaskKeySync();
                        Emit("{\"type\":\"key\",\"combo\":\"alt_space\",\"action\":\"" + _altSpaceAction + "\"}");
                        return (IntPtr)1;
                    }
                }
            }
            if (isDown && winHeld && vk != VK_MASK_NONE) _winChorded = true;
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    // ------------------------------------------------------------------------
    // WH_MOUSE_LL: 2F (L+R), 3F (L+R+M), 4F (L+R+M+M4), Super+Mouse, M4+M5
    // ------------------------------------------------------------------------
    private static IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
            if (info.dwExtraInfo == AITHER_EXTRA) return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);

            int msg = wParam.ToInt32();
            bool shift = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
            bool winHeld = _lwinDown || _rwinDown;
            int mode = _mode;

            // --- M4 / M5: ALWAYS detect M4+M5 mode cycle (even in OFF), and M4 joins 4F chord ---
            if (msg == WM_XBUTTONDOWN && !shift)
            {
                int btn = (int)((info.mouseData >> 16) & 0xFFFF);
                if (btn == 1)
                {
                    _x1Down = true;
                    if (_x2Down || ((GetAsyncKeyState(VK_XBUTTON2_I) & 0x8000) != 0))
                    {
                        _swallowX1Up = true; _swallowX2Up = true; CycleMode(); return (IntPtr)1;
                    }
                    if (mode > 0 && _chordActive && _chordMaxFingers >= 3)
                    {
                        // 4th finger joined: L + R + M + M4 = 4F!
                        BeginOrUpgradeChord(4, info.pt);
                        _swallowX1Up = true;
                        return (IntPtr)1;
                    }
                    return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                }
                if (btn == 2)
                {
                    _x2Down = true;
                    if (_x1Down || ((GetAsyncKeyState(VK_XBUTTON1_I) & 0x8000) != 0))
                    {
                        _swallowX1Up = true; _swallowX2Up = true; CycleMode(); return (IntPtr)1;
                    }
                    return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                }
            }
            if (msg == WM_XBUTTONUP)
            {
                int btn = (int)((info.mouseData >> 16) & 0xFFFF);
                if (btn == 1) { _x1Down = false; if (_swallowX1Up) { _swallowX1Up = false; return (IntPtr)1; } }
                if (btn == 2) { _x2Down = false; if (_swallowX2Up) { _swallowX2Up = false; return (IntPtr)1; } }
            }

            // --- Left button ---
            if (msg == WM_LBUTTONDOWN)
            {
                _lDown = true;
                if (mode > 0 && !shift)
                {
                    if (_rDown)
                    {
                        // 2F chord started (Right was down, Left joined -> swallow Left + suppress Right menu!)
                        _swallowLUp = true;
                        _swallowRUp = true;
                        BeginOrUpgradeChord(_mDown ? 3 : 2, info.pt);
                        return (IntPtr)1;
                    }
                    if (winHeld)
                    {
                        IntPtr hw = DraggableWindowAt(info.pt);
                        if (hw != IntPtr.Zero)
                        {
                            _winChorded = true; SendMaskKeySync();
                            if (IsZoomed(hw)) ShowWindow(hw, 9 /* SW_RESTORE */);
                            RECT wr;
                            if (GetWindowRect(hw, out wr))
                            {
                                _superDragKind = 1; _superDragHwnd = hw; _superDragStartPt = info.pt; _superDragStartRect = wr;
                                _swallowLUp = true;
                                return (IntPtr)1;
                            }
                        }
                    }
                }
            }
            if (msg == WM_LBUTTONUP)
            {
                _lDown = false;
                if (_superDragKind == 1) _superDragKind = 0;
                if (_chordActive) FinishChordIfDone(info.pt);
                if (_swallowLUp) { _swallowLUp = false; return (IntPtr)1; }
            }

            // --- Right button ---
            if (msg == WM_RBUTTONDOWN)
            {
                var watch = Stopwatch.StartNew();
                bool emptyDesk = !shift && !_lDown && !winHeld && IsEmptyDesktop(info.pt);
                watch.Stop();
                double ms = watch.Elapsed.TotalMilliseconds;
                lock (StatsLock) { _rights++; _calls++; _totalMs += ms; if (ms > _maxMs) _maxMs = ms; if (emptyDesk) _qualifying++; }
                if (emptyDesk)
                {
                    _swallowRUp = true;
                    Emit("{\"type\":\"right\",\"x\":" + info.pt.X + ",\"y\":" + info.pt.Y + "}");
                    return (IntPtr)1;
                }
                _rDown = true;
                _rWheelUsed = false;
                if (mode > 0 && !shift)
                {
                    if (_lDown)
                    {
                        // 2F chord started (Left was down, Right joined -> swallow Right!)
                        _swallowRUp = true;
                        BeginOrUpgradeChord(_mDown ? 3 : 2, info.pt);
                        return (IntPtr)1;
                    }
                    if (winHeld)
                    {
                        IntPtr hw = DraggableWindowAt(info.pt);
                        if (hw != IntPtr.Zero)
                        {
                            _winChorded = true; SendMaskKeySync();
                            if (IsZoomed(hw)) ShowWindow(hw, 9);
                            RECT wr;
                            if (GetWindowRect(hw, out wr))
                            {
                                _superDragKind = 2; _superDragHwnd = hw; _superDragStartPt = info.pt; _superDragStartRect = wr;
                                _swallowRUp = true;
                                return (IntPtr)1;
                            }
                        }
                    }
                }
            }
            if (msg == WM_RBUTTONUP)
            {
                _rDown = false;
                if (_superDragKind == 2) _superDragKind = 0;
                bool wasChord = _chordActive;
                if (_chordActive) FinishChordIfDone(info.pt);
                if (_swallowRUp || wasChord || _rWheelUsed)
                {
                    _swallowRUp = false;
                    _rWheelUsed = false;
                    return (IntPtr)1;
                }
            }

            // --- Middle button: joins 3F chord (L+R+M), OR standalone 2D pan / Touchpad axis toggle ---
            if (msg == WM_MBUTTONDOWN)
            {
                _mDown = true;
                if (mode > 0 && !shift)
                {
                    if (_chordActive || (_lDown && _rDown))
                    {
                        BeginOrUpgradeChord(_x1Down ? 4 : 3, info.pt);
                        _swallowMUp = true;
                        return (IntPtr)1;
                    }
                    _midPanMode = true; _midPanUsed = false;
                    _midStart = info.pt; _midLast = info.pt; _midAccX = 0; _midAccY = 0;
                    _swallowMUp = true;
                    return (IntPtr)1;
                }
            }
            if (msg == WM_MBUTTONUP)
            {
                _mDown = false;
                if (_midPanMode)
                {
                    _midPanMode = false;
                    if (!_midPanUsed)
                    {
                        if (mode == 2) ToggleHorizAxis();
                        else EnqueueInput(() => SendMouseClick(MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP, 0));
                    }
                }
                if (_swallowMUp) { _swallowMUp = false; return (IntPtr)1; }
            }

            // --- Mouse Move: Super+1F Move/Resize, OR Middle-hold 2D pan ---
            if (msg == WM_MOUSEMOVE)
            {
                if (_superDragKind > 0 && _superDragHwnd != IntPtr.Zero)
                {
                    int dx = info.pt.X - _superDragStartPt.X;
                    int dy = info.pt.Y - _superDragStartPt.Y;
                    IntPtr hw = _superDragHwnd;
                    RECT r0 = _superDragStartRect;
                    int kind = _superDragKind;
                    EnqueueInput(() => {
                        if (kind == 1)
                            SetWindowPos(hw, IntPtr.Zero, r0.L + dx, r0.T + dy, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                        else
                        {
                            int nw = Math.Max(320, (r0.R - r0.L) + dx);
                            int nh = Math.Max(220, (r0.B - r0.T) + dy);
                            SetWindowPos(hw, IntPtr.Zero, 0, 0, nw, nh, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
                        }
                    });
                }
                else if (_midPanMode && mode > 0)
                {
                    int dx = info.pt.X - _midLast.X;
                    int dy = info.pt.Y - _midLast.Y;
                    _midLast = info.pt;
                    _midAccX += dx; _midAccY += dy;
                    if (!_midPanUsed && (Math.Abs(info.pt.X - _midStart.X) >= PAN_DEADZONE || Math.Abs(info.pt.Y - _midStart.Y) >= PAN_DEADZONE))
                        _midPanUsed = true;
                    if (_midPanUsed)
                    {
                        if (Math.Abs(_midAccX) >= PAN_STEP_PX)
                        {
                            int ticks = _midAccX / PAN_STEP_PX; _midAccX -= ticks * PAN_STEP_PX;
                            int hd = ticks * 120; EnqueueInput(() => SendMouseWheel(true, hd));
                        }
                        if (Math.Abs(_midAccY) >= PAN_STEP_PX)
                        {
                            int ticks = _midAccY / PAN_STEP_PX; _midAccY -= ticks * PAN_STEP_PX;
                            int vd = -ticks * 120; EnqueueInput(() => SendMouseWheel(false, vd));
                        }
                    }
                }
            }

            // --- Wheel: 2F/3F/4F wheel chords, Super+Wheel, Right+Wheel horizontal scroll, Touchpad lock ---
            if (msg == WM_MOUSEWHEEL && mode > 0 && !shift)
            {
                int delta = (short)((info.mouseData >> 16) & 0xFFFF);
                if (delta != 0)
                {
                    if (_chordActive)
                    {
                        _chordWheelUsed = true;
                        if (_chordSuper && _chordMaxFingers == 2)
                        {
                            ushort vk = delta > 0 ? VK_VOLUME_UP : VK_VOLUME_DOWN;
                            EnqueueInput(() => SendKeyCombo(vk));
                        }
                        else if (_chordMaxFingers == 2)
                        {
                            int zd = delta; EnqueueInput(() => SendCtrlWheel(zd));
                        }
                        else
                        {
                            Emit("{\"type\":\"hand\",\"gesture\":\"3f_wheel\",\"delta\":" + (delta > 0 ? "-1" : "1") + "}");
                        }
                        return (IntPtr)1;
                    }
                    if (winHeld)
                    {
                        _winChorded = true; SendMaskKeySync();
                        if (delta > 0) EnqueueInput(() => SendKeyCombo(VK_LWIN, VK_CONTROL, VK_LEFT));
                        else EnqueueInput(() => SendKeyCombo(VK_LWIN, VK_CONTROL, VK_RIGHT));
                        return (IntPtr)1;
                    }
                    if (_rDown)
                    {
                        _rWheelUsed = true;
                        int hd = -delta; EnqueueInput(() => SendMouseWheel(true, hd));
                        return (IntPtr)1;
                    }
                    if (_midPanMode)
                    {
                        _midPanUsed = true;
                        int hd = -delta; EnqueueInput(() => SendMouseWheel(true, hd));
                        return (IntPtr)1;
                    }
                    if (mode == 2 && _horizScrollLock)
                    {
                        int hd = -delta; EnqueueInput(() => SendMouseWheel(true, hd));
                        return (IntPtr)1;
                    }
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static string StatsJson()
    {
        double avg, max; long rights, qualifying, calls;
        lock (StatsLock) { avg = _calls > 0 ? _totalMs / _calls : 0; max = _maxMs; rights = _rights; qualifying = _qualifying; calls = _calls; }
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
                else if (what.StartsWith("super ")) { string v = what.Substring(6).Trim(); if (v == "palette" || v == "radial" || v == "disabled" || v == "windows") _superAction = v; }
                else if (what.StartsWith("super_space ")) { string v = what.Substring(12).Trim(); if (v == "palette" || v == "radial" || v == "off") _superSpaceAction = v; }
                else if (what.StartsWith("alt_space ")) { string v = what.Substring(10).Trim(); if (v == "radial" || v == "palette" || v == "off") _altSpaceAction = v; }
                else if (what.StartsWith("probe "))
                {
                    string[] parts = what.Split(' '); int px, py;
                    if (parts.Length >= 3 && int.TryParse(parts[1], out px) && int.TryParse(parts[2], out py))
                    {
                        var pt = new POINT(); pt.X = px; pt.Y = py;
                        IntPtr h = WindowFromPoint(pt); string cls = ClassOf(h);
                        Emit("{\"type\":\"probe\",\"x\":" + px + ",\"y\":" + py + ",\"class\":\"" + cls.Replace("\"", "'") + "\",\"empty\":" + (IsEmptyDesktop(pt) ? "true" : "false") + "}");
                    }
                    else Emit("{\"type\":\"error\",\"error\":\"probe needs x y\"}");
                }
                else if (what == "quit") { PostThreadMessage(threadId, 0x0012, IntPtr.Zero, IntPtr.Zero); return; }
            }
        }
        catch { }
    }

    private static int Main()
    {
        try
        {
            var writer = new Thread(WriterLoop); writer.IsBackground = true; writer.Start();
            var inputWorker = new Thread(InputWorkerLoop); inputWorker.IsBackground = true; inputWorker.Start();
            _mouseProc = MouseHookProc;
            _kbdProc = KeyboardHookProc;
            IntPtr mHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, IntPtr.Zero, 0);
            if (mHook == IntPtr.Zero) { Emit("{\"type\":\"error\",\"error\":\"the mouse hook was refused\"}"); FlushQueue(); return 2; }
            IntPtr kHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbdProc, IntPtr.Zero, 0);
            uint mainThread = GetCurrentThreadId();
            var reader = new Thread(delegate() { StdinLoop(mainThread); }); reader.IsBackground = true; reader.Start();
            Emit("{\"type\":\"ready\",\"mode\":\"browse\",\"keyboard\":" + (kHook != IntPtr.Zero ? "true" : "false") + "}");
            MSG msg;
            while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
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
