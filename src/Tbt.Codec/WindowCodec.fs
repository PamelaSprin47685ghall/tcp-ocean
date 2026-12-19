/// Path-independent systematic GF(2) code for one bounded window, with its symbol pool
/// and decoder capacity helpers. The caller owns window identifiers, acknowledgements and
/// source retention, so this is not a wire protocol by itself. Each window has at most 64
/// symbols and is reset as a unit.
module Tbt.Codec.WindowCodec

open System
open System.Collections.Generic
open System.Numerics
open System.Runtime.InteropServices
open System.Runtime.Intrinsics
open System.Runtime.Intrinsics.Arm
open System.Runtime.Intrinsics.X86

let private validMask count =
    if count < 1 || count > 64 then invalidArg "count" "must be in 1..64"
    if count = 64 then UInt64.MaxValue else (1UL <<< count) - 1UL

/// Deterministically choose exactly degree distinct active slots without replacement.
let coefficientsFromMask (activeMask: uint64) (degree: int) (seed: uint64) =
    let count = int (BitOperations.PopCount activeMask)
    if count = 0 then invalidArg "activeMask" "must not be empty"
    if degree < 1 || degree > count then invalidArg "degree" "must be in 1..active slot count"
    let mutable rng = SplitMix64.Rng(seed)
    let mutable result = 0UL
    let mutable remaining = degree
    let mutable available = activeMask
    let mutable availCount = count
    while remaining > 0 do
        let mutable n = int (rng.Next() % uint64 availCount)
        let mutable bits = available
        while n > 0 do
            bits <- bits &&& (bits - 1UL)
            n <- n - 1
        let bit = 1UL <<< BitOperations.TrailingZeroCount bits
        result <- result ||| bit
        available <- available ^^^ bit
        availCount <- availCount - 1
        remaining <- remaining - 1
    result

/// Deterministically choose exactly degree distinct symbols without replacement.
let coefficients (count: int) (degree: int) (seed: uint64) =
    coefficientsFromMask (validMask count) degree seed

/// GF(2) add. AVX2 covers 32 bytes, AdvSimd and SSE2 16, Vector the host width, then a scalar tail.
let xorInto (src: ReadOnlySpan<byte>) (dst: Span<byte>) =
    if src.Length <> dst.Length then invalidArg (nameof src) "length mismatch"
    let mutable i = 0
    if Avx2.IsSupported then
        let n = src.Length / 32
        let sv = MemoryMarshal.Cast<byte, Vector256<byte>>(src.Slice(0, n * 32))
        let dv = MemoryMarshal.Cast<byte, Vector256<byte>>(dst.Slice(0, n * 32))
        for j = 0 to n - 1 do dv.[j] <- dv.[j] ^^^ sv.[j]
        i <- n * 32
    elif AdvSimd.IsSupported then
        let n = src.Length / 16
        let sv = MemoryMarshal.Cast<byte, Vector128<byte>>(src.Slice(0, n * 16))
        let dv = MemoryMarshal.Cast<byte, Vector128<byte>>(dst.Slice(0, n * 16))
        for j = 0 to n - 1 do dv.[j] <- dv.[j] ^^^ sv.[j]
        i <- n * 16
    elif Sse2.IsSupported then
        // x64 baseline. The generic Vector<byte> loop below already reaches 16 bytes on this
        // hardware, but an explicit branch keeps every fixed width one shape.
        let n = src.Length / 16
        let sv = MemoryMarshal.Cast<byte, Vector128<byte>>(src.Slice(0, n * 16))
        let dv = MemoryMarshal.Cast<byte, Vector128<byte>>(dst.Slice(0, n * 16))
        for j = 0 to n - 1 do dv.[j] <- Sse2.Xor(dv.[j], sv.[j])
        i <- n * 16
    else
        let sv = MemoryMarshal.Cast<byte, Vector<byte>>(src.Slice i)
        let dv = MemoryMarshal.Cast<byte, Vector<byte>>(dst.Slice i)
        for j = 0 to sv.Length - 1 do dv.[j] <- dv.[j] ^^^ sv.[j]
        i <- i + sv.Length * Vector<byte>.Count
    for k = i to src.Length - 1 do
        dst.[k] <- dst.[k] ^^^ src.[k]

