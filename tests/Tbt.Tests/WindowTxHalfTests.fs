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

let private makeMode capacity (mode: RepairClockMode) =
    let key = Array.init 32 byte
    let send = KeyTable()
    let recv = KeyTable()
    send.Install(0u, ReadOnlySpan key, 0UL)
    recv.Install(0u, ReadOnlySpan key, 0UL)
    let sealer = CellSealer(Direction.Up, 1024, send, NoHeaderMask())
    let opener = CellOpener(Direction.Up, 1024, recv, NoHeaderMask())
    let clock = Clock()
    let enc = WindowStepEncoder(1024, capacity)
    let tx = TxHalf(Direction.Up, 1024, CodeField.Gf2, enc :> ICodecEncoder, sealer, 0.5, false, 0.0, 1.0, 0.0, 1.0, 64, 4, 128, clock, useWindowCodec = true, repairClockMode = mode)
    tx.InitialGrant (uint64 capacity)
    tx, opener, clock

let private makeWithCapacity capacity = makeMode capacity RepairClockMode.Srtt

let private makeWithClock () = makeWithCapacity 16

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

[<Fact>]
let ``a queued tail repair does not invalidate a clean RTT sample`` () =
    let tx, _, clock = makeWithClock ()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    add tx 7uy
    tx.Flush()
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    clock.Time <- 1_200_000_000L
    tx.Prepare()
    Assert.True(tx.RepairWaiting, "tail timeout must enqueue repair")
    Assert.Equal(0L, tx.WindowRepairFrames)
    // The original arrives before the queued repair is rendered.
    clock.Time <- 1_210_000_000L
    tx.OnPeerAck(1UL, 16us)
    Assert.Equal(0L, tx.RttSkipped)
    Assert.Equal(210_000_000L, tx.MinRttNs)
    Assert.False(tx.RepairWaiting)

[<Fact>]
let ``a repaired step is never sampled by Karn even though the walk finds it`` () =
    // Karn's rule: a sample behind a repair of *that* step measures the wait, not the path.
    // With one step sealed and then repaired, every step the walk can see was repaired, so
    // the ack must be skipped and must not seed MinRtt or SRTT.
    let tx, _, _ = makeWithClock ()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    add tx 9uy
    tx.Flush()
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    tx.OnNack(0UL, 1, 1, 1UL)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    Assert.True(tx.LastRenderedWasRepair)
    Assert.Equal(0L, tx.RttSkipped)
    tx.OnPeerAck(1UL, 16us)
    Assert.True((tx.RttSkipped = 1L), "a repaired step must not measure the path")
    Assert.Equal(Int64.MaxValue, tx.MinRttNs)
    Assert.False(tx.HasMinRttNs)

[<Fact>]
let ``a sample far above the observed minimum is capped at three times it`` () =
    // 3 x minRtt keeps one queueing stretch (or a stall) from ratcheting SRTT and every
    // deadline with it. The cap is exact, so the assertion pins a value and not a band.
    let tx, _, clock = makeWithClock ()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let render () =
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    add tx 1uy
    tx.Flush()
    render ()
    clock.Time <- clock.Time + 100_000_000L
    tx.OnPeerAck(1UL, 16us)
    Assert.Equal(100_000_000L, tx.MinRttNs)
    Assert.Equal(100_000_000.0, tx.SrttNs, 3)
    add tx 2uy
    tx.Flush()
    render ()
    // 400 ms is above the 3 x 100 ms cap, so 300 ms enters RFC 6298 smoothing.
    clock.Time <- clock.Time + 400_000_000L
    tx.OnPeerAck(2UL, 16us)
    Assert.True((tx.MinRttNs = 100_000_000L), "a capped sample must not raise the minimum")
    Assert.Equal(125_000_000.0, tx.SrttNs, 3)

[<Fact>]
let ``an ack of a pre-handshake seal cannot seed the minimum`` () =
    // A step sealed before the handshake finished can be acked seconds later. That gap is
    // not a path RTT; seeding from it pinned SRTT and MinRtt at 30 s on the live link.
    let tx, _, clock = makeWithClock ()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    add tx 3uy
    tx.Flush()
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    clock.Time <- clock.Time + 3_000_000_000L
    tx.OnPeerAck(1UL, 16us)
    Assert.Equal(1L, tx.RttSkipped)
    Assert.Equal(Int64.MaxValue, tx.MinRttNs)
    Assert.False(tx.HasMinRttNs)

[<Fact>]
let ``a cooling repair is invisible to wait queries but wakes on its own deadline`` () =
    let tx, _, clock = makeWithClock ()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    add tx 7uy
    tx.Flush()
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    clock.Time <- 1_200_000_000L
    tx.Prepare()
    Assert.True(tx.RepairWaiting, "tail timeout must enqueue repair")
    // Rendering the tail repair starts its cooldown instead of dropping it.
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    Assert.False(tx.HasCandidate, "a cooling repair must not read as a candidate")
    Assert.False(tx.RepairWaiting, "a cooling repair must not read as waiting")
    Assert.NotEqual(Int64.MaxValue, tx.NextRepairNs)
    let due = tx.NextRepairNs
    Assert.True(due > clock.Time, "the cooldown must name a future instant")
    // Before its deadline nothing wakes: the round may sleep to `due` exactly, so a
    // cooling repair must never drive the millisecond retry that a live candidate does.
    clock.Time <- due - 1L
    tx.Prepare()
    Assert.False(tx.RepairWaiting)
    Assert.False(tx.HasCandidate)
    // At the deadline the held repair is due again.
    clock.Time <- due
    tx.Prepare()
    Assert.True(tx.RepairWaiting, "the cooling repair is due again at its own deadline")

[<Fact>]
let ``the carrier baseline RTT alone resolves MinRttNs`` () =
    // Production printed `minrtt_ms=-` while carrying 30 Mbit: every ack-derived sample was
    // refused (repair pollution / a stale pre-handshake seal / a clock-domain skew), so the
    // buckets stayed unknown and every deadline sat on its floor. The kernel's per-path
    // minimum is already measured, so the carrier pushes it and it must be enough on its own.
    let tx, _, _ = makeWithClock ()
    Assert.Equal(Int64.MaxValue, tx.MinRttNs)
    tx.SetCarrierMinRtt(120_000_000L)
    Assert.Equal(120_000_000L, tx.MinRttNs)

[<Fact>]
let ``the carrier baseline tracks route changes instead of pinning the first value`` () =
    // A monotone minimum would keep the stale 120 ms floor forever and hold every deadline
    // short after the path actually moved to 200 ms.
    let tx, _, _ = makeWithClock ()
    tx.SetCarrierMinRtt(120_000_000L)
    Assert.Equal(120_000_000L, tx.MinRttNs)
    tx.SetCarrierMinRtt(200_000_000L)
    Assert.Equal(200_000_000L, tx.MinRttNs)

[<Fact>]
let ``the carrier baseline ignores unknown and non-positive samples`` () =
    // The carrier may see an empty batch, a mock path, or a kernel without TCP_INFO. A zero
    // would silently mean "unknown path RTT" and disable every deadline.
    let tx, _, _ = makeWithClock ()
    tx.SetCarrierMinRtt(150_000_000L)
    tx.SetCarrierMinRtt(0L)
    tx.SetCarrierMinRtt(-1L)
    tx.SetCarrierMinRtt(Int64.MaxValue)
    Assert.Equal(150_000_000L, tx.MinRttNs)

