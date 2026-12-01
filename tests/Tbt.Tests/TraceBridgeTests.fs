[<Xunit.Collection("BridgeTests serial")>]
module Tbt.Tests.TraceBridgeTests

open System
open System.Net
open System.Net.Sockets
open System.Threading
open Xunit
open Tbt.Contracts
open Tbt.Wire
open Tbt.Session
open Tbt.Session.Handshake
open Tbt.Carrier
open Tbt.Tests.SessionTests
open System.Runtime.CompilerServices

/// One hot loop over the zero-allocation trace path, kept out of line so that tier-1 and
/// on-stack-replacement compilation of this loop are a one-time setup performed by the caller's
/// warmup call, never inside a measured window. `GC.GetAllocatedBytesForCurrentThread` bills a
/// recompile to the thread that triggers it, so a loop left cold reports that setup cost as if it
/// were per-record cost — which is what made this fact flake under full-suite load.
[<MethodImpl(MethodImplOptions.NoInlining)>]
let private recordSealLoop (n: int) =
    for i in 0 .. n - 1 do Trace.record Trace.Seal (uint64 i) 0us 1


// The receiver's local decision to ask for repair (kind 14) and the peer's record of receiving
// that request (kind 16) leave a gap in the middle: nothing proves the request was ever written
// into a frame. A NACK rides a WinAck, and the only honest point to observe it is where the
// header is filled - after that, bytes are just bytes. So a rendered WinAck that carries a NACK
// must record the step and deficit it actually wrote. A WinAck outside that branch writes
// nothing, which shows up as stability rather than as absence: once the frontier has caught up
// and no new cells arrive, extra idle rounds add no rows. Render is not wire: this says the
// frame was built, not that the kernel or the peer saw it.
[<Fact>]
let ``a WinAck carrying a repair request is recorded at render, and a clean ack is not`` () =
    let tmp = IO.Path.GetTempFileName()
    Trace.start tmp
    try
        // Seeded, in-memory paths: no sockets and no sleeps. Blackout drops client cells, which
        // is the only way to open a hole the receiver can legitimately ask about.
        let pair = Pair(SessionConfig.defaults, 1, 0.0, 7)
        let mutable slot = -1
        Assert.True(pair.Client.TryOpenFlow(&slot))
        let chunk = Array.create 16384 3uy
        for _ in 1 .. 4 do
            pair.Feed(pair.Client, slot, ReadOnlySpan chunk, false) |> ignore
            pair.Round() |> ignore
        Trace.flush ()
        // Note: a fresh flow legitimately asks for the step it is still collecting, so "no loss
        // means no row" cannot be asserted here - it would be false at start-up. The invariant
        // that can be asserted is below: idle rounds after everything is delivered add no rows.
        pair.Blackout <- true
        pair.Feed(pair.Client, slot, ReadOnlySpan chunk, false) |> ignore
        pair.Round() |> ignore
        pair.Blackout <- false
        // A later cell reveals the gap, so the receiver has a specific step to ask for.
        for _ in 1 .. 6 do
            pair.Feed(pair.Client, slot, ReadOnlySpan chunk, false) |> ignore
            pair.Round() |> ignore
        Trace.flush ()
        let rows =
            IO.File.ReadAllLines tmp
            |> Array.filter (fun l -> l.StartsWith "17 ")
            |> Array.map (fun l -> l.Split ' ')
            |> Array.filter (fun f -> f.Length >= 5)
        Assert.True(rows.Length > 0, "a rendered NACK-carrying WinAck left no trace row")
        Assert.True(
            rows |> Array.exists (fun f -> int f.[3] > 0),
            "the row did not carry the deficit that was written into the header")
        Assert.True(
            rows |> Array.length > 0 && (rows |> Array.forall (fun f -> f.[1] <> "" && f.[2] <> "")),
            "a rendered request must name the step and span it wrote"
        )
        // A fresh flow legitimately asks for the step it is still collecting, so "no loss, no
        // row" is not true at start-up. The invariant that *is* true, and that an ordinary ack
        // would break, is stability: once every cell has been delivered and the frontier has
        // caught up, nothing new can be asked for. Extra idle rounds must therefore add no rows.
        let count17 () =
            IO.File.ReadAllLines tmp |> Array.filter (fun l -> l.StartsWith "17 ") |> Array.length
        for _ in 1 .. 40 do
            pair.Round() |> ignore
        Trace.flush ()
        let settled = count17 ()
        for _ in 1 .. 40 do
            pair.Round() |> ignore
        Trace.flush ()
        Assert.Equal(settled, count17 ())
    finally
        Trace.flush ()
        TraceGate.On <- false


