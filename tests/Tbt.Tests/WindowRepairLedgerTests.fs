module Tbt.Tests.WindowRepairLedgerTests

open Xunit
open Tbt.Session

[<Fact>]
let ``full ledger requires retry and preserves earlier repairs`` () =
    let q = WindowRepairLedger(1)
    Assert.True(q.TryRequest(4UL, 3us))
    Assert.False(q.TryRequest(5UL, 1us))
    let mutable step = 0UL
    let mutable slot = -1
    Assert.True(q.TryPeek(&step, &slot))
    Assert.Equal(4UL, step)
    Assert.Equal(0, slot)
    Assert.True(q.TryPeek(&step, &slot)) // blocked sends do not consume
    Assert.True(q.Sent(4UL, 0))
    Assert.True(q.TryPeek(&step, &slot))
    Assert.Equal(1, slot)
    Assert.True(q.Sent(4UL, 1))
    Assert.True(q.TryRequest(5UL, 1us))

[<Fact>]
let ``ack discards obsolete candidates and cannot move backwards`` () =
    let q = WindowRepairLedger(3)
    Assert.True(q.TryRequest(1UL, 1us))
    Assert.True(q.TryRequest(4UL, 2us))
    Assert.True(q.AdvanceAck(4UL))
    Assert.False(q.AdvanceAck(3UL))
    Assert.False(q.TryRequest(1UL, 1us))
    Assert.True(q.CanReleaseThrough(4UL))
    Assert.False(q.CanReleaseThrough(5UL))
    let mutable step = 0UL
    let mutable slot = -1
    Assert.True(q.TryPeek(&step, &slot))
    Assert.Equal(4UL, step)
    Assert.Equal(1, slot)

[<Fact>]
let ``full ledger still merges an existing step and retries after acknowledgement`` () =
    let q = WindowRepairLedger(1)
    Assert.True(q.TryRequest(7UL, 1us))
    Assert.True(q.TryRequest(7UL, 0x8000us))
    Assert.False(q.TryRequest(8UL, 1us))
    Assert.True(q.AdvanceAck(8UL))
    Assert.Equal(0, q.Count)
    Assert.False(q.TryRequest(7UL, 1us))
    Assert.True(q.TryRequest(8UL, 1us))
    let mutable step = 0UL
    let mutable slot = -1
    Assert.True(q.TryPeek(&step, &slot))
    Assert.Equal(8UL, step)
    Assert.Equal(0, slot)

[<Fact>]
let ``maximum step acknowledgement retains its exclusive boundary without overflow`` () =
    let q = WindowRepairLedger(2)
    Assert.True(q.TryRequest(System.UInt64.MaxValue - 1UL, 1us))
    Assert.True(q.TryRequest(System.UInt64.MaxValue, 0x8000us))
    Assert.True(q.AdvanceAck(System.UInt64.MaxValue))
    Assert.False(q.TryRequest(System.UInt64.MaxValue - 1UL, 1us))
    let mutable step = 0UL
    let mutable slot = -1
    Assert.True(q.TryPeek(&step, &slot))
    Assert.Equal(System.UInt64.MaxValue, step)
    Assert.Equal(15, slot)
    Assert.True(q.Sent(step, slot))
    Assert.Equal(0, q.Count)


