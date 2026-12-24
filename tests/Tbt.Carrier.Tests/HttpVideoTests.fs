module Tbt.Carrier.Tests.HttpVideoTests

open System
open System.Collections.Generic
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading
open Xunit
open Tbt.Contracts
open Tbt.Carrier

let private decodeAll (wire: byte[]) (piece: int) =
    let d = HttpVideo.Decoder()
    let output = ResizeArray<byte>()
    let buf = Array.zeroCreate<byte> (wire.Length + 65536)
    let mutable at = 0
    let mutable stalled = 0
    while at < wire.Length && not d.Failed do
        let n = min piece (wire.Length - at)
        let struct (used, produced) = d.Decode(ReadOnlySpan(wire, at, n), buf, 0, buf.Length)
        output.AddRange(buf.[0 .. produced - 1])
        at <- at + used
        if used = 0 then
            stalled <- stalled + 1
            if stalled > 2 then at <- wire.Length
        else stalled <- 0
    Assert.False(d.Failed, "decoder failed")
    output.ToArray()

let private encodeAll (writes: byte[][]) =
    let e = HttpVideo.Encoder()
    let out = ResizeArray<byte>()
    for w in writes do
        let buf = Array.zeroCreate<byte> (HttpVideo.encodedBound w.Length + 64)
        let n = e.Encode(ReadOnlySpan w, buf, 0, true)
        let m = e.Finish(buf, n)
        out.AddRange(buf.[0 .. n + m - 1])
    out.ToArray()

let private pattern (n: int) (seed: int) = Array.init n (fun i -> byte ((i * 31 + seed) % 251))

[<Fact>]
let ``video heads carry the stream path, mp2t type and browser headers`` () =
    let req = Encoding.ASCII.GetString(HttpVideo.requestHead "cdn.example")
    Assert.StartsWith("POST /live/news24.ts HTTP/1.1\r\n", req)
    Assert.Contains("\r\nHost: cdn.example\r\n", req)
    Assert.Contains("\r\nContent-Type: video/mp2t\r\n", req)
    Assert.Contains("\r\nTransfer-Encoding: chunked\r\n", req)
    Assert.Contains("\r\nUser-Agent: Mozilla/5.0", req)
    Assert.Contains("\r\nAccept: */*\r\n", req)
    Assert.Contains("\r\nCache-Control: no-cache\r\n", req)
    Assert.EndsWith("\r\n\r\n", req)
    Assert.DoesNotContain("/upload", req)
    Assert.DoesNotContain("octet-stream", req)
    Assert.True(HttpVideo.requestHead(String.replicate 200 "h").Length <= 1024)
    let resp = Encoding.ASCII.GetString HttpVideo.responseHead
    Assert.StartsWith("HTTP/1.1 200 OK\r\n", resp)
    Assert.Contains("\r\nContent-Type: video/mp2t\r\n", resp)
    Assert.Contains("\r\nTransfer-Encoding: chunked\r\n", resp)
    Assert.True(HttpVideo.isVideoRequest (ReadOnlySpan(HttpVideo.requestHead "x")))
    Assert.False(HttpVideo.isVideoRequest (ReadOnlySpan(Encoding.ASCII.GetBytes "POST /upload HTTP/1.1\r\n\r\n")))

let private chunks (wire: byte[]) =
    let result = ResizeArray<byte[]>()
    let mutable at = 0
    while at < wire.Length do
        let eol = Array.IndexOf(wire, 13uy, at)
        Assert.True(eol > at)
        Assert.Equal(10uy, wire.[eol + 1])
        let size = Convert.ToInt32(Encoding.ASCII.GetString(wire, at, eol - at), 16)
        let start = eol + 2
        Assert.True(start + size + 2 <= wire.Length)
        Assert.Equal(13uy, wire.[start + size])
        Assert.Equal(10uy, wire.[start + size + 1])
        result.Add(wire.[start .. start + size - 1])
        at <- start + size + 2
    result

[<Fact>]
let ``body starts with MPEG-TS PAT and is a stream of whole 188-byte packets`` () =
    let wire = encodeAll [| pattern 1087 1 |]
    let cs = chunks wire
    Assert.True(cs.Count >= 1)
    let body = Array.concat cs
    Assert.Equal(0, body.Length % 188)
    Assert.Equal<byte[]>(HttpVideo.patPacket, body.[0..187])
    Assert.Equal<byte[]>(HttpVideo.pmtPacket, body.[188..375])
    Assert.Equal(0x47uy, body.[0])
    Assert.Equal(0x40uy, body.[1] &&& 0x40uy)
    Assert.Equal(0, ((int body.[1] &&& 0x1F) <<< 8) ||| int body.[2])
    Assert.Equal(0uy, body.[5])
    for c in cs do Assert.Equal(0, c.Length % 188)

[<Fact>]
let ``handshake-sized, small and bulk writes round trip through any feed split`` () =
    let writes =
        [| pattern 1087 1; pattern 40 2; pattern 1 3; pattern 1415 4; pattern 300 5
           pattern 65536 6; pattern 1415 7; pattern 20000 8 |]
    let wire = encodeAll writes
    let expect = Array.concat writes
    for piece in [ 1; 2; 3; 7; 188; 189; 1000; 65536 ] do
        Assert.Equal<byte[]>(expect, decodeAll wire piece)

[<Fact>]
let ``shaping inserts null packets and varies chunk sizes; data is still recovered`` () =
    let mutable sawNull = false
    let sizes = HashSet<int>()
    let writes = [| pattern 1087 9; pattern 64 10; pattern 1415 11 |]
    for _ in 1 .. 20 do
        let wire = encodeAll writes
        for c in chunks wire do
            sizes.Add c.Length |> ignore
            let mutable p = 0
            while p < c.Length do
                let pid = ((int c.[p + 1] &&& 0x1F) <<< 8) ||| int c.[p + 2]
                if pid = HttpVideo.PidNull then sawNull <- true
                Assert.Equal(0x47uy, c.[p])
                p <- p + 188
        Assert.Equal<byte[]>(Array.concat writes, decodeAll wire 5)
    Assert.True(sawNull, "no null packets were inserted while shaping")
    Assert.True(sizes.Count >= 3, "outer chunk sizes did not vary")

