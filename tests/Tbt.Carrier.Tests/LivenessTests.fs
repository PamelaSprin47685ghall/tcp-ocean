module Tbt.Carrier.Tests.LivenessTests

open System
open System.Net
open System.Net.Sockets
open System.Threading
open Xunit
open Tbt.Contracts
open Tbt.Session
open Tbt.Session.Handshake
open Tbt.Crypto.Bootstrap
open Tbt.Carrier

type private TestClock() =
    member val Now = 0L with get, set
    interface IClock with
        member c.NowNs() = c.Now
        member c.FreshNs() = c.Now

type private Entropy() =
    let random = Random 21
    interface IEntropy with
        member _.Fill(bytes) = random.NextBytes bytes

let private makeCarrier (clock: TestClock) =
    let psk = Array.init 32 (fun i -> byte (i * 11 + 3))
    let config = { SessionConfig.defaults with WindowSteps = 512 }
    let entropy = Entropy()
    let unixMs = 1_000_000L
    let offer = ClientOffer(psk, Guid(Array.create 16 3uy), entropy, uint64 unixMs, 1448, 256)
    let accepted = (ServerOffer([| psk |], entropy, uint16 config.WindowSteps, 256)).TryAccept(ReadOnlySpan offer.Frame, unixMs, 1448)
    let struct (parameters, _) = offer.TryAccept(ReadOnlySpan accepted.Value.Reply).Value
    let bridge = FlowBridge ValueNone
    let session = Session(Role.Client, parameters, bridge, clock, config)
    bridge.Attach session
    let group = new AsyncPollerGroup(1)
    let carrier = SessionCarrier(session, bridge, asyncIo = group)
    carrier.NoPathGraceNs <- 30L
    carrier, group

[<Fact>]
let ``empty grace starts at zero and tolerates clock regression`` () =
    let clock = TestClock()
    let carrier, group = makeCarrier clock
    use cleanup = { new IDisposable with member _.Dispose() = group.Stop() }
    Assert.True(carrier.Alive)
    clock.Now <- 29L
    Assert.True(carrier.Alive)
    clock.Now <- 30L
    Assert.False(carrier.Alive)
    clock.Now <- -1L
    Assert.True(carrier.Alive)
    carrier.Close()

[<Fact>]
let ``dequeued add remains alive until publication and close releases its path`` () =
    let clock = TestClock()
    let carrier, group = makeCarrier clock
    use cleanup = { new IDisposable with member _.Dispose() = group.Stop() }
    clock.Now <- 100L
    Assert.False(carrier.Alive)
    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    let mutable pathId = 7us
    let mutable frameLength = 0
    let mutable closes = 0
    let path =
        { new IPath with
            member _.PathId with get () = pathId and set v = pathId <- v
            member _.FrameLength
                with get () = frameLength
                and set v =
                    frameLength <- v
                    entered.Set()
                    if not (release.Wait(5000)) then failwith "path setup timed out"
            member _.Alive = true
            member _.Attach(_) = ()
            member _.Backlog with set (_: int) = ()
            member _.Watch(_, _) = ()
            member _.Receive(_) = ()
            member _.CanBeginFrame = false
            member _.TryBeginFrame(_) = false
            member _.CommitFrame() = ()
            member _.CommitFrameDeferred() = ()
            member _.FlushTxWake() = ()
            member _.Close() = Interlocked.Increment(&closes) |> ignore
            member _.UnsentBytes = 0 }
    carrier.AddPath path
    Assert.Equal(1, carrier.PathOpsPending)
    Assert.True(carrier.Alive)
    let mutable failure: exn = null
    let owner =
        Thread(fun () ->
            try
                use poller = new Poller()
                carrier.Watch poller
                carrier.Watch poller
            with e -> failure <- e)
    owner.Start()
    try
        Assert.True(entered.Wait(5000), "owner did not dequeue the add")
        Assert.Equal(1, carrier.PathOpsPending)
        Assert.Equal(0, carrier.PathCount)
        Assert.True(carrier.Alive, "dequeued path must keep the carrier alive")
        carrier.RequestClose()
    finally
        release.Set()
        Assert.True(owner.Join(5000), "owner did not finish")
    Assert.Null(failure)
    Assert.Equal(0, carrier.PathOpsPending)
    Assert.Equal(0, carrier.PathCount)
    Assert.Equal(1, closes)

/// A connected loopback pair plus the async link that took over one end. The IO group is
/// never started, so nothing drains the transmit ring: every assertion below observes the
/// producer-side contract only, which is exactly the part `CommitFrameDeferred` changes.
let private makeLoopbackLink (slots: int) =
    let listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    listener.Bind(IPEndPoint(IPAddress.Loopback, 0))
    listener.Listen 1
    let peer = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    peer.Connect listener.LocalEndPoint
    let server = listener.Accept()
    listener.Dispose()
    let group = new AsyncPollerGroup(1)
    let channel = new RxChannel()
    let link = PathLink(peer, NoNotSentProbe())
    (link :> IPath).FrameLength <- 256
    let path = AsyncPathLink.TakeOver(link, group, channel, slots)
    path, group, channel, server

