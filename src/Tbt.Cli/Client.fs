/// Client mode: local TCP listener; each accepted connection is one flow (spec 4 topology:
/// the TBTun client carries opaque TCP flows to the server's target).
module Tbt.Cli.Client

open System
open System.Net
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks
open System.Collections.Concurrent
open System.Collections.Generic
open Tbt.Contracts
open Tbt.Session
open Tbt.Session.Handshake
open Tbt.Carrier
open Tbt.Async
open Tbt.Cli.Common

/// A finished background JOIN, delivered to the session thread. The background
/// task never touches `SessionCarrier`; only this event crosses threads.
type private PathEvent =
    | PathJoined of uint16 * IPath
    | PathFailed of uint16 * string
    /// A refresh JOIN (higher incarnation of a live id) succeeded or failed.
    | PathRefreshed of uint16 * IPath
    | PathRefreshFailed of uint16 * string
    /// The peer answered with an authenticated `SessionClosing`: this session id is dead,
    /// so another JOIN cannot be accepted. Retrying would only spend the recovery window
    /// on refusals the peer has already refused.
    | PathSessionClosing of uint16

/// One rejoin attempt's outcome. `SessionClosing` is authenticated and terminal, so it
/// must never be laundered into a generic failure and retried.
type private JoinOnceOutcome =
    | JoinLanded of IPath
    | JoinSessionClosing

type private TimerEvent =
    | RefreshWake
    | NoPathWake

let private queueBootstrap (link: PathLink) (host: string) (boot: byte[]) =
    link.Queue(ReadOnlySpan(requestHead host))
    link.Queue(ReadOnlySpan boot)

let private tryExtractBootstrapReply (link: PathLink) (failed: byref<bool>) : byte[] | null =
    let mutable reply = Span<byte>.Empty
    if link.TryTakeHead(&failed) && link.TryTakeFrame(&reply) then reply.ToArray()
    else null

/// Connect, send head and bootstrap frame, wait for the reply head and bootstrap frame
/// without blocking OS threads or thread-pool workers. `timeoutMs` bounds the full attempt.
let private bootstrapAsync (server: IPEndPoint) (host: string) (boot: byte[]) (windowClamp: int) (notsentLowat: int) (userTimeoutMs: int) (timeoutMs: int) (stopToken: CancellationToken) : Task<struct (PathLink * byte[])> =
    task {
        let socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        use cts = CancellationTokenSource.CreateLinkedTokenSource(stopToken)
        cts.CancelAfter timeoutMs
        let ct = cts.Token
        let mutable err: exn | null = null
        let mutable okResult: struct (PathLink * byte[]) = Unchecked.defaultof<_>
        try
            SocketTuning.pathWith(socket, windowClamp, notsentLowat, userTimeoutMs)
            SocketTuning.fastOpenConnect socket
            do! socket.ConnectAsync(server, ct).AsTask()
            let link = PathLink(socket, SocketTuning.probe ())
            queueBootstrap link host boot
            let! sendRes = link.SendAsync(ct).AsTask()
            if sendRes <> IoResult.Progress then failwith "path closed during bootstrap"
            let mutable failed = false
            let mutable result: byte[] | null = null
            while isNull result do
                let extracted = tryExtractBootstrapReply link &failed
                if not (isNull extracted) then
                    result <- extracted
                elif failed then
                    failwith "bad reply head"
                else
                    let! rxRes = link.ReceiveAsync(ct).AsTask()
                    if rxRes <> IoResult.Progress then failwith "path closed during bootstrap"
            socket.Blocking <- false
            okResult <- struct (link, nonNull result)
        with ex ->
            SocketTuning.closeGraceful socket
            err <- ex
        match err with
        | null -> return okResult
        | ex ->
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw()
            return okResult
    }

let private bootstrap (server: IPEndPoint) (host: string) (boot: byte[]) (windowClamp: int) (notsentLowat: int) (userTimeoutMs: int) (timeoutMs: int) =
    let socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
    try
        SocketTuning.pathWith(socket, windowClamp, notsentLowat, userTimeoutMs)
        SocketTuning.fastOpenConnect socket
        socket.ReceiveTimeout <- timeoutMs
        socket.SendTimeout <- timeoutMs
        let connect = socket.ConnectAsync server
        if not (connect.Wait timeoutMs) then failwith "connect timed out"
        connect.GetAwaiter().GetResult()
        let link = PathLink(socket, SocketTuning.probe ())
        link.Queue(ReadOnlySpan(requestHead host))
        link.Queue(ReadOnlySpan boot)
        while not link.TxIdle do
            if link.Send() <> IoResult.Progress then failwith "path closed during bootstrap"
        let mutable failed = false
        let mutable reply = Span<byte>.Empty
        let mutable result: byte[] | null = null
        while isNull result do
            if link.Receive() <> IoResult.Progress then failwith "path closed during bootstrap"
            if link.TryTakeHead(&failed) && link.TryTakeFrame(&reply) then result <- reply.ToArray()
            elif failed then failwith "bad reply head"
        socket.Blocking <- false
        struct (link, nonNull result)
    with _ ->
        SocketTuning.closeGraceful socket
        reraise()

