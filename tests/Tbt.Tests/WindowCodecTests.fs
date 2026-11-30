module Tbt.Tests.WindowCodecTests

open System
open Xunit
open Tbt.Codec

let private sources (count: int) (size: int) (seed: int) =
    Array.init count (fun i -> Array.init size (fun j -> byte ((i * 31 + j * 17 + seed) &&& 255)))

let private xorSources (sources: byte[][]) (mask: uint64) =
    let size = sources.[0].Length
    let output = Array.zeroCreate<byte> size
    for i = 0 to sources.Length - 1 do
        if mask &&& (1UL <<< i) <> 0UL then
            for j = 0 to size - 1 do output.[j] <- output.[j] ^^^ sources.[i].[j]
    output

[<Fact>]
let ``stateless coefficients match fixed seed and encode matches naive XOR`` () =
    let sources = sources 16 64 5
    let a = WindowCodec.coefficients 16 5 12345UL
    let b = WindowCodec.coefficients 16 5 12345UL
    let c = WindowCodec.coefficients 16 5 54321UL
    Assert.Equal(a, b)
    Assert.NotEqual(a, c)
    Assert.Equal(5, System.Numerics.BitOperations.PopCount a)
    Assert.Equal<byte[]>(xorSources sources a, WindowCodec.encode sources a)

[<Fact>]
let ``sparse active masks select only active distinct slots deterministically`` () =
    let masks = [| 1UL; 1UL <<< 63; 0x8000000100010001UL; 0xAAAAAAAAAAAAAAAAUL; UInt64.MaxValue |]
    for active in masks do
        let count = int (System.Numerics.BitOperations.PopCount active)
        for degree in 1 .. count do
            for seed in [| 0UL; 1UL; UInt64.MaxValue |] do
                let selected = WindowCodec.coefficientsFromMask active degree seed
                Assert.Equal(selected, WindowCodec.coefficientsFromMask active degree seed)
                Assert.NotEqual(0UL, selected)
                Assert.Equal(0UL, selected &&& ~~~active)
                Assert.Equal(degree, int (System.Numerics.BitOperations.PopCount selected))
        Assert.Equal(active, WindowCodec.coefficientsFromMask active count 42UL)
    Assert.Throws<ArgumentException>(fun () -> WindowCodec.coefficientsFromMask 0UL 1 0UL |> ignore) |> ignore
    Assert.Throws<ArgumentException>(fun () -> WindowCodec.coefficientsFromMask 1UL 0 0UL |> ignore) |> ignore
    Assert.Throws<ArgumentException>(fun () -> WindowCodec.coefficientsFromMask 1UL 2 0UL |> ignore) |> ignore
    for count in 1 .. 64 do
        let active = if count = 64 then UInt64.MaxValue else (1UL <<< count) - 1UL
        Assert.Equal(WindowCodec.coefficients count 1 42UL, WindowCodec.coefficientsFromMask active 1 42UL)

// Guards skipping the back-substitution cascade when a commit changes no other row.
// An unrelated unit source must leave a pending high-bit parity untouched, and adding the
// high-bit source afterwards must solve the low bit too. Slot 63 is used deliberately so a
// pivot mask cannot be mistaken for a terminator.
[<Fact>]
let ``an unrelated unit source leaves a pending high-bit parity alone and bit 63 resolves it`` () =
    let src = sources 64 16 77
    let d = WindowCodec.Decoder(64, 16, 1L <<< 20)
    let dst = Array.zeroCreate<byte> 16
    // One parity over the lowest and the highest slot: pivot is 0, slot 63 is the tail.
    let wide = (1UL <<< 0) ||| (1UL <<< 63)
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(wide, ReadOnlySpan(xorSources src wide)))
    Assert.Equal(1, d.Rank)
    Assert.False(d.TryCopyKnown(0, Span dst))
    Assert.False(d.TryCopyKnown(63, Span dst))
    // Slot 5 is in no row yet, so committing it changes nothing else: both parity slots must
    // stay unsolved and the committed source must be exact and readable.
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(1UL <<< 5, ReadOnlySpan src.[5]))
    Assert.Equal(2, d.Rank)
    Assert.False(d.TryCopyKnown(0, Span dst))
    Assert.False(d.TryCopyKnown(63, Span dst))
    Assert.True(d.TryCopyKnown(5, Span dst))
    Assert.Equal<byte[]>(src.[5], dst)
    // The high bit arrives as a unit source. Reducing the parity row by it collapses that row
    // to the unit vector for slot 0, which is the propagation the cascade exists for.
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(1UL <<< 63, ReadOnlySpan src.[63]))
    Assert.Equal(3, d.Rank)
    for i in [| 0; 5; 63 |] do
        Array.fill dst 0 16 0uy
        Assert.True(d.TryCopyKnown(i, Span dst), sprintf "source %d stayed unsolved" i)
        Assert.Equal<byte[]>(src.[i], dst)
    // A repeat of the same consistent unit row must not move the rank or the solved bytes.
    Assert.Equal(WindowCodec.AddOutcome.Duplicate, d.TryAdd(1UL <<< 63, ReadOnlySpan src.[63]))
    Assert.Equal(3, d.Rank)
    Array.fill dst 0 16 0uy
    Assert.True(d.TryCopyKnown(0, Span dst))
    Assert.Equal<byte[]>(src.[0], dst)

