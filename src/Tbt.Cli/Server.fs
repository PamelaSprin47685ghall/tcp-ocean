/// Server mode: TCP listener for paths; each flow connects to the target (spec 6.5.9
/// bootstrap classification; failures stay silent).
module Tbt.Cli.Server

open System
open System.Collections.Generic
open System.Threading
open System.Net
open System.Diagnostics
open System.Net.Sockets
open Tbt.Contracts
open Tbt.Crypto
open Tbt.Session
open Tbt.Session.Handshake
open Tbt.Carrier
open Tbt.Async
open Tbt.Cli.Common

/// Whether a JOIN for this session must be refused rather than admitted.
///
/// Four conditions, and each one has a reason:
///   · `retired` — the entry has left `sessions`, so an accept would attach a path to a session that
///     nothing services and nothing closes. It must be a function of the argument, not of a
///     momentary reading of the carrier.
///   · `closeState <> Open` — the session is closing or closed: admitting would hand out a path that
///     is torn down in the same breath.
///   · `pathClosing` — the incarnation in the frame belongs to a path already in PATH_CLOSE.
///   · `not alive` — the session is faulted, closed, or out of path grace. Grace matters: while it
///     holds, `alive` is true with zero paths, which is exactly the state a client rejoins from
///     after a burst of resets. That case must stay admissible; only after the grace expires does
///     the session become unserviceable.
///
/// Kept at module scope, not inlined in the decision, so the rule can be tested on its own without
/// constructing a whole server loop.
let joinMustReject (retired: bool) (closeState: CloseState) (pathClosing: bool) (alive: bool) =
    retired || closeState <> CloseState.Open || pathClosing || not alive

/// How long a reaped entry stays addressable for JOIN when its tail has not finished.
///
/// The blocking reap used to keep a dying session in `sessions` for up to `t.Join 5000`. This is the
/// same bound, applied without waiting for it: an entry leaves earlier the moment its own loop
/// publishes `Stopped` (its keys are then meaningless), and never later than this. It bounds the
/// retained memory; it does not extend any protocol deadline.
let retireWindowMs = 5000L

/// Whether a retired entry should be dropped from the addressable list.
///
/// `released` is the session's own claim that its teardown finished; the deadline is the backstop
/// for a tail that never finishes, so the list cannot grow without bound.
let retireExpired (released: bool) (nowMs: int64) (reapedAtMs: int64) =
    released || nowMs - reapedAtMs > retireWindowMs

/// What a JOIN decision needs from one session: its carrier and its admission state.
///
/// `[<Struct>]` so the server hands one over per JOIN frame without allocating; a record distinct
/// from `Entry` so the rule can be driven with a real carrier and a real admission and no server
/// loop (an `Entry` is private here and carries a coordinator).
[<Struct>]
type JoinTarget =
    { Carrier: SessionCarrier
      Admission: JoinAdmission }

/// What one authenticated JOIN frame did.
[<RequireQualifiedAccess>]
type JoinOutcome =
    /// The frame did not authenticate for this target: the caller tries the next session.
    | NotMine
    /// The path is attached; the session services it from here on.
    | Accepted
    /// The session owner now owns the link; pending credit remains with the reactor.
    | Queued
    /// A frozen reject/replay ack was queued; the caller owns its terminal drain and close.
    | Refused
    /// A terminal verdict with nothing actionable: the path is closed.
    | Closed

/// Decide one authenticated JOIN against one session (spec 6.5.7.4). True when the frame was
/// consumed, i.e. anything but `NotMine`.
///
/// `blocked` also covers `not c.Alive`. Without it, a session whose last path left and whose grace
/// expired looks like a healthy empty session to `Decide` (its `CloseState` is still `Open`,
/// capacity is free), so a JOIN racing the reaper would be ACCEPTED into a session that the same
/// round removes and closes — a positive ACK for a path that is closed a moment later. With it,
/// such a JOIN gets a MAC'd reject, which is what the client can act on.
///
/// `retired` makes the answer for a reaped session a function of the argument, not of a race with
/// its tail: accepting is impossible even if `Alive` were to read true for a moment.
///
/// `reply` is the path's transmit, the one thing this rule cannot own (kernel `PathLink` and TUN
/// `TunPath` differ). Everything that decides, and every side effect on the session, lives here, so
/// the server loop and the tests run one implementation rather than two that can drift.
/// Record the identity of an accepted path before it is attached or promoted.
///
/// The authenticated JOIN already carries the peer's incarnation; it is what replay protection
/// keys on. The local path kept only the id, so every server-side diagnostic reported incarnation
/// 0 and two-ended evidence of a rejoin could not be compared at all. Writing it here, before
/// `ReplacePath` / `TakeOver`, keeps the value on the path the session actually services.
///
/// A narrow cast, not an `IPath` member: the TUN path has no incarnation on the wire, and
/// widening the interface would change an ABI for a diagnostic.
let setPathIdentity (link: IPath) (pathId: uint16) (incarnation: uint32) =
    link.PathId <- pathId
    match link with
    | :? PathLink as pl -> pl.Incarnation <- incarnation
    | _ -> ()

let decideJoin (reply: IPath -> byte[] -> unit) (t: JoinTarget) (link: IPath) (frame: byte[]) (retired: bool) =
    let s = t.Carrier.Session
    match tryJoin s.Keys.PathKey (ReadOnlySpan frame) with
    | ValueSome r ->
        let c = t.Carrier
        // `retired` first: see the note above on why it cannot be inferred from `Alive`.
        let blocked =
            joinMustReject retired s.CloseState (s.PathState r.PathId = PathCloseState.Closing) c.Alive
        let d = t.Admission.Decide(ReadOnlySpan frame, r, c.PathCount, c.HasPath r.PathId, blocked)
        match d.Verdict with
        | JoinVerdict.Accept ->
            setPathIdentity link r.PathId (uint32 r.Incarnation)
            reply link d.Ack
            // A higher incarnation replaces the path (spec 6.5.7.4 rule 6).
            c.ReplacePath link
            JoinOutcome.Accepted
        | JoinVerdict.Reject
        | JoinVerdict.Replay ->
            reply link d.Ack
            JoinOutcome.Refused
        | _ ->
            link.Close()
            JoinOutcome.Closed
    | ValueNone -> JoinOutcome.NotMine

