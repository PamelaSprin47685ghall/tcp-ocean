module Tbt.Tests.PollerTests

open System
open System.Diagnostics
open System.Net
open System.Net.Sockets
open System.Threading
open Xunit
open Tbt.Carrier
open Tbt.Contracts

let private pair () =
    use listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    listener.Bind(IPEndPoint(IPAddress.Loopback, 0))
    listener.Listen 1
    let a = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    a.Connect(IPEndPoint(IPAddress.Loopback, (listener.LocalEndPoint :?> IPEndPoint).Port))
    let b = listener.Accept()
    a, b

let private waitRead timeoutUs (p: Poller) (s: Socket) =
    p.WatchRead s
    p.Wait timeoutUs
    p.IsReadable s

let backends = TheoryData<PollerBackend>([ PollerBackend.Epoll; PollerBackend.Poll; PollerBackend.Select ])

[<Theory; MemberData(nameof backends)>]
let ``poller: a socket is readable only with input, and writable when it has space`` (backend: PollerBackend) =
    use p = new Poller(backend)
    let a, b = pair ()
    use a = a
    use b = b
    Assert.False(waitRead 0 p b)
    a.Send([| 1uy |]) |> ignore
    Assert.True(waitRead 200_000 p b)
    // Level-triggered: still readable while the byte stays unread.
    Assert.True(waitRead 200_000 p b)
    b.Receive(Array.zeroCreate<byte> 8) |> ignore
    Assert.False(waitRead 0 p b)
    p.WatchWrite a
    p.Wait 200_000
    Assert.True(p.IsWritable a)

[<Fact>]
let ``poller: default backend follows the epoll/poll/select capability`` () =
    use p = new Poller()
    let expected =
        let c = Platform.current.Value
        if c.HasEpoll then PollerBackend.Epoll
        elif c.HasPoll then PollerBackend.Poll
        else PollerBackend.Select
    Assert.Equal(expected, p.Backend)

[<Fact>]
let ``poller: epoll sees a new socket that gets the number of a closed one`` () =
    if not Platform.current.Value.HasEpoll then () else
        use p = new Poller(PollerBackend.Epoll)
        let a, b = pair ()
        let fd = int b.Handle
        Assert.False(waitRead 0 p b)
        a.Dispose()
        b.Dispose()
        // Open pairs until one end gets the old descriptor number.
        let mutable found = None
        let spare = Collections.Generic.List<Socket>()
        for _ in 1 .. 20 do
            if found.IsNone then
                let c, d = pair ()
                if int d.Handle = fd then found <- Some(c, d)
                elif int c.Handle = fd then found <- Some(d, c)
                else spare.Add c; spare.Add d
        match found with
        | None -> failwith "no descriptor reuse"
        | Some(writer, reader) ->
            use writer = writer
            use reader = reader
            writer.Send([| 7uy |]) |> ignore
            Assert.True(waitRead 200_000 p reader)
        for s in spare do s.Dispose()

[<Fact>]
let ``poller: a socket left out of a round is not reported`` () =
    if not Platform.current.Value.HasEpoll then () else
        use p = new Poller(PollerBackend.Epoll)
        let a, b = pair ()
        use a = a
        use b = b
        let c, d = pair ()
        use c = c
        use d = d
        a.Send([| 1uy |]) |> ignore
        Assert.True(waitRead 200_000 p b)
        // Next round watches only d: b's pending input must not end the wait.
        let t0 = Diagnostics.Stopwatch.GetTimestamp()
        Assert.False(waitRead 200_000 p d)
        Assert.False(p.IsReadable b)
        Assert.True(Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds >= 150.0)

[<Fact>]
let ``rx channel: a bounded drain leaves the rest queued and stays resumable`` () =
    // The unbounded drain is a livelock under load: when the IO threads refill faster than
    // frames are decoded, TryDequeue never fails and the session thread never leaves the
    // loop, so it cannot send a WIN_ACK, run a protocol timer or log a stats line. Live
    // forensics measured that as 9.4 s and 12.5 s holes with the peer's credit frozen. A
    // budget makes the pass finite while leaving the remainder queued for the next one.
    use ch = new RxChannel()
    let frames = 1000
    let counter =
        { new IPathOwner with
            member _.OnFrame(_, _) = 0UL
            member _.Frontier = 0UL
            member _.ProduceFill(_, _) = false
            member _.Fail _ = () }
    for _ in 1 .. frames do
        ch.Enqueue(RxFrame(0us, Array.zeroCreate<byte> 64, 64, false, 0UL))
    Assert.Equal(frames, ch.Count)
    Assert.Equal(256, ch.Drain(counter, 256))
    Assert.Equal(frames - 256, ch.Count)
    Assert.True ch.HasItems
    Assert.Equal(frames - 256, ch.Drain(counter, System.Int32.MaxValue))
    Assert.Equal(0, ch.Count)
    Assert.False ch.HasItems

