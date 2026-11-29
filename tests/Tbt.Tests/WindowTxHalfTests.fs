module Tbt.Tests.WindowTxHalfTests

open System
open Xunit
open Tbt.Codec
open Tbt.Contracts
open Tbt.Crypto
open Tbt.Session
open Tbt.Wire

type private Clock() =
    member val Time = 1_000_000_000L with get, set
    interface IClock with
        member x.NowNs() = x.Time
        member x.FreshNs() = x.Time

let private makeWithClock () =
    let key = Array.init 32 byte
    let send = KeyTable()
    let recv = KeyTable()
    send.Install(0u, ReadOnlySpan key, 0UL)
    recv.Install(0u, ReadOnlySpan key, 0UL)
    let sealer = CellSealer(Direction.Up, 1024, send, NoHeaderMask())
    let opener = CellOpener(Direction.Up, 1024, recv, NoHeaderMask())
    let clock = Clock()
    let enc = WindowStepEncoder(1024, 16)
    let tx = TxHalf(Direction.Up, 1024, CodeField.Gf2, enc :> ICodecEncoder, sealer, 0.5, false, 0.0, 1.0, 0.0, 1.0, 64, 4, 128, clock, useWindowCodec = true)
    tx.InitialGrant 16UL
    tx, opener, clock

let private make () =
    let tx, opener, _ = makeWithClock ()
    tx, opener

let private add (tx: TxHalf) (value: byte) =
    let mutable slot = Span<byte>.Empty
    Assert.True(tx.TryBeginSource(&slot))
    slot.[Layout.EnvelopeLength] <- value
    tx.CommitSource({ RealLength = 1; FlowSlot = 1uy; Flags = StreamFlags.None; FlowGeneration = 1u; StreamOffset = 0UL }, false) |> ignore

let private openFrame (opener: CellOpener) (frame: byte[]) =
    let mutable counter = 0UL
    Assert.True(opener.TryOpen(Span frame, 0us, &counter))
    let mutable meta = Unchecked.defaultof<Meta>
    Assert.True(Meta.tryRead (ReadOnlySpan(frame, Layout.MetaOffset, Layout.MetaLength)) &meta)
    meta, counter

/// The peer's selective ack (spec 6.10) is an irrevocable statement about what it holds:
/// bit j names step TLo + 1 + j as decoded on its own, and `OnPeerDecodedBitmap`'s own
/// contract is to "never repair a step the peer already has". The same bitmap reaches the
/// sender in the WIN_ACK that carries the NACK, so a repair run must not spend cells on a
/// step the peer has proved complete, while a step it still lacks must still be repaired.
///
/// Wire shape used here, all of it legal: lane 0 for step 1 in the missing bitmap is
/// `MissingKnown = ValueSome 0ul` - the peer has no missing slot in that step (unknown
/// steps are the ones the code maps to 0xFFFF). So the run names step 0 and steps 2..3
/// as fully missing and step 1 as complete.
///
/// Fixed by consulting `peerDecoded` in the window NACK arm: a proved step is not
/// requested, while a zero lane without that proof keeps the conservative full-step
/// mask. The assertion below pins the promised outcome only.
[<Fact>]
let ``a step the peer proved decoded is not repaired while a real hole still is`` () =
    let tx, opener, _ = makeWithClock ()
    tx.InitialGrant 256UL
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let drain () =
        let cells = ResizeArray<struct (int * int)>()
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 8192us, 0us))
            let meta, _ = openFrame opener frame
            cells.Add(struct (int meta.StepId, int meta.Slot))
        cells.ToArray()
    // Drain each sealed step before the next: the queue limit is 64 cells and four steps
    // of sixteen would exceed it. Draining renders but acknowledges nothing, so all four
    // steps stay inside the window when the NACK arrives.
    for s in 1..4 do
        for _ in 1..16 do add tx (byte s)
        tx.Flush ()
        drain () |> ignore
    Assert.Equal(0UL, tx.PeerAck)
    Assert.Empty (drain ())
    // Bit 0 of b0 is step TLo + 1 = 1: the peer decoded step 1 on its own.
    tx.OnPeerDecodedBitmap(0UL, 1UL, 0UL, 0UL, 0UL)
    // Steps 0 and 2..3 are missing in every slot; step 1 has no missing slot.
    tx.OnNack(0UL, 4, 64, 0xFFFF_FFFF_0000_FFFFUL)
    let rendered = drain ()
    let slotsOf (step: int) =
        rendered
        |> Array.choose (fun struct (st, slot) -> if st = step then Some slot else None)
        |> Array.length
    Assert.True(slotsOf 1 = 0, sprintf "step 1 was proved decoded, yet %d repair cells were rendered" (slotsOf 1))
    Assert.True(slotsOf 0 > 0, "step 0 still lacks ranks and must be repaired")

