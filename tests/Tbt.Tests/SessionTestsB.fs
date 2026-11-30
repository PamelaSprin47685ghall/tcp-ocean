module Tbt.Tests.SessionTestsB

open System
open System.Collections.Generic
open System.IO
open Xunit
open Tbt.Contracts
open Tbt.Session
open Tbt.Session.Handshake
open Tbt.Crypto.Bootstrap
open Tbt.Tests.SessionTests

[<Fact>]
let ``describe preserves stable invariant diagnostics across calls`` () =
    let oldCulture = System.Globalization.CultureInfo.CurrentCulture
    let pair = Pair(SessionConfig.defaults, 1, 0.0, 1731)
    let bridge = Tbt.Carrier.FlowBridge ValueNone
    bridge.Attach pair.Client
    let carrier = Tbt.Carrier.SessionCarrier(pair.Client, bridge, uplinkPace = true)
    try
        System.Globalization.CultureInfo.CurrentCulture <- System.Globalization.CultureInfo.InvariantCulture
        let first = carrier.Describe()
        let second = carrier.Describe()
        Assert.Equal(first, second)
        Assert.StartsWith("paths=0 active_paths=0 frames_in=0 frames_out=0", first)
        Assert.Contains(" tx_direction=up send_control=group", first)
        Assert.Contains(" rho=0.250 ", first)
        Assert.Contains(" flow_credit=- flow_pending=- flow_peer=- ", first)
        Assert.Contains(" tx_cause=0/0/0/0/0/0 rx_known=0/0 tx_cause_steps=- tx_cause_truncated=0 wp=0 wr=0 wrr=0", first)
        Assert.Contains(" cons_tx_b=0 cons_ack_b=0 path_tx=", first)
        Assert.Contains(" pace_bw_mbit=0.0 ", first)
        Assert.Contains(" pace_pacing_mbit=0.0 ", first)
        Assert.DoesNotContain(" kernel_ack_mbit=", first)
        Assert.DoesNotContain(" preopened=", first)
        Assert.False(first.Contains('\n'))
    finally
        try carrier.CloseNow()
        finally System.Globalization.CultureInfo.CurrentCulture <- oldCulture

let private assertDescribeCulture (culture: System.Globalization.CultureInfo) =
    let oldCulture = System.Globalization.CultureInfo.CurrentCulture
    let pair = Pair(SessionConfig.defaults, 1, 0.0, 1731)
    let bridge = Tbt.Carrier.FlowBridge ValueNone
    bridge.Attach pair.Client
    let carrier = Tbt.Carrier.SessionCarrier(pair.Client, bridge, uplinkPace = true)
    try
        System.Globalization.CultureInfo.CurrentCulture <- System.Globalization.CultureInfo.InvariantCulture
        let first = carrier.Describe()
        System.Globalization.CultureInfo.CurrentCulture <- culture
        let formatted = carrier.Describe()
        let expected = first.Replace(" pace_bw_mbit=0.0 ", " pace_bw_mbit=0,0 ").Replace(" pace_pacing_mbit=0.0 ", " pace_pacing_mbit=0,0 ")
        Assert.Equal(expected, formatted)
        Assert.Contains(" tx_direction=up send_control=group", formatted)
        Assert.Contains(" rho=0.250 ", formatted)
        Assert.Contains(" flow_credit=- flow_pending=- flow_peer=- ", formatted)
        Assert.Contains(" pace_bw_mbit=0,0 ", formatted)
        Assert.Contains(" pace_pacing_mbit=0,0 ", formatted)
        Assert.DoesNotContain(" kernel_ack_mbit=", formatted)
    finally
        try carrier.CloseNow()
        finally System.Globalization.CultureInfo.CurrentCulture <- oldCulture

[<Fact>]
let ``describe uses current decimal separator for pace`` () =
    let culture = System.Globalization.CultureInfo.InvariantCulture.Clone() :?> System.Globalization.CultureInfo
    culture.NumberFormat.NumberDecimalSeparator <- ","
    assertDescribeCulture culture

[<Fact>]
let ``describe uses French culture when available`` () =
    // Invariant globalization does not provide named cultures.
    let culture =
        try Some (System.Globalization.CultureInfo.GetCultureInfo("fr-FR"))
        with :? System.Globalization.CultureNotFoundException -> None
    match culture with
    | Some value -> assertDescribeCulture value
    | None -> ()

[<Theory>]
[<InlineData(0.0)>]
[<InlineData(0.05)>]
let ``a stalled reader on one flow does not stop another flow`` (loss: float) =
    // Flow A sends more than the whole decode window while its reader takes nothing.
    // Before per-flow credit, A's undelivered steps filled the window and B stopped too.
    let config = { SessionConfig.defaults with WindowSteps = 512 }
    let pair = Pair(config, 4, loss, 11)
    let c = pair.Client
    let mutable a = -1
    let mutable b = -1
    Assert.True(c.TryOpenFlow(&a))
    Assert.True(c.TryOpenFlow(&b))
    pair.ServerPort.Blocked.Add a |> ignore
    let bulkA = Array.init (12000 * 1328) (fun i -> byte (i * 13))
    let dataB = Array.init 3_000_000 (fun i -> byte (i * 5 + 1))
    let mutable sentA = 0
    let mutable sentB = 0
    let mutable r = 0
    let doneB () = pair.ServerPort.Finished.Contains b
    while r < 20_000 && not (doneB ()) do
        sentA <- sentA + pair.Feed(c, a, ReadOnlySpan(bulkA, sentA, bulkA.Length - sentA), false)
        if sentB < dataB.Length || c.FlowSending b then
            sentB <- sentB + pair.Feed(c, b, ReadOnlySpan(dataB, sentB, dataB.Length - sentB), true)
        pair.Round() |> ignore
        r <- r + 1
    Assert.True(doneB (), $"flow B stalled: {pair.ServerPort.Stream(b).Length} of {dataB.Length} bytes")
    Assert.Equal<byte[]>(dataB, pair.ServerPort.Stream(b).ToArray())
    Assert.Equal(0L, pair.ServerPort.Stream(a).Length)
    Assert.True(sentA <= config.Credit.FlowWindowMax + 1328)
    // Now the reader of A wakes up: A finishes too, in order.
    pair.ServerPort.Blocked.Remove a |> ignore
    r <- 0
    while r < 40_000 && pair.ServerPort.Stream(a).Length < int64 bulkA.Length do
        pair.Server.PumpFlow a
        sentA <- sentA + pair.Feed(c, a, ReadOnlySpan(bulkA, sentA, bulkA.Length - sentA), false)
        pair.Round() |> ignore
        r <- r + 1
    Assert.Equal<byte[]>(bulkA, pair.ServerPort.Stream(a).ToArray())