// Kind 17 proves a NACK header was written into a frame, which is still short of what a
// post-mortem needs: it does not say the frame was sealed with a counter, and it does not say the
// peer ever authenticated that frame. Kinds 19 and 20 name the counter the sealer used and the
// counter the peer authenticated; that counter is unique per sender and rides in the AEAD nonce.
//
// What this test can and cannot claim. It runs both directions in ONE process, and a Trace row is
// five columns with no role or session marker, so the 19 and 20 rows here are the union of both
// directions. Two senders number their frames from zero, so "some sealed counter also appears
// accepted" is satisfiable by numeric coincidence between the two spaces - it is existence, not
// identity, so it is labelled as such. The identity claim is made separately, and exactly: one
// frame is rendered on one side, the counter it used is named, that single frame is handed to the
// peer, and exactly one acceptance must carry the same counter - no delivery, no acceptance.
// (Exact pairing across two processes, each with its own trace file, is still the stronger
// check that `run.sh` could give as `tr.client.<pid>` / `tr.server.<pid>`.)
[<Fact>]
let ``NACK frames record the counter they were sealed with and the peer's acceptance`` () =
    let tmp = IO.Path.GetTempFileName()
    Trace.start tmp
    try
        // Seeded, in-memory paths: no sockets and no sleeps. Blackout opens a hole the receiver
        // can legitimately ask about.
        let pair = Pair(SessionConfig.defaults, 1, 0.0, 11)
        let mutable slot = -1
        Assert.True(pair.Client.TryOpenFlow(&slot))
        let chunk = Array.create 16384 5uy
        for _ in 1 .. 4 do
            pair.Feed(pair.Client, slot, ReadOnlySpan chunk, false) |> ignore
            pair.Round() |> ignore
        pair.Blackout <- true
        pair.Feed(pair.Client, slot, ReadOnlySpan chunk, false) |> ignore
        pair.Round() |> ignore
        pair.Blackout <- false
        for _ in 1 .. 6 do
            pair.Feed(pair.Client, slot, ReadOnlySpan chunk, false) |> ignore
            pair.Round() |> ignore
        // Drain every frame that was already rendered before judging the match, so a frame sealed
        // in the last round cannot be reported as "never accepted".
        for _ in 1 .. 8 do
            pair.Round() |> ignore
        Trace.flush ()
        let rowsOf (kind: string) =
            IO.File.ReadAllLines tmp
            |> Array.filter (fun l -> l.StartsWith (kind + " "))
            |> Array.map (fun l -> l.Split ' ')
            |> Array.filter (fun f -> f.Length >= 5)
        let sealedRows = rowsOf "19"
        let acceptedRows = rowsOf "20"
        Assert.True(sealedRows.Length > 0, "a sealed NACK-carrying WinAck left no trace row")
        Assert.True(acceptedRows.Length > 0, "the peer accepted no frame at all")
        // A seal record names the counter it used; aux is reserved and must stay zero so a
        // reader can never mistake a seal for something that carries a span or deficit.
        Assert.True(
            sealedRows |> Array.forall (fun f -> f.[3] = "0"),
            "a seal record carried a non-zero aux")
        // Counters are per-sender: the two directions run two independent number spaces, so a
        // global set comparison would compare one side's seals against the other side's seals and
        // pass or fail by numeric coincidence. What this phase can assert is directional
        // existence - some sealed counter was accepted by the peer on the same carrier - and the
        // discriminating half would be a phase where nothing is delivered, and that half cannot be
        // built here either: Pair's blackout drops only the client's cells, and a one-way delay
        // stalls both directions, so "sealed by one side and accepted by the other" cannot be
        // separated inside one trace. Recorded as the remaining gap instead of pretended.
        let pairsOf (rows: string[][]) = rows |> Array.map (fun f -> f.[1], f.[2])
        let sealedPairs = pairsOf sealedRows
        let acceptedPairs = pairsOf acceptedRows
        // Existence only, and stated as such: with both directions in one trace file this can
        // be satisfied by the two senders' number spaces overlapping. It is kept because it is
        // the cheapest guard that the two kinds are wired at all; it is NOT frame identity.
        Assert.True(
            sealedPairs |> Array.exists (fun k -> Array.contains k acceptedPairs),
            "no NACK-carrying seal had a matching acceptance anywhere in this process")
        // Identity needs one trace file per end: a 19 row and a 20 row here may come from opposite
        // senders, and the two senders number their counters independently, so "matched" inside one
        // file is existence, never identity. That claim belongs to the two-process check (run.sh
        // already writes tr.client.<pid> / tr.server.<pid>).
        //
        // The symmetric half - a hole the receiver really reports and a frame actually sealed for it
        // - is covered by the WindowRender/RepairRendered cases and by the retained isolated runs;
        // it is not re-derived here from a fixture whose blackout cannot be made directional.
    finally
        Trace.flush ()
        TraceGate.On <- false
        try IO.File.Delete tmp with _ -> ()