/// A repair already waiting when the peer proves the step decoded must be withdrawn:
/// keeping it lets an already-held step occupy the single repair candidate and the
/// per-path budget while the real hole at a later step waits.
[<Fact>]
let ``a pending window repair is dropped once the peer proves that step decoded`` () =
    let tx, opener, _ = makeWithClock ()
    tx.InitialGrant 256UL
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let drain () =
        let cells = ResizeArray<struct (int * int)>()
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 8192us, 0us))
            let meta, _ = openFrame opener frame
            cells.Add(struct (int meta.StepId, int meta.Slot))
        cells.ToArray()
    for s in 1..4 do
        for _ in 1..16 do add tx (byte s)
        tx.Flush ()
        drain () |> ignore
    Assert.Equal(0UL, tx.PeerAck)
    Assert.Empty (drain ())
    // Only steps 1..3 are requested, so step 1 is the smallest pending candidate.
    tx.OnNack(1UL, 3, 48, 0xFFFF_FFFF_FFFF_FFFFUL)
    // Bit 0 of b0 names step TLo + 1 = 1; do not render before this proof arrives.
    tx.OnPeerDecodedBitmap(0UL, 1UL, 0UL, 0UL, 0UL)
    let rendered = drain ()
    let slotsOf (step: int) =
        rendered
        |> Array.choose (fun struct (st, slot) -> if st = step then Some slot else None)
        |> Array.length
    Assert.True(slotsOf 1 = 0, sprintf "proved-decoded step 1 still rendered %d cells" (slotsOf 1))
    Assert.True(slotsOf 2 > 0, "the real hole at step 2 must still be repaired")
    Assert.Equal(0UL, tx.PeerAck)

[<Fact>]
let ``a window NACK maps its own lane for the first four steps and a full step after that`` () =
    // The wire carries 64 bits: one 16-slot bitmap per step, for steps TLo..TLo+3 only.
    // A step past the fourth has no lane of its own, so it must fall back to the
    // conservative full-step mask. Reading a lane for it at a wrapped shift distance
    // would name another step's slots, and the receiver's real holes would never be
    // requested - the deficit would not fall and the same report would repeat.
    let tx, opener, _ = makeWithClock ()
    tx.InitialGrant 8192UL
    // Nine full steps, sixteen used sources each, and every frame drained, so the queue
    // is empty and every later frame can only be a repair.
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let drain () =
        let cells = ResizeArray<struct (int * int)>()
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 8192us, 0us))
            let meta, _ = openFrame opener frame
            cells.Add(struct (int meta.StepId, int meta.Slot))
        cells.ToArray()
    // Drain each sealed step before filling the next one. The queue limit is 64 cells;
    // nine steps x sixteen symbols held at once would stop TryBeginSource around step 5.
    // Draining renders the cells but advances neither PeerAck nor the encoder's held steps,
    // so the nine steps remain inside the window when the NACK arrives.
    for _ in 1..9 do
        for src in 0..15 do add tx (byte src)
        tx.Flush ()
        drain () |> ignore
    Assert.Equal(0UL, tx.PeerAck)
    let rendered = drain ()
    Assert.Empty rendered
    // Distinct, nonzero lanes: step j is asked for exactly slot j.
    tx.OnNack(0UL, 9, 64, 0x0008_0004_0002_0001UL)
    let rendered = drain ()
    let slotsOf (step: int) =
        rendered
        |> Array.choose (fun struct (st, slot) -> if st = step then Some slot else None)
        |> Set.ofArray
    for j in 0..3 do
        Assert.Equal<Set<int>>(Set.singleton j, slotsOf j)
    for j in [ 4; 8 ] do
        Assert.Equal<Set<int>>(Set.ofSeq (seq { 0..15 }), slotsOf j)

