/// Kernel TCP carrier settings (spec 6.8 write gating). The Linux parts sit behind
/// INotSentProbe; other systems use the fallback, which only knows "socket writable".
namespace Tbt.Carrier

open System
open System.Net.Sockets
open System.Text

/// Bytes the kernel holds for a socket that it did not send yet.
type INotSentProbe =
    /// The unsent byte count, or -1 when the system cannot tell.
    abstract NotSent: socket: Socket -> int

/// Linux: ioctl SIOCOUTQNSD (only constructed when the probe succeeded).
[<Sealed>]
type LinuxNotSentProbe() =
    interface INotSentProbe with
        member _.NotSent(socket) = Native.trySiocoutqnsd socket.Handle

/// Android / Linux-layout TCP_INFO.tcpi_notsent_bytes, when SIOCOUTQNSD is absent.
[<Sealed>]
type TcpInfoNotSentProbe() =
    interface INotSentProbe with
        member _.NotSent(socket) =
            match KernelTcpInfo.tryRead socket with
            | ValueSome info when info.NotSentBytes >= 0L && info.NotSentBytes <= int64 Int32.MaxValue ->
                int info.NotSentBytes
            | _ -> -1

[<Sealed>]
type NoNotSentProbe() =
    interface INotSentProbe with
        member _.NotSent(_) = -1

