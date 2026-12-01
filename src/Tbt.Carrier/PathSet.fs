namespace Tbt.Carrier

/// The live path set, published as immutable snapshots.
///
/// A `List<IPath>` cannot be shared here. `AsyncSession.Stop` does `t.Join 5000 |> ignore`
/// and then calls `Close`, so a slow loop lets `Close` run on the Stop thread while the
/// owning thread is inside `Watch`/`writeBatch`/`prune`; and with no async IO group the
/// carrier is driven inline, so `AddPath` runs on the accept thread. `MemoryBarrier` orders
/// memory operations — it does not stop one thread from mutating a `List` that another is
/// enumerating or indexing, which is undefined behaviour (`InvalidOperationException`, null
/// slots, lost entries).
///
/// So mutations rebuild the array, publish it with a release store, and readers take one
/// acquire load: an index never shifts under a reader, an enumeration cannot be invalidated,
/// and no entry is ever seen half-written. The mutations are serialised by `gate` so a
/// concurrent `Add` cannot lose a neighbour. All of them are rare (JOIN, replacement, prune,
/// `Close`), so the copy costs nothing on the frame path.
///
/// Removal is `TakeIf`/`DrainAll` only. There is deliberately no `RemoveAt`: removing by
/// index requires the caller to have found that index in an earlier snapshot, and between
/// the two the set can change underneath it.
[<Sealed>]
type PathSet() =
    let gate = obj ()
    let mutable items: IPath[] = System.Array.Empty<IPath>()
    let snapshot () = System.Threading.Volatile.Read(&items)

    /// Bumped inside `gate` by every mutation, so it orders with the published array.
    ///
    /// It has to live here, not in the session: a reader that takes the array and then reads a
    /// version kept elsewhere can pair a pre-change array with a post-change version, and then
    /// conclude "nothing changed" while holding a snapshot that points at a removed, closed path.
    let mutable version = 0L

    let publish (next: IPath[]) =
        System.Threading.Volatile.Write(&items, next)
        version <- version + 1L

    /// Structural change counter. Equal to the version of any snapshot taken at the same moment.
    member _.Version = System.Threading.Volatile.Read(&version)

    /// One array and the version it belongs to, from a single critical section.
    ///
    /// This is the pair a consumer needs: snapshot taken at `v`, and any later mutation produces
    /// `Version > v`, so comparing the two answers "has anything changed since this snapshot?"
    /// without a window in which the answer can be wrong.
    member _.SnapshotWithVersion() : IPath[] * int64 =
        lock gate (fun () -> (snapshot (), version))

    member _.Count = (snapshot ()).Length
    member _.Item with get (i: int) = (snapshot ()).[i]
    member _.ToArray() = snapshot ()

    member _.Add(p: IPath) =
        lock gate (fun () ->
            let cur = snapshot ()
            let next = Array.zeroCreate<IPath>(cur.Length + 1)
            Array.blit cur 0 next 0 cur.Length
            next.[cur.Length] <- p
            publish next)

    /// Publish one replacement snapshot and return the displaced path, if any.
    member _.Swap(p: IPath) =
        lock gate (fun () ->
            let cur = snapshot ()
            let mutable i = 0
            while i < cur.Length && cur.[i].PathId <> p.PathId do i <- i + 1
            if i = cur.Length then
                let next = Array.zeroCreate<IPath>(cur.Length + 1)
                Array.blit cur 0 next 0 cur.Length
                next.[cur.Length] <- p
                publish next
                None
            else
                let next = Array.copy cur
                let old = next.[i]
                next.[i] <- p
                publish next
                Some old)

    member _.FindIndex(pred: IPath -> bool) =
        let cur = snapshot ()
        let mutable i = 0
        let mutable found = -1
        while found < 0 && i < cur.Length do
            if pred cur.[i] then found <- i
            i <- i + 1
        found

    member _.Clear() =
        lock gate (fun () -> publish (System.Array.Empty<IPath>()))

    /// Remove the first entry matching `pred` and hand it to the caller, atomically.
    ///
    /// This is the only safe way to "close path X on this thread": finding an index, reading
    /// `Item i` and then removing that index are three different snapshots, so a concurrent
    /// `Add`/`TakeIf` between them either removes a *different* path than the one about to be
    /// closed, or removes the right index from a set that no longer holds it. Both outcomes leak
    /// a socket: one path is closed while still listed, the other is delisted and never closed.
    /// Deciding and removing under one lock makes "who owns this object now" a single fact, and
    /// the returned value is the only owner — so `Close` and this cannot both close it.
    member _.TakeIf(pred: IPath -> bool) : IPath option =
        lock gate (fun () ->
            let cur = snapshot ()
            let mutable i = 0
            let mutable found = -1
            while found < 0 && i < cur.Length do
                if pred cur.[i] then found <- i
                i <- i + 1
            if found < 0 then None
            else
                let victim = cur.[found]
                let next = Array.zeroCreate<IPath>(cur.Length - 1)
                Array.blit cur 0 next 0 found
                Array.blit cur (found + 1) next found (cur.Length - found - 1)
                publish next
                Some victim)

    /// Detach every entry and return them, atomically.
    ///
    /// `Close` needs the set to be empty before it starts closing sockets: taking a snapshot and
    /// then calling `Clear` leaves a window in which an add both lands in that snapshot (so it is
    /// closed here) and survives the clear (so `AddPathNowOpen`'s recheck finds and closes it
    /// too). One atomic take means exactly one side owns each path.
    member _.DrainAll() : IPath[] =
        lock gate (fun () ->
            let cur = snapshot ()
            publish (System.Array.Empty<IPath>())
            cur)

    /// Allocation-free enumeration: `for link in paths` binds the struct enumerator below, so a
    /// round over the path set costs zero bytes. A boxed `IEnumerator` would allocate one object
    /// per round — `BridgeTests` asserts the round loop allocates nothing once warm, and that
    /// assertion is the guard against per-frame garbage.
    member _.GetEnumerator() = PathEnum(snapshot ())

and [<Struct>] PathEnum =
    val mutable private items: IPath[]
    val mutable private idx: int
    new (src: IPath[]) = { items = src; idx = -1 }
    member this.MoveNext() =
        this.idx <- this.idx + 1
        this.idx < this.items.Length
    member this.Current = this.items.[this.idx]
