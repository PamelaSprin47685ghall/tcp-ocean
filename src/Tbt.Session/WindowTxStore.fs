namespace Tbt.Session

open System
open System.Collections.Generic
open Tbt.Codec
open Tbt.Wire

/// Owner-thread-only bounded source custody for experimental window coding.
[<Sealed>]
type private TxWindow(symbolSize: int) =
    let bytes = Array.zeroCreate<byte> (64 * symbolSize)
    let lengths = Array.zeroCreate<int> 4
    let mutable present = 0UL
    let mutable sealedCount = 0
    let mutable nextParity = 0
    member _.Bytes = bytes
    member _.Lengths = lengths
    member _.Present with get() = present and set value = present <- value
    member _.SealedCount with get() = sealedCount and set value = sealedCount <- value
    member _.NextParity with get() = nextParity and set value = nextParity <- value
    /// Restore the exact state a freshly constructed window has: every byte zero, no
    /// slot visible, no step sealed, no parity rendered. TryGetOpenSlot hands callers a
    /// raw span, so a partially written slot leaves trailing bytes behind; clearing only
    /// the visible slots would expose that residue to the next owner. This is the single
    /// place a window is reset, and it preserves Array.zeroCreate semantics verbatim.
    member _.ResetForPool() =
        // Present and SealedCount guard every read; TryGetOpenSlot clears each slot on first borrow.
        lengths.[0] <- 0
        lengths.[1] <- 0
        lengths.[2] <- 0
        lengths.[3] <- 0
        present <- 0UL
        sealedCount <- 0
        nextParity <- 0