[<Fact>]
let ``new repair sampling skips an ancient clean step beyond sixteen repaired steps`` () =
    let tx, _, clock = makeWithCapacity 32
    tx.NewRepair <- true
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    for step in 0 .. 16 do
        add tx (byte step)
        tx.Flush()
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 32us, 0us))
    // Leave step 0 clean, and render a repair for each of the sixteen newer steps.
    for step in 1 .. 16 do
        tx.OnNack(uint64 step, 1, 1, 1UL)
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 32us, 0us))
        Assert.True(tx.LastRenderedWasRepair)
    clock.Time <- 1_100_000_000L
    tx.OnPeerAck(17UL, 32us)
    Assert.Equal(1L, tx.RttSkipped)
    Assert.Equal(Int64.MaxValue, tx.MinRttNs)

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
let ``new precise feedback withdraws unsent repairs for sources already held`` () =
    let tx, opener = make ()
    let decoder = WindowSnapshotDecoder(1024, 4, 1L <<< 20)
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let originals = Array.zeroCreate<byte[]> 4
    for i in 0 .. 3 do add tx (byte (40 + i))
    tx.Flush()
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        let meta, _ = openFrame opener frame
        if meta.Type = CellType.Data then
            let slot = int meta.Slot
            Assert.InRange(slot, 0, 3)
            let symbol = frame.[Layout.SymbolOffset .. Layout.SymbolOffset + 1023]
            originals.[slot] <- symbol
            if slot <> 2 then
                decoder.OfferSource(meta.StepId, slot, int meta.StepUsed, ReadOnlySpan<byte> symbol) |> ignore
        else
            Assert.Equal(CellType.Parity, meta.Type)
    Assert.Equal(ValueSome 4us, decoder.Missing 0UL)
    // An older report with no lane asks conservatively for the entire step.
    tx.OnNack(0UL, 1, 1, 0UL)
    Assert.True(tx.RepairWaiting)
    // The decoder's newer precise lane proves that only slot 2 is still missing.
    let missing =
        match decoder.Missing 0UL with
        | ValueSome bits -> bits
        | ValueNone -> failwith "decoder did not know the step"
    tx.OnNack(0UL, 1, 1, uint64 missing)
    let mutable repaired = 0
    while tx.HasCandidate && repaired < 16 do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        Assert.True(tx.LastRenderedWasRepair)
        let meta, _ = openFrame opener frame
        Assert.Equal(CellType.Data, meta.Type)
        Assert.Equal(0UL, meta.StepId)
        Assert.Equal(2uy, meta.Slot)
        let symbol = frame.[Layout.SymbolOffset .. Layout.SymbolOffset + 1023]
        Assert.Equal<byte[]>(originals.[2], symbol)
        decoder.OfferSource(meta.StepId, int meta.Slot, int meta.StepUsed, ReadOnlySpan<byte> symbol) |> ignore
        repaired <- repaired + 1
    Assert.False(tx.HasCandidate)
    Assert.Equal(1, repaired)
    Assert.True(decoder.IsStepComplete 0UL)
    let mutable step = 0UL
    let mutable slot = 0
    let mutable recovered = false
    let mutable count = 0
    while decoder.TryTakeKnown(&step, &slot, &recovered) do
        Assert.Equal(0UL, step)
        Assert.Equal<byte[]>(originals.[slot], decoder.Source(step, slot).ToArray())
        decoder.FinishKnown(step)
        count <- count + 1
    Assert.Equal(4, count)

[<Fact>]
let ``an older broad report cannot restore repairs ruled out by precise feedback`` () =
    let tx, opener = make ()
    let decoder = WindowSnapshotDecoder(1024, 4, 1L <<< 20)
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let originals = Array.zeroCreate<byte[]> 4
    for i in 0 .. 3 do add tx (byte (40 + i))
    tx.Flush()
    let mutable previousCounter = 0UL
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        let meta, counter = openFrame opener frame
        previousCounter <- counter
        if meta.Type = CellType.Data then
            let slot = int meta.Slot
            Assert.InRange(slot, 0, 3)
            let symbol = frame.[Layout.SymbolOffset .. Layout.SymbolOffset + 1023]
            originals.[slot] <- symbol
            if slot <> 2 then
                decoder.OfferSource(meta.StepId, slot, int meta.StepUsed, ReadOnlySpan<byte> symbol) |> ignore
        else
            Assert.Equal(CellType.Parity, meta.Type)
    // Drop parity so the receiver's missing lane describes the three received originals.
    let missing =
        match decoder.Missing 0UL with
        | ValueSome bits -> bits
        | ValueNone -> failwith "decoder did not know the step"
    Assert.Equal(4us, missing)
    tx.OnNack(0UL, 1, 1, uint64 missing)
    // An older report without a lane arrives later. It cannot make the three positively
    // known sources missing again, but must leave the real hole eligible for repair.
    tx.OnNack(0UL, 1, 1, 0UL)
    let mutable repaired = 0
    while tx.HasCandidate && repaired < 16 do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        Assert.True(tx.LastRenderedWasRepair)
        let meta, counter = openFrame opener frame
        Assert.True(counter > previousCounter)
        previousCounter <- counter
        Assert.Equal(CellType.Data, meta.Type)
        Assert.Equal(0UL, meta.StepId)
        Assert.Equal(2uy, meta.Slot)
        let symbol = frame.[Layout.SymbolOffset .. Layout.SymbolOffset + 1023]
        Assert.Equal<byte[]>(originals.[2], symbol)
        decoder.OfferSource(meta.StepId, int meta.Slot, int meta.StepUsed, ReadOnlySpan<byte> symbol) |> ignore
        repaired <- repaired + 1
    Assert.False(tx.HasCandidate)
    Assert.Equal(1, repaired)
    Assert.True(decoder.IsStepComplete 0UL)
    let mutable step = 0UL
    let mutable slot = 0
    let mutable recovered = false
    let mutable count = 0
    while decoder.TryTakeKnown(&step, &slot, &recovered) do
        Assert.Equal(0UL, step)
        Assert.Equal<byte[]>(originals.[slot], decoder.Source(step, slot).ToArray())
        decoder.FinishKnown(step)
        count <- count + 1
    Assert.Equal(4, count)

let private makeAdaptiveForDecay rho floor =
    let key = Array.init 32 byte
    let send = KeyTable()
    send.Install(0u, ReadOnlySpan key, 0UL)
    let sealer = CellSealer(Direction.Up, 1024, send, NoHeaderMask())
    let clock = Clock()
    let encoder = WindowStepEncoder(1024, 16)
    let tx = TxHalf(Direction.Up, 1024, CodeField.Gf2, encoder :> ICodecEncoder, sealer, rho, true, 0.0, 1.0, floor, 1.0, 1, 4, 128, clock, useWindowCodec = true)
    tx.InitialGrant 16UL
    for i in 0 .. 15 do add tx (byte i)
    tx.Flush()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    tx

[<Fact>]
let ``transient hole evidence stays inside the band and decays back to the floor`` () =
    for bitmap in [ 15UL; 255UL ] do
        let tx = makeAdaptiveForDecay 0.02 0.02
        tx.OnNack(0UL, 1, 1, bitmap)
        tx.OnPeerErasure 0us
        let lifted = tx.Rho
        // The boost is bounded: a hole report may add at most twelve points of parity.
        Assert.True(lifted >= 0.02 - 1e-9, sprintf "a hole report pulled rho under the floor: %f" lifted)
        Assert.True(lifted <= 0.02 + 0.12 + 1e-9, sprintf "the hole boost exceeded its cap: %f" lifted)
        let mutable previous = lifted
        for round in 1 .. 64 do
            tx.OnPeerErasure 0us
            Assert.True(tx.Rho <= previous + 1e-9,
                        sprintf "round %d: rho %f rose above %f without new evidence" round tx.Rho previous)
            Assert.True(tx.Rho >= 0.02 - 1e-9,
                        sprintf "round %d: rho %f fell under the floor" round tx.Rho)
            previous <- tx.Rho
        Assert.InRange(tx.Rho, 0.02 - 1e-9, 0.02 + 1e-9)

[<Fact>]
let ``sparse bitmap-less reports decay rho by one bounded step per round`` () =
    let tx = makeAdaptiveForDecay 0.2 0.0
    let mutable previous = tx.Rho
    for round in 1 .. 3 do
        tx.OnNack(0UL, 1, 1, 0UL)
        tx.OnPeerErasure 0us
        Assert.True(tx.Rho < previous - 1e-9, sprintf "round %d: rho must decay, not hold" round)
        Assert.True(previous - tx.Rho <= 0.02 + 1e-9,
                    sprintf "round %d: the decay step is bounded, %f -> %f" round previous tx.Rho)
        previous <- tx.Rho
    // Three bounded steps from 0.2 must leave rho far above the floor, not collapse it.
    Assert.True(tx.Rho >= 0.2 - 3.0 * 0.02 - 1e-9, sprintf "rho collapsed to %f" tx.Rho)

