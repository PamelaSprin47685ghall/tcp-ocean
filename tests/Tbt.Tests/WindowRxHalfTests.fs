module Tbt.Tests.WindowRxHalfIntegrationTests

open System
open System.Collections.Generic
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

let private setupWithCapacity capacity =
    let key = Array.init 32 byte
    let send, recv = KeyTable(), KeyTable()
    send.Install(0u, ReadOnlySpan key, 0UL)
    recv.Install(0u, ReadOnlySpan key, 0UL)
    let sealer = CellSealer(Direction.Up, 1024, send, NoHeaderMask())
    let opener = CellOpener(Direction.Up, 1024, recv, NoHeaderMask())
    let clock = Clock()
    let enc = WindowStepEncoder(1024, 16)
    let tx = TxHalf(Direction.Up, 1024, CodeField.Gf2, enc :> ICodecEncoder, sealer, 0.5, false, 0.0, 1.0, 0.0, 1.0, 64, 4, 128, clock, useWindowCodec = true)
    tx.InitialGrant 16UL
    let wd = WindowSnapshotDecoder(1024, 4, 1L <<< 20)
    let rx = RxHalf(1024, opener, capacity, 4, wd)
    let received = ResizeArray<byte>()
    let port =
        { new IFlowPort with
            member _.Open(_, _) = ()
            member _.Write(_, data) =
                for b in data do received.Add b
                data.Length
            member _.Finish _ = ()
            member _.Reset _ = ()
            member _.Close _ = ()
            member _.Credit _ = () }
    let flows = FlowTable(port, rx :> ISourceStore, Action<uint64,int>(fun t d -> rx.StepUndelivered(t,d)), CreditPolicy.defaults)
    rx.Attach flows
    tx, rx, wd, flows, received

let private setup () = setupWithCapacity 16

/// Time of the first hole NACK, in whole ms, after steps 0 and 1 are both seen but step 0
/// is missing slots 1..3. The clock is walked forward one ms at a time so the observed
/// instant is the gap tracker's reorder tolerance, not a sampling artefact.
let private firstHoleNackMs (minRttNs: int64) =
    let _, rx, _, _, _ = setup ()
    rx.SetMinRttNs minRttNs
    let start = 1_000_000_000L
    let payload = Array.zeroCreate<byte> 1024
    rx.OnCoded(WindowBridge.sourceMeta 0UL 0 4, ReadOnlySpan payload, 0us, start)
    rx.OnCoded(WindowBridge.sourceMeta 1UL 0 4, ReadOnlySpan payload, 0us, start)
    let mutable first = -1L
    let mutable ms = 0L
    while first < 0L && ms <= 1500L do
        let mutable span, deficit = 0, 0
        if rx.TryNack(start + ms * 1_000_000L, &span, &deficit) then first <- ms
        ms <- ms + 1L
    first

[<Fact>]
let ``injected minRtt widens the hole reorder tolerance`` () =
    // Without a sample the tolerance floor is 90 ms; a 600 ms carrier raises it to
    // 0.5 * 600 = 300 ms, so the first NACK must arrive strictly later.
    let floorTol = firstHoleNackMs 0L
    let carrierTol = firstHoleNackMs 600_000_000L
    Assert.True(floorTol >= 0L)
    Assert.True(carrierTol >= 0L)
    Assert.True(
        carrierTol > floorTol,
        sprintf "a 600 ms carrier must NACK later than the 90 ms floor: floor=%dms carrier=%dms" floorTol carrierTol)

[<Fact>]
let ``an oversized minRtt sample saturates at the deadline ceiling`` () =
    // The transmit half reports Int64.MaxValue before its first clean sample. That value
    // must saturate to the 800 ms ceiling (whose 1.5x product is exactly the 1.2 s erasure
    // cap) rather than overflow 3 * minRttNs, and it must behave exactly like 800 ms.
    let sentinel = firstHoleNackMs Int64.MaxValue
    let saturated = firstHoleNackMs 800_000_000L
    Assert.Equal(saturated, sentinel)
    Assert.True(
        sentinel >= 0L && sentinel <= 1200L,
        sprintf "reorder tolerance must stay inside the 1.2 s ceiling: %dms" sentinel)

