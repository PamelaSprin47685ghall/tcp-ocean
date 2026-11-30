using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.FSharp.Core;
using Tbt.Carrier;
using Tbt.Contracts;
using Tbt.Session;
using static Tbt.Session.Handshake;

namespace Tbt.NativeLib;

/// <summary>
/// Android / NativeLib client entry: handshake over protected path sockets,
/// then carry TUN-captured TCP flows on the session. Not used by
/// <c>tbtun client</c>.
/// </summary>
internal static class ClientHost
{
    public static int Start(HostOptions o, int epoch)
    {
        var entropy = new HostRuntime.HostEntropy();
        var clock = new CachedClock(new HostRuntime.HostClock(), null, null);
        PathLink? link0 = null;
        Tbt.Session.SessionParams p;
        int helloMaxPaths;

        // A stop may have returned before this attempt built anything. Stop
        // advanced _epoch, so ClearReservation(old epoch) is a safe no-op.
        if (!HostRuntime.IsEpochActive(epoch))
        {
            HostRuntime.ClearReservation(epoch);
            return TbtErr.Busy;
        }

        try
        {
            var accepted = HandshakePath(o, entropy, epoch, pathId: 0, incarnation: 0, existing: null, joinMaxPaths: 0);
            if (!HostRuntime.IsEpochActive(epoch))
            {
                accepted.Link?.Close();
                HostRuntime.ClearReservation(epoch);
                return TbtErr.Busy;
            }
            if (accepted.Error != 0)
                return accepted.Error;
            link0 = accepted.Link!;
            p = accepted.Params;
            helloMaxPaths = accepted.MaxPaths;
        }
        catch (Exception)
        {
            return TbtErr.Handshake;
        }

        var bridge = new FlowBridge(FSharpValueOption<EndPoint>.ValueNone);
        var d = SessionConfigModule.defaults;
        var config = new SessionConfig(
            d.Rho,
            1024,
            d.MaxRows,
            d.MaxPaths,
            d.TxQueueCells,
            d.OrdinaryQueueCells,
            d.Credit,
            false,
            d.RepairClockMode,
            // Adaptive FEC is on by default in the CLI; the native host follows it.
            true,
            d.RhoMin,
            d.RhoMax,
            d.RhoFloor,
            d.RhoGain,
            d.FecWindowCells);
        var session = new Tbt.Session.Session(Role.Client, p, bridge, clock, config);
        bridge.Attach(session);
        // F# optional arguments surface to C# as required FSharpOption slots.
        // The native host keeps the synchronous path, so both async hooks stay null.
        var carrier = new SessionCarrier(session, bridge, null, null, null, null,
                                        Microsoft.FSharp.Core.FSharpOption<int>.None,
                                        Microsoft.FSharp.Core.FSharpOption<int>.None,
                                        Microsoft.FSharp.Core.FSharpOption<int>.None,
                                        // --rate-group-bdp-exp and --policed-passthrough stay off on the native host.
                                        Microsoft.FSharp.Core.FSharpOption<bool>.None,
                                        Microsoft.FSharp.Core.FSharpOption<bool>.None);
        carrier.AddPath(link0);
        var pending = new ConcurrentQueue<PathLink>();

        // Called only when the epoch is gone. Release every resource this
        // attempt owns; the host TUN fd is owned by the host and never touched.
        void ReleaseAttempt()
        {
            try { if (session.CloseState == CloseState.Open) session.Close(0); } catch { }
            try { carrier.Close(); } catch { }
            while (pending.TryDequeue(out PathLink? queued) && queued is not null)
            {
                try { queued.Close(); } catch { }
            }
        }

        int want = Math.Max(1, o.PathCount);
        int maxPaths = Math.Max(1, helloMaxPaths);
        for (int id = 1; id < Math.Min(want, maxPaths); id++)
        {
            if (!HostRuntime.IsEpochActive(epoch))
            {
                ReleaseAttempt();
                HostRuntime.ClearReservation(epoch);
                return TbtErr.Busy;
            }
            try
            {
                var j = HandshakePath(o, entropy, epoch, pathId: id, incarnation: 1, existing: p, joinMaxPaths: maxPaths);
                if (!HostRuntime.IsEpochActive(epoch))
                {
                    j.Link?.Close();
                    ReleaseAttempt();
                    HostRuntime.ClearReservation(epoch);
                    return TbtErr.Busy;
                }
                if (j.Error == 0 && j.Link is not null)
                {
                    j.Link.PathId = (ushort)id;
                    j.Link.Incarnation = 1u;
                    pending.Enqueue(j.Link);
                }
                else
                    j.Link?.Close();
            }
            catch (Exception)
            {
            }
        }
        DrainPending(carrier, pending);

        // Last chance before the TUN capture is created: do not attach the
        // capture at all if a stop has already returned.
        if (!HostRuntime.IsEpochActive(epoch))
        {
            ReleaseAttempt();
            HostRuntime.ClearReservation(epoch);
            return TbtErr.Busy;
        }

        var capture = new CaptureStack(o.TunFd, bridge, clock);
        HostRuntime.SetNonblock(o.TunFd);

        var thread = new Thread(() => Worker(o.TunFd, session, carrier, capture, pending, clock))
        {
            IsBackground = true,
            Name = "tbt-client",
        };
        try
        {
            if (!HostRuntime.RegisterAndStart(thread, o.TunFd, epoch))
            {
                // A stop overtook this start while it was handshaking. Release
                // everything this attempt built; the slot belongs to the stop.
                capture.Dispose();
                carrier.Close();
                return TbtErr.Busy;
            }
        }
        catch (Exception)
        {
            // RegisterAndStart rolled the slot back; only this attempt's own
            // resources remain to release.
            capture.Dispose();
            carrier.Close();
            return TbtErr.Thread;
        }
        return TbtErr.Ok;
    }