[<Fact>]
let ``rx channel: a budget that runs out re-arms the wake with no new socket bytes`` () =
    // The session loop clears the wake, drains at most 256 frames, then re-arms when
    // frames remain (`AsyncSession.loopBody`). Nothing else may be needed: when the ring
    // is refilled faster than the budget, the tail is already queued and the socket holds
    // no bytes, so epoll reports nothing. If the re-arm were a no-op the tail would wait
    // for the next unrelated frame, the receive frontier would stall and the peer's credit
    // would run out. A wake is coalesced while one is outstanding, so this also pins the
    // order: ClearWake re-arms first, the drain spends the budget, then Wake must write the
    // descriptor again.
    let ch = new Tbt.Carrier.RxChannel()
    try
        if ch.WakeFd >= 0 then
            use p = new Poller()
            let payloads = Array.init 3 (fun i -> Array.init 32 (fun j -> byte (i * 64 + j)))
            for payload in payloads do
                // The channel owns the array after Enqueue. Rent rather than copy a fresh
                // array: the descriptor's length is the payload size.
                let rented = System.Buffers.ArrayPool<byte>.Shared.Rent payload.Length
                Array.blit payload 0 rented 0 payload.Length
                Assert.True(ch.TryEnqueue(RxFrame(0us, rented, payload.Length, false, 0UL)))
            p.WatchFd ch.WakeFd
            Assert.True(p.Wait 0 |> ignore; p.IsFdReadable ch.WakeFd)
            // One session round: consume the wake, then spend the frame budget.
            ch.ClearWake()
            Assert.False(p.Wait 0 |> ignore; p.IsFdReadable ch.WakeFd)
            let seen = ResizeArray<byte[]>()
            let owner =
                { new IPathOwner with
                    member _.OnFrame(_, data) =
                        seen.Add(data.ToArray())
                        0UL
                    member _.Frontier = 0UL
                    member _.ProduceFill(_, _) = false
                    member _.Fail _ = () }
            Assert.Equal(1, ch.Drain(owner, 1))
            // The first frame of the buffered batch is delivered now; the rest stay owned by
            // the channel, in order, and no later byte of them was touched.
            Assert.Single(seen) |> ignore
            Assert.Equal<byte[]>(payloads.[0], seen.[0])
            Assert.Equal(2, ch.Count)
            Assert.True ch.HasItems
            // The loop's re-arm, with no producer and no new socket byte in between.
            if ch.HasItems then ch.Wake ()
            p.WatchFd ch.WakeFd
            Assert.True(p.Wait 0 |> ignore; p.IsFdReadable ch.WakeFd)
            ch.ClearWake()
            Assert.Equal(2, ch.Drain(owner, System.Int32.MaxValue))
            Assert.Equal(0, ch.Count)
            Assert.False ch.HasItems
            Assert.Equal(payloads.Length, seen.Count)
            for i in 0 .. payloads.Length - 1 do
                Assert.Equal<byte[]>(payloads.[i], seen.[i])
    finally
        (ch :> IDisposable).Dispose()

[<Fact>]
let ``rx channel: a consumer failure keeps the frames behind it and the next drain resumes once`` () =
    // A session consumer can fail part way through a batch: a decode error, a refused
    // local write, a failing flow. The exception must escape as itself, the frames that
    // were never delivered must stay owned by this channel, and the failed frame's
    // capacity must be released before it escapes. The next drain then sees exactly the
    // frames that were never delivered, each of them once.
    use ch = new RxChannel()
    let payloads = Array.init 4 (fun i -> Array.init 16 (fun j -> byte (i * 32 + j)))
    for payload in payloads do
        // The channel owns the array after Enqueue. Rent rather than copy a fresh
        // array: the descriptor's length is the payload size, the rented array may
        // be longer. A refused enqueue would leave this buffer with this caller.
        let rented = System.Buffers.ArrayPool<byte>.Shared.Rent payload.Length
        Array.blit payload 0 rented 0 payload.Length
        if not (ch.TryEnqueue(RxFrame(0us, rented, payload.Length, false, 0UL))) then
            System.Buffers.ArrayPool<byte>.Shared.Return rented
            Assert.True(false, "test fixture unexpectedly refused a frame")
    Assert.Equal(payloads.Length, ch.Count)
    let seen = ResizeArray<byte[]>()
    let failure = System.InvalidOperationException "consumer failed"
    let mutable calls = 0
    let owner =
        { new IPathOwner with
            member _.OnFrame(_, data) =
                calls <- calls + 1
                if calls = 2 then raise failure
                seen.Add(data.ToArray())
                0UL
            member _.Frontier = 0UL
            member _.ProduceFill(_, _) = false
            member _.Fail _ = () }
    let mutable caught: exn = null
    try ch.Drain(owner, System.Int32.MaxValue) |> ignore
    with e -> caught <- e
    Assert.Same(failure, caught)
    // Frame one was delivered; frame two was taken out and failed; frames three and four
    // were never touched and are still queued. Nothing is delivered twice.
    Assert.Equal(1, seen.Count)
    Assert.Equal<byte[]>(payloads.[0], seen.[0])
    Assert.Equal(2, ch.Count)
    Assert.True ch.HasItems
    Assert.True ch.HasSpace
    Assert.Equal(2, ch.Drain(owner, System.Int32.MaxValue))
    Assert.Equal(0, ch.Count)
    Assert.False ch.HasItems
    Assert.Equal(3, seen.Count)
    Assert.Equal<byte[]>(payloads.[2], seen.[1])
    Assert.Equal<byte[]>(payloads.[3], seen.[2])