[<Fact>]
let ``FLOW_STATE needs both caps bits`` () =
    let pair = Pair(SessionConfig.defaults, 1, 0.0, 12)
    let both = Tbt.Crypto.Bootstrap.Caps.FlowState ||| Tbt.Crypto.Bootstrap.Caps.FlowState2
    Assert.Equal(both, pair.ServerParams.Caps &&& both)

[<Fact>]
let ``a fully lost tail is found by HEARTBEAT and repaired by BOOSTER`` () =
    let pair = Pair(SessionConfig.defaults, 4, 0.0, 8)
    let c = pair.Client
    let mutable slot = -1
    Assert.True(c.TryOpenFlow(&slot))
    let head = Array.init 40_000 (fun i -> byte i)
    let tail = Array.init 3_000 (fun i -> byte (i * 3))
    pair.Feed(c, slot, ReadOnlySpan head, false) |> ignore
    for _ in 1 .. 50 do pair.Round() |> ignore
    pair.Blackout <- true
    pair.Feed(c, slot, ReadOnlySpan tail, false) |> ignore
    for _ in 1 .. 5 do pair.Round() |> ignore
    pair.Blackout <- false
    let mutable r = 0
    while r < 2000 && pair.ServerPort.Stream(slot).Length < int64 (head.Length + tail.Length) do
        pair.Round() |> ignore
        r <- r + 1
    Assert.Equal<byte[]>(Array.append head tail, pair.ServerPort.Stream(slot).ToArray())
    Assert.True(c.Tx.BoostersSent > 0L)

[<Fact>]
let ``short local writes go through the reserve and keep every byte in order`` () =
    let config = { SessionConfig.defaults with WindowSteps = 512 }
    let pair = Pair(config, 4, 0.02, 13)
    let c = pair.Client
    let rnd = Random 5
    let flows = 6
    let slots = Array.zeroCreate<int> flows
    for i in 0 .. flows - 1 do
        let mutable s = -1
        Assert.True(c.TryOpenFlow(&s))
        slots.[i] <- s
    let data = Array.init flows (fun i -> Array.init (400_000 + i * 50_000) (fun j -> byte (j * (i + 3) + j / 977)))
    let sent = Array.zeroCreate<int> flows
    let mutable r = 0
    while r < 30_000 && slots |> Array.exists (fun s -> not (pair.ServerPort.Finished.Contains s)) do
        for i in 0 .. flows - 1 do
            if sent.[i] < data.[i].Length || c.FlowSending slots.[i] then
                sent.[i] <- sent.[i] + pair.Feed(c, slots.[i], ReadOnlySpan(data.[i], sent.[i], data.[i].Length - sent.[i]), true)
        pair.ServerPort.WriteLimit <- (if rnd.Next 3 = 0 then 0 else rnd.Next(1, 3000))
        for s in slots do pair.Server.PumpFlow s
        pair.Round() |> ignore
        r <- r + 1
    for i in 0 .. flows - 1 do
        Assert.Equal<byte[]>(data.[i], pair.ServerPort.Stream(slots.[i]).ToArray())

[<Sealed>]
type ZeroStore() =
    let source = Array.zeroCreate<byte> 2048
    interface ISourceStore with
        member _.Source(_, _) = ReadOnlySpan source

[<Fact>]
let ``the next generation opens when the old one closes on the peer's ACK`` () =
    // Server side: the client reuses a slot as soon as it has the server's FIN, so the next
    // OPEN can arrive while the server still waits for the ACK of its own FIN.
    let port = RecordingPort()
    let flows = FlowTable(port, ZeroStore(), Action<uint64, int>(fun _ _ -> ()), CreditPolicy.defaults)
    let source (step: uint64) gen flags =
        let e: Tbt.Wire.SourceEnvelope = { RealLength = 10; FlowSlot = 3uy; Flags = flags; FlowGeneration = gen; StreamOffset = 0UL }
        Assert.True(flows.OnSource(step, 0, e))
        flows.Pump 3
    source 0UL 1u (Tbt.Wire.StreamFlags.Open ||| Tbt.Wire.StreamFlags.Fin)
    Assert.Equal(1, port.Opened.Count)
    Assert.Contains(3, port.Finished)
    // The server answers and ends its side in step 5.
    flows.NextEnvelope(3, 10, true) |> ignore
    flows.NoteEndStep(3, 5UL)
    // Generation 2 arrives before the ACK of step 5: it waits.
    source 1UL 2u Tbt.Wire.StreamFlags.Open
    Assert.Equal(1, port.Opened.Count)
    flows.OnPeerAck 6UL
    Assert.Equal<int list>([ 3 ], List.ofSeq port.Closed)
    Assert.Equal(2, port.Opened.Count)
    Assert.Equal(struct (3, 2u), port.Opened.[1])

