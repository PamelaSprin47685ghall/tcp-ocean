/// Whole-frame channels and the IO threads that fill them.
///
/// Ownership is fixed and small:
///   * one IO thread owns each path's socket, receive buffer and transmit slots;
///   * the session thread owns Session, FlowBridge and TunStack;
///   * an RxChannel is the only object both sides touch, and only through a
///     ConcurrentQueue plus an atomic count.
///
/// The session thread never reads a socket. The IO threads never touch Session.
namespace Tbt.Carrier

open System
open System.Buffers
open System.Collections.Concurrent
open System.Net.Sockets
open System.Threading
open Tbt.Contracts
open Tbt.Session

/// One whole frame copied out of a path's receive buffer. Opened: the IO thread
/// already authenticated and decrypted it in place (Counter is its cell_seq).
// A frame descriptor per 1.3 KiB frame was a sealed heap object; at WAN rates
// that is tens of thousands of short-lived allocations per second. The queue
// stores descriptors by value; buffer ownership and return order are unchanged.
[<Struct; NoEquality; NoComparison>]
type RxFrame(pathId: uint16, data: byte[], length: int, opened: bool, counter: uint64) =
    member _.PathId = pathId
    member _.Data = data
    member _.Length = length
    member _.Opened = opened
    member _.Counter = counter

/// Session entry for a frame an IO thread already opened (see RxPreOpener).
type PreOpenedHandler = delegate of uint16 * Span<byte> * uint64 -> uint64

/// At most one waiter per IO thread. A drain claims each armed notification once.
[<Sealed; AllowNullLiteral>]
type internal RxSpaceNotifiers(owner: obj, callbacks: Action[]) =
    let armed = Array.zeroCreate<int> callbacks.Length

    member _.Owner = owner
    member _.Arm(index: int) =
        Interlocked.Exchange(&armed.[index], 1) |> ignore

    member _.Notify() =
        for i in 0 .. armed.Length - 1 do
            if Volatile.Read(&armed.[i]) <> 0 && Interlocked.Exchange(&armed.[i], 0) <> 0 then
                callbacks.[i].Invoke()