[<Fact>]
let ``a warmed window parity render reuses its payload and a refused render allocates nothing`` () =
    // TryRenderWindowParity allocates a fresh symbolSize payload whenever the window has nothing
    // pending, and commit always removes the pending entry - so one render/commit/render cycle
    // per window pays an array per parity cell. A refused render pays one too and drops it,
    // because the allocation precedes the store, whose guards reject before touching dst. The
    // payload never escapes this type (only a CopyTo does), a pending entry is keyed by window
    // alone, and at most maxWindows are live: reuse is available. This pins what it must keep.
    let size = 64
    let enc = WindowStepEncoder(size, 16)
    let sealStep (k: int) (seed: int) =
        for slot in 0 .. k - 1 do
            let mutable target = Span<byte>.Empty
            Assert.True(enc.TryGetFillSlot(slot, &target))
            target.[Layout.EnvelopeLength] <- byte (seed + slot)
            target.[Layout.EnvelopeLength + 1] <- byte (0x5A ^^^ (seed + slot))
        enc.Seal k |> ignore
    // Window 0 is steps 0..3, window 1 is steps 4..7, with different source bytes.
    for step in 0 .. 7 do
        sealStep 4 (step * 37)
    let dst = Array.zeroCreate<byte> size
    let retry = Array.zeroCreate<byte> size
    let other = Array.zeroCreate<byte> size
    let mutable meta = Unchecked.defaultof<Meta>
    Assert.True(enc.TryRenderWindowParity(0UL, 0, Span<byte> dst, &meta))
    // A retry of the same pending index must resend exactly what was authenticated, and must
    // not allocate: retaining the frame exists for that.
    let mutable retryMeta = Unchecked.defaultof<Meta>
    let beforeRetry = GC.GetAllocatedBytesForCurrentThread()
    Assert.True(enc.TryRenderWindowParity(0UL, 0, Span<byte> retry, &retryMeta))
    Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeRetry)
    Assert.True((dst = retry), "a retry of the pending parity returned different bytes")
    // Commit retires the pending entry, so the next index is a normal render. Measured call.
    enc.CommitParityIndex 0UL
    Assert.Equal(1, enc.NextParityIndex 0UL)
    let beforeNext = GC.GetAllocatedBytesForCurrentThread()
    Assert.True(enc.TryRenderWindowParity(0UL, 1, Span<byte> retry, &meta))
    Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeNext)
    Assert.True((retry |> Array.exists (fun b -> b <> 0uy)), "the rendered parity was empty")
    // A refused render must allocate nothing and leave dst alone: p = 5 is not the next index,
    // so WindowTxStore.TryRenderParity rejects it before its own dst.Clear().
    let beforeRefuse = GC.GetAllocatedBytesForCurrentThread()
    Assert.False(enc.TryRenderWindowParity(0UL, 5, Span<byte> other, &meta))
    Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeRefuse)
    Assert.True((other |> Array.forall (fun b -> b = 0uy)), "a refused render touched dst")
    // Two windows pending at once must not share one payload: render window 1 while window 0
    // still holds an uncommitted parity, retry both, and each must keep its own bytes.
    Assert.True(enc.TryRenderWindowParity(4UL, 0, Span<byte> other, &meta))
    let windowOne = Array.copy other
    Array.Clear dst
    Assert.True(enc.TryRenderWindowParity(0UL, 1, Span<byte> dst, &meta))
    Assert.True((dst <> windowOne), "two windows produced the same parity")
    Array.Clear retry
    Assert.True(enc.TryRenderWindowParity(4UL, 0, Span<byte> retry, &meta))
    Assert.True((retry = windowOne), "the second window's retained parity was overwritten")
    Array.Clear other
    Assert.True(enc.TryRenderWindowParity(0UL, 1, Span<byte> other, &meta))
    Assert.True((other = dst), "the first window's retained parity was overwritten")