/// Try the live sessions first, then the retired ones (spec 5.8 message order).
///
/// The order is the contract, not a detail: in the round a session dies its entry is still in the
/// live list and is refused by `not alive`; from the next round on it is only in the retired list
/// and is refused by `retired`. Both answers carry a MAC'd ack, so a path refresh racing the death
/// is refused rather than silently dropped.
///
/// Accessors instead of arrays: the server owns two mutable lists and passes their index/count, so
/// this costs no per-frame allocation and the loop stays the only thing that mutates them.
let tryJoinAnyOf (reply: IPath -> byte[] -> unit)
                 (liveAt: int -> JoinTarget) (liveCount: int)
                 (retiredAt: int -> JoinTarget) (retiredCount: int)
                 (link: IPath) (frame: byte[]) =
    let mutable outcome = JoinOutcome.NotMine
    let mutable i = 0
    while outcome = JoinOutcome.NotMine && i < liveCount do
        outcome <- decideJoin reply (liveAt i) link frame false
        i <- i + 1
    let mutable j = 0
    while outcome = JoinOutcome.NotMine && j < retiredCount do
        outcome <- decideJoin reply (retiredAt j) link frame true
        j <- j + 1
    outcome

/// An authenticated JOIN transfers its link to the session owner until completion.
/// The gate protects queue credit and seal only; it never protects session state.
type JoinInbox(capacity: int, wake: unit -> unit) =
    let gate = obj ()
    let queue = Queue<struct (JoinTarget * IPath * byte[] * Join.JoinRequest * int64 * (JoinOutcome -> unit))>()
    let mutable sealed' = false
    member _.TryOffer(target, link, frame, request, deadline, complete) =
        let accepted = lock gate (fun () ->
            if sealed' || queue.Count >= capacity then false
            else queue.Enqueue(struct (target, link, frame, request, deadline, complete)); true)
        if accepted then
            // Enqueue transfers ownership even if the wake descriptor is gone.
            try wake () with _ -> ()
        accepted
    member this.Drain(now: int64, queueReply: IPath -> byte[] -> unit) =
        this.DrainWithClock((fun () -> now), queueReply)
    member this.DrainWithClock(now: unit -> int64, queueReply: IPath -> byte[] -> unit) =
        let mutable running = true
        while running do
            let item = lock gate (fun () -> if sealed' || queue.Count = 0 then ValueNone else ValueSome(queue.Dequeue()))
            match item with
            | ValueNone -> running <- false
            | ValueSome(struct (target, link, frame, request, deadline, complete)) ->
                let carrier = target.Carrier
                let session = carrier.Session
                let mutable handedOff = false
                let mutable frozenAccept = false
                let finish outcome = try complete outcome with _ -> ()
                let close () = try link.Close() with _ -> ()
                try
                    if now () >= deadline then
                        close ()
                        finish JoinOutcome.Closed
                    else
                        let blocked = joinMustReject false session.CloseState (session.PathState request.PathId = PathCloseState.Closing) carrier.Alive
                        let decision = target.Admission.Decide(ReadOnlySpan frame, request, carrier.PathCount, carrier.HasPath request.PathId, blocked)
                        match decision.Verdict with
                        | JoinVerdict.Accept ->
                            frozenAccept <- true
                            setPathIdentity link request.PathId (uint32 request.Incarnation)
                            queueReply link decision.Ack
                            handedOff <- true
                            if carrier.ReplacePathOnOwner link then finish JoinOutcome.Accepted
                            else
                                session.Fail "JOIN commit failed after accept"
                                finish JoinOutcome.Closed
                                this.Seal()
                                running <- false
                        | JoinVerdict.Reject | JoinVerdict.Replay ->
                            queueReply link decision.Ack
                            finish JoinOutcome.Refused
                        | _ ->
                            close ()
                            finish JoinOutcome.Closed
                with ex ->
                    if not handedOff then close ()
                    finish JoinOutcome.Closed
                    if frozenAccept then
                        session.Fail ("JOIN commit failed: " + ex.GetType().Name)
                        this.Seal()
                        running <- false
    member _.Seal() =
        let abandoned = lock gate (fun () ->
            sealed' <- true
            let items = queue.ToArray()
            queue.Clear()
            items)
        for struct (_, link, _, _, _, complete) in abandoned do
            try link.Close() with _ -> ()
            try complete JoinOutcome.Closed with _ -> ()

/// Drain a terminal reply on write readiness, without blocking the reactor.
let serviceReplyDrain expired writable idle send close =
    if expired || idle () then
        close ()
        true
    elif writable then
        if send () = IoResult.Closed || idle () then
            close ()
            true
        else false
    else false

/// A path before its bootstrap is classified.
[<Sealed>]
type private Pending(link: PathLink, since: int64) =
    let mutable completion = 0
    member _.Link = link
    member _.Since = since
    /// Not ours: read and drop until the peer closes or the time runs out.
    member val Silent = false with get, set
    /// An authenticated terminal reply is queued; no further reads are classified.
    member val DrainingReply = false with get, set
    member val OwnerQueued = false with get, set
    member _.Complete(outcome: JoinOutcome) =
        let value = match outcome with JoinOutcome.Accepted -> 1 | JoinOutcome.Refused -> 2 | _ -> 3
        if Interlocked.CompareExchange(&completion, value, 0) = -1 && value = 2 then
            link.Close()
    member _.Abandon() =
        if Interlocked.Exchange(&completion, -1) = 2 then link.Close()
    member _.Completion = Volatile.Read(&completion)

[<Sealed>]
type private Entry(carrier: SessionCarrier, maxPaths: int, admission: JoinAdmission, coordinator: AsyncSessionCoordinator option, statsTag: string, key: byte[], inbox: JoinInbox option) =
    member _.Key = key
    member _.Inbox = inbox
    member _.StatsTag = statsTag
    member _.Carrier = carrier
    member _.MaxPaths = maxPaths
    member _.Admission = admission
    member _.Coordinator = coordinator
    /// The two fields a JOIN decision reads, handed to `decideJoin` so the loop and the tests run
    /// one rule. A struct, so this costs no allocation per JOIN frame.
    member e.Target = { Carrier = carrier; Admission = admission }

let private runCore (o: Options) =
    validateServerOptions o
    let serverVideoDetect = httpWrapperVideo o
    markFromOptions o
    let profileName = o.ProfileName
    let drainMs = shutdownDrainMs o 5000
    let windowMode = windowCodec o
    let asyncMode = AsyncMode.isEnabled ()
    if asyncMode then log "async mode: one poller and one thread per session (TBTUN_ASYNC_MODE)"
    let mutable asyncGroup: AsyncPollerGroup option = None
    let ensureIoPool () =
        match asyncGroup with
        | Some group -> group
        | None ->
            // One IO thread per vCPU, at most four. On a 2-vCPU host four threads
            // only added context switches and split each wakeup's batch.
            let group = AsyncPollerGroup(o.Int("io-threads", min 4 (max 1 Environment.ProcessorCount)))
            group.Start()
            log ("async IO pool: " + string group.ThreadCount + " threads")
            asyncGroup <- Some group
            group
    let listenAt = if o.Has "listen" then ValueSome(endpoint (o.Text "listen")) else ValueNone
    let target = endpoint (o.Text "target")
    let psks = readPsks (o.Text "psk-file")
    let mss = o.Int("mss", 1448)
    let maxPaths = bounded o "max-paths" 64 1 256
    let maxSessions = bounded o "max-sessions" 32 1 4096
    let maxPending = bounded o "max-pending" 64 1 4096
    /// A session whose every path dropped at once stays joinable this long (s).
    let noPathGraceNs = int64 (bounded o "no-path-grace-s" 105 0 Int32.MaxValue) * 1_000_000_000L
    let windowClamp = o.Int("window-clamp", SocketTuning.WindowClamp)
    let statsMs = int64 (o.Int("stats-s", 0)) * 1000L
    // --stats-file: JSONL mirror of the same stats lines (stderr / journald are lossy
    // and hard to join). Several sessions share one sink; writes serialise inside it.
    use statsFile = statsFileFromOptions o
    // Congestion-control re-init of carrier sockets (0 = off).
    // Default pick "degraded" reads cached PathHealth snapshots (zero getsockopt), does nothing
    // while idle, and only re-inits sockets stuck in Loss or BBR collapse (never healthy fast paths).
    let ccNudgePick = o.TextOr("cc-nudge-pick", "degraded").ToLowerInvariant()
    let ccNudge =
        CcNudgePlan<System.Net.Sockets.Socket>(int64 (max 0 (o.Int("cc-nudge-s", 0))) * 1_000_000_000L,
                                               1_000_000_000L, (ccNudgePick = "worst"))
    let ccNudgeVia = o.TextOr("cc-nudge-via", "reno")
    // Downlink group pacing: 0 (default) keeps the pre-existing unpaced write
    // gate; 1 charges the session RateGroup so a 256-path burst cannot outrun
    // the bottleneck. Direction-neutral: the client has the same switch as
    // --uplink-pace.
    let pace = o.Int("pace", 0) <> 0
    // Experimental: once a per-path policer is inferred, allow past the aggregate window.
    // Off by default; the aggregate window is the only burst-queue limiter across tuples.
    let policedPass = o.Int("policed-passthrough", 0) <> 0
    // Pass-2 write-gate queue per path. The default stays SocketTuning.GatePass2Limit;
    // the switch exists so a smaller queue can be compared as one variable.
    let gatePass2 = max 4096 (o.Int("gate-pass2", SocketTuning.GatePass2Limit))
    // Send-side supply: TCP_NOTSENT_LOWAT and async tx slots. Defaults are the
    // product values; the switches exist so the two can be compared alone.
    let notsentLowat = SocketTuning.notsentLowatFor (o.Int("notsent-lowat", SocketTuning.NotSentLimit))
    let userTimeoutMs = SocketTuning.userTimeoutMsFor (o.Int("user-timeout-ms", SocketTuning.UserTimeoutMs))
    let txSlots = SocketTuning.txSlotsFor (o.Int("tx-slots", 64))
    // "full" = always-read + read-after-Service, each Receive capped at
    // TunRecvBudget so Service / downlink / ACKs interleave (virtual-ACK grace).
    // "adaptive" = same always-read, but each Receive runs until EAGAIN and
    // yields every TunRecvYieldUs (or when a path/session ACK is due).
    // "main" = poller-gated Receive, 4096 cap, no post-Service read.
    let drainMode =
        match o.TextOr("tun-drain", "adaptive").ToLowerInvariant() with
        | "main" -> "main"
        | "adaptive" -> "adaptive"
        | _ -> "full"
    let recvBudget =
        let fallback =
            match drainMode with
            | "main" -> SocketTuning.MainDrainRecvBudget
            | "adaptive" -> SocketTuning.AdaptiveDrainRecvBudget
            | _ -> SocketTuning.TunRecvBudget
        o.Int("tun-recv-budget", fallback)
    let recvYieldUs = max 1 (o.Int("tun-recv-yield-us", SocketTuning.TunRecvYieldUs))
    // --tun-sndbuf: 0 = leave the kernel default; -1 = window_clamp × paths
    // (applied when the session comes up); >0 = that many bytes. Default is
    // TunSndBuf (2 MB).
    let sndBufMode = o.Int("tun-sndbuf", SocketTuning.TunSndBuf)
    let config = sessionConfigFrom o (Some maxPaths)
    let entropy = SystemEntropy()
    let clock = CachedClock(SystemClock())
    let probe = SocketTuning.probe ()
    let struct (offerAegis, offerChaCha8, offerChaCha20, offerX25519) = offerFromOptions o
    /// The initial step grant must not exceed the receiver's own window: a peer that honours
    /// a larger grant would send past what this end can hold and the cells would be refused.
    let grant0 =
        if windowMode then uint16 (WindowGeometry.stepsFor mss config.WindowSteps)
        else uint16 config.WindowSteps
    let offer = ServerOffer(psks, entropy, grant0, maxPaths,
                            offerX25519 = offerX25519, offerChaCha8 = offerChaCha8,
                            offerAegis = offerAegis, offerChaCha20 = offerChaCha20,
                            ?windowOffer = (if windowMode then Some Tbt.Crypto.Bootstrap.WindowOffer.defaults else None))
    let pending = List<Pending>()
    let sessions = List<Entry>()
    let mutable stop = 0
    /// Sessions reaped this round, still addressable for a JOIN for a short window.
    ///
    /// The blocking reap used to keep a dying session in `sessions` for up to its 5 s join, and a
    /// JOIN that raced the death got a MAC'd reject because `Decide` saw a closing/sick session.
    /// Removing the entry at once (the non-blocking reap) turned that reject into silence: the new
    /// path was classified as "no session", left pending, and closed silently after 60 s.
    ///
    /// So the entry stays here, with the instant it was reaped, and leaves when the session's own
    /// loop publishes `Stopped` (the release is finished, so its keys must not be honoured) or when
    /// the window closes. The window is the old join timeout, so addressability is what it was; the
    /// difference is that nobody waits for it.
    let retiring = List<struct (Entry * int64)>()
    // --carrier selects the path transport and nothing else. Both ends resolve the name
    // through `isUdpCarrier`, and the combinations that cannot work are refused before any
    // socket or TUN exists: a rejected flag must not leave a device, a listener, or a
    // second TCP socket behind.
    let isUdp = isUdpCarrier o
    if isUdp && o.Has "tun" then failUsage "--carrier udp and --tun are mutually exclusive"
    if isUdp && o.Has "listen-ports" then
        failUsage "--carrier udp holds one datagram socket; --listen-ports needs the kernel TCP carrier"
    if isUdp && listenAt.IsNone then failUsage "--carrier udp needs --listen"
    if not isUdp && listenAt.IsNone && not (o.Has "tun") then
        failUsage "need --listen or --tun with --tun-listen"
    if o.Has "tun" && not (o.Has "tun-listen") then failUsage "option --tun-listen is required with --tun"
    if o.Has "listen-ports" then portList (o.Text "listen-ports") |> ignore
    let carrierName = o.TextOr("carrier", "kernel").Trim().ToLowerInvariant()
    let codecName = if windowMode then "window" else "legacy"
    let startupSummary =
        "startup check=" + (if o.Has "check" then "ok" else "run")
        + " version=" + versionLine ()
        + " role=server"
        + " profile=" + profileName
        + " carrier=" + carrierName
        + " codec=" + codecName
        + " async=" + (if asyncMode then "on" else "off")
        + " window_clamp=" + string windowClamp
        + " drain_ms=" + string drainMs
        + " max_paths=" + string maxPaths
        + " psks=" + string psks.Length
    if o.Has "check" then raise (CheckPassed startupSummary)
    log startupSummary
    // Kernel TCP listener for paths (the baseline carrier); optional when a TUN is used.
    let listener: Socket | null =
        match listenAt with
        | ValueSome _ when isUdp -> null
        | ValueSome at ->
            let l = new Socket(at.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            l.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true)
            l.Bind at
            SocketTuning.prepareListener l windowClamp
            SocketTuning.fastOpenListen(l, 512)
            l.Listen 512
            l.Blocking <- false
            log ("server on " + at.ToString() + " (kernel TCP) -> " + target.ToString())
            l
        | ValueNone -> null
    // User-space TCP on a TUN device (spec 4.1): the server's carrier for paths.
    let tun: TunStack | null =
        if o.Has "tun" then
            let at = endpoint (o.Text "tun-listen")
            let qlen = o.Int("tun-txqueuelen", SocketTuning.TunTxQueueLen)
            let openSnd =
                if sndBufMode <= 0 then 0 else sndBufMode
            match TunStack.Open(o.Text "tun", at, clock, entropy, maxPaths * 64, windowClamp, qlen, openSnd) with
            | null -> failUsage ("cannot open TUN device " + o.Text "tun")
            | t ->
                let qmsg =
                    if qlen <= 0 then "txqueuelen=left-default"
                    elif t.TxQueueOk then "txqueuelen=" + string t.TxQueueLen
                    else "txqueuelen=" + string qlen + " failed errno=" + string t.TxQueueErrno + " (need CAP_NET_ADMIN; continuing)"
                let bmsg =
                    if sndBufMode < 0 then "tun_sndbuf=auto (window_clamp x paths, at session)"
                    elif sndBufMode = 0 then "tun_sndbuf=left-default"
                    elif t.SndBufOk then "tun_sndbuf=" + string t.SndBuf
                    else "tun_sndbuf=" + string t.SndBuf + " failed errno=" + string t.SndBufErrno
                let ymsg = if drainMode = "adaptive" then " recv_yield_us=" + string recvYieldUs else ""
                log ("server on " + at.ToString() + " (user-space TCP on " + o.Text "tun" + ") -> " + target.ToString()
                     + " window_clamp=" + string windowClamp + " " + qmsg + " " + bmsg
                     + " tun_drain=" + drainMode + " recv_budget=" + string recvBudget + ymsg)
                t
        else null
    // --carrier udp: one wildcard datagram socket on the --listen address serves every
    // path (UDP carrier phase 1). A datagram is one frame; the demux routes bound peers
    // straight to their path and offers unbound peers to the classifier (the bootstrap
    // frame).
    let demux: UdpDemux | null =
        if isUdp then
            match listenAt with
            | ValueSome at ->
                let s = new Socket(at.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
                s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true)
                s.Bind at
                s.Blocking <- false
                log ("server on " + at.ToString() + " (UDP carrier) -> " + target.ToString())
                UdpDemux(s)
            | ValueNone -> failUsage "--carrier udp needs --listen"
        else null
    if isNull listener && isNull tun && isNull demux then failUsage "need --listen or --tun with --tun-listen"
    let listenSocks =
        let extras =
            match listenAt with
            | ValueSome at when o.Has "listen-ports" ->
                portList (o.Text "listen-ports")
                |> Array.choose (fun p ->
                    if p = at.Port then None
                    else
                        let ep = IPEndPoint(at.Address, p)
                        let s = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true)
                        s.Bind ep
                        SocketTuning.prepareListener s windowClamp
                        SocketTuning.fastOpenListen(s, 512)
                        s.Listen 512
                        s.Blocking <- false
                        log ("server also on " + ep.ToString() + " (kernel TCP)")
                        Some s)
            | _ -> Array.empty
        match listener with
        | null -> extras
        | l -> Array.append [| l |] extras
    // The poller is created before the signal handler: closing the listener alone
    // does not wake epoll_wait, so SIGTERM must write the poller's private eventfd.
    use poller = new Poller()
    use _signals = onInterrupt (fun () ->
        Volatile.Write(&stop, 1)
        log "shutdown requested"
        match listener with
        | null -> ()
        | l -> try l.Close() with _ -> ()
        poller.Wake())

    let kernelReply (link: PathLink) (frame: byte[]) =
        link.Queue(ReadOnlySpan(if link.VideoEnabled then HttpVideo.responseHead else responseHead))
        link.Queue(ReadOnlySpan frame)
        link.Send() |> ignore

    let tunReply (path: TunPath) (frame: byte[]) =
        let bytes = Array.append responseHead frame
        path.SendReliable(ReadOnlySpan bytes)

    // UDP has no HTTP head: the bootstrap reply is one whole frame in one datagram.
    // Write it through the path so the send goes out the demux's shared socket.
    let udpReply (path: UdpServerPath) (frame: byte[]) =
        let p = path :> IPath
        let mutable span = Span<byte>.Empty
        p.FrameLength <- frame.Length
        if p.TryBeginFrame(&span) then
            ReadOnlySpan<byte>(frame).CopyTo span
            p.CommitFrame()

    let reply (path: IPath) (frame: byte[]) =
        match path with
        | :? PathLink as l -> kernelReply l frame
        | :? TunPath as t -> tunReply t frame
        | :? UdpServerPath as u -> udpReply u frame
        | _ -> ()

    let tryJoinAny (pendingOwner: Pending option) (link: IPath) (frame: byte[]) =
        let mutable outcome = JoinOutcome.NotMine
        let mutable i = 0
        while outcome = JoinOutcome.NotMine && i < sessions.Count do
            let entry = sessions.[i]
            match tryJoin entry.Key (ReadOnlySpan frame) with
            | ValueNone -> ()
            | ValueSome request ->
                match entry.Inbox, pendingOwner with
                | Some inbox, Some p ->
                    let offered = inbox.TryOffer(entry.Target, link, frame, request, p.Since + 15_000L,
                                                fun result -> p.Complete result; asyncGroup |> Option.iter (fun g -> g.Wake()))
                    if offered then outcome <- JoinOutcome.Queued
                    else link.Close(); outcome <- JoinOutcome.Closed
                | Some _, None -> link.Close(); outcome <- JoinOutcome.Closed
                | None, _ -> outcome <- decideJoin reply entry.Target link frame false
            i <- i + 1
        let mutable j = 0
        while outcome = JoinOutcome.NotMine && j < retiring.Count do
            let struct (entry, _) = retiring.[j]
            match tryJoin entry.Key (ReadOnlySpan frame) with
            | ValueSome _ when entry.Inbox.IsSome -> link.Close(); outcome <- JoinOutcome.Closed
            | ValueSome _ -> outcome <- decideJoin reply entry.Target link frame true
            | ValueNone -> ()
            j <- j + 1
        outcome

    /// Classify the bootstrap frame (spec 6.5.9). Return ownership to the caller.
    let classify (pendingOwner: Pending option) (link: IPath) (frame: byte[]) =
        match offer.TryAccept(ReadOnlySpan frame, unixMs (), mss) with
        | ValueSome a ->
            let bridge = FlowBridge(ValueSome(target :> EndPoint))
            let session = Session(Role.Server, a.Params, bridge, clock, config)
            let statsTag = " session_tag=" + sessionTag a.Params.Keys.SessionId
            bridge.Attach session
            let channel = if asyncMode && isNull tun && isNull demux then Some (new RxChannel()) else None
            let ioGroup = if channel.IsSome then Some (ensureIoPool ()) else None
            let requestedMin =
                defaultMinActivePaths
                    (if o.Has "min-active-paths" then Some (o.Int("min-active-paths", 16)) else None)
                    maxPaths
            let carrier = SessionCarrier(session, bridge, uplinkPace = pace, ?rxChannel = channel, ?asyncIo = ioGroup,
                                         gatePass2 = gatePass2, txSlots = txSlots,
                                         minActivePaths = max 1 requestedMin,
                                         policedPassthrough = policedPass)
            carrier.NoPathGraceNs <- noPathGraceNs
            link.PathId <- 0us
            reply link a.Reply
            carrier.AddPath link
            let paths = min maxPaths (min (int a.Hello.MaxPaths) (MemTier.maxBulkPaths (MemTier.ofCaps a.Params.Caps)))
            let admission =
                JoinAdmission(a.Params.Keys.PathKey, entropy, clock, a.Params.Keys.SessionId, a.Params.Symbol, a.Params.Caps,
                              paths, mss, config.MaxPaths, a.Params.Keys.Suite)
            // JOIN messages transfer ownership to the session coordinator.
            let inbox = channel |> Option.map (fun rx -> JoinInbox(paths, fun () -> rx.Wake()))
            let queueReply (path: IPath) (frame: byte[]) =
                match path with
                | :? PathLink as l ->
                    l.Queue(ReadOnlySpan(if l.VideoEnabled then HttpVideo.responseHead else responseHead))
                    l.Queue(ReadOnlySpan frame)
                | _ -> invalidOp "async JOIN requires a kernel path"
            // A session gets its own epoll set and thread when the mode is on and
            // the shared TUN stack is not in play; the TUN stays single-threaded.
            let coordinator =
                match ioGroup, channel with
                | Some group, Some rx ->
                    let co = AsyncSessionCoordinator.createWith carrier clock group rx
                    co.StatsEveryMs <- statsMs
                    co.OnStats <- (fun () ->
                        let line = "stats " + carrier.Describe() + co.Stats.DescribeWindow() + statsTag
                        log line
                        statsFile.WriteLine "server" statsTag line)
                    match inbox with
                    | Some jobs ->
                        co.BeforeService <- (fun _ -> jobs.DrainWithClock((fun () -> Environment.TickCount64), queueReply))
                        co.OnOwnerExit <- (fun () -> jobs.Seal())
                    | None -> ()
                    co.Start()
                    log ("session " + a.Params.Keys.SessionId.ToString() + " on an async coordinator thread")
                    Some co
                | _ -> None
            sessions.Add(Entry(carrier, paths, admission, coordinator, statsTag, a.Params.Keys.PathKey, inbox))
            if sndBufMode < 0 then
                match tun with
                | null -> ()
                | t ->
                    let n = SocketTuning.tunSndBufFor(windowClamp, paths)
                    t.SetSndBuf n
                    log ("tun_sndbuf=auto " + string n + " (window_clamp x paths=" + string paths + ")")
            let rmem = SocketTuning.rmemMax ()
            let flowBuf = SocketTuning.flowRecvBufFor rmem
            log ("session " + a.Params.Keys.SessionId.ToString() + " up, S=" + string a.Params.Symbol
                 + " max_paths=" + string maxPaths + " negotiated_paths=" + string paths
                 + " " + describeOffer a.Params.Keys.Suite a.Params.Caps
                 + " flow_rcvbuf_req=" + string flowBuf
                 + " flow_rcvbuf_eff=" + string (SocketTuning.flowRecvWinFor flowBuf)
                 + " rmem_max=" + string rmem
                 + " pace=" + (if pace then "on" else "off"))
            JoinOutcome.Accepted
        | ValueNone -> tryJoinAny pendingOwner link frame

    // Offer one datagram from an unbound UDP peer to classification. Only a
    // bootstrap-sized frame is offered: a bound peer's data never reaches here (the
    // demux routes it straight to the path), and refusing other sizes keeps junk
    // traffic from allocating a path per datagram. The arriving datagram IS the
    // bootstrap, so the handshake consumes it here instead of queueing it as data.
    let classifyUdp (remote: IPEndPoint) (data: byte[]) : (byte[] -> unit) voption =
        match demux with
        | null -> ValueNone
        | d ->
            if data.Length <> Layout.BootFrameLength then ValueNone
            else
                let path =
                    UdpServerPath(
                        (fun ep (m: ReadOnlyMemory<byte>) -> (d.SendTo(ep, m.Span); UdpSent)),
                        (fun ep -> d.RemovePath ep),
                        remote)
                let p = path :> IPath
                match classify None p data with
                | JoinOutcome.Accepted | JoinOutcome.Queued ->
                    if p.Alive then ValueSome path.EnqueueRx else ValueNone
                | _ -> ValueNone

    let servicePending (poller: Poller) (now: int64) =
        let mutable i = pending.Count - 1
        while i >= 0 do
            let p = pending.[i]
            let link = p.Link
            let mutable leave = false
            // Read only when the poller reports the socket readable. An entry
            // accepted this round is registered at the top of the next loop pass,
            // so that is the first pass in which it can be read. Reading
            // unconditionally broke the server accept path (sessions stayed 0).
            if p.OwnerQueued then
                match p.Completion with
                | 0 -> ()
                | 1 | 3 -> leave <- true
                | _ ->
                    p.OwnerQueued <- false
                    p.DrainingReply <- true
                    leave <- serviceReplyDrain (now - p.Since >= 15_000L) false (fun () -> link.TxIdle) link.Send link.Close
            elif p.DrainingReply then
                let expired = now - p.Since >= 15_000L
                leave <- serviceReplyDrain expired (poller.IsWritable link.Socket) (fun () -> link.TxIdle) link.Send link.Close
            elif poller.IsReadable link.Socket then
                let r = link.Receive()
                if r <> IoResult.WouldBlock then
                    if p.Silent then
                        let mutable f = Span<byte>.Empty
                        link.FrameLength <- max 1 link.Buffered
                        while link.TryTakeFrame(&f) do ()
                        link.FrameLength <- Layout.BootFrameLength
                    else
                        let mutable failed = false
                        let mutable boot = Span<byte>.Empty
                        if link.TryTakeHead(&failed) then
                            if link.TryTakeFrame(&boot) then
                                match classify (Some p) link (boot.ToArray()) with
                                | JoinOutcome.NotMine -> p.Silent <- true
                                | JoinOutcome.Queued -> p.OwnerQueued <- true
                                | JoinOutcome.Refused ->
                                    p.DrainingReply <- true
                                    leave <- serviceReplyDrain false false (fun () -> link.TxIdle) link.Send link.Close
                                | _ -> leave <- true
                        elif failed then p.Silent <- true
                    if not leave && not p.OwnerQueued && r = IoResult.Closed then
                        link.Close()
                        leave <- true
            if not leave && not p.OwnerQueued && now - p.Since > (if p.Silent then 60_000L else 15_000L) then
                link.Close()
                leave <- true
            if leave then pending.RemoveAt i
            i <- i - 1

    log ("readiness wait: " + string poller.Backend)
    let mutable lastStats = Environment.TickCount64
    let mutable acceptedThisRound = false
    let mutable lastNudgeFrames = 0L
    let mutable lastNudgeCheckMs = 0L
    let mutable faults = 0L
    let mutable failed = 0L
    let stamp () = Stopwatch.GetTimestamp()
    let toUs (d: int64) = d * 1_000_000L / Stopwatch.Frequency
    let mutable winRecvUs = 0L
    let mutable winRecvUsMax = 0L
    let mutable winSvcUs = 0L
    let mutable winSvcUsMax = 0L
    let mutable winCsvcUs = 0L
    let mutable winIterN = 0
    let mutable winIterUsMax = 0L
    let mutable winSvcGapMax = 0L
    let mutable lastSvcTs = 0L
    let recvYieldTicks = int64 recvYieldUs * Stopwatch.Frequency / 1_000_000L
    let ackWaiting () =
        sessions.Exists(fun e -> e.Carrier.Session.ControlWaiting)
    let recTimed (t: TunStack) (force: bool) =
        if force || poller.IsFdReadable t.Fd then
            let a = stamp ()
            if drainMode = "adaptive" then
                let deadline = a + recvYieldTicks
                t.Receive(recvBudget, yieldWhen=fun () -> stamp () >= deadline || t.AckDue || ackWaiting ()) |> ignore
            else
                t.Receive(recvBudget) |> ignore
            let us = toUs (stamp () - a)
            winRecvUs <- winRecvUs + us
            if us > winRecvUsMax then winRecvUsMax <- us
    let svcTimed (t: TunStack) =
        let nowTs = stamp ()
        if lastSvcTs <> 0L then
            let gap = toUs (nowTs - lastSvcTs)
            if gap > winSvcGapMax then winSvcGapMax <- gap
        lastSvcTs <- nowTs
        let a = nowTs
        t.Service()
        let us = toUs (stamp () - a)
        winSvcUs <- winSvcUs + us
        if us > winSvcUsMax then winSvcUsMax <- us
    let shuttingDown () = Volatile.Read &stop <> 0
    while not (shuttingDown ()) do
        for l in listenSocks do poller.WatchRead l
        match tun with
        | null -> ()
        | t -> poller.WatchFd t.Fd
        // UDP carrier: one datagram socket serves every path, so the server reactor
        // watches it directly (a path's Watch is a no-op on the server side).
        match demux with
        | null -> ()
        | d -> poller.WatchRead d.Socket
        // A coordinator that exits wakes the shared pool descriptor, so the main
        // loop can reap a dead session at once instead of waking on a timer.
        match asyncGroup with
        | Some g when g.WakeFd >= 0 -> poller.WatchFd g.WakeFd
        | _ -> ()
        for p in pending do
            if not p.OwnerQueued then
                if p.DrainingReply then poller.WatchWrite p.Link.Socket
                else poller.WatchRead p.Link.Socket
        for e in sessions do
            if e.Coordinator.IsNone then e.Carrier.Watch poller
        let tunBusy =
            match tun with
            | null -> false
            | t -> t.Busy
        // An async session's TxHalf queues belong to its coordinator thread.  Reading
        // WantsToSend (and HasPendingRx) here raced with that thread and corrupted
        // Queue<T>; the crash surfaced as SIGABRT from TxHalf.HasCandidate.  Each
        // coordinator already derives its own wait from WaitMs(), so the main loop
        // only inspects sessions it actually owns.
        let rxPending =
            sessions.Exists(fun e -> e.Coordinator.IsNone && e.Carrier.HasPendingRx)
        let busy =
            tunBusy
            || sessions.Exists(fun e -> e.Coordinator.IsNone && e.Carrier.PathCount > 0 && e.Carrier.Session.WantsToSend)
        // The nearest deadline the main loop owns: a pending handshake timeout and
        // the stats line. Everything else is a descriptor event.
        let timerMs =
            let mutable m = Int64.MaxValue
            let now = Environment.TickCount64
            for p in pending do
                if p.OwnerQueued then
                    // Completion normally wakes the reactor; a lost wake must not pin credit.
                    m <- min m 1000L
                else
                    let timeout = if p.Silent then 60_000L else 15_000L
                    m <- min m (max 0L (p.Since + timeout - now))
            if statsMs > 0L then
                let due = lastStats + statsMs - Environment.TickCount64
                m <- min m (max 1L due)
            if ccNudge.Enabled then m <- min m 1000L
            // A main-loop-owned session's own next protocol deadline is not a descriptor
            // event: WIN_ACK/NACK repeat (10 ms), RTO, heartbeat and FLOW_STATE all fire on
            // a timer alone. Without them here the loop slept until the stats line, so a
            // repair could lag by up to a second - the state that let a 5 %-loss run sit at
            // 7.7 Mbit/s while the carrier reported 218 Mbit/s and 500+ grant steps spare.
            // Only sessions this thread owns may be read here: the comment above records the
            // Queue<T> corruption caused by reading a coordinator's state from this thread.
            for e in sessions do
                if e.Coordinator.IsNone then
                    let t =
                        if e.Carrier.PathCount = 0 then int64 (e.Carrier.WaitUs())
                        else e.Carrier.Session.NextTimerUs()
                    if t >= 0L then m <- min m (max 1L ((t + 999L) / 1000L))
            m
        // A socket accepted in this round joins `pending` after this round's Wait, so
        // the poller has not registered it yet.  Waiting for an event on it would stall
        // the bootstrap head until the 10 s / 100 s timeout, which the peer sees as a
        // dead path.  With pending work, poll without blocking and service it at once.
        // Poller.Wait takes microseconds; every deadline above is milliseconds.
        // Passing the milliseconds straight through made a 1 s stats timer a 1 ms
        // poll (about 900 idle rounds per second on the main thread).
        let waitMs =
            if rxPending || acceptedThisRound then 0L
            elif busy then 1L
            elif sessions.Count > 0 || pending.Count > 0 then
                if timerMs = Int64.MaxValue then -1L else timerMs
            else
                if timerMs = Int64.MaxValue then 100_000L else min 100_000L timerMs
        acceptedThisRound <- false
        poller.Wait(if waitMs < 0L then -1 else int (min 100_000_000L (waitMs * 1000L)))
        // The pool's shared eventfd is level-triggered: a coordinator that exits
        // writes it once, and unless it is read here every later Wait returns at
        // once. Left unread it pinned the main thread at 100% CPU from the first
        // session close until the process restarted.
        match asyncGroup with
        | Some g when g.WakeFd >= 0 && poller.IsFdReadable g.WakeFd -> g.ClearWake()
        | _ -> ()
        // Input side of the UDP carrier: read every ready datagram and classify new
        // peers. This runs before the session Service loop below, so frames queued
        // now are delivered in the same iteration. Level-triggered: draining to
        // WouldBlock lets the next Wait block cleanly.
        match demux with
        | null -> ()
        | d -> if poller.IsReadable d.Socket then d.Drain(classifyUdp) |> ignore
        clock.Tick() |> ignore
        let iterA = stamp ()
        let now = Environment.TickCount64
        for l in listenSocks do
            if not (shuttingDown ()) && poller.IsReadable l then
                let mutable go = true
                while go do
                    match tryAccept l with
                    | null -> go <- false
                    | s when shuttingDown () || pending.Count >= maxPending || sessions.Count + retiring.Count >= maxSessions ->
                        // A public scan must not hold a descriptor until the 60 s silent timeout.
                        SocketTuning.closeGraceful s
                    | s ->
                        SocketTuning.pathWith(s, windowClamp, notsentLowat, userTimeoutMs)
                        s.Blocking <- false
                        let accepted = PathLink(s, probe)
                        accepted.AllowVideoDetect <- serverVideoDetect
                        pending.Add(Pending(accepted, now))
                        acceptedThisRound <- true
        match tun with
        | null -> ()
        | t ->
            // full: always drain (non-blocking). main: only when the poller says readable.
            recTimed t (drainMode = "full")
            // Bootstrap frames whole on TUN paths: classify (a bad head stays silent).
            for c in t.Fresh do
                if c.BootState = 1 then
                    match classify None c (c.BootFrame.ToArray()) with
                    | JoinOutcome.Refused -> (c :> IPath).Close()
                    | _ -> ()
            t.Fresh.Clear()
        servicePending poller now
        let mutable i = sessions.Count - 1
        let csvcA = stamp ()
        while i >= 0 do
            let entry = sessions.[i]
            let c = entry.Carrier
            match entry.Coordinator with
            | None ->
                // Last resort: an exception fails this session only (causes are fixed where found).
                try c.Service poller
                with ex ->
                    faults <- faults + 1L
                    c.Session.Fail(ex.GetType().Name + ": " + ex.Message)
            | Some _ -> ()
            if not c.Alive then
                if c.Session.Faulted then failed <- failed + 1L
                let why =
                    if c.Session.Faulted then " failed: " + c.Session.Fault
                    elif c.Session.PeerCloseReason >= 0 then " closed by peer (reason " + string c.Session.PeerCloseReason + ")"
                    else " closed"
                log ("session " + c.Session.Keys.SessionId.ToString() + why)
                match entry.Coordinator with
                | Some co ->
                    // Non-blocking: this thread is the poller for every other session, and the
                    // session's own tail does the release (carrier close, poller and channel
                    // dispose, `Stopped`) on every exit. Joining here would stall all other
                    // sessions while this one closes up to `--max-paths` sockets.
                    co.RequestClose()
                    retiring.Add(struct (entry, now))
                | None -> c.Close()
                sessions.RemoveAt i
            i <- i - 1
        // Retire sweep: a reaped session leaves as soon as its own loop publishes `Stopped` (the
        // release finished, so its keys must not be honoured any more), or when the addressability
        // window the blocking reap used to give it has closed. This bounds the list without
        // waiting for any tail, and without inventing a session limit.
        let mutable r = retiring.Count - 1
        while r >= 0 do
            let struct (e, reapedAt) = retiring.[r]
            let finished =
                match e.Coordinator with
                | Some co -> co.Stopped.IsSet
                | None -> true
            if retireExpired finished now reapedAt then retiring.RemoveAt r
            r <- r - 1
        winCsvcUs <- winCsvcUs + toUs (stamp () - csvcA)
        if ccNudge.Enabled && sessions.Count > 0 && now - lastNudgeCheckMs >= 1000L then
            lastNudgeCheckMs <- now
            let mutable totalFrames = 0L
            for e in sessions do
                totalFrames <- totalFrames + e.Carrier.FramesIn + e.Carrier.FramesOut
            let active = totalFrames - lastNudgeFrames >= 32L
            lastNudgeFrames <- totalFrames
            if ccNudgePick = "degraded" then
                if active then
                    let snaps = ResizeArray<struct (System.Net.Sockets.Socket * PathHealth)>()
                    for e in sessions do
                        let s = e.Carrier.SnapshotSocketHealth()
                        for k in 0 .. s.Length - 1 do snaps.Add s.[k]
                    for sk in ccNudge.DueDegraded(now * 1_000_000L, snaps.ToArray(), true) do
                        SocketTuning.reinitProductCongestion(sk, ccNudgeVia) |> ignore
            else
                let socks = ResizeArray<System.Net.Sockets.Socket>()
                for e in sessions do
                    let s = e.Carrier.PathSockets
                    for k in 0 .. s.Length - 1 do socks.Add s.[k]
                let score (sk: System.Net.Sockets.Socket) =
                    match KernelTcpInfo.tryRead sk with
                    | ValueSome i when i.DeliveryRate >= 0L -> i.DeliveryRate
                    | _ -> Int64.MaxValue
                for sk in ccNudge.Due(now * 1_000_000L, socks.ToArray(), score) do
                    SocketTuning.reinitProductCongestion(sk, ccNudgeVia) |> ignore
        match tun with
        | null -> ()
        | t ->
            svcTimed t
            // full/adaptive: drain again after Service so a decode stall does not overflow tbt0.
            if drainMode = "full" || drainMode = "adaptive" then
                recTimed t true
                for c in t.Fresh do
                    if c.BootState = 1 then
                        match classify None c (c.BootFrame.ToArray()) with
                        | JoinOutcome.Refused -> (c :> IPath).Close()
                        | _ -> ()
                t.Fresh.Clear()
        let iterUs = toUs (stamp () - iterA)
        winIterN <- winIterN + 1
        if iterUs > winIterUsMax then winIterUsMax <- iterUs
        if statsMs > 0L && now - lastStats >= statsMs then
            lastStats <- now
            let mutable fin = 0L
            let mutable fout = 0L
            for e in sessions do
                fin <- fin + e.Carrier.FramesIn
                fout <- fout + e.Carrier.FramesOut
            let struct (recvCalls, recvPkts, recvMax) =
                match tun with
                | null -> struct (0, 0, 0)
                | t -> t.TakeRecvWindow()
            // alloc_kib is CUMULATIVE bytes allocated since process start (never decreases); heap_kib is
            // the LIVE managed heap. Reading the first as a leak indicator is a standing trap, so both
            // are printed with unambiguous names.
            let aggregate = "stats sessions=" + string sessions.Count + " sessions_failed=" + string failed
                            + " session_exceptions=" + string faults + " frames_in=" + string fin + " frames_out=" + string fout
                            + " rss_kib=" + string (rssKiB ())
                            + " alloc_kib=" + string (GC.GetTotalAllocatedBytes false / 1024L)
                            + " heap_kib=" + string (GC.GetTotalMemory false / 1024L)
                            + " gc0=" + string (GC.CollectionCount 0)
                            + " recv_calls=" + string recvCalls + " recv_pkts=" + string recvPkts + " recv_max=" + string recvMax
                            + " recv_us=" + string winRecvUs + " recv_us_max=" + string winRecvUsMax
                            + " svc_us=" + string winSvcUs + " svc_us_max=" + string winSvcUsMax
                            + " csvc_us=" + string winCsvcUs + " iter_n=" + string winIterN + " iter_us_max=" + string winIterUsMax
                            + " svc_gap_us_max=" + string winSvcGapMax
                            + " tun_drain=" + drainMode + " cc_nudged=" + string ccNudge.Nudged
            log aggregate
            statsFile.WriteLine "server" "server-aggregate" aggregate
            winRecvUs <- 0L; winRecvUsMax <- 0L; winSvcUs <- 0L; winSvcUsMax <- 0L
            winCsvcUs <- 0L; winIterN <- 0; winIterUsMax <- 0L; winSvcGapMax <- 0L
            // An async session's carrier belongs to its coordinator thread; walking
            // it here would race with that thread's path joins and drops.
            for e in sessions do
                if e.Coordinator.IsNone then
                    let line = "stats " + e.Carrier.Describe() + e.StatsTag
                    log line
                    statsFile.WriteLine "server" e.StatsTag line
            match tun with
            | null -> ()
            | t ->
                let line = "stats " + t.Describe()
                log line
                statsFile.WriteLine "server" "server-tun" line
            Tbt.Contracts.Trace.flush ()
    log "draining"
    match listener with
    | null -> ()
    | l -> try l.Close() with _ -> ()
    for p in pending do
        if not p.OwnerQueued then p.Link.Close()
    for e in sessions do
        match e.Coordinator with
        | Some co -> co.RequestClose()
        | None -> e.Carrier.Close()
    let deadline = Environment.TickCount64 + int64 drainMs
    let mutable left = sessions |> Seq.exists (fun e -> e.Coordinator.IsSome && not e.Coordinator.Value.Stopped.IsSet)
    while left && Environment.TickCount64 < deadline do
        Thread.Sleep 20
        left <- sessions |> Seq.exists (fun e -> e.Coordinator.IsSome && not e.Coordinator.Value.Stopped.IsSet)
    for e in sessions do
        match e.Coordinator with
        | Some co -> if not co.Stopped.IsSet then e.Carrier.Close()
        | None -> ()
    // Refused completions return ownership to the reactor; accepted or closed do not.
    for p in pending do
        if p.OwnerQueued then p.Abandon()
    pending.Clear()
    match asyncGroup with
    | Some g -> g.Stop()
    | None -> ()
    match tun with
    | null -> ()
    | t -> t.Close()
    log "stopped"
    0

let run (o: Options) =
    if o.Has "help" then
        Console.Error.WriteLine usageText
        0
    else runCore o