[<Fact>]
let ``bootstrap frame size is not visible as a fixed outer chunk size`` () =
    let sizes = HashSet<int>()
    for _ in 1 .. 30 do
        let wire = encodeAll [| pattern 1087 12 |]
        for c in chunks wire do sizes.Add c.Length |> ignore
    Assert.True(sizes.Count >= 3, sprintf "only %d distinct chunk sizes" sizes.Count)

[<Fact>]
let ``small writes coalesced into an open chunk share it`` () =
    let e = HttpVideo.Encoder()
    let buf = Array.zeroCreate<byte> 262144
    let mutable pos = 0
    let big = pattern 40000 13
    pos <- pos + e.Encode(ReadOnlySpan big, buf, pos, true)
    pos <- pos + e.Finish(buf, pos)
    let start = pos
    for i in 1 .. 5 do
        pos <- pos + e.Encode(ReadOnlySpan(pattern 100 i), buf, pos, true)
    pos <- pos + e.Finish(buf, pos)
    let merged = chunks buf.[start .. pos - 1]
    Assert.Equal(1, merged.Count)
    let d = decodeAll buf.[0 .. pos - 1] 1000
    Assert.Equal(40000 + 500, d.Length)

[<Fact>]
let ``corrupt sync byte is rejected`` () =
    let wire = encodeAll [| pattern 500 14 |]
    let mutable at = 0
    while wire.[at] <> 13uy do at <- at + 1
    wire.[at + 2] <- 0x00uy
    let d = HttpVideo.Decoder()
    let output = Array.zeroCreate<byte> 65536
    d.Decode(ReadOnlySpan wire, output, 0, output.Length) |> ignore
    Assert.True(d.Failed)

let private socketPair () =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    let a = new TcpClient()
    a.Connect(IPAddress.Loopback, port)
    let b = listener.AcceptTcpClient()
    listener.Stop()
    a.NoDelay <- true
    b.NoDelay <- true
    a.Client.Blocking <- false
    b.Client.Blocking <- false
    a, b

let private readAvailable (s: Socket) (settleMs: int) =
    Thread.Sleep settleMs
    let ms = new IO.MemoryStream()
    let buf = Array.zeroCreate<byte> 65536
    while s.Available > 0 do
        let n = s.Receive buf
        ms.Write(buf, 0, n)
        Thread.Sleep 5
    ms.ToArray()

let private pump (link: PathLink) (want: int) =
    let got = ResizeArray<byte>()
    let deadline = Environment.TickCount64 + 5000L
    link.FrameLength <- 1
    while got.Count < want && Environment.TickCount64 < deadline do
        let r = link.Receive()
        if r = IoResult.Closed then failwith "closed"
        let mutable f = Span<byte>.Empty
        while link.TryTakeFrame(&f) do
            got.Add f.[0]
        if r = IoResult.WouldBlock then Thread.Sleep 2
    link.FrameLength <- Layout.BootFrameLength
    got.ToArray()

let private takeHead (link: PathLink) =
    let mutable failed = false
    let deadline = Environment.TickCount64 + 3000L
    let mutable ok = link.TryTakeHead(&failed)
    while not ok && not failed && Environment.TickCount64 < deadline do
        link.Receive() |> ignore
        ok <- link.TryTakeHead(&failed)
    Assert.True(ok && not failed)

[<Fact>]
let ``wire shows video request head and TS body; the server link detects it and recovers the bootstrap`` () =
    let a, b = socketPair ()
    use a = a
    use b = b
    let la = PathLink(a.Client, SocketTuning.probe ())
    la.EnableVideo()
    la.Queue(ReadOnlySpan(HttpVideo.requestHead "video.example"))
    let boot = pattern 1087 21
    la.Queue(ReadOnlySpan boot)
    while not la.TxIdle do Assert.NotEqual(IoResult.Closed, la.Send())
    let rawRequest = readAvailable b.Client 100
    let text = Encoding.ASCII.GetString rawRequest
    Assert.StartsWith("POST /live/news24.ts HTTP/1.1\r\n", text)
    Assert.Contains("Content-Type: video/mp2t", text)
    let bodyAt = text.IndexOf "\r\n\r\n"
    let body = rawRequest.[bodyAt + 4 ..]
    Assert.Equal(0x47uy, (Array.concat (chunks body)).[0])
    Assert.Equal<byte[]>(boot, decodeAll body 7)
    la.Close()

