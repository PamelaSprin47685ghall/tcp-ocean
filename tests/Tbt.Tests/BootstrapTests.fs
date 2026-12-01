module Tbt.Tests.BootstrapTests

open System
open System.Collections.Generic
open Xunit
open Tbt.Session.JoinBootstrap

[<Fact>]
let ``at 400 ms and 30% loss the socket timeout covers five RTO doublings from 1 s`` () =
    // transmissionsFor 0.3 = 6, so k = 5; wait = 1000 * 31 + 400 = 31400.
    Assert.Equal(6, transmissionsFor 0.30)
    Assert.Equal(1000, initialRtoMs 400)
    Assert.Equal(31_400, socketTimeoutMs 400 0.30)
    Assert.Equal(5, maxAttempts 0.30)

[<Fact>]
let ``a rejoin attempt fits three times inside the no-path cap and never outlives the server's pending deadline`` () =
    // The hierarchy is the fix: one attempt must never outlast the window that gives up on it.
    // At the design point that is three independent attempts inside the client's 30 s cap.
    for srttMs in [ 0; 20; 110; 400; 1500 ] do
        let t = rejoinTimeoutMs srttMs 30_000 15_000
        Assert.InRange(t, 2_000, 10_000)
        Assert.True(t <= 30_000 / 3, sprintf "srtt %d ms: %d ms exceeds a third of the 30 s cap" srttMs t)
        Assert.True(t < 15_000, sprintf "srtt %d ms: %d ms outlives the 15 s server pending deadline" srttMs t)
    // 8 * 400 + 2000 = 5200 at the measured RTT.
    Assert.Equal(5_200, rejoinTimeoutMs 400 30_000 15_000)
    // No measurement: the 8 s default, still inside both bounds.
    Assert.Equal(8_000, rejoinTimeoutMs 0 30_000 15_000)
    // A near server deadline wins over the RTT term, and never drops below the floor.
    Assert.Equal(2_000, rejoinTimeoutMs 1500 30_000 3_000)
    // No cap and no pending deadline: the plain RTT budget.
    Assert.Equal(10_000, rejoinTimeoutMs 1500 0 0)
    Assert.Equal(4_000, rejoinTimeoutMs 20 0 0)

[<Fact>]
let ``zero loss keeps the 10 s floor; a long RTT grows the timeout and is capped`` () =
    Assert.Equal(4, transmissionsFor 0.0)
    Assert.Equal(MinTimeoutMs, socketTimeoutMs 400 0.0)
    Assert.Equal(MinTimeoutMs, socketTimeoutMs 20 0.0)
    // rtt = 2000 ms → rto0 = 4000; k = 3 at zero loss; 4000 * 7 + 2000 = 30000.
    Assert.Equal(30_000, socketTimeoutMs 2000 0.0)
    Assert.Equal(MaxTimeoutMs, socketTimeoutMs 4000 0.30)

[<Fact>]
let ``backoff doubles with RTT and is capped; attempts rise with loss`` () =
    Assert.Equal(400, backoffMs 400 0)
    Assert.Equal(800, backoffMs 400 1)
    Assert.Equal(1600, backoffMs 400 2)
    Assert.Equal(3200, backoffMs 400 3)
    Assert.Equal(5000, backoffMs 400 4)
    Assert.Equal(200, backoffMs 0 0)
    Assert.Equal(3, maxAttempts 0.0)
    Assert.Equal(4, maxAttempts 0.05)
    Assert.Equal(5, maxAttempts 0.30)

[<Fact>]
let ``tryRepeated succeeds on a later attempt, sleeps only between failures, and never throws`` () =
    let sleeps = List<int>()
    let mutable seen = 0
    let r =
        tryRepeated 5 (backoffMs 400) sleeps.Add (fun i ->
            seen <- seen + 1
            if i < 2 then failwith ("transient " + string i))
    Assert.Equal(Joined, r)
    Assert.Equal(3, seen)
    Assert.Equal<int[]>([| 400; 800 |], Array.ofSeq sleeps)

[<Fact>]
let ``tryRepeated gives up after the budget and swallows the last exception`` () =
    let sleeps = List<int>()
    let r =
        tryRepeated 3 (fun i -> 10 * (i + 1)) sleeps.Add (fun i ->
            failwith ("path closed during bootstrap #" + string i))
    match r with
    | GaveUp msg -> Assert.Equal("path closed during bootstrap #2", msg)
    | Joined -> failwith "expected exhaustion"
    Assert.Equal<int[]>([| 10; 20 |], Array.ofSeq sleeps)

[<Fact>]
let ``a non-path-0 exhaustion is a GaveUp value, not an exception the caller must catch`` () =
    // Mirrors the JOIN loop: the helper itself is the catch-all.
    let r = tryRepeated 2 (fun _ -> 0) ignore (fun _ -> failwith "connect timed out")
    match r with
    | GaveUp msg -> Assert.Equal("connect timed out", msg)
    | Joined -> failwith "expected exhaustion"

[<Fact>]
let ``join waves for 256 paths at concurrency 32 is 8, and concurrency is clamped to 64`` () =
    Assert.Equal(32, DefaultConcurrency)
    Assert.Equal(64, clampConcurrency 99)
    Assert.Equal(64, clampConcurrency 64)
    Assert.Equal(1, clampConcurrency 0)
    Assert.Equal(8, waves 255 DefaultConcurrency)
    Assert.Equal(16, waves 255 16)
    Assert.Equal(4, waves 256 64)
    Assert.Equal(1, waves 7 16)
    Assert.Equal(0, waves 0 8)
    Assert.Equal(8, waves 64 8)
    Assert.Equal(2, waves 64 32)

[<Fact>]
let ``runBounded never exceeds concurrency and finishes every item`` () =
    let inflight = ref 0
    let peak = ref 0
    let seen = System.Collections.Concurrent.ConcurrentBag<int>()
    let items = [| 1 .. 40 |]
    use firstWave = new System.Threading.CountdownEvent(8)
    use release = new System.Threading.ManualResetEventSlim(false)
    let mutable entered = 0
    let coordinator =
        System.Threading.Tasks.Task.Factory.StartNew(
            (fun () ->
                let completed = firstWave.Wait(5000)
                release.Set()
                completed),
            System.Threading.Tasks.TaskCreationOptions.LongRunning)
    runBounded 8 items (fun i ->
        let n = System.Threading.Interlocked.Increment inflight
        lock peak (fun () -> if n > peak.Value then peak.Value <- n)
        if System.Threading.Interlocked.Increment(&entered) <= 8 then
            firstWave.Signal() |> ignore
            release.Wait()
        seen.Add i
        System.Threading.Interlocked.Decrement inflight |> ignore)
    Assert.True(coordinator.Result, "the first eight items did not enter together")
    Assert.Equal(40, seen.Count)
    Assert.Equal<int[]>(items, seen.ToArray() |> Array.sort)
    Assert.InRange(peak.Value, 1, 8)