[<Fact>]
let ``rx channel: repeated wakes are cleared then observed again`` () =
    // A session wakes once per round. A reused read buffer must drain the
    // descriptor completely each time, so the next wake stays observable;
    // otherwise a stale clear would swallow a later real wake.
    let ch = new Tbt.Carrier.RxChannel()
    try
        if ch.WakeFd >= 0 then
            use p = new Poller()
            // Native.read reaches libc through P/Invoke. Its first call fixes up
            // the thunk and allocates ~32 bytes once; measure the steady state,
            // which is what the per-round Array.zeroCreate in ClearWake broke.
            ch.Wake()
            ch.ClearWake()
            let mutable clearAlloc = 0L
            for _ in 1 .. 1000 do
                ch.Wake()
                p.WatchFd ch.WakeFd
                Assert.True(p.Wait 0 |> ignore; p.IsFdReadable ch.WakeFd)
                let before = GC.GetAllocatedBytesForCurrentThread()
                ch.ClearWake()
                clearAlloc <- clearAlloc + (GC.GetAllocatedBytesForCurrentThread() - before)
                // Wait a full round after the clear: a leftover count here would
                // mean ClearWake left the descriptor readable and spun the loop.
                Assert.False(p.Wait 0 |> ignore; p.IsFdReadable ch.WakeFd)
            // Native.read uses a stack Span and the 8-byte buffer belongs to the
            // channel, so clearing a wake must allocate nothing. This is what the
            // per-round Array.zeroCreate in the old code violated.
            Assert.Equal(0L, clearAlloc)
    finally
        (ch :> IDisposable).Dispose()

/// Async IO: a frame committed while the IO thread is blocked must reach the
/// socket at once. `CommitFrame` publishes `txHead` with a full fence and then
/// checks the thread's sleeping flag, while the IO loop publishes that flag with
/// a full fence before it re-scans the pending slots: the two fenced store/load
/// pairs form a Dekker handshake, so one side always sees the other. Before that
/// handshake the commit could land between the loop's last scan and `epoll_wait`,
/// and the frame then waited for the whole 1 s timeout.
[<Fact>]
let ``async path: a frame committed while the IO thread blocks leaves at once`` () =
    if not Platform.current.Value.HasEpoll then () else
    use listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    listener.Bind(IPEndPoint(IPAddress.Loopback, 0))
    listener.Listen 1
    let a = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    a.Connect(IPEndPoint(IPAddress.Loopback, (listener.LocalEndPoint :?> IPEndPoint).Port))
    use a = a
    use b = listener.Accept()
    b.ReceiveTimeout <- 5_000
    use channel = new RxChannel()
    let group = new AsyncPollerGroup(1)
    let link = new PathLink(a, SocketTuning.probe())
    link.PathId <- 0us
    let frameLength = 1024
    link.FrameLength <- frameLength
    let path = AsyncPathLink.TakeOver(link, group, channel, 16)
    // The pool picks a path up only from its queue: TakeOver moves the socket,
    // it does not register the path with the IO thread.
    group.Add(path :> IPathIo)
    group.Start()
    try
        let p = path :> IPath
        let payload = Array.create frameLength 0x5Auy
        let readBuffer = Array.zeroCreate<byte> (8 * frameLength)
        let mutable received = 0
        let iterations = 24
        let worst = ref 0L
        for _ in 1 .. iterations do
            // Let the IO thread drain and block in its 1 s wait, so the commit lands
            // inside the window this test exists for.
            Threading.Thread.Sleep 5
            let mutable frame = Span<byte>.Empty
            Assert.True(p.TryBeginFrame(&frame))
            payload.AsSpan().CopyTo frame
            let started = Stopwatch.GetTimestamp()
            p.CommitFrame()
            let mutable delivered = false
            while not delivered do
                if b.Poll(300_000, SelectMode.SelectRead) then
                    let n = b.Receive(readBuffer)
                    Assert.True(n > 0)
                    received <- received + n
                    if received >= frameLength then delivered <- true
                else
                    failwithf "a committed frame waited more than 300 ms (%d/%d bytes)" received (frameLength * iterations)
            let elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds
            if elapsed > float worst.Value then worst.Value <- int64 elapsed
            received <- received - frameLength
        Assert.True(worst.Value < 300L, sprintf "worst commit-to-send %d ms" worst.Value)
    finally
        (path :> IPath).Close()
        group.Stop()
        (channel :> IDisposable).Dispose()