/// Each accepted source remains stable until its whole window is acknowledged and
/// the caller has explicitly confirmed that no outstanding references remain.
[<Sealed>]
type WindowTxStore(symbolSize: int, maxWindows: int, ?poolWindows: int) =
    let windows = Dictionary<uint64, TxWindow>()
    // Idle windows kept for reuse. Each costs 64*symbolSize bytes and each acknowledged
    // window is released exactly once, so retention absorbs churn rather than hoarding
    // capacity: two windows cover one release followed by one creation with a single slot
    // of slack for a burst. The cap is deliberately independent of maxWindows (it bounds
    // idle bytes, not live capacity) and is reported apart from live windows so the two
    // never have to be guessed at. The stack is pre-sized so the first releases allocate
    // nothing, which the release contract asserts.
    let poolCapacity = defaultArg poolWindows 2
    let free = Stack<TxWindow>(max 0 poolCapacity)
    let mutable pooledBytes = 0L
    let mutable releasedBefore = 0UL
    // One owner-thread reservation at a time. The returned span is valid only
    // until CommitWrite or CancelWrite; it must not escape that interval.
    let mutable reservedStep = 0UL
    let mutable reservedSlot = -1
    // An open step is private until its complete prefix is sealed.
    let mutable stepOpen = false
    let mutable openStep = 0UL
    let mutable openWindow = Unchecked.defaultof<TxWindow>
    let mutable openSlots = 0us
    // A pooled window is already all-zero and bookkeeping-free, so reuse adds no work;
    // a new window pays exactly the zeroing it always paid.
    let rentWindow () =
        if free.Count > 0 then
            let w = free.Pop()
            pooledBytes <- pooledBytes - 64L * int64 symbolSize
            w
        else TxWindow(symbolSize)

    // Take a window back into the pool. The precondition is the one ReleaseThrough
    // documents: the caller has established that no other reference to this window
    // remains. Reset happens here, in this one place, never on the way out.
    let returnToPool (w: TxWindow) =
        if free.Count < poolCapacity then
            w.ResetForPool()
            free.Push w
            pooledBytes <- pooledBytes + 64L * int64 symbolSize

    do
        if symbolSize <= 0 || symbolSize > Int32.MaxValue / 64 then invalidArg (nameof symbolSize) "invalid symbol size"
        if maxWindows <= 0 then invalidArg (nameof maxWindows) "must be positive"
        if poolCapacity < 0 then invalidArg (nameof poolWindows) "must not be negative"

    /// Live windows. Idle pooled windows are counted separately.
    member _.Count = windows.Count
    member _.PooledCount = free.Count
    /// Idle pooled payload bytes, excluding object headers. Kept apart from live bytes so
    /// diagnostics can show both without double counting and without hiding either.
    member _.PooledBytes = pooledBytes

    /// Return the authenticated DATA step length only after that step is sealed.
    member _.TryStepUsed(step: uint64) =
        match windows.TryGetValue(WindowBridge.windowId step) with
        | true, w when int (step % 4UL) < w.SealedCount ->
            ValueSome w.Lengths.[int (step % 4UL)]
        | _ -> ValueNone

    /// Borrow a slot in one private open step. Repeated requests return the same bytes.
    member internal _.TryGetOpenSlot(step: uint64, slot: int, target: byref<Span<byte>>) =
        target <- Span<byte>.Empty
        match WindowBridge.tryIndex (step, slot) with
        | ValueNone -> false
        | ValueSome index ->
            let id = WindowBridge.windowId step
            if reservedSlot >= 0 || id < releasedBefore || (stepOpen && openStep <> step) then false
            else
                let mutable w = Unchecked.defaultof<TxWindow>
                let found = windows.TryGetValue(id, &w)
                if not found && windows.Count >= maxWindows then false
                elif found && (w.SealedCount <> int (step % 4UL) || ((w.Present >>> ((int (step % 4UL)) * 16)) &&& 0xFFFFUL) <> 0UL) then false
                elif not found && step % 4UL <> 0UL then false
                else
                    if not found then
                        w <- rentWindow ()
                        windows.Add(id, w)
                    stepOpen <- true
                    openStep <- step
                    openWindow <- w
                    let slotBit = 1us <<< slot
                    let slotSpan = Span(w.Bytes, index * symbolSize, symbolSize)
                    if openSlots &&& slotBit = 0us then
                        slotSpan.Clear()
                        openSlots <- openSlots ||| slotBit
                    target <- slotSpan
                    true

    /// Publish the complete prefix in one owner-thread operation.
    member internal _.SealOpenStep(step: uint64, used: int) =
        if not stepOpen || openStep <> step || used < 1 || used > 16 then false
        else
            let prefix = uint16 ((1u <<< used) - 1u)
            let offset = int (step % 4UL)
            if openSlots &&& prefix <> prefix || openWindow.SealedCount <> offset
               || ((openWindow.Present >>> (offset * 16)) &&& 0xFFFFUL) <> 0UL then false
            else
                // Slots outside the prefix may contain abandoned writes. They are not published.
                openWindow.Present <- openWindow.Present ||| (uint64 prefix <<< (offset * 16))
                openWindow.Lengths.[offset] <- used
                openWindow.SealedCount <- offset + 1
                stepOpen <- false
                openWindow <- Unchecked.defaultof<TxWindow>
                openSlots <- 0us
                true

    /// Reserves one writable slot; it is invisible to readers until committed.
    member _.TryBeginWrite(step: uint64, slot: int, target: byref<Span<byte>>) =
        target <- Span<byte>.Empty
        let id = WindowBridge.windowId step
        match WindowBridge.tryIndex (step, slot) with
        | ValueNone -> false
        | ValueSome _ when stepOpen || reservedSlot >= 0 || id < releasedBefore -> false
        | ValueSome index ->
            let mutable w = Unchecked.defaultof<TxWindow>
            let found = windows.TryGetValue(id, &w)
            if not found && windows.Count >= maxWindows then false
            else
                if not found then
                    w <- rentWindow ()
                    windows.Add(id, w)
                let bit = 1UL <<< index
                if int (step % 4UL) < w.SealedCount || w.Present &&& bit <> 0UL then false
                else
                    reservedStep <- step
                    reservedSlot <- slot
                    let slotSpan = Span(w.Bytes, index * symbolSize, symbolSize)
                    slotSpan.Clear()
                    target <- slotSpan
                    true

    member _.CommitWrite(step: uint64, slot: int) =
        if reservedSlot <> slot || reservedSlot < 0 || reservedStep <> step then false
        else
            let w = windows.[WindowBridge.windowId step]
            let index = int (step % 4UL) * 16 + slot
            w.Present <- w.Present ||| (1UL <<< index)
            reservedSlot <- -1
            true

    member _.CancelWrite() =
        if reservedSlot >= 0 then
            let id = WindowBridge.windowId reservedStep
            let w = windows.[id]
            let index = int (reservedStep % 4UL) * 16 + reservedSlot
            Span(w.Bytes, index * symbolSize, symbolSize).Clear()
            reservedSlot <- -1
            if w.Present = 0UL && w.SealedCount = 0 then
                windows.Remove id |> ignore
                returnToPool w

    member _.TryWrite(step: uint64, slot: int, data: ReadOnlySpan<byte>) =
        let id = WindowBridge.windowId step
        match WindowBridge.tryIndex (step, slot) with
        | ValueNone -> false
        | ValueSome _ when stepOpen || reservedSlot >= 0 || id < releasedBefore || data.Length <> symbolSize -> false
        | ValueSome index ->
            let mutable w = Unchecked.defaultof<TxWindow>
            let found = windows.TryGetValue(id, &w)
            if not found && windows.Count >= maxWindows then false
            else
                if not found then
                    w <- rentWindow ()
                    windows.Add(id, w)
                let bit = 1UL <<< index
                if int (step % 4UL) < w.SealedCount || w.Present &&& bit <> 0UL then false
                else
                    data.CopyTo(Span(w.Bytes, index * symbolSize, symbolSize))
                    w.Present <- w.Present ||| bit
                    true

    /// Sealing requires a contiguous prefix of steps and exactly stepUsed sources.
    member _.SealStep(step: uint64, stepUsed: int) =
        let id = WindowBridge.windowId step
        match windows.TryGetValue id with
        | false, _ -> false
        | true, w ->
            let offset = int (step % 4UL)
            if stepOpen || (reservedSlot >= 0 && reservedStep = step) then false
            elif stepUsed < 1 || stepUsed > 16 || offset <> w.SealedCount then false
            else
                let actual = (w.Present >>> (offset * 16)) &&& 0xFFFFUL
                let expected = (1UL <<< stepUsed) - 1UL
                if actual <> expected then false
                else
                    w.Lengths.[offset] <- stepUsed
                    w.SealedCount <- offset + 1
                    true

    member private _.RenderParity(windowId: uint64, count: int, parityIdx: int, dst: Span<byte>) : Meta voption =
        match windows.TryGetValue windowId with
        | false, _ -> ValueNone
        | true, w when windowId > UInt64.MaxValue / 4UL || dst.Length <> symbolSize || parityIdx <> w.NextParity || parityIdx >= 48 || count < 1 || count > w.SealedCount -> ValueNone
        | true, w ->
            let mutable history = 0u
            for i = 0 to count - 1 do
                history <- history ||| (uint32 (w.Lengths.[i] - 1) <<< (i * 4))
            let tail = (count - 1) * 16 + w.Lengths.[count - 1]
            let meta = WindowBridge.parityMeta { WindowId = windowId; FirstStep = WindowBridge.firstStep windowId; ParityIdx = parityIdx; Tail = tail }
            let meta = { meta with KHist = history }
            let mask = (WindowBridge.trySnapshotParityMask meta).Value
            dst.Clear()
            for i = 0 to tail - 1 do
                if mask &&& (1UL <<< i) <> 0UL then
                    WindowCodec.xorInto (ReadOnlySpan(w.Bytes, i * symbolSize, symbolSize)) dst
            w.NextParity <- parityIdx + 1
            ValueSome meta

    /// Render the current full sealed prefix. Indices never repeat within a window.
    member this.TryRenderParity(windowId: uint64, parityIdx: int, dst: Span<byte>) : Meta voption =
        match windows.TryGetValue windowId with
        | true, w -> this.RenderParity(windowId, w.SealedCount, parityIdx, dst)
        | _ -> ValueNone

    /// Render the sealed prefix ending at inclusiveStep, never later steps.
    member this.TryRenderParityAtStep(windowId: uint64, inclusiveStep: uint64, parityIdx: int, dst: Span<byte>) : Meta voption =
        if WindowBridge.windowId inclusiveStep <> windowId then ValueNone
        else this.RenderParity(windowId, int (inclusiveStep % 4UL) + 1, parityIdx, dst)

    /// Caller must establish absence of outstanding source references before release.
    ///
    /// Short frontier advances remove by id; sparse or large advances scan resident windows.
    /// Both paths allocate no scratch collection. Removing the current dictionary key during
    /// enumeration is supported on .NET Core 3.0 and later.
    member _.ReleaseThrough(peerAck: uint64, noPendingReferences: bool) =
        if noPendingReferences && reservedSlot < 0 then
            let before = if stepOpen then min (peerAck / 4UL) (WindowBridge.windowId openStep) else peerAck / 4UL
            if before > releasedBefore then
                let distance = before - releasedBefore
                if distance <= uint64 windows.Count then
                    let mutable id = releasedBefore
                    while id < before do
                        match windows.TryGetValue id with
                        | true, w ->
                            windows.Remove id |> ignore
                            returnToPool w
                        | _ -> ()
                        id <- id + 1UL
                else
                    for KeyValue(id, w) in windows do
                        if id < before then
                            windows.Remove id |> ignore
                            returnToPool w
                releasedBefore <- before

    interface ISourceStore with
        member _.Source(step, slot) =
            match WindowBridge.tryIndex (step, slot), windows.TryGetValue(WindowBridge.windowId step) with
            | ValueSome index, (true, w) when w.Present &&& (1UL <<< index) <> 0UL ->
                ReadOnlySpan<byte>(w.Bytes, index * symbolSize, symbolSize)
            | _ -> ReadOnlySpan<byte>.Empty