let private append (tx: TxHalf) (offset: int) (flags: StreamFlags) value =
    let mutable dst = Span<byte>.Empty
    Assert.True(tx.TryBeginSource(&dst))
    dst.[Layout.EnvelopeLength] <- value
    tx.CommitSource({ RealLength = 1; FlowSlot = 1uy; Flags = flags; FlowGeneration = 1u; StreamOffset = uint64 offset }, false) |> ignore

[<Fact>]
let ``encrypted window flow recovers an entirely lost step through nack`` () =
    let tx, rx, _, flows, received = setup ()
    append tx 0 StreamFlags.Open 11uy
    tx.Flush()
    for i = 0 to 15 do append tx (i + 1) StreamFlags.None (byte (20 + i))
    append tx 17 StreamFlags.None 77uy
    tx.Flush()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let mutable now = 1_000_000_000L
    let mutable dropped = 0
    let deliver dropStep =
        Assert.True(tx.TryRenderNext(Span frame, 0us, rx.AckStepLo, rx.Grant, 0us))
        match rx.Open(Span frame, 0us) with
        | ValueSome m ->
            if dropStep && m.Type = CellType.Data && m.StepId = 1UL then dropped <- dropped + 1
            // Isolate the NACK/DATA fallback: proactive parity could otherwise
            // recover the lost step before the receiver requests any repair.
            elif dropStep && m.Type = CellType.Parity then ()
            else rx.OnCoded(m, ReadOnlySpan(frame, Layout.SymbolOffset, 1024), 0us, now)
        | ValueNone -> failwith "authenticated frame rejected"
        now <- now + 1_000_000L
    while tx.HasCandidate do deliver true
    Assert.Equal(16, dropped)
    let mutable span, deficit = 0, 0
    // The reorder tolerance is now the erasure deadline (>= 90 ms floor), not the old fixed
    // 5 ms: a hole younger than that deadline is reorder noise. Wait past the floor.
    now <- now + 95_000_000L
    Assert.True(rx.TryNack(now, &span, &deficit), "whole-step loss must request repair")
    tx.OnNack(rx.AckStepLo, span, deficit, 0UL)
    let mutable count = 0
    while tx.HasCandidate && count < 256 do
        deliver false
        count <- count + 1
    flows.Pump 1
    let expected = Array.concat [| [|11uy|]; [|for i in 0..15 -> byte (20+i)|]; [|77uy|] |]
    Assert.Equal<byte[]>(expected, received.ToArray())

[<Fact>]
let ``reorder tolerance tracks the erasure deadline through rxhalf wiring`` () =
    // Locks the deadlineNs -> reorderTolNs -> SetReorderTolerance wiring: the gap tracker's
    // reorder tolerance must equal the erasure deadline (>= 90 ms floor), not the historical
    // fixed 25 ms cap. Every delivered cell shares one timestamp, so spread = 0, the deadline
    // sits exactly on its 90 ms floor, and the hole age equals the probe offset exactly (the
    // predecessor advances the clock per frame, which would make the age depend on frame count).
    let tx, rx, _, _, _ = setup ()
    append tx 0 StreamFlags.Open 11uy
    tx.Flush()
    for i = 0 to 15 do append tx (i + 1) StreamFlags.None (byte (20 + i))
    append tx 17 StreamFlags.None 77uy
    tx.Flush()
    let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
    let t0 = 1_000_000_000L
    let deliver () =
        Assert.True(tx.TryRenderNext(Span frame, 0us, rx.AckStepLo, rx.Grant, 0us))
        match rx.Open(Span frame, 0us) with
        | ValueSome m ->
            // Drop the whole of step 1 (data and parity) so a hole remains; everything else
            // arrives at t0.
            if m.Type = CellType.Data && m.StepId = 1UL then ()
            elif m.Type = CellType.Parity then ()
            else rx.OnCoded(m, ReadOnlySpan(frame, Layout.SymbolOffset, 1024), 0us, t0)
        | ValueNone -> failwith "authenticated frame rejected"
    while tx.HasCandidate do deliver ()
    let mutable span, deficit = 0, 0
    // 40 ms is above the old 25 ms cap but below the 90 ms erasure-deadline floor: the old
    // wiring would NACK here, the deadline-wired one treats the hole as reorder noise.
    Assert.False(rx.TryNack(t0 + 40_000_000L, &span, &deficit),
        "a hole younger than the erasure deadline floor must not raise loss evidence")
    // Past the deadline floor the hole is loss evidence again (and the clamp is honoured).
    Assert.True(rx.TryNack(t0 + 95_000_000L, &span, &deficit),
        "a hole past the erasure deadline must request repair")