// --- UDP client carrier (phase 1) ---
//
// One connected UDP socket per path is the path identity (a stable source port).
// There is no HTTP head: a datagram carrier has no stream to disguise, and the
// handshake reply is exactly one datagram. The socket is handed to the path as
// soon as the reply lands; PathPool then drives it like any other IPath.

let private udpConnectSocket (server: IPEndPoint) =
    let socket = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
    socket.ReceiveBufferSize <- 4 * 1024 * 1024
    socket.SendBufferSize <- 4 * 1024 * 1024
    let any = if server.AddressFamily = AddressFamily.InterNetworkV6 then IPAddress.IPv6Any else IPAddress.Any
    try
        socket.Bind(IPEndPoint(any, 0))
        socket.Connect server
        socket
    with _ ->
        socket.Dispose()
        reraise ()

/// Copy the bootstrap frame into the path's one-frame transmit buffer and send it.
let private fillBootstrapFrame (path: IPath) (boot: byte[]) =
    path.FrameLength <- boot.Length
    let mutable span = Span<byte>.Empty
    if not (path.TryBeginFrame(&span)) then failwith "udp path refused the bootstrap frame"
    System.ReadOnlySpan<byte>(boot).CopyTo span
    path.CommitFrame()

let private udpBootstrap (server: IPEndPoint) (boot: byte[]) (timeoutMs: int) : struct (IPath * byte[]) =
    let socket = udpConnectSocket server
    let path = UdpClientPath(socket) :> IPath
    let mutable ok = false
    let mutable result = Unchecked.defaultof<byte[]>
    try
        socket.ReceiveTimeout <- timeoutMs
        socket.SendTimeout <- timeoutMs
        fillBootstrapFrame path boot
        let buf = Array.zeroCreate<byte> 2048
        let n = socket.Receive(Span<byte>(buf, 0, buf.Length))
        if n <= 0 then failwith "path closed during bootstrap"
        socket.Blocking <- false
        ok <- true
        result <- buf.[0 .. n - 1]
    finally
        if not ok then path.Close()
    struct (path, result)

let private udpBootstrapAsync (server: IPEndPoint) (boot: byte[]) (timeoutMs: int) (stopToken: CancellationToken) : Task<struct (IPath * byte[])> =
    task {
        let socket = udpConnectSocket server
        let path = UdpClientPath(socket) :> IPath
        use cts = CancellationTokenSource.CreateLinkedTokenSource stopToken
        cts.CancelAfter timeoutMs
        let mutable ok = false
        let mutable result = Unchecked.defaultof<byte[]>
        try
            fillBootstrapFrame path boot
            let buf = Array.zeroCreate<byte> 2048
            let! n = socket.ReceiveAsync(Memory<byte>(buf, 0, buf.Length), SocketFlags.None, cts.Token).AsTask()
            if n <= 0 then failwith "path closed during bootstrap"
            socket.Blocking <- false
            ok <- true
            result <- buf.[0 .. n - 1]
        finally
            if not ok then path.Close()
        return struct (path, result)
    }

/// The kernel-TCP bootstrap helpers above return a concrete PathLink; these lift
/// them to IPath so one JOIN path serves both carriers. Behavior is unchanged.
let private tcpBootstrapAsPath (server: IPEndPoint) (host: string) (boot: byte[]) (windowClamp: int) (notsentLowat: int) (userTimeoutMs: int) (timeoutMs: int) : struct (IPath * byte[]) =
    let struct (link, reply) = bootstrap server host boot windowClamp notsentLowat userTimeoutMs timeoutMs
    struct (link :> IPath, reply)

let private tcpBootstrapAsyncAsPath (server: IPEndPoint) (host: string) (boot: byte[]) (windowClamp: int) (notsentLowat: int) (userTimeoutMs: int) (timeoutMs: int) (stopToken: CancellationToken) : Task<struct (IPath * byte[])> =
    task {
        let! struct (link, reply) = bootstrapAsync server host boot windowClamp notsentLowat userTimeoutMs timeoutMs stopToken
        return struct (link :> IPath, reply)
    }