[<Fact>]
let ``an interactive flow goes before a full bulk queue`` () =
    // No flow credit here, so the bulk flow stops on the cell queue only.
    let config = { SessionConfig.defaults with Credit = { CreditPolicy.defaults with Enabled = false } }
    let pair = Pair(config, 1, 0.0, 11)
    let c = pair.Client
    let mutable bulk = -1
    let mutable chat = -1
    Assert.True(c.TryOpenFlow(&bulk))
    Assert.True(c.TryOpenFlow(&chat))
    let payload = Array.init (1000 * 1328) byte
    let sent = pair.Feed(c, bulk, ReadOnlySpan payload, false)
    Assert.True(sent < payload.Length)
    Assert.False(c.CanFill)
    Assert.False(c.Tx.FillQueueRoom)
    // The bulk flow is a heavy hitter; the new flow is not.
    Assert.False(c.IsInteractive bulk)
    Assert.True(c.IsInteractive chat)
    let message = Array.init 64 (fun i -> byte (200 + i))
    let mutable app = Span<byte>.Empty
    Assert.True(c.TryBeginSourceFor(chat, &app))
    message.CopyTo app
    c.CommitSource(chat, message.Length, false)
    c.Flush()
    Assert.Equal(1L, c.InteractiveSources)
    // One round moves 4 cells: the interactive step is among them, the bulk queue is not empty.
    pair.Round() |> ignore
    Assert.Equal<byte[]>(message, pair.ServerPort.Data.[chat].ToArray())
    Assert.True(c.Tx.Queued > 0, "bulk backlog must remain after the interactive message")

[<Fact>]
let ``shallow ordinary queue completes an open step and reserves urgent and close traffic`` () =
    let config = { SessionConfig.defaults with Credit = { CreditPolicy.defaults with Enabled = false } }
    Assert.Equal(512, config.TxQueueCells)
    Assert.Equal(64, config.OrdinaryQueueCells)
    let pair = Pair(config, 1, 0.0, 116)
    let c = pair.Client
    let mutable bulk = -1
    let mutable chat = -1
    Assert.True(c.TryOpenFlow(&bulk))
    Assert.True(c.TryOpenFlow(&chat))
    let mutable app = Span<byte>.Empty
    let addBulk () =
        let mutable target = Span<byte>.Empty
        Assert.True(c.TryBeginSource(&target))
        target.[0] <- 7uy
        c.CommitSource(bulk, 1, false)
    while c.Tx.FillQueueRoom do
        addBulk ()
    // The admission boundary is checked at step boundaries, not mid-step.
    while c.Tx.FillStepOpen do addBulk ()
    Assert.False(c.Tx.FillQueueRoom)
    Assert.InRange(c.Tx.Queued, config.OrdinaryQueueCells, config.OrdinaryQueueCells + 63)
    Assert.False(c.TryBeginSource(&app))
    Assert.True(c.TryBeginSourceFor(chat, &app))
    app.[0] <- 9uy
    c.CommitSource(chat, 1, false)
    Assert.True(c.TryBeginSourceClose(&app))
    c.CommitSource(chat, 0, true)
    c.Flush()
    pair.Round() |> ignore
    Assert.Equal<byte[]>([| 9uy |], pair.ServerPort.Stream(chat).ToArray())
    Assert.Contains(chat, pair.ServerPort.Finished)
    Assert.True(c.Tx.Queued > 0)

[<Fact>]
let ``a local RST is sent while the bulk queue is full`` () =
    // Spec 6.10b.4: FIN/RST uses the close reserve; a full data queue must not block the end.
    // This is the pingbulk leftover: the client aborts a flow while new echo data already
    // fills TxQueueCells, and the RST must still reach the server in the next round.
    let config = { SessionConfig.defaults with Credit = { CreditPolicy.defaults with Enabled = false } }
    let pair = Pair(config, 1, 0.0, 17)
    let c = pair.Client
    let mutable bulk = -1
    let mutable victim = -1
    Assert.True(c.TryOpenFlow(&bulk))
    Assert.True(c.TryOpenFlow(&victim))
    Assert.Equal(3, pair.Feed(c, victim, ReadOnlySpan [| 1uy; 2uy; 3uy |], false))
    pair.Round() |> ignore
    Assert.Equal(3L, pair.ServerPort.Stream(victim).Length)
    let payload = Array.init (1000 * 1328) byte
    let sent = pair.Feed(c, bulk, ReadOnlySpan payload, false)
    Assert.True(sent < payload.Length)
    Assert.False(c.CanFill)
    Assert.True(c.CanFillClose)
    Assert.False(c.Tx.FillQueueRoom)
    c.FailFlow victim
    Assert.True(c.Flows.ResetPending victim)
    c.Flush()
    Assert.False(c.Flows.ResetPending victim)
    Assert.True(c.Flows.[victim].TxEndSent)
    Assert.False(c.CanFill)
    pair.Round() |> ignore
    Assert.Contains(victim, pair.ServerPort.Resets)

/// Send src bytes of slot as interactive-or-bulk sources (as the carrier does); bytes taken.
let feedFor (s: Session) (slot: int) (data: ReadOnlySpan<byte>) (fin: bool) =
    let mutable at = 0
    let mutable app = Span<byte>.Empty
    while (at < data.Length || (fin && s.FlowSending slot)) && s.FlowRoom slot > 0 && s.TryBeginSourceFor(slot, &app) do
        let n = min (min app.Length (data.Length - at)) (s.FlowRoom slot)
        data.Slice(at, n).CopyTo app
        at <- at + n
        s.CommitSource(slot, n, fin && at = data.Length)
    s.Flush()
    at