/// Pending bootstrap bytes must precede data frames after ownership transfers.
[<Fact>]
let ``async takeover preserves queued bootstrap bytes before the first frame`` () =
    if not Platform.current.Value.HasEpoll then () else
    let a, b = pair ()
    use a = a
    use b = b
    b.ReceiveTimeout <- 5000
    use channel = new RxChannel()
    let group = new AsyncPollerGroup(1)
    let link = PathLink(a, SocketTuning.probe())
    let prefix = [| 1uy; 2uy; 3uy |]
    // The pending response may be larger than one data frame or one TX slot.
    let tail = Array.init 4096 (fun i -> byte (i % 251))
    let payload = [| 8uy; 9uy; 10uy; 11uy |]
    // The kernel has accepted the response prefix; the unsent suffix remains
    // in the old owner's bounded queue when asynchronous ownership begins.
    let mutable written = 0
    while written < prefix.Length do
        let n = a.Send(prefix, written, prefix.Length - written, SocketFlags.None)
        Assert.True(n > 0)
        written <- written + n
    link.Queue(ReadOnlySpan tail)
    link.FrameLength <- payload.Length
    let path = AsyncPathLink.TakeOver(link, group, channel, 16)
    group.Add(path :> IPathIo)
    group.Start()
    try
        // No application frame exists yet. The transferred bootstrap suffix must
        // wake the IO loop and reach the peer without relying on later traffic.
        let expectedBootstrap = Array.append prefix tail
        let actualBootstrap = Array.zeroCreate<byte> expectedBootstrap.Length
        let mutable received = 0
        while received < actualBootstrap.Length do
            let n = b.Receive(actualBootstrap, received, actualBootstrap.Length - received, SocketFlags.None)
            Assert.True(n > 0)
            received <- received + n
        Assert.Equal<byte[]>(expectedBootstrap, actualBootstrap)

        let p = path :> IPath
        let mutable frame = Span<byte>.Empty
        Assert.True(p.TryBeginFrame(&frame))
        payload.AsSpan().CopyTo frame
        p.CommitFrame()
        let actualFrame = Array.zeroCreate<byte> payload.Length
        received <- 0
        while received < actualFrame.Length do
            let n = b.Receive(actualFrame, received, actualFrame.Length - received, SocketFlags.None)
            Assert.True(n > 0)
            received <- received + n
        Assert.Equal<byte[]>(payload, actualFrame)
        Assert.False(b.Poll(100_000, SelectMode.SelectRead), "bootstrap or frame bytes were duplicated")
    finally
        (path :> IPath).Close()
        group.Stop()

/// A peer that stops reading fills the kernel queue. Further scans must wait for writability
/// instead of calling send on every pass; when the peer resumes, every committed byte arrives.
[<Fact>]
let ``async path: a full send buffer waits for writability and resumes without loss`` () =
    if not Platform.current.Value.HasEpoll then () else
    use listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    listener.Bind(IPEndPoint(IPAddress.Loopback, 0))
    listener.Listen 1
    let a = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    a.Connect(IPEndPoint(IPAddress.Loopback, (listener.LocalEndPoint :?> IPEndPoint).Port))
    use a = a
    use b = listener.Accept()
    let tiny = 4 * 1024
    b.ReceiveBufferSize <- tiny
    b.SendBufferSize <- tiny
    a.SendBufferSize <- tiny
    a.ReceiveBufferSize <- tiny
    Assert.True(a.SendBufferSize <= 16 * 1024, sprintf "send buffer stayed large: %d" a.SendBufferSize)
    use channel = new RxChannel()
    let group = new AsyncPollerGroup(1)
    let link = new PathLink(a, SocketTuning.probe())
    link.PathId <- 0us
    let frameLength = 1024
    link.FrameLength <- frameLength
    let path = AsyncPathLink.TakeOver(link, group, channel, 128)
    group.Add(path :> IPathIo)
    group.Start()
    try
        let p = path :> IPath
        let payload = Array.init frameLength (fun i -> byte i)
        let mutable accepted = 0
        let started = Stopwatch.GetTimestamp()
        // Occupied user-ring bytes are not a refusal. Keep offering until send(2) itself returns
        // WouldBlock; otherwise a large auto-tuned buffer makes the later bound vacuous.
        while path.WouldBlockCount = 0L && Stopwatch.GetElapsedTime(started).TotalMilliseconds < 2000.0 do
            let mutable frame = Span<byte>.Empty
            if p.TryBeginFrame(&frame) then
                payload.AsSpan().CopyTo frame
                p.CommitFrame()
                accepted <- accepted + 1
            else Thread.Yield() |> ignore
        Assert.True(path.WouldBlockCount > 0L, "send never returned WouldBlock")
        let blocks = path.WouldBlockCount
        let attempts = path.SendAttempts
        let pause = Stopwatch.GetTimestamp()
        // A commit while blocked must not clear the refusal and restart the send loop.
        while Stopwatch.GetElapsedTime(pause).TotalMilliseconds < 200.0 do
            let mutable frame = Span<byte>.Empty
            if p.TryBeginFrame(&frame) then
                payload.AsSpan().CopyTo frame
                p.CommitFrame()
                accepted <- accepted + 1
            else Thread.Yield() |> ignore
        let expected = accepted
        Assert.True(path.SendAttempts - attempts < 50L, sprintf "send retries while blocked: %d" (path.SendAttempts - attempts))
        Assert.True(path.WouldBlockCount - blocks < 50L, sprintf "WouldBlock retries while blocked: %d" (path.WouldBlockCount - blocks))
        let buffer = Array.zeroCreate<byte> (expected * frameLength)
        let mutable got = 0
        let resumed = Stopwatch.GetTimestamp()
        while got < expected * frameLength && Stopwatch.GetElapsedTime(resumed).TotalMilliseconds < 8000.0 do
            if b.Poll(100_000, SelectMode.SelectRead) then
                let n = b.Receive(buffer, got, buffer.Length - got, SocketFlags.None)
                Assert.True(n > 0)
                got <- got + n
        Assert.Equal(expected * frameLength, got)
        for frame in 0 .. expected - 1 do
            let actual = buffer.AsSpan(frame * frameLength, frameLength)
            Assert.True(actual.SequenceEqual(payload.AsSpan()), sprintf "frame %d differs from the payload" frame)
    finally
        (path :> IPath).Close()
        group.Stop()
        (channel :> IDisposable).Dispose()