// The same facts in the opposite arrival order. Here the wide row does not commit as a wide
// row: forward elimination reduces it by an already solved source, so it reaches `Commit` with
// a unit mask on the general path. That row is solved the moment it commits, and the cascade
// skip must not leave it unsolved or its bytes wrong.
[<Fact>]
let ``a wide parity reduced by a known high source resolves the low slot on the general path`` () =
    let src = sources 64 16 91
    let d = WindowCodec.Decoder(64, 16, 1L <<< 20)
    let dst = Array.zeroCreate<byte> 16
    let wide = (1UL <<< 0) ||| (1UL <<< 63)
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(1UL <<< 63, ReadOnlySpan src.[63]))
    Assert.Equal(1, d.Rank)
    Assert.False(d.TryCopyKnown(0, Span dst))
    // The wide row keeps only its low bit after elimination, so it commits as a unit row.
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(wide, ReadOnlySpan(xorSources src wide)))
    Assert.Equal(2, d.Rank)
    for i in [| 0; 63 |] do
        Array.fill dst 0 16 0uy
        Assert.True(d.TryCopyKnown(i, Span dst), sprintf "source %d stayed unsolved" i)
        Assert.Equal<byte[]>(src.[i], dst)
    // A second, independent wide row over the same tail must still reduce to its own low slot.
    let other = (1UL <<< 7) ||| (1UL <<< 63)
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(other, ReadOnlySpan(xorSources src other)))
    Assert.Equal(3, d.Rank)
    Array.fill dst 0 16 0uy
    Assert.True(d.TryCopyKnown(7, Span dst))
    Assert.Equal<byte[]>(src.[7], dst)

[<Fact>]
let ``sparse reduction matches a full scan across resets and contradictory rows`` () =
    let count = 64
    let size = 16
    let src = sources count size 207
    let rng = Random(18439)
    let d = WindowCodec.Decoder(count, size, 1L <<< 20)
    let masks = Array.zeroCreate<uint64> count
    let rows = Array.init count (fun _ -> Array.zeroCreate<byte> size)
    let mutable rank = 0
    let addReference mask (data: byte[]) =
        let mutable bits = mask
        let reduced = Array.copy data
        for i = 0 to count - 1 do
            if bits &&& (1UL <<< i) <> 0UL && masks.[i] <> 0UL then
                bits <- bits ^^^ masks.[i]
                for j = 0 to size - 1 do reduced.[j] <- reduced.[j] ^^^ rows.[i].[j]
        if bits = 0UL then
            if Array.exists ((<>) 0uy) reduced then WindowCodec.AddOutcome.Invalid
            else WindowCodec.AddOutcome.Duplicate
        else
            let pivot = int (System.Numerics.BitOperations.TrailingZeroCount bits)
            masks.[pivot] <- bits
            Array.Copy(reduced, rows.[pivot], size)
            for i = 0 to count - 1 do
                if i <> pivot && masks.[i] &&& (1UL <<< pivot) <> 0UL then
                    masks.[i] <- masks.[i] ^^^ bits
                    for j = 0 to size - 1 do rows.[i].[j] <- rows.[i].[j] ^^^ reduced.[j]
            rank <- rank + 1
            WindowCodec.AddOutcome.Innovative
    for round = 0 to 3 do
        if round > 0 then
            d.Release()
            Array.Clear masks
            for row in rows do Array.Clear row
            rank <- 0
        for step = 0 to 159 do
            let mutable mask = if step = 0 then (1UL <<< 63) ||| 1UL else 0UL
            for _ = 0 to rng.Next(1, 9) do
                mask <- mask ||| (1UL <<< rng.Next(count))
            let data = xorSources src mask
            if step % 11 = 0 then data.[size - 1] <- data.[size - 1] ^^^ 1uy
            let expected = addReference mask data
            let actual = d.TryAdd(mask, ReadOnlySpan data)
            Assert.Equal(expected, actual)
            Assert.Equal(rank, d.Rank)
            for i = 0 to count - 1 do
                let expectedKnown = masks.[i] = (1UL <<< i)
                Assert.Equal(expectedKnown, not (d.Source(i).IsEmpty))
                if expectedKnown then Assert.Equal<byte[]>(rows.[i], d.Source(i).ToArray())