/// Same bytes as xorInto, forced scalar. Tests use this as the equivalence oracle.
let xorIntoScalar (src: ReadOnlySpan<byte>) (dst: Span<byte>) =
    if src.Length <> dst.Length then invalidArg (nameof src) "length mismatch"
    for i = 0 to src.Length - 1 do dst.[i] <- dst.[i] ^^^ src.[i]

// Validate a parity row's inputs once and return the symbol size. Fail fast, so the render
// below needs no per-element check on the hot path.
let private checkedSymbolSize (sources: byte[][]) (mask: uint64) =
    if isNull (box sources) then nullArg "sources"
    let allowed = validMask sources.Length
    if mask = 0UL || mask &&& ~~~allowed <> 0UL then invalidArg "mask" "invalid coefficients"
    if isNull (box sources.[0]) then invalidArg "sources" "null source"
    let size = sources.[0].Length
    if size = 0 then invalidArg "sources" "empty symbol"
    for i = 1 to sources.Length - 1 do
        if isNull (box sources.[i]) || sources.[i].Length <> size then invalidArg "sources" "symbol lengths differ"
    size

/// Render one parity row in place: clear `dst`, then XOR the sources the mask names.
/// This is the shape the send path renders in; `encode` is only the allocating convenience
/// form. Anything that reuses or measures a row comes through here.
let encodeInto (sources: byte[][]) (mask: uint64) (dst: Span<byte>) =
    let size = checkedSymbolSize sources mask
    if dst.Length <> size then invalidArg (nameof dst) "length mismatch"
    dst.Clear ()
    for i = 0 to sources.Length - 1 do
        if mask &&& (1UL <<< i) <> 0UL then xorInto (ReadOnlySpan sources.[i]) dst

let encode (sources: byte[][]) (mask: uint64) =
    let size = checkedSymbolSize sources mask
    let output = Array.zeroCreate<byte> size
    encodeInto sources mask (Span output)
    output

/// Outcome of adding one equation, reported as a struct so the receive path
/// stays allocation free. Invalid never mutates stored rows; OutOfCapacity means
/// no pivot can be assigned because all rows are already committed.
[<Struct>]
type AddOutcome =
    | Innovative
    | Duplicate
    | Invalid
    | OutOfCapacity
    /// A correct frame of a window the receiver has already released. A legitimate
    /// retransmission, never a contradiction: the caller must drop it silently.
    | Stale

/// Payload bytes of the row masks, matrix and scratch row.
let decoderPayloadBytes (count: int) (symbolSize: int) =
    validMask count |> ignore
    if symbolSize < 1 then invalidArg (nameof symbolSize) "must be positive"
    int64 count * 8L + (int64 count + 1L) * int64 symbolSize