[<Theory>]
[<InlineData(0.0)>]
[<InlineData(0.05)>]
let ``bulk download with echo on one session, twice in a row, completes and closes`` (loss: float) =
    let pair = Pair(SessionConfig.defaults, 4, loss, 21)
    let c, s = pair.Client, pair.Server
    let bulk = Array.init 1_500_000 (fun i -> byte (i * 13 + i / 997))
    for case in 1 .. 2 do
        let mutable b = -1
        let mutable e = -1
        Assert.True(c.TryOpenFlow(&b))
        Assert.True(c.TryOpenFlow(&e))
        for slot in [ b; e ] do
            pair.ServerPort.Finished.Remove slot |> ignore
            pair.ClientPort.Finished.Remove slot |> ignore
        let clientB0 = pair.ClientPort.Stream(b).Length
        let clientE0 = pair.ClientPort.Stream(e).Length
        let serverE0 = pair.ServerPort.Stream(e).Length
        let opened0 = pair.ServerPort.Opened.Count
        let cClosed0 = pair.ClientPort.Closed.FindAll(fun x -> x = b || x = e).Count
        let sClosed0 = pair.ServerPort.Closed.FindAll(fun x -> x = b || x = e).Count
        // OPEN for both flows (zero-length sources).
        let mutable app = Span<byte>.Empty
        for slot in [ b; e ] do
            Assert.True(c.TryBeginSourceFor(slot, &app))
            c.CommitSource(slot, 0, false)
        c.Flush()
        let mutable r = 0
        while pair.ServerPort.Opened.Count < opened0 + 2 && r < 2000 do
            pair.Round() |> ignore
            r <- r + 1
        Assert.Equal(opened0 + 2, pair.ServerPort.Opened.Count)
        let mutable sent = 0
        let mutable pings = 0
        let mutable echoed = 0L
        let mutable pending = false
        let ping = Array.init 64 byte
        r <- 0
        let closed () = pair.ClientPort.Closed.FindAll(fun x -> x = b || x = e).Count >= cClosed0 + 2
                        && pair.ServerPort.Closed.FindAll(fun x -> x = b || x = e).Count >= sClosed0 + 2
        while not (closed ()) && r < 60_000 do
            if sent < bulk.Length || s.FlowSending b then
                sent <- sent + feedFor s b (ReadOnlySpan(bulk, sent, bulk.Length - sent)) true
            // Echo: one 64-byte ping at a time; the server returns what it got.
            let got = pair.ServerPort.Stream(e).Length - serverE0
            if got > echoed then
                let back = pair.ServerPort.Stream(e).ToArray()
                let n = feedFor s e (ReadOnlySpan(back, int (serverE0 + echoed), int (got - echoed))) false
                echoed <- echoed + int64 n
            if pending && pair.ClientPort.Stream(e).Length - clientE0 = int64 (64 * pings) then pending <- false
            if not pending && pings < 20 && r % 50 = 0 then
                if feedFor c e (ReadOnlySpan ping) false = 64 then
                    pings <- pings + 1
                    pending <- true
            if pings = 20 && not pending && c.FlowSending e then
                feedFor c e ReadOnlySpan.Empty true |> ignore
                feedFor c b ReadOnlySpan.Empty true |> ignore
            if s.FlowSending e && pair.ServerPort.Finished.Contains e && echoed = int64 (64 * pings) then
                feedFor s e ReadOnlySpan.Empty true |> ignore
            pair.Round() |> ignore
            r <- r + 1
        Assert.Equal(20, pings)
        Assert.True(closed (), sprintf "case %d did not close in %d rounds" case r)
        Assert.Equal(int64 bulk.Length, pair.ClientPort.Stream(b).Length - clientB0)
        let down = pair.ClientPort.Stream(b).ToArray()
        Assert.True(ReadOnlySpan(down, int clientB0, bulk.Length).SequenceEqual(ReadOnlySpan bulk))

[<Fact>]
let ``interactive sources of one input round share a step, and a full reserve falls back to bulk`` () =
    // 80 admissions must stay above the urgent reserve only; the shallow bulk queue is a
    // separate production gate, so this fixture widens its own local config.
    let pair = Pair({ SessionConfig.defaults with OrdinaryQueueCells = 512 }, 1, 0.0, 12)
    let c = pair.Client
    let slots = Array.init 80 (fun _ -> let mutable s = -1 in Assert.True(c.TryOpenFlow(&s)); s)
    let mutable app = Span<byte>.Empty
    // Round 1: three small writes on three flows, one Flush: one interactive step.
    for i in 0 .. 2 do
        Assert.True(c.TryBeginSourceFor(slots.[i], &app))
        c.CommitSource(slots.[i], 10, false)
    c.Flush()
    Assert.Equal(1L, c.Tx.UrgentSteps)
    Assert.Equal(3L, c.Tx.UrgentSources)
    // Many small writes, one per round, with no path: the reserve fills, then the
    // sources still go (bulk path) and are counted.
    for i in 3 .. 79 do
        Assert.True(c.TryBeginSourceFor(slots.[i], &app))
        c.CommitSource(slots.[i], 10, false)
        c.Flush()
    Assert.True(c.Tx.UrgentFull > 0L)
    Assert.True(c.Tx.UrgentQueued <= 64 + 16)
    Assert.Equal(80L, c.InteractiveSources + c.Tx.UrgentFull)
    Assert.Equal(c.InteractiveSources, c.Tx.UrgentSources)

