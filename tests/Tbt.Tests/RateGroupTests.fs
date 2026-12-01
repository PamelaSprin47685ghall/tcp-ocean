module Tbt.Tests.RateGroupTests

open Xunit
open Tbt.Carrier
open Tbt.Contracts

type private Clock() =
    member val Now = 1_000_000_000L with get, set
    interface IClock with
        member clock.NowNs() = clock.Now
        member clock.FreshNs() = clock.Now

type private Member(rtt: int64) =
    member val Inflight = 0 with get, set
    member val Delivered = 0L with get, set
    member val Copies = 0L with get, set
    member val LastDelivered = 0L with get, set
    /// Own capacity BDP, 0 = no estimate (the group ignores it unless the experiment is on).
    member val Bdp = 0L with get, set
    interface IRateMember with
        member m.Inflight = m.Inflight
        member m.Delivered = m.Delivered
        member m.CopyEstimate = m.Copies
        member _.MinRttNs = rtt
        member m.LastDeliveredNs = m.LastDelivered
        member m.BdpBytes = m.Bdp

/// Supply measured rounds to the real controller; this is not a link simulation.
type private Rounds(rateMbit: float, rttMs: int, paths: int) =
    let clock = Clock()
    let rtt = int64 rttMs * 1_000_000L
    let period = max rtt 5_000_000L
    let group = RateGroup(clock)
    let members = Array.init paths (fun _ -> Member(rtt))
    let rate = rateMbit / 8000.0
    do for m in members do group.Add m

    member _.Group = group
    member _.Rate = rate
    member _.Bdp = int (rate * float rtt)
    member _.RoundBytes = int (rate * float period)

    /// One sample interval. backlog: the session had a bulk queue during it (a loaded
    /// sender), as SessionCarrier reports once per write round through the paths.
    member _.StepWith(sent: int, delivered: int, inflight: int, backlog: bool) =
        clock.Now <- clock.Now + period
        if backlog then group.NoteBacklog()
        if sent > 0 then group.OnSent sent
        for i in 0 .. paths - 1 do
            let part value = value / paths + (if i < value % paths then 1 else 0)
            let arrived = part delivered
            members.[i].Delivered <- members.[i].Delivered + int64 arrived
            members.[i].Inflight <- part inflight
            if arrived > 0 then members.[i].LastDelivered <- clock.Now
        group.Service clock.Now

    member this.Step(sent: int, delivered: int, inflight: int) = this.StepWith(sent, delivered, inflight, false)

    /// A loaded round: a bulk sender with a queue keeps one BDP in flight.
    member this.Loaded() = this.StepWith(this.RoundBytes, this.RoundBytes, this.Bdp, true)

let private near expected actual =
    Assert.InRange(actual, expected * 0.999, expected * 1.001)

[<Fact>]
let ``cwnd is bounded before the conversion and never wraps negative`` () =
    // An ACK burst once gave 375 Mbit/s on a 200 Mbit/s link. With a long RTT the product
    // g * bw * minRtt overflowed Int32 and became a negative cwnd, and that path never sent
    // anything again. The bound must hold whatever the sample and the RTT are.
    let clock = Clock()
    let group = RateGroup(clock)
    let m = Member(1_000_000_000L)
    group.Add m
    for _ in 1 .. 4 do
        clock.Now <- clock.Now + 10_000_000L
        m.Delivered <- m.Delivered + 10_000_000_000L
        m.LastDelivered <- clock.Now
        group.Service clock.Now
    let c = group.Cwnd 1415
    Assert.True(c > 0, sprintf "cwnd %d (bw %f B/ns)" c group.Bandwidth)
    Assert.True(c <= 268_435_456 + 4 * 1415, sprintf "cwnd %d" c)

[<Fact>]
let ``a peer-window-limited round is not an app-limited round`` () =
    let rounds = Rounds(200.0, 40, 4)
    let group = rounds.Group
    for _ in 1 .. 4 do rounds.Loaded()
    Assert.Equal("drain", group.Phase)
    // The peer window holds the sender for six rounds. The sender had data, so every one of
    // them is a real sample; read as app-limited, three of them restarted startup and made
    // a loaded group sprint again on a link whose capacity it had already measured.
    for _ in 1 .. 6 do
        group.NoteLimited()
        rounds.StepWith(rounds.RoundBytes, rounds.RoundBytes / 2, rounds.Bdp, true)
    Assert.False(group.InStartup, group.Describe())
    Assert.Equal(0, group.AppLimitedRounds)

