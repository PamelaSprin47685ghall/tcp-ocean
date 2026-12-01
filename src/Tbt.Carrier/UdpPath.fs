/// UDP carrier paths (UDP carrier, phase 1). One datagram per frame: a session
/// frame never exceeds 1518 bytes (max frame S+71 <= 1415, bootstrap 1087), so a
/// frame always fits one IPv4/IPv6 datagram without IP fragmentation.
///
/// This file holds only the per-path transport. The server keeps one wildcard
/// socket shared by every path (UdpDemux, a separate file) and binds a receive
/// sink per peer, so the two files never depend on each other's types.
///
/// Ownership: a path's IPath members are reached only by the session owner
/// thread. The single cross-thread edge is `EnqueueRx`, which the reactor thread
/// calls to hand a received datagram to the session thread; it is a bounded SPSC
/// hand-off (ConcurrentQueue plus an atomic count, the RxChannel pattern).
namespace Tbt.Carrier

open System
open System.Buffers
open System.Collections.Concurrent
open System.Net
open System.Net.Sockets
open System.Threading
open Tbt.Contracts

/// Outcome of one datagram send. A datagram is all-or-nothing, so unlike IoResult
/// there is no partial progress to report.
type UdpSendOutcome =
    | UdpSent
    | UdpWouldBlock
    | UdpFailed

/// State shared by both path kinds: a bounded receive queue, one transmit frame,
/// the session frame length, and liveness. Send and close are injected, so the
/// client (own connected socket) and the server (shared demux socket) differ only
/// in those two actions.
[<Sealed>]
type internal UdpPathCore(send: byte[] -> int -> UdpSendOutcome, closeCore: unit -> unit) =
    // A lost datagram costs one repair; the queue bounds memory instead of blocking.
    static let maxQueued = 64
    let rxQueue = ConcurrentQueue<byte[]>()
    let mutable rxCount = 0
    let mutable owner = Unchecked.defaultof<IPathOwner>
    let mutable attached = false
    let mutable alive = true
    let mutable txPending = false
    let mutable frameLength = Layout.BootFrameLength
    // Max frame is S+71 <= 1415; the bootstrap frame is 1087. 1518 covers both.
    let txBuffer = Array.zeroCreate<byte> 1518

    member val PathId = 0us with get, set

    member _.Alive = alive
    member _.TxIdle = not txPending
    member _.FrameLength
        with get () = frameLength
        and set v = frameLength <- v

    /// Hand one received datagram (an exact-length array) to the session. Called by
    /// the reactor thread. Past the cap the newest datagram is dropped: UDP loss is
    /// honest, and blocking the reactor would stall every path on this socket.
    member _.EnqueueRx(data: byte[]) =
        let n = Interlocked.Increment(&rxCount)
        if n > maxQueued then Interlocked.Decrement(&rxCount) |> ignore
        elif alive then rxQueue.Enqueue data
        else Interlocked.Decrement(&rxCount) |> ignore

    /// Deliver queued frames to the owner. Session thread only.
    member this.Drain() =
        if attached && alive then
            let mutable d = Unchecked.defaultof<byte[]>
            while alive && rxQueue.TryDequeue(&d) do
                Interlocked.Decrement(&rxCount) |> ignore
                owner.OnFrame(this.PathId, Span<byte>(d)) |> ignore

    member this.Attach(o: IPathOwner) =
        owner <- o
        attached <- true
        this.Drain()

    member _.CanBeginFrame = alive && not txPending

    member _.TryBeginFrame(frame: byref<Span<byte>>) =
        if alive && not txPending then
            frame <- Span<byte>(txBuffer, 0, frameLength)
            true
        else false

    /// Mark the frame committed and try to send it. A WouldBlock leaves the frame
    /// pending (TxIdle stays false) and the next Receive re-flushes it.
    member _.Commit() =
        if alive then
            txPending <- true
            match send txBuffer frameLength with
            | UdpSent -> txPending <- false
            | UdpWouldBlock -> ()
            | UdpFailed ->
                alive <- false
                closeCore ()

    /// Retry a frame left pending by a full send buffer.
    member _.Flush() =
        if alive && txPending then
            match send txBuffer frameLength with
            | UdpSent -> txPending <- false
            | UdpWouldBlock -> ()
            | UdpFailed ->
                alive <- false
                closeCore ()

    member _.Close() =
        if alive then
            alive <- false
            closeCore ()