[<Fact>]
let ``backpressured heavy hitter is not whitewashed into interactive after 200ms stall and does not spam UrgentFull`` () =
    // The HHF must not turn a stalled bulk flow interactive just because two 100 ms
    // windows passed without a CommitSource. Whitewashing lets a retrying sender steal
    // the urgent reserve and call NoteUrgentFull on every service round. Credit is off
    // so the bulk flow stops on the cell queue; the clock is manual for a 250 ms stall
    // with no Round, so nothing drains the backlog.
    let config = { SessionConfig.defaults with Credit = { CreditPolicy.defaults with Enabled = false } }
    let pair = Pair(config, 1, 0.0, 31)
    let c = pair.Client
    let mutable bulk = -1
    Assert.True(c.TryOpenFlow(&bulk))
    // Make bulk a heavy hitter and fill CanFill until a source is refused.
    let payload = Array.init (1000 * 1328) byte
    let mutable app = Span<byte>.Empty
    let mutable at = 0
    while at < payload.Length && c.TryBeginSourceFor(bulk, &app) do
        let n = min app.Length (payload.Length - at)
        payload.AsSpan(at, n).CopyTo app
        at <- at + n
        c.CommitSource(bulk, n, false)
    c.Flush()
    Assert.True(at > 16384)
    Assert.False(c.CanFill)
    Assert.False(c.IsInteractive bulk)
    let uSteps0 = c.Tx.UrgentSteps
    // 25 service rounds retry the stalled heavy hitter over 250 ms.
    for _ in 1 .. 25 do
        pair.Clock.Now <- pair.Clock.Now + 10_000_000L
        Assert.False(c.TryBeginSourceFor(bulk, &app))
    Assert.False(c.IsInteractive bulk)
    Assert.Equal(0L, c.Tx.UrgentFull)
    Assert.Equal(uSteps0, c.Tx.UrgentSteps)
    // A genuinely interactive probe must still preempt the bulk backlog.
    let mutable probe = -1
    Assert.True(c.TryOpenFlow(&probe))
    let probeMsg = Array.init 64 (fun i -> byte (0x5A + i))
    let mutable probeApp = Span<byte>.Empty
    Assert.True(c.IsInteractive probe)
    Assert.True(c.TryBeginSourceFor(probe, &probeApp))
    probeMsg.CopyTo probeApp
    c.CommitSource(probe, 64, false)
    c.Flush()
    // The urgent step holds earlier interactive cells plus this probe (22 cells in the
    // reproduced case); each Round moves at most 4 cells per path, so delivery needs
    // several rounds even though the probe is ahead of the 500+ queued bulk cells.
    let mutable rounds = 0
    while rounds < 20 && not (pair.ServerPort.Data.ContainsKey probe) do
        pair.Round() |> ignore
        rounds <- rounds + 1
    Assert.True(pair.ServerPort.Data.ContainsKey probe, sprintf "probe did not arrive within %d rounds" rounds)
    Assert.True(rounds <= 20)
    Assert.Equal<byte[]>(probeMsg, pair.ServerPort.Data.[probe].ToArray())
    Assert.Equal(0L, c.Tx.UrgentFull)
    Assert.True(c.Tx.Queued > 0, "bulk backlog must remain behind the delivered probe")

[<Fact>]
let ``encoder capacity reserve keeps urgent admission when bulk fills the encoder first`` () =
    // With a small window the encoder capacity, not the candidate queue, is the first
    // limit bulk hits. The capReserve leaves steps for a real urgent step: an interactive
    // source must still be admitted and reach the server ahead of the bulk backlog, and
    // a bounded admitted downgrade must not inflate UrgentFull.
    let config =
        { SessionConfig.defaults with
            WindowSteps = 16
            OrdinaryQueueCells = 512
            Credit = { CreditPolicy.defaults with Enabled = false } }
    let pair = Pair(config, 1, 0.0, 32)
    let c = pair.Client
    let mutable bulk = -1
    Assert.True(c.TryOpenFlow(&bulk))
    // Establish bulk as a known heavy hitter, then drain so its bytes age out.
    let warm = Array.init (20 * 1024) byte
    let mutable app = Span<byte>.Empty
    let mutable at = 0
    while at < warm.Length && c.TryBeginSourceFor(bulk, &app) do
        let n = min app.Length (warm.Length - at)
        warm.AsSpan(at, n).CopyTo app
        at <- at + n
        c.CommitSource(bulk, n, false)
    c.Flush()
    for _ in 1 .. 40 do pair.Round() |> ignore
    Assert.False(c.IsInteractive bulk)
    // Rebuild a bulk backlog until the encoder capacity reserve itself blocks bulk.
    let filler = Array.init (1000 * 1328) byte
    at <- 0
    while at < filler.Length && c.TryBeginSourceFor(bulk, &app) do
        let n = min app.Length (filler.Length - at)
        filler.AsSpan(at, n).CopyTo app
        at <- at + n
        c.CommitSource(bulk, n, false)
    c.Flush()
    Assert.False(c.CanFill)
    Assert.True(c.Tx.CanFillUrgent)
    Assert.True(c.Tx.Queued > 100)
    // A genuine interactive source now arrives on the full encoder.
    let mutable chat = -1
    Assert.True(c.TryOpenFlow(&chat))
    let chatMsg = Array.init 32 (fun i -> byte (0x77 + i))
    let mutable chatApp = Span<byte>.Empty
    Assert.True(c.IsInteractive chat)
    Assert.True(c.TryBeginSourceFor(chat, &chatApp))
    chatMsg.CopyTo chatApp
    c.CommitSource(chat, 32, false)
    c.Flush()
    pair.Round() |> ignore
    Assert.True(pair.ServerPort.Data.ContainsKey chat)
    Assert.Equal<byte[]>(chatMsg, pair.ServerPort.Data.[chat].ToArray())
    Assert.Equal(0L, c.Tx.UrgentFull)
    Assert.True(c.Tx.Queued > 100)

