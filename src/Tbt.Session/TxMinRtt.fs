namespace Tbt.Session

open System

/// Windowed RTT estimation for one sending direction (split out of TxHalf).
///
/// Owns the smoothed RTT/RTTVAR pair, the 60 s windowed minimum (current bucket,
/// previous bucket and five older 10 s buckets) and the carrier-pushed baseline.
/// One instance per direction, created at TxHalf construction; every method runs on
/// the session owner thread only, and none allocates.
///
/// A sealed reference type, not a [<Struct>]: the state is threaded by mutation, and
/// a struct argument is copied at the call, which would discard every scalar update
/// (the same fence as RedundancyState in WindowRedundancy.fs).
[<Sealed>]
type internal TxRttTracker() =
    /// Smoothed RTT (ns). Seeded at 100 ms until the first clean sample replaces it.
    let mutable srttNs = 100_000_000.0
    /// Jacobson/Karels EWMA of |sample - SRTT|; used with SRTT for the repair deadline.
    let mutable rttvarNs = 0.0
    /// Windowed minimum of clean RTT samples: the min of this bucket and minPrevNs.
    let mutable minCurNs = Int64.MaxValue
    let mutable minPrevNs = Int64.MaxValue
    /// Smallest RTT over the LIVE paths, pushed by the carrier each batch from the
    /// kernel's own per-path minimum (TCP_INFO). The buckets above are an ack-derived
    /// refinement and can stay unknown for a whole session: repair pollution, a seal
    /// stamped before the handshake, or a clock-domain skew between `Seal` and
    /// `OnPeerAck` each silence them silently. Production carried 30 Mbit with
    /// `minrtt_ms=-`, which pinned every deadline to its floor. The kernel already
    /// measures this RTT, so it is the baseline of record.
    let mutable carrierMinRttNs = Int64.MaxValue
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
    let mutable rttSkipped = 0L

    /// Single source of truth for "the smallest RTT this direction has evidence for".
    member _.BaselineMinRttNs() = min (min minCurNs minPrevNs) carrierMinRttNs

    /// Ack-derived windowed minimum only (current + previous bucket), WITHOUT the
    /// carrier baseline. The RACK reorder window reads this: mixing the kernel minimum
    /// in would shrink or stretch the reorder slack for a reason that has nothing to do
    /// with acknowledgement behaviour.
    member _.AckMinNs = min minCurNs minPrevNs

    /// Smoothed RTT as stored, before the observed-minimum clamp applied on read.
    member _.SrttRaw = srttNs

    member _.RttVarNs = rttvarNs

    /// Clean RTT samples skipped by the Karn rule.
    member _.RttSkipped = rttSkipped

    /// SRTT clamped up to the smallest observed RTT, WITHOUT writing the clamp back.
    /// `SrttNs >= MinRttNs` is a product invariant every reader must see, even on an
    /// ack path that produced no new sample (idle downlink); the stored value keeps
    /// its EWMA history.
    member _.SrttNsClamped =
        let observed = min (min minCurNs minPrevNs) carrierMinRttNs
        if observed <> Int64.MaxValue && srttNs < float observed then float observed else srttNs

    /// Start a new 10 s bucket when the current one expires.
    member _.RotateMin(now: int64) =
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

    /// SRTT estimates the path RTT, so it cannot sit below the smallest RTT actually
    /// observed. The 100 ms initial value otherwise stayed under a first 300 ms sample
    /// for many acks (rtt_skipped stays high), and every deadline derived from SRTT was
    /// short. Clamp whenever an observed minimum exists.
    member _.ClampSrttToObservedMin() =
        let observed = min (min minCurNs minPrevNs) carrierMinRttNs
        // `SrttNs >= MinRttNs` is a product invariant, not a preference. The first
        // window used to be exempt so one large sample would not erase the EWMA
        // smoothing; that exemption let a live 310 ms link report srtt=189 for as
        // long as the 10 s bucket had not rolled, because the clamp only ran from
        // the two sampling branches. Clamp whenever an observed minimum exists.
        if observed <> Int64.MaxValue && srttNs < float observed then
            srttNs <- float observed

    /// Note one Karn-skipped sample (no never-repaired step was found).
    member _.NoteSkipped() = rttSkipped <- rttSkipped + 1L

    /// Fold one clean seal-to-ack sample into SRTT/RTTVAR and the windowed minimum.
    /// The caller has already walked to a never-repaired step and checked sample > 0.
    member this.ObserveCleanSample(now: int64, sample: int64) =
        // Snapshot the established minimum BEFORE rotating: the seed guard, the 3x
        // clamp and the "do not raise the minimum" test all judge this sample against
        // the minimum as it stood when the sample was taken.
        let m = min minCurNs minPrevNs
        // A step sealed before the handshake finished can be acked tens of seconds
        // later. That seal-to-ack gap is not a path RTT; taking it as the RFC 6298
        // seed pinned SRTT and MinRtt at 30 s on the live link and made every
        // deadline absurd.
        if m = Int64.MaxValue && sample > 2_000_000_000L then
            rttSkipped <- rttSkipped + 1L
        else
            let used = if m = Int64.MaxValue then sample else min sample (3L * m)
            // RFC 6298 §2.2: the first clean sample becomes SRTT itself, and half of
            // it becomes RTTVAR.
            if rttvarNs = 0.0 then
                srttNs <- float used
                rttvarNs <- float used / 2.0
            else
                let err = float used - srttNs
                rttvarNs <- rttvarNs + (abs err - rttvarNs) / 4.0
                srttNs <- srttNs + (float used - srttNs) / 8.0
            this.RotateMin(now)
            if m <> Int64.MaxValue && sample > 3L * m then
                // Far above the established minimum: the sender's own queue or a
                // stall, not path RTT. Do not raise the windowed minimum, so a
                // stretch of queueing samples cannot ratchet it (and the group's
                // timers with it).
                ()
            elif sample < minCurNs then
                minCurNs <- sample
            this.ClampSrttToObservedMin()

    /// Smallest RTT over the live paths, pushed by the carrier each batch from the
    /// kernel's own per-path minimum. REPLACE semantics, not a monotone minimum: a
    /// route change that raises the floor must be visible.
    member _.SetCarrierMinRtt(rttNs: int64) =
        // Reject the unknown sentinel AND anything above a 60 s WAN bound: the kernel
        // reports UInt32.MaxValue for "no minimum RTT sample", and a value taken at
        // face value would pin every repair deadline at its ceiling. Illegal input
        // must not be representable as a baseline.
        if rttNs > 0L && rttNs <= 60_000_000_000L then carrierMinRttNs <- rttNs
