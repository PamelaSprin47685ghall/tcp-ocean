/// Drives one session over its TCP paths and its local flows (spec 6.6 receive, 6.8
/// write gating): whole frames in, one frame per path per round out.
namespace Tbt.Carrier

open System
open System.Collections.Generic
open System.Collections.Concurrent
open Tbt.Contracts
open Tbt.Session

/// One session-level member of the client uplink RateGroup. Delivery for rate
/// samples is arrival evidence (WIN_ACK t_hi / UniqueArrived), not only
/// cumulative peer_ack: a later-seen step means the bottleneck already carried
/// those cells even if a hole still sits at the frontier. Inflight stays
/// custody-based so a hole cannot shrink the 1.25 BDP cap. Not kernel TCP ACK:
/// the kernel can ACK while the server decoder lags.
type private SessionRateMember(session: Session, frameOf: unit -> int, uniqueOut: unit -> int64, wireOut: unit -> int64,
                               bdpOf: unit -> int64) =
    let mutable lastAck = 0UL
    let mutable lastSeen = 0UL
    let mutable lastNs = 0L
    interface IRateMember with
        // Unique payload still awaiting custody, not every BOOSTER copy: counting copies
        // against cwnd left the group unable to send after a repair burst.
        member _.Inflight =
            let fl = int64 (frameOf())
            int (max 0L (uniqueOut() - session.Tx.UniqueAcked * fl))
        member _.Delivered = session.Tx.UniqueArrived * int64 (frameOf())
        member _.CopyEstimate = max 0L (wireOut() - uniqueOut())
        // RateGroup.Service will not take a bw sample while minRTT is unknown.
        // Karn can skip every seal-to-custody sample when BOOSTERs start before
        // the first ack (8-path rtt400 sat at the 64-frame startup cap for 40 s
        // with pace_bw=0). Fall back to SRTT so the group can still estimate.
        member _.MinRttNs =
            // One predicate for "a baseline RTT sample exists". The sentinel is
            // represented exactly once inside TxHalf; asking HasMinRttNs here keeps a
            // second, drift-prone copy of `<> Int64.MaxValue` out of the carrier. The
            // production `minrtt_ms=-` incident was this same sentinel written three ways.
            if session.Tx.HasMinRttNs then session.Tx.MinRttNs else max 1L (int64 session.Tx.SrttNs)
        member _.LastDeliveredNs =
            if session.Tx.PeerAck > lastAck || session.Tx.PeerSeenHi > lastSeen then
                lastAck <- session.Tx.PeerAck
                lastSeen <- session.Tx.PeerSeenHi
                lastNs <- session.Clock.NowNs()
            lastNs
        /// Summed per-path capacity BDP (bytes) from the carrier's ranking rebuild;
        /// 0 while --rate-group-bdp-exp is off.
        member _.BdpBytes = bdpOf()

/// A path change posted to the thread that owns SessionCarrier.paths.
/// The accept loop joins and replaces paths from its own thread while an async
/// session enumerates `paths` in Watch/Service; mutating the list from both
/// threads made the enumerator throw InvalidOperation_EnumFailedVersion.
type private PathOp =
    | PathAdd of IPath
    | PathReplace of IPath
    | PathRemove of uint16

type private PathLiveness =
    { Ids: uint16[]
      EmptySinceNs: int64 option }

/// Async pre-open: authenticate and decrypt cells on the IO threads before the session
/// owner sees them. It is the default path, and every production unit sets no variable.
///
/// `TBTUN_PREOPEN=0|false|off|disabled` turns it off, matching the `TBTUN_ASYNC_MODE`
/// convention. An empty value counts as unset: the e2e harness forwards variables
/// unconditionally, and an empty value must not silently drop pre-open.
module private PreOpen =
    /// True only for an explicitly set, explicitly disabling value.
    let private disabled (value: string) =
        match value.Trim().ToLowerInvariant() with
        | "0" | "false" | "off" | "disabled" -> true
        | _ -> false

    let isDisabled () =
        match Environment.GetEnvironmentVariable "TBTUN_PREOPEN" with
        | null -> false
        | value -> value.Trim() <> "" && disabled value

/// Health and class verdicts for ONE path set, published as one immutable value.
///
/// Both arrays are built from the same `live` array in one pass, so `Health.[i]` and
/// `Classes.[i]` always describe the same path. Two separate volatile writes could tear the
/// pair (a reader sees the new health array beside the old class array), and repairing that
/// torn read forced an O(n*m) id join on every periodic refresh. `excludePath` sees the same
/// guarantee the ranking does.
type private HealthClassSnapshot =
    { Health: struct (uint16 * PathHealth)[]
      Classes: struct (uint16 * PathVerdict)[] }

