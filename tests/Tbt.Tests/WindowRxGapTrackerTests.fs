module Tbt.Tests.WindowRxHalfTests

open System
open Xunit
open Tbt.Session

[<Fact>]
let ``authenticated later step exposes wholly missing frontier after deadline`` () =
    let tracker = WindowRxGapTracker()
    let mutable span = 0
    Assert.True(tracker.ObserveSealed(3UL, 8UL, 100L))
    // The debounce is 5 ms, not 20 ms: the repair ledger de-duplicates per (step, slot),
    // so holding a hole back only stalled delivery while the control plane kept running.
    Assert.False(tracker.TryRange(5_000_099L, &span))
    Assert.True(tracker.TryRange(5_000_100L, &span))
    Assert.Equal(4, span)
    Assert.True(tracker.Advance(2UL, 5_000_100L))
    Assert.False(tracker.TryRange(10_000_099L, &span))
    Assert.True(tracker.TryRange(10_000_100L, &span))
    Assert.Equal(2, span)
    Assert.True(tracker.Advance(4UL, 10_000_100L))
    Assert.False(tracker.TryRange(80_000_000L, &span))

[<Fact>]
let ``unauthorized and overflowing observations do not move the frontier`` () =
    let tracker = WindowRxGapTracker()
    Assert.False(tracker.ObserveSealed(8UL, 8UL, 1L))
    Assert.False(tracker.ObserveSealed(UInt64.MaxValue, UInt64.MaxValue, 1L))
    Assert.Equal(0UL, tracker.SeenEnd)
    Assert.False(tracker.Advance(1UL, 1L))
    Assert.True(tracker.ObserveSealed(65UL, 100UL, 1L))
    let mutable span = 0
    Assert.True(tracker.TryRange(1L, &span))
    // A 66-step hole names up to the 32-step cap; the old 4-step cap held single-flow
    // repair throughput to ~37 Mbit/s no matter what the RTT was.
    Assert.Equal(32, span)
    Assert.False(tracker.Advance(1UL, 0L))
    Assert.Equal(0UL, tracker.Frontier)

[<Fact>]
let ``a decoder frontier that steps back keeps the hole reportable`` () =
    let tracker = WindowRxGapTracker()
    let mutable span = 0
    Assert.True(tracker.ObserveSealed(9UL, 16UL, 1L))
    // The decoder reached step 8 inside a block, then lost a slot and fell back to its
    // block start. The mirror must follow, otherwise the hole below it is never asked
    // for: rx_ack == rx_base stalled for seconds on a live run with an empty erasure
    // window and no pending decoder rows.
    Assert.True(tracker.Advance(8UL, 2L))
    Assert.Equal(8UL, tracker.Frontier)
    Assert.True(tracker.Advance(4UL, 3L))
    Assert.Equal(4UL, tracker.Frontier)
    // The steps from 4 to 8 are now what blocks delivery, so they must be reportable.
    // The 5 ms debounce started when the frontier first moved (nowNs 2); it must not
    // restart on the retreat, or the retreating block would pay the debounce twice.
    Assert.True(tracker.TryRange(5_000_003L, &span))
    Assert.Equal(6, span)
    Assert.True(tracker.Advance(10UL, 5_000_004L))
    Assert.Equal(10UL, tracker.Frontier)
    Assert.False(tracker.TryRange(5_000_005L, &span))
    Assert.Equal(6, span)
