module Tbt.Tests.ServerJoinRealTests

// The server's JOIN rule at the level the server runs it: real `SessionCarrier`, real
// `JoinAdmission`, real JOIN frames, and a path that records what was done to it.
//
// `ServerJoinTests` pins what the rule *decides* from four booleans, and `JoinTests` pins
// `JoinAdmission.Decide` itself. Neither proves the glue that the server loop actually executes:
// which list is searched first, that a retired entry is decided with `retired = true`, that a
// refusal replies a MAC'd ack and closes the path, that an accept attaches the path, and that a
// frame belonging to no session is left alone rather than answered. That glue is
// `Tbt.Cli.Server.decideJoin` / `tryJoinAnyOf` — the same functions the loop calls, not a copy.

open System
open System.Net
open System.Net.Sockets
open Xunit
open Tbt.Carrier
open Tbt.Crypto
open Tbt.Session
open Tbt.Session.Handshake
open Tbt.Tests.SessionTests
open Tbt.Cli.Server

/// A path that only records. `PathId` is settable because an accept assigns the session's id.
type private RecordingPath(id: uint16) =
    let mutable pathId = id
    let replies = ResizeArray<byte[]>()
    let mutable closes = 0
    member _.Replies = replies
    member _.Closes = closes
    interface IPath with
        member _.PathId with get () = pathId and set v = pathId <- v
        member _.FrameLength with get () = 0 and set (_: int) = ()
        member _.Alive = true
        member _.Attach(_: IPathOwner) = ()
        member _.Backlog with set (_: int) = ()
        member _.Watch(_: Poller, _: bool) = ()
        member _.Receive(_: Poller) = ()
        member _.UnsentBytes = 0
        member _.CanBeginFrame = true
        member _.TryBeginFrame(_: byref<Span<byte>>) = false
        member _.CommitFrame() = ()
        member _.CommitFrameDeferred() = ()
        member _.FlushTxWake() = ()
        member _.Close() = closes <- closes + 1

/// One server-side session with no local socket: enough for `Alive`, capacity, path state and the
/// close transitions, with no traffic and no threads.
let private serverSession (clock: ManualClock) =
    let pair = Pair({ SessionConfig.defaults with WindowSteps = 512 }, 1, 0.0, 21)
    let p = pair.ClientParams
    let bridge = FlowBridge ValueNone
    let session = Session(Role.Server, p, bridge, clock, { SessionConfig.defaults with WindowSteps = 512 })
    bridge.Attach session
    session, p, bridge

let private targetFor (session: Session) (bridge: FlowBridge) (p: SessionParams) (maxPaths: int) =
    let carrier = SessionCarrier(session, bridge, uplinkPace = false)
    carrier.NoPathGraceNs <- 30_000_000_000L
    let admission =
        JoinAdmission(p.Keys.PathKey, SeededEntropy 7, ManualClock(), p.Keys.SessionId, p.Symbol, p.Caps,
                      maxPaths, 1448, 288)
    carrier, { Carrier = carrier; Admission = admission }

/// A JOIN for this session's keys, on `path`.
let private offer (p: SessionParams) (path: int) (incarnation: uint32) =
    JoinOffer(p.Keys.PathKey, SeededEntropy (200 + path), p.Keys.SessionId, p.Symbol, p.Caps, 4,
              uint16 path, incarnation, 1448)

let private replies (rp: RecordingPath) = rp.Replies :> seq<byte[]>
let private closedCount (rp: RecordingPath) = rp.Closes

[<Fact>]
let ``an accepted join attaches the path and replies one ack without closing it`` () =
    // The negative control for every refusal below: if this ever rejects, the fix has become worse
    // than the bug. It also pins the accept side effects — id assigned, ack replied, path attached —
    // which `JoinAdmission` alone does not cover.
    let clock = ManualClock()
    let session, p, bridge = serverSession clock
    let carrier, t = targetFor session bridge p 8
    let rp = RecordingPath 0us
    let o = offer p 3 1u
    Assert.Equal(JoinOutcome.Accepted, decideJoin (fun link f -> (link :?> RecordingPath).Replies.Add f) t rp o.Frame false)
    Assert.Equal(1, rp.Replies.Count)
    Assert.True(rp.Replies.[0].Length > 0, "an accept must carry the frozen JOIN_ACK")
    Assert.Equal(0, closedCount rp)
    Assert.True(carrier.HasPath 3us, "an accepted join must attach the path to the session")
    Assert.True(carrier.PathCount >= 1)