[<Sealed>]
type SessionCarrier(session: Session, bridge: FlowBridge, ?uplinkPace: bool, ?tupleMbit: float,
                    ?rxChannel: RxChannel, ?asyncIo: AsyncPollerGroup, ?gatePass2: int, ?txSlots: int,
                    ?minActivePaths: int, ?rateGroupBdpExp: bool, ?policedPassthrough: bool) =
    let pace = defaultArg uplinkPace false
    let tupleMbit = defaultArg tupleMbit 0.0
    /// P2 experiment (--rate-group-bdp-exp). Off by default: `Cwnd` then uses the
    /// pre-experiment formula and `pathBdpSum` stays 0.
    let bdpExp = defaultArg rateGroupBdpExp false
    /// Experimental (--policed-passthrough). Off by default: the session aggregate window
    /// gates traffic exactly as before. When a per-path policer is inferred, turning this
    /// on lets `groupAllows` bypass the aggregate window for that session (per-path gates
    /// still apply). Kept behind a switch because the aggregate window is the only limiter
    /// on burst queueing across five-tuples; its p99 effect is not yet measured.
    let policedPass = defaultArg policedPassthrough false
    let gatePass2 = defaultArg gatePass2 SocketTuning.GatePass2Limit
    let txSlots = SocketTuning.txSlotsFor (defaultArg txSlots 16)
    let channel = rxChannel
    let io = asyncIo
    let paths = PathSet()
    /// Copy of the path ids in `paths`, republished by the owning thread after every
    /// change. The accept loop (server JOIN admission, client PathPool) runs on another
    /// thread in async mode and used to read `paths` directly: an index-based removal on
    /// the coordinator saw a null slot and killed the server
    /// (NullReferenceException in HasPath when a client reconnected).
    let mutable pathLiveness =
        { Ids = Array.Empty<uint16>()
          EmptySinceNs = Some (session.Clock.NowNs()) }
    /// Kernel sockets of `paths`, published with path ids (congestion-control nudges).
    let mutable pathSockets: System.Net.Sockets.Socket[] = Array.Empty<System.Net.Sockets.Socket>()
    /// Health + class verdicts for the ranked paths, published by the owning thread as ONE
    /// immutable value for PathRefresher / CcNudge / PlateauIds. A single field, not two, so a
    /// reader can never pair a fresh health array with a stale class array.
    let mutable healthClassSnap: HealthClassSnapshot =
        { Health = Array.Empty(); Classes = Array.Empty() }
    /// Sum of per-path capacity BDPs (bytes) from the last ranking rebuild: the P2
    /// experiment's alternative in-flight bound. 0 means no estimate, or the switch is off.
    let mutable pathBdpSum = 0L
    /// Widen observer: infers whether adding paths raised delivered goodput, so the
    /// expansion gate stops widening on a shared bottleneck and releases on a policer.
    /// Owner-thread only; reads the group's delivered-measured goodput (never inflight).
    /// With the group unpaced there are no samples, so it stays Inconclusive and the
    /// gate keeps its previous "never Physical" behaviour.
    let widenObserver = WidenObserver(fun () -> session.Clock.NowNs())
    let mutable socketHealthSnap: struct (System.Net.Sockets.Socket * PathHealth)[] = Array.Empty()
    /// Indices into `paths` ordered from healthiest to worst. Rebuilt on path change
    /// and on each periodic health refresh (never per frame).
    let mutable rankedOrder: int[] = Array.Empty<int>()
    let mutable pathTiers: int[] = Array.Empty<int>()
    let mutable hasHealthyPath = true
    let mutable lastHealthRefreshNs = 0L
    let mutable lastBacklogSampleNs = 0L
    let mutable framesIn = 0L
    let mutable framesOut = 0L
    // A TCP relay can acknowledge bytes without delivering any to the peer. Both
    // receive modes increment Cells only after authentication and replay checks;
    // framesIn, in contrast, includes rejected frames. Probe only the most recent
    // sender, never an unused member of the pool. State stays on the owner thread.
    let client = session.Role = Role.Client
    let rxCounters = session.Rx.Counters
    let mutable lastSender: IPath voption = ValueNone
    let mutable lastFeedbackCells = 0L
    let mutable feedbackWaitNs = -1L
    let awaitingCustody () = session.Tx.Head > session.Tx.PeerAck
    let mutable lastActivityFrames = 0L
    let mutable lastActivityNs = 0L
    let mutable healthCursor = 0
    /// Per-path class memory. Owner thread only; published as a snapshot for refresh.
    let classTracks = Dictionary<IPath, PathClassTracker>(HashIdentity.Reference)
    let classSeen = Dictionary<IPath, int64>(HashIdentity.Reference)
    let mutable sessionKind = PathKind.Unknown
    // Floor of paths kept in the working set so a new tuple can be measured.
    // It is an exploration width, not a promise that each of them gets 1/N of the frames.
    let defaultMinActivePaths = 16
    let minActivePaths = max 1 (defaultArg minActivePaths defaultMinActivePaths)
    let mutable activeTarget = minActivePaths
    let mutable lastShrinkCheckNs = 0L
    let mutable overflowInWindow = false
    let mutable txActivityAtWindowStart = 0L
    let mutable txActivityWindowOpen = false
    let mutable backlogSeenInWindow = false
    let mutable framesOutAtWindowStart = 0L
    /// Reusable builders for periodic Describe() snapshots (avoids ~120 string allocs/s).
    let pathTxBuf = System.Text.StringBuilder(1024)
    let pathTcpBuf = System.Text.StringBuilder(2048)
    let creditDiagBuf = System.Text.StringBuilder(128)
    /// Peer-report freshness for the same flow slots: `<slot>:<gen>:<delivered>:<ageMs>` plus
    /// the stale/foreign/regression counters. Separate from `flow_credit` so the existing field
    /// keeps its exact meaning and no parser has to re-learn it.
    let peerDiagBuf = System.Text.StringBuilder(128)
    /// Queued-but-undeliverable sources per flow slot: `<slot>:<gen>:<count>:<headOffset>`.
    /// Both `Bind` and `Deliver` are traced only after the per-flow gate opens, so without this
    /// field a run cannot tell "still in the decoder" from "decoded, waiting for a lower offset".
    /// `headOffset` is -1 for an empty queue. A positive count alone is NOT a hole: the queue also
    /// fills behind a slow reader, so read it with `reserve` and the `flow_credit` frontier.
    let pendDiagBuf = System.Text.StringBuilder(128)
    let describeBuf = System.Text.StringBuilder(4096)

    /// The one health source. Every path that owns a kernel socket declares `IPathHealth`;
    /// the rest (TUN, unit-test stubs) are neutral by definition, so this is one case and a
    /// fallback rather than a type ladder that has to grow with each new path kind.
    let healthOf (link: IPath) : PathHealth =
        match link with
        | :? IPathHealth as h -> h.Health
        | _ -> PathHealth.unknown

    let refreshPathHealth (link: IPath) (nowNs: int64) (minIntervalNs: int64) =
        match link with
        | :? IPathHealth as h -> h.RefreshHealth(nowNs, minIntervalNs)
        | _ -> ()

    /// Tier 0 = healthy Open with headroom (or neutral non-kernel path),
    /// Tier 1 = CWR / SACK Recovery / reordering / queueing: normal on a lossy link,
    /// Tier 2 = TCP_CA_Loss (a real RTO stall) only.
    ///
    /// `TCP_CA_Recovery` (3) and `TCP_CA_CWR` (2) are what Linux does continuously at 24 %
    /// packet loss while still carrying line rate. Treating them as sick put nearly every
    /// socket of the live 24 %-loss link into Tier 2, so the write loop skipped them all,
    /// output froze for seconds and `hskip` reached 28 million. Only a socket stuck in
    /// `TCP_CA_Loss` (4) is genuinely not moving right now.
    let healthTier (h: PathHealth) =
        if not h.Valid then 0
        // A path retransmitting more than it delivers is not "lossy but working": it spends
        // capacity without carrying payload (live: 1.09 retransmissions per byte sent, 14.3 %
        // of the queued bytes, cwnd 29, 205 kbit/s). Tier 2 lets the write loop skip it until
        // the kernel's retransmission count falls back below the line.
        elif h.CaState >= 4uy || h.RetransRate > 0.5 then 2
        elif h.CaState >= 2uy || h.Lost > 0u then 1
        elif h.CaState = 0uy && h.Retrans = 0u && h.RetransRate < 0.15
             && (h.CwndBytes = 0u || h.UnackedBytes < (h.CwndBytes * 9u) / 10u)
             && PathHealth.rttNearFloor h then 0
        else 1

    let healthRank (h: PathHealth) =
        if not h.Valid then 0L
        else
            let lossPenalty = int64 (h.RetransRate * 10000.0) * 1_000_000L
            let rttTerm = int64 h.RttUs
            // Stale rate evidence earns no ranking bonus: a path that was once fast
            // but stopped ACKing must not keep winning rank on its history.
            let rateBonus = if h.RateValid then min 500_000L (h.DeliveryRate / 1000L) else 0L
            lossPenalty + rttTerm - rateBonus

    /// The snapshot the current `rankedOrder` was built from.
    ///
    /// `rankedOrder` stores positions, so a batch must index the very array those positions were
    /// computed over. Reading `paths.[idx]` instead would index a *newer* array with an older
    /// position: after a concurrent removal that is an out-of-range read or a different path than
    /// the ranking described.
    let mutable rankSnap: IPath[] = Array.Empty<IPath>()

    /// Counts structural changes to the path set: add, remove, and close.
    ///
    /// This is a statistics generation, not the ranking identity test. It gates the
    /// `kernel_generation` stats field and the `ackRate` change detection, so a periodic report
    /// can tell whether the path set moved since the last one. Incremented with `Interlocked`
    /// because `AddPath`/`RemovePath`/`Close` run on different threads — a plain
    /// read-modify-write can lose one increment.
    let mutable pathVersion = 0L

    /// The `PathSet.version` this ranking was computed from.
    ///
    /// Length alone cannot tell whether the snapshot is still valid: a replacement keeps the
    /// count identical (one path leaves, one joins), so `rankSnap` would keep pointing at the
    /// removed — and closed — path while `rankedOrder` still holds its position. The batch would
    /// then hand frames to a dead socket and rank by its stale health. `SnapshotWithVersion`
    /// captures the array and this version in one gate, so comparing it against a fresh
    /// `paths.Version` is the actual identity test.
    let mutable rankVersion = -1L

    /// Record a health sample once per kernel snapshot, then publish verdicts.
    /// Rebuilding the rank table must not invent extra plateau samples.
    let publishClass (live: IPath[]) (pSnap: struct (uint16 * PathHealth)[]) =
        let n = pSnap.Length
        let kinds = Array.zeroCreate n
        let verdicts = Array.zeroCreate n
        let livePaths = HashSet<IPath>(HashIdentity.Reference)
        for i in 0 .. n - 1 do
            let struct (id, h) = pSnap.[i]
            let path = live.[i]
            livePaths.Add path |> ignore
            let track =
                match classTracks.TryGetValue path with
                | true, t -> t
                | _ ->
                    let t = PathClassTracker(8)
                    classTracks.[path] <- t
                    t
            let seen =
                match classSeen.TryGetValue path with
                | true, t -> t
                | _ -> 0L
            if h.Valid && h.RateValid && h.SampledNs > seen then
                track.Observe h.DeliveryRate
                classSeen.[path] <- h.SampledNs
            let v = track.Verdict h
            verdicts.[i] <- struct (id, v)
            kinds.[i] <- v.Kind
        let stale = ResizeArray<IPath>()
        for path in classTracks.Keys do
            if not (livePaths.Contains path) then stale.Add path
        for path in stale do
            classTracks.Remove path |> ignore
            classSeen.Remove path |> ignore
        let mutable inflated = 0
        let mutable validN = 0
        for i in 0 .. n - 1 do
            let struct (_, h) = pSnap.[i]
            if h.Valid then
                validN <- validN + 1
                if PathHealth.rttInflated h && h.RetransRate >= 0.02 then
                    inflated <- inflated + 1
        let hint, _ = PathClass.sessionHint kinds inflated validN widenObserver.Hint
        sessionKind <- hint
        // Return the verdicts for this exact snapshot: the caller publishes them together with
        // the health array, so the two can never describe different path sets.
        verdicts

    let rebuildRanking () =
        // Snapshot and version from ONE critical section. Reading the version *after* taking the
        // snapshot (the previous form) leaves a window: a replacement landing in between makes
        // the snapshot pre-change and the version post-change, so the batch's `rankVersion =
        // Version` test passes while `rankSnap` still points at the removed, already-closed path
        // — frames go to a dead socket and health ranking describes a set that no longer exists.
        // Every mutation bumps the version inside the same `gate` that publishes the array, so
        // equality of the pair now means "nothing changed after this snapshot".
        let live, ver = paths.SnapshotWithVersion()
        rankSnap <- live
        rankVersion <- ver
        let n = live.Length
        if rankedOrder.Length <> n then rankedOrder <- Array.init n id
        else
            for i in 0 .. n - 1 do rankedOrder.[i] <- i
        if pathTiers.Length <> n then pathTiers <- Array.zeroCreate<int> n
        let mutable healthy = false
        let keys = Array.zeroCreate<struct (int * int64 * int)> n
        let pSnap = Array.zeroCreate<struct (uint16 * PathHealth)> n
        let mutable probe = ValueNone
        if client then
            let cells = rxCounters.Cells
            if n = 0 || not (awaitingCustody ()) then
                feedbackWaitNs <- -1L
                lastSender <- ValueNone
            elif cells <> lastFeedbackCells || feedbackWaitNs < 0L then
                feedbackWaitNs <- session.Clock.NowNs()
            else
                // Wait through several one-second keepalives and adapt to the
                // session RTT, but do not let an inflated estimate veto recovery.
                let limit = Math.Clamp(int64 session.Tx.SrttNs * 8L, 8_000_000_000L, 20_000_000_000L)
                if session.Clock.NowNs() - feedbackWaitNs >= limit then probe <- lastSender
            lastFeedbackCells <- cells
        let sSnap = ResizeArray<struct (System.Net.Sockets.Socket * PathHealth)>(n)
        // P2 experiment (--rate-group-bdp-exp). With the switch off, pathBdpSum is written as
        // 0, so `Cwnd` keeps its pre-experiment formula. The freshness window and the per-path
        // sum live in SessionCarrierInternals so they are unit-testable without a live carrier;
        // the sum reads the published snapshot, so it allocates nothing, and with bdpExp off it
        // is not even called.
        for i in 0 .. n - 1 do
            let p = live.[i]
            let h = healthOf p
            let t = healthTier h
            pathTiers.[i] <- t
            if t < 2 then healthy <- true
            keys.[i] <- struct (t, healthRank h, i)
            let published =
                match probe with
                | ValueSome sender when obj.ReferenceEquals(sender, p) -> { h with FeedbackStalled = true }
                | _ -> h
            pSnap.[i] <- struct (p.PathId, published)
            match p with
            | :? PathLink as l -> sSnap.Add(struct (l.Socket, h))
            | :? AsyncPathLink as l -> sSnap.Add(struct (l.Socket, h))
            | _ -> ()
        pathBdpSum <-
            if bdpExp then
                SessionCarrierInternals.freshBdpSumFromSnap
                    (session.Clock.NowNs()) (SessionCarrierInternals.freshnessWindowNs n) pSnap
            else 0L
        if n > 1 then
            System.Array.Sort(keys, System.Comparison(fun (struct (ta, ra, ia)) (struct (tb, rb, ib)) ->
                let c1 = compare ta tb
                if c1 <> 0 then c1
                else
                    let c2 = compare ra rb
                    if c2 <> 0 then c2 else compare ia ib))
        for i in 0 .. n - 1 do
            let struct (_, _, idx) = keys.[i]
            rankedOrder.[i] <- idx
        hasHealthyPath <- healthy || n = 0
        // One publish for the pair: `publishClass` records the rate samples and hands back the
        // verdicts for this very snapshot, so health and class go out atomically.
        let verdicts = publishClass live pSnap
        match lastSender with
        | ValueSome sender when not (classTracks.ContainsKey sender) ->
            // Give a replacement its own feedback window before any further probe.
            lastSender <- ValueNone
            feedbackWaitNs <- -1L
        | _ -> ()
        System.Threading.Volatile.Write(&healthClassSnap, { Health = pSnap; Classes = verdicts })
        System.Threading.Volatile.Write(&socketHealthSnap, sSnap.ToArray())

    let refreshHealthAndRank (nowNs: int64) =
        let mutable written = 0L
        // No snapshot, no ranking, no class tables when the set is empty. BridgeTests
        // measures this round at zero bytes once warm; an empty `ToArray` is the shared
        // array, but the ranking below is not.
        if paths.Count = 0 then ()
        else
        let live = paths.ToArray()
        let n = live.Length
        let totalFrames = framesIn + framesOut
        if totalFrames <> lastActivityFrames || lastActivityNs = 0L then
            lastActivityFrames <- totalFrames
            lastActivityNs <- nowNs
        let idleLong =
            lastHealthRefreshNs > 0L && nowNs - lastActivityNs >= 2_000_000_000L
            && not (client && awaitingCustody ())
        if n > 0 && not idleLong && (lastHealthRefreshNs = 0L || nowNs - lastHealthRefreshNs >= 50_000_000L) then
            lastHealthRefreshNs <- nowNs
            // Refresh the whole active working set within one 50 ms tick. Amortising over
            // 16 per tick left a 256-path bundle stale for 800 ms (and 64 paths for 200 ms),
            // so the rank table and write gate could make decisions on old TCP_INFO samples
            // while live queues were already deep. TCP_INFO is cheap relative to one frame.
            let batch = if n <= 128 then n else max 64 (n / 3)
            let start = healthCursor % n
            for j in 0 .. batch - 1 do
                refreshPathHealth live.[(start + j) % n] nowNs 50_000_000L
            healthCursor <- (start + batch) % n
            rebuildRanking ()
        // Independent 50 ms cadence: a blocked sender can be idle for more than 2 s while
        // its kernel or local backlog remains, so this must not share the idleLong gate.
        if n > minActivePaths && (lastBacklogSampleNs = 0L || nowNs - lastBacklogSampleNs >= 50_000_000L) then
            lastBacklogSampleNs <- nowNs
            // Sample kernel backlog only on this cadence, never every Service call.
            // The flag remembers a backlog that appears and drains before the window ends.
            if n > minActivePaths then
                let mutable backlog = 0L
                let mutable sampled = 0L
                for p in live do
                    let unsent = int64 p.UnsentBytes
                    if unsent > 0L then backlog <- backlog + unsent
                    match p with
                    | :? AsyncPathLink as ap -> sampled <- sampled + ap.BytesWritten
                    | :? PathLink as pl -> sampled <- sampled + pl.BytesWritten
                    | _ -> ()
                if backlog > 0L || session.Tx.Queued > 0 || framesOut <> framesOutAtWindowStart
                   || sampled <> txActivityAtWindowStart then
                    backlogSeenInWindow <- true
                written <- sampled
        // Decision remains independent of the health gate, using only counters and flags.
        if n > minActivePaths then
            if lastShrinkCheckNs = 0L || not txActivityWindowOpen then
                lastShrinkCheckNs <- nowNs
                txActivityAtWindowStart <- written
                framesOutAtWindowStart <- framesOut
                txActivityWindowOpen <- true
            elif nowNs - lastShrinkCheckNs >= 2_000_000_000L then
                if not overflowInWindow && activeTarget > minActivePaths && not backlogSeenInWindow then
                    activeTarget <- max minActivePaths (activeTarget * 3 / 4)
                overflowInWindow <- false
                backlogSeenInWindow <- false
                txActivityAtWindowStart <- written
                framesOutAtWindowStart <- framesOut
                lastShrinkCheckNs <- nowNs

    let publishIds () =
        // One snapshot for the whole function: `paths.[i]` re-reads the published array, so a
        // concurrent removal between the count and the reads could index past the end. Taking
        // the array once also keeps the ids and the sockets describing the same set.
        let live = paths.ToArray()
        let a = Array.zeroCreate<uint16> live.Length
        for i in 0 .. a.Length - 1 do a.[i] <- live.[i].PathId
        let socks = List<System.Net.Sockets.Socket>(live.Length)
        for p in live do
            match p with
            | :? PathLink as l -> socks.Add l.Socket
            | :? AsyncPathLink as l -> socks.Add l.Socket
            | _ -> ()
        System.Threading.Volatile.Write(&pathSockets, socks.ToArray())
        let previous = System.Threading.Volatile.Read(&pathLiveness)
        let emptySince =
            if a.Length > 0 then
                match previous.EmptySinceNs with
                | Some since -> session.ResumeTransport(session.Clock.NowNs() - since)
                | None -> ()
                None
            else
                match previous.EmptySinceNs with
                | Some since -> Some since
                | None -> Some (session.Clock.NowNs())
        rebuildRanking ()
        // Publish the IDs and the start of the empty period as one immutable value.
        System.Threading.Volatile.Write(&pathLiveness, { Ids = a; EmptySinceNs = emptySince })
    /// Posted from a watching thread; applied by the thread that owns `paths`.
    let pathOps = ConcurrentQueue<PathOp>()
    let pathOpsInline = io.IsNone
    /// Posted path ops not yet applied. The client logs "paths ready" only when
    /// this reaches zero: Paths.Count read before the queue drains is stale.
    let mutable pathOpsPending = 0
    /// 1 once `Close` has begun. Nothing applies ops after that, so a `PathAdd` that loses the
    /// race with `Close` must be closed by whoever posted it — otherwise its socket and buffers
    /// leak and `HasPath` keeps reporting the path as joined.
    let mutable closed = 0
    /// Thread id of the loop that owns `paths`, recorded on its first round.
    ///
    /// `Close` must not return a path's pooled buffers while that loop sits between
    /// `TryBeginFrame` and `CommitFrame`: the frame being written lives inside the path's slab,
    /// and handing that slab back to `ArrayPool` lets another path rent the same bytes — a torn
    /// frame, attributed to the wrong path. The race is reachable from outside because
    /// `AsyncSession.Stop` tolerates a join timeout (`t.Join 5000 |> ignore`) and then calls
    /// `Close` on the Stop thread. So the owner id decides the behaviour: from the owner, close
    /// now; from anywhere else, only ask.
    let mutable ownerThread = 0
    /// 1 once a foreign thread has asked for the close and the owner has not performed it yet.
    let mutable closePending = 0
    /// 1 once the close body has been entered. `CloseNow` may be reached from the owner loop and
    /// from a caller that has seen the owner exit; the body runs once.
    let mutable closeDone = 0
    /// 1 once the owning loop has returned. After that nothing reads a frame out of a path, so a
    /// close from any thread is safe again.
    let mutable ownerExited = 0
    let mutable next = 0
    let mutable rxNext = 0
    let mutable rxMore = false
    /// Frames the last writeRound put out, against its 256-frame budget. A full
    /// budget means data still waits; a short one means every path refused.
    let mutable lastRoundSent = 0
    let progressRetryDue () = lastRoundSent = 0 && session.WantsToSend
    /// Bytes of DATA/PARITY/BOOSTER put on the wire (not WIN_ACK/CTRL/heartbeat).
    let mutable wireOut = 0L
    /// First successfully rendered DATA/initial PARITY bytes on charged submissions.
    /// Repeated DATA and BOOSTER copies remain in wireOut, not uniqueOut.
    let mutable uniqueOut = 0L
    let group = RateGroup(session.Clock, rateGroupBdpExp = bdpExp)
    let member' =
        SessionRateMember(session, (fun () -> session.FrameLength), (fun () -> uniqueOut), (fun () -> wireOut),
                          (fun () -> pathBdpSum))
    let mutable lastWidenSeq = -1L
    /// Feed the widen observer at most once per closed sample and advance its reopen
    /// clock. Owner thread only; one int64 compare per service round, no allocation.
    /// Called only under `pace`, where the group actually closes samples.
    let feedWiden (now: int64) =
        let seq = group.SampleSeq
        if seq > lastWidenSeq then
            lastWidenSeq <- seq
            widenObserver.OnSample(now, seq, group.Goodput, group.LastSampleInformed, group.MinRttNs)
        widenObserver.Tick(now)
    let mutable samplePrimed = false
    do
        if pace then
            group.Add member'
            group.ProtectRecovery <- true
        // Async IO: authenticate/decrypt cells on the IO threads unless pre-open is disabled.
        match channel with
        | Some rx when not (PreOpen.isDisabled ()) ->
            rx.PreOpenerFactory <- Func<RxPreOpener>(fun () -> session.CreatePreOpener())
            rx.OnPreOpened <-
                PreOpenedHandler(fun path frame c ->
                    framesIn <- framesIn + 1L
                    session.OnFramePreOpened(path, frame, c))
        | _ -> ()
    /// Per-path uplink pacers, keyed by path id.
    ///
    /// `ConcurrentDictionary`, not `Dictionary`: a path can be removed from the accept thread.
    /// With the async IO group the removal runs through `ApplyPathOps` on the owning thread, but
    /// with `TBT_ASYNC_MODE=0` the carrier is inline (`pathOpsInline = io.IsNone`) and `AddPath` /
    /// `RemovePath` execute on the thread that accepted the connection. A plain `Dictionary`
    /// mutated there while `writeBatch` reads it is undefined behaviour — a lost entry at best,
    /// an unbounded probe loop at worst. Reads stay allocation-free either way.
    let pacers = System.Collections.Concurrent.ConcurrentDictionary<uint16, PathPacer>()
    /// Local slots visited by Watch and Service (RS-3: grows with armed flows, not 256).
    let mutable slotVisits = 0L
    /// Unpaced writeBatch: originals sent since the last admitted repair.
    let mutable originalsSinceRepair = 0
    /// A path change breaks the interval between aggregate kernel ACK samples.
    let mutable statsPathVersion = -1L
    let mutable statsNs = 0L
    let mutable statsAck = -1L

    let pacerOf (pathId: uint16) =
        if tupleMbit <= 0.0 then None
        else
            match pacers.TryGetValue pathId with
            | true, p -> Some p
            | _ ->
                let p = PathPacer(tupleMbit)
                pacers.[pathId] <- p
                Some p

    let mutable tuplePacerDenied = false

    // pathAllows/chargePath take the payload frame length (fl). The bucket is billed on
    // wire bytes, so add the IPv4+TCP header here once for every caller. group.OnSent and
    // wireOut stay on payload bytes; this is the same split TunPath.CommitFrame uses.
    let pathAllows (pathId: uint16) (bytes: int) (now: int64) =
        match pacerOf pathId with
        | None -> true
        | Some p ->
            p.SetMinRtt session.Tx.MinRttNs
            let wireBytes = bytes + PathPacer.WireOverheadBytes
            let ok = p.TryTake(wireBytes, now)
            // A tuple pacer refusal is capacity evidence exactly like a gate refusal.
            // Without this, --tuple-mbit sessions could stay pinned to the initial
            // working set while spare paths sat idle (the 64 -> 27 shrink signature).
            if not ok then tuplePacerDenied <- true
            ok

    let chargePath (pathId: uint16) (bytes: int) =
        match pacerOf pathId with
        | Some p -> p.OnSent (bytes + PathPacer.WireOverheadBytes)
        | None -> ()

    let uniqueInflight (fl: int) =
        int (max 0L (uniqueOut - session.Tx.UniqueAcked * int64 fl))

    /// Restart the group's sample on the first send opportunity that has an RTT
    /// (true min-RTT, or SRTT when Karn has skipped every seal-to-custody sample),
    /// so the first delivery rate is not averaged over the handshake delay (that
    /// sample was ~1 frame / several seconds and left cwnd at 4 frames forever).
    let primeSample () =
        if pace && not samplePrimed then
            let rtt =
                if session.Tx.HasMinRttNs then session.Tx.MinRttNs else int64 session.Tx.SrttNs
            if rtt > 0L then
                group.Remove member'
                group.Add member'
                samplePrimed <- true

    /// 64 unique frames is enough to finish several encoder steps and get a
    /// real RTT sample, but far below a many-path flood. Once the group has a
    /// healthy cwnd, TryTake is the cap (1.25 BDP).
    let startupCap (fl: int) = 64 * fl

    let groupAllows (fl: int) (repair: bool) (bulk: bool) =
        // A policer is not a shared pipe. The aggregate window would back off the
        // whole session because one tuple is shaped. Per-path gates still apply.
        // Behind --policed-passthrough (default off): the aggregate window is the only
        // limiter on burst queueing across five-tuples, so bypassing it is an experiment.
        if policedPass && sessionKind = PathKind.Policed then true
        elif repair then
            if group.Ready && group.TryTakeRepair(fl, fl) then true
            else not group.Ready && uniqueInflight fl <= startupCap fl
        elif group.Ready && group.TryTake(fl, bulk) then true
        else uniqueInflight fl + fl <= startupCap fl

    /// One half-open probe per second. `Poll` is a syscall; a peer that closed
    /// must not keep a dead slot or `PathPool` can never rejoin that id. Async
    /// paths already have their own `CheckAlive`.
    let mutable lastHalfOpenProbeNs = 0L

    // Credits belong to path instances, not reusable path identifiers.
    let weightedCredits = Dictionary<IPath, int64>(HashIdentity.Reference)
    /// Frames a path may accumulate in one refill, and simultaneously the borrow floor a
    /// spillover send may reach. One constant, so the cap and the floor cannot drift.
    let refillCapFrames = 4L
    /// Per-batch mirror of weightedCredits, indexed by rank position (not by PathId: a
    /// path id is reusable and a new instance must never inherit a closed path's balance).
    /// A rank position is stable for the whole batch because rebuildRanking runs once at
    /// its head, so the frame loop reads a flat array instead of probing a dictionary.
    let mutable batchCredit = Array.zeroCreate<int64> 512
    /// "This rank's `batchCredit` entry has been loaded from `weightedCredits` in this batch."
    ///
    /// The one fact that keeps the three credit domains from drifting apart. A rank is
    /// loaded on first *use* — a refill, a bulk pass, the interactive lane, or the spillover
    /// probe — so the set of ranks that may be read is exactly the set that may be written
    /// back, and a lane that reaches a rank outside the bulk scan cannot read a stale value
    /// from an earlier batch or hand one to a different path instance.
    let mutable batchCreditLoaded = Array.zeroCreate<bool> 512

    let prune () =
        // Skip entirely when there is nothing to prune: no snapshot, no loop. (`ToArray` on an
        // empty published set returns the shared empty array, but a round should still do no
        // work at all — `BridgeTests` asserts the warm round loop allocates nothing.)
        if paths.Count > 0 then
            // Walk a snapshot (a concurrent `Close` on the Stop thread empties the set), and take
            // each dead path out atomically: closing by index would let a concurrent add/remove
            // shift positions so the wrong entry is delisted, or the right one is closed twice.
            let live = paths.ToArray()
            let mutable i = live.Length - 1
            let mutable changed = false
            while i >= 0 do
                let dead = live.[i]
                if not dead.Alive then
                    match paths.TakeIf(fun p -> obj.ReferenceEquals(p, dead)) with
                    | Some v ->
                        weightedCredits.Remove v |> ignore
                        (try v.Close() with _ -> ())
                        changed <- true
                    | None -> ()
                i <- i - 1
            if changed then
                System.Threading.Interlocked.Increment(&pathVersion) |> ignore
                publishIds ()

    let hot = ReadySet()
    /// Q-3 (spec 16.3): one batch gives each path at most 4 frames, within budget. Returns frames sent.
    /// When uplinkPace is set, WIN_ACK/CTRL/heartbeat skip the group; new data uses TryTake
    /// (aggregate 1.25 BDP); BOOSTERs use the charged repair reserve (TryTakeRepair / OnRepair)
    /// and are skipped when that reserve is dry so new data can still go.
    /// When unpaced (server downlink, or client with pacing off), unsent originals go first.
    /// A repair is admitted only if the original queue is empty, or after every
    /// RepairSendOrder.OriginalsBeforeRepair originals, so a BOOSTER storm cannot
    /// freeze tx_head. TryRenderNext still prefers a BOOSTER when allowRepair is set
    /// (a paced repair slot, or an unpaced shared slot).
    /// notSent reported by each path in pass 1 of the current batch. Pass 2 reuses
    /// it instead of asking the kernel twice, and only revisits paths whose gate
    /// refused them in pass 1.
    let mutable batchNotSent = Array.zeroCreate<int> 512
    /// Bytes this batch has committed onto each path since `batchNotSent.[idx]` was sampled.
    ///
    /// The batch cache alone refreshes once per path per batch, so a lane that passed a gate
    /// early kept passing it while the kernel backlog grew with every committed frame: one
    /// R4 batch pushed a 32 KiB policed tuple to ~90 KiB. Keeping the delta separate lets a
    /// gate read the estimated backlog for free and pay a second probe only when the estimate
    /// has crossed that path's own limit.
    let mutable batchDelta = Array.zeroCreate<int> 512
    // Indexed by live slot, cleared once per batch. A link that refused TryBeginFrame is
    // not re-picked inside the same batch: see the skip branch in writeBatch.
    let mutable beginFailed = Array.zeroCreate<bool> 512
    /// "A health verdict skipped this path in this batch." Kept out of `batchNotSent`, which
    /// now holds a genuine kernel-unsent byte count: a skip marker stored there read as an
    /// enormous backlog to every later reader and made pass 2's eligibility test lie.
    let mutable healthSkipped = Array.zeroCreate<bool> 512
    // Effective delivery rates from the current credit calculation, indexed by rank.
    let mutable batchRates = Array.zeroCreate<int64> 512
    /// Health of the ranked window, snapshotted once per batch. The per-frame send path used
    /// to probe the instance-keyed dictionary five times per round; rankedOrder is frozen for
    /// the whole batch, so a rank index is a stable key here.
    let mutable batchHealth = Array.create 512 Unchecked.defaultof<PathHealth>
    /// How many rank slots of `batchHealth` this batch filled. A widened scanLimit exposes
    /// ranks beyond it, which fall back to the dictionary for that batch only.
    let mutable batchHealthFilled = 0
    /// Last baseline RTT (ns) handed to the session, so an unchanged batch costs no call.
    let mutable lastCarrierMinRttNs = Int64.MaxValue
    /// writeBatch gate diagnostics. Cumulative; the difference between two
    /// Describe windows is the per-window rate.
    let mutable gate1Pass = 0L
    let mutable gate1Deny = 0L
    let mutable gate2Pass = 0L
    let mutable gate2Deny = 0L
    /// Frames that left on the interactive lane. Without this, `frames_out` no longer
    /// equals `gate1Pass + gate2Pass + control`, and a bed analysis that reads a gate
    /// ratio would count every interactive frame as "never admitted".
    let mutable gateUrgentPass = 0L
    let mutable beginFail = 0L
    let mutable produceFail = 0L
    let mutable healthSkips = 0L

    /// Publish the sender backlog to every path for the per-path congestion snapshot.
    ///
    /// Publish an entry snapshot for each write round and the final service snapshot.
    /// The public batch entry publishes separately. The value is not per-frame.
    let publishPathBacklog () =
        let backlog = session.Tx.Queued
        for link in paths do link.Backlog <- backlog
        backlog

    // Calculate credits outside the batch loop so the compiler does not need to
    // infer these helpers inside the scheduler's large control-flow expression.
    let effectiveDeliveryRate (h: PathHealth) : int64 =
        if h.Valid && h.RateValid && h.DeliveryRate > 0L then
            int64 (float h.DeliveryRate * (1.0 - min 1.0 h.RetransRate))
        else 0L

    let ensureCredit (link: IPath) (rankPos: int) : int64 =
        if not batchCreditLoaded.[rankPos] then
            batchCreditLoaded.[rankPos] <- true
            let mutable v = 0L
            batchCredit.[rankPos] <-
                if weightedCredits.TryGetValue(link, &v) then v else 0L
        batchCredit.[rankPos]

    /// Spend `frameLength` of this rank's batch credit, never below `floor`. Loading first is
    /// mandatory: a debit on an unloaded rank would silently start from a stale value.
    let deductCredit (link: IPath) (rankPos: int) (frameLength: int) (floor: int64) : unit =
        batchCredit.[rankPos] <- max floor (ensureCredit link rankPos - int64 frameLength)

    let refillWeightedCredit (link: IPath) (rankPos: int) (frameLength: int) (maxRate: int64) (effectiveRate: int64) : unit =
        let rate = if effectiveRate > 0L then effectiveRate else max 1L (maxRate / 64L)
        // A quarter-frame floor lets an idle path earn a frame within four rounds.
        let proportional = int64 (float frameLength * (float (min rate maxRate) / float maxRate))
        let quantum = max (max 1L (int64 frameLength / 4L)) proportional
        let current = ensureCredit link rankPos
        batchCredit.[rankPos] <- min (int64 frameLength * refillCapFrames) (current + quantum)

    /// The one send-and-commit body shared by the pass loop and the spillover probe.
    ///
    /// The two sites carried 50 byte-identical lines; the only difference is the credit floor
    /// the probe may borrow, so that floor is a parameter and the Chesterton's fence ("pass loop
    /// proved credit >= fl, so it floors at 0; a gate-free probe may borrow one refill quantum")
    /// is pinned at the two call sites instead of living in two copies that drift.
    ///
    /// A `let`-bound function, not a local function inside `writeBatch`: it captures the same
    /// constructor-level mutable fields `writeBatch` already captures, so it costs one closure at
    /// construction time and NOTHING per call. A nested local function would instead capture
    /// `budget`/`progress`/`idle` per invocation and make F# allocate an environment object once
    /// per batch, which the warm-round zero-byte assertion in BridgeTests forbids. The three
    /// batch locals arrive by `byref` and cost no allocation; `frame` is a `Span` parameter,
    /// which is legal (a Span may not be captured, and it is not).
    /// Estimated kernel-unsent bytes for one path: the batch sample plus everything this batch
    /// has committed since. `Int32.MinValue` in the cache still means "not sampled yet".
    ///
    /// A negative probe result is an error code, not a backlog, so it passes through untouched
    /// instead of being added to. The sum is clamped so it cannot wrap negative, which would let
    /// every gate read a deep queue as an empty one.
    let notSentEst (idx: int) (link: IPath) : int =
        if batchNotSent.[idx] = Int32.MinValue then
            batchNotSent.[idx] <- link.UnsentBytes
            batchDelta.[idx] <- 0
        let sampled = batchNotSent.[idx]
        if sampled < 0 then sampled
        else min Int32.MaxValue (sampled + batchDelta.[idx])

    /// The estimated backlog, re-read once from the kernel only on a true boundary crossing:
    /// the last real sample was inside `limit`, and bytes committed this batch pushed the
    /// estimate past `limit`.
    ///
    /// A path whose last real sample was already above `limit` (e.g. a lane starting above
    /// pass 1) never triggers a refresh for that limit, eliminating per-frame probes without a
    /// separate saturation table. A path that crossed from below pays one refresh: if the
    /// kernel drained, the new sample resets the baseline and traffic continues; if the backlog
    /// truly crossed, the new sample exceeds `limit` and subsequent checks in this batch cost
    /// zero syscalls.
    let notSentBounded (idx: int) (link: IPath) (limit: int) : int =
        let est = notSentEst idx link
        let sampled = batchNotSent.[idx]
        if sampled >= 0 && sampled <= limit && est > limit && batchDelta.[idx] > 0 then
            let fresh = link.UnsentBytes
            batchNotSent.[idx] <- fresh
            batchDelta.[idx] <- 0
            fresh
        else est

    /// Record `fl` bytes leaving on this path inside the current batch. Every site that commits a
    /// frame calls this, so the estimate tracks what the kernel backlog has become.
    let noteQueued (idx: int) (fl: int) : unit =
        if client then lastSender <- ValueSome rankSnap.[idx]
        if batchNotSent.[idx] >= 0 then
            let room = Int32.MaxValue - batchNotSent.[idx]
            batchDelta.[idx] <- min room (batchDelta.[idx] + fl)

    let commitSlot (link: IPath) (rankPos: int) (weighted: bool) (creditFloor: int64) (frame: Span<byte>) (now: int64) (fl: int) (budget: byref<int>) (progress: byref<bool>) (idle: byref<bool>) : unit =
        let mutable allowRepair = true
        let mutable charge = 0
        let mutable attempt = false
        let mutable unpacedRepair = false
        let mutable unpacedData = false
        if session.ControlWaiting then
            attempt <- true
        elif not pace then
            if RepairSendOrder.canSendRepair session.Tx.Queued session.RepairWaiting originalsSinceRepair then
                attempt <- true
                unpacedRepair <- true
            elif session.WantsToSend then
                attempt <- true
                allowRepair <- false
                unpacedData <- true
        elif session.RepairWaiting && groupAllows fl true (session.Tx.Queued > 0) && pathAllows link.PathId fl now then
            attempt <- true
            charge <- 1
        elif groupAllows fl false (session.Tx.Queued > 0) && pathAllows link.PathId fl now then
            // allowRepair=false: a dry repair reserve must not block new data.
            attempt <- true
            allowRepair <- false
            charge <- 2
        let uniqueBefore = session.Tx.UniqueRendered
        let produced = attempt && session.TryProduce(link.PathId, frame, allowRepair)
        if attempt && not produced then produceFail <- produceFail + 1L
        if produced then
            let uniqueDelta = session.Tx.UniqueRendered - uniqueBefore
            // Ring publish only: the batch tail issues one wake for every live path, so a batch
            // costs one wake instead of one per frame.
            link.CommitFrameDeferred()
            noteQueued rankedOrder.[rankPos] fl
            if charge = 2 && tupleMbit > 0.0 && uniqueDelta > 0L then
                Trace.record Trace.PacedSourceCommitted 0UL link.PathId (int uniqueDelta)
            // `creditFloor` is the ONLY behavioural difference between the two call sites: the
            // pass loop's gate already proved credit >= fl so it floors at 0; the gate-free
            // spillover probe may borrow exactly one refill quantum. Both share
            // `refillCapFrames`, so the cap and the borrow floor cannot drift apart.
            if weighted then deductCredit link rankPos fl creditFloor
            framesOut <- framesOut + 1L
            budget <- budget - 1
            progress <- true
            if not (session.WantsToSend || session.RepairWaiting) then idle <- true
            originalsSinceRepair <-
                SessionCarrierInternals.advanceRepairCredit
                    originalsSinceRepair session.Tx.LastRenderedWasRepair (unpacedRepair || unpacedData)
            if charge = 1 || charge = 2 then
                uniqueOut <- uniqueOut + uniqueDelta * int64 fl
            if charge = 1 then
                wireOut <- wireOut + int64 fl
                group.OnRepair fl
                chargePath link.PathId fl
            elif charge = 2 then
                wireOut <- wireOut + int64 fl
                group.OnSent fl
                chargePath link.PathId fl

    /// The least-queued eligible path, by kernel-unsent bytes, for latency-critical frames.
    ///
    /// Rotating `rankedOrder` hands a WIN_ACK or a ping cell to whichever path the cursor
    /// reaches, however deep that path's TCP queue already is: on a bulk-loaded link that is up
    /// to ~131 KiB of standing queue, i.e. hundreds of milliseconds before the frame even starts
    /// to move. Picking the shallowest queue is the queueing-theory optimum for added delay and
    /// costs one cached `UnsentBytes` read per candidate — no extra syscall.
    ///
    /// Health tier is a preference, never a requirement: a session can have no tier-0/1 path at
    /// all (24 % loss puts every socket in SACK Recovery), so the last fallback takes any live
    /// path that can begin a frame. That fallback is the fence that keeps such a link alive.
    /// `excludePath` is best-effort union avoidance: when at least two tier-0/1 paths exist,
    /// consecutive interactive frames of one step land on different ones, so a single loss cannot
    /// take both a cell and its parity. With a single healthy path the preference chain degrades to
    /// that path, and cell and parity share it — accepted, because refusing to send at all would
    /// cost far more than a correlated loss.
    let pickLeastQueued (live: IPath[]) (scanLimit: int) (maxUnsent: int) (usePathCeiling: bool) (fl: int) (excludePath: uint16) : int =
        // Returns a RANK position (an index into `rankedOrder`), or -1. The caller resolves the
        // path with `live.[rankedOrder.[pos]]`; returning the rank rather than the path position
        // is what lets the interactive lane debit the same weighted credit the bulk passes use.
        let mutable bestPos = -1
        let mutable bestUnsent = Int32.MaxValue
        let mutable tierPos = -1
        let mutable tierUnsent = Int32.MaxValue
        let mutable anyPos = -1
        let mutable anyUnsent = Int32.MaxValue
        let mutable k = 0
        while k < scanLimit do
            let idx = rankedOrder.[k]
            let link = live.[idx]
            // `limit` is a hard ceiling, not a preference: a path already carrying more than this
            // much unacknowledged-but-unsent bytes must not take another frame. Phase-0 control
            // frames pass `usePathCeiling = false` and `maxUnsent = Int32.MaxValue` so 24 % loss
            // cannot freeze ACKs. Phase-0.5 interactive frames pass `usePathCeiling = true` and
            // cap at each path's own `pathPass2 + 4 * fl` (matching RateGroup's 4*fl urgent
            // headroom, clamped by `maxUnsent`), so a 2-3 frame ping clears a 32 KiB bulk queue
            // while a 20-frame fresh-flow burst cannot bypass the path's write gate up to 256 KiB.
            if link.Alive && link.CanBeginFrame then
                let limit =
                    if usePathCeiling then
                        let h = if k < batchHealthFilled then batchHealth.[k] else healthOf link
                        let struct (_, pathPass2) =
                            WriteGate.rateAwareLimits maxUnsent h.Valid h.RateValid h.DeliveryRate (int h.CaState) h.CwndBytes
                        let headroom = 4 * fl
                        let cap =
                            if pathPass2 <= Int32.MaxValue - headroom then pathPass2 + headroom
                            else Int32.MaxValue
                        min maxUnsent cap
                    else maxUnsent
                let u = notSentBounded idx link limit
                if u <= limit then
                    if u < anyUnsent then
                        anyUnsent <- u
                        anyPos <- k
                    if pathTiers.[idx] < 2 then
                        if u < tierUnsent then
                            tierUnsent <- u
                            tierPos <- k
                        if link.PathId <> excludePath && u < bestUnsent then
                            bestUnsent <- u
                            bestPos <- k
            k <- k + 1
        if bestPos >= 0 then bestPos
        elif tierPos >= 0 then tierPos
        else anyPos

    // (The per-path backlog helpers — `notSentEst`, `notSentBounded`, `noteQueued` — live above
    // `commitSlot` so the latency ranking, the gates and the commit path can all reach them.)

    let writeBatch (budget0: int) =
        // Frames committed at entry, so the tail can tell whether this batch deferred any
        // IO wake and only then pay one FlushTxWake per live path.
        let framesOutBefore = framesOut
        let mutable budget = budget0
        let mutable progress = true
        let mutable gated = false
        let mutable passes = 0
        // A pass that commits no frame cannot change any gate's verdict: the queues, the tx rings
        // and every health sample are the same on the next pass. A weighted slow path is the one
        // legitimate exception — it refills at most one `fl/4` quantum per pass, so it needs at
        // most four fruitless passes before it can send. Bounding the streak at four keeps that
        // quantum reachable while stopping the spin measured on a saturated four-path link:
        // 4 654 304 pass-1 and 4 654 091 pass-2 refusals against 60 643 committed frames.
        let mutable zeroSentPasses = 0
        let mutable passBudgetStart = budget0
        let fl = session.FrameLength
        let now = session.Clock.NowNs()
        if paths.Count > batchNotSent.Length then
            let grown = max paths.Count (batchNotSent.Length * 2)
            batchNotSent <- Array.zeroCreate<int> grown
            batchDelta <- Array.zeroCreate<int> grown
            beginFailed <- Array.zeroCreate<bool> grown
            healthSkipped <- Array.zeroCreate<bool> grown
            batchRates <- Array.zeroCreate<int64> grown
            batchCredit <- Array.zeroCreate<int64> grown
            batchCreditLoaded <- Array.zeroCreate<bool> grown
            batchHealth <- Array.create grown Unchecked.defaultof<PathHealth>
        // Rank against one snapshot, then index *that* array. `rankedOrder` holds positions, so
        // reading `paths.[idx]` would apply an old position to a newer array: after a concurrent
        // removal that is an out-of-range read or a different path than the ranking described.
        // Rebuild when the set changed at all — not merely when the count changed. A replacement
        // (PathRefresher's make-before-break) removes one path and adds another, so the count is
        // equal while `rankSnap` still holds the closed one and `rankedOrder` its position.
        if paths.Count > 0 && (rankVersion <> paths.Version || rankedOrder.Length <> rankSnap.Length) then
            rebuildRanking ()
        let live = rankSnap
        // Clear exactly the domain every reader can index this batch: `scanLimit <= n = live.Length`.
        // `Int32.MinValue` means "not sampled in this batch" and cannot collide with a probe
        // result (a byte count, or -1 for an error). Tying the fill length to the same `n` the
        // rank loops use keeps an off-by-one out of the wipe, and an interactive micro-batch of
        // two or three frames no longer pays a 512-entry wipe.
        Array.fill beginFailed 0 live.Length false
        Array.fill healthSkipped 0 live.Length false
        Array.fill batchNotSent 0 live.Length Int32.MinValue
        Array.fill batchDelta 0 live.Length 0
        Array.fill batchCreditLoaded 0 live.Length false
        // One RTT push per path per batch, never per frame: the sender's repair timers
        // judge a step by the path that carried its copy. PathHealth.RttUs is microseconds.
        let rttPaths = min live.Length rankedOrder.Length
        for k in 0 .. rttPaths - 1 do
            let link = live.[rankedOrder.[k]]
            let h = healthOf link
            if h.Valid && h.RttUs > 0u then
                session.Tx.SetPathRtt(link.PathId, int64 h.RttUs * 1000L)
        let mutable batchLimited = false
        // Set when every position scanned in a pass had already refused TryBeginFrame in
        // this batch. Nothing can advance then, so the pass loop must stop rather than
        // spin: live, the same full ring was re-picked 31 698 212 times.
        let mutable beginBlockedAll = false
        // Control frames and repairs are work even when the application has nothing to send.
        // Gating the whole batch on WantsToSend is what let a server with a pending WIN_ACK
        // spin (WaitUs returns 0 while ControlWaiting) and emit nothing for 8 s.
        // A pass offers each path one frame; a step needs SlotsPerStep (16) frames, so a
        // four-pass batch could advance the encoder by exactly one step per round. At 5 %
        // loss the round rate fell to ~70 rounds/s (carrier 218 Mbit/s, grant 500+ steps
        // spare, queued 0), which pinned a live download at 67 steps/s = 7.7 Mbit/s while
        // the 0 %-loss matrix, same code, ran 1400 rounds/s and hit 177. Passes are bounded
        // by `budget` (a frame count), `beginBlockedAll` (no path accepted anything) and the
        // work predicate, so raising the ceiling only lets a productive round use its
        // budget instead of discarding 240 of 256 frames.
        while progress
              && passes < budget0
              && budget > 0
              && paths.Count > 0
              && not beginBlockedAll
              && zeroSentPasses < 4
              && (session.WantsToSend || session.ControlWaiting || session.RepairWaiting) do
            progress <- false
            gated <- false
            passes <- passes + 1
            passBudgetStart <- budget
            let n = live.Length
            let mutable idle = false
            // Phase 0: control frames (WIN_ACK, FLOW_STATE, CTRL) are tens of bytes and must
            // never wait for a health tier or a write gate. On the live 24 %-loss link every
            // socket sat in SACK Recovery, tier/gate verdicts denied them all, and no ACK or
            // credit left the server for 8 s: `frames_out` stayed pinned at 54111 while
            // `frames_in` climbed by 5000, the peer's flow credit froze and its uplink died.
            // Control frames (WIN_ACK, FLOW_STATE, CTRL) are tens of bytes and their arrival
            // time IS the credit/ACK loop. Rotating the rank cursor put them behind whatever
            // bulk queue that path already held — up to ~131 KiB, i.e. hundreds of ms — so they
            // leave on the shallowest queue instead, scanning every path. `CommitFrame` (not the
            // deferred form) wakes the IO thread at once: a control frame is rare enough that
            // its own wake is the cheaper choice.
            while session.ControlWaiting && budget > 0 && not idle do
                // Control frames are never held back by queue depth: on a 24 %-loss link
                // every socket can sit in SACK Recovery with a deep backlog, and an ACK or
                // credit frame that waits there freezes the peer's loop for seconds. They go
                // on the shallowest path but with no ceiling (Int32.MaxValue).
                let pos = pickLeastQueued live n Int32.MaxValue false fl UInt16.MaxValue
                if pos < 0 then
                    idle <- true
                else
                    let link = live.[rankedOrder.[pos]]
                    let mutable frame = Span<byte>.Empty
                    if link.TryBeginFrame(&frame) && session.TryProduce(link.PathId, frame, true) then
                        link.CommitFrame()
                        noteQueued rankedOrder.[pos] fl
                        framesOut <- framesOut + 1L
                        budget <- budget - 1
                        progress <- true
                        if not (session.WantsToSend || session.RepairWaiting) then idle <- true
                    else
                        idle <- true
            // Elastic working set: start at min(n, max 16 activeTarget) healthiest paths.
            // If all active paths saturate or fail to advance, spill immediately into all n paths
            // and grow activeTarget so per-tuple shaped links (e.g. rtt400 64-path) reach full width.
            let baseActive = if n <= minActivePaths then n else min n (max minActivePaths activeTarget)
            let mutable scanLimit = baseActive
            let mutable expanded = false
            // If every path in the active working set is Tier 2 (e.g. simultaneous loss/blackout),
            // expand immediately or allow degraded paths so recovery never stalls.
            let mutable activeHasHealthy = false
            let mutable chk = 0
            let checkLimit = min n baseActive
            while chk < checkLimit && not activeHasHealthy do
                if pathTiers.[rankedOrder.[chk]] < 2 then activeHasHealthy <- true
                chk <- chk + 1
            if not activeHasHealthy && scanLimit < n then
                scanLimit <- n
                expanded <- true
            let allowDegraded = not hasHealthyPath
            let mutable activeSaturated = false
            // Reset the saturation evidence at the start of each pass. A tuple pacer refusal
            // from pass 1 must reach the spillover test; pass 2 must not inherit an old flag.
            tuplePacerDenied <- false
            // A health verdict may not starve output. At 24 % loss nearly every socket is in
            // SACK Recovery, and a tier table up to one refresh batch (50 ms) stale can hide
            // the paths that would have carried the frame, so an unconditional skip let the
            // loop walk all 32 paths and send nothing: `frames_out` froze for seconds while
            // `hskip` ran into the millions. Each round may skip at most one scan-length of
            // paths; after that every path is fair game again, and a stale verdict can only
            // cost one ranking position instead of the whole round.
            let mutable healthSkipBudget = max 1 scanLimit
            let mutable maxRate = 0L
            let mutable measured = 0
            let mutable batchMinRttNs = Int64.MaxValue
            // Weight credit by effective delivery so retransmissions do not earn the same
            // share as useful delivery.
            for k in 0 .. scanLimit - 1 do
                let h = healthOf live.[rankedOrder.[k]]
                batchHealth.[k] <- h
                // Live-path baseline RTT from the kernel's own per-path minimum. Without this
                // the session stayed at the unknown sentinel for a whole production run
                // (`minrtt_ms=-`) and every deadline derived from it sat on its floor.
                if h.Valid then
                    // `tcpi_min_rtt` reports UInt32.MaxValue when the kernel holds no sample.
                    // Taking that at face value injected a 4294-second baseline (seen in
                    // production as `minrtt_ms=4294967`), which pins every repair deadline at
                    // its ceiling. Accept a kernel minimum only inside a sane WAN bound, and
                    // bound the final value too so a bogus RttUs cannot slip through either.
                    // PathHealth.ofInfo already collapses every unknown representation to 0u
                    // and bounds a usable sample at MaxValidMinRttUs, so this clause is
                    // defence in depth against a record built by hand, not a second policy.
                    let kernelMinUs =
                        if h.MinRttUs > 0u && int64 h.MinRttUs <= PathHealth.MaxValidMinRttUs then h.MinRttUs else 0u
                    let pathMinNs =
                        (if kernelMinUs > 0u then int64 kernelMinUs else int64 h.RttUs) * 1000L
                    if pathMinNs > 0L && pathMinNs <= 60_000_000_000L && pathMinNs < batchMinRttNs then
                        batchMinRttNs <- pathMinNs
                let e = effectiveDeliveryRate h
                batchRates.[k] <- e
                if e > 0L then
                    measured <- measured + 1
                    maxRate <- max maxRate e
            batchHealthFilled <- scanLimit
            if batchMinRttNs < Int64.MaxValue && batchMinRttNs <> lastCarrierMinRttNs then
                session.Tx.SetCarrierMinRtt batchMinRttNs
                lastCarrierMinRttNs <- batchMinRttNs
            let weighted = measured >= 2 && maxRate > 0L
            if weighted then
                for k in 0 .. scanLimit - 1 do
                    refillWeightedCredit live.[rankedOrder.[k]] k fl maxRate batchRates.[k]
            // Phase 0.5: interactive cells take the shallowest path BEFORE the bulk passes run.
            //
            // An interactive cell admitted by the bulk passes lands at the tail of a 32-131 KiB
            // queue: R4 measures ~262 ms of pure queueing there, and with ~70 segments ahead of
            // it the chance at least one is lost (and must be retransmitted first) is
            // ~1 - 0.95^70 = 97 %. Choosing the shallowest queue decouples interactive delay
            // from bulk depth.
            //
            // It runs *after* the weighted snapshot for one reason: it is still traffic, so it
            // must pay the same weighted credit the bulk passes pay. A lane that bypassed the
            // credit would silently dilute a measured 4:1 split toward 1:1, which is exactly the
            // fairness contract the scheduler tests pin. Two more fences ride along:
            //   * `usePathCeiling = true` (capped at `min gatePass2 (pathPass2 + 4 * fl)`) — a
            //     2-3 frame ping clears a 32 KiB bulk queue via the same 4*fl urgent headroom
            //     RateGroup grants, while a 20-frame fresh-flow burst cannot bypass the path's
            //     write gate up to 256 KiB;
            //   * `allowRepair = false` — a bulk BOOSTER may not borrow this lane.
            // The last-sent path is excluded, so a step's DATA and its parity land on different
            // paths and one loss cannot take both. When the aggregate window is on, the lane
            // draws on its own bounded reserve; when it is off (production) this costs nothing.
            // Prepare before asking. `InteractiveWaiting` is a raw queue count and the queue
            // is only pruned lazily inside TryRenderNext, so an urgent step whose every cell is
            // already acknowledged (or already rebuilt from a peer's parity) still reads as
            // waiting. Rendering it would find nothing urgent and fall through to the bulk
            // queue — emitting a BULK frame from a lane that promises `allowRepair = false`.
            if budget > 0 && not idle && session.Tx.InteractiveWaiting then
                session.Tx.Prepare()
            if session.Tx.InteractiveWaiting && budget > 0 && not idle then
                let mutable lastInterPath = UInt16.MaxValue
                let interCap = min budget 8
                let mutable sent = 0
                while sent < interCap && budget > 0 && not idle && session.Tx.InteractiveWaiting do
                    let pos = pickLeastQueued live n gatePass2 true fl lastInterPath
                    // `pos < 0` short-circuits before the credit read, so no negative index is
                    // ever evaluated. No path inside the ceiling, or none with weighted credit
                    // this round, means stop: the lane must not steal bulk's share.
                    // `pos` may lie beyond the bulk scan: `ensureCredit` loads that rank from the
                    // path's own instance balance on first touch, so the lane never reads a value
                    // left by an earlier batch or by a different path in this one.
                    if pos < 0 || (weighted && ensureCredit live.[rankedOrder.[pos]] pos < int64 fl) then
                        sent <- interCap
                    else
                        let link = live.[rankedOrder.[pos]]
                        let mutable frame = Span<byte>.Empty
                        let allowed = not pace || (group.TryTakeUrgent(fl, fl) && pathAllows link.PathId fl now)
                        let uniqueBefore = session.Tx.UniqueRendered
                        if allowed && link.TryBeginFrame(&frame)
                           && session.TryProduce(link.PathId, frame, false) then
                            let uniqueDelta = session.Tx.UniqueRendered - uniqueBefore
                            link.CommitFrame()
                            noteQueued rankedOrder.[pos] fl
                            if weighted then deductCredit link pos fl 0L
                            framesOut <- framesOut + 1L
                            budget <- budget - 1
                            progress <- true
                            sent <- sent + 1
                            lastInterPath <- link.PathId
                            gateUrgentPass <- gateUrgentPass + 1L
                            // Advance uniqueOut for every frame that adds unique payload,
                            // whichever lane carried it. RateGroup reads Inflight as
                            // `uniqueOut - UniqueAcked*fl` and CopyEstimate as
                            // `wireOut - uniqueOut`; a silent gap here widened cwnd while
                            // deflating the BBR copy ratio.
                            uniqueOut <- uniqueOut + uniqueDelta * int64 fl
                            if pace then
                                wireOut <- wireOut + int64 fl
                                // Charge the bucket the frame actually came from, by the
                                // producer's own fact rather than by assumption.
                                if session.Tx.LastRenderedWasInteractive then group.OnUrgent fl
                                else group.OnSent fl
                                chargePath link.PathId fl
                            if not (session.WantsToSend || session.RepairWaiting) then idle <- true
                        else
                            sent <- interCap
            for pass in 1 .. 2 do
              if (pass = 1 || gated || healthSkipBudget <= 0) && not idle then
                let mutable j = 0
                let mutable blocked = 0
                while j < scanLimit && budget > 0 && not idle do
                    let rankPos = (next + j) % scanLimit
                    let idx = rankedOrder.[rankPos]
                    let link = live.[idx]
                    let tier = pathTiers.[idx]
                    let credit = if weighted then ensureCredit link rankPos else 0L
                    let hasCredit = not weighted || credit >= int64 fl
                    let skipForHealth = tier >= 2 && not allowDegraded && healthSkipBudget > 0
                    if not hasCredit then
                        // Another path may be blocked while this one is still
                        // accumulating its fractional quantum. Advance the bounded
                        // pass loop so an eligible slow path is not stranded — but only when
                        // this path could actually send once the quantum arrives. A path
                        // already at its own admission ceiling cannot, and advancing for it spun
                        // four full gate sweeps per batch on a saturated R4 link (4.65 M
                        // denials against 60 k committed frames).
                        //
                        // The ceiling is this path's own `pass2`, not the configured maximum: on
                        // R4 `pass2` is the 32 KiB cwnd floor while `gatePass2` is 256 KiB, so
                        // the coarse test kept advancing for paths parked five times deeper than
                        // they could ever be admitted.
                        let hCredit =
                            if rankPos < batchHealthFilled then batchHealth.[rankPos]
                            else healthOf link
                        let struct (_, pathPass2Credit) =
                            WriteGate.rateAwareLimits gatePass2 hCredit.Valid hCredit.RateValid hCredit.DeliveryRate (int hCredit.CaState) hCredit.CwndBytes
                        if weighted && link.CanBeginFrame && notSentBounded idx link pathPass2Credit <= pathPass2Credit then
                            progress <- true
                    elif skipForHealth then
                        healthSkipBudget <- healthSkipBudget - 1
                        if pass = 1 then
                            // A skip marker, deliberately kept out of `batchNotSent` so it can
                            // never read as an enormous unsent backlog.
                            healthSkipped.[idx] <- true
                            healthSkips <- healthSkips + 1L
                            // A Tier-2 verdict is NOT evidence that the working set is saturated.
                            // The spillover branch below reads its input as capacity pressure, and
                            // only a gate refusal or a full tx ring is such proof — both still set
                            // `activeSaturated`. Counting a skip here grew `activeTarget` by 50 %
                            // per stray verdict, and the shrink clause needs `Tx.Queued = 0`,
                            // which a session with pending data does not reach, so the set only
                            // ever walked up.
                            // A working set with no healthy path at all is handled before the
                            // scan (`activeHasHealthy` widens `scanLimit` to n), so nothing that
                            // needs widening loses it here.
                    elif beginFailed.[idx] then
                        // The refusal is cached for this batch, but current health takes
                        // precedence: a skipped path is not evidence of saturation.
                        blocked <- blocked + 1
                        if blocked >= scanLimit then beginBlockedAll <- true
                    else
                        // Rank-cached: the snapshot is taken once per batch and rankedOrder is
                        // frozen for it, so this is the same value without the dictionary probe.
                        let h =
                            if rankPos < batchHealthFilled then batchHealth.[rankPos]
                            else healthOf link
                        // Cached sample only. A positive DeliveryRate scales the queue; no sample
                        // uses the 16 KiB probe inside rateAwareLimits, not the 64 KiB cwnd floor.
                        let struct (pathPass1, pathPass2) =
                            WriteGate.rateAwareLimits gatePass2 h.Valid h.RateValid h.DeliveryRate (int h.CaState) h.CwndBytes
                        let mutable frame = Span<byte>.Empty
                        // One probe per path per batch, plus a refresh only when the estimate has
                        // already crossed the limit this pass enforces. `gated` is a batch-level
                        // "this path carries backlog" fact, so the estimate answers it exactly as
                        // a fresh probe would, and a lane the batch has not fed costs no syscall.
                        // The estimate adds what this batch committed, and a sample that has
                        // crossed the limit is re-read rather than trusted. A lane whose kernel
                        // queue really drains refreshes to a small value and keeps moving; a lane
                        // whose backlog grew is refused at the crossing frame instead of being
                        // pushed 90 KiB past a 32 KiB ceiling.
                        let notSent = notSentBounded idx link (if pass = 1 then pathPass1 else pathPass2)
                        // Only a real non-zero kernel sample turns on pass 2: TunPath always
                        // reports 0 unsent bytes, so adding batchDelta must not falsely light
                        // `gated` and wake pass 2 on a user-space tunnel carrier.
                        if pass = 1 && batchNotSent.[idx] <> 0 then gated <- true
                        let eligible = pass = 1 || (batchNotSent.[idx] <> 0 && not healthSkipped.[idx])
                        let admitted =
                            if not link.CanBeginFrame then
                                // One frame is already in flight, or the ring is full. Admitting
                                // it anyway only to have TryBeginFrame refuse it made beginfail
                                // 97 % of gate1 on a live 5 %-loss run, and the refused rounds
                                // crowded out the carriers that could move. Skip it this round,
                                // as a byte-gate denial does, so the batch continues elsewhere.
                                beginFailed.[idx] <- true
                                blocked <- blocked + 1
                                if blocked >= scanLimit then beginBlockedAll <- true
                                false
                            elif not eligible then false
                            elif WriteGate.admitAgainst pathPass1 pathPass2 pass notSent then
                                true
                            else
                                if pass = 1 then
                                    gate1Deny <- gate1Deny + 1L
                                    activeSaturated <- true
                                else gate2Deny <- gate2Deny + 1L
                                batchLimited <- true
                                false
                        let begun = admitted && link.TryBeginFrame(&frame)
                        if begun then
                            // The admission counter counts frames that started, never attempts. On
                            // the attempt, any condition the gate could not see inflated beginfail to
                            // 98.5 % of gate1 at every loss level, and the number read as a transport
                            // bottleneck when it was bookkeeping.
                            if pass = 1 then gate1Pass <- gate1Pass + 1L
                            else gate2Pass <- gate2Pass + 1L
                        if admitted && not begun then
                            // A path that cannot start a frame this instant is not a reason to end
                            // the batch. Setting batchLimited/activeSaturated here stopped the loop
                            // before it reached the healthy carriers, so one congested path starved
                            // the whole session: live, three of four carriers idle while the tunnel
                            // ran at a single carrier's rate. Count it, skip this link this round,
                            // and let the others carry the batch.
                            beginFail <- beginFail + 1L
                            beginFailed.[idx] <- true
                            blocked <- blocked + 1
                            if blocked >= scanLimit then beginBlockedAll <- true
                        if begun then
                            commitSlot link rankPos weighted 0L frame now fl &budget &progress &idle
                    j <- j + 1
                if pass = 1 && tuplePacerDenied then activeSaturated <- true
                // Spillover: if pass 1 actually saturated the active working set — a pass-1 gate
                // refusal or a full tx ring, both capacity facts — while demand remains and spare
                // paths exist, expand scanLimit to all n paths immediately and grow activeTarget.
                // A Tier-2 (TCP_CA_Loss) skip is deliberately not a saturation signal: see the
                // note at the skip branch.
                // A shared bottleneck does not get more paths. Extra tuples would queue
                // at the same pipe. A policer does not set this hint, so it can still widen.
                if pass = 1 && (sessionKind <> PathKind.Physical || widenObserver.Probation) && not expanded && scanLimit < n && budget > 0 && not idle && (activeSaturated || beginBlockedAll) then
                    let prevLimit = scanLimit
                    scanLimit <- n
                    // Start a post-widen goodput window so the observer can tell whether this
                    // widen bought throughput (a policer) or not (a shared pipe).
                    widenObserver.OnWiden(session.Clock.NowNs())
                    beginBlockedAll <- false
                    if weighted then
                        for k in prevLimit .. n - 1 do
                            let link = live.[rankedOrder.[k]]
                            refillWeightedCredit link k fl maxRate (effectiveDeliveryRate (healthOf link))
                    expanded <- true
                    overflowInWindow <- true
                    activeTarget <- min n (activeTarget + max 4 (activeTarget / 2))
                    // Probe newly revealed paths in pass 1 right away so pass 2 can also see them.
                    let mutable k = prevLimit
                    while k < n && budget > 0 && not idle do
                        let idx = rankedOrder.[k]
                        let link = live.[idx]
                        let tier = pathTiers.[idx]
                        if tier >= 2 && not allowDegraded then
                            healthSkipped.[idx] <- true
                            healthSkips <- healthSkips + 1L
                        else
                            let h = healthOf link
                            let struct (pathPass1, _) =
                                WriteGate.rateAwareLimits gatePass2 h.Valid h.RateValid h.DeliveryRate (int h.CaState) h.CwndBytes
                            let v = notSentBounded idx link pathPass1
                            if batchNotSent.[idx] <> 0 then gated <- true
                            let admitted =
                                if not link.CanBeginFrame then
                                    // Same rule as the pass-1 site: one frame in flight is a
                                    // skip, not an admission that fails.
                                    beginFailed.[idx] <- true
                                    false
                                elif WriteGate.admitFirst pathPass1 v then true
                                else
                                    gate1Deny <- gate1Deny + 1L
                                    batchLimited <- true
                                    false
                            let mutable frame = Span<byte>.Empty
                            let begun = admitted && link.TryBeginFrame(&frame)
                            if begun then
                                // Same rule as the pass-1 site: count started frames only.
                                gate1Pass <- gate1Pass + 1L
                            if admitted && not begun then
                                // Same rule as the pass-1 site: skip one link, not the batch.
                                beginFail <- beginFail + 1L
                                beginFailed.[idx] <- true
                            if begun then
                                // Gate-free probe: it may borrow exactly one refill quantum,
                                // which is the only difference from the pass-loop call site.
                                commitSlot link k weighted (-(refillCapFrames * int64 fl)) frame now fl &budget &progress &idle
                        k <- k + 1
            if scanLimit > 0 then next <- (next + 1) % scanLimit
            // Count the fruitless streak here, inside the loop: it must bound how many
            // consecutive passes this batch spends with no frame committed, and reset the
            // moment one does. A counter updated once per batch could never do that.
            zeroSentPasses <- if budget = passBudgetStart then zeroSentPasses + 1 else 0
        // Copy every loaded rank back onto its instance key. A rank that was never loaded keeps
        // the balance it had in `weightedCredits`, so a batch that touched two of four paths
        // cannot overwrite the other two — with a stale value or with zero.
        for k in 0 .. min live.Length rankedOrder.Length - 1 do
            if batchCreditLoaded.[k] then
                weightedCredits.[live.[rankedOrder.[k]]] <- batchCredit.[k]
        // One wake per batch. Frames committed with CommitFrameDeferred are published into
        // their rings but their IO threads were never woken; a per-frame wake cost one
        // eventfd write plus a full path scan, which dominated the weak server's send cost
        // (3 125 wakes/s at 30 Mbit). An untouched path pays one cached read here.
        if framesOut <> framesOutBefore then
            for link in live do
                link.FlushTxWake()
        if pace && batchLimited then group.NoteLimited()
        budget0 - budget

    let readPass (poller: Poller) (interactive: bool) =
        let canFillNow () =
            if interactive then session.Tx.CanFillUrgent else session.Tx.CanFill
        if not (canFillNow ()) then
            // TxHalf cannot accept a source of this class (`CanFill` includes `filled > 0`,
            // so an open partial step still fills). Skipping avoids millions of zero-byte
            // `ReadLimited` calls. `Watch` asks the same live question before arming a socket,
            // so no cross-round flag has to be recorded here.
            ()
        else
            let armed = bridge.Armed
            let mutable slot = armed.NextUp -1
            let mutable readable = 0
            while slot >= 0 do
                if session.IsInteractive slot = interactive && bridge.WantsRead slot then
                    readable <- readable + 1
                slot <- armed.NextUp slot
            let quantum = if readable <= 1 then 4096 else FlowBridge.Quantum
            // `NextUp` does not wrap. A cursor left at maxSlot+1 made the next round
            // start past every armed flow and then never visit them again.
            let start = if readable > 1 then bridge.ReadCursor &&& 255 else -1
            let mutable slot = if start < 0 then armed.NextUp -1 else armed.NextAfter (start - 1)
            let stop = slot
            let mutable wrapped = false
            let mutable visited = 0
            let mutable firstRead = -1
            while slot >= 0 && visited < 256 && canFillNow () && not (wrapped && slot = stop) do
                slotVisits <- slotVisits + 1L
                match bridge.Local slot with
                | null -> ()
                | _ ->
                    if session.IsInteractive slot = interactive then
                        if interactive then hot.Add slot
                        if bridge.WantsRead slot then
                            if firstRead < 0 then firstRead <- slot
                            bridge.ReadLimited(slot, quantum)
                visited <- visited + 1
                let next = armed.NextAfter slot
                if next <= slot then wrapped <- true
                slot <- next
            if readable > 1 && firstRead >= 0 then
                bridge.ReadCursor <- (firstRead + 1) &&& 255

    /// Send within the remaining service budget; revisit interactive input between batches.
    let writeRound budgetLeft =
        publishPathBacklog () |> ignore
        let mutable budget = budgetLeft
        let mutable go = budget > 0
        while go do
            let sent = writeBatch budget
            budget <- budget - sent
            go <- sent > 0 && budget > 0 && (session.WantsToSend || session.ControlWaiting)
            if go && not hot.IsEmpty then
                let mutable slot = hot.NextUp -1
                while slot >= 0 do
                    slotVisits <- slotVisits + 1L
                    if session.IsInteractive slot then
                        if bridge.WantsRead slot then bridge.Read slot
                    slot <- hot.NextUp slot
        budgetLeft - budget

    member _.Session = session
    member _.Bridge = bridge
    /// The live path list: only for the thread that owns it (the session thread).
    member _.Paths = paths
    /// Path ids as of the last change; safe from any thread.
    member _.PathIds = System.Threading.Volatile.Read(&pathLiveness).Ids
    /// Path count as of the last change; safe from any thread.
    member _.PathCount = System.Threading.Volatile.Read(&pathLiveness).Ids.Length
    /// Snapshot of path sockets; safe from any thread (a socket may be closed by then).
    member _.PathSockets = System.Threading.Volatile.Read(&pathSockets)
    /// Cached per-path health snapshot; safe from any thread, zero syscalls.
    member _.SnapshotPathHealth() = (System.Threading.Volatile.Read(&healthClassSnap)).Health
    /// Cached per-socket health snapshot for health-targeted CC nudge; safe from any thread.
    member _.SnapshotSocketHealth() = System.Threading.Volatile.Read(&socketHealthSnap)
    /// Current elastic active working set size.
    member _.SessionKind = sessionKind
    member _.SnapshotClass() = (System.Threading.Volatile.Read(&healthClassSnap)).Classes
    /// Ids whose own samples sit on a quiet plateau. The refresher uses this so a
    /// uniform policer, which has no median outlier, is still a rotation candidate.
    member this.PlateauIds() =
        // One snapshot, one pass. Both arrays are published together and built from the same
        // `live`, so index i describes the same path in both; the id join this replaces was
        // O(n*m) per refresh and existed only to repair a torn pair.
        let snap = System.Threading.Volatile.Read(&healthClassSnap)
        let health = snap.Health
        let cls = snap.Classes
        let ids = ResizeArray<uint16>()
        for i in 0 .. health.Length - 1 do
            let struct (id, h) = health.[i]
            let cv =
                if i < cls.Length then
                    let struct (cid, v) = cls.[i]
                    if cid = id then v.Cv else -1.0
                else -1.0
            if PathRefresher.IsPlateau(h, cv) then ids.Add id
        ids.ToArray()
    member _.ActivePathTarget = min paths.Count (max (min paths.Count minActivePaths) activeTarget)
    /// Refresh cached health snapshots and rerank paths now (also called periodically in Service).
    member _.RefreshHealthNow() =
        let nowNs = session.Clock.NowNs()
        // Snapshot once: `0 .. paths.Count - 1` with `paths.[i]` mixes two arrays, and a removal
        // between them indexes past the end.
        let live = paths.ToArray()
        for i in 0 .. live.Length - 1 do refreshPathHealth live.[i] nowNs 0L
        rebuildRanking ()
    /// Path adds/removes posted but not yet applied by the session thread.
    member _.PathOpsPending = System.Threading.Interlocked.CompareExchange(&pathOpsPending, 0, 0)
    member _.FramesIn = framesIn
    member _.FramesOut = framesOut
    member _.SlotVisits = slotVisits
    /// One Q-3 batch (tests): at most 4 frames per path.
    member _.WriteBatch(budget: int) =
        primeSample ()
        publishPathBacklog () |> ignore
        writeBatch budget
    /// Wakes the thread that owns `paths` after an op is posted from another thread.
    ///
    /// Without it the post is invisible to that thread's wait: `AddPath`/`RemovePath` run on
    /// the accept / PathPool thread, and their only trace is a queue plus a counter. The
    /// session thread can already be inside `epoll_wait(-1)` with nothing armed but the
    /// receive-channel wake fd — a post is not a frame, so it never becomes readable and the
    /// queued path waits for an unrelated socket event (or, with `--stats-s`, up to one
    /// second). The coordinator owns the channel, so it installs the wake; a carrier built
    /// without one is inline and self-applying.
    member val WakePathOps: (unit -> unit) option = None with get, set
    /// Optional owner predicate: the session stays alive with no path while the
    /// owner is still rebuilding its path pool. None keeps the old rule.
    member val KeepAlive: (unit -> bool) option = None with get, set
    /// How long the session survives with no path at all (server side). A burst of
    /// resets (middlebox, NAT rebind, ss -K) can take every path at once; the old
    /// rule closed the session on the spot, the client's JOINs for it were refused,
    /// and the client crawled down to "no path remains" and exited 37 s later.
    /// With a grace the client rejoins into the same session. 0 keeps the old rule.
    member val NoPathGraceNs = 0L with get, set
    member this.Alive =
        // Read pending first: if an operation completes before this read, its snapshot
        // was published before the interlocked decrement. Otherwise it keeps us alive.
        let pending = System.Threading.Interlocked.CompareExchange(&pathOpsPending, 0, 0) > 0
        let snapshot = System.Threading.Volatile.Read(&pathLiveness)
        let inGrace =
            match snapshot.EmptySinceNs with
            | Some since when this.NoPathGraceNs > 0L ->
                let now = session.Clock.NowNs()
                now < since || now - since < this.NoPathGraceNs
            | _ -> false
        (pending || snapshot.Ids.Length > 0
         || (match this.KeepAlive with Some f -> f () | None -> false)
         || inGrace)
        && not session.Faulted && not session.Closed
    member _.HasPendingRx = rxMore
    member _.UplinkPace = pace
    member _.TupleMbit = tupleMbit
    /// Pathless owners wait for a posted JOIN, cancellation or the server's
    /// grace deadline. An outstanding payload is not itself a wake source.
    member private this.PathlessWaitUs() =
        if System.Threading.Volatile.Read(&closed) <> 0 then -1
        elif this.PathOpsPending > 0 then 1000
        else
            match System.Threading.Volatile.Read(&pathLiveness).EmptySinceNs with
            | Some since when this.NoPathGraceNs > 0L ->
                let left = this.NoPathGraceNs - max 0L (session.Clock.NowNs() - since)
                // The poll backends round up by adding 999 before converting to ms.
                int (min (int64 Int32.MaxValue - 999L) ((max 0L left + 999L) / 1000L))
            | _ -> -1

    /// Poller wait when the uplink group is token-limited: a 5 s wait would stall the pipe.
    /// Pure query (no side-effecting group.Service(); Watch/Service advance the group).
    member this.WaitMs() =
        // Same order as WaitUs, in this member's own unit (milliseconds). A round that put
        // nothing on the wire while the session still has data is backpressure, not an idle
        // link: `rxMore` reports that reading can proceed, never that a path can accept a
        // frame. Asked first, it made every token-limited round wait 0 and the host spun at
        // the read-event rate.
        if paths.Count = 0 then
            let us = this.PathlessWaitUs()
            if us < 0 then -1 else int ((int64 us + 999L) / 1000L)
        elif lastRoundSent = 0 && session.WantsToSend then 1
        elif rxMore then 0
        // A partly filled step is real, unsealed data: it never enters WantsToSend (it is not
        // renderable yet), so without this clause a 1 KiB tail could sit for the 5 s fallback
        // with --async 0 and pacing off. 1 ms is the seal deadline, not a poll.
        elif session.Tx.OpenStepCells > 0 then 1
        elif not pace then 5000
        elif session.ControlWaiting || not session.WantsToSend then 5000
        else
            let fl = session.FrameLength
            if groupAllows fl false false || groupAllows fl true false then 5000
            else 2

    /// Microseconds to block before the next Watch/Service; -1 blocks until a
    /// descriptor fires. Pure query: group.Service() runs in Watch/Service only.
    member this.WaitUs() =
        if paths.Count = 0 then this.PathlessWaitUs()
        // A round that put nothing on the wire while the session still has data is blocked on
        // transport backpressure (every path's ring full, gated, or one frame already in
        // flight), not waiting for an event. It must sleep BEFORE the `rxMore` branch: `rxMore`
        // reports that reading can proceed, never that a path can accept a frame. Returning 0
        // because `rxMore` was true spun the session thread at the read-event rate: a live
        // 5 %-loss run logged 34 355 189 refusals out of 34 947 478 admissions (98.3 %) and its
        // uplink fell to 4.4 Mbit/s, while the downlink (sparse ACKs, `rxMore` false) ran at
        // 102 Mbit/s. 1 ms is a backoff, not a poll: the path wakes this channel within
        // microseconds once a ring drains. `ControlWaiting` carried the same trap at 2 us.
        elif progressRetryDue () then 1000
        elif rxMore then 0
        // An open (unsealed) step is deliberately NOT handled here, unlike WaitMs. -1 means
        // "block until a descriptor fires"; returning 1000 because a step is partly filled made
        // an idle session wake at 1 kHz and broke the posted-path wake contract
        // (BridgeTests: a path posted from another thread must wait for a socket, not a timer).
        // Async mode already seals the tail: the round that read the data reports progress,
        // the next round reports none, and F1 flushes there. The sync loop asks WaitMs.
        elif session.ControlWaiting then (if lastRoundSent = 0 then 1000 else 0)
        elif lastRoundSent >= 256 then 0
        else
            let timerUs = session.NextTimerUs()
            if not session.WantsToSend then int timerUs
            elif not pace then int timerUs
            else
                let fl = session.FrameLength
                if groupAllows fl false false || groupAllows fl true false then 0
                else
                    let paceUs = max 1L ((group.TokenWaitNs fl + 999L) / 1000L)
                    if timerUs < 0L then int paceUs else int (min timerUs paceUs)

    /// One line of counters for the log.
    member _.Describe() =
        let tx = session.Tx
        let rx = session.Rx
        let mutable consTx = 0L
        let mutable consAck = 0L
        let mutable ackKnown = true
        let mutable i = 0
        let pathTx = pathTxBuf.Clear()
        let pathTcp = pathTcpBuf.Clear()
        let kernel = KernelTcpTotals()
        let appendKernelPath (id: uint16) (inc: uint32) (written: int64) (info: KernelTcpInfo voption) =
            consTx <- consTx + written
            kernel.Add info
            let acked = match info with ValueSome value -> value.BytesAcked | ValueNone -> -1L
            if acked < 0L then ackKnown <- false
            else consAck <- consAck + acked
            if pathTx.Length > 0 then pathTx.AppendValue(',') |> ignore
            pathTx.AppendValue(int id).AppendValue(':').AppendValue(written) |> ignore
            if acked >= 0L then pathTx.AppendValue('/').AppendValue(acked) |> ignore
            if pathTcp.Length > 0 then pathTcp.AppendValue(',') |> ignore
            pathTcp.AppendValue(int id).AppendValue('@').AppendValue(inc).AppendValue(':') |> ignore
            match info with
            | ValueSome value -> pathTcp.AppendValue(KernelTcpInfo.describePath value) |> ignore
            | ValueNone -> pathTcp.AppendValue('-') |> ignore
        // Stats run every second while `Close` may be draining the set from the Stop thread, so
        // `while i < paths.Count do paths.[i]` can index past the end of a shorter array. One
        // snapshot also keeps the per-path numbers describing the same set.
        let live = paths.ToArray()
        while i < live.Length do
            match live.[i] with
            | :? PathLink as pl ->
                appendKernelPath pl.PathId pl.Incarnation pl.BytesWritten pl.TcpInfo
            | :? AsyncPathLink as ap ->
                appendKernelPath ap.Id ap.Incarnation ap.BytesWritten (ap.TryTcpInfo())
            | _ -> ()
            i <- i + 1
        let now = session.Clock.FreshNs()
        let creditDiag = creditDiagBuf.Clear()
        let peerDiag = peerDiagBuf.Clear()
        let pendDiag = pendDiagBuf.Clear()
        let mutable shown = 0
        let mutable fs = 0
        while fs < 256 && shown < 4 do
            let f = session.Flows.[fs]
            if f.Active then
                if creditDiag.Length > 0 then creditDiag.AppendValue(' ') |> ignore
                creditDiag.AppendValue(fs).AppendValue(':').AppendValue(f.Gen).AppendValue(':')
                    .AppendValue(f.TxOffset).AppendValue('/').AppendValue(f.TxLimit).AppendValue(':')
                    .AppendValue(f.RxDelivered).AppendValue('/').AppendValue(f.Reserve.Count) |> ignore
                if peerDiag.Length > 0 then peerDiag.AppendValue(' ') |> ignore
                // `TxDeliveredReported` is the peer's rx CUSTODY frontier as last reported, so it
                // lags by one FLOW_STATE page and is not its read position. `ageMs` is a LOCAL
                // age of that acceptance (needs no clock agreement with the peer); `-` means no
                // report has been accepted for this generation yet. stale/foreign/regr are
                // cumulative counters, so read their deltas between stats lines.
                peerDiag.AppendValue(fs).AppendValue(':').AppendValue(f.Gen).AppendValue(':')
                    .AppendValue(f.TxDeliveredReported).AppendValue(':')
                    .AppendValue(if f.TxReportNs > 0L then (now - f.TxReportNs) / 1_000_000L else -1L).AppendValue(':')
                    .AppendValue(f.TxReportsStale).AppendValue('/').AppendValue(f.TxReportsForeign).AppendValue('/')
                    .AppendValue(f.TxDeliveredRegressions) |> ignore
                if pendDiag.Length > 0 then pendDiag.AppendValue(' ') |> ignore
                let head = f.PendingHeadOffset
                pendDiag.AppendValue(fs).AppendValue(':').AppendValue(f.Gen).AppendValue(':').AppendValue(f.Pending.Count).AppendValue(':')
                    .AppendValue(if head = System.UInt64.MaxValue then -1L else int64 head) |> ignore
                shown <- shown + 1
            fs <- fs + 1
        let ackRate =
            if kernel.Count = 0 || not ackKnown || statsAck < 0L || consAck < statsAck
               || pathVersion <> statsPathVersion || now <= statsNs then "-"
            else
                (float (consAck - statsAck) * 8000.0 / float (now - statsNs)).ToString("F3", Globalization.CultureInfo.InvariantCulture)
        statsNs <- now
        statsAck <- if ackKnown then consAck else -1L
        statsPathVersion <- pathVersion
        // Capture the rings on their owner. Step IDs are generation identities within
        // tx_direction; the fixed entry cap bounds the diagnostic even with a large window.
        let struct (causeSteps, causeTruncated) = tx.CauseSteps 8
        let rhoControl = tx.RhoControl
        let struct (rxKnownDirect, rxKnownRecovered) = session.WindowKnownCauses
        // In-flight depth in STEPS. `grant_inflight` is the credit the receiver has already
        // granted beyond our acknowledged frontier; `tx_inflight` is what we actually rendered.
        // Read together they separate the two candidate R4 downlink ceilings: a grant-depth cap
        // (grant_inflight ~256 while the design allows 512) from a local producer/queue cap
        // (grant_inflight ~512 but tx_inflight ~256). Without both numbers the bed cannot tell
        // them apart, and each points at a different module.
        let sb = describeBuf.Clear()
        sb.AppendValue("paths=").AppendValue(paths.Count)
          .AppendValue(" active_paths=").AppendValue(min paths.Count (max (min paths.Count minActivePaths) activeTarget))
          .AppendValue(" frames_in=").AppendValue(framesIn).AppendValue(" frames_out=").AppendValue(framesOut) |> ignore
        match session.WindowResidentPayloadBytes with
        | ValueSome(struct (encoderBytes, decoderBytes)) ->
            sb.AppendValue(" win_payload_bytes=").AppendValue(encoderBytes).AppendValue('/').AppendValue(decoderBytes) |> ignore
        | ValueNone -> ()
        match channel with
        | Some rx -> sb.AppendValue(" preopened=").AppendValue(rx.PreOpenedCount) |> ignore
        | None -> ()
        sb.AppendValue(" tx_direction=").AppendValue(if session.Role = Role.Client then "up" else "down")
          .AppendValue(" send_control=").AppendValue(if pace then "group" elif kernel.Count > 0 then "kernel" else "tun")
          .AppendValue(" tx_head=").AppendValue(tx.Head).AppendValue(" peer_ack=").AppendValue(tx.PeerAck).AppendValue(" grant_limit=").AppendValue(tx.GrantLimit)
          .AppendValue(" grant_inflight=").AppendValue(if tx.GrantLimit >= tx.PeerAck then tx.GrantLimit - tx.PeerAck else 0UL)
          .AppendValue(" tx_inflight=").AppendValue(if tx.Head >= tx.PeerAck then tx.Head - tx.PeerAck else 0UL)
          // `grant_inflight` above is the authorised WIDTH (grant_limit - peer_ack): on a settled
          // session it is the span constant (~448 steps) whatever the link is doing, so it can
          // never prove the grant wall was hit. `grant_headroom` is the credit still AHEAD of the
          // send head — 0 is the only evidence of that. `tx_cells_inflight` counts CELLS (packed
          // symbols), so the real step width k is recoverable from it, and `steps_mix` gives the
          // sealed/short/source triple outright. Together they separate "small-step parity tax"
          // from "write gate starving the kernel" without another bed run.
          .AppendValue(" grant_headroom=").AppendValue(if tx.GrantLimit >= tx.Head then tx.GrantLimit - tx.Head else 0UL)
          .AppendValue(" tx_cells_inflight=").AppendValue(if tx.UniqueRendered >= tx.UniqueAcked then tx.UniqueRendered - tx.UniqueAcked else 0L)
          .AppendValue(" steps_mix=").AppendValue(tx.SealedSteps).AppendValue('/').AppendValue(tx.SmallSteps).AppendValue('/').AppendValue(tx.SealedSources)
          .AppendValue(" queued=").AppendValue(tx.Queued).AppendValue(" srtt_ms=").AppendValue(int (tx.SrttNs / 1e6))
          // Decoder health belongs in the one line an operator reads. A row that is neither
          // pending nor idle is the leak that silently turns FEC off once rowsAllocated hits
          // maxRows, and `stale` counts equations Release had to throw away because the
          // decode window fell behind. Both were invisible for three live rounds.
          .AppendValue(" dec_rows=").AppendValue(rx.PendingRows).AppendValue('/').AppendValue(rx.FreeRows)
          .AppendValue('/').AppendValue(rx.RowsAllocated).AppendValue(" dec_stale=").AppendValue(rx.StaleRows)
          .AppendValue(" minrtt_ms=").AppendValue(if tx.HasMinRttNs then string (tx.MinRttNs / 1_000_000L) else "-")
          .AppendValue(" rtt_skipped=").AppendValue(tx.RttSkipped)
          .AppendValue(" rho=").AppendValue(tx.Rho.ToString("F3", Globalization.CultureInfo.InvariantCulture))
          .AppendValue(" cell_loss=").AppendValue(if tx.CellLoss < 0.0 then "-" else tx.CellLoss.ToString("F4", Globalization.CultureInfo.InvariantCulture)) |> ignore
          // Inputs are from the latest window-control round; counters are session-cumulative.
        sb.AppendValue(" rho_ctl=").AppendValue(rhoControl.Rounds).AppendValue(':')
          .AppendValue(rhoControl.Mean.ToString("F4", Globalization.CultureInfo.InvariantCulture)).AppendValue('/')
          .AppendValue(rhoControl.P95.ToString("F4", Globalization.CultureInfo.InvariantCulture)).AppendValue('/')
          .AppendValue(rhoControl.PeerErasure.ToString("F4", Globalization.CultureInfo.InvariantCulture)).AppendValue('/')
          .AppendValue(rhoControl.LossBase.ToString("F4", Globalization.CultureInfo.InvariantCulture)).AppendValue(':')
          .AppendValue(rhoControl.Holes.ToString("F2", Globalization.CultureInfo.InvariantCulture)).AppendValue('/')
          .AppendValue(rhoControl.Reports.ToString("F2", Globalization.CultureInfo.InvariantCulture)).AppendValue(':')
          .AppendValue(rhoControl.Floor.ToString("F4", Globalization.CultureInfo.InvariantCulture)).AppendValue('/')
          .AppendValue(rhoControl.Limit.ToString("F4", Globalization.CultureInfo.InvariantCulture)).AppendValue(':')
          .AppendValue(rhoControl.LastBranch)
          .AppendValue(" rho_branches=").AppendValue(String.Join("/", rhoControl.BranchCounts))
          .AppendValue(" rho_nack=").AppendValue(rhoControl.PreciseLanes).AppendValue('/')
          .AppendValue(rhoControl.OtherLanes).AppendValue('/').AppendValue(rhoControl.UnknownLanes) |> ignore
          // What the reported erasure was made of, cumulative: cells the decoder had to
          // rebuild / cells late by the step clock alone / sources accounted. `cell_loss`
          // above is the peer's report for OUR send direction; these three are OUR receive
          // direction, so a direction that looks lossy while the other does not can be read
          // off one line instead of being guessed at from rho.
        sb.AppendValue(" er_src=").AppendValue(rx.Counters.ErasureRecovered).AppendValue('/').AppendValue(rx.Counters.ErasureLateClock).AppendValue('/').AppendValue(rx.Counters.TimelyDue)
          // What the deadline ledger booked for PENDING REBUILDS and what the controller
          // actually reads. `er_src` above is cumulative reports: a rebuild is counted the
          // moment FEC solves a slot, before the step deadline decides whether any cell was
          // really absent (18.4 % of a lossless run read that way). `er_rebuild=missing/due` is
          // the subset of the 10 ms windows that came from settling those rebuilds — direct
          // arrivals are booked separately by observeTimely and are NOT in this pair, so its
          // ratio is not the window's rate. `er_cancel` counts rebuilds a timely arrival
          // vindicated, and `er_now=mean/p95` is the q16 pair TxHalf receives in this direction:
          // that, not er_rebuild, is the number the controller acted on.
          .AppendValue(" er_rebuild=").AppendValue(rx.Counters.RebuildSettledMissing).AppendValue('/').AppendValue(rx.Counters.RebuildSettledDue)
          .AppendValue(" er_cancel=").AppendValue(rx.Counters.ErasureCancelled)
          .AppendValue(" er_now=").AppendValue(int rx.ErasureQ16).AppendValue('/').AppendValue(int rx.ErasureP95Q16)
          // Shape of the distribution behind `er_now`'s percentile: closed-window candidates,
          // how many of them were thinner than 16 due cells, and the (due, erased) pair of the
          // extreme window. Read this before concluding anything from a saturated p95 — one
          // one-cell window at 1.00 and a wholly-erased 16-cell window print the same number.
          .AppendValue(" er_win=").AppendValue(rx.P95Candidates).AppendValue('/').AppendValue(rx.P95SmallWindows)
          .AppendValue(':').AppendValue(rx.P95PickDue).AppendValue(':').AppendValue(rx.P95PickErased)
          .AppendValue(" boosters=").AppendValue(tx.BoostersSent).AppendValue(" repair_repeats=").AppendValue(tx.RepairRepeats)
          .AppendValue(" spurious_repairs=").AppendValue(tx.SpuriousRepairs)
          .AppendValue(" ctrl=").AppendValue(session.CtrlSent).AppendValue('/').AppendValue(session.CtrlExecuted).AppendValue('/').AppendValue(session.CtrlRejected)
          .AppendValue(" close=").AppendValue(int session.CloseState)
          .AppendValue(" rx_ack=").AppendValue(rx.AckStepLo).AppendValue(" rx_base=").AppendValue(rx.BaseStep)
          .AppendValue(" recovered=").AppendValue(rx.Counters.Recovered)
          .AppendValue(" interactive=").AppendValue(session.InteractiveSources).AppendValue('/').AppendValue(session.Tx.UrgentSteps)
          .AppendValue(" efloor=").AppendValue(rx.EstimateFloor).AppendValue(" efolds=").AppendValue(rx.EstimateFolds)
          .AppendValue(" elast=").AppendValue(rx.LastFoldedExpected).AppendValue('/').AppendValue(rx.LastFoldedReceived).AppendValue('@').AppendValue(rx.LastFoldedStep) |> ignore
        sb.AppendValue(" urgent_full=").AppendValue(session.Tx.UrgentFull).AppendValue(" flows=").AppendValue(bridge.Active)
          .AppendValue(" flowread=").AppendValue(bridge.ReadCalls).AppendValue('/').AppendValue(bridge.ReadBytes).AppendValue('/').AppendValue(bridge.WouldBlock)
          .AppendValue(" opened=").AppendValue(session.Flows.Counters.Opened).AppendValue(" closed=").AppendValue(session.Flows.Counters.Closed)
          .AppendValue(" local_fail=").AppendValue(session.Flows.Counters.LocalFailures)
          .AppendValue(" stale=").AppendValue(session.Flows.Counters.StaleSources)
          // reaped: half-open slots reclaimed after an idle interval. A number that keeps
          // growing while the session is idle means the peer drops connections without a FIN,
          // which used to pin every such slot's C0 of the shared credit pool forever.
          // pool_used/shared_pool: when these meet, a live flow can only be promised C0, and
          // the carrier receive window (and the peer's cwnd) collapses to a few tens of KiB.
          .AppendValue(" reaped=").AppendValue(session.Flows.Reaped)
          .AppendValue(" pool_used=").AppendValue(session.Flows.PoolUsed).AppendValue('/').AppendValue(session.Flows.SharedPool)
          .AppendValue(" flow_state=").AppendValue(session.FlowStatesSent).AppendValue('/').AppendValue(session.FlowStatesRejected)
            .AppendValue(" winack_rej=").AppendValue(session.WinAcksRejected)
          .AppendValue(" flow_credit=").AppendValue(if creditDiag.Length = 0 then "-" else creditDiag.ToString())
          // `flow_pending=<slot>:<gen>:<queued>:<headOffset>` — sources already out of the
          // decoder and queued for this stream, and the oldest offset among them. -1 head means
          // empty. A queue above `RxDelivered` with an empty reserve is a hole, not backpressure.
          .AppendValue(" flow_pending=").AppendValue(if pendDiag.Length = 0 then "-" else pendDiag.ToString())
          // `flow_peer=<slot>:<gen>:<reportedDelivered>:<ageMs>:<stale>/<foreign>/<regr>` — the
          // peer's reported rx-custody frontier and how old that acceptance is on OUR clock.
          // It is a REPORTED offset: it lags one FLOW_STATE page and is not the peer's app read.
          .AppendValue(" flow_peer=").AppendValue(if peerDiag.Length = 0 then "-" else peerDiag.ToString()) |> ignore
        sb.AppendValue(" fills=").AppendValue(tx.FillsSent)
          .AppendValue(" gate1=").AppendValue(gate1Pass).AppendValue('/').AppendValue(gate1Deny)
          .AppendValue(" gate2=").AppendValue(gate2Pass).AppendValue('/').AppendValue(gate2Deny)
          .AppendValue(" gateU=").AppendValue(gateUrgentPass)
          .AppendValue(" beginfail=").AppendValue(beginFail).AppendValue(" producefail=").AppendValue(produceFail)
          .AppendValue(" hskip=").AppendValue(healthSkips)
          .AppendValue(" sealed=").AppendValue(session.Tx.SealedCells).AppendValue(" dropack=").AppendValue(session.Tx.DroppedAcked)
          .AppendValue(" qhigh=").AppendValue(session.Tx.QueueHigh)
          .AppendValue(" srcgate=").AppendValue(
              if session.Tx.FillStepOpen then "-"
              else
                  string (
                      (if session.Tx.FillGrantRoom then 0 else 1)
                      ||| (if session.Tx.FillEncoderRoom then 0 else 2)
                      ||| (if session.Tx.FillQueueRoom then 0 else 4)))
          .AppendValue(" cons_tx_b=").AppendValue(consTx).AppendValue(" cons_ack_b=").AppendValue(if ackKnown then string consAck else "-")
          .AppendValue(" path_tx=").AppendValue(pathTx.ToString()) |> ignore
        if kernel.Count > 0 then
            sb.AppendValue(kernel.Describe()).AppendValue(" kernel_ack_mbit=").AppendValue(ackRate)
              .AppendValue(" kernel_generation=").AppendValue(pathVersion)
              .AppendValue(" kernel_path=").AppendValue(pathTcp.ToString()) |> ignore
        if pace then
            sb.AppendValue(" pace_bw_mbit=").AppendValue((group.Bandwidth * 8000.0).ToString("F1"))
              .AppendValue(" pace_inflight=").AppendValue(max 0L (uniqueOut - tx.UniqueAcked * int64 session.FrameLength))
              .AppendValue(" pace_phase=").AppendValue(group.Phase)
              .AppendValue(" pace_pacing_mbit=").AppendValue((group.PacingRate * 8000.0).ToString("F1"))
              .AppendValue(" pace_full_rounds=").AppendValue(group.FullPipeRounds)
              .AppendValue(" pace_app_rounds=").AppendValue(group.AppLimitedRounds)
              .AppendValue(" pace_repair_kib=").AppendValue(group.RepairBytes / 1024L) |> ignore
        // Widen classification: whether adding paths raised delivered goodput. Testbed
        // readouts; always present so a bed can falsify the verdict without a new logger.
        let classStr =
            match sessionKind with
            | PathKind.Physical -> "Physical"
            | PathKind.Policed -> "Policed"
            | PathKind.Mixed -> "Mixed"
            | _ -> "Unknown"
        let hintStr =
            match widenObserver.Hint with
            | None -> "none"
            | Some true -> "true"
            | Some false -> "false"
        let evStr =
            match widenObserver.Evidence with
            | WidenEvidence.Inconclusive -> "Inconclusive"
            | WidenEvidence.Raised -> "Raised"
            | WidenEvidence.Stalled -> "Stalled"
        sb.AppendValue(" class=").AppendValue(classStr)
          .AppendValue(" hint=").AppendValue(hintStr)
          .AppendValue(" ev=").AppendValue(evStr)
          .AppendValue(" stalls=").AppendValue(widenObserver.StallsInARow)
          .AppendValue(" prob=").AppendValue(if widenObserver.Probation then 1 else 0)
          .AppendValue(" widens=").AppendValue(widenObserver.Widens).AppendValue(" preN=").AppendValue(widenObserver.PreSamples).AppendValue(" postN=").AppendValue(widenObserver.PostSamples).AppendValue(" ophase=").AppendValue(widenObserver.PhaseName) |> ignore
        // DATA seal counts partition into first/retry. Repair first/repeat are a
        // subset of DATA seals; repair-first-data-first is a subset of repair-first.
        // Parity counts equations, not individual source slots. None imply delivery.
        sb.AppendValue(" tx_cause=").AppendValue(tx.DataFirst).AppendValue('/').AppendValue(tx.DataRetry)
          .AppendValue('/').AppendValue(tx.RepairFirst).AppendValue('/').AppendValue(tx.RepairRepeat)
          .AppendValue('/').AppendValue(tx.RepairFirstWasDataFirst).AppendValue('/').AppendValue(tx.ParityInitial)
          .AppendValue(" rx_known=").AppendValue(rxKnownDirect).AppendValue('/').AppendValue(rxKnownRecovered)
          .AppendValue(" tx_cause_steps=") |> ignore
        if causeSteps.Length = 0 then sb.AppendValue('-') |> ignore
        else
            for i = 0 to causeSteps.Length - 1 do
                if i > 0 then sb.AppendValue(',') |> ignore
                let entry = causeSteps.[i]
                sb.AppendValue(entry.Step).AppendValue(':').AppendValue(entry.Used).AppendValue(':')
                  .AppendValue(int entry.FirstDataMask).AppendValue(':').AppendValue(int entry.RepairEverMask)
                  .AppendValue(':').AppendValue(int entry.PeerKnownMask) |> ignore
        sb.AppendValue(" tx_cause_truncated=").AppendValue(if causeTruncated then 1 else 0)
          .AppendValue(" wp=").AppendValue(tx.WindowParityFrames)
          .AppendValue(" wr=").AppendValue(tx.WindowRepairFrames)
          .AppendValue(" wrr=").AppendValue(tx.WindowRepairRepeatFrames) |> ignore
        sb.ToString()

    /// Post an op for the thread that owns `paths`, then wake it.
    ///
    /// Order matters: the counter rises before the enqueue (so a thread that applies ops
    /// between the two still sees work pending and takes the bounded wait instead of a bare
    /// -1), and the wake comes last (so it cannot be consumed before the op is visible).
    member private this.PostPathOp(op: PathOp) =
        System.Threading.Interlocked.Increment(&pathOpsPending) |> ignore
        pathOps.Enqueue op
        match this.WakePathOps with
        | Some wake -> wake ()
        | None -> ()
        // If `Close` has already run, nothing applies ops any more: claim the op here. Exactly
        // one drainer gets it — `ConcurrentQueue.TryDequeue` hands each item to one thread — so
        // a path `Close` already took is not closed twice.
        if System.Threading.Volatile.Read(&closed) <> 0 then this.CloseOrphanOps()

    /// Add a path whose bootstrap is done; frames it already holds come in at once.
    member this.AddPath(link: IPath) =
        if pathOpsInline then this.AddPathNow link
        else this.PostPathOp(PathAdd link)

    /// Atomically replace an existing id when the owner applies this operation.
    member this.ReplacePath(link: IPath) =
        if pathOpsInline then this.ReplacePathNow link |> ignore
        else this.PostPathOp(PathReplace link)

    /// Commit on the session owner; callers must not hold a live foreign owner.
    member this.ReplacePathOnOwner(link: IPath) =
        let owner = System.Threading.Volatile.Read(&ownerThread)
        if owner <> 0 && owner <> Environment.CurrentManagedThreadId && System.Threading.Volatile.Read(&ownerExited) = 0 then
            invalidOp "path replacement must run on the owner"
        this.ReplacePathNow link

    member private this.ReplacePathNow(link: IPath) =
        if System.Threading.Volatile.Read(&closed) <> 0 then
            (try link.Close() with _ -> ())
            false
        elif session.PathState link.PathId = PathCloseState.Closing then
            (try link.Close() with _ -> ())
            false
        else
            let mutable prepared: IPath = link
            let mutable published = false
            try
                link.FrameLength <- session.FrameLength
                let path, ioPath =
                    match io, channel with
                    | Some group, Some rx ->
                        match link with
                        | :? PathLink as pl ->
                            let asyncPath = AsyncPathLink.TakeOver(pl, group, rx, txSlots)
                            asyncPath :> IPath, Some asyncPath
                        | _ -> link, None
                    | _ -> link, None
                prepared <- path
                path.Attach this
                session.NotePathJoined link.PathId |> ignore
                let old = paths.Swap path
                published <- true
                System.Threading.Interlocked.Increment(&pathVersion) |> ignore
                match old with
                | Some victim ->
                    weightedCredits.Remove victim |> ignore
                    pacers.Remove victim.PathId |> ignore
                | None -> ()
                publishIds ()
                match old with
                | Some victim -> (try victim.Close() with _ -> ())
                | None -> ()
                match ioPath, io with
                | Some asyncPath, Some group -> group.Add asyncPath
                | _ -> ()
                if System.Threading.Volatile.Read(&closed) <> 0 then
                    match paths.TakeIf(fun p -> obj.ReferenceEquals(p, path)) with
                    | Some victim ->
                        System.Threading.Interlocked.Increment(&pathVersion) |> ignore
                        publishIds ()
                        weightedCredits.Remove victim |> ignore
                        pacers.Remove victim.PathId |> ignore
                        (try victim.Close() with _ -> ())
                    | None -> ()
                System.Threading.Volatile.Read(&closed) = 0
            with _ ->
                if not published then (try prepared.Close() with _ -> ())
                reraise ()

    member private this.AddPathNow(link: IPath) =
        // After `Close` emptied the set, nothing owns a path added then: it would never be
        // closed nor removed, so its socket leaks and `HasPath` would keep reporting it. Refuse
        // the add and close it here — this is the one place that knows both facts.
        if System.Threading.Volatile.Read(&closed) <> 0 then (try link.Close() with _ -> ())
        else this.AddPathNowOpen link

    /// Add, then recheck the closed flag.
    ///
    /// `Close` raises the flag, takes the snapshot and clears the set, then closes the sockets.
    /// This side publishes the add and only afterwards reads the flag: either `Close` snapshot
    /// includes this path, or this read sees the flag and takes the path back out here. Both
    /// sides read and write a published array, so the recheck needs no barrier trick — it is an
    /// ordinary load that follows the release store of `paths.Add`.
    member private this.AddPathNowOpen(link: IPath) =
        // A JOIN of a path_id whose PATH_CLOSE transaction has ended must clear the
        // session block (spec 6.10a). A path still in Closing is not reusable.
        session.NotePathJoined link.PathId |> ignore
        if session.PathState link.PathId = PathCloseState.Closing then
            // The id is mid-PATH_CLOSE (spec 6.10a): the link may not be attached, but it must
            // not be left ownerless either — no reader, no close, and the peer believes the
            // path is live. Close it here exactly once. The close transaction still owns the
            // id, so this branch deliberately touches no session state.
            (try link.Close() with _ -> ())
        else
            link.FrameLength <- session.FrameLength
            let path, ioPath =
                match io, channel with
                | Some group, Some rx ->
                    match link with
                    | :? PathLink as pl ->
                        let asyncPath = AsyncPathLink.TakeOver(pl, group, rx, txSlots)
                        asyncPath :> IPath, Some asyncPath
                    | _ -> link, None
                | _ -> link, None
            paths.Add path
            System.Threading.Interlocked.Increment(&pathVersion) |> ignore
            publishIds ()
            // Attach drains the bytes already read. Only after that may an IO
            // thread pick the path up and touch its receive buffer.
            path.Attach this
            match ioPath, io with
            | Some asyncPath, Some group -> group.Add asyncPath
            | _ -> ()
            if System.Threading.Volatile.Read(&closed) <> 0 then
                // Take the path out atomically and close it only if this thread actually took it:
                // `Close` may have drained the set and closed it already, and finding an index in
                // one snapshot and removing it in another could delist a *different* path instead.
                match paths.TakeIf(fun p -> obj.ReferenceEquals(p, path)) with
                | Some victim ->
                    System.Threading.Interlocked.Increment(&pathVersion) |> ignore
                    publishIds ()
                    weightedCredits.Remove victim |> ignore
                    pacers.Remove victim.PathId |> ignore
                    (try victim.Close() with _ -> ())
                | None -> ()

    member _.HasPath(pathId: uint16) =
        Array.contains pathId (System.Threading.Volatile.Read(&pathLiveness).Ids)
        || (pathOps |> Seq.exists (function PathAdd p | PathReplace p -> p.PathId = pathId | _ -> false))

    /// Close and drop the path with pathId (replaced by a higher incarnation).
    member this.RemovePath(pathId: uint16) =
        if pathOpsInline then this.RemovePathNow pathId
        else this.PostPathOp(PathRemove pathId)

    member private this.RemovePathNow(pathId: uint16) =
        // After `Close` emptied the set there is nothing this removal could name, and the ops
        // that would apply it are claimed by their own posters.
        if System.Threading.Volatile.Read(&closed) <> 0 then ()
        else this.RemovePathOpen pathId

    member private this.RemovePathOpen(pathId: uint16) =
        // Decide and remove in one step: finding an index, reading `Item i` and removing that
        // index are three snapshots, so a concurrent add/remove could delist a different path
        // than the one about to be closed. Whoever gets the object out of the set is its only
        // owner.
        match paths.TakeIf(fun p -> p.PathId = pathId) with
        | Some victim ->
            System.Threading.Interlocked.Increment(&pathVersion) |> ignore
            publishIds ()
            weightedCredits.Remove victim |> ignore
            pacers.Remove pathId |> ignore
            // Close outside the removal: `Close` may block in the socket. It cannot happen twice
            // — `TakeIf` already took this path out of the published set.
            victim.Close()
        | None -> ()

    /// Apply posted path changes on the thread that owns `paths`.
    member private this.ApplyPathOps() =
        let mutable op = Unchecked.defaultof<PathOp>
        while pathOps.TryDequeue(&op) do
            try
                match op with
                | PathAdd p -> this.AddPathNow p
                | PathReplace p -> this.ReplacePathNow p |> ignore
                | PathRemove id -> this.RemovePathNow id
            finally
                System.Threading.Interlocked.Decrement(&pathOpsPending) |> ignore

    /// Close ops that will never be applied because the carrier is closed.
    ///
    /// `Close` and `PostPathOp` both call this, from their own threads. `ConcurrentQueue.TryDequeue`
    /// hands every op to exactly one drainer, so each `PathAdd` is closed exactly once and a
    /// `PathRemove` needs nothing. The counter is only a busy-wait hint after closure, so a
    /// transient negative is clamped rather than propagated into `PathOpsPending`.
    member private this.CloseOrphanOps() =
        let mutable op = Unchecked.defaultof<PathOp>
        while pathOps.TryDequeue(&op) do
            match op with
            | PathAdd p | PathReplace p -> (try p.Close() with _ -> ())
            | PathRemove _ -> ()
            if System.Threading.Interlocked.Decrement(&pathOpsPending) < 0 then
                System.Threading.Interlocked.Exchange(&pathOpsPending, 0) |> ignore

    /// Record that the owning loop has returned (called by the loop itself).
    member _.NoteOwnerExit() = System.Threading.Volatile.Write(&ownerExited, 1)

    /// Record this thread as the owner of `paths` (first caller wins; a stopped loop never
    /// migrates to a new thread).
    member _.NoteOwnerThread() =
        if System.Threading.Volatile.Read(&ownerThread) = 0 then
            System.Threading.Interlocked.CompareExchange(&ownerThread, Environment.CurrentManagedThreadId, 0)
            |> ignore

    /// True once a close has been asked for and not yet performed.
    member _.CloseRequested = System.Threading.Volatile.Read(&closed) <> 0

    /// Ask for the close from any thread; returns at once.
    ///
    /// The owner loop performs it at the top of its next round (`ApplyPendingClose`), where no
    /// frame is in flight. A caller that has already joined that loop may close inline instead.
    member this.RequestClose() =
        System.Threading.Interlocked.Exchange(&closed, 1) |> ignore
        System.Threading.Volatile.Write(&closePending, 1)
        match this.WakePathOps with
        | Some wake -> wake ()
        | None -> ()

    /// Owner-thread hook: perform a close that another thread asked for.
    member this.ApplyPendingClose() =
        if System.Threading.Volatile.Read(&closed) <> 0
           && System.Threading.Interlocked.Exchange(&closePending, 0) = 1 then
            this.CloseNow()

    /// Close every path and local socket.
    ///
    /// OWNERSHIP: call from the thread that owns `paths` (`Watch`/`Service`), or after that
    /// thread has provably exited. From any other thread use `RequestClose` — this method then
    /// degrades to a request rather than releasing buffers under a live frame.
    member this.Close() =
        let owner = System.Threading.Volatile.Read(&ownerThread)
        if owner <> 0
           && owner <> Environment.CurrentManagedThreadId
           && System.Threading.Volatile.Read(&ownerExited) = 0 then
            this.RequestClose()
        else
            System.Threading.Volatile.Write(&closePending, 0)
            this.CloseNow()

    member this.Watch(poller: Poller) =
        this.NoteOwnerThread()
        this.ApplyPendingClose()
        this.ApplyPathOps()
        let sending =
            if not pace then session.WantsToSend
            elif session.ControlWaiting then true
            elif not session.WantsToSend then false
            else
                let fl = session.FrameLength
                let now = session.Clock.NowNs()
                group.Service(now)
                feedWiden now
                groupAllows fl false false || groupAllows fl true false
        // Index a snapshot rather than `for link in paths`: a `for` over the published set binds
        // the struct enumerator, and if the compiler ever falls back to the boxed interface the
        // round loop would allocate — `BridgeTests` asserts zero bytes per round once warm, and
        // that assertion is the guard against per-frame garbage.
        let live = paths.ToArray()
        let mutable pi = 0
        while pi < live.Length do
            live.[pi].Watch(poller, sending)
            pi <- pi + 1
        // A local socket is level-triggered: while it holds bytes the session cannot accept,
        // arming EPOLLIN makes `epoll_wait` return immediately on every round, so the 1 ms
        // backpressure wait in `WaitUs` never applies and the loop runs at the ring's wake rate.
        // That is where the live 4.65 M gate denials against 60 k frames came from.
        //
        // Suppress the read interest exactly when a read could not be accepted anyway, asked of
        // the sender's live admission state rather than of a flag written by an earlier round
        // (that flag went stale whenever a short step was sealed between the two). Liveness is
        // preserved: `backpressure` implies `progressRetryDue ()`, so `WaitUs` returns 1 ms as a
        // backoff, and a draining ring wakes this channel directly through `FlushTxWake`/`Wake`.
        let backpressure =
            io.IsSome && channel.IsSome && paths.Count > 0 && progressRetryDue ()
        let pathless = paths.Count = 0
        let suppressBulkRead = pathless || (backpressure && not session.Tx.CanFill)
        let suppressInteractiveRead = pathless || (backpressure && not session.Tx.CanFillUrgent)
        // Arm the local sockets unless a read would be refused this instant. This is narrower
        // than the old `not CanFill` rule that starved a download to 1.5 Mbit/s: suppression
        // additionally requires `progressRetryDue ()`, i.e. the previous round put nothing on
        // the wire. A round that is still sending keeps every socket armed, so intake never
        // stops while the pipe is moving; only a genuinely blocked sender pauses reads, and it
        // resumes on the ACK/`FlushTxWake` wake or the next 1 ms backoff.
        let armed = bridge.Armed
        let mutable slot = armed.NextUp -1
        while slot >= 0 do
            slotVisits <- slotVisits + 1L
            match bridge.Local slot with
            | null -> ()
            | s ->
                let suppressed =
                    if session.IsInteractive slot then suppressInteractiveRead
                    else suppressBulkRead
                if not suppressed then poller.WatchRead s
            slot <- armed.NextUp slot
        let writers = bridge.Writers
        let mutable slot = writers.NextUp -1
        while slot >= 0 do
            slotVisits <- slotVisits + 1L
            match bridge.Local slot with
            | null -> ()
            | s -> poller.WatchWrite s
            slot <- writers.NextUp slot

    /// Handle what the last wait reported, then send.
    member this.Service(poller: Poller) =
        this.NoteOwnerThread()
        this.ApplyPendingClose()
        // One snapshot for the whole round. `let n = paths.Count` followed by `paths.[i]` is a
        // count from one array and an index into another: `Close` (Stop thread) drains the set and
        // `PathRefresher` removes paths, so the second read can be past the end — and an exception
        // here escapes into the coordinator loop and ends the session.
        let live = paths.ToArray()
        let n = live.Length
        let mutable rxBudget = 256
        let mutable more = false
        if n > 0 then
            let start = rxNext % n
            let mutable j = 0
            while j < n do
                let link = live.[(start + j) % n]
                match link with
                | :? PathLink as pl ->
                    if rxBudget > 0 then
                        if pl.ReceiveBudgeted(poller, &rxBudget) then more <- true
                    elif pl.HasBufferedFrame || poller.IsReadable pl.Socket then
                        more <- true
                | _ -> link.Receive poller
                j <- j + 1
            rxNext <- (start + 1) % n
        rxMore <- more
        let nowNs = session.Clock.NowNs()
        if nowNs - lastHalfOpenProbeNs >= 1_000_000_000L then
            lastHalfOpenProbeNs <- nowNs
            for link in paths do
                match link with
                | :? PathLink as pl -> pl.CheckAlive() |> ignore
                | _ -> ()
        prune ()
        refreshHealthAndRank nowNs
        // Reserved custody drains only through `Flows.Pump`, which no socket event reaches for
        // a slot whose reserve is non-empty (such a slot is not in `bridge.Writers`). Pump it
        // here, before writes: otherwise a reserve that filled during a slow read blocks the
        // peer's credit and the data plane stalls with the control plane still alive.
        if session.HasFlowReserve then session.PumpReserved()
        // A FIN whose staging failed on a full window is retried here, like the reset queue.
        // Without it the EOF is consumed and the close is lost, leaving a half-open flow that
        // holds its slot and its C0 of the shared pool until the idle reaper collects it.
        bridge.FlushPendingCloses()
        let writers = bridge.Writers
        let mutable slot = writers.NextUp -1
        while slot >= 0 do
            slotVisits <- slotVisits + 1L
            match bridge.Local slot with
            | null -> ()
            | s -> if poller.IsWritable s then bridge.OnWritable slot
            slot <- writers.NextUp slot
        // Deliveries staged while the RxChannel was drained go out now.
        bridge.Flush()
        bridge.Settle()
        // Keep one frame budget across intake passes. Do not seal a short step until
        // intake stops: a shallow queue can otherwise fragment every bulk step.
        hot.Clear()
        let mutable remaining = 256
        let mutable totalSent = 0
        let mutable passes = 0
        // The last path can die between Watch and Service. Drain received
        // bytes above, but leave new bytes on their original local sockets.
        let mutable progress = paths.Count > 0
        if pace then
            primeSample ()
            let now = session.Clock.NowNs()
            group.Service(now)
            feedWiden now
        let mutable backlogNoted = false
        while remaining > 0 && passes < 64 && progress do
            let before = bridge.ReadBytes
            // Interactive flows read before bulk input in every pass.
            readPass poller true
            // A interactive byte that just arrived must not sit in a half-filled urgent step
            // behind a 256-frame bulk batch (~260 ms of line time at R4): seal it now so the
            // very next writeRound carries it. Zero cost when no interactive byte was read.
            if bridge.ReadBytes > before then session.FlushInteractive()
            readPass poller false
            session.FlushPendingResets()
            if passes = 0 then session.Tick()
            let backlog = session.Tx.Queued
            if backlog > 0 then backlogSeenInWindow <- true
            if pace && not backlogNoted && backlog >= RateGroup.BacklogFrames then
                group.NoteBacklog()
                backlogNoted <- true
            let sent = writeRound remaining
            remaining <- remaining - sent
            totalSent <- totalSent + sent
            progress <- bridge.ReadBytes > before || sent > 0
            passes <- passes + 1
        // A short tail and a pending EOF must not depend on a future socket event.
        bridge.FlushPendingCloses()
        // Seal a partly filled step ONLY when input really stopped. The old unconditional Flush
        // also ran when the frame budget ran out while data still waited, which cut every bulk
        // step short: a short step pays SmallStep.parities' fixed 5 % table (44-200 % overhead at
        // k <= 16) where a full step pays only rho's share (13-19 %). A retained half step is
        // resumed by the next readPass (`CanFill` includes `filled > 0`), and the next round
        // arrives within 1 ms while data is pending (WaitMs), so the tail cannot strand.
        let openBeforeFlush = session.Tx.OpenStepCells
        if not progress || not (session.WantsToSend || session.ControlWaiting || session.RepairWaiting) then
            session.Flush()
        // Only when the loop stopped with work still behind it: a spent pass count (progress is
        // still true), pending control/repair output, or a tail step the Flush above just sealed.
        // When it stopped because nothing was read and nothing was sent, every gate answer would
        // be the one the loop just received, so an extra round doubled the denial count and the
        // probe storm for no delivery at all.
        if remaining > 0
           && (progress
               || session.Tx.OpenStepCells < openBeforeFlush
               || session.ControlWaiting
               || session.RepairWaiting) then
            let backlog = session.Tx.Queued
            if backlog > 0 then backlogSeenInWindow <- true
            if pace && not backlogNoted && backlog >= RateGroup.BacklogFrames then
                group.NoteBacklog()
            let sent = writeRound remaining
            totalSent <- totalSent + sent
        lastRoundSent <- totalSent
        bridge.Flush()
        bridge.Settle()
        // Publish the final queue after bridge work, even when no write budget remains.
        publishPathBacklog () |> ignore
        prune ()

    /// Close every path and local socket.
    ///
    /// Order, and why: raise `closed`, then take the snapshot and clear it, publish the empty
    /// id set, and only then close the sockets. A concurrent `AddPath` either landed before the
    /// snapshot (so it is in it and closed here) or observes `closed` and closes its own path.
    /// Clearing before closing keeps a late add from being both listed and closed twice, and the
    /// snapshot is a plain array, so no reader is enumerating a collection that is being changed.
    member this.CloseNow() =
        // Exactly once, even if two threads both believe they may close.
        //
        // The owner loop performs a requested close on its way out, and a caller that has
        // observed the owner's exit may close inline; both can reach here for the same carrier.
        // `DrainAll` already hands each path to one thread, but the rest of the body is not
        // idempotent (`bridge.CloseAll`, the orphan sweep, the id publish), and running it twice
        // concurrently would close the local sockets twice. One exchange makes the whole body the
        // body of a single event.
        if System.Threading.Interlocked.Exchange(&closeDone, 1) = 1 then ()
        else this.CloseEverything()

    /// The body of the one close. Reached from exactly one thread (see `CloseNow`).
    member private this.CloseEverything() =
        System.Threading.Interlocked.Exchange(&closed, 1) |> ignore
        // Take the whole set atomically. A snapshot followed by `Clear` would let a concurrent
        // add land inside the snapshot (so this thread closes it) *and* survive the clear (so
        // `AddPathNowOpen`'s recheck finds it and closes it too) — a double close on one socket.
        // After `DrainAll` each path has exactly one owner: whoever took it.
        let closing = paths.DrainAll()
        weightedCredits.Clear()
        System.Threading.Interlocked.Increment(&pathVersion) |> ignore
        publishIds ()
        for link in closing do
            (try link.Close() with _ -> ())
        this.CloseOrphanOps()
        bridge.CloseAll()

    interface IPathOwner with
        member _.OnFrame(path, frame) =
            framesIn <- framesIn + 1L
            session.OnFrame(path, frame)
        member _.Frontier = session.Frontier
        member _.ProduceFill(path, frame) = session.ProduceFill(path, frame)
        member _.Fail(reason) = session.Fail reason