[<Fact>]
let ``deterministic full rank burst recovery returns the original sources`` () =
    let src = sources 16 48 7
    let decoder = WindowCodec.Decoder(16, 48, 1L <<< 20)
    let dropped = [| 1; 5; 9; 12 |]
    for i = 0 to 15 do
        if not (Array.contains i dropped) then Assert.True(decoder.Add(1UL <<< i, src.[i]))
    let equations =
        [| (dropped.[0], dropped.[1]); (dropped.[1], dropped.[2]); (dropped.[2], dropped.[3]); (dropped.[3], -1) |]
    for (a, b) in equations do
        let mask = (1UL <<< a) ||| (if b >= 0 then 1UL <<< b else 0UL)
        Assert.True(decoder.Add(mask, xorSources src mask))
    Assert.Equal(16, decoder.Rank)
    for i = 0 to 15 do
        match decoder.TryGet i with
        | Some actual -> Assert.Equal<byte[]>(src.[i], actual)
        | None -> failwithf "source %d not recovered" i
    decoder.Release()
    Assert.Equal(0, decoder.Rank)
    Assert.True(decoder.TryGet 0 |> Option.isNone)

[<Fact>]
let ``fixed seed random loss and shuffled duplicate parity stay idempotent`` () =
    let src = sources 32 32 11
    let rng = Random(2026)
    let missing = Array.init 12 (fun i -> i * 2 + 1)
    let decoder = WindowCodec.Decoder(32, 32, 1L <<< 20)
    for i = 0 to 31 do
        if not (Array.contains i missing) then Assert.True(decoder.Add(1UL <<< i, src.[i]))
    let parity =
        missing
        |> Array.mapi (fun i idx ->
            let partner = (rng.Next(32) + i + 1) % 32
            let mask = (1UL <<< idx) ||| (1UL <<< partner)
            (mask, xorSources src mask))
    let shuffled = parity |> Array.sortBy (fun (mask, _) -> int (mask &&& 0xFFFFUL))
    for (mask, data) in shuffled do decoder.Add(mask, data) |> ignore
    for (mask, data) in parity do
        Assert.False(decoder.Add(mask, data))
    for i in missing do
        match decoder.TryGet i with
        | Some actual -> Assert.Equal<byte[]>(src.[i], actual)
        | None -> failwithf "source %d not recovered" i

[<Fact>]
let ``rank deficit never outputs a source and contradictory rows are rejected`` () =
    let src = sources 8 16 9
    let short = WindowCodec.Decoder(8, 16, 1L <<< 16)
    let mask = 1UL ||| 2UL
    Assert.True(short.Add(mask, xorSources src mask))
    Assert.Equal(1, short.Rank)
    Assert.True(short.TryGet 0 |> Option.isNone)
    Assert.True(short.TryGet 1 |> Option.isNone)
    Assert.False(short.Add(mask, xorSources src mask))
    let decoder = WindowCodec.Decoder(8, 16, 1L <<< 16)
    Assert.True(decoder.Add(mask, xorSources src mask))
    let bad = Array.copy (xorSources src mask)
    bad.[0] <- bad.[0] ^^^ 1uy
    Assert.Throws<InvalidOperationException>(fun () -> decoder.Add(mask, bad) |> ignore) |> ignore

[<Fact>]
let ``decoder stays inside its configured byte budget`` () =
    let maxBytes = 16L * 8L + 17L * 64L
    let decoder = WindowCodec.Decoder(16, 64, maxBytes)
    Assert.True(decoder.AllocatedBytes <= maxBytes)
    let src = sources 16 64 2
    for i = 0 to 15 do decoder.Add(1UL <<< i, src.[i]) |> ignore
    Assert.True(decoder.AllocatedBytes <= maxBytes)
    Assert.Throws<ArgumentException>(fun () -> WindowCodec.Decoder(16, 64, maxBytes - 1L) |> ignore) |> ignore

