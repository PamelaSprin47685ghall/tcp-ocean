namespace Tbt.Session

open System

/// Tracks authenticated sealed-step observations and a stalled receive frontier.
/// The caller owns loss estimation and computes the NACK deficit separately.
[<Sealed>]
type WindowRxGapTracker() =
    let mutable seenEnd = 0UL
    let mutable frontier = 0UL
    let mutable since = 0L
    let mutable lastNow = 0L
    let mutable timing = false
    /// Adaptive reorder tolerance in nanoseconds. Injected by RxHalf from the learned
    /// cross-path arrival spread; defaults to the historical fixed 5 ms debounce so an
    /// unset instance behaves exactly as before.
    let mutable reoTolNs = 5_000_000L

    /// Set the reorder tolerance used by TryRange. Clamped to [5ms, 1.2s] so a broken
    /// estimate cannot freeze loss detection or disable the debounce entirely. The upper
    /// end matches the erasure-accounting deadline: on a kernel TCP carrier a "hole" is a
    /// delay event (kernel retransmission), not a true erasure, so the NACK timescale must
    /// follow the same deadline the timely ledger uses to call a cell erased — a hole
    /// younger than that deadline is reorder noise, not loss evidence.
    member _.ReorderToleranceNs with set v = reoTolNs <- max 5_000_000L (min 1_200_000_000L v)

    member _.SeenEnd = seenEnd
    member _.Frontier = frontier

    /// Observe an authenticated inclusive sealed step, within the already
    /// advertised exclusive grant. UInt64.MaxValue has no representable successor.
    member _.ObserveSealed(step: uint64, authorizedEnd: uint64, nowNs: int64) =
        if nowNs < lastNow || step = UInt64.MaxValue || step >= authorizedEnd then false
        else
            lastNow <- nowNs
            let next = step + 1UL
            if next > seenEnd then seenEnd <- next
            if not timing && frontier < seenEnd then
                since <- nowNs
                timing <- true
            true

    /// Advance only after the decoder has established a contiguous frontier.
    ///
    /// This tracker only mirrors the decoder's frontier; the decoder is authoritative. A
    /// block-aligned custody front can step BACK when a block loses a slot, and refusing
    /// that step left the mirror above the real hole: TryRange then only reported holes
    /// past the mirror, the hole that blocked delivery was never requested, and the
    /// frontier stopped for good. A live 5 %-loss run showed rx_ack == rx_base for many
    /// consecutive seconds while the erasure window read 0/0:0:0 and the decoder held no
    /// pending rows, so nothing in the system could ask for the missing step.
    ///
    /// A retreat keeps `since` so a hole that has already waited out the debounce is
    /// reported at once; `next > seenEnd` stays refused because a decoder cannot deliver
    /// a step that was never observed.
    member _.Advance(next: uint64, nowNs: int64) =
        if nowNs < lastNow || next > seenEnd then false
        else
            lastNow <- nowNs
            if next > frontier then
                frontier <- next
                since <- nowNs
            elif next < frontier then
                frontier <- next
            timing <- frontier < seenEnd
            true

    /// Return a candidate range, not an invented deficit for unknown steps.
    /// The caller schedules and rate-limits NACKs and provides a DATA fallback.
    member _.TryRange(nowNs: int64, span: byref<int>) =
        if nowNs < lastNow then false
        else
            lastNow <- nowNs
            if not timing || frontier >= seenEnd then false
            // Any hole is worth a range: the caller rate-limits NACKs (10 ms poll) and
            // the repair ledger de-duplicates per (step, slot), so suppressing a small
            // gap only delayed the repair until data ran out. A 4-step cap held repair
            // throughput to ~200 steps/s (4 steps / 20 ms), i.e. ~37 Mbit/s on a single
            // flow regardless of RTT, which is exactly the plateau seen on lossy links.
            elif seenEnd - frontier < 66UL && nowNs - since < reoTolNs then false
            else
                span <- int (min (uint64 Tbt.Wire.WinAck.NackSpanWindow) (seenEnd - frontier))
                true