[<Fact>]
let ``a first data source decoded before the zero-length OPEN still opens the flow`` () =
    // The client sends OPEN as a zero-length source, then data from offset 0 without the
    // OPEN flag. An interactive step can overtake the OPEN's step.
    let port = RecordingPort()
    let flows = FlowTable(port, ZeroStore(), Action<uint64, int>(fun _ _ -> ()), CreditPolicy.defaults)
    let env len flags : Tbt.Wire.SourceEnvelope =
        { RealLength = len; FlowSlot = 5uy; Flags = flags; FlowGeneration = 1u; StreamOffset = 0UL }
    Assert.True(flows.OnSource(9UL, 0, env 20 Tbt.Wire.StreamFlags.None))
    flows.Pump 5
    Assert.Empty(port.Opened)
    Assert.True(flows.OnSource(8UL, 0, env 0 Tbt.Wire.StreamFlags.Open))
    flows.Pump 5
    Assert.Equal<struct (int * uint32) list>([ struct (5, 1u) ], List.ofSeq port.Opened)
    Assert.Equal(20L, port.Stream(5).Length)

/// Bulk from server to client on one flow; returns bytes the client got in rounds.
let pumpDown (pair: Pair) (slot: int) (rounds: int) =
    let chunk = Array.create 65536 7uy
    let start = pair.ClientPort.Stream(slot).Length
    for _ in 1 .. rounds do
        feedFor pair.Server slot (ReadOnlySpan chunk) false |> ignore
        pair.Round() |> ignore
    pair.ClientPort.Stream(slot).Length - start

[<Fact>]
let ``a stall of the peer's acknowledgements does not leave the repair round trip inflated`` () =
    // Guard for the suspected loop (seal-to-custody samples across a repair wait feed the
    // 1.05 x SRTT repair rounds): with 20 ms one-way delay and 5% loss it does not lock in.
    let pair = Pair(SessionConfig.defaults, 4, 0.05, 41)
    pair.Delay <- 20_000_000L
    let c, s = pair.Client, pair.Server
    let mutable b = -1
    Assert.True(c.TryOpenFlow(&b))
    let mutable app = Span<byte>.Empty
    Assert.True(c.TryBeginSourceFor(b, &app))
    c.CommitSource(b, 0, false)
    c.Flush()
    let mutable r = 0
    while pair.ServerPort.Opened.Count < 1 && r < 2000 do
        pair.Round() |> ignore
        r <- r + 1
    pumpDown pair b 2000 |> ignore
    let before = pumpDown pair b 3000
    let srttBefore = s.Tx.SrttNs
    pair.Blackout <- true
    pumpDown pair b 1500 |> ignore
    pair.Blackout <- false
    pumpDown pair b 3000 |> ignore
    let after = pumpDown pair b 3000
    let msg = sprintf "before %d B, after %d B, srtt %.1f ms -> %.1f ms" before after (srttBefore / 1e6) (s.Tx.SrttNs / 1e6)
    Assert.True(before > 0L, msg)
    Assert.True(after * 10L >= before * 8L, msg)
    Assert.True(s.Tx.SrttNs < 4.0 * srttBefore + 5e6, msg)

/// The other half of the register: a held encoder reserve must be tellable from a full
/// ordinary queue. Both close CanFill, but only one of them waits for an ack. Here the
/// queue is far below its limit and the encoder is holding its reserve, so bit1 must be
/// set and bit2 clear - the mirror image of the fact below.
[<Fact>]
let ``srcgate names a held encoder reserve while the ordinary queue has room`` () =
    // Window mode: a step holds sixteen slots, so the sixteen sources below make every
    // sealed step decodable and the peer's ack can then free the encoder reserve.
    let pair =
        Pair(
            { SessionConfig.defaults with
                  WindowSteps = 16
                  TxQueueCells = 512
                  OrdinaryQueueCells = 512 },
            1,
            0.0,
            911,
            window = true)
    let c = pair.Client
    let bridge = Tbt.Carrier.FlowBridge ValueNone
    bridge.Attach c
    let carrier = Tbt.Carrier.SessionCarrier(c, bridge)
    let gate () =
        let line = carrier.Describe()
        let marks = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        match marks |> Array.tryFind (fun w -> w.StartsWith "srcgate=") with
        | Some t -> t.Substring 8
        | None -> failwithf "Describe() prints no srcgate= field: %s" line
    let mutable slot = -1
    Assert.True(c.TryOpenFlow(&slot))
    let addOne () =
        let mutable app = Span<byte>.Empty
        Assert.True(c.TryBeginSource(&app))
        app.[0] <- 9uy
        c.CommitSource(slot, 1, false)
    // Sixteen-step window: the encoder reserve is min 16 (16 / 8) = 2, so the reserve shuts
    // once fourteen steps are held. Fourteen steps of sixteen sources are 224 cells, well
    // below the default 512-cell queue, so the queue clause stays open throughout.
    for _ in 1..14 do
        for _ in 1..16 do addOne ()
        c.Flush ()
    Assert.Equal(0UL, c.Tx.PeerAck)
    let held = gate ()
    let bits = Int32.Parse held
    Assert.True(bits &&& 2 <> 0, sprintf "fourteen held steps must close the encoder reserve: srcgate=%s" held)
    Assert.True(bits &&& 4 = 0, sprintf "224 cells are below the queue limit, so bit2 must stay clear: srcgate=%s" held)
    Assert.True(c.Tx.Queued >= 224, sprintf "expected at least 224 queued cells, got %d" c.Tx.Queued)

    // Release the held reserve through the real link, not by touching the ack counters. Each
    // round moves at most four cells per path and one path exists here, so four rounds per
    // queued cell is an upper bound on the rounds the queue can need; no timing guess enters.
    let cellsAtStart = c.Tx.Queued
    let mutable rounds = 0
    let mutable releasedBits = Int32.Parse(held)
    while releasedBits &&& 2 <> 0 && rounds < 4 * cellsAtStart do
        pair.Round () |> ignore
        rounds <- rounds + 1
        releasedBits <- Int32.Parse(gate ())
    Assert.True(rounds < 4 * cellsAtStart,
                sprintf "the encoder reserve never cleared in %d rounds: srcgate=%d" rounds releasedBits)
    Assert.True(c.Tx.PeerAck > 0UL, sprintf "no real peer ack in %d rounds" rounds)
    let released = string releasedBits
    Assert.True(releasedBits &&& 2 = 0,
                sprintf "a real peer ack must free the encoder reserve: srcgate=%s after %d rounds" released rounds)
    Assert.True(c.CanFill,
                sprintf "the ordinary source gate must reopen once the ack arrives: srcgate=%s" released)