[<Fact>]
let ``AnyDeliveredSince reads the cached snapshot instead of walking every path`` () =
    let clock = Clock()
    let group = RateGroup(clock)
    let a = Member(10_000_000L)
    let b = Member(10_000_000L)
    group.Add a
    group.Add b
    a.LastDelivered <- clock.Now
    group.Service clock.Now
    Assert.True(group.AnyDeliveredSince(clock.Now - 1_000_000L))
    Assert.False(group.AnyDeliveredSince(clock.Now + 1_000_000L))
    // A demotion check asks this for every path on every tick; the answer must not need a
    // rescan within the same microsecond-scale window.
    Assert.False(group.AnyDeliveredSince(clock.Now + 2_000_000L))

[<Fact>]
let ``a second Service at the same instant does not close a second sample`` () =
    // The loop asks WaitUs/WaitMs (which may run Service to see whether the pacer allows a
    // frame) and then services the group again for the same round. One round = one sample:
    // a second sample at the same `now` would advance the 8-phase cycle twice and halve the
    // measured rate (delivered did not change, the interval did).
    let clock = Clock()
    let group = RateGroup(clock)
    let m = Member(40_000_000L)
    group.Add m
    for _ in 1 .. 4 do
        clock.Now <- clock.Now + 40_000_000L
        m.Delivered <- m.Delivered + 5_000_000L
        m.Inflight <- 1_000_000
        m.LastDelivered <- clock.Now
        group.NoteBacklog()
        group.OnSent 5_000_000
        group.Service clock.Now
    let rounds = group.DeliveryRounds
    let bw = group.Bandwidth
    let phase = group.Phase
    // Same instant, twice: nothing may move.
    group.Service clock.Now
    group.Service clock.Now
    Assert.Equal(rounds, group.DeliveryRounds)
    Assert.Equal(bw, group.Bandwidth)
    Assert.Equal(phase, group.Phase)
    // A later instant is a real round again.
    clock.Now <- clock.Now + 40_000_000L
    m.Delivered <- m.Delivered + 5_000_000L
    m.LastDelivered <- clock.Now
    group.OnSent 5_000_000
    group.Service clock.Now
    Assert.Equal(rounds + 1L, group.DeliveryRounds)

[<Fact>]
let ``startup ends in three rounds while the estimate rises below the 1.25x plateau threshold`` () =
    // roundTarget is recomputed with the live (10-tap max filter) estimate. While the
    // measured bandwidth rises modestly (< 1.25x per round) on a loaded pipe, startup must
    // still detect the plateau and terminate in three full rounds instead of staying at
    // gain 2.885 forever.
    let clock = Clock()
    let group = RateGroup(clock)
    let rtt = 40_000_000L
    let m = Member(rtt)
    group.Add m
    let mutable rate = 1_000_000.0 // B/s
    for _ in 1 .. 10 do
        clock.Now <- clock.Now + rtt
        // Modest growth (< 1.25x) so the max filter keeps edging up on a loaded pipe.
        rate <- rate * 1.05
        let delivered = int (rate * float rtt / 1_000_000_000.0)
        m.Delivered <- m.Delivered + int64 delivered
        m.Inflight <- delivered
        m.LastDelivered <- clock.Now
        group.NoteBacklog()
        group.NoteLimited()
        group.OnSent delivered
        group.Service clock.Now
    Assert.False(group.InStartup, group.Describe())
    Assert.True(group.FullPipeRounds >= 3, group.Describe())

[<Theory>]
[<InlineData(20.0, 40, 1)>]
[<InlineData(200.0, 40, 4)>]
[<InlineData(32.0, 400, 8)>]
[<InlineData(256.0, 400, 64)>]
let ``zero traffic idle breaks the previous full-pipe count`` rateMbit rttMs paths =
    let rounds = Rounds(rateMbit, rttMs, paths)
    let group = rounds.Group
    // First sample establishes the rate. Two more loaded samples do not grow it.
    for _ in 1 .. 3 do rounds.Loaded()
    Assert.True(group.InStartup)
    Assert.Equal(2, group.FullPipeRounds)
    // Unlike a low-rate echo, this interval has no sends, arrivals, or in-flight bytes.
    for _ in 1 .. 4 do rounds.Step(0, 0, 0)
    near rounds.Rate group.Bandwidth
    Assert.Equal(0, group.FullPipeRounds)
    Assert.Equal(0.0, group.Goodput)
    Assert.Equal(0.0, group.CopyRate)
    Assert.Equal(0.0, group.LastSampleRate)
    Assert.Equal(0.0, group.LastSendRate)
    // Three new loaded samples are required. No TryTake refusal is needed.
    for _ in 1 .. 2 do
        rounds.Loaded()
        Assert.True(group.InStartup, group.Describe())
    rounds.Loaded()
    Assert.False(group.InStartup, group.Describe())
    Assert.Equal("drain", group.Phase)
    near (rounds.Rate / 2.885) group.PacingRate

