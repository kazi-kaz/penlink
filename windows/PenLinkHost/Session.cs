using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;

namespace PenLink;

/// <summary>One connected iPad: capture → encode → send, and receive pen / gesture / key input.</summary>
public sealed class Session
{
    public static void Run(Socket sock, Options opt, CancellationToken ct)
    {
        sock.NoDelay = true;
        sock.SendBufferSize = 1 << 20;
        var wire = new Wire(sock);

        // 1. Hello from the iPad tells us its drawing-area size and whether it can hover.
        sock.ReceiveTimeout = 10_000;
        if (!wire.Read(out var t, out var hello) || t != Msg.Hello || hello.Length < 6) throw new IOException("iPad did not send Hello");
        sock.ReceiveTimeout = 0;
        int viewW = BinaryPrimitives.ReadUInt16LittleEndian(hello), viewH = BinaryPrimitives.ReadUInt16LittleEndian(hello.AsSpan(2));
        int devFps = hello[4];
        bool hover = (hello[5] & 1) != 0;
        int fps = Math.Min(opt.Fps, Math.Max(30, devFps));

        // 2. Choose an even encoded size that fits both the iPad screen and our cap, keeping the iPad's aspect ratio.
        double sc = Math.Min(1.0, Math.Min((double)opt.MaxW / viewW, (double)opt.MaxH / viewH));
        int encW = Math.Max(64, (int)(viewW * sc) & ~1), encH = Math.Max(64, (int)(viewH * sc) & ~1);
        Console.WriteLine($"iPad view {viewW}x{viewH} @{devFps}Hz hover={hover} -> encoding {encW}x{encH} @{fps}fps, {opt.BitrateMbps} Mbit/s");

        using var capture = new CapturePipeline(opt, encW, encH);
        Console.WriteLine($"Capturing monitor {opt.Monitor} on GPU \"{capture.AdapterName}\": source {capture.Mapping.Src}");

        // 3. Send queue with a "latest frame wins" policy so a slow link never builds up latency.
        var queue = new Queue<EncodedFrame>();
        var qlock = new object();
        var qsignal = new SemaphoreSlim(0);
        bool needKey = false; long dropped = 0, sentFrames = 0, sentBytes = 0, captured = 0, encoded = 0, sendMsTicks = 0; double encMsSum = 0; long encMsN = 0;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;

        H264Encoder? enc = null;
        enc = new H264Encoder(capture.Device, encW, encH, fps, opt.BitrateMbps * 1_000_000, capture.VendorId, opt.Profile, f =>
        {
            encoded++;
            lock (qlock)
            {
                if (needKey) { if (!f.Key) { dropped++; return; } needKey = false; }
                if (queue.Count >= 3) { dropped += queue.Count; queue.Clear(); needKey = !f.Key; if (needKey) { dropped++; enc!.RequestKeyFrame(); return; } }
                queue.Enqueue(f);
                encMsSum += f.EncodeMs; encMsN++;
            }
            qsignal.Release();
        });
        Console.WriteLine("Encoder: " + enc.Name);

        var pen = new PenInjector(opt, () => capture.Mapping);
        var keys = new ShortcutInjector(() => capture.Mapping);

        try
        {
            var cfg = new byte[6];
            BinaryPrimitives.WriteUInt16LittleEndian(cfg, (ushort)encW);
            BinaryPrimitives.WriteUInt16LittleEndian(cfg.AsSpan(2), (ushort)encH);
            cfg[4] = (byte)fps;
            wire.Send(Msg.Config, cfg);
            enc.RequestKeyFrame();

            var captureThread = new Thread(() =>
            {
                try { capture.Run((tex, pts) => { captured++; enc.Submit(tex, pts); }, token); }
                catch (Exception ex) { if (!token.IsCancellationRequested) Console.WriteLine("capture stopped: " + ex.Message); linked.Cancel(); }
            }) { IsBackground = true, Name = "capture", Priority = ThreadPriority.AboveNormal };
            captureThread.Start();

            var sendThread = new Thread(() =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        qsignal.Wait(token);
                        EncodedFrame f;
                        lock (qlock) { if (queue.Count == 0) continue; f = queue.Dequeue(); }
                        long t0 = Stopwatch.GetTimestamp();
                        wire.SendFramed(f.Framed);
                        sendMsTicks += Stopwatch.GetTimestamp() - t0;
                        sentFrames++; sentBytes += f.Bytes;
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!token.IsCancellationRequested) Console.WriteLine("send stopped: " + ex.Message); linked.Cancel(); }
            }) { IsBackground = true, Name = "send", Priority = ThreadPriority.AboveNormal };
            sendThread.Start();

            var statsThread = new Thread(() =>
            {
                long lf = 0, lb = 0, ld = 0, lc = 0, le = 0, ls = 0; var sw = Stopwatch.StartNew();
                while (!token.IsCancellationRequested)
                {
                    Thread.Sleep(2000);
                    double s = sw.Elapsed.TotalSeconds; sw.Restart();
                    double ms; lock (qlock) { ms = encMsN > 0 ? encMsSum / encMsN : 0; encMsSum = 0; encMsN = 0; }
                    long f = sentFrames, b = sentBytes, d = dropped;
                    long c = captured, e = encoded, st = sendMsTicks;
                    double sendMs = f > lf ? (st - ls) * 1000.0 / Stopwatch.Frequency / (f - lf) : 0;
                    Console.WriteLine($"  capture {(c - lc) / s,5:F1} | encoded {(e - le) / s,5:F1} | sent {(f - lf) / s,5:F1} fps  {(b - lb) * 8 / s / 1e6,5:F1} Mbit/s  encode {ms,4:F1} ms  send {sendMs,4:F1} ms/frame  dropped {d - ld}" + (opt.Diag ? $"  | GPU blit {capture.BlitMsAvg,4:F1} ms, ProcessInput {enc!.ProcInMs,4:F1} ms, last-input->output {enc.OutLagMs,4:F1} ms" : ""));
                    lf = f; lb = b; ld = d; lc = c; le = e; ls = st;
                }
            }) { IsBackground = true };
            statsThread.Start();

            using var _ = token.Register(() => { try { sock.Shutdown(SocketShutdown.Both); } catch { } });

            // 4. Receive loop.
            while (!token.IsCancellationRequested && wire.Read(out var type, out var p))
            {
                switch (type)
                {
                    case Msg.Pen:
                        int n = p[0];
                        for (int i = 0; i < n && 1 + (i + 1) * 24 <= p.Length; i++)
                        {
                            var r = p.AsSpan(1 + i * 24, 24);
                            pen.Handle(r[0], F(r, 4), F(r, 8), F(r, 12), F(r, 16), F(r, 20), hover);
                        }
                        break;
                    case Msg.Pan: keys.Pan(p[0], F(p, 1), F(p, 5)); break;
                    case Msg.Zoom: keys.Zoom(p[0], F(p, 1), F(p, 5), F(p, 9)); break;
                    case Msg.Key: keys.Key(p[0] != 0, BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(1))); break;
                    case Msg.Tap: keys.Tap(p[0]); break;
                    case Msg.RequestKeyframe: enc.RequestKeyFrame(); break;
                    case Msg.Ping: wire.Send(Msg.Pong, p); break;
                }
            }
        }
        finally
        {
            linked.Cancel();
            try { pen.Dispose(); } catch { }
            try { keys.Dispose(); } catch { }
            try { enc.Dispose(); } catch { }
            try { sock.Dispose(); } catch { }
        }
    }

    static float F(ReadOnlySpan<byte> b, int off) => BitConverter.ToSingle(b.Slice(off, 4));
}