[<Fact>]
let ``releasing through the window adapter allocates no scratch list and keeps the live window`` () =
    // WindowStepEncoder.Release is what the session actually calls once per completed window
    // (StepsPerWindow = 4) on the producer side. The window store and the receive-side pool now
    // release in a single pass; the adapter still kept its own obsolete accumulator for the
    // parity cursor and the pending parity entry, and rebuilt it on every call that freed
    // anything. Both halves are asserted together: the warmed call costs nothing, and it still
    // drops exactly the released windows parity state while leaving the live window cursor
    // alone - otherwise no allocation could be bought by skipping the work.
    let enc = WindowStepEncoder(1024, 16)
    let sealStep (k: int) (seed: int) =
        for slot in 0 .. k - 1 do
            let mutable target = Span<byte>.Empty
            Assert.True(enc.TryGetFillSlot(slot, &target))
            target.[Layout.EnvelopeLength] <- byte (seed + slot)
        enc.Seal k |> ignore
    // Three windows: the measured call releases windows 0 and 1, and window 2 must survive.
    for step in 0 .. 11 do
        sealStep 4 (step * 4)
    // Give window 2 a committed parity cursor (1), so the live-window assertion checks real
    // state rather than a default.
    let dst = Array.zeroCreate<byte> 1024
    let mutable meta = Unchecked.defaultof<Meta>
    Assert.True(enc.TryRenderWindowParity(8UL, 0, Span<byte> dst, &meta))
    enc.CommitParityIndex 2UL
    Assert.Equal(1, enc.NextParityIndex 2UL)
    // Warm the walk on window 0: the first enumeration compiles the dictionary enumerator, which
    // is a runtime cost and not the code under test.
    enc.Release 4UL
    Assert.Equal(4UL, enc.Tail)
    // Leave window 1 with a rendered but uncommitted parity, so the measured release below has a
    // pending entry of its own to drop for a window it retires.
    Assert.True(enc.TryRenderWindowParity(4UL, 0, Span<byte> dst, &meta))
    let before = GC.GetAllocatedBytesForCurrentThread()
    enc.Release 8UL
    let cost = GC.GetAllocatedBytesForCurrentThread() - before
    Assert.Equal(0L, cost)
    // The measured call really did the work it is supposed to do.
    Assert.Equal(8UL, enc.Tail)
    Assert.Equal(0, enc.StepUsed 0UL)
    Assert.Equal(0, enc.StepUsed 4UL)
    Assert.Equal(4, enc.StepUsed 8UL)
    // The released windows parity cursors are gone; the live window one is intact.
    Assert.Equal(-1, enc.NextParityIndex 1UL)
    Assert.Equal(1, enc.NextParityIndex 2UL)
    // The pending half is the observable one. Window 1 was released with its parity still
    // uncommitted, so committing it now must fail: a retained entry would quietly accept a
    // commit for a window that no longer exists, and set a cursor nothing will ever read.
    Assert.ThrowsAny<exn>(fun () -> enc.CommitParityIndex 1UL) |> ignore