[<Theory>]
[<InlineData(20.0, 40, 1)>]
[<InlineData(200.0, 40, 4)>]
[<InlineData(256.0, 400, 64)>]
let ``a delivery outage retains bandwidth and does not reset loaded rounds`` rateMbit rttMs paths =
    let rounds = Rounds(rateMbit, rttMs, paths)
    let group = rounds.Group
    for _ in 1 .. 3 do rounds.Loaded()
    for _ in 1 .. 12 do rounds.Step(0, 0, rounds.Bdp)
    // An outstanding pipe with no ACK is not an idle application. Loss must not
    // reset the count on each missed round and keep startup running forever.
    near rounds.Rate group.Bandwidth
    Assert.Equal(2, group.FullPipeRounds)
    rounds.Loaded()
    Assert.Equal("drain", group.Phase)

[<Theory>]
[<InlineData(16.0, 8)>]
[<InlineData(36.0, 8)>]
[<InlineData(64.0, 64)>]
[<InlineData(99.0, 64)>]
let ``idle keeps the full startup gain and can sample a larger pipe`` residualMbit paths =
    let rounds = Rounds(residualMbit, 400, paths)
    let group = rounds.Group
    for _ in 1 .. 3 do rounds.Loaded()
    let cwndBeforeIdle = group.Cwnd 1415
    let pacingBeforeIdle = group.PacingRate
    for _ in 1 .. 4 do rounds.Step(0, 0, 0)
    // Both slow and fast echo residuals keep the existing gain immediately.
    // There is no extra round at a gain of one before probing a larger pipe.
    near (rounds.Rate * 2.885) group.PacingRate
    Assert.Equal(cwndBeforeIdle, group.Cwnd 1415)
    Assert.Equal(pacingBeforeIdle, group.PacingRate)
    let larger = rounds.RoundBytes * 2
    rounds.StepWith(larger, larger, rounds.Bdp * 2, true)
    near (rounds.Rate * 2.0) group.Bandwidth
    Assert.True(group.InStartup, group.Describe())
    Assert.Equal(0, group.FullPipeRounds)

[<Theory>]
[<InlineData(20.0, 200.0)>]
[<InlineData(80.0, 8.0)>]
let ``a true idle and restart keep asymmetric direction estimates separate`` upMbit downMbit =
    let up = Rounds(upMbit, 40, 4)
    let down = Rounds(downMbit, 40, 4)
    for _ in 1 .. 3 do
        up.Loaded()
        down.Loaded()
    for _ in 1 .. 4 do up.Step(0, 0, 0)
    // Only the uplink has a fully idle round; downlink evidence stays intact.
    Assert.Equal(0, up.Group.FullPipeRounds)
    Assert.Equal(2, down.Group.FullPipeRounds)
    down.Loaded()
    Assert.Equal("drain", down.Group.Phase)
    up.Loaded()
    Assert.Equal("startup", up.Group.Phase)
    near up.Rate up.Group.Bandwidth
    near down.Rate down.Group.Bandwidth
    // A capacity increase in the uplink must not change the downlink estimate.
    up.StepWith(up.RoundBytes * 2, up.RoundBytes * 2, up.Bdp * 2, true)
    near (up.Rate * 2.0) up.Group.Bandwidth
    near down.Rate down.Group.Bandwidth

[<Theory>]
[<InlineData(32.0, 400, 8)>]
[<InlineData(256.0, 400, 64)>]
[<InlineData(200.0, 40, 4)>]
let ``a handshake trickle with no backlog does not end startup`` pipeMbit rttMs paths =
    // A new session: JOINs and control frames give a tiny rate sample and keep a few kB
    // in flight, which is above one BDP of that tiny estimate. Nothing is queued.
    let trickle = Rounds(0.2, rttMs, paths)
    let group = trickle.Group
    for _ in 1 .. 10 do trickle.Step(trickle.RoundBytes, trickle.RoundBytes, trickle.Bdp * 2)
    Assert.True(group.InStartup, group.Describe())
    Assert.Equal(0, group.FullPipeRounds)
    // The first bulk then grows at the startup gain from that estimate.
    let mutable rate = trickle.Rate
    let period = float (max (int64 rttMs * 1_000_000L) 5_000_000L)
    let cap = pipeMbit / 8000.0
    while rate < cap do
        rate <- min cap (rate * 2.885)
        let bytes = int (rate * period)
        trickle.StepWith(bytes, bytes, int (rate * float rttMs * 1_000_000.0), true)
        Assert.True(group.InStartup, group.Describe())
    near cap group.Bandwidth