[<Fact>]
let ``two video links exchange bootstrap and data both ways intact`` () =
    let a, b = socketPair ()
    use a = a
    use b = b
    let la = PathLink(a.Client, SocketTuning.probe ())
    let lb = PathLink(b.Client, SocketTuning.probe ())
    la.EnableVideo()
    la.Queue(ReadOnlySpan(HttpVideo.requestHead "video.example"))
    let boot = pattern 1087 21
    la.Queue(ReadOnlySpan boot)
    while not la.TxIdle do Assert.NotEqual(IoResult.Closed, la.Send())
    takeHead lb
    Assert.True lb.VideoEnabled
    Assert.Equal<byte[]>(boot, pump lb 1087)
    lb.Queue(ReadOnlySpan HttpVideo.responseHead)
    let reply = pattern 1087 22
    lb.Queue(ReadOnlySpan reply)
    while not lb.TxIdle do Assert.NotEqual(IoResult.Closed, lb.Send())
    takeHead la
    Assert.Equal<byte[]>(reply, pump la 1087)
    // Small handshake-like bursts, then bulk, both directions, interleaved.
    for i in 1 .. 6 do
        let up = pattern (20 * i) (40 + i)
        la.Queue(ReadOnlySpan up)
        while not la.TxIdle do la.Send() |> ignore
        Assert.Equal<byte[]>(up, pump lb up.Length)
        let down = pattern (17 * i) (60 + i)
        lb.Queue(ReadOnlySpan down)
        while not lb.TxIdle do lb.Send() |> ignore
        Assert.Equal<byte[]>(down, pump la down.Length)
    let up = pattern 300000 31
    let down = pattern 200000 32
    la.Queue(ReadOnlySpan up)
    lb.Queue(ReadOnlySpan down)
    while not la.TxIdle do la.Send() |> ignore
    while not lb.TxIdle do lb.Send() |> ignore
    Assert.Equal<byte[]>(up, pump lb up.Length)
    Assert.Equal<byte[]>(down, pump la down.Length)
    la.Close()
    lb.Close()

[<Fact>]
let ``legacy peer heads keep the plain path unwrapped`` () =
    let a, b = socketPair ()
    use a = a
    use b = b
    let lb = PathLink(b.Client, SocketTuning.probe ())
    let head = Encoding.ASCII.GetBytes "POST /upload HTTP/1.1\r\nHost: x\r\nContent-Type: application/octet-stream\r\nTransfer-Encoding: chunked\r\n\r\n"
    let boot = pattern 1087 23
    a.Client.Send(Array.append head boot) |> ignore
    takeHead lb
    Assert.False lb.VideoEnabled
    Assert.Equal<byte[]>(boot, pump lb 1087)
    lb.Close()
// ---------------------------------------------------------------------------
// Review fixes for PR #8: regression tests.

let private chunkLines (wire: byte[]) =
    let result = ResizeArray<string * int>()
    let mutable at = 0
    while at < wire.Length do
        let eol = Array.IndexOf(wire, 13uy, at)
        Assert.True(eol > at)
        Assert.Equal(10uy, wire.[eol + 1])
        let line = Encoding.ASCII.GetString(wire, at, eol - at)
        let size = Convert.ToInt32(line, 16)
        result.Add(line, size)
        at <- eol + 2 + size + 2
    result

[<Fact>]
let ``chunk size lines use minimal lowercase hex without leading zeros`` () =
    let writes = [| pattern 1087 1; pattern 40 2; pattern 1415 3; pattern 300 4; pattern 40000 5; pattern 1415 6 |]
    let mutable sawTwoDigits = false
    let mutable sawFourDigits = false
    for _ in 1 .. 10 do
        let wire = encodeAll writes
        for line, size in chunkLines wire do
            Assert.Equal(size.ToString "x", line)
            Assert.False(line.Length > 1 && line.[0] = '0')
            if line.Length = 2 then sawTwoDigits <- true
            if line.Length = 4 then sawFourDigits <- true
        Assert.Equal<byte[]>(Array.concat writes, decodeAll wire 3)
    Assert.True(sawTwoDigits, "no two-digit chunk size line")
    // encodeAll finishes (closes) every chunk, so bulk chunks are capped by MaxChunkPayload.
    let e = HttpVideo.Encoder()
    let big = pattern 200000 7
    let buf = Array.zeroCreate<byte> (HttpVideo.encodedBound big.Length)
    let mutable pos = 0
    pos <- pos + e.Encode(ReadOnlySpan big, buf, 0, true)
    for _ in 1 .. 12 do
        pos <- pos + e.Encode(ReadOnlySpan(pattern 3000 8), buf, pos, true)
    pos <- pos + e.Finish(buf, pos)
    for line, size in chunkLines buf.[0 .. pos - 1] do
        Assert.Equal(size.ToString "x", line)
        if line.Length = 4 then sawFourDigits <- true
    Assert.True(sawFourDigits, "no four-digit chunk size line")

/// A data packet carrying declared inner bytes (adaptation field absent).
let private dataPacket (payload: byte[]) (declared: int) =
    let p = Array.create 188 0xFFuy
    p.[0] <- 0x47uy
    p.[1] <- 0x01uy
    p.[2] <- 0x01uy
    p.[3] <- 0x10uy
    p.[4] <- byte (declared >>> 8)
    p.[5] <- byte declared
    Array.blit payload 0 p 6 payload.Length
    p

let private chunkOf (payload: byte[]) =
    let head = Encoding.ASCII.GetBytes(payload.Length.ToString "x" + "\r\n")
    Array.concat [ head; payload; [| 13uy; 10uy |] ]

[<Fact>]
let ``decode with a small output limit never writes past it and resumes without loss`` () =
    let pieces = ResizeArray<byte[]>()
    let expect = ResizeArray<byte>()
    let rnd = Random 7
    pieces.Add HttpVideo.patPacket
    pieces.Add HttpVideo.pmtPacket
    for i in 0 .. 300 do
        let kind = rnd.Next 4
        if kind = 3 then
            let n = Array.create 188 0xFFuy
            n.[0] <- 0x47uy; n.[1] <- 0x1Fuy; n.[2] <- 0xFFuy; n.[3] <- 0x10uy
            pieces.Add n
        else
            let len = if kind = 0 then 0 elif kind = 1 then 1 + rnd.Next 40 else 182
            let payload = pattern len (i + 1)
            pieces.Add(dataPacket payload len)
            expect.AddRange payload
    let wire = ResizeArray<byte>()
    let mutable k = 0
    while k < pieces.Count do
        let take = min (1 + rnd.Next 5) (pieces.Count - k)
        wire.AddRange(chunkOf (Array.concat (pieces.GetRange(k, take))))
        k <- k + take
    let wire = wire.ToArray()
    let expect = expect.ToArray()
    for outCap in [ 182; 183; 200; 364; 400 ] do
        for piece in [ 1; 2; 187; 188; 189; 1000 ] do
            let d = HttpVideo.Decoder()
            let guard = Array.create (outCap + 64) 0xEEuy
            let got = ResizeArray<byte>()
            let mutable at = 0
            let mutable held = 0
            let mutable calls = 0
            while at < wire.Length && not d.Failed do
                calls <- calls + 1
                Assert.True(calls < 1000000, "decoder stalled")
                let n = min piece (wire.Length - at)
                let struct (used, produced) = d.Decode(ReadOnlySpan(wire, at, n), guard, held, outCap)
                Assert.True(held + produced <= outCap)
                for j in outCap .. guard.Length - 1 do Assert.Equal(0xEEuy, guard.[j])
                got.AddRange(guard.[held .. held + produced - 1])
                at <- at + used
                held <- held + produced
                if outCap - held < HttpVideo.MaxPacketPayload || rnd.Next 3 = 0 then held <- 0
            Assert.False d.Failed
            Assert.Equal<byte[]>(expect, got.ToArray())