[<Fact>]
let ``older precise feedback does not inflate redundancy for sources already held`` () =
    let makeAdaptive () =
        let key = Array.init 32 byte
        let send = KeyTable()
        send.Install(0u, ReadOnlySpan key, 0UL)
        let sealer = CellSealer(Direction.Up, 1024, send, NoHeaderMask())
        let clock = Clock()
        let encoder = WindowStepEncoder(1024, 16)
        let tx = TxHalf(Direction.Up, 1024, CodeField.Gf2, encoder :> ICodecEncoder, sealer, 0.2, true, 0.0, 1.0, 0.0, 1.0, 64, 4, 128, clock, useWindowCodec = true)
        tx.InitialGrant 16UL
        for i in 0 .. 15 do add tx (byte i)
        tx.Flush()
        let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        tx

    let reordered = makeAdaptive ()
    let equivalent = makeAdaptive ()
    // The newer observation has only slots 0 and 1 missing. The older observation
    // was made before slots 2 and 3 arrived, so its missing set is a strict superset.
    reordered.OnNack(0UL, 1, 1, 3UL)
    equivalent.OnNack(0UL, 1, 1, 3UL)
    reordered.OnNack(0UL, 1, 1, 15UL)
    equivalent.OnNack(0UL, 1, 1, 3UL)
    reordered.OnPeerErasure(0us)
    equivalent.OnPeerErasure(0us)
    Assert.Equal(equivalent.Rho, reordered.Rho)

    // Repeated unresolved holes remain evidence even if repairs are queued.
    let unresolved = makeAdaptive ()
    let idle = makeAdaptive ()
    unresolved.OnNack(0UL, 1, 1, 15UL)
    unresolved.OnNack(0UL, 1, 1, 15UL)
    unresolved.OnPeerErasure(0us)
    idle.OnPeerErasure(0us)
    // Hole evidence acts on the ceiling the law may send, never on the erasure floor: with no
    // erasure reported both fixtures share one floor, and the report-only case must hold a
    // strictly higher ceiling. Comparing rho would read the fixture, not the law: an idle rho
    // above the ceiling is cut by the same `rho - 0.02` step whichever report arrived.
    Assert.True(unresolved.RhoControl.Limit > idle.RhoControl.Limit,
                sprintf "repeated unresolved holes must lift the ceiling: unresolved %f idle %f"
                    unresolved.RhoControl.Limit idle.RhoControl.Limit)
    Assert.Equal(idle.RhoControl.Floor, unresolved.RhoControl.Floor)

    // A zero lane means unknown, not an exact empty bitmap: it still names a hole, so the
    // round must lift the ceiling that a report-free round leaves on the floor.
    let adaptiveAt rho0 =
        let key = Array.init 32 byte
        let send = KeyTable()
        send.Install(0u, ReadOnlySpan key, 0UL)
        let sealer = CellSealer(Direction.Up, 1024, send, NoHeaderMask())
        let clock = Clock()
        let encoder = WindowStepEncoder(1024, 16)
        let tx =
            TxHalf(Direction.Up, 1024, CodeField.Gf2, encoder :> ICodecEncoder, sealer, rho0,
                   true, 0.0, 1.0, 0.0, 1.0, 64, 4, 128, clock, useWindowCodec = true)
        tx.InitialGrant 16UL
        for i in 0 .. 15 do add tx (byte i)
        tx.Flush()
        let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        tx
    let bitmapless = adaptiveAt 0.12
    let quietRound = adaptiveAt 0.12
    bitmapless.OnNack(0UL, 1, 1, 0UL)
    bitmapless.OnNack(0UL, 1, 1, 0UL)
    bitmapless.OnPeerErasure(0us)
    quietRound.OnPeerErasure(0us)
    Assert.True(bitmapless.RhoControl.Limit > quietRound.RhoControl.Limit,
                sprintf "bitmap-less holes must lift the ceiling: bitmapless limit %f quiet limit %f"
                    bitmapless.RhoControl.Limit quietRound.RhoControl.Limit)
    Assert.Equal(quietRound.RhoControl.Floor, bitmapless.RhoControl.Floor)

[<Fact>]
let ``cause snapshot identifies bounded active generations and positive peer evidence`` () =
    let tx, _, _ = makeWithClock ()
    for i = 0 to 2 do add tx (byte i)
    tx.Flush()
    add tx 10uy
    tx.Flush()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    tx.OnNack(0UL, 1, 1, 1UL)
    let struct (one, truncated) = tx.CauseSteps 1
    Assert.True(truncated)
    Assert.Single(one) |> ignore
    Assert.Equal(0UL, one.[0].Step)
    Assert.Equal(3, one.[0].Used)
    Assert.Equal(7us, one.[0].FirstDataMask)
    Assert.Equal(6us, one.[0].PeerKnownMask)
    let struct (both, complete) = tx.CauseSteps 2
    Assert.False(complete)
    Assert.Equal<uint64[]>([| 0UL; 1UL |], both |> Array.map (fun entry -> entry.Step))
    tx.OnPeerAck(1UL, 16us)
    let struct (remaining, _) = tx.CauseSteps 2
    Assert.Single(remaining) |> ignore
    Assert.Equal(1UL, remaining.[0].Step)

[<Fact>]
let ``a repair sent before its queued original replaces only that first copy`` () =
    let tx, opener, clock = makeWithClock ()
    let decoder = WindowSnapshotDecoder(1024, 4, 1L <<< 20)
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    for i = 0 to 2 do add tx (byte (40 + i))
    tx.Flush()
    // The step is sealed, but no ordinary DATA or parity has been rendered.
    tx.OnNack(0UL, 1, 1, 1UL)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    Assert.True(tx.LastRenderedWasRepair)
    Assert.Equal(1L, tx.WindowRepairFrames)
    Assert.Equal(0L, tx.WindowRepairRepeatFrames)
    Assert.Equal(0L, tx.WindowParityFrames)
    Assert.Equal(1L, tx.DataFirst)
    Assert.Equal(0L, tx.DataRetry)
    Assert.Equal(1L, tx.RepairFirst)
    Assert.Equal(0L, tx.RepairRepeat)
    Assert.Equal(1L, tx.RepairFirstWasDataFirst)
    let struct (entries, truncated) = tx.CauseSteps 1
    Assert.False(truncated)
    Assert.Single(entries) |> ignore
    Assert.Equal(0UL, entries.[0].Step)
    Assert.Equal(3, entries.[0].Used)
    Assert.Equal(1us, entries.[0].FirstDataMask)
    Assert.Equal(1us, entries.[0].RepairEverMask)
    // The exact NACK says slot 0 is missing, so slots 1 and 2 are peer-known.
    Assert.Equal(6us, entries.[0].PeerKnownMask)
    let first, firstCounter = openFrame opener frame
    Assert.Equal(CellType.Data, first.Type)
    Assert.Equal(0UL, first.StepId)
    Assert.Equal(0uy, first.Slot)
    Assert.Equal(40uy, frame.[Layout.SymbolOffset + Layout.EnvelopeLength])
    decoder.OfferSource(first.StepId, int first.Slot, int first.StepUsed, ReadOnlySpan<byte>(frame, Layout.SymbolOffset, 1024)) |> ignore
    let seen = Array.zeroCreate<int> 3
    seen.[0] <- 1
    let mutable parity = 0
    let mutable count = 0
    while tx.HasCandidate && count < 128 do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        let meta, _ = openFrame opener frame
        let symbol = ReadOnlySpan<byte>(frame, Layout.SymbolOffset, 1024)
        match meta.Type with
        | CellType.Data ->
            Assert.Equal(0UL, meta.StepId)
            let slot = int meta.Slot
            Assert.InRange(slot, 0, 2)
            seen.[slot] <- seen.[slot] + 1
            Assert.Equal(byte (40 + slot), symbol.[Layout.EnvelopeLength])
            decoder.OfferSource(meta.StepId, slot, int meta.StepUsed, symbol) |> ignore
        | CellType.Parity ->
            parity <- parity + 1
            decoder.OfferWindowParity(meta, symbol) |> ignore
        | _ -> failwith "unexpected window frame"
        count <- count + 1
    Assert.False(tx.HasCandidate)
    Assert.Equal<int[]>([| 1; 1; 1 |], seen)
    Assert.True(parity > 0)
    Assert.Equal(int64 parity, tx.WindowParityFrames)
    Assert.Equal(1L, tx.WindowRepairFrames)
    Assert.Equal(0L, tx.WindowRepairRepeatFrames)
    let mutable step = 0UL
    let mutable slot = 0
    let mutable recovered = false
    let mutable decoded = 0
    while decoder.TryTakeKnown(&step, &slot, &recovered) do
        Assert.Equal(0UL, step)
        Assert.Equal(byte (40 + slot), decoder.Source(step, slot).[Layout.EnvelopeLength])
        decoder.FinishKnown(step)
        decoded <- decoded + 1
    Assert.Equal(3, decoded)
    // A repeated request coalesces until the first repair's cooldown expires.
    tx.OnNack(0UL, 1, 1, 1UL)
    let due = tx.NextRepairNs
    Assert.True(due < Int64.MaxValue)
    clock.Time <- due
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    Assert.True(tx.LastRenderedWasRepair)
    Assert.Equal(2L, tx.WindowRepairFrames)
    Assert.Equal(1L, tx.WindowRepairRepeatFrames)
    Assert.Equal(int64 parity, tx.WindowParityFrames)
    Assert.Equal(3L, tx.DataFirst)
    Assert.Equal(1L, tx.DataRetry)
    Assert.Equal(1L, tx.RepairFirst)
    Assert.Equal(1L, tx.RepairRepeat)
    Assert.Equal(1L, tx.RepairFirstWasDataFirst)
    Assert.Equal(int64 parity, tx.ParityInitial)
    Assert.Equal(3L, decoder.KnownDirect + decoder.KnownRecovered)
    let repeated, repeatCounter = openFrame opener frame
    Assert.Equal(CellType.Data, repeated.Type)
    Assert.Equal(0UL, repeated.StepId)
    Assert.Equal(0uy, repeated.Slot)
    Assert.Equal(40uy, frame.[Layout.SymbolOffset + Layout.EnvelopeLength])
    Assert.True(repeatCounter > firstCounter)

