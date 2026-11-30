module Tbt.Perf.Program

open System
open System.Diagnostics
open System.Buffers.Binary
open Tbt.Codec
open Tbt.Crypto
open Tbt.Session

let size = 1344
let iterations = 20000

let measure name (work: int -> uint64) =
    let mutable checksum = 0UL
    for i = 0 to 999 do checksum <- checksum ^^^ work i
    let before = GC.GetAllocatedBytesForCurrentThread()
    let start = Stopwatch.GetTimestamp()
    for i = 1000 to iterations + 999 do checksum <- checksum ^^^ work i
    let elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds
    let allocated = GC.GetAllocatedBytesForCurrentThread() - before
    printfn "%s ops=%d ns/op=%.1f bytes/op=%.3f checksum=%016x" name iterations (elapsed * 1e9 / float iterations) (float allocated / float iterations) checksum

let crypto rounds mode =
    let key = Array.init 32 (fun i -> byte i)
    let nonce = Array.zeroCreate<byte> 12
    let plain = Array.init size (fun i -> byte (i % 251))
    let cipher = Array.zeroCreate<byte> size
    let output = Array.zeroCreate<byte> size
    let tag = Array.zeroCreate<byte> 16
    let aad = Array.init 18 byte
    let aead = ChaCha20Poly1305Aead(ReadOnlySpan key, doubleRounds = rounds)
    let badTag = Array.zeroCreate<byte> 16
    aead.Encrypt(ReadOnlySpan nonce, ReadOnlySpan plain, Span cipher, Span tag, ReadOnlySpan aad)
    tag.CopyTo(badTag, 0)
    badTag.[0] <- badTag.[0] ^^^ 1uy
    let work i =
        match mode with
        | "combined" ->
            BinaryPrimitives.WriteUInt64BigEndian(Span(nonce, 4, 8), uint64 i)
            aead.Encrypt(ReadOnlySpan nonce, ReadOnlySpan plain, Span cipher, Span tag, ReadOnlySpan aad)
            if not (aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan cipher, ReadOnlySpan tag, Span output, ReadOnlySpan aad)) then failwith "authentication failed"
            if output.[i % size] <> plain.[i % size] then failwith "plaintext mismatch"
            uint64 tag.[i % 16] + uint64 output.[i % size]
        | "seal" ->
            BinaryPrimitives.WriteUInt64BigEndian(Span(nonce, 4, 8), uint64 i)
            aead.Encrypt(ReadOnlySpan nonce, ReadOnlySpan plain, Span cipher, Span tag, ReadOnlySpan aad)
            uint64 tag.[i % 16] + uint64 cipher.[i % size]
        | "open" ->
            if not (aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan cipher, ReadOnlySpan tag, Span output, ReadOnlySpan aad)) then failwith "authentication failed"
            if output.[i % size] <> plain.[i % size] then failwith "plaintext mismatch"
            uint64 output.[i % size]
        | "invalid" ->
            if aead.TryDecrypt(ReadOnlySpan nonce, ReadOnlySpan cipher, ReadOnlySpan badTag, Span output, ReadOnlySpan aad) then failwith "invalid tag accepted"
            if output.[i % size] <> 0uy then failwith "invalid tag changed output"
            uint64 output.[i % size]
        | _ -> failwith "invalid crypto mode"
    measure (sprintf "chacha%d-%s" (rounds * 2) mode) work
    if mode = "open" && not (output.AsSpan().SequenceEqual(plain.AsSpan())) then failwith "full plaintext mismatch"
    if mode = "invalid" && Array.exists ((<>) 0uy) output then failwith "invalid tag changed output"
    aead.Wipe()

let parity () =
    let store = WindowTxStore(size, 1)
    let source = Array.init size (fun i -> byte (i % 251))
    let dst = Array.zeroCreate<byte> size
    let mutable step = 0UL
    let mutable index = 0
    let reset () =
        for s = 0 to 3 do
            for slot = 0 to 15 do
                source.[0] <- byte (s * 16 + slot)
                if not (store.TryWrite(step + uint64 s, slot, ReadOnlySpan source)) then failwith "source write failed"
            if not (store.SealStep(step + uint64 s, 16)) then failwith "step seal failed"
    reset ()
    let work i =
        if index = 48 then
            step <- step + 4UL
            store.ReleaseThrough(step, true)
            reset ()
            index <- 0
        let result = store.TryRenderParity(step / 4UL, index, Span dst)
        if result.IsNone then failwith "parity render failed"
        index <- index + 1
        uint64 dst.[i % size]
    measure "window-parity-with-window-refill" work

let decode () =
    let decoder = WindowCodec.Decoder(64, size, 16L <<< 20)
    let source = Array.init size (fun i -> byte (i % 251))
    let mutable index = 0
    let work i =
        if index = 64 then
            decoder.Release()
            index <- 0
        match decoder.TryAdd(1UL <<< index, ReadOnlySpan source) with
        | WindowCodec.AddOutcome.Innovative -> ()
        | _ -> failwith "systematic decode failed"
        let found = decoder.Source(index)
        if found.IsEmpty || found.[i % size] <> source.[i % size] then failwith "decoded source mismatch"
        index <- index + 1
        uint64 found.[i % size]
    measure "window-systematic-decode-with-release" work

let openStep () =
    let encoder = WindowStepEncoder(size, 16)
    let source = Array.init size (fun i -> byte (i % 251))
    let mutable step = 0UL
    let work i =
        if step > 0UL && step % 4UL = 0UL then encoder.Release(step)
        let used = if i % 2 = 0 then 16 else 3
        for slot = 0 to used - 1 do
            let mutable dst = Span<byte>.Empty
            if not (encoder.TryGetFillSlot(slot, &dst)) then failwith "fill slot unavailable"
            ReadOnlySpan<byte>(source).CopyTo(dst)
        let sealedStep = encoder.Seal(used)
        let result = encoder.Source(sealedStep, used - 1)
        if result.IsEmpty || result.[i % size] <> source.[i % size] then failwith "source mismatch"
        step <- step + 1UL
        uint64 result.[i % size]
    measure "window-open-step-seal-release" work

[<EntryPoint>]
let main args =
    match args with
    | [| "chacha8" |] -> crypto 4 "combined"; 0
    | [| "chacha20" |] -> crypto 10 "combined"; 0
    | [| "chacha8"; mode |] -> crypto 4 mode; 0
    | [| "chacha20"; mode |] -> crypto 10 mode; 0
    | [| "openstep" |] -> openStep (); 0
    | [| "parity" |] -> parity (); 0
    | [| "decode" |] -> decode (); 0
    | _ ->
        eprintfn "usage: Tbt.Perf <chacha8|chacha20> <seal|open|invalid> | <openstep|parity|decode>"
        2
