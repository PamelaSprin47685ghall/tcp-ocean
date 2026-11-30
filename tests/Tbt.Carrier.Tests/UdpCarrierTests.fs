/// Unit tests for the UDP carrier's phase-1 primitives, driven directly: no network
/// namespace, no child process, and no poller. The demux owns a real datagram socket
/// because its contract is socket-level (a datagram from an unbound peer must be
/// buffered, not delivered; a bound peer must receive it verbatim), so both ends bind
/// 127.0.0.1:0 inside this process.
module Tbt.Carrier.Tests.UdpCarrierTests

open System
open System.Collections
open System.Collections.Generic
open System.Diagnostics
open System.Net
open System.Net.Sockets
open System.Reflection
open System.Threading
open Xunit
open Tbt.Carrier

/// Collects what a path hands its owner, and a Fail the path must never make.
[<Sealed>]
type private Recorder() =
    member val Frames = ResizeArray<byte[]>()
    member val Failures = ResizeArray<string>()
    interface IPathOwner with
        member o.OnFrame(_, frame) =
            o.Frames.Add(frame.ToArray())
            0UL
        member _.ProduceFill(_, _) = false
        member _.Frontier = 0UL
        member o.Fail(reason) = o.Failures.Add reason

let private udpSocket () =
    let s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
    s.Bind(IPEndPoint(IPAddress.Loopback, 0))
    s

/// The demux's socket must be non-blocking exactly as the server leaves it: Drain reads
/// until the socket would block, so a blocking socket would hang the test after the last
/// datagram instead of returning.
let private demuxSocket () =
    let s = udpSocket ()
    s.Blocking <- false
    s

let private addressOf (s: Socket) = s.LocalEndPoint :?> IPEndPoint

let private sendTo (peer: Socket) (target: IPEndPoint) (payload: byte[]) =
    peer.SendTo(payload, SocketFlags.None, target) |> ignore

/// Loopback delivery is asynchronous to the reader, so one Drain can legitimately see
/// nothing. Pump until at least `want` datagrams were read or a bounded deadline passes,
/// then return how many were read: deterministic under load, and never a fixed sleep.
let private drainSome (d: UdpDemux) (classify: IPEndPoint -> byte[] -> (byte[] -> unit) voption) (want: int) =
    let clock = Stopwatch.StartNew()
    let mutable total = 0
    while total < want && clock.ElapsedMilliseconds < 3000L do
        total <- total + d.Drain classify
        if total < want then Thread.Sleep 1
    total

let private drainAtLeast (d: UdpDemux) (classify: IPEndPoint -> byte[] -> (byte[] -> unit) voption) (want: int) =
    Assert.Equal(want, drainSome d classify want)

let private decline (_: IPEndPoint) (_: byte[]) : (byte[] -> unit) voption = ValueNone

/// F# structural equality on byte[] is element-wise, so a payload check cannot pass on
/// a reference comparison or on a truncated buffer.
let private sameBytes (expected: byte[]) (actual: byte[]) =
    Assert.True((expected = actual), sprintf "expected %A, got %A" expected actual)

// --- demux: routing, bounded pending state, retry ---------------------------------

[<Fact>]
let ``demux delivers a bound peer datagram verbatim`` () =
    use demuxSock = demuxSocket ()
    use peer = udpSocket ()
    let d = UdpDemux(demuxSock)
    let got = ResizeArray<byte[]>()
    d.Register(addressOf peer, fun data -> got.Add data)
    sendTo peer (addressOf demuxSock) [| 1uy; 2uy; 3uy |]
    sendTo peer (addressOf demuxSock) [| 9uy |]
    drainAtLeast d decline 2
    Assert.Equal(2, got.Count)
    sameBytes [| 1uy; 2uy; 3uy |] got.[0]
    sameBytes [| 9uy |] got.[1]

/// A zero-length datagram is legal on the wire, and Drain must hand it over as an empty
/// frame (the session rejects it, not the demux) without swallowing the datagrams queued
/// behind it: a datagram socket returns 0 for a legitimate empty datagram, not EOF.
[<Fact>]
let ``demux keeps delivering after a zero-length datagram`` () =
    use demuxSock = demuxSocket ()
    use peer = udpSocket ()
    let d = UdpDemux(demuxSock)
    let got = ResizeArray<byte[]>()
    d.Register(addressOf peer, fun data -> got.Add data)
    sendTo peer (addressOf demuxSock) [||]
    sendTo peer (addressOf demuxSock) [| 5uy |]
    drainAtLeast d decline 2
    Assert.Equal(2, got.Count)
    Assert.Equal(0, got.[0].Length)
    sameBytes [| 5uy |] got.[1]

