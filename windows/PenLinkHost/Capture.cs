using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace PenLink;

public readonly record struct RectI(int X, int Y, int W, int H)
{
    public int Right => X + W;
    public int Bottom => Y + H;
}

/// <summary>
/// Describes how the encoded frame relates to the Windows desktop so pen coordinates can be mapped back.
/// Src is in virtual-screen pixels; Dest is the letterboxed picture inside the encoded frame (encoded pixels).
/// </summary>
public sealed record Mapping(RectI Src, RectI Dest, int EncW, int EncH)
{
    public (int x, int y) ToScreen(float nx, float ny)
    {
        double px = Math.Clamp(nx * EncW, Dest.X, Dest.Right - 1);
        double py = Math.Clamp(ny * EncH, Dest.Y, Dest.Bottom - 1);
        double sx = Src.X + (px - Dest.X) / Dest.W * Src.W;
        double sy = Src.Y + (py - Dest.Y) / Dest.H * Src.H;
        return ((int)Math.Round(sx), (int)Math.Round(sy));
    }
}

/// <summary>
/// DXGI Desktop Duplication → D3D11 video processor (scale + letterbox + BGRA→NV12, all on GPU) → NV12 texture pool.
/// </summary>
public sealed class CapturePipeline : IDisposable
{
    public readonly ID3D11Device Device;
    public readonly ID3D11DeviceContext Ctx;
    public Mapping Mapping { get; private set; } = null!;

    readonly IDXGIAdapter1 _adapter;
    readonly IDXGIOutput1 _output;
    readonly RectI _monitor;               // virtual-screen rect of the captured monitor
    readonly int _encW, _encH, _fps;
    readonly Options _opt;
    IDXGIOutputDuplication? _dup;

    readonly ID3D11VideoDevice _vdev;
    readonly ID3D11VideoContext _vctx;
    ID3D11VideoProcessorEnumerator? _venum;
    ID3D11VideoProcessor? _vproc;
    RectI _lastSrc;
    int _vpInW, _vpInH;

    readonly ID3D11Texture2D[] _pool;
    readonly ID3D11VideoProcessorOutputView[] _poolViews;
    int _poolIdx;

    public int VendorId { get; }
    public string AdapterName { get; }
    public volatile float BlitMsAvg;         // only filled with --diag
    ID3D11Query? _diagQuery;