[<Fact>]
let ``encodedBound covers worst-case shaping output for batched writes`` () =
    let rnd = Random 11
    for _ in 1 .. 40 do
        let e = HttpVideo.Encoder()
        for i in 1 .. 300 do
            let n = 1 + rnd.Next 20
            let buf = Array.zeroCreate<byte> (HttpVideo.encodedBound n)
            let w = e.Encode(ReadOnlySpan(pattern n i), buf, 0, true)
            let f = e.Finish(buf, w)
            Assert.True(w + f <= HttpVideo.encodedBound n, sprintf "tiny write %d: %d > %d" n (w + f) (HttpVideo.encodedBound n))
    for size in [ 16 * 1368; 32 * 1368; 32 * 2048; 1; 15; 16; 17 ] do
        for _ in 1 .. 20 do
            let e2 = HttpVideo.Encoder()
            let buf = Array.zeroCreate<byte> (HttpVideo.encodedBound size + 4096)
            let w = e2.Encode(ReadOnlySpan(pattern size size), buf, 0, true)
            let f = e2.Finish(buf, w)
            Assert.True(w + f <= HttpVideo.encodedBound size, sprintf "batch %d: %d > bound %d" size (w + f) (HttpVideo.encodedBound size))
    Assert.True(HttpVideo.encodedBound 0 > 0)
    Assert.True(HttpVideo.encodedBound Int32.MaxValue > 0)

[<Fact>]
let ``innerSeen saturates and never falls back into shaping after 2 GiB`` () =
    let e = HttpVideo.Encoder()
    let block = pattern (1 <<< 20) 5
    let buf = Array.zeroCreate<byte> (HttpVideo.encodedBound block.Length)
    let mutable sent = 0L
    while sent < 2200L * 1024L * 1024L do
        let w = e.Encode(ReadOnlySpan block, buf, 0, true)
        e.Finish(buf, w) |> ignore
        sent <- sent + int64 block.Length
        Assert.True(e.InnerSeen <= HttpVideo.ShapingBytes)
    Assert.Equal(HttpVideo.ShapingBytes, e.InnerSeen)
    let w = e.Encode(ReadOnlySpan(pattern 30000 6), buf, 0, true)
    let f = e.Finish(buf, w)
    let body = Array.concat (chunks buf.[0 .. w + f - 1])
    let mutable p = 0
    while p < body.Length do
        let pid = ((int body.[p + 1] &&& 0x1F) <<< 8) ||| int body.[p + 2]
        Assert.NotEqual(HttpVideo.PidNull, pid)
        p <- p + 188

let private failsOn (wire: byte[]) =
    let d = HttpVideo.Decoder()
    let output = Array.zeroCreate<byte> 65536
    let mutable at = 0
    let mutable calls = 0
    while at < wire.Length && not d.Failed && calls < 1000 do
        calls <- calls + 1
        let struct (used, _) = d.Decode(ReadOnlySpan(wire, at, wire.Length - at), output, 0, output.Length)
        at <- at + used
        if used = 0 then at <- wire.Length
    d.Failed

[<Fact>]
let ``malformed chunk extensions and line endings are rejected`` () =
    let pkt = dataPacket (pattern 20 1) 20
    let hex = pkt.Length.ToString "x"
    let body = Array.concat [ pkt; [| 13uy; 10uy |] ]
    let mk (line: string) = Array.concat [ Encoding.ASCII.GetBytes line; body ]
    Assert.False(failsOn (mk (hex + ";foo=bar\r\n")))
    Assert.False(failsOn (mk (hex + "\r\n")))
    Assert.True(failsOn (mk (hex + "\n")))
    Assert.True(failsOn (mk (hex + "\rX\n")))
    Assert.True(failsOn (mk (hex + ";a\r\r\n")))
    Assert.True(failsOn (mk (hex + ";" + System.String('a', 200) + "\r\n")))
    Assert.True(failsOn (mk ("1;" + System.String('b', 5000))))
    let within = hex + ";" + System.String('a', HttpVideo.MaxChunkHeaderLength - hex.Length - 1 - 2)
    Assert.Equal(HttpVideo.MaxChunkHeaderLength, within.Length + 2)
    Assert.False(failsOn (mk (within + "\r\n")))
    let d = HttpVideo.Decoder()
    let output = Array.zeroCreate<byte> 65536
    let evil = mk ("1;" + System.String('c', 300) + "\r\n")
    for i in 0 .. evil.Length - 1 do
        if not d.Failed then d.Decode(ReadOnlySpan(evil, i, 1), output, 0, output.Length) |> ignore
    Assert.True d.Failed