[<Fact>]
let ``poller: Wake releases a blocker in Wait(-1) and is safe after Dispose`` () =
    if not Platform.current.Value.HasEpoll then () else
        let p = new Poller(PollerBackend.Epoll)
        try
            // A watched descriptor with no input makes Wait(-1) block in epoll_wait;
            // the SIGTERM path needs Wake() to break exactly that wait.
            let a, b = pair ()
            use a = a
            use b = b
            p.WatchRead b
            use released = new ManualResetEventSlim(false)
            let t =
                Thread(fun () ->
                    try
                        p.Wait(-1)
                    finally released.Set())
            t.IsBackground <- true
            t.Start()
            let sw = Stopwatch.StartNew()
            let mutable ok = false
            while not ok && sw.Elapsed.TotalMilliseconds < 1000.0 do
                p.Wake()
                ok <- released.Wait 20
            Assert.True(ok, "Wake did not release Wait(-1) within 1 s")
            Assert.True(t.Join(2000), "the waiting thread did not finish")
        finally
            (p :> IDisposable).Dispose()
            // A signal may arrive after shutdown; Wake must never throw then.
            p.Wake()

/// The user-space send ring is indexed by `head % slotCount`, not by a mask. A slot count
/// that is not a power of two is therefore legal, and it is the case a mask would get wrong:
/// `head &&& (slots - 1)` on five slots maps frame 5 onto slot 0 while frame 0 is still
/// unsent, so the peer receives a prefix of the stream and then a duplicate instead of the
/// rest. This test commits several full laps of such a ring, through a kernel socket small
/// enough that send(2) refuses part of a slot, and compares the received stream byte for
/// byte against the committed frames. Order and content are the assertion; no syscall timing
/// and no new production API are involved.
[<Fact>]
let ``async path: a non-power-of-two tx ring wraps without losing or reordering frames`` () =
    if not Platform.current.Value.HasEpoll then () else
    let a, b = pair ()
    use a = a
    use b = b
    b.ReceiveTimeout <- 10_000
    let tiny = 4 * 1024
    b.ReceiveBufferSize <- tiny
    a.SendBufferSize <- tiny
    Assert.True(a.SendBufferSize <= 16 * 1024, sprintf "send buffer stayed large: %d" a.SendBufferSize)
    // Five slots: not a power of two. The frame count is well past the ring and the two
    // socket buffers, so every slot is written again while an older frame is in flight.
    let slots = 5
    let frameLength = 1024
    let frames = slots * 16
    let payloads = Array.init frames (fun f -> Array.init frameLength (fun i -> byte ((f * 37 + i * 11) % 251)))
    use channel = new RxChannel()
    let group = new AsyncPollerGroup(1)
    let link = new PathLink(a, SocketTuning.probe())
    link.PathId <- 0us
    link.FrameLength <- frameLength
    let path = AsyncPathLink.TakeOver(link, group, channel, slots)
    group.Add(path :> IPathIo)
    group.Start()
    try
        let p = path :> IPath
        let buffer = Array.zeroCreate<byte> (frames * frameLength)
        let mutable committed = 0
        let mutable got = 0
        // Phase 1: commit without reading, so the kernel queue fills and send(2) must
        // return WouldBlock. A test that never blocks cannot observe short-send recovery.
        let started = Stopwatch.GetTimestamp()
        while path.WouldBlockCount = 0L && committed < frames && Stopwatch.GetElapsedTime(started).TotalMilliseconds < 3000.0 do
            let mutable frame = Span<byte>.Empty
            if p.TryBeginFrame(&frame) then
                payloads.[committed].AsSpan().CopyTo frame
                p.CommitFrame()
                committed <- committed + 1
            else Thread.Yield() |> ignore
        Assert.True(path.WouldBlockCount > 0L, sprintf "send never returned WouldBlock (%d frames committed)" committed)
        // Phase 2: keep committing while draining. Every frame of every lap must arrive
        // exactly once and in commit order, including the slot split by a short write.
        let deadline = Stopwatch.GetTimestamp()
        while (committed < frames || got < buffer.Length) && Stopwatch.GetElapsedTime(deadline).TotalMilliseconds < 15_000.0 do
            let mutable progressed = false
            let mutable frame = Span<byte>.Empty
            if committed < frames && p.TryBeginFrame(&frame) then
                payloads.[committed].AsSpan().CopyTo frame
                p.CommitFrame()
                committed <- committed + 1
                progressed <- true
            if got < buffer.Length && b.Available > 0 then
                let n = b.Receive(buffer, got, min b.Available (buffer.Length - got), SocketFlags.None)
                if n > 0 then
                    got <- got + n
                    progressed <- true
            if not progressed then Thread.Yield() |> ignore
        Assert.Equal(frames, committed)
        Assert.Equal(frames * frameLength, got)
        let mutable mismatch = -1
        for f in 0 .. frames - 1 do
            if mismatch < 0 then
                let mutable i = 0
                while mismatch < 0 && i < frameLength do
                    if buffer.[f * frameLength + i] <> payloads.[f].[i] then mismatch <- f * frameLength + i
                    i <- i + 1
        Assert.Equal(-1, mismatch)
        // Nothing may follow the last committed frame: a ring that re-sent a wrapped slot
        // would leave extra bytes here.
        Assert.Equal(0, b.Available)
    finally
        (path :> IPath).Close()
        group.Stop()
        (channel :> IDisposable).Dispose()