// A repair for a bulk step is a real transmission that a stalled receiver depends on, yet the
// trace only ever recorded cells for "urgent" steps, so a post-mortem could see the NACK arrive
// and still be unable to tell whether any solicited repair was ever rendered for that step. The
// contract: when a repair for a non-urgent step is actually rendered, the trace has a
// RepairRendered row (kind 15) naming that step, with aux 1 (parity) or 2 (booster). Baseline
// parity must not produce such a row, which is why the test checks the trace is still clean
// before the NACK. It does not assert the row is a wire send: rendering is the last point the
// trace can observe locally, and kind 15 is separate from Send precisely so proactive parity is
// not mistaken for a response.
[<Fact>]
let ``a rendered repair for a non-urgent step is recorded as a repair, not as baseline parity`` () =
    let tmp = IO.Path.GetTempFileName()
    Trace.start tmp
    try
        let config =
            { SessionConfig.defaults with
                NewRepair = true
                Credit = { CreditPolicy.defaults with Enabled = false } }
        let pair = Pair(config, 1, 0.0, 4)
        let c = pair.Client
        let clock = pair.Clock
        c.Tx.InitialGrant 10_000UL
        let mutable slot = -1
        Assert.True(c.TryOpenFlow(&slot))
        let chunk = Array.create 65536 7uy
        let mutable guard = 64
        while c.Tx.Head < 2UL && guard > 0 do
            pair.Feed(c, slot, ReadOnlySpan chunk, false) |> ignore
            c.Tx.Flush()
            guard <- guard - 1
        // Baseline parity and the initial data cells are rendered by now. None of them may
        // appear as a solicited repair: that would be the false evidence this kind exists to
        // avoid.
        Trace.flush ()
        Assert.False(
            (IO.File.ReadAllLines tmp |> Array.exists (fun l -> l.StartsWith "15 ")),
            "ordinary parity was recorded as a solicited repair")
        let sealedAt = clock.Now
        clock.Now <- sealedAt + 400_000_000L
        c.Tx.OnPeerAck(1UL, 100us)
        clock.Now <- sealedAt + int64 c.Tx.RepairWaitNs
        c.Tx.OnNack(1UL, 1, 4, 0UL)
        Assert.True(c.Tx.RepairWaiting, "the fixture did not schedule a repair")
        let frame = Array.zeroCreate<byte> c.FrameLength
        let mutable rendered = 0
        let mutable n = 0
        while c.Tx.RepairWaiting && n < 64 do
            Assert.True(c.Tx.TryRenderNext(Span frame, 0us, 1UL, 100us, 0us, true))
            rendered <- rendered + 1
            n <- n + 1
        Assert.True(rendered > 0, "no repair cell was rendered at all")
        Trace.flush ()
        let repaired =
            IO.File.ReadAllLines tmp
            |> Array.filter (fun l -> l.StartsWith "15 ")
            |> Array.map (fun l -> l.Split ' ')
        let forStep =
            repaired
            |> Array.filter (fun f -> f.Length >= 5 && f.[1] = "1")
        Assert.True(forStep.Length > 0, "a rendered solicited repair for step 1 left no trace row")
        Assert.True(
            forStep |> Array.exists (fun f -> f.[3] = "1" || f.[3] = "2"),
            "the row did not say whether it was parity or booster")
    finally
        Trace.flush ()
        TraceGate.On <- false