[<Fact>]
let ``AllowVideoDetect = false keeps a video request on the plain path`` () =
    let a, b = socketPair ()
    use a = a
    use b = b
    let lb = PathLink(b.Client, SocketTuning.probe ())
    lb.AllowVideoDetect <- false
    let head = HttpVideo.requestHead "video.example"
    let boot = pattern 1087 23
    a.Client.Send(Array.append head boot) |> ignore
    takeHead lb
    Assert.False lb.VideoEnabled
    Assert.Equal<byte[]>(boot, pump lb 1087)
    lb.Close()

let private serverVideoLink (client: Socket) (server: Socket) =
    let lb = PathLink(server, SocketTuning.probe ())
    client.Send(HttpVideo.requestHead "video.example") |> ignore
    takeHead lb
    Assert.True lb.VideoEnabled
    lb

/// Server link whose peer already sent the video request head through its own link.
let private serverVideoLinkSent (server: Socket) =
    let lb = PathLink(server, SocketTuning.probe ())
    takeHead lb
    Assert.True lb.VideoEnabled
    lb

let private waitAvailable (s: Socket) (want: int) =
    let deadline = Environment.TickCount64 + 5000L
    while s.Available < want && Environment.TickCount64 < deadline do Thread.Sleep 2

[<Fact>]
let ``tx buffer growth keeps queued unsent bytes intact`` () =
    let a, b = socketPair ()
    use a = a
    use b = b
    a.Client.SendBufferSize <- 4096
    b.Client.ReceiveBufferSize <- 4096
    let la = PathLink(a.Client, SocketTuning.probe ())
    la.EnableVideo()
    la.Queue(ReadOnlySpan(HttpVideo.requestHead "video.example"))
    let first = pattern 150000 41
    la.Queue(ReadOnlySpan first)
    Assert.False la.TxIdle
    la.Send() |> ignore
    Assert.False(la.TxIdle, "expected a partial send")
    let second = pattern 400000 42
    la.Queue(ReadOnlySpan second)
    let lb = serverVideoLinkSent b.Client
    let got = ResizeArray<byte>()
    let want = first.Length + second.Length
    lb.FrameLength <- 1
    let deadline = Environment.TickCount64 + 20000L
    while got.Count < want && Environment.TickCount64 < deadline do
        if not la.TxIdle then la.Send() |> ignore
        lb.Receive() |> ignore
        let mutable f = Span<byte>.Empty
        while lb.TryTakeFrame(&f) do got.Add f.[0]
        Thread.Sleep 1
    Assert.False lb.WrapperFailed
    Assert.Equal<byte[]>(Array.append first second, got.ToArray())
    la.Close()
    lb.Close()

type private FrameCollector() =
    let frames = ResizeArray<byte[]>()
    member _.Frames = frames
    interface IPathOwner with
        member _.OnFrame(_, frame) =
            frames.Add(frame.ToArray())
            0UL
        member _.Frontier = 0UL
        member _.ProduceFill(_, _) = false
        member _.Fail(_) = ()

let private drainBudgeted (link: PathLink) (poller: Poller) (budget: int) =
    poller.Wait 1000 |> ignore
    let mutable b = budget
    link.ReceiveBudgeted(poller, &b)

[<Fact>]
let ``ReceiveBudgeted in video mode keeps tail frames on peer EOF`` () =
    let a, b = socketPair ()
    use a = a
    use b = b
    let la = PathLink(a.Client, SocketTuning.probe ())
    la.EnableVideo()
    la.Queue(ReadOnlySpan(HttpVideo.requestHead "video.example"))
    let frames = [| pattern 1087 51; pattern 1087 52; pattern 1087 53 |]
    for f in frames do la.Queue(ReadOnlySpan f)
    while not la.TxIdle do la.Send() |> ignore
    let lb = serverVideoLink a.Client b.Client
    let owner = FrameCollector()
    (lb :> IPath).Attach owner
    use poller = new Poller(PollerBackend.Poll)
    poller.WatchRead b.Client
    waitAvailable b.Client 1
    a.Client.Shutdown SocketShutdown.Send
    Thread.Sleep 50
    let mutable guard = 0
    let mutable more = true
    while more && guard < 20 do
        more <- drainBudgeted lb poller 1
        guard <- guard + 1
    let got = owner.Frames |> Seq.toArray
    Assert.Equal(3, got.Length)
    for i in 0 .. 2 do Assert.Equal<byte[]>(frames.[i], got.[i])
    la.Close()
    lb.Close()

[<Fact>]
let ``ReceiveBudgeted in video mode reports buffered frames when budget is 0`` () =
    let a, b = socketPair ()
    use a = a
    use b = b
    let la = PathLink(a.Client, SocketTuning.probe ())
    la.EnableVideo()
    la.Queue(ReadOnlySpan(HttpVideo.requestHead "video.example"))
    while not la.TxIdle do la.Send() |> ignore
    let lb = serverVideoLinkSent b.Client
    let owner = FrameCollector()
    (lb :> IPath).Attach owner
    // Frames arrive after Attach, so they stay buffered until ReceiveBudgeted takes them.
    let frames = [| pattern 1087 54; pattern 1087 55 |]
    for f in frames do la.Queue(ReadOnlySpan f)
    while not la.TxIdle do la.Send() |> ignore
    use poller = new Poller(PollerBackend.Poll)
    poller.WatchRead b.Client
    waitAvailable b.Client 1
    lb.Receive() |> ignore
    Assert.True lb.HasBufferedFrame
    let more = drainBudgeted lb poller 0
    Assert.True(more, "budget 0 must report the frames buffered in the decoded buffer")
    let mutable bdg = 10
    poller.Wait 10 |> ignore
    lb.ReceiveBudgeted(poller, &bdg) |> ignore
    Assert.Equal(2, owner.Frames.Count)
    la.Close()
    lb.Close()

// ---------------------------------------------------------------------------
// Async path handover and wrapper receive/transmit accounting.

