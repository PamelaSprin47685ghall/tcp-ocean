/// Optional aggregate budget for the case where several paths really do share one
/// bottleneck. That is a hypothesis, not the model: a per-tuple policer makes the
/// sum of per-path windows the wrong cap, and a controller that always sums them
/// backs off against the policer. Callers apply this group only after a session
/// hint says the bottleneck is shared. Each direction keeps its own RateGroup;
/// nothing here copies an uplink estimate onto a downlink group.
///
/// Per-path pacing lives in PathPacer. This type still sums members
/// when it is engaged, because that is the shared-bottleneck bound.
namespace Tbt.Carrier

open System
open Tbt.Contracts

/// What the group reads from one member path.
type IRateMember =
    abstract Inflight: int
    /// Unique payload bytes the peer acknowledged (cumulative ACK or SACK evidence); a
    /// segment counts once however many copies were sent.
    abstract Delivered: int64
    /// Estimate, not evidence: repair copies beyond the first of segments that were acked,
    /// taken to have crossed the bottleneck too (no ACK tells which copy arrived).
    abstract CopyEstimate: int64
    abstract MinRttNs: int64
    /// Last time the member delivered anything (cumulative ACK or SACK).
    abstract LastDeliveredNs: int64
    /// This path's own capacity estimate in bytes: bottleneck bandwidth times this path's
    /// min RTT. 0 means no estimate, and the group ignores the member. The group adds these
    /// only under --rate-group-bdp-exp, to bound itself by the real sum of the heterogeneous
    /// paths' capacity instead of the slowest path's BDP.
    abstract BdpBytes: int64

