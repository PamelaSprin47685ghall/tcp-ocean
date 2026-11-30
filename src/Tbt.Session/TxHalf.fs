/// Sending half of one direction (spec 5.7, 6.9, 6.11.1): fills steps from flow bytes,
/// keeps the step queue, and renders and seals cells when a path asks for one (late
/// binding: path_id is part of nonce and AAD, so a cell is sealAt for the path that sends it).
namespace Tbt.Session

open System
open System.Collections.Generic
open Tbt.Contracts
open Tbt.Codec
open Tbt.Crypto
open Tbt.Wire

/// Basis for window repair deadlines.
type RepairClockMode =
    | Srtt
    | MinRtt

/// One cell that waits for a path.
[<Struct>]
type Candidate =
    { Kind: CellType
      Step: uint64
      /// DATA: slot; PARITY: p; BOOSTER: booster_seq.
      Index: byte
      /// BOOSTER: span and the round total n; else 0.
      Span: byte
      Round: byte }

/// Smallest m such that P(Bin(k + m, 1 - eps) < need(k)) <= 1e-3 (spec 5.7 small steps).
module SmallStep =
    let private binomialBelow (n: int) (p: float) (need: int) =
        // P(X < need), X ~ Bin(n, p), by the recurrence on the probability mass.
        let mutable term = Math.Pow(1.0 - p, float n)
        let mutable sum = 0.0
        for x in 0 .. need - 1 do
            sum <- sum + term
            term <- term * float (n - x) / float (x + 1) * p / (1.0 - p)
        sum

    let parities (k: int) (eps: float) =
        let need = if k >= 4 then k + 1 else k
        let p = 1.0 - (max 1e-6 (min 0.95 eps))
        let mutable m = 0
        while m < 48 && binomialBelow (k + m) p need > 1e-3 do
            m <- m + 1
        m