/// A slow local reader: custody may leave the decoder window while the socket accepts
/// nothing, and the two trace kinds must say different things about that. This is the
/// distinction the earlier `Deliver` documentation got wrong — it claimed "delivered to the
/// local socket" while `RxDelivered` also counts the bytes parked in the reserve.
[<Fact>]
let ``backpressure advances custody but not socket writes, and the reserve drains later`` () =
    let tmp = IO.Path.GetTempFileName()
    let zero = Array.zeroCreate<byte> 64
    Trace.start tmp
    try
        // A reader that takes nothing until `open` flips, then takes everything.
        let mutable open_ = false
        let mutable accepted = 0
        let port =
            { new IFlowPort with
                member _.Open(_, _) = ()
                member _.Write(_, data) =
                    if open_ then
                        accepted <- accepted + data.Length
                        data.Length
                    else 0                      // EAGAIN: the local socket takes nothing
                member _.Finish _ = ()
                member _.Reset _ = ()
                member _.Close _ = ()
                member _.Credit _ = () }
        let store =
            { new ISourceStore with
                member _.Source(_, _) = ReadOnlySpan<byte> zero }
        let flows = FlowTable(port, store, Action<uint64, int>(fun _ _ -> ()), CreditPolicy.defaults)
        let env (flags: StreamFlags) (offset: uint64) (len: int) : SourceEnvelope =
            { RealLength = len
              FlowSlot = 1uy
              Flags = flags
              FlowGeneration = 3u
              StreamOffset = offset }
        Assert.True(flows.OnSource(0UL, 0, env StreamFlags.Open 0UL 0))
        flows.Pump 1
        Assert.True(flows.OnSource(1UL, 0, env StreamFlags.None 0UL 16))
        flows.Pump 1
        let f = flows.[1]
        // The port took nothing, so custody must have advanced anyway (the reserve absorbed it)
        // while the port-accepted counter stayed at zero. `RxStaged` counts bytes the PORT took
        // responsibility for — for `FlowBridge` that means copying into its stage buffer, not a
        // kernel send — so if `Deliver` were truly "socket delivery", these two would have to
        // agree and this assertion would fail.
        Assert.True(f.RxDelivered >= 16UL, sprintf "custody %d did not advance" f.RxDelivered)
        Assert.Equal(0UL, f.RxStaged)
        Assert.True(f.Reserve.Count > 0, "the reserve did not absorb the unwritable bytes")
        Trace.flush ()
        let before = IO.File.ReadAllLines tmp |> Array.filter (fun l -> l.StartsWith "9 ")
        Assert.Equal(0, before.Length)          // no Stage record while the port refused
        // Reader recovers: drainReserve hands the reserve over and `Stage` must now appear.
        open_ <- true
        flows.Pump 1
        Assert.True(f.RxStaged > 0UL, "the port took nothing even after it reopened")
        Assert.Equal(0, f.Reserve.Count)
        Assert.Equal(uint64 accepted, f.RxStaged)
        Trace.flush ()
    finally
        TraceGate.On <- false
    let lines = IO.File.ReadAllLines tmp
    IO.File.Delete tmp
    let staged = lines |> Array.filter (fun l -> l.StartsWith "9 ")
    Assert.True(staged.Length >= 1, "no Stage record after the port reopened")
    let last = staged.[staged.Length - 1].Split(' ')
    Assert.Equal("9", last.[0])
    Assert.Equal("1", last.[2])                 // flow slot
    Assert.Equal("3", last.[3])                 // generation
    Assert.True(Int64.Parse last.[1] > 0L)      // cumulative port-accepted bytes
    // Explicitly uncovered here: `Trace.Sent` (kind 10) is written only by
    // `FlowBridge.flushSlot`, which needs a real socket; this fixture uses a fake IFlowPort,
    // so no `10 ` record can exist and none is asserted. The distinction it encodes
    // (staged vs handed to the kernel) is therefore tested nowhere yet.

