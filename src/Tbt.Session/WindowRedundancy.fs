/// Pure window-mode redundancy control law: one physical model, one verdict per round.
///
/// The parity ratio rho must cover the erasure the code actually carries, and that is a
/// physical quantity rather than a tuning knob:
///   rhoTheo(q) = q/(1-q) + sqrt(q(1-q)/k)      drift term + finite-block variance
///   holeBoost  = min 0.12 (0.015 * wndHoles)   while the peer still names holes
///   floorEff   = clamp RhoFloor..RhoMax (rhoTheo q)
///   limit      = clamp floorEff..RhoMax (rhoTheo q + holeBoost wndHoles)
/// with k = 16 source symbols per step. Targets: 0 % -> floor, 1 % -> 0.035,
/// 5 % -> 0.107, 10 % -> 0.186, 20 % -> 0.350.
///
/// q is the peer's smoothed erasure report and nothing else. There is deliberately no srtt
/// term: in window mode srtt is inflated by the repair round trip, not by queueing, so
/// gating parity on it suppressed the parities that would have closed the hole (measured
/// live: rho 0.028 at 5 % loss against a lossless 176 Mbit/s run). The peer's erasure report
/// is the receiver's own data; our delay estimate is not.
///
/// Exactly one verdict is taken per round, in this order:
///   HardMax | FloorViolation | SelfHarmRollback | CeilingViolation
///   | HoleResponse | IdleDecay | Hold
namespace Tbt.Session

open System

/// Immutable configuration for the redundancy control law.
[<Struct>]
type RedundancyConfig =
    { RhoMin: float
      RhoMax: float
      RhoFloor: float
      /// Target holes per NACK report (default 1.0).
      TargetHoles: float
      /// FEC code parameter k: source symbols per step (default 16.0).
      CodeK: float
      /// EWMA coefficient for the peer-erasure estimate (default 1/16).
      Smooth: float }

/// Evidence for one control round: the peer's erasure report and its hole counters.
/// Deliberately carries no delay sample; see the header.
[<Struct>]
type RedundancyEvidence =
    { /// Peer's mean erasure over its 10 ms window series.
      PeerMean: float
      /// Peer's p95 erasure over its 10 ms window series.
      PeerBurst: float
      /// Decayed hole count from NACK reports.
      WndHoles: float
      /// Decayed NACK report count.
      WndNackReports: float }

/// Long-lived control-law state (eight-round history rings + derived indicators).
///
/// A sealed reference type, not a [<Struct>]: `step` threads this state by mutating it, and
/// a struct argument is copied at the call, which would discard every scalar update (Rho,
/// PeerErasure, ProbeCooldown, HistIdx, HistFill) and leave rho frozen. One allocation per
/// direction at construction; never on the hot path.
[<Sealed>]
type RedundancyState(rho0: float) =
    /// Current rho.
    member val Rho = rho0 with get, set
    /// Smoothed peer erasure: the law's only loss input. Seeded at zero, not at a guessed
    /// 5 %: RhoFloor already protects a cold start, while a fabricated 5 % charged a lossless
    /// link 10.6 % parity for the 163 rounds the EWMA took to forget it.
    member val PeerErasure = 0.0 with get, set
    /// Diagnostic only: peak erasure the peer has reported, released slowly. `rho_ctl`
    /// prints it; no branch below reads it, so it can never hold parity hostage.
    member val LossBase = 0.0 with get, set
    /// Self-harm cooldown rounds remaining.
    member val ProbeCooldown = 0 with get, set
    /// Eight-round ring index.
    member val HistIdx = 0 with get, set
    /// Filled entries in the eight-round ring (0..8).
    member val HistFill = 0 with get, set
    /// Eight-round rho history.
    member val RhoHist: float[] = Array.create 8 rho0 with get, set
    /// Eight-round erasure history.
    member val LossHist: float[] = Array.zeroCreate 8 with get, set
    /// Cumulative verdict counters, indexed by branch number; slot 7 is retired.
    member val BranchCounts: int64[] = Array.zeroCreate 8 with get, set
    /// Floor the last round enforced (diagnostic: the erasure the code must cover).
    member val Floor = 0.0 with get, set
    /// Ceiling the last round enforced (diagnostic: floor plus the bounded hole boost).
    member val Limit = 0.0 with get, set

