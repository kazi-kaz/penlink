using System.Globalization;

namespace PenLink;

public sealed class Options
{
    public string? TcpHost;                 // --tcp host[:port] (debug / Wi-Fi fallback). Default: USB.
    public int Port = 5005;                 // port the iPad app listens on
    public int Fps = 60;
    public int BitrateMbps = 40;
    public int MaxW = 2560, MaxH = 1700;   // cap on the encoded frame
    public int Monitor = 0;
    public RectI? Region;                   // --region x,y,w,h in virtual-screen pixels
    public bool FollowPhotoshop;
    public int NudgeMs = 4;                // re-send the last frame after this many ms of no change, to flush a holding encoder
    public bool Overlay = true;            // ring that shows the pen position on the monitor
    public bool Diag;                      // --diag: time the GPU colour-convert step separately
    public int Profile = 66;               // H.264 profile: 66 baseline (lowest latency), 77 main, 100 high
    public double PressureGamma = 1.0;     // <1 = softer (more pressure for light touch)
    public bool Tilt = true, FlipTiltX, FlipTiltY;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{a} needs a value");
            switch (a)
            {
                case "--tcp": o.TcpHost = Next(); break;
                case "--port": o.Port = int.Parse(Next()); break;
                case "--fps": o.Fps = Math.Clamp(int.Parse(Next()), 15, 120); break;
                case "--bitrate": o.BitrateMbps = Math.Clamp(int.Parse(Next()), 2, 200); break;
                case "--max-size": { var p = Next().Split('x'); o.MaxW = int.Parse(p[0]); o.MaxH = int.Parse(p[1]); break; }
                case "--monitor": o.Monitor = int.Parse(Next()); break;
                case "--region": { var p = Next().Split(',').Select(int.Parse).ToArray(); o.Region = new RectI(p[0], p[1], p[2], p[3]); break; }
                case "--profile": o.Profile = Next() switch { "baseline" => 66, "main" => 77, "high" => 100, var x => throw new ArgumentException("--profile baseline|main|high") }; break;
                case "--nudge-ms": o.NudgeMs = Math.Clamp(int.Parse(Next()), 1, 500); break;
                case "--no-overlay": o.Overlay = false; break;
                case "--diag": o.Diag = true; break;
                case "--follow-photoshop": o.FollowPhotoshop = true; break;
                case "--pressure-gamma": o.PressureGamma = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--no-tilt": o.Tilt = false; break;
                case "--flip-tilt-x": o.FlipTiltX = true; break;
                case "--flip-tilt-y": o.FlipTiltY = true; break;
                case "-h": case "--help": PrintHelp(); Environment.Exit(0); break;
                default: throw new ArgumentException($"Unknown option {a} (try --help)");
            }
        }
        return o;
    }

    static void PrintHelp() => Console.WriteLine("""
        PenLinkHost - use an iPad as a low-latency pen display for Photoshop

          (no args)               connect to the iPad over USB (needs iTunes / Apple Devices installed)
          --tcp HOST[:PORT]       connect over the network instead (debugging / Wi-Fi fallback)
          --port N                port the iPad app listens on            [5005]
          --fps N                 target frame rate                       [60]
          --bitrate MBPS          H.264 bitrate in Mbit/s                 [40]
          --max-size WxH          cap for the encoded frame               [2560x1700]
          --monitor N             which monitor to capture                [0]
          --follow-photoshop      stream only the Photoshop window (tracks it as you move/resize it)
          --region X,Y,W,H        stream a fixed desktop rectangle (virtual-screen pixels)
          --profile P             baseline | main | high                  [baseline]
          --nudge-ms N            flush the encoder N ms after the last change [4]
          --no-overlay            do not draw the pen-position ring on the monitor
          --diag                  extra timing in the stats line (slightly slower)
          --pressure-gamma G      <1 = lighter touch gives more pressure  [1.0]
          --no-tilt               do not send pen tilt
          --flip-tilt-x/-y        invert tilt axis if brush tilt feels backwards
        """);
}
