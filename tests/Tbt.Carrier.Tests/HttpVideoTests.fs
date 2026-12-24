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
