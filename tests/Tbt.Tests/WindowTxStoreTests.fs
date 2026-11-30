module Tbt.Tests.WindowTxStoreTests

open System
open Xunit
open Tbt.Session

let private symbol n = Array.init 32 (fun i -> byte ((i + n * 17) % 256))

[<Fact>]
let ``step length is visible only after sealing and disappears on release`` () =
    let tx = WindowTxStore(32, 1)
    Assert.True(tx.TryStepUsed(0UL).IsNone)
    Assert.True(tx.TryWrite(0UL, 0, ReadOnlySpan(symbol 1)))
    Assert.True(tx.TryStepUsed(0UL).IsNone)
    Assert.True(tx.SealStep(0UL, 1))
    Assert.Equal(ValueSome 1, tx.TryStepUsed(0UL))
    Assert.True(tx.TryStepUsed(1UL).IsNone)
    Assert.True(tx.TryWrite(1UL, 0, ReadOnlySpan(symbol 2)))
    Assert.True(tx.TryWrite(1UL, 1, ReadOnlySpan(symbol 3)))
    Assert.True(tx.SealStep(1UL, 2))
    Assert.Equal(ValueSome 2, tx.TryStepUsed(1UL))
    tx.ReleaseThrough(4UL, true)
    Assert.True(tx.TryStepUsed(0UL).IsNone)
    Assert.True(tx.TryStepUsed(1UL).IsNone)

[<Fact>]
// Red contract: releasing acknowledged windows must not allocate a scratch list.
let ``releasing acknowledged windows allocates no scratch list and keeps live ones`` () =
    // Every acknowledged window goes through ReleaseThrough, and the common case frees one
    // window while another is still in flight. A throwaway list per call is GC pressure on the
    // weak endpoint, so the release must not allocate - while still releasing exactly the
    // acknowledged window, keeping the live one usable, and obeying both fences.
    let tx = WindowTxStore(32, 2)
    for step in 0UL .. 3UL do
        Assert.True(tx.TryWrite(step, 0, ReadOnlySpan(symbol (int step))))
        Assert.True(tx.SealStep(step, 1))
    Assert.True(tx.TryWrite(4UL, 0, ReadOnlySpan(symbol 5)))
    Assert.True(tx.SealStep(4UL, 1))
    // Warm the walk: the first call compiles the dictionary enumerator, a runtime cost.
    tx.ReleaseThrough(0UL, true)
    let before = GC.GetAllocatedBytesForCurrentThread()
    tx.ReleaseThrough(4UL, true)
    let freed = GC.GetAllocatedBytesForCurrentThread() - before
    // Nothing may look cheap by skipping work: window 0 gone, window 1 intact.
    Assert.Equal(0L, freed)
    Assert.True(tx.TryStepUsed(0UL).IsNone)
    Assert.Equal(ValueSome 1, tx.TryStepUsed(4UL))
    Assert.Equal(1, tx.Count)
    // Outstanding references: nothing released, and refusing must not allocate either.
    let beforeFence = GC.GetAllocatedBytesForCurrentThread()
    tx.ReleaseThrough(8UL, false)
    let refused = GC.GetAllocatedBytesForCurrentThread() - beforeFence
    Assert.Equal(0L, refused)
    Assert.Equal(ValueSome 1, tx.TryStepUsed(4UL))
    // A held reservation blocks release for the same reason.
    let mutable slot = Span<byte>.Empty
    Assert.True(tx.TryBeginWrite(8UL, 0, &slot))
    let beforeHeld = GC.GetAllocatedBytesForCurrentThread()
    tx.ReleaseThrough(12UL, true)
    let held = GC.GetAllocatedBytesForCurrentThread() - beforeHeld
    Assert.Equal(0L, held)
    Assert.Equal(ValueSome 1, tx.TryStepUsed(4UL))
    tx.CancelWrite()

[<Fact>]
// Red contract: a reserve blocks release (unchanged behaviour, re-anchored).
let ``reserved source is invisible until commit and cancellation frees capacity`` () =
    let tx = WindowTxStore(32, 1)
    let mutable slot = Span<byte>.Empty
    Assert.True(tx.TryBeginWrite(0UL, 0, &slot))
    slot.Fill(42uy)
    Assert.True((tx :> ISourceStore).Source(0UL, 0).IsEmpty)
    Assert.False(tx.TryWrite(0UL, 1, ReadOnlySpan(symbol 1)))
    Assert.False(tx.CommitWrite(0UL, 1))
    tx.ReleaseThrough(4UL, true)
    Assert.Equal(1, tx.Count)
    Assert.True(tx.CommitWrite(0UL, 0))
    Assert.True((tx :> ISourceStore).Source(0UL, 0).SequenceEqual(ReadOnlySpan(Array.create 32 42uy)))
    Assert.True(tx.SealStep(0UL, 1))
    tx.ReleaseThrough(4UL, true)
    Assert.True(tx.TryBeginWrite(4UL, 0, &slot))
    tx.CancelWrite()
    Assert.Equal(0, tx.Count)
    Assert.False(tx.CommitWrite(4UL, 0))