[<Fact>]
let ``a link submitted while its path id is closing is closed, not silently dropped`` () =
    // `AddPathNowOpen` re-checks `PathCloseState.Closing` on the session owner, so a link whose id
    // is mid-PATH_CLOSE is not attached (spec 6.10a forbids reusing a closing id). That refusal
    // returns without closing the link, so the socket keeps no owner, no reader and no close: the
    // peer has replaced and attached the path while this end never lists it. The close transaction
    // still owns the id, so the refused add must not clear it either.
    let clock = ManualClock()
    let session, p, bridge = serverSession clock
    let carrier, _ = targetFor session bridge p 8
    Assert.True(session.BeginPathClose(9us, 0uy), "precondition: path 9 starts Idle with control room")
    Assert.Equal(PathCloseState.Closing, session.PathState 9us)
    let closing = RecordingPath 9us
    carrier.AddPath closing
    Assert.False(carrier.HasPath 9us, "a closing id must not be attached")
    Assert.Equal(1, closedCount closing)
    Assert.Equal(PathCloseState.Closing, session.PathState 9us)
    // The same seam, negative control: an Idle id attaches and stays open.
    let idle = RecordingPath 10us
    carrier.AddPath idle
    Assert.True(carrier.HasPath 10us, "an idle id still attaches")
    Assert.Equal(0, closedCount idle)

[<Fact>]
let ``queued join is refused against owner closing state and replayed without replacing incumbent`` () =
    let clock = ManualClock()
    let session, p, bridge = serverSession clock
    let carrier, target = targetFor session bridge p 4
    let incumbent = RecordingPath 3us
    carrier.AddPath incumbent
    let o = offer p 3 1u
    let request = (tryJoin p.Keys.PathKey (ReadOnlySpan o.Frame)).Value
    let inbox = JoinInbox(4, ignore)
    let replacement = RecordingPath 0us
    let mutable outcome = ValueNone
    let queueReply (link: IPath) (bytes: byte[]) = (link :?> RecordingPath).Replies.Add bytes
    Assert.True(inbox.TryOffer(target, replacement, o.Frame, request, 10_000L, fun r -> outcome <- ValueSome r))
    Assert.Empty(replacement.Replies)
    Assert.True(outcome.IsNone)
    Assert.True(session.BeginPathClose(3us, 0uy))
    inbox.Drain(1L, queueReply)
    Assert.Equal(ValueSome JoinOutcome.Refused, outcome)
    Assert.Single(replacement.Replies) |> ignore
    let ack = (o.TryOpen(ReadOnlySpan replacement.Replies.[0])).Value
    Assert.Equal(Join.JoinStatus.SessionClosing, ack.Status)
    Assert.True(carrier.HasPath 3us)
    Assert.Equal(0, closedCount incumbent)
    Assert.Equal(0, closedCount replacement)
    // A refusal remains the pending caller's responsibility after completion.
    let mutable pending = true
    let close () = pending <- false; (replacement :> IPath).Close()
    Assert.True(serviceReplyDrain false false (fun () -> true) (fun () -> IoResult.Progress) close)
    Assert.False(pending)
    Assert.Equal(1, closedCount replacement)
    let replay = RecordingPath 0us
    let mutable replayOutcome = ValueNone
    Assert.True(inbox.TryOffer(target, replay, o.Frame, request, 10_000L, fun r -> replayOutcome <- ValueSome r))
    inbox.Drain(2L, queueReply)
    Assert.Equal(ValueSome JoinOutcome.Refused, replayOutcome)
    Assert.Single(replay.Replies) |> ignore
    Assert.Equal<byte[]>(replacement.Replies.[0], replay.Replies.[0])
    Assert.Equal(0, closedCount replay)
    Assert.True(serviceReplyDrain false false (fun () -> true) (fun () -> IoResult.Progress) (fun () -> (replay :> IPath).Close()))
    Assert.Equal(1, closedCount replay)
    Assert.Equal(0, closedCount incumbent)