/// Fixed-size reduced echelon matrix. AllocatedBytes counts array payloads,
/// not CLR object headers, transient output copies, or caller-owned sources.
[<Sealed>]
type Decoder(count: int, symbolSize: int, maxBytes: int64) =
    let allowed = validMask count
    do if symbolSize < 1 then invalidArg "symbolSize" "must be positive"
    let bytes = decoderPayloadBytes count symbolSize
    do if maxBytes < bytes || int64 count * int64 symbolSize > int64 Int32.MaxValue then invalidArg "maxBytes" "matrix exceeds budget"
    let masks = Array.zeroCreate<uint64> count
    let payload = Array.zeroCreate<byte> (count * symbolSize)
    let scratch = Array.zeroCreate<byte> symbolSize
    let mutable rank = 0
    // One bit for each row whose complete payload is a solved unit row.
    let mutable solvedMask = 0UL
    // One bit for each occupied row that has coefficients beyond its pivot.
    let mutable nonSingletonRows = 0UL
    let xorRow (dst: byte[]) dstOffset srcOffset =
        xorInto (ReadOnlySpan(payload, srcOffset, symbolSize)) (Span(dst, dstOffset, symbolSize))
    let checkIndex index =
        if index < 0 || index >= count then invalidArg "index" "outside window"
    /// Commit one independent row: publish its (already reduced) mask, copy the symbol bytes
    /// into the pivot slot, and eliminate the pivot column from the other rows. `src` holds the
    /// row in its reduced form - the reduced scratch buffer normally, or the caller's own bytes
    /// for a systematic unit row, which is already its reduced form and needs no scratch copy.
    member private this.Commit(pivot: int, rowMask: uint64, src: ReadOnlySpan<byte>) : AddOutcome =
        masks.[pivot] <- rowMask
        src.CopyTo(Span(payload, pivot * symbolSize, symbolSize))
        // Two invariants hold after every commit, and after `Release`, which zeroes every
        // mask:
        //   E  a non-zero mask's lowest set bit is its own index;
        //   O  an occupied column - a non-zero mask at that index - is zero in every other row.
        // E survives because `rowMask`'s bits all sit at or above `pivot`, so toggling a lower
        // row cannot clear that row's own pivot. O survives because forward elimination clears
        // every occupied column from the mask it hands over, the loop below clears the new
        // pivot from the rows that carried it, and `rowMask` holds no old occupied column.
        // Together they make back substitution unreachable: it could only act on a solved
        // column that another row still carries, which O forbids.
        // E bounds this loop from above as well: a row whose lowest set bit is its own index
        // can carry bit `pivot` only when that index lies below `pivot`, so rows at or above
        // the pivot never match and the `i <> pivot` guard is unreachable. `pivot` 0 does no
        // work at all.
        let pivotBit = 1UL <<< pivot
        // Only lower, non-singleton rows can contain the new pivot. Iterate in
        // increasing index order, as in the full scan. Subtraction handles pivot 0
        // and pivot 63 without a shift by 64.
        let mutable candidates = nonSingletonRows &&& (pivotBit - 1UL)
        while candidates <> 0UL do
            let i = int (BitOperations.TrailingZeroCount candidates)
            let rowBit = 1UL <<< i
            candidates <- candidates &&& (candidates - 1UL)
            if masks.[i] &&& pivotBit <> 0UL then
                let next = masks.[i] ^^^ rowMask
                masks.[i] <- next
                xorRow payload (i * symbolSize) (pivot * symbolSize)
                if next = rowBit then
                    nonSingletonRows <- nonSingletonRows &&& ~~~rowBit
                    solvedMask <- solvedMask ||| rowBit
        if rowMask <> pivotBit then
            nonSingletonRows <- nonSingletonRows ||| pivotBit
        else
            solvedMask <- solvedMask ||| pivotBit
        rank <- rank + 1
        Innovative
    /// Structural, atomic add. Scratch is the only line touched before the row
    /// is known to be independent; a contradiction leaves masks/payload/rank intact.
    member this.TryAdd(mask: uint64, data: ReadOnlySpan<byte>) : AddOutcome =
        if mask = 0UL || mask &&& ~~~allowed <> 0UL then Invalid
        elif data.Length <> symbolSize then Invalid
        else
            let pivot =
                if mask &&& (mask - 1UL) = 0UL then int (BitOperations.TrailingZeroCount mask)
                else -1
            let slotMask = if pivot >= 0 then masks.[pivot] else 0UL
            if pivot >= 0 && slotMask = 0UL then
                // A systematic row's pivot is its own empty column, so elimination cannot touch
                // it and the caller's bytes are already reduced. Pivot elimination still runs.
                if rank < count then this.Commit(pivot, mask, data) else OutOfCapacity
            elif pivot >= 0 && slotMask = mask then
                // A repeat of a stored unit row: comparing the offer with the row asks the
                // reduced path's question without the copy, the XOR or the second pass.
                let offered: ReadOnlySpan<byte> = data
                let stored = ReadOnlySpan<byte>(payload, pivot * symbolSize, symbolSize)
                if MemoryExtensions.SequenceEqual<byte>(offered, stored) then Duplicate
                else Invalid
            else
                data.CopyTo(Span scratch)
                let mutable bits = mask
                // Each occupied row has no other occupied pivot column. Eliminating
                // one pivot therefore cannot change the remaining pivot candidates.
                // Visit them in the same increasing order as the full column scan.
                let mutable candidates = bits &&& (solvedMask ||| nonSingletonRows)
                while candidates <> 0UL do
                    let i = int (BitOperations.TrailingZeroCount candidates)
                    candidates <- candidates &&& (candidates - 1UL)
                    bits <- bits ^^^ masks.[i]
                    xorRow scratch 0 (i * symbolSize)
                if bits = 0UL then
                    // A dependent row is either a repeat or a contradiction. The framework search
                    // is vectorised, allocates nothing and reports -1 only when every byte of the
                    // reduced symbol is zero - the same test as the byte loop it replaces.
                    if MemoryExtensions.IndexOfAnyExcept(Span<byte> scratch, 0uy) >= 0 then Invalid
                    else Duplicate
                elif rank >= count then
                    OutOfCapacity
                else
                    this.Commit(BitOperations.TrailingZeroCount bits, bits, ReadOnlySpan scratch)
    /// Legacy signature. True when a new row was committed, false for a
    /// consistent dependent equation. Contradictions throw without state change.
    member this.Add(mask: uint64, data: byte[]) =
        if isNull (box data) then nullArg "data"
        match this.TryAdd(mask, ReadOnlySpan data) with
        | Innovative -> true
        | Duplicate -> false
        | Invalid -> invalidOp "invalid or contradictory equation"
        | OutOfCapacity -> invalidOp "decoder row capacity exhausted"
        // The bare matrix has no notion of windows: staleness is decided by the caller,
        // so TryAdd itself never produces Stale. The case exists for the envelope type.
        | Stale -> invalidOp "stale is a receiver-level outcome, never produced by TryAdd"
    /// Borrow a solved source row without allocating. The caller must keep this
    /// window alive and must not call Release while the span is in use. Adding
    /// equations leaves solved unit rows unchanged; the decoder is owner-thread only.
    /// An empty span means that the index is not yet solved.
    member _.Source(index: int) : ReadOnlySpan<byte> =
        checkIndex index
        if masks.[index] = (1UL <<< index) then
            ReadOnlySpan(payload, index * symbolSize, symbolSize)
        else ReadOnlySpan<byte>.Empty
    member _.TryCopyKnown(index: int, dst: Span<byte>) =
        checkIndex index
        if dst.Length <> symbolSize then invalidArg "dst" "wrong symbol size"
        if masks.[index] = (1UL <<< index) then
            ReadOnlySpan(payload, index * symbolSize, symbolSize).CopyTo dst
            true
        else false
    member _.TryGet(index: int) =
        checkIndex index
        if masks.[index] = (1UL <<< index) then
            let result = Array.zeroCreate<byte> symbolSize
            Array.Copy(payload, index * symbolSize, result, 0, symbolSize)
            Some result
        else None
    /// Bits for rows whose coefficients and payload are fully solved.
    member _.SolvedMask = solvedMask
    member _.Rank = rank
    member _.AllocatedBytes = bytes
    /// Reset the complete window. The caller must have delivered all needed data.
    member _.Release() =
        Array.Clear(masks)
        // masks, nonSingletonRows, solvedMask and rank guard every read of payload and scratch:
        // Source/TryCopyKnown/TryGet check masks.[index] = (1UL <<< index), and TryAdd fully
        // overwrites scratch and the committed pivot slot before publishing its mask.
        nonSingletonRows <- 0UL
        solvedMask <- 0UL
        rank <- 0