/// A reservation is not a published frame, and closing the channel must not wait for
/// a producer paused between reservation and publication.
[<Fact>]
let ``rx channel: close rejects a frame reserved by a paused reactor`` () =
    if not Platform.current.Value.HasEpoll then () else
    let a, b = pair ()
    use a = a
    use b = b
    let channel = new RxChannel()
    let group = new AsyncPollerGroup(1)
    use entered = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    use disposed = new ManualResetEventSlim(false)
    let mutable disposeError: exn = null
    channel.PreOpenerFactory <- Func<Tbt.Session.RxPreOpener>(fun () ->
        entered.Set()
        if not (release.Wait(5000)) then failwith "producer barrier timed out"
        Unchecked.defaultof<Tbt.Session.RxPreOpener>)
    let mutable delivered = 0
    let owner =
        { new IPathOwner with
            member _.OnFrame(_, _) = delivered <- delivered + 1; 0UL
            member _.Frontier = 0UL
            member _.ProduceFill(_, _) = false
            member _.Fail _ = () }
    let link = new PathLink(a, SocketTuning.probe())
    link.FrameLength <- 256
    let path = AsyncPathLink.TakeOver(link, group, channel, 16)
    group.Add(path :> IPathIo)
    group.Start()
    let closer =
        Thread(fun () ->
            try
                try (channel :> IDisposable).Dispose()
                with e -> disposeError <- e
            finally disposed.Set())
    closer.IsBackground <- true
    let mutable closerStarted = false
    try
        let bytes = Array.create 256 0x5Auy
        let mutable sent = 0
        while sent < bytes.Length do
            let n = b.Send(bytes, sent, bytes.Length - sent, SocketFlags.None)
            Assert.True(n > 0)
            sent <- sent + n
        Assert.True(entered.Wait(2000), "reactor did not reach the reserved frame")
        Assert.Equal(0, channel.Drain(owner, 1))
        Assert.Equal(0, delivered)
        closer.Start()
        closerStarted <- true
        Assert.True(disposed.Wait(2000), "Dispose waited for the paused producer")
        Assert.Null(disposeError)
        let rented = System.Buffers.ArrayPool<byte>.Shared.Rent(8)
        let accepted = channel.TryEnqueue(RxFrame(9us, rented, 8, false, 0UL))
        if not accepted then System.Buffers.ArrayPool<byte>.Shared.Return rented
        Assert.False(accepted, "a closed channel accepted a caller-owned frame")
    finally
        release.Set()
        (path :> IPath).Close()
        group.Stop()
        if closerStarted then closer.Join(2000) |> ignore
        (channel :> IDisposable).Dispose()
    Assert.Equal(0, channel.Drain(owner, Int32.MaxValue))
    Assert.Equal(0, delivered)
    Assert.Equal(0, channel.Count)
    Assert.False(channel.HasItems)

/// A full channel must wake the real IO reactor when its consumer releases space.
[<Fact>]
let ``async reactor resumes buffered input after channel space opens`` () =
    if not Platform.current.Value.HasEpoll then () else
    let a, b = pair ()
    use a = a
    use b = b
    use channel = new RxChannel()
    let group = new AsyncPollerGroup(1)
    use watched = new ManualResetEventSlim(false)
    let slot = 7us
    let payload = Array.init 256 (fun i -> byte ((i * 17 + 13) % 251))
    let link = new PathLink(a, SocketTuning.probe())
    link.PathId <- slot
    link.FrameLength <- payload.Length
    let mutable sent = 0
    while sent < payload.Length do
        let n = b.Send(payload, sent, payload.Length - sent, SocketFlags.None)
        Assert.True(n > 0)
        sent <- sent + n
    while link.Buffered < payload.Length do
        Assert.Equal(IoResult.Progress, link.Receive())
    Assert.Equal(payload.Length, link.Buffered)
    Assert.Equal(0, a.Available)
    for _ in 1 .. RxChannel.MaxQueued do
        channel.Enqueue(RxFrame(9us, System.Buffers.ArrayPool<byte>.Shared.Rent(8), 8, false, 0UL))
    let delivered = ResizeArray<byte[]>()
    let mutable filler = 0
    let owner =
        { new IPathOwner with
            member _.OnFrame(pathId, data) =
                if pathId = slot then delivered.Add(data.ToArray())
                else filler <- filler + 1
                0UL
            member _.Frontier = 0UL
            member _.ProduceFill(_, _) = false
            member _.Fail _ = () }
    let path = AsyncPathLink.TakeOver(link, group, channel, 16)
    let io = path :> IPathIo
    // Attach sees the full queue and leaves the transferred frame in the path buffer.
    (path :> IPath).Attach(owner)
    let observed =
        { new IPathIo with
            member _.ThreadIndex = io.ThreadIndex
            member _.WatchForIo(poller) =
                io.WatchForIo(poller)
                watched.Set()
            member _.PumpRx(poller) = io.PumpRx(poller)
            member _.HasRunnableRx = io.HasRunnableRx
            member _.PumpTx() = io.PumpTx()
            member _.HasPendingTx = io.HasPendingTx
            member _.HasRunnableTx = io.HasRunnableTx
            member _.AcquireIoRef() = io.AcquireIoRef()
            member _.ReleaseIoRef() = io.ReleaseIoRef()
            member _.CheckAlive() = io.CheckAlive()
            member _.Closed = io.Closed }
    group.Add(observed)
    group.Start()
    try
        Assert.True(watched.Wait(2000), "reactor did not observe the paused path")
        Assert.Equal(RxChannel.MaxQueued, channel.Count)
        Assert.Equal(0, a.Available)
        Assert.Equal(1, channel.Drain(owner, 1))
        let timer = Stopwatch.StartNew()
        while delivered.Count = 0 && timer.ElapsedMilliseconds < 500L do
            channel.Drain(owner, RxChannel.MaxQueued) |> ignore
            Thread.Yield() |> ignore
        Assert.Equal(RxChannel.MaxQueued, filler)
        Assert.Single(delivered) |> ignore
        Assert.Equal<byte[]>(payload, delivered.[0])
        Assert.Equal(0, channel.Count)
        Assert.Equal(0, a.Available)
        Assert.True((path :> IPath).Alive)
    finally
        (path :> IPath).Close()
        group.Stop()