[<Fact>]
let ``every tail length 1..64 recovers a dropped source without waiting for 64`` () =
    for k = 1 to 64 do
        let src = sources k 24 (k + 3)
        let dropped = k / 2
        let decoder = WindowCodec.Decoder(k, 24, 1L <<< 20)
        for i = 0 to k - 1 do
            if i <> dropped then Assert.True(decoder.Add(1UL <<< i, src.[i]))
        // A single sparse parity may miss the dropped index. A finite run of
        // distinct seeds must cover it; the masks stay stateless.
        let mutable got = None
        let mutable j = 0
        while got.IsNone && j < k do
            let mask = WindowCodec.WindowSessionCodec.parityMask 7UL j k
            let parity = WindowCodec.WindowSessionCodec.encodeParity 7UL j src
            // Consistent rows are duplicates, not failures: only rank decides recovery.
            decoder.Add(mask, parity) |> ignore
            if mask &&& (1UL <<< dropped) <> 0UL then
                got <- decoder.TryGet dropped
            j <- j + 1
        match got with
        | Some actual -> Assert.Equal<byte[]>(src.[dropped], actual)
        | None -> failwithf "tail %d did not recover index %d" k dropped
        Assert.True(WindowCodec.WindowSessionCodec.degree k >= 1 && WindowCodec.WindowSessionCodec.degree k <= min 15 k)
        Assert.True(WindowCodec.WindowSessionCodec.degree k % 2 = 1 || k < 4, sprintf "tail %d has even degree %d" k (WindowCodec.WindowSessionCodec.degree k))

[<Fact>]
let ``160 full windows respect the decoder payload budget and backpressure`` () =
    let symbolSize = 1344
    let pool = WindowCodec.WindowCodecPool(symbolSize, 160, WindowCodec.WindowSessionCodec.MaxDecoderBytes)
    for id in 0UL .. 159UL do
        Assert.True(pool.TryOpen(id, 64))
    Assert.False(pool.TryOpen(160UL, 64))
    let expected = 160L * (64L * 8L + 65L * int64 symbolSize)
    Assert.Equal(expected, pool.AllocatedBytes)
    Assert.True(pool.AllocatedBytes <= WindowCodec.WindowSessionCodec.MaxDecoderBytes)
    pool.ReleaseThrough 0UL
    Assert.True(pool.TryOpen(160UL, 64))
    Assert.Equal(expected, pool.AllocatedBytes)

[<Fact>]
let ``releasing at the ack frontier allocates no temporary list when nothing is due`` () =
    // The receive side releases through the ack frontier whenever a window completes
    // (WindowCustody / WindowBridge), not per frame - but every completed window goes through
    // it, and the common case is an ack with nothing at or below it yet. Asking the pool to
    // release must not build a throwaway collection for those calls.
    let size = 32
    let one = int64 8 * 8L + 9L * int64 size
    let pool = WindowCodec.WindowCodecPool(size, 4, one * 4L)
    for id in 1UL .. 3UL do
        Assert.True(pool.TryOpen(id, 8))
    // Warm the walk before measuring: the first call compiles the dictionary enumerator, and
    // the first call after a fresh build can still land in a lower JIT tier. Both land on the
    // measured thread, so warm twice and measure the third call.
    pool.ReleaseThrough 0UL
    pool.ReleaseThrough 0UL
    let before = System.GC.GetAllocatedBytesForCurrentThread()
    pool.ReleaseThrough 0UL
    let idle = System.GC.GetAllocatedBytesForCurrentThread() - before
    Assert.Equal(0L, idle)
    // Nothing was due, so the survivors must be untouched: a walk that allocates nothing
    // by skipping the work would otherwise look like a win.
    Assert.Equal(3, pool.Count)
    Assert.Equal(one * 3L, pool.AllocatedBytes)
    // Dropping windows must cost the same: no scratch list on the way out either.
    let beforeDrop = System.GC.GetAllocatedBytesForCurrentThread()
    pool.ReleaseThrough 2UL
    let dropCost = System.GC.GetAllocatedBytesForCurrentThread() - beforeDrop
    Assert.Equal(0L, dropCost)
    // And it must still drop exactly those, and only those.
    Assert.Equal(1, pool.Count)
    Assert.True(pool.TryGet 3UL |> ValueOption.isSome)
    Assert.True(pool.TryGet 2UL |> ValueOption.isNone)
    Assert.Equal(one, pool.AllocatedBytes)

