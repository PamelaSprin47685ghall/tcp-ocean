/// The local end of the flows of one session: a kernel TCP socket per flow slot.
/// The client gets its sockets from a listener; the server connects to its target.
namespace Tbt.Carrier

open System
open System.Buffers
open System.Collections.Generic
open System.Net
open System.Net.Sockets
open Tbt.Contracts
open Tbt.Session

/// Byte positions for one fixed-capacity delivery stage.
module internal StageRing =
    let contiguous capacity head length = min length (capacity - head)
    let advance capacity head count = (head + count) % capacity
    let append (buffer: byte[]) capacity head length (data: ReadOnlySpan<byte>) =
        let tail = advance capacity head length
        let first = min data.Length (capacity - tail)
        data.Slice(0, first).CopyTo(Span<byte>(buffer, tail, first))
        if first < data.Length then
            data.Slice(first).CopyTo(Span<byte>(buffer, 0, data.Length - first))

[<Sealed>]
type FlowBridge(target: EndPoint voption) =
    static let slotCount = 256
    let locals: (Socket | null)[] = Array.zeroCreate slotCount
    let connecting: bool[] = Array.zeroCreate slotCount
    let wantWrite: bool[] = Array.zeroCreate slotCount
    /// A local failure seen inside a flow callback; handled outside it.
    let failed: bool[] = Array.zeroCreate slotCount
    let mutable session: Session = Unchecked.defaultof<_>
    let mutable active = 0
    // Ready sets (spec 16.3.3 RS-1…3): the carrier visits only these slots, never all 256.
    /// Slots with a local socket.
    let opened = ReadySet()
    /// Slots that wait for writability (connect or a short write).
    let writers = ReadySet()
    /// Slots that take reads now: connected, still sending, flow credit left. A slot that
    /// runs out of credit leaves and comes back on the Credit event (RS-2).
    let armed = ReadySet()
    // Slots that actually failed bulk admission in the current service round.
    let failures = ReadySet()
    let peekBuf = Array.zeroCreate 1
    // Delivery coalescing. The session hands decoded data to Write one cell
    // (~1.3 KiB) at a time; one send(2) per cell was ~18% of the server session
    // thread on uplink (the single thread that also decrypts and decodes). Small
    // writes are staged per slot and flushed when the stage is half full and at
    // the end of every Service round, so no byte waits longer than one round.
    static let stageCap = 65536
    /// Delivery coalescing buffers, rented from the shared pool only while a slot has bytes
    /// to stage and returned as soon as it drains. They were one 64 KiB array per slot held
    /// for the life of the bridge, 16 MiB of resident memory on a 256-slot server.
    let stage: byte[][] = Array.init slotCount (fun _ -> Array.Empty<byte>())
    let stageLen: int[] = Array.zeroCreate slotCount
    let stageHead: int[] = Array.zeroCreate slotCount
    let finishAfterStage: bool[] = Array.zeroCreate slotCount
    let staged = ReadySet()
    /// Bytes handed to the kernel per slot, for the opt-in `Trace.Sent` record.
    ///
    /// This exists because `Write` above only STAGES: it copies into the 64 KiB buffer and
    /// returns the length, so a flow's bytes can sit here while the local socket refuses them.
    /// Without a separate mark at the real `socket.Send`, "the bridge owns the bytes" and "the
    /// kernel accepted the bytes" would be indistinguishable, and a probe blocked on a slow
    /// local reader would look identical to one blocked on the network. One int64 per slot,
    /// written only when the gate is on; no per-frame allocation and no new lock, because
    /// `flushSlot` runs on the session thread, the ring's single writer.
    let sent: int64[] = Array.zeroCreate slotCount
    let markSent (slot: int) (n: int) =
        if TraceGate.On && n > 0 then
            let total = sent.[slot] + int64 n
            sent.[slot] <- total
            Trace.record Trace.Sent (uint64 total) (uint16 slot) -1
    let releaseStage (slot: int) =
        let buf = stage.[slot]
        if buf.Length > 0 then
            ArrayPool<byte>.Shared.Return buf
            stage.[slot] <- Array.Empty<byte>()
        stageLen.[slot] <- 0
        stageHead.[slot] <- 0
        staged.Remove slot

    /// Append to the bounded stage without moving bytes that await a socket write.
    let appendStage (slot: int) (data: ReadOnlySpan<byte>) =
        if stage.[slot].Length = 0 then stage.[slot] <- ArrayPool<byte>.Shared.Rent stageCap
        StageRing.append stage.[slot] stageCap stageHead.[slot] stageLen.[slot] data
        stageLen.[slot] <- stageLen.[slot] + data.Length
        staged.Add slot
    /// Read-side diagnostics: how many local socket data Receive calls ran, how many bytes
    /// they moved, and how often the local socket returned WouldBlock. Counting only real
    /// Receive calls keeps backpressure skips from masking actual socket read size.
    let mutable readCalls = 0L
    let mutable readBytes = 0L
    let mutable wouldBlock = 0L
    let mutable readCursor = 0

    /// Readability of a slot is a SESSION decision: the peer's credit and the local close state
    /// live there. An unattached bridge therefore has no opinion — `rearm`/`WantsRead` must be
    /// called after `Attach`, exactly as `Server`/`Client` do before any slot can open. Letting
    /// an unattached bridge answer "readable" would arm slots whose credit is unknown, and it
    /// would hide a missing `Attach` from every caller instead of failing loudly at the boundary.
    let wantsRead (slot: int) =
        not (isNull locals.[slot]) && not connecting.[slot]
        && session.FlowSending slot && session.FlowRoom slot > 0
    let rearm (slot: int) = armed.Set(slot, wantsRead slot)
    let rewrite (slot: int) = writers.Set(slot, not (isNull locals.[slot]) && (connecting.[slot] || wantWrite.[slot]))
    let fail (slot: int) =
        failed.[slot] <- true
        failures.Add slot

    /// Finish a non-blocking connect that Open left in progress. True when a send may proceed.
    let finishConnect (slot: int) (socket: Socket) =
        if not connecting.[slot] then true
        else
            try
                let code = socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error) :?> int
                if code = 0 && socket.Poll(0, SelectMode.SelectWrite) then
                    connecting.[slot] <- false
                    true
                elif code = 0 then
                    wantWrite.[slot] <- true
                    writers.Add slot
                    false
                else
                    releaseStage slot
                    fail slot
                    false
            with :? SocketException ->
                releaseStage slot
                fail slot
                false

    /// Send the staged bytes of slot. True when the stage is empty afterwards.
    let flushSlot (slot: int) =
        let len = stageLen.[slot]
        if len = 0 then
            match locals.[slot] with
            | null -> true
            | socket ->
                if connecting.[slot] && not (finishConnect slot socket) then false
                else
                    if finishAfterStage.[slot] then
                        finishAfterStage.[slot] <- false
                        try socket.Shutdown SocketShutdown.Send with :? SocketException -> ()
                    true
        else
            match locals.[slot] with
            | null ->
                releaseStage slot
                true
            | socket ->
                if not (finishConnect slot socket) then false
                else
                let mutable sending = true
                let mutable empty = false
                while sending do
                    let len = stageLen.[slot]
                    let head = stageHead.[slot]
                    let contiguous = StageRing.contiguous stageCap head len
                    let mutable err = SocketError.Success
                    let n = socket.Send(ReadOnlySpan<byte>(stage.[slot], head, contiguous), SocketFlags.None, &err)
                    if err = SocketError.WouldBlock || err = SocketError.NotConnected
                       || err = SocketError.InProgress || err = SocketError.IOPending then
                        wantWrite.[slot] <- true
                        writers.Add slot
                        sending <- false
                    elif err <> SocketError.Success then
                        releaseStage slot
                        fail slot
                        empty <- true
                        sending <- false
                    else
                        markSent slot n
                        let remaining = len - n
                        if remaining = 0 then
                            releaseStage slot
                            if finishAfterStage.[slot] then
                                finishAfterStage.[slot] <- false
                                try socket.Shutdown SocketShutdown.Send with :? SocketException -> ()
                            empty <- true
                            sending <- false
                        else
                            stageHead.[slot] <- StageRing.advance stageCap head n
                            stageLen.[slot] <- remaining
                            if n < contiguous then
                                wantWrite.[slot] <- true
                                writers.Add slot
                                sending <- false
                empty

    /// Slots whose local read hit EOF but whose FIN could not be staged yet, because the
    /// credit or governor window was full. The EOF is consumed once, so without this flag the
    /// FIN is simply lost: the flow never finishes, and it holds its slot and its C0 of the
    /// shared credit pool until the idle reaper collects it. The reset queue already retries
    /// its frames; this is the FIN half of the same rule.
    let closePending = HashSet<int>()
    // Scratch belongs to the session owner and holds at most one entry per flow slot.
    let stagedCloses: int[] = Array.zeroCreate slotCount

    let drop (slot: int) =
        closePending.Remove slot |> ignore
        releaseStage slot
        finishAfterStage.[slot] <- false
        // A slot's kernel-send counter belongs to the socket that carried those bytes. Resetting
        // it here makes `Sent` a per-slot-lifetime total instead of a per-process one, so a new
        // generation reusing the slot starts from zero and its deltas mean what they say. (The
        // record's `aux` is still -1: the bridge does not track generations, so a reader must
        // pair records with the slot's open/close, not assume a generation id.)
        sent.[slot] <- 0L
        // The failure flag and the ready-set entry belong to the socket just closed. Leaving
        // them set made the next Open of this slot inherit a dead generation: Write refused
        // to stage, and Settle reported FailFlow against a connection that had not failed.
        failed.[slot] <- false
        failures.Remove slot
        match locals.[slot] with
        | null -> ()
        | s ->
            s.Dispose()
            locals.[slot] <- null
            active <- active - 1
        connecting.[slot] <- false
        wantWrite.[slot] <- false
        opened.Remove slot
        writers.Remove slot
        armed.Remove slot

    /// True when the write half is already dead: a full close or RST, not a SHUT_WR.
    let writeSideDead (socket: Socket) =
        try
            let code = socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error) :?> int
            if code <> 0 then true
            else socket.Poll(0, SelectMode.SelectError)
        with :? SocketException -> true

    /// Local read hit EOF or a hard error: RST if the socket is fully dead, else FIN on the
    /// close reserve so a full bulk queue cannot hold up the end (spec 6.10b.4).
    let localReadClosed (slot: int) (socket: Socket) =
        if writeSideDead socket then session.FailFlow slot
        else
            let mutable app = Span<byte>.Empty
            if session.TryBeginSourceClose(&app) then session.CommitSource(slot, 0, true)
            else
                // A full window delays the close; it must not drop it. Retried by
                // FlushPendingCloses each service round, and cleared by drop.
                closePending.Add slot |> ignore

    /// Start a non-blocking connect; return its first result.
    ///
    /// TCP_FASTOPEN_CONNECT is not set here. The local peer in tests does
    /// not enable a TFO accept queue. With the option on, Linux answers connect(2) with
    /// EINPROGRESS while Socket.Connected is already true, and the first payload is either
    /// refused (ENOTCONN) or accepted into a SYN the peer never delivers. Carrier sockets
    /// still use TFO, because both ends of that path call fastOpenListen.
    static member private Connect(socket: Socket, ep: EndPoint) =
        try
            socket.Connect ep
            SocketError.Success
        with :? SocketException as e -> e.SocketErrorCode

    member _.Attach(s: Session) = session <- s
    member _.Active = active

    /// Retry the FIN of every slot whose close could not be staged when its EOF was read, so
    /// a full window delays a close instead of losing it.
    member _.FlushPendingCloses() =
        if closePending.Count > 0 then
            let mutable stagedCount = 0
            for slot in closePending do
                let mutable app = Span<byte>.Empty
                if session.TryBeginSourceClose(&app) then
                    session.CommitSource(slot, 0, true)
                    stagedCloses.[stagedCount] <- slot
                    stagedCount <- stagedCount + 1
            for i = 0 to stagedCount - 1 do
                closePending.Remove stagedCloses.[i] |> ignore

    /// Slots waiting for their FIN to be staged. Grows when the local side closes while the
    /// credit window is full; must not grow without bound in a healthy session.
    member _.PendingCloses = closePending.Count
    member _.ReadCalls = readCalls
    member _.ReadBytes = readBytes
    member _.WouldBlock = wouldBlock
    member _.Local(slot: int) = locals.[slot]
    member _.Opened = opened
    member _.Writers = writers
    member _.Armed = armed

    /// Client: a local connection from the listener. False when no slot is free.
    member _.TryAdd(socket: Socket) =
        let mutable slot = -1
        if not (session.TryOpenFlow(&slot)) then false
        else
            SocketTuning.local socket
            socket.Blocking <- false
            locals.[slot] <- socket
            active <- active + 1
            opened.Add slot
            // OPEN rides the interactive lane so bulk traffic cannot hold up new connections
            // or reorder the first data cells ahead of OPEN.
            let mutable app = Span<byte>.Empty
            if session.TryBeginSourceFor(slot, &app) then session.CommitSource(slot, 0, false)
            rearm slot
            true

    /// The local socket of slot takes reads now.
    member _.WantsRead(slot: int) = wantsRead slot

    /// The local socket of slot waits for writability (connect or a short write).
    member _.WantsWrite(slot: int) = not (isNull locals.[slot]) && (connecting.[slot] || wantWrite.[slot])

    /// Move bytes from the local socket of slot into sources (at most 16 sources).
    /// `Quantum` counts Receive SYSCALLS, not bytes: one call moves only the credit granted for
    /// the next source, so a small residual costs a whole call. When several flows are readable
    /// each gets this many calls before the cursor must move; a lone flow keeps the 4096-call budget.
    static member val Quantum = 16
    member _.ReadCursor
        with get () = readCursor and set value = readCursor <- value
    member _.ReadableCount() =
        let mutable n = 0
        let mutable slot = armed.NextUp -1
        while slot >= 0 do
            n <- n + 1
            slot <- armed.NextUp slot
        n
    /// Read into the sources of slot with at most `limit` Receive calls. The budget counts
    /// SYSCALLS, not bytes; see `ReadLimited`.
    member this.Read(slot: int, ?limit: int) =
        this.ReadLimited(slot, defaultArg limit 4096)

    /// Move bytes from the local socket of slot into sources, spending at most `maxCalls`
    /// Receive calls. This is a CALL budget, never a byte budget: one call reads whatever credit
    /// the peer granted for the next source, so a 7-byte residual still costs one syscall.
    member _.ReadLimited(slot: int, maxCalls: int) =
        match locals.[slot] with
        | null -> ()
        | socket ->
            let mutable callsLeft = max 1 maxCalls
            let mutable app = Span<byte>.Empty
            let mutable go = true
            while go && callsLeft > 0 && session.FlowSending slot do
                if session.FlowRoom slot > 0 && session.TryBeginSourceFor(slot, &app) then
                    let mutable err = SocketError.Success
                    let room = session.FlowRoom slot
                    readCalls <- readCalls + 1L
                    let n = socket.Receive((if room < app.Length then app.Slice(0, room) else app), SocketFlags.None, &err)
                    if err = SocketError.WouldBlock then
                        wouldBlock <- wouldBlock + 1L
                        go <- false
                    elif err <> SocketError.Success then
                        session.FailFlow slot
                        go <- false
                    elif n = 0 then
                        // Do not commit FIN into a bulk source behind a full queue.
                        localReadClosed slot socket
                        go <- false
                    else
                        readBytes <- readBytes + int64 n
                        session.CommitSource(slot, n, false)
                        callsLeft <- callsLeft - 1
                else
                    // Stop reading this slot for now. `Watch` asks the sender's live admission
                    // state, so a cross-round "blocked" flag has no consumer.
                    go <- false
                    if session.FlowRoom slot <= 0 then
                        // The peer's limit is the reason the socket is not read. Observe a
                        // close here, or the far end waits on a FIN that cannot be read.
                        let mutable err = SocketError.Success
                        let n = socket.Receive(Span peekBuf, SocketFlags.Peek, &err)
                        if err = SocketError.WouldBlock then ()
                        elif err <> SocketError.Success then session.FailFlow slot
                        elif n = 0 then localReadClosed slot socket
                    // Otherwise only the bulk source ring is momentarily full: it clears in
                    // this same round, so a Peek here would spend a syscall for nothing.
            rearm slot

    /// The local socket of slot is writable: finish a connect, then deliver again.
    member _.OnWritable(slot: int) =
        match locals.[slot] with
        | null -> ()
        | socket ->
            if connecting.[slot] then
                let code = socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error) :?> int
                connecting.[slot] <- false
                if code <> 0 then fail slot
            wantWrite.[slot] <- false
            let empty = flushSlot slot
            if empty && not failed.[slot] then session.PumpFlow slot
            rewrite slot
            rearm slot

    /// Send every staged delivery (end of a Service round).
    member _.Flush() =
        let mutable slot = staged.NextUp -1
        while slot >= 0 do
            let next = staged.NextUp slot
            flushSlot slot |> ignore
            slot <- next

    /// Report failures seen inside callbacks to the session.
    member _.Settle() =
        let mutable slot = failures.NextUp -1
        while slot >= 0 do
            failures.Remove slot
            if failed.[slot] then
                failed.[slot] <- false
                session.FailFlow slot
            slot <- failures.NextUp slot

    /// Close every local socket (the session ended).
    member _.CloseAll() =
        let mutable slot = opened.NextUp -1
        while slot >= 0 do
            drop slot
            slot <- opened.NextUp slot

    interface IFlowPort with
        member _.Open(slot, _) =
            match target with
            | ValueSome ep ->
                drop slot
                let socket = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                SocketTuning.local socket
                socket.Blocking <- false
                locals.[slot] <- socket
                active <- active + 1
                opened.Add slot
                match FlowBridge.Connect(socket, ep) with
                | SocketError.Success -> ()
                | SocketError.WouldBlock
                | SocketError.InProgress -> connecting.[slot] <- true
                | _ -> fail slot
                rewrite slot
                rearm slot
            | ValueNone -> ()

        member _.Write(slot, data) =
            match locals.[slot] with
            | null -> -1
            | _ when failed.[slot] -> -1
            | _ when connecting.[slot] ->
                // The handshake is not finished. Stage anyway: returning 0 here made the
                // session believe the local peer refused the bytes, and the first cell of
                // every flow was lost until some later rewrite that never saw them.
                let len = stageLen.[slot]
                if len + data.Length > stageCap then 0
                else
                    appendStage slot data
                    wantWrite.[slot] <- true
                    writers.Add slot
                    data.Length
            | socket ->
                let len = stageLen.[slot]
                if len + data.Length <= stageCap then
                    // Stage it; flush immediately for sub-symbol interactive/tail chunks or once
                    // half full, keeping bulk full-symbol writes batched to save syscalls.
                    appendStage slot data
                    if data.Length < 1024 || stageLen.[slot] >= stageCap / 2 then
                        flushSlot slot |> ignore
                    data.Length
                elif not (flushSlot slot) then
                    // The socket is full: take what still fits in the stage.
                    let room = stageCap - stageLen.[slot]
                    let take = min room data.Length
                    if take > 0 then
                        appendStage slot (data.Slice(0, take))
                    take
                elif failed.[slot] then -1
                else
                    let mutable err = SocketError.Success
                    let n = socket.Send(data, SocketFlags.None, &err)
                    if err = SocketError.WouldBlock then
                        wantWrite.[slot] <- true
                        writers.Add slot
                        0
                    elif err <> SocketError.Success then -1
                    else
                        // Direct send path (the chunk alone exceeded the stage): also a real
                        // kernel send, so it belongs on the same `Sent` timeline.
                        markSent slot n
                        if n < data.Length then
                            wantWrite.[slot] <- true
                            writers.Add slot
                        n

        member _.Finish(slot) =
            match locals.[slot] with
            | null -> ()
            | socket ->
                // FIN goes after any pending connect and staged bytes.
                if flushSlot slot then
                    try socket.Shutdown SocketShutdown.Send with :? SocketException -> ()
                else
                    finishAfterStage.[slot] <- true
                    wantWrite.[slot] <- true
                    writers.Add slot

        member _.Reset(slot) =
            match locals.[slot] with
            | null -> ()
            | socket ->
                try socket.LingerState <- LingerOption(true, 0) with :? SocketException -> ()
                drop slot

        member _.Close(slot) = drop slot

        member _.Credit(slot) = if not (armed.Contains slot) then rearm slot
