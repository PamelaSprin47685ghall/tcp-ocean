module Tbt.Tests.Wave3AdversarialTests

open System
open Xunit
open Tbt.Codec
open Tbt.Session

let private patternSym (size: int) (seed: int) =
    Array.init size (fun i -> byte ((i * 31 + seed * 17 + 5) % 256))

// --- 3) WindowCodec Decoder poison -> Release -> reuse partial slots ---

[<Fact>]
let ``Decoder poisoned then released and reused with partial slots leaks no stale data`` () =
    let sym = 64
    let k = 64
    let dec = WindowCodec.Decoder(k, sym, 1L <<< 20)

    // Poison every row with non-zero bytes.
    for i in 0 .. k - 1 do
        let poison = Array.create sym (byte (0xA0 + (i % 31)))
        let outcome = dec.TryAdd(1UL <<< i, ReadOnlySpan poison)
        Assert.Equal(WindowCodec.Innovative, outcome)
    Assert.Equal(k, dec.Rank)

    dec.Release()
    Assert.Equal(0, dec.Rank)
    Assert.Equal(0UL, dec.SolvedMask)

    let dst = Array.create sym 0xFFuy
    for i in 0 .. k - 1 do
        Assert.True(dec.Source(i).IsEmpty, sprintf "Source(%d) should be empty after Release" i)
        Assert.False(dec.TryCopyKnown(i, Span dst), sprintf "TryCopyKnown(%d) should be false after Release" i)
        Assert.True(dec.TryGet(i).IsNone, sprintf "TryGet(%d) should be None after Release" i)

    // Reuse writing only a sparse subset of slots.
    let written = [| 0; 3; 7; 15; 32; 63 |]
    for idx in written do
        let payload = patternSym sym (idx + 100)
        Assert.Equal(WindowCodec.Innovative, dec.TryAdd(1UL <<< idx, ReadOnlySpan payload))

    // Add a parity equation over written slot 3 + unwritten slot 4; must solve slot 4 cleanly
    // without touching any stale poisoned bytes from before Release.
    let s3 = patternSym sym 103
    let s4 = patternSym sym 104
    let parity = Array.init sym (fun b -> s3.[b] ^^^ s4.[b])
    Assert.Equal(WindowCodec.Innovative, dec.TryAdd((1UL <<< 3) ||| (1UL <<< 4), ReadOnlySpan parity))

    let out4 = Array.zeroCreate<byte> sym
    Assert.True(dec.TryCopyKnown(4, Span out4))
    Assert.Equal<byte[]>(s4, out4)

    let writtenSet = Set.ofArray (Array.append written [| 4 |])
    for i in 0 .. k - 1 do
        if writtenSet.Contains i then
            Assert.False(dec.Source(i).IsEmpty, sprintf "expected written slot %d" i)
        else
            Assert.True(dec.Source(i).IsEmpty, sprintf "stale Source(%d) leaked after partial reuse" i)
            Assert.False(dec.TryCopyKnown(i, Span dst), sprintf "stale TryCopyKnown(%d) leaked" i)
            Assert.True(dec.TryGet(i).IsNone, sprintf "stale TryGet(%d) leaked" i)

// --- 4) WindowTxStore poison -> ResetForPool -> reuse partial write / CancelWrite / SealStep ---