[<Fact>]
let ``rejected authenticated window metadata cannot change progress or erasure`` () =
    let _, rx, wd, _, received = setup ()
    let payload = Array.zeroCreate<byte> 1024
    SourceEnvelope.write { RealLength = 1; FlowSlot = 1uy; Flags = StreamFlags.Open; FlowGeneration = 1u; StreamOffset = 0UL } (Span payload)
    payload.[Layout.EnvelopeLength] <- 23uy
    let data = WindowBridge.sourceMeta 0UL 0 1
    // OnCoded is called after authentication by the production carrier.
    rx.OnCoded(data, ReadOnlySpan payload, 0us, 1_000_000_000L)
    let before = received.ToArray()
    let ack = rx.AckStepLo
    let erasure = rx.ErasureQ16
    let conflicts = wd.Conflicts
    rx.OnCoded({ data with StepUsed = 2uy }, ReadOnlySpan payload, 0us, 1_001_000_000L)
    rx.OnCoded({ data with StepId = 100UL }, ReadOnlySpan payload, 0us, 1_002_000_000L)
    let struct (parity, _) = WindowBridge.snapshotParity 1UL 0 [| 1 |]
    rx.OnCoded({ parity with KHist = parity.KHist ||| 0x800000u }, ReadOnlySpan payload, 0us, 1_003_000_000L)
    Assert.Equal<byte[]>(before, received.ToArray())
    Assert.Equal(ack, rx.AckStepLo)
    Assert.Equal(erasure, rx.ErasureQ16)
    Assert.True(wd.Conflicts > conflicts)

[<Fact>]
let ``entirely lost step recovered by parity contributes to deadline erasure`` () =
    let _, rx, wd, _, received = setup ()
    let enc = WindowStepEncoder(1024, 16)
    for slot = 0 to 15 do
        let mutable dst = Span<byte>.Empty
        Assert.True(enc.TryGetFillSlot(slot, &dst))
        let flags = if slot = 0 then StreamFlags.Open else StreamFlags.None
        SourceEnvelope.write { RealLength = 1; FlowSlot = 1uy; Flags = flags; FlowGeneration = 1u; StreamOffset = uint64 slot } dst
        dst.[Layout.EnvelopeLength] <- byte slot
    enc.Seal 16 |> ignore
    let metaApi = enc :> IWindowEncoderMeta
    let symbol = Array.zeroCreate<byte> 1024
    let mutable meta = Unchecked.defaultof<Meta>
    // All DATA was lost; use independent parity snapshots only.
    for parity = 0 to 47 do
        Assert.True(metaApi.TryRenderWindowParity(0UL, parity, Span symbol, &meta))
        rx.OnCoded(meta, ReadOnlySpan symbol, 0us, 1_000_000_000L + int64 parity * 1_000_000L)
        metaApi.CommitParityIndex 0UL
    rx.Service 1_400_000_000L
    Assert.True(rx.Counters.Recovered > 0L)
    Assert.True(rx.ErasureQ16 > 0us, "recovered sources must contribute to deadline erasure")
    Assert.True(wd.PublishedLimit > 0UL)
    Assert.True(received.Count > 0)