let private runCore (o: Options) =
    markFromOptions o
    let windowMode = windowCodec o
    let asyncMode = AsyncMode.isEnabled ()
    let server = endpoint (o.Text "server")
    // --carrier udp selects the datagram carrier (phase 1); kernel TCP is the default.
    let carrierUdp = isUdpCarrier o
    let hopPorts =
        if o.Has "server-ports" then portList (o.Text "server-ports")
        else [| server.Port |]
    let mutable hop = 0
    let nextServer () =
        let port = hopPorts.[hop % hopPorts.Length]
        hop <- hop + 1
        IPEndPoint(server.Address, port)
    let host = if o.Has "host" then o.Text "host" else server.Address.ToString()
    let listenAt = endpoint (o.Text "listen")
    let psks = readPsks (o.Text "psk-file")
    let pathCount = bounded o "paths" 4 1 256
    let mssRaw = bounded o "mss" 1448 576 9000
    // IPv6 has no MSS: 1280 - 40 (v6 header) - 8 (UDP) - 71 (frame overhead) leaves
    // symbol 1152. Convey the budget through the offer's MssClient; symbolForMss
    // derives 1152 and no protocol field changes.
    let mss =
        if carrierUdp && server.AddressFamily = AddressFamily.InterNetworkV6 then min mssRaw 1255
        else mssRaw
    if carrierUdp then
        log ("carrier udp: mss_client=" + string mss
             + (if server.AddressFamily = AddressFamily.InterNetworkV6 then " (ipv6 symbol budget)" else ""))
    let windowClamp = o.Int("window-clamp", SocketTuning.WindowClamp)
    let notsentLowat = SocketTuning.notsentLowatFor (o.Int("notsent-lowat", SocketTuning.NotSentLimit))
    let userTimeoutMs = SocketTuning.userTimeoutMsFor (o.Int("user-timeout-ms", SocketTuning.UserTimeoutMs))
    let txSlots = SocketTuning.txSlotsFor (o.Int("tx-slots", 64))
    let config = sessionConfigFrom o None
    let entropy = SystemEntropy()
    let struct (offerAegis, offerChaCha8, offerChaCha20, offerX25519) = offerFromOptions o
    let rttMs = max 1 (o.Int("rtt-ms", JoinBootstrap.DefaultRttMs))
    let loss = min 0.9 (max 0.0 (o.Float("loss", JoinBootstrap.DefaultLoss)))
    let timeoutMs = JoinBootstrap.socketTimeoutMs rttMs loss
    let attempts = JoinBootstrap.maxAttempts loss
    let backoff = JoinBootstrap.backoffMs rttMs
    // Fresh ClientOffer on each attempt: a nonce the server already accepted is a replay.
    let mutable accepted = ValueNone
    match JoinBootstrap.tryRepeated attempts backoff Thread.Sleep (fun attempt ->
        // Rotate through every line in the PSK file: a peer that has rolled to a later key still joins.
        let offer = ClientOffer(psks.[attempt % psks.Length], Guid.NewGuid(), entropy, uint64 (unixMs ()), mss, max 1 pathCount,
                                  offerX25519 = offerX25519, offerChaCha8 = offerChaCha8,
                                  offerAegis = offerAegis, offerChaCha20 = offerChaCha20,
                                  ?windowOffer = (if windowMode then Some Tbt.Crypto.Bootstrap.WindowOffer.defaults else None))
        let struct (link0, reply) =
            if carrierUdp then udpBootstrap (nextServer ()) offer.Frame timeoutMs
            else tcpBootstrapAsPath (nextServer ()) host offer.Frame windowClamp notsentLowat userTimeoutMs timeoutMs
        match offer.TryAccept(ReadOnlySpan reply) with
        | ValueNone ->
            link0.Close()
            failwith "handshake failed"
        | ValueSome(struct (p, hello)) -> accepted <- ValueSome(struct (link0, p, hello))) with
    | JoinBootstrap.GaveUp msg ->
        log ("handshake failed: " + msg)
        1
    | JoinBootstrap.Joined ->
        let struct (link0, p, hello) = accepted.Value
        let bridge = FlowBridge ValueNone
        let clock = CachedClock(SystemClock())
        let session = Session(Role.Client, p, bridge, clock, config)
        let statsTag = " session_tag=" + sessionTag p.Keys.SessionId
        bridge.Attach session
        let pace = o.Int("uplink-pace", 0) <> 0
        // Experimental: bound the session rate group's in-flight window by the summed
        // per-path capacity BDP. Off by default (see --rate-group-bdp-exp).
        let bdpExp = o.Int("rate-group-bdp-exp", 0) <> 0
        // Experimental: once a per-path policer is inferred, let the group allow past the
        // aggregate window (per-path gates still apply). Off by default; the aggregate
        // window is the only burst-queue limiter across five-tuples.
        let policedPass = o.Int("policed-passthrough", 0) <> 0
        let tupleMbit = if pace then max 0.0 (o.Float("tuple-mbit", 0.0)) else 0.0
        let gatePass2 = max 4096 (o.Int("gate-pass2", SocketTuning.GatePass2Limit))
        let rxChannel = if asyncMode then Some (new RxChannel()) else None
        // The keepalive predicate needs the pool, which is built below.
        let mutable poolRef = Unchecked.defaultof<PathPool>
        let ioGroup =
            if asyncMode then
                let group = AsyncPollerGroup(o.Int("io-threads", min 4 (max 1 Environment.ProcessorCount)))
                group.Start()
                Some group
            else None
        let requestedMin =
            defaultMinActivePaths
                (if o.Has "min-active-paths" then Some (o.Int("min-active-paths", 16)) else None)
                pathCount
        let carrier = SessionCarrier(session, bridge, uplinkPace=pace, tupleMbit=tupleMbit,
                                     ?rxChannel=rxChannel, ?asyncIo=ioGroup, gatePass2=gatePass2,
                                     txSlots=txSlots, minActivePaths=max 1 requestedMin,
                                     rateGroupBdpExp=bdpExp, policedPassthrough=policedPass)
        carrier.KeepAlive <-
            Some (fun () ->
                not (isNull (box poolRef)) && not session.Closed
                && carrier.PathCount < poolRef.Target)
        carrier.AddPath link0
        let maxPaths = int hello.MaxPaths
        let targetPaths = min pathCount maxPaths
        // Forward as soon as path 0 is up; remaining JOINs run asynchronously with bounded
        // concurrency and are attached on this thread via `pending`.
        log ("session up: S=" + string p.Symbol + " paths=" + string carrier.PathCount
             + " target_paths=" + string targetPaths + " server_max_paths=" + string maxPaths
             + " window_clamp=" + string windowClamp + " " + describeOffer p.Keys.Suite p.Caps)
        if pathCount > maxPaths then
            log ("note: requested --paths " + string pathCount + " exceeds server --max-paths "
                 + string maxPaths + "; aligned to " + string targetPaths)
        let concurrency = JoinBootstrap.clampConcurrency (o.Int("join-concurrency", JoinBootstrap.DefaultConcurrency))
        // Cross-thread shutdown deadline (TickCount64 ms, 0 = not requested). The interrupt
        // callback runs on the signal thread while the session loop waits on this one, so the
        // word is published with a CAS and read through Volatile: a plain `int64` local may be
        // hoisted or read torn across threads. A one-element array gives Interlocked/Volatile a
        // stable address without capturing a mutable local by reference.
        let stopAt = [| 0L |]
        let stopDeadline () = System.Threading.Volatile.Read(&stopAt.[0])
        // Publish the deadline once. A repeated interrupt must not push it out, or a signal
        // storm could keep the process alive past the 2 s close budget.
        let requestStop () =
            System.Threading.Interlocked.CompareExchange(&stopAt.[0], Environment.TickCount64 + 2000L, 0L)
            |> ignore
        let stopExpired () =
            let deadline = stopDeadline ()
            deadline > 0L && Environment.TickCount64 > deadline
        // Path rebuild backoff: 100 ms base, doubling per failed attempt, capped at 2 s
        // (PathPool.Failed), so a dead tuple retries at a bounded rate.
        let rebuildBaseDelayNs = 100_000_000L
        let rebuildCapDelayNs = 2_000_000_000L
        let pool = PathPool(targetPaths, concurrency, rebuildBaseDelayNs, rebuildCapDelayNs, max 1 attempts)
        poolRef <- pool
        // Health-targeted refresh (default "degraded"): zero idle churn/allocation, never kills
        // healthy fast paths; only refreshes aged paths that show genuine Loss/BBR collapse.
        // --path-refresh-mode blind restores the legacy fixed-age rolling refresh for A/B checks.
        let refreshBlind = o.TextOr("path-refresh-mode", "degraded").ToLowerInvariant() = "blind"
        // Rotation cadence is a process constant. Reading it per housekeeping pass
        // re-parsed the option string for a decision that ticks once a second.
        let rotateS = o.Int("path-rotate-s", 60)
        let rotateAllowAgeFallback = o.Has("path-rotate-s")
        let refresher =
            PathRefresher(int64 (max 0 (o.Int("path-refresh-s", 60))) * 1_000_000_000L,
                          max 0 (o.Int("path-refresh-per-tick", 1)),
                          max 0 (o.Int("path-refresh-idle-per-tick", if refreshBlind then 8 else 0)),
                          int64 (max 50 (o.Int("path-refresh-tick-ms", 1000))) * 1_000_000L,
                          max 1 (o.Int("path-refresh-inflight", 12)),
                          10_000_000_000L)
        refresher.Jitter <- float (max 0 (min 90 (o.Int("path-refresh-jitter-pct", 0)))) / 100.0
        let events = ConcurrentQueue<PathEvent>()
        // Timer notifications do not count as in-flight JOINs for NoPathWatch.
        let timerEvents = ConcurrentQueue<TimerEvent>()
        let pending = ResizeArray<IPath>()
        let applying = HashSet<uint16>()
        let mutable readyLogged = false
        use joinCts = new CancellationTokenSource()
        let joinSem = new SemaphoreSlim(concurrency, concurrency)
        let wakeCoordinator () =
            match rxChannel with
            | Some ch -> ch.Wake()
            | None -> ()
        // An authenticated `SessionClosing` is terminal for this session id: further attempts
        // cannot succeed. Owner-thread state; never written from a JOIN task.
        let mutable peerSessionClosing = false
        let noPathCapMs = max 0 (o.Int("no-path-cap-s", 30)) * 1000
        // Owner-thread timing for one rejoin wave. The per-attempt bound must fit inside the
        // recovery window several times over: the NoPathWatch cap, the server's no-path grace
        // and its 15 s pending deadline all bound how long a refusal can stay invisible.
        // Reading the measured srtt here keeps it on the owner thread.
        let rejoinTiming () =
            let srttMs = if session.Tx.HasMinRttNs then int (session.Tx.SrttNs / 1_000_000.0) else 0
            let attemptMs = JoinBootstrap.rejoinTimeoutMs srttMs noPathCapMs 15_000
            let budgetMs = if noPathCapMs > 0 then noPathCapMs else 3 * attemptMs
            struct (attemptMs, budgetMs)
        // Non-blocking async JOIN: no LongRunning OS threads, no Thread.Sleep backoff.
        // `attemptMs` bounds the whole attempt: connect, send and reply share one deadline,
        // so a stalled SYN or a silent blackhole can never outlive it.
        let joinOnceAsync (id: uint16) (inc: uint32) (attemptMs: int) : Task<JoinOnceOutcome> =
            task {
                let join = JoinOffer(p.Keys.PathKey, entropy, p.Keys.SessionId, p.Symbol, p.Caps, maxPaths, id, inc, mss, p.Keys.Suite)
                let! struct (link, ack) =
                    if carrierUdp then udpBootstrapAsync (nextServer ()) join.Frame attemptMs joinCts.Token
                    else tcpBootstrapAsyncAsPath (nextServer ()) host join.Frame windowClamp notsentLowat userTimeoutMs attemptMs joinCts.Token
                match join.TryClassify(ReadOnlySpan ack) with
                | JoinReply.Accepted _ ->
                    link.PathId <- id
                    // Incarnation is only read back for kernel paths (TCP_INFO export).
                    match box link with
                    | :? PathLink as pl -> pl.Incarnation <- inc
                    | :? UdpClientPath as up -> up.Incarnation <- inc
                    | _ -> ()
                    return JoinLanded link
                | JoinReply.SessionClosing ->
                    link.Close()
                    return JoinSessionClosing
                | JoinReply.Rejected _
                | JoinReply.Invalid ->
                    link.Close()
                    return failwith "join refused"
            }
        let joinOneAsync (id: uint16) (baseInc: uint32) (attemptMs: int) (budgetMs: int) : Task =
            task {
                let mutable acquired = false
                // Hoisted above the try so the cancellation handlers can release the pool
                // reservation: an attempt cancelled mid-flight never reaches the normal
                // `if not joined` epilogue, and a leaked reservation would keep the pool
                // believing a join is still in flight forever.
                let mutable joined = false
                try
                    do! joinSem.WaitAsync joinCts.Token
                    acquired <- true
                    let startedMs = Environment.TickCount64
                    let mutable attempt = 0
                    let mutable lastErr = ""
                    // Keep whole attempts inside the budget: a wave that overruns the cap could
                    // never report success in time, and the server has already given up on it.
                    while not joined && attempt < attempts && not joinCts.IsCancellationRequested
                          && int (Environment.TickCount64 - startedMs) + attemptMs <= budgetMs do
                        let mutable retryDelay = 0
                        try
                            let! outcome = joinOnceAsync id (baseInc + uint32 attempt) attemptMs
                            match outcome with
                            | JoinLanded link ->
                                events.Enqueue(PathJoined(id, link))
                                joined <- true
                            | JoinSessionClosing ->
                                events.Enqueue(PathSessionClosing id)
                                joined <- true
                        with ex ->
                            lastErr <- ex.Message
                            attempt <- attempt + 1
                            if attempt < attempts && not joinCts.IsCancellationRequested then
                                retryDelay <- backoff (attempt - 1)
                        if retryDelay > 0 then
                            do! Task.Delay(retryDelay, joinCts.Token)
                    if not joined then
                        events.Enqueue(PathFailed(id, lastErr))
                with
                | :? OperationCanceledException ->
                    // Cancelled mid-attempt: the pool still holds this id's reservation, so
                    // report the failure exactly once. `joined` is hoisted for this check.
                    if not joined then events.Enqueue(PathFailed(id, "cancelled"))
                | :? ObjectDisposedException ->
                    if not joined then events.Enqueue(PathFailed(id, "cancelled"))
                if acquired then
                    try joinSem.Release() |> ignore with _ -> ()
                wakeCoordinator ()
            }
        // One attempt: on failure the old connection simply stays.
        let refreshOneAsync (id: uint16) (inc: uint32) (attemptMs: int) : Task =
            task {
                try
                    let! outcome = joinOnceAsync id inc attemptMs
                    match outcome with
                    | JoinLanded link -> events.Enqueue(PathRefreshed(id, link))
                    | JoinSessionClosing -> events.Enqueue(PathSessionClosing id)
                with ex ->
                    events.Enqueue(PathRefreshFailed(id, ex.Message))
                wakeCoordinator ()
            }
        let refreshStart = Dictionary<uint16, int64>()
        let mutable lastReadBytes = bridge.ReadBytes
        let lastRxGeneration = Array.zeroCreate<uint32> session.Flows.SlotCount
        let lastRxDelivered = Array.zeroCreate<uint64> session.Flows.SlotCount
        let mutable lastIdleCheckNs = 0L
        let mutable sessionIdle = false
        let mutable refreshWakePending = false
        let mutable noPathWakePending = false
        let mutable refreshMsSum = 0L
        let mutable refreshMsMax = 0L
        let refreshDone (id: uint16) =
            match refreshStart.TryGetValue id with
            | true, t0 ->
                let ms = (clock.FreshNs() - t0) / 1_000_000L
                refreshMsSum <- refreshMsSum + ms
                refreshMsMax <- max refreshMsMax ms
                refreshStart.Remove id |> ignore
            | _ -> ()
        let drainEvents () =
            let mutable ev = Unchecked.defaultof<PathEvent>
            while events.TryDequeue(&ev) do
                match ev with
                | PathJoined(id, link) ->
                    pool.Joined id
                    refresher.NoteJoined(id, clock.FreshNs())
                    if session.Closed || stopDeadline () > 0L then link.Close()
                    else pending.Add link
                | PathFailed(id, msg) ->
                    pool.Failed(id, clock.FreshNs())
                    log ("path " + string id + ": " + msg)
                | PathRefreshed(id, link) ->
                    pool.Joined id
                    refreshDone id
                    refresher.OnReplaced(id, clock.FreshNs())
                    if session.Closed || stopDeadline () > 0L then link.Close()
                    else pending.Add link
                | PathRefreshFailed(id, _) ->
                    pool.Joined id
                    refreshDone id
                    refresher.OnFailed(id, clock.FreshNs())
                | PathSessionClosing id ->
                    // Authenticated and terminal: this session id is dead, so another JOIN
                    // cannot be accepted. Stop the in-flight and future attempts; the only
                    // useful work left is draining what the live paths still carry.
                    peerSessionClosing <- true
                    pool.Failed(id, clock.FreshNs())
                    if not joinCts.IsCancellationRequested then joinCts.Cancel()
            let mutable timer = Unchecked.defaultof<TimerEvent>
            while timerEvents.TryDequeue(&timer) do
                match timer with
                | RefreshWake -> refreshWakePending <- false
                | NoPathWake -> noPathWakePending <- false
        let attachJoined () =
            if pending.Count > 0 then
                for link in pending do
                    // A refresh replaces the live connection of the same id; the server already
                    // swapped it when it accepted the higher incarnation, so the local swap must
                    // be just as atomic: the incumbent keeps serving until the replacement is
                    // published, then it is closed exactly once.
                    let refresh = carrier.HasPath link.PathId
                    if refresh then carrier.ReplacePath link
                    else carrier.AddPath link
                    applying.Add link.PathId |> ignore
                    if not refresh || not readyLogged then
                        log ("path " + string link.PathId + " joined, paths=" + string carrier.PathCount)
                pending.Clear()
            // In async mode AddPath posts to the carrier and the session thread
            // applies it. Paths.Count read before that queue drains reported
            // paths=1 in the e2e handshake check while the session already had
            // every path. Report readiness only after the posted adds are applied.
            if carrier.PathOpsPending = 0 then applying.Clear()
            if not readyLogged && pool.InFlight = 0 && pending.Count = 0
               && carrier.PathOpsPending = 0 && carrier.PathCount >= pool.Target then
                readyLogged <- true
                log ("paths ready: paths=" + string carrier.PathCount)
        let presentIds () =
            let s = HashSet<uint16>()
            // Path 0 is the one the handshake itself created. While its first
            // PathAdd is still queued nothing for it is in `carrier.Paths`, so
            // hide it: otherwise the first pass would JOIN a second path 0
            // beside the handshake path. Once the add is applied, `Paths`
            // reports it and, after a loss, the pool rebuilds it.
            if carrier.PathOpsPending > 0 then s.Add 0us |> ignore
            for id in carrier.PathIds do s.Add id |> ignore
            for link in pending do s.Add link.PathId |> ignore
            for id in applying do s.Add id |> ignore
            s
        let plan () =
            // A terminal SessionClosing makes every further JOIN futile: planning stops, the
            // live paths drain, and `housekeeping` takes the peer-closed exit.
            if not session.Closed && stopDeadline () = 0L && not peerSessionClosing then
                let struct (attemptMs, budgetMs) = rejoinTiming ()
                let work = pool.Request(clock.FreshNs(), presentIds ())
                for i in 0 .. work.Length - 1 do
                    let struct (id, baseInc) = work.[i]
                    joinOneAsync id baseInc attemptMs budgetMs |> ignore
                if readyLogged then
                    // Compare application progress, not carrier frames: ACKs and keepalives
                    // do not make an idle session busy, and uploads need no inbound DATA.
                    let now = clock.FreshNs()
                    if now - lastIdleCheckNs >= 1_000_000_000L then
                        let readBytes = bridge.ReadBytes
                        let mutable busy = readBytes <> lastReadBytes || session.Tx.QueuedBytes > 0L || session.Tx.FillStepOpen
                        lastReadBytes <- readBytes
                        for i in 0 .. session.Flows.SlotCount - 1 do
                            let flow = session.Flows.Item i
                            if flow.Gen <> lastRxGeneration.[i] || flow.RxDelivered <> lastRxDelivered.[i]
                               || (flow.Active && (flow.Pending.Count > 0 || flow.Reserve.Count > 0)) then
                                busy <- true
                            lastRxGeneration.[i] <- flow.Gen
                            lastRxDelivered.[i] <- flow.RxDelivered
                        sessionIdle <- not busy
                        lastIdleCheckNs <- now
                    // Only blind-mode refresh needs an idle 1 s timer; degraded mode does zero work when idle.
                    if refreshBlind && refresher.Enabled && not refreshWakePending then
                        match rxChannel with
                        | Some ch ->
                            refreshWakePending <- true
                            task {
                                do! Task.Delay 1000
                                timerEvents.Enqueue RefreshWake
                                ch.Wake()
                            } |> ignore
                        | None -> ()
                    let due =
                        if refreshBlind then refresher.Due(now, carrier.PathIds, true, sessionIdle)
                        else
                            let degraded = refresher.DueDegraded(now, carrier.SnapshotPathHealth(), true, sessionIdle)
                            // Rotation runs on its own tick and never while idle, and it is
                            // skipped whenever degraded work already filled the pass. On all
                            // those passes DueRotation returns empty after its own gate, so
                            // test the gate first: building its inputs means PlateauIds, which
                            // scans every path on every housekeeping pass.
                            if rotateS <= 0 || degraded.Length > 0 || sessionIdle
                               || not (refresher.RotationDue now) then
                                degraded
                            else
                                let rotated =
                                    refresher.DueRotation(now, carrier.SnapshotPathHealth(), carrier.PlateauIds(),
                                                          true, sessionIdle, int64 rotateS * 1_000_000_000L,
                                                          allowAgeFallback = rotateAllowAgeFallback)
                                if rotated.Length > 0 then rotated else degraded
                    for id in due do
                        match pool.Reserve id with
                        | ValueSome inc ->
                            refreshStart.[id] <- clock.FreshNs()
                            refreshOneAsync id inc attemptMs |> ignore
                        | ValueNone -> refresher.OnFailed(id, clock.FreshNs())
        let closePool () =
            drainEvents ()
            for link in pending do link.Close()
            pending.Clear()
        attachJoined ()
        plan ()
        let listener = new Socket(listenAt.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        listener.Bind listenAt
        SocketTuning.fastOpenListen(listener, 512)
        listener.Listen 128
        listener.Blocking <- false
        use poller = new Poller()
        let statsMs = int64 (o.Int("stats-s", 0)) * 1000L
        // --stats-file: JSONL mirror of the same stats lines, for post-hoc analysis
        // (stderr / journald are lossy and hard to join). Mirror semantics: written
        // exactly where the stderr line is written, so it is gated by --stats-s
        // together with stderr (stats-s 0 disables both).
        use statsFile = statsFileFromOptions o
        let mutable lastStats = Environment.TickCount64
        // SIGINT/SIGTERM (or Ctrl-C on Windows): close the session with SESSION_CLOSE (spec 6.10a), at most 2 s.
        // The async main thread blocks on the coordinator's signal; the interrupt must
        // wake it, else SIGTERM set stopAt and nobody looked at it again (a client with
        // no path ignored SIGTERM until kill -9).
        use interrupted = new ManualResetEventSlim(false)
        use _interrupt = onInterrupt (fun () ->
            requestStop ()
            interrupted.Set()
            // The sync fallback waits in poller.Wait, not WaitAny: wake it too.
            poller.Wake())
        // Registration must happen before Wait: a WatchRead after Wait clears
        // the readiness Wait just filled. Accept runs after Wait, where the
        // listener's readiness is still visible.
        let watchListener (pl: Poller) = pl.WatchRead listener
        let noPathExitMs = int64 (max 0 (o.Int("no-path-exit-ms", 3000)))
        let noPathWatch = NoPathWatch(noPathExitMs * 1_000_000L, int64 (max 0 (o.Int("no-path-cap-s", 30))) * 1_000_000_000L)
        let housekeeping () =
            drainEvents ()
            attachJoined ()
            plan ()
            // Every path is gone but the pool still wants paths: the handshake
            // session itself died, and a JOIN cannot rebuild it in this process.
            // Exit so the service manager starts a fresh handshake. JOINs still in
            // flight (initial joins right after the handshake, or rejoins after a
            // mass reset into a session the server keeps --no-path-grace-s) hold the
            // exit off; see NoPathWatch.
            let noPath = carrier.PathOpsPending = 0 && carrier.PathCount = 0 && pending.Count = 0
            // One transition per pass: the reason rides along for the exit log, so an
            // operator can tell "nothing was being tried" from "the attempts never landed".
            let pathExit = noPathWatch.Evaluate(clock.FreshNs(), noPath, pool.InFlight + events.Count)
            let exitNow = pathExit <> NoPathExitReason.NoneYet
            if noPathWatch.Watching && not noPathWakePending then
                // Nothing else may wake an empty session: come back every 250 ms.
                match rxChannel with
                | Some ch ->
                    noPathWakePending <- true
                    task {
                        do! Task.Delay 250
                        timerEvents.Enqueue NoPathWake
                        ch.Wake()
                    } |> ignore
                | None -> ()
            if stopDeadline () = 0L && not session.Closed && pool.Target > 0 then
                if peerSessionClosing && noPath then
                    // The peer proved this session id dead. Retrying cannot help, and waiting for
                    // the absolute cap would spend 30 s on a foregone conclusion.
                    log "session lost: peer session closing, exiting for restart exit_reason=peer-closed"
                    Environment.Exit 75
                elif exitNow then
                    log ("session lost: no path remains, exiting for restart exit_reason="
                         + (if pathExit = NoPathExitReason.AbsoluteCapReached then "cap" else "idle"))
                    Environment.Exit 75
            if stopDeadline () > 0L && session.CloseState = CloseState.Open then
                log "closing the session"
                session.Close 0uy |> ignore
            // In async mode the coordinator emits the stats line on its own
            // thread, where the per-window counters live; this path serves the
            // synchronous fallback.
            if not asyncMode && statsMs > 0L && Environment.TickCount64 - lastStats >= statsMs then
                lastStats <- Environment.TickCount64
                let line = "stats " + carrier.Describe() + " rss_kib=" + string (rssKiB ())
                           + " refresh=" + string refresher.StartedCount + "/" + string refresher.ReplacedCount + "/" + string refresher.FailedCount
                           + " refresh_ms=" + string (if refresher.ReplacedCount + refresher.FailedCount > 0L then refreshMsSum / (refresher.ReplacedCount + refresher.FailedCount) else 0L) + "/" + string refreshMsMax + statsTag
                log line
                statsFile.WriteLine "client" statsTag line
                Tbt.Contracts.Trace.flush ()
        let acceptNow (pl: Poller) =
            if pl.IsReadable listener then
                let mutable go = true
                while go do
                    match tryAccept listener with
                    | null -> go <- false
                    | s -> if not (bridge.TryAdd s) then s.Dispose()
        let beforeWait (pl: Poller) =
            watchListener pl
            housekeeping ()
        let serve (pl: Poller) =
            housekeeping ()
            acceptNow pl

        if asyncMode then
            log "async mode: session loop on its own thread (TBTUN_ASYNC_MODE)"
            let coordinator =
                match ioGroup, rxChannel with
                | Some group, Some rx -> AsyncSessionCoordinator.createWith carrier clock group rx
                | _ -> AsyncSessionCoordinator.create carrier clock
            coordinator.BeforeWait <- watchListener
            coordinator.BeforeService <- serve
            coordinator.StatsEveryMs <- statsMs
            coordinator.OnStats <-
                (fun () ->
                    lastStats <- Environment.TickCount64
                    let line = "stats " + carrier.Describe() + " rss_kib=" + string (rssKiB ())
                               + " refresh=" + string refresher.StartedCount + "/" + string refresher.ReplacedCount + "/" + string refresher.FailedCount
                               + " refresh_ms=" + string (if refresher.ReplacedCount + refresher.FailedCount > 0L then refreshMsSum / (refresher.ReplacedCount + refresher.FailedCount) else 0L) + "/" + string refreshMsMax
                               + coordinator.Stats.DescribeWindow() + statsTag
                    log line
                    statsFile.WriteLine "client" statsTag line
                    Tbt.Contracts.Trace.flush ())
            coordinator.Start()
            // Wait on the coordinator's own signals. `carrier.Alive` reads owner-thread state
            // (the path set, pending ops, the session clock) from this thread; the coordinator
            // closes the carrier and publishes `Stopped` after releasing its descriptors, so that
            // is the only completion fact this thread needs. Each iteration takes one deadline
            // snapshot, so the wait and the loop condition cannot disagree.
            let mutable go = true
            while go do
                if stopExpired () then go <- false
                else
                    let deadline = stopDeadline ()
                    let waitMs =
                        if deadline <= 0L then Timeout.Infinite
                        else max 1 (int (deadline - Environment.TickCount64))
                    if deadline <= 0L then
                        let i = WaitHandle.WaitAny([| coordinator.Stopped.WaitHandle; interrupted.WaitHandle |], waitMs)
                        go <- i <> 0
                    else go <- not (coordinator.Stopped.Wait waitMs)
            coordinator.Stop()
        else
            // This thread owns the carrier: `carrier.Alive` is a local-owned read here.
            while carrier.Alive && not (stopExpired ()) do
                beforeWait poller
                carrier.Watch poller
                // WaitMs() is milliseconds; Poller.Wait takes microseconds.
                // While a JOIN is in flight, cap the wait so the result reaches
                // this thread without a second event source.
                let waitUs = carrier.WaitMs() * 1000
                let waitUs = if pool.InFlight > 0 then min waitUs 50_000 else waitUs
                poller.Wait waitUs
                clock.Tick() |> ignore
                acceptNow poller
                carrier.Service poller
        // Which terminal state, not just that it ended: a peer-confirmed close and a local
        // retry limit both set Closed, and an operator needs to tell them apart. The existing
        // prefix is kept so current readers still match.
        let closeOutcome =
            match session.CloseOutcome with
            | CloseOutcome.PeerConfirmed -> "peer-confirmed"
            | CloseOutcome.PeerResponseAcknowledged -> "peer-acknowledged"
            | CloseOutcome.RetryExhausted -> "retry-exhausted"
            | _ -> "none"
        log (if session.Closed
             then "session closed close_outcome=" + closeOutcome
             else "all paths closed")
        joinCts.Cancel()
        if not asyncMode then attachJoined ()
        closePool ()
        carrier.Close()
        if session.Closed then 0 else 1

let run (o: Options) =
    if o.Has "help" then
        Console.Error.WriteLine "usage: tbtun client --server HOST:PORT --listen ADDR:PORT --psk-file FILE [--carrier kernel|udp] [--paths 4] [--server-ports PORTS] [--min-active-paths min(paths,16)] [--window 1024] [--join-concurrency 32] [--path-refresh-s 60] [--path-rotate-s SECONDS (explicit age rotation; <=0 disables)] [--path-refresh-mode degraded|blind] [--stats-s 0] [--stats-file PATH]"
        0
    else runCore o