[<Fact>]
let ``lost repair first copy is recovered by the window tail timeout`` () =
    let tx, opener, clock = makeWithClock ()
    let decoder = WindowSnapshotDecoder(1024, 4, 1L <<< 20)
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    for i in 0 .. 15 do add tx (byte (40 + i))
    tx.Flush()
    // The original for slot 0 is still queued when a repair of the same slot wins.
    tx.OnNack(0UL, 1, 1, 1UL)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    Assert.True(tx.LastRenderedWasRepair)
    let first, firstCounter = openFrame opener frame
    Assert.Equal(CellType.Data, first.Type)
    Assert.Equal(0UL, first.StepId)
    Assert.Equal(0uy, first.Slot)
    let lostSymbol = frame.[Layout.SymbolOffset .. Layout.SymbolOffset + 1023]
    Assert.Equal(40uy, lostSymbol.[Layout.EnvelopeLength])
    // Simulate loss after authenticated rendering. Drop proactive parity too: it must
    // not repair the hole before the timeout under test.
    let seen = Array.zeroCreate<int> 16
    let mutable rendered = 0
    while tx.HasCandidate && rendered < 128 do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        let meta, _ = openFrame opener frame
        match meta.Type with
        | CellType.Data ->
            Assert.Equal(0UL, meta.StepId)
            let slot = int meta.Slot
            Assert.InRange(slot, 0, 15)
            seen.[slot] <- seen.[slot] + 1
            Assert.Equal(byte (40 + slot), frame.[Layout.SymbolOffset + Layout.EnvelopeLength])
            decoder.OfferSource(meta.StepId, slot, int meta.StepUsed, ReadOnlySpan<byte>(frame, Layout.SymbolOffset, 1024)) |> ignore
        | CellType.Parity -> ()
        | _ -> failwith "unexpected window frame"
        rendered <- rendered + 1
    Assert.False(tx.HasCandidate)
    Assert.Equal(0, seen.[0])
    for slot in 1 .. 15 do Assert.Equal(1, seen.[slot])
    Assert.Equal(ValueSome 1us, decoder.Missing 0UL)
    Assert.False(decoder.IsStepComplete 0UL)
    // No ACK or further NACK: only the existing no-RTT-sample RTO can recover it.
    clock.Time <- 1_199_999_999L
    tx.Prepare()
    Assert.False(tx.RepairWaiting)
    clock.Time <- 1_200_000_000L
    tx.Prepare()
    Assert.True(tx.RepairWaiting)
    Assert.True(tx.TryRenderNext(Span frame, 1us, 0UL, 16us, 0us))
    Assert.True(tx.LastRenderedWasRepair)
    let mutable retryCounter = 0UL
    Assert.True(opener.TryOpen(Span frame, 1us, &retryCounter))
    let mutable retry = Unchecked.defaultof<Meta>
    Assert.True(Meta.tryRead (ReadOnlySpan(frame, Layout.MetaOffset, Layout.MetaLength)) &retry)
    Assert.Equal(CellType.Data, retry.Type)
    Assert.Equal(0UL, retry.StepId)
    Assert.Equal(0uy, retry.Slot)
    Assert.True(retryCounter > firstCounter)
    Assert.Equal<byte[]>(lostSymbol, frame.[Layout.SymbolOffset .. Layout.SymbolOffset + 1023])
    decoder.OfferSource(retry.StepId, int retry.Slot, int retry.StepUsed, ReadOnlySpan<byte>(frame, Layout.SymbolOffset, 1024)) |> ignore
    Assert.True(decoder.IsStepComplete 0UL)
    let mutable step = 0UL
    let mutable slot = 0
    let mutable recovered = false
    let mutable count = 0
    while decoder.TryTakeKnown(&step, &slot, &recovered) do
        Assert.Equal(0UL, step)
        Assert.Equal(byte (40 + slot), decoder.Source(step, slot).[Layout.EnvelopeLength])
        decoder.FinishKnown(step)
        count <- count + 1
    Assert.Equal(16, count)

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

[<Fact>]
let ``window parity uses the candidate step prefix and keeps refused render`` () =
    let enc = WindowStepEncoder(64, 16)
    for s in 0 .. 2 do
        let mutable dst = Span<byte>.Empty
        Assert.True(enc.TryGetFillSlot(0, &dst))
        dst.Fill(byte (s + 1))
        enc.Seal 1 |> ignore
    let first = Array.zeroCreate<byte> 64
    let retry = Array.zeroCreate<byte> 64
    let mutable meta = Unchecked.defaultof<Meta>
    let mutable retryMeta = Unchecked.defaultof<Meta>
    Assert.True(enc.TryRenderWindowParityForStep(0UL, 0, Span first, &meta))
    Assert.Equal(1us, meta.Aux)
    Assert.False(enc.TryRenderWindowParityForStep(1UL, 0, Span retry, &retryMeta))
    Assert.True(enc.TryRenderWindowParityForStep(0UL, 0, Span retry, &retryMeta))
    Assert.Equal<byte[]>(first, retry)
    Assert.Equal(meta.Aux, retryMeta.Aux)
    enc.CommitParityIndex 0UL
    Assert.True(enc.TryRenderWindowParityForStep(1UL, 1, Span retry, &retryMeta))
    Assert.Equal(17us, retryMeta.Aux)

[<Fact>]
let ``cooling repair yields to new data and heartbeat then wakes on deadline`` () =
    let tx, opener, clock = makeWithClock ()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    add tx 40uy
    tx.Flush()
    tx.OnNack(0UL, 1, 1, 1UL)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    Assert.True(tx.LastRenderedWasRepair)
    openFrame opener frame |> ignore
    let due = tx.NextRepairNs
    Assert.True(due > clock.Time && due < Int64.MaxValue)
    add tx 41uy
    add tx 42uy
    tx.Flush()
    tx.OnNack(1UL, 1, 1, 1UL)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    Assert.True(tx.LastRenderedWasRepair)
    let newer, _ = openFrame opener frame
    Assert.Equal(1UL, newer.StepId)
    let mutable sawOrdinary = false
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        let meta, _ = openFrame opener frame
        if meta.Type = CellType.Data && meta.StepId = 1UL && meta.Slot = 1uy then
            sawOrdinary <- true
            Assert.False(tx.LastRenderedWasRepair)
    Assert.True(sawOrdinary)
    clock.Time <- 1_050_000_000L
    Assert.True(tx.HeartbeatDue)
    Assert.True(tx.NextRepairNs <= due)
    clock.Time <- due
    tx.Prepare()
    Assert.True(tx.RepairWaiting)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    Assert.True(tx.LastRenderedWasRepair)
    let retry, _ = openFrame opener frame
    Assert.Equal(0UL, retry.StepId)

[<Fact>]
let ``exhausted known parity skips a repaired original in the same render`` () =
    let tx, opener = make ()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    add tx 10uy
    add tx 11uy
    tx.Flush()
    add tx 20uy
    add tx 21uy
    tx.Flush()
    // Exhaust the one window's parity indices without consuming ordinary candidates.
    let mutable exhausted = false
    let mutable count = 0
    while not exhausted && count < 49 do
        exhausted <- tx.RenderFill(Span frame, 0us, 0UL, 16us, 0us) = CellType.Pad
        openFrame opener frame |> ignore
        count <- count + 1
    Assert.True(exhausted)
    // Complementary exact reports prove both slots of step 0 are in custody.
    tx.OnNack(0UL, 1, 1, 1UL)
    tx.OnNack(0UL, 1, 1, 2UL)
    // A repair sends step 1 slot 0 before its queued original.
    tx.OnNack(1UL, 1, 1, 1UL)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    let repaired, _ = openFrame opener frame
    Assert.Equal(1UL, repaired.StepId)
    Assert.Equal(0uy, repaired.Slot)
    for expected in 0 .. 1 do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        let meta, _ = openFrame opener frame
        Assert.Equal(0UL, meta.StepId)
        Assert.Equal(byte expected, meta.Slot)
    // The exhausted parity has no missing slot; the following original is already
    // repaired. One call must skip both and return the next useful original.
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    let next, _ = openFrame opener frame
    Assert.Equal(CellType.Data, next.Type)
    Assert.Equal(1UL, next.StepId)
    Assert.Equal(1uy, next.Slot)