[<Theory>]
[<InlineData(16.0, 400, 8)>]
[<InlineData(36.0, 400, 8)>]
[<InlineData(64.0, 400, 64)>]
[<InlineData(20.0, 40, 4)>]
let ``a delivery stall in startup is one round, not three`` residualMbit rttMs paths =
    let rounds = Rounds(residualMbit, rttMs, paths)
    let group = rounds.Group
    rounds.Loaded()
    // A hole on one path holds delivery for several sample intervals while the backlog
    // keeps 2.885 BDP in flight. Time passes, but less than one BDP is delivered, so no
    // delivery round ends and none counts as full.
    let trickle = rounds.RoundBytes / 100
    for _ in 1 .. 6 do
        rounds.StepWith(trickle, trickle, int (2.885 * float rounds.Bdp), true)
        Assert.True(group.InStartup, group.Describe())
    Assert.Equal(0, group.FullPipeRounds)
    // Delivery resumes at a larger rate: still startup, and the estimate grows.
    let larger = rounds.RoundBytes * 2
    rounds.StepWith(larger, larger, rounds.Bdp * 2, true)
    Assert.True(group.InStartup, group.Describe())
    near (rounds.Rate * 2.0) group.Bandwidth
    Assert.Equal(0, group.FullPipeRounds)

[<Theory>]
[<InlineData(200.0, 40, 4)>]
[<InlineData(32.0, 400, 8)>]
[<InlineData(256.0, 400, 64)>]
let ``a backlogged pipe ends startup without a TryTake refusal`` rateMbit rttMs paths =
    // 20/200 5 %: the coding window or the peer window holds the sender, the pacer never
    // refuses, inflight sits between 1 and 2.885 BDP. That is a full pipe (2bc2968).
    let rounds = Rounds(rateMbit, rttMs, paths)
    let group = rounds.Group
    let inflight = int (1.6 * float rounds.Bdp)
    for _ in 1 .. 3 do
        rounds.StepWith(rounds.RoundBytes, rounds.RoundBytes, inflight, true)
        Assert.True(group.InStartup, group.Describe())
    rounds.StepWith(rounds.RoundBytes, rounds.RoundBytes, inflight, true)
    Assert.Equal("drain", group.Phase)
    near rounds.Rate group.Bandwidth

[<Theory>]
[<InlineData(20.0, 200.0)>]
[<InlineData(80.0, 8.0)>]
let ``a trickle on one direction does not end startup or move the other direction`` upMbit downMbit =
    let up = Rounds(upMbit, 400, 8)
    let down = Rounds(downMbit, 400, 8)
    // Uplink only carries ACK-sized traffic with no backlog; downlink is loaded.
    up.Loaded()
    for _ in 1 .. 4 do
        up.Step(up.RoundBytes / 50, up.RoundBytes / 50, up.Bdp)
        down.Loaded()
    Assert.True(up.Group.InStartup, up.Group.Describe())
    Assert.Equal("drain", down.Group.Phase)
    near up.Rate up.Group.Bandwidth
    near down.Rate down.Group.Bandwidth

/// A one-bottleneck link fed by the real controller: frames leave at the group's pace and
/// cwnd, queue at a bottleneck of capacity bytes/ns, and are ACKed one RTT after they leave
/// it. Before the bulk, `trickle` frames per RTT (ACK-only feedback) seed the estimate.
/// perAck: the paths report each delivered frame to the group (TunPath does). Returns the
/// time from bulk start until 100 ms of delivery reach 90 % of capacity, in ms.
let private rampMs (capacityMbit: float) (rttMs: int) (trickle: int) (perAck: bool) =
    let clock = Clock()
    let rtt = int64 rttMs * 1_000_000L
    let g = RateGroup(clock)
    let m = Member(rtt)
    g.Add m
    let cap = capacityMbit / 8000.0
    let L = 1344
    let flight = System.Collections.Generic.Queue<struct (int64 * int64 * int64 * int64 * int64)>()
    let mutable linkFree = 0L
    let send () =
        if g.Inflight = 0 && flight.Count = 0 then g.OnSendStart clock.Now
        let depart = max clock.Now linkFree + int64 (float L / cap)
        linkFree <- depart
        flight.Enqueue(struct (depart + rtt, g.DeliveredBytes, g.DeliveredNs, g.FirstSentNs, clock.Now))
        g.OnSent L
        m.Inflight <- m.Inflight + L
    let deliver () =
        let mutable n = 0
        while flight.Count > 0 && (let struct (at, _, _, _, _) = flight.Peek() in at <= clock.Now) do
            let struct (_, d, dn, fs, sn) = flight.Dequeue()
            m.Delivered <- m.Delivered + int64 L
            m.Inflight <- m.Inflight - L
            m.LastDelivered <- clock.Now
            if perAck then g.OnDelivered(L, d, dn, fs, sn, clock.Now)
            n <- n + L
        n
    // Feedback-only phase: a few frames per RTT for 4 s.
    for t in 1 .. 4000 do
        clock.Now <- clock.Now + 1_000_000L
        deliver () |> ignore
        if t % rttMs < trickle then send ()
        g.Service clock.Now
    let window = Array.zeroCreate<int> 100
    let mutable sum = 0
    let mutable result = -1
    let mutable t = 0
    while result < 0 && t < 20_000 do
        t <- t + 1
        clock.Now <- clock.Now + 1_000_000L
        let n = deliver ()
        sum <- sum + n - window.[t % 100]
        window.[t % 100] <- n
        g.NoteBacklog()
        while g.TryTake(L, true) do send ()
        g.Service clock.Now
        if t >= 100 && float sum >= 0.9 * cap * 100_000_000.0 then result <- t
        if System.Environment.GetEnvironmentVariable "RAMP_TRACE" = "1" && t % 100 = 0 then
            printfn "  t=%d perAck=%b win=%.1f Mbit %s" t perAck (float sum * 8.0 / 100_000.0) (g.Describe())
    result