module SocketTuning =
    /// Unsent bytes per path that the gate allows (spec 6.8: about 16 KiB).
    [<Literal>]
    let NotSentLimit = 16384

    /// Accepted request range for the experiment switch; the product default is unchanged.
    let notsentLowatFor (requested: int) =
        if requested < 4096 then 4096
        elif requested > 262144 then 262144
        else requested

    /// Async tx slots per path. The ring is the only place a frame can wait before send(2),
    /// so by Little's law it caps a path at `slots * frameLength / RTT`: 16 slots at 2 KiB is
    /// 32 KiB, i.e. 17 Mbit/s on a 341 ms path. The live 24 %-loss run measured exactly that
    /// (19.4 Mbit/s) while the carrier itself was saturated. 64 slots is 128 KiB per path
    /// (4 MiB across 32 pooled paths), and up to 256 is allowed for a long-RTT link.
    let txSlotsFor (requested: int) =
        if requested < 16 then 16
        elif requested > 256 then 256
        else requested

    /// A carrier path whose sent data stays unacknowledged this long is dead.
    /// Linux RTO starts near 200 ms and backs off; 30 s is five to six retries,
    /// which the live 314 ms / 18-27 % loss path can still recover, while a
    /// half-open path (peer process gone, FIN/RST lost) produces nothing.
    [<Literal>]
    let UserTimeoutMs = 30000

    /// Requested TCP_USER_TIMEOUT, clamped. Zero disables the option and keeps
    /// the pre-2026-11-20-16 behaviour exactly.
    let userTimeoutMsFor (requested: int) =
        if requested <= 0 then 0
        elif requested < 1000 then 1000
        elif requested > 300000 then 300000
        else requested

    /// Pass 1 of the write gate admits a path whose unsent queue is at most this.
    /// Zero was too strict for a long-RTT bundle: with 256 paths alive, every path
    /// almost always has a few hundred bytes unsent, so only one or two passed and
    /// the rest waited for their turn in the `next` rotation (about 6 frames per
    /// second per path). A probe that cannot tell (-1) also passes.
    [<Literal>]
    let GatePass1Limit = 4096

    /// Pass 2 relaxes the gate to this. The planning BDP at 310 ms and 200 Mbit/s
    /// is 7.75 MB, so 256 KiB is about 3 % of it: enough to drain a burst without
    /// letting the queue at a bottleneck grow.
    [<Literal>]
    let GatePass2Limit = 262144

    /// Default per-path receive window for the TUN carrier and every caller that does not
    /// override it: the spec ch. 9 planning value, 600 000 B = 3 x BDP on a 4 Mbit/400 ms
    /// reference path, plus one repair round and 20 % headroom (spec 9.2; DECISIONS "窗口").
    /// TunPath advertises it (window scale 7 gives min 65535 (600000 >>> 7)), and the value
    /// bounds the peer's in-flight bytes per path so a bottleneck queue cannot grow past it.
    ///
    /// This is NOT the only carrier's default. The kernel-TCP carrier in production runs
    /// `--window-clamp 16777216` (16 MiB, the production-shape value the v1 matrix validated;
    /// see docs/DECISIONS M1 and /tmp/matrix-results/MATRIX_V1_SUMMARY.txt). That carrier has
    /// no TUN advertised-window semantics: there the clamp only caps in-flight bytes. Raising
    /// this literal would move the TUN advertised window off its spec/DECISIONS value, change
    /// the scale-7 arithmetic above, and break comparability with every 600 000 B baseline in
    /// docs/cases. A decoupling that needs a different kernel-carrier default must add a
    /// distinct constant and route Client.fs / Server.fs to it by carrier, not change this one.
    [<Literal>]
    let WindowClamp = 600000
    /// Default txqueuelen on the server TUN (SIOCSIFTXQLEN). Sized so a 64-path
    /// burst can sit in the qdisc while userspace is in a budgeted Receive / Service
    /// turn (~20k × ~1.5 KiB). The server sets this itself at startup; the testbed
    /// script is only a backup (tbt0 only — veths stay at the kernel default).
    [<Literal>]
    let TunTxQueueLen = 20000

    /// Packets one Receive may drain before returning to Service. Keeps ACK /
    /// downlink latency inside the virtual-ACK grace (~15 ms). A larger burst
    /// stays in the TUN qdisc and is taken on later iterations.
    [<Literal>]
    let TunRecvBudget = 128

    /// "main" drain mode polls first and reads at most this much per Receive.
    [<Literal>]
    let MainDrainRecvBudget = 4096

    /// "adaptive" drain mode reads until EAGAIN; this cap is large enough not to bind,
    /// and only guards against a pathological endless read.
    [<Literal>]
    let AdaptiveDrainRecvBudget = 1_000_000

    /// How long an adaptive Receive may run before yielding to Service / ACK.
    [<Literal>]
    let TunRecvYieldUs = 2000

    /// TUNSETSNDBUF default. 2 MB is large enough that tun-fd writes do not
    /// EAGAIN on the downlink, without the seconds of queueing a
    /// txqueuelen×1500 (30 MiB) buffer would add. 0 at Open means leave the
    /// kernel default.
    [<Literal>]
    let TunSndBuf = 2_000_000

    /// TUN send buffer large enough for a full window on every path, or 0 to
    /// leave the kernel default (caller passes 0 through to Open).
    let tunSndBufFor (windowClamp: int, paths: int) =
        if paths <= 0 || windowClamp <= 0 then 0
        else windowClamp * paths

    let probe () : INotSentProbe =
        let c = Platform.current.Value
        if c.HasSiocoutqnsd then LinuxNotSentProbe()
        elif c.HasTcpInfoNotSent then TcpInfoNotSentProbe()
        else NoNotSentProbe()

    /// Resolve the carrier congestion-control request from `TBTUN_TCP_CONGESTION`.
    /// Unset or empty asks for BBR, the product requirement: on a live 14-19 %
    /// retransmit path cubic collapsed to 2-4 MSS while the peer already ran BBR.
    /// The e2e harness forwards this variable unconditionally, so empty must mean the
    /// product default and not the kernel default; the A/B control arm names `system`
    /// (or `default`) explicitly, which skips the setsockopt and leaves the kernel's
    /// own choice. Any other value passes through so a bed can name `cubic` or `reno`.
    let congestionChoice (raw: string | null) =
        match raw with
        | null
        | "" -> "bbr"
        | value ->
            match value.Trim() with
            | "" -> "bbr"
            | v when v.Equals("system", StringComparison.OrdinalIgnoreCase)
                  || v.Equals("default", StringComparison.OrdinalIgnoreCase) -> ""
            | v -> v

    /// The requested algorithm for this process (see `congestionChoice`).
    let requestedCongestion () =
        congestionChoice (Environment.GetEnvironmentVariable "TBTUN_TCP_CONGESTION")

    /// The algorithm a socket reports through getsockopt TCP_CONGESTION, or None
    /// when the platform or the socket cannot tell.
    let tryEffectiveCongestion (socket: Socket) : string option =
        if not (OperatingSystem.IsLinux()) then None
        else
            try
                let buffer = Array.zeroCreate<byte> 16
                let n = socket.GetRawSocketOption(6, 13, Span buffer)
                if n > 0 then Some (Encoding.ASCII.GetString(buffer, 0, n).TrimEnd('\000'))
                else None
            with
            | :? SocketException -> None
            | :? ObjectDisposedException -> None

    let private congestionLogged = ref false

    /// Ask a carrier socket for the algorithm `TBTUN_TCP_CONGESTION` names. Best
    /// effort by contract: a kernel without the module rejects the request and the
    /// socket keeps its current algorithm, so nothing here throws. The first carrier
    /// socket of the process logs the requested and the effective algorithm once
    /// (requested bbr, effective cubic means the module is missing) instead of one
    /// line per path; that line is the A/B validity check.
    let applyCongestion (socket: Socket) =
        let cc = requestedCongestion ()
        if cc <> "" && OperatingSystem.IsLinux() then
            try
                socket.SetRawSocketOption(6, 13, ReadOnlySpan<byte>(Encoding.ASCII.GetBytes cc))
            with :? SocketException -> ()
        if not congestionLogged.Value then
            congestionLogged.Value <- true
            match tryEffectiveCongestion socket with
            | Some effective ->
                let want = if cc = "" then "system" else cc
                Console.Error.WriteLine("tbtun: tcp_congestion requested=" + want + " effective=" + effective)
            | None -> ()

    /// Re-run the congestion module's init on a live socket (Linux): switch to
    /// `via` and back to `cc`. BBR restarts in STARTUP; cwnd and the connection stay.
    let reinitCongestion (socket: Socket, cc: string, via: string) =
        if not (OperatingSystem.IsLinux()) then false
        else
            try
                socket.SetRawSocketOption(6, 13, ReadOnlySpan<byte>(Encoding.ASCII.GetBytes via))
                socket.SetRawSocketOption(6, 13, ReadOnlySpan<byte>(Encoding.ASCII.GetBytes cc))
                true
            with
            | :? SocketException -> false
            | :? ObjectDisposedException -> false

    /// Re-init the algorithm `TBTUN_TCP_CONGESTION` names. A no-op when the setting
    /// asks for the system default: there is nothing to switch to, and toggling via an
    /// empty name would only fail. Used by the server's congestion nudge so an A/B arm
    /// that selects cubic is not silently re-inited back to bbr.
    let reinitProductCongestion (socket: Socket, via: string) =
        let cc = requestedCongestion ()
        if cc = "" then false else reinitCongestion(socket, cc, via)

    /// Result of requesting TCP_WINDOW_CLAMP. Applied means setsockopt succeeded;
    /// it does not report the effective or advertised receive window.
    [<Struct>]
    type WindowClampResult =
        { Requested: int
          Applied: bool
          Supported: bool
          Error: string }

    /// Set TCP_WINDOW_CLAMP without hiding the outcome. Unsupported platforms report
    /// Supported=false. Both SocketException and ObjectDisposedException are results,
    /// not success, so startup diagnostics can distinguish a failed clamp from a request.
    let applyWindowClamp (socket: Socket, clamp: int) =
        let c = Platform.current.Value
        if not c.HasTcpWindowClamp then
            { Requested = clamp; Applied = false; Supported = false
              Error = "TCP_WINDOW_CLAMP unavailable on this platform" }
        else
            try
                socket.SetRawSocketOption(6, 10, ReadOnlySpan(BitConverter.GetBytes clamp))
                { Requested = clamp; Applied = true; Supported = true; Error = "" }
            with
            | :? SocketException as e ->
                { Requested = clamp; Applied = false; Supported = true
                  Error = string e.SocketErrorCode }
            | :? ObjectDisposedException as e ->
                { Requested = clamp; Applied = false; Supported = true; Error = e.Message }

    /// Set the listener clamp before Listen so the handshake can select window scaling.
    /// Do not set SO_RCVBUF: Linux receive-buffer autotuning must remain enabled.
    let prepareListener (socket: Socket) (windowClamp: int) =
        if windowClamp > 0 then
            let result = applyWindowClamp(socket, windowClamp)
            if not result.Applied && result.Supported then
                Console.Error.WriteLine(
                    "tbtun: listener TCP_WINDOW_CLAMP request " + string result.Requested
                    + " failed (" + result.Error + ")")

    /// Linux SO_MARK from `TBTUN_SO_MARK` (decimal, or hex with a 0x prefix). 0 means unset.
    ///
    /// A host whose local proxy TUN claims every destination (`ip rule ... lookup 2022`) also captures
    /// the carrier sockets themselves, so the tunnel runs inside the proxy that runs inside it:
    /// TBTun then measures a 0.1 ms loopback RTT and a 2.5 Gbit/s imaginary bandwidth, and every
    /// rho, credit and cwnd decision is made on a link that does not exist. IPv6 has no uidrange
    /// matcher, so a per-destination `ip rule to <server>` is the only address-based escape, and it
    /// breaks when the server address changes. A mark is address-free: mark the carrier socket
    /// here and route it with `ip -6 rule fwmark 0x1 lookup main pref 8896` (and the IPv4 twin).
    let soMarkFromEnv () =
        match Environment.GetEnvironmentVariable "TBTUN_SO_MARK" |> Option.ofObj with
        | None -> 0
        | Some raw when String.IsNullOrWhiteSpace raw -> 0
        | Some raw ->
            let text = raw.Trim()
            let hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            let body = if hex then text.Substring 2 else text
            let style =
                if hex then Globalization.NumberStyles.HexNumber
                else Globalization.NumberStyles.Integer
            match Int32.TryParse(body, style, Globalization.CultureInfo.InvariantCulture) with
            | true, v -> v
            | _ -> 0

    let private soMark = lazy (soMarkFromEnv ())

    /// Apply SO_MARK (SOL_SOCKET = 1, SO_MARK = 36) to a carrier socket before connect.
    /// Needs CAP_NET_ADMIN. A failure is silent: an unmarked socket still works, it just
    /// stays visible to the TUN, and the operator sees the double tunnel in its metrics.
    let applySoMark (socket: Socket) =
        let mark = soMark.Value
        if mark <> 0 && OperatingSystem.IsLinux() then
            try socket.SetRawSocketOption(1, 36, ReadOnlySpan(BitConverter.GetBytes mark))
            with
            | :? SocketException -> ()
            | :? ObjectDisposedException -> ()

    /// Settings for a path socket: no Nagle, small unsent queue (Linux TCP_NOTSENT_LOWAT).
    /// clamp is TCP_WINDOW_CLAMP in bytes (default WindowClamp, spec ch. 9).
    let private applyQuickAck (socket: Socket) =
        if OperatingSystem.IsLinux() then
            try socket.SetRawSocketOption(6, 12, ReadOnlySpan(BitConverter.GetBytes 1))
            with
            | :? SocketException -> ()
            | :? ObjectDisposedException -> ()

    let pathWith (socket: Socket, clamp: int, notsentLowat: int, userTimeoutMs: int) =
        applySoMark socket
        let notsentLowat = if notsentLowat <= 0 then NotSentLimit else notsentLowat
        socket.NoDelay <- true
        applyQuickAck socket
        // Linux TCP_CONGESTION (level 6, option 13). Some hosts default to cubic;
        // on a path carrying a 14-19 % retransmit rate cubic collapsed cwnd to
        // 2-4 MSS, so the client's ACK stream arrived late and the peer's BBR (it
        // already ran BBR) cut its send rate: three consecutive 30 s downloads
        // fell 7.38 -> 4.77 -> 2.85 Mbit/s while the client's own minrtt stayed
        // at 320-329 ms and cell_loss was zero. BBR is the product requirement;
        // ask the kernel for it and stay silent when the module is absent.
        // The algorithm comes from `TBTUN_TCP_CONGESTION` (default bbr; `system` keeps
        // the kernel's own choice), so an A/B bed can name cubic without a rebuild.
        applyCongestion socket
        let c = Platform.current.Value
        if c.HasTcpNotsentLowat then
            try socket.SetRawSocketOption(6, c.TcpNotsentLowatOption, ReadOnlySpan(BitConverter.GetBytes notsentLowat))
            with :? SocketException -> ()
        if c.HasTcpUserTimeout && userTimeoutMs > 0 then
            // A path with sent bytes but no ACK closes with ETIMEDOUT; the
            // carrier then prunes it and PathPool rejoins the id. An idle path
            // has nothing unacknowledged and is never touched.
            try socket.SetRawSocketOption(6, 18, ReadOnlySpan(BitConverter.GetBytes userTimeoutMs))
            with :? SocketException -> ()
        let clampResult = applyWindowClamp(socket, clamp)
        if not clampResult.Applied && clampResult.Supported then
            Console.Error.WriteLine(
                "tbtun: TCP_WINDOW_CLAMP request " + string clampResult.Requested
                + " failed (" + clampResult.Error + "); startup logs still show the request only")
        if (not c.HasTcpWindowClamp) && OperatingSystem.IsWindows() then
            // Coarse send-queue cap when SIO_TCP_INFO / notsent is not implemented (D13).
            try socket.SendBufferSize <- 384 * 1024
            with :? SocketException -> ()

    /// Product settings: the historical 16 KiB unsent queue.
    let path (socket: Socket, clamp: int) = pathWith (socket, clamp, NotSentLimit, UserTimeoutMs)

    /// Bytes a flow socket asks for. The kernel clamps SO_RCVBUF to net.core.rmem_max,
    /// so a host whose ceiling is smaller silently gets a smaller window; rmemMax and
    /// flowRecvBufFor keep the startup log honest about which value was used.
    [<Literal>]
    let FlowRecvBuf = 4_000_000

    /// The kernel ceiling for SO_RCVBUF, or -1 when it cannot be read (non-Linux).
    let rmemMax () =
        try
            match Int32.TryParse((System.IO.File.ReadAllText "/proc/sys/net/core/rmem_max").Trim()) with
            | true, v -> v
            | _ -> -1
        with _ -> -1

    /// The SO_RCVBUF request the kernel will accept. A larger request is clamped to
    /// net.core.rmem_max silently, so ask for the smaller of the two.
    let flowRecvBufFor (ceiling: int) =
        if ceiling > 0 && ceiling < FlowRecvBuf then ceiling else FlowRecvBuf

    /// What Linux stores in sk_rcvbuf for a request: twice the requested value. The
    /// doubled number, not the request, is the receive window the flow may advertise.
    let flowRecvWinFor (request: int) = if request > 0 then request * 2 else request

    /// Settings for a local flow socket. Its receive buffer must cover one BDP of the
    /// session path: kernel autotuning grows too slowly on a long RTT, and a single flow
    /// is then capped at rcvbuf / RTT regardless of how many carrier paths exist.
    let local (socket: Socket) =
        socket.NoDelay <- true
        applyQuickAck socket
        try socket.ReceiveBufferSize <- flowRecvBufFor (rmemMax ()) with :? SocketException -> ()

    /// Linux TCP_FASTOPEN_CONNECT (30). No-op where the kernel rejects client TFO.
    let fastOpenConnect (socket: Socket) =
        if OperatingSystem.IsLinux() then
            try socket.SetRawSocketOption(6, 30, ReadOnlySpan(BitConverter.GetBytes 1))
            with :? SocketException -> ()

    /// Linux TCP_FASTOPEN (23) queue. Must run before Listen.
    let fastOpenListen (socket: Socket, queue: int) =
        if OperatingSystem.IsLinux() then
            try socket.SetRawSocketOption(6, 23, ReadOnlySpan(BitConverter.GetBytes queue))
            with :? SocketException -> ()

    /// Gracefully tear down a TCP socket so FIN is sent cleanly before closing,
    /// reducing lingering half-closed states during path replacement.
    let closeGraceful (socket: Socket) =
        try socket.Shutdown SocketShutdown.Both with _ -> ()
        try socket.Dispose() with _ -> ()

    /// Linux TCP_INFO.tcpi_bytes_acked (offset 120), or -1 when unavailable.
    /// RFC 4898 thru octets acked: payload the peer has cumulatively ACKed.
    let tryBytesAcked (socket: Socket) =
        match KernelTcpInfo.tryRead socket with
        | ValueSome info -> info.BytesAcked
        | ValueNone -> -1L