    private static void DrainPending(SessionCarrier carrier, ConcurrentQueue<PathLink> pending)
    {
        while (pending.TryDequeue(out PathLink? link) && link is not null)
            carrier.AddPath(link);
    }

    private static void Worker(int fd, Tbt.Session.Session session, SessionCarrier carrier, CaptureStack capture,
        ConcurrentQueue<PathLink> pending, CachedClock clock)
    {
        try
        {
            using var poller = new Poller();
            using (capture)
            {
                while (Volatile.Read(ref HostRuntime.Running) != 0 && carrier.Alive)
                {
                    DrainPending(carrier, pending);
                    poller.WatchFd(fd);
                    carrier.Watch(poller);
                    // WaitMs() is milliseconds; Poller.Wait takes microseconds, and Client.fs has
                    // always scaled it. This host did not: it slept 2 us where the token limiter
                    // asked for 2 ms and 5 ms where it asked for 5 s, so every token-limited
                    // round re-entered Service at the poll rate and burned a core on a 2-vCPU
                    // host while the IO threads starved. Cap the long branch at one second,
                    // which is the default cadence this loop publishes stats at anyway.
                    int waitMs = carrier.WaitMs();
                    int waitUs = waitMs <= 0 ? waitMs : waitMs * 1000;
                    if (waitUs > 1_000_000) waitUs = 1_000_000;
                    poller.Wait(waitUs);
                    clock.Tick();
                    capture.Receive();
                    capture.Service();
                    carrier.Service(poller);
                    HostRuntime.PublishStats(
                        "state=running tun_fd=" + fd
                        + " " + capture.Describe()
                        + " " + carrier.Describe()
                        + " protect_calls=" + Volatile.Read(ref HostRuntime.ProtectCalls)
                        + " notsent_source=" + HostRuntime.NotSentSource()
                        + " " + Platform.describe());
                }
                if (session.CloseState == CloseState.Open)
                    session.Close(0);
                carrier.Close();
            }
        }
        catch (Exception ex)
        {
            HostRuntime.PublishStats("state=error " + ex.GetType().Name + " " + ex.Message);
            try { carrier.Close(); } catch { }
        }
    }

    private readonly struct PathAttempt
    {
        public int Error { get; init; }
        public PathLink? Link { get; init; }
        public Tbt.Session.SessionParams Params { get; init; }
        public int MaxPaths { get; init; }
    }