[<Fact>]
let ``erasure feedback tracks new cells and window expiry without changing delivery`` () =
    let _, rx, _, flows, received = setup ()
    let payload = Array.zeroCreate<byte> 1024
    let feed step slot at =
        let offset = step * 4 + slot
        let flags = if offset = 0 then StreamFlags.Open else StreamFlags.None
        SourceEnvelope.write
            { RealLength = 1; FlowSlot = 1uy; Flags = flags; FlowGeneration = 1u; StreamOffset = uint64 offset }
            (Span payload)
        payload.[Layout.EnvelopeLength] <- byte offset
        let meta = WindowBridge.sourceMeta (uint64 step) slot 4
        rx.OnCoded(meta, ReadOnlySpan payload, 0us, at)
    // Nineteen on-time cells occupy ordinal 10; the twentieth is late in ordinal 20.
    for step in 0 .. 3 do
        for slot in 0 .. 3 do feed step slot 100_000_000L
    for slot in 0 .. 2 do feed 4 slot 101_000_000L
    Assert.Equal(0us, rx.ErasureQ16)
    Assert.Equal(0us, rx.ErasureQ16)
    feed 4 3 202_000_000L
    Assert.Equal(uint16 (65536 / 20), rx.ErasureQ16)
    Assert.Equal(uint16 (65536 / 20), rx.ErasureQ16)
    // Add twelve clean cells without leaving the same 10 ms window or exceeding decoder capacity.
    for step in 5 .. 7 do
        for slot in 0 .. 3 do feed step slot 203_000_000L
    Assert.Equal(uint16 (65536 / 32), rx.ErasureQ16)
    Assert.Equal(uint16 (65536 / 32), rx.ErasureQ16)
    flows.Pump 1
    Assert.Equal<byte[]>([| for i in 0 .. 31 -> byte i |], received.ToArray())
    // A 64-window horizon includes ordinal 10 at 739 ms, but not at 740 ms.
    rx.Service 739_000_000L
    Assert.Equal(uint16 (65536 / 32), rx.ErasureQ16)
    rx.Service 740_000_000L
    // Thirteen recent samples blend with the zero permanent-loss estimate over 16.
    Assert.Equal(uint16 (65536 / 16), rx.ErasureQ16)
    Assert.Equal(uint16 (65536 / 16), rx.ErasureQ16)
    rx.Service 840_000_000L
    Assert.Equal(0us, rx.ErasureQ16)

