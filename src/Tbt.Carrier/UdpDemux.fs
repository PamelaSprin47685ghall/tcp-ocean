/// Server-side UDP demultiplexer for the public UDP carrier (phase 1). One wildcard
/// datagram socket serves every session path. A datagram from a peer that is already
/// bound goes straight to that path's receive queue. A peer that is not bound is
/// offered to the server's classifier with the datagram that arrived; when the
/// classifier does not bind it, the datagram is buffered (bounded) so the server can
/// replay it once its session state can match. One frame is one datagram (frame <=
/// UDP payload), so no reassembly is needed and a buffered datagram is the frame
/// verbatim.
///
/// The binding is a receive sink, not a concrete path type: the demux delivers
/// messages and never inspects a path, so `UdpPath` and `UdpDemux` stay independent
/// and either may be compiled first.
namespace Tbt.Carrier

open System
open System.Collections.Generic
open System.Net
open System.Net.Sockets

module private UdpDemuxBounds =
    /// Buffered datagrams kept per unclassified peer; further ones are dropped.
    [<Literal>]
    let FramesPerPeer = 4
    /// Unclassified peers kept before a new peer is dropped.
    [<Literal>]
    let Peers = 256
    /// Grace for an unclassified peer, matching the TCP pending handshake window.
    [<Literal>]
    let GraceMs = 15_000L
    /// One datagram buffer, big enough for any frame on the largest allowed MTU.
    [<Literal>]
    let MaxDatagram = 2048

[<Sealed>]
type UdpDemux(socket: Socket) =
    // Peer -> sink that queues one whole datagram for that peer's path.
    let routing = Dictionary<IPEndPoint, byte[] -> unit>()
    // Peer -> (first seen ms, buffered datagrams in arrival order).
    let pending = Dictionary<IPEndPoint, struct (int64 * Queue<byte[]>)>()

    let nowMs () = Environment.TickCount64

    /// Drop unclassified peers older than the grace window. Their buffered frames are
    /// handshake traffic the server no longer has state to match; a live client
    /// re-sends the bootstrap and re-registers.
    let reap () =
        if pending.Count > 0 then
            let now = nowMs ()
            // Collect first, then remove: mutating a dictionary while enumerating it is
            // illegal, and a two-pass scan keeps the rule explicit.
            let dead = ResizeArray<IPEndPoint>()
            for KeyValue (peer, struct (firstAt, _)) in pending do
                if now - firstAt > UdpDemuxBounds.GraceMs then dead.Add peer
            for peer in dead do pending.Remove peer |> ignore

    member _.Socket = socket

    /// Unclassified peers currently buffered (for server stats and reaping pressure).
    member _.PendingCount = pending.Count

    /// Bind a peer to the sink that queues its datagrams. Frames buffered before
    /// classification were handshake traffic the classifier has already consumed, so
    /// they are dropped, not delivered as data.
    member _.Register(remote: IPEndPoint, enqueue: byte[] -> unit) =
        routing.[remote] <- enqueue
        pending.Remove remote |> ignore

    /// A path died: drop its binding. The shared socket stays with the reactor.
    member _.RemovePath(remote: IPEndPoint) = routing.Remove remote |> ignore

    /// Send one whole frame to a peer through the shared socket. A datagram failure
    /// (ICMP unreachable on a dead peer) is not fatal to the demux: the path's own
    /// liveness supervision rebuilds it.
    member _.SendTo(remote: IPEndPoint, data: ReadOnlySpan<byte>) =
        try socket.SendTo(data, SocketFlags.None, remote) |> ignore
        with :? SocketException -> ()

    /// Read every ready datagram. Bound peers are fed at once; an unbound peer is
    /// offered to `classify` once (the first datagram covers the cost) and buffered
    /// when the classifier declines. Returns the number of datagrams processed.
    member _.Drain(classify: IPEndPoint -> byte[] -> (byte[] -> unit) voption) : int =
        reap ()
        let buf = Array.zeroCreate UdpDemuxBounds.MaxDatagram
        let mutable ep: EndPoint = IPEndPoint(IPAddress.Any, 0)
        let mutable count = 0
        let mutable running = true
        while running do
            let n =
                try socket.ReceiveFrom(buf, 0, buf.Length, SocketFlags.None, &ep)
                with :? SocketException -> -1
            // A datagram socket returns 0 for a legitimate zero-length datagram, not EOF;
            // only a negative result (WouldBlock, caught above) ends the pass. Treating 0
            // as end-of-pass would drop the empty frame and every datagram behind it.
            if n < 0 then running <- false
            else
                count <- count + 1
                match ep with
                | :? IPEndPoint as remote ->
                    // Copy out of the reused buffer: a sink keeps the array.
                    let data = Array.sub buf 0 n
                    match routing.TryGetValue remote with
                    | true, enqueue -> enqueue data
                    | _ ->
                        match classify remote data with
                        | ValueSome enqueue ->
                            routing.[remote] <- enqueue
                            pending.Remove remote |> ignore
                        | ValueNone ->
                            match pending.TryGetValue remote with
                            | true, struct (_, frames) ->
                                if frames.Count < UdpDemuxBounds.FramesPerPeer then frames.Enqueue data
                            | _ ->
                                if pending.Count < UdpDemuxBounds.Peers then
                                    let frames = Queue<byte[]>()
                                    frames.Enqueue data
                                    pending.[remote] <- struct (nowMs (), frames)
                | _ -> ()
        count

    /// Re-offer buffered peers to `classify`. The server calls this after its session
    /// state changes (a JOIN that arrived before its session existed may now match).
    member _.RetryPending(classify: IPEndPoint -> byte[] -> (byte[] -> unit) voption) : unit =
        reap ()
        for KeyValue (peer, struct (_, frames)) in Seq.toArray pending do
            if frames.Count > 0 then
                match classify peer (frames.Peek()) with
                | ValueSome enqueue ->
                    routing.[peer] <- enqueue
                    pending.Remove peer |> ignore
                | ValueNone -> ()