    /// <summary>Connect a path socket, calling protect(fd) before connect.</summary>
    private static PathAttempt HandshakePath(HostOptions o, IEntropy entropy, int epoch, int pathId, uint incarnation,
        Tbt.Session.SessionParams? existing, int joinMaxPaths = 0)
    {
        var socket = new Socket(o.Server.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            SocketTuning.path(socket, o.WindowClamp);
            int fd = (int)socket.Handle;
            if (HostRuntime.CallProtect(fd) == 0)
            {
                socket.Dispose();
                return new PathAttempt { Error = TbtErr.Protect };
            }
            // A stop may have returned while protect(fd) blocked. Do not
            // connect or hand off this socket if the start is already stale.
            if (!HostRuntime.IsEpochActive(epoch))
            {
                socket.Dispose();
                HostRuntime.ClearReservation(epoch);
                return new PathAttempt { Error = TbtErr.Busy };
            }
            socket.ReceiveTimeout = o.TimeoutMs;
            socket.SendTimeout = o.TimeoutMs;
            var connect = socket.ConnectAsync(o.Server);
            if (!connect.Wait(o.TimeoutMs))
            {
                socket.Dispose();
                return new PathAttempt { Error = TbtErr.Handshake };
            }
            connect.GetAwaiter().GetResult();
            if (!HostRuntime.IsEpochActive(epoch))
            {
                socket.Dispose();
                HostRuntime.ClearReservation(epoch);
                return new PathAttempt { Error = TbtErr.Busy };
            }

            byte[] boot;
            if (existing is null)
            {
                var offer = new ClientOffer(
                    o.Psk, Guid.NewGuid(), entropy,
                    (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    o.Mss, Math.Max(1, o.PathCount),
                    // Align with the default window-codec server: negotiate WindowCode so
                    // Session enables window codec from the agreed Caps after handshake.
                    null, null, null, null, null,
                    FSharpOption<Tbt.Crypto.Bootstrap.WindowOffer.Params>.Some(
                        Tbt.Crypto.Bootstrap.WindowOffer.defaults));
                boot = offer.Frame;
                var got = Bootstrap(socket, o, boot);
                if (!HostRuntime.IsEpochActive(epoch))
                {
                    if (got.Link is not null) got.Link.Close(); else socket.Dispose();
                    HostRuntime.ClearReservation(epoch);
                    return new PathAttempt { Error = TbtErr.Busy };
                }
                if (got.Error != 0)
                    return new PathAttempt { Error = got.Error };
                var acc = offer.TryAccept(new ReadOnlySpan<byte>(got.Reply!));
                if (acc.IsNone)
                {
                    got.Link!.Close();
                    return new PathAttempt { Error = TbtErr.Handshake };
                }
                var tup = acc.Value;
                got.Link!.Socket.Blocking = false;
                return new PathAttempt { Error = 0, Link = got.Link, Params = tup.Item1, MaxPaths = (int)tup.Item2.MaxPaths };
            }
            else
            {
                var p = existing.Value;
                int joinMax = joinMaxPaths > 0 ? joinMaxPaths : Math.Max(1, o.PathCount);
                var join = new JoinOffer(
                    p.Keys.PathKey, entropy, p.Keys.SessionId, p.Symbol, p.Caps,
                    joinMax, (ushort)pathId, incarnation, o.Mss,
                    FSharpOption<byte>.Some(p.Keys.Suite));
                boot = join.Frame;
                var got = Bootstrap(socket, o, boot);
                if (!HostRuntime.IsEpochActive(epoch))
                {
                    if (got.Link is not null) got.Link.Close(); else socket.Dispose();
                    HostRuntime.ClearReservation(epoch);
                    return new PathAttempt { Error = TbtErr.Busy };
                }
                if (got.Error != 0)
                    return new PathAttempt { Error = got.Error };
                if (join.TryAccept(new ReadOnlySpan<byte>(got.Reply!)).IsNone)
                {
                    got.Link!.Close();
                    return new PathAttempt { Error = TbtErr.Handshake };
                }
                got.Link!.Socket.Blocking = false;
                return new PathAttempt { Error = 0, Link = got.Link, Params = p };
            }
        }
        catch (Exception)
        {
            socket.Dispose();
            return new PathAttempt { Error = TbtErr.Handshake };
        }
    }

    private readonly struct BootGot
    {
        public int Error { get; init; }
        public PathLink? Link { get; init; }
        public byte[]? Reply { get; init; }
    }

    private static BootGot Bootstrap(Socket socket, HostOptions o, byte[] boot)
    {
        var link = new PathLink(socket, SocketTuning.probe());
        try
        {
            byte[] head = Handshake.requestHead(o.Host);
            link.Queue(head);
            link.Queue(boot);
            while (!link.TxIdle)
            {
                if (link.Send() != IoResult.Progress)
                {
                    link.Close();
                    return new BootGot { Error = TbtErr.Handshake };
                }
            }
            bool failed = false;
            byte[]? result = null;
            var deadline = Environment.TickCount64 + o.TimeoutMs;
            while (result is null)
            {
                if (Environment.TickCount64 > deadline)
                {
                    link.Close();
                    return new BootGot { Error = TbtErr.Handshake };
                }
                IoResult r = link.Receive();
                if (r == IoResult.Closed)
                {
                    link.Close();
                    return new BootGot { Error = TbtErr.Handshake };
                }
                Span<byte> reply = default;
                if (link.TryTakeHead(ref failed) && link.TryTakeFrame(ref reply))
                    result = reply.ToArray();
                else if (failed)
                {
                    link.Close();
                    return new BootGot { Error = TbtErr.Handshake };
                }
                else if (r == IoResult.WouldBlock)
                {
                    // Block in the kernel for readability instead of waking
                    // every 5 ms. The deadline is still checked each pass.
                    long left = deadline - Environment.TickCount64;
                    if (left > 0)
                    {
                        int waitUs = (int)Math.Min(left * 1000L, 1_000_000L);
                        socket.Poll(waitUs, SelectMode.SelectRead);
                    }
                }
            }
            return new BootGot { Error = 0, Link = link, Reply = result };
        }
        catch (Exception)
        {
            link.Close();
            return new BootGot { Error = TbtErr.Handshake };
        }
    }
}

/// <summary>Parsed start options for the NativeLib client entry.</summary>
internal sealed class HostOptions
{
    public int TunFd;
    public int WindowClamp;
    public int PathCount = 1;
    public int Mss = 1448;
    public int TimeoutMs = 3000;
    public IPEndPoint Server = new(IPAddress.Loopback, 0);
    public byte[] Psk = Array.Empty<byte>();
    public string Host = "127.0.0.1";
}