[<Fact>]
let ``window pool enforces its window count and frees storage at the ack frontier`` () =
    let size = 32
    let one = int64 8 * 8L + 9L * int64 size
    let pool = WindowCodec.WindowCodecPool(size, WindowCodec.WindowSessionCodec.MaxWindows, one * int64 WindowCodec.WindowSessionCodec.MaxWindows)
    for id in 1UL .. uint64 WindowCodec.WindowSessionCodec.MaxWindows do
        Assert.True(pool.TryOpen(id, 8), sprintf "open %d" id)
    Assert.False(pool.TryOpen(uint64 (WindowCodec.WindowSessionCodec.MaxWindows + 1), 8))
    Assert.True(pool.AllocatedBytes <= WindowCodec.WindowSessionCodec.MaxDecoderBytes)
    Assert.Equal(int64 WindowCodec.WindowSessionCodec.MaxWindows * one, pool.AllocatedBytes)
    pool.ReleaseThrough 2UL
    Assert.Equal(int64 (WindowCodec.WindowSessionCodec.MaxWindows - 2) * one, pool.AllocatedBytes)
    Assert.True(pool.TryGet 2UL |> ValueOption.isNone)
    Assert.True(pool.TryGet 3UL |> ValueOption.isSome)
    Assert.True(pool.TryOpen(1000UL, 8))
    let tight = WindowCodec.WindowCodecPool(size, 4, one * 2L)
    Assert.True(tight.TryOpen(1UL, 8))
    Assert.True(tight.TryOpen(2UL, 8))
    Assert.False(tight.TryOpen(3UL, 8))
    tight.ReleaseThrough 1UL
    Assert.True(tight.TryOpen(3UL, 8))
    Assert.True(tight.AllocatedBytes <= tight.MaxBytes)

[<Fact>]
let ``TryAdd structural outcomes are atomic and never pollute stored rows`` () =
    let src = sources 8 16 21
    let d = WindowCodec.Decoder(8, 16, 1L <<< 16)
    let mask = 1UL ||| 2UL
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(mask, ReadOnlySpan(xorSources src mask)))
    Assert.Equal(1, d.Rank)
    Assert.Equal(WindowCodec.AddOutcome.Duplicate, d.TryAdd(mask, ReadOnlySpan(xorSources src mask)))
    Assert.Equal(1, d.Rank)
    // contradictory equation returns Invalid and leaves rank + rows intact
    let bad = Array.copy (xorSources src mask)
    bad.[0] <- bad.[0] ^^^ 1uy
    Assert.Equal(WindowCodec.AddOutcome.Invalid, d.TryAdd(mask, ReadOnlySpan bad))
    Assert.Equal(1, d.Rank)
    // A residual that disagrees only in the last byte is still a contradiction: the scan has
    // to cover the whole symbol, not a prefix.
    let tail = Array.copy (xorSources src mask)
    tail.[15] <- tail.[15] ^^^ 1uy
    Assert.Equal(WindowCodec.AddOutcome.Invalid, d.TryAdd(mask, ReadOnlySpan tail))
    Assert.Equal(1, d.Rank)
    // the original equation is still consistent: state was not polluted
    Assert.Equal(WindowCodec.AddOutcome.Duplicate, d.TryAdd(mask, ReadOnlySpan(xorSources src mask)))
    Assert.Equal(WindowCodec.AddOutcome.Invalid, d.TryAdd(0UL, ReadOnlySpan(Array.zeroCreate<byte> 16)))
    Assert.Equal(WindowCodec.AddOutcome.Invalid, d.TryAdd(UInt64.MaxValue, ReadOnlySpan(Array.zeroCreate<byte> 16)))