/// Frames read by IO threads for one session, drained by its session thread.
[<Sealed>]
type RxChannel() =
    let queue = ConcurrentQueue<RxFrame>()
    let hiQueue = ConcurrentQueue<RxFrame>()
    // Low bits count both reservations and queued frames; the sign bit seals admission.
    let mutable occupancy = 0
    let wakeToken = [| 1uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
    // One descriptor per session: a shared one loses wakes when two session
    // threads race to consume the same eventfd count.
    let wakeFd = try Native.eventFd () with _ -> -1
    // The session thread is the only caller of ClearWake, so the 8-byte read
    // buffer is reused instead of allocated on every wake. AsyncPollerGroup.Loop
    // keeps the same kind of per-owner buffer for its own eventfd.
    let wakeBuffer = Array.zeroCreate<byte> 8
    let mutable wakeArmed = 0
    let mutable preOpened = 0L
    // The sign bit closes admission to fd operations; low bits are active users.
    // The last active user closes the descriptor after disposal, without a waiting disposer.
    let mutable fdState = 0
    let mutable spaceNotifiers: RxSpaceNotifiers = null

    /// Per-path pre-opener factory and the session entry for opened frames. Both set:
    /// IO threads authenticate and decrypt cells in parallel, so the single session
    /// thread no longer spends ~20% of its time in ChaCha20-Poly1305 on the uplink.
    member val PreOpenerFactory: Func<RxPreOpener> | null = null with get, set
    member val OnPreOpened: PreOpenedHandler | null = null with get, set

    /// Frames the session received already opened (session thread only).
    member _.PreOpenedCount = preOpened
    // Reservations are not yet consumable; only the queue represents ready work.
    member _.HasItems = not hiQueue.IsEmpty || not queue.IsEmpty
    member _.Count = Volatile.Read(&occupancy) &&& Int32.MaxValue
    member _.IsClosed = Volatile.Read(&occupancy) < 0
    member this.HasSpace = not this.IsClosed && this.Count < RxChannel.MaxQueued
    member _.WakeFd = wakeFd

    member private _.AcquireFd() =
        let mutable acquired = false
        let mutable finished = false
        while not finished do
            let current = Volatile.Read(&fdState)
            if current < 0 then finished <- true
            elif Interlocked.CompareExchange(&fdState, current + 1, current) = current then
                acquired <- true
                finished <- true
        acquired

    member private _.ReleaseFd() =
        if Interlocked.Decrement(&fdState) = Int32.MinValue && wakeFd >= 0 then
            Native.sysClose wakeFd |> ignore

    member private _.DropQueued() =
        let mutable frame = Unchecked.defaultof<RxFrame>
        while hiQueue.TryDequeue(&frame) do
            Interlocked.Decrement(&occupancy) |> ignore
            ArrayPool<byte>.Shared.Return frame.Data
        while queue.TryDequeue(&frame) do
            Interlocked.Decrement(&occupancy) |> ignore
            ArrayPool<byte>.Shared.Return frame.Data

    /// Wake the session thread without delivering a frame. A path that drained its
    /// socket buffer makes the write gate admit again, but the kernel reports no
    /// readiness for bytes that merely left the send queue, so the drain itself is
    /// the event. Costs one eventfd write, no allocation.
    ///
    /// Coalesced: while one wake is outstanding (written and not yet consumed by
    /// ClearWake) further wakes skip the syscall. Every frame enqueue and every tx
    /// drain used to write the eventfd, one syscall per 1.3 KiB frame on both IO
    /// and session sides. The session drains the queue and runs Service after
    /// ClearWake, so anything that raced with the clear is still picked up.
    member this.Wake() =
        if wakeFd >= 0 && Interlocked.Exchange(&wakeArmed, 1) = 0 && this.AcquireFd() then
            try Native.write wakeFd (ReadOnlySpan<byte> wakeToken) |> ignore
            finally this.ReleaseFd()

    static member MaxQueued = 4096

    /// The channel belongs to one IO group for its whole lifetime.
    member internal _.SetSpaceNotifiers(notifiers: RxSpaceNotifiers) =
        let existing = Interlocked.CompareExchange(&spaceNotifiers, notifiers, null)
        if not (isNull existing) && not (obj.ReferenceEquals(existing.Owner, notifiers.Owner)) then
            invalidOp "an RX channel cannot use more than one IO group"

    member internal _.SpaceNotifiers = Volatile.Read(&spaceNotifiers)

    member internal _.ArmSpace(index: int) =
        let notifiers = Volatile.Read(&spaceNotifiers)
        if not (isNull notifiers) then notifiers.Arm(index)

    member private _.NotifySpace() =
        let notifiers = Volatile.Read(&spaceNotifiers)
        if not (isNull notifiers) then notifiers.Notify()

    /// Reserve capacity before touching a frame, including its pre-opener state.
    member internal _.TryReserve() =
        let mutable reserved = false
        let mutable done' = false
        while not done' do
            let current = Volatile.Read(&occupancy)
            if current < 0 || current >= RxChannel.MaxQueued then done' <- true
            elif Interlocked.CompareExchange(&occupancy, current + 1, current) = current then
                reserved <- true
                done' <- true
        reserved

    member internal this.CancelReservation() =
        Interlocked.Decrement(&occupancy) |> ignore
        if not this.IsClosed then this.NotifySpace()

    member internal this.PublishReserved(frame: RxFrame) =
        // Dispose and every late producer drain after observing the sealed state.
        // Thus publication on either side of disposal has a cleanup owner.
        let isPriority =
            frame.Opened
            && frame.Length >= Layout.MetaOffset + 2
            && (let t = frame.Data.[Layout.MetaOffset]
                let f = frame.Data.[Layout.MetaOffset + 1]
                t = byte CellType.WinAck
                || t = byte CellType.Ctrl
                || t = byte CellType.FlowState
                || t = byte CellType.Heartbeat
                || (t = byte CellType.Data && (f &&& 1uy) <> 0uy))
        if isPriority then hiQueue.Enqueue frame
        else queue.Enqueue frame
        if this.IsClosed then this.DropQueued()

    member internal this.EnqueueReserved(frame: RxFrame) =
        this.PublishReserved(frame)
        this.Wake()

    /// False when the channel is at `MaxQueued`. The caller keeps the frame.
    member this.TryEnqueue(frame: RxFrame) =
        if not (this.TryReserve()) then false
        else
            this.EnqueueReserved(frame)
            true

    member this.Enqueue(frame: RxFrame) =
        if not (this.TryEnqueue frame) then
            // Legacy callers that cannot retry still must not leak the rented buffer.
            ArrayPool<byte>.Shared.Return frame.Data

    /// Consume the wake token on the session thread.
    member this.ClearWake() =
        if wakeFd >= 0 && this.AcquireFd() then
            try Native.read wakeFd (Span<byte> wakeBuffer) |> ignore
            finally this.ReleaseFd()
            // Re-arm after the read: a wake that lands between the read and this
            // write is skipped, but the caller drains and services right after.
            Volatile.Write(&wakeArmed, 0)

    /// Deliver every queued frame on the calling (session) thread and return the
    /// pooled buffers. `owner` must be the session that owns this channel.
    member this.Drain(owner: IPathOwner) = this.Drain(owner, Int32.MaxValue)

    /// Deliver at most `budget` queued frames and return how many were delivered.
    ///
    /// The budget is what keeps the coordinator alive. The unbounded form is a trap: at
    /// 100 Mbit/s over 32 paths the IO threads keep the queue non-empty, so `TryDequeue`
    /// never fails and the session thread never leaves this loop. It then cannot send a
    /// single WIN_ACK or FLOW_STATE, cannot run a protocol timer, and never logs a stats
    /// line — live forensics measured exactly that as 9.4 s and 12.5 s holes in the client
    /// log, with the peer's credit frozen and its transmit rate down to 0.2 Mbit/s. The
    /// caller re-arms the wake when frames remain, so the next pass resumes immediately.
    member this.Drain(owner: IPathOwner, budget: int) =
        let mutable frame = Unchecked.defaultof<RxFrame>
        let mutable delivered = 0
        let pre = this.OnPreOpened
        // Dequeued frames remain charged until the group is released. This makes the
        // count conservative while avoiding one atomic operation per frame. The sign
        // bit remains intact if disposal seals admission during a callback.
        let mutable pendingRelease = 0
        let mutable removed = false
        try
            while delivered < budget && (hiQueue.TryDequeue(&frame) || queue.TryDequeue(&frame)) do
                removed <- true
                pendingRelease <- pendingRelease + 1
                try
                    match pre with
                    | null -> owner.OnFrame(frame.PathId, Span(frame.Data, 0, frame.Length)) |> ignore
                    | h ->
                        if frame.Opened then
                            preOpened <- preOpened + 1L
                            h.Invoke(frame.PathId, Span(frame.Data, 0, frame.Length), frame.Counter) |> ignore
                        else owner.OnFrame(frame.PathId, Span(frame.Data, 0, frame.Length)) |> ignore
                finally
                    ArrayPool<byte>.Shared.Return frame.Data
                delivered <- delivered + 1
                if pendingRelease = 16 then
                    Interlocked.Add(&occupancy, -pendingRelease) |> ignore
                    pendingRelease <- 0
        finally
            if pendingRelease > 0 then Interlocked.Add(&occupancy, -pendingRelease) |> ignore
            if removed then this.NotifySpace()
        delivered

    interface IDisposable with
        member this.Dispose() =
            let old = Interlocked.Or(&occupancy, Int32.MinValue)
            if old >= 0 then
                this.DropQueued()
                // Existing fd users own the final close; new users cannot enter.
                let previous = Interlocked.Or(&fdState, Int32.MinValue)
                if previous = 0 && wakeFd >= 0 then Native.sysClose wakeFd |> ignore

/// What the IO pool needs from a path. Keeps the pool independent of IPath.
type IPathIo =
    abstract ThreadIndex: int
    abstract WatchForIo: poller: Poller -> unit
    abstract PumpRx: poller: Poller -> unit
    /// Buffered input can advance without a new socket readiness event.
    abstract HasRunnableRx: bool
    /// Send committed slots. Returns true when more unsent slots remain and did not WouldBlock.
    abstract PumpTx: unit -> unit
    abstract HasPendingTx: bool
    /// Pending data that the kernel has not refused. A path that returned WouldBlock stays pending
    /// but is not runnable until its poller reports writable, so the IO loop can block instead of
    /// retrying send on every slot of every path.
    abstract HasRunnableTx: bool
    abstract AcquireIoRef: unit -> unit
    abstract ReleaseIoRef: unit -> unit
    /// Detect a socket the kernel destroyed under us (SOCK_DESTROY, RST after
    /// close). epoll drops such a descriptor silently, so a readable-event
    /// driven PumpRx never runs; this probe runs once per idle timeout.
    abstract CheckAlive: unit -> bool
    abstract Closed: bool

/// Fixed-size IO thread pool shared by every session of one server or client.
/// Each thread runs its own Poller; a path is assigned to one thread for life,
/// so its socket is only ever touched by that thread.
[<Sealed>]
type AsyncPollerGroup(threadCount: int) as this =
    static let wakeToken = [| 1uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
    let width = max 1 threadCount
    let running = ref 1
    let started = ref 0
    let threads = ResizeArray<Thread>(width)
    let polls: Poller[] = Array.init width (fun _ -> new Poller())
    // One queue per IO thread. A shared queue cannot work here: every thread
    // dequeues it, and a path whose ThreadIndex is not the dequeuer's would be
    // dropped instead of handed to its owner.
    let pending: ConcurrentQueue<IPathIo>[] =
        Array.init width (fun _ -> ConcurrentQueue<IPathIo>())
    let locals: ResizeArray<IPathIo>[] = Array.init width (fun _ -> ResizeArray())
    let wakeFd = try Native.eventFd () with _ -> -1
    // One eventfd per IO thread. A new path wakes exactly the thread that owns
    // it, and the thread blocks in epoll instead of timing out every millisecond.
    let threadWakes: int[] =
        Array.init width (fun _ -> try Native.eventFd () with _ -> -1)
    // ClearWake consumes the shared wakeFd from one of several session
    // threads. Give each thread its own 8-byte scratch: the eventfd read
    // allocates on first use only, never on the wake hot path, and no buffer
    // is shared across threads.
    let clearWakeBuffer = new ThreadLocal<byte[]>(fun () -> Array.zeroCreate<byte> 8)
    let threadArmed: int[] = Array.zeroCreate width
    // 1 while the IO thread is inside, or entering, epoll_wait. A producer that
    // publishes a frame after the loop's last HasPendingTx scan but before the
    // wait sees this flag and writes the eventfd, so no wakeup can be lost in
    // that window. A busy thread keeps it at 0 and pays no syscall.
    let threadSleeping: int[] = Array.zeroCreate width
    // A space notification may race Stop. Count actual writes before checking the
    // stop flag, so Stop cannot close and recycle an fd while a write is in flight.
    let mutable spaceStopped = 0
    let mutable spaceWrites = 0
    member internal _.RegisterRxChannel(channel: RxChannel) =
        let existing = channel.SpaceNotifiers
        if isNull existing then
            let callbacks = Array.init width (fun i -> Action(fun () -> this.WakeRxThread i))
            channel.SetSpaceNotifiers(RxSpaceNotifiers(this, callbacks))
        elif not (obj.ReferenceEquals(existing.Owner, this)) then
            invalidOp "an RX channel cannot use more than one IO group"

    member private this.WakeRxThread(index: int) =
        Interlocked.Increment(&spaceWrites) |> ignore
        try
            if Volatile.Read(&spaceStopped) = 0 then this.WakeThread(index)
        finally
            Interlocked.Decrement(&spaceWrites) |> ignore

    member _.ThreadCount = width
    /// Shared eventfd; -1 when the platform has none, in which case session
    /// threads fall back to a 1 ms poll.
    member _.WakeFd = wakeFd
    member _.ThreadFor(pathId: uint16) = int pathId % width

    /// A new path is picked up by its thread on the next round.
    member _.Add(path: IPathIo) =
        path.AcquireIoRef()
        let i = ((path.ThreadIndex % width) + width) % width
        pending.[i].Enqueue path
        if threadWakes.[i] >= 0 then
            Native.write threadWakes.[i] (ReadOnlySpan<byte> wakeToken) |> ignore

    /// Wake every session thread waiting on the shared descriptor.
    member _.Wake() =
        if wakeFd >= 0 then Native.write wakeFd (ReadOnlySpan<byte> wakeToken) |> ignore

    /// Wake one IO thread. Coalesced per thread via a fast Volatile.Read check
    /// followed by a full-fence Interlocked.Exchange. Pairs with the IO loop's
    /// full-fence clear of threadArmed before checking HasPendingTx and sleeping,
    /// forming a race-free Dekker handoff (no lost wakeups).
    member _.WakeThread(index: int) =
        let i = ((index % width) + width) % width
        if threadWakes.[i] >= 0 then
            if Volatile.Read(&threadSleeping.[i]) = 1 then
                // The thread is entering or inside epoll_wait, and it has already
                // consumed every earlier token, so the coalescing flag cannot stand
                // in for this wake: write one unconditionally.
                Interlocked.Exchange(&threadArmed.[i], 1) |> ignore
                Native.write threadWakes.[i] (ReadOnlySpan<byte> wakeToken) |> ignore
            elif Volatile.Read(&threadArmed.[i]) = 0
                 && Interlocked.Exchange(&threadArmed.[i], 1) = 0 then
                Native.write threadWakes.[i] (ReadOnlySpan<byte> wakeToken) |> ignore

    /// Consume the wake token.
    member _.ClearWake() =
        if wakeFd >= 0 then
            Native.read wakeFd (Span<byte> clearWakeBuffer.Value) |> ignore

    member private _.Loop(index: int) =
        let poller = polls.[index]
        let local = locals.[index]
        let mine = pending.[index]
        let wake = threadWakes.[index]
        let wakeBuffer = Array.zeroCreate<byte> 8
        let mutable lastAliveCheck = 0L
        while Volatile.Read(&running.contents) = 1 do
            if wake >= 0 then poller.WatchFd wake
            let mutable path = Unchecked.defaultof<IPathIo>
            while mine.TryDequeue(&path) do
                if path.Closed then path.ReleaseIoRef()
                else local.Add path
            let mutable i = local.Count - 1
            while i >= 0 do
                if local.[i].Closed then
                    let removed = local.[i]
                    local.RemoveAt i
                    removed.ReleaseIoRef()
                i <- i - 1
            // Clear the wake flag with a full fence BEFORE checking pending tx
            // slots so a concurrent CommitFrame cannot slip between the empty
            // check and epoll_wait without seeing threadArmed == 0.
            Interlocked.Exchange(&threadArmed.[index], 0) |> ignore
            let mutable needImmediatePump = false
            for path in local do
                if path.HasPendingTx then needImmediatePump <- true
            if needImmediatePump then
                for path in local do
                    if path.HasRunnableTx then
                        try path.PumpTx() with :? ObjectDisposedException -> ()
            for path in local do
                try path.WatchForIo poller with :? ObjectDisposedException -> ()
            // Publish "about to block", then scan again under a full fence. A producer
            // that commits between this store and the wait sees the flag in WakeThread
            // and writes the eventfd; a producer that committed before it is seen by
            // this second scan. The two fenced store/load pairs (here and in
            // WakeThread) are a Dekker handshake, so a committed frame can never wait
            // for the 1 s timeout: the window left by the first scan is closed.
            Volatile.Write(&threadSleeping.[index], 1)
            Thread.MemoryBarrier()
            // A committed frame makes the second scan immediate, but a frame the kernel already
            // refused does not. Treating every pending path as runnable turned EAGAIN into a 0 ms
            // epoll loop. A producer that commits after this scan sees the sleeping flag and writes
            // the eventfd; a path that becomes writable wakes the same wait.
            let mutable runnable = not mine.IsEmpty
            let mutable blockedPending = false
            if not runnable then
                for path in local do
                    if path.HasRunnableTx || path.HasRunnableRx then runnable <- true
                    elif path.HasPendingTx then blockedPending <- true
            if runnable then Volatile.Write(&threadSleeping.[index], 0)
            // A refused socket waits for EPOLLOUT, but a missed edge or a zero-window update that
            // does not surface must not sit for a full second. 50 ms is a probe, not a spin.
            // Without an eventfd, even an idle wait has to come back for newly committed frames.
            let idleWait =
                if blockedPending then 50_000
                elif wake >= 0 then 1_000_000
                else 5_000
            poller.Wait(if runnable then 0 else idleWait)
            Volatile.Write(&threadSleeping.[index], 0)
            if wake >= 0 && poller.IsFdReadable wake then
                Native.read wake (Span<byte> wakeBuffer) |> ignore
                Interlocked.Exchange(&threadArmed.[index], 0) |> ignore
            // Outgoing work first: at 140 Mbit/s ingress the receive loop below can spend the
            // whole budget in recv(2), and every ACK, WIN_ACK and credit frame for the peer
            // travels through PumpTx. Draining tx before rx keeps the acknowledgement clock
            // running, and the second PumpTx flushes the frames rx just produced.
            for path in local do
                try path.PumpTx() with :? ObjectDisposedException -> ()
            for path in local do
                try path.PumpRx poller with :? ObjectDisposedException -> ()
            for path in local do
                try path.PumpTx() with :? ObjectDisposedException -> ()
            let nowMs = Environment.TickCount64
            if nowMs - lastAliveCheck >= 1000L then
                lastAliveCheck <- nowMs
                for path in local do path.CheckAlive() |> ignore
        // Release pooled buffers of all remaining paths on shutdown.
        let mutable leftover = Unchecked.defaultof<IPathIo>
        while mine.TryDequeue(&leftover) do leftover.ReleaseIoRef()
        for path in local do path.ReleaseIoRef()
        local.Clear()

    member this.Start() =
        if Interlocked.Exchange(&started.contents, 1) = 0 then
            for i in 0 .. width - 1 do
                let t = Thread(fun () -> this.Loop i)
                t.IsBackground <- true
                t.Name <- "tbtun-io-" + string i
                threads.Add t
                t.Start()

    member _.Stop() =
        Interlocked.Exchange(&spaceStopped, 1) |> ignore
        Volatile.Write(&running.contents, 0)
        for fd in threadWakes do
            if fd >= 0 then Native.write fd (ReadOnlySpan<byte> wakeToken) |> ignore
        for t in threads do t.Join 2000 |> ignore
        let mutable spin = SpinWait()
        while Volatile.Read(&spaceWrites) <> 0 do spin.SpinOnce()
        for p in polls do (p :> IDisposable).Dispose()
        for fd in threadWakes do
            if fd >= 0 then Native.sysClose fd |> ignore
        if wakeFd >= 0 then Native.sysClose wakeFd |> ignore

/// Optional fast-path TX bypass for control and interactive frames so they jump ahead of
/// queued bulk frames in user-space without tearing TCP frame boundaries.
type IUrgentPath =
    abstract CanBeginUrgentFrame: bool
    abstract TryBeginUrgentFrame: frame: byref<Span<byte>> -> bool
    abstract CommitUrgentFrame: unit -> unit

/// One TCP path whose socket is driven by an IO thread.
///
/// The session thread calls TryBeginFrame/CommitFrame exactly as it does on
/// PathLink. CommitFrame publishes a transmit slot; the IO thread sends it and
/// advances the tail. Receive frames are copied into pooled buffers and queued.
[<Sealed>]
type AsyncPathLink private (socket: Socket, probe: INotSentProbe, group: AsyncPollerGroup,
                            channel: RxChannel, rx: byte[], rxStart0: int, rxEnd0: int, slots: int,
                            initialTx: byte[] | null, initialStart: int, initialEnd: int, initialFrameLength: int,
                            video: bool, wrapperIn: HttpVideo.Decoder | null, wrapperOut: HttpVideo.Encoder | null,
                            initialWireStart: int, initialWireEnd: int, initialWire: byte[] | null,
                            initialWrapFailed: bool) =
    static let bufferLength = 65536
    let slotCount = if slots < 1 then 16 else slots
    // The session frame is about 1.3 KiB at the default MSS; 2 KiB per slot.
    // The product default is 16 slots (32 KiB per path); --tx-slots widens it.
    static let maxFrame = max 2048 Layout.BootFrameLength
    /// ReceiveInto rounds one wake may run. Bounded so one busy path cannot hold the
    /// IO thread past the moment another path's readiness must be served.
    static let rxRoundsPerWake = 4
    let mutable pathId = 0us
    // The negotiated length is fixed before the path is transferred to its IO owner.
    let frameLength = initialFrameLength
    let stride = if frameLength > 0 && frameLength <= maxFrame then frameLength else maxFrame
    let mutable alive = 1
    let mutable preOpener: RxPreOpener | null = null
    let mutable rxStart = rxStart0
    let mutable rxEnd = rxEnd0
    // HTTP video-stream wrapper. With the wrapper, rxBuf holds decoded inner bytes
    // and wireBuf the raw bytes read from the socket not yet decoded.
    let mutable wireBuf: byte[] | null = initialWire
    let mutable wireStart = initialWireStart
    let mutable wireEnd = initialWireEnd
    // Wire bytes are pending but decoding stopped only because the decoded buffer
    // had no room; set by DrainWrapper, consumed by HasRunnableRx so an incomplete
    // packet waiting for more socket bytes never spins the IO thread.
    let mutable wireWaitsForRoom = false
    let mutable wrapFailed =
        initialWrapFailed
        || (match wrapperIn with
            | null -> false
            | d -> d.Failed)
    // Encoded output waiting for the socket, and how far it was sent.
    let mutable encBuf: byte[] | null = if video then ArrayPool<byte>.Shared.Rent (bufferLength * 4) else null
    let mutable encLen = 0
    let mutable encSent = 0
    // encLen - encSent, written by the IO thread and read by the session thread
    // for backpressure accounting (encoded bytes not yet handed to the kernel).
    let mutable encPending = 0
    // Set by the owner when the channel has no space; cleared only when it resumes.
    let mutable rxPaused = false
    // Only the IO thread advances this offset; the final buffer reference owns cleanup.
    let mutable bootstrapTx: byte[] | null = initialTx
    let mutable bootstrapStart = initialStart
    let mutable bytesWritten = 0L
    // One packed slab, returned after both the session and IO owners release it.
    let mutable rxBuf: byte[] | null = rx
    let mutable txSlab: byte[] | null = ArrayPool<byte>.Shared.Rent(slotCount * stride)
    static let urgentSlotCount = 8
    static let urgentCursorLimit = urgentSlotCount * 2
    let mutable urgentSlab: byte[] | null = ArrayPool<byte>.Shared.Rent(urgentSlotCount * stride)
    let urgentSent: int[] = Array.zeroCreate urgentSlotCount
    let mutable urgentHead = 0
    let mutable urgentTail = 0
    let urgentSlotOf cursor = if cursor >= urgentSlotCount then cursor - urgentSlotCount else cursor
    let urgentAdvance cursor count =
        let next = cursor + count
        if next >= urgentCursorLimit then next - urgentCursorLimit else next
    let urgentPending head tail =
        let distance = head - tail
        if distance < 0 then distance + urgentCursorLimit else distance
    let urgentPendingSnapshot () =
        let tail = Volatile.Read(&urgentTail)
        let head = Volatile.Read(&urgentHead)
        min urgentSlotCount (urgentPending head tail)
    /// Set when a producer found the tx ring full and stopped submitting. The IO thread clears
    /// it and wakes the session channel as soon as the ring drains, so a full ring costs one
    /// eventfd round trip instead of a polling interval (or a busy spin).
    let mutable txFullWait = 0
    /// Set by `CommitFrameDeferred`, consumed by `FlushTxWake`. A batch that commits many frames
    /// pays one eventfd write and one IO-thread scan instead of one of each per frame; at 3 125
    /// frames/s that per-frame wake was the largest single item in the weak server's send cost.
    let mutable wakePending = 0
    let txSent: int[] = Array.zeroCreate slotCount
    let mutable txHead = 0
    let mutable txTail = 0
    // Each cursor makes two laps of the physical ring. A difference in this
    // domain distinguishes full from empty without relying on integer overflow.
    let cursorLimit = slotCount * 2
    let slotOf cursor = if cursor >= slotCount then cursor - slotCount else cursor
    let advance cursor count =
        let next = cursor + count
        if next >= cursorLimit then next - cursorLimit else next
    let pending head tail =
        let distance = head - tail
        if distance < 0 then distance + cursorLimit else distance
    // Third-party snapshots can mix cursor generations. Never report more than
    // the ring capacity even when head and tail were sampled at different times.
    let pendingSnapshot () =
        let tail = Volatile.Read(&txTail)
        let head = Volatile.Read(&txHead)
        min slotCount (pending head tail)
    // Bound each send and stop at the physical end of the packed ring.
    static let gatherFrames = 32
    // Set by this path's IO thread only. A WouldBlock is terminal for the current wakeup: later
    // scans skip the socket until its poller reports writable. The session thread never writes it.
    let mutable txBlocked = 0
    let mutable sendAttempts = 0L
    let mutable wouldBlockCount = 0L
    let mutable bufRefs = 1
    let mutable sessionReleased = 0
    let mutable ioReleased = 0
    // Cached health snapshot. The session thread refreshes it at most once per
    // interval, so path ranking never calls getsockopt on the frame path.
    let mutable health = PathHealth.unknown
    let mutable healthSampled = false
    let mutable previousSegsOut = -1L
    let mutable previousRetrans = -1L
    let mutable previousBytesAcked = -1L

    let releaseRef () =
        if Interlocked.Decrement(&bufRefs) = 0 then
            // Interlocked.Exchange returns the nullable field type; pattern-match the
            // null away instead of asserting the element is non-nullable.
            match Interlocked.Exchange(&bootstrapTx, null) with
            | null -> ()
            | b -> ArrayPool<byte>.Shared.Return b
            match Interlocked.Exchange(&rxBuf, null) with
            | null -> ()
            | r -> ArrayPool<byte>.Shared.Return r
            match Interlocked.Exchange(&txSlab, null) with
            | null -> ()
            | t -> ArrayPool<byte>.Shared.Return t
            match Interlocked.Exchange(&urgentSlab, null) with
            | null -> ()
            | u -> ArrayPool<byte>.Shared.Return u
            match Interlocked.Exchange(&wireBuf, null) with
            | null -> ()
            | w -> ArrayPool<byte>.Shared.Return w
            match Interlocked.Exchange(&encBuf, null) with
            | null -> ()
            | e -> ArrayPool<byte>.Shared.Return e

    member _.Id with get () = pathId and set value = pathId <- value
    member _.Length
        with get () = frameLength
        and set value =
            if value <> frameLength then invalidArg (nameof value) "frame length is fixed after takeover"
    member _.Alive = Volatile.Read(&alive) = 1
    member _.BytesWritten = Volatile.Read(&bytesWritten)
    member _.BytesAcked = SocketTuning.tryBytesAcked socket
    member _.TcpInfo = KernelTcpInfo.tryRead socket
    /// Same snapshot as `TcpInfo`, named for the health sampler.
    member _.TryTcpInfo() = KernelTcpInfo.tryRead socket

    /// Last cached snapshot. Never blocks and never calls into the kernel.
    member _.Health = health

    /// Refresh the cached snapshot when `minIntervalNs` has elapsed since the
    /// previous one. `RetransRate` is measured between two samples, so it is
    /// zero until a second sample exists; a compare-and-rank never sees a
    /// stale rate pretending to be current.
    member _.RefreshHealth(nowNs: int64, minIntervalNs: int64) =
        if not healthSampled || nowNs - health.SampledNs >= minIntervalNs then
            match KernelTcpInfo.tryRead socket with
            | ValueSome info ->
                let rate =
                    if previousSegsOut >= 0L && info.SegsOut > previousSegsOut then
                        let sent = float (info.SegsOut - previousSegsOut)
                        let retransmitted = float (max 0L (info.TotalRetrans - previousRetrans))
                        min 1.0 (max 0.0 (retransmitted / sent))
                    else 0.0
                // Same RateValid contract as PathLink: fresh evidence only when
                // BytesAcked advanced (or first sample) and not app-limited.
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
    member val Incarnation = 0u with get, set

    /// Take the socket and the bytes already read from a synchronous link.
    /// The source link must not be used again.
    static member TakeOver(link: PathLink, group: AsyncPollerGroup, channel: RxChannel, slots: int) =
        group.RegisterRxChannel(channel)
        let struct (socket, rx, rxStart, rxEnd, probe, tx, txStart, txEnd, video, wrapperIn, wrapperOut, dec, decStart, decEnd, wrapFailed) = link.Detach()
        // The session thread never blocks on a socket: the IO thread must get
        // WouldBlock back instead of sleeping inside Send/Receive with the
        // whole path group behind it.
        try socket.Blocking <- false with _ -> ()
        let path =
            if video then
                // Zero-copy handover: rx holds the undecoded wire bytes, dec the decoded inner bytes.
                let wire = rx
                let decoded =
                    match dec with
                    | null -> ArrayPool<byte>.Shared.Rent bufferLength
                    | d -> d
                AsyncPathLink(socket, probe, group, channel, decoded, decStart, decEnd, slots, tx, txStart, txEnd, link.FrameLength,
                              true, wrapperIn, wrapperOut, rxStart, rxEnd, wire, wrapFailed)
            else
                AsyncPathLink(socket, probe, group, channel, rx, rxStart, rxEnd, slots, tx, txStart, txEnd, link.FrameLength,
                              false, wrapperIn, wrapperOut, 0, 0, null, false)
        path.Id <- link.PathId
        path.Incarnation <- link.Incarnation
        path

    member private this.TryTakeFrame(frame: byref<Span<byte>>) =
        let n = frameLength
        match rxBuf with
        | null -> false
        | rxArr ->
            if n <= 0 || n > maxFrame || rxEnd - rxStart < n then false
            else
                frame <- Span(rxArr, rxStart, n)
                rxStart <- rxStart + n
                true

    /// Decode wire bytes into the decoded buffer (wrapper paths).
    member private _.DrainWrapper() =
        match rxBuf, wireBuf, wrapperIn with
        | null, _, _ | _, null, _ | _, _, null -> ()
        | decBuf, wBuf, decoder ->
            let mutable go = not wrapFailed
            while go && wireEnd > wireStart do
                // Also compact when the tail has no room for one packet: HasRunnableRx judges
                // room after compaction, so leaving the consumed prefix in place would report
                // room that decoding never uses and spin the IO thread.
                if rxStart > 0 && (rxStart = rxEnd || rxStart > bufferLength / 2 || bufferLength - rxEnd <= HttpVideo.MaxPacketPayload) then
                    Buffer.BlockCopy(decBuf, rxStart, decBuf, 0, rxEnd - rxStart)
                    rxEnd <- rxEnd - rxStart
                    rxStart <- 0
                if bufferLength - rxEnd <= HttpVideo.MaxPacketPayload then
                    wireWaitsForRoom <- true
                    go <- false
                else
                    wireWaitsForRoom <- false
                    let struct (used, produced) =
                        decoder.Decode(ReadOnlySpan(wBuf, wireStart, wireEnd - wireStart), decBuf, rxEnd, bufferLength)
                    wireStart <- wireStart + used
                    rxEnd <- rxEnd + produced
                    if decoder.Failed then
                        wrapFailed <- true
                        go <- false
                    elif used = 0 && produced = 0 then go <- false

    /// Decode whatever wire bytes are still pending and queue the frames they
    /// complete, until neither step makes progress. Runs on the IO thread (or on
    /// the session thread in Attach, before the IO thread owns the path).
    member private this.DrainPendingWire(ioThread: bool) =
        let mutable progress = true
        while progress && not rxPaused && not wrapFailed && Volatile.Read(&alive) = 1 do
            let wireBefore = wireEnd - wireStart
            let rxBefore = rxEnd - rxStart
            this.DrainWrapper()
            if wrapFailed then this.FailSocket()
            else
                this.QueueFrames ioThread
                progress <- (wireEnd - wireStart) <> wireBefore || (rxEnd - rxStart) <> rxBefore
        if wrapFailed then this.FailSocket()

    member private this.ReceiveInto() =
        if video then this.ReceiveIntoWrapped()
        else
            match rxBuf with
            | null -> false
            | rxArr ->
                if rxStart > 0 && (rxStart = rxEnd || rxStart > bufferLength / 2) then
                    Buffer.BlockCopy(rxArr, rxStart, rxArr, 0, rxEnd - rxStart)
                    rxEnd <- rxEnd - rxStart
                    rxStart <- 0
                if rxEnd = bufferLength then false
                else
                    let mutable err = SocketError.Success
                    let n = socket.Receive(Span(rxArr, rxEnd, bufferLength - rxEnd), SocketFlags.None, &err)
                    if err = SocketError.WouldBlock then false
                    elif err <> SocketError.Success || n = 0 then
                        this.FailSocket()
                        false
                    else
                        rxEnd <- rxEnd + n
                        true

    member private this.ReceiveIntoWrapped() =
        match wireBuf with
        | null -> false
        | wBuf ->
            this.DrainWrapper()
            if wrapFailed then
                this.FailSocket()
                false
            else
                if wireStart > 0 && (wireStart = wireEnd || wireStart > bufferLength / 2) then
                    Buffer.BlockCopy(wBuf, wireStart, wBuf, 0, wireEnd - wireStart)
                    wireEnd <- wireEnd - wireStart
                    wireStart <- 0
                if wireEnd = bufferLength then false
                else
                    let mutable err = SocketError.Success
                    let n = socket.Receive(Span(wBuf, wireEnd, bufferLength - wireEnd), SocketFlags.None, &err)
                    if err = SocketError.WouldBlock then false
                    elif err <> SocketError.Success || n = 0 then
                        this.FailSocket()
                        false
                    else
                        wireEnd <- wireEnd + n
                        this.DrainWrapper()
                        if wrapFailed then
                            this.FailSocket()
                            false
                        else true

    /// Queue complete frames before reading more. A full channel leaves bytes in
    /// the path buffer and arms its IO thread for the next released slot.
    member private this.QueueFrames(ioThread: bool) =
        let mutable frame = Span<byte>.Empty
        let mutable go = true
        // Each published frame wakes the session before the next frame is prepared. This is a
        // latency contract, not an optimisation: the pre-opener below may block, so deferring the
        // wake to the batch tail would starve an already-queued frame behind its successor.
        // RxChannel.Wake already coalesces through wakeArmed, so the repeat calls are cheap.
        while go && rxEnd - rxStart >= frameLength && frameLength > 0 && frameLength <= maxFrame do
            if not (channel.TryReserve()) then
                rxPaused <- true
                if channel.IsClosed then this.FailSocket()
                else channel.ArmSpace(group.ThreadFor pathId)
                // Recheck space in the reactor after arming.
                go <- false
            elif this.TryTakeFrame(&frame) then
                let mutable data: byte[] | null = null
                let mutable committed = false
                try
                    let rented = ArrayPool<byte>.Shared.Rent frame.Length
                    data <- rented
                    frame.CopyTo(Span<byte>(rented, 0, frame.Length))
                    // Only the IO thread uses the path's pre-opener (it is single-owner).
                    if ioThread && isNull preOpener then
                        match channel.PreOpenerFactory with
                        | null -> ()
                        | f -> preOpener <- f.Invoke()
                    let mutable c = 0UL
                    let opened =
                        ioThread
                        && (match preOpener with
                            | null -> false
                            | p -> p.TryOpen(Span<byte>(rented, 0, frame.Length), pathId, &c))
                    channel.PublishReserved(RxFrame(pathId, rented, frame.Length, opened, c))
                    committed <- true
                    channel.Wake()
                finally
                    if not committed then
                        match data with
                        | null -> ()
                        | rented -> ArrayPool<byte>.Shared.Return rented
                        rxStart <- rxStart - frame.Length
                        channel.CancelReservation()
            else
                channel.CancelReservation()
                go <- false
        if channel.Count >= RxChannel.MaxQueued then
            rxPaused <- true
            channel.ArmSpace(group.ThreadFor pathId)

    member private this.BeginFrame(frame: byref<Span<byte>>) =
        let len = frameLength
        match txSlab with
        | null -> false
        | slab ->
            let isAlive = Volatile.Read(&alive) = 1
            let hasRoom = pending (Volatile.Read(&txHead)) (Volatile.Read(&txTail)) < slotCount
            if WriteGate.canBegin isAlive len maxFrame hasRoom then
                let slot = slotOf (Volatile.Read(&txHead))
                txSent.[slot] <- 0
                frame <- Span(slab, slot * stride, len)
                true
            else
                // Ring full (or closing): leave a note so the IO thread wakes this producer the
                // moment it drains, instead of the producer polling the ring on a timer.
                if isAlive && len > 0 && len <= maxFrame then Volatile.Write(&txFullWait, 1)
                false

    member private this.BeginUrgentFrame(frame: byref<Span<byte>>) =
        let len = frameLength
        match urgentSlab with
        | null -> false
        | slab ->
            let isAlive = Volatile.Read(&alive) = 1
            let hasRoom = urgentPending (Volatile.Read(&urgentHead)) (Volatile.Read(&urgentTail)) < urgentSlotCount
            if WriteGate.canBegin isAlive len maxFrame hasRoom then
                let slot = urgentSlotOf (Volatile.Read(&urgentHead))
                urgentSent.[slot] <- 0
                frame <- Span(slab, slot * stride, len)
                true
            else false

    /// Finish a single partially-sent bulk frame at txTail so urgent frames never tear TCP frame boundaries.
    member private this.FinishPartialBulk(progress: byref<bool>) =
        match txSlab with
        | null -> false
        | slab ->
            let tail = txTail
            let slot = slotOf tail
            let offset = txSent.[slot]
            if offset <= 0 then true
            else
                let rem = frameLength - offset
                let mutable err = SocketError.Success
                Interlocked.Increment(&sendAttempts) |> ignore
                let n = socket.Send(ReadOnlySpan<byte>(slab, slot * stride + offset, rem), SocketFlags.None, &err)
                if err = SocketError.WouldBlock then
                    Interlocked.Increment(&wouldBlockCount) |> ignore
                    Volatile.Write(&txBlocked, 1)
                    false
                elif err <> SocketError.Success then
                    this.FailSocket()
                    false
                elif n <= 0 then
                    Volatile.Write(&txBlocked, 1)
                    false
                else
                    bytesWritten <- bytesWritten + int64 n
                    progress <- true
                    if n = rem then
                        txSent.[slot] <- 0
                        Volatile.Write(&txTail, advance tail 1)
                        true
                    else
                        txSent.[slot] <- offset + n
                        false

    /// Send one contiguous run of committed urgent frames.
    member private this.SendUrgent(head: int, progress: byref<bool>) =
        match urgentSlab with
        | null -> false
        | slab ->
            let tail = urgentTail
            let slot = urgentSlotOf tail
            let count = min (urgentPending head tail) (urgentSlotCount - slot)
            let offset = urgentSent.[slot]
            let used = count * frameLength - offset
            let mutable err = SocketError.Success
            Interlocked.Increment(&sendAttempts) |> ignore
            let n = socket.Send(ReadOnlySpan<byte>(slab, slot * stride + offset, used), SocketFlags.None, &err)
            if err = SocketError.WouldBlock then
                Interlocked.Increment(&wouldBlockCount) |> ignore
                Volatile.Write(&txBlocked, 1)
                false
            elif err <> SocketError.Success then
                this.FailSocket()
                false
            elif n <= 0 then
                Volatile.Write(&txBlocked, 1)
                false
            else
                bytesWritten <- bytesWritten + int64 n
                progress <- true
                let consumed = offset + n
                let completed = consumed / frameLength
                let partial = consumed % frameLength
                if completed > 0 then urgentSent.[slot] <- 0
                if partial > 0 then urgentSent.[slot + completed] <- partial
                Volatile.Write(&urgentTail, urgentAdvance tail completed)
                n = used

    /// Send one contiguous run of committed frames without copying to a gather buffer.
    /// The producer cannot reuse a slot until the release-store of txTail below.
    member private this.SendGathered(head: int, progress: byref<bool>) =
        match txSlab with
        | null -> false
        | slab ->
            let tail = txTail
            let slot = slotOf tail
            let count = min gatherFrames (min (pending head tail) (slotCount - slot))
            let offset = txSent.[slot]
            let used = count * frameLength - offset
            let mutable err = SocketError.Success
            Interlocked.Increment(&sendAttempts) |> ignore
            let n = socket.Send(ReadOnlySpan<byte>(slab, slot * stride + offset, used), SocketFlags.None, &err)
            if err = SocketError.WouldBlock then
                Interlocked.Increment(&wouldBlockCount) |> ignore
                Volatile.Write(&txBlocked, 1)
                false
            elif err <> SocketError.Success then
                this.FailSocket()
                false
            elif n <= 0 then
                Volatile.Write(&txBlocked, 1)
                false
            else
                bytesWritten <- bytesWritten + int64 n
                progress <- true
                let consumed = offset + n
                let completed = consumed / frameLength
                let partial = consumed % frameLength
                if completed > 0 then txSent.[slot] <- 0
                if partial > 0 then txSent.[slot + completed] <- partial
                // Send has returned, so the kernel no longer reads retired slots.
                Volatile.Write(&txTail, advance tail completed)
                n = used

    /// Flush the transferred response before any framed traffic. The IO thread
    /// owns the offset; a blocked socket resumes only after writable readiness.
    member private this.PumpBootstrap() =
        let mutable go = true
        while go && bootstrapStart < initialEnd && Volatile.Read(&alive) = 1 do
            match bootstrapTx with
            | null -> go <- false
            | b ->
                let mutable err = SocketError.Success
                Interlocked.Increment(&sendAttempts) |> ignore
                let n = socket.Send(ReadOnlySpan<byte>(b, bootstrapStart, initialEnd - bootstrapStart), SocketFlags.None, &err)
                if err = SocketError.WouldBlock then
                    Interlocked.Increment(&wouldBlockCount) |> ignore
                    Volatile.Write(&txBlocked, 1)
                    go <- false
                elif err <> SocketError.Success then
                    this.FailSocket()
                    go <- false
                elif n <= 0 then
                    Volatile.Write(&txBlocked, 1)
                    go <- false
                else
                    bootstrapStart <- bootstrapStart + n
                    bytesWritten <- bytesWritten + int64 n
        if bootstrapStart >= initialEnd then
            match Interlocked.Exchange(&bootstrapTx, null) with
            | null -> ()
            | b -> ArrayPool<byte>.Shared.Return b
            true
        else false


    /// Wrapper TX: send encoded bytes already produced. True when all were sent.
    member private this.SendEncoded(progress: byref<bool>) =
        match encBuf with
        | null -> true
        | e ->
            if encSent >= encLen then
                encSent <- 0
                encLen <- 0
                true
            else
                let mutable err = SocketError.Success
                Interlocked.Increment(&sendAttempts) |> ignore
                let n = socket.Send(ReadOnlySpan<byte>(e, encSent, encLen - encSent), SocketFlags.None, &err)
                if err = SocketError.WouldBlock then
                    Interlocked.Increment(&wouldBlockCount) |> ignore
                    Volatile.Write(&txBlocked, 1)
                    false
                elif err <> SocketError.Success then
                    this.FailSocket()
                    false
                elif n <= 0 then
                    Volatile.Write(&txBlocked, 1)
                    false
                else
                    bytesWritten <- bytesWritten + int64 n
                    progress <- true
                    encSent <- encSent + n
                    if encSent >= encLen then
                        encSent <- 0
                        encLen <- 0
                        Volatile.Write(&encPending, 0)
                        true
                    else
                        Volatile.Write(&encPending, encLen - encSent)
                        false

    /// Make sure encBuf holds at least the needed bytes. Only called when encBuf is fully sent.
    member private _.EnsureEnc(need: int) =
        match encBuf with
        | null -> ()
        | e ->
            if e.Length < need then
                let bigger = ArrayPool<byte>.Shared.Rent (max need (2 * e.Length))
                encBuf <- bigger
                ArrayPool<byte>.Shared.Return e

    /// Wrapper TX: encode one contiguous run of inner frames into encBuf.
    member private this.EncodeRun(src: byte[], offset: int, length: int) =
        // The previous encoded run is fully sent before a new one is encoded.
        this.EnsureEnc(HttpVideo.encodedBound length)
        match encBuf, wrapperOut with
        | null, _ | _, null -> ()
        | e, encoder ->
            let n = encoder.Encode(ReadOnlySpan(src, offset, length), e, 0, true)
            encLen <- n + encoder.Finish(e, n)
            encSent <- 0
            Volatile.Write(&encPending, encLen)

    member private this.PumpTxWrapped(progress: byref<bool>) =
        let mutable go = true
        while go && Volatile.Read(&alive) = 1 do
            if encSent < encLen then
                go <- this.SendEncoded(&progress)
            elif urgentTail <> Volatile.Read(&urgentHead) then
                match urgentSlab with
                | null -> go <- false
                | slab ->
                    let head = Volatile.Read(&urgentHead)
                    let tail = urgentTail
                    let slot = urgentSlotOf tail
                    let count = min (urgentPending head tail) (urgentSlotCount - slot)
                    this.EncodeRun(slab, slot * stride, count * frameLength)
                    Volatile.Write(&urgentTail, urgentAdvance tail count)
            elif txTail <> Volatile.Read(&txHead) then
                match txSlab with
                | null -> go <- false
                | slab ->
                    let head = Volatile.Read(&txHead)
                    let tail = txTail
                    let slot = slotOf tail
                    let count = min gatherFrames (min (pending head tail) (slotCount - slot))
                    this.EncodeRun(slab, slot * stride, count * frameLength)
                    Volatile.Write(&txTail, advance tail count)
            else go <- false

    member private this.PumpTx() =
        // The bootstrap is pumped once; both the wrapped and the plain branch need it done first.
        if Volatile.Read(&alive) = 1 && Volatile.Read(&txBlocked) = 0 && this.PumpBootstrap() then
          if video then
            let mutable progress = false
            this.PumpTxWrapped(&progress)
            if progress then channel.Wake()
            if Volatile.Read(&txFullWait) = 1
               && pending (Volatile.Read(&txHead)) (Volatile.Read(&txTail)) < max 1 (slotCount / 2) then
                Volatile.Write(&txFullWait, 0)
                channel.Wake()
          else
            let mutable go = true
            let mutable progress = false
            while go && (urgentTail <> Volatile.Read(&urgentHead) || txTail <> Volatile.Read(&txHead)) do
                // Never split an in-progress bulk frame across an urgent frame on the TCP stream.
                if txTail <> Volatile.Read(&txHead) && txSent.[slotOf txTail] > 0 then
                    go <- this.FinishPartialBulk(&progress)
                elif urgentTail <> Volatile.Read(&urgentHead) then
                    go <- this.SendUrgent(Volatile.Read(&urgentHead), &progress)
                else
                    go <- this.SendGathered(Volatile.Read(&txHead), &progress)
            // Bytes reached the kernel: unsent is now lower, so WriteGate may admit a
            // new frame at once. Without this wake the session thread waits out a timer.
            if progress then channel.Wake()
            // A producer that stopped because the ring was full is waiting for this: hand
            // the slots back as soon as half the ring is free, one eventfd round trip away.
            if Volatile.Read(&txFullWait) = 1
               && pending (Volatile.Read(&txHead)) (Volatile.Read(&txTail)) < max 1 (slotCount / 2) then
                Volatile.Write(&txFullWait, 0)
                channel.Wake()

    member private this.PumpRx(poller: Poller) =
        // A write-ready event belongs to the same wait as the read event. Clear it before the
        // next scan, including when the first write only retires part of the ring and blocks again.
        if Volatile.Read(&txBlocked) = 1 && poller.IsWritable socket then
            Volatile.Write(&txBlocked, 0)
            this.PumpTx()
        if Volatile.Read(&alive) = 1 then
            if video && wrapFailed then this.FailSocket()
            if rxPaused && channel.HasSpace then
                rxPaused <- false
                this.QueueFrames true
                // Wire bytes left undecoded while paused (decoded buffer was full)
                // must be decoded now, even if the socket has nothing new to read.
                if video then this.DrainPendingWire true
            // Wire bytes left undecoded because the decoded buffer had no room at its tail;
            // QueueFrames has since freed room. Decode them now even if the socket has
            // nothing new, otherwise wireWaitsForRoom keeps HasRunnableRx true forever.
            if video && not rxPaused && wireWaitsForRoom && bufferLength - (rxEnd - rxStart) > HttpVideo.MaxPacketPayload then
                this.DrainPendingWire true
            if not rxPaused && poller.IsReadable socket then
                let mutable more = true
                let mutable rounds = 0
                while more && not rxPaused && rounds < rxRoundsPerWake && Volatile.Read(&alive) = 1 do
                    more <- this.ReceiveInto()
                    rounds <- rounds + 1
                    this.QueueFrames true

    member this.CheckAlive() =
        if Volatile.Read(&alive) = 1 then
            try
                // SelectError covers RST; SelectRead with no bytes is a FIN already accepted by
                // the kernel. Either end is dead, and clearing only the alive flag would leave
                // its id in the session set so PathPool would never rebuild it.
                if not rxPaused && (socket.Poll(0, SelectMode.SelectError)
                   || (socket.Poll(0, SelectMode.SelectRead) && socket.Available = 0)) then
                    this.CloseSocketOnly()
                    false
                else true
            with _ ->
                this.CloseSocketOnly()
                false
        else false

    member _.Socket = socket

    /// True when this path's user-space tx ring can accept another frame. A producer should
    /// ask before TryBeginFrame: the ring is the queue, and `UnsentBytes` reports it.
    member _.HasTxSpace =
        Volatile.Read(&alive) = 1
        && pending (Volatile.Read(&txHead)) (Volatile.Read(&txTail)) < slotCount

    /// Calls that reached send(2), including WouldBlock. A blocked socket must not add one on every scan.
    member _.SendAttempts = Volatile.Read(&sendAttempts)
    /// Kernel refusals, not merely bytes still sitting in the user ring.
    member _.WouldBlockCount = Volatile.Read(&wouldBlockCount)

    /// Frames committed to the ring but not yet handed to the kernel, in bytes.
    member _.PendingTxBytes =
        let bootstrap = if isNull (Volatile.Read(&bootstrapTx)) then 0 else max 0 (initialEnd - Volatile.Read(&bootstrapStart))
        bootstrap + (pendingSnapshot () + urgentPendingSnapshot ()) * frameLength + Volatile.Read(&encPending)

    member private this.FailSocket() =
        if Interlocked.Exchange(&alive, 0) = 1 then
            try socket.Dispose () with _ -> ()
            // The session thread owns PathSet. Without this wake it can remain blocked in its
            // timer, keep the dead id present, and therefore never ask PathPool to rebuild it.
            channel.Wake()

    member private this.CloseSocketOnly() = this.FailSocket()

    /// Publish one committed frame and mark this path's IO thread for a single wake per batch.
    /// The ring advance is identical to `CommitFrame`; only the wake is deferred.
    member this.CommitFrameDeferred() =
        let head = Volatile.Read(&txHead)
        // Full StoreLoad fence: publish txHead BEFORE the wake flag, pairing with the IO loop's
        // fenced clear of threadArmed, so a deferred wake can never be lost.
        Interlocked.Exchange(&txHead, advance head 1) |> ignore
        Volatile.Write(&wakePending, 1)

    member this.CommitUrgentFrame() =
        let head = Volatile.Read(&urgentHead)
        Interlocked.Exchange(&urgentHead, urgentAdvance head 1) |> ignore
        group.WakeThread(group.ThreadFor pathId)

    /// Deliver the one wake a batch owes its IO thread. The clean path costs a single cached read.
    member this.FlushTxWake() =
        if Volatile.Read(&wakePending) = 1 && Interlocked.Exchange(&wakePending, 0) = 1 then
            group.WakeThread(group.ThreadFor pathId)

    member this.Close() =
        // A deferred commit must still reach the IO thread before the path is torn down.
        this.FlushTxWake()
        this.CloseSocketOnly()
        if Interlocked.Exchange(&sessionReleased, 1) = 0 then
            releaseRef ()

    interface IPathIo with
        member _.ThreadIndex = group.ThreadFor pathId
        member this.WatchForIo(poller) =
            if Volatile.Read(&alive) = 1 then
                if not rxPaused then poller.WatchRead socket
                // Watch the edge that can clear a refused write. Watching every pending path would
                // also wake on an empty send queue, but skipping a blocked path leaves its bytes
                // stuck until the 1 s timeout.
                if Volatile.Read(&txBlocked) = 1 then poller.WatchWrite socket
        member this.PumpRx(poller) = this.PumpRx poller
        member _.HasRunnableRx =
            Volatile.Read(&alive) = 1
            && ((rxPaused && channel.HasSpace)
                || (video && wrapFailed)
                || (video
                    && not rxPaused
                    && wireWaitsForRoom
                    // Room is judged after the compaction DrainWrapper performs.
                    && bufferLength - (rxEnd - rxStart) > HttpVideo.MaxPacketPayload))
        member this.PumpTx() = this.PumpTx()
        member _.HasPendingTx =
            Volatile.Read(&alive) = 1
            && ((not (isNull (Volatile.Read(&bootstrapTx)))) || Volatile.Read(&urgentTail) <> Volatile.Read(&urgentHead) || Volatile.Read(&txTail) <> Volatile.Read(&txHead) || encSent < encLen)
        member _.HasRunnableTx =
            Volatile.Read(&alive) = 1 && Volatile.Read(&txBlocked) = 0
            && ((not (isNull (Volatile.Read(&bootstrapTx)))) || Volatile.Read(&urgentTail) <> Volatile.Read(&urgentHead) || Volatile.Read(&txTail) <> Volatile.Read(&txHead) || encSent < encLen)
        member _.AcquireIoRef() = Interlocked.Increment(&bufRefs) |> ignore
        member _.ReleaseIoRef() =
            if Interlocked.Exchange(&ioReleased, 1) = 0 then
                releaseRef ()
        member this.CheckAlive() = this.CheckAlive()
        member _.Closed = Volatile.Read(&alive) = 0

    interface IPath with
        member _.PathId with get () = pathId and set value = pathId <- value
        member _.FrameLength
            with get () = frameLength
            and set value =
                if value <> frameLength then invalidArg (nameof value) "frame length is fixed after takeover"
        member _.Alive = Volatile.Read(&alive) = 1
        // The receive path reaches the session through the channel and PumpRx, never through
        // a stored owner reference, so Attach only publishes what already arrived.
        member this.Attach(_pathOwner: IPathOwner) =
            this.QueueFrames false
            if video then this.DrainPendingWire false
        member _.Backlog with set _ = ()
        member _.Watch(_, _) = ()
        member _.Receive(_) = ()
        member _.UnsentBytes =
            // A frame queued in this path's own tx ring has not reached the kernel at all, so
            // SIOCOUTQNSD reports 0 for it. Reporting only the kernel counter told WriteGate
            // that a path holding a full 128 KiB ring was idle: it admitted every frame,
            // TryBeginFrame refused it, and the live 24 %-loss run logged 2 579 328 such
            // refusals — 95.4 % of all admitted attempts — while the session thread spun at
            // full speed. The ring is part of the path's backlog, so it is part of this number.
            let bootstrap = if isNull (Volatile.Read(&bootstrapTx)) then 0 else max 0 (initialEnd - Volatile.Read(&bootstrapStart))
            let queued = bootstrap + (pendingSnapshot () + urgentPendingSnapshot ()) * frameLength + Volatile.Read(&encPending)
            let kernel = try probe.NotSent socket with _ -> 0
            if kernel < 0 then kernel else kernel + queued
        /// The tx ring is the queue: ask it before admitting, not after. Complete for this
        /// path's own state (contract: Path.fs `CanBeginFrame`); the byte gate that needs the
        /// session's per-path ceiling is applied by the carrier through `UnsentBytes`, which
        /// counts the ring.
        // Exactly the conditions BeginFrame checks. A null slab and an oversized frame were
        // invisible here, so an admitted path could still refuse: live, that ratio reached
        // 98.49 % of gate1 and read as a transport bottleneck when it was one static state.
        // Inlined because an interface implementation has no `this`.
        member _.CanBeginFrame =
            match txSlab with
            | null -> false
            | _ ->
                WriteGate.canBegin
                    (Volatile.Read(&alive) = 1)
                    frameLength
                    maxFrame
                    (pending (Volatile.Read(&txHead)) (Volatile.Read(&txTail)) < slotCount)
        member this.TryBeginFrame(frame) = this.BeginFrame(&frame)
        /// Immediate commit keeps the historical wake-per-frame contract, so handshakes, lone
        /// callers and existing tests can never stall on a deferred wake nobody flushes.
        member this.CommitFrame() =
            this.CommitFrameDeferred()
            this.FlushTxWake()
        member this.CommitFrameDeferred() = this.CommitFrameDeferred()
        member this.FlushTxWake() = this.FlushTxWake()
        member this.Close() = this.Close()

    interface IUrgentPath with
        member _.CanBeginUrgentFrame =
            match urgentSlab with
            | null -> false
            | _ ->
                WriteGate.canBegin
                    (Volatile.Read(&alive) = 1)
                    frameLength
                    maxFrame
                    (urgentPending (Volatile.Read(&urgentHead)) (Volatile.Read(&urgentTail)) < urgentSlotCount)
        member this.TryBeginUrgentFrame(frame) = this.BeginUrgentFrame(&frame)
        member this.CommitUrgentFrame() = this.CommitUrgentFrame()

    /// AsyncPathLink cached a `TCP_INFO` snapshot and a refresh cadence all along; it simply
    /// never said so. Without this declaration the carrier had to type-test the concrete class
    /// as a second case behind `IPathHealth`, which is a per-frame, per-path cost paid to work
    /// around a missing declaration rather than a real distinction. `healthOf` is now one case
    /// plus a neutral fallback for the paths that genuinely have no TCP state.
    interface IPathHealth with
        member this.Health = this.Health
        member this.RefreshHealth(nowNs, minIntervalNs) = this.RefreshHealth(nowNs, minIntervalNs)
