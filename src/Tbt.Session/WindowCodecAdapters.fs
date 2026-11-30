namespace Tbt.Session

open System
open System.Collections.Generic
open Tbt.Codec
open Tbt.Wire

/// Window parity needs authenticated metadata unavailable to the legacy codec API.
type IWindowEncoderMeta =
    abstract NextParityIndex: uint64 -> int
    abstract CommitParityIndex: uint64 -> unit
    abstract TryRenderWindowParity: uint64 * int * Span<byte> * byref<Meta> -> bool
    abstract TryRenderWindowParityForStep: uint64 * int * Span<byte> * byref<Meta> -> bool

/// Window metadata and custody operations unavailable in the legacy decoder API.
type IWindowDecoderSnapshot =
    abstract OfferWindowParity: Meta * ReadOnlySpan<byte> -> EquationResult
    abstract StepUndelivered: uint64 * int -> unit
    abstract FinishKnown: uint64 -> unit
    abstract SafeGrant: uint16
    abstract ObserveEndAt: uint64 * int64 -> bool
    abstract AdvanceAt: int64 -> unit
    abstract TryNackRange: int64 * byref<int> -> bool

/// Window-mode encoder adapter. Legacy parity and booster methods cannot represent window metadata.
[<Sealed>]
type WindowStepEncoder(symbolSize: int, capacitySteps: int) =
    do
        if symbolSize <= 0 || symbolSize > Int32.MaxValue / 16 then invalidArg (nameof symbolSize) "invalid symbol size"
        if capacitySteps < 16 || capacitySteps > 640 || capacitySteps % 4 <> 0 then
            invalidArg (nameof capacitySteps) "must be a multiple of four in 16..640"
    let maxWindows = capacitySteps / 4
    let store = WindowTxStore(symbolSize, maxWindows)
    // Rendering consumes the store's index; retain the frame until commit so a
    // failed send can retry exactly the same authenticated parity metadata.
    let parityPending = Dictionary<uint64, struct (int * int * byte[] * Meta)>()
    let parityCursor = Dictionary<uint64, int>()
    // One recycled payload, or Array.empty when none is held. A pending entry must keep its own
    // bytes until it is committed or released, because a failed send re-renders exactly what was
    // authenticated; a payload nobody can reach any more is free to reuse. Keeping at most one
    // bounds the cost at a single symbolSize array however many windows are live, and turns a
    // steady render/commit cycle into zero allocations.
    let mutable spare : byte[] = Array.empty<byte>
    let mutable head = 0UL
    let mutable tail = 0UL
    let mutable opened = false
    let mutable filled = 0us
    member _.SymbolSize = symbolSize
    /// Payload held by live source windows, idle pooled windows and parity buffers; excludes
    /// object headers. Pooled windows stay resident and are therefore counted, never hidden.
    member _.ResidentPayloadBytes =
        int64 store.Count * 64L * int64 symbolSize
        + store.PooledBytes
        + int64 parityPending.Count * int64 symbolSize
        + int64 spare.Length
    member _.Capacity = capacitySteps
    member _.Head = head
    member _.Tail = tail
    member _.HeldSteps = int (head - tail) + (if opened then 1 else 0)
    member _.TryGetFillSlot(slot: int, target: byref<Span<byte>>) =
        if slot < 0 || slot >= 16 then invalidArg (nameof slot) "slot out of range"
        // A full store can still accept the remaining steps in its newest window.
        if not opened && (head - tail >= uint64 capacitySteps || (head % 4UL = 0UL && store.Count >= maxWindows)) then
            target <- Span<byte>.Empty
            false
        else
            if store.TryGetOpenSlot(head, slot, &target) then
                opened <- true
                filled <- filled ||| (1us <<< slot)
                true
            else false
    member _.Seal(k: int) =
        if not opened then invalidOp "no step is being filled"
        if k < 1 || k > 16 then invalidArg (nameof k) "step_used out of range"
        if head = UInt64.MaxValue then invalidOp "step number exhausted"
        // Slots at or beyond k may carry residue of a begun-but-abandoned fill (a read error
        // between TryBeginSource and CommitSource). The legacy ring silently drops such slots:
        // they were never committed to the stream, so they are not part of this step. Require
        // only the committed prefix; leave the rest unpublished.
        if filled &&& uint16 ((1u <<< k) - 1u) <> uint16 ((1u <<< k) - 1u) then invalidOp "sources must be a contiguous prefix"
        if not (store.SealOpenStep(head, k)) then invalidOp "window step could not be sealed"
        let t = head
        head <- head + 1UL
        opened <- false
        filled <- 0us
        t
    member _.StepUsed(t: uint64) =
        if t < tail || t >= head then 0
        else match store.TryStepUsed t with ValueSome k -> k | ValueNone -> 0
    member _.Source(t: uint64, slot: int) : ReadOnlySpan<byte> =
        if t < tail || t >= head then ReadOnlySpan<byte>.Empty
        else (store :> ISourceStore).Source(t, slot)
    member _.NextParityIndex(windowId: uint64) =
        let mutable index = 0
        parityCursor.TryGetValue(windowId, &index) |> ignore
        if head = 0UL || windowId < tail / 4UL || windowId > (head - 1UL) / 4UL || index >= 48 then -1 else index
    member _.CommitParityIndex(windowId: uint64) =
        match parityPending.TryGetValue windowId with
        | true, struct (index, _, bytes, _) ->
            parityPending.Remove windowId |> ignore
            parityCursor.[windowId] <- index + 1
            if spare.Length <> symbolSize then spare <- bytes
        | _ -> invalidOp "no rendered parity is awaiting commit"
    // Mode 0 means live-full; 1..4 identifies an inclusive step prefix.
    // A pending frame belongs to its original mode even if the window later grows.
    member private this.RenderWindowParity(t: uint64, p: int, prefix: bool, dst: Span<byte>, meta: byref<Meta>) =
        let id = WindowBridge.windowId t
        let mode = if prefix then int (t % 4UL) + 1 else 0
        if t < tail || t >= head || dst.Length <> symbolSize || p <> this.NextParityIndex id then false
        else
            match parityPending.TryGetValue id with
            | true, struct (_, savedMode, bytes, saved) when savedMode = mode ->
                ReadOnlySpan<byte>(bytes).CopyTo(dst)
                meta <- saved
                true
            | true, _ -> false
            | _ ->
                let bytes =
                    if spare.Length <> symbolSize then Array.zeroCreate<byte> symbolSize
                    else
                        let recycled = spare
                        spare <- Array.empty<byte>
                        recycled
                let result =
                    if prefix then store.TryRenderParityAtStep(id, t, p, Span<byte>(bytes))
                    else store.TryRenderParity(id, p, Span<byte>(bytes))
                match result with
                | ValueSome result ->
                    parityPending.Add(id, struct (p, mode, bytes, result))
                    ReadOnlySpan<byte>(bytes).CopyTo(dst)
                    meta <- result
                    true
                | ValueNone ->
                    if spare.Length <> symbolSize then spare <- bytes
                    false
    member this.TryRenderWindowParity(t: uint64, p: int, dst: Span<byte>, meta: byref<Meta>) =
        this.RenderWindowParity(t, p, false, dst, &meta)
    member this.TryRenderWindowParityForStep(t: uint64, p: int, dst: Span<byte>, meta: byref<Meta>) =
        this.RenderWindowParity(t, p, true, dst, &meta)
    member _.Release(below: uint64) =
        let complete = (min below head / 4UL) * 4UL
        if complete > tail then
            store.ReleaseThrough(complete, true)
            // One pass per dictionary, removing each released key as it is walked. Since .NET
            // Core 3.0, Remove is a documented exception to the no-mutation-during-enumeration
            // rule, and the enumerator is a struct, so this needs neither a scratch list nor a
            // second pass - the same premise WindowTxStore.ReleaseThrough and the receive-side
            // pool already rely on. Neither loop touches the other dictionary.
            //
            // Dropping a released window parityCursor entry is unobservable (the window is below
            // tail), so that half is memory reclamation. Dropping its parityPending entry is
            // observable: a retained entry would still accept CommitParityIndex for a window that
            // no longer exists.
            let releasedBefore = complete / 4UL
            for KeyValue(id, _) in parityCursor do
                if id < releasedBefore then parityCursor.Remove id |> ignore
            for KeyValue(id, struct (_, _, bytes, _)) in parityPending do
                if id < releasedBefore then
                    parityPending.Remove id |> ignore
                    if spare.Length <> symbolSize then spare <- bytes
            tail <- complete
    interface IWindowEncoderMeta with
        member x.NextParityIndex(id) = x.NextParityIndex id
        member x.CommitParityIndex(id) = x.CommitParityIndex id
        member x.TryRenderWindowParity(t, p, dst, meta) = x.TryRenderWindowParity(t, p, dst, &meta)
        member x.TryRenderWindowParityForStep(t, p, dst, meta) = x.TryRenderWindowParityForStep(t, p, dst, &meta)
    interface ICodecEncoder with
        member x.SymbolSize = x.SymbolSize
        member x.Capacity = x.Capacity
        member x.Head = x.Head
        member x.Tail = x.Tail
        member x.HeldSteps = x.HeldSteps
        member x.TryGetFillSlot(slot, dst) = x.TryGetFillSlot(slot, &dst)
        member x.Seal(k) = x.Seal(k)
        member x.StepUsed(t) = x.StepUsed(t)
        member x.Source(t, slot) = x.Source(t, slot)
        member _.TryRenderParity(_, _, _, _, _) = false
        member _.TryRenderBooster(_, _, _, _) = false
        member x.Release(below) = x.Release(below)