[<Fact>]
let ``window adaptive loss floor never exceeds configured rho maximum`` () =
    let key = Array.init 32 byte
    let send = KeyTable()
    send.Install(0u, ReadOnlySpan key, 0UL)
    let sealer = CellSealer(Direction.Up, 1024, send, NoHeaderMask())
    let clock = Clock()
    let encoder = WindowStepEncoder(1024, 16)
    let tx = TxHalf(Direction.Up, 1024, CodeField.Gf2, encoder :> ICodecEncoder, sealer, 0.05, true, 0.0, 0.10, 0.0, 1.0, 1, 4, 128, clock, useWindowCodec = true)
    tx.InitialGrant 16UL
    add tx 7uy
    tx.Flush()
    tx.OnPeerErasure 32768us
    Assert.InRange(tx.Rho, 0.0, 0.10)

[<Fact>]
let ``window rho descends above ceiling even with repeated nacks and respects sudden loss floor`` () =
    let key = Array.init 32 byte
    let send = KeyTable()
    send.Install(0u, ReadOnlySpan key, 0UL)
    let sealer = CellSealer(Direction.Up, 1024, send, NoHeaderMask())
    let clock = Clock()
    let encoder = WindowStepEncoder(1024, 16)
    let tx = TxHalf(Direction.Up, 1024, CodeField.Gf2, encoder :> ICodecEncoder, sealer, 0.53, true, 0.0, 1.0, 0.0, 1.0, 1, 4, 128, clock, useWindowCodec = true)
    tx.InitialGrant 16UL
    add tx 7uy
    tx.Flush()
    let mutable prior = tx.Rho
    for _ in 1 .. 13 do
        tx.OnNack(0UL, 1, 1, 1UL)
        tx.OnNack(0UL, 1, 1, 1UL)
        tx.OnPeerErasure 0us
        Assert.True(tx.Rho < prior, sprintf "rho did not decrease: %f -> %f" prior tx.Rho)
        prior <- tx.Rho
    // Thirteen rounds of one bounded ceiling step each: rho must be well clear of the 0.53
    // start and still above the drift floor. The exact landing depends only on the declared
    // 2 % step, so the assertion pins the band rather than a rate snapshot.
    Assert.InRange(tx.Rho, 0.26, 0.29)
    tx.OnPeerErasure 32768us
    Assert.True(tx.Rho >= 0.30, sprintf "loss floor not applied: %f" tx.Rho)

// ---- RepairClockMode: the window repair clock's basis ----
// The tail timer and the window repair cooldown both used to scale with SRTT. On a
// lossy uplink SRTT inflates, so the repair that would drain a hole waited longer the
// worse the path got. `RepairClockMode.MinRtt` replaces that basis with a multiple of
// the path's observed minimum RTT. These tests pin the difference and the fallbacks;
// they never assert sub-200 ms behaviour, because the RTT-free floor is deliberate.

/// Establish MinRtt = 100 ms, then lift SRTT with `samples` clean 300 ms samples
/// (3 x MinRtt, the per-sample cap). Returns the next un-acked step id.
let private seedInflatedSrtt (tx: TxHalf) (clock: Clock) (samples: int) =
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let render () =
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    add tx 1uy
    tx.Flush()
    render ()
    clock.Time <- clock.Time + 100_000_000L
    tx.OnPeerAck(1UL, 16us)
    Assert.Equal(100_000_000L, tx.MinRttNs)
    let mutable step = 1UL
    for i in 1 .. samples do
        add tx (byte (i + 2))
        tx.Flush()
        render ()
        clock.Time <- clock.Time + 300_000_000L
        step <- step + 1UL
        tx.OnPeerAck(step, 16us)
    Assert.Equal(100_000_000L, tx.MinRttNs)
    step

/// Drive one repair and return (cooldown, SRTT, MinRtt) for the clock mode under test.
let private driveRepairCooldown (mode: RepairClockMode) =
    let tx, _, clock = makeMode 64 mode
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let steps = seedInflatedSrtt tx clock 16
    add tx 200uy
    tx.Flush()
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    tx.OnNack(steps, 1, 1, 1UL)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    Assert.True(tx.LastRenderedWasRepair, "the NACK must produce a repair")
    Assert.True(tx.NextRepairNs < Int64.MaxValue, "a repair must leave a cooldown deadline")
    tx.NextRepairNs - clock.Time, tx.SrttNs, tx.MinRttNs

[<Fact>]
let ``minrtt repair clock drops the SRTT term from the window repair cooldown`` () =
    let cooldownSrtt, srtt, minRtt = driveRepairCooldown RepairClockMode.Srtt
    let cooldownMinRtt, _, _ = driveRepairCooldown RepairClockMode.MinRtt
    Assert.True(srtt > 1.25 * float minRtt,
                sprintf "setup must inflate SRTT above 1.25 x MinRtt (srtt=%f minRtt=%d)" srtt minRtt)
    // Both modes add the same RTTVAR term and share the 50 ms floor and 8 s ceiling,
    // so the difference is exactly the basis difference: SRTT - 1.25 x MinRtt.
    let expected = int64 (srtt - 1.25 * float minRtt)
    Assert.InRange(cooldownSrtt - cooldownMinRtt, expected - 1_000_000L, expected + 1_000_000L)
    Assert.True(cooldownMinRtt < cooldownSrtt,
                sprintf "minrtt cooldown %d must beat srtt cooldown %d" cooldownMinRtt cooldownSrtt)

[<Fact>]
let ``minrtt repair clock never undercuts the RTT-free floor before the first sample`` () =
    let tx, _, clock = makeMode 16 RepairClockMode.MinRtt
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    for i in 0 .. 15 do add tx (byte (40 + i))
    tx.Flush()
    tx.OnNack(0UL, 1, 1, 1UL)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    Assert.True(tx.LastRenderedWasRepair)
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    Assert.Equal(Int64.MaxValue, tx.MinRttNs)
    // No clean sample exists, so the 200 ms default-RTT floor must still hold.
    clock.Time <- 1_199_999_999L
    tx.Prepare()
    Assert.False(tx.RepairWaiting, "the RTT-free floor forbids a sub-200 ms retry")
    clock.Time <- 1_200_000_000L
    tx.Prepare()
    Assert.True(tx.RepairWaiting, "the tail timer must fire at the floor")

[<Fact>]
let ``the default repair clock is srtt`` () =
    let byDefault () =
        let tx, _, clock = makeWithCapacity 64
        let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
        let steps = seedInflatedSrtt tx clock 16
        add tx 200uy
        tx.Flush()
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        tx.OnNack(steps, 1, 1, 1UL)
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        Assert.True(tx.LastRenderedWasRepair)
        tx.NextRepairNs - clock.Time
    Assert.Equal(byDefault (), let c, _, _ = driveRepairCooldown RepairClockMode.Srtt in c)

