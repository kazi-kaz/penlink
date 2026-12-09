using System.Runtime.InteropServices;
using static PenLink.Win32;

namespace PenLink;

/// <summary>Injects the Apple Pencil as a real Windows pen (pressure + tilt + hover) so Photoshop's Windows Ink path sees it.</summary>
public sealed class PenInjector : IDisposable
{
    readonly IntPtr _dev;
    readonly Options _o;
    readonly Func<Mapping> _map;
    bool _inRange, _contact;
    uint _frame;

    public PenInjector(Options o, Func<Mapping> map)
    {
        _o = o; _map = map;
        _dev = CreateSyntheticPointerDevice(PT_PEN, 1, 1 /*POINTER_FEEDBACK_DEFAULT*/);
        if (_dev == IntPtr.Zero) throw new InvalidOperationException("CreateSyntheticPointerDevice failed (needs Windows 10 1809+). Error " + Marshal.GetLastWin32Error());
    }

    public void Handle(byte phase, float nx, float ny, float pressure, float altitude, float azimuth, bool hoverCapable)
    {
        var (x, y) = _map().ToScreen(nx, ny);
        if (_o.Overlay) Overlay.Instance?.Place(x, y, phase switch { 0 => 1, 1 or 2 => 2, 3 => (hoverCapable ? 1 : 0), _ => 0 });
        uint p = (uint)Math.Clamp(Math.Pow(Math.Clamp(pressure, 0, 1), _o.PressureGamma) * 1024, 0, 1024);

        double tiltFromVertical = Math.Clamp(Math.PI / 2 - altitude, 0, Math.PI / 2 - 0.01);
        double t = Math.Tan(tiltFromVertical);
        int tx = (int)Math.Round(Math.Atan(t * Math.Cos(azimuth)) * 180 / Math.PI);
        int ty = (int)Math.Round(Math.Atan(t * Math.Sin(azimuth)) * 180 / Math.PI);
        if (_o.FlipTiltX) tx = -tx;
        if (_o.FlipTiltY) ty = -ty;
        if (!_o.Tilt) { tx = 0; ty = 0; }

        switch (phase)
        {
            case 0: // hover
                if (_contact) { Inject(x, y, POINTER_FLAG_INRANGE | POINTER_FLAG_UP, 0, tx, ty); _contact = false; }
                Inject(x, y, POINTER_FLAG_INRANGE | POINTER_FLAG_UPDATE | (_inRange ? 0u : POINTER_FLAG_NEW), 0, tx, ty);
                _inRange = true; break;
            case 1: // down
                if (!_inRange) { Inject(x, y, POINTER_FLAG_NEW | POINTER_FLAG_INRANGE | POINTER_FLAG_UPDATE, 0, tx, ty); _inRange = true; }
                Inject(x, y, POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_FIRSTBUTTON | POINTER_FLAG_DOWN, Math.Max(p, 1), tx, ty);
                _contact = true; break;
            case 2: // move while in contact
                if (!_contact) goto case 1;
                Inject(x, y, POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_FIRSTBUTTON | POINTER_FLAG_UPDATE, Math.Max(p, 1), tx, ty); break;
            case 3: // up
                if (_contact) { Inject(x, y, POINTER_FLAG_INRANGE | POINTER_FLAG_UP, 0, tx, ty); _contact = false; }
                if (!hoverCapable) goto case 4;
                break;
            case 4: // left range
                if (_contact) { Inject(x, y, POINTER_FLAG_INRANGE | POINTER_FLAG_UP, 0, tx, ty); _contact = false; }
                if (_inRange) { Inject(x, y, POINTER_FLAG_UPDATE, 0, tx, ty); _inRange = false; }
                break;
        }
    }

    void Inject(int x, int y, uint flags, uint pressure, int tx, int ty)
    {
        var info = new POINTER_TYPE_INFO { type = PT_PEN };
        ref var pi = ref info.penInfo;
        pi.pointerInfo.pointerType = PT_PEN;
        pi.pointerInfo.pointerId = 0;
        pi.pointerInfo.frameId = _frame++;
        pi.pointerInfo.pointerFlags = flags | POINTER_FLAG_PRIMARY | POINTER_FLAG_CONFIDENCE;
        pi.pointerInfo.ptPixelLocation = new POINT { x = x, y = y };
        pi.penMask = PEN_MASK_PRESSURE | PEN_MASK_TILT_X | PEN_MASK_TILT_Y;
        pi.pressure = pressure;
        pi.tiltX = Math.Clamp(tx, -90, 90);
        pi.tiltY = Math.Clamp(ty, -90, 90);
        InjectSyntheticPointerInput(_dev, new[] { info }, 1);
    }

    public void Reset() { Handle(4, 0, 0, 0, 1.2f, 0, true); }
    public void Dispose() { try { Reset(); } catch { } DestroySyntheticPointerDevice(_dev); }
}

