using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PenLink;

static class Win32
{
    // ---- pointer injection (Windows 10 1809+) -------------------------------------------------
    public const uint PT_PEN = 3;
    public const uint POINTER_FLAG_NEW = 0x1, POINTER_FLAG_INRANGE = 0x2, POINTER_FLAG_INCONTACT = 0x4,
        POINTER_FLAG_FIRSTBUTTON = 0x10, POINTER_FLAG_PRIMARY = 0x2000, POINTER_FLAG_CONFIDENCE = 0x4000,
        POINTER_FLAG_DOWN = 0x10000, POINTER_FLAG_UPDATE = 0x20000, POINTER_FLAG_UP = 0x40000;
    public const uint PEN_MASK_PRESSURE = 1, PEN_MASK_ROTATION = 2, PEN_MASK_TILT_X = 4, PEN_MASK_TILT_Y = 8;

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTER_INFO
    {
        public uint pointerType, pointerId, frameId, pointerFlags;
        public IntPtr sourceDevice, hwndTarget;
        public POINT ptPixelLocation, ptHimetricLocation, ptPixelLocationRaw, ptHimetricLocationRaw;
        public uint dwTime, historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTER_PEN_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint penFlags, penMask, pressure, rotation;
        public int tiltX, tiltY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTER_TOUCH_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint touchFlags, touchMask;
        public RECT rcContact, rcContactRaw;
        public uint orientation, pressure;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct POINTER_TYPE_INFO
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public POINTER_TOUCH_INFO touchInfo;   // only here to make the union the right size
        [FieldOffset(8)] public POINTER_PEN_INFO penInfo;
    }

    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr CreateSyntheticPointerDevice(uint pointerType, uint maxCount, uint mode);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool InjectSyntheticPointerInput(IntPtr device, [In] POINTER_TYPE_INFO[] info, uint count);
    [DllImport("user32.dll")] public static extern void DestroySyntheticPointerDevice(IntPtr device);

    // ---- SendInput ------------------------------------------------------------------------------
    [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public UIntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] public struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public INPUTUNION u; }
    public const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    public const uint MOUSEEVENTF_MOVE = 1, MOUSEEVENTF_LEFTDOWN = 2, MOUSEEVENTF_LEFTUP = 4, MOUSEEVENTF_WHEEL = 0x800,
        MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
    public const uint KEYEVENTF_KEYUP = 2;

    [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);

    // ---- windows / timers -----------------------------------------------------------------------
    delegate bool EnumProc(IntPtr hwnd, IntPtr lp);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr lp);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
    [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);

    static readonly Dictionary<uint, bool> _psPids = new();

    /// <summary>Finds the biggest visible Photoshop window (extended frame bounds, i.e. without the invisible resize border).</summary>
    public static bool TryGetPhotoshopRect(out RectI rect)
    {
        RectI best = default; long bestArea = 0;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (!_psPids.TryGetValue(pid, out bool isPs))
            {
                try { isPs = Process.GetProcessById((int)pid).ProcessName.Equals("Photoshop", StringComparison.OrdinalIgnoreCase); } catch { isPs = false; }
                _psPids[pid] = isPs;
            }
            if (!isPs) return true;
            var sb = new StringBuilder(64); GetWindowText(h, sb, 64);
            if (sb.Length == 0) return true;
            RECT r;
            if (DwmGetWindowAttribute(h, 9 /*DWMWA_EXTENDED_FRAME_BOUNDS*/, out r, Marshal.SizeOf<RECT>()) != 0 && !GetWindowRect(h, out r)) return true;
            long area = (long)(r.right - r.left) * (r.bottom - r.top);
            if (area > bestArea) { bestArea = area; best = new RectI(r.left, r.top, r.right - r.left, r.bottom - r.top); }
            return true;
        }, IntPtr.Zero);
        rect = best;
        return bestArea > 0;
    }
}