[<Fact>]
let ``a step cannot seal while a source in that step is reserved`` () =
    let tx = WindowTxStore(32, 1)
    Assert.True(tx.TryWrite(0UL, 0, ReadOnlySpan(symbol 1)))
    let mutable slot = Span<byte>.Empty
    Assert.True(tx.TryBeginWrite(0UL, 1, &slot))
    Assert.False(tx.SealStep(0UL, 1))
    slot.Fill(7uy)
    Assert.True(tx.CommitWrite(0UL, 1))
    Assert.True(tx.SealStep(0UL, 2))

[<Fact>]
let ``sealed partial steps render parity that recovers an entirely lost step`` () =
    let tx = WindowTxStore(32, 2)
    let a, b, c = symbol 1, symbol 2, symbol 3
    Assert.True(tx.TryWrite(0UL, 0, ReadOnlySpan a))
    Assert.True(tx.TryWrite(0UL, 1, ReadOnlySpan b))
    Assert.True(tx.SealStep(0UL, 2))
    Assert.True(tx.TryWrite(1UL, 0, ReadOnlySpan c))
    Assert.True(tx.SealStep(1UL, 1))
    let rx = WindowReceive(32, 2, 1L <<< 20)
    Assert.True(rx.AddSource(0UL, 0, 2, a))
    Assert.True(rx.AddSource(0UL, 1, 2, b))
    let parity = Array.zeroCreate<byte> 32
    let mutable recovered = false
    let mutable i = 0
    while not recovered && i < 48 do
        match tx.TryRenderParity(0UL, i, Span parity) with
        | ValueNone -> failwith "parity unavailable"
        | ValueSome meta ->
            rx.AddParity(meta, parity) |> ignore
            let output = Array.zeroCreate<byte> 32
            if rx.TryCopyKnown(1UL, 0, Span output) then
                Assert.Equal<byte[]>(c, output)
                recovered <- true
        i <- i + 1
    Assert.True(recovered)
    Assert.True(tx.TryRenderParity(0UL, i - 1, Span parity).IsNone)

[<Fact>]
let ``out of order sources and sparse repairs recover ten missing symbols`` () =
    let tx = WindowTxStore(32, 1)
    let src = Array.init 64 symbol
    for step = 0 to 3 do
        for slot = 0 to 15 do
            Assert.True(tx.TryWrite(uint64 step, slot, ReadOnlySpan src.[step * 16 + slot]))
        Assert.True(tx.SealStep(uint64 step, 16))
    let rx = WindowReceive(32, 1, 1L <<< 20)
    for i = 63 downto 0 do
        if i % 7 <> 0 then
            Assert.True(rx.AddSource(uint64 (i / 16), i % 16, 16, src.[i]))
    let parity = Array.zeroCreate<byte> 32
    for i = 0 to 47 do
        let meta = tx.TryRenderParity(0UL, i, Span parity).Value
        rx.AddParity(meta, parity) |> ignore
    let result = Array.zeroCreate<byte> 32
    for i = 0 to 63 do
        Assert.True(rx.TryCopyKnown(uint64 (i / 16), i % 16, Span result), sprintf "missing %d" i)
        Assert.Equal<byte[]>(src.[i], result)

[<Fact>]
let ``source custody is bounded and release requires explicit reference clearance`` () =
    let tx = WindowTxStore(32, 1)
    let a = symbol 5
    Assert.True(tx.TryWrite(0UL, 0, ReadOnlySpan a))
    Assert.False(tx.TryWrite(0UL, 0, ReadOnlySpan a))
    Assert.True(tx.SealStep(0UL, 1))
    Assert.False(tx.TryWrite(4UL, 0, ReadOnlySpan a))
    tx.ReleaseThrough(4UL, false)
    Assert.Equal(1, tx.Count)
    Assert.True(((tx :> ISourceStore).Source(0UL, 0)).SequenceEqual(ReadOnlySpan a))
    tx.ReleaseThrough(4UL, true)
    Assert.Equal(0, tx.Count)
    Assert.True(tx.TryWrite(4UL, 0, ReadOnlySpan a))
    Assert.False(tx.TryWrite(0UL, 0, ReadOnlySpan a))