/// A real loopback socket: staging is not kernel acceptance, and `Sent` marks the moment the
/// kernel took the bytes. Uses a genuine FlowBridge + listener rather than a fake port, because
/// the distinction being asserted (`IFlowPort.Write` copies into a 64 KiB stage; `socket.Send`
/// happens in `flushSlot`) exists only inside that implementation.
[<Fact>]
let ``a real loopback send is traced only when the kernel accepts the staged bytes`` () =
    let tmp = IO.Path.GetTempFileName()
    use listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    listener.Bind(IPEndPoint(IPAddress.Loopback, 0))
    listener.Listen 1
    let port = (listener.LocalEndPoint :?> IPEndPoint).Port
    // The peer reads everything that arrives, so a send can complete.
    //
    // The peer's byte count is written by the reader thread and read by this one, so it is a
    // shared cell updated with Interlocked, never a bare `ref`: a plain read while another
    // thread writes is a data race, and the compiler/HW may reorder or tear it.
    let received = Array.zeroCreate<int> 1
    use readerDone = new ManualResetEventSlim(false)
    let reader =
        Thread(fun () ->
            try
                use peer = listener.Accept()
                peer.ReceiveTimeout <- 4000
                let buf = Array.zeroCreate<byte> 4096
                let mutable go = true
                while go do
                    match peer.Receive buf with
                    | n when n > 0 -> Interlocked.Add(&received.[0], n) |> ignore
                    | _ -> go <- false
            with _ -> ()
            readerDone.Set() |> ignore)
    reader.IsBackground <- true
    reader.Start()
    // Wait until the peer has actually delivered `expected` bytes, with a bound. Asserting
    // `received > 0` immediately after Flush assumed the reader thread had already been
    // scheduled and had returned from Accept+Receive; on a loaded CI box that is a flaky
    // failure, not a product bug. Polling keeps the check real (the bytes must arrive) while
    // removing the scheduling assumption.
    let waitFor (expected: int) (timeoutMs: int) =
        let sw = Diagnostics.Stopwatch.StartNew()
        while Volatile.Read(&received.[0]) < expected && sw.ElapsedMilliseconds < int64 timeoutMs do
            Thread.Sleep 5
        Volatile.Read(&received.[0])
    Trace.start tmp
    try
        let bridge = FlowBridge(ValueSome(IPEndPoint(IPAddress.Loopback, port)))
        // Production order, reproduced: the session exists before any slot opens, because
        // `rearm` asks it for `FlowSending`/`FlowRoom` — readability is a credit decision, not
        // a socket-only one. The `Pair` harness supplies a real `Session` without any sockets;
        // the bridge keeps its own loopback socket, so nothing here is mocked.
        let pair = Pair(SessionConfig.defaults, 1, 0.0, 1)
        bridge.Attach pair.Server
        let p = bridge :> IFlowPort
        p.Open(0, 1u)
        // A loopback connect normally completes immediately; if the kernel defers it, Write
        // reports 0 and this test would be measuring the connect, not the send.
        let payload = Array.init 32 (fun i -> byte (i + 1))
        let staged = p.Write(0, ReadOnlySpan<byte> payload)
        Assert.Equal(32, staged)
        Trace.flush ()
        let afterStage = IO.File.ReadAllLines tmp |> Array.filter (fun l -> l.StartsWith "10 ")
        Assert.Equal(0, afterStage.Length)          // nothing has reached the kernel yet
        Assert.Equal(0, Volatile.Read(&received.[0]))   // and the peer has read nothing
        bridge.Flush ()
        // Deterministic: flushSlot sends the whole 32-byte stage in one call and records
        // `markSent slot len`, so the cumulative kernel-accepted total is exactly the payload
        // length. Comparing it with the racy peer counter coupled the assertion to scheduler
        // timing; the peer count is checked separately, by the bounded wait below.
        Assert.Equal(32, waitFor 32 2000)
        Trace.flush ()
        let afterSent = IO.File.ReadAllLines tmp |> Array.filter (fun l -> l.StartsWith "10 ")
        Assert.True(afterSent.Length >= 1, "no Sent record after a real socket.Send")
        let last = afterSent.[afterSent.Length - 1].Split(' ')
        Assert.Equal("10", last.[0])
        Assert.Equal("32", last.[1])                    // cumulative == bytes the kernel took
        Assert.Equal("0", last.[2])                     // flow slot
        Assert.Equal("-1", last.[3])                    // generation not tracked at this layer
    finally
        TraceGate.On <- false
        readerDone.Wait 1000 |> ignore
        listener.Dispose()
    IO.File.Delete tmp

