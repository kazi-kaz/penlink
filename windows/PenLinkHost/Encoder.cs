using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace PenLink;

[ComImport, Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ICodecAPI
{
    [PreserveSig] int IsSupported(ref Guid api);
    [PreserveSig] int IsModifiable(ref Guid api);
    [PreserveSig] int GetParameterRange(ref Guid api, out object min, out object max, out object step);
    [PreserveSig] int GetParameterValues(ref Guid api, out IntPtr values, out uint count);
    [PreserveSig] int GetDefaultValue(ref Guid api, out object value);
    [PreserveSig] int GetValue(ref Guid api, out object value);
    [PreserveSig] int SetValue(ref Guid api, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
}

public readonly record struct EncodedFrame(byte[] Framed, bool Key, int Bytes, double EncodeMs);

/// <summary>Hardware H.264 encoder (async Media Foundation transform) fed directly with D3D11 NV12 textures.</summary>
public sealed class H264Encoder : IDisposable
{
    // CODECAPI GUIDs (values checked against FFmpeg's mf_utils.h)
    static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    static readonly Guid RateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    static readonly Guid MeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    static readonly Guid RealTime = new("143a0ff6-a131-43da-b81e-98fbb8ec378e");
    static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    static readonly Guid BPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    static readonly Guid ForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    static readonly Guid ScenarioInfo = new("b28a6e64-3ff9-446a-8a4b-0d7a53413236");
    static readonly Guid QualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    static readonly Guid CleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");
    const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);

    readonly int _w, _h, _fps, _profile;
    readonly ID3D11Device _device;
    readonly Action<EncodedFrame> _onFrame;
    IMFDXGIDeviceManager? _mgr;
    IMFTransform? _mft;
    ICodecAPI? _codec;
    IMFMediaEventGenerator? _events;
    byte[] _seqHeader = Array.Empty<byte>();
    bool _providesSamples;
    public string Name { get; private set; } = "?";
    public volatile float ProcInMs, OutLagMs;    // diagnostics (EMA)
    long _lastInputDone;

    readonly CancellationTokenSource _cts = new();
    readonly SemaphoreSlim _needInput = new(0), _frameReady = new(0);
    readonly object _lock = new();
    (ID3D11Texture2D tex, long pts)? _pending;
    readonly Queue<long> _submitTimes = new();
    Thread? _eventThread, _feedThread;

    public H264Encoder(ID3D11Device device, int w, int h, int fps, int bitrateBps, int vendorId, int profile, Action<EncodedFrame> onFrame)
    {
        _profile = profile; _device = device; _w = w; _h = h; _fps = fps; _onFrame = onFrame;
        MediaFactory.MFStartup(false).CheckError();
        _mgr = MediaFactory.MFCreateDXGIDeviceManager();
        _mgr.ResetDevice(device);

        const uint HARDWARE = 0x4, SORTANDFILTER = 0x40;
        MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder, HARDWARE | SORTANDFILTER,
            new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 },
            new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 },
            out IntPtr arr, out uint count);
        var acts = new List<IMFActivate>();
        for (int i = 0; i < count; i++) acts.Add(new IMFActivate(Marshal.ReadIntPtr(arr, i * IntPtr.Size)));
        if (arr != IntPtr.Zero) Marshal.FreeCoTaskMem(arr);
        if (acts.Count == 0) throw new InvalidOperationException("No hardware H.264 encoder (Media Foundation) found. Update your GPU driver.");

        Exception? last = null;
        foreach (var act in acts)
        {
            try
            {
                var name = "hardware encoder";
                try { var n = act.GetAllocatedString(TransformAttributeKeys.MftFriendlyNameAttribute); if (!string.IsNullOrEmpty(n)) name = n; } catch { }
                var mft = act.ActivateObject<IMFTransform>();
                Configure(mft, bitrateBps);
                _mft = mft; Name = name;
                break;
            }
            catch (Exception ex) { last = ex; }
        }
        if (_mft == null) throw new InvalidOperationException("Could not initialise any hardware H.264 encoder: " + last?.Message, last);

        _events = _mft.QueryInterface<IMFMediaEventGenerator>();
        _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);

        _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "mft-events", Priority = ThreadPriority.AboveNormal };
        _feedThread = new Thread(FeedLoop) { IsBackground = true, Name = "mft-feed", Priority = ThreadPriority.AboveNormal };
        _eventThread.Start(); _feedThread.Start();
    }

    void SetCodec(Guid key, object value)
    {
        if (_codec == null) return;
        try { int hr = _codec.SetValue(ref key, ref value); if (hr < 0) Console.WriteLine($"  (encoder ignored setting {key}: 0x{hr:X8})"); }
        catch (Exception ex) { Console.WriteLine($"  (encoder setting {key} failed: {ex.Message})"); }
    }

    void Configure(IMFTransform mft, int bitrate)
    {
        var attrs = mft.Attributes;
        if (MediaFactory.MFGetAttributeUInt32(attrs, TransformAttributeKeys.TransformAsync, 0) != 0)
            attrs.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);
        attrs.Set(LowLatency, 1u);   // MF_LOW_LATENCY
        mft.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(ulong)_mgr!.NativePointer);

        _codec = Marshal.GetObjectForIUnknown(mft.NativePointer) as ICodecAPI;
        SetCodec(ScenarioInfo, 1u);                 // eAVScenarioInfo_DisplayRemoting
        SetCodec(LowLatency, 1u);
        SetCodec(QualityVsSpeed, 25u);
        SetCodec(RateControlMode, 0u);              // CBR
        SetCodec(MeanBitRate, (uint)bitrate);
        SetCodec(GopSize, 3600u);
        if (_profile != 66) SetCodec(BPictureCount, 0u);   // Baseline cannot contain B-frames anyway

        // Output (H.264) first, then input (NV12) — required order for encoders.
        var o = MediaFactory.MFCreateMediaType();
        o.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        o.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
        o.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)bitrate);
        o.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);                 // progressive
        o.Set(MediaTypeAttributeKeys.Mpeg2Profile, (uint)_profile);      // 66 Baseline (no B-frames, no reorder delay), 77 Main, 100 High
        MediaFactory.MFSetAttributeSize(o, MediaTypeAttributeKeys.FrameSize, (uint)_w, (uint)_h);
        MediaFactory.MFSetAttributeRatio(o, MediaTypeAttributeKeys.FrameRate, (uint)_fps, 1);
        MediaFactory.MFSetAttributeRatio(o, MediaTypeAttributeKeys.PixelAspectRatio, 1, 1);
        mft.SetOutputType(0, o, 0);

        var i = MediaFactory.MFCreateMediaType();
        i.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        i.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
        i.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);
        MediaFactory.MFSetAttributeSize(i, MediaTypeAttributeKeys.FrameSize, (uint)_w, (uint)_h);
        MediaFactory.MFSetAttributeRatio(i, MediaTypeAttributeKeys.FrameRate, (uint)_fps, 1);
        MediaFactory.MFSetAttributeRatio(i, MediaTypeAttributeKeys.PixelAspectRatio, 1, 1);
        mft.SetInputType(0, i, 0);

        try
        {
            var cur = mft.GetOutputCurrentType(0);
            _seqHeader = cur.GetBlob(MediaTypeAttributeKeys.MpegSequenceHeader);
        }
        catch { _seqHeader = Array.Empty<byte>(); }
        var info = mft.GetOutputStreamInfo(0);
        _providesSamples = (info.Flags & 0x100) != 0 || (info.Flags & 0x200) != 0;
    }

    public void RequestKeyFrame() { if (_codec != null) SetCodec(ForceKeyFrame, 1u); }

    /// <summary>Latest-frame-wins hand-off; older not-yet-encoded frames are dropped.</summary>
    public void Submit(ID3D11Texture2D nv12, long ptsMicros)
    {
        lock (_lock) _pending = (nv12, ptsMicros);
        _frameReady.Release();
    }

    void FeedLoop()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                _frameReady.Wait(ct);
                _needInput.Wait(ct);
                (ID3D11Texture2D tex, long pts)? p;
                lock (_lock) { p = _pending; _pending = null; }
                if (p == null) { _needInput.Release(); continue; }

                var buf = MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, p.Value.tex, 0, false);
                try { buf.CurrentLength = _w * _h * 3 / 2; } catch { }
                var sample = MediaFactory.MFCreateSample();
                sample.AddBuffer(buf);
                sample.SampleTime = p.Value.pts * 10;
                sample.SampleDuration = 10_000_000L / _fps;
                lock (_submitTimes) _submitTimes.Enqueue(Stopwatch.GetTimestamp());
                long tp = Stopwatch.GetTimestamp();
                _mft!.ProcessInput(0, sample, 0);
                _lastInputDone = Stopwatch.GetTimestamp();
                ProcInMs = ProcInMs * 0.9f + (_lastInputDone - tp) * 100f / Stopwatch.Frequency;
                sample.Dispose(); buf.Dispose();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Console.WriteLine("encoder feed error: " + ex.Message); }
    }

    void EventLoop()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var ev = _events!.GetEvent(0);
                switch (ev.EventType)
                {
                    case MediaEventTypes.TransformNeedInput: _needInput.Release(); break;
                    case MediaEventTypes.TransformHaveOutput: DrainOutput(); break;
                    case MediaEventTypes.Error: Console.WriteLine("encoder error event: " + ev.Status); break;
                }
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Console.WriteLine("encoder event error: " + ex.Message); }
    }

    void DrainOutput()
    {
        var odb = new OutputDataBuffer { StreamID = 0 };
        if (!_providesSamples)
        {
            var s = MediaFactory.MFCreateSample();
            s.AddBuffer(MediaFactory.MFCreateMemoryBuffer(_w * _h * 2));
            odb.Sample = s;
        }
        var r = _mft!.ProcessOutput(ProcessOutputFlags.None, 1, ref odb, out _);
        if (r.Failure)
        {
            if (r.Code == MF_E_TRANSFORM_STREAM_CHANGE)
            {
                try { var t = _mft.GetOutputAvailableType(0, 0); _mft.SetOutputType(0, t, 0); _seqHeader = t.GetBlob(MediaTypeAttributeKeys.MpegSequenceHeader); } catch { }
            }
            return;
        }
        using var sample = odb.Sample;
        odb.Events?.Dispose();
        if (sample == null) return;

        OutLagMs = OutLagMs * 0.9f + (Stopwatch.GetTimestamp() - _lastInputDone) * 100f / Stopwatch.Frequency;
        double ms = 0;
        lock (_submitTimes) if (_submitTimes.Count > 0) ms = (Stopwatch.GetTimestamp() - _submitTimes.Dequeue()) * 1000.0 / Stopwatch.Frequency;

        using var buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out IntPtr ptr, out _, out int len);
        byte[] data;
        try { data = new byte[len]; Marshal.Copy(ptr, data, 0, len); } finally { buffer.Unlock(); }

        bool key = MediaFactory.MFGetAttributeUInt32(sample, CleanPoint, 0) != 0;
        if (key && _seqHeader.Length > 0 && !H264.HasNal(data, 7))
        {
            var withHeader = new byte[_seqHeader.Length + data.Length];
            _seqHeader.CopyTo(withHeader, 0); data.CopyTo(withHeader, _seqHeader.Length);
            data = withHeader;
        }
        long pts = sample.SampleTime / 10;
        _onFrame(new EncodedFrame(Wire.FrameVideo(pts, key, data), key, data.Length, ms));
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _mft?.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
        try { _mft?.ProcessMessage(TMessageType.MessageCommandFlush, UIntPtr.Zero); } catch { }
        try { _mft?.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero); } catch { }
        try { MediaFactory.MFShutdownObject(_mft!); } catch { }   // unblocks GetEvent
        _eventThread?.Join(500); _feedThread?.Join(500);
        _events?.Dispose(); _mft?.Dispose(); _mgr?.Dispose();
        if (_codec != null) Marshal.ReleaseComObject(_codec);
    }
}

public static class H264
{
    public static bool HasNal(ReadOnlySpan<byte> d, int type)
    {
        for (int i = 0; i + 4 < d.Length; i++)
            if (d[i] == 0 && d[i + 1] == 0 && (d[i + 2] == 1 || (d[i + 2] == 0 && d[i + 3] == 1)))
            {
                int h = d[i + 2] == 1 ? i + 3 : i + 4;
                if (h < d.Length && (d[h] & 0x1F) == type) return true;
            }
        return false;
    }
}
