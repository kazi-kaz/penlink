using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace PenLink;

static class Program
{
    static int Main(string[] args)
    {
        Options opt;
        try { opt = Options.Parse(args); }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 2; }

        Console.WriteLine("PenLink host - Ctrl+C to quit");
        Win32.timeBeginPeriod(1);
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; } catch { }

        if (opt.Overlay) { try { Overlay.Start(); } catch (Exception ex) { Console.WriteLine("overlay disabled: " + ex.Message); } }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        string lastStatus = "";
        while (!cts.IsCancellationRequested)
        {
            Socket? sock = null;
            try
            {
                if (opt.TcpHost != null) sock = ConnectTcp(opt.TcpHost, opt.Port);
                else sock = UsbMux.TryConnect(opt.Port, out var status) ?? Note(ref lastStatus, status);
            }
            catch (Exception ex) { Note(ref lastStatus, "connect: " + ex.Message); }

            if (sock == null) { cts.Token.WaitHandle.WaitOne(1000); continue; }

            Console.WriteLine("Connected.");
            lastStatus = "";
            try { Session.Run(sock, opt, cts.Token); }
            catch (Exception ex) { Console.WriteLine("Session ended: " + ex.Message); }
            Console.WriteLine("Disconnected. Waiting for the iPad...");
        }
        return 0;
    }

    static Socket? Note(ref string last, string status)
    {
        if (status.Length > 0 && status != last) { Console.WriteLine(status); last = status; }
        return null;
    }

    static Socket? ConnectTcp(string hostPort, int defaultPort)
    {
        var parts = hostPort.Split(':');
        int port = parts.Length > 1 ? int.Parse(parts[1]) : defaultPort;
        var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try { s.Connect(parts[0], port); return s; }
        catch { s.Dispose(); return null; }
    }
}