// Guards the systematic fast path: a unit row lands in its own pivot slot with no forward
// elimination, a pending parity is completed by back substitution once its erasure arrives,
// and the stored bytes belong to the decoder rather than the caller's buffer.
[<Fact>]
let ``a fresh systematic source lands in its own slot and completes a pending parity`` () =
  let src = sources 8 16 57
  // A unit equation needs no forward elimination: its pivot is its own empty slot, so the
  // bytes must be readable from that slot immediately after the add.
  let d = WindowCodec.Decoder(8, 16, 1L <<< 16)
  Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(4UL, ReadOnlySpan src.[2]))
  Assert.Equal(1, d.Rank)
  Assert.Equal(16, d.Source(2).Length)
  let dst = Array.zeroCreate<byte> 16
  let dst2 = Array.zeroCreate<byte> 16
  Assert.True(d.TryCopyKnown(2, Span dst))
  Assert.Equal<byte[]>(src.[2], dst)
  // Re-offering the same consistent unit row must not move the rank.
  Assert.Equal(WindowCodec.AddOutcome.Duplicate, d.TryAdd(4UL, ReadOnlySpan src.[2]))
  Assert.Equal(1, d.Rank)
  // A repeat that drifts anywhere contradicts the stored row; it must not be taken as a
  // second copy of the same symbol, and the contradiction must not move the rank.
  let drifted = Array.copy src.[2]
  drifted.[15] <- drifted.[15] ^^^ 1uy
  Assert.Equal(WindowCodec.AddOutcome.Invalid, d.TryAdd(4UL, ReadOnlySpan drifted))
  Assert.Equal(1, d.Rank)
  // A parity row that arrived before its erasure stays unresolved; delivering that source
  // must solve both symbols, which only back substitution can do.
  let p = WindowCodec.Decoder(8, 16, 1L <<< 16)
  Assert.Equal(WindowCodec.AddOutcome.Innovative, p.TryAdd(3UL, ReadOnlySpan(xorSources src 3UL)))
  Assert.False(p.TryCopyKnown(0, Span dst))
  Assert.False(p.TryCopyKnown(1, Span dst))
  Assert.Equal(WindowCodec.AddOutcome.Innovative, p.TryAdd(2UL, ReadOnlySpan src.[1]))
  Assert.Equal(2, p.Rank)
  Assert.True(p.TryCopyKnown(0, Span dst))
  Assert.Equal<byte[]>(src.[0], dst)
  Assert.True(p.TryCopyKnown(1, Span dst))
  Assert.Equal<byte[]>(src.[1], dst)
  // The decoder keeps its own copy, so a caller that recycles its frame buffer cannot
  // change what was stored - that is what makes reusing the buffer after an add safe.
  let caller = Array.copy src.[3]
  Assert.Equal(WindowCodec.AddOutcome.Innovative, p.TryAdd(8UL, ReadOnlySpan caller))
  Array.fill caller 0 16 0xA5uy
  Array.fill dst2 0 16 0uy
  Assert.True(p.TryCopyKnown(3, Span dst2))
  Assert.Equal<byte[]>(src.[3], dst2)

// A repeat of a solved unit row is a duplicate even when the window is full: the rank gate
// belongs to the empty-pivot branch, never to the comparison.
[<Fact>]
let ``a repeated systematic source answers at full rank`` () =
    let src = sources 4 16 91
    let d = WindowCodec.Decoder(4, 16, 1L <<< 16)
    for i = 0 to 3 do
        Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(1UL <<< i, ReadOnlySpan src.[i]))
    Assert.Equal(4, d.Rank)
    Assert.Equal(WindowCodec.AddOutcome.Duplicate, d.TryAdd(2UL, ReadOnlySpan src.[1]))
    Assert.Equal(4, d.Rank)
    let drifted = Array.copy src.[1]
    drifted.[15] <- drifted.[15] ^^^ 1uy
    Assert.Equal(WindowCodec.AddOutcome.Invalid, d.TryAdd(2UL, ReadOnlySpan drifted))
    Assert.Equal(4, d.Rank)

[<Fact>]
let ``TryCopyKnown copies solved symbols into caller span without allocating`` () =
    let src = sources 8 16 33
    let d = WindowCodec.Decoder(8, 16, 1L <<< 16)
    let dst = Array.zeroCreate<byte> 16
    Assert.False(d.TryCopyKnown(0, Span dst))
    d.TryAdd(1UL, ReadOnlySpan src.[0]) |> ignore
    Assert.True(d.TryCopyKnown(0, Span dst))
    Assert.Equal<byte[]>(src.[0], dst)
    // overwrite with a different value: copy must fully replace the span
    Array.fill dst 0 16 0xFFuy
    Assert.True(d.TryCopyKnown(0, Span dst))
    Assert.Equal<byte[]>(src.[0], dst)

[<Fact>]
let ``reserved matrices survive release and enforce the full budget`` () =
    let one = 64L * 8L + 65L * 32L
    let pool = WindowCodec.WindowCodecPool(32, 2, one * 2L, reserveCount = 2)
    Assert.Equal(one * 2L, pool.ReservedBytes)
    Assert.Equal(2, pool.IdleReservedCount)
    Assert.True(pool.TryOpen(1UL, 64))
    Assert.True(pool.TryOpen(2UL, 64))
    Assert.False(pool.TryOpen(3UL, 64))
    let d = pool.TryGet(1UL).Value
    Assert.True(d.Add(1UL, Array.create 32 7uy))
    Assert.True(pool.Remove(1UL))
    Assert.Equal(1, pool.IdleReservedCount)
    Assert.True(pool.TryOpen(3UL, 64))
    Assert.Equal(0, pool.TryGet(3UL).Value.Rank)
    pool.ReleaseThrough(3UL)
    Assert.Equal(2, pool.IdleReservedCount)
    Assert.Equal(0L, pool.AllocatedBytes)
    Assert.Throws<ArgumentException>(fun () -> WindowCodec.WindowCodecPool(32, 2, one * 2L - 1L, reserveCount = 2) |> ignore) |> ignore