[<Theory>]
[<InlineData(145.0, 400, 112)>]
[<InlineData(145.0, 400, 60)>]
[<InlineData(145.0, 400, 8)>]
[<InlineData(32.0, 400, 60)>]
[<InlineData(200.0, 40, 1)>]
let ``after an ACK-only direction, per-ACK samples fill the pipe sooner than interval samples`` capMbit rttMs trickle =
    let fast = rampMs capMbit rttMs trickle true
    let slow = rampMs capMbit rttMs trickle false
    printfn "ramp %g Mbit %d ms trickle %d: per-ACK %d ms, interval only %d ms" capMbit rttMs trickle fast slow
    Assert.True(fast > 0 && slow > 0)
    // The interval sampler applies a rate one sample late; per-ACK samples (BBR) at once.
    Assert.True(float fast <= 0.9 * float slow, sprintf "per-ACK %d ms vs interval %d ms" fast slow)

// ---------------------------------------------------------------------------------------------
// --rate-group-bdp-exp: an experimental, off-by-default cap. When on, the group holds the sum
// of the members' own capacity BDPs instead of only the shared min-RTT product. When off, the
// cap is byte-exact the old product. Each expected value is derived from the group's own
// reported Bandwidth / MinRttNs / phase, not from a predicted sample, so the assertion pins the
// max(base, sum) relationship rather than a number that would drift with the rate filter.
// ---------------------------------------------------------------------------------------------

/// The gain Cwnd uses for the current phase: startup is 2.885, every steady phase is 1.25.
let private startupGain (group: RateGroup) = if group.InStartup then 2.885 else 1.25

/// Feed `samples` rounds of `delivered` bytes from every member listed, so the group's rate and
/// min RTT are established and it stays in startup (no backlog/limited flag, so no full pipe).
let private prime (clock: Clock) (group: RateGroup) (members: Member list) (delivered: int) (samples: int) =
    for _ in 1 .. samples do
        clock.Now <- clock.Now + 40_000_000L
        for m in members do
            m.Delivered <- m.Delivered + int64 delivered
            m.LastDelivered <- clock.Now
        group.OnSent (delivered * members.Length)
        group.Service clock.Now

[<Fact>]
let ``the experiment raises the cap to the sum of the members' own BDPs`` () =
    let L = 1415
    let clock = Clock()
    let group = RateGroup(clock, rateGroupBdpExp = true)
    let fast = Member(40_000_000L)   // the group's min RTT
    let slow = Member(400_000_000L)  // long RTT, but its own capacity estimate
    slow.Bdp <- 40_000_000L          // 40 MB of its own capacity
    group.Add fast
    group.Add slow
    prime clock group [ fast; slow ] 5_000_000 4
    let g = startupGain group
    let baseTerm = g * group.Bandwidth * float group.MinRttNs
    let sumTerm = g * float slow.Bdp
    // The estimate path must actually dominate; otherwise this only re-tests the product.
    Assert.True(sumTerm > baseTerm, sprintf "sum %.0f vs base %.0f" sumTerm baseTerm)
    let expected = sumTerm + 4.0 * float L
    Assert.InRange(float (group.Cwnd L), expected * 0.999, expected * 1.001)

