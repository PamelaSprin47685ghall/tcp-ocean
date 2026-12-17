namespace Tbt.Session

/// Adaptive parity-ratio control for one sending direction (split out of TxHalf).
///
/// Owns rho itself, both erasure estimates (the peer's, and the clamped value the
/// small-step table is rebuilt from), the window-mode hole accumulators, the pure
/// WindowRedundancy law state, and every diagnostic counter RhoControlSnapshot
/// reports. One instance per direction, created at TxHalf construction; `Adapt`
/// runs on the session owner thread only and allocates nothing (Snapshot copies
/// BranchCounts, exactly as the old TxHalf member did on the diagnostic path).
///
/// A sealed reference type, not a [<Struct>]: the control state is threaded by
/// mutation (the same fence as RedundancyState in WindowRedundancy.fs).
[<Sealed>]
type internal TxRhoController(rho0: float, fecAdaptive: bool, windowMode: bool,
                              rhoMax: float, rhoFloor: float, rhoGain: float, fecWindowCells: int) =
    let smooth = 1.0 / float (max 1 fecWindowCells)
    /// First-principles window redundancy law configuration, built once per direction:
    /// the physical target q/(1-q) + sqrt(q(1-q)/k) plus a bounded hole boost. `CodeK`
    /// is the step's source-symbol count, which sets the finite-block variance term.
    /// NOTE: `RhoMin` is fed `rhoFloor`, exactly as the pre-split TxHalf fed it; the
    /// constructor's own rhoMin parameter was never read there and is deliberately
    /// not "fixed" here, because equality with the old behaviour is the contract.
    let redundancyCfg: RedundancyConfig =
        { RhoMin = rhoFloor
          RhoMax = rhoMax
          RhoFloor = rhoFloor
          TargetHoles = 1.0
          CodeK = 16.0
          Smooth = smooth }
    let redundancyState = WindowRedundancy.initState rho0

    /// Adaptive parity ratio (spec 5.7). Each direction owns its controller, so the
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
    /// Clamped erasure estimate the small-step parity table is rebuilt from; refreshed
    /// at the end of every Adapt round.
    let mutable erasure = 0.05
    /// Progress-per-byte efficiency, diagnostic only: custody cells newly acknowledged
    /// per sealed cell (EWMA 0.25), reported as `Eff`. No control law reads it, so a
    /// noisy ratio can never hold redundancy hostage.
    let mutable lastAcked = 0L
    let mutable lastSealed = 0L
    let mutable eff = 0.0
    /// Sustained-loss baseline, one update per adaptation round (smooth 1/128). The
    /// instantaneous peer report swings with burstiness; a ceiling must be derived from
    /// the loss the path actually holds.
    let mutable lossBase = 0.0
    // Owner-thread diagnostics. Verdict counters are cumulative in the law's own state
    // and are never reset by Snapshot.
    let mutable rhoRounds = 0L
    let mutable rhoMean = 0.0
    let mutable rhoP95 = 0.0
    let mutable rhoHoles = 0.0
    let mutable rhoReports = 0.0
    let mutable rhoFloorSnapshot = 0.0
    let mutable rhoLimitSnapshot = 0.0
    let mutable rhoLastBranch = 0
    let mutable nackPrecise = 0L
    let mutable nackOther = 0L
    let mutable nackUnknown = 0L

    /// Current parity ratio.
    member _.Rho = rho

    /// The peer's reported erasure rate of this direction (0..1).
    member _.PeerErasure = peerErasure

    /// Clamped erasure estimate the small-step parity table is rebuilt from.
    member _.Erasure = erasure

    /// Track rho = safety * loss / (1 - loss): the parity ratio that covers the
    /// measured loss, floored so a quiet path still carries protection. Each
    /// direction owns its controller, so uplink and downlink never copy each other.
    /// `rttRatio` is the caller's srtt/minRtt queueing signal (only the non-window
    /// branch reads it); `uniqueAcked`/`sealedCells` are the caller's custody
    /// counters, passed in so the efficiency diagnostic stays in step with them.
    member _.Adapt(mean: float, burst: float, rttRatio: float, uniqueAcked: int64, sealedCells: int64) =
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
        // In window mode the pure law owns the erasure EWMA and hands the smoothed value
        // back, so smoothing it here as well would only halve the response rate.
        if not (fecAdaptive && windowMode) then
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
                // The whole window control law is one pure function. Its target is the
                // physics of the erasure the code must cover, its evidence comes from the
                // peer, and it returns exactly one verdict per round. Progress-per-byte is a
                // diagnostic only: a noisy ratio must never steer parity.
                let prod = uniqueAcked - lastAcked
                let sealedDelta = sealedCells - lastSealed
                lastAcked <- uniqueAcked
                lastSealed <- sealedCells
                if sealedDelta > 0L then
                    eff <- eff + (float prod / max 1.0 (float sealedDelta) - eff) * 0.25
                let evidence: RedundancyEvidence =
                    { PeerMean = mean
                      PeerBurst = burst
                      WndHoles = wndHoles
                      WndNackReports = wndNackReports }
                let verdict = WindowRedundancy.step redundancyCfg evidence redundancyState
                rho <- redundancyState.Rho
                peerErasure <- redundancyState.PeerErasure
                lossBase <- redundancyState.LossBase
                rhoLastBranch <-
                    match verdict with
                    | HardMax _ -> 1
                    | FloorViolation _ -> 2
                    | CeilingViolation _ -> 3
                    | SelfHarmRollback _ -> 4
                    | HoleResponse _ -> 5
                    | IdleDecay _ -> 6
                    | Hold -> 0
                rhoRounds <- rhoRounds + 1L
                rhoMean <- mean
                rhoP95 <- burst
                rhoHoles <- wndHoles
                rhoReports <- wndNackReports
                rhoFloorSnapshot <- redundancyState.Floor
                rhoLimitSnapshot <- redundancyState.Limit
                // Each hole report is one measurement. The accumulators decay whether or not
                // a verdict acted on them, so stale evidence cannot steer a new traffic
                // phase; the hole branch additionally halves what it acted on.
                match verdict with
                | HoleResponse _ ->
                    wndHoles <- wndHoles * 0.5
                    wndNackReports <- wndNackReports * 0.5
                | _ -> ()
                wndHoles <- if wndHoles < 0.05 then 0.0 else wndHoles * 0.98
                wndNackReports <- if wndNackReports < 0.05 then 0.0 else wndNackReports * 0.98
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

    /// One precise-lane hole report: `holes` slots the peer proved missing (the valid
    /// mask's PopCount). Counts the lane and feeds the window hole accumulators.
    member _.NotePreciseHoles(holes: float) =
        nackPrecise <- nackPrecise + 1L
        wndHoles <- wndHoles + holes
        wndNackReports <- wndNackReports + 1.0

    /// One non-precise lane report: `holes` slots named by a malformed or partial lane.
    member _.NoteOtherHoles(holes: float) =
        nackOther <- nackOther + 1L
        wndHoles <- wndHoles + holes
        wndNackReports <- wndNackReports + 1.0

    /// One bitmap-less hole report: the peer names the step but no lane, which still
    /// proves at least one hole (the step is named only because ranks are lacked).
    member _.NoteUnknownHole() =
        nackUnknown <- nackUnknown + 1L
        wndHoles <- wndHoles + 1.0
        wndNackReports <- wndNackReports + 1.0

    /// Immutable owner-thread diagnostic snapshot (see RhoControlSnapshot). BranchCounts
    /// is copied, exactly as the pre-split TxHalf member copied it.
    member _.Snapshot() : RhoControlSnapshot =
        { Rounds = rhoRounds; Mean = rhoMean; P95 = rhoP95; PeerErasure = peerErasure
          LossBase = lossBase; Holes = rhoHoles; Reports = rhoReports
          Floor = rhoFloorSnapshot; Limit = rhoLimitSnapshot; LastBranch = rhoLastBranch
          BranchCounts = Array.copy redundancyState.BranchCounts
          PreciseLanes = nackPrecise; OtherLanes = nackOther; UnknownLanes = nackUnknown
          Eff = eff }