[<Fact>]
let ``a rendered window repair is recorded, and draining the initial step is not`` () =
    // Default codec is window and new-repair is off, so the only repair a receiver can hope for
    // is a window repair. Kind 15 (RepairRendered) covers the legacy queue and is therefore
    // structurally silent on that path: a post-mortem could see the request and the frozen
    // frontier with no way to tell whether a repair was ever rendered for the step. This
    // contract records the render itself (kind 18) and, just as importantly, proves the record
    // is not produced by the initial drain, so an ordinary first pass cannot be read as a
    // solicited repair.
    let tmp = IO.Path.GetTempFileName()
    Trace.start tmp
    try
        let tx, opener, _ = makeWithClock ()
        let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
        // A partial step, a full step, then a partial tail. Step 1 must have used sources, or
        // the request for it is refused by the guard and this fixture would prove nothing.
        for i = 0 to 2 do add tx (byte (10 + i))
        tx.Flush()
        for i = 0 to 15 do add tx (byte (30 + i))
        for i = 0 to 1 do add tx (byte (80 + i))
        tx.Flush()
        let mutable initialRenders = 0
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
            initialRenders <- initialRenders + 1
        Assert.True(initialRenders > 0, "the fixture rendered nothing to compare against")
        Assert.False(tx.LastRenderedWasRepair, "baseline parity was reported as a rendered repair")
        Trace.flush ()
        Assert.False(
            IO.File.ReadAllLines tmp |> Array.exists (fun l -> l.StartsWith "18 "),
            "baseline parity was recorded as a window repair")

        // The peer reports it lacks ranks for step 1, which has five used sources.
        tx.OnNack(1UL, 1, 16, 0UL)
        Assert.True(tx.HasCandidate, "no repair was scheduled for the requested step")
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        Assert.True(tx.LastRenderedWasRepair, "a rendered window repair was not reported")
        // Link the record to the frame that carried it: the repair renders as a DATA cell for
        // step 1, so a row naming step 1 cannot be satisfied by an unrelated render.
        let meta, _ = openFrame opener frame
        Assert.Equal(CellType.Data, meta.Type)
        Assert.Equal(1UL, meta.StepId)
        Trace.flush ()
        let rows =
            IO.File.ReadAllLines tmp
            |> Array.filter (fun l -> l.StartsWith "18 ")
            |> Array.map (fun l -> l.Split ' ')
            |> Array.filter (fun f -> f.Length >= 5)
        Assert.True(rows.Length > 0, "a rendered window repair left no trace row")
        Assert.True(
            rows |> Array.exists (fun f -> f.[1] = "1" && f.[2] = "0"),
            "the record did not name the step and path the repair was rendered for")
    finally
        Trace.flush ()
        TraceGate.On <- false
        try IO.File.Delete tmp with _ -> ()

[<Fact>]
let ``unpaced repair credit resets only for a rendered repair`` () =
    let advance = Tbt.Carrier.SessionCarrierInternals.advanceRepairCredit
    Assert.Equal(0, advance 2 true false)
    Assert.Equal(3, advance 2 false true)
    Assert.Equal(2, advance 2 false false)

[<Fact>]
let ``fill scans to the next live window when the frontier parity is exhausted`` () =
    let key = Array.init 32 byte
    let send = KeyTable()
    let recv = KeyTable()
    send.Install(0u, ReadOnlySpan key, 0UL)
    recv.Install(0u, ReadOnlySpan key, 0UL)
    let sealer = CellSealer(Direction.Up, 1024, send, NoHeaderMask())
    let opener = CellOpener(Direction.Up, 1024, recv, NoHeaderMask())
    let clock = Clock()
    let enc = WindowStepEncoder(1024, 16)
    let tx = TxHalf(Direction.Up, 1024, CodeField.Gf2, enc :> ICodecEncoder, sealer, 0.5, false, 0.0, 1.0, 0.0, 1.0, 64, 4, 128, clock, useWindowCodec = true)
    tx.InitialGrant 16UL
    let sealStep (k: int) (seed: int) =
        for slot in 0 .. k - 1 do
            let mutable target = Span<byte>.Empty
            Assert.True(enc.TryGetFillSlot(slot, &target))
            target.[Layout.EnvelopeLength] <- byte (seed + slot)
            target.[Layout.EnvelopeLength + 1] <- byte (0x5A ^^^ (seed + slot))
        enc.Seal k |> ignore
    for step in 0 .. 7 do sealStep 4 (step * 37)
    let dst = Array.zeroCreate<byte> 1024
    let mutable meta = Unchecked.defaultof<Meta>
    for p in 0 .. 47 do
        Assert.True(enc.TryRenderWindowParity(0UL, p, Span<byte> dst, &meta))
        enc.CommitParityIndex 0UL
    Assert.Equal(-1, enc.NextParityIndex 0UL)
    Assert.Equal(0, enc.NextParityIndex 1UL)
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let typ = tx.RenderFill(Span frame, 0us, 0UL, 16us, 0us)
    Assert.Equal(CellType.Parity, typ)
    let fillMeta, _ = openFrame opener frame
    Assert.Equal(CellType.Parity, fillMeta.Type)
    Assert.Equal(4UL, fillMeta.StepId)
    Assert.Equal(1, enc.NextParityIndex 1UL)

