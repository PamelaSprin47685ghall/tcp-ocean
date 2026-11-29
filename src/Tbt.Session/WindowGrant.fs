namespace Tbt.Session

open System

/// Tracks an irrevocable exclusive step limit. One owner must reserve the
/// corresponding window capacity before publishing a grant or advancing custody.
[<Sealed>]
type WindowGrantTracker(maxWindows: int) =
    do
        if maxWindows < 1 || maxWindows > 160 then
            invalidArg (nameof maxWindows) "window capacity must be in 1..160"

    // A published grant must never authorize more windows than the decode pool can hold at
    // once. The span used to be exactly maxWindows * 4 steps, i.e. the pool size with zero
    // slack, so every window that did not complete immediately kept its slot: on a 5 %-loss
    // uplink the receiver sat at dec_rows = 124/4/128 (124 of 128 windows busy) for sixteen
    // straight seconds, the pool refused to open the next window, and WindowReceive.add
    // answered AddOutcome.OutOfCapacity - silently dropping the very symbols the frontier
    // needed. Uplink throughput then pinned at 5.6 Mbit/s while the carrier wrote 600 frames
    // a second. Reserving a margin here makes "any authorized step has a decoder window"
    // structural: the pool cannot be asked for more windows than it can hold.
    //
    // The margin costs no memory (it only narrows what we advertise) and no throughput: 112
    // windows of 64 KiB steps is ~28 MB in flight, far above any budget-delay product on the
    // links this runs over (200 Mbit/s x 200 ms = 5 MB).
    let margin =
        let m = max 8 (maxWindows / 8)
        if m >= maxWindows then max 1 (maxWindows / 2) else m
    let span = min 512UL (uint64 (max 1 (maxWindows - margin)) * 4UL)
    let mutable floor = 0UL
    let mutable lastAck = 0UL
    let mutable published = 0UL

    let safeLimit start =
        if UInt64.MaxValue - start < span then UInt64.MaxValue else start + span

    member _.FloorWindowStart = floor
    member _.PublishedLimit = published
    member _.SafeExclusive = safeLimit floor

    /// Acknowledge only previously granted steps, in order. Call first with zero
    /// to publish the initial grant before sending the handshake.
    member _.NextGrant(ackStep: uint64) =
        if ackStep < lastAck || ackStep > published then
            invalidArg (nameof ackStep) "acknowledgement is stale or exceeds published credit"
        let limit = safeLimit floor
        if ackStep > limit || published > limit then
            invalidOp "published credit exceeds reserved capacity"
        let grant = min (uint64 UInt16.MaxValue) (limit - ackStep)
        let next = ackStep + grant
        lastAck <- ackStep
        published <- max published next
        uint16 grant

    /// Advance only to a fully released, four-step-aligned custody frontier.
    /// The caller must establish that no pending source refers to those windows.
    member _.AdvanceCustody(exclusiveStep: uint64) =
        if exclusiveStep % 4UL <> 0UL || exclusiveStep < floor || exclusiveStep > lastAck then
            invalidArg (nameof exclusiveStep) "custody frontier must be aligned, monotonic and acknowledged"
        floor <- exclusiveStep