[<Fact>]
let ``a late duplicate cannot make a different timely source look erased`` () =
    let run duplicate =
        let _, rx, wd, flows, received = setup ()
        let keys = KeyTable()
        keys.Install(0u, ReadOnlySpan(Array.init 32 byte), 0UL)
        let sealer = CellSealer(Direction.Up, 1024, keys, NoHeaderMask())
        let mutable counter = 0UL
        let send step slot at =
            let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
            let offset = step * 4 + slot
            let flags = if offset = 0 then StreamFlags.Open else StreamFlags.None
            FrameMath.writeChunkHeader 1024 (Span frame)
            Meta.write (WindowBridge.sourceMeta (uint64 step) slot 4) (Span(frame, Layout.MetaOffset, Layout.MetaLength))
            SourceEnvelope.write
                { RealLength = 1; FlowSlot = 1uy; Flags = flags; FlowGeneration = 1u; StreamOffset = uint64 offset }
                (Span(frame, Layout.SymbolOffset, 1024))
            frame.[Layout.SymbolOffset + Layout.EnvelopeLength] <- byte offset
            frame.[frame.Length - 2] <- 13uy
            frame.[frame.Length - 1] <- 10uy
            sealer.Seal(Span frame, counter, 0us)
            counter <- counter + 1UL
            match rx.Open(Span frame, 0us) with
            | ValueSome meta -> rx.OnCoded(meta, ReadOnlySpan(frame, Layout.SymbolOffset, 1024), 0us, at)
            | ValueNone -> failwith "authenticated frame rejected"
        let start = 1_000_000_000L
        send 0 0 start
        send 0 1 start
        // Keep step zero open, and teach the deadline from other complete steps.
        for step in 1 .. 7 do
            for slot in 0 .. 2 do send step slot (start + 70_000_000L)
        for step in 1 .. 3 do send step 3 (start + 95_000_000L)
        Assert.True(wd.PublishedLimit > 7UL)
        Assert.Equal(ValueSome 0xCus, wd.Missing 0UL)
        if duplicate then
            let cells = rx.Counters.Cells
            let conflicts = wd.Conflicts
            // Same plaintext, independently sealed under the next nonce, while its window is live.
            send 0 0 (start + 100_000_000L)
            Assert.Equal(cells + 1L, rx.Counters.Cells)
            Assert.Equal(conflicts, wd.Conflicts)
            Assert.Equal(ValueSome 0xCus, wd.Missing 0UL)
        for step in 4 .. 7 do send step 3 (start + 101_000_000L)
        // The clean steps above widened the learned deadline beyond 102 ms.
        send 0 2 (start + 102_000_000L)
        send 0 3 (start + 102_000_000L)
        flows.Pump 1
        Assert.Equal<byte[]>([| for i in 0 .. 31 -> byte i |], received.ToArray())
        rx.Counters.ErasureLateClock, rx.Counters.TimelyDue, rx.ErasureQ16, rx.ErasureP95Q16
    let baseline = run false
    let withDuplicate = run true
    Assert.Equal(0L, let late, _, _, _ = baseline in late)
    Assert.Equal(baseline, withDuplicate)