/// Window-mode authenticated snapshot receiver. The caller must finish each
/// borrowed known source after registering any durable flow references.
[<Sealed>]
type WindowSnapshotDecoder(symbolSize: int, maxWindows: int, maxBytes: int64) =
    // Seed a small working set only. The grant margin keeps "any authorized step has a
    // decoder window" structural through `maxWindows`, not through this pre-allocation, and
    // the pool recycles every released 64-symbol matrix, so steady state reuses this set
    // instead of holding 128 idle matrices (~11.5 MiB) for the life of the session. The
    // clamp keeps a tight matrix budget constructible: reserving beyond the budget must
    // never be a constructor failure.
    let reserve =
        let one = WindowCodec.decoderPayloadBytes 64 symbolSize
        min (min 8 maxWindows) (int (maxBytes / one))
    let custody = WindowCustody(symbolSize, maxWindows, maxBytes, reserveCount = reserve)
    let gap = WindowRxGapTracker()
    let known = Queue<struct (uint64 * int * bool)>()
    let recovered = HashSet<struct (uint64 * int)>()
    let borrowed = Dictionary<uint64, int>()
    let mutable inParity = false
    let mutable knownDirect = 0L
    let mutable knownRecovered = 0L
    let mutable conflicts = 0L
    let mutable beforeRecoveredRelease: Action<uint64, int> option = None
    let retireRecovered = Action<uint64>(fun floor ->
        // Collection must finish before any marker is removed. If the callback fails,
        // the same markers remain available for the next attempt.
        match beforeRecoveredRelease with
        | Some callback ->
            for struct (step, slot) in recovered do
                if step < floor then callback.Invoke(step, slot)
        | None -> ()
        recovered.RemoveWhere(Predicate<_>(fun struct (step, _) -> step < floor)) |> ignore)
    let deliver = Action<uint64, int>(fun step slot ->
        if inParity then recovered.Add(struct (step, slot)) |> ignore
        custody.StepUndelivered(step, 1)
        known.Enqueue(struct (step, slot, inParity))
        // DeliverKnown has already deduplicated this identity in custody.
        if inParity then knownRecovered <- knownRecovered + 1L
        else knownDirect <- knownDirect + 1L)
    do custody.NextGrant() |> ignore
    member _.Frontier = custody.DecodedFrontier
    member _.CustodyFrontier = custody.CustodyFrontier
    member _.PublishedLimit = custody.PublishedLimit
    member _.Conflicts = conflicts
    member _.KnownDirect = knownDirect
    member _.KnownRecovered = knownRecovered
    member _.AllocatedBytes = custody.AllocatedBytes
    member _.ReservedBytes = custody.ReservedBytes
    member _.MaxWindows = maxWindows
    member _.ActiveWindows = custody.ActiveWindows
    member _.FreeWindows = maxWindows - custody.ActiveWindows
    member _.IdleReservedCount = custody.IdleReservedCount
    member _.SeenEnd = gap.SeenEnd
    /// Forward the adaptive reorder tolerance learned from cross-path arrival spread
    /// into the gap tracker. See WindowRxGapTracker.ReorderToleranceNs.
    member _.SetReorderTolerance(ns: int64) = gap.ReorderToleranceNs <- ns
    member _.NextGrant() = custody.NextGrant()
    member _.StepUsed(step: uint64) = custody.TryStepUsed step
    member _.Missing(step: uint64) = custody.MissingKnown step
    /// Only authenticated, fully decoded steps are complete. Unknown lengths
    /// must not be mistaken for empty or completed steps.
    member _.IsStepComplete(step: uint64) =
        match custody.MissingKnown step with
        | ValueSome mask -> mask = 0us
        | ValueNone -> false
    member _.StepKnownCount(step: uint64) =
        match custody.TryStepUsed step, custody.MissingKnown step with
        | ValueSome used, ValueSome missing ->
            used - System.Numerics.BitOperations.PopCount(uint32 missing)
        | _ -> 0
    /// Bit j represents step fromStep+j. No wrap past the step number limit.
    member this.BuildDecodedBitmap(fromStep: uint64) =
        let mutable a = 0UL
        let mutable b = 0UL
        let mutable c = 0UL
        let mutable d = 0UL
        for j = 0 to 255 do
            if uint64 j <= UInt64.MaxValue - fromStep && this.IsStepComplete(fromStep + uint64 j) then
                let bit = 1UL <<< (j % 64)
                match j / 64 with
                | 0 -> a <- a ||| bit
                | 1 -> b <- b ||| bit
                | 2 -> c <- c ||| bit
                | _ -> d <- d ||| bit
        struct (a, b, c, d)
    /// Unknown step lengths are conservatively treated as up to 16 missing slots.
    member _.Deficit(tLo: uint64, span: int) =
        if span < 0 || span > 256 then invalidArg (nameof span) "must be in 0..256"
        let mutable total = 0
        for i = 0 to span - 1 do
            if uint64 i <= UInt64.MaxValue - tLo then
                match custody.MissingKnown(tLo + uint64 i) with
                | ValueSome missing -> total <- total + System.Numerics.BitOperations.PopCount(uint32 missing)
                | ValueNone -> total <- total + 16
        total
    /// Per-step missing-slot masks for steps tLo..tLo+3, packed as 16-bit lanes into a
    /// uint64. A step with no authenticated length reports all 16 slots missing.
    member _.MissingBitmaps(tLo: uint64) =
        let mutable packed = 0UL
        for j = 0 to 3 do
            if uint64 j <= UInt64.MaxValue - tLo then
                let missing =
                    match custody.MissingKnown(tLo + uint64 j) with
                    | ValueSome m -> uint64 m
                    | ValueNone -> 0xFFFFUL
                packed <- packed ||| (missing <<< (16 * j))
        packed
    member _.ObserveEnd(endExclusive: uint64, nowNs: int64) =
        if endExclusive = 0UL then true
        else gap.ObserveSealed(endExclusive - 1UL, custody.PublishedLimit, nowNs)
    member _.OfferSource(step: uint64, slot: int, used: int, symbol: ReadOnlySpan<byte>) =
        let result = custody.AddSource(step, slot, used, symbol)
        match result with
        | WindowCodec.AddOutcome.Innovative
        | WindowCodec.AddOutcome.Duplicate -> custody.DeliverAvailable(step / 4UL, deliver) |> ignore
        | WindowCodec.AddOutcome.Invalid -> conflicts <- conflicts + 1L
        | _ -> ()
        result
    member _.OfferWindowParity(meta: Meta, symbol: ReadOnlySpan<byte>) =
        let result = custody.AddParity(meta, symbol)
        match result with
        | WindowCodec.AddOutcome.Innovative
        | WindowCodec.AddOutcome.Duplicate ->
            inParity <- true
            try custody.DeliverAvailable(meta.StepId / 4UL, deliver) |> ignore
            finally inParity <- false
        | WindowCodec.AddOutcome.Invalid -> conflicts <- conflicts + 1L
        | _ -> ()
        result
    /// Record progress only for accepted authenticated metadata. Time is supplied by
    /// the owner and the gap tracker rejects backwards time.
    member this.OfferSourceAt(step: uint64, slot: int, used: int, symbol: ReadOnlySpan<byte>, nowNs: int64) =
        let result = this.OfferSource(step, slot, used, symbol)
        match result with
        | WindowCodec.AddOutcome.Innovative | WindowCodec.AddOutcome.Duplicate when step <> UInt64.MaxValue ->
            gap.ObserveSealed(step, custody.PublishedLimit, nowNs) |> ignore
            gap.Advance(custody.DecodedFrontier, nowNs) |> ignore
        | _ -> ()
        result
    member this.OfferWindowParityAt(meta: Meta, symbol: ReadOnlySpan<byte>, nowNs: int64) =
        let result = this.OfferWindowParity(meta, symbol)
        match result with
        | WindowCodec.AddOutcome.Innovative | WindowCodec.AddOutcome.Duplicate ->
            // AddParity has already validated Aux and checked the addition against grant.
            let steps = (uint64 meta.Aux - 1UL) / 16UL + 1UL
            let last = meta.StepId + steps - 1UL
            gap.ObserveSealed(last, custody.PublishedLimit, nowNs) |> ignore
            gap.Advance(custody.DecodedFrontier, nowNs) |> ignore
        | _ -> ()
        result
    member _.TryTakeKnown(step: byref<uint64>, slot: byref<int>, isRecovered: byref<bool>) =
        if known.Count = 0 then false
        else
            let struct (s, i, r) = known.Dequeue()
            step <- s
            slot <- i
            isRecovered <- r
            let mutable count = 0
            borrowed.TryGetValue(s, &count) |> ignore
            borrowed.[s] <- count + 1
            true
    member _.FinishKnown(step: uint64) =
        match borrowed.TryGetValue step with
        | true, count when count > 0 ->
            if count = 1 then borrowed.Remove step |> ignore
            else borrowed.[step] <- count - 1
            custody.StepUndelivered(step, -1)
        | _ -> invalidOp "no borrowed source for this step"
    member _.StepUndelivered(step: uint64, delta: int) = custody.StepUndelivered(step, delta)
    member _.WasRecovered(step: uint64, slot: int) = recovered.Contains(struct (step, slot))
    member _.AcknowledgeRecovered(step: uint64, slot: int) = recovered.Remove(struct (step, slot)) |> ignore
    member _.Source(step: uint64, slot: int) = (custody :> ISourceStore).Source(step, slot)
    member internal _.BeforeRecoveredRelease
        with set (callback: Action<uint64, int>) = beforeRecoveredRelease <- Some callback
    member _.Advance(nowNs: int64) =
        custody.Advance(beforeRelease = retireRecovered)
        gap.Advance(custody.DecodedFrontier, nowNs) |> ignore
    member _.TryNackRange(nowNs: int64, span: byref<int>) =
        gap.Advance(custody.DecodedFrontier, nowNs) |> ignore
        // Do not invent a range when the tracker reports none. An unconditional ceiling of
        // DecodedFrontier + window budget looked like a cure for a stalled decoder, but on an
        // idle link where both sides are aligned (rx_ack == peer tx_head, no hole at all) it
        // asked for repairs every 10 ms forever: the peer answered with parity that could not
        // help, and the extra traffic pushed iperf_1..3 from 115/108/102 down to 5.6/19.3/0.7
        // Mbit/s in the 5 %-loss matrix. A real stall still asks: TryRange reports any range
        // the grant admits, and the grant stays ahead of the decoded frontier on its own.
        gap.TryRange(nowNs, &span)
    interface ISourceStore with
        member _.Source(step, slot) = (custody :> ISourceStore).Source(step, slot)
    interface IWindowDecoderSnapshot with
        member x.OfferWindowParity(meta, symbol) =
            match x.OfferWindowParity(meta, symbol) with
            | WindowCodec.AddOutcome.Innovative -> EquationResult.Innovative
            | WindowCodec.AddOutcome.Duplicate -> EquationResult.Redundant
            | WindowCodec.AddOutcome.OutOfCapacity -> EquationResult.OutOfWindow
            | _ -> EquationResult.Useless
        member x.StepUndelivered(step, delta) = x.StepUndelivered(step, delta)
        member x.FinishKnown(step) = x.FinishKnown(step)
        member x.SafeGrant = x.NextGrant()
        member x.ObserveEndAt(endExclusive, nowNs) = x.ObserveEnd(endExclusive, nowNs)
        member x.AdvanceAt(nowNs) = x.Advance(nowNs)
        member x.TryNackRange(nowNs, span) = x.TryNackRange(nowNs, &span)