[<Fact>]
let ``with the experiment off a member BDP never moves the cap`` () =
    let L = 1415
    // A real estimate on the member must not change the cap while the experiment is off:
    // two groups with identical inputs, one member reporting 40 MB of capacity and one 0,
    // must produce the exact same integer cwnd.
    let clockBdp = Clock()
    let withBdp = RateGroup(clockBdp)        // default: off
    let mBdp = Member(40_000_000L)
    mBdp.Bdp <- 40_000_000L
    withBdp.Add mBdp
    prime clockBdp withBdp [ mBdp ] 5_000_000 4

    let clockZero = Clock()
    let withoutBdp = RateGroup(clockZero)    // default: off
    let mZero = Member(40_000_000L)          // same RTT, Bdp stays 0
    withoutBdp.Add mZero
    prime clockZero withoutBdp [ mZero ] 5_000_000 4

    Assert.Equal(withoutBdp.Cwnd L, withBdp.Cwnd L)
    // And it is the plain product, not the sum: the off group ignores the 40 MB estimate.
    Assert.Equal(int (startupGain withBdp * withBdp.Bandwidth * float withBdp.MinRttNs) + 4 * L, withBdp.Cwnd L)

[<Fact>]
let ``with the experiment on but no member estimate the cap is the plain product`` () =
    let L = 1415
    // Experiment on, but no member reports an estimate: cachedBdpSum stays 0, so the cap is
    // the plain product, byte-for-byte the same as the experiment off with the same inputs.
    let clockOn = Clock()
    let on = RateGroup(clockOn, rateGroupBdpExp = true)
    let mOn = Member(40_000_000L)            // Bdp stays 0
    on.Add mOn
    prime clockOn on [ mOn ] 5_000_000 4

    let clockOff = Clock()
    let off = RateGroup(clockOff)            // default: off
    let mOff = Member(40_000_000L)
    off.Add mOff
    prime clockOff off [ mOff ] 5_000_000 4

    Assert.Equal(off.Cwnd L, on.Cwnd L)
    // The plain product, exactly: int(raw) + 4 frames, no sum term.
    Assert.Equal(int (startupGain on * on.Bandwidth * float on.MinRttNs) + 4 * L, on.Cwnd L)

[<Fact>]
let ``a stalled member with no estimate does not inflate the cap`` () =
    let L = 1415
    let clock = Clock()
    let group = RateGroup(clock, rateGroupBdpExp = true)
    let live = Member(40_000_000L)
    let stalled = Member(400_000_000L) // long RTT, Bdp stays 0, delivers nothing
    live.Bdp <- 40_000_000L
    group.Add live
    group.Add stalled
    prime clock group [ live ] 5_000_000 4   // only the live path advances
    // The stalled path's 400 ms RTT must never become the group min RTT in the product.
    Assert.Equal(40_000_000L, group.MinRttNs)
    let g = startupGain group
    let baseTerm = g * group.Bandwidth * float group.MinRttNs
    let sumTerm = g * float live.Bdp
    Assert.True(sumTerm > baseTerm, sprintf "sum %.0f vs base %.0f" sumTerm baseTerm)
    let expected = sumTerm + 4.0 * float L
    Assert.InRange(float (group.Cwnd L), expected * 0.999, expected * 1.001)

[<Fact>]
let ``a backwards clock jump never drives the experimental cap negative or past the clamp`` () =
    let L = 1415
    let clock = Clock()
    let group = RateGroup(clock, rateGroupBdpExp = true)
    let m = Member(40_000_000L)
    m.Bdp <- 40_000_000L
    group.Add m
    prime clock group [ m ] 5_000_000 4
    let before = group.Cwnd L
    // A 5 s backwards jump makes every age negative. Cwnd reads cached terms only, so the cap
    // must stay exactly what it was, inside [4 fl, clamp + 4 fl] and never negative.
    clock.Now <- clock.Now - 5_000_000_000L
    let after = group.Cwnd L
    Assert.True(after >= 4 * L, sprintf "cwnd %d" after)
    Assert.True(after <= 268_435_456 + 4 * L, sprintf "cwnd %d" after)
    Assert.Equal(before, after)

// ---------------------------------------------------------------------------------------------
// Freshness contract for the experiment's per-path BDP accumulation. These pin the two pure
// functions SessionCarrier.rebuildRanking calls to fill pathBdpSum (the bdpOf closure that
// feeds SessionRateMember.BdpBytes):
//   SessionCarrierInternals.freshBdpSumFromSnap : nowNs -> windowNs -> struct(uint16 * PathHealth)[] -> int64
//     sums deliveryRate*minRttUs/1e6 over samples with a positive rate and min RTT whose age
//     (now - SampledNs) is in [0, window]; a stale, future, invalid or zero sample adds nothing.
//   SessionCarrierInternals.freshnessWindowNs : pathCount -> int64
//     the freshness window = 2 x ceil(n/batch) x 50 ms, batch = if n<=128 then n else max 64 (n/3).
// The window must cover the full refresh cycle: per-path timestamps are recorded when the
// health sample is taken, and a batched refresh (256 paths over several ticks) means a path
// not yet re-read this tick still carries a fresh-enough sample.
// ---------------------------------------------------------------------------------------------