type private CollectOwner() =
    let frames = ResizeArray<byte[]>()
    member _.Frames = frames
    interface IPathOwner with
        member _.OnFrame(_, frame) =
            frames.Add(frame.ToArray())
            0UL
        member _.Frontier = 0UL
        member _.ProduceFill(_, _) = false
        member _.Fail(_) = ()

let private drainChannel (channel: RxChannel) (owner: CollectOwner) =
    channel.Drain(owner :> IPathOwner) |> ignore
    owner.Frames |> Seq.toArray

let private waitUntil (timeoutMs: int) (cond: unit -> bool) =
    let deadline = Environment.TickCount64 + int64 timeoutMs
    while not (cond ()) && Environment.TickCount64 < deadline do Thread.Sleep 2
    cond ()

/// Client video link that sent its head and the bootstrap, and the server link that parsed the head.
let private videoPair () =
    let a, b = socketPair ()
    let la = PathLink(a.Client, SocketTuning.probe ())
    la.EnableVideo()
    la.Queue(ReadOnlySpan(HttpVideo.requestHead "video.example"))
    a, b, la

[<Fact>]
let ``Detach hands over more than 64 KiB of decoded plus undecoded wrapper bytes without loss`` () =
    let a, b, la = videoPair ()
    use a = a
    use b = b
    b.Client.ReceiveBufferSize <- 1 <<< 20
    a.Client.SendBufferSize <- 1 <<< 20
    let boot = pattern 1087 61
    la.Queue(ReadOnlySpan boot)
    while not la.TxIdle do la.Send() |> ignore
    // Many frames right behind the handshake: far more than one 64 KiB buffer.
    let frames = [| for i in 1 .. 80 -> pattern 1087 (70 + i) |]
    for f in frames do
        la.Queue(ReadOnlySpan f)
        while not la.TxIdle do la.Send() |> ignore
    let lb = serverVideoLinkSent b.Client
    Thread.Sleep 100
    // Read without taking frames so decoded and undecoded bytes pile up.
    for _ in 1 .. 20 do
        lb.Receive() |> ignore
    Assert.True(lb.Buffered > 65536 - 1087, sprintf "only %d decoded bytes buffered" lb.Buffered)
    let group = new AsyncPollerGroup(1)
    let channel = new RxChannel()
    let path = AsyncPathLink.TakeOver(lb, group, channel, 16)
    (path :> IPath).Attach(CollectOwner() :> IPathOwner)
    group.Add(path :> IPathIo)
    group.Start()
    let owner = CollectOwner()
    let want = 1 + frames.Length
    waitUntil 10000 (fun () -> channel.Drain(owner :> IPathOwner) |> ignore; owner.Frames.Count >= want) |> ignore
    group.Stop()
    (path :> IPath).Close()
    (channel :> IDisposable).Dispose()
    let got = owner.Frames |> Seq.toArray
    Assert.Equal(want, got.Length)
    Assert.Equal<byte[]>(boot, got.[0])
    for i in 0 .. frames.Length - 1 do Assert.Equal<byte[]>(frames.[i], got.[i + 1])
    la.Close()

[<Fact>]
let ``wrapper failure detected before Detach is propagated to the async path`` () =
    let a, b, la = videoPair ()
    use a = a
    use b = b
    la.Queue(ReadOnlySpan(pattern 1087 62))
    while not la.TxIdle do la.Send() |> ignore
    let lb = serverVideoLinkSent b.Client
    Thread.Sleep 50
    lb.Receive() |> ignore
    // Corrupt the stream: a chunk size line that is not hex.
    a.Client.Send(Encoding.ASCII.GetBytes "zz\r\n") |> ignore
    Thread.Sleep 50
    lb.Receive() |> ignore
    Assert.True lb.WrapperFailed
    let group = new AsyncPollerGroup(1)
    let channel = new RxChannel()
    let path = AsyncPathLink.TakeOver(lb, group, channel, 16)
    group.Add(path :> IPathIo)
    group.Start()
    let dead = waitUntil 5000 (fun () -> not (path :> IPath).Alive)
    group.Stop()
    (path :> IPath).Close()
    (channel :> IDisposable).Dispose()
    Assert.True(dead, "async path kept running with a failed wrapper")
    la.Close()