/// A peer that no session owns yet (its JOIN has not been classified) is buffered, not
/// dropped. Binding it drops that buffer: the classifier already consumed the arrival as
/// the bootstrap, so replaying it as data would inject a pre-handshake frame.
[<Fact>]
let ``demux buffers an unclassified peer and drops the buffer when it binds`` () =
    use demuxSock = demuxSocket ()
    use peer = udpSocket ()
    let d = UdpDemux(demuxSock)
    sendTo peer (addressOf demuxSock) [| 1uy |]
    drainAtLeast d decline 1
    Assert.Equal(1, d.PendingCount)
    let got = ResizeArray<byte[]>()
    d.Register(addressOf peer, fun data -> got.Add data)
    Assert.Equal(0, d.PendingCount)
    Assert.Empty got
    sendTo peer (addressOf demuxSock) [| 2uy |]
    drainAtLeast d decline 1
    Assert.Equal(1, got.Count)
    sameBytes [| 2uy |] got.[0]

/// RetryPending is the recovery path for a JOIN that arrived before its session state:
/// it must re-offer the *earliest* buffered datagram (the bootstrap, which the classifier
/// consumes) and then route the peer, so no later datagram replays a handshake.
[<Fact>]
let ``demux retries with the earliest buffered datagram, then routes the peer`` () =
    use demuxSock = demuxSocket ()
    use peer = udpSocket ()
    let d = UdpDemux(demuxSock)
    let peerEp = addressOf peer
    sendTo peer (addressOf demuxSock) [| 10uy |]
    sendTo peer (addressOf demuxSock) [| 11uy |]
    drainAtLeast d decline 2
    Assert.Equal(1, d.PendingCount)
    let offered = ResizeArray<byte[]>()
    let routed = ResizeArray<byte[]>()
    let classify (ep: IPEndPoint) (data: byte[]) =
        offered.Add data
        if ep = peerEp && data.[0] = 10uy then ValueSome(fun (frame: byte[]) -> routed.Add frame)
        else ValueNone
    d.RetryPending classify
    Assert.Equal(1, offered.Count)
    sameBytes [| 10uy |] offered.[0]
    Assert.Equal(0, d.PendingCount)
    // Bound now: the next datagram must go straight to the sink, never to the classifier.
    let strict (_: IPEndPoint) (_: byte[]) : (byte[] -> unit) voption =
        failwith "a bound peer must never be offered to classify"
    sendTo peer (addressOf demuxSock) [| 12uy |]
    drainAtLeast d strict 1
    Assert.Equal(1, routed.Count)
    sameBytes [| 12uy |] routed.[0]

/// Unauthenticated traffic must not grow the demux without bound: at 256 unclassified
/// peers a new peer is refused (that handshake fails and the client re-sends), so junk
/// traffic costs a fixed ceiling instead of memory.
[<Fact>]
let ``demux bounds unclassified peers at 256 and drops one beyond the cap`` () =
    use demuxSock = demuxSocket ()
    let d = UdpDemux(demuxSock)
    let target = addressOf demuxSock
    // Every sender stays bound until the drain: a closed UDP socket's ephemeral port can
    // be reused at once (no TIME_WAIT), which would merge two peers and make the count
    // flaky. 257 open sockets is the smallest set that proves the 256 cap.
    let peers = ResizeArray<Socket>()
    let mutable read = 0
    try
        for i in 1 .. 257 do
            let p = udpSocket ()
            peers.Add p
            sendTo p target [| 7uy |]
            // Drain while sending: one 257-datagram burst could overflow the demux
            // socket's receive buffer, turning a memory-bound assertion into a
            // kernel-drop assertion.
            if i % 32 = 0 then read <- read + drainSome d decline (i - read)
        read <- read + drainSome d decline (257 - read)
        Assert.Equal(257, read)
        Assert.Equal(256, d.PendingCount)
    finally
        for p in peers do p.Dispose()

