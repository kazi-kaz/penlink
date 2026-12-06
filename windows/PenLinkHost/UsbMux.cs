using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace PenLink;

/// <summary>
/// Talks to Apple's usbmuxd (installed on Windows by iTunes / the "Apple Devices" Store app) on
/// 127.0.0.1:27015 and opens a TCP tunnel to a port the iPad app is listening on, over the USB cable.
/// </summary>
public static class UsbMux
{
    const int MuxPort = 27015;

    public static bool ServiceReachable()
    {
        try { using var s = Open(); return true; } catch { return false; }
    }

    static Socket Open()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        s.Connect(new IPEndPoint(IPAddress.Loopback, MuxPort));
        return s;
    }

    /// <summary>Tries every attached USB iPad; returns a connected tunnel or null.</summary>
    public static Socket? TryConnect(int devicePort, out string status)
    {
        status = "";
        Socket ctl;
        try { ctl = Open(); }
        catch { status = "Apple USB service not reachable (install iTunes or the 'Apple Devices' app from the Microsoft Store)."; return null; }

        List<(long id, string serial)> devices;
        using (ctl)
        {
            Send(ctl, Dict(("MessageType", "ListDevices")));
            var reply = Receive(ctl);
            devices = new();
            if (reply.TryGetValue("DeviceList", out var dl) && dl is List<object> list)
                foreach (var d in list.OfType<Dictionary<string, object>>())
                {
                    var props = d.GetValueOrDefault("Properties") as Dictionary<string, object>;
                    if (props == null) continue;
                    if ((props.GetValueOrDefault("ConnectionType") as string) != "USB") continue;
                    devices.Add((Convert.ToInt64(d["DeviceID"], CultureInfo.InvariantCulture),
                                 props.GetValueOrDefault("SerialNumber") as string ?? "?"));
                }
        }
        if (devices.Count == 0) { status = "No iPad detected over USB (plug in, unlock, tap 'Trust')."; return null; }

        foreach (var (id, serial) in devices)
        {
            Socket s;
            try { s = Open(); } catch { continue; }
            int swapped = ((devicePort & 0xFF) << 8) | (devicePort >> 8);
            Send(s, Dict(("MessageType", "Connect"), ("DeviceID", id), ("PortNumber", (long)swapped)));
            var r = Receive(s);
            long code = r.TryGetValue("Number", out var n) ? Convert.ToInt64(n, CultureInfo.InvariantCulture) : -1;
            if (code == 0) { status = $"Connected to iPad {serial} over USB"; return s; }
            s.Dispose();
            status = code == 3
                ? "iPad found, but the PenLink app isn't running / listening yet - open it on the iPad."
                : $"usbmuxd Connect failed (code {code}).";
        }
        return null;
    }

    // ---- plist helpers -----------------------------------------------------------------------

    static byte[] Dict(params (string k, object v)[] items)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?><!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\"><plist version=\"1.0\"><dict>");
        void Kv(string k, object v)
        {
            sb.Append("<key>").Append(k).Append("</key>");
            if (v is string s) sb.Append("<string>").Append(System.Security.SecurityElement.Escape(s)).Append("</string>");
            else sb.Append("<integer>").Append(Convert.ToInt64(v, CultureInfo.InvariantCulture)).Append("</integer>");
        }
        Kv("ClientVersionString", "penlink"); Kv("ProgName", "penlink");
        foreach (var (k, v) in items) Kv(k, v);
        sb.Append("</dict></plist>");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    static int _tag = 1;
    static void Send(Socket s, byte[] plist)
    {
        var buf = new byte[16 + plist.Length];
        BitConverter.GetBytes(buf.Length).CopyTo(buf, 0);   // length (LE)
        BitConverter.GetBytes(1).CopyTo(buf, 4);             // version 1 (plist protocol)
        BitConverter.GetBytes(8).CopyTo(buf, 8);             // message type: plist
        BitConverter.GetBytes(_tag++).CopyTo(buf, 12);       // tag
        plist.CopyTo(buf, 16);
        s.Send(buf);
    }

    static Dictionary<string, object> Receive(Socket s)
    {
        var hdr = ReadExact(s, 16);
        int len = BitConverter.ToInt32(hdr, 0);
        if (len < 16 || len > 1 << 20) throw new InvalidDataException("bad usbmuxd reply");
        var body = ReadExact(s, len - 16);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var xr = XmlReader.Create(new StringReader(Encoding.UTF8.GetString(body)), settings);
        var doc = XDocument.Load(xr);
        var dict = doc.Root?.Element("dict");
        return dict == null ? new() : ParseDict(dict);
    }

    static byte[] ReadExact(Socket s, int n)
    {
        var b = new byte[n]; int off = 0;
        while (off < n) { int r = s.Receive(b, off, n - off, SocketFlags.None); if (r <= 0) throw new IOException("usbmuxd closed"); off += r; }
        return b;
    }

    static Dictionary<string, object> ParseDict(XElement e)
    {
        var d = new Dictionary<string, object>();
        var kids = e.Elements().ToList();
        for (int i = 0; i + 1 < kids.Count; i += 2) d[kids[i].Value] = ParseNode(kids[i + 1]);
        return d;
    }

    static object ParseNode(XElement e) => e.Name.LocalName switch
    {
        "dict" => ParseDict(e),
        "array" => e.Elements().Select(ParseNode).ToList(),
        "integer" => long.Parse(e.Value, CultureInfo.InvariantCulture),
        "real" => double.Parse(e.Value, CultureInfo.InvariantCulture),
        "true" => true,
        "false" => false,
        _ => e.Value,
    };
}