[<Fact>]
let ``async path: each buffered frame wakes the session before the batch finishes`` () =
      if not Platform.current.Value.HasEpoll then () else
      let a, b = pair ()
      use a = a
      use b = b
      use channel = new RxChannel()
      let group = new AsyncPollerGroup(1)
      use beforeSecond = new ManualResetEventSlim(false)
      use allowSecond = new ManualResetEventSlim(false)
      use beforeThird = new ManualResetEventSlim(false)
      use allowThird = new ManualResetEventSlim(false)
      let frameLength = 256
      let payloads = Array.init 3 (fun f -> Array.init frameLength (fun i -> byte ((f * 31 + i) % 251)))
      let link = new PathLink(a, SocketTuning.probe())
      link.PathId <- 7us
      link.FrameLength <- frameLength
      let bytes = Array.concat payloads
      let mutable sent = 0
      while sent < bytes.Length do
          let n = b.Send(bytes, sent, bytes.Length - sent, SocketFlags.None)
          Assert.True(n > 0)
          sent <- sent + n
      while link.Buffered < bytes.Length do
          Assert.Equal(IoResult.Progress, link.Receive())
      Assert.Equal(bytes.Length, link.Buffered)
      Assert.Equal(0, a.Available)
      let received = ResizeArray<byte[]>()
      let owner =
          { new IPathOwner with
              member _.OnFrame(id, data) =
                  if id = 7us then received.Add(data.ToArray())
                  0UL
              member _.Frontier = 0UL
              member _.ProduceFill(_, _) = false
              member _.Fail _ = () }
      let mutable factoryCalls = 0
      channel.PreOpenerFactory <- Func<Tbt.Session.RxPreOpener>(fun () ->
          match Interlocked.Increment(&factoryCalls) with
          | 2 ->
              beforeSecond.Set()
              if not (allowSecond.Wait(10000)) then failwith "second-frame barrier timed out"
          | 3 ->
              beforeThird.Set()
              if not (allowThird.Wait(10000)) then failwith "third-frame barrier timed out"
          | _ -> ()
          Unchecked.defaultof<Tbt.Session.RxPreOpener>)
      // A full channel makes Attach leave all three frames in the transferred buffer.
      // Free all slots before starting the IO thread: one QueueFrames invocation can
      // then process the entire buffer without a capacity or socket-read boundary.
      for _ in 1 .. RxChannel.MaxQueued do
          channel.Enqueue(RxFrame(9us, System.Buffers.ArrayPool<byte>.Shared.Rent(8), 8, false, 0UL))
      let path = AsyncPathLink.TakeOver(link, group, channel, 16)
      group.Add(path :> IPathIo)
      use poller = new Poller()
      try
          (path :> IPath).Attach(owner)
          Assert.Equal(RxChannel.MaxQueued, channel.Drain(owner, Int32.MaxValue))
          channel.ClearWake()
          Assert.True(channel.WakeFd >= 0)
          poller.WatchFd channel.WakeFd
          poller.Wait 0 |> ignore
          Assert.False(poller.IsFdReadable channel.WakeFd)
          group.Start()
          Assert.True(beforeSecond.Wait(2000), "producer did not reach frame two")
          poller.WatchFd channel.WakeFd
          poller.Wait 2_000_000 |> ignore
          Assert.True(poller.IsFdReadable channel.WakeFd, "frame one did not wake the session")
          channel.ClearWake()
          Assert.Equal(1, channel.Drain(owner, Int32.MaxValue))
          Assert.Single(received) |> ignore
          Assert.Equal<byte[]>(payloads.[0], received.[0])
          allowSecond.Set()
          Assert.True(beforeThird.Wait(2000), "producer did not reach frame three")
          poller.WatchFd channel.WakeFd
          poller.Wait 2_000_000 |> ignore
          Assert.True(poller.IsFdReadable channel.WakeFd, "frame two did not wake the session before frame three")
          channel.ClearWake()
          Assert.Equal(1, channel.Drain(owner, Int32.MaxValue))
          Assert.Equal(2, received.Count)
          Assert.Equal<byte[]>(payloads.[1], received.[1])
          Assert.Equal(0, a.Available)
          allowThird.Set()
          poller.WatchFd channel.WakeFd
          poller.Wait 2_000_000 |> ignore
          Assert.True(poller.IsFdReadable channel.WakeFd, "frame three did not wake the session")
          channel.ClearWake()
          Assert.Equal(1, channel.Drain(owner, Int32.MaxValue))
          Assert.Equal(3, received.Count)
          Assert.Equal<byte[]>(payloads.[2], received.[2])
          Assert.Equal(0, channel.Count)
          Assert.Equal(0, a.Available)
      finally
          allowSecond.Set()
          allowThird.Set()
          (path :> IPath).Close()
          group.Stop()