/// W1: in window mode a bitmap that proves the frontier is a real hole must arm a
/// window repair through `windowRepairs` — the same evidence the legacy path uses —
/// after the reorder wait and no sooner. The window is isolated from the tail timer by
/// choosing a proof time past the arrival budget but below the 200 ms tail floor, so a
/// repair that appears can only be the bitmap fast path.
///
/// The arrival budget is `max minRtt srtt + max ReoWndNs (2*rttvar)`: a copy must be
/// given at least the slowest healthy sibling's round trip, not the fastest path's
/// minimum. With a 50 ms first sample that is 50 ms + max(12.5, 50) ms = 100 ms, so the
/// two probes below sit at exactly +99 ms (one millisecond short) and +101 ms (one
/// millisecond past): the deadline itself, not a slack buffer around it.
[<Fact>]
let ``a proven frontier hole arms a window repair after the reorder wait`` () =
    let tx, opener, clock = makeWithCapacity 32
    tx.InitialGrant 8192UL
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let drain () =
        let cells = ResizeArray<struct (int * int)>()
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 8192us, 0us))
            let meta, _ = openFrame opener frame
            cells.Add(struct (int meta.StepId, int meta.Slot))
        cells.ToArray()
    // Establish a 50 ms RTT sample: step 0 sealed now, acknowledged at +50 ms.
    add tx 0uy
    tx.Flush ()
    drain () |> ignore
    clock.Time <- clock.Time + 50_000_000L
    tx.OnPeerAck(1UL, 8192us)
    Assert.NotEqual(Int64.MaxValue, tx.MinRttNs)
    // Steps 1..6 sealed and drained but unacknowledged: the frontier is step 1.
    for s in 1..6 do
        add tx (byte s)
        tx.Flush ()
    drain () |> ignore
    Assert.Equal(1UL, tx.PeerAck)
    Assert.False(tx.RepairWaiting, "no repair is pending before the proof arrives")
    // Four decoded steps above the frontier: bits j = 1..4 name steps 2..5
    // (t = ackLo + 1 + j), so count = 4 and highest = 5 >= ackLo + 4.
    tx.OnPeerDecodedBitmap(1UL, 0b11110UL, 0UL, 0UL, 0UL)
    Assert.False(tx.RepairWaiting, "a proof before the reorder wait must not arm")
    // One millisecond short of the exact 100 ms arrival budget: still inside the wait.
    clock.Time <- clock.Time + 99_000_000L
    tx.OnPeerDecodedBitmap(1UL, 0b11110UL, 0UL, 0UL, 0UL)
    Assert.False(tx.RepairWaiting, "a proof one millisecond before the budget must not arm")
    // Two milliseconds more: one millisecond past the boundary, still below the 200 ms
    // tail floor. Only the bitmap fast path can produce the repair that now appears.
    clock.Time <- clock.Time + 2_000_000L
    tx.OnPeerDecodedBitmap(1UL, 0b11110UL, 0UL, 0UL, 0UL)
    Assert.True(tx.RepairWaiting, "the proven frontier hole must arm a window repair")
    drain () |> ignore
    Assert.True(tx.LastRenderedWasRepair, "the frontier repair must render as a repair")
    Assert.True(tx.WindowRepairFrames > 0L, "the repair must come through the window ledger")
    // Within the cooldown the same hole must not be armed again on the next report.
    clock.Time <- clock.Time + 10_000_000L
    tx.OnPeerDecodedBitmap(1UL, 0b11110UL, 0UL, 0UL, 0UL)
    let again =
        drain () |> Array.filter (fun struct (st, _) -> st = 1) |> Array.length
    Assert.Equal(0, again)

/// W1 guard: the legacy fast path needs three decoded steps at least four above the
/// frontier. Two decoded steps (highest = ackLo + 2) are not proof, so nothing arms.
[<Fact>]
let ``a bitmap proof short of three decoded steps does not arm`` () =
    let tx, _, clock = makeWithCapacity 32
    tx.InitialGrant 8192UL
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let drain () =
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 8192us, 0us))
    add tx 0uy
    tx.Flush ()
    drain ()
    clock.Time <- clock.Time + 50_000_000L
    tx.OnPeerAck(1UL, 8192us)
    for s in 1..6 do
        add tx (byte s)
        tx.Flush ()
    drain ()
    clock.Time <- clock.Time + 100_000_000L
    // Bits j = 1,2 name steps 2,3: count = 2 < 3 and highest = 3 < ackLo + 4.
    tx.OnPeerDecodedBitmap(1UL, 0b110UL, 0UL, 0UL, 0UL)
    Assert.False(tx.RepairWaiting, "two decoded steps are not proof of a frontier hole")

// ---- Control law: floor, efficiency, and history gates ----------------------
// Every case below drives the controller through `OnPeerErasure` (one adaptation
// round per call) and reads the outcome from `RhoControl`, never from a private
// field. `eff` stays a read-only diagnostic: custody cells newly acknowledged per
// sealed cell. The law must never trade reliability for a lower rho, so the
// invariant under test is that rho stays on or above its floor and inside the
// probability band for every shape.

/// Seal one full step of sixteen sources, then drain it, exactly as the factory's
/// adaptive fixture does. `sealedCells` advances at Seal and the pump samples custody
/// per sealed cell, so draining does not disturb what these cases measure, while
/// leaving the step ring full would make the next round's `TryBeginSource` fail.
let private sealFullStep (tx: TxHalf) =
    for i in 0 .. 15 do add tx (byte i)
    tx.Flush()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    while tx.HasCandidate do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))

/// Fill the adaptation ring with custody that keeps pace with parity: one step
/// sealed and acknowledged per round, so eff settles near one and histFill reaches
/// eight. Returns nothing; the caller reads `RhoControl`.
let private runCorrelatedRounds (tx: TxHalf) (rounds: int) =
    for r in 1 .. rounds do
        sealFullStep tx
        tx.OnPeerAck(uint64 (r + 1), 4096us)
        tx.OnPeerErasure 3277us

[<Fact>]
let ``parity that stops buying custody keeps rho inside the floor band`` () =
    let tx = makeAdaptiveForDecay 0.30 0.02
    tx.InitialGrant 4096UL
    runCorrelatedRounds tx 8
    Assert.Equal(8L, tx.RhoControl.Rounds)
    Assert.True(tx.RhoControl.Eff > 0.5, sprintf "correlated custody must look efficient: eff %f" tx.RhoControl.Eff)
    // Custody stalls while parity keeps growing: hold the ack back, name four holes
    // every round, and keep sealing. The law must never trade reliability for a lower
    // rho, so every round stays on or above the floor and inside the probability band.
    for _ in 1 .. 12 do
        tx.OnNack(tx.PeerAck, 1, 1, 15UL)
        sealFullStep tx
        tx.OnPeerErasure 3277us
        Assert.True(tx.Rho >= tx.RhoControl.Floor - 1e-9,
                    sprintf "stalled custody must stop at the floor: rho %f floor %f" tx.Rho tx.RhoControl.Floor)
        Assert.True(tx.Rho >= 0.0 && tx.Rho <= 1.0, "rho must stay a probability")
    Assert.True(tx.RhoControl.Eff < 1.0, "custody that stops arriving must show as efficiency below one")

[<Fact>]
let ``custody that keeps pace with parity holds rho above the floor`` () =
    let tx = makeAdaptiveForDecay 0.30 0.02
    tx.InitialGrant 4096UL
    runCorrelatedRounds tx 8
    // Same hole pressure as the stalled case, but every step is acknowledged at once,
    // so custody per sealed cell stays flat instead of falling.
    for r in 9 .. 24 do
        tx.OnNack(tx.PeerAck, 1, 1, 15UL)
        sealFullStep tx
        tx.OnPeerAck(uint64 (r + 1), 4096us)
        tx.OnPeerErasure 3277us
    Assert.True(tx.RhoControl.Eff > 0.5, sprintf "eff must stay high: %f" tx.RhoControl.Eff)
    Assert.True(tx.Rho >= tx.RhoControl.Floor - 1e-9,
                sprintf "rho %f fell under the floor %f" tx.Rho tx.RhoControl.Floor)

[<Fact>]
let ``a lossy stall never pulls rho below its floor`` () =
    let tx = makeAdaptiveForDecay 0.30 0.02
    tx.InitialGrant 4096UL
    runCorrelatedRounds tx 8
    // Twelve rounds: the window is sixteen steps and phase B stops acknowledging, so the
    // unacknowledged frontier must stay under that limit.
    for r in 1 .. 12 do
        tx.OnNack(tx.PeerAck, 1, 1, 15UL)
        sealFullStep tx
        tx.OnPeerErasure 3277us
        Assert.True(tx.Rho >= tx.RhoControl.Floor - 1e-9,
                    sprintf "round %d: rho %f fell under floor %f" r tx.Rho tx.RhoControl.Floor)
        Assert.True(tx.Rho >= 0.0 && tx.Rho <= 1.0, "rho must stay a probability")
    Assert.True(tx.Rho >= tx.RhoControl.Floor - 1e-9, "the stall must end on or above the floor")

[<Fact>]
let ``a short history cannot roll rho back`` () =
    let tx = makeAdaptiveForDecay 0.30 0.02
    tx.InitialGrant 4096UL
    // Seven rounds only, then three more without acknowledgement. A rollback needs a
    // full eight-round ring, so a short history must leave the rollback branch empty
    // and rho on or above its floor.
    runCorrelatedRounds tx 7
    Assert.Equal(7L, tx.RhoControl.Rounds)
    for _ in 1 .. 3 do
        tx.OnNack(tx.PeerAck, 1, 1, 15UL)
        sealFullStep tx
        tx.OnPeerErasure 3277us
    Assert.True(tx.Rho >= tx.RhoControl.Floor - 1e-9,
                "a history shorter than eight rounds must keep rho on its floor")