/// The per-peer datagram buffer is the other memory bound junk traffic can push on:
/// 4 frames per unclassified peer. Its capacity is a private literal, so this test pins
/// the stored structure rather than restating the number, and it fails loudly (never
/// skips) when the buffer moves, so a rename cannot quietly retire the bound.
[<Fact>]
let ``demux keeps at most four datagrams per unclassified peer`` () =
    use demuxSock = demuxSocket ()
    use peer = udpSocket ()
    let d = UdpDemux(demuxSock)
    for i in 1 .. 8 do
        sendTo peer (addressOf demuxSock) [| byte i |]
    drainAtLeast d decline 8
    Assert.Equal(1, d.PendingCount)
    let pendingField =
        typeof<UdpDemux>.GetFields(BindingFlags.NonPublic ||| BindingFlags.Instance)
        |> Array.tryFind (fun f -> f.Name.StartsWith("pending", StringComparison.Ordinal))
        |> Option.defaultWith (fun () ->
            failwith "UdpDemux no longer stores a `pending` table; the per-peer bound moved, update this test")
    let table = pendingField.GetValue d :?> IDictionary
    let entry = table.[box (addressOf peer)]
    let framesField =
        entry.GetType().GetFields(BindingFlags.Public ||| BindingFlags.Instance)
        |> Array.tryFind (fun f -> f.Name = "Item2")
        |> Option.defaultWith (fun () ->
            failwith "the pending table no longer stores (first seen, frames); update this test")
    let frames = framesField.GetValue entry :?> Queue<byte[]>
    Assert.Equal(4, frames.Count)
    sameBytes [| 1uy |] (frames.Peek())

// --- server path: frame custody, send outcomes, bounded delivery -------------------

let private serverPath (sendFrame: IPEndPoint -> ReadOnlyMemory<byte> -> UdpSendOutcome) (removed: ResizeArray<IPEndPoint>) remote =
    UdpServerPath(sendFrame, (fun ep -> removed.Add ep), remote)

/// A frame is one datagram: the send must carry exactly FrameLength bytes (never the
/// whole 1518-byte transmit buffer) and only the frame area the session filled.
[<Fact>]
let ``server path sends exactly one frame of the advertised length`` () =
    let sent = ResizeArray<byte[]>()
    let removed = ResizeArray<IPEndPoint>()
    let remote = IPEndPoint(IPAddress.Loopback, 4444)
    let sendFrame (_: IPEndPoint) (m: ReadOnlyMemory<byte>) =
        sent.Add(m.ToArray())
        UdpSent
    let path = serverPath sendFrame removed remote
    let p = path :> IPath
    p.FrameLength <- 1087
    let mutable span = Span<byte>.Empty
    Assert.True(p.TryBeginFrame(&span))
    Assert.Equal(1087, span.Length)
    span.[0] <- 42uy
    span.[1086] <- 7uy
    p.CommitFrame()
    Assert.Equal(1, sent.Count)
    Assert.Equal(1087, sent.[0].Length)
    Assert.Equal(42uy, sent.[0].[0])
    Assert.Equal(7uy, sent.[0].[1086])
    Assert.True p.Alive
    Assert.True p.CanBeginFrame
    Assert.Empty removed

/// A full send buffer is not a lost frame: the frame stays pending (TxIdle false) and no
/// second frame is admitted until it goes out, or a send round would interleave two
/// frames into one transmit buffer.
[<Fact>]
let ``a would-block send keeps the frame pending and admits no second frame`` () =
    let mutable calls = 0
    let removed = ResizeArray<IPEndPoint>()
    let remote = IPEndPoint(IPAddress.Loopback, 4445)
    let sendBlocked (_: IPEndPoint) (_: ReadOnlyMemory<byte>) =
        calls <- calls + 1
        UdpWouldBlock
    let path = serverPath sendBlocked removed remote
    let p = path :> IPath
    p.FrameLength <- 200
    let mutable span = Span<byte>.Empty
    Assert.True(p.TryBeginFrame(&span))
    p.CommitFrame()
    Assert.Equal(1, calls)
    Assert.True p.Alive
    Assert.False p.CanBeginFrame
    let mutable second = Span<byte>.Empty
    Assert.False(p.TryBeginFrame(&second))
    Assert.Equal(0, second.Length)
    Assert.Empty removed