[<Fact>]
let ``queued accepted replacement is attached before completion`` () =
    let clock = ManualClock()
    let session, p, bridge = serverSession clock
    let carrier, target = targetFor session bridge p 4
    let incumbent = RecordingPath 3us
    carrier.AddPath incumbent
    let o = offer p 3 1u
    let request = (tryJoin p.Keys.PathKey (ReadOnlySpan o.Frame)).Value
    let inbox = JoinInbox(4, ignore)
    let replacement = RecordingPath 0us
    let mutable outcome = ValueNone
    let mutable attachedAtCompletion = false
    let queueReply (link: IPath) (bytes: byte[]) = (link :?> RecordingPath).Replies.Add bytes
    Assert.True(inbox.TryOffer(target, replacement, o.Frame, request, 10_000L, fun r ->
        attachedAtCompletion <- carrier.HasPath 3us && closedCount incumbent = 1 && closedCount replacement = 0
        outcome <- ValueSome r))
    Assert.Empty(replacement.Replies)
    Assert.True(outcome.IsNone)
    Assert.Equal(0, closedCount incumbent)
    inbox.Drain(1L, queueReply)
    Assert.Equal(ValueSome JoinOutcome.Accepted, outcome)
    Assert.True(attachedAtCompletion)
    Assert.Single(replacement.Replies) |> ignore
    Assert.True((o.TryAccept(ReadOnlySpan replacement.Replies.[0])).IsSome)
    Assert.Equal(1, carrier.PathCount)
    Assert.Equal(1, closedCount incumbent)
    Assert.Equal(0, closedCount replacement)

[<Fact>]
let ``owner-accepted join keeps the authenticated incarnation on the linked path`` () =
    // The owner-inbox branch assigns the path id itself, so it needs the same identity write as
    // the synchronous branch; otherwise an async session reports 0 for every path it hosts.
    use listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    listener.Bind(IPEndPoint(IPAddress.Loopback, 0))
    listener.Listen 1
    use local = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    local.Connect(listener.LocalEndPoint)
    use peer = listener.Accept()
    let clock = ManualClock()
    let session, p, bridge = serverSession clock
    let _, target = targetFor session bridge p 8
    let o = offer p 5 9u
    let request = (tryJoin p.Keys.PathKey (ReadOnlySpan o.Frame)).Value
    let link = new PathLink(local, SocketTuning.probe())
    link.FrameLength <- session.FrameLength
    let inbox = JoinInbox(4, ignore)
    let mutable outcome = ValueNone
    try
        Assert.True(inbox.TryOffer(target, link, o.Frame, request, 10_000L, fun r -> outcome <- ValueSome r))
        inbox.Drain(1L, fun _ _ -> ())
        Assert.Equal(ValueSome JoinOutcome.Accepted, outcome)
        Assert.Equal(5us, link.PathId)
        Assert.Equal(9u, link.Incarnation)
    finally
        bridge.CloseAll()

[<Fact>]
let ``an async path keeps the incarnation it took over`` () =
    // Promotion must not drop the identity: that is what a two-ended rejoin record compares.
    if not Platform.current.Value.HasEpoll then () else
    use listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    listener.Bind(IPEndPoint(IPAddress.Loopback, 0))
    listener.Listen 1
    use local = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    local.Connect(listener.LocalEndPoint)
    use peer = listener.Accept()
    let link = new PathLink(local, SocketTuning.probe())
    link.PathId <- 4us
    link.Incarnation <- 12u
    use channel = new RxChannel()
    let group = new AsyncPollerGroup(1)
    try
        let path = AsyncPathLink.TakeOver(link, group, channel, 16)
        Assert.Equal(12u, path.Incarnation)
        group.Add(path :> IPathIo)
    finally
        group.Stop()

[<Fact>]
let ``failed accepted JOIN seals its inbox and closes queued work`` () =
    let session, p, bridge = serverSession (ManualClock())
    let carrier, target = targetFor session bridge p 4
    let firstOffer = offer p 3 1u
    let secondOffer = offer p 2 1u
    let request (o: JoinOffer) = (tryJoin p.Keys.PathKey (ReadOnlySpan o.Frame)).Value
    let inbox = JoinInbox(4, ignore)
    let first = RecordingPath 0us
    let second = RecordingPath 0us
    let mutable firstResult = ValueNone
    let mutable secondResult = ValueNone
    Assert.True(inbox.TryOffer(target, first, firstOffer.Frame, request firstOffer, 100L, fun r -> firstResult <- ValueSome r))
    Assert.True(inbox.TryOffer(target, second, secondOffer.Frame, request secondOffer, 100L, fun r -> secondResult <- ValueSome r))
    inbox.Drain(1L, fun _ _ -> failwith "cannot queue reply")
    Assert.Equal(ValueSome JoinOutcome.Closed, firstResult)
    Assert.Equal(ValueSome JoinOutcome.Closed, secondResult)
    Assert.Equal(1, closedCount first)
    Assert.Equal(1, closedCount second)
    Assert.True(session.Faulted)
    Assert.Equal(0, carrier.PathCount)
    Assert.Equal(1, target.Admission.Records)
    Assert.False(inbox.TryOffer(target, RecordingPath 0us, secondOffer.Frame, request secondOffer, 100L, ignore))