[<Fact>]
let ``an authenticated original arriving after window retirement vindicates only its own recovered source`` () =
    // The last source is reconstructed by real parity. Completing all four steps releases the
    // window before the original DATA arrives; the sender still has the exact source bytes.
    let run arrival =
        let _, rx, wd, flows, received = setup ()
        let enc = WindowStepEncoder(1024, 16)
        for step in 0 .. 3 do
            for slot in 0 .. 3 do
                let mutable dst = Span<byte>.Empty
                Assert.True(enc.TryGetFillSlot(slot, &dst))
                let offset = step * 4 + slot
                let flags = if offset = 0 then StreamFlags.Open else StreamFlags.None
                SourceEnvelope.write
                    { RealLength = 1; FlowSlot = 1uy; Flags = flags; FlowGeneration = 1u; StreamOffset = uint64 offset }
                    dst
                dst.[Layout.EnvelopeLength] <- byte offset
            Assert.Equal(uint64 step, enc.Seal 4)

        let keys = KeyTable()
        keys.Install(0u, ReadOnlySpan(Array.init 32 byte), 0UL)
        let sealer = CellSealer(Direction.Up, 1024, keys, NoHeaderMask())
        let mutable counter = 0UL
        let send (meta: Meta) (symbol: byte[]) at =
            let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
            FrameMath.writeChunkHeader 1024 (Span frame)
            Meta.write meta (Span(frame, Layout.MetaOffset, Layout.MetaLength))
            ReadOnlySpan(symbol).CopyTo(Span(frame, Layout.SymbolOffset, 1024))
            frame.[frame.Length - 2] <- 13uy
            frame.[frame.Length - 1] <- 10uy
            sealer.Seal(Span frame, counter, 0us)
            counter <- counter + 1UL
            match rx.Open(Span frame, 0us) with
            | ValueSome opened -> rx.OnCoded(opened, ReadOnlySpan(frame, Layout.SymbolOffset, 1024), 0us, at)
            | ValueNone -> failwith "authenticated frame rejected"

        let start = 1_000_000_000L
        for step in 0 .. 3 do
            for slot in 0 .. 3 do
                if step <> 3 || slot <> 3 then
                    send (WindowBridge.sourceMeta (uint64 step) slot 4) (enc.Source(uint64 step, slot).ToArray()) start
        let original = enc.Source(3UL, 3).ToArray()
        let api = enc :> IWindowEncoderMeta
        let mutable p = 0
        while rx.Counters.Recovered = 0L && p < 48 do
            let symbol = Array.zeroCreate<byte> 1024
            let mutable meta = Unchecked.defaultof<Meta>
            Assert.True(api.TryRenderWindowParity(0UL, p, Span symbol, &meta))
            send meta symbol (start + 1_000_000L)
            api.CommitParityIndex 0UL
            p <- p + 1
        flows.Pump 1
        Assert.Equal(1L, rx.Counters.Recovered)
        Assert.Equal(1L, rx.Counters.ErasureRecovered)
        Assert.Equal(16L, rx.Counters.TimelyDue)
        Assert.Equal(4UL, wd.CustodyFrontier)
        Assert.Equal(0, wd.ActiveWindows)
        Assert.False(wd.WasRecovered(3UL, 3))
        let expected = [| for i in 0 .. 15 -> byte i |]
        Assert.Equal<byte[]>(expected, received.ToArray())

        match arrival with
        | 1 -> send (WindowBridge.sourceMeta 3UL 3 4) original (start + 50_000_000L)
        | 2 -> send (WindowBridge.sourceMeta 3UL 3 4) original (start + 200_000_000L)
        | 3 ->
            let other = Array.copy original
            other.[Layout.EnvelopeLength] <- 99uy
            send (WindowBridge.sourceMeta 3UL 3 4) other (start + 50_000_000L)
        | _ -> ()
        rx.Service(start + 300_000_000L)
        flows.Pump 1
        Assert.Equal<byte[]>(expected, received.ToArray())
        rx.Counters.ErasureCancelled, rx.Counters.RebuildSettledDue, rx.Counters.RebuildSettledMissing

    // The same independently authenticated source before its deadline removes one missing
    // observation, not its denominator. A different payload or late original must not do so.
    Assert.Equal((0L, 1L, 1L), run 0)
    Assert.Equal((1L, 1L, 0L), run 1)
    Assert.Equal((0L, 1L, 1L), run 2)
    Assert.Equal((0L, 1L, 1L), run 3)

