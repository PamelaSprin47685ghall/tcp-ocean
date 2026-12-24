/// Client mode: one local TCP listener for the life of the process. A flow belongs
/// to exactly one authenticated session, even when all of its paths disappear.
module Tbt.Cli.Client

open System
open System.IO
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

/// SessionClosing is authenticated and terminal. A reset, timeout or invalid
/// response is NOT proof that the peer has lost the session.
type private JoinOutcome =
    | Joined of IPath
    | Failed of string
    | SessionClosing

let private tryExtractBootstrapReply (link: PathLink) (failed: byref<bool>) : byte[] | null =
    let mutable reply = Span<byte>.Empty
    if link.TryTakeHead(&failed) && link.TryTakeFrame(&reply) then reply.ToArray()
    else null

/// Preserve bytes received after the reply in the same PathLink. Before a
/// successful handoff we own both the socket and any pooled PathLink buffers.
let private tcpBootstrapAsync (server: IPEndPoint) (head: byte[]) (boot: byte[])
                              windowClamp notsentLowat userTimeoutMs video (ct: CancellationToken) =
    task {
        let socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        let mutable pending = ValueNone
        let mutable handedOff = false
        try
            SocketTuning.pathWith(socket, windowClamp, notsentLowat, userTimeoutMs)
            SocketTuning.fastOpenConnect socket
            do! socket.ConnectAsync(server, ct)
            let link = PathLink(socket, SocketTuning.probe ())
            if video then link.EnableVideo()
            pending <- ValueSome link
            link.Queue(ReadOnlySpan head)
            link.Queue(ReadOnlySpan boot)
            let! sent = link.SendAsync ct
            if sent <> IoResult.Progress then raise (IOException "path closed during bootstrap")
            let mutable failed = false
            let mutable result: byte[] | null = null
            while isNull result do
                ct.ThrowIfCancellationRequested()
                result <- tryExtractBootstrapReply link &failed
                if failed then raise (IOException "bad reply head")
                if isNull result then
                    let! received = link.ReceiveAsync ct
                    if received <> IoResult.Progress then raise (IOException "path closed during bootstrap")
            socket.Blocking <- false
            handedOff <- true
            return struct (link :> IPath, nonNull result)
        finally
            if not handedOff then
                match pending with
                | ValueSome link -> link.Close()
                | ValueNone -> socket.Dispose()
    }

/// The UDP bootstrap is exactly one datagram each way, with no HTTP head.
let private udpBootstrapAsync (server: IPEndPoint) (boot: byte[]) (ct: CancellationToken) =
    task {
        let socket = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
        let mutable handedOff = false
        try
            socket.ReceiveBufferSize <- 4 * 1024 * 1024
            socket.SendBufferSize <- 4 * 1024 * 1024
            let any = if server.AddressFamily = AddressFamily.InterNetworkV6 then IPAddress.IPv6Any else IPAddress.Any
            socket.Bind(IPEndPoint(any, 0))
            do! socket.ConnectAsync(server, ct)
            let! sent = socket.SendAsync(ReadOnlyMemory<byte>(boot), SocketFlags.None, ct)
            if sent <> boot.Length then raise (IOException "path closed during bootstrap")
            let buf = Array.zeroCreate<byte> 2048
            let! n = socket.ReceiveAsync(Memory<byte>(buf), SocketFlags.None, ct)
            if n <= 0 then raise (IOException "path closed during bootstrap")
            socket.Blocking <- false
            let path = UdpClientPath(socket) :> IPath
            handedOff <- true
            return struct (path, buf.[0 .. n - 1])
        finally
            if not handedOff then socket.Dispose()
    }

