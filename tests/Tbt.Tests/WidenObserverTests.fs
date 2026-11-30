module Tbt.Tests.WidenObserverTests

open Xunit
open Tbt.Carrier

// 20 ms RTT -> window time = max(500 ms, 2*20 ms) = 500 ms.
let private rtt = 20_000_000L
// 125 ms per sample -> five samples span 500 ms, satisfying the window time.
let private step = 125_000_000L

/// Push one window of samples through the observer on a monotonic clock.
/// Returns the last sample's clock value and the next sequence number, so a
/// caller can chain a pre window into an OnWiden and then a post window.
let private drive (obs : WidenObserver) (startNow : int64) (seq0 : int64)
                  (values : float[]) (informed : bool) : int64 * int64 =
    let mutable now = startNow
    let mutable seq = seq0
    let last = values.Length - 1
    for i in 0 .. last do
        obs.OnSample(now, seq, values[i], informed, rtt)
        seq <- seq + 1L
        if i < last then now <- now + step
    (now, seq)

[<Fact>]
let ``median of five, three, even four, single and empty`` () =
    Assert.Equal(3.0, WidenObserver.MedianForTest [| 1.0; 2.0; 3.0; 4.0; 5.0 |])
    Assert.Equal(3.0, WidenObserver.MedianForTest [| 5.0; 1.0; 3.0 |])
    Assert.Equal(2.5, WidenObserver.MedianForTest [| 1.0; 2.0; 3.0; 4.0 |])
    Assert.Equal(7.0, WidenObserver.MedianForTest [| 7.0 |])
    Assert.Equal(0.0, WidenObserver.MedianForTest Array.empty<float>)

[<Fact>]
let ``a baseline at production goodput scale still freezes so a widen can be judged`` () =
    // 200 Mbit/s is 0.025 bytes per ns: the floor must not treat a real link as noise,
    // or the observer stays Inconclusive and the expansion gate never sees a verdict.
    let obs = WidenObserver(fun () -> 0L)
    let (n1, _) = drive obs 0L 0L [| for _ in 1 .. 5 -> 0.025 |] true
    obs.OnWiden(n1)
    Assert.Equal(1, obs.Widens)

[<Fact>]
let ``uninformed samples never enter a window`` () =
    let obs = WidenObserver(fun () -> 0L)
    drive obs 0L 0L [| 100.0; 100.0; 100.0; 100.0; 100.0 |] false |> ignore
    Assert.Equal(0, obs.PreSamples)
    Assert.True(obs.Evidence = WidenEvidence.Inconclusive)

[<Fact>]
let ``uninformed rounds advance a filled pre window so it can freeze`` () =
    // A paced saturated link often closes most rounds uninformed (repair traffic keeps the
    // group recovering) after the pre window has already filled. Time must still advance or
    // the window never freezes and the widen guard is structurally dead on exactly the link
    // it targets. OnWiden proves the freeze: it only opens a post window from AwaitingWiden.
    let obs = WidenObserver(fun () -> 0L)
    let mutable now = 0L
    let mutable seq = 0L
    // Five informed samples fill the window but span only 80 ms (< the 500 ms window).
    for _ in 1 .. 5 do
        obs.OnSample(now, seq, 100.0, true, rtt)
        seq <- seq + 1L
        now <- now + 20_000_000L
    Assert.Equal(5, obs.PreSamples)
    obs.OnWiden(now)
    Assert.Equal(0, obs.Widens) // not frozen yet: nothing to widen from
    // Twenty-five uninformed rounds push the clock past the 500 ms window.
    for _ in 1 .. 25 do
        obs.OnSample(now, seq, 0.0, false, rtt)
        seq <- seq + 1L
        now <- now + 20_000_000L
    obs.OnWiden(now)
    Assert.Equal(1, obs.Widens) // the window froze despite the uninformed rounds

[<Fact>]
let ``idempotent and invalid rtt samples are dropped`` () =
    let obs = WidenObserver(fun () -> 0L)
    // Invalid RTT (MaxValue) and non-positive RTT are rejected.
    obs.OnSample(0L, 0L, 100.0, true, System.Int64.MaxValue)
    obs.OnSample(step, 1L, 100.0, true, 0L)
    obs.OnSample(step * 2L, 2L, 100.0, true, -5L)
    Assert.Equal(0, obs.PreSamples)
    // A repeated sequence number is ignored.
    drive obs (step * 3L) 10L [| 100.0; 100.0 |] true |> ignore
    let before = obs.PreSamples
    obs.OnSample(step * 5L, 11L, 100.0, true, rtt) // seq 11 is not > last (11)
    Assert.Equal(before, obs.PreSamples)

[<Fact>]
let ``clock regression discards the post window and rebuilds`` () =
    let obs = WidenObserver(fun () -> 0L)
    let (n1, s1) = drive obs 0L 0L [| 100.0; 100.0; 100.0; 100.0; 100.0 |] true
    obs.OnWiden(n1)
    let (_, s2) = drive obs (n1 + step) s1 [| 100.0; 100.0 |] true
    Assert.Equal(2, obs.PostSamples)
    obs.OnSample(n1 - 1L, s2, 100.0, true, rtt) // now < lastNow -> regression
    Assert.Equal(0, obs.PostSamples)
    Assert.Equal(0, obs.PreSamples)

