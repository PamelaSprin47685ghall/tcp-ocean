module Tbt.Tests.LatencyWave1Tests

open System
open System.Buffers
open System.Collections.Generic
open System.Net
open System.Net.Sockets
open Xunit
open Tbt.Contracts
open Tbt.Codec
open Tbt.Crypto
open Tbt.Wire
open Tbt.Session
open Tbt.Carrier
open Tbt.Crypto.Bootstrap

type private TestClock() =
    let mutable now = 1_000_000_000L
    member _.Advance(ns: int64) = now <- now + ns
    interface IClock with
        member _.NowNs() = now
        member _.FreshNs() = now

let private makeTxHalf () =
    let clock = TestClock()
    let s = 1024
    let key = Array.init 32 byte
    let send = KeyTable()
    send.Install(0u, ReadOnlySpan key, 0UL)
    let sealer = CellSealer(Direction.Up, s, send, NoHeaderMask())
    let enc = WindowStepEncoder(s, 16)
    let tx = TxHalf(Direction.Up, s, CodeField.Gf2, enc :> ICodecEncoder, sealer, 0.0, false, 0.0, 0.5, 0.0, 1.0, 64, 16, 256, clock, useWindowCodec = true)
    tx.InitialGrant 16UL
    tx, s

[<Fact>]
let ``interactive source seals partial bulk step into bulk queue instead of mixing into urgent`` () =
    let tx, s = makeTxHalf ()
    // Fill 10 bulk sources into an open bulk step (step 0).
    for i in 0 .. 9 do
        let mutable sym = Span<byte>.Empty
        Assert.True(tx.TryBeginSource(&sym, false))
        sym.[Layout.EnvelopeLength] <- byte (0x10 + i)
        let e = { FlowSlot = 1uy; FlowGeneration = 1u; Flags = StreamFlags.None; RealLength = 1; StreamOffset = uint64 i }
        tx.CommitSource(e, false) |> ignore
    Assert.Equal(10, tx.OpenStepCells)
    Assert.Equal(0, tx.UrgentQueued)
    Assert.Equal(0, tx.Queued)

    // Admit 1 interactive source: it must seal the 10-cell bulk step into the bulk queue
    // and open its own clean urgent step so the interactive cell is never behind 10 bulk cells.
    let mutable interSym = Span<byte>.Empty
    Assert.True(tx.TryBeginSource(&interSym, true))
    interSym.[Layout.EnvelopeLength] <- 0xEEuy
    let interEnv = { FlowSlot = 2uy; FlowGeneration = 1u; Flags = StreamFlags.None; RealLength = 1; StreamOffset = 0UL }
    let interStep = tx.CommitSource(interEnv, true)
    tx.FlushUrgent()

    Assert.Equal(1UL, interStep)
    Assert.Equal(0, tx.OpenStepCells)
    Assert.True(tx.UrgentQueued <= 4, sprintf "expected isolated urgent step (<=4 cells), got %d" tx.UrgentQueued)
    Assert.True(tx.Queued - tx.UrgentQueued >= 10, sprintf "expected 10 bulk cells to remain in bulk queue, got bulk=%d (total=%d, urgent=%d)" (tx.Queued - tx.UrgentQueued) tx.Queued tx.UrgentQueued)
    Assert.True(tx.Queued >= 11, sprintf "bulk 10 cells + interactive step must all be queued, got %d" tx.Queued)

    let frame = Array.zeroCreate<byte> (Layout.frameLength s)
    Assert.True(tx.TryRenderNext(Span frame, 0us, 0UL, 16us, 0us, false))
    Assert.True(tx.LastRenderedWasInteractive)

[<Fact>]
let ``RxChannel prioritizes pre-opened control and EndOfBurst frames ahead of queued bulk frames`` () =
    use ch = new RxChannel()
    let deliveredCounters = List<uint64>()
    let owner =
        { new IPathOwner with
            member _.OnFrame(_, _) = 0UL
            member _.Frontier = 0UL
            member _.ProduceFill(_, _) = false
            member _.Fail(_) = () }
    ch.OnPreOpened <- PreOpenedHandler(fun _ _ counter ->
        deliveredCounters.Add counter
        0UL)

    let makeFrame (cellType: CellType) (flags: byte) (counter: uint64) =
        let len = Layout.frameLength 1024
        let buf = ArrayPool<byte>.Shared.Rent len
        Array.Clear(buf, 0, len)
        buf.[Layout.MetaOffset] <- byte cellType
        buf.[Layout.MetaOffset + 1] <- flags
        RxFrame(0us, buf, len, true, counter)

    // Enqueue 50 bulk Data frames (Flags = 0) first.
    for i in 1UL .. 50UL do
        Assert.True(ch.TryEnqueue(makeFrame CellType.Data 0uy i))
    // Enqueue 1 WinAck and 1 EndOfBurst interactive Data frame after all 50 bulk frames.
    Assert.True(ch.TryEnqueue(makeFrame CellType.WinAck 0uy 1001UL))
    Assert.True(ch.TryEnqueue(makeFrame CellType.Data 1uy 1002UL))
    Assert.Equal(52, ch.Count)

    // Draining budget = 2 must deliver the two high-priority frames first.
    let firstTwo = ch.Drain(owner, 2)
    Assert.Equal(2, firstTwo)
    Assert.Equal<uint64[]>([| 1001UL; 1002UL |], deliveredCounters.ToArray())

    // Draining the rest delivers all 50 bulk frames cleanly and empties the channel.
    let rest = ch.Drain(owner, 100)
    Assert.Equal(50, rest)
    Assert.Equal(0, ch.Count)
    Assert.False(ch.HasItems)

