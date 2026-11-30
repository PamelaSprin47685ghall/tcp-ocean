module Tbt.Tests.WindowRepairDispatchTests

open Xunit
open Tbt.Session

[<Fact>]
let ``cancel step withdraws an active candidate and lets the next step proceed`` () =
    let d = WindowRepairDispatch(16)
    Assert.True(d.TryRequest(1UL, 1us))
    Assert.True(d.TryRequest(2UL, 1us))
    let mutable step = 0UL
    let mutable slot = 0
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(1UL, step)
    Assert.Equal(0, slot)
    // The proof for step 1 arrives while that step is the active candidate.
    d.CancelStep 1UL
    Assert.Equal(1, d.Count)
    // Completion of a cancelled candidate must not keep step 1 alive.
    Assert.False(d.Complete false)
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(2UL, step)
    Assert.Equal(0, slot)
    Assert.True(d.Complete true)
    Assert.False(d.TryBegin(&step, &slot))
    // A repeated request for the active step must not leave `repeated` behind
    // after that step is withdrawn.
    Assert.True(d.TryRequest(3UL, 1us))
    Assert.True(d.TryRequest(4UL, 1us))
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(3UL, step)
    Assert.True(d.TryRequest(3UL, 1us))
    d.CancelStep 3UL
    Assert.False(d.Complete true)
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(4UL, step)
    Assert.Equal(0, slot)
    Assert.True(d.Complete true)
    Assert.Equal(0, d.Count)

[<Fact>]
let ``failed submission retains exactly the same repair candidate`` () =
    let d = WindowRepairDispatch(2)
    Assert.True(d.TryRequest(4UL, 0b1010us))
    let mutable step = 0UL
    let mutable slot = 0
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(4UL, step)
    Assert.Equal(1, slot)
    Assert.True(d.Complete false)
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(4UL, step)
    Assert.Equal(1, slot)
    Assert.True(d.Complete true)
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(3, slot)
    Assert.True(d.Complete true)
    Assert.False(d.TryBegin(&step, &slot))

[<Fact>]
let ``ack discards held obsolete repair and never moves backwards`` () =
    let d = WindowRepairDispatch(2)
    Assert.True(d.TryRequest(0UL, 1us))
    Assert.True(d.TryRequest(4UL, 2us))
    let mutable step = 0UL
    let mutable slot = 0
    Assert.True(d.TryBegin(&step, &slot))
    Assert.False(d.CanReleaseThrough 4UL)
    Assert.True(d.AdvanceAck 4UL)
    Assert.True(d.CanReleaseThrough 4UL)
    Assert.False(d.Complete true)
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(4UL, step)
    Assert.Equal(1, slot)
    Assert.False(d.AdvanceAck 3UL)

[<Fact>]
let ``repeated nack during a held submission keeps the repair pending`` () =
    let d = WindowRepairDispatch(2)
    Assert.True(d.TryRequest(4UL, 0b0010us))
    let mutable step = 0UL
    let mutable slot = 0
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(4UL, step)
    Assert.Equal(1, slot)
    // Same slot arrives again while this candidate is being submitted. A
    // successful submit must not consume the repeated request.
    Assert.True(d.TryRequest(4UL, 0b0010us))
    Assert.True(d.Complete(true, 100L, 50L))
    Assert.Equal(ValueSome 150L, d.NextDeadlineNs)
    Assert.True(d.TryRequest(4UL, 0b0010us))
    Assert.False(d.TryBegin(&step, &slot))
    d.PromoteDue 149L
    Assert.False(d.TryBegin(&step, &slot))
    d.PromoteDue 150L
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(4UL, step)
    Assert.Equal(1, slot)
    Assert.True(d.Complete true)
    Assert.False(d.TryBegin(&step, &slot))

[<Fact>]
let ``ack clears a held repair with a repeated nack`` () =
    let d = WindowRepairDispatch(2)
    Assert.True(d.TryRequest(4UL, 1us))
    let mutable step = 0UL
    let mutable slot = 0
    Assert.True(d.TryBegin(&step, &slot))
    Assert.True(d.TryRequest(4UL, 1us))
    Assert.True(d.AdvanceAck 8UL)
    Assert.False(d.Complete true)
    Assert.False(d.TryBegin(&step, &slot))

[<Fact>]
let ``capacity rejection can be retried after confirmed send`` () =
    let d = WindowRepairDispatch(1)
    Assert.True(d.TryRequest(0UL, 1us))
    Assert.False(d.TryRequest(4UL, 1us))
    let mutable step = 0UL
    let mutable slot = 0
    Assert.True(d.TryBegin(&step, &slot))
    Assert.True(d.Complete(true, 100L, 50L))
    Assert.False(d.TryRequest(4UL, 1us))
    d.RemoveKnown(0UL, 1us)
    Assert.Equal(ValueNone, d.NextDeadlineNs)
    Assert.True(d.TryRequest(4UL, 1us))
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(4UL, step)

[<Fact>]
let ``cooling slots yield to other slots and cancellation clears deadlines`` () =
    let d = WindowRepairDispatch(2)
    let mutable step = 0UL
    let mutable slot = -1
    Assert.True(d.TryRequest(4UL, 0b111us))
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(0, slot)
    Assert.True(d.Complete(true, 100L, 80L))
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(1, slot)
    Assert.True(d.Complete(false, 110L, 20L))
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(1, slot)
    Assert.True(d.Complete(true, 110L, 20L))
    Assert.Equal(ValueSome 130L, d.NextDeadlineNs)
    Assert.True(d.TryBegin(&step, &slot))
    Assert.Equal(2, slot)
    Assert.True(d.Complete(true, 120L, 50L))
    Assert.False(d.TryBegin(&step, &slot))
    d.RemoveKnown(4UL, 0b010us)
    Assert.Equal(ValueSome 170L, d.NextDeadlineNs)
    d.CancelStep 4UL
    Assert.Equal(0, d.TrackedCount)
    Assert.Equal(ValueNone, d.NextDeadlineNs)
    Assert.True(d.TryRequest(5UL, 1us))
    Assert.True(d.TryBegin(&step, &slot))
    Assert.True(d.Complete(true, 200L, 50L))
    Assert.True(d.AdvanceAck 6UL)
    Assert.Equal(ValueNone, d.NextDeadlineNs)
    Assert.Equal(0, d.TrackedCount)