/// Consumer contract for the one-instant ordinary source gate register. It names the
/// field and the states it must tell apart, and fails saying so if the field is missing.
///
/// Why it is worth a separate field: `CanFill = filled > 0 || (grant && encoder reserve
/// && ordinary queue room)`. A full ordinary queue and a held encoder step both close it,
/// and the operator action differs (drain the paths vs. wait for an ack). `queued` also
/// counts urgent cells and `qhigh` is a high-water mark, so the printed stats cannot tell
/// them apart today.
///
/// Bits: bit0 grant, bit1 encoder reserve, bit2 ordinary queue. `-` when a step is
/// half-filled, because that pass-through admits a source no matter what the three
/// resources say, so any mask there would claim a refusal that cannot happen.
[<Fact>]
let ``srcgate names a full ordinary queue and clears after a send turn`` () =
    // The queue limit must be reachable inside the encoder: four sealed steps of sixteen
    // sources is sixty-four cells. The default 512 would need thirty-two steps, which the
    // sixteen-step window cannot hold.
    let pair =
        Pair(
            { SessionConfig.defaults with
                WindowSteps = 16
                TxQueueCells = 64 },
            1,
            0.0,
            707)
    let c = pair.Client
    let bridge = Tbt.Carrier.FlowBridge ValueNone
    bridge.Attach c
    let carrier = Tbt.Carrier.SessionCarrier(c, bridge)
    let gate () =
        let line = carrier.Describe()
        let marks = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        match marks |> Array.tryFind (fun w -> w.StartsWith "srcgate=") with
        | Some t -> t.Substring 8
        | None -> failwithf "Describe() prints no srcgate= field: %s" line
    let mutable slot = -1
    Assert.True(c.TryOpenFlow(&slot))
    let addOne () =
        let mutable app = Span<byte>.Empty
        Assert.True(c.TryBeginSource(&app))
        app.[0] <- 7uy
        c.CommitSource(slot, 1, false)
    // A half-filled step short-circuits every clause: no mask can be truthful here.
    addOne ()
    Assert.Equal("-", gate ())
    // Sixteen sources per step, sealed, with no path turn between steps: the ordinary
    // cell queue reaches its limit while no step stays open. Sealing is not acknowledging,
    // so peer_ack and the held-step count stay where they were.
    for _ in 1..4 do
        for _ in 1..15 do addOne ()
        c.Flush ()
    Assert.Equal(0UL, c.Tx.PeerAck)
    let full = gate ()
    let fullBits = Int32.Parse full
    Assert.True(fullBits &&& 4 <> 0, sprintf "a full ordinary queue must set bit2: srcgate=%s" full)
    Assert.True(fullBits &&& 2 = 0, sprintf "the encoder still has reserve at this point: srcgate=%s" full)
    // Paths drain the queue. A sealed step also queues its parity copies, so the queue is
    // deeper than sixty-four cells and one round need not clear it; the bit must clear once
    // the queue is below its limit.
    let mutable turns = 0
    while (Int32.Parse(gate ())) &&& 4 <> 0 && turns < 32 do
        pair.Round () |> ignore
        turns <- turns + 1
    let after = gate ()
    Assert.True(turns < 32, sprintf "the queue bit never cleared in %d send turns: srcgate=%s" turns after)
    Assert.True((Int32.Parse after) &&& 4 = 0, sprintf "queue bit must clear after sending: srcgate=%s" after)

