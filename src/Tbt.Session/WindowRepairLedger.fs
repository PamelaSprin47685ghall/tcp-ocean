#nowarn "3265"
namespace Tbt.Session

open System
open System.Collections.Generic

/// Owner-thread-only repair ledger. Each tracked sealed step owns its source
/// references until the caller confirms an accepted send or a valid custody ACK.
/// This type schedules candidates; framing, retransmission timers and ACK
/// authentication belong to the caller.
[<Sealed>]
type WindowRepairLedger(maxSteps: int) =
    // Owner-thread invariant: `pending` and `steps` always name the same set of steps.
    // A Dictionary avoids a second red-black tree; the sorted set is only used for the
    // prefix minimum, so both the peek and the ACK prune stay allocation free.
    let pending = Dictionary<uint64, uint16>(maxSteps)
    let steps = SortedSet<uint64>()
    let mutable ack = 0UL
    do if maxSteps <= 0 then invalidArg (nameof maxSteps) "must be positive"

    member _.Count = pending.Count
    member _.AckFloor = ack

    /// Merge missing slots. False means capacity was unavailable; the caller must
    /// retain the NACK and retry it, rather than silently dropping the request.
    member _.TryRequest(step: uint64, missing: uint16) =
        if step < ack || missing = 0us then false
        else
            match pending.TryGetValue step with
            | true, current -> pending.[step] <- current ||| missing; true
            | false, _ when pending.Count >= maxSteps -> false
            | false, _ ->
                pending.Add(step, missing)
                steps.Add step |> ignore
                true

    /// Remove only slots the authenticated peer reports as already known.
    member _.RemoveKnown(step: uint64, known: uint16) =
        match pending.TryGetValue step with
        | true, bits ->
            let remaining = bits &&& ~~~known
            if remaining = 0us then
                pending.Remove step |> ignore
                steps.Remove step |> ignore
            else pending.[step] <- remaining
        | false, _ -> ()

    /// Peek without consuming. A failed or blocked send leaves the candidate live.
    member _.TryPeek(step: byref<uint64>, slot: byref<int>) =
        if steps.Count = 0 then false
        else
            let s = steps.Min
            step <- s
            slot <- System.Numerics.BitOperations.TrailingZeroCount(uint32 pending.[s])
            true

    /// Peek the oldest step and its ready mask without consuming either.
    member _.TryPeekStepAndMask(step: byref<uint64>, mask: byref<uint16>) =
        if steps.Count = 0 then false
        else
            let first = steps.Min
            step <- first
            mask <- pending.[first]
            true

    /// Only call after the transport accepted this candidate for transmission.
    member _.Sent(step: uint64, slot: int) =
        if slot < 0 || slot >= 16 then false
        else
            match pending.TryGetValue step with
            | false, _ -> false
            | true, bits ->
                let bit = 1us <<< slot
                if bits &&& bit = 0us then false
                else
                    let rest = bits &&& ~~~bit
                    if rest = 0us then
                        pending.Remove step |> ignore
                        steps.Remove step |> ignore
                    else pending.[step] <- rest
                    true

    /// Drop every pending reference to one step. Used when the peer's selective ack
    /// proves it already holds that step complete: the reference would otherwise keep
    /// occupying the single repair candidate until the cumulative ACK caught up.
    member _.RemoveStep(step: uint64) =
        if pending.Remove step then steps.Remove step |> ignore

    /// ACK is an exclusive custody frontier and must already be authenticated
    /// and checked against the last sent step by the caller. Never moves back.
    member _.AdvanceAck(exclusiveStep: uint64) =
        if exclusiveStep < ack then false
        else
            ack <- exclusiveStep
            // The obsolete steps are a prefix of the ordered key set. A SortedSet.Min read
            // allocates nothing, so removing the prefix costs no bytes on the owner thread;
            // taking a SortedDictionary enumerator instead would allocate its node stack.
            while steps.Count > 0 && steps.Min < ack do
                let step = steps.Min
                pending.Remove step |> ignore
                steps.Remove step |> ignore
            true

    /// No pending reference exists to any complete window below this boundary.
    member _.CanReleaseThrough(exclusiveStep: uint64) =
        if exclusiveStep > ack then false
        else
            let complete = exclusiveStep / 4UL * 4UL
            steps.Count = 0 || steps.Min >= complete