/// Client-side path: one connected UDP socket is the path identity (a stable
/// source port). A connected socket surfaces ICMP "port unreachable" as a send or
/// receive error; that means the peer path is gone, so the path closes and
/// PathPool rejoins the id.
[<Sealed>]
type UdpClientPath(socket: Socket) =
    let core =
        UdpPathCore(
            (fun buf len ->
                try
                    let mutable err = SocketError.Success
                    let n = socket.Send(ReadOnlySpan<byte>(buf, 0, len), SocketFlags.None, &err)
                    if err = SocketError.WouldBlock then UdpWouldBlock
                    elif err <> SocketError.Success || n <> len then UdpFailed
                    else UdpSent
                with _ -> UdpFailed),
            (fun () -> try socket.Close() with _ -> ())
        )

    member _.Socket = socket
    member val Incarnation = 0u with get, set

    interface IPath with
        member _.PathId with get () = core.PathId and set v = core.PathId <- v
        member _.FrameLength with get () = core.FrameLength and set v = core.FrameLength <- v
        member _.Alive = core.Alive
        member _.Backlog with set _ = ()
        member _.Attach(o) = core.Attach o
        member _.UnsentBytes = 0
        member _.CanBeginFrame = core.CanBeginFrame
        member _.TryBeginFrame(frame) = core.TryBeginFrame(&frame)
        member _.CommitFrame() = core.Commit()
        /// Datagrams go out on `Commit` itself, so a deferred commit is the same work.
        member _.CommitFrameDeferred() = core.Commit()
        member _.FlushTxWake() = ()
        member _.Close() = core.Close()

        member _.Watch(poller: Poller, sending: bool) =
            if core.Alive then
                poller.WatchRead socket
                if sending || not core.TxIdle then poller.WatchWrite socket

        member _.Receive(poller: Poller) =
            if core.Alive then
                core.Flush()
                if core.Alive && poller.IsReadable socket then
                    // Inline drain: a Span<byte> cannot be a first-class function
                    // argument, so the read loop lives here, not behind a delegate.
                    let buf = ArrayPool<byte>.Shared.Rent 2048
                    try
                        let mutable go = true
                        while go && core.Alive do
                            let mutable err = SocketError.Success
                            let n = socket.Receive(Span<byte>(buf, 0, buf.Length), SocketFlags.None, &err)
                            if err = SocketError.WouldBlock then go <- false
                            elif err <> SocketError.Success then
                                go <- false
                                core.Close()
                            elif n > 0 then
                                core.EnqueueRx(ReadOnlySpan<byte>(buf, 0, n).ToArray())
                    finally
                        ArrayPool<byte>.Shared.Return buf
                core.Drain()

/// Server-side path: every path shares the demux's one wildcard socket, so a send
/// goes through the `sendTo` delegate and Close only drops the routing entry; the
/// shared socket outlives every path. The demux names the peer endpoint as its
/// routing key and calls `EnqueueRx`; Watch is a no-op (the demux owns the socket)
/// and Receive only flushes a pending frame and drains queued datagrams.
[<Sealed>]
type UdpServerPath
    ( sendTo: IPEndPoint -> ReadOnlyMemory<byte> -> UdpSendOutcome,
      removePath: IPEndPoint -> unit,
      remote: IPEndPoint ) =
    let core =
        UdpPathCore(
            (fun buf len -> sendTo remote (ReadOnlyMemory<byte>(buf, 0, len))),
            (fun () -> removePath remote)
        )

    member _.Remote = remote
    member val Incarnation = 0u with get, set

    /// Hand a datagram read by the demux to this path's session thread.
    member _.EnqueueRx(data: byte[]) = core.EnqueueRx data

    interface IPath with
        member _.PathId with get () = core.PathId and set v = core.PathId <- v
        member _.FrameLength with get () = core.FrameLength and set v = core.FrameLength <- v
        member _.Alive = core.Alive
        member _.Backlog with set _ = ()
        member _.Attach(o) = core.Attach o
        member _.UnsentBytes = 0
        member _.CanBeginFrame = core.CanBeginFrame
        member _.TryBeginFrame(frame) = core.TryBeginFrame(&frame)
        member _.CommitFrame() = core.Commit()
        /// Datagrams go out on `Commit` itself, so a deferred commit is the same work.
        member _.CommitFrameDeferred() = core.Commit()
        member _.FlushTxWake() = ()
        member _.Close() = core.Close()

        member _.Watch(_poller: Poller, _sending: bool) = ()
        member _.Receive(_poller: Poller) =
            core.Flush()
            core.Drain()