/// Mutually exclusive redundancy control verdicts; the union tag is the branch number.
///
/// A struct union with positional payloads, so taking a verdict allocates nothing. The
/// payloads stay unnamed because a struct union requires case field names to be distinct
/// across cases, and every case here would otherwise repeat the same `newRho`.
[<Struct>]
type RedundancyVerdict =
    /// Hold current rho at the floor (branch 0).
    | Hold
    /// Clamp to RhoMax (branch 1); payload: the new rho.
    | HardMax of float
    /// Raise to the erasure floor (branch 2); payload: the new rho.
    | FloorViolation of float
    /// Lower toward the ceiling (branch 3); payload: the new rho.
    | CeilingViolation of float
    /// Probe bought nothing: roll back to the eight-round baseline (branch 4); payload: the
    /// new rho, and whether the eight-round history restarts.
    | SelfHarmRollback of float * bool
    /// Hole-driven proportional control (branch 5); payload: the new rho, and whether the
    /// hole accumulators decay.
    | HoleResponse of float * bool
    /// Idle decay toward the floor from inside the band (branch 6); payload: the new rho, and
    /// whether the hole accumulators decay.
    | IdleDecay of float * bool

/// Pure window redundancy control law.
module WindowRedundancy =

    /// Reject a non-finite sample: a NaN or an infinity from a corrupt report must read as
    /// "no evidence", never propagate into the state.
    let private finite (x: float) = if Double.IsFinite x then x else 0.0

    /// Overhead the code must carry so that every source symbol arrives at erasure rate q
    /// with k symbols per step: the drift term q/(1-q) plus the finite-block variance term
    /// sqrt(q(1-q)/k). Total for any q: q = 0 -> 0, 1 % -> 0.035, 5 % -> 0.107,
    /// 10 % -> 0.186, 20 % -> 0.350. q and k are clamped so the function is total.
    let rhoTheo (q: float) (k: float) : float =
        let qc = min 0.85 (max 0.0 (finite q))
        if qc <= 1e-6 then 0.0
        else
            let survive = 1.0 - qc
            // k counts the source symbols per step, so its domain begins at one.
            qc / survive + sqrt (qc * survive / max 1.0 (finite k))

    /// Bounded parity boost while the peer still names holes: 1.5 % per outstanding hole,
    /// capped at 12 %, and zero once holes are no longer reported.
    let holeBoost (wndHoles: float) : float =
        let h = finite wndHoles
        if h >= 1.0 then min 0.12 (0.015 * h) else 0.0

    /// A parity probe that raised rho above its own eight-round baseline and made the
    /// peer's erasure worse bought nothing: that is wasted wire, not protection. With no
    /// srtt term this is the only honest way to tell a self-inflicted probe from real loss,
    /// and the rollback is clamped to the physics floor, so it can never under-protect.
    ///
    /// It fires only when there is a real, self-inflicted excess to give back: rho must sit
    /// strictly above the physics floor (a floor that rose to meet rho gained protection the
    /// link needs, so it is not padding) and the rollback must actually lower rho (a rollback
    /// onto its own current value would only wipe the history ring and buy a cooldown).
    let private boughtNothing (state: RedundancyState) (floorEff: float) =
        let rho8 = state.RhoHist.[state.HistIdx]
        let loss8 = state.LossHist.[state.HistIdx]
        state.HistFill >= 8
        && rho8 > 0.0
        && state.Rho > rho8 + 0.05
        && state.Rho > floorEff + 0.01
        && max floorEff rho8 < state.Rho - 1e-6
        && loss8 > 0.0
        && state.PeerErasure > loss8 * 1.5

    /// One control round: config + evidence + state -> verdict, with the state advanced.
    /// Allocation-free, one mutually exclusive verdict, one call per fresh peer report, so
    /// a duplicate ACK cannot double-step the law.
    let step (cfg: RedundancyConfig) (ev: RedundancyEvidence) (state: RedundancyState) : RedundancyVerdict =
        // --- configuration and state, made total --------------------------------
        // Every number arrives from a caller that could hand in a degenerate value, and a
        // poisoned state can only ever be a bug; neither may propagate a NaN or divide by zero.
        let rhoMax = max 0.0 (finite cfg.RhoMax)
        let rhoFloor = min rhoMax (max 0.0 (finite cfg.RhoFloor))
        let codeK = max 1.0 (finite cfg.CodeK)
        let targetHoles = max 1e-6 (if Double.IsFinite cfg.TargetHoles then cfg.TargetHoles else 1.0)
        let smooth = min 1.0 (max 0.0 (if Double.IsFinite cfg.Smooth then cfg.Smooth else 1.0))
        let wndHoles = max 0.0 (finite ev.WndHoles)
        let wndReports = max 0.0 (finite ev.WndNackReports)
        if not (Double.IsFinite state.Rho) then state.Rho <- rhoFloor
        if not (Double.IsFinite state.PeerErasure) then state.PeerErasure <- 0.0

        // --- evidence conditioning ----------------------------------------------
        // A burst round may add a tail allowance but may not weigh as a full window, so the
        // peer's p95 is credited at 30 % toward the mean and capped 25 points above it.
        let peerMean = finite ev.PeerMean
        let peerBurst = finite ev.PeerBurst
        let tail = min peerBurst (peerMean + 0.25)
        let sample = max peerMean (0.70 * peerMean + 0.30 * tail)
        state.PeerErasure <- state.PeerErasure + (sample - state.PeerErasure) * smooth
        state.LossBase <-
            if state.PeerErasure >= state.LossBase then state.PeerErasure
            else state.LossBase + (state.PeerErasure - state.LossBase) * 0.0078125

        // --- physical band ------------------------------------------------------
        let physics = rhoTheo state.PeerErasure codeK
        let floorEff = min rhoMax (max rhoFloor physics)
        let limit = min rhoMax (max floorEff (physics + holeBoost wndHoles))
        state.Floor <- floorEff
        state.Limit <- limit

        // --- probe cooldown -----------------------------------------------------
        // Consumed before the test, so a rollback that arms eight rounds suppresses exactly
        // eight subsequent rounds of detection.
        let cooling = state.ProbeCooldown > 0
        if cooling then state.ProbeCooldown <- state.ProbeCooldown - 1

        // --- hole pressure ------------------------------------------------------
        let measured = wndHoles / max 1.0 wndReports
        let holePressure = wndReports >= 2.0 || wndHoles >= 8.0

        // --- one verdict --------------------------------------------------------
        let verdict =
            if state.Rho > rhoMax then
                HardMax rhoMax
            elif state.Rho < floorEff then
                FloorViolation floorEff
            elif not cooling && boughtNothing state floorEff then
                // Return to the last proven level in one round instead of walking down 2 %
                // per round, but never below the erasure the code must now cover.
                SelfHarmRollback (min rhoMax (max floorEff state.RhoHist.[state.HistIdx]), true)
            elif state.Rho > limit then
                CeilingViolation (max limit (state.Rho - 0.02))
            elif holePressure then
                let err = (measured - targetHoles) / targetHoles
                let newRho =
                    if measured < targetHoles * 0.3 then
                        // Far fewer holes than the code should leave: parity is oversupplied.
                        max floorEff (state.Rho - 0.02)
                    elif abs err >= 0.3 then
                        // Proportional and bounded: 4 % per unit error, at most 5 % a round.
                        min limit (max floorEff (state.Rho + min 0.05 (max -0.06 (0.04 * err))))
                    else
                        state.Rho
                HoleResponse (newRho, true)
            elif state.Rho > floorEff + 1e-6 then
                IdleDecay (max floorEff (state.Rho - 0.005), true)
            else
                Hold

        // --- apply --------------------------------------------------------------
        match verdict with
        | HardMax newRho ->
            state.Rho <- newRho
            state.BranchCounts.[1] <- state.BranchCounts.[1] + 1L
        | FloorViolation newRho ->
            state.Rho <- newRho
            state.BranchCounts.[2] <- state.BranchCounts.[2] + 1L
        | CeilingViolation newRho ->
            state.Rho <- newRho
            state.BranchCounts.[3] <- state.BranchCounts.[3] + 1L
        | SelfHarmRollback (newRho, restart) ->
            state.Rho <- newRho
            state.ProbeCooldown <- 8
            if restart then state.HistFill <- 0
            state.BranchCounts.[4] <- state.BranchCounts.[4] + 1L
        | HoleResponse (newRho, _) ->
            state.Rho <- newRho
            state.BranchCounts.[5] <- state.BranchCounts.[5] + 1L
        | IdleDecay (newRho, _) ->
            state.Rho <- newRho
            state.BranchCounts.[6] <- state.BranchCounts.[6] + 1L
        | Hold ->
            state.BranchCounts.[0] <- state.BranchCounts.[0] + 1L

        // Every round advances the eight-round ring, whichever verdict was taken.
        state.RhoHist.[state.HistIdx] <- state.Rho
        state.LossHist.[state.HistIdx] <- state.PeerErasure
        state.HistIdx <- (state.HistIdx + 1) &&& 7
        if state.HistFill < 8 then state.HistFill <- state.HistFill + 1

        verdict

    /// Initialize state with the given starting rho.
    let initState (rho0: float) : RedundancyState = RedundancyState(rho0)

    /// Configuration whose smoothing follows the FEC window size.
    let defaultConfig (rhoMin: float) (rhoMax: float) (rhoFloor: float) (fecWindowCells: int) : RedundancyConfig =
        { RhoMin = rhoMin
          RhoMax = rhoMax
          RhoFloor = rhoFloor
          TargetHoles = 1.0
          CodeK = 16.0
          Smooth = 1.0 / float (max 1 fecWindowCells) }
