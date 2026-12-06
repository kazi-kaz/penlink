using System.Buffers.Binary;
using System.Net.Sockets;

namespace PenLink;

/// <summary>
/// Wire format (all integers little-endian): [u8 type][u32 payloadLength][payload].
///
///  Hello  (iPad→PC)  u16 viewW, u16 viewH, u8 maxFps, u8 flags(bit0 = pencil hover supported)
///  Config (PC→iPad)  u16 encW, u16 encH, u8 fps, u8 reserved
///  Video  (PC→iPad)  u64 ptsMicros, u8 flags(bit0 = keyframe), H.264 Annex-B access unit
///  Pen    (iPad→PC)  u8 count, count × { u8 phase, u8 flags, u16 reserved, f32 x, f32 y, f32 pressure, f32 altitude, f32 azimuth }
///                    phase: 0 hover, 1 down, 2 move, 3 up, 4 leave. x/y are 0..1 inside the encoded frame.
///  Pan    (iPad→PC)  u8 phase(0 begin,1 move,2 end), f32 x, f32 y   (two-finger centroid, 0..1)
///  Zoom   (iPad→PC)  u8 phase(0 begin,1 move,2 end), f32 scale, f32 x, f32 y  (scale is cumulative since begin)
///  Key    (iPad→PC)  u8 down(1)/up(0), u16 windowsVirtualKey
///  Tap    (iPad→PC)  u8 fingerCount
///  RequestKeyframe (iPad→PC) empty
///  Ping   (iPad→PC)  u64 token      Pong (PC→iPad) echoes the payload
/// </summary>
public enum Msg : byte
{
    Hello = 1, Config = 2, Video = 3, Pen = 4, Pan = 5, Zoom = 6, Key = 7,
    RequestKeyframe = 8, Ping = 9, Pong = 10, Tap = 11,
}

public sealed class Wire
{
    readonly Socket _s;
    readonly object _writeLock = new();
    public Wire(Socket s) { _s = s; }

    public void Send(Msg type, ReadOnlySpan<byte> payload)
    {
        var buf = new byte[5 + payload.Length];
        buf[0] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(1), payload.Length);
        payload.CopyTo(buf.AsSpan(5));
        SendFramed(buf);
    }

    /// <summary>Builds a complete, ready-to-send Video message (header + pts + flags + data).</summary>
    public static byte[] FrameVideo(long ptsMicros, bool key, ReadOnlySpan<byte> data)
    {
        var buf = new byte[5 + 9 + data.Length];
        buf[0] = (byte)Msg.Video;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(1), 9 + data.Length);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(5), ptsMicros);
        buf[13] = (byte)(key ? 1 : 0);
        data.CopyTo(buf.AsSpan(14));
        return buf;
    }

    public void SendFramed(byte[] framed)
    {
        lock (_writeLock)
        {
            int off = 0;
            while (off < framed.Length)
                off += _s.Send(framed, off, framed.Length - off, SocketFlags.None);
        }
    }

    public bool Read(out Msg type, out byte[] payload)
    {
        type = 0; payload = Array.Empty<byte>();
        var hdr = new byte[5];
        if (!ReadExact(hdr, 5)) return false;
        type = (Msg)hdr[0];
        int len = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(1));
        if (len < 0 || len > 1 << 20) throw new InvalidDataException($"bad message length {len}");
        payload = new byte[len];
        return len == 0 || ReadExact(payload, len);
    }

    bool ReadExact(byte[] buf, int n)
    {
        int off = 0;
        while (off < n)
        {
            int r = _s.Receive(buf, off, n - off, SocketFlags.None);
            if (r <= 0) return false;
            off += r;
        }
        return true;
    }
}