[<Fact>]
let ``encrypted window frames recover a missing whole step`` () =
    let tx, opener = make ()
    let decoder = WindowSnapshotDecoder(1024, 4, 1L <<< 20)
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    // Partial step followed by a full step and a partial tail in the same window.
    for i = 0 to 2 do add tx (byte (10 + i))
    tx.Flush()
    for i = 0 to 15 do add tx (byte (30 + i))
    for i = 0 to 1 do add tx (byte (80 + i))
    tx.Flush()
    let mutable dataDropped = 0
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        let meta, _ = openFrame opener frame
        let symbol = ReadOnlySpan<byte>(frame, Layout.SymbolOffset, 1024)
        match meta.Type with
        | CellType.Data when meta.StepId = 1UL -> dataDropped <- dataDropped + 1
        | CellType.Data -> decoder.OfferSource(meta.StepId, int meta.Slot, int meta.StepUsed, symbol) |> ignore
        | CellType.Parity -> decoder.OfferWindowParity(meta, symbol) |> ignore
        | _ -> failwith "unexpected window frame"
    Assert.Equal(16, dataDropped)
    // Exhausted or rank-deficient parity is repaired by original DATA.
    tx.OnNack(1UL, 1, 16, 0UL)
    let mutable attempts = 0
    while tx.HasCandidate && attempts < 128 do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        let meta, _ = openFrame opener frame
        let symbol = ReadOnlySpan<byte>(frame, Layout.SymbolOffset, 1024)
        match meta.Type with
        | CellType.Data -> decoder.OfferSource(meta.StepId, int meta.Slot, int meta.StepUsed, symbol) |> ignore
        | CellType.Parity -> decoder.OfferWindowParity(meta, symbol) |> ignore
        | _ -> failwith "unexpected repair frame"
        attempts <- attempts + 1
    let mutable step = 0UL
    let mutable slot = 0
    let mutable recovered = false
    let mutable count = 0
    while decoder.TryTakeKnown(&step, &slot, &recovered) do
        let expected = if step = 0UL then 10 + slot elif step = 1UL then 30 + slot else 80 + slot
        let actual = decoder.Source(step, slot)
        Assert.Equal(byte expected, actual.[Layout.EnvelopeLength])
        decoder.FinishKnown(step)
        count <- count + 1
    Assert.Equal(21, count)

[<Fact>]
let ``window parity carries snapshot and authenticated counters advance`` () =
    let tx, opener = make ()
    add tx 42uy
    tx.Flush()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let mutable previous = 0UL
    let mutable first = true
    let mutable parity = false
    let mutable count = 0
    while tx.HasCandidate && count < 100 do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        let meta, counter = openFrame opener frame
        if not first then Assert.True(counter > previous)
        first <- false
        previous <- counter
        Assert.NotEqual(CellType.Booster, meta.Type)
        if meta.Type = CellType.Parity then
            parity <- true
            Assert.True(WindowBridge.trySnapshotParityMask meta |> ValueOption.isSome)
        count <- count + 1
    Assert.True(parity)

