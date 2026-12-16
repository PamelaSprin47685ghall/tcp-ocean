/// Rolling refresh of client carrier paths.
///
/// Long-lived carrier TCP connections lose throughput: on the live CN-JP link a
/// session's download fell 26 -> 5 Mbit/s over a few minutes of transfers while a
/// fresh session beside it kept 20+, and reconnecting the old session's sockets
/// (same session, new TCP connections) restored it at once. The state that decays is
/// per TCP connection (the server's BBR sockets leave STARTUP for a ProbeBW whose
/// bandwidth estimate, taken under ~20 % loss, keeps shrinking), so the cure is to
/// keep every connection young: re-JOIN the oldest path ids with a higher
/// incarnation, a few at a time. The server replaces the path on accept (spec
/// 6.5.7.4 rule 6), so the new connection is up before the old one is closed, and
/// the session's repair recovers any cell that was in flight on the old one.
///
/// Like PathPool this type holds no socket and starts no thread: the session thread
/// owns it, asks which ids to refresh, runs the JOINs, and reports results back.
namespace Tbt.Carrier

open System.Collections.Generic

[<Sealed>]
type PathRefresher(maxAgeNs: int64, perTick: int, perTickIdle: int, tickNs: int64, maxInFlight: int, retryNs: int64) =
    let joinedAt = Dictionary<uint16, int64>()
    /// When each id is due for refresh: joinedAt + maxAge scaled by a per-join jitter.
    let dueAt = Dictionary<uint16, int64>()
    let mutable jitter = 0.0
    let mutable rng = System.Random(0x7b7)
    let ageFor () =
        if jitter <= 0.0 then maxAgeNs
        else int64 (float maxAgeNs * (1.0 - jitter + 2.0 * jitter * rng.NextDouble()))
    let inFlight = HashSet<uint16>()
    /// Consecutive samples of a mature path whose delivered rate stayed below one
    /// third of the healthy median while it still had a backlog. A single RTT spike
    /// must not kill a path; a carrier policer that stays slow must be replaced.
    let slowStreak = Dictionary<uint16, int>()
    /// Last TCP_INFO sample timestamp counted per id. A cached snapshot reread on
    /// a later tick carries the same SampledNs and is not new evidence.
    let slowSeen = Dictionary<uint16, int64>()
    let slowZombieSamples = 3
    let mutable lastTickNs = 0L
    let mutable lastRotateNs = 0L
    let mutable started = 0L
    let mutable replaced = 0L
    let mutable failed = 0L

    /// Off when maxAgeNs <= 0 or perTick <= 0.
    member _.Enabled = maxAgeNs > 0L && (perTick > 0 || perTickIdle > 0)
    member _.InFlight = inFlight.Count
    member _.StartedCount = started
    member _.ReplacedCount = replaced
    member _.FailedCount = failed

    /// Spread of the refresh age, 0..0.9: each join is refreshed after maxAge * U(1-j, 1+j).
    /// Without it a new session's 256 paths all reach maxAge in the same second and
    /// the refresh runs as one wave (bench: refresh-only sessions were slowest in
    /// their first minutes). Default 0 keeps the fixed age.
    member _.Jitter
        with get () = jitter
        and set (v: float) = jitter <- max 0.0 (min 0.9 v)
    member _.Seed(seed: int) = rng <- System.Random(seed)

    /// A path id got a new connection (first JOIN, rebuild or refresh).
    member _.NoteJoined(id: uint16, nowNs: int64) =
        inFlight.Remove id |> ignore
        slowStreak.Remove id |> ignore
        joinedAt.[id] <- nowNs
        dueAt.[id] <- nowNs + ageFor ()

    /// The id has no connection any more (the pool rebuilds it, which NoteJoined records).
    member _.NoteLost(id: uint16) =
        joinedAt.Remove id |> ignore
        dueAt.Remove id |> ignore
        slowStreak.Remove id |> ignore
        slowSeen.Remove id |> ignore

    /// Ids to re-JOIN now: present, not already refreshing, older than maxAge, oldest
    /// first; at most perTick per tick (perTickIdle while the session is idle) and
    /// maxInFlight at once. `ready` is false until the pool is complete, so a refresh
    /// never competes with building the pool. Bench: refreshing at full rate during a
    /// bulk transfer cost repairs (JOIN replies queue behind bulk for 6-11 s and the
    /// server closes the old connection at accept), so most of the work runs idle.
    member this.Due(nowNs: int64, present: IEnumerable<uint16>, ready: bool, idle: bool) : uint16[] =
        if not this.Enabled || not ready || nowNs - lastTickNs < tickNs then Array.empty
        else
            lastTickNs <- nowNs
            let room = min (if idle then max perTick perTickIdle else perTick) (maxInFlight - inFlight.Count)
            if room <= 0 then Array.empty
            else
                let cands = ResizeArray<struct (int64 * uint16)>()
                for id in present do
                    if not (inFlight.Contains id) then
                        match dueAt.TryGetValue id with
                        | true, due when nowNs >= due -> cands.Add(struct (due, id))
                        | true, _ -> ()
                        | _ -> // first sight: age from now
                            joinedAt.[id] <- nowNs
                            dueAt.[id] <- nowNs + ageFor ()
                cands.Sort(fun (struct (a, x)) (struct (b, y)) -> if a <> b then compare a b else compare x y)
                let n = min room cands.Count
                let out = Array.init n (fun i -> let struct (_, id) = cands.[i] in id)
                for id in out do inFlight.Add id |> ignore
                started <- started + int64 n
                out

    /// Health-targeted refresh for active sessions:
    /// - Idle sessions do ZERO refreshes (no idle allocation, no CLOSE-WAIT churn).
    /// - Under load, healthy fast paths are NEVER killed merely because they aged.
    /// - Only aged paths showing genuine degradation (TCP_CA_Loss, extreme loss >= 45 %,
    ///   or delivery rate collapsed below 1/4 of healthy peers while having unsent demand)
    ///   are refreshed, worst first.
    member this.DueDegraded(nowNs: int64, paths: struct (uint16 * PathHealth)[], ready: bool, idle: bool) : uint16[] =
        if not this.Enabled || not ready || idle then
            slowStreak.Clear()
            Array.empty
        elif nowNs - lastTickNs < tickNs then Array.empty
        else
            lastTickNs <- nowNs
            let room = min perTick (maxInFlight - inFlight.Count)
            if paths.Length = 0 then Array.empty
            else
                // Compute median positive delivery rate among valid peers.
                let rates = ResizeArray<int64>(paths.Length)
                for i in 0 .. paths.Length - 1 do
                    let struct (_, h) = paths.[i]
                    if h.Valid && h.RateValid && h.DeliveryRate > 0L then rates.Add h.DeliveryRate
                let medRate =
                    if rates.Count < 3 then 0L
                    else
                        rates.Sort()
                        rates.[rates.Count / 2]
                // Ids that left the path set must not keep bookkeeping alive.
                if slowSeen.Count > paths.Length then
                    let live = HashSet<uint16>()
                    for i in 0 .. paths.Length - 1 do
                        let struct (id, _) = paths.[i]
                        live.Add id |> ignore
                    let gone = ResizeArray<uint16>()
                    for k in slowSeen.Keys do
                        if not (live.Contains k) then gone.Add k
                    for k in gone do slowSeen.Remove k |> ignore
                // A full refresh budget prevents admission, not observation.
                let mutable cands = ValueNone
                for i in 0 .. paths.Length - 1 do
                    let struct (id, h) = paths.[i]
                    if not (inFlight.Contains id) then
                        match dueAt.TryGetValue id with
                        | true, due when nowNs >= due ->
                            let demand = h.NotSentBytes > 0 || h.UnackedBytes > 0u
                            // Zero delivery with a backlog is invisible to the positive-rate
                            // test below. Require a positive peer median so a shared stall
                            // (every path at 0) does not refresh the whole set. Require an
                            // RTT sample so "not yet measured" is not treated as dead.
                            let stalled =
                                medRate > 0L && h.DeliveryRate = 0L && demand && h.RttUs > 0u
                            // A clean path is not collapsed because one 5 s sample fell below
                            // the peer median: a policer holds a mature path low with no loss,
                            // and replacing its 5-tuple resets cwnd, minRtt and repair state
                            // mid-transfer. The slow streak below still replaces a path that
                            // stays slow on repeated samples.
                            let clean = h.RetransRate < 0.05 && h.CaState < 4uy
                            // Stale rate evidence cannot evict a path: a copied-forward
                            // kernel value is not proof the path is slow now.
                            let collapsedRate =
                                medRate > 0L && h.RateValid && h.DeliveryRate > 0L
                                && h.DeliveryRate * 4L < medRate && demand && not clean
                            // A carrier policer can hold a mature path at a low positive
                            // rate with no loss. Grace after repeated samples only; one
                            // transient jitter cannot evict a path.
                            let slowNow =
                                h.Valid && h.RateValid && medRate > 0L && h.DeliveryRate > 0L
                                && h.DeliveryRate < medRate / 3L && demand && h.RttUs > 0u
                            // Only a newer sample is evidence: a cached snapshot repeated on
                            // a later tick must neither advance nor reset the streak.
                            let fresh =
                                h.SampledNs > 0L
                                && (match slowSeen.TryGetValue id with
                                    | true, seen -> h.SampledNs > seen
                                    | _ -> true)
                            if fresh then slowSeen.[id] <- h.SampledNs
                            let prior =
                                match slowStreak.TryGetValue id with
                                | true, n -> n
                                | _ -> 0
                            let streak =
                                if not fresh then prior
                                elif slowNow then min slowZombieSamples (prior + 1)
                                else 0
                            if streak = 0 then slowStreak.Remove id |> ignore
                            else slowStreak.[id] <- streak
                            let zombie =
                                slowNow && not collapsedRate && streak >= slowZombieSamples
                            let degraded =
                                h.Valid
                                && (h.CaState >= 4uy
                                    || h.RetransRate >= 0.45
                                    || stalled
                                    || collapsedRate
                                    || zombie)
                            if room > 0 && degraded then
                                // Lower severity score goes first: Loss, then zero-rate
                                // backlog, then high-retrans, then collapsed/zombie slow rate.
                                let severity =
                                    if h.CaState >= 4uy then 0L
                                    elif stalled then 500_000L
                                    elif h.RetransRate >= 0.45 then 1_000_000L - int64 (h.RetransRate * 1000.0)
                                    else 2_000_000L + h.DeliveryRate
                                let items =
                                    match cands with
                                    | ValueSome items -> items
                                    | ValueNone ->
                                        let items = ResizeArray<struct (int64 * uint16)>()
                                        cands <- ValueSome items
                                        items
                                items.Add(struct (severity, id))
                        | true, _ ->
                            // Fast-evict a freshly joined path that immediately blackholes in
                            // TCP_CA_Loss with zero delivery and unacked bytes, instead of
                            // sitting dead for 30 s until TCP_USER_TIMEOUT kills it.
                            if room > 0 && h.Valid && h.CaState >= 4uy && h.UnackedBytes > 0u && h.DeliveryRate = 0L then
                                let age =
                                    match joinedAt.TryGetValue id with
                                    | true, j -> nowNs - j
                                    | _ -> 0L
                                if (medRate > 0L && age >= 4_000_000_000L) || age >= 8_000_000_000L then
                                    let items =
                                        match cands with
                                        | ValueSome items -> items
                                        | ValueNone ->
                                            let items = ResizeArray<struct (int64 * uint16)>()
                                            cands <- ValueSome items
                                            items
                                    items.Add(struct (0L, id))
                        | _ when room > 0 ->
                            joinedAt.[id] <- nowNs
                            dueAt.[id] <- nowNs + ageFor ()
                        | _ -> ()
                match cands with
                | ValueNone -> Array.empty
                | ValueSome items ->
                    items.Sort(fun (struct (a, x)) (struct (b, y)) -> if a <> b then compare a b else compare x y)
                    let n = min room items.Count
                    let out = Array.init n (fun i -> let struct (_, id) = items.[i] in id)
                    for id in out do inFlight.Add id |> ignore
                    started <- started + int64 n
                    out

    /// Absolute plateau, not "slower than the median". A mature path that keeps a
    /// low retransmission rate and a positive delivery rate is a policer candidate
    /// even when every peer sits on the same ceiling. `cv` is the coefficient of
    /// variation of that path's own recent samples; a negative cv means "not enough
    /// samples", which is not a plateau.
    static member IsPlateau(h: PathHealth, cv: float) =
        h.Valid && h.RateValid && h.DeliveryRate > 0L && h.RetransRate < 0.05 && h.CaState < 4uy
        && h.RttUs > 0u && cv >= 0.0 && cv <= 0.25
        && (h.NotSentBytes > 0 || h.UnackedBytes > 0u)

    /// The tick gate due rotation (and only rotation) obeys, exposed so a caller
    /// can skip building its inputs on the passes that cannot rotate. Building
    /// them means PlateauIds, which scans every path; doing that on every housekeeping
    /// pass bought a decision that cannot change more than once per tick.
    member this.RotationDue(nowNs: int64) =
        this.Enabled && nowNs - lastRotateNs >= tickNs

    /// Under load, replace a few tuples on a clock even when none is an outlier.
    /// A uniform policer never produces a median outlier, and a fresh 5-tuple often
    /// gets a short burst the old one has already lost. Idle sessions still return
    /// nothing: rotation is not a reason to churn a quiet session.
    /// `plateau` ids are refreshed first. When allowed, remaining room goes to the oldest due ids.
    member this.DueRotation(nowNs: int64, paths: struct (uint16 * PathHealth)[], plateau: uint16[],
                            ready: bool, idle: bool, rotateNs: int64, ?allowAgeFallback: bool) : uint16[] =
        if not this.Enabled || not ready || idle || rotateNs <= 0L then Array.empty
        elif nowNs - lastRotateNs < tickNs then Array.empty
        else
            lastRotateNs <- nowNs
            let room = min perTick (maxInFlight - inFlight.Count)
            if room <= 0 then Array.empty
            else
                let picked = ResizeArray<uint16>(room)
                for id in plateau do
                    if picked.Count < room && not (inFlight.Contains id) then
                        let present = paths |> Array.exists (fun struct (pathId, _) -> pathId = id)
                        match joinedAt.TryGetValue id, dueAt.TryGetValue id with
                        | (true, at), (true, due) when present && nowNs >= due && nowNs - at >= rotateNs ->
                            picked.Add id
                        | _ -> ()
                if defaultArg allowAgeFallback true && picked.Count < room then
                    let oldest = ResizeArray<struct (int64 * uint16)>()
                    for i in 0 .. paths.Length - 1 do
                        let struct (id, _) = paths.[i]
                        if not (inFlight.Contains id) && not (picked.Contains id) then
                            match joinedAt.TryGetValue id, dueAt.TryGetValue id with
                            | (true, at), (true, due) when nowNs >= due && nowNs - at >= rotateNs ->
                                oldest.Add(struct (at, id))
                            | _ -> ()
                    oldest.Sort(fun (struct (a, x)) (struct (b, y)) ->
                        if a <> b then compare a b else compare x y)
                    let n = min (room - picked.Count) oldest.Count
                    for i in 0 .. n - 1 do
                        let struct (_, id) = oldest.[i]
                        picked.Add id
                if picked.Count = 0 then Array.empty
                else
                    for id in picked do inFlight.Add id |> ignore
                    started <- started + int64 picked.Count
                    picked.ToArray()

    /// The refresh JOIN for id succeeded and the new connection replaces the old.
    member this.OnReplaced(id: uint16, nowNs: int64) =
        replaced <- replaced + 1L
        this.NoteJoined(id, nowNs)

    /// The refresh JOIN failed; the old connection stays. Try this id again after retryNs.
    member _.OnFailed(id: uint16, nowNs: int64) =
        failed <- failed + 1L
        inFlight.Remove id |> ignore
        slowStreak.Remove id |> ignore
        joinedAt.[id] <- nowNs - maxAgeNs + retryNs
        dueAt.[id] <- nowNs + retryNs