[<Sealed>]
type TxHalf(dir: Direction, symbolSize: int, field: CodeField, encoder: ICodecEncoder, sealer: CellSealer,
            rho0: float, fecAdaptive: bool, rhoMin: float, rhoMax: float, rhoFloor: float,
            rhoGain: float, fecWindowCells: int,
            maxPaths: int, queueLimit: int, clock: IClock, ?useWindowCodec: bool, ?ordinaryQueueLimit: int,
            ?repairClockMode: RepairClockMode) =
    let repairClockMode = defaultArg repairClockMode RepairClockMode.Srtt
    let ordinaryLimit = defaultArg ordinaryQueueLimit 64
    // `FillQueueRoom` compares both limits per call and never clamps them: a non-positive
    // value would refuse every ordinary source for the life of the session.
    do
        if queueLimit < 1 then
            invalidArg "queueLimit" (String.Format("queueLimit must be at least 1 (got {0})", queueLimit))
        if ordinaryLimit < 1 then
            invalidArg "ordinaryQueueLimit" (String.Format("ordinaryQueueLimit must be at least 1 (got {0})", ordinaryLimit))
    let windowMode = defaultArg useWindowCodec false
    let windowEncoder =
        if windowMode then
            match box encoder with
            | :? IWindowEncoderMeta as codec -> Some codec
            | _ -> invalidArg (nameof encoder) "window mode requires IWindowEncoderMeta"
        else None
    let windowRepairs = WindowRepairDispatch(encoder.Capacity)
    /// Per-step rings. A power of two that covers the encoder window: at the default
    /// 4096-step window this is 4096 slots instead of a fixed 65536, which removed about
    /// 3 MiB of per-session arrays that no window could ever index.
    let capacity =
        let mutable c = 1024
        while c < encoder.Capacity do c <- c * 2
        c
    let stepParities: byte[] = Array.zeroCreate capacity
    let stepFlags: MetaFlags[] = Array.zeroCreate capacity
    /// Next parity index for a hole fill of the step (starts at m_t, spec 6.7.2 priority 2).
    let fillParity: byte[] = Array.zeroCreate capacity
    let mutable fillsSent = 0L
    let queue = Queue<Candidate>(4096)
    let carrierWm: uint64[] = Array.zeroCreate maxPaths
    let kHist: int[] = Array.zeroCreate 6
    let mutable filled = 0
    let mutable acc = 0.0
    let mutable nextCounter = 0UL
    let lastOnPath: uint64[] = Array.zeroCreate maxPaths
    let mutable cutLimit = UInt64.MaxValue
    let mutable cutReserve = 0UL
    let mutable peerAck = 0UL
    /// Highest step the peer has reported seeing (WIN_ACK t_hi = SeenEnd-1).
    /// Later than the cumulative frontier when a hole sits at t_lo; this is the
    /// SACK-like evidence RACK repair uses. DecodedBitmap is on the wire but
    /// not yet filled, so t_hi is the per-step signal we actually get.
    let mutable peerSeenHi = 0UL
    let mutable grantLimit = 0UL
    let mutable erasure = 0.05
    let smallParities = Array.init 17 (fun k -> if k = 0 then 0 else SmallStep.parities k 0.05)
    let mutable cellsSent = 0L
    let mutable windowParityFrames = 0L
    let mutable windowRepairFrames = 0L
    let mutable windowRepairRepeatFrames = 0L
    // These counters describe successful seals, not path commits or delivery.
    let mutable dataFirst = 0L
    let mutable dataRetry = 0L
    let mutable repairFirst = 0L
    let mutable repairRepeat = 0L
    let mutable repairFirstWasDataFirst = 0L
    let mutable parityInitial = 0L
    let repairEmitted: uint16[] = Array.zeroCreate encoder.Capacity
    /// Adaptive parity ratio (spec 5.7). Each direction owns its TxHalf, so the
    /// uplink and the downlink estimate their loss from their own NACKs and never
    /// copy each other's ratio.
    let mutable rho = rho0
    // Window-mode hole-driven controller state. NACK bitmaps are exact measurements of
    // the holes the receiver still has, so rho adapts to keep them rare-but-possible:
    // too many holes means parity undershoots, zero holes everywhere means overshoot.
    let mutable wndHoles = 0.0
    let mutable wndNackReports = 0.0
    /// The peer's own measurement of this direction's cell loss. `RxHalf` counts
    /// every missing cell, including those FEC repaired, so this signal is
    /// unbiased: raising rho does not hide loss from the estimator.
    let mutable peerErasure = 0.05
    /// Recent srtt / minRtt ratio, refreshed by `OnPeerErasure`. Above 1.65 the path is
    /// queueing behind its own sends, and that is the spec's congestion signal: the loss is
    /// then ours, so adding parity only feeds the queue that causes it.
    let mutable rttRatio = 1.0
    /// Consecutive adaptation rounds with rttRatio above the queueing threshold.
    /// Repair-driven srtt inflation is bursty (falls back after the hole closes);
    /// shaper/queueing-driven inflation is sustained. A sustained high ratio with
    /// stable minRtt means the delay is queueing, not wire loss.
    let mutable sustainedQueueRounds = 0
    let smooth = 1.0 / float (max 1 fecWindowCells)
    /// Eight adaptation rounds of history. A rise that raises the peer's measured loss is our
    /// own queue, not the wire, and must be taken back; one round is too short to see it.
    let rhoHist = Array.create 8 rho
    let lossHist = Array.zeroCreate<float> 8
    let mutable histIdx = 0
    let mutable histFill = 0
    let mutable probeCooldown = 0
    /// Progress-per-byte pump (W4). eff = custody cells newly acknowledged per sealed cell
    /// (uniqueAcked delta / sealedCells delta, EWMA 0.25). When parity rises but custody
    /// does not, the pump pulls rho back toward floorEff by 0.02/round. eff8 = the ring
    /// value eight rounds back. Gated histFill>=8 && wndHoles>=4 so cold-start never arms.
    let effHist = Array.zeroCreate<float> 8
    let mutable lastAcked = 0L
    let mutable lastSealed = 0L
    let mutable eff = 0.0
    /// The pump's two inputs live beside its own state, because the control law reads them:
    /// custody cells acked (progress) over cells sealed (cost).
    let mutable uniqueAcked = 0L
    let mutable sealedCells = 0L
    /// Sustained-loss baseline, one update per adaptation round (smooth 1/128). The
    /// instantaneous peer report swings with burstiness; a ceiling must be derived from the
    /// loss the path actually holds.
    let mutable lossBase = 0.0
    // Owner-thread diagnostics. Branch counters are cumulative, never reset by Describe.
    // Branches: 0 hold, 1 max, 2 floor, 3 limit, 4 self-harm, 5 holes, 6 idle, 7 progress-pump.
    let rhoBranches = Array.zeroCreate<int64> 8
    let mutable rhoRounds = 0L
    let mutable rhoMean = 0.0
    let mutable rhoP95 = 0.0
    let mutable rhoHoles = 0.0
    let mutable rhoReports = 0.0
    let mutable rhoFloorSnapshot = 0.0
    let mutable rhoLimitSnapshot = 0.0
    let mutable rhoLastBranch = 0
    let mutable queueingIndicatorSnapshot = 0.0
    let mutable nackPrecise = 0L
    let mutable nackOther = 0L
    let mutable nackUnknown = 0L

    /// Track rho = safety * loss / (1 - loss): the parity ratio that covers the
    /// measured loss, floored so a quiet path still carries protection. Each
    /// direction owns its TxHalf, so uplink and downlink never copy each other.
    let adaptRho (mean: float) (burst: float) =
        // Spec 6.10 gives the peer both the mean and the p95 of its 10 ms window series.
        // Sizing rho on the mean alone leaves every burst step short of parity, and a step
        // cannot borrow parity from its neighbours, so blend the two.
        // Mean-anchored blend. A 0.65 weight on `burst` was over-taxing a lossy link: the peer's
        // p95 is taken over 10 ms windows, and on a path that queues past the cell deadline that
        // percentile saturates at 1.0 while the mean is still 0.32 — so `0.65*1.0` alone asked for
        // rho 0.65, i.e. 40 % of the wire spent on parity that then queues further (live round 5:
        // rho 0.406, srtt 748-825 ms, probes p50 829 ms on a 16 %-loss link).
        //
        // Two guards, both on the consumer side because the percentile itself is spec 6.10 and must
        // keep reporting the window series unchanged:
        //   · `burst` is truncated at `mean + 0.25`. A p95 of 1.00 from a two-cell window may add a
        //     tail allowance, it may not weigh as one full window; the allowance scales with the
        //     mean, so a genuinely bursty link (mean high) still gets the extra parity.
        //   · the mean keeps its own weight, so the report that actually tracks the wire rate is
        //     never diluted below `0.70 * mean`.
        let tail = min burst (mean + 0.25)
        let e = max mean (0.70 * mean + 0.30 * tail)
        peerErasure <- peerErasure + (e - peerErasure) * smooth
        if fecAdaptive then
            let target =
                min rhoMax (max rhoFloor (rhoGain * peerErasure / max 0.05 (1.0 - peerErasure)))
            // Rise fast enough to cover a loss step within a couple of reports, fall
            // slowly so one quiet moment cannot strip the protection off a lossy path.
            // A standing queue (srtt well above minRtt) means the loss is our own, so do not
            // chase it upward: more parity would add load to the queue that caused it.
            // Congestion means a standing queue well beyond the loss-driven stall. At 24 %
            // loss with rho at 0.32 the frontier is still waiting on TCP retransmissions, so
            // srtt sits near 2x minRtt from loss alone; treating 1.65x as congestion parked
            // rho at 0.324, gave only 5 parities per 16 sources (54 % first-round decode) and
            // kept the stall that produced the ratio. 2.0x separates them: loss-driven waiting
            // stays under it, real queueing does not.
            // In window mode srtt is inflated by repair round trips, not by queueing: a hole
            // in a window must wait for parity or a bitmap-NACK retransmission, and that wait
            // enters the seal-to-ack sample. Reading 2x minRtt as congestion then suppressed
            // the very parity that would have closed the hole, pinning rho at its floor while
            // the peer still reported real loss (e2e: rho 0.028 at 5 % loss, 13 Mbit/s against
            // 176 lossless). Queueing protection stays: the controller still cannot climb past
            // `target`, and `target` itself is capped by RhoMax.
            if windowMode then
                // Control the reported holes per named step. The target is one count per
                // report, not a count of unique lost symbols. Queueing and loss can both
                // cause a gap when the receiver reports it.
                let targetHoles = 1.0
                // Parity must at least cover the erasure the peer reports. Without a floor the
                // drift-down branches below are free to park at rhoFloor, and on a lossy path
                // that starves the code: the 5 %-loss matrix ran rho down to 0.020 and every
                // segment after the first collapsed (iperf 118.6 -> 2.5-9.5 Mbit/s, er_now
                // 1713 -> 4646 pending erasures, decode 1 row of 128). A floor only prevents
                // under-provisioning; it never caps a rise, so the failure capByErasure caused
                // (106.7 -> 17.6 Mbit/s at 5.28 % erasure) cannot recur. Coefficient 2.0 covers
                // p / (1 - p) with margin for bursty loss; the 0.30 cap stops the floor from
                // feeding a queue whose drops would raise the very report that set it.
                // The floor must answer "is the code failing to decode now", not only "what
                // did the peer report". peerErasure is a smoothed average that a halted link
                // under-samples, so a floor built only on it can starve the parity that would
                // restart that link. wndHoles is a decayed count of feedback events: repeated
                // NACKs can recount a gap, and a zero lane means at least one hole.
                if lossBase <= 0.0 then lossBase <- peerErasure
                else lossBase <- lossBase + (peerErasure - lossBase) / 128.0
                let holeFloor = if wndHoles >= 4.0 then min 0.25 (0.03 * wndHoles) else 0.0
                // Queueing discrimination: repair-driven srtt inflation is bursty (the hole
                // closes and srtt falls back within a round or two), while shaper/queueing-
                // driven inflation is sustained (the queue does not drain because the shaper
                // is the bottleneck). Track consecutive rounds with rttRatio above 1.5.
                // Only sustained elevation is queueing; bursty elevation is repair.
                if rttRatio > 1.5 then sustainedQueueRounds <- sustainedQueueRounds + 1
                else sustainedQueueRounds <- 0
                let queueingIndicator =
                    if sustainedQueueRounds < 3 then 0.0
                    else min 1.0 (max 0.0 (rttRatio - 1.5) / 1.5)
                // When queueing is detected, dampen the erasure-driven floor: the erasure
                // report is inflated by deadline violations from queueing delay, not wire loss.
                // The dampening is proportional: at full queueing (indicator=1.0) the erasure
                // floor is halved, never zeroed. holeFloor is untouched: actual holes still
                // need coverage. rhoFloor is untouched: the absolute minimum is inviolable.
                let erasureFloor =
                    if peerErasure > 0.01 then
                        let rawFloor = min 0.30 (2.0 * peerErasure)
                        if queueingIndicator > 0.5 then rawFloor * (1.0 - queueingIndicator * 0.5)
                        else rawFloor
                    else 0.0
                let floorEff =
                    min rhoMax
                        (max rhoFloor
                            (max holeFloor erasureFloor))
                // A strict 6 * peerErasure ceiling previously limited recovery at 5.28 %
                // erasure: throughput fell from 106.7 to 17.6 Mbit/s when bursts needed
                // more parity. Use the greater of current and sustained loss, with a 0.28
                // minimum, to leave room for bursts while limiting parity-induced queueing.
                // The floor takes precedence; the single arbitration below reduces an
                // exceeded limit by at most 0.02 per round before considering hole growth.
                let ceiling = min rhoMax (max 0.28 (2.5 * max lossBase peerErasure + 0.08))
                let limit = max floorEff ceiling
                rhoRounds <- rhoRounds + 1L
                rhoMean <- mean
                rhoP95 <- burst
                rhoHoles <- wndHoles
                rhoReports <- wndNackReports
                rhoFloorSnapshot <- floorEff
                rhoLimitSnapshot <- limit
                queueingIndicatorSnapshot <- queueingIndicator
                // Queueing note: drop-tail holes and wire-loss holes are indistinguishable to
                // the sender, and every attempt to gate the climb on srtt collapsed real-loss
                // throughput (drain: 5% loss 13 Mbit/s; freeze: 15% downlink 8 Mbit/s). The
                // deadband + drift-down is the only stabilizer; TCP's own congestion control
                // is what must answer queueing.
                // The report count is per named step, not per WIN_ACK, so a wider NACK
                // span raises it instead of starving it. Two reports are enough evidence:
                // waiting for eight delayed the first correction by whole rounds, and an
                // absolute hole count keeps a burst from being ignored while the count is
                // still small.
                // A rise that raises the loss it was meant to cover is self-harm: the extra
                // parity filled the shaping queue, and that queue's drops look exactly like
                // wire loss. Live 5 %-loss run: rho 0.070 -> 0.550 within one second while
                // cell_loss went 0.0348 -> 0.1084, and the larger hole count then held
                // wndHoles >= 8 and pinned the climb at RhoMax. Detect the pair (rho up, loss
                // up) and take the rise back. Cooldown limits another self-harm trigger;
                // it does not suppress hole-driven growth.
                if probeCooldown > 0 then probeCooldown <- probeCooldown - 1
                // Compare against the round eight rounds back. A rise of 0.05 together with a
                // loss step of 1.5x across eight rounds is the self-harm pair. A one-round
                // comparison cannot see it: rho crossed 0.070 -> 0.550 in about ten rounds of
                // +0.05 while the measured loss moved 2.4x over those rounds, i.e. ~9 % per
                // round, under any per-round threshold. Against an eight-round baseline the
                // same pair is 0.4 and 1.5x, which no noise produces.
                let rho8 = rhoHist.[histIdx]
                let loss8 = lossHist.[histIdx]
                let selfHarm =
                    histFill >= 8
                    && probeCooldown = 0
                    && rho > rho8 + 0.05
                    && loss8 > 0.0
                    && peerErasure > loss8 * 1.5
                    && rho8 > rhoFloor
                // Progress-per-byte sample: custody delta per sealed delta, EWMA 0.25.
                // sent==0 (idle) skips and holds eff; predicate below consumes eff/eff8.
                // No rise gate here: the pathology this pump exists for is rho *parked* at
                // its ceiling while parity buys no custody (L8 down: rho 0.26-0.28, holes
                // 1800+). Requiring rho to be rising over eight rounds made the branch
                // unreachable, because every branch that can move rho in that regime pulls
                // it down or holds it. Parity merely being above the floor, with holes still
                // named and custody falling against its own eight-round value, is the
                // evidence; the 0.02 step plus the four-round cooldown bound the damage.
                let prod = uniqueAcked - lastAcked
                let sent = sealedCells - lastSealed
                lastAcked <- uniqueAcked
                lastSealed <- sealedCells
                if sent > 0L then eff <- eff + (float prod / max 1.0 (float sent) - eff) * 0.25
                let eff8 = effHist.[histIdx]
                let progressPump =
                    histFill >= 8
                    && wndHoles >= 4.0
                    && probeCooldown = 0
                    // Only on a path the peer reports as lossy. Below this the holes are
                    // queue drop-tail, which the hole/idle branches already drain, and the
                    // pump there costs lossless goodput: Z0 uplink fell to 0.943x of OFF
                    // across three reps while rho_mean sat 0.023 against 0.031. The bound is
                    // the same one erasureFloor uses to decide a path is lossy.
                    && peerErasure > 0.01
                    && rho > floorEff + 0.02
                    && eff8 > 0.0
                    && eff < eff8 * 0.85
                rhoLastBranch <- 0
                if rho > rhoMax then
                    rhoLastBranch <- 1
                    rho <- rhoMax
                elif rho < floorEff then
                    rhoLastBranch <- 2
                    rho <- floorEff
                elif rho > limit then
                    rhoLastBranch <- 3
                    rho <- max limit (rho - 0.02)
                elif selfHarm then
                    rhoLastBranch <- 4
                    // Roll back to the eight-round baseline, but never below the floor: the floor
                    // is what covers the loss the peer actually reports and the holes the sender
                    // sees. Rolling back to rhoFloor alone produced a 0.020 <-> 0.217 sawtooth in
                    // the 5 %-loss matrix, and in every trough the decoder lacked parity: er_now
                    // froze at 746 pending erasures while tx_head = peer_ack and queued = 0, so
                    // the sender had nothing to do and the downlink fell 106.1 -> 7.4 Mbit/s.
                    rho <- min rhoMax (max floorEff rho8)
                    probeCooldown <- 8
                    // Restart the window from the rolled-back state, so the stale history that
                    // fired cannot fire again on the next round.
                    histFill <- 0
                elif progressPump then
                    rhoLastBranch <- 7
                    // Pull toward floorEff only: never below, never raises rho, max 0.02/round.
                    rho <- max floorEff (rho - 0.02)
                    probeCooldown <- 4
                elif wndNackReports >= 2.0 || wndHoles >= 8.0 then
                    rhoLastBranch <- 5
                    let measured = wndHoles / max 1.0 wndNackReports
                    // Proportional control: step scales with the error relative to the target,
                    // so a loss spike converges in one or two adaptation rounds instead of
                    // creeping up 0.03 at a time. Clamped: one round never moves more than
                    // 0.05 up / 0.06 down — drop-tail queue holes in carrier testbeds are
                    // indistinguishable from wire loss to the sender, so a slow climb caps how
                    // fast parity-induced queueing can compound itself there.
                    let err = (measured - targetHoles) / targetHoles
                    let step = 0.04 * err |> max -0.06 |> min 0.05
                    if measured < targetHoles * 0.3 then
                        // deep undershoot: parity clearly overshoots, step down faster
                        rho <- max floorEff (rho - 0.02)
                    elif abs err >= 0.3 then
                        // Queueing freeze: when sustained high rttRatio proves the delay is
                        // queueing (not wire loss), climbing rho adds parity to an already
                        // congested queue, worsening the very delay that caused the false
                        // erasure report. Freeze upward movement but allow downward correction.
                        let stepEff =
                            if queueingIndicator > 0.8 && step > 0.0 then 0.0
                            else step
                        // Deadband: without it, a measured rate marginally above target
                        // ratchets rho upward in small steps every round until it parks at
                        // the cap (zero-loss e2e: rho pinned at 0.55 on TUN drop-tail holes,
                        // uplink 156 -> 121 Mbit/s). Only errors large enough to matter move rho.
                        rho <- rho + stepEff |> max floorEff |> min limit
                    else
                        // Deadband decay: when the hole error is too small to act on but
                        // queueing is confirmed (sustained high rttRatio), the current rho
                        // is still over-provisioned for a lossless-shaped link. Decay
                        // proportionally to the queueing indicator so the controller
                        // actively drains toward the floor instead of parking in the
                        // deadband. Rate is bounded: at full queueing 0.008/round, at
                        // half 0.004/round. Never below floorEff. This is the active
                        // correction that complements the passive climb freeze above.
                        if queueingIndicator > 0.5 then
                            rhoLastBranch <- 5
                            let decay = 0.008 * queueingIndicator
                            rho <- max floorEff (rho - decay)
                    wndHoles <- wndHoles * 0.5
                    wndNackReports <- wndNackReports * 0.5
                else
                    rhoLastBranch <- 6
                    // With insufficient evidence for a hole response, decay toward the
                    // current floor. The floor still protects reported loss and holes.
                    // When queueing is confirmed, accelerate the decay proportionally:
                    // the parity is feeding a queue, not covering loss.
                    let idleDecay =
                        if queueingIndicator > 0.5 then 0.005 + 0.008 * queueingIndicator
                        else 0.005
                    rho <- max floorEff (rho - idleDecay)
                rhoBranches.[rhoLastBranch] <- rhoBranches.[rhoLastBranch] + 1L
                // decay the accumulators even when below the report threshold, so stale
                // evidence from a previous traffic phase cannot steer a new one. Snap to zero
                // below the deadband so the drift-down branch above stays reachable.
                wndHoles <- if wndHoles < 0.05 then 0.0 else wndHoles * 0.98
                wndNackReports <- if wndNackReports < 0.05 then 0.0 else wndNackReports * 0.98
                // Remember this round for the self-harm test above. Only window mode climbs on
                // hole evidence, so only window mode needs the ring.
                rhoHist.[histIdx] <- rho
                lossHist.[histIdx] <- peerErasure
                effHist.[histIdx] <- eff
                histIdx <- (histIdx + 1) &&& 7
                if histFill < 8 then histFill <- histFill + 1
            else
                let congested = rttRatio > 2.0
                // A standing queue alone must never hold redundancy at zero while the peer still
                // reports real loss and the path is not queued. Cover that erasure first.
                let neededFloor = min 0.40 target
                // Congestion (srtt well above minRtt) means the queue is ours. Climbing rho, or
                // parking it at 0.30, feeds the queue that produced the report (live: 4 220 boosters,
                // srtt 347 ms on a 115 ms path). Drain toward the floor; do not hold a 30 % tax.
                if congested && rho > max rhoFloor target + 0.01 then
                    rho <- max (max rhoFloor target) (rho - 0.04)
                elif rho < max rhoFloor neededFloor then
                    rho <- min (max rhoFloor target) (rho + 0.06)
                elif target > rho + 0.01 then
                    rho <- min target (rho + 0.08)
                elif target < rho - 0.01 then
                    rho <- max target (rho - 0.02)
        // A reliable TCP carrier hides most loss behind retransmission, so the reported rate
        // must never be read as pure "wire" truth: cap it where the controller can still
        // trust it. Above this the parity ratio only adds queueing, which the live run showed
        // as 0.92 reported loss, rho 0.65 and 400-790 ms SRTT (a self-feeding loop).
        erasure <- max 1e-4 (min 0.45 peerErasure)
    /// First-copy DATA/PARITY cells per step (not BOOSTERs), still in the window.
    let uniqueCells: int[] = Array.zeroCreate capacity
    // DATA can be selected from either the original queue or a repair fallback.
    // One bit per source slot records the first successful Seal, not queue origin.
    // Reuse follows encoder lifetime; custody alone must not clear this mask.
    let renderedData: uint16[] = Array.zeroCreate encoder.Capacity
    /// Steps the peer's WIN_ACK decoded bitmap confirmed (spec 6.10). Repair, extra parity
    /// and BOOSTER for them are pure waste, and they prove the hole below them. Cleared
    /// when the step is sealed again.
    let peerDecoded: bool[] = Array.zeroCreate encoder.Capacity
    /// Slots proved present by a valid precise NACK for the current sealed step.
    /// The receiver retains known sources until custody advances beyond that step.
    let peerKnownSlots: uint16[] = Array.zeroCreate encoder.Capacity
    let mutable uniqueRendered = 0L
    /// Unique cells in custody plus those of steps the peer has reported seeing (t_hi)
    /// that are still ahead of peer_ack. Client uplink rate samples use this.
    let mutable uniqueArrived = 0L
    /// Repair (spec 5.8): BOOSTER cells go before all other cells.
    /// Repair queue depth. A fixed 256 slots silently dropped repairs under a bursty
    /// 24 %-loss link, which is exactly when they matter.
    let repairCapacity = 1024
    let repairs = Queue<Candidate>(repairCapacity)
    /// Interactive steps (spec 16.3 CR-1): one small session-level reserve, sent before the
    /// bulk queue. Bulk leaves reserveSteps of the peer's step grant to it (CR-4: no grant
    /// already given to bulk is taken back).
    let urgent = Queue<Candidate>(64)
    static let urgentLimit = 64
    static let reserveSteps = 16UL
    let mutable fillingUrgent = false
    let mutable urgentFull = 0L
    let mutable urgentSteps = 0L
    let mutable urgentSources = 0L
    let mutable boostersSent = 0L
    /// Byte-conservation counters: cells the peer_ack passed before a path took them,
    /// and the high-water mark of the cell queues.
    let mutable droppedAcked = 0L
    let mutable queueHigh = 0
    /// Seal time per step, for the round-trip estimate (seal to ack) and per-step
    /// expected arrival (seal + RepairWait).
    let sealNs: int64[] = Array.zeroCreate encoder.Capacity
    /// First time a first-copy DATA cell of this step went to a path socket; 0 while the
    /// step has not rendered one. The RTT sample runs from here, not from sealNs: a cell
    /// can wait seconds in the sender's own pacing queue on a 256-path downlink, and
    /// counting that queue as path RTT ratcheted the windowed minimum, after which the
    /// group's sample interval, cwnd and pacing collapsed with it. Repair deadlines keep
    /// sealNs, which is the right clock for "expected arrival".
    let firstSendNs: int64[] = Array.zeroCreate encoder.Capacity
    /// Last BOOSTER (or DATA-repair) send time for the step; 0 if never repaired.
    let lastRepairNs: int64[] = Array.zeroCreate encoder.Capacity
    /// Last tail fallback attempt, including a no-op for an already known step.
    /// This schedules the next attempt without marking an unsent repair for Karn.
    let windowTailAttemptNs: int64[] = Array.zeroCreate encoder.Capacity
    /// BOOSTER seeds already used for this generation of the step (0..256).
    let repairCount: int[] = Array.zeroCreate encoder.Capacity
    /// Deficit remembered from a NACK until a due repair is sent.
    let pendingDeficit: int[] = Array.zeroCreate encoder.Capacity
    /// Deadline last inserted into dueQ for this step (stale heap entries are ignored).
    let nextDeadlineNs: int64[] = Array.zeroCreate encoder.Capacity
    /// Min-heap of (step, deadline): O(eligible), not O(in-flight).
    let dueQ = PriorityQueue<uint64, int64>()
    /// Steps sealAt as interactive (for the opt-in latency trace).
    let traced: bool[] = Array.zeroCreate capacity
    /// Bulk-queue steps that hold interactive sources spilled from a full reserve.
    let spilled: bool[] = Array.zeroCreate capacity
    let mutable spillPending = false
    let mutable srttNs = 100_000_000.0
    /// Jacobson/Karels EWMA of |sample − SRTT|; used with SRTT for the repair deadline.
    let mutable rttvarNs = 0.0
    /// Windowed minimum of clean RTT samples: the min of this bucket and minPrevNs.
    let mutable minCurNs = Int64.MaxValue
    let mutable minPrevNs = Int64.MaxValue
    let mutable minSinceNs = 0L
    /// Minima of the five 10 s buckets before the current one: minPrevNs is their min,
    /// so the window is 60 s. It used to be one previous bucket (10-20 s), and that
    /// window ratcheted on a bulk downlink: samples are seal-to-cumulative-ack, so
    /// head-of-line waits behind a slow path inflate them; any bucket whose samples
    /// all sat under 3 x min became the new minimum one rotation later, and an idle gap
    /// of two buckets reset the minimum to unknown, after which the first (inflated)
    /// burst sample re-seeded it. Live link: minrtt 310 -> 1499/1646 ms within a few
    /// minutes while TCP RTT stayed ~330 ms; the 1.05 x minRTT repair wait grew with
    /// it, holes took seconds to repair, and the credit window stalled behind them.
    let minOlder: int64[] = Array.create 5 Int64.MaxValue
    let mutable minOlderAt = 0
    /// Start a new 10 s bucket. Only buckets that saw samples enter the window, so an
    /// idle link (whose RTT has not changed) neither forgets the minimum nor lets a few
    /// burst-start samples replace it: it rises only after five sampled buckets
    /// (50+ s with samples) all sat above it, e.g. a real route change.
    let mutable minLastSampleNs = 0L
    let rotateMin (now: int64) =
        // Buckets measure time with samples: an idle gap (> 2 s without one) does not
        // age the window, else each short burst after a pause filled a whole bucket.
        let gap = now - minLastSampleNs
        if minLastSampleNs > 0L && gap > 2_000_000_000L then minSinceNs <- minSinceNs + gap
        minLastSampleNs <- now
        if now - minSinceNs >= 10_000_000_000L then
            if minCurNs <> Int64.MaxValue then
                minOlder.[minOlderAt] <- minCurNs
                minOlderAt <- (minOlderAt + 1) % minOlder.Length
                let mutable p = Int64.MaxValue
                for v in minOlder do p <- min p v
                minPrevNs <- p
            minCurNs <- Int64.MaxValue
            minSinceNs <- now
    let mutable rttSkipped = 0L
    /// SRTT estimates the path RTT, so it cannot sit below the smallest RTT
    /// actually observed. The 100 ms initial value otherwise stayed under a
    /// first 300 ms sample for many acks (rtt_skipped stays high), and every
    /// deadline derived from SRTT was short.
    let clampSrttToObservedMin () =
        let observed = min minCurNs minPrevNs
        // `SrttNs >= MinRttNs` is a product invariant, not a preference. The first
        // window used to be exempt so one large sample would not erase the EWMA
        // smoothing; that exemption let a live 310 ms link report srtt=189 for as
        // long as the 10 s bucket had not rolled, because the clamp only ran from
        // the two sampling branches. Clamp whenever an observed minimum exists.
        if observed <> Int64.MaxValue && srttNs < float observed then
            srttNs <- float observed
    let mutable repairRepeats = 0L
    /// BOOSTERs sent for a step whose first copy later arrived (ack sooner than minRTT after the repair).
    let mutable spuriousRepairs = 0L
    /// Extra reorder window beyond minRTT/4, grown when a repair was spurious.
    let mutable reoExtraNs = 0L
    /// When true (server downlink), mid-window holes use RACK evidence (t_hi).
    /// Only consulted when newRepair is on.
    let mutable evidenceRepair = false
    /// Opt-in per-step / evidence / tail-timer scheduler. Off = main's span OnNack,
    /// 1.05×minRTT wait, and Karn over the last repair range, exactly.
    let mutable newRepair = false
    /// Main (flag-off) repair-range state: one BOOSTER span, one wait clock.
    let mutable repairLo = 0UL
    let mutable repairSpan = 0
    let mutable repairSeq = 0
    let mutable repairNs = 0L
    let mutable repairDeficit = 0
    /// When a BOOSTER for this step was sealed (0: none in this generation).
    let boostSentNs: int64[] = Array.zeroCreate encoder.Capacity
    let mutable lastSourceNs = 0L
    let mutable lastHeartbeatNs = 0L

    let index (t: uint64) = int (t &&& uint64 (capacity - 1))

    let refreshUniqueArrived () =
        let mutable n = uniqueAcked
        if peerSeenHi >= peerAck && encoder.Head > 0UL then
            let last = min peerSeenHi (encoder.Head - 1UL)
            let mutable step = peerAck
            while step <= last do
                n <- n + int64 uniqueCells.[index step]
                step <- step + 1UL
        uniqueArrived <- n


    /// Drop queued originals already made obsolete by acknowledgement or repair.
    let pruneQueueHead () =
        let mutable c = Unchecked.defaultof<Candidate>
        let obsolete (candidate: Candidate) =
            candidate.Step < peerAck
            || peerDecoded.[int (candidate.Step % uint64 peerDecoded.Length)]
        let alreadySent (candidate: Candidate) =
            windowMode && candidate.Kind = CellType.Data
            && (renderedData.[int (candidate.Step % uint64 renderedData.Length)]
                &&& (1us <<< int candidate.Index)) <> 0us
        while urgent.TryPeek(&c) && (obsolete c || alreadySent c) do
            if obsolete c then droppedAcked <- droppedAcked + 1L
            urgent.Dequeue() |> ignore
        while queue.TryPeek(&c) && (obsolete c || alreadySent c) do
            if obsolete c then droppedAcked <- droppedAcked + 1L
            queue.Dequeue() |> ignore

    let seal (k: int) (small: bool) =
        let target = if fillingUrgent then urgent else queue
        let wasUrgent = fillingUrgent
        if fillingUrgent then
            urgentSteps <- urgentSteps + 1L
            urgentSources <- urgentSources + int64 k
        fillingUrgent <- false
        let t = encoder.Seal k
        traced.[index t] <- wasUrgent
        if wasUrgent then Trace.record Trace.Seal t 0us k
        let si = int (t % uint64 sealNs.Length)
        spilled.[index t] <- spillPending && not wasUrgent
        spillPending <- false
        renderedData.[si] <- 0us
        repairEmitted.[si] <- 0us
        peerDecoded.[si] <- false
        peerKnownSlots.[si] <- 0us
        sealNs.[si] <- clock.FreshNs()
        firstSendNs.[si] <- 0L
        lastRepairNs.[si] <- 0L
        windowTailAttemptNs.[si] <- 0L
        repairCount.[si] <- 0
        pendingDeficit.[si] <- 0
        nextDeadlineNs.[si] <- 0L
        let m =
            if windowMode then
                // Proactive parity is per window, sized on source symbols. rho is a ratio of
                // parity cells to source symbols, so each step contributes its k to one shared
                // accumulator and every step releases the share accumulated so far. A parity
                // snapshot is authenticated metadata of the window's sealed tail at render
                // time, so early parities cover a shorter tail and later ones the longer one;
                // none is ever invalidated by the window continuing to fill. A small step adds
                // its legacy minimum, which scales naturally with the window position of the
                // step: a mid-window flush protects only the tail that exists.
                acc <- acc + float k * rho
                let share = min 48 (int (floor acc))
                acc <- acc - float share
                if small then max share (max (int (ceil (float k * rho))) smallParities.[k])
                else share
            elif small then max (int (ceil (float k * rho))) smallParities.[k]
            else
                acc <- acc + float k * rho
                let m = min 48 (int (floor acc))
                acc <- acc - float m
                m
        stepParities.[index t] <- byte m
        fillParity.[index t] <- byte m
        stepFlags.[index t] <- (if small then MetaFlags.EndOfBurst else MetaFlags.None)
        for s in 0 .. k - 1 do target.Enqueue { Kind = CellType.Data; Step = t; Index = byte s; Span = 0uy; Round = 0uy }
        for p in 0 .. m - 1 do target.Enqueue { Kind = CellType.Parity; Step = t; Index = byte p; Span = 0uy; Round = 0uy }
        sealedCells <- sealedCells + int64 (k + m)
        let qn = queue.Count + urgent.Count
        if qn > queueHigh then queueHigh <- qn
        filled <- 0
        t

    member _.Direction = dir
    /// Current parity ratio; changes only when `FecAdaptive` is on.
    member _.Rho = rho
    /// The peer's reported erasure rate of this direction (0..1).
    member _.CellLoss = peerErasure
    member _.RhoControl =
        { Rounds = rhoRounds; Mean = rhoMean; P95 = rhoP95; PeerErasure = peerErasure
          LossBase = lossBase; Holes = rhoHoles; Reports = rhoReports
          Floor = rhoFloorSnapshot; Limit = rhoLimitSnapshot; LastBranch = rhoLastBranch
          BranchCounts = Array.copy rhoBranches
          PreciseLanes = nackPrecise; OtherLanes = nackOther; UnknownLanes = nackUnknown
          QueueingIndicator = queueingIndicatorSnapshot; Eff = eff }
    member _.SymbolSize = symbolSize
    /// Bytes still sitting in the send queues. Credit grants are not included.
    member _.QueuedBytes = int64 (queue.Count + urgent.Count + repairs.Count) * int64 symbolSize
    /// Backing-array capacity, excluding managed headers. Symbols belong to the encoder.
    member _.QueueMemoryBytes =
        let candidates = queue.EnsureCapacity(0) + repairs.EnsureCapacity(0) + urgent.EnsureCapacity(0)
        int64 candidates * int64 (System.Runtime.CompilerServices.Unsafe.SizeOf<Candidate>())
        + int64 (dueQ.EnsureCapacity(0)) * int64 (System.Runtime.CompilerServices.Unsafe.SizeOf<ValueTuple<uint64, int64>>())
    member _.PeerAck = peerAck
    member _.GrantLimit = grantLimit
    member _.Head = encoder.Head
    member _.Queued = queue.Count + urgent.Count
    member _.UrgentQueued = urgent.Count
    /// Interactive sources that took the bulk path because the interactive reserve was full.
    member _.UrgentFull = urgentFull
    member _.NoteUrgentFull() =
        urgentFull <- urgentFull + 1L
        spillPending <- true
    /// True when the next data cell is interactive: the urgent queue, or a bulk
    /// step that only exists because the interactive reserve was full.
    member _.InteractiveWaiting =
        if urgent.Count > 0 then true
        else
            let mutable c = Unchecked.defaultof<Candidate>
            queue.TryPeek(&c) && spilled.[index c.Step]
    member _.UrgentSteps = urgentSteps
    member _.UrgentSources = urgentSources
    member _.CellsSent = cellsSent
    member _.WindowParityFrames = windowParityFrames
    member _.WindowRepairFrames = windowRepairFrames
    member _.WindowRepairRepeatFrames = windowRepairRepeatFrames
    member _.DataFirst = dataFirst
    member _.DataRetry = dataRetry
    member _.RepairFirst = repairFirst
    member _.RepairRepeat = repairRepeat
    member _.RepairFirstWasDataFirst = repairFirstWasDataFirst
    member _.ParityInitial = parityInitial
    /// This method must run on the session owner, which owns all three rings.
    member _.CauseSteps(maxEntries: int) =
        let limit = max 0 maxEntries
        let entries = ResizeArray<TxCauseStep>(min limit encoder.Capacity)
        let mutable step = peerAck
        let mutable truncated = false
        while step < encoder.Head && not truncated do
            let k = encoder.StepUsed step
            if k > 0 then
                if entries.Count >= limit then truncated <- true
                else
                    let si = int (step % uint64 renderedData.Length)
                    entries.Add({ Step = step; Used = k; FirstDataMask = renderedData.[si]
                                  RepairEverMask = repairEmitted.[si]; PeerKnownMask = peerKnownSlots.[si] })
            step <- step + 1UL
        struct (entries.ToArray(), truncated)
    /// Cells sealed into the queues, cells dropped because peer_ack passed them, and the
    /// high-water mark of the cell queues.
    member _.SealedCells = sealedCells
    member _.DroppedAcked = droppedAcked
    member _.QueueHigh = queueHigh
    /// First-copy DATA/PARITY cells the peer has in custody.
    member _.UniqueAcked = uniqueAcked
    /// Successfully rendered/sealed first DATA identities and initial queued PARITY.
    /// Monotonic generation accounting, not socket submission or delivery evidence.
    /// Extra RenderFill PARITY and BOOSTER copies are intentionally excluded.
    member _.UniqueRendered = uniqueRendered
    /// Custody cells plus first-copy cells of steps the peer has reported seeing
    /// (WIN_ACK t_hi) even if a hole still sits at the frontier. An in-order
    /// high-water: steps between peer_ack and t_hi are counted as arrived.
    /// Client uplink RateGroup samples use this so pace_bw can track the
    /// bottleneck before cumulative peer_ack catches up.
    member _.UniqueArrived = uniqueArrived
    member _.Erasure = erasure

    /// True while a step is half filled. A source then joins that step whatever the three
    /// resources below say, so a refusal mask printed in that state would name a refusal
    /// that cannot happen.
    member _.FillStepOpen = filled > 0

    /// The peer's step grant still has room for one more ordinary step.
    member _.FillGrantRoom =
        encoder.Head + min reserveSteps ((grantLimit - min grantLimit peerAck) / 8UL) < grantLimit

    /// The encoder keeps a capacity reserve symmetric to the grant reserve: without it a
    /// bulk run can occupy every encoder step, locking interactive sources and close frames
    /// out at a filled = 0 step boundary.
    member _.FillEncoderRoom =
        encoder.HeldSteps + min (int reserveSteps) (encoder.Capacity / 8) < encoder.Capacity

    /// Both limits gate new ordinary steps. A step already open can exceed them when sealed.
    member _.FillQueueRoom = queue.Count < queueLimit && queue.Count < ordinaryLimit

    /// True when a new bulk source can go into the current step now (window and peer grant).
    /// A new step also waits while the ordinary soft limit is reached: local input stays in
    /// the local sockets (back-pressure to the application) instead of in this queue.
    /// The three named members are the same expressions this gate uses, so the printed
    /// register in Describe() cannot drift from the decision.
    member this.CanFill =
        filled > 0
        || (this.FillGrantRoom && this.FillEncoderRoom && this.FillQueueRoom)

    /// True when a new interactive source can go out now: real step grant and the reserve.
    member _.CanFillUrgent =
        // A half-filled ordinary (bulk) step may host an interactive source only while
        // the urgent reserve has room; otherwise seal it and open a real urgent step so
        // urgentLimit stays an upper bound.
        (filled > 0 && (fillingUrgent || urgent.Count < urgentLimit))
        || (encoder.Head < grantLimit && encoder.HeldSteps < encoder.Capacity && urgent.Count < urgentLimit)

    /// True when a FIN/RST source can go out now. Spec 6.10b.4: the close reserve is
    /// independent of ordinary data credit, and a full bulk (or urgent) cell queue must not
    /// block the end. Only the peer's step grant and encoder capacity may wait. A close
    /// source always starts (or joins) an interactive step, so it is sent before bulk cells.
    /// Close deliberately bypasses urgentLimit: that limit bounds ordinary interactive
    /// sources, while the close reserve is independent (spec 6.10b.4). Applying urgentLimit
    /// here would let a saturated interactive queue starve FIN/RST, which this reserve exists
    /// to prevent. A flow that needs close shaping must get its own reserved slots, not share
    /// this bound.
    member _.CanFillClose =
        (filled > 0 && fillingUrgent)
        || (encoder.Head < grantLimit && encoder.HeldSteps < encoder.Capacity)

    /// The symbol of the next source slot. The caller writes user bytes from offset 16 on.
    /// An interactive source puts its step into the interactive queue. forClose seals a
    /// partial bulk step first so the end is not stuck behind queueLimit bulk cells.
    member this.TryBeginSource(symbol: byref<Span<byte>>, interactive: bool, ?forClose: bool) =
        let close = defaultArg forClose false
        if close && filled > 0 && not fillingUrgent then seal filled true |> ignore
        elif not interactive && not close && fillingUrgent && filled > 0 then seal filled true |> ignore
        let can =
            if close then this.CanFillClose
            elif interactive then this.CanFillUrgent
            else this.CanFill
        if not can then false
        else encoder.TryGetFillSlot(filled, &symbol)

    member this.TryBeginSource(symbol: byref<Span<byte>>) = this.TryBeginSource(&symbol, false)

    /// Commit the source begun last: write its envelope and zero the tail. Return the step
    /// the source belongs to.
    member _.CommitSource(e: SourceEnvelope, interactive: bool) =
        let mutable symbol = Span<byte>.Empty
        if not (encoder.TryGetFillSlot(filled, &symbol)) then invalidOp "no source slot is open"
        SourceEnvelope.write e symbol
        symbol.Slice(Layout.EnvelopeLength + e.RealLength).Clear()
        let t = encoder.Head
        if filled = 0 then lastSourceNs <- clock.NowNs()
        filled <- filled + 1
        // An interactive source marks its step urgent; the step seals at the end of the
        // input round (Flush, 0-wait) or when full, so one round's sources share a step.
        if interactive then fillingUrgent <- true
        if filled = CodeGraph.SlotsPerStep then seal filled false |> ignore
        t

    member this.CommitSource(e: SourceEnvelope) = this.CommitSource(e, false)

    /// Seal a partly filled step (input paused: 0-wait flush).
    member _.Flush() =
        if filled > 0 then seal filled true |> ignore

    /// Authenticated meta from the peer: its custody frontier and grant (spec 6.9.2, 6.9.3).
    /// ack beyond our head is invalid and changes nothing.
    member _.OnPeerAck(ack: uint64, grant: uint16) =
        if ack <= encoder.Head then
            if ack > peerAck then
                // Round-trip estimate from seal to custody of the newest acked step.
                // Karn: only a never-repaired step measures the path. A sample
                // taken behind a repair of *that* step measures the wait, not
                // the path, and would stretch later deadlines. A repair of a
                // neighbour must not silence sampling globally (8-path first
                // echo: one early BOOSTER made rtt_skipped 191, SRTT stuck at
                // 100 ms, minRTT unset until the burst ended). Of a jump, use
                // the newest never-repaired step so older gaps do not enter
                // SRTT. Credit unique cells before Release may drop StepUsed.
                let mutable tAck = peerAck
                while tAck < ack do
                    uniqueAcked <- uniqueAcked + int64 uniqueCells.[index tAck]
                    uniqueCells.[index tAck] <- 0
                    tAck <- tAck + 1UL
                let now = clock.NowNs()
                if newRepair then
                    // A BOOSTER cannot complete a minRTT after it was sent: an earlier
                    // ack is the original first copy arriving — the repair was spurious.
                    let minRtt = min minCurNs minPrevNs
                    let mutable tSp = peerAck
                    while tSp < ack do
                        let bi = int (tSp % uint64 boostSentNs.Length)
                        let sentAt = boostSentNs.[bi]
                        if sentAt > 0L && minRtt <> Int64.MaxValue && now - sentAt < minRtt then
                            spuriousRepairs <- spuriousRepairs + 1L
                            // RACK: a spurious repair means the reorder window was too short.
                            reoExtraNs <- min (minRtt - minRtt / 4L) (reoExtraNs + minRtt / 4L)
                        boostSentNs.[bi] <- 0L
                        tSp <- tSp + 1UL
                    let mutable tSamp = ack
                    let mutable back = 0
                    let mutable foundClean = false
                    let mutable sealAt = 0L
                    while tSamp > peerAck && back < 16 && not foundClean do
                        tSamp <- tSamp - 1UL
                        back <- back + 1
                        let si = int (tSamp % uint64 lastRepairNs.Length)
                        if lastRepairNs.[si] = 0L then
                            foundClean <- true
                            sealAt <- sealNs.[int (tSamp % uint64 sealNs.Length)]
                    if not foundClean then rttSkipped <- rttSkipped + 1L
                    elif now - sealAt > 0L then
                        let sentAt = firstSendNs.[int (tSamp % uint64 firstSendNs.Length)]
                        let sample = now - (if sentAt > 0L then sentAt else sealAt)
                        let m = min minCurNs minPrevNs
                        // A step sealed before the handshake finished can be acked
                        // tens of seconds later. That seal-to-ack gap is not a path
                        // RTT; taking it as the RFC 6298 seed pinned SRTT and MinRtt
                        // at 30 s on the live link and made every deadline absurd.
                        if m = Int64.MaxValue && sample > 2_000_000_000L then
                            rttSkipped <- rttSkipped + 1L
                        else
                            let used =
                                if m = Int64.MaxValue then sample
                                else min sample (3L * m)
                            // RFC 6298 §2.2: the first clean sample becomes SRTT itself,
                            // and half of it becomes RTTVAR.
                            if rttvarNs = 0.0 then
                                srttNs <- float used
                                rttvarNs <- float used / 2.0
                            else
                                let err = float used - srttNs
                                rttvarNs <- rttvarNs + (abs err - rttvarNs) / 4.0
                                srttNs <- srttNs + (float used - srttNs) / 8.0
                            rotateMin now
                            if m <> Int64.MaxValue && sample > 3L * m then
                                // Far above the established minimum: the sender's own
                                // queue or a stall, not path RTT. Do not raise the
                                // windowed minimum, so a stretch of queueing samples
                                // cannot ratchet it (and the group's timers with it).
                                ()
                            elif sample < minCurNs then minCurNs <- sample
                            clampSrttToObservedMin ()
                else
                    // Main Karn: only a step that was never repaired measures the
                    // path. Of a jump, use the newest never-repaired step: a repair
                    // of a neighbour must not silence sampling globally. Checking
                    // only ack - 1 did exactly that under four-path bulk, where a
                    // BOOSTER covers the newest step most of the time and
                    // rtt_skipped ran at ~95/s while SRTT froze.
                    let mutable tSamp = ack
                    let mutable back = 0
                    let mutable foundClean = false
                    let mutable sealAt = 0L
                    // Bound the walk to the sixteen newest steps. A BOOSTER covers the
                    // newest step and occasionally its neighbour, so a two-step walk
                    // skipped nearly every ack under four-path bulk. Sixteen steps still
                    // cannot reach past a blackout (where every step was repaired and
                    // the sample would measure the gap), but leaves enough room to find
                    // a clean step when a bulk ack advances many steps at once.
                    while tSamp > peerAck && back < 16 && not foundClean do
                        tSamp <- tSamp - 1UL
                        back <- back + 1
                        let si = int (tSamp % uint64 lastRepairNs.Length)
                        if lastRepairNs.[si] = 0L then
                            foundClean <- true
                            sealAt <- sealNs.[int (tSamp % uint64 sealNs.Length)]
                    let newestSeal =
                        if ack > 0UL then sealNs.[int ((ack - 1UL) % uint64 sealNs.Length)]
                        else 0L
                    // Karn over the newest step: only "every step in the walk was
                    // repaired" makes the ack unusable. Comparing repairNs with the
                    // newest seal cannot work: a NACK in this same WIN_ACK stamps
                    // repairNs to now, so that test fires on every ack that also
                    // reports a hole.
                    if not foundClean then rttSkipped <- rttSkipped + 1L
                    else
                        let sentAt = firstSendNs.[int (tSamp % uint64 firstSendNs.Length)]
                        let sample = now - (if sentAt > 0L then sentAt else sealAt)
                        if sample > 0L then
                            let m = min minCurNs minPrevNs
                            if m = Int64.MaxValue && sample > 2_000_000_000L then
                                rttSkipped <- rttSkipped + 1L
                            else
                                let used =
                                    if m = Int64.MaxValue then sample
                                    else min sample (3L * m)
                                if rttvarNs = 0.0 then
                                    srttNs <- float used
                                    rttvarNs <- float used / 2.0
                                else
                                    let err = float used - srttNs
                                    rttvarNs <- rttvarNs + (abs err - rttvarNs) / 4.0
                                    srttNs <- srttNs + (float used - srttNs) / 8.0
                                rotateMin now
                                if m <> Int64.MaxValue && sample > 3L * m then
                                    // Same guard as the repair branch above.
                                    ()
                                elif sample < minCurNs then minCurNs <- sample
                                clampSrttToObservedMin ()
                peerAck <- ack
                if ack > 0UL then peerSeenHi <- max peerSeenHi (ack - 1UL)
                clampSrttToObservedMin ()
                refreshUniqueArrived ()
                if windowMode then
                    windowRepairs.AdvanceAck ack |> ignore
                    encoder.Release ack
                elif ack > CodeGraph.HistorySpan then encoder.Release(ack - CodeGraph.HistorySpan)
            // The grant is relative to THIS report's own ack: a late (reordered) report with an
            // older ack must not be applied to a newer peerAck (that would amplify the grant).
            let available = UInt64.MaxValue - ack
            let limit = if uint64 grant > available then UInt64.MaxValue else ack + uint64 grant
            if limit > grantLimit then grantLimit <- limit

    /// Set the first grant (SERVER_INIT rx_win_grant0 or the peer's first cell).
    member _.InitialGrant(limit: uint64) = if limit > grantLimit then grantLimit <- limit

    /// The peer's report of its erasure rate of our cells.
    member _.OnPeerErasure(q16: uint16, ?q95: uint16) =
        let mean = float q16 / 65536.0
        let burst = float (defaultArg q95 q16) / 65536.0
        let before = erasure
        // Refresh the queueing ratio the rho controller reads: a real minRtt sample and a
        // srtt above it mean this direction is queueing behind its own sends.
        let minRtt = min minCurNs minPrevNs
        if minRtt <> Int64.MaxValue && minRtt > 0L then
            rttRatio <- srttNs / float minRtt
        adaptRho mean burst
        if abs (erasure - before) > 0.01 then
            for k in 1 .. 16 do smallParities.[k] <- SmallStep.parities k erasure

    member _.SrttNs =
        // Last line of defence: the invariant must hold for every reader, even
        // on an ack path that produced no new sample (idle downlink).
        let observed = min minCurNs minPrevNs
        if observed <> Int64.MaxValue && srttNs < float observed then float observed else srttNs
    /// Windowed minimum RTT sample (Int64.MaxValue before the first clean sample).
    member _.MinRttNs = min minCurNs minPrevNs
    /// RTT samples skipped by the Karn rule.
    member _.RttSkipped = rttSkipped
    /// Times a step was repaired again after its last-repair wait ran out.
    member _.RepairRepeats = repairRepeats
    /// Wait between repair rounds. Flag off: main's 1.05 × path minRTT (else 1.05 × SRTT).
    /// Flag on: SRTT + 4·RTTVAR, floored at 1.25×minRTT and capped at 4×minRTT; used
    /// only as the tail-loss timer. Mid-window holes are evidence-driven.
    /// This value itself does not depend on `RepairClockMode`. That switch changes the basis
    /// of the two deadline sites — tail deadline and window-repair cooldown — from SRTT to
    /// 1.25 × minRTT, so an inflated SRTT cannot stretch the repair clock.
    member _.RepairWaitNs =
        let m = min minCurNs minPrevNs
        if m = Int64.MaxValue then 1.05 * srttNs
        elif not newRepair then 1.05 * float m
        else
            let wait = max srttNs (float m) + 4.0 * rttvarNs
            min (max wait (1.25 * float m)) (4.0 * float m)
    member _.NewRepair
        with get () = newRepair
        and set v = newRepair <- v
    /// RACK reorder window: minRTT/4, growing toward minRTT as repairs prove spurious.
    member _.ReoWndNs =
        let m = min minCurNs minPrevNs
        if m = Int64.MaxValue then 0L
        else min m (m / 4L + reoExtraNs)
    member _.PeerSeenHi = peerSeenHi
    member _.EvidenceRepair
        with get () = evidenceRepair
        and set v = evidenceRepair <- v
    member _.BoostersSent = boostersSent
    member _.SpuriousRepairs = spuriousRepairs
    member _.RttVarNs = rttvarNs

    /// WIN_ACK t_hi: the peer has seen a cell of this step (or below). Cumulative
    /// peer_ack alone cannot show that a later step arrived while a hole sits
    /// at the frontier.
    member _.OnPeerSeen(thi: uint64) =
        if thi > peerSeenHi then
            peerSeenHi <- thi
            refreshUniqueArrived ()

    /// The peer's selective ack (spec 6.10): bit j of b0..b3 is step t_lo + 1 + j decoded
    /// on its own. Two uses: never repair a step the peer already has, and read the
    /// frontier's hole off the bitmap instead of waiting a whole round trip for a NACK.
    member this.OnPeerDecodedBitmap(ackLo: uint64, b0: uint64, b1: uint64, b2: uint64, b3: uint64) =
        if b0 <> 0UL || b1 <> 0UL || b2 <> 0UL || b3 <> 0UL then
            let mutable highest = 0UL
            let mutable count = 0
            for j in 0 .. 255 do
                let bits = if j < 64 then b0 elif j < 128 then b1 elif j < 192 then b2 else b3
                if (bits >>> (j % 64)) &&& 1UL <> 0UL then
                    let t = ackLo + 1UL + uint64 j
                    if t >= peerAck && t < encoder.Head then
                        peerDecoded.[int (t % uint64 peerDecoded.Length)] <- true
                        // A repair already queued for this step is no longer a target: the peer
                        // stated it holds the step complete, so keeping the candidate would
                        // spend the single repair slot and the per-path budget on a step that
                        // needs nothing while a real hole waits behind it.
                        if windowMode then windowRepairs.CancelStep t
                        highest <- t
                        count <- count + 1
            // Three decoded steps above the frontier prove the frontier's copies are not
            // merely reordered: later cells already crossed the link and decoded.
            if not newRepair && count >= 3 && highest >= ackLo + 4UL then
                if windowMode then this.ArmWindowProvenHole(max peerAck ackLo)
                else this.ArmProvenHole ackLo

    /// Close a proven frontier hole now instead of after the 1.05 x minRTT NACK timer.
    /// Only when the reorder window since the step's first copy has already passed, so a
    /// late-but-healthy cell is never retransmitted on a guess.
    member private this.ArmProvenHole(t: uint64) =
        let si = int (t % uint64 sealNs.Length)
        if not windowMode && t >= peerAck && t < encoder.Head && encoder.StepUsed t > 0
           && not peerDecoded.[si] && repairs.Count < repairCapacity then
            let now = clock.FreshNs()
            let minRtt = min minCurNs minPrevNs
            let sentAt = firstSendNs.[si]
            let reference = if sentAt > 0L then sentAt else sealNs.[si]
            let waited =
                minRtt <> Int64.MaxValue
                && reference > 0L
                && now - reference >= minRtt + int64 this.ReoWndNs
            // At most one bitmap-triggered micro-repair per step per RTT. The bitmap rides
            // every WIN_ACK (10 ms) and at 24 % loss the frontier lags almost always, so
            // without this cooldown the same hole was re-armed on every report: the live run
            // emitted 26 402 BOOSTERs for a handful of holes.
            let cooled =
                lastRepairNs.[si] = 0L
                || now - lastRepairNs.[si] >= max 100_000_000L minRtt
            if waited && cooled then
                if lastRepairNs.[si] > 0L then repairRepeats <- repairRepeats + 1L
                lastRepairNs.[si] <- now
                pendingDeficit.[si] <- 0
                nextDeadlineNs.[si] <- 0L
                repairLo <- t
                repairSpan <- 1
                repairNs <- now
                repairDeficit <- 1
                // One BOOSTER per proven hole per cooldown. Two copies on every report added a
                // second full copy of the wire load on top of rho, on a link whose queueing is
                // exactly what widening rho should relieve.
                let n = 1
                if repairCount.[si] + n <= 256 then
                    for i in 0 .. n - 1 do
                        repairs.Enqueue
                            { Kind = CellType.Booster; Step = t; Index = byte (repairCount.[si] + i)
                              Span = 1uy; Round = byte n }
                    repairCount.[si] <- repairCount.[si] + n

    /// Close a proven frontier hole in window mode through the window repair ledger,
    /// instead of waiting for the NACK timer. The evidence is the same as
    /// `ArmProvenHole` — three decoded steps above the frontier prove the frontier's
    /// copies were not merely reordered — but the repair is requested from
    /// `windowRepairs` so the window codec's per-slot ledger and its single active
    /// repair stay intact. The legacy BOOSTER path is untouched: `ArmProvenHole` keeps
    /// its `not windowMode` guard, because the window codec's `TryRenderBooster`
    /// returns false and a raw BOOSTER enqueued on the legacy queue would never drain.
    /// Arming writes no stamp; the cooldown read here is written when a window repair
    /// for the step actually renders (`TryRenderNext`), so it cannot drift.
    member private this.ArmWindowProvenHole(t: uint64) =
        let si = int (t % uint64 sealNs.Length)
        if windowMode && t >= peerAck && t < encoder.Head && encoder.StepUsed t > 0
           && not peerDecoded.[si] then
            let now = clock.FreshNs()
            let minRtt = min minCurNs minPrevNs
            let sentAt = firstSendNs.[si]
            let reference = if sentAt > 0L then sentAt else sealNs.[si]
            let waited =
                minRtt <> Int64.MaxValue
                && reference > 0L
                && now - reference >= minRtt + int64 this.ReoWndNs
            // At most one bitmap-triggered window repair per step per RTT, mirroring
            // `ArmProvenHole`: the bitmap rides every WIN_ACK (10 ms), so without this
            // the same frontier hole is re-armed on every report. The ledger's own
            // cooldown stacks on top; this only bounds the arming rate.
            let cooled =
                lastRepairNs.[si] = 0L
                || now - lastRepairNs.[si] >= max 100_000_000L minRtt
            if waited && cooled then
                let k = encoder.StepUsed t
                let mask = uint16 ((1u <<< k) - 1u) &&& ~~~peerKnownSlots.[si]
                if mask <> 0us && not (windowRepairs.TryRequest(t, mask)) then
                    invalidOp "window repair capacity invariant violated"

    /// Deadline for step t: if a later-sealed step has been seen, wait until
    /// that step's seal + minRTT + reo_wnd (it has already been acknowledged,
    /// and a short reorder window remains). Otherwise this is a tail loss:
    /// seal + RepairWait. A previous repair of this step also waits RepairWait.
    member private this.DueAt(t: uint64) =
        let si = int (t % uint64 sealNs.Length)
        let sealAt = sealNs.[si]
        let last = lastRepairNs.[si]
        let minRtt = min minCurNs minPrevNs
        let tail = int64 this.RepairWaitNs
        let later = peerSeenHi
        let first =
            if evidenceRepair && later > t && later < encoder.Head then
                let li = int (later % uint64 sealNs.Length)
                let laterSeal = sealNs.[li]
                if laterSeal > 0L then laterSeal + minRtt + this.ReoWndNs
                else sealAt + tail
            else sealAt + tail
        if last = 0L then first else max first (last + tail)

    /// Per-step eligibility. No minRTT sample means no expected arrival.
    /// Seeing a later step never itself creates eligibility: the reorder
    /// (or tail) deadline must also have passed.
    member private this.StepDue(t: uint64, now: int64) =
        let si = int (t % uint64 sealNs.Length)
        let sealAt = sealNs.[si]
        let minRtt = min minCurNs minPrevNs
        minRtt <> Int64.MaxValue && t >= peerAck && t < encoder.Head && encoder.StepUsed t > 0
        && sealAt > 0L && now >= this.DueAt t

    /// Record a NACK against step t and insert it into the deadline heap.
    member private this.ArmStep(t: uint64, deficit: int) =
        if t < peerAck || t >= encoder.Head || encoder.StepUsed t = 0 || deficit < 1
           || peerDecoded.[int (t % uint64 peerDecoded.Length)] then ()
        else
            let si = int (t % uint64 sealNs.Length)
            let sealAt = sealNs.[si]
            if sealAt <= 0L then ()
            else
                pendingDeficit.[si] <- max pendingDeficit.[si] deficit
                let dueAt = this.DueAt t
                if nextDeadlineNs.[si] <> dueAt then
                    nextDeadlineNs.[si] <- dueAt
                    dueQ.Enqueue(t, dueAt)

    /// Send a due step's own deficit as BOOSTERs (or DATA once 256 seeds are used).
    member private this.SendStepRepair(t: uint64, now: int64) =
        let si = int (t % uint64 sealNs.Length)
        let deficit = pendingDeficit.[si]
        if deficit < 1 then ()
        else
            let room = max 0 (repairCapacity - repairs.Count)
            // One or two cells per missing rank is enough: a BOOSTER repairs a rank, not a
            // packet. The old `1 - min 0.9 erasure` divisor exploded to 30-64 copies per hole
            // as soon as the peer's estimate climbed (the live run emitted 26 402 BOOSTERs in
            // 40 s, ~700/s, which queued the link behind itself and pushed the estimate even
            // higher). Cap the divisor at 0.45, cap the burst at 12, and fill the 256 seeds
            // exactly instead of skipping the remainder.
            let divisor = 1.0 - min 0.45 erasure
            let want = min 12 (max (deficit + 1) (int (ceil (float (deficit + 2) / divisor))))
            let seedsLeft = max 0 (256 - repairCount.[si])
            let n = min room (min want seedsLeft)
            if room = 0 || (n < 1 && seedsLeft > 0) then ()
            else
                if lastRepairNs.[si] > 0L then repairRepeats <- repairRepeats + 1L
                lastRepairNs.[si] <- now
                pendingDeficit.[si] <- 0
                nextDeadlineNs.[si] <- 0L
                if n > 0 then
                    for i in 0 .. n - 1 do
                        repairs.Enqueue
                            { Kind = CellType.Booster; Step = t; Index = byte (repairCount.[si] + i)
                              Span = 1uy; Round = byte n }
                    repairCount.[si] <- repairCount.[si] + n
                else
                    // All 256 BOOSTER seeds of this step are used: fall back to its DATA cells,
                    // which is the last recovery channel a real lossy link has.
                    for s in 0 .. encoder.StepUsed t - 1 do
                        if repairs.Count < repairCapacity then
                            repairs.Enqueue { Kind = CellType.Data; Step = t; Index = byte s; Span = 0uy; Round = 0uy }

    /// Pop every step whose deadline has passed; O(due this call).
    member private this.DrainDueRepairs() =
        let minRtt = min minCurNs minPrevNs
        if minRtt = Int64.MaxValue then ()
        else
            let now = clock.FreshNs()
            let mutable step = 0UL
            let mutable deadline = 0L
            while repairs.Count < repairCapacity && dueQ.TryPeek(&step, &deadline) && deadline <= now do
                dueQ.Dequeue() |> ignore
                let si = int (step % uint64 nextDeadlineNs.Length)
                if nextDeadlineNs.[si] <> deadline then ()
                elif step < peerAck || pendingDeficit.[si] < 1 then
                    nextDeadlineNs.[si] <- 0L
                elif this.StepDue(step, now) then
                    this.SendStepRepair(step, now)
                else
                    this.ArmStep(step, pendingDeficit.[si])

    /// A NACK from the peer's WIN_ACK (spec 5.8): steps [tLo, tLo + span) lack deficit ranks.
    /// Each named step is armed with its share of the deficit and is sent only when that
    /// step is presumed lost: a later-sealed step has been seen and the reorder window
    /// after that step's expected arrival has passed, or — for the outstanding tail
    /// with no later evidence — the longer tail timer has passed. When the 256 seeds
    /// of a step are used, its DATA cells go again.
    member this.OnNack(tLo: uint64, span: int, deficit: int, ?missingMasks: uint64) =
        if windowMode then
            // A bitmap NACK names a run of steps and the repair ledger de-duplicates per
            // (step, slot), so naming more of them is safe. MaxBoosterSpan is a BOOSTER
            // cross-step constant, not a NACK limit: clamping the run to 4 held windowed
            // repair to 4 steps per report, the ~37 Mbit/s single-flow plateau. The gap
            // tracker now names up to 32; honour that here or the widening is silent.
            let count = min (max 0 span) (int Tbt.Wire.WinAck.NackSpanWindow)
            let lanes = defaultArg missingMasks 0UL
            for j in 0 .. count - 1 do
                if uint64 j <= UInt64.MaxValue - tLo then
                    let t = tLo + uint64 j
                    let k = if t >= peerAck && t < encoder.Head then encoder.StepUsed t else 0
                    // The peer's selective ack is an irrevocable statement of what it holds: a
                    // step it proved decoded must not be repaired, or it occupies the single
                    // repair candidate and the per-path budget while a real hole waits. The
                    // bitmap names frontier + 1 + j, and the frontier step is by definition
                    // not complete, so a proven frontier hole still falls through below. A zero
                    // lane without that proof keeps the conservative full-step mask.
                    let decoded = peerDecoded.[int (t % uint64 peerDecoded.Length)]
                    if k > 0 && deficit > 0 && not decoded then
                        // With lane bitmaps the receiver names exactly the slots it lacks, so
                        // repair traffic is proportional to real holes instead of whole steps:
                        // a window that lost three slots used to re-flood all 64. A zero lane
                        // (no bitmap on the wire, an unknown step length, or a step past the
                        // bitmap's four) keeps the conservative full-step mask.
                        //
                        // The wire bitmap is 64 bits: one 16-slot lane per step for TLo..TLo+3
                        // only. A run may name up to NackSpanWindow (32) steps, so a step past
                        // the fourth has no lane of its own. Shifting by 16*j there would wrap
                        // at 64 bits and hand that step another step's lane, requesting slots
                        // it does not lack while its real holes were never asked for.
                        let lane = if j < 4 then int ((lanes >>> (16 * j)) &&& 0xFFFFUL) else 0
                        let valid = uint16 ((1u <<< k) - 1u)
                        // Only a valid, nonzero lane proves which slots are known.
                        // Preserve the existing request policy for malformed lanes.
                        let precise = lane <> 0 && (uint16 lane &&& ~~~valid) = 0us
                        let requested = if lane <> 0 then uint16 lane &&& valid else valid
                        let si = int (t % uint64 peerKnownSlots.Length)
                        if precise then
                            let known = valid &&& ~~~requested
                            peerKnownSlots.[si] <- peerKnownSlots.[si] ||| known
                            windowRepairs.RemoveKnown(t, known)
                        // Reordered, bitmap-less, or malformed feedback cannot revoke earlier
                        // positive custody evidence. Tail and parity fallback remain independent.
                        let mask = requested &&& ~~~peerKnownSlots.[si]
                        // Positive custody evidence cannot be revoked by a reordered precise
                        // report. Count only slots that can still be missing; a fully stale
                        // report contributes neither holes nor a denominator. FFFF retains
                        // the conservative unknown-length accounting.
                        if precise && lane <> 0xFFFF then
                            if mask <> 0us then
                                nackPrecise <- nackPrecise + 1L
                                wndHoles <- wndHoles + float (System.Numerics.BitOperations.PopCount(uint32 mask))
                                wndNackReports <- wndNackReports + 1.0
                        elif lane <> 0 then
                            nackOther <- nackOther + 1L
                            wndHoles <- wndHoles + float (System.Numerics.BitOperations.PopCount(uint32 lane))
                            wndNackReports <- wndNackReports + 1.0
                        else
                            // A step is named only because the peer lacks ranks for it, so a
                            // bitmap-less report still proves a hole. Counting it keeps the
                            // controller alive against a peer that sends no lane bitmaps;
                            // ignoring those reports left `wndNackReports` at zero, so the only
                            // branch that ever ran was the drift-down and rho parked at its
                            // floor (0.02) on a 5.7 %-loss link.
                            nackUnknown <- nackUnknown + 1L
                            wndHoles <- wndHoles + 1.0
                            wndNackReports <- wndNackReports + 1.0
                        if mask <> 0us && not (windowRepairs.TryRequest(t, mask)) then
                            invalidOp "window repair capacity invariant violated"
        elif newRepair then
            let span = int (min (uint64 (min span CodeGraph.MaxBoosterSpan)) (encoder.Head - min tLo encoder.Head))
            let minRtt = min minCurNs minPrevNs
            if minRtt = Int64.MaxValue || tLo < peerAck || span < 1 || deficit < 1 then ()
            else
                let share = max 1 (int (ceil (float deficit / float span)))
                for j in 0 .. span - 1 do
                    this.ArmStep(tLo + uint64 j, share)
                this.DrainDueRepairs()
        else
            // Main: one range, BOOSTERs enqueued now. Same range waits RepairWaitNs
            // unless the deficit grew. tLo below peerAck is ignored; a due prefix
            // is not applied (that was 5df6fa4, gated with the new scheduler).
            let now = clock.FreshNs()
            let span = int (min (uint64 (min span CodeGraph.MaxBoosterSpan)) (encoder.Head - min tLo encoder.Head))
            if tLo >= peerAck && span >= 1 && deficit >= 1 && encoder.StepUsed tLo > 0 then
                let same = tLo = repairLo && span = repairSpan
                if not same || deficit > repairDeficit || float (now - repairNs) >= this.RepairWaitNs then
                    if same && deficit <= repairDeficit then repairRepeats <- repairRepeats + 1L
                    if not same then
                        repairLo <- tLo
                        repairSpan <- span
                        repairSeq <- 0
                    repairDeficit <- deficit
                    repairNs <- now
                    // One NACK names a range; repair every step in it so a tail of several
                    // holes recovers in one round trip instead of one round trip per hole.
                    // Each step keeps its own 256-seed budget; the guarded step only falls
                    // back to DATA after its seeds are exhausted (spec 5.8 contract).
                    let room = max 0 (repairCapacity - repairs.Count)
                    let per = max 1 (int (ceil (float deficit / float span)))
                    let want = min 64 (int (ceil (float (per + 2) / (1.0 - min 0.9 erasure))))
                    let n = min room want
                    if room = 0 || n < 1 then ()
                    else
                        for j in 0 .. span - 1 do
                            let t = tLo + uint64 j
                            let si = int (t % uint64 repairCount.Length)
                            if repairs.Count < repairCapacity && encoder.StepUsed t > 0 then
                                let before = repairs.Count
                                let count = min n (repairCapacity - repairs.Count)
                                if repairCount.[si] + count <= 256 then
                                    for i in 0 .. count - 1 do
                                        repairs.Enqueue
                                            { Kind = CellType.Booster; Step = t
                                              Index = byte (repairCount.[si] + i)
                                              Span = 1uy; Round = byte count }
                                    repairCount.[si] <- repairCount.[si] + count
                                else
                                    for s in 0 .. encoder.StepUsed t - 1 do
                                        if repairs.Count < repairCapacity then
                                            repairs.Enqueue
                                                { Kind = CellType.Data; Step = t; Index = byte s
                                                  Span = 0uy; Round = 0uy }
                                // Karn: this step was retransmitted, so its seal-to-ack
                                // time no longer measures the path. Marking per step is
                                // what lets the sampler skip only the repaired newest
                                // steps instead of every ack that carried a NACK.
                                if repairs.Count > before then lastRepairNs.[si] <- now

    /// Tail rule (spec 5.8): input paused for 50 ms and the peer lacks steps: a HEARTBEAT
    /// every 50 ms carries tx_head_step.
    member _.HeartbeatDue =
        let now = clock.NowNs()
        peerAck < encoder.Head && encoder.Head > 0UL && queue.Count = 0 && urgent.Count = 0 && repairs.Count = 0
        && (not windowMode || not (windowRepairs.HasReady || windowRepairs.HasHeld))
        && now - lastSourceNs >= 50_000_000L && now - lastHeartbeatNs >= 50_000_000L

    /// Window-mode tail fallback is armed even before the first RTT sample.
    /// Only the oldest unacknowledged step is retried, with a bounded cadence.
    member private this.WindowRepairDeadline =
        if not windowMode || peerAck >= encoder.Head || (windowRepairs.HasReady || windowRepairs.HasHeld) then Int64.MaxValue
        else
            let si = int (peerAck % uint64 firstSendNs.Length)
            let sent = firstSendNs.[si]
            if sent <= 0L then Int64.MaxValue
            else
                let reference = max sent (max lastRepairNs.[si] windowTailAttemptNs.[si])
                // The floor must scale with the path: a hard 200 ms floor retransmitted every
                // step before its acknowledgement could possibly return at rtt400 (measured:
                // 16 757 stale frames flooding the client, ack starved, downlink stuck at
                // 17 Mbit/s lossless). RepairWaitNs already floors at 1.05 x minRTT once a
                // sample exists; before the first sample the 200 ms default RTT seed stands.
                // The wait itself already scales with the measured RTT (1.05x minRTT or
                // srtt+4rttvar); before the first sample the seed is 200ms. The floor only
                // guards against a pathological underestimate, never below one full RTT.
                // `RepairClockMode.MinRtt` swaps the SRTT basis of this clock for
                // 1.25 × minRTT + 2·RTTVAR: on a lossy uplink the measured SRTT inflates with
                // the queue, and a tail clock that follows it starves the very repair that
                // would drain the tail.
                let minRtt = min minCurNs minPrevNs
                let basis =
                    if repairClockMode = RepairClockMode.MinRtt && minRtt <> Int64.MaxValue then
                        int64 (1.25 * float minRtt) + max 25_000_000L (int64 (2.0 * rttvarNs))
                    else int64 (1.05 * srttNs)
                let wait = max 200_000_000L (min 8_000_000_000L (max (int64 this.RepairWaitNs) basis))
                if reference > Int64.MaxValue - wait then Int64.MaxValue else reference + wait

    /// Nanoseconds until HeartbeatDue can turn true, or Int64.MaxValue while the
    /// tail rule does not apply. A session can sleep until this instant instead of
    /// polling to discover that the heartbeat is due.
    member this.NextHeartbeatNs =
        let heartbeat =
            if peerAck < encoder.Head && encoder.Head > 0UL && queue.Count = 0 && urgent.Count = 0 && repairs.Count = 0
               && (not windowMode || not (windowRepairs.HasReady || windowRepairs.HasHeld)) then
                max lastSourceNs lastHeartbeatNs + 50_000_000L
            else Int64.MaxValue
        min heartbeat this.WindowRepairDeadline

    member _.NextRepairNs =
        if not windowMode then Int64.MaxValue
        else
            match windowRepairs.NextDeadlineNs with
            | ValueSome due -> due
            | ValueNone -> Int64.MaxValue

    /// Render and seal a HEARTBEAT for path.
    member this.RenderHeartbeat(frame: Span<byte>, path: uint16, ackLo: uint64, grant: uint16, erasureQ16: uint16) =
        lastHeartbeatNs <- clock.NowNs()
        frame.Slice(Layout.SymbolOffset, symbolSize).Clear()
        let meta =
            { Type = CellType.Heartbeat; Flags = MetaFlags.None; Slot = 0uy; StepUsed = 0uy; Aux = 0us
              RxWinGrant = grant; StepId = encoder.Head - 1UL; AckStepLo = ackLo
              CarrierWm = carrierWm.[int path]; KHist = 0u; ErasureQ16 = erasureQ16 }
        FrameMath.writeChunkHeader symbolSize frame
        Meta.write meta (frame.Slice(Layout.MetaOffset, Layout.MetaLength))
        frame.[frame.Length - 2] <- 13uy
        frame.[frame.Length - 1] <- 10uy
        this.Seal(frame, path)

    /// Move due repairs into the send queue and drop cells the peer already holds.
    /// Callers that used to rely on `HasCandidate` doing this as a side effect call this
    /// first. `HasCandidate` itself only looks.
    member this.Prepare () =
        if windowMode then
            let now = clock.FreshNs()
            windowRepairs.PromoteDue now
            if now >= this.WindowRepairDeadline && peerAck < encoder.Head then
                let step = peerAck
                let k = encoder.StepUsed step
                if k > 0 then
                    let si = int (step % uint64 lastRepairNs.Length)
                    let mask = uint16 ((1u <<< k) - 1u) &&& ~~~peerKnownSlots.[si]
                    if mask = 0us || windowRepairs.TryRequest(step, mask) then
                        windowTailAttemptNs.[si] <- now
                    else
                        invalidOp "window repair capacity invariant violated"
        elif newRepair then this.DrainDueRepairs()
        let mutable c = Unchecked.defaultof<Candidate>
        while repairs.TryPeek(&c)
              && (c.Step + uint64 (max 1uy c.Span) <= peerAck
                  || peerDecoded.[int (c.Step % uint64 peerDecoded.Length)]) do
            repairs.Dequeue() |> ignore
        // Explicit repairs stay in their own queues and are never filtered here.
        pruneQueueHead ()

    /// True when a BOOSTER (or other repair cell) is at the head of the send queues.
    member this.RepairWaiting =
        this.Prepare()
        repairs.Count > 0 || (windowMode && (windowRepairs.HasReady || windowRepairs.HasHeld))

    /// True when a cell waits. No queue mutation: `Prepare` is the step that drains.
    member this.HasCandidate =
        repairs.Count > 0 || urgent.Count > 0 || queue.Count > 0 || (windowMode && (windowRepairs.HasReady || windowRepairs.HasHeld))

    /// Seal a rendered frame with the next counter of this direction (one counter seals
    /// one plaintext only).
    member _.Seal(frame: Span<byte>, path: uint16) =
        sealer.Seal(frame, nextCounter, path)
        let i = int path
        if uint32 i < uint32 maxPaths then lastOnPath.[i] <- nextCounter
        nextCounter <- nextCounter + 1UL
        cellsSent <- cellsSent + 1L

    /// Next cell_seq this direction will allocate (spec 6.5.6).
    member _.NextCounter = nextCounter
    /// Last cell_seq sealed on path, or 0 when none.
    member _.LastOnPath(path: uint16) =
        let i = int path
        if uint32 i < uint32 maxPaths then lastOnPath.[i] else 0UL
    /// Freeze allocation at and past limit until KEY_READY; reserve the last `reserve`
    /// numbers for the rekey CTRL transaction (R_cut / 256 in spec 6.5.6).
    member _.SetCutLimit(limit: uint64, reserve: uint64) =
        cutLimit <- limit
        cutReserve <- reserve
    member _.ClearCutLimit() =
        cutLimit <- UInt64.MaxValue
        cutReserve <- 0UL
    /// True while a number below CutCounter remains.
    member _.CanSeal = nextCounter < cutLimit
    /// False in the last reserved numbers (DATA / PARITY / BOOSTER / PAD must stop).
    member _.CanSealPayload =
        if nextCounter >= cutLimit then false
        elif cutReserve = 0UL then true
        elif cutLimit <= cutReserve then false
        else nextCounter < cutLimit - cutReserve

    /// True when the last TryRenderNext actually rendered a solicited repair (legacy repair
    /// queue or window repair), not merely attempted one that Prepare had already invalidated.
    member val LastRenderedWasRepair = false with get, set

    /// Render the next queued DATA or PARITY cell for path into frame and seal it.
    /// ackLo, grant and erasureQ16 are this end's receive state. False when nothing waits.
    member this.TryRenderNext(frame: Span<byte>, path: uint16, ackLo: uint64, grant: uint16, erasureQ16: uint16, ?allowRepair: bool) =
        let mutable c = Unchecked.defaultof<Candidate>
        let mutable done' = false
        let allowRepair = defaultArg allowRepair true
        let mutable ok = false
        // Reset before the loop so a call with no candidate cannot expose an earlier
        // call's result to a reader that only checks the property.
        this.LastRenderedWasRepair <- false
        this.Prepare()
        while not done' && this.HasCandidate do
            let mutable repairStep = 0UL
            let mutable repairSlot = 0
            let windowRepair = windowMode && allowRepair && windowRepairs.TryBegin(&repairStep, &repairSlot)
            if not allowRepair && repairs.Count > 0 && urgent.Count = 0 && queue.Count = 0 then
                done' <- true
            elif not allowRepair && windowMode && (windowRepairs.HasReady || windowRepairs.HasHeld) && urgent.Count = 0 && queue.Count = 0 then
                done' <- true
            else
                // Whether this cell came from the solicited repair queue, so a rendered repair
                // can be recorded as such instead of being indistinguishable from baseline
                // parity or an ordinary retransmission.
                let mutable fromRepairs = false
                c <- if windowRepair then { Kind = CellType.Data; Step = repairStep; Index = byte repairSlot; Span = 0uy; Round = 0uy }
                     elif allowRepair && repairs.Count > 0 then
                         fromRepairs <- true
                         repairs.Peek()
                     elif urgent.Count > 0 then urgent.Peek() else queue.Peek()
                let t = c.Step
                let k = encoder.StepUsed t
                let symbol = frame.Slice(Layout.SymbolOffset, symbolSize)
                let mutable windowMeta = Unchecked.defaultof<Meta>
                let mutable windowParity = false
                let mutable discardedKnownParity = false
                let rendered =
                    if k = 0 then false
                    elif c.Kind = CellType.Data then
                        encoder.Source(t, int c.Index).CopyTo symbol
                        true
                    elif windowMode && c.Kind = CellType.Parity then
                        let codec = windowEncoder.Value
                        let p = codec.NextParityIndex(t / 4UL)
                        if p < 0 then
                            let si = int (t % uint64 peerKnownSlots.Length)
                            let mask = uint16 ((1u <<< k) - 1u) &&& ~~~peerKnownSlots.[si]
                            if mask <> 0us && not (windowRepairs.TryRequest(t, mask)) then
                                invalidOp "window repair capacity invariant violated"
                            if urgent.Count > 0 then urgent.Dequeue() |> ignore else queue.Dequeue() |> ignore
                            discardedKnownParity <- mask = 0us
                            false
                        else
                            windowParity <- codec.TryRenderWindowParityForStep(t, p, symbol, &windowMeta)
                            windowParity
                    elif c.Kind = CellType.Booster then encoder.TryRenderBooster(t, int c.Span, int c.Index, symbol)
                    else encoder.TryRenderParity(t, int c.Index, field, false, symbol)
                this.LastRenderedWasRepair <- rendered && (fromRepairs || windowRepair)
                if not rendered then
                    if windowRepair then windowRepairs.Complete(false, 0L, 0L) |> ignore
                    if discardedKnownParity then pruneQueueHead ()
                    else done' <- true
                if rendered && TraceGate.On then
                    let kind =
                        if c.Kind = CellType.Data then 0
                        elif c.Kind = CellType.Parity then 1
                        else 2
                    if traced.[index t] then Trace.record Trace.Send t path kind
                    // A repair that a NACK put in the queue and that was actually rendered for
                    // its own step. Interactive steps already appear as Send; this adds the
                    // bulk case Send never covered.
                    if fromRepairs then Trace.record Trace.RepairRendered t path kind
                    // The default window codec never reaches the legacy queue, so its repairs
                    // were invisible. Recorded for the same reason: a rendered repair and an
                    // absent one used to look alike. Render, not delivery; and no proof that a
                    // NACK asked for it, because the candidate carries no origin.
                    if windowRepair then
                        Trace.record Trace.WindowRepairRendered repairStep path (int (byte repairSlot))
                if rendered && c.Kind = CellType.Booster then
                    let meta =
                        { Type = CellType.Booster; Flags = MetaFlags.None; Slot = c.Index; StepUsed = c.Span
                          Aux = uint16 c.Round; RxWinGrant = grant; StepId = t; AckStepLo = ackLo
                          CarrierWm = carrierWm.[int path]; KHist = 0u; ErasureQ16 = erasureQ16 }
                    FrameMath.writeChunkHeader symbolSize frame
                    Meta.write meta (frame.Slice(Layout.MetaOffset, Layout.MetaLength))
                    frame.[frame.Length - 2] <- 13uy
                    frame.[frame.Length - 1] <- 10uy
                    this.Seal(frame, path)
                    if fromRepairs then repairs.Dequeue() |> ignore
                    elif urgent.Count > 0 then urgent.Dequeue() |> ignore
                    else queue.Dequeue() |> ignore
                    boostersSent <- boostersSent + 1L
                    let nowB = clock.NowNs()
                    for j in 0 .. int c.Span - 1 do
                        boostSentNs.[int ((t + uint64 j) % uint64 boostSentNs.Length)] <- nowB
                    ok <- true
                    done' <- true
                elif rendered then
                    if not windowMode then
                        for i in 0 .. 5 do
                            let r = CodeGraph.Strides.[i]
                            kHist.[i] <- if t < r then 0 else (let h = encoder.StepUsed(t - r) in if h = 0 then 16 else h)
                    let meta =
                        if windowParity then
                            { windowMeta with RxWinGrant = grant; AckStepLo = ackLo
                                              CarrierWm = carrierWm.[int path]; ErasureQ16 = erasureQ16 }
                        else
                            { Type = c.Kind; Flags = stepFlags.[index t]; Slot = c.Index; StepUsed = byte k
                              Aux = uint16 stepParities.[index t]; RxWinGrant = grant; StepId = t; AckStepLo = ackLo
                              CarrierWm = carrierWm.[int path]; KHist = (if windowMode then 0u else Meta.packKHist (ReadOnlySpan kHist)); ErasureQ16 = erasureQ16 }
                    FrameMath.writeChunkHeader symbolSize frame
                    Meta.write meta (frame.Slice(Layout.MetaOffset, Layout.MetaLength))
                    frame.[frame.Length - 2] <- 13uy
                    frame.[frame.Length - 1] <- 10uy
                    if t > carrierWm.[int path] then carrierWm.[int path] <- t
                    this.Seal(frame, path)
                    if c.Kind = CellType.Parity && not fromRepairs then
                        parityInitial <- parityInitial + 1L
                    if windowRepair then
                        let si = int (t % uint64 renderedData.Length)
                        let bit = 1us <<< repairSlot
                        if repairEmitted.[si] &&& bit <> 0us then
                            repairRepeat <- repairRepeat + 1L
                        else
                            repairFirst <- repairFirst + 1L
                            if renderedData.[si] &&& bit = 0us then
                                repairFirstWasDataFirst <- repairFirstWasDataFirst + 1L
                    if windowParity then
                        windowParityFrames <- windowParityFrames + 1L
                        windowEncoder.Value.CommitParityIndex(t / 4UL)
                    if windowRepair then
                        windowRepairFrames <- windowRepairFrames + 1L
                        let si = int (t % uint64 repairEmitted.Length)
                        let bit = 1us <<< repairSlot
                        if repairEmitted.[si] &&& bit <> 0us then
                            windowRepairRepeatFrames <- windowRepairRepeatFrames + 1L
                        repairEmitted.[si] <- repairEmitted.[si] ||| bit
                        let now = clock.FreshNs()
                        lastRepairNs.[int (t % uint64 lastRepairNs.Length)] <- now
                        let wait = int64 this.RepairWaitNs
                        // SRTT is seeded at 100 ms and RTTVAR at 0, so a positive SRTT does not
                        // prove that a sample exists. The windowed minimum does: it stays
                        // Int64.MaxValue until the first clean sample. Before that sample this
                        // cooldown is the only repair clock for a hole no NACK reports, and it
                        // must not undercut the tail timer's 200 ms default-RTT floor (see
                        // `WindowRepairDeadline`) or the step is retransmitted before its own
                        // acknowledgement could return. The cooldown basis follows
                        // `RepairClockMode`: SRTT by default, 1.25 × minRTT under `MinRtt`, with
                        // the 2·RTTVAR allowance shared by both so a retry never precedes a reply.
                        let rttKnown = min minCurNs minPrevNs <> Int64.MaxValue
                        let cooldown =
                            if rttKnown then
                                let minRtt = min minCurNs minPrevNs
                                let basis =
                                    if repairClockMode = RepairClockMode.MinRtt then int64 (1.25 * float minRtt)
                                    else int64 srttNs
                                max 50_000_000L (min 8_000_000_000L (max wait (basis + max 25_000_000L (int64 (2.0 * rttvarNs)))))
                            else max 200_000_000L wait
                        windowRepairs.Complete(true, now, cooldown) |> ignore
                    elif fromRepairs then repairs.Dequeue() |> ignore
                    elif urgent.Count > 0 then urgent.Dequeue() |> ignore
                    else queue.Dequeue() |> ignore
                    let first =
                        if c.Kind <> CellType.Data then true
                        else
                            let si = int (t % uint64 renderedData.Length)
                            let bit = uint16 (1 <<< int c.Index)
                            if renderedData.[si] &&& bit <> 0us then
                                dataRetry <- dataRetry + 1L
                                false
                            else
                                dataFirst <- dataFirst + 1L
                                renderedData.[si] <- renderedData.[si] ||| bit
                                true
                    if first then
                        let fsi = int (t % uint64 firstSendNs.Length)
                        if c.Kind = CellType.Data && firstSendNs.[fsi] = 0L then
                            firstSendNs.[fsi] <- clock.FreshNs()
                        uniqueCells.[index t] <- uniqueCells.[index t] + 1
                        uniqueRendered <- uniqueRendered + 1L
                    ok <- true
                    done' <- true
        ok

    /// Fill for a whole-frame hole of path (borrowed shell, spec 6.7.2): a BOOSTER when one
    /// waits, else the next unsent parity of the oldest unacknowledged step, else PAD. It
    /// never carries a first-sent DATA cell. Always renders; meta.flags has FILL.
    member this.RenderFill(frame: Span<byte>, path: uint16, ackLo: uint64, grant: uint16, erasureQ16: uint16) =
        let symbol = frame.Slice(Layout.SymbolOffset, symbolSize)
        let mutable meta = Unchecked.defaultof<Meta>
        let mutable c = Unchecked.defaultof<Candidate>
        let mutable found = false
        // Only BOOSTERs: a repeated DATA cell (the seeds of a range ran out) stays queued for
        // TryRenderNext, which renders it with its own step meta.
        this.Prepare()
        while not windowMode && not found && repairs.TryPeek(&c) && c.Kind = CellType.Booster do
            repairs.Dequeue() |> ignore
            if encoder.StepUsed c.Step > 0 && encoder.TryRenderBooster(c.Step, int c.Span, int c.Index, symbol) then
                meta <- { Type = CellType.Booster; Flags = MetaFlags.Fill; Slot = c.Index; StepUsed = c.Span
                          Aux = uint16 c.Round; RxWinGrant = grant; StepId = c.Step; AckStepLo = ackLo
                          CarrierWm = carrierWm.[int path]; KHist = 0u; ErasureQ16 = erasureQ16 }
                boostersSent <- boostersSent + 1L
                let nowB = clock.NowNs()
                for j in 0 .. int c.Span - 1 do
                    boostSentNs.[int ((c.Step + uint64 j) % uint64 boostSentNs.Length)] <- nowB
                found <- true
        // Parity: the oldest steps first; a few steps, then PAD.
        let mutable t = max peerAck encoder.Tail
        let last = min encoder.Head (t + min 4UL (UInt64.MaxValue - t))
        // Window parity is one symbol per window, not per step: when the frontier window has
        // spent all 48 indices, the next window is the only source of a useful fill. The scan
        // is bounded to one extra window (8 steps) and never leaves the live encoder range.
        let windowLast = if windowMode then min encoder.Head (t + min 8UL (UInt64.MaxValue - t)) else last
        let mutable parityRendered = false
        let mutable parityWindow = 0UL
        let mutable scan = t
        while windowMode && not found && scan < windowLast do
            let w = scan / 4UL
            let codec = windowEncoder.Value
            let p = codec.NextParityIndex(w)
            let mutable snapshot = Unchecked.defaultof<Meta>
            if p >= 0 && codec.TryRenderWindowParity(scan, p, symbol, &snapshot) then
                meta <- { snapshot with Flags = snapshot.Flags ||| MetaFlags.Fill
                                        RxWinGrant = grant; AckStepLo = ackLo
                                        CarrierWm = carrierWm.[int path]; ErasureQ16 = erasureQ16 }
                parityRendered <- true
                parityWindow <- w
                found <- true
            let next = (w + 1UL) * 4UL
            scan <- if next > scan then next else windowLast
        while not windowMode && not found && t < last do
            let k = encoder.StepUsed t
            let p = int fillParity.[index t]
            if k > 0 && p < 48 && not peerDecoded.[int (t % uint64 peerDecoded.Length)]
               && encoder.TryRenderParity(t, p, field, false, symbol) then
                fillParity.[index t] <- byte (p + 1)
                for i in 0 .. 5 do
                    let r = CodeGraph.Strides.[i]
                    kHist.[i] <- if t < r then 0 else (let h = encoder.StepUsed(t - r) in if h = 0 then 16 else h)
                meta <- { Type = CellType.Parity; Flags = stepFlags.[index t] ||| MetaFlags.Fill; Slot = byte p
                          StepUsed = byte k; Aux = uint16 stepParities.[index t]; RxWinGrant = grant; StepId = t
                          AckStepLo = ackLo; CarrierWm = carrierWm.[int path]
                          KHist = Meta.packKHist (ReadOnlySpan kHist); ErasureQ16 = erasureQ16 }
                if t > carrierWm.[int path] then carrierWm.[int path] <- t
                found <- true
            t <- t + 1UL
        if not found then
            symbol.Clear()
            meta <- { Type = CellType.Pad; Flags = MetaFlags.Fill; Slot = 0uy; StepUsed = 0uy; Aux = 0us
                      RxWinGrant = grant; StepId = 0UL; AckStepLo = ackLo; CarrierWm = carrierWm.[int path]
                      KHist = 0u; ErasureQ16 = erasureQ16 }
        FrameMath.writeChunkHeader symbolSize frame
        Meta.write meta (frame.Slice(Layout.MetaOffset, Layout.MetaLength))
        frame.[frame.Length - 2] <- 13uy
        frame.[frame.Length - 1] <- 10uy
        this.Seal(frame, path)
        if windowMode && parityRendered then
            windowParityFrames <- windowParityFrames + 1L
            windowEncoder.Value.CommitParityIndex(parityWindow)
        fillsSent <- fillsSent + 1L
        meta.Type

    member _.FillsSent = fillsSent

    /// carrier_wm of path (largest DATA/PARITY step sent on it).
    member _.CarrierWm(path: uint16) = carrierWm.[int path]

    interface ITxHalf with
        member this.Rho = this.Rho
        member this.CellLoss = this.CellLoss
        member this.RhoControl = this.RhoControl
        member this.QueueMemoryBytes = this.QueueMemoryBytes
        member this.PeerAck = this.PeerAck
        member this.GrantLimit = this.GrantLimit
        member this.Head = this.Head
        member this.QueuedBytes = this.QueuedBytes
        member this.Queued = this.Queued
        member this.UrgentQueued = this.UrgentQueued
        member this.UrgentFull = this.UrgentFull
        member this.UrgentSteps = this.UrgentSteps
        member this.UrgentSources = this.UrgentSources
        member this.CellsSent = this.CellsSent
        member this.WindowParityFrames = this.WindowParityFrames
        member this.WindowRepairFrames = this.WindowRepairFrames
        member this.WindowRepairRepeatFrames = this.WindowRepairRepeatFrames
        member this.DataFirst = this.DataFirst
        member this.DataRetry = this.DataRetry
        member this.RepairFirst = this.RepairFirst
        member this.RepairRepeat = this.RepairRepeat
        member this.RepairFirstWasDataFirst = this.RepairFirstWasDataFirst
        member this.ParityInitial = this.ParityInitial
        member this.CauseSteps(maxEntries) = this.CauseSteps(maxEntries)
        member this.SealedCells = this.SealedCells
        member this.DroppedAcked = this.DroppedAcked
        member this.QueueHigh = this.QueueHigh
        member this.UniqueAcked = this.UniqueAcked
        member this.UniqueArrived = this.UniqueArrived
        member this.UniqueRendered = this.UniqueRendered
        member this.LastRenderedWasRepair = this.LastRenderedWasRepair
        member this.CanFill = this.CanFill
        member this.CanFillUrgent = this.CanFillUrgent
        member this.CanFillClose = this.CanFillClose
        member this.FillStepOpen = this.FillStepOpen
        member this.FillGrantRoom = this.FillGrantRoom
        member this.FillEncoderRoom = this.FillEncoderRoom
        member this.FillQueueRoom = this.FillQueueRoom
        member this.NoteUrgentFull() = this.NoteUrgentFull()
        member this.TryBeginSource(symbol: byref<Span<byte>>) = this.TryBeginSource(&symbol)
        member this.TryBeginSource(symbol: byref<Span<byte>>, interactive, ?forClose) = this.TryBeginSource(&symbol, interactive, ?forClose = forClose)
        member this.CommitSource(e, interactive) = this.CommitSource(e, interactive)
        member this.Flush() = this.Flush()
        member this.OnPeerAck(ack, grant) = this.OnPeerAck(ack, grant)
        member this.InitialGrant(limit) = this.InitialGrant(limit)
        member this.OnPeerErasure(q16, ?q95) = this.OnPeerErasure(q16, ?q95 = q95)
        member this.SrttNs = this.SrttNs
        member this.MinRttNs = this.MinRttNs
        member this.RttSkipped = this.RttSkipped
        member this.RepairRepeats = this.RepairRepeats
        member this.RepairWaitNs = this.RepairWaitNs
        member this.NewRepair with get() = this.NewRepair and set v = this.NewRepair <- v
        member this.EvidenceRepair with get() = this.EvidenceRepair and set v = this.EvidenceRepair <- v
        member this.ReoWndNs = this.ReoWndNs
        member this.PeerSeenHi = this.PeerSeenHi
        member this.BoostersSent = this.BoostersSent
        member this.SpuriousRepairs = this.SpuriousRepairs
        member this.OnPeerSeen(thi) = this.OnPeerSeen(thi)
        member this.OnPeerDecodedBitmap(a, b, c, d, e) = this.OnPeerDecodedBitmap(a, b, c, d, e)
        member this.OnNack(t, span, deficit, masks) = this.OnNack(t, span, deficit, masks)
        member this.HeartbeatDue = this.HeartbeatDue
        member this.NextHeartbeatNs = this.NextHeartbeatNs
        member this.NextRepairNs = this.NextRepairNs
        member this.RenderHeartbeat(frame, path, ack, grant, erasure) = this.RenderHeartbeat(frame, path, ack, grant, erasure)
        member this.Prepare() = this.Prepare()
        member this.RepairWaiting = this.RepairWaiting
        member this.HasCandidate = this.HasCandidate
        member this.Seal(frame, path) = this.Seal(frame, path)
        member this.NextCounter = this.NextCounter
        member this.LastOnPath(path) = this.LastOnPath(path)
        member this.SetCutLimit(limit, reserve) = this.SetCutLimit(limit, reserve)
        member this.ClearCutLimit() = this.ClearCutLimit()
        member this.CanSeal = this.CanSeal
        member this.CanSealPayload = this.CanSealPayload
        member this.TryRenderNext(frame, path, ack, grant, erasure, ?allowRepair) = this.TryRenderNext(frame, path, ack, grant, erasure, ?allowRepair = allowRepair)
        member this.RenderFill(frame, path, ack, grant, erasure) = this.RenderFill(frame, path, ack, grant, erasure)
        member this.FillsSent = this.FillsSent
        member this.CarrierWm(path) = this.CarrierWm(path)

/// Unpaced send order (server downlink, or client with UPLINK_PACE off).
/// Repairs must not preempt unsent originals: a BOOSTER-first storm can freeze
/// tx_head and starve new data (20/200 0% 64-flow echo with --new-repair).
/// When both wait, admit one repair after every OriginalsBeforeRepair originals
/// so 5% loss recovery is not starved by a continuous source queue.
module RepairSendOrder =
    /// Originals sent before one shared repair slot when both queues wait.
    [<Literal>]
    let OriginalsBeforeRepair = 3

    /// True when this unpaced slot may carry a BOOSTER.
    let canSendRepair (originalsWaiting: int) (repairWaiting: bool) (originalsSinceRepair: int) =
        repairWaiting && (originalsWaiting = 0 || originalsSinceRepair >= OriginalsBeforeRepair)