[<Fact>]
let ``JOIN inbox samples the deadline for every item and retains ownership when wake fails`` () =
    let session, p, bridge = serverSession (ManualClock())
    let _, target = targetFor session bridge p 4
    let one = offer p 2 1u
    let two = offer p 3 1u
    let req (o: JoinOffer) = (tryJoin p.Keys.PathKey (ReadOnlySpan o.Frame)).Value
    let inbox = JoinInbox(4, fun () -> failwith "wake unavailable")
    let first = RecordingPath 0us
    let second = RecordingPath 0us
    let mutable n = 0
    let mutable result = ValueNone
    Assert.True(inbox.TryOffer(target, first, one.Frame, req one, 10L, ignore))
    Assert.True(inbox.TryOffer(target, second, two.Frame, req two, 10L, fun r -> result <- ValueSome r))
    let now () = n <- n + 1; if n = 1 then 1L else 10L
    inbox.DrainWithClock(now, fun link bytes -> (link :?> RecordingPath).Replies.Add bytes)
    Assert.Equal(ValueSome JoinOutcome.Closed, result)
    Assert.Equal(1, closedCount second)
    Assert.Empty(second.Replies)
    Assert.Equal(1, target.Admission.Records)

[<Fact>]
let ``JOIN inbox bounds admission and closes expired or sealed work`` () =
    let clock = ManualClock()
    let session, p, bridge = serverSession clock
    let carrier, target = targetFor session bridge p 8
    let offer1 = offer p 3 1u
    let request = (tryJoin p.Keys.PathKey (ReadOnlySpan offer1.Frame)).Value
    let inbox = JoinInbox(1, ignore)
    let expired = RecordingPath 0us
    let overflow = RecordingPath 0us
    let mutable completed = ValueNone
    Assert.True(inbox.TryOffer(target, expired, offer1.Frame, request, 10L, fun r -> completed <- ValueSome r))
    Assert.False(inbox.TryOffer(target, overflow, offer1.Frame, request, 10L, ignore))
    Assert.Equal(0, target.Admission.Records)
    inbox.Drain(10L, fun _ _ -> failwith "expired JOIN must not reply")
    Assert.Equal(ValueSome JoinOutcome.Closed, completed)
    Assert.Equal(1, closedCount expired)
    Assert.Equal(0, target.Admission.Records)
    let sealedPath = RecordingPath 0us
    Assert.True(inbox.TryOffer(target, sealedPath, offer1.Frame, request, 20L, ignore))
    inbox.Seal()
    Assert.Equal(1, closedCount sealedPath)
    Assert.False(inbox.TryOffer(target, overflow, offer1.Frame, request, 20L, ignore))
    Assert.Equal(0, target.Admission.Records)
    Assert.Equal(0, carrier.PathCount)

[<Fact>]
let ``a pending refusal drains only on writable notifications and closes after the final byte`` () =
    // The callbacks model a real nonblocking send: Progress can be a short write.
    // The owner keeps the link until TxIdle, not merely until one successful Send.
    let mutable remaining = 3
    let mutable sends = 0
    let mutable closes = 0
    let idle () = remaining = 0
    let close () = closes <- closes + 1
    let shortWrite () =
        sends <- sends + 1
        remaining <- remaining - 1
        IoResult.Progress
    let blocked () =
        sends <- sends + 1
        IoResult.WouldBlock
    Assert.False(serviceReplyDrain false false idle shortWrite close)
    Assert.Equal(0, sends)
    Assert.Equal(0, closes)
    Assert.False(serviceReplyDrain false true idle shortWrite close)
    Assert.Equal(2, remaining)
    Assert.False(serviceReplyDrain false true idle blocked close)
    Assert.Equal(2, remaining)
    Assert.False(serviceReplyDrain false true idle shortWrite close)
    Assert.True(serviceReplyDrain false true idle shortWrite close)
    Assert.Equal(4, sends)
    Assert.Equal(1, closes)