    public CapturePipeline(Options opt, int encW, int encH)
    {
        _opt = opt; _encW = encW; _encH = encH; _fps = opt.Fps;

        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? adapter = null; IDXGIOutput? output = null;
        int n = 0;
        for (uint a = 0; factory.EnumAdapters1(a, out var ad).Success && output == null; a++)
        {
            for (uint o = 0; ad.EnumOutputs(o, out var op).Success; o++)
            {
                if (n++ == opt.Monitor) { adapter = ad; output = op; break; }
                op.Dispose();
            }
            if (output == null) ad.Dispose();
        }
        if (adapter == null || output == null) throw new InvalidOperationException($"Monitor {opt.Monitor} not found.");
        _adapter = adapter;
        _output = output.QueryInterface<IDXGIOutput1>();
        VendorId = (int)adapter.Description1.VendorId;
        AdapterName = adapter.Description1.Description;
        var dc = output.Description.DesktopCoordinates;
        _monitor = new RectI(dc.Left, dc.Top, dc.Right - dc.Left, dc.Bottom - dc.Top);

        var res = D3D11.D3D11CreateDevice(_adapter, DriverType.Unknown,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out Device!, out _, out Ctx!);
        res.CheckError();
        using (var mt = Device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);

        _vdev = Device.QueryInterface<ID3D11VideoDevice>();
        _vctx = Ctx.QueryInterface<ID3D11VideoContext>();

        // NV12 render-target pool that the encoder reads from.
        _pool = new ID3D11Texture2D[8];
        _poolViews = new ID3D11VideoProcessorOutputView[8];
        var td = new Texture2DDescription
        {
            Width = (uint)encW, Height = (uint)encH, MipLevels = 1, ArraySize = 1,
            Format = Format.NV12, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        };
        for (int i = 0; i < _pool.Length; i++) _pool[i] = Device.CreateTexture2D(td);

        _lastSrc = _monitor;
        EnsureDuplication();
        EnsureVideoProcessor(_monitor.W, _monitor.H);
        for (int i = 0; i < _pool.Length; i++)
        {
            var ovd = new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D };
            _poolViews[i] = _vdev.CreateVideoProcessorOutputView(_pool[i], _venum!, ovd);
        }
        UpdateMapping(ComputeSource());
    }

    void EnsureDuplication()
    {
        _dup?.Dispose();
        _dup = _output.DuplicateOutput(Device);
    }

    void EnsureVideoProcessor(int inW, int inH)
    {
        if (_vproc != null && inW == _vpInW && inH == _vpInH) return;
        _vproc?.Dispose(); _venum?.Dispose();
        var cd = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)inW, InputHeight = (uint)inH,
            OutputWidth = (uint)_encW, OutputHeight = (uint)_encH,
            Usage = VideoUsage.OptimalSpeed,
        };
        _venum = _vdev.CreateVideoProcessorEnumerator(cd);
        _vproc = _vdev.CreateVideoProcessor(_venum, 0);
        _vpInW = inW; _vpInH = inH;

        // Full-range sRGB-ish RGB in, BT.709 limited-range YCbCr out (what the iPad decoder is told to assume).
        _vctx.VideoProcessorSetStreamColorSpace(_vproc, 0, new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = 1, Nominal_Range = 0 });
        _vctx.VideoProcessorSetOutputColorSpace(_vproc, new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = 1, Nominal_Range = 1 });
        _vctx.VideoProcessorSetStreamAutoProcessingMode(_vproc, 0, false);
        _vctx.VideoProcessorSetStreamFrameFormat(_vproc, 0, VideoFrameFormat.Progressive);
        _vctx.VideoProcessorSetOutputTargetRect(_vproc, true, new RawRect(0, 0, _encW, _encH));
    }

    // ---- what part of the desktop do we stream? ---------------------------------------------

    RectI ComputeSource()
    {
        RectI want = _monitor;
        if (_opt.Region is RectI r) want = r;
        else if (_opt.FollowPhotoshop && Win32.TryGetPhotoshopRect(out var ps)) want = ps;
        // clamp to the monitor we are duplicating
        int x0 = Math.Max(want.X, _monitor.X), y0 = Math.Max(want.Y, _monitor.Y);
        int x1 = Math.Min(want.Right, _monitor.Right), y1 = Math.Min(want.Bottom, _monitor.Bottom);
        if (x1 - x0 < 64 || y1 - y0 < 64) return _monitor;
        return new RectI(x0, y0, x1 - x0, y1 - y0);
    }

    void UpdateMapping(RectI src)
    {
        double scale = Math.Min((double)_encW / src.W, (double)_encH / src.H);
        int dw = Math.Max(2, (int)(src.W * scale) & ~1), dh = Math.Max(2, (int)(src.H * scale) & ~1);
        var dest = new RectI((_encW - dw) / 2 & ~1, (_encH - dh) / 2 & ~1, dw, dh);
        Mapping = new Mapping(src, dest, _encW, _encH);
        _lastSrc = src;
    }

    // ---- capture loop ------------------------------------------------------------------------

    /// <summary>Runs until cancelled. Calls <paramref name="onFrame"/> with an NV12 texture for every new desktop image.</summary>
    public void Run(Action<ID3D11Texture2D, long> onFrame, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        long minGapTicks = Stopwatch.Frequency / Math.Max(1, _fps);
        long lastSubmit = 0, lastTrack = 0;
        int lastIdx = -1; bool nudged = true;

        while (!ct.IsCancellationRequested)
        {
            IDXGIResource? resource = null;
            var r = _dup!.AcquireNextFrame((uint)Math.Max(1, Math.Min(8, _opt.NudgeMs)), out var info, out resource);
            if (r.Failure)
            {
                if (r.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
                {
                    // Static screen: re-submit the last image once, so an encoder holding a frame back flushes it.
                    if (!nudged && lastIdx >= 0 && Stopwatch.GetTimestamp() - lastSubmit > Stopwatch.Frequency * _opt.NudgeMs / 1000)
                    { onFrame(_pool[lastIdx], clock.ElapsedTicks * 1_000_000 / Stopwatch.Frequency); nudged = true; }
                    continue;
                }
                if (r.Code == Vortice.DXGI.ResultCode.AccessLost.Code) { Thread.Sleep(100); EnsureDuplication(); continue; }
                r.CheckError();
            }

            try
            {
                long now = Stopwatch.GetTimestamp();
                if (now - lastTrack > Stopwatch.Frequency / 4)
                {
                    lastTrack = now;
                    var s = ComputeSource();
                    if (Math.Abs(s.X - _lastSrc.X) > 1 || Math.Abs(s.Y - _lastSrc.Y) > 1 || Math.Abs(s.W - _lastSrc.W) > 1 || Math.Abs(s.H - _lastSrc.H) > 1)
                        UpdateMapping(s);
                }
                bool newImage = info.LastPresentTime != 0 || info.TotalMetadataBufferSize != 0;
                if (newImage && now - lastSubmit >= minGapTicks * 9 / 10)
                {
                    using var tex = resource!.QueryInterface<ID3D11Texture2D>();
                    var d = tex.Description;
                    EnsureVideoProcessor((int)d.Width, (int)d.Height);
                    int idx = _poolIdx++ % _pool.Length;
                    Blit(tex, idx);
                    Ctx.Flush();
                    lastIdx = idx; lastSubmit = now; nudged = false;
                    onFrame(_pool[idx], clock.ElapsedTicks * 1_000_000 / Stopwatch.Frequency);
                }
            }
            finally
            {
                resource?.Dispose();
                _dup.ReleaseFrame();
            }
        }
    }

    void Blit(ID3D11Texture2D desktop, int idx)
    {
        var src = Mapping.Src;
        var dst = Mapping.Dest;
        // Source rect is relative to the monitor's own top-left.
        _vctx.VideoProcessorSetStreamSourceRect(_vproc!, 0, true, new RawRect(src.X - _monitor.X, src.Y - _monitor.Y, src.Right - _monitor.X, src.Bottom - _monitor.Y));
        _vctx.VideoProcessorSetStreamDestRect(_vproc!, 0, true, new RawRect(dst.X, dst.Y, dst.Right, dst.Bottom));

        var ivd = new VideoProcessorInputViewDescription { FourCC = 0, ViewDimension = VideoProcessorInputViewDimension.Texture2D };
        ivd.Texture2D.MipSlice = 0; ivd.Texture2D.ArraySlice = 0;
        using var iv = _vdev.CreateVideoProcessorInputView(desktop, _venum!, ivd);
        var stream = new VideoProcessorStream { Enable = true, InputSurface = iv };
        long t0 = _opt.Diag ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        _vctx.VideoProcessorBlt(_vproc!, _poolViews[idx], 0, 1, new[] { stream });
        if (_opt.Diag)
        {
            _diagQuery ??= Device.CreateQuery(QueryType.Event);
            Ctx.End(_diagQuery);
            Ctx.Flush();
            while (!Ctx.GetData(_diagQuery, out int _done) || _done == 0) Thread.SpinWait(50);
            float ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000f / System.Diagnostics.Stopwatch.Frequency;
            BlitMsAvg = BlitMsAvg * 0.9f + ms * 0.1f;
        }
    }

    public void Dispose()
    {
        _dup?.Dispose();
        foreach (var v in _poolViews) v?.Dispose();
        foreach (var t in _pool) t?.Dispose();
        _vproc?.Dispose(); _venum?.Dispose(); _vctx.Dispose(); _vdev.Dispose();
        Ctx.Dispose(); Device.Dispose(); _output.Dispose(); _adapter.Dispose();
    }
}