[<Fact>]
let ``deferred commits fill the ring without a wake and a repeated flush stays a no-op`` () =
    let path, group, channel, server = makeLoopbackLink 4
    use cleanup =
        { new IDisposable with
            member _.Dispose() =
                group.Stop()
                (channel :> IDisposable).Dispose()
                server.Dispose() }
    let frameLength = int64 path.Length
    // Nothing committed yet: the ring is idle.
    Assert.Equal(0L, path.PendingTxBytes)
    Assert.True path.HasTxSpace
    // Four deferred commits fill a four-slot ring. No wake is delivered, so the socket never
    // sees a send: the deferred path publishes the ring slot and stops there.
    for _ in 1 .. 4 do
        let mutable frame = Span<byte>.Empty
        Assert.True((path :> IPath).TryBeginFrame(&frame), "a free slot must admit a frame")
        frame.Clear()
        path.CommitFrameDeferred()
    Assert.Equal(4L * frameLength, path.PendingTxBytes)
    Assert.False(path.HasTxSpace, "a full ring must report no space")
    Assert.Equal(0L, path.SendAttempts)
    // Flushing a batch is idempotent: the first call consults the pending flag, later calls
    // cost one cached read and must not fail, reset the ring, or reach the socket.
    path.FlushTxWake()
    path.FlushTxWake()
    path.FlushTxWake()
    Assert.Equal(4L * frameLength, path.PendingTxBytes)
    // A full ring refuses the next frame instead of overwriting a committed slot.
    let mutable overflow = Span<byte>.Empty
    Assert.False((path :> IPath).TryBeginFrame(&overflow))

[<Fact>]
let ``immediate commit keeps its synchronous wake and publishes the frame`` () =
    let path, group, channel, server = makeLoopbackLink 4
    use cleanup =
        { new IDisposable with
            member _.Dispose() =
                group.Stop()
                (channel :> IDisposable).Dispose()
                server.Dispose() }
    let frameLength = int64 path.Length
    let mutable frame = Span<byte>.Empty
    Assert.True((path :> IPath).TryBeginFrame(&frame))
    frame.Clear()
    // CommitFrame is the historical contract: publish plus wake in one call. A lone caller
    // must never depend on somebody else flushing.
    (path :> IPath).CommitFrame()
    Assert.Equal(frameLength, path.PendingTxBytes)
    Assert.True path.HasTxSpace

/// A path stub with no socket: the carrier only reads its identity and `UnsentBytes`.
let private stubPath (unsent: int) =
    let mutable pathId = 0us
    let mutable frameLength = 0
    { new IPath with
        member _.PathId with get () = pathId and set v = pathId <- v
        member _.FrameLength with get () = frameLength and set v = frameLength <- v
        member _.Alive = true
        member _.Attach(_) = ()
        member _.Backlog with set (_: int) = ()
        member _.Watch(_, _) = ()
        member _.Receive(_) = ()
        member _.CanBeginFrame = false
        member _.TryBeginFrame(_) = false
        member _.CommitFrame() = ()
        member _.CommitFrameDeferred() = ()
        member _.FlushTxWake() = ()
        member _.Close() = ()
        member _.UnsentBytes = unsent }

[<Fact>]
let ``health and class snapshots stay index-aligned for one published path set`` () =
    // The two arrays are published as one immutable value. A torn pair used to be repaired by
    // joining ids (O(n*m)); this asserts the invariant that made the join unnecessary: index i
    // describes the same path in both arrays, so `PlateauIds` can read them pairwise.
    let clock = TestClock()
    let psk = Array.init 32 (fun i -> byte (i * 11 + 3))
    let config = { SessionConfig.defaults with WindowSteps = 512 }
    let entropy = Entropy()
    let unixMs = 1_000_000L
    let offer = ClientOffer(psk, Guid(Array.create 16 3uy), entropy, uint64 unixMs, 1448, 256)
    let accepted =
        (ServerOffer([| psk |], entropy, uint16 config.WindowSteps, 256))
            .TryAccept(ReadOnlySpan offer.Frame, unixMs, 1448)
    let struct (parameters, _) = offer.TryAccept(ReadOnlySpan accepted.Value.Reply).Value
    let bridge = FlowBridge ValueNone
    let session = Session(Role.Client, parameters, bridge, clock, config)
    bridge.Attach session
    // No async IO group: posted path ops are applied on this thread, so no owner loop is needed.
    let carrier = SessionCarrier(session, bridge)
    carrier.AddPath(stubPath 0)
    carrier.AddPath(stubPath 7)
    carrier.AddPath(stubPath 3)
    carrier.RefreshHealthNow()
    let health = carrier.SnapshotPathHealth()
    let classes = carrier.SnapshotClass()
    Assert.Equal(3, health.Length)
    Assert.Equal(health.Length, classes.Length)
    for i in 0 .. health.Length - 1 do
        let struct (hid, _) = health.[i]
        let struct (cid, _) = classes.[i]
        Assert.Equal(hid, cid)
    // The plateau scan reads the same pair; every id it returns must come from that set.
    let ids = carrier.PlateauIds()
    Assert.All(
        ids,
        fun id ->
            Assert.True(
                Array.exists (fun (struct (hid, _)) -> hid = id) health,
                "a plateau id must come from the published path set"
            ))
    carrier.Close()

[<Fact>]
let ``describe reports an unknown baseline rtt as a dash and partitions output by lane`` () =
    // Two contracts this pins, both of which regressed in production before:
    //   * `minrtt_ms=-` must be decided by the single predicate `Tx.HasMinRttNs`, never by a
    //     second raw `= Int64.MaxValue` compare that can drift from it;
    //   * interactive frames are their own lane, so `frames_out` still partitions as
    //     gate1 + gate2 + gateU + control instead of silently losing them into "never admitted".
    let clock = TestClock()
    let carrier, group = makeCarrier clock
    use cleanup = { new IDisposable with member _.Dispose() = group.Stop() }
    let line = carrier.Describe()
    Assert.Contains("minrtt_ms=-", line)
    Assert.Contains("gateU=0", line)
    Assert.Contains(" gate1=", line)
    Assert.Contains(" gate2=", line)
    carrier.Close()