[<Fact>]
let ``pool Remove returns exact bytes and rolls back a freshly opened window`` () =
    let size = 32
    let one = int64 8 * 8L + 9L * int64 size
    let pool = WindowCodec.WindowCodecPool(size, 4, one * 4L)
    Assert.True(pool.TryOpen(7UL, 8))
    Assert.Equal(one, pool.AllocatedBytes)
    Assert.True(pool.Remove(7UL))
    Assert.Equal(0L, pool.AllocatedBytes)
    Assert.False(pool.Remove(7UL))
    Assert.False(pool.TryGet(7UL) |> ValueOption.isSome)
    Assert.True(pool.TryOpen(8UL, 8))
    Assert.Equal(one, pool.AllocatedBytes)

[<Fact>]
let ``steady TryAdd and TryCopyKnown allocate zero bytes on the hot path`` () =
    let count = 16
    let size = 48
    let src = sources count size 77
    let d = WindowCodec.Decoder(count, size, 1L <<< 20)
    let dst = Array.zeroCreate<byte> size
    // warm up all rows and all allocation sites before measuring
    for i = 0 to count - 1 do
        d.TryAdd(1UL <<< i, ReadOnlySpan src.[i]) |> ignore
        d.TryCopyKnown(i, Span dst) |> ignore
    let mutable outcome = WindowCodec.AddOutcome.Invalid
    let before = GC.GetAllocatedBytesForCurrentThread()
    for _ = 1 to 64 do
        for i = 0 to count - 1 do
            outcome <- d.TryAdd(1UL <<< i, ReadOnlySpan src.[i])
            d.TryCopyKnown(i, Span dst) |> ignore
    let after = GC.GetAllocatedBytesForCurrentThread()
    Assert.Equal(WindowCodec.AddOutcome.Duplicate, outcome)
    Assert.Equal(0L, after - before)

// Guards the index transition no single-row test reaches. A committed repair row keeps a
// higher bit, later commits eliminate its columns one at a time, and the row becomes a
// singleton only inside `Commit`'s back-elimination loop - at a pivot above its own index.
// A row that must survive two such passes is what an off-by-one in `for i = 0 to pivot - 1`
// breaks silently: the row keeps a stale bit, never reads as solved, and the symbol is lost
// while every equation needed to recover it was on the wire.
[<Fact>]
let ``a repair row spanning two late pivots becomes a singleton only when the last one commits`` () =
    let src = sources 64 16 143
    let d = WindowCodec.Decoder(64, 16, 1L <<< 20)
    let dst = Array.zeroCreate<byte> 16
    // R1 = x5 ^ x62 commits at pivot 5 and stays unsolved.
    let r1 = (1UL <<< 5) ||| (1UL <<< 62)
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(r1, ReadOnlySpan(xorSources src r1)))
    Assert.Equal(1, d.Rank)
    Assert.False(d.TryCopyKnown(5, Span dst))
    Assert.False(d.TryCopyKnown(62, Span dst))
    // R2 commits above R1's first column, so R1 gains the new tail instead of solving.
    let r2 = (1UL <<< 62) ||| (1UL <<< 63)
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(r2, ReadOnlySpan(xorSources src r2)))
    Assert.Equal(2, d.Rank)
    Assert.False(d.TryCopyKnown(5, Span dst))
    Assert.False(d.TryCopyKnown(62, Span dst))
    Assert.False(d.TryCopyKnown(63, Span dst))
    // R3 is the row that must survive both passes without being solved by either: its pivot
    // is 0, so it keeps bits 1 and 2 after the tail clears.
    let r3 = (1UL <<< 0) ||| (1UL <<< 1) ||| (1UL <<< 2) ||| (1UL <<< 63)
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(r3, ReadOnlySpan(xorSources src r3)))
    Assert.Equal(3, d.Rank)
    Assert.False(d.TryCopyKnown(0, Span dst))
    // The late pivot. Committing slot 63 clears the tail of R1 and R2 in one pass; R1 only
    // becomes a singleton here because the earlier pivot-62 pass already moved its bit.
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(1UL <<< 63, ReadOnlySpan src.[63]))
    Assert.Equal(4, d.Rank)
    for i in [| 5; 62; 63 |] do
        Array.fill dst 0 16 0uy
        Assert.True(d.TryCopyKnown(i, Span dst), sprintf "source %d stayed unsolved" i)
        Assert.Equal<byte[]>(src.[i], dst)
    // R3 was not touched by that pass: it loses its own columns one commit at a time.
    Assert.False(d.TryCopyKnown(0, Span dst))
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(1UL <<< 1, ReadOnlySpan src.[1]))
    Assert.False(d.TryCopyKnown(0, Span dst))
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(1UL <<< 2, ReadOnlySpan src.[2]))
    Array.fill dst 0 16 0uy
    Assert.True(d.TryCopyKnown(0, Span dst), "source 0 stayed unsolved after its last column")
    Assert.Equal<byte[]>(src.[0], dst)
    // The original equations still hold after all of that: a repeat is a duplicate and a drift
    // is a conflict, and neither may move the rank or disturb a solved slot.
    Assert.Equal(WindowCodec.AddOutcome.Duplicate, d.TryAdd(r1, ReadOnlySpan(xorSources src r1)))
    Assert.Equal(6, d.Rank)
    let drifted = Array.copy (xorSources src r1)
    drifted.[15] <- drifted.[15] ^^^ 1uy
    Assert.Equal(WindowCodec.AddOutcome.Invalid, d.TryAdd(r1, ReadOnlySpan drifted))
    Assert.Equal(6, d.Rank)
    Array.fill dst 0 16 0uy
    Assert.True(d.TryCopyKnown(5, Span dst))
    Assert.Equal<byte[]>(src.[5], dst)