[<Fact>]
let ``an expired or failed pending refusal is removed and closed without another read`` () =
    let mutable sends = 0
    let mutable closes = 0
    let idle () = false
    let close () = closes <- closes + 1
    let send () = sends <- sends + 1; IoResult.Closed
    // Expiration does not depend on the socket being readable or writable.
    Assert.True(serviceReplyDrain true false idle send close)
    Assert.Equal(0, sends)
    Assert.Equal(1, closes)
    closes <- 0
    Assert.True(serviceReplyDrain false true idle send close)
    Assert.Equal(1, sends)
    Assert.Equal(1, closes)

[<Fact>]
let ``a reply already handed to the kernel is closed even without write readiness`` () =
    let mutable sends = 0
    let mutable closes = 0
    let send () = sends <- sends + 1; IoResult.Progress
    let close () = closes <- closes + 1
    Assert.True(serviceReplyDrain false false (fun () -> true) send close)
    Assert.Equal(0, sends)
    Assert.Equal(1, closes)

[<Fact>]
let ``a retired session queues a MAC'd refusal and leaves close to the owner`` () =
    // The glue `ServerJoinTests` cannot reach: the retired flag reaching `Decide` as `retired=true`
    // (not merely `Alive`), plus the refusal's two side effects. A silent drop here is what makes a
    // client wait out its own handshake timeout after a path refresh races a session death.
    let clock = ManualClock()
    let session, p, bridge = serverSession clock
    let carrier, t = targetFor session bridge p 8
    let rp = RecordingPath 0us
    let o = offer p 4 1u
    Assert.Equal(JoinOutcome.Refused, decideJoin (fun link f -> (link :?> RecordingPath).Replies.Add f) t rp o.Frame true)
    Assert.Equal(1, rp.Replies.Count)
    Assert.True(rp.Replies.[0].Length > 0, "a refusal must carry a MAC'd ack, not silence")
    Assert.Equal(0, closedCount rp)
    Assert.False(carrier.HasPath 4us, "a refused path must not be attached")

[<Fact>]
let ``repeating a refused join replays the same ack bytes instead of deciding again`` () =
    // Idempotence across the glue: a retransmitted JOIN must not produce a second, different ack.
    let clock = ManualClock()
    let session, p, bridge = serverSession clock
    let carrier, t = targetFor session bridge p 8
    let o = offer p 5 1u
    let reply = fun (link: IPath) (f: byte[]) -> (link :?> RecordingPath).Replies.Add f
    let first = RecordingPath 0us
    let second = RecordingPath 0us
    Assert.Equal(JoinOutcome.Refused, decideJoin reply t first o.Frame true)
    Assert.Equal(JoinOutcome.Refused, decideJoin reply t second o.Frame true)
    Assert.Equal<byte[]>(first.Replies.[0], second.Replies.[0])
    Assert.Equal(1, second.Replies.Count)
    Assert.Equal(0, closedCount first)
    Assert.Equal(0, closedCount second)
    Assert.False(carrier.HasPath 5us)
    // The pending owner, not admission, closes after the queued reply drains.
    let mutable remaining = 2
    let send () = remaining <- remaining - 1; IoResult.Progress
    Assert.False(serviceReplyDrain false true (fun () -> remaining = 0) send (fun () -> (second :> IPath).Close()))
    Assert.Equal(0, closedCount second)
    Assert.True(serviceReplyDrain false true (fun () -> remaining = 0) send (fun () -> (second :> IPath).Close()))
    Assert.Equal(1, closedCount second)

[<Fact>]
let ``a session inside its path grace still accepts, and one past the grace refuses`` () =
    // `Alive` is not a boolean the rule invents: it is `SessionCarrier.Alive`, whose grace branch is
    // exactly the state a client rejoins from when every path dropped at once. A session with no
    // path but a live grace must accept; the same session past the grace must refuse rather than
    // admit a path into a session the same round removes.
    let clock = ManualClock()
    let session, p, bridge = serverSession clock
    let carrier, t = targetFor session bridge p 8
    Assert.True(carrier.Alive, "a session with no path but a live grace is alive")
    let inGrace = RecordingPath 0us
    Assert.Equal(JoinOutcome.Accepted,
                 decideJoin (fun _ _ -> ()) t inGrace (offer p 6 1u).Frame false)
    // Now a second, fresh session driven past its grace.
    let clock2 = ManualClock()
    let session2, p2, bridge2 = serverSession clock2
    let _carrier2, t2 = targetFor session2 bridge2 p2 8
    clock2.Now <- clock2.Now + 31_000_000_000L
    let pastGrace = RecordingPath 0us
    Assert.Equal(JoinOutcome.Refused,
                 decideJoin (fun link f -> (link :?> RecordingPath).Replies.Add f) t2 pastGrace (offer p2 7 1u).Frame false)
    Assert.True(pastGrace.Replies.[0].Length > 0, "an expired-grace refusal is still an ack, not silence")