/// A fresh, valid health sample with positive rate and min RTT; the age is set by the caller.
let private fresh (sampledNs: int64) (rate: int64) (rttUs: uint32) =
    { PathHealth.unknown with
        SampledNs = sampledNs
        DeliveryRate = rate
        MinRttUs = rttUs
        Valid = true
        RateValid = true }

[<Fact>]
let ``fresh BDP sum includes only fresh, valid, positive samples`` () =
    let now = 1_000_000_000L
    let window = 100_000_000L
    let rate = 1_000_000L   // B/s
    let rttUs = 40_000u
    let snap =
        [| struct (1us, fresh (now - 10_000_000L) rate rttUs)                        // fresh -> 1e6*4e4/1e6 = 40_000 B
           struct (2us, fresh (now - 200_000_000L) rate rttUs)                       // older than the window
           struct (3us, fresh (now + 5_000_000L) rate rttUs)                         // future: negative age
           struct (4us, fresh (now - 10_000_000L) 0L rttUs)                          // no delivery rate
           struct (5us, fresh (now - 10_000_000L) rate 0u)                           // no min RTT
           struct (6us, { fresh (now - 10_000_000L) rate rttUs with Valid = false }) |] // invalid sample
    Assert.Equal(40_000L, SessionCarrierInternals.freshBdpSumFromSnap now window snap)

[<Fact>]
let ``fresh BDP sum admits the exact sample instant and drops one nanosecond past the window`` () =
    let now = 1_000_000_000L
    let exact = [| struct (1us, fresh now 1_000_000L 40_000u) |]
    Assert.Equal(40_000L, SessionCarrierInternals.freshBdpSumFromSnap now 0L exact)
    let past = [| struct (1us, fresh (now - 100_000_001L) 1_000_000L 40_000u) |]
    Assert.Equal(0L, SessionCarrierInternals.freshBdpSumFromSnap now 100_000_000L past)

[<Fact>]
let ``freshness window covers a full refresh cycle and grows with the path count`` () =
    let w128 = SessionCarrierInternals.freshnessWindowNs 128
    let w129 = SessionCarrierInternals.freshnessWindowNs 129
    let w256 = SessionCarrierInternals.freshnessWindowNs 256
    // n <= 128 refreshes in a single 50 ms tick: 2 x 50 ms.
    Assert.Equal(100_000_000L, w128)
    // A larger set refreshes in batches; the window must cover at least one full cycle.
    Assert.True(w129 >= 100_000_000L, sprintf "w129 %d" w129)
    Assert.True(w256 > w128, sprintf "w256 %d vs w128 %d" w256 w128)
    Assert.True(w256 >= 300_000_000L, sprintf "w256 %d" w256)

/// The widen observer reads a closed sample's sequence and whether it was informed.
/// A backlogged, un-limited delivery round is informed; an outage sample is not.
/// `RateGroup.Add` already calls `restartSample`, so the first `Service` closes a sample;
/// no extra priming round exists. Exactly one sample closes per round (the lastServiceNs guard).
[<Fact>]
let ``closed backlogged sample bumps the sequence and is informed`` () =
    let r = Rounds(200.0, 20, 1)
    Assert.Equal(0L, r.Group.SampleSeq)
    r.Loaded() // one sample: a backlogged, un-limited delivery round
    Assert.Equal(1L, r.Group.SampleSeq)
    Assert.True(r.Group.LastSampleInformed)

[<Fact>]
let ``an outage sample closes uninformed`` () =
    let r = Rounds(200.0, 20, 1)
    r.Loaded() // one informed sample
    Assert.Equal(1L, r.Group.SampleSeq)
    Assert.True(r.Group.LastSampleInformed)
    // No delivery and no send: the sample closes as an outage, not a rate.
    r.Step(0, 0, 0)
    Assert.Equal(2L, r.Group.SampleSeq)
    Assert.False(r.Group.LastSampleInformed)

/// The widen observer must stay alive on the exact scenario its guard exists for: a paced
/// shared bottleneck. On a saturated link the pacer refuses every bulk send, so `limited` is
/// set on every round; `backlogged` is also set because there is a real queue. `informed` is
/// gated on `backlogged` alone, so those rounds are informed and the observer accumulates a
/// baseline instead of stalling in AccumulatingPre forever.
[<Fact>]
let ``a pacer-limited backlogged round is informed`` () =
    let r = Rounds(200.0, 20, 1)
    r.Loaded() // one informed, un-limited sample
    // Six saturated rounds in a row, the pacer holding each: every one must be informed.
    for _ in 1 .. 6 do
        let seq = r.Group.SampleSeq
        r.Group.NoteLimited()
        r.StepWith(r.RoundBytes, r.RoundBytes, r.Bdp, true)
        Assert.Equal(seq + 1L, r.Group.SampleSeq)
        Assert.True(r.Group.LastSampleInformed, r.Group.Describe())