[<Fact>]
let ``a lossless steady link parks at its floor`` () =
    let tx = makeAdaptiveForDecay 0.05 0.02
    tx.InitialGrant 4096UL
    for r in 1 .. 30 do
        sealFullStep tx
        tx.OnPeerAck(uint64 (r + 1), 4096us)
        tx.OnPeerErasure 0us
    Assert.True(tx.RhoControl.Eff > 0.5, sprintf "custody must look efficient: eff %f" tx.RhoControl.Eff)
    // The law sizes rho from the smoothed erasure report, which is seeded at zero: a lossless
    // link is never charged an erasure it did not report. Keep stepping to show the law is
    // idempotent on the floor: adaptation rounds need no sealing, so the window is never
    // driven past its limit.
    for _ in 1 .. 600 do
        tx.OnPeerErasure 0us
    Assert.InRange(tx.Rho, 0.02 - 1e-9, 0.02 + 1e-9)
    Assert.Equal(0.02, tx.RhoControl.Floor)

let private addInteractive (tx: TxHalf) (value: byte) (flowSlot: byte) =
    let mutable slot = Span<byte>.Empty
    Assert.True(tx.TryBeginSource(&slot, true))
    slot.[Layout.EnvelopeLength] <- value
    tx.CommitSource({ RealLength = 1; FlowSlot = flowSlot; Flags = StreamFlags.None
                      FlowGeneration = 1u; StreamOffset = 0UL }, true) |> ignore

let private drain (tx: TxHalf) =
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    while tx.HasCandidate do
        if not (tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us)) then
            Assert.True(false, "a waiting candidate must render or clear")

[<Fact>]
let ``FlushUrgent seals an interactive step but leaves an open bulk step alone`` () =
    let tx, _, _ = makeWithClock ()
    // The carrier calls FlushUrgent every round, right after interactive intake: sealing an
    // open bulk step there would fragment every bulk step into the small-step parity regime.
    add tx 1uy
    Assert.True(tx.FillStepOpen)
    // An open step is invisible to `HasCandidate`; `OpenStepCells` is what a wait query must
    // consult so the burst's tail is not left to age behind a long timer.
    Assert.True(tx.OpenStepCells = 1, sprintf "one source must be open: %d" tx.OpenStepCells)
    tx.FlushUrgent()
    Assert.True(tx.FillStepOpen, "FlushUrgent must not seal an open bulk step")
    Assert.False(tx.InteractiveWaiting)
    // A partly filled INTERACTIVE step is sealed at once and its cells wait in urgent.
    addInteractive tx 2uy 2uy
    tx.FlushUrgent()
    Assert.False(tx.FillStepOpen, "an interactive step must seal on FlushUrgent")
    Assert.True(tx.OpenStepCells = 0, sprintf "the interactive seal must close the step: %d" tx.OpenStepCells)
    Assert.True(tx.InteractiveWaiting, "the sealed interactive cells must read as interactive")

[<Fact>]
let ``an interactive spill keeps its own queue ahead of bulk`` () =
    let tx, _, _ = makeWithClock ()
    // A bulk step is open and an interactive source could not take the urgent reserve:
    // NoteUrgentFull marks the spill, and the next seal must land in the overflow queue, not
    // the bulk queue, so render and InteractiveWaiting can see it without a per-step lookup.
    add tx 1uy
    tx.NoteUrgentFull()
    tx.Flush()
    Assert.True(tx.InteractiveWaiting, "a spilled interactive step must still read as interactive")
    Assert.True(tx.HasCandidate, "an overflow interactive cell must be a candidate")
    // The overflow queue is its own capacity domain: it borrows the bulk queue's ordinary
    // budget, so it must not be reported as urgent-queue occupancy. What makes the cell
    // interactive is that it waits and renders ahead of bulk, not which counter holds it.
    Assert.True(tx.UrgentQueued = 0, sprintf "the overflow queue is its own domain: %d" tx.UrgentQueued)
    Assert.True(tx.InteractiveWaiting, "the overflow step must read as interactive waiting")

[<Fact>]
let ``an interactive cell precedes a waiting repair for three renders then yields`` () =
    let tx, _, clock = makeWithClock ()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    // One bulk step, rendered and acked-into-tail so the tail timer can raise a repair.
    add tx 1uy
    tx.Flush()
    drain tx
    clock.Time <- 1_200_000_000L
    tx.Prepare()
    Assert.True(tx.RepairWaiting, "the tail timer must arm a repair for this test to mean anything")
    // One interactive step now waits beside that repair.
    addInteractive tx 5uy 5uy
    tx.FlushUrgent()
    Assert.True(tx.InteractiveWaiting)
    // Bounded preemption: interactive cells go first, but not without limit. A ping cannot be
    // held behind an unbroken repair stream, and a burst cannot starve the custody frontier.
    for _ in 1 .. 3 do
        Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
        Assert.False(tx.LastRenderedWasRepair, "interactive cells must go first while a repair waits")
        Assert.True(tx.LastRenderedWasInteractive, "these renders are interactive cells")
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us))
    Assert.True(tx.LastRenderedWasRepair, "the repair must get its turn after three interactive cells")
    // The two facts are disjoint: a frame is charged to exactly one reserve, so a caller that
    // reads both can never double-count it.
    Assert.False(tx.LastRenderedWasInteractive, "a solicited repair is not an interactive cell")

[<Fact>]
let ``HasMinRttNs turns true exactly when a baseline sample exists`` () =
    let tx, _, _ = makeWithClock ()
    Assert.False(tx.HasMinRttNs)
    Assert.Equal(Int64.MaxValue, tx.MinRttNs)
    tx.SetCarrierMinRtt(80_000_000L)
    Assert.True(tx.HasMinRttNs)
    Assert.Equal(80_000_000L, tx.MinRttNs)

[<Fact>]
let ``seal width counters report step width and fragmentation rate`` () =
    let tx, _, _ = makeWithClock ()
    add tx 1uy
    tx.Flush()
    Assert.Equal(1L, tx.SealedSteps)
    Assert.Equal(1L, tx.SmallSteps)
    Assert.Equal(1L, tx.SealedSources)
    // A full step is not a small step, so the fragmentation rate falls as steps fill: this is
    // the counter pair that separates "input keeps sealing half steps" from a send-side gate.
    for i in 0 .. 15 do add tx (byte i)
    Assert.Equal(2L, tx.SealedSteps)
    Assert.Equal(1L, tx.SmallSteps)
    Assert.Equal(17L, tx.SealedSources)

// ---- Wave 6D: proven-hole root fixes -----------------------------------------
//
// Three defects compounded into a whole-step blind retransmission on a
// heterogeneous network: the bitmap fast path armed with no per-slot evidence
// (all 16 slots requested for one hole), the wait undercut ordinary inter-path
// reordering (minRTT + minRTT/4 against a 34 ms RTT spread), and the same
// WIN_ACK's exact NACK — which names the holes precisely — was not allowed to
// stop the arm. The fixes below are the contracts that keep all three shut.

