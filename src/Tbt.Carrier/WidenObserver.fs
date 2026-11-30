namespace Tbt.Carrier

open System

/// Outcome of one widen-observation cycle. Derived from the boolean hint:
/// `Inconclusive` while there is no usable evidence, `Raised` when widening a
/// path set measurably raised delivered goodput (a per-path policer),
/// `Stalled` when it did not (a shared bottleneck).
type WidenEvidence =
    | Inconclusive
    | Raised
    | Stalled

/// Tunables for <see cref="WidenObserver"/>. All wall-clock values are in
/// nanoseconds. Goodput is measured in bytes per nanosecond (the unit that
/// `RateGroup` closes its samples with).
module WidenObserverConst =
    /// Samples per window: odd count so the median ignores one outlier.
    let windowSamples = 5
    /// Absolute lower bound on a window's wall time (0.5 s): shorter windows do
    /// not cover one buffered round trip.
    let minWindowNs = 500_000_000L
    /// Growth at or above this ratio proves the widen bought goodput.
    let raiseRatio = 1.15
    /// Growth at or below this ratio proves the widen bought nothing.
    let stallRatio = 1.05
    /// Consecutive stalled windows required before declaring a shared bottleneck.
    let stallConfirm = 2
    /// Baseline goodput below this has no discriminating power. Stated in Mbit/s and
    /// converted with the same 8000 factor `RateGroup.Describe` uses, because the sample
    /// goodput is bytes per nanosecond: 1 Mbit/s = 1.25e-4 bytes/ns. Writing a bare
    /// `1.0` here would mean 8000 Mbit/s and silently reject every real link.
    let baselineFloorMbit = 1.0
    let baselineFloor = baselineFloorMbit / 8000.0
    /// Initial reopen cooldown after a shared-bottleneck verdict.
    let initialCooldownNs = 30_000_000_000L
    /// Reopen cooldown ceiling; each further stall doubles toward it.
    let maxCooldownNs = 120_000_000_000L
    /// A post-widen window that collects fewer than `windowSamples` samples
    /// within this many window times is abandoned as inconclusive.
    let timeoutFactor = 4L

type private WidenPhase =
    | AccumulatingPre
    | AwaitingWiden
    | AccumulatingPost