[<Fact>]
let ``nack retransmits data with a fresh counter and fill is a pad`` () =
    let tx, opener = make ()
    add tx 99uy
    tx.Flush()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let mutable firstCounter = 0UL
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        let _, counter = openFrame opener frame
        firstCounter <- counter
    tx.OnNack(0UL, 1, 1, 0UL)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    let meta, counter = openFrame opener frame
    Assert.Equal(CellType.Data, meta.Type)
    Assert.True(counter > firstCounter)
    Assert.Equal(99uy, frame.[Layout.SymbolOffset + Layout.EnvelopeLength])
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        openFrame opener frame |> ignore
    // The step is still unacknowledged, so an unused window parity is the useful
    // fill; PAD is only correct once no unacknowledged step can still be repaired.
    let unackedFill = tx.RenderFill(Span frame, 0us, 0UL, 16us, 0us)
    let unacked, _ = openFrame opener frame
    Assert.Equal(unackedFill, unacked.Type)
    if unackedFill = CellType.Parity then
        Assert.True(WindowBridge.trySnapshotParityMask unacked |> ValueOption.isSome)
    else
        Assert.Equal(CellType.Pad, unackedFill)
    tx.OnPeerAck(1UL, 16us)
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        openFrame opener frame |> ignore
    Assert.Equal(CellType.Pad, tx.RenderFill(Span frame, 0us, 0UL, 16us, 0us))
    let fill, _ = openFrame opener frame
    Assert.Equal(CellType.Pad, fill.Type)
    Assert.Equal(0u, fill.KHist)

[<Fact>]
let ``window tail timeout repairs without an RTT sample and stops after acknowledgement`` () =
    let tx, opener, clock = makeWithClock ()
    add tx 61uy
    tx.Flush()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        openFrame opener frame |> ignore
    Assert.Equal(Int64.MaxValue, tx.MinRttNs)
    // The earlier heartbeat is a separate deadline; after sending it the
    // scheduler must expose the tail-repair deadline without an RTT sample.
    clock.Time <- 1_050_000_000L
    Assert.True(tx.HeartbeatDue)
    tx.RenderHeartbeat(Span frame, 0us, 0UL, 16us, 0us)
    openFrame opener frame |> ignore
    clock.Time <- 1_199_999_999L
    tx.Prepare()
    Assert.False(tx.RepairWaiting)
    Assert.True(tx.NextHeartbeatNs <= 1_200_000_000L)
    clock.Time <- 1_200_000_000L
    tx.Prepare()
    Assert.True(tx.RepairWaiting)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    let repaired, _ = openFrame opener frame
    Assert.Equal(CellType.Data, repaired.Type)
    Assert.Equal(0UL, repaired.StepId)
    Assert.Equal(61uy, frame.[Layout.SymbolOffset + Layout.EnvelopeLength])
    clock.Time <- 1_399_999_999L
    tx.Prepare()
    Assert.False(tx.RepairWaiting)
    tx.OnPeerAck(1UL, 16us)
    clock.Time <- 2_000_000_000L
    tx.Prepare()
    Assert.False(tx.RepairWaiting)
    Assert.Equal(Int64.MaxValue, tx.NextHeartbeatNs)

[<Fact>]
let ``exhausted window parity falls back to authenticated data repair`` () =
    let tx, opener = make ()
    add tx 73uy
    tx.Flush()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let mutable previous = 0UL
    let mutable started = false
    let observe () =
        let meta, counter = openFrame opener frame
        if started then Assert.True(counter > previous, "counter must advance for every sealed frame")
        started <- true
        previous <- counter
        Assert.NotEqual(CellType.Booster, meta.Type)
        meta
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        observe () |> ignore
    let mutable exhausted = false
    let mutable fills = 0
    while not exhausted && fills < 49 do
        let kind = tx.RenderFill(Span frame, 0us, 0UL, 16us, 0us)
        let meta = observe ()
        Assert.Equal(kind, meta.Type)
        if kind = CellType.Pad then exhausted <- true
        else
            Assert.Equal(CellType.Parity, kind)
            Assert.True(WindowBridge.trySnapshotParityMask meta |> ValueOption.isSome)
        fills <- fills + 1
    Assert.True(exhausted, "48 parity indices must eventually be exhausted")
    tx.OnNack(0UL, 1, 1, 0UL)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    let repaired = observe ()
    Assert.Equal(CellType.Data, repaired.Type)
    Assert.Equal(0UL, repaired.StepId)
    Assert.Equal(0uy, repaired.Slot)
    Assert.Equal(73uy, frame.[Layout.SymbolOffset + Layout.EnvelopeLength])
