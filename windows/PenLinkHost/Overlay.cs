using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PenLink;

/// <summary>
/// A small click-through ring that follows the pen on the PC monitor (hover / light-touch aim / contact), so you can
/// use the iPad without looking at it. It is excluded from screen capture, so it never appears in the stream.
/// </summary>
public sealed class Overlay : Form
{
    public static Overlay? Instance { get; private set; }
    const int Px = 44;
    volatile int _mode;   // 0 hidden, 1 hover/aim, 2 contact

    public static void Start()
    {
        var ready = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            var f = new Overlay();
            f.Show();
            f.Place(0, 0, 0);
            Instance = f;
            ready.Set();
            Application.Run();
        }) { IsBackground = true, Name = "overlay" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        ready.Wait(3000);
    }

    Overlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.Magenta;
        TransparencyKey = Color.Magenta;
        ClientSize = new Size(Px, Px);
        DoubleBuffered = true;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80000 /*LAYERED*/ | 0x20 /*TRANSPARENT: click-through*/ | 0x80 /*TOOLWINDOW*/ | 0x08000000 /*NOACTIVATE*/ | 0x8 /*TOPMOST*/;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetWindowDisplayAffinity(Handle, 0x11 /*WDA_EXCLUDEFROMCAPTURE*/);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var c = Px / 2f;
        if (_mode == 2)
        {
            using var dark = new Pen(Color.FromArgb(230, 20, 20, 20), 3f);
            using var white = new SolidBrush(Color.White);
            g.FillEllipse(white, c - 5, c - 5, 10, 10);
            g.DrawEllipse(dark, c - 5, c - 5, 10, 10);
        }
        else
        {
            using var dark = new Pen(Color.FromArgb(230, 20, 20, 20), 4f);
            using var white = new Pen(Color.White, 2f);
            g.DrawEllipse(dark, c - 13, c - 13, 26, 26);
            g.DrawEllipse(white, c - 13, c - 13, 26, 26);
            g.DrawLine(white, c - 4, c, c + 4, c); g.DrawLine(white, c, c - 4, c, c + 4);
        }
    }

    /// <summary>Thread-safe: moves/shows/hides the ring. mode 0 = hide, 1 = hover/aim, 2 = contact.</summary>
    public void Place(int x, int y, int mode)
    {
        if (!IsHandleCreated) return;
        if (mode != _mode) { _mode = mode; Invalidate(); }
        uint flags = SWP_NOSIZE | SWP_NOACTIVATE | (mode == 0 ? SWP_HIDEWINDOW : SWP_SHOWWINDOW);
        SetWindowPos(Handle, new IntPtr(-1), x - Px / 2, y - Px / 2, 0, 0, flags);
    }

    const uint SWP_NOSIZE = 1, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40, SWP_HIDEWINDOW = 0x80;
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
}