[<Fact>]
let ``FlowBridge flushes sub-symbol interactive writes immediately while batching full-symbol bulk writes`` () =
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let ep = listener.LocalEndpoint :?> IPEndPoint
    let bridge = FlowBridge(ValueSome(ep :> EndPoint))
    let keys =
        SessionKeys(Array.create 32 1uy, Array.create 32 2uy, Array.create 32 3uy,
            Guid.NewGuid(), Guid.NewGuid(), 0x02uy, Layout.frameLength 1024, Array.create 32 4uy, Array.create 32 5uy)
    let sp = { Keys = keys; Symbol = 1024; Caps = 0us; Grant0 = 16us }
    let clock = TestClock()
    let session = Session(Role.Server, sp, bridge :> IFlowPort, clock, SessionConfig.defaults)
    bridge.Attach session
    let port = bridge :> IFlowPort
    port.Open(0, 1u)
    use peerSock = listener.AcceptSocket()
    peerSock.ReceiveTimeout <- 2000

    // Complete non-blocking connect if still in progress.
    let sw = Diagnostics.Stopwatch.StartNew()
    while bridge.Writers.NextUp -1 >= 0 && sw.ElapsedMilliseconds < 1000L do
        bridge.OnWritable 0
        Threading.Thread.Sleep 5

    // 1) Sub-symbol write (64B ping response) must flush immediately without calling bridge.Flush().
    let smallPayload = Array.init 64 (fun i -> byte (i + 1))
    Assert.Equal(64, port.Write(0, ReadOnlySpan smallPayload))
    let rxSmall = Array.zeroCreate<byte> 64
    let nSmall = peerSock.Receive(rxSmall)
    Assert.Equal(64, nSmall)
    Assert.Equal<byte[]>(smallPayload, rxSmall)

    // 2) Full-symbol bulk write (1300B) stays staged until Flush() (avoiding per-frame syscalls).
    let bulkPayload = Array.create 1300 0x5Auy
    Assert.Equal(1300, port.Write(0, ReadOnlySpan bulkPayload))
    Assert.False(peerSock.Poll(20_000, SelectMode.SelectRead), "full-symbol bulk chunk should remain staged before Flush")
    bridge.Flush()
    let rxBulk = Array.zeroCreate<byte> 1300
    let mutable got = 0
    while got < 1300 do
        got <- got + peerSock.Receive(rxBulk, got, 1300 - got, SocketFlags.None)
    Assert.Equal(1300, got)
    bridge.CloseAll()

[<Fact>]
let ``AsyncPathLink urgent TX ring preempts queued bulk frames without tearing frame boundaries`` () =
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let ep = listener.LocalEndpoint :?> IPEndPoint
    use clientSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    clientSock.Connect(ep)
    use serverSock = listener.AcceptSocket()
    serverSock.ReceiveTimeout <- 2000

    let fl = 128
    let syncLink = PathLink(clientSock, NoNotSentProbe())
    syncLink.PathId <- 7us
    syncLink.FrameLength <- fl
    let group = AsyncPollerGroup(1)
    use rxChan = new RxChannel()
    let asyncLink = AsyncPathLink.TakeOver(syncLink, group, rxChan, 16)
    let path = asyncLink :> IPath
    let urgent = asyncLink :> IUrgentPath
    let io = asyncLink :> IPathIo

    // Queue 4 bulk frames first (before IO pumps them).
    for b in 1 .. 4 do
        let mutable f = Span<byte>.Empty
        Assert.True(path.TryBeginFrame(&f))
        f.Fill(byte (0xB0 + b))
        path.CommitFrameDeferred()

    // Queue 1 urgent frame after all 4 bulk frames.
    let mutable uf = Span<byte>.Empty
    Assert.True(urgent.CanBeginUrgentFrame)
    Assert.True(urgent.TryBeginUrgentFrame(&uf))
    uf.Fill(0xE1uy)
    urgent.CommitUrgentFrame()

    io.PumpTx()

    let expected = [| 0xE1uy; 0xB1uy; 0xB2uy; 0xB3uy; 0xB4uy |]
    let buf = Array.zeroCreate<byte> (expected.Length * fl)
    let mutable got = 0
    while got < buf.Length do
        got <- got + serverSock.Receive(buf, got, buf.Length - got, SocketFlags.None)
    for i in 0 .. expected.Length - 1 do
        for k in 0 .. fl - 1 do
            Assert.Equal(expected.[i], buf.[i * fl + k])
    asyncLink.Close()
