/// Readiness wait over many sockets and raw descriptors. Linux: epoll(7) (default) or
/// poll(2), both also take the TUN descriptor. Other systems: Socket.Select (sockets only).
/// The caller states its interest each round; epoll keeps the kernel's interest set and
/// changes only what differs. Buffers are reused, so a wait does not allocate after warm-up.
namespace Tbt.Carrier

open System
open System.Collections.Generic
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Threading

type PollerBackend =
    | Epoll = 0
    | Poll = 1
    | Select = 2

[<Sealed>]
type Poller(backend: PollerBackend) =
    let caps = Platform.current.Value
    let WakeSentinel = 0xFFFFFFFFFFFFFFFFUL
    let wakeToken = [| 1uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
    let epfd =
        if caps.HasEpoll && backend = PollerBackend.Epoll then Native.epollCreate () else -1
    let backend =
        if backend = PollerBackend.Select then PollerBackend.Select
        elif backend = PollerBackend.Epoll && epfd >= 0 then PollerBackend.Epoll
        elif caps.HasPoll then PollerBackend.Poll
        else PollerBackend.Select
    let usePoll = backend <> PollerBackend.Select
    /// Interest the kernel holds (epoll): descriptor -> events.
    let registered = Dictionary<int, uint32>()
    /// The object behind each watched descriptor, this round and when registered: a closed
    /// socket leaves the epoll set by itself, and a new socket can get the same number.
    let ownerRegistered = Dictionary<int, obj>()
    let mutable curOwners = Array.zeroCreate<obj> 256
    let mutable prevFd = Array.zeroCreate<int> 256
    let mutable prevEvents = Array.zeroCreate<uint32> 256
    let mutable prevOwner = Array.zeroCreate<obj> 256
    let mutable prevCount = -1
    let mutable forceReconcile = true
    let gone = List<int>()
    /// Owner of raw descriptors (the TUN device), which stay open for the poller's life.
    let rawOwner = obj ()
    let scratch = Array.zeroCreate<byte> 16
    let events = Array.zeroCreate<byte> (Native.epollEventSize * 512)
    // poll(2) backend: one entry per descriptor; an index finds a descriptor's entry.
    let mutable fds = Array.zeroCreate<Native.PollFd> 256
    let mutable count = 0
    let entryOf = Dictionary<int, int>()
    // Select backend.
    let read = List<Socket>(64)
    let write = List<Socket>(64)
    let readable = HashSet<Socket>(HashIdentity.Reference)
    let writable = HashSet<Socket>(HashIdentity.Reference)

    // After a wait the results stay readable; the first watch call starts a new round.
    let mutable stale = false

    // A private eventfd lets a signal thread break a blocked Wait at once. The
    // descriptor is registered once with a sentinel no real fd can carry and is
    // kept out of registered/entryOf, so ordinary interest reconciliation never
    // removes or reinterprets it. Select keeps its bounded timeouts.
    let mutable wakeFd =
        if caps.HasEpoll && (backend = PollerBackend.Epoll || backend = PollerBackend.Poll) then
            try Native.eventFd () with _ -> -1
        else -1
    let wakeBuffer = Array.zeroCreate<byte> 8
    let mutable wakeDisposed = 0
    let mutable wakeInFd = 0
    let wakeRegistered =
        backend = PollerBackend.Epoll && epfd >= 0 && wakeFd >= 0 &&
        Native.epollCtlData epfd Native.EpollCtlAdd wakeFd 1u WakeSentinel = 0

    let watchFd (fd: int) (events: int16) (owner: obj) =
        if stale then
            stale <- false
            if count > 0 then Array.Clear(curOwners, 0, count)
            count <- 0
            entryOf.Clear()
        match entryOf.TryGetValue fd with
        | true, i ->
            fds.[i].Events <- fds.[i].Events ||| events
            curOwners.[i] <- owner
        | _ ->
            if count = fds.Length then
                let nextLen = count * 2
                Array.Resize(&fds, nextLen)
                Array.Resize(&curOwners, nextLen)
            fds.[count].Fd <- fd
            fds.[count].Events <- events
            fds.[count].Revents <- 0s
            curOwners.[count] <- owner
            entryOf.[fd] <- count
            count <- count + 1

    let has (fd: int) (events: int16) =
        match entryOf.TryGetValue fd with
        | true, i -> fds.[i].Revents &&& (events ||| Native.PollErr ||| Native.PollHup) <> 0s
        | _ -> false

    let clearWake () =
        if wakeFd >= 0 && Volatile.Read(&wakeDisposed) = 0 then
            Interlocked.Increment(&wakeInFd) |> ignore
            try
                if Volatile.Read(&wakeDisposed) = 0 then
                    Native.read wakeFd (Span<byte>(wakeBuffer, 0, wakeBuffer.Length)) |> ignore
            finally
                Interlocked.Decrement(&wakeInFd) |> ignore

    new() = new Poller(PollerBackend.Epoll)

    member _.Backend = backend

    member _.WatchRead(s: Socket) =
        if usePoll then watchFd (int s.Handle) Native.PollIn s else read.Add s

    member _.WatchWrite(s: Socket) =
        if usePoll then watchFd (int s.Handle) Native.PollOut s else write.Add s

    /// Watch a raw descriptor for input (poll backend only).
    member _.WatchFd(fd: int) = watchFd fd Native.PollIn rawOwner

    member _.IsReadable(s: Socket) = if usePoll then has (int s.Handle) Native.PollIn else readable.Contains s
    member _.IsWritable(s: Socket) = if usePoll then has (int s.Handle) Native.PollOut else writable.Contains s
    member _.IsFdReadable(fd: int) = has fd Native.PollIn

    /// Wait at most timeoutUs for the watched descriptors, then clear the watch lists.
    member _.Wait(timeoutUs: int) =
        if backend = PollerBackend.Epoll then
            if stale then
                // Nothing watched this round.
                if count > 0 then Array.Clear(curOwners, 0, count)
                count <- 0
                entryOf.Clear()
            // Fast path: steady-state interest set unchanged (same fds, events, and owner refs).
            let mutable unchanged = not forceReconcile && count = prevCount && count = registered.Count
            if unchanged then
                let mutable i = 0
                while i < count do
                    fds.[i].Revents <- 0s
                    if fds.[i].Fd <> prevFd.[i]
                       || uint32 (uint16 fds.[i].Events) <> prevEvents.[i]
                       || not (obj.ReferenceEquals(curOwners.[i], prevOwner.[i])) then
                        unchanged <- false
                        i <- count
                    else
                        i <- i + 1
            if not unchanged then
                for i in 0 .. count - 1 do
                    let fd = fds.[i].Fd
                    let want = uint32 (uint16 fds.[i].Events)
                    let owner = curOwners.[i]
                    fds.[i].Revents <- 0s
                    let same =
                        match ownerRegistered.TryGetValue fd with
                        | true, o -> obj.ReferenceEquals(o, owner)
                        | _ -> false
                    if not same then
                        registered.Remove fd |> ignore
                        ownerRegistered.[fd] <- owner
                    match registered.TryGetValue fd with
                    | true, have when have = want -> ()
                    | true, _ ->
                        if Native.epollCtl epfd Native.EpollCtlMod fd want scratch < 0 then
                            Native.epollCtl epfd Native.EpollCtlAdd fd want scratch |> ignore
                        registered.[fd] <- want
                    | _ ->
                        if Native.epollCtl epfd Native.EpollCtlAdd fd want scratch < 0 then
                            Native.epollCtl epfd Native.EpollCtlMod fd want scratch |> ignore
                        registered.[fd] <- want
                gone.Clear()
                for kv in registered do if not (entryOf.ContainsKey kv.Key) then gone.Add kv.Key
                for fd in gone do
                    Native.epollCtl epfd Native.EpollCtlDel fd 0u scratch |> ignore
                    registered.Remove fd |> ignore
                    ownerRegistered.Remove fd |> ignore
                if prevFd.Length < count then
                    let cap = max count (prevFd.Length * 2)
                    prevFd <- Array.zeroCreate<int> cap
                    prevEvents <- Array.zeroCreate<uint32> cap
                    prevOwner <- Array.zeroCreate<obj> cap
                for i in 0 .. count - 1 do
                    prevFd.[i] <- fds.[i].Fd
                    prevEvents.[i] <- uint32 (uint16 fds.[i].Events)
                    prevOwner.[i] <- curOwners.[i]
                if prevCount > count then Array.Clear(prevOwner, count, prevCount - count)
                prevCount <- count
                forceReconcile <- false
            // A registered wake fd lives in the kernel set even with no watched
            // descriptors; enter epoll_wait so it can still be interrupted.
            if count = 0 && not wakeRegistered then Thread.Sleep(max 1 (timeoutUs / 1000))
            else
                // A negative timeout means block until an event arrives.  Rounding it up
                // to milliseconds with (t + 999) / 1000 turns -1 into 0, which makes the
                // call non-blocking and turns every IO thread into a spin loop.
                let waitMs = if timeoutUs < 0 then -1 else (timeoutUs + 999) / 1000
                let n = Native.epollWait epfd events waitMs
                for k in 0 .. n - 1 do
                    let at = k * Native.epollEventSize
                    // epoll writes the record in host byte order, so a host-order read is
                    // bit-identical to the BitConverter calls this replaces, without their
                    // per-call bounds checks.
                    let ev = MemoryMarshal.Read<uint32>(ReadOnlySpan<byte>(events, at, 4))
                    let data = MemoryMarshal.Read<uint64>(ReadOnlySpan<byte>(events, at + Native.epollDataOffset, 8))
                    if data = WakeSentinel then clearWake ()
                    else
                        let fd = int data
                        match entryOf.TryGetValue fd with
                        | true, i -> fds.[i].Revents <- int16 (uint16 (ev &&& 0xFFFFu))
                        | _ -> ()
            stale <- true
        elif usePoll then
            // Append the wake fd past entryOf so has()/watchFd never mistake it
            // for a watched socket; its slot is private to this Wait call.
            let wakeIndex =
                if wakeFd >= 0 then
                    if count = fds.Length then Array.Resize(&fds, count * 2 + 1)
                    fds.[count].Fd <- wakeFd
                    fds.[count].Events <- Native.PollIn
                    fds.[count].Revents <- 0s
                    Some count
                else None
            let pollCount = count + (if wakeIndex.IsSome then 1 else 0)
            if pollCount = 0 then
                Thread.Sleep(max 1 (timeoutUs / 1000))
            else
                let waitMs = if timeoutUs < 0 then -1 else (timeoutUs + 999) / 1000
                Native.poll fds pollCount waitMs |> ignore
                match wakeIndex with
                | Some i when fds.[i].Revents <> 0s -> clearWake ()
                | _ -> ()
            stale <- true
        else
            readable.Clear()
            writable.Clear()
            if read.Count = 0 && write.Count = 0 then Thread.Sleep(max 1 (timeoutUs / 1000))
            else
                Socket.Select(read, write, null, timeoutUs)
                for s in read do readable.Add s |> ignore
                for s in write do writable.Add s |> ignore
            read.Clear()
            write.Clear()

    /// Wake a thread blocked in Wait. Safe from a signal thread and after Dispose
    /// (it becomes a no-op then); eventfd is a counter, so a wake cannot be lost
    /// to an unrelated read.
    member _.Wake() : unit =
        if wakeFd >= 0 && Volatile.Read(&wakeDisposed) = 0 then
            Interlocked.Increment(&wakeInFd) |> ignore
            try
                if Volatile.Read(&wakeDisposed) = 0 then
                    Native.write wakeFd (ReadOnlySpan<byte>(wakeToken, 0, wakeToken.Length)) |> ignore
            finally
                Interlocked.Decrement(&wakeInFd) |> ignore

    /// Forget a descriptor that is about to close (epoll: it leaves the kernel set too).
    member _.Forget(fd: int) =
        if backend = PollerBackend.Epoll && registered.Remove fd then
            forceReconcile <- true
            ownerRegistered.Remove fd |> ignore
            Native.epollCtl epfd Native.EpollCtlDel fd 0u scratch |> ignore

    interface IDisposable with
        member _.Dispose() =
            Interlocked.Exchange(&wakeDisposed, 1) |> ignore
            while Volatile.Read(&wakeInFd) <> 0 do Thread.Yield() |> ignore
            let fd = wakeFd
            wakeFd <- -1
            if fd >= 0 then Native.sysClose fd |> ignore
            if epfd >= 0 then Native.sysClose epfd |> ignore