[<Fact>]
let ``retired recovered slots are vindicated independently`` () =
    let run arrival =
        let _, rx, wd, flows, received = setup ()
        let enc = WindowStepEncoder(1024, 16)
        for step in 0 .. 3 do
            for slot in 0 .. 3 do
                let mutable dst = Span<byte>.Empty
                Assert.True(enc.TryGetFillSlot(slot, &dst))
                let offset = step * 4 + slot
                let flags = if offset = 0 then StreamFlags.Open else StreamFlags.None
                SourceEnvelope.write
                    { RealLength = 1; FlowSlot = 1uy; Flags = flags; FlowGeneration = 1u; StreamOffset = uint64 offset }
                    dst
                dst.[Layout.EnvelopeLength] <- byte offset
            Assert.Equal(uint64 step, enc.Seal 4)
        let keys = KeyTable()
        keys.Install(0u, ReadOnlySpan(Array.init 32 byte), 0UL)
        let sealer = CellSealer(Direction.Up, 1024, keys, NoHeaderMask())
        let mutable counter = 0UL
        let send (meta: Meta) (symbol: byte[]) at =
            let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
            FrameMath.writeChunkHeader 1024 (Span frame)
            Meta.write meta (Span(frame, Layout.MetaOffset, Layout.MetaLength))
            ReadOnlySpan(symbol).CopyTo(Span(frame, Layout.SymbolOffset, 1024))
            frame.[frame.Length - 2] <- 13uy
            frame.[frame.Length - 1] <- 10uy
            sealer.Seal(Span frame, counter, 0us)
            counter <- counter + 1UL
            match rx.Open(Span frame, 0us) with
            | ValueSome opened -> rx.OnCoded(opened, ReadOnlySpan(frame, Layout.SymbolOffset, 1024), 0us, at)
            | ValueNone -> failwith "authenticated frame rejected"
        let start = 1_000_000_000L
        for step in 0 .. 3 do
            for slot in 0 .. 3 do
                if step <> 3 || slot < 2 then
                    send (WindowBridge.sourceMeta (uint64 step) slot 4) (enc.Source(uint64 step, slot).ToArray()) start
        let first = enc.Source(3UL, 2).ToArray()
        let second = enc.Source(3UL, 3).ToArray()
        let api = enc :> IWindowEncoderMeta
        let mutable p = 0
        while rx.Counters.Recovered < 2L && p < 48 do
            let symbol = Array.zeroCreate<byte> 1024
            let mutable meta = Unchecked.defaultof<Meta>
            Assert.True(api.TryRenderWindowParity(0UL, p, Span symbol, &meta))
            send meta symbol (start + 1_000_000L)
            api.CommitParityIndex 0UL
            p <- p + 1
        flows.Pump 1
        Assert.Equal(2L, rx.Counters.Recovered)
        Assert.Equal(2L, rx.Counters.ErasureRecovered)
        Assert.Equal(16L, rx.Counters.TimelyDue)
        Assert.Equal(4UL, wd.CustodyFrontier)
        Assert.Equal(0, wd.ActiveWindows)
        let expected = [| for i in 0 .. 15 -> byte i |]
        Assert.Equal<byte[]>(expected, received.ToArray())
        if arrival > 0 then
            send (WindowBridge.sourceMeta 3UL 2 4) first (start + 50_000_000L)
            // A fresh AEAD counter authenticates the duplicate, not a second source.
            send (WindowBridge.sourceMeta 3UL 2 4) first (start + 51_000_000L)
            let wrong = Array.copy second
            wrong.[Layout.EnvelopeLength] <- 99uy
            send (WindowBridge.sourceMeta 3UL 3 4) wrong (start + 52_000_000L)
            if arrival = 2 then
                send (WindowBridge.sourceMeta 3UL 3 4) second (start + 53_000_000L)
        rx.Service(start + 300_000_000L)
        flows.Pump 1
        Assert.Equal<byte[]>(expected, received.ToArray())
        rx.Counters.ErasureCancelled, rx.Counters.RebuildSettledDue, rx.Counters.RebuildSettledMissing
    Assert.Equal((0L, 2L, 2L), run 0)
    Assert.Equal((1L, 2L, 1L), run 1)
    Assert.Equal((2L, 2L, 0L), run 2)