// The same transition through the pool's reserved matrix: a released decoder is handed back
// for the next window, so `Release` must clear every mask and payload byte. A stale mask would
// read as a solved source of the wrong window - bytes that were never on the wire.
[<Fact>]
let ``a reused reserved matrix reports no solved source from the window it held before`` () =
    let size = 16
    let one = 64L * 8L + 65L * int64 size
    let pool = WindowCodec.WindowCodecPool(size, 2, one * 2L, reserveCount = 1)
    let src = sources 64 size 151
    Assert.True(pool.TryOpen(1UL, 64))
    let d = pool.TryGet(1UL).Value
    let dst = Array.zeroCreate<byte> size
    let mask = (1UL <<< 5) ||| (1UL <<< 62)
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(mask, ReadOnlySpan(xorSources src mask)))
    Assert.Equal(WindowCodec.AddOutcome.Innovative, d.TryAdd(1UL <<< 62, ReadOnlySpan src.[62]))
    Array.fill dst 0 size 0uy
    Assert.True(d.TryCopyKnown(5, Span dst))
    Assert.Equal<byte[]>(src.[5], dst)
    Assert.True(pool.Remove(1UL))
    Assert.Equal(1, pool.IdleReservedCount)
    Assert.Equal(0L, pool.AllocatedBytes)
    Assert.True(pool.TryOpen(3UL, 64))
    Assert.Equal(0, pool.IdleReservedCount)
    let next = pool.TryGet(3UL).Value
    Assert.Equal(0, next.Rank)
    Assert.False(next.TryCopyKnown(5, Span dst))
    Assert.Equal(0, next.Source(5).Length)
    // A fresh window decodes to its own bytes, never to the payload the decoder held before.
    let other = sources 64 size 199
    Assert.Equal(WindowCodec.AddOutcome.Innovative, next.TryAdd(mask, ReadOnlySpan(xorSources other mask)))
    Assert.Equal(WindowCodec.AddOutcome.Innovative, next.TryAdd(1UL <<< 62, ReadOnlySpan other.[62]))
    Array.fill dst 0 size 0uy
    Assert.True(next.TryCopyKnown(5, Span dst))
    Assert.Equal<byte[]>(other.[5], dst)

// Recycling must not depend on a matrix having been pre-allocated: with a small reserve the
// old rule dropped every on-demand matrix and allocated a fresh ~94 KiB row pair for the next
// window, i.e. large-object churn on exactly the lossy uplink the reserve exists to smooth.
[<Fact>]
let ``a released matrix returns to the pool even when no reserve pre-allocated it`` () =
    let size = 16
    let one = 64L * 8L + 65L * int64 size
    let pool = WindowCodec.WindowCodecPool(size, 4, one * 4L)
    Assert.Equal(0, pool.IdleReservedCount)
    Assert.True(pool.TryOpen(1UL, 64))
    let first = pool.TryGet(1UL).Value
    Assert.Equal(one, pool.AllocatedBytes)
    Assert.True(pool.Remove(1UL))
    Assert.Equal(0L, pool.AllocatedBytes)
    Assert.Equal(1, pool.IdleReservedCount)
    Assert.True(pool.TryOpen(2UL, 64))
    Assert.Equal(0, pool.IdleReservedCount)
    Assert.True(Object.ReferenceEquals(first, pool.TryGet(2UL).Value))