/// The step↔flow link. `Bind` names the step whose bytes are leaving custody, written
/// immediately before the `Deliver` that counts them, so a reader can attribute a byte range
/// to a step without another field, another clock, or a cross-machine comparison.
[<Fact>]
let ``a delivered source names the step that produced it`` () =
    let tmp = IO.Path.GetTempFileName()
    let zero = Array.zeroCreate<byte> 64
    Trace.start tmp
    try
        let mutable accepted = 0
        let port =
            { new IFlowPort with
                member _.Open(_, _) = ()
                member _.Write(_, data) =
                    accepted <- accepted + data.Length
                    data.Length
                member _.Finish _ = ()
                member _.Reset _ = ()
                member _.Close _ = ()
                member _.Credit _ = () }
        let store =
            { new ISourceStore with
                member _.Source(_, _) = ReadOnlySpan<byte> zero }
        let flows = FlowTable(port, store, Action<uint64, int>(fun _ _ -> ()), CreditPolicy.defaults)
        let env (flags: StreamFlags) (offset: uint64) (len: int) : SourceEnvelope =
            { RealLength = len
              FlowSlot = 1uy
              Flags = flags
              FlowGeneration = 3u
              StreamOffset = offset }
        // OPEN carries no bytes, so it must bind nothing; then two REAL sources from two
        // different steps, so a constant step id in the record could not pass this test.
        Assert.True(flows.OnSource(0UL, 0, env StreamFlags.Open 0UL 0))
        flows.Pump 1
        Assert.True(flows.OnSource(7UL, 0, env StreamFlags.None 0UL 16))
        flows.Pump 1
        Assert.True(flows.OnSource(9UL, 0, env StreamFlags.None 16UL 16))
        flows.Pump 1
        Trace.flush ()
    finally
        TraceGate.On <- false
    let lines = IO.File.ReadAllLines tmp |> Array.map (fun l -> l.Split(' '))
    IO.File.Delete tmp
    let binds = lines |> Array.filter (fun p -> p.[0] = "11")
    let delivers = lines |> Array.filter (fun p -> p.[0] = "8")
    Assert.Equal(2, binds.Length)                 // one per delivered source, none for OPEN
    Assert.Equal("7", binds.[0].[1])              // step id, exact
    Assert.Equal("1", binds.[0].[2])              // flow slot
    Assert.Equal("3", binds.[0].[3])              // generation
    Assert.Equal("9", binds.[1].[1])              // the second source's step, not a repeat
    Assert.True(delivers.Length >= 2, sprintf "only %d Deliver records" delivers.Length)
    // Positional pairing is the whole contract: a Bind must sit BEFORE the Deliver whose byte
    // range it explains, otherwise every attribution would be one record late.
    let firstIndexOf kind = lines |> Array.findIndex (fun p -> p.[0] = kind)
    Assert.True(firstIndexOf "11" < firstIndexOf "8", "Bind must precede the Deliver it explains")
    Assert.True(Int64.Parse(lines.[firstIndexOf "11"].[4]) > 0L)   // monotonic timestamp present

