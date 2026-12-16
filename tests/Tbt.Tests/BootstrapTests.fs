module Tbt.Tests.BootstrapTests

open System
open System.Threading
open System.Threading.Tasks
open Xunit
open Tbt.Session.JoinBootstrap

[<Fact>]
let ``a silent first tuple leaves time for another offer within the server pending deadline`` () =
    let t = socketTimeoutMs DefaultRttMs DefaultLoss
    Assert.True(t >= 2 * DefaultRttMs + 3000, "allow two RTTs and the first two retransmissions")
    Assert.True(2 * t + backoffMs DefaultRttMs 0 <= HandshakeBudgetMs)
    Assert.True(HandshakeBudgetMs < 15_000)
    Assert.True(socketTimeoutMs 20 0.0 < t)
    Assert.InRange(socketTimeoutMs Int32.MaxValue 0.9, t, HandshakeBudgetMs - 1)

[<Fact>]
let ``a rejoin attempt fits three times inside short and long explicit no-path caps`` () =
    for capMs in [ 1000; 5000; 30_000; 90_000 ] do
        for srttMs in [ 0; 20; 110; 400; 1500; Int32.MaxValue ] do
            let t = rejoinTimeoutMs srttMs capMs 15_000
            Assert.InRange(t, 1, min 10_000 (capMs / 3))
    Assert.Equal(5_200, rejoinTimeoutMs 400 30_000 15_000)
    Assert.Equal(8_000, rejoinTimeoutMs 0 30_000 15_000)
    Assert.InRange(rejoinTimeoutMs 1500 30_000 3_000, 1, 2999)
    // Disabling the aggregate cap does not disable individual deadlines.
    Assert.Equal(10_000, rejoinTimeoutMs 1500 0 0)
    Assert.Equal(4_000, rejoinTimeoutMs 20 0 0)

[<Fact>]
let ``repeated refusals are paced even at extreme RTT inputs`` () =
    Assert.Equal(400, backoffMs 400 0)
    Assert.Equal(800, backoffMs 400 1)
    Assert.Equal(1600, backoffMs 400 2)
    for rtt in [ 0; 400; Int32.MaxValue ] do
        for n in [ 0; 1; 2; 3; 4; Int32.MaxValue ] do
            Assert.InRange(backoffMs rtt n, 200, 2000)
    Assert.Equal(3, maxAttempts 0.0)
    Assert.Equal(4, maxAttempts 0.05)
    Assert.Equal(5, maxAttempts 0.30)

[<Fact>]
let ``a handshake wave stops retrying after success`` () =
    let mutable seen = 0
    let result =
        tryRepeatedAsync 5 5000 (fun _ -> 0) CancellationToken.None (fun _ ->
            seen <- seen + 1
            Task.FromResult(if seen < 3 then Error "transient" else Ok 42))
    Assert.Equal(Ok 42, result.GetAwaiter().GetResult())
    Assert.Equal(3, seen)

[<Fact>]
let ``the shared handshake deadline interrupts a backoff and prevents another offer`` () =
    let mutable seen = 0
    let result =
        tryRepeatedAsync 5 100 (fun _ -> 10_000) CancellationToken.None (fun _ ->
            seen <- seen + 1
            Task.FromResult<Result<unit, string>>(Error "refused"))
    Assert.True(result.Wait(2000), "backoff escaped the cumulative deadline")
    Assert.Equal(Error "refused", result.Result)
    Assert.Equal(1, seen)

[<Fact>]
let ``shutdown interrupts an in-flight offer without another attempt`` () =
    use stop = new CancellationTokenSource()
    let mutable attempts = 0
    let result =
        tryRepeatedAsync 5 10_000 (fun _ -> 0) stop.Token (fun ct ->
            task {
                attempts <- attempts + 1
                do! Task.Delay(10_000, ct)
                return Ok ()
            })
    stop.Cancel()
    Assert.True(result.Wait(2000), "stop did not reach the pending offer")
    Assert.True(Result.isError result.Result)
    Assert.Equal(1, attempts)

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