[<Fact>]
let ``WindowTxStore poisoned window reset via ReleaseThrough and CancelWrite leaves zero residue`` () =
    let sym = 32
    let zeros = Array.zeroCreate<byte> sym
    let tx = WindowTxStore(sym, 2, poolWindows = 2)

    // Fill all 64 slots of window 0 with non-zero poison and release into pool.
    for step in 0UL .. 3UL do
        for slot in 0 .. 15 do
            let p = Array.create sym (byte (0xC0 + int step * 16 + slot))
            Assert.True(tx.TryWrite(step, slot, ReadOnlySpan p))
        Assert.True(tx.SealStep(step, 16))
    tx.ReleaseThrough(4UL, true)
    Assert.Equal(0, tx.Count)
    Assert.Equal(1, tx.PooledCount)

    // Partial write on reused window, then CancelWrite.
    let mutable span = Span<byte>.Empty
    Assert.True(tx.TryBeginWrite(4UL, 2, &span))
    Assert.True(span.SequenceEqual(ReadOnlySpan zeros))
    span.Fill(0xDEuy)
    tx.CancelWrite()
    Assert.Equal(0, tx.Count)
    Assert.Equal(1, tx.PooledCount)

    // Re-open the same pooled window and verify unwritten/cancelled slot is zero and invisible.
    let mutable reused = Span<byte>.Empty
    Assert.True(tx.TryBeginWrite(4UL, 2, &reused))
    Assert.True(reused.SequenceEqual(ReadOnlySpan zeros))
    reused.Fill(0x33uy)
    Assert.True(tx.CommitWrite(4UL, 2))
    Assert.True(tx.TryWrite(4UL, 0, ReadOnlySpan(Array.create sym 0x11uy)))
    Assert.True(tx.TryWrite(4UL, 1, ReadOnlySpan(Array.create sym 0x22uy)))
    Assert.True(tx.SealStep(4UL, 3))
    Assert.Equal(ValueSome 3, tx.TryStepUsed(4UL))
    Assert.True((tx :> ISourceStore).Source(4UL, 0).SequenceEqual(ReadOnlySpan(Array.create sym 0x11uy)))
    Assert.True((tx :> ISourceStore).Source(4UL, 1).SequenceEqual(ReadOnlySpan(Array.create sym 0x22uy)))
    Assert.True((tx :> ISourceStore).Source(4UL, 2).SequenceEqual(ReadOnlySpan(Array.create sym 0x33uy)))
    Assert.True((tx :> ISourceStore).Source(4UL, 3).IsEmpty)

    // Parity rendered from the sealed step must only combine written slots 0..2 (no old 0xC0.. poison).
    let parity = Array.zeroCreate<byte> sym
    let rendered = tx.TryRenderParity(1UL, 0, Span parity)
    Assert.True(rendered.IsSome)
    let b0 = parity.[0]
    Assert.True(b0 = 0x00uy || b0 = 0x11uy || b0 = 0x22uy || b0 = 0x33uy)
    Assert.Equal<byte[]>(Array.create sym b0, parity)

// --- 5) WindowRepairDispatch out-of-order NACK, duplicate bits, AdvanceAck/CanReleaseThrough/PendingCount ---

[<Fact>]
let ``WindowRepairDispatch handles out-of-order NACK duplicate bits and ack boundaries consistently`` () =
    let d = WindowRepairDispatch(8)
    Assert.Equal(0, d.Count)
    Assert.Equal(0, d.PendingCount)
    Assert.False(d.HasReady)
    Assert.False(d.HasHeld)
    Assert.True(d.NextDeadlineNs.IsNone)

    // Out-of-order requests with overlapping/duplicate bits.
    Assert.True(d.TryRequest(12UL, 0b0000_0000_0000_0101us))
    Assert.True(d.TryRequest(4UL,  0b0000_0000_0000_0011us))
    Assert.True(d.TryRequest(4UL,  0b0000_0000_0000_0110us)) // bit 1 duplicated
    Assert.Equal(2, d.TrackedCount)
    Assert.Equal(5, d.PendingCount) // step 4: {0,1,2}=3, step 12: {0,2}=2

    // Begin and complete one repair into cooldown.
    let mutable step = 0UL
    let mutable slot = -1
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(4UL, step)
    Assert.Equal(0, slot)
    Assert.True(d.HasHeld)
    // Refused complete retains the exact held candidate.
    Assert.True(d.Complete(false, 100L, 50L))
    Assert.True(d.HasHeld)
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(4UL, step)
    Assert.Equal(0, slot)
    // Accepted complete moves slot to cooling heap with deadline 150L.
    Assert.True(d.Complete(true, 100L, 50L))
    Assert.False(d.HasHeld)
    Assert.Equal(ValueSome 150L, d.NextDeadlineNs)
    // Duplicate request while cooling stays coalesced and keeps PendingCount unchanged.
    Assert.True(d.TryRequest(4UL, 1us <<< 0))
    Assert.Equal(5, d.PendingCount)

    // RemoveKnown clears both cooling and ready bits consistently.
    d.RemoveKnown(4UL, 0b0000_0000_0000_0011us) // clears cooling slot 0 + ready slot 1
    Assert.True(d.NextDeadlineNs.IsNone)
    Assert.Equal(3, d.PendingCount) // step 4: {2}, step 12: {0,2}

    // AdvanceAck removes steps below floor and updates CanReleaseThrough.
    Assert.False(d.CanReleaseThrough(4UL)) // exclusiveStep > ack (0)
    Assert.True(d.AdvanceAck(8UL))
    Assert.Equal(8UL, d.AckFloor)
    Assert.Equal(1, d.TrackedCount)
    Assert.Equal(2, d.PendingCount)
    Assert.True(d.CanReleaseThrough(8UL))
    Assert.False(d.TryRequest(7UL, 1us)) // below ack floor
    Assert.False(d.AdvanceAck(7UL))      // cannot move ack backward

    // Clear empties all remaining tracked and pending items.
    d.Clear()
    Assert.Equal(0, d.TrackedCount)
    Assert.Equal(0, d.PendingCount)
    Assert.False(d.HasReady)
    Assert.False(d.HasHeld)
    Assert.True(d.NextDeadlineNs.IsNone)