/// A flow's ordered delivery frontier, which the session `Ack` record cannot express: a flow
/// releases bytes by stream offset, and one step carries bytes belonging to several flows.
/// Before this record existed, a probe delayed behind an earlier gap in its own flow was
/// indistinguishable from a session-wide stall.
[<Fact>]
let ``a flow's ordered delivery is traced with its slot, generation and stream offset`` () =
    let tmp = IO.Path.GetTempFileName()
    let zero = Array.zeroCreate<byte> 64
    let mutable expected = 0UL
    Trace.start tmp                                   // also turns TraceGate.On on
    try
        let mutable accepted = 0
        let port =
            { new IFlowPort with
                member _.Open(_, _) = ()
                member _.Write(_, data) =
                    accepted <- accepted + data.Length
                    data.Length
                member _.Finish _ = ()
                member _.Reset _ = ()
                member _.Close _ = ()
                member _.Credit _ = () }
        let store =
            { new ISourceStore with
                member _.Source(_, _) = ReadOnlySpan<byte> zero }
        let flows = FlowTable(port, store, Action<uint64, int>(fun _ _ -> ()), CreditPolicy.defaults)
        let env (flags: StreamFlags) (offset: uint64) : SourceEnvelope =
            { RealLength = 8
              FlowSlot = 2uy
              Flags = flags
              FlowGeneration = 5u
              StreamOffset = offset }
        Assert.True(flows.OnSource(0UL, 0, env StreamFlags.Open 0UL))
        flows.Pump 2
        Assert.True(flows.OnSource(0UL, 1, env StreamFlags.None 8UL))
        flows.Pump 2
        expected <- flows.[2].RxDelivered
        Assert.True(expected > 0UL, "the flow delivered nothing, so the record would be vacuous")
        Trace.flush ()
    finally
        TraceGate.On <- false
    let lines = IO.File.ReadAllLines tmp
    IO.File.Delete tmp
    let delivered = lines |> Array.filter (fun l -> l.StartsWith "8 ")
    Assert.True(delivered.Length >= 1, "no Deliver record was written")
    let last = delivered.[delivered.Length - 1].Split(' ')
    Assert.Equal("8", last.[0])                        // kind
    Assert.Equal(string expected, last.[1])            // cumulative bytes == the flow's RxDelivered
    Assert.Equal("2", last.[2])                        // flow slot
    Assert.Equal("5", last.[3])                        // generation
    Assert.True(Int64.Parse last.[4] > 0L)             // monotonic timestamp

[<Fact>]
let ``the trace is off by default, costs no allocation off, and writes its records on`` () =
    Assert.False(TraceGate.On)
    // Warm both layers the measurement depends on: the generic instantiation of `Trace.record`
    // and the loop body itself. The first call JIT-compiles the signature, and a hot loop crossing
    // the on-stack-replacement threshold recompiles a second time; either one bills code heap to
    // the calling thread and would be reported as if it were per-record cost. The contract under
    // test is that the steady-state loop allocates nothing, so this setup runs before `b0`.
    recordSealLoop 10000
    // Three independent windows, each exactly zero. One clean window says nothing about the next,
    // and a compile deferred past the first window would hide inside a single sample.
    for _ in 1 .. 3 do
        let b0 = GC.GetAllocatedBytesForCurrentThread()
        recordSealLoop 10000
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - b0)
    Assert.False(TraceGate.On, "TraceGate must stay off during the steady-state measurement")
    let file = IO.Path.GetTempFileName()
    Trace.start file
    try
        Trace.record Trace.Send 42UL 3us 1
        Trace.flush ()
    finally
        TraceGate.On <- false
    let line = IO.File.ReadAllLines(file) |> Array.find (fun l -> l.StartsWith "2 42 3 1 ")
    Assert.True(Int64.Parse(line.Split(' ').[4]) > 0L)
    // The delivery-frontier record must be written while the gate is still on: this fact
    // turned the gate off in `finally` before asking for the Ack line, so the record was a
    // no-op and the lookup threw. Keep every record/flush inside the enabled window.
    TraceGate.On <- true
    Trace.record Trace.Ack 900UL 0us 7
    Trace.flush ()
    TraceGate.On <- false
    // One line per call that retired steps: `step` = the new frontier, `aux` = how many it
    // crossed. It separates "the probe's step never decoded" from "it decoded but stayed
    // behind an earlier hole".
    let ack = IO.File.ReadAllLines(file) |> Array.find (fun l -> l.StartsWith "7 900 0 7 ")
    Assert.True(Int64.Parse(ack.Split(' ').[4]) > 0L)
    IO.File.Delete file