/// Client exit rule for an empty path list. The handshake session may be dead
/// (exit so the service manager starts a fresh one), or paths are still on their
/// way: the initial JOINs right after the handshake, or rejoins after a mass reset
/// (the server keeps the session --no-path-grace-s). Exiting while JOINs are in
/// flight threw away a live session 3 s after "session up" (bench fr13 ERRs).
/// Why the empty-path watch wants to exit. The rules differ in what they say
/// afterwards: no JOIN activity for exitNs means nothing was being attempted,
/// while the cap means attempts were in flight but never landed. Only the
/// terminal log line depends on the distinction.
[<Struct>]
type NoPathExitReason =
    | NoneYet
    | NoJoinsIdleExpired
    | AbsoluteCapReached

/// Exit after exitNs with no path and no JOIN in flight, or after capNs with no path.
[<Sealed>]
type NoPathWatch(exitNs: int64, capNs: int64) =
    let mutable watching = false
    let mutable since = 0L
    let mutable lastBusy = 0L
    /// One state transition for both faces below, so one observation can never
    /// advance the watch twice.
    member private _.Step(nowNs: int64, noPath: bool, joinsInFlight: int) =
        if not noPath then
            watching <- false
            NoPathExitReason.NoneYet
        else
            if not watching then
                watching <- true
                since <- nowNs
                lastBusy <- nowNs
            if joinsInFlight > 0 then lastBusy <- nowNs
            // Cap first when both rules close on one call. The label is not a
            // cause: the cap is a time limit and says nothing about whether an
            // attempt was in flight, and the idle rule only says this watch saw
            // no attempt activity - neither explains why the paths went away.
            if capNs > 0L && nowNs - since >= capNs then NoPathExitReason.AbsoluteCapReached
            elif nowNs - lastBusy >= exitNs then NoPathExitReason.NoJoinsIdleExpired
            else NoPathExitReason.NoneYet
    /// Call on every housekeeping pass; true when the client should exit.
    member this.ShouldExit(nowNs: int64, noPath: bool, joinsInFlight: int) =
        this.Step(nowNs, noPath, joinsInFlight) <> NoPathExitReason.NoneYet
    /// The same transition, keeping the reason for the exit log.
    member this.Evaluate(nowNs: int64, noPath: bool, joinsInFlight: int) : NoPathExitReason =
        this.Step(nowNs, noPath, joinsInFlight)
    /// True while the list is empty (the caller keeps a timer wake running).
    member _.Watching = watching