[<Fact>]
let ``a join for keys no session knows is left to the next candidate`` () =
    // The last branch, and the reason `classify`'s fall-through stays silent: a frame that does not
    // authenticate is not answered here. Answering would mean inventing an ack for a session whose
    // keys we do not hold.
    let clock = ManualClock()
    let session, p, bridge = serverSession clock
    let _carrier, t = targetFor session bridge p 8
    let other = Pair({ SessionConfig.defaults with WindowSteps = 512 }, 1, 0.0, 99)
    let rp = RecordingPath 0us
    Assert.Equal(JoinOutcome.NotMine,
                 decideJoin (fun link f -> (link :?> RecordingPath).Replies.Add f) t rp
                     (offer other.ClientParams 8 1u).Frame false)
    Assert.Equal(0, rp.Replies.Count)
    Assert.Equal(0, closedCount rp)

[<Fact>]
let ``the retired list is searched only after every live session declines`` () =
    // Discrimination requires the *same* target in both lists. If the order were reversed, the
    // retired branch (`retired = true`) would refuse and close the path, so `Closes` would be 1 and
    // nothing would be attached, while the reply count stayed 1 — the return value alone cannot
    // tell the two implementations apart. With the specified order the live branch accepts first.
    let clock = ManualClock()
    let session, p, bridge = serverSession clock
    let carrier, t = targetFor session bridge p 8
    let reply = fun (link: IPath) (f: byte[]) -> (link :?> RecordingPath).Replies.Add f
    let liveFirst = RecordingPath 0us
    Assert.Equal(JoinOutcome.Accepted, tryJoinAnyOf reply (fun _ -> t) 1 (fun _ -> t) 1 liveFirst (offer p 9 1u).Frame)
    Assert.Equal(1, liveFirst.Replies.Count)
    Assert.Equal(0, closedCount liveFirst)
    Assert.True(carrier.HasPath 9us, "the live branch accepted, so the path is attached")
    // With no live candidate the retired window answers, and refuses: an entry that left `sessions`
    // must not receive a path, but it still owes the client a MAC'd ack.
    let retiredOnly = RecordingPath 0us
    Assert.Equal(JoinOutcome.Refused, tryJoinAnyOf reply (fun _ -> t) 0 (fun _ -> t) 1 retiredOnly (offer p 10 1u).Frame)
    Assert.Equal(1, retiredOnly.Replies.Count)
    Assert.Equal(0, closedCount retiredOnly)
    Assert.False(carrier.HasPath 10us)
    // Neither list knows the frame: nothing is answered, and `classify` reports it.
    let stranger = Pair({ SessionConfig.defaults with WindowSteps = 512 }, 1, 0.0, 55)
    let unknown = RecordingPath 0us
    Assert.Equal(JoinOutcome.NotMine, tryJoinAnyOf reply (fun _ -> t) 1 (fun _ -> t) 1 unknown (offer stranger.ClientParams 11 1u).Frame)
    Assert.Equal(0, unknown.Replies.Count)
    Assert.Equal(0, closedCount unknown)

[<Fact>]
let ``an accepted join leaves the authenticated incarnation on the attached kernel path`` () =
    // A path refresh carries the peer's incarnation on the wire, and the client records it. The
    // server attached the same link but never wrote its own copy, so its diagnostics reported 0
    // for every path, and two-ended evidence of a rejoin could not be collected at all. The
    // authenticated value must reach the real kernel path type at attachment.
    use listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    listener.Bind(IPEndPoint(IPAddress.Loopback, 0))
    listener.Listen 1
    use local = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    local.Connect(listener.LocalEndPoint)
    use peer = listener.Accept()
    let clock = ManualClock()
    let session, p, bridge = serverSession clock
    let _, t = targetFor session bridge p 8
    let link = new PathLink(local, SocketTuning.probe())
    link.FrameLength <- session.FrameLength
    try
        Assert.Equal(JoinOutcome.Accepted,
                     decideJoin (fun _ _ -> ()) t link (offer p 5 7u).Frame false)
        Assert.True(link.PathId = 5us, "the accepted path must keep its id")
        Assert.Equal(7u, link.Incarnation)
    finally
        bridge.CloseAll()