let private runCore (o: Options) =
    // Resolve every option before entering the permanent recovery loop. Usage
    // errors must not be hidden behind a missing peer or retried as network errors.
    validateClientOptions o
    markFromOptions o
    let profileName = o.ProfileName
    let drainMs = shutdownDrainMs o 2000
    let windowMode = windowCodec o
    let asyncMode = AsyncMode.isEnabled ()
    let server = endpoint (o.Text "server")
    let carrierUdp = isUdpCarrier o
    let hopPorts =
        if o.Has "server-ports" then portList (o.Text "server-ports")
        else [| server.Port |]
    if hopPorts.Length = 0 then failUsage "--server-ports needs at least one port"
    let servers = hopPorts |> Array.map (fun port -> IPEndPoint(server.Address, port))
    let host = if o.Has "host" then o.Text "host" else server.Address.ToString()
    let video = httpWrapperVideo o
    let head =
        if carrierUdp then Array.empty
        elif video then HttpVideo.requestHead host
        else requestHead host
    if head.Length > MaxHeadLength then failUsage "--host exceeds the bootstrap head limit"
    let listenAt = endpoint (o.Text "listen")
    let psks = readPsks (o.Text "psk-file")
    let pathCount = bounded o "paths" 4 1 256
    let mssRaw = bounded o "mss" 1448 576 9000
    // IPv6 minimum MTU less UDP and frame overhead, carried in the existing offer.
    let mss =
        if carrierUdp && server.AddressFamily = AddressFamily.InterNetworkV6 then min mssRaw 1255
        else mssRaw
    if carrierUdp then log ("carrier udp: mss_client=" + string mss)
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
    let concurrency = JoinBootstrap.clampConcurrency (o.Int("join-concurrency", JoinBootstrap.DefaultConcurrency))
    let pace = o.Int("uplink-pace", 0) <> 0
    let policedPass = o.Int("policed-passthrough", 0) <> 0
    let tupleMbit = max 0.0 (o.Float("tuple-mbit", 0.0))
    let gatePass2 = max 4096 (o.Int("gate-pass2", SocketTuning.GatePass2Limit))
    let ioThreads = o.Int("io-threads", min 4 (max 1 Environment.ProcessorCount))
    let requestedMin =
        defaultMinActivePaths
            (if o.Has "min-active-paths" then Some (o.Int("min-active-paths", 16)) else None)
            pathCount
    let refreshBlind = o.TextOr("path-refresh-mode", "degraded").ToLowerInvariant() = "blind"
    let rotateS = o.Int("path-rotate-s", 60)
    let rotateAllowAgeFallback = o.Has("path-rotate-s")
    let refreshAgeNs = int64 (max 0 (o.Int("path-refresh-s", 60))) * 1_000_000_000L
    let refreshPerTick = max 0 (o.Int("path-refresh-per-tick", 1))
    let refreshIdle = max 0 (o.Int("path-refresh-idle-per-tick", if refreshBlind then 8 else 0))
    let refreshTickNs = int64 (max 50 (o.Int("path-refresh-tick-ms", 1000))) * 1_000_000L
    let refreshInflight = max 1 (o.Int("path-refresh-inflight", 12))
    let jitter = float (max 0 (min 90 (o.Int("path-refresh-jitter-pct", 0)))) / 100.0
    let noPathCapS = bounded o "no-path-cap-s" 90 0 Int32.MaxValue
    let noPathCapMs = int (min (int64 Int32.MaxValue) (int64 noPathCapS * 1000L))
    let noPathExitMs = max 0 (o.Int("no-path-exit-ms", 3000))
    let statsMs = int64 (o.Int("stats-s", 0)) * 1000L
    use statsFile = statsFileFromOptions o
    let carrierName = if carrierUdp then "udp" else o.TextOr("carrier", "kernel").Trim().ToLowerInvariant()
    let codecName = if windowMode then "window" else "legacy"
    let startupSummary =
        "startup check=" + (if o.Has "check" then "ok" else "run")
        + " version=" + versionLine ()
        + " role=client"
        + " profile=" + profileName
        + " carrier=" + carrierName
        + " codec=" + codecName
        + " async=" + (if asyncMode then "on" else "off")
        + " window_clamp=" + string windowClamp
        + " drain_ms=" + string drainMs
        + " paths=" + string pathCount
        + " psks=" + string psks.Length
    if o.Has "check" then raise (CheckPassed startupSummary)
    log startupSummary

    // No accept while bootstrapping or pathless. The bounded kernel backlog
    // provides backpressure without creating flows in a dying session.
    use listener = new Socket(listenAt.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
    listener.Bind listenAt
    SocketTuning.fastOpenListen(listener, 512)
    listener.Listen 128
    listener.Blocking <- false
    use stop = new CancellationTokenSource()
    let stopToken = stop.Token
    use _interrupt = onInterrupt stop.Cancel
    log ("client listening; no_path_cap_s=" + string noPathCapS
         + (if noPathCapS = 0 then " (unlimited)" else ""))
    // Shared across successive sessions, started only once a peer authenticates.
    let ioGroup = lazy (
        if asyncMode then
            let group = AsyncPollerGroup(ioThreads)
            group.Start()
            Some group
        else None)

    // Both initial offers and JOINs use the same end-to-end attempt deadline.
    let exchange server boot (attemptMs: int) (parent: CancellationToken) =
        task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource parent
            deadline.CancelAfter attemptMs
            let ct = deadline.Token
            try
                ct.ThrowIfCancellationRequested()
                let! reply =
                    if carrierUdp then udpBootstrapAsync server boot ct
                    else tcpBootstrapAsync server head boot windowClamp notsentLowat userTimeoutMs video ct
                return Ok reply
            with
            | :? OperationCanceledException when ct.IsCancellationRequested -> return Error "bootstrap timed out"
            | :? SocketException as e -> return Error e.Message
            | :? IOException as e -> return Error (if ct.IsCancellationRequested then "bootstrap timed out" else e.Message)
        }

    // Visit the Cartesian product, not two lockstep moduli (which skip keys on
    // some ports). Keep the last working pair first for a fresh session.
    let mutable portIndex = 0
    let mutable keyIndex = 0
    let handshakeOnce ct =
        task {
            // Every attempt has a fresh nonce and client id, including retries.
            let offer = ClientOffer(psks.[keyIndex], Guid.NewGuid(), entropy, uint64 (unixMs ()), mss, pathCount,
                                    offerX25519 = offerX25519, offerChaCha8 = offerChaCha8,
                                    offerAegis = offerAegis, offerChaCha20 = offerChaCha20,
                                    ?windowOffer = (if windowMode then Some Tbt.Crypto.Bootstrap.WindowOffer.defaults else None))
            let! response = exchange servers.[portIndex] offer.Frame timeoutMs ct
            let result =
                match response with
                | Error msg -> Error msg
                | Ok(struct (link, reply)) ->
                    match offer.TryAccept(ReadOnlySpan reply) with
                    | ValueSome(struct (p, hello)) -> Ok(struct (link, p, int hello.MaxPaths))
                    | ValueNone ->
                        link.Close()
                        Error "handshake refused"
            if Result.isError result then
                portIndex <- (portIndex + 1) % servers.Length
                if portIndex = 0 then keyIndex <- (keyIndex + 1) % psks.Length
            return result
        }

    let runSession (link0: IPath) (p: SessionParams) (maxPaths: int) =
        let bridge = FlowBridge ValueNone
        let clock = CachedClock(SystemClock())
        let session = Session(Role.Client, p, bridge, clock, config)
        let statsTag = " session_tag=" + sessionTag p.Keys.SessionId
        bridge.Attach session
        let rxChannel = if asyncMode then Some (new RxChannel()) else None
        let group = ioGroup.Value
        let carrier = SessionCarrier(session, bridge, uplinkPace=pace, tupleMbit=(if pace then tupleMbit else 0.0),
                                     ?rxChannel=rxChannel, ?asyncIo=group, gatePass2=gatePass2,
                                     txSlots=txSlots, minActivePaths=requestedMin,
                                     policedPassthrough=policedPass)
        let coordinator =
            match group, rxChannel with
            | Some io, Some rx -> Some (AsyncSessionCoordinator.createWith carrier clock io rx)
            | _ -> None
        let poller = match coordinator with Some c -> c.Poller | None -> new Poller()
        use _stopWake = stopToken.Register(fun () -> poller.Wake())
        use joinStop = CancellationTokenSource.CreateLinkedTokenSource stopToken
        let targetPaths = min pathCount maxPaths
        // Exactly one attempt per reservation. PathPool owns concurrency, fresh
        // incarnations and exponential retry (200 ms to 2 s), including refusals.
        let pool = PathPool(targetPaths, concurrency, 200_000_000L, 2_000_000_000L, 1)
        let present = HashSet<uint16>()
        let refresher = PathRefresher(refreshAgeNs, refreshPerTick, refreshIdle, refreshTickNs, refreshInflight, 10_000_000_000L)
        refresher.Jitter <- jitter
        let watch = NoPathWatch(int64 noPathExitMs * 1_000_000L, int64 noPathCapS * 1_000_000_000L)
        let mutable retired = false
        let mutable readyLogged = false
        carrier.KeepAlive <- Some (fun () -> not retired && not stopToken.IsCancellationRequested)
        let retire reason =
            if not retired then
                retired <- true
                log ("session lost: starting fresh handshake reconnect_reason=" + reason + statsTag)
                joinStop.Cancel()
                carrier.RequestClose()
                poller.Wake()

        let joinOnce (remote: IPEndPoint) id inc attemptMs =
            task {
                let join = JoinOffer(p.Keys.PathKey, entropy, p.Keys.SessionId, p.Symbol, p.Caps, maxPaths, id, inc, mss, p.Keys.Suite)
                let! response = exchange remote join.Frame attemptMs joinStop.Token
                match response with
                | Error msg -> return Failed msg
                | Ok(struct (link, ack)) ->
                    match join.TryClassify(ReadOnlySpan ack) with
                    | JoinReply.Accepted _ ->
                        link.PathId <- id
                        match link with
                        | :? PathLink as pl -> pl.Incarnation <- inc
                        | :? UdpClientPath as up -> up.Incarnation <- inc
                        | _ -> ()
                        return Joined link
                    | JoinReply.SessionClosing ->
                        link.Close()
                        return SessionClosing
                    | JoinReply.Rejected _ | JoinReply.Invalid ->
                        link.Close()
                        return Failed "join refused"
            }

        // Only the owner touches the port cursor, pool and carrier. There is at
        // most one outstanding completion per id; shutdown joins the publishers
        // before closing any late successful paths left in the queue.
        let events = ConcurrentQueue<struct (uint16 * bool * Task<JoinOutcome>)>()
        let publishers = Array.create pool.Target Task.CompletedTask
        let mutable hop = portIndex
        let startJoin id inc refresh =
            hop <- (hop + 1) % servers.Length
            let srttMs = if session.Tx.HasMinRttNs then int (session.Tx.SrttNs / 1_000_000.0) else rttMs
            let attemptMs = JoinBootstrap.rejoinTimeoutMs srttMs noPathCapMs 15_000
            let work = joinOnce servers.[hop] id inc attemptMs
            publishers.[int id] <- work.ContinueWith(
                Action<Task<JoinOutcome>>(fun completed ->
                    events.Enqueue(struct (id, refresh, completed))
                    poller.Wake()), TaskContinuationOptions.ExecuteSynchronously)
        let refreshStart = Array.zeroCreate<int64> pool.Target
        let mutable refreshMsSum = 0L
        let mutable refreshMsMax = 0L
        let drainEvents () =
            let mutable ev = Unchecked.defaultof<struct (uint16 * bool * Task<JoinOutcome>)>
            while events.TryDequeue(&ev) do
                let struct (id, refresh, completed) = ev
                let outcome = completed.GetAwaiter().GetResult()
                if joinStop.IsCancellationRequested || session.CloseState <> CloseState.Open then
                    match outcome with Joined path -> path.Close() | _ -> ()
                else
                    let now = clock.FreshNs()
                    if refresh then
                        let ms = (now - refreshStart.[int id]) / 1_000_000L
                        refreshMsSum <- refreshMsSum + ms
                        refreshMsMax <- max refreshMsMax ms
                    match outcome with
                    | Joined link ->
                        pool.Joined id
                        if refresh then refresher.OnReplaced(id, now) else refresher.NoteJoined(id, now)
                        if carrier.HasPath id then carrier.ReplacePath link
                        else
                            carrier.AddPath link
                            log ("path " + string id + " joined, paths=" + string carrier.PathCount)
                    | Failed _ when refresh ->
                        pool.Joined id
                        refresher.OnFailed(id, now)
                    | Failed msg ->
                        pool.Failed(id, now)
                        log ("path " + string id + ": " + msg)
                    | SessionClosing -> retire "peer-closed"
        let closeJoins () =
            joinStop.Cancel()
            Task.WaitAll(publishers, drainMs) |> ignore
            drainEvents ()

        let mutable lastReadBytes = bridge.ReadBytes
        let lastRxGeneration = Array.zeroCreate<uint32> session.Flows.SlotCount
        let lastRxDelivered = Array.zeroCreate<uint64> session.Flows.SlotCount
        let mutable lastIdleCheckNs = 0L
        let mutable sessionIdle = true
        let planRefresh now =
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
            // A writer may have stopped after its final unacknowledged bytes.
            // Do not wait for another write, or for every requested path to join.
            let idle = sessionIdle && session.Tx.Head <= session.Tx.PeerAck
            let due =
                if refreshBlind then refresher.Due(now, carrier.PathIds, readyLogged, idle)
                else
                    let health = carrier.SnapshotPathHealth()
                    let degraded = refresher.DueDegraded(now, health, true, idle)
                    if not readyLogged || rotateS <= 0 || degraded.Length > 0 || idle
                       || not (refresher.RotationDue now) then degraded
                    else
                        refresher.DueRotation(now, health, carrier.PlateauIds(), true, idle,
                                              int64 rotateS * 1_000_000_000L, allowAgeFallback = rotateAllowAgeFallback)
            for id in due do
                match pool.Reserve id with
                | ValueSome inc ->
                    refreshStart.[int id] <- now
                    startJoin id inc true
                | ValueNone -> refresher.OnFailed(id, now)
            refreshBlind || not idle

        // Arms only while work needs a deadline. JOIN completions and shutdown
        // independently wake this exact poller, including the synchronous loop.
        use maintenance = new Timer(fun _ -> poller.Wake())
        let mutable intervalMs = Timeout.Infinite
        let setInterval ms =
            if ms <> intervalMs then
                intervalMs <- ms
                if asyncMode then maintenance.Change(ms, ms) |> ignore
        let mutable nextPlanNs = 0L
        let mutable previousPaths = 0
        let canAccept () =
            not retired && not stopToken.IsCancellationRequested && session.CloseState = CloseState.Open
            && carrier.PathCount > 0
        // Both loops run this *after* Watch has applied path ops, before a
        // potentially indefinite wait. In particular, Service may just have
        // pruned the last path and left no descriptor to wake a later pass.
        let beforeWait (pl: Poller) =
            let count = carrier.PathCount
            if stopToken.IsCancellationRequested then
                if session.CloseState = CloseState.Open then
                    log "closing the session"
                    session.Close 0uy |> ignore
                    pl.Wake()
            elif not retired && session.CloseState = CloseState.Open then
                let now = clock.FreshNs()
                let noPath = count = 0 && carrier.PathOpsPending = 0
                // A scheduled retry in backoff is still work. With live local
                // sockets only the absolute cap may interrupt recovery. With
                // no flows, give JOIN a short chance before a fresh handshake.
                let outstanding = if bridge.Active > 0 then pool.Target - count else 0
                match watch.Evaluate(now, noPath, outstanding) with
                | NoPathExitReason.AbsoluteCapReached -> retire "cap"
                | NoPathExitReason.NoJoinsIdleExpired when bridge.Active = 0 -> retire "idle"
                | NoPathExitReason.NoJoinsIdleExpired
                | NoPathExitReason.NoneYet ->
                    if not readyLogged && count >= pool.Target then
                        readyLogged <- true
                        log ("paths ready: paths=" + string count)
                    if count < pool.Target && pool.InFlight < concurrency
                       && (count <> previousPaths || now >= nextPlanNs) then
                        present.Clear()
                        for id in carrier.PathIds do present.Add id |> ignore
                        let work = pool.Request(now, present)
                        for struct (id, inc) in work do startJoin id inc false
                        // Avoid a scan on every data frame while missing ids
                        // are backing off. Never delay a newly freed JOIN slot.
                        nextPlanNs <- if work.Length = 0 then now + 100_000_000L else now
                    previousPaths <- count
                    let refreshWake = count > 0 && refresher.Enabled && planRefresh now
                    setInterval (if count < pool.Target then 200 elif refreshWake then 1000 else Timeout.Infinite)
            elif count = 0 then retire "peer-closed"
            if canAccept () then pl.WatchRead listener
        let beforeService (pl: Poller) =
            drainEvents ()
            if canAccept () && pl.IsReadable listener then
                // A continuously full backlog must not starve path service.
                let mutable budget = 32
                while budget > 0 && not stopToken.IsCancellationRequested do
                    match tryAccept listener with
                    | null -> budget <- 0
                    | s ->
                        budget <- budget - 1
                        if not (bridge.TryAdd s) then s.Dispose()

        let writeStats extra =
            let finished = refresher.ReplacedCount + refresher.FailedCount
            let line = "stats " + carrier.Describe() + " rss_kib=" + string (rssKiB ())
                       + " refresh=" + string refresher.StartedCount + "/" + string refresher.ReplacedCount + "/" + string refresher.FailedCount
                       + " refresh_ms=" + string (if finished > 0L then refreshMsSum / finished else 0L) + "/" + string refreshMsMax
                       + extra + statsTag
            log line
            statsFile.WriteLine "client" statsTag line
            Tbt.Contracts.Trace.flush ()

        carrier.AddPath link0
        log ("session up: S=" + string p.Symbol + " paths=" + string carrier.PathCount
             + " target_paths=" + string targetPaths + " server_max_paths=" + string maxPaths
             + " window_clamp=" + string windowClamp + " " + describeOffer p.Keys.Suite p.Caps)
        if pathCount > maxPaths then
            log ("note: requested --paths " + string pathCount + " exceeds server --max-paths "
                 + string maxPaths + "; aligned to " + string targetPaths)
        match coordinator with
        | Some c ->
            log "async mode: session loop on its own thread (TBTUN_ASYNC_MODE)"
            c.BeforeWait <- beforeWait
            c.BeforeService <- beforeService
            c.OnOwnerExit <- closeJoins
            c.StatsEveryMs <- statsMs
            c.OnStats <- (fun () -> writeStats (c.Stats.DescribeWindow()))
            try
                c.Start()
                if WaitHandle.WaitAny([| c.Stopped.WaitHandle; stopToken.WaitHandle |]) = 1 then
                    c.Stopped.Wait(drainMs) |> ignore
            finally
                c.Stop()
                if c.Stopped.IsSet then c.Stopped.Dispose()
        | None ->
            use pl = poller
            let mutable lastStats = Environment.TickCount64
            let mutable stopBy = Int64.MaxValue
            try
                while carrier.Alive && Environment.TickCount64 < stopBy do
                    carrier.Watch pl
                    beforeWait pl
                    let now = Environment.TickCount64
                    if stopToken.IsCancellationRequested && stopBy = Int64.MaxValue then stopBy <- now + int64 drainMs
                    let mutable waitMs = if carrier.PathCount = 0 then 200 else carrier.WaitMs()
                    if intervalMs > 0 then waitMs <- min waitMs intervalMs
                    if statsMs > 0L then waitMs <- int (min (int64 waitMs) (max 0L (lastStats + statsMs - now)))
                    if stopBy <> Int64.MaxValue then waitMs <- min waitMs 50
                    pl.Wait(waitMs * 1000)
                    clock.Tick() |> ignore
                    beforeService pl
                    carrier.Service pl
                    if statsMs > 0L && Environment.TickCount64 - lastStats >= statsMs then
                        lastStats <- Environment.TickCount64
                        writeStats ""
            finally
                closeJoins ()
                carrier.Close()
        if session.Closed then
            let closeOutcome =
                match session.CloseOutcome with
                | CloseOutcome.PeerConfirmed -> "peer-confirmed"
                | CloseOutcome.PeerResponseAcknowledged -> "peer-acknowledged"
                | CloseOutcome.RetryExhausted -> "retry-exhausted"
                | _ -> "none"
            log ("session closed close_outcome=" + closeOutcome)
        elif session.Faulted then log ("session fault: " + session.Fault + statsTag)
        elif not retired then log "all paths closed"

    try
        while not stopToken.IsCancellationRequested do
            let wave = JoinBootstrap.tryRepeatedAsync attempts JoinBootstrap.HandshakeBudgetMs backoff stopToken handshakeOnce
            let delay =
                match wave.GetAwaiter().GetResult() with
                | Ok(struct (link, p, maxPaths)) ->
                    if stopToken.IsCancellationRequested then link.Close()
                    else runSession link p maxPaths
                    // Also rate-limit a peer that accepts then immediately closes.
                    backoff 0
                | Error msg ->
                    if not stopToken.IsCancellationRequested then log ("handshake failed: " + msg + "; retrying")
                    backoff (attempts - 1)
            stopToken.WaitHandle.WaitOne(delay) |> ignore
        0
    finally
        if ioGroup.IsValueCreated then ioGroup.Value |> Option.iter (fun group -> group.Stop())

let run (o: Options) =
    if o.Has "help" then
        Console.Error.WriteLine usageText
        0
    else runCore o