/// A sealed tail is a window whose last k sources (1..64) are known. Parity masks
/// are regenerated from (windowId, parity index, k); coefficients never travel on the wire.
module WindowSessionCodec =
    [<Literal>]
    let MaxSymbols = 64

    [<Literal>]
    let MaxWindows = 160

    /// 16 MiB hard cap on decoder row storage across live windows.
    [<Literal>]
    let MaxDecoderBytes = 16L <<< 20

    let private checkK k =
        if k < 1 || k > MaxSymbols then invalidArg (nameof k) "tail length must be in 1..64"

    /// Degree min(15, max(3, k/4)), forced ODD. An even-degree row is an even-weight
    /// vector over GF(2), and even-weight vectors span at most the rank k-1 even-weight
    /// subspace: no combination of them can ever yield a weight-1 unit vector, so a
    /// window coded with even degree could never solve its last symbol by parity alone
    /// and every hole degenerated into a whole-step DATA retry. Odd rows span the full
    /// space; measured at 5 % erasure of 64 symbols with rho 0.12, degree 15 decodes
    /// 58 % of windows in the first round against 36 % at degree 16-even arithmetic
    /// (which in practice collapsed further because full rank was unreachable).
    /// A tail of 1 or 2 cannot take a degree of 3.
    let degree (k: int) =
        checkK k
        min k (min 15 (max 3 ((k / 4) ||| 1)))

    /// Stateless seed: both ends derive the same mask without exchanging coefficients.
    let paritySeed (windowId: uint64) (parityIdx: int) (k: int) =
        checkK k
        if parityIdx < 0 then invalidArg (nameof parityIdx) "negative"
        SplitMix64.seedOf4 SplitMix64.Golden windowId (uint64 parityIdx) (uint64 k) SplitMix64.DomParity

    let parityMask (windowId: uint64) (parityIdx: int) (k: int) =
        let deg = degree k
        coefficients k deg (paritySeed windowId parityIdx k)

    /// One parity symbol for a sealed tail of exactly k sources.
    let encodeParity (windowId: uint64) (parityIdx: int) (sources: byte[][]) =
        if isNull (box sources) then nullArg (nameof sources)
        encode sources (parityMask windowId parityIdx sources.Length)

