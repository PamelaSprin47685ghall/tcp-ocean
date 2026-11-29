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

let private waitRead (p: Poller) (s: Socket) =
    p.WatchRead s
    p.Wait 200_000
    p.IsReadable s

let backends = TheoryData<PollerBackend>([ PollerBackend.Epoll; PollerBackend.Poll; PollerBackend.Select ])

[<Theory; MemberData(nameof backends)>]
let ``poller: a socket is readable only with input, and writable when it has space`` (backend: PollerBackend) =
    use p = new Poller(backend)
    let a, b = pair ()
    use a = a
    use b = b
    Assert.False(waitRead p b)
    a.Send([| 1uy |]) |> ignore
    Assert.True(waitRead p b)
    // Level-triggered: still readable while the byte stays unread.
    Assert.True(waitRead p b)
    b.Receive(Array.zeroCreate<byte> 8) |> ignore
    Assert.False(waitRead p b)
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
        Assert.False(waitRead p b)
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
            Assert.True(waitRead p reader)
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
        Assert.True(waitRead p b)
        // Next round watches only d: b's pending input must not end the wait.
        let t0 = Diagnostics.Stopwatch.GetTimestamp()
        Assert.False(waitRead p d)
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
            for i in 0 .. frameLength - 1 do
                Assert.Equal(byte i, buffer.[frame * frameLength + i])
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