/// Rolling congestion-control re-init plan for carrier sockets (no reconnect):
/// toggling TCP_CONGESTION re-runs the module's init, so BBR restarts in STARTUP.
/// Each socket is nudged at most once per periodNs, spread evenly over ticks;
/// pick "oldest" (longest since nudge/first seen) or "worst" (lowest score first).
[<Sealed>]
type CcNudgePlan<'k when 'k: not struct and 'k: not null and 'k: equality>(periodNs: int64, tickNs: int64, worst: bool) =
    let last = System.Collections.Generic.Dictionary<'k, int64>(HashIdentity.Reference)
    let mutable lastTick = 0L
    let mutable nudged = 0L
    member _.Enabled = periodNs > 0L
    member _.Nudged = nudged
    member _.Due(nowNs: int64, keys: 'k[], score: 'k -> int64) : 'k[] =
        if periodNs <= 0L || nowNs - lastTick < tickNs then Array.empty
        else
            lastTick <- nowNs
            let present = System.Collections.Generic.HashSet<'k>(keys, HashIdentity.Reference)
            for k in Seq.toArray last.Keys do
                if not (present.Contains k) then last.Remove k |> ignore
            for k in keys do
                if not (last.ContainsKey k) then last.[k] <- nowNs
            let per = int ((int64 keys.Length * tickNs + periodNs - 1L) / periodNs)
            let eligible = ResizeArray<'k>()
            for k in keys do
                if nowNs - last.[k] >= periodNs then eligible.Add k
            if eligible.Count = 0 || per <= 0 then Array.empty
            else
                // Precompute each key's score ONCE instead of inside Array.sortBy's comparator
                // (calling getsockopt per comparison caused ~2048 syscalls/s on 256 paths).
                let scored =
                    Array.init eligible.Count (fun i ->
                        let k = eligible.[i]
                        let s = if worst then score k else 0L
                        struct (s, last.[k], k))
                System.Array.Sort(scored, System.Comparison(fun (struct (sa, la, _)) (struct (sb, lb, _)) ->
                    let c = compare sa sb
                    if c <> 0 then c else compare la lb))
                let n = min per scored.Length
                let pick = Array.init n (fun i -> let struct (_, _, k) = scored.[i] in k)
                for k in pick do last.[k] <- nowNs
                nudged <- nudged + int64 pick.Length
                pick

    /// Health-targeted CC nudge using cached PathHealth snapshots (zero getsockopt).
    /// Idle sessions nudge nothing; active sessions only re-init sockets that have
    /// genuinely collapsed below healthy peers or stalled in Loss, never healthy fast paths.
    member _.DueDegraded(nowNs: int64, items: struct ('k * PathHealth)[], active: bool) : 'k[] =
        if periodNs <= 0L || not active || nowNs - lastTick < tickNs then Array.empty
        else
            lastTick <- nowNs
            if items.Length = 0 then Array.empty
            else
                let present = HashSet<'k>(HashIdentity.Reference)
                let rates = ResizeArray<int64>(items.Length)
                for i in 0 .. items.Length - 1 do
                    let struct (k, h) = items.[i]
                    present.Add k |> ignore
                    if not (last.ContainsKey k) then last.[k] <- nowNs
                    if h.Valid && h.RateValid && h.DeliveryRate > 0L then rates.Add h.DeliveryRate
                for k in Seq.toArray last.Keys do
                    if not (present.Contains k) then last.Remove k |> ignore
                let medRate =
                    if rates.Count < 3 then 0L
                    else
                        rates.Sort()
                        rates.[rates.Count / 2]
                let per = max 1 (int ((int64 items.Length * tickNs + periodNs - 1L) / periodNs))
                let cands = ResizeArray<struct (int64 * int64 * 'k)>()
                for i in 0 .. items.Length - 1 do
                    let struct (k, h) = items.[i]
                    let prev = last.[k]
                    if nowNs - prev >= periodNs && h.Valid then
                        let degraded =
                            h.CaState >= 4uy
                            || (medRate > 0L && h.RateValid && h.DeliveryRate > 0L
                                && h.DeliveryRate * 4L < medRate
                                && (h.NotSentBytes > 0 || h.UnackedBytes > 0u))
                        if degraded then
                            let sev = if h.CaState >= 4uy then 0L else h.DeliveryRate
                            cands.Add(struct (sev, prev, k))
                if cands.Count = 0 then Array.empty
                else
                    cands.Sort(fun (struct (sa, la, _)) (struct (sb, lb, _)) ->
                        let c = compare sa sb
                        if c <> 0 then c else compare la lb)
                    let n = min per cands.Count
                    let pick = Array.init n (fun i -> let struct (_, _, k) = cands.[i] in k)
                    for k in pick do last.[k] <- nowNs
                    nudged <- nudged + int64 pick.Length
                    pick