/// Live windows, each sealed at its own k. Release returns a window's row storage
/// as soon as the caller has delivered it (ack frontier).
[<Sealed>]
type WindowCodecPool(symbolSize: int, maxWindows: int, maxBytes: int64, ?reserveCount: int) =
    let windows = Dictionary<uint64, Decoder>(maxWindows)
    let mutable used = 0L
    let reservedCount = defaultArg reserveCount 0
    let free = Stack<Decoder>(maxWindows)
    do
        if symbolSize < 1 then invalidArg (nameof symbolSize) "must be positive"
        if maxWindows < 1 || maxWindows > WindowSessionCodec.MaxWindows then
            invalidArg (nameof maxWindows) "must be in 1..160"
        if maxBytes < 1L || maxBytes > WindowSessionCodec.MaxDecoderBytes then
            invalidArg (nameof maxBytes) "must be in 1..16MiB"

    let decoderBytes k = decoderPayloadBytes k symbolSize
    let reservedBytes = int64 reservedCount * decoderBytes 64
    // Every 64-symbol matrix is interchangeable, so a released one always returns to `free`
    // and the next window reuses it. Recycling only the matrices pre-allocated here would
    // turn a small reserve into one ~94 KiB large-object allocation per window on a lossy
    // uplink - the exact churn the reserve exists to avoid.
    let recyclable (decoder: Decoder) = decoder.AllocatedBytes = decoderBytes 64
    // Warm-matrix retention bound. Steady-state rotation needs only a handful of 64-symbol
    // matrices; an unbounded idle stack keeps every matrix a transient burst ever filled
    // resident for the life of the session (measured: +31 MiB on a 2 vCPU node, never released
    // after the burst drained). Cap the stack at the caller's explicit reserve or four
    // matrices, never beyond what maxBytes can pay for, and let the GC reclaim the rest.
    let maxIdleRetained =
        let affordable = int (max 1L (maxBytes / decoderBytes 64))
        max reservedCount (min 4 affordable)
    /// Return a released matrix to the warm stack only while it is under the cap.
    let retainIdle (decoder: Decoder) =
        if free.Count < maxIdleRetained then free.Push decoder
    do
        if reservedCount < 0 || reservedCount > maxWindows then invalidArg (nameof reserveCount) "outside window capacity"
        if reservedBytes > maxBytes then invalidArg (nameof maxBytes) "reserved matrices exceed budget"
        for _ = 1 to reservedCount do
            free.Push(Decoder(64, symbolSize, decoderBytes 64))

    member _.Count = windows.Count
    /// Live matrix payload bytes. Reserved idle payload is reported separately.
    member _.AllocatedBytes = used
    /// Payload bytes this pool was configured to pre-allocate. `IdleReservedCount` reports
    /// what is actually idle right now: the released matrices recycling kept, capped by the
    /// retention bound, so a burst that filled every window and drained cannot pin them all.
    member _.ReservedBytes = reservedBytes
    member _.IdleReservedCount = free.Count
    member _.MaxBytes = maxBytes

    /// Open a sealed window of k sources. False when the window cap or byte cap would be exceeded.
    member _.TryOpen(windowId: uint64, k: int) =
        if k < 1 || k > WindowSessionCodec.MaxSymbols then invalidArg (nameof k) "tail length must be in 1..64"
        if windows.ContainsKey windowId then false
        elif windows.Count >= maxWindows then false
        else
            let bytes = decoderBytes k
            let reuse = k = 64 && free.Count > 0
            let idleBytes = int64 free.Count * decoderBytes 64
            if not reuse && (used + idleBytes > maxBytes - bytes) then false
            else
                let decoder = if reuse then free.Pop() else Decoder(k, symbolSize, bytes)
                windows.Add(windowId, decoder)
                used <- used + bytes
                true

    member _.TryGet(windowId: uint64) =
        match windows.TryGetValue windowId with
        | true, decoder -> ValueSome decoder
        | _ -> ValueNone

    /// Remove one window and return its exact byte budget. Used to roll back a
    /// freshly opened window when a later validation/add step fails. Idempotent.
    member _.Remove(windowId: uint64) =
        match windows.TryGetValue windowId with
        | true, decoder ->
            used <- used - decoder.AllocatedBytes
            decoder.Release()
            if recyclable decoder then retainIdle decoder
            windows.Remove windowId |> ignore
            true
        | _ -> false

    /// Drop every window whose id is at or below the acknowledged frontier.
    ///
    /// One pass, removing the current key while enumerating. Since .NET Core 3.0 `Remove` and
    /// `Clear` are the documented exceptions to "no mutation during enumeration", and the
    /// enumerator is a struct, so this releases without allocating a scratch list and without
    /// keeping one resident either (measured on net10.0: 6 removals, 0 bytes). Nothing else
    /// inside the loop touches `windows` - `decoder.Release()` and the free stack are
    /// separate - so the two-pass form bought nothing but a buffer.
    member _.ReleaseThrough(ackWindow: uint64) =
        for KeyValue(id, decoder) in windows do
            if id <= ackWindow then
                used <- used - decoder.AllocatedBytes
                decoder.Release()
                if recyclable decoder then retainIdle decoder
                windows.Remove id |> ignore
        if windows.Count = 0 then used <- 0L