[<Fact>]
let ``async video path encodes a large shaping batch and counts encoded bytes still unsent`` () =
    let a, b = socketPair ()
    use a = a
    use b = b
    // Small kernel buffers so the async sender blocks while the peer does not read.
    b.Client.ReceiveBufferSize <- 4096
    a.Client.SendBufferSize <- 4096
    // Client link on a sends the video head and bootstrap; server link on b parses the head.
    let la = PathLink(a.Client, SocketTuning.probe ())
    la.EnableVideo()
    la.Queue(ReadOnlySpan(HttpVideo.requestHead "video.example"))
    let boot = pattern 1087 63
    la.Queue(ReadOnlySpan boot)
    while not la.TxIdle do la.Send() |> ignore
    let lb = serverVideoLinkSent b.Client
    Assert.Equal<byte[]>(boot, pump lb 1087)
    lb.Queue(ReadOnlySpan HttpVideo.responseHead)
    let reply = pattern 1087 65
    lb.Queue(ReadOnlySpan reply)
    while not lb.TxIdle do lb.Send() |> ignore
    takeHead la
    Assert.Equal<byte[]>(reply, pump la 1087)
    // Hand the client link to an IO thread, then commit a large batch while still shaping.
    let group = new AsyncPollerGroup(1)
    let channel = new RxChannel()
    let path = AsyncPathLink.TakeOver(la, group, channel, 64)
    let outFrames = [| for i in 1 .. 40 -> pattern 1087 (140 + i) |]
    for f in outFrames do
        let mutable span = Span<byte>.Empty
        Assert.True((path :> IPath).TryBeginFrame(&span))
        f.AsSpan().CopyTo span
        path.CommitFrameDeferred()
    Assert.Equal(40 * 1087, path.PendingTxBytes)
    (path :> IPath).Attach(CollectOwner() :> IPathOwner)
    group.Add(path :> IPathIo)
    group.Start()
    // The peer does not read, so the socket blocks and encoded bytes stay in encBuf.
    let blocked = waitUntil 5000 (fun () -> path.WouldBlockCount > 0L)
    Thread.Sleep 50
    let pendingWhileBlocked = path.PendingTxBytes
    let unsentWhileBlocked = (path :> IPath).UnsentBytes
    // Now read everything on the peer and decode it.
    let got = ResizeArray<byte>()
    lb.FrameLength <- 1
    let want = outFrames.Length * 1087
    let stop = Environment.TickCount64 + 15000L
    while got.Count < want && Environment.TickCount64 < stop do
        lb.Receive() |> ignore
        let mutable f = Span<byte>.Empty
        while lb.TryTakeFrame(&f) do got.Add f.[0]
        Thread.Sleep 1
    lb.FrameLength <- 1087
    let drained = waitUntil 5000 (fun () -> path.PendingTxBytes = 0)
    group.Stop()
    (path :> IPath).Close()
    (channel :> IDisposable).Dispose()
    Assert.True(blocked, "send never blocked")
    // EncodeRun retires ring slots as soon as it encodes them, so while the socket is blocked
    // most of the batch sits encoded in encBuf: anything above the frames still in the ring
    // can only come from encBuf accounting.
    Assert.True(pendingWhileBlocked > 8 * 1087, sprintf "PendingTxBytes ignored encoded bytes waiting in encBuf (%d)" pendingWhileBlocked)
    Assert.True(unsentWhileBlocked >= pendingWhileBlocked, "UnsentBytes ignored encoded bytes waiting in encBuf")
    Assert.True(drained, "pending bytes never drained")
    Assert.False lb.WrapperFailed
    Assert.Equal<byte[]>(Array.concat outFrames, got.ToArray())
    lb.Close()

let ``async video path decodes wire bytes left pending when receive resumes after backpressure`` () =
    let a, b = socketPair ()
    use a = a
    use b = b
    let sender = PathLink(a.Client, SocketTuning.probe ())
    sender.EnableVideo()
    sender.Queue(ReadOnlySpan(HttpVideo.requestHead "video.example"))
    let boot = pattern 1087 64
    sender.Queue(ReadOnlySpan boot)
    while not sender.TxIdle do sender.Send() |> ignore
    let lb = serverVideoLinkSent b.Client
    let group = new AsyncPollerGroup(1)
    let channel = new RxChannel()
    let path = AsyncPathLink.TakeOver(lb, group, channel, 16)
    (path :> IPath).Attach(CollectOwner() :> IPathOwner)
    // Fill the channel to its limit so the path pauses receiving.
    let filler = System.Buffers.ArrayPool<byte>.Shared.Rent 8
    let mutable filled = 0
    while channel.TryEnqueue(RxFrame(0us, System.Buffers.ArrayPool<byte>.Shared.Rent 8, 0, false, 0UL)) do filled <- filled + 1
    System.Buffers.ArrayPool<byte>.Shared.Return filler
    Assert.False channel.HasSpace
    group.Add(path :> IPathIo)
    group.Start()
    // Send more frames than fit in the decoded buffer while paused/backpressured.
    let frames = [| for i in 1 .. 120 -> pattern 1087 (150 + i % 100) |]
    let writer = Thread(fun () ->
        for f in frames do
            sender.Queue(ReadOnlySpan f)
            while not sender.TxIdle do sender.Send() |> ignore)
    writer.Start()
    Thread.Sleep 500
    // Release the channel: the paused path must resume and deliver everything.
    let sink = CollectOwner()
    let got = ResizeArray<byte[]>()
    let stop = Environment.TickCount64 + 20000L
    while got.Count < 1 + frames.Length && Environment.TickCount64 < stop do
        sink.Frames.Clear()
        channel.Drain(sink :> IPathOwner) |> ignore
        for fr in sink.Frames do
            if fr.Length = 1087 then got.Add fr
        Thread.Sleep 5
    writer.Join 5000 |> ignore
    group.Stop()
    (path :> IPath).Close()
    (channel :> IDisposable).Dispose()
    Assert.Equal(1 + frames.Length, got.Count)
    Assert.Equal<byte[]>(boot, got.[0])
    for i in 0 .. frames.Length - 1 do Assert.Equal<byte[]>(frames.[i], got.[i + 1])
    sender.Close()

// ---------------------------------------------------------------------------
// Wire bytes left undecoded while the decoded buffer had no room at its tail.

let private fld (o: obj) (name: string) =
    let f = o.GetType().GetField(name, Reflection.BindingFlags.Instance ||| Reflection.BindingFlags.NonPublic)
    Assert.False(isNull f, "missing field " + name)
    f

let private getF<'T> (o: obj) (name: string) = (fld o name).GetValue o :?> 'T
let private setF (o: obj) (name: string) (v: obj) = (fld o name).SetValue(o, v)

