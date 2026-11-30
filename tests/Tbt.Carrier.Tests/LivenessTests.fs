module Tbt.Carrier.Tests.LivenessTests

open System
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