/// The session channel is bounded at RxChannel.MaxQueued. Complete frames that the path has
/// already read out of the kernel live in its own receive buffer until the channel has room.
/// Nothing wakes the path when the room appears: the socket has no bytes left, so epoll reports
/// no readability, and a FIN may never come. Such a frame must not wait for later traffic — the
/// receiver would stop advancing its frontier, the peer's credit would run out, and the stall
/// would feed itself. `PumpRx` is the entry point that queues frames, so it must flush buffered
/// frames before it looks for readability. The bytes are placed in the link's buffer before the
/// takeover, which is the state a bootstrap tail already has and which does not depend on when
/// a fix decides to stop reading the socket.
[<Fact>]
let ``async path: frames read while the channel is full are queued once room frees`` () =
    if not Platform.current.Value.HasEpoll then () else
    let a, b = pair ()
    use a = a
    use b = b
    use channel = new RxChannel()
    // A group is never started: this test drives the receive entry point itself, so no IO
    // thread can race the ordering it asserts.
    let group = new AsyncPollerGroup(1)
    let slot = 7us
    let frameLength = 256
    let payloads =
        Array.init 3 (fun f -> Array.init frameLength (fun i -> byte ((f * 16 + i) % 251)))
    let link = new PathLink(a, SocketTuning.probe())
    link.PathId <- slot
    link.FrameLength <- frameLength
    for payload in payloads do
        let mutable written = 0
        while written < payload.Length do
            let n = b.Send(payload, written, payload.Length - written, SocketFlags.None)
            Assert.True(n > 0)
            written <- written + n
    Assert.Equal(IoResult.Progress, link.Receive())
    Assert.Equal(frameLength * payloads.Length, link.Buffered)
    // The channel is one slot short of its cap: the first pump may queue exactly one frame,
    // and the other two stay in the path's buffer.
    for _ in 1 .. (RxChannel.MaxQueued - 1) do
        channel.Enqueue(RxFrame(9us, System.Buffers.ArrayPool<byte>.Shared.Rent(8), 8, false, 0UL))
    Assert.Equal(RxChannel.MaxQueued - 1, channel.Count)
    let delivered = ResizeArray<struct (uint16 * byte[])>()
    let owner =
        { new IPathOwner with
            member _.OnFrame(pathId, data) =
                delivered.Add(struct (pathId, data.ToArray()))
                0UL
            member _.Frontier = 0UL
            member _.ProduceFill(_, _) = false
            member _.Fail _ = () }
    let path = AsyncPathLink.TakeOver(link, group, channel, 16)
    (path :> IPath).Attach(owner)
    use poller = new Poller()
    try
        // Every byte reached the link's buffer above; the kernel holds nothing for a read
        // event to report, and no FIN is sent for the life of this test.
        poller.WatchRead a
        poller.Wait 0 |> ignore
        Assert.False(poller.IsReadable a, "the kernel still holds bytes: this test needs the socket empty")
        let pump () =
            (path :> IPathIo).PumpRx poller
            channel.Drain(owner, Int32.MaxValue) |> ignore
        pump ()
        // Freeing the queue must be the only event the remaining frames wait for.
        pump ()
        pump ()
        Assert.Equal((RxChannel.MaxQueued - 1) + payloads.Length, delivered.Count)
        Assert.Equal(0, channel.Count)
        Assert.True((path :> IPath).Alive, "buffered frames were dropped as if the path had closed")
        let reals =
            delivered
            |> Seq.filter (fun struct (pathId, _) -> pathId = slot)
            |> Seq.map (fun struct (_, data) -> data)
            |> Seq.toArray
        Assert.Equal(payloads.Length, reals.Length)
        for i in 0 .. payloads.Length - 1 do
            Assert.Equal<byte[]>(payloads.[i], reals.[i])
        Assert.Equal(0, a.Available)
    finally
        (path :> IPath).Close()
        group.Stop()
        (poller :> IDisposable).Dispose()
        (channel :> IDisposable).Dispose()