/// A datagram send error (ICMP port unreachable on a departed peer) means the path is
/// gone: it closes, drops its routing entry exactly once, and admits no more frames.
[<Fact>]
let ``a failed send closes the path and drops its routing once`` () =
    let removed = ResizeArray<IPEndPoint>()
    let remote = IPEndPoint(IPAddress.Loopback, 4446)
    let sendFailed (_: IPEndPoint) (_: ReadOnlyMemory<byte>) = UdpFailed
    let path = serverPath sendFailed removed remote
    let p = path :> IPath
    p.FrameLength <- 100
    let mutable span = Span<byte>.Empty
    Assert.True(p.TryBeginFrame(&span))
    p.CommitFrame()
    Assert.False p.Alive
    Assert.False p.CanBeginFrame
    Assert.Equal(1, removed.Count)
    Assert.Equal(remote, removed.[0])

/// The receive queue is bounded at 64 and keeps the oldest: past the cap the newest
/// datagram is dropped (honest UDP loss) instead of blocking the reactor that feeds
/// every path on the shared socket. Order matters: a reordering would corrupt the
/// session's frame sequence.
[<Fact>]
let ``server path delivers at most 64 queued datagrams in arrival order`` () =
    let removed = ResizeArray<IPEndPoint>()
    let remote = IPEndPoint(IPAddress.Loopback, 4447)
    let path = serverPath (fun _ _ -> UdpSent) removed remote
    for i in 1 .. 100 do
        path.EnqueueRx [| byte i |]
    let owner = Recorder()
    (path :> IPath).Attach(owner :> IPathOwner)
    Assert.Equal(64, owner.Frames.Count)
    Assert.Empty owner.Failures
    for i in 0 .. 63 do
        sameBytes [| byte (i + 1) |] owner.Frames.[i]

/// After close nothing is resurrected: datagrams the demux already handed over are not
/// delivered, and later ones are not queued (a closed path must not accumulate memory).
[<Fact>]
let ``a closed server path drops later datagrams instead of queueing them`` () =
    let removed = ResizeArray<IPEndPoint>()
    let remote = IPEndPoint(IPAddress.Loopback, 4448)
    let path = serverPath (fun _ _ -> UdpSent) removed remote
    let p = path :> IPath
    path.EnqueueRx [| 1uy |]
    p.Close()
    Assert.False p.Alive
    path.EnqueueRx [| 2uy |]
    let owner = Recorder()
    p.Attach(owner :> IPathOwner)
    Assert.Empty owner.Frames
    Assert.Equal(1, removed.Count)
    Assert.Equal(remote, removed.[0])

/// The client path's only death signal is a send error (a connected UDP socket surfaces
/// ICMP unreachable that way). A send on a socket that cannot send must kill the path,
/// so PathPool rejoins the id instead of retrying a dead tuple forever.
[<Fact>]
let ``client path dies when its send fails`` () =
    use socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
    let path = UdpClientPath(socket)
    let p = path :> IPath
    p.FrameLength <- 64
    let mutable span = Span<byte>.Empty
    Assert.True(p.TryBeginFrame(&span))
    p.CommitFrame()
    Assert.False p.Alive
    Assert.False p.CanBeginFrame

/// The production death signal: a datagram to a peer that is gone earns ICMP port
/// unreachable, and a connected UDP socket reports it on a later send. Nothing else in
/// the UDP carrier observes a dead peer (there is no handshake and no keepalive at this
/// layer), so this is the only path a lost carrier can take to PathPool.
///
/// 127.0.0.1:1 can hold no listener without privilege, and the kernel generates the
/// unreachable itself, so the only timing here is how soon the error reaches the next
/// send. Bounded retry, 3 s; if the error never arrives the assertion fails with the
/// explanation rather than silently passing.
[<Fact>]
let ``client path dies after its peer reports ICMP unreachable`` () =
    use socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
    socket.Connect(IPEndPoint(IPAddress.Loopback, 1))
    let path = UdpClientPath(socket)
    let p = path :> IPath
    p.FrameLength <- 64
    let clock = Stopwatch.StartNew()
    while p.Alive && clock.ElapsedMilliseconds < 3000L do
        let mutable span = Span<byte>.Empty
        if p.TryBeginFrame(&span) then p.CommitFrame()
        if p.Alive then Thread.Sleep 5
    Assert.False(p.Alive, "a connected UDP socket to a closed port never reported ICMP unreachable")