[<Sealed>]
type RateGroup(clock: IClock, ?rateGroupBdpExp: bool) =
    /// Experiment, off by default: widen the group cap to the sum of the members' own
    /// capacity BDPs. Off leaves the cap on the shared min RTT and rate, byte-exact the
    /// pre-experiment behavior.
    let bdpExp = defaultArg rateGroupBdpExp false
    // Compact array, scanned by index: a F#/List enumerator was 10% of 256-path CPU
    // (MoveNext) on top of the walk itself. Service stays one O(n) pass per round.
    let mutable members = Array.zeroCreate<IRateMember> 16
    let mutable memberCount = 0
    let filter = Array.zeroCreate<float> 10
    let mutable slot = 0
    let mutable bw = 0.0
    let mutable sampleNs = 0L
    let mutable sampleDelivered = 0L
    let mutable sampleCopies = 0L
    /// Unique delivery rate of the last sample (goodput, bytes per ns), for the log.
    let mutable goodput = 0.0
    let mutable copyRate = 0.0
    let mutable sampleRate = 0.0
    let mutable measuredSendRate = 0.0
    let mutable limited = false
    /// The session had a real backlog (at least BacklogFrames queued) at some point in this
    /// sample, whatever gate held it: the pacer, cwnd, the peer window, waiting repairs or
    /// the coding window. Not app-limited in the BBR sense, so a startup round may count
    /// as a full pipe. A source that keeps up with the network (an echo, a handshake
    /// trickle) never sets it, and its rounds say nothing about the pipe.
    let mutable backlogged = false
    /// Widen-observation plumbing. Every closed sample bumps `sampleSeq` and records
    /// whether it was a normal (informed) delivery sample: a steady, backlogged round
    /// that delivered bytes. A round the pacer held is still informed — a refusal with a
    /// bulk queue is demand evidence, the saturated state the observer detects.
    /// The observer compares the sequence across rounds to tell new samples apart, and
    /// ignores uninformed ones so an outage or a recovery crawl
    /// never pollutes its baseline. Both are O(1) writes on the sample-close path.
    let mutable sampleSeq = 0L
    let mutable lastSampleInformed = false
    /// Group-wide delivery state for per-ACK rate samples (BBR delivery rate estimation:
    /// tp->delivered, delivered_mstamp, first_tx_mstamp), summed over the member paths.
    let mutable ackDelivered = 0L
    let mutable ackDeliveredNs = clock.NowNs()
    let mutable ackFirstSentNs = clock.NowNs()
    let mutable ackSamples = 0L
    /// Startup rounds are counted by delivery, not by time: a round ends once one BDP of
    /// the current estimate (bw x min RTT) has been delivered since the last one. While
    /// the pipe delivers at its estimate this is one round per sample interval, as
    /// before. A delivery stall (a hole on one path, a slow repair) then spans one round
    /// however many sample intervals it lasts, instead of three "no growth" rounds that
    /// end startup at a fraction of the pipe.
    let mutable roundTarget = 0L
    let mutable deliveryRounds = 0L
    let mutable startup = true
    let mutable draining = false
    let mutable fullBw = 0.0
    let mutable fullCount = 0
    let mutable appLimited = 0
    let mutable cycle = 0
    let mutable tokens = 0.0
    let mutable tokensNs = clock.NowNs()
    let mutable repairBytes = 0L
    let mutable repairTokens = 0.0
    /// Interactive traffic gets its own allowance so a bulk sender that has run the shared
    /// bucket down cannot starve it. It still pays `tokens`: interaction crosses the same
    /// bottleneck, and that is what bounds how far ahead of bulk it may run. The allowance
    /// limits the overdraft one interactive burst may take below zero to `urgentReserve`,
    /// the same shape as the repair reserve, but it refills at the full measured rate
    /// instead of half: interaction is new data on the critical path, not a recovery copy.
    /// `urgentReserve` has exactly one writer, Refill, so the bound in TryTakeUrgent and
    /// the clamp in OnUrgent can never disagree.
    let mutable urgentTokens = 0.0
    let mutable urgentReserve = 0.0
    /// Last sample round in which no path delivered anything (a shared outage).
    let mutable outageNs = Int64.MinValue / 2L
    /// Bytes the group's paths sent (new frames and repair copies), and the send rate of
    /// the last sample interval: a delivery sample may not exceed it (BBR send_elapsed).
    /// Without the bound, an ACK burst after a repaired hole gave samples up to 375 Mbit/s
    /// on a 200 Mbit/s link, and the 10-round max filter kept them.
    let mutable sentBytes = 0L
    let mutable sampleSent = 0L
    let mutable lastSendRate = Double.MaxValue
    let mutable sampleRepair = 0L
    /// When true (client uplink only), a low-delivery sample taken while repairs
    /// were sent is not a capacity sample (Group 2: recovery rounds do not evict
    /// the max filter). Server groups leave this false, so downlink is unchanged.
    let mutable protectRecovery = false
    /// Steady-state in-flight cap over the group BDP: 1.25 lets the 1.25 probe phase fill the
    /// pipe and keeps the standing queue at the bottleneck to about 0.25 BDP (was 2.0: up to
    /// one BDP of queue, docs/cases/under-bulk-tail.md).
    static let cwndGain = 1.25
    /// Pacing gain of the 6 cruise phases. 1.0 with no standing queue left the link idle in
    /// small gaps (bulk down -1.6 %); slightly above 1 keeps it busy, the 1.25 BDP cap bounds
    /// the queue this can build.
    static let cruiseGain = 1.05

    // One O(n) scan, then O(1) getters. isDemoted used to call AnyDeliveredSince
    // from every Inflight read (O(n²) NowNs + member walks at 256 paths).
    let mutable cachedMinRtt = Int64.MaxValue
    let mutable cachedInflight = 0
    let mutable cachedDelivered = 0L
    let mutable cachedCopies = 0L
    let mutable cachedLastDelivered = Int64.MinValue / 2L
    /// Sum of the members' capacity BDPs from the last scan, 0 when the experiment is off
    /// or no member has an estimate. A 0 here keeps Cwnd on the shared min-RTT product.
    let mutable cachedBdpSum = 0L
    /// Bytes charged by OnSent since the last scan. A member reports its own in-flight
    /// counter only when scanned, so the group adds what it put on the wire after the
    /// snapshot instead of walking every path for each frame.
    let mutable sentSinceScan = 0L
    let mutable lastScanNs = Int64.MinValue / 2L
    /// The loop asks for its next wait (WaitUs/WaitMs) and then services the group; both used
    /// to run the whole sample path, so one round could close two samples and advance the
    /// phase cycle twice. A round is a round: service is idempotent at or before the last
    /// instant already serviced.
    let mutable lastServiceNs = Int64.MinValue / 2L

    let scan () =
        let mutable r = Int64.MaxValue
        let mutable n = 0
        let mutable d = 0L
        let mutable c = 0L
        let mutable last = Int64.MinValue / 2L
        let mutable b = 0L
        for i in 0 .. memberCount - 1 do
            let m = members.[i]
            // A negative member value (only a clock-jump artefact) must not drive the group cwnd below 0.
            if m.MinRttNs >= 0L then r <- min r m.MinRttNs
            n <- n + m.Inflight
            d <- d + m.Delivered
            c <- c + m.CopyEstimate
            if m.LastDeliveredNs > last then last <- m.LastDeliveredNs
            // Only under the experiment, and only from a positive estimate: a path with none
            // adds nothing. With the experiment off b stays 0 and Cwnd is unchanged.
            if bdpExp then
                let bm = m.BdpBytes
                if bm > 0L then b <- b + bm
        cachedMinRtt <- r
        cachedInflight <- n
        cachedDelivered <- d
        cachedCopies <- c
        cachedLastDelivered <- last
        cachedBdpSum <- b
        lastScanNs <- clock.NowNs()
        sentSinceScan <- 0L

    /// Rescan at most every 500 us once steady (before the first delivery sample, always
    /// scan so the 4-frame startup cwnd cap reacts immediately to member inflight).
    let scanIfStale (now: int64) =
        if bw = 0.0 || now - lastScanNs >= 500_000L then scan ()

    let minRtt () = cachedMinRtt
    let inflight () = cachedInflight + int sentSinceScan
    let delivered () = cachedDelivered
    let copyEstimate () = cachedCopies

    let gain () =
        if startup then 2.885
        elif draining then 1.0 / 2.885
        else
            match cycle with
            | 0 -> 1.25
            | 1 -> 0.75
            | _ -> cruiseGain

    let phase () =
        if startup then "startup"
        elif draining then "drain"
        else "probe" + string cycle

    let restartSample (now: int64) =
        sampleNs <- now
        sampleDelivered <- delivered ()
        sampleCopies <- copyEstimate ()
        sampleSent <- sentBytes
        sampleRepair <- repairBytes
        lastSendRate <- Double.MaxValue
        // Membership changes the aggregate delivered count: start a fresh delivery round.
        roundTarget <- 0L

    /// Close one goodput sample: bump its sequence and record whether it was a normal
    /// (informed) delivery sample for the widen observer. An outage sample and a
    /// recovery sample are uninformed; a steady backlogged round is informed, pacer or
    /// not, because a refusal with a bulk queue is demand evidence.
    let closeSample (informed: bool) =
        sampleSeq <- sampleSeq + 1L
        lastSampleInformed <- informed

    /// True when some member delivered at or after t: a stall on every path at once is an
    /// outage, not one dead path, and must not demote them all.
    member _.AnyDeliveredSince(t: int64) =
        if cachedLastDelivered >= t then true
        else
            // isDemoted asks this once per path per tick, and the answer only decides a
            // one-second threshold, so a slightly stale snapshot is harmless. Rescanning
            // for every path was O(paths^2) member walks per tick at 256 paths.
            scanIfStale (clock.NowNs())
            cachedLastDelivered >= t

    /// Last round in which no member delivered anything.
    member _.LastOutageNs = outageNs

    member _.Add(m: IRateMember) =
        if memberCount = members.Length then
            let grown = Array.zeroCreate (members.Length * 2)
            Array.Copy(members, grown, memberCount)
            members <- grown
        members.[memberCount] <- m
        memberCount <- memberCount + 1
        scan ()
        restartSample (clock.NowNs())

    member _.Remove(m: IRateMember) =
        let mutable i = 0
        while i < memberCount && not (LanguagePrimitives.PhysicalEquality members.[i] m) do
            i <- i + 1
        if i < memberCount then
            members.[i] <- members.[memberCount - 1]
            members.[memberCount - 1] <- Unchecked.defaultof<_>
            memberCount <- memberCount - 1
        scan ()
        restartSample (clock.NowNs())

    member _.ProtectRecovery
        with get () = protectRecovery
        and set v = protectRecovery <- v

    member _.Count = memberCount
    /// Bytes per ns; 0 before the first sample.
    member _.Bandwidth = bw
    member _.Ready = bw > 0.0 && minRtt () <> Int64.MaxValue

    /// Refill the shared, repair, and interactive buckets; returns the recovery reserve.
    member private _.Refill(l: int) =
        let now = clock.NowNs()
        scanIfStale now
        let rate = gain () * bw
        // One bounded burst budget, in bytes, shared by all three ceilings: 2 ms at the
        // paced rate, floored at a few frames so a small rate still admits a frame.
        let twoMs = rate * 2_000_000.0
        let depth = max (4.0 * float l) twoMs
        let reserve = max (16.0 * float l) twoMs
        let dt = float (now - tokensNs)
        tokens <- min depth (tokens + rate * dt)
        repairTokens <- min reserve (repairTokens + 0.5 * rate * dt)
        urgentReserve <- max (4.0 * float l) twoMs
        urgentTokens <- min urgentReserve (urgentTokens + rate * dt)
        tokensNs <- now
        reserve

    /// In-flight bound of the group. The product is bounded before the conversion to int:
    /// with no RTT sample yet minRtt is Int64.MaxValue, and an ACK burst once pushed bw to
    /// 375 Mbit/s, so the raw product overflowed Int32 and turned into a negative cwnd - a
    /// path that then never sends again. 256 MiB is far above any BDP this protocol carries
    /// and stays inside Int32.
    member _.Cwnd(frameLength: int) =
        let g = if startup then 2.885 else cwndGain
        let rtt = minRtt ()
        // No RTT sample yet (Int64.MaxValue) or no rate yet: the group may hold 4 frames.
        // Without this the product overflowed to the 256 MiB clamp and every caller saw an
        // enormous cwnd before the first delivery sample (PaceTests: 4 frames expected).
        if rtt <= 0L || rtt = Int64.MaxValue || bw <= 0.0 then 4 * frameLength
        else
            let baseBdp = g * bw * float rtt
            // Experiment: when the members report their own capacity BDPs, hold the sum of
            // them rather than only the slowest path's. cachedBdpSum stays 0 with the
            // experiment off, so raw is byte-exact the plain product.
            let raw = if cachedBdpSum > 0L then max baseBdp (g * float cachedBdpSum) else baseBdp
            let bounded =
                if Double.IsNaN raw then 0.0
                elif Double.IsPositiveInfinity raw then 268_435_456.0
                else min 268_435_456.0 (max 0.0 raw)
            int bounded + 4 * frameLength

    /// May one more frame of l bytes go now? bulk: the session has a real backlog (a refusal
    /// then marks the round as not app-limited).
    member this.TryTake(l: int, bulk: bool) =
        this.Refill l |> ignore
        if inflight () + l > this.Cwnd l || tokens < 0.0 then
            if bulk then limited <- true
            false
        else true

    /// May a repair of bytes go now? Repairs are paced by the same tokens as new frames, which
    /// they may run down to -reserve (bounded recovery reserve: 16 frames or 2 ms at the rate),
    /// and by a repair bucket that refills at half the rate: recovery cannot starve the new
    /// frames of the other paths, and new frames cannot starve recovery. OnRepair charges both.
    member this.TryTakeRepair(bytes: int, l: int) =
        let reserve = this.Refill l
        repairTokens >= float bytes && tokens - float bytes >= -reserve

    /// May one interactive frame of `bytes` go now? Interaction rides the same shared
    /// `tokens` bucket, because it crosses the same bottleneck, but it carries its own
    /// `urgentTokens` allowance, so a bulk sender that has run the shared bucket down
    /// cannot starve it. It may overdraw the shared bucket by at most `urgentReserve`:
    /// bounded the same way the repair reserve is, so one interactive burst can never buy
    /// an unbounded sprint. Before the first rate sample the pacer has nothing to judge and
    /// interaction is a trickle the caller's per-round frame budget already bounds, so it is
    /// not paced at all -- denying it there would drop the first ping of a cold session.
    member this.TryTakeUrgent(bytes: int, l: int) =
        this.Refill l |> ignore
        if bw <= 0.0 then true
        else urgentTokens >= float bytes && tokens - float bytes >= -urgentReserve

    /// Group delivery state to stamp on a frame at send time.
    member _.DeliveredBytes = ackDelivered
    member _.DeliveredNs = ackDeliveredNs
    member _.FirstSentNs = ackFirstSentNs
    /// A send with nothing of the group in flight starts a new delivery interval (BBR).
    member _.OnSendStart(now: int64) =
        ackDeliveredNs <- now
        ackFirstSentNs <- now

    /// One frame delivered (cumulative ACK or SACK), with the group state stamped when it was
    /// sent. In startup the per-ACK delivery rate (delivered since that send over the longer
    /// of the send and ACK spans, never shorter than min RTT) raises the estimate at once.
    /// The interval sampler only sees a rate one sample after it was delivered and is applied
    /// one sample later still, so startup grew 2.885x per two min RTTs: from a seed of a few
    /// Mbit (an ACK-only direction before a switch) the 400 ms lines took ~3 s to fill.
    /// Samples only raise the estimate here; the interval sampler keeps every other rule.
    member _.OnDelivered(bytes: int, sentDelivered: int64, sentDeliveredNs: int64, firstSentNs: int64,
                         sentNs: int64, now: int64) =
        ackDelivered <- ackDelivered + int64 bytes
        let interval = max (now - sentDeliveredNs) (sentNs - firstSentNs)
        ackDeliveredNs <- now
        ackFirstSentNs <- sentNs
        if startup && not draining then
            let rtt = cachedMinRtt
            if rtt <> Int64.MaxValue && rtt > 0L && interval >= rtt then
                let rate = float (ackDelivered - sentDelivered) / float interval
                if rate > bw then
                    bw <- rate
                    if rate > filter.[slot] then filter.[slot] <- rate
                    ackSamples <- ackSamples + 1L

    member _.AckRaises = ackSamples

    /// The session has at least BacklogFrames frames queued (called once per write round).
    member _.NoteBacklog() = backlogged <- true

    /// A round in which a path refused to send for a reason other than the pacer or cwnd (the
    /// peer window, a backlog of waiting repairs). The sender had data, so this is not an
    /// app-limited round: it must count as a real sample and must not feed the three-round
    /// rule that restarts startup and makes a loaded group sprint again on a link whose
    /// capacity it already measured.
    member _.NoteLimited() = limited <- true

    /// The bulk threshold of the paths (TunPath `bulk`): a backlog of this many frames is
    /// data the sender could not put out, not an application that ran dry.
    static member BacklogFrames = 16

    member _.OnSent(bytes: int) =
        tokens <- tokens - float bytes
        sentBytes <- sentBytes + int64 bytes
        sentSinceScan <- sentSinceScan + int64 bytes

    /// Repair copies (HOLE-2) take the same pacer as new frames: they load the same bottleneck.
    member _.OnRepair(bytes: int) =
        tokens <- tokens - float bytes
        repairTokens <- repairTokens - float bytes
        repairBytes <- repairBytes + int64 bytes
        sentBytes <- sentBytes + int64 bytes

    /// One interactive frame went out. It pays the shared bucket and its own allowance, and
    /// never below the allowance's own bound: the state TryTakeUrgent refuses is the lowest
    /// state this ever writes, so the bound cannot be walked past by forgetting a gate.
    /// The bytes count as wire-sent unique payload exactly like OnSent: an interactive frame
    /// is new data, not a repair copy, so it feeds the delivery-rate sample with the same
    /// meaning and leaves the repair counters alone.
    member _.OnUrgent(bytes: int) =
        tokens <- tokens - float bytes
        urgentTokens <- max (-urgentReserve) (urgentTokens - float bytes)
        sentBytes <- sentBytes + int64 bytes
        sentSinceScan <- sentSinceScan + int64 bytes

    member _.RepairBytes = repairBytes
    /// The interactive overdraft bound as last set by Refill. Read-only: the tests assert
    /// the burst stays inside it instead of recomputing the ceiling and letting the two
    /// formulas drift apart.
    member _.UrgentReserve = urgentReserve
    /// Payload bytes the group's paths put on the wire: new frames and every repair copy.
    member _.WireSentBytes = sentBytes
    /// Unique delivery rate of the last sample (bytes per ns).
    member _.Goodput = goodput
    /// Count of closed goodput samples; the widen observer compares it across rounds to
    /// tell new samples apart without a callback.
    member _.SampleSeq = sampleSeq
    /// Whether the last closed sample was a normal (informed) delivery sample: a steady,
    /// backlogged, un-limited round. The widen observer ignores uninformed samples.
    member _.LastSampleInformed = lastSampleInformed
    /// Rates are bytes per ns. CopyRate is an estimate, not unique delivery.
    member _.CopyRate = copyRate
    member _.LastSampleRate = sampleRate
    member _.LastSendRate = measuredSendRate
    member _.PacingRate = gain () * bw
    /// Nanoseconds until the bucket holds one more frame of l bytes; 0 when it does
    /// now. Refills first, like TryTake, so the answer is for the current instant.
    /// A wait can then block exactly until the pacer allows a send instead of
    /// retrying on a fixed interval.
    member this.TokenWaitNs(l: int) =
        this.Refill l |> ignore
        let rate = gain () * bw
        if rate <= 0.0 || tokens >= float l then 0L
        else int64 (Math.Ceiling ((float l - tokens) / rate))
    member _.Phase = phase ()
    member _.FullPipeRounds = fullCount
    member _.DeliveryRounds = deliveryRounds
    member _.AppLimitedRounds = appLimited
    member _.Inflight = inflight ()
    member _.MinRttNs = minRtt ()
    member _.InStartup = startup
    member _.Cycle = cycle
    static member CwndGain = cwndGain

    /// One sample per round (min RTT, at least 5 ms): max filter over 10 rounds, startup,
    /// drain, 8-phase gain cycle. App-limited rounds keep the estimate and do not advance
    /// the startup full-pipe check (nor do limited rounds with inflight below 1 BDP).
    member _.Service(now: int64) =
        scan ()
        let rtt = minRtt ()
        // The 0.75 phase only drains the queue the 1.25 phase built: it ends as soon as the
        // group's in-flight bytes are down to one BDP (BBR), not after a whole round, else
        // with no queue it idles the link for 1 round in 8 (bulk down -3.6 %).
        if cycle = 1 && not startup && not draining && rtt <> Int64.MaxValue
           && inflight () <= int (bw * float rtt) then
            cycle <- 2
        if rtt <> Int64.MaxValue && memberCount > 0 then
            if sampleNs = 0L then restartSample now
            elif now - sampleNs >= max rtt 5_000_000L && delivered () = sampleDelivered then
                // Nothing delivered on any path for a whole round: an outage, not a rate. A zero
                // sample would empty the max filter in 10 rounds, and the paced repairs that
                // end the outage would then wait on a pacer with no rate.
                // A fully idle round breaks the full-pipe evidence from the last burst.
                // Keep that evidence during an outage or a send with no delivery yet.
                if inflight () = 0 && sentBytes = sampleSent then fullCount <- 0
                goodput <- 0.0
                copyRate <- 0.0
                sampleRate <- 0.0
                measuredSendRate <- float (sentBytes - sampleSent) / float (now - sampleNs)
                sampleNs <- now
                sampleSent <- sentBytes
                sampleCopies <- copyEstimate ()
                limited <- false
                backlogged <- false
                // Shared only when the paths that wait are more than one (or the only one): a
                // single dead path while the others have nothing in flight is not an outage.
                let mutable waiting = 0
                for i in 0 .. memberCount - 1 do
                    if members.[i].Inflight > 0 then waiting <- waiting + 1
                if waiting >= min 2 memberCount then outageNs <- now
                closeSample false
            elif now - sampleNs >= max rtt 5_000_000L && now > lastServiceNs then
                // One sample per instant: the loop asks for its next wait (WaitUs/WaitMs runs
                // this member to see whether the pacer would allow a frame) and then services
                // the group again for the same round. Without this guard that round closed two
                // samples and advanced the 8-phase cycle twice.
                lastServiceNs <- now
                let d = delivered ()
                let cp = copyEstimate ()
                // The bottleneck carried the unique bytes plus, by estimate, the extra copies:
                // the wire rate the pacer spends (it charges every copy) is their sum.
                goodput <- float (max 0L (d - sampleDelivered)) / float (now - sampleNs)
                copyRate <- float (max 0L (cp - sampleCopies)) / float (now - sampleNs)
                let ackRate = float (max 0L (d - sampleDelivered) + max 0L (cp - sampleCopies)) / float (now - sampleNs)
                let sendRate = float (sentBytes - sampleSent) / float (now - sampleNs)
                measuredSendRate <- sendRate
                // What was delivered in this interval was sent in about the last one.
                let rate = min ackRate (max sendRate lastSendRate)
                sampleRate <- rate
                lastSendRate <- sendRate
                let recovering = protectRecovery && repairBytes > sampleRepair
                sampleSent <- sentBytes
                sampleRepair <- repairBytes
                if recovering && rate < bw then
                    // Crawl-acks during recovery are not capacity: keep the max filter
                    // so the repair reserve (0.5×rate) is not starved (UWOx4h: 55→0 in 4 s).
                    limited <- false
                    backlogged <- false
                    sampleNs <- now
                    sampleDelivered <- d
                    sampleCopies <- cp
                    closeSample false
                else
                    slot <- (slot + 1) % filter.Length
                    filter.[slot] <- if limited || rate > bw then rate else bw
                    bw <- Array.max filter
                    if limited then appLimited <- 0 else appLimited <- appLimited + 1
                    // A delivery round ends once one BDP at the estimate has been delivered.
                    let roundDone = d >= roundTarget
                    if roundDone then
                        deliveryRounds <- deliveryRounds + 1L
                        // At least one byte, so a zero estimate cannot make every sample
                        // "end a round" and inflate the round counter.
                        roundTarget <- d + max 1L (int64 (bw * float rtt))
                    if startup then
                        // Full-pipe only when this group has at least one BDP in flight.
                        // After idle, TryTake hits the 2 ms pacer (limited=true) with
                        // inflight still a few hundred kB; those rounds and leftover
                        // fullCount from a previous burst on THIS group must not end
                        // startup at a stale leftover bw. Requiring 2 BDP (startup cwnd
                        // is 2.885 BDP) kept 20/200 5 % loss in startup for the whole
                        // 10 s down1: leftover bw was already at/above the pipe, inflight
                        // oscillated around 2 BDP, and the estimate even grew, so
                        // fullCount never stuck. One BDP is enough to say the pipe is
                        // loaded, and still ignores post-idle pacer hits. The check is a
                        // ratio of this group's estimate, not a hard-coded rate. Uplink
                        // and downlink are separate RateGroups and never copy a bw across.
                        let filled = bw > 0.0 && inflight () >= int (bw * float rtt)
                        // A full pipe counts even if TryTake did not refuse (startup cwnd
                        // is 2.885 BDP; under loss inflight often sits between 1 BDP and
                        // that cap), but only when the sender had a backlog: one BDP in
                        // flight is exactly what a source that keeps up with the network
                        // has, and the handshake trickle of a new session (a 0.2 Mbit
                        // estimate, a few kB in flight) ended startup that way before the
                        // first bulk byte, leaving 64-path echo at 3 Mbit for 38 s.
                        // Below one BDP clears the count at any sample, as before; a full
                        // round is judged once per delivery round.
                        if not filled then
                            fullCount <- 0
                        elif roundDone && (limited || backlogged) then
                            if bw >= fullBw * 1.25 then
                                fullBw <- bw
                                fullCount <- 0
                            else
                                fullCount <- fullCount + 1
                                if fullCount >= 3 then
                                    startup <- false
                                    draining <- true
                    elif draining then
                        if inflight () <= int (bw * float rtt) then
                            draining <- false
                            cycle <- 2
                    elif not startup then
                        cycle <- (cycle + 1) % 8
                        if appLimited >= 3 then
                            startup <- true
                            fullBw <- 0.0
                            fullCount <- 0
                    // A backlogged round is informed whether or not a gate held it: a
                    // pacer/cwnd/peer-window refusal with a bulk queue IS demand evidence,
                    // the saturated state this observer exists to detect. Requiring
                    // `not limited` left the observer with zero samples on a paced
                    // saturated link, so the widen guard was structurally dead there.
                    // Delivery is already asserted here (an outage and a recovery round
                    // close above), so a backlogged round is informed on its own.
                    closeSample backlogged
                    limited <- false
                    backlogged <- false
                    sampleNs <- now
                    sampleDelivered <- d
                    sampleCopies <- cp

    member _.Describe() =
        "group paths=" + string memberCount + " bw_mbit=" + (bw * 8000.0).ToString("F1")
        + " goodput_mbit=" + (goodput * 8000.0).ToString("F1") + " copy_est_kib=" + string (copyEstimate () / 1024L)
        + " inflight=" + string (inflight ()) + " repair_kib=" + string (repairBytes / 1024L) + " phase="
        + phase ()
        + " full_rounds=" + string fullCount + " app_rounds=" + string appLimited
        + " rounds=" + string deliveryRounds + " ack_raises=" + string ackSamples
        + " pacing_mbit=" + (gain () * bw * 8000.0).ToString("F1")
        + " send_mbit=" + (measuredSendRate * 8000.0).ToString("F1")
        + " sample_mbit=" + (sampleRate * 8000.0).ToString("F1")
        + " copy_mbit=" + (copyRate * 8000.0).ToString("F1")