[<Fact>]
let ``peek and release checks are also allocation free`` () =
    let empty = WindowRepairLedger(8)
    let mutable es = 99UL
    let mutable el = 99
    empty.TryPeek(&es, &el) |> ignore
    empty.CanReleaseThrough(0UL) |> ignore
    let b0 = System.GC.GetAllocatedBytesForCurrentThread()
    let ep = empty.TryPeek(&es, &el)
    let er = empty.CanReleaseThrough(0UL)
    let a0 = System.GC.GetAllocatedBytesForCurrentThread()
    Assert.Equal(0L, a0 - b0)
    Assert.False(ep)
    Assert.Equal(99UL, es)
    Assert.Equal(99, el)
    Assert.True(er)

    let q = WindowRepairLedger(8)
    Assert.True(q.TryRequest(6UL, 1us))
    Assert.True(q.TryRequest(9UL, 0x8000us))
    q.TryPeek(&es, &el) |> ignore
    q.CanReleaseThrough(8UL) |> ignore
    q.CanReleaseThrough(4UL) |> ignore
    let mutable st = 0UL
    let mutable sl = -1
    let b1 = System.GC.GetAllocatedBytesForCurrentThread()
    let p1 = q.TryPeek(&st, &sl)
    let hi = q.CanReleaseThrough(8UL)
    let lo = q.CanReleaseThrough(4UL)
    let a1 = System.GC.GetAllocatedBytesForCurrentThread()
    Assert.Equal(0L, a1 - b1)
    Assert.True(p1)
    Assert.Equal(6UL, st)
    Assert.Equal(0, sl)
    Assert.False(hi)
    Assert.False(lo)
    Assert.True(q.Sent(6UL, 0))
    q.TryPeek(&st, &sl) |> ignore
    let b2 = System.GC.GetAllocatedBytesForCurrentThread()
    let p2 = q.TryPeek(&st, &sl)
    let r2 = q.CanReleaseThrough(4UL)
    let a2 = System.GC.GetAllocatedBytesForCurrentThread()
    Assert.Equal(0L, a2 - b2)
    Assert.True(p2)
    Assert.Equal(9UL, st)
    Assert.Equal(15, sl)
    // The ACK frontier is still zero here, so this release check must refuse.
    Assert.False(r2)

    // After advancing ACK to 4, release through 4 is legal while release through 10 is not:
    // 10 is ahead of the authenticated frontier. Warm both calls before measuring allocation.
    Assert.True(q.AdvanceAck(4UL))
    q.CanReleaseThrough(4UL) |> ignore
    q.CanReleaseThrough(10UL) |> ignore
    let b3 = System.GC.GetAllocatedBytesForCurrentThread()
    let r3 = q.CanReleaseThrough(4UL)
    let r10 = q.CanReleaseThrough(10UL)
    let a3 = System.GC.GetAllocatedBytesForCurrentThread()
    Assert.Equal(0L, a3 - b3)
    Assert.True(r3)
    Assert.False(r10)

[<Fact>]
let ``duplicate requests merge without duplicate sends`` () =
    let q = WindowRepairLedger(1)
    Assert.True(q.TryRequest(0UL, 1us))
    Assert.True(q.TryRequest(0UL, 3us))
    Assert.True(q.Sent(0UL, 0))
    Assert.False(q.Sent(0UL, 0))
    Assert.True(q.Sent(0UL, 1))
    Assert.Equal(0, q.Count)

[<Fact>]
let ``advance ack discards obsolete steps without allocating`` () =
    // AdvanceAck runs on the owner thread for every authenticated WIN_ACK. It must prune the
    // repair ledger without building a temporary collection or allocating an enumerator:
    // both the no-removal and the removal cases have a zero-allocation steady state.
    let quiet = WindowRepairLedger(8)
    Assert.True(quiet.TryRequest(10UL, 1us))
    Assert.True(quiet.TryRequest(12UL, 2us))
    // Warm the method before measuring; ack <= the least pending step, so nothing is pruned.
    quiet.AdvanceAck(1UL) |> ignore
    let quietBefore = System.GC.GetAllocatedBytesForCurrentThread()
    let quietOk = quiet.AdvanceAck(1UL)
    let quietAfter = System.GC.GetAllocatedBytesForCurrentThread()
    Assert.True(quietOk)
    Assert.Equal(0L, quietAfter - quietBefore)
    Assert.Equal(1UL, quiet.AckFloor)
    Assert.Equal(2, quiet.Count)
    let mutable quietStep = 0UL
    let mutable quietSlot = -1
    Assert.True(quiet.TryPeek(&quietStep, &quietSlot))
    Assert.Equal(10UL, quietStep)
    Assert.Equal(0, quietSlot)

    // The same ledger shape with several obsolete steps and several retained steps. Several
    // removals must still be certified and must still cost zero bytes on the owner thread.
    let pruning = WindowRepairLedger(8)
    Assert.True(pruning.TryRequest(1UL, 1us))
    Assert.True(pruning.TryRequest(2UL, 2us))
    Assert.True(pruning.TryRequest(3UL, 4us))
    Assert.True(pruning.TryRequest(10UL, 8us))
    Assert.True(pruning.TryRequest(12UL, 16us))
    let pruningBefore = System.GC.GetAllocatedBytesForCurrentThread()
    let pruningOk = pruning.AdvanceAck(4UL)
    let pruningAfter = System.GC.GetAllocatedBytesForCurrentThread()
    Assert.True(pruningOk)
    Assert.Equal(0L, pruningAfter - pruningBefore)
    Assert.Equal(4UL, pruning.AckFloor)
    Assert.Equal(2, pruning.Count)
    Assert.False(pruning.TryRequest(1UL, 1us))
    let mutable pruningStep = 0UL
    let mutable pruningSlot = -1
    Assert.True(pruning.TryPeek(&pruningStep, &pruningSlot))
    Assert.Equal(10UL, pruningStep)
    Assert.Equal(3, pruningSlot)