/// The other half: a gate held the sender but there is no bulk queue (a post-burst 2 ms pacer
/// hit, a control trickle). That round says nothing about the pipe and must stay uninformed
/// even though `limited` is set — so the gate is `backlogged`, not `not limited`.
[<Fact>]
let ``a limited round with no backlog stays uninformed`` () =
    let r = Rounds(200.0, 20, 1)
    r.Loaded()
    let seq = r.Group.SampleSeq
    r.Group.NoteLimited()
    r.StepWith(r.RoundBytes, r.RoundBytes, r.Bdp, false) // backlog not noted
    Assert.Equal(seq + 1L, r.Group.SampleSeq)
    Assert.False(r.Group.LastSampleInformed, r.Group.Describe())

/// A group whose rate is established by delivery alone: four 40 ms rounds each deliver
/// 1 MB, so the estimate settles at 200 Mbit with no send-side bookkeeping and the pacer
/// buckets start from zero debt.
let private pacedGroup () =
    let clock = Clock()
    let group = RateGroup(clock)
    let m = Member(40_000_000L)
    group.Add m
    for _ in 1 .. 4 do
        clock.Now <- clock.Now + 40_000_000L
        m.Delivered <- m.Delivered + 1_000_000L
        m.LastDelivered <- clock.Now
        group.Service clock.Now
    clock, group

/// The whole point of the urgent allowance: at the instant a bulk sender is refused because
/// the shared bucket is empty, an interactive frame still goes. Without it a paced shared
/// bottleneck turns one ping into a queueing delay behind an entire bulk backlog.
[<Fact>]
let ``an interactive frame goes while the shared bucket refuses bulk`` () =
    let _, group = pacedGroup ()
    let l = 1415
    Assert.True(group.PacingRate > 0.0, "the group must have a rate before the gate can be judged")
    // The first call refills (the group sat idle for a whole sample), so both buckets reach
    // their ceilings: the shared one at the same 2 ms burst budget the allowance uses.
    Assert.True(group.TryTakeUrgent(l, l), group.Describe())
    let depth = group.UrgentReserve
    Assert.True(depth > float l, "the allowance must hold more than one frame: " + group.Describe())
    // Drain the shared bucket to exactly -1 (its ceiling is the same burst budget): bulk is
    // now refused, interaction is not.
    group.OnSent (int depth + 1)
    Assert.False(group.TryTake(l, false), "a negative shared bucket must refuse bulk")
    Assert.True(group.TryTakeUrgent(l, l), "interaction must survive a bulk-empty bucket: " + group.Describe())

/// The allowance is a bound, not a licence: one interactive burst may overdraw the shared
/// bucket by at most one urgent reserve, and no further. The clock is frozen for the burst,
/// so what admits each frame is the overdraft alone, never a refill.
[<Fact>]
let ``an interactive burst overdraws the shared bucket only to the urgent reserve`` () =
    let clock, group = pacedGroup ()
    let l = 1415
    Assert.True(group.PacingRate > 0.0, "the group must have a rate before the gate can be judged")
    let wire0 = group.WireSentBytes
    let repair0 = group.RepairBytes
    let mutable admitted = 0
    while group.TryTakeUrgent(l, l) do
        group.OnUrgent l
        admitted <- admitted + 1
        Assert.True(admitted < 4096, "the urgent allowance must bound the burst: " + group.Describe())
    Assert.True(admitted > 0, "a full allowance admits at least one interactive frame")
    // Set by the first Refill above and unchanged while the clock is frozen.
    let reserve = group.UrgentReserve
    let sent = int64 admitted * int64 l
    Assert.True(sent <= int64 reserve,
                sprintf "urgent sent %d bytes, above its reserve %f" sent reserve)
    Assert.True(sent > int64 reserve - int64 l,
                sprintf "urgent sent only %d bytes of a %f reserve: the bound barely bit" sent reserve)
    // An interactive frame is new unique payload: it feeds the wire-sent sample exactly like
    // OnSent and never the repair counters, so the delivery-rate estimate keeps its meaning.
    Assert.Equal(wire0 + sent, group.WireSentBytes)
    Assert.Equal(repair0, group.RepairBytes)
    // And the allowance comes back: one reserve interval of clock restores interaction.
    clock.Now <- clock.Now + 10_000_000L
    Assert.True(group.TryTakeUrgent(l, l), "the urgent allowance must refill: " + group.Describe())