[<Fact>]
let ``bounded parity uses only the selected sealed step prefix`` () =
    let tx = WindowTxStore(32, 1)
    let lengths = [| 3; 2; 5; 1 |]
    for step = 0 to 3 do
        for slot = 0 to lengths.[step] - 1 do
            Assert.True(tx.TryWrite(uint64 step, slot, ReadOnlySpan(symbol (step * 16 + slot))))
        Assert.True(tx.SealStep(uint64 step, lengths.[step]))
    let bytes = Array.zeroCreate<byte> 32
    for prefix = 0 to 3 do
        let meta = tx.TryRenderParityAtStep(0UL, uint64 prefix, prefix, Span bytes).Value
        Assert.Equal(uint16 (prefix * 16 + lengths.[prefix]), meta.Aux)
        let mutable history = 0u
        for step = 0 to prefix do
            history <- history ||| (uint32 (lengths.[step] - 1) <<< (step * 4))
        Assert.Equal(history, meta.KHist)
        let mask = (WindowBridge.trySnapshotParityMask meta).Value
        let oracle = Array.zeroCreate<byte> 32
        for step = 0 to prefix do
            for slot = 0 to lengths.[step] - 1 do
                if mask &&& (1UL <<< (step * 16 + slot)) <> 0UL then
                    let source = symbol (step * 16 + slot)
                    for i = 0 to 31 do oracle.[i] <- oracle.[i] ^^^ source.[i]
        Assert.Equal<byte[]>(oracle, bytes)
    for index = 4 to 47 do
        Assert.True(tx.TryRenderParityAtStep(0UL, 0UL, index, Span bytes).IsSome)
    Assert.True(tx.TryRenderParityAtStep(0UL, 0UL, 48, Span bytes).IsNone)

[<Fact>]
let ``parity indices exhaust without overwriting source custody`` () =
    let tx = WindowTxStore(32, 1)
    let a = symbol 1
    Assert.True(tx.TryWrite(0UL, 0, ReadOnlySpan a))
    Assert.True(tx.SealStep(0UL, 1))
    let dst = Array.zeroCreate<byte> 32
    for i = 0 to 47 do
        Assert.True(tx.TryRenderParity(0UL, i, Span dst).IsSome)
        Assert.Equal<byte[]>(a, dst)
    Assert.True(tx.TryRenderParity(0UL, 48, Span dst).IsNone)
    Assert.True(((tx :> ISourceStore).Source(0UL, 0)).SequenceEqual(ReadOnlySpan a))

[<Fact>]
let ``a sparse high ack keeps later custody and a refused fence retries the same ack`` () =
      let tx = WindowTxStore(32, 3)
      let early = symbol 1
      let middle = symbol 2
      let late = symbol 3
      Assert.True(tx.TryWrite(0UL, 0, ReadOnlySpan early))
      Assert.True(tx.SealStep(0UL, 1))
      Assert.True(tx.TryWrite(4UL, 0, ReadOnlySpan middle))
      Assert.True(tx.SealStep(4UL, 1))
      Assert.True(tx.TryWrite(8UL, 0, ReadOnlySpan late))
      Assert.True(tx.SealStep(8UL, 1))
      // A small boundary first: only window 0 leaves; windows 1 and 2 keep their custody.
      tx.ReleaseThrough(4UL, true)
      Assert.True(tx.TryStepUsed(0UL).IsNone)
      Assert.Equal(ValueSome 1, tx.TryStepUsed(4UL))
      Assert.Equal(ValueSome 1, tx.TryStepUsed(8UL))
      Assert.Equal(2, tx.Count)
      // A refused fence must not move the frontier...
      tx.ReleaseThrough(64UL, false)
      Assert.Equal(2, tx.Count)
      // ...nor may a held reservation...
      let mutable slot = Span<byte>.Empty
      Assert.True(tx.TryBeginWrite(9UL, 0, &slot))
      tx.ReleaseThrough(64UL, true)
      Assert.Equal(2, tx.Count)
      tx.CancelWrite()
      // ...and the same ack must still be retryable afterwards.
      let kept = Array.zeroCreate<byte> 32
      (tx :> ISourceStore).Source(8UL, 0).CopyTo(Span kept)
      Assert.Equal<byte[]>(late, kept)
      // The later window is still codable after the jump.
      let parity = Array.zeroCreate<byte> 32
      Assert.True(tx.TryRenderParity(2UL, 0, Span parity).IsSome)
      // Sparse high ack: every window below 16 goes at once.
      tx.ReleaseThrough(64UL, true)
      Assert.Equal(0, tx.Count)
      Assert.True(tx.TryStepUsed(8UL).IsNone)
      Assert.True((tx :> ISourceStore).Source(8UL, 0).IsEmpty)
      // Released replay is refused, and the frontier never moves backward.
      Assert.False(tx.TryWrite(8UL, 0, ReadOnlySpan late))
      Assert.False(tx.TryWrite(0UL, 0, ReadOnlySpan early))
      Assert.True(tx.TryWrite(64UL, 0, ReadOnlySpan late))