/// Observes whether widening a session's path set actually raised delivered
/// goodput, so the expansion gate can be held back on a shared bottleneck and
/// released on a per-path policer.
///
/// The perturbation is the widen itself: the observer takes the median of the
/// `RateGroup` goodput window before the widen and the median after it. It never
/// injects probe traffic and uses only delivery-measured goodput, so an
/// inflight-derived positive-feedback loop is impossible by construction.
///
/// State lives only on the owning SessionCarrier thread; there is no locking.
/// `OnSample` allocates nothing: it writes into two fixed five-element arrays and
/// sorts them in place at settle time.
[<Sealed>]
type WidenObserver(clockNs : unit -> int64) =
    // Median of the first `count` entries, sorting them in place. Even counts
    // average the two middle entries; an empty window yields 0.
    static let sortMedian (arr : float[]) (count : int) : float =
        let mutable i = 1
        while i < count do
            let v = arr[i]
            let mutable j = i - 1
            while j >= 0 && arr[j] > v do
                arr[j + 1] <- arr[j]
                j <- j - 1
            arr[j + 1] <- v
            i <- i + 1
        if count = 0 then 0.0
        elif count % 2 = 1 then arr[count / 2]
        else (arr[count / 2 - 1] + arr[count / 2]) / 2.0

    let capacity = WidenObserverConst.windowSamples
    let clock = clockNs
    let pre : float[] = Array.zeroCreate capacity
    let post : float[] = Array.zeroCreate capacity
    let mutable phase = AccumulatingPre
    let mutable preN = 0
    let mutable postN = 0
    let mutable preStartNs = 0L
    let mutable widenedNs = 0L
    let mutable preMedian = 0.0
    let mutable stallsInARow = 0
    let mutable hint : bool option = None
    let mutable probation = false
    let mutable cooldownNs = WidenObserverConst.initialCooldownNs
    let mutable reopenAtNs = 0L
    // Accept any producer whose sample sequence is monotonically increasing and
    // non-negative: start below zero so the very first sample (seq 0) is taken.
    let mutable lastSampleSeq = -1L
    let mutable lastNowNs = Int64.MinValue
    /// Count of observed widen events that opened a post-widen window. Diagnostic for the
    /// testbed stats line and for tests that assert widening stopped on a shared pipe.
    let mutable widens = 0

    member private this.ResetPre(now : int64) =
        phase <- AccumulatingPre
        preN <- 0
        postN <- 0
        preStartNs <- now

    /// Settle a window that has both filled and spanned its time. Idempotent.
    member private this.Settle(now : int64, windowNs : int64) =
        match phase with
        | AccumulatingPre ->
            if preN >= capacity && now - preStartNs >= windowNs then
                let m = sortMedian pre capacity
                if m >= WidenObserverConst.baselineFloor then
                    preMedian <- m
                    phase <- AwaitingWiden
                else
                    this.ResetPre now
        | AccumulatingPost ->
            if postN >= capacity && now - widenedNs >= windowNs then
                let m = sortMedian post capacity
                if m >= preMedian * WidenObserverConst.raiseRatio then
                    hint <- Some true
                    stallsInARow <- 0
                    this.ResetPre now
                elif m <= preMedian * WidenObserverConst.stallRatio then
                    stallsInARow <- stallsInARow + 1
                    if stallsInARow >= WidenObserverConst.stallConfirm then
                        hint <- Some false
                        reopenAtNs <- now + cooldownNs
                        cooldownNs <- min WidenObserverConst.maxCooldownNs (cooldownNs * 2L)
                    this.ResetPre now
                else
                    this.ResetPre now
            elif postN < capacity && now - widenedNs > WidenObserverConst.timeoutFactor * windowNs then
                this.ResetPre now
        | AwaitingWiden -> ()

    /// Feed one closed goodput sample. `informed` is false for an under-loaded or
    /// recovering sample; such a sample never enters a window. `rttNs` sets the
    /// window time; an absent RTT (Int64.MaxValue) or non-positive RTT is rejected.
    member this.OnSample(nowNs : int64, seq : int64, goodputBytesPerNs : float,
                         informed : bool, rttNs : int64) : unit =
        if seq <= lastSampleSeq then
            ()
        else
            lastSampleSeq <- seq
            if not informed then
                // An outage, a recovery crawl, or an app-limited round is not a window
                // sample, but time still passes. On a paced saturated link most rounds can
                // be uninformed (repair traffic keeps the group recovering) while the pre
                // window already holds its capacity; without advancing time here the window
                // never freezes and the observer stays Inconclusive forever. Settle reads
                // only the values already in the window, never this round's goodput, so an
                // uninformed round can advance the clock without polluting the baseline.
                if rttNs <> Int64.MaxValue && rttNs > 0L && nowNs >= lastNowNs then
                    lastNowNs <- nowNs
                    this.Settle(nowNs, max WidenObserverConst.minWindowNs (2L * rttNs))
            elif rttNs = Int64.MaxValue || rttNs <= 0L then
                ()
            else
                let windowNs = max WidenObserverConst.minWindowNs (2L * rttNs)
                if nowNs < lastNowNs then
                    // Clock regression: discard both windows and rebuild from now.
                    this.ResetPre nowNs
                    lastNowNs <- nowNs
                else
                    lastNowNs <- nowNs
                    this.Settle(nowNs, windowNs)
                    match phase with
                    | AccumulatingPre ->
                        if preN = 0 then preStartNs <- nowNs
                        if preN < capacity then
                            pre[preN] <- goodputBytesPerNs
                            preN <- preN + 1
                    | AccumulatingPost ->
                        if postN < capacity then
                            post[postN] <- goodputBytesPerNs
                            postN <- postN + 1
                    | AwaitingWiden -> ()
                    this.Settle(nowNs, windowNs)

    /// Announce that the path set was widened at `nowNs`. Consumes any pending
    /// probation; only starts a post-widen window when a pre baseline is frozen.
    member _.OnWiden(nowNs : int64) : unit =
        probation <- false
        if phase = AwaitingWiden then
            phase <- AccumulatingPost
            widenedNs <- nowNs
            postN <- 0
            widens <- widens + 1

    /// Advance the reopen clock: after a shared-bottleneck verdict, once the
    /// cooldown elapses the gate may pass exactly one widen (probation).
    member this.Tick(nowNs : int64) : unit =
        if hint = Some false && nowNs >= reopenAtNs then
            probation <- true

    /// Advance the reopen clock from the injected clock source.
    member this.Tick() : unit = this.Tick(clock())

    /// Current hint: None until evidence, Some true after goodput rose, Some false
    /// after a shared-bottleneck verdict.
    member _.Hint : bool option = hint

    /// True while a single widen is provisionally allowed after a cooldown.
    member _.Probation : bool = probation

    /// The last verdict as a conceptual enum; convenient for logging.
    member _.Evidence : WidenEvidence =
        match hint with
        | None -> Inconclusive
        | Some true -> Raised
        | Some false -> Stalled

    member _.StallsInARow : int = stallsInARow
    /// Diagnostic: the current window phase, so a bed log can tell a filled-but-unfrozen
    /// window (pre) from a frozen baseline waiting for a widen (await).
    member _.PhaseName : string =
        match phase with
        | AccumulatingPre -> "pre"
        | AccumulatingPost -> "post"
        | AwaitingWiden -> "await"
    member _.CooldownNs : int64 = cooldownNs
    member _.ReopenAtNs : int64 = reopenAtNs
    /// Number of widen events observed (post-widen windows opened). Diagnostic only.
    member _.Widens : int = widens
    // Diagnostics for tests and introspection.
    member _.PreSamples : int = preN
    member _.PostSamples : int = postN

    /// Median of `values`, sorting a private copy. Test/diagnostic helper: the
    /// caller's array is left untouched. Even counts average the middle two.
    static member MedianForTest(values : float[]) : float =
        let copy = Array.copy values
        sortMedian copy copy.Length