/// Arrange an async video path (driven by hand, no IO thread) in the state
/// `not rxPaused`, `wireWaitsForRoom = true`, with decoded bytes parked at
/// [rxStart0, rxStart0 + parked.Length) and `frames` sitting undecoded in wireBuf,
/// then pump it like the IO loop while the peer sends nothing more.
let private pendingWireScenario (rxStart0: int) (parked: byte[]) (frames: byte[][]) =
    let a, b = socketPair ()
    let sender = PathLink(a.Client, SocketTuning.probe ())
    sender.EnableVideo()
    sender.Queue(ReadOnlySpan(HttpVideo.requestHead "video.example"))
    let boot = pattern 1087 71
    sender.Queue(ReadOnlySpan boot)
    while not sender.TxIdle do sender.Send() |> ignore
    let lb = serverVideoLinkSent b.Client
    Assert.Equal<byte[]>(boot, pump lb 1087)
    let group = new AsyncPollerGroup(1)
    let channel = new RxChannel()
    let path = AsyncPathLink.TakeOver(lb, group, channel, 16)
    (path :> IPath).Attach(CollectOwner() :> IPathOwner)
    let io = path :> IPathIo
    let p = path :> obj
    let dec = getF<obj> p "wrapperIn"
    let betweenChunks = not (getF<bool> dec "inChunk") && getF<int> dec "packetLen" = 0 && getF<int> dec "afterChunk" = 0
    // Encode the frames the way the peer would, and park them undecoded in wireBuf.
    let wireBytes = encodeAll [| for f in frames -> f |]
    let wire = getF<byte[]> p "wireBuf"
    Assert.True(wireBytes.Length <= wire.Length)
    Buffer.BlockCopy(wireBytes, 0, wire, 0, wireBytes.Length)
    setF p "wireStart" 0
    setF p "wireEnd" wireBytes.Length
    let rxBuf = getF<byte[]> p "rxBuf"
    Buffer.BlockCopy(parked, 0, rxBuf, rxStart0, parked.Length)
    setF p "rxStart" rxStart0
    setF p "rxEnd" (rxStart0 + parked.Length)
    setF p "rxPaused" false
    setF p "wireWaitsForRoom" true
    let poller = new Poller()
    io.WatchForIo poller
    poller.Wait 0 |> ignore
    let readable = poller.IsReadable path.Socket
    let runnableBefore = io.HasRunnableRx
    let owner = CollectOwner()
    let got = ResizeArray<byte[]>()
    let collect () =
        owner.Frames.Clear()
        channel.Drain(owner :> IPathOwner) |> ignore
        for fr in owner.Frames do got.Add fr
    let sw = Diagnostics.Stopwatch.StartNew()
    let mutable pumps = 0
    io.PumpRx poller
    pumps <- pumps + 1
    collect ()
    // Mimic the IO loop: keep pumping while the path claims runnable input.
    while io.HasRunnableRx && pumps < 100000 && sw.ElapsedMilliseconds < 3000L do
        io.PumpRx poller
        pumps <- pumps + 1
        collect ()
    let result =
        {| BetweenChunks = betweenChunks
           RunnableBefore = runnableBefore
           Readable = readable
           Pumps = pumps
           RunnableAfter = io.HasRunnableRx
           WireLeft = getF<int> p "wireEnd" - getF<int> p "wireStart"
           Frames = got.ToArray()
           Paused = getF<bool> p "rxPaused"
           Failed = getF<bool> p "wrapFailed"
           Alive = (path :> IPath).Alive |}
    (path :> IPath).Close()
    (channel :> IDisposable).Dispose()
    (poller :> IDisposable).Dispose()
    sender.Close()
    a.Dispose()
    b.Dispose()
    result

[<Fact>]
let ``async video path decodes wire left waiting for room without a new socket event (compaction edge)`` () =
    // Parked decoded bytes: 41 whole frames plus the first 833 bytes of the next frame.
    let parkedFrames = [| for i in 1 .. 41 -> pattern 1087 (80 + i) |]
    let next = pattern 1087 130
    let parked = Array.append (Array.concat parkedFrames) next.[0..832]
    let rxStart0 = 20000
    let rxEnd0 = rxStart0 + parked.Length
    Assert.True(rxStart0 > 0 && rxStart0 <= 32768)
    Assert.True(rxEnd0 > 65354)
    Assert.True(65536 - rxEnd0 <= HttpVideo.MaxPacketPayload)
    Assert.True(65536 - parked.Length > HttpVideo.MaxPacketPayload)
    // Wire carries the rest of the partial frame plus 5 more frames.
    let more = [| for i in 1 .. 5 -> pattern 1087 (140 + i) |]
    let wireInner = Array.append next.[833..] (Array.concat more)
    let r = pendingWireScenario rxStart0 parked [| wireInner |]
    Assert.True(r.BetweenChunks, "decoder was not between chunks after the handshake")
    Assert.False(r.Readable, "socket readable: test would not isolate the no-event path")
    Assert.True(r.RunnableBefore, "arranged state is not reported runnable")
    Assert.False(r.Failed)
    Assert.True(r.Alive)
    Assert.False(r.Paused)
    let expected = Array.concat [ Array.concat parkedFrames; next; wireInner.[1087 - 833 ..] ]
    let gotBytes = if r.Frames.Length = 0 then [||] else Array.concat r.Frames
    Assert.True(not r.RunnableAfter, sprintf "HasRunnableRx stayed true after %d pumps (wire left %d)" r.Pumps r.WireLeft)
    Assert.Equal(0, r.WireLeft)
    Assert.Equal(41 + 1 + 5, r.Frames.Length)
    Assert.Equal<byte[]>(expected, gotBytes)

[<Fact>]
let ``async video path decodes wire left waiting for room without a new socket event (compacted buffer)`` () =
    let frames = [| for i in 1 .. 6 -> pattern 1087 (160 + i) |]
    let r = pendingWireScenario 0 [||] frames
    Assert.True r.BetweenChunks
    Assert.False r.Readable
    Assert.True r.RunnableBefore
    Assert.False r.Failed
    Assert.True(not r.RunnableAfter, sprintf "HasRunnableRx stayed true after %d pumps (wire left %d)" r.Pumps r.WireLeft)
    Assert.Equal(0, r.WireLeft)
    Assert.Equal(frames.Length, r.Frames.Length)
    for i in 0 .. frames.Length - 1 do Assert.Equal<byte[]>(frames.[i], r.Frames.[i])