[<Fact>]
let ``insufficient post samples time out as inconclusive`` () =
    let obs = WidenObserver(fun () -> 0L)
    let (n1, s1) = drive obs 0L 0L [| 100.0; 100.0; 100.0; 100.0; 100.0 |] true
    obs.OnWiden(n1)
    let (_, s2) = drive obs (n1 + step) s1 [| 100.0; 100.0; 100.0 |] true
    Assert.Equal(3, obs.PostSamples)
    // Jump past 4x window (2000 ms) while still short of five samples.
    obs.OnSample(n1 + 3_000_000_000L, s2, 100.0, true, rtt)
    Assert.True(obs.Hint = None)

[<Fact>]
let ``a single 1.10 window stays inconclusive`` () =
    let obs = WidenObserver(fun () -> 0L)
    let (n1, s1) = drive obs 0L 0L [| 100.0; 100.0; 100.0; 100.0; 100.0 |] true
    obs.OnWiden(n1)
    drive obs (n1 + step) s1 [| 110.0; 110.0; 110.0; 110.0; 110.0 |] true |> ignore
    Assert.True(obs.Hint = None)
    Assert.Equal(0, obs.StallsInARow)

[<Fact>]
let ``a 1.20 window raises the goodput verdict`` () =
    let obs = WidenObserver(fun () -> 0L)
    let (n1, s1) = drive obs 0L 0L [| 100.0; 100.0; 100.0; 100.0; 100.0 |] true
    obs.OnWiden(n1)
    drive obs (n1 + step) s1 [| 120.0; 120.0; 120.0; 120.0; 120.0 |] true |> ignore
    Assert.True(obs.Hint = Some true)
    Assert.Equal(0, obs.StallsInARow)
    Assert.True(obs.Evidence = WidenEvidence.Raised)

[<Fact>]
let ``two consecutive stalled windows declare a shared bottleneck`` () =
    let obs = WidenObserver(fun () -> 0L)
    let pre = [| 100.0; 100.0; 100.0; 100.0; 100.0 |]
    let (a1, s1) = drive obs 0L 0L pre true
    Assert.True(obs.Evidence = WidenEvidence.Inconclusive)
    obs.OnWiden(a1)
    let (a2, s2) = drive obs (a1 + step) s1 pre true
    Assert.True(obs.Hint = None)
    Assert.Equal(1, obs.StallsInARow)
    let (b1, t1) = drive obs (a2 + step) s2 pre true
    obs.OnWiden(b1)
    drive obs (b1 + step) t1 pre true |> ignore
    Assert.True(obs.Hint = Some false)
    Assert.Equal(2, obs.StallsInARow)
    Assert.Equal(60_000_000_000L, obs.CooldownNs)
    Assert.True(obs.ReopenAtNs > 0L)
    Assert.True(obs.Evidence = WidenEvidence.Stalled)

[<Fact>]
let ``probation fires once after the cooldown then clears on widen`` () =
    let obs = WidenObserver(fun () -> 0L)
    let pre = [| 100.0; 100.0; 100.0; 100.0; 100.0 |]
    let mutable cur = 0L
    let mutable seq = 0L
    for _ in 1 .. 2 do
        let (n1, s1) = drive obs cur seq pre true
        obs.OnWiden(n1)
        let (n2, s2) = drive obs (n1 + step) s1 pre true
        cur <- n2 + step
        seq <- s2
    Assert.True(obs.Hint = Some false)
    let reopenAt = obs.ReopenAtNs
    obs.Tick(reopenAt - 1L)
    Assert.False(obs.Probation)
    obs.Tick(reopenAt)
    Assert.True(obs.Probation)
    obs.OnWiden(reopenAt)
    Assert.False(obs.Probation)

[<Fact>]
let ``repeated stalls double the cooldown toward the cap`` () =
    let obs = WidenObserver(fun () -> 0L)
    let pre = [| 100.0; 100.0; 100.0; 100.0; 100.0 |]
    let cur = ref 0L
    let seq = ref 0L
    let cycle () =
        let (n1, s1) = drive obs cur.Value seq.Value pre true
        obs.OnWiden(n1)
        let (n2, s2) = drive obs (n1 + step) s1 pre true
        cur.Value <- n2 + step
        seq.Value <- s2
    cycle () // stall 1
    cycle () // stall 2 -> shared bottleneck, cooldown doubles to 60 s
    Assert.Equal(60_000_000_000L, obs.CooldownNs)
    cycle () // stall 3
    cycle () // stall 4 -> 120 s
    Assert.Equal(120_000_000_000L, obs.CooldownNs)
    cycle () // stall 5
    cycle () // stall 6 -> capped
    Assert.Equal(120_000_000_000L, obs.CooldownNs)