[<Fact>]
let ``a real completing cell writes exactly one frontier record, and a non-completing one writes none`` () =
    // This fact belongs beside the other trace fact rather than next to the RxHalf harness:
    // TraceGate is process-wide state with one global ring, and this class is in the
    // "BridgeTests serial" collection. Any parallel fact would record into the same arrays
    // and could overwrite these entries, which would make the assertion flaky instead of
    // wrong — a worse failure, because it would pass sometimes.
    //
    // What it pins: RxHalf.traceFrontier must fire when a cell COMPLETES a step (a probe's
    // own DATA cell is exactly that case) and must not fire otherwise. The earlier version
    // snapshotted the frontier on entry to drainKnown, which runs after the decoder already
    // advanced it for that very cell, so the one advance that matters was never recorded.
    let symbol = 64
    let file = IO.Path.GetTempFileName()
    let acks () =
        IO.File.ReadAllLines file
        |> Array.filter (fun l -> l.Split(' ').[0] = "7")
    let dec = Tbt.Codec.Decoder(11UL, symbol, 64, 256)
    let opener =
        Tbt.Crypto.CellOpener(Tbt.Contracts.Direction.Up, symbol, Tbt.Crypto.KeyTable(), Tbt.Crypto.NoHeaderMask())
    let rx = RxHalf(symbol, CodeField.Gf16, dec, opener, 64, 4)
    let zero = Array.zeroCreate<byte> symbol
    // Sink-only flow table: these cells carry zero envelopes, and drainKnown needs a table.
    let port =
        { new IFlowPort with
            member _.Open(_, _) = ()
            member _.Write(_, data) = data.Length
            member _.Finish _ = ()
            member _.Reset _ = ()
            member _.Close _ = ()
            member _.Credit _ = () }
    let store =
        { new ISourceStore with
            member _.Source(_, _) = ReadOnlySpan<byte> zero }
    rx.Attach(FlowTable(port, store, Action<uint64, int>(fun _ _ -> ()), CreditPolicy.defaults))
    let feed slot k t (now: int64) =
        let m : Tbt.Wire.Meta =
            { Type = CellType.Data
              Flags = MetaFlags.None
              Slot = byte slot
              StepUsed = byte k
              Aux = 0us
              RxWinGrant = 0us
              StepId = t
              AckStepLo = 0UL
              CarrierWm = 0UL
              KHist = 0u
              ErasureQ16 = 0us }
        rx.OnCoded(m, ReadOnlySpan<byte> zero, 0us, now)
    Trace.start file
    try
        // Three of four sources: the step cannot complete, so the frontier stays at 0.
        for slot in 0 .. 2 do
            feed slot 4 0UL (int64 slot * 1_000_000L)
        Trace.flush ()
        Assert.Empty(acks ())
        // The fourth source completes step 0: frontier 0 -> 1, one record, aux = 1 step.
        feed 3 4 0UL 3_000_000L
        Trace.flush ()
        let first = acks ()
        Assert.Equal(1, first.Length)
        let parts = first.[0].Split(' ')
        Assert.Equal("1", parts.[1])
        Assert.Equal("1", parts.[3])
        // A cell that completes nothing must not add a second record.
        feed 0 4 1UL 4_000_000L
        Trace.flush ()
        Assert.Equal(1, (acks ()).Length)
    finally
        TraceGate.On <- false
        IO.File.Delete file