/// Optional per-5-tuple pacer for the client uplink (e.g. a tested 4 Mbit profile).
/// --tuple-mbit is a known, fixed five-tuple bucket ceiling, not an unknown capacity to
/// probe: refill at 1.0x the configured rate so a fixed-rate tuple is not driven into its
/// own tail drop (1.25x on a 4 Mbit/s policer produced ~22% self-inflicted loss). Off when
/// rateMbit <= 0 so the 20 ms / 200 Mbit matrix is not capped per path. Initial 4-frame
/// burst and the 1.25 BDP depth ceiling are unchanged.
[<Sealed>]
type PathPacer(rateMbit: float) =
    let bytesPerNs = rateMbit / 8000.0
    let pace = bytesPerNs
    let mutable tokens = 0.0
    let mutable tokensNs = 0L
    let mutable minRttNs = Int64.MaxValue

    /// IPv4 (20 B) + TCP (20 B) header bytes added to the payload frame length to get
    /// wire bytes, matching Packet.fs and the TunPath pacer's on-wire accounting.
    static member WireOverheadBytes = 40

    member _.RateMbit = rateMbit

    member _.SetMinRtt(ns: int64) =
        if ns > 0L && ns < minRttNs then minRttNs <- ns

    /// True when one more frame of `bytes` may go now. Does not charge; call OnSent after a send.
    /// The bucket starts at 4 frames (not a full BDP) so a late min-RTT does not grant every
    /// path 1.25 BDP at once; refill dt is capped so a long pause is not a burst.
    member _.TryTake(bytes: int, now: int64) =
        if rateMbit <= 0.0 then true
        else
            let depth =
                if minRttNs = Int64.MaxValue then 4.0 * float bytes
                else max (4.0 * float bytes) (1.25 * bytesPerNs * float minRttNs)
            if tokensNs = 0L then
                tokens <- 4.0 * float bytes
                tokensNs <- now
            else
                let dt = min 20_000_000L (max 0L (now - tokensNs))
                tokens <- min depth (tokens + pace * float dt)
                tokensNs <- now
            tokens >= float bytes

    member _.OnSent(bytes: int) = tokens <- tokens - float bytes