/// <summary>Keyboard / mouse injection for toolbar buttons and the two-finger gestures, tuned for Photoshop shortcuts.</summary>
public sealed class ShortcutInjector : IDisposable
{
    const ushort VK_CONTROL = 0x11, VK_SHIFT = 0x10, VK_MENU = 0x12, VK_SPACE = 0x20, VK_Z = 0x5A;
    readonly Func<Mapping> _map;
    readonly HashSet<ushort> _held = new();
    readonly object _lk = new();

    // gesture state
    bool _panning, _zooming; double _zoomRemainder;

    public ShortcutInjector(Func<Mapping> map) { _map = map; }

    public void Key(bool down, ushort vk)
    {
        lock (_lk)
        {
            if (down) _held.Add(vk); else _held.Remove(vk);
            Send(KeyInput(vk, down));
        }
    }

    public void Tap(int fingers)
    {
        // Procreate-style: 2-finger tap = undo, 3-finger tap = redo. Photoshop's step-backward is Ctrl+Alt+Z, redo is Ctrl+Shift+Z.
        lock (_lk)
        {
            if (fingers == 2) Chord(VK_CONTROL, VK_MENU, VK_Z);
            else if (fingers == 3) Chord(VK_CONTROL, VK_SHIFT, VK_Z);
        }
    }

    void Chord(params ushort[] keys)
    {
        var l = new List<INPUT>();
        foreach (var k in keys) l.Add(KeyInput(k, true));
        foreach (var k in keys.Reverse()) l.Add(KeyInput(k, false));
        Send(l.ToArray());
    }

    // Two-finger pan = hold Space (Hand tool) + left-drag.
    public void Pan(byte phase, float nx, float ny)
    {
        lock (_lk)
        {
            var (x, y) = _map().ToScreen(nx, ny);
            if (phase == 0 && !_panning)
            {
                _panning = true;
                Send(KeyInput(VK_SPACE, true), MouseMove(x, y), MouseButton(true));
            }
            else if (phase == 1 && _panning) Send(MouseMove(x, y));
            else if (phase == 2 && _panning)
            {
                _panning = false;
                Send(MouseMove(x, y), MouseButton(false), KeyInput(VK_SPACE, false));
            }
        }
    }

    // Pinch = Alt + mouse wheel at the pinch centre (Photoshop's default scroll-wheel zoom).
    public void Zoom(byte phase, float scale, float nx, float ny)
    {
        lock (_lk)
        {
            var (x, y) = _map().ToScreen(nx, ny);
            if (phase == 0 && !_zooming)
            {
                _zooming = true; _zoomRemainder = 0;
                Send(MouseMove(x, y), KeyInput(VK_MENU, true));
            }
            else if (phase == 1 && _zooming)
            {
                double notchesTotal = Math.Log(Math.Max(scale, 0.05)) / Math.Log(1.12);
                int whole = (int)Math.Truncate(notchesTotal - _zoomRemainder);
                Send(MouseMove(x, y));
                if (whole != 0)
                {
                    _zoomRemainder += whole;
                    Send(Wheel(whole * 120));
                }
            }
            else if (phase == 2 && _zooming)
            {
                _zooming = false;
                Send(KeyInput(VK_MENU, false));
            }
        }
    }

    public void ReleaseAll()
    {
        lock (_lk)
        {
            var l = new List<INPUT>();
            if (_panning) { l.Add(MouseButton(false)); _panning = false; }
            _zooming = false;
            foreach (var k in _held) l.Add(KeyInput(k, false));
            l.Add(KeyInput(VK_SPACE, false)); l.Add(KeyInput(VK_MENU, false));
            _held.Clear();
            Send(l.ToArray());
        }
    }

    public void Dispose() => ReleaseAll();

    // ---- helpers ---------------------------------------------------------------------------------
    static INPUT KeyInput(ushort vk, bool down) => new()
    {
        type = INPUT_KEYBOARD,
        u = { ki = { wVk = vk, wScan = (ushort)MapVirtualKey(vk, 0), dwFlags = down ? 0 : KEYEVENTF_KEYUP } },
    };

    static INPUT MouseButton(bool down) => new() { type = INPUT_MOUSE, u = { mi = { dwFlags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP } } };
    static INPUT Wheel(int delta) => new() { type = INPUT_MOUSE, u = { mi = { dwFlags = MOUSEEVENTF_WHEEL, mouseData = unchecked((uint)delta) } } };

    static INPUT MouseMove(int x, int y)
    {
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = Math.Max(2, GetSystemMetrics(78)), vh = Math.Max(2, GetSystemMetrics(79));
        int ax = (int)Math.Round((x - vx) * 65535.0 / (vw - 1)), ay = (int)Math.Round((y - vy) * 65535.0 / (vh - 1));
        return new INPUT { type = INPUT_MOUSE, u = { mi = { dx = ax, dy = ay, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK } } };
    }

    static void Send(params INPUT[] inputs)
    {
        if (inputs.Length > 0) SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }
}