[<Fact>]
let ``idle settlement turns preserve recovered source deadlines and cancellation across ring wrap`` () =
    let run idleTurns cancel =
        // 67 is deliberately not divisible by the 64-slot settlement quantum.
        let _, rx, _, flows, received = setupWithCapacity 67
        let start = 1_000_000_000L
        for _ in 1 .. idleTurns do rx.Service(start - 1L)
        let enc = WindowStepEncoder(1024, 16)
        for step in 0 .. 3 do
            for slot in 0 .. 3 do
                let mutable dst = Span<byte>.Empty
                Assert.True(enc.TryGetFillSlot(slot, &dst))
                let offset = step * 4 + slot
                let flags = if offset = 0 then StreamFlags.Open else StreamFlags.None
                SourceEnvelope.write
                    { RealLength = 1; FlowSlot = 1uy; Flags = flags; FlowGeneration = 1u; StreamOffset = uint64 offset } dst
                dst.[Layout.EnvelopeLength] <- byte offset
            Assert.Equal(uint64 step, enc.Seal 4)
        let keys = KeyTable()
        keys.Install(0u, ReadOnlySpan(Array.init 32 byte), 0UL)
        let sealer = CellSealer(Direction.Up, 1024, keys, NoHeaderMask())
        let mutable counter = 0UL
        let send (meta: Meta) (symbol: byte[]) at =
            let frame = Array.zeroCreate<byte> (Layout.frameLength 1024)
            FrameMath.writeChunkHeader 1024 (Span frame)
            Meta.write meta (Span(frame, Layout.MetaOffset, Layout.MetaLength))
            ReadOnlySpan(symbol).CopyTo(Span(frame, Layout.SymbolOffset, 1024))
            frame.[frame.Length - 2] <- 13uy
            frame.[frame.Length - 1] <- 10uy
            sealer.Seal(Span frame, counter, 0us)
            counter <- counter + 1UL
            match rx.Open(Span frame, 0us) with
            | ValueSome opened -> rx.OnCoded(opened, ReadOnlySpan(frame, Layout.SymbolOffset, 1024), 0us, at)
            | ValueNone -> failwith "authenticated frame rejected"
        for step in 0 .. 3 do
            for slot in 0 .. 3 do
                if step <> 3 || slot < 2 then
                    send (WindowBridge.sourceMeta (uint64 step) slot 4) (enc.Source(uint64 step, slot).ToArray()) start
        let api = enc :> IWindowEncoderMeta
        let mutable p = 0
        while rx.Counters.Recovered < 2L && p < 48 do
            let symbol = Array.zeroCreate<byte> 1024
            let mutable meta = Unchecked.defaultof<Meta>
            Assert.True(api.TryRenderWindowParity(0UL, p, Span symbol, &meta))
            send meta symbol (start + 1_000_000L)
            api.CommitParityIndex 0UL
            p <- p + 1
        Assert.Equal(2L, rx.Counters.Recovered)
        if cancel then
            send (WindowBridge.sourceMeta 3UL 2 4) (enc.Source(3UL, 2).ToArray()) (start + 50_000_000L)
        // A backwards clock sample cannot settle an entry early. The initial spread is zero,
        // so this step's deadline is exactly 90 ms after its first source.
        rx.Service(start + 89_000_000L)
        rx.Service(start + 10_000_000L)
        for _ in 1 .. 67 do rx.Service(start + 90_000_000L)
        Assert.Equal(0L, rx.Counters.RebuildSettledDue)
        for _ in 1 .. 67 do rx.Service(start + 90_000_001L)
        Assert.Equal(2L, rx.Counters.RebuildSettledDue)
        Assert.Equal((if cancel then 1L else 2L), rx.Counters.RebuildSettledMissing)
        Assert.Equal((if cancel then 1L else 0L), rx.Counters.ErasureCancelled)
        flows.Pump 1
        Assert.Equal<byte[]>([| for i in 0 .. 15 -> byte i |], received.ToArray())
        rx.Counters.RebuildSettledDue, rx.Counters.RebuildSettledMissing,
        rx.Counters.ErasureCancelled, rx.ErasureQ16, rx.ErasureP95Q16
    for cancel in [ false; true ] do
        let baseline = run 0 cancel
        Assert.Equal(baseline, run 1 cancel)
        Assert.Equal(baseline, run 68 cancel)
        Assert.Equal(baseline, run 137 cancel)

[<Fact>]
let ``heartbeat makes an entirely unseen step eligible for repair`` () =
    let _, rx, _, _, _ = setup ()
    rx.OnHeartbeat 0UL
    let mutable span, deficit = 0, 0
    Assert.True(rx.TryNack(1_000_000_000L, &span, &deficit))
    Assert.True(span > 0)
    Assert.True(deficit > 0)
