namespace Tbt.Session

open System
open System.Collections.Generic
open System.Numerics

/// Owner-thread repair scheduler. Each cooling slot has exactly one heap entry.
[<Sealed>]
type WindowRepairDispatch(maxSteps: int) =
    let ready = WindowRepairLedger(maxSteps)
    let tracked = Dictionary<uint64, uint16>(maxSteps)
    let cooling = Dictionary<uint64, uint16>(maxSteps)
    let cursors = Dictionary<uint64, int>(maxSteps)
    let heap = ResizeArray<struct (int64 * uint64 * int)>()
    let indices = Dictionary<struct (uint64 * int), int>()
    // Reused scratch for AdvanceAck/Clear so the ack path never allocates a per-call list.
    // Owner-thread only: removeBits/removeHeap never re-enter either member while it enumerates this.
    let scratchSteps = ResizeArray<uint64>(maxSteps)
    let mutable active = false
    let mutable activeStep = 0UL
    let mutable activeSlot = 0
    let mutable repeated = false
    let mutable ack = 0UL
    let mutable pendingCount = 0
    let mutable minTrackedStep = UInt64.MaxValue
    let mutable minDirty = false

    let key (struct (_, step, slot)) = struct (step, slot)
    let swap a b =
        let x = heap.[a]
        let y = heap.[b]
        heap.[a] <- y
        heap.[b] <- x
        indices.[key x] <- b
        indices.[key y] <- a
    let less a b =
        let struct (da, sa, ia) = heap.[a]
        let struct (db, sb, ib) = heap.[b]
        da < db || (da = db && (sa < sb || (sa = sb && ia < ib)))
    let up start =
        let mutable i = start
        let mutable moving = true
        while i > 0 && moving do
            let p = (i - 1) / 2
            if less i p then
                swap i p
                i <- p
            else moving <- false
    let down start =
        let mutable i = start
        let mutable moving = true
        while moving do
            let l = i * 2 + 1
            if l >= heap.Count then moving <- false
            else
                let r = l + 1
                let child = if r < heap.Count && less r l then r else l
                if less child i then
                    swap child i
                    i <- child
                else moving <- false
    let removeHeap index =
        let last = heap.Count - 1
        let removed = heap.[index]
        indices.Remove(key removed) |> ignore
        if index <> last then
            let item = heap.[last]
            heap.[index] <- item
            indices.[key item] <- index
        heap.RemoveAt last
        if index < heap.Count then
            if index > 0 && less index ((index - 1) / 2) then up index else down index
    let addHeap due step slot =
        let item = struct (due, step, slot)
        let i = heap.Count
        heap.Add item
        indices.Add(struct (step, slot), i)
        up i
    let maskOf (table: Dictionary<uint64, uint16>) step =
        match table.TryGetValue step with
        | true, mask -> mask
        | _ -> 0us
    let setMask (table: Dictionary<uint64, uint16>) step mask =
        if mask = 0us then table.Remove step |> ignore else table.[step] <- mask
    let ensureMinTracked () =
        if minDirty then
            let mutable m = UInt64.MaxValue
            for s in tracked.Keys do
                if s < m then m <- s
            minTrackedStep <- m
            minDirty <- false
        minTrackedStep
    let removeBits step bits =
        ready.RemoveKnown(step, bits)
        let old = maskOf cooling step
        let removed = old &&& bits
        let mutable rem = uint32 removed
        while rem <> 0u do
            let slot = BitOperations.TrailingZeroCount rem
            rem <- rem &&& (rem - 1u)
            let k = struct (step, slot)
            match indices.TryGetValue k with
            | true, i -> removeHeap i
            | _ -> invalidOp "cooling heap invariant violated"
        setMask cooling step (old &&& ~~~bits)
        let oldTracked = maskOf tracked step
        let remaining = oldTracked &&& ~~~bits
        let cleared = oldTracked ^^^ remaining
        if cleared <> 0us then pendingCount <- pendingCount - BitOperations.PopCount(uint32 cleared)
        setMask tracked step remaining
        if remaining = 0us then
            cursors.Remove step |> ignore
            if tracked.Count = 0 then
                minTrackedStep <- UInt64.MaxValue
                minDirty <- false
            elif step = minTrackedStep then
                minDirty <- true
        if active && activeStep = step && bits &&& (1us <<< activeSlot) <> 0us then
            active <- false
            repeated <- false

    member _.Count = tracked.Count
    member _.TrackedCount = tracked.Count
    member _.PendingCount = pendingCount
    member _.AckFloor = ack
    member _.HasReady = ready.Count > 0
    member _.HasHeld = active
    member _.NextDeadlineNs =
        if heap.Count = 0 then ValueNone
        else
            let struct (due, _, _) = heap.[0]
            ValueSome due

    /// Requests already cooling remain coalesced until their existing deadline.
    member _.TryRequest(step: uint64, missing: uint16) =
        if step < ack || missing = 0us then false
        elif not (tracked.ContainsKey step) && tracked.Count >= maxSteps then false
        else
            let fresh = missing &&& ~~~(maskOf cooling step)
            if fresh <> 0us && not (ready.TryRequest(step, fresh)) then
                invalidOp "ready capacity invariant violated"
            let oldTracked = maskOf tracked step
            let nextTracked = oldTracked ||| missing
            let added = nextTracked ^^^ oldTracked
            if added <> 0us then pendingCount <- pendingCount + BitOperations.PopCount(uint32 added)
            tracked.[step] <- nextTracked
            if not minDirty && step < minTrackedStep then minTrackedStep <- step
            if active && activeStep = step && missing &&& (1us <<< activeSlot) <> 0us then
                repeated <- true
            true

    member _.RemoveKnown(step: uint64, known: uint16) = removeBits step known

    member _.TryBegin(step: byref<uint64>, slot: byref<int>) =
        if not active then
            let mutable s = 0UL
            let mutable mask = 0us
            if ready.TryPeekStepAndMask(&s, &mask) then
                let cursor = match cursors.TryGetValue s with true, i -> i | _ -> 0
                let shifted = uint32 mask >>> cursor
                let i = if shifted <> 0u then cursor + BitOperations.TrailingZeroCount shifted else BitOperations.TrailingZeroCount(uint32 mask)
                activeStep <- s
                activeSlot <- i
                active <- true
        if active then
            step <- activeStep
            slot <- activeSlot
        active

    /// An accepted repair cools; a refused repair retains the exact held candidate.
    member _.Complete(accepted: bool, nowNs: int64, cooldownNs: int64) =
        if not active then false
        elif not accepted then true
        else
            let step = activeStep
            let slot = activeSlot
            let bit = 1us <<< slot
            if not (ready.Sent(step, slot)) then invalidOp "held repair invariant violated"
            cursors.[step] <- (slot + 1) % 16
            active <- false
            let retry = repeated
            repeated <- false
            if cooldownNs > 0L then
                let due = if nowNs > Int64.MaxValue - cooldownNs then Int64.MaxValue else nowNs + cooldownNs
                cooling.[step] <- maskOf cooling step ||| bit
                addHeap due step slot
            elif retry then
                if not (ready.TryRequest(step, bit)) then invalidOp "ready capacity invariant violated"
            else
                let oldTracked = maskOf tracked step
                let remaining = oldTracked &&& ~~~bit
                if remaining <> oldTracked then pendingCount <- pendingCount - 1
                setMask tracked step remaining
                if remaining = 0us then
                    cursors.Remove step |> ignore
                    if tracked.Count = 0 then
                        minTrackedStep <- UInt64.MaxValue
                        minDirty <- false
                    elif step = minTrackedStep then
                        minDirty <- true
            true

    member this.Complete(accepted: bool) = this.Complete(accepted, 0L, 0L)

    member _.PromoteDue(nowNs: int64) =
        let mutable go = true
        while go && heap.Count > 0 do
            let struct (due, step, slot) = heap.[0]
            if due > nowNs then go <- false
            else
                removeHeap 0
                let bit = 1us <<< slot
                setMask cooling step (maskOf cooling step &&& ~~~bit)
                if not (ready.TryRequest(step, bit)) then invalidOp "ready capacity invariant violated"

    member _.CancelStep(step: uint64) = removeBits step UInt16.MaxValue

    member _.AdvanceAck(exclusiveStep: uint64) =
        if exclusiveStep < ack then false
        else
            if tracked.Count > 0 && exclusiveStep > ensureMinTracked () then
                scratchSteps.Clear()
                for step in tracked.Keys do
                    if step < exclusiveStep then scratchSteps.Add step
                for step in scratchSteps do removeBits step UInt16.MaxValue
            ack <- exclusiveStep
            ready.AdvanceAck exclusiveStep

    member _.Clear() =
        scratchSteps.Clear()
        for step in tracked.Keys do scratchSteps.Add step
        for step in scratchSteps do removeBits step UInt16.MaxValue

    member _.CanReleaseThrough(exclusiveStep: uint64) =
        if exclusiveStep > ack then false
        else
            let boundary = exclusiveStep / 4UL * 4UL
            tracked.Count = 0 || ensureMinTracked () >= boundary