// W2: a full-width (k = 16) step with no precise lane evidence and a genuine
// hole must NOT be replayed as 16 DATA cells. One fresh window parity closes a
// single unknown missing slot, and the arming cooldown stops 10 ms WIN_ACKs
// from re-arming the same hole.
[<Fact>]
let ``an unknown-mask full-step hole arms one incremental parity not sixteen data cells`` () =
    let tx, opener, clock = makeWithCapacity 32
    tx.InitialGrant 8192UL
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let drain () =
        let cells = ResizeArray<struct (int * int)>()
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 8192us, 0us))
            let meta, _ = openFrame opener frame
            cells.Add(struct (int meta.StepId, int meta.Slot))
        cells.ToArray()
    // Establish a 50 ms RTT sample on step 0, then an un-acked full step 1 (k = 16).
    add tx 0uy
    tx.Flush ()
    drain () |> ignore
    clock.Time <- clock.Time + 50_000_000L
    tx.OnPeerAck(1UL, 8192us)
    for i in 0 .. 15 do add tx (byte (i + 2))
    tx.Flush ()
    drain () |> ignore
    // Steps 2..7 so the later bitmap can name decoded steps above the frontier.
    for s in 2 .. 7 do
        add tx (byte s)
        tx.Flush ()
    drain () |> ignore
    // A few decoded steps above the frontier: bits j = 2..5 name steps 3..6.
    // First the arrival budget must elapse (baseRtt + reoSlack = 100 ms here).
    clock.Time <- clock.Time + 50_000_000L
    tx.OnPeerDecodedBitmap(1UL, 0b111100UL, 0UL, 0UL, 0UL)
    Assert.False(tx.RepairWaiting, "reordering inside the arrival budget must not arm anything")
    // 60 ms later: past the 100 ms budget, still well below the 200 ms tail floor so the
    // tail-repair path in `Prepare` cannot claim the single active ledger slot first.
    clock.Time <- clock.Time + 60_000_000L
    tx.OnPeerDecodedBitmap(1UL, 0b111100UL, 0UL, 0UL, 0UL)
    Assert.True(tx.RepairWaiting, "past the budget the hole must arm")
    let wp0 = tx.WindowParityFrames
    let cells =
        let acc = ResizeArray<struct (int * int * byte)>()
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 8192us, 0us))
            let meta, _ = openFrame opener frame
            acc.Add(struct (int meta.StepId, int meta.Slot, byte meta.Type))
        acc.ToArray()
    let parities = cells |> Array.filter (fun struct (_, _, ty) -> ty = byte CellType.Parity)
    let dataCells = cells |> Array.filter (fun struct (_, _, ty) -> ty = byte CellType.Data)
    // The whole fix: one parity frame, not sixteen DATA cells. A parity frame carries the
    // window origin in `StepId` (WindowBridge.parityMeta), so discriminate on the cell type,
    // which is exact, instead of on the step number.
    Assert.Equal(1, parities.Length)
    Assert.Equal(0, dataCells.Length)
    Assert.Equal(1, cells.Length)
    Assert.True(tx.LastRenderedWasRepair, "the incremental parity is a solicited repair")
    Assert.Equal<int64>(0L, tx.WindowRepairFrames)
    Assert.True(tx.WindowParityFrames = wp0 + 1L, "exactly one window parity must be sent")
    Assert.False(tx.RepairWaiting, "one render must not leave a repair pending")

// W3: the arrival budget is driven by the slowest healthy sibling, not the
// fastest path's minimum. Between minRTT + ReoWndNs and max(minRtt, srtt) +
// max(ReoWndNs, 2·rttvar) a healthy copy on a slower path is still arriving and
// nothing may arm.
[<Fact>]
let ``a heterogeneous-path copy is not declared lost inside its arrival budget`` () =
    let tx, _, clock = makeWithCapacity 32
    tx.InitialGrant 8192UL
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let drain () =
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 8192us, 0us))
    add tx 0uy
    tx.Flush ()
    drain ()
    clock.Time <- clock.Time + 50_000_000L
    tx.OnPeerAck(1UL, 8192us)
    // Two more samples raise srtt to 100 ms while minRtt stays at 50 ms; rttvar
    // follows at |100 - 50| / 2 = 25 ms.
    add tx 9uy
    tx.Flush ()
    drain ()
    clock.Time <- clock.Time + 100_000_000L
    tx.OnPeerAck(2UL, 8192us)
    // Frontier is step 2 (peerAck = 2 after the second ack).
    for i in 0 .. 3 do add tx (byte (20 + i))
    tx.Flush ()
    drain ()
    // Steps 3..8 so the bitmap can name decoded steps above the frontier.
    for s in 3 .. 8 do
        add tx (byte s)
        tx.Flush ()
    drain ()
    // decoded steps 3..6, arm threshold: count >= 3 and highest >= ackLo + 4.
    let baseRtt = max (tx.MinRttNs) (int64 tx.SrttNs)
    let slack = max tx.ReoWndNs (int64 (2.0 * tx.RttVarNs))
    let budget = baseRtt + slack
    Assert.True(tx.MinRttNs < int64 tx.SrttNs, "setup must separate minRtt from srtt")
    clock.Time <- clock.Time + (budget / 2L)
    tx.OnPeerDecodedBitmap(2UL, 0b11110UL, 0UL, 0UL, 0UL)
    Assert.False(tx.RepairWaiting, "a proof inside the slowest-sibling budget must not arm")
    clock.Time <- clock.Time + budget
    tx.OnPeerDecodedBitmap(2UL, 0b11110UL, 0UL, 0UL, 0UL)
    Assert.True(tx.RepairWaiting, "past the slowest-sibling budget the hole arms")

// W4: a WIN_ACK that carries both a decoded bitmap AND an exact NACK lanes mask
// must not arm the whole step. The bitmap evidence is recorded (peerDecoded), but
// the NACK names the one missing slot and `OnNack` alone asks for it.
[<Fact>]
let ``a bitmap plus exact NACK in one WIN_ACK repairs only the named slot`` () =
    let tx, _, clock = makeWithCapacity 32
    tx.InitialGrant 8192UL
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let drain () =
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 8192us, 0us))
    add tx 0uy
    tx.Flush ()
    drain ()
    clock.Time <- clock.Time + 50_000_000L
    tx.OnPeerAck(1UL, 8192us)
    // A narrow step (k = 4): With a precise lane the known-mask is nonempty and
    // only the named missing slot is asked for.
    for i in 0 .. 3 do add tx (byte (i + 5))
    tx.Flush ()
    drain ()
    // Steps 2..7 so the bitmap below has real steps to name.
    for s in 2 .. 7 do
        add tx (byte s)
        tx.Flush ()
    drain ()
    clock.Time <- clock.Time + 150_000_000L
    // Bitmap proves the hole (bits j = 2..5 name steps 3..6). suppressArm must
    // hold the whole-step arm, so the NACK that follows is the only thing armed.
    tx.OnPeerDecodedBitmap(1UL, 0b111100UL, 0UL, 0UL, 0UL, true)
    Assert.False(tx.RepairWaiting, "an exact NACK in the same report makes the bitmap arm refuse")
    // Now the NACK itself: one precise missing slot.
    let wp0 = tx.WindowParityFrames
    let wr0 = tx.WindowRepairFrames
    tx.OnNack(1UL, 1, 1, 1UL)
    Assert.True(tx.RepairWaiting, "the exact lane must become one precise repair")
    drain ()
    Assert.Equal<int64>(1L, tx.WindowRepairFrames - wr0)
    Assert.Equal<int64>(0L, tx.WindowParityFrames - wp0)

// W5: the same report WITHOUT suppressArm (the bare 5-arg overload) must still
// show the old behaviour — it arms. This keeps the suppression explicit instead
// of changing the meaning of the existing call.
[<Fact>]
let ``a bare bitmap still arms while a suppressed one does not`` () =
    let tx, _, clock = makeWithCapacity 32
    tx.InitialGrant 8192UL
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let drain () =
        while tx.HasCandidate do
            Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 8192us, 0us))
    add tx 0uy
    tx.Flush ()
    drain ()
    clock.Time <- clock.Time + 50_000_000L
    tx.OnPeerAck(1UL, 8192us)
    for s in 1 .. 6 do
        add tx (byte s)
        tx.Flush ()
    drain ()
    clock.Time <- clock.Time + 150_000_000L
    tx.OnPeerDecodedBitmap(1UL, 0b11110UL, 0UL, 0UL, 0UL, true)
    Assert.False(tx.RepairWaiting, "suppressArm must hold the whole-step arm")
    tx.OnPeerDecodedBitmap(1UL, 0b11110UL, 0UL, 0UL, 0UL)
    Assert.True(tx.RepairWaiting, "the bare 5-arg form keeps the arm")

// W6: slow drift in the reported erasure must rebuild the small-step parity
// table. The old guard compared against the previous sample (change < 0.01
// forever) so `smallParities` stayed at its 0.05 construction values for the
// session's life.
[<Fact>]
let ``erasure drifting slowly down rebuilds the small-step parity table`` () =
    let tx, _, _ = makeWithClock ()
    // Down: 0.05 -> ~0 in small increments, each << 0.01. Under the old guard the
    // rebuild never fired and a k=1 step still carried `parities 1 0.05 = 2` parities.
    for _ in 1 .. 600 do
        tx.OnPeerErasure 0us
    Assert.Equal(0, SmallStep.parities 1 0.0001)
    add tx 1uy
    tx.Flush()
    let pi = tx.ParityInitial
    drain tx
    // On a zero-loss link (erasure <= 0.001), smallParities.[1] = 0 and rho = 0.02, so a
    // single k=1 interactive step must not emit a forced 1:1 parity frame.
    Assert.Equal(0L, tx.ParityInitial - pi)
    // Up: rising erasure must rebuild too, adding parities for the same step width.
    for _ in 1 .. 120 do
        tx.OnPeerErasure 16384us
    add tx 7uy
    tx.Flush()
    let pi2 = tx.ParityInitial
    drain tx
    Assert.True(tx.ParityInitial - pi2 >= 3L)

