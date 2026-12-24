/// One TCP path: the HTTP head, the bootstrap frame, then whole data frames (spec 6.1).
namespace Tbt.Carrier

open System
open System.Buffers
open System.Net.Sockets
open Tbt.Contracts
open Tbt.Session

/// Result of a non-blocking read or write.
type IoResult =
    | Progress = 0
    | WouldBlock = 1
    | Closed = 2

[<Sealed>]
type PathLink(socket: Socket, probe: INotSentProbe) =
    static let bufferLength = 65536
    let mutable rx: byte[] | null = ArrayPool<byte>.Shared.Rent bufferLength
    let mutable rxStart = 0
    let mutable rxEnd = 0
    let mutable tx: byte[] | null = ArrayPool<byte>.Shared.Rent 4096
    let mutable txStart = 0
    let mutable txEnd = 0
    let mutable headDone = false
    // HTTP video-stream wrapper (HttpVideo). Off unless the client enables it or
    // the server sees a video request head.
    let mutable video = false
    let mutable allowVideoDetect = true
    let mutable headQueued = false
    let mutable wrapperIn: HttpVideo.Decoder | null = null
    let mutable wrapperOut: HttpVideo.Encoder | null = null
    let mutable dec: byte[] | null = null
    let mutable decStart = 0
    let mutable decEnd = 0
    let mutable wrapperFailed = false
    let mutable owner = Unchecked.defaultof<IPathOwner>
    let mutable alive = true
    let mutable detached = false
    let mutable health = PathHealth.unknown
    let mutable healthSampled = false
    let mutable previousSegsOut = -1L
    let mutable previousRetrans = -1L
    let mutable previousBytesAcked = -1L

    let returnBuffers (returnRx: bool) =
        if returnRx then
            match rx with
            | null -> ()
            | b ->
                rx <- null
                ArrayPool<byte>.Shared.Return b
            match dec with
            | null -> ()
            | b ->
                dec <- null
                ArrayPool<byte>.Shared.Return b
        match tx with
        | null -> ()
        | b ->
            tx <- null
            ArrayPool<byte>.Shared.Return b

    member _.Socket = socket
    member private _.EnableVideoCore() =
        video <- true
        wrapperIn <- HttpVideo.Decoder()
        wrapperOut <- HttpVideo.Encoder()
        dec <- ArrayPool<byte>.Shared.Rent bufferLength
        match tx with
        | null -> ()
        | b ->
            if b.Length < 65536 then
                ArrayPool<byte>.Shared.Return b
                tx <- ArrayPool<byte>.Shared.Rent 65536
    /// Client side: send and expect the HTTP video-stream wrapper on this path.
    member this.EnableVideo() =
        if not headQueued && not video then this.EnableVideoCore()
    /// Server side: accept the video wrapper when a client asks for it (default true).
    member _.AllowVideoDetect
        with get () = allowVideoDetect
        and set v = allowVideoDetect <- v
    member _.VideoEnabled = video
    member _.WrapperFailed = wrapperFailed

    /// Decode pending wrapper bytes into the decoded buffer.
    member private _.DrainWrapper() =
        match rx, dec, wrapperIn with
        | null, _, _ | _, null, _ | _, _, null -> ()
        | rxBuf, decBuf, decoder ->
            let mutable go = headDone && not wrapperFailed
            while go && rxEnd > rxStart do
                if decStart > 0 && (decStart = decEnd || decStart > bufferLength / 2) then
                    Buffer.BlockCopy(decBuf, decStart, decBuf, 0, decEnd - decStart)
                    decEnd <- decEnd - decStart
                    decStart <- 0
                if bufferLength - decEnd <= HttpVideo.MaxPacketPayload then go <- false
                else
                    let struct (used, produced) =
                        decoder.Decode(ReadOnlySpan(rxBuf, rxStart, rxEnd - rxStart), decBuf, decEnd, bufferLength)
                    rxStart <- rxStart + used
                    decEnd <- decEnd + produced
                    if decoder.Failed then
                        wrapperFailed <- true
                        go <- false
                    elif used = 0 then go <- false

    member private _.EnsureTx(n: int) =
        match tx with
        | null -> ()
        | b ->
            if b.Length < n then
                let bigger = ArrayPool<byte>.Shared.Rent (max n (2 * b.Length))
                // Keep the bytes that are queued but not yet sent.
                let pending = txEnd - txStart
                if pending > 0 then Buffer.BlockCopy(b, txStart, bigger, 0, pending)
                txStart <- 0
                txEnd <- max 0 pending
                ArrayPool<byte>.Shared.Return b
                tx <- bigger

    /// Append the wrapped form of inner body bytes to the tx buffer, chunk closed.
    member private this.QueueWrapped(data: ReadOnlySpan<byte>) =
        match tx, wrapperOut with
        | null, _ | _, null -> invalidOp "path link closed"
        | _, encoder ->
            if txStart = txEnd then
                txStart <- 0
                txEnd <- 0
            this.EnsureTx(txEnd + HttpVideo.encodedBound data.Length)
            match tx with
            | null -> invalidOp "path link closed"
            | txBuf2 ->
                let n = encoder.Encode(data, txBuf2, txEnd, true)
                txEnd <- txEnd + n
                txEnd <- txEnd + encoder.Finish(txBuf2, txEnd)
    member val PathId = 0us with get, set
    member val Incarnation = 0u with get, set
    /// Whole frame length once the session is known; the bootstrap frame before that.
    member val FrameLength = Layout.BootFrameLength with get, set
    member this.Buffered = if video then (this.DrainWrapper(); decEnd - decStart) else rxEnd - rxStart
    member _.TxIdle = txStart = txEnd
    member this.HasBufferedFrame =
        if video then
            this.DrainWrapper()
            alive && decEnd - decStart >= this.FrameLength
        else alive && (rxEnd - rxStart) >= this.FrameLength
    /// Bytes actually handed to the kernel on this path (partial Send counts).
    member val BytesWritten = 0L with get, set
    /// Peer cumulative ACK of this socket's payload (tcpi_bytes_acked), or -1.
    member _.BytesAcked = SocketTuning.tryBytesAcked socket
    /// Local TCP sender state. This read is for diagnostics only.
    member _.TcpInfo = KernelTcpInfo.tryRead socket
    /// Last cached health snapshot. Never calls into the kernel.
    member _.Health = health
    /// Refresh the cached TCP health snapshot at most once per `minIntervalNs`.
    member _.RefreshHealth(nowNs: int64, minIntervalNs: int64) =
        if alive && not detached && (not healthSampled || nowNs - health.SampledNs >= minIntervalNs) then
            match KernelTcpInfo.tryRead socket with
            | ValueSome info ->
                let rate =
                    if previousSegsOut >= 0L && info.SegsOut > previousSegsOut then
                        let sent = float (info.SegsOut - previousSegsOut)
                        let retransmitted = float (max 0L (info.TotalRetrans - previousRetrans))
                        min 1.0 (max 0.0 (retransmitted / sent))
                    else 0.0
                // RateValid: distinguish fresh rate evidence from the kernel's
                // held DeliveryRate copied into a stale sample. The first sample
                // counts as valid so cold-start paths can measure; after that,
                // BytesAcked must have advanced and the interval must not be
                // application-limited. Kernels without BytesAcked (-1) fall back
                // to requiring non-app-limited and a positive rate.
                let ackedAdvanced = previousBytesAcked >= 0L && info.BytesAcked > previousBytesAcked
                let firstSample = previousBytesAcked < 0L
                let notAppLimited = info.AppLimited = 0L
                let rateValid =
                    if info.BytesAcked < 0L then notAppLimited && info.DeliveryRate > 0L
                    else (ackedAdvanced || firstSample) && notAppLimited
                previousSegsOut <- info.SegsOut
                previousRetrans <- info.TotalRetrans
                previousBytesAcked <- info.BytesAcked
                health <- PathHealth.ofInfo nowNs info rate rateValid
                healthSampled <- true
            | ValueNone -> ()

    /// Read what the kernel holds into the buffer.
    member this.Receive() =
        match rx with
        | null -> IoResult.Closed
        | rxBuf ->
            if rxStart > 0 && (rxStart = rxEnd || rxStart > bufferLength / 2) then
                Buffer.BlockCopy(rxBuf, rxStart, rxBuf, 0, rxEnd - rxStart)
                rxEnd <- rxEnd - rxStart
                rxStart <- 0
            if rxEnd = bufferLength then IoResult.Progress
            else
                let mutable err = SocketError.Success
                let n = socket.Receive(Span(rxBuf, rxEnd, bufferLength - rxEnd), SocketFlags.None, &err)
                if err = SocketError.WouldBlock then IoResult.WouldBlock
                elif err <> SocketError.Success || n = 0 then IoResult.Closed
                else
                    rxEnd <- rxEnd + n
                    if video then
                        this.DrainWrapper()
                        if wrapperFailed then IoResult.Closed else IoResult.Progress
                    else IoResult.Progress

    /// Skip the HTTP head. False while it is incomplete; Closed when it is too long.
    member this.TryTakeHead(failed: byref<bool>) =
        if headDone then true
        else
            match rx with
            | null ->
                failed <- true
                false
            | rxBuf ->
                let data = ReadOnlySpan(rxBuf, rxStart, rxEnd - rxStart)
                let at = data.IndexOf(ReadOnlySpan "\r\n\r\n"B)
                if at >= 0 && at + 4 <= Handshake.MaxHeadLength then
                    // Server side: a video request head selects the wrapper for both directions.
                    if not video && allowVideoDetect && HttpVideo.isVideoRequest data then this.EnableVideoCore()
                    rxStart <- rxStart + at + 4
                    headDone <- true
                    true
                else
                    failed <- at >= 0 || data.Length >= Handshake.MaxHeadLength
                    false

    /// The next whole frame in the buffer, valid until the next Receive.
    member this.TryTakeFrame(frame: byref<Span<byte>>) =
        let n = this.FrameLength
        if video then
            this.DrainWrapper()
            match dec with
            | null -> false
            | decBuf ->
                if decEnd - decStart < n then false
                else
                    frame <- Span(decBuf, decStart, n)
                    decStart <- decStart + n
                    true
        else
            match rx with
            | null -> false
            | rxBuf ->
                if rxEnd - rxStart < n then false
                else
                    frame <- Span(rxBuf, rxStart, n)
                    rxStart <- rxStart + n
                    true

    /// Queue bytes to send; the caller checks TxIdle first for data frames.
    /// Queue bytes to send; the caller checks TxIdle first for data frames.
    /// The first call carries the HTTP head and is sent as is.
    member this.Queue(data: ReadOnlySpan<byte>) =
        if not headQueued then
            headQueued <- true
            this.QueueRaw data
        elif video then this.QueueWrapped data
        else this.QueueRaw data

    member private _.QueueRaw(data: ReadOnlySpan<byte>) =
        match tx with
        | null -> invalidOp "path link closed"
        | txBuf ->
            if txStart = txEnd then
                txStart <- 0
                txEnd <- 0
            if data.Length > txBuf.Length - txEnd then invalidOp "path tx buffer full"
            data.CopyTo(Span(txBuf, txEnd, data.Length))
            txEnd <- txEnd + data.Length

    /// Hand queued bytes to the kernel.
    member this.Send() =
        if txStart = txEnd then IoResult.Progress
        else
            match tx with
            | null -> IoResult.Closed
            | txBuf ->
                let mutable err = SocketError.Success
                let n = socket.Send(ReadOnlySpan(txBuf, txStart, txEnd - txStart), SocketFlags.None, &err)
                if err = SocketError.WouldBlock then IoResult.WouldBlock
                elif err <> SocketError.Success then IoResult.Closed
                else
                    txStart <- txStart + n
                    this.BytesWritten <- this.BytesWritten + int64 n
                    IoResult.Progress

    /// Hand queued bytes to the kernel asynchronously (used by parallel bootstrap/JOIN).
    member this.SendAsync(ct: Threading.CancellationToken) : Threading.Tasks.ValueTask<IoResult> =
        if txStart = txEnd then Threading.Tasks.ValueTask<IoResult>(IoResult.Progress)
        else
            match tx with
            | null -> Threading.Tasks.ValueTask<IoResult>(IoResult.Closed)
            | txBuf ->
                let t =
                    task {
                        let mutable res = IoResult.Progress
                        while txStart < txEnd && res = IoResult.Progress do
                            try
                                let! n = socket.SendAsync(ReadOnlyMemory<byte>(txBuf, txStart, txEnd - txStart), SocketFlags.None, ct).AsTask()
                                if n <= 0 then res <- IoResult.Closed
                                else
                                    txStart <- txStart + n
                                    this.BytesWritten <- this.BytesWritten + int64 n
                            with
                            | :? OperationCanceledException -> res <- IoResult.Closed
                            | :? SocketException -> res <- IoResult.Closed
                            | :? ObjectDisposedException -> res <- IoResult.Closed
                        return res
                    }
                Threading.Tasks.ValueTask<IoResult>(t)

    /// Read bytes into rx buffer asynchronously (used by parallel bootstrap/JOIN;
    /// preserves any trailing data frames arriving back-to-back with the reply head).
    member this.ReceiveAsync(ct: Threading.CancellationToken) : Threading.Tasks.ValueTask<IoResult> =
        match rx with
        | null -> Threading.Tasks.ValueTask<IoResult>(IoResult.Closed)
        | rxBuf ->
            if rxStart > 0 && (rxStart = rxEnd || rxStart > bufferLength / 2) then
                Buffer.BlockCopy(rxBuf, rxStart, rxBuf, 0, rxEnd - rxStart)
                rxEnd <- rxEnd - rxStart
                rxStart <- 0
            if rxEnd = bufferLength then Threading.Tasks.ValueTask<IoResult>(IoResult.Progress)
            else
                let t =
                    task {
                        try
                            let! n = socket.ReceiveAsync(Memory<byte>(rxBuf, rxEnd, bufferLength - rxEnd), SocketFlags.None, ct).AsTask()
                            if n <= 0 then return IoResult.Closed
                            else
                                rxEnd <- rxEnd + n
                                if video then
                                    this.DrainWrapper()
                                    return (if wrapperFailed then IoResult.Closed else IoResult.Progress)
                                else return IoResult.Progress
                        with
                        | :? OperationCanceledException -> return IoResult.Closed
                        | :? SocketException -> return IoResult.Closed
                        | :? ObjectDisposedException -> return IoResult.Closed
                    }
                Threading.Tasks.ValueTask<IoResult>(t)

    member _.Close() =
        alive <- false
        if not detached then SocketTuning.closeGraceful socket
        returnBuffers (not detached)

    /// Half-open probe. The peer sent FIN and the kernel has no bytes left:
    /// `SelectRead` is true while `Available` is 0. A path with buffered bytes
    /// is not condemned, and a healthy idle path reports `SelectRead` false.
    /// Closing here lets `prune` drop the slot and `PathPool` rejoin that id.
    member this.CheckAlive() =
        if alive then
            try
                if socket.Poll(0, SelectMode.SelectRead) && socket.Available = 0 then
                    this.Close()
                    false
                else true
            with _ ->
                this.Close()
                false
        else false

    /// Hand the socket and the bytes already read to an async IO thread. The
    /// link must not be used afterwards; the receiver owns the socket and rx buffer.
    /// Wrapper paths hand over the undecoded wire bytes (rx buffer, rxStart..rxEnd)
    /// and the already decoded inner bytes (dec buffer, decStart..decEnd) separately,
    /// without copying, plus both codec states and the wrapper failure state.
    member this.Detach() =
        if detached then invalidOp "path already detached"
        match rx with
        | null -> invalidOp "path already closed"
        | rxBuf ->
            // Decode first: a failure here is reported through wrapperFailed.
            if video then this.DrainWrapper()
            detached <- true
            alive <- false
            headDone <- true
            rx <- null
            let pendingTx = tx
            tx <- null
            let mutable decOut: byte[] | null = null
            let mutable dsOut = 0
            let mutable deOut = 0
            if video then
                decOut <- dec
                dec <- null
                dsOut <- decStart
                deOut <- decEnd
            let wrapFailedOut = wrapperFailed
            if txStart = txEnd then
                match pendingTx with
                | null -> ()
                | b -> ArrayPool<byte>.Shared.Return b
                struct (socket, rxBuf, rxStart, rxEnd, probe, null, 0, 0, video, wrapperIn, wrapperOut, decOut, dsOut, deOut, wrapFailedOut)
            else
                struct (socket, rxBuf, rxStart, rxEnd, probe, pendingTx, txStart, txEnd, video, wrapperIn, wrapperOut, decOut, dsOut, deOut, wrapFailedOut)

    /// Drain up to `budget` frames (decrementing `budget`); returns true when more
    /// buffered frames remain or the socket hit the budget while readable.
    member this.ReceiveBudgeted(poller: Poller, budget: byref<int>) =
        if alive && this.Send() = IoResult.Closed then this.Close()
        if not alive then false
        else
            let mutable f = Span<byte>.Empty
            while budget > 0 && alive && this.TryTakeFrame(&f) do
                owner.OnFrame(this.PathId, f) |> ignore
                budget <- budget - 1
            let mutable closed = false
            if budget > 0 && alive && poller.IsReadable socket then
                if TraceGate.On then Trace.record Trace.Readable (uint64 socket.Available) this.PathId 0
                let r = this.Receive()
                while budget > 0 && alive && this.TryTakeFrame(&f) do
                    owner.OnFrame(this.PathId, f) |> ignore
                    budget <- budget - 1
                // Buffered means a whole frame is ready: in video mode that is the decoded buffer.
                if r = IoResult.Closed && not this.HasBufferedFrame then closed <- true
            if closed then
                this.Close()
                false
            else
                alive && (this.HasBufferedFrame || (budget = 0 && poller.IsReadable socket))

    interface IPath with
        member this.PathId with get () = this.PathId and set v = this.PathId <- v
        member this.FrameLength with get () = this.FrameLength and set v = this.FrameLength <- v
        member _.Alive = alive
        member _.Backlog with set _ = ()
        member this.Attach(o) =
            owner <- o
            let mutable f = Span<byte>.Empty
            while this.TryTakeFrame(&f) do owner.OnFrame(this.PathId, f) |> ignore

        member this.Watch(poller, sending) =
            poller.WatchRead socket
            if not this.TxIdle || sending then poller.WatchWrite socket

        member this.Receive(poller) =
            if alive && this.Send() = IoResult.Closed then this.Close()
            if alive && poller.IsReadable socket then
                if TraceGate.On then Trace.record Trace.Readable (uint64 socket.Available) this.PathId 0
                let r = this.Receive()
                let mutable f = Span<byte>.Empty
                while this.TryTakeFrame(&f) do owner.OnFrame(this.PathId, f) |> ignore
                if r = IoResult.Closed then this.Close()

        member _.UnsentBytes = probe.NotSent socket
        /// Write gating (spec 3.14), judged without side effects: one frame in flight at most.
        /// Shares `WriteGate.canBegin` with `TryBeginFrame`; the kernel queue ceiling belongs
        /// to the carrier's single check through `UnsentBytes` (contract: Path.fs).
        member this.CanBeginFrame =
            match tx with
            | null -> false
            | txBuf -> WriteGate.canBegin alive this.FrameLength txBuf.Length this.TxIdle
        /// Write gating (spec 3.14): the same `WriteGate.canBegin` predicate as `CanBeginFrame`,
        /// then take the frame area. The carrier applies its per-path byte gate beforehand.
        member this.TryBeginFrame(frame) =
            match tx with
            | null -> false
            | txBuf ->
                if WriteGate.canBegin alive this.FrameLength txBuf.Length this.TxIdle then
                    txStart <- 0
                    txEnd <- 0
                    frame <- Span(txBuf, 0, this.FrameLength)
                    true
                else false

        member this.CommitFrame() =
            if video then
                match tx, wrapperOut with
                | null, _ | _, null -> ()
                | txBuf, encoder ->
                    let frame = ArrayPool<byte>.Shared.Rent this.FrameLength
                    try
                        Buffer.BlockCopy(txBuf, 0, frame, 0, this.FrameLength)
                        txStart <- 0
                        txEnd <- 0
                        // Shaping can expand one frame well past the current tx buffer.
                        this.EnsureTx(HttpVideo.encodedBound this.FrameLength)
                        match tx with
                        | null -> ()
                        | dst ->
                            let n = encoder.Encode(ReadOnlySpan(frame, 0, this.FrameLength), dst, 0, true)
                            txEnd <- n + encoder.Finish(dst, n)
                    finally
                        ArrayPool<byte>.Shared.Return frame
            else txEnd <- this.FrameLength
            if this.Send() = IoResult.Closed then this.Close()

        /// Synchronous path: the commit is the send, so a deferred commit is the same work.
        /// Dispatched through the interface so it cannot resolve back to itself.
        member this.CommitFrameDeferred() = (this :> IPath).CommitFrame()

        /// Nothing is deferred on a synchronous path.
        member _.FlushTxWake() = ()

        member this.Close() = this.Close()

    interface IPathHealth with
        member _.Health = health
        member this.RefreshHealth(nowNs, minIntervalNs) = this.RefreshHealth(nowNs, minIntervalNs)