/// Two-pass write gating for the client uplink (spec 3.14).
module WriteGate =
    /// Pass-1 admission against a caller-supplied bound: the tight queue check a path sees
    /// first, so a path already backed up is skipped before it is asked to start a frame.
    let admitFirst (pass1Limit: int) (notSent: int) = notSent >= 0 && notSent <= pass1Limit

    /// Two-pass byte gate against caller-supplied bounds. Pass 1 enforces `admitFirst`;
    /// pass 2 admits `notSent <= pass2Limit` (or a negative unknown probe so a platform
    /// without SIOCOUTQNSD does not freeze).
    let admitAgainst (pass1Limit: int) (pass2Limit: int) (pass: int) (notSent: int) =
        if pass <= 1 then admitFirst pass1Limit notSent
        elif notSent < 0 then true
        else notSent <= pass2Limit

    /// `admitAgainst` at the fixed pass-1 bound. Kept as the named product default so the
    /// pass-1 constant has exactly one reader.
    let admitsWith (pass2Limit: int) (pass: int) (notSent: int) =
        admitAgainst SocketTuning.GatePass1Limit pass2Limit pass notSent

    /// Pass 2 admits notsent ≤ 256 KiB: the product default.
    let admits (pass: int) (notSent: int) =
        admitsWith SocketTuning.GatePass2Limit pass notSent

    /// Pure path-resource half of write admission, shared by every carrier's
    /// `CanBeginFrame` and `TryBeginFrame` so admission and frame start cannot drift apart.
    /// Per-path kernel queue ceilings stay outside the path, applied once by the carrier
    /// through `UnsentBytes` and `admitAgainst` / `admitFirst`.
    let inline canBegin (ready: bool) (frameLength: int) (maxFrameLength: int) (hasRoom: bool) =
        ready && frameLength > 0 && frameLength <= maxFrameLength && hasRoom

    /// Per-path adaptive pass-2 ceiling scaled to the path's own cwnd so low-BDP
    /// paths do not build 6x self-queueing behind 256 KiB while high-BDP paths
    /// retain the full configured ceiling. No link rate constant is hard-coded.
    let adaptivePass2Limit (configuredMax: int) (cwndBytes: uint32) =
        // One cwnd of headroom, floored at 64 KiB and capped at 96 KiB. Half a cwnd (the
        // previous rule) starved the carrier exactly when SACK recovery shrank cwnd to
        // 15-30 KiB: the kernel stayed application-limited, never filled the pipe, and cwnd
        // had no reason to grow back. The absolute cap matters as much as the share: 256 KiB
        // per path over 32 paths is 8 MB of kernel queue, which the live 24 %-loss run turned
        // into 500-790 ms of self-inflicted RTT (minrtt_ms 626 vs 113 ms physical), and a deep
        // queue is exactly what makes loss look like our own congestion.
        // A sampled DeliveryRate must not use this floor: 64 KiB / 131 KiB/s is 488 ms of
        // self-queue. `rateAwareLimits` owns that case.
        if cwndBytes = 0u then configuredMax
        else
            let want = int (min (uint32 Int32.MaxValue) cwndBytes)
            min configuredMax (min 98304 (max 65536 want))

    /// Bytes a path may hold for `delayMs` at `rateBps`, saturated before the multiply wraps.
    let private bytesFor (rateBps: int64) (delayMs: int64) =
        if rateBps <= 0L || delayMs <= 0L then 0
        elif rateBps > System.Int64.MaxValue / delayMs then System.Int32.MaxValue
        else
            let bytes = rateBps * delayMs / 1000L
            if bytes > int64 System.Int32.MaxValue then System.Int32.MaxValue else int bytes

    let private clamp (lo: int) (hi: int) (v: int) = min hi (max lo v)

    /// Rate-scaled write-gate ceilings. `DeliveryRate` is already sampled by the 50 ms
    /// health refresh, so this costs no syscall. A 131 KiB/s evening path keeps about
    /// 6 KiB (40 ms), not the 64 KiB floor that queued for 488 ms. A 1.3 MiB/s daytime
    /// path opens to its 40 ms budget, capped at 128 KiB. No sample uses a 16 KiB probe
    /// so the first measurement can complete without a one-second self-queue.
    /// `rateValid` marks whether deliveryRateBps comes from a sample with real ACK
    /// progress (PathHealth.RateValid). A stale sample — the kernel-held value copied
    /// forward with no new ACKs — must not generate a low ceiling, because that ceiling
    /// is exactly what starves the path into producing the same low sample again.
    /// When rateValid is false the delivery-rate terms drop out and cwndFloor, which
    /// the kernel maintains independent of our measurement, carries the gate.
    let rateAwareLimits (configuredMax: int) (valid: bool) (rateValid: bool) (deliveryRateBps: int64) (caState: int) (cwndBytes: uint32) =
        // Invariant 1 — ceiling: neither gate exceeds the configured ceiling, which is itself
        // floored at the pass-1 constant so a caller cannot configure the two gates into
        // disagreement.
        let configured = max SocketTuning.GatePass1Limit configuredMax
        // Invariant 2 — kernel floor: the kernel's own in-flight size is measured independently
        // of our delivery rate, so it cannot close the self-referential rate loop. Capped at
        // 32 KiB (see the rate-scaled branch below for the beginFail history behind the cap).
        let cwndFloor = int (min cwndBytes 32768u)
        // Invariant 3 — stale/invalid evidence: with no usable rate sample, hold both gates on
        // the small probe so the next measurement can complete without a one-second self-queue.
        let staleLimits = struct (SocketTuning.GatePass1Limit, min configured 16384)
        if not valid || (rateValid && deliveryRateBps <= 0L) then
            // No admission budget at all, or a fresh but non-positive rate: the rate terms drop
            // out and the probe ceiling carries the gate.
            staleLimits
        elif not rateValid then
            // Stale rate evidence: trust only the kernel's own cwnd.
            let pass1 = min configured (max 4096 cwndFloor)
            let pass2 = min configured (max 6144 cwndFloor)
            struct (pass1, pass2)
        else
            // Pass 1 used to be the bare
            // 12 ms budget, with the floor applied only to pass 2: at 5 % loss the sampled rate
            // fell to a few hundred kbit/s, the pass-1 ceiling collapsed to 4-8 KiB, the kernel
            // socket's unsent bytes stayed above it, and 96.8 % of admissions were refused
            // (gate1 = 59 235 passed against 1 786 691 denied) while the uplink ran at
            // 5 Mbit/s. Pass 1 is the gate a path sees first, so it must break the loop too.
            let pass1 = min configured (max (clamp 4096 16384 (bytesFor deliveryRateBps 12L)) cwndFloor)
            let rateBudget2 = clamp 6144 131072 (bytesFor deliveryRateBps 40L)
            // The ceiling above is 40 ms at the path's *own* delivered rate, and that rate is
            // produced by the ceiling it sets: a path we starved measures slow, and the slow
            // rate yields a ceiling that keeps starving it. Live, a path with a 281-segment
            // cwnd (407 KiB) at 435 ms RTT measured a few hundred kbit/s, so its ceiling fell
            // to about 10 KiB — 23 KiB/s of allowance at 435 ms — and it sent 1415 bytes in
            // eight seconds while three of four carriers sat idle and the tunnel ran at
            // 13 Mbit/s. Floor the ceiling at the cwnd the kernel itself keeps in flight:
            // that quantity does not depend on our measurement, so it cannot close the loop.
            // No more than 32 KiB, and never more than the kernel itself holds. A larger floor
            // let the gate admit far more per path than one frame, so TryBeginFrame failed right
            // after admission: live, beginFail 1 940 193 against gate1Pass 2 053 378.
            // Recovery keeps its tightening, but only down to the floor: the old 8 KiB cap at
            // 435 ms RTT is 75 KiB/s, which is the starvation above wearing a different hat.
            let floorHere = if caState >= 3 then min cwndFloor 32768 else cwndFloor
            let tightened = if caState >= 3 then min rateBudget2 (min 8192 floorHere) else rateBudget2
            let pass2 = min configured (max floorHere tightened)
            // Pass 1 is the shallower gate, so it must never exceed pass 2: a path that pass 1
            // admitted must not be refused by pass 2's own bound on the very next check. The two
            // gates used to be floored by different quantities — pass 1 at cwndFloor, pass 2
            // (under caState >= 3) at the same floor or the 8 KiB recovery cap — so a path whose
            // cwnd sat below 8192 was admitted at pass 1 up to its 12 ms budget (say 12 000 B
            // against a 6 000 B cwnd) and then refused at pass 2, spending one BeginFrame attempt
            // per frame and reporting it as beginFail.
            // Capping pass 1 is a one-way narrowing of the shallower gate. Pass 2's recovery bound
            // is untouched, so the ceiling that keeps 32 paths from queueing 8 MB stays exactly
            // where it was, and the kernel-cwnd floor still breaks the rate loop for pass 1 too.
            struct (min pass1 pass2, pass2)