[<Fact>]
let ``the default shallow queue refuses bulk, then a draining path and a peer ack let the same bytes through intact`` () =
    // The production default OrdinaryQueueCells = 64 is a real admission limit, not a
    // suggestion: with no path turn the bulk queue fills and refuses a source. A path
    // that drains and a peer ack that releases custody must then carry the same input
    // through byte-exact, so the refusal is backpressure and not data loss.
    let config = SessionConfig.defaults
    let pair = Pair(config, 1, 0.0, 41)
    let c = pair.Client
    let mutable slot = -1
    Assert.True(c.TryOpenFlow(&slot))
    let payload = Array.init 400_000 (fun i -> byte (i * 29 + i / 379))
    let mutable sent = 0
    // No path turn: the shallow ordinary queue must refuse further bulk.
    sent <- sent + pair.Feed(c, slot, ReadOnlySpan(payload, sent, payload.Length - sent), false)
    Assert.True(sent < payload.Length, sprintf "the default queue took the whole input (%d bytes)" sent)
    Assert.True(c.Tx.Queued >= config.OrdinaryQueueCells,
        sprintf "the ordinary queue must reach its %d-cell limit, queued %d" config.OrdinaryQueueCells c.Tx.Queued)
    Assert.True(c.Tx.Queued <= config.OrdinaryQueueCells + 16, sprintf "queued %d above the limit" c.Tx.Queued)
    // Paths drain the queue, and the peer ack that follows releases custody, so the
    // same bytes are accepted again.
    let mutable rounds = 0
    while c.Tx.Queued >= config.OrdinaryQueueCells && rounds < 64 do
        pair.Round() |> ignore
        rounds <- rounds + 1
    Assert.True(c.Tx.Queued < config.OrdinaryQueueCells,
        sprintf "the queue never drained in %d rounds (queued %d)" rounds c.Tx.Queued)
    // Queue admission can resume before the peer receives a full step and
    // returns its acknowledgement. Drive both ends until that separate event.
    rounds <- 0
    while c.Tx.PeerAck = 0UL && rounds < 256 do
        pair.Round() |> ignore
        rounds <- rounds + 1
    Assert.True(c.Tx.PeerAck > 0UL, "the peer did not acknowledge the drained data")
    rounds <- 0
    while (sent < payload.Length || c.FlowSending slot || pair.ServerPort.Stream(slot).Length < int64 payload.Length || not (pair.ServerPort.Finished.Contains slot)) && rounds < 20_000 do
        if sent < payload.Length then
            sent <- sent + pair.Feed(c, slot, ReadOnlySpan(payload, sent, payload.Length - sent), true)
        elif c.FlowSending slot then
            // The data is in; the FIN still needs one empty source with fin set.
            pair.Feed(c, slot, ReadOnlySpan.Empty, true) |> ignore
        pair.Round() |> ignore
        rounds <- rounds + 1
    Assert.Equal(payload.Length, sent)
    Assert.Equal<byte[]>(payload, pair.ServerPort.Stream(slot).ToArray())

// Queue admission limits (TxQueueCells / OrdinaryQueueCells) are a contract, not a
// tunable that tolerates nonsense: 0 would silently stop every bulk step, and a
// negative value is indistinguishable from a typo. Both are rejected where the
// value enters the system, so a bad config cannot reach a live session.

type private QueueGuardClock() =
    member val Time = 1_000_000_000L with get, set
    interface IClock with
        member x.NowNs() = x.Time
        member x.FreshNs() = x.Time

/// Build a TxHalf directly: proves the guard lives in the constructor, not only in
/// Session's config validation. `ordinaryLimit = None` leaves the optional argument
/// at its default (64), which is the path the CLI-less callers use.
let private queueGuardTx (queueLimit: int) (ordinaryLimit: int option) =
    let key = Array.init 32 byte
    let send = Tbt.Crypto.KeyTable()
    send.Install(0u, ReadOnlySpan key, 0UL)
    let sealer = Tbt.Crypto.CellSealer(Direction.Up, 1024, send, Tbt.Crypto.NoHeaderMask())
    let encoder = WindowStepEncoder(1024, 16) :> Tbt.Codec.ICodecEncoder
    let clock = QueueGuardClock()
    match ordinaryLimit with
    | Some ordinary ->
        TxHalf(Direction.Up, 1024, CodeField.Gf2, encoder, sealer, 0.5, false, 0.0, 1.0, 0.0, 1.0,
               64, 4, queueLimit, clock, useWindowCodec = true, ordinaryQueueLimit = ordinary)
    | None ->
        TxHalf(Direction.Up, 1024, CodeField.Gf2, encoder, sealer, 0.5, false, 0.0, 1.0, 0.0, 1.0,
               64, 4, queueLimit, clock, useWindowCodec = true)

[<Theory>]
[<InlineData(0, 0)>]
[<InlineData(-1, 0)>]
[<InlineData(0, -1)>]
[<InlineData(-1, -1)>]
let ``Session rejects non-positive queue limits`` (txQueue: int) (ordinary: int) =
    let config = { SessionConfig.defaults with TxQueueCells = txQueue; OrdinaryQueueCells = ordinary }
    Assert.Throws<ArgumentException>(fun () -> Pair(config, 1, 0.0, 12) |> ignore) |> ignore

[<Fact>]
let ``queue limits accept the smallest value one and the shipped defaults`` () =
    let mutable slot = -1
    let small = Pair({ SessionConfig.defaults with TxQueueCells = 1; OrdinaryQueueCells = 1 }, 1, 0.0, 4116)
    Assert.True(small.Client.TryOpenFlow(&slot))
    Assert.True(small.Client.Tx.FillQueueRoom)
    // The defaults stay constructible and unchanged: the guard narrows the domain,
    // it does not retune the shipped policy.
    Assert.Equal(512, SessionConfig.defaults.TxQueueCells)
    Assert.Equal(64, SessionConfig.defaults.OrdinaryQueueCells)
    let defaults = Pair(SessionConfig.defaults, 1, 0.0, 4117)
    Assert.True(defaults.Client.Tx.FillQueueRoom)

[<Fact>]
let ``direct TxHalf rejects non-positive queue limits`` () =
    Assert.Throws<ArgumentException>(fun () -> queueGuardTx 0 None |> ignore) |> ignore
    Assert.Throws<ArgumentException>(fun () -> queueGuardTx -1 None |> ignore) |> ignore
    Assert.Throws<ArgumentException>(fun () -> queueGuardTx 128 (Some 0) |> ignore) |> ignore
    Assert.Throws<ArgumentException>(fun () -> queueGuardTx 128 (Some -1) |> ignore) |> ignore

[<Fact>]
let ``direct TxHalf accepts the smallest queue limits and the defaults`` () =
    let smallest = queueGuardTx 1 (Some 1)
    Assert.True(smallest.FillQueueRoom)
    let defaults = queueGuardTx 512 (Some 64)
    Assert.True(defaults.FillQueueRoom)
    // The omitted optional argument means 64, not "no limit".
    let implicitOrdinary = queueGuardTx 512 None
    Assert.True(implicitOrdinary.FillQueueRoom)

