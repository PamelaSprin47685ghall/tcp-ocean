module Tbt.Tests.SpscAdversarialTests

open System
open System.Threading
open System.Threading.Tasks
open Xunit
open Tbt.Async

[<Fact>]
let ``SPSCQueue capacity-1 full empty wraparound preserves strict FIFO`` () =
    let q = SPSCQueue<int>(1)
    Assert.Equal(1, q.Capacity)
    Assert.Equal(0, q.Count)
    Assert.True(q.TryDequeue().IsNone)
    Assert.True(q.TryPeek().IsNone)

    let buf = Array.zeroCreate<int> 4
    Assert.Equal(0, q.TryDequeueBatch(Span buf, 4))

    for i in 1 .. 1000 do
        Assert.True(q.TryEnqueue i)
        Assert.False(q.TryEnqueue -1)
        Assert.Equal(1, q.Count)
        Assert.Equal(Some i, q.TryPeek())
        if i % 2 = 0 then
            Assert.Equal(Some i, q.TryDequeue())
        else
            let n = q.TryDequeueBatch(Span buf, 4)
            Assert.Equal(1, n)
            Assert.Equal(i, buf.[0])
        Assert.Equal(0, q.Count)
        Assert.True(q.TryDequeue().IsNone)

[<Fact>]
let ``SPSCQueue TryDequeueBatch handles wraparound and limit boundaries`` () =
    let q = SPSCQueue<int>(8)
    for i in 1 .. 5 do
        Assert.True(q.TryEnqueue i)
    let drain = Array.zeroCreate<int> 8
    Assert.Equal(5, q.TryDequeueBatch(Span drain, 5))
    for i in 0 .. 4 do
        Assert.Equal(i + 1, drain.[i])

    for i in 10 .. 17 do
        Assert.True(q.TryEnqueue i)
    Assert.False(q.TryEnqueue 99)
    Assert.Equal(8, q.Count)

    Assert.Equal(0, q.TryDequeueBatch(Span drain, 0))
    Assert.Equal(0, q.TryDequeueBatch(Span drain, -3))
    Assert.Equal(0, q.TryDequeueBatch(Span<int>.Empty, 4))

    Assert.Equal(3, q.TryDequeueBatch(Span drain, 3))
    Assert.Equal<int[]>([| 10; 11; 12 |], drain.[0..2])

    let small = Array.zeroCreate<int> 2
    Assert.Equal(2, q.TryDequeueBatch(Span small, 10))
    Assert.Equal<int[]>([| 13; 14 |], small)

    Assert.Equal(3, q.TryDequeueBatch(Span drain, 10))
    Assert.Equal<int[]>([| 15; 16; 17 |], drain.[0..2])
    Assert.Equal(0, q.Count)
    Assert.Equal(0, q.TryDequeueBatch(Span drain, 8))

[<Fact>]
let ``SPSCQueue concurrent producer and consumer with TryDequeueBatch preserve strict FIFO`` () =
    let total = 200_000
    let q = SPSCQueue<int>(64)
    let mutable consErrors = 0
    let mutable received = 0

    let producer =
        Task.Run(fun () ->
            let mutable i = 0
            while i < total do
                if q.TryEnqueue i then
                    i <- i + 1
                else
                    Thread.SpinWait(1))

    let consumer =
        Task.Run(fun () ->
            let buf = Array.zeroCreate<int> 17
            let mutable expected = 0
            while expected < total do
                let n =
                    if expected % 31 = 0 then
                        match q.TryDequeue() with
                        | Some v ->
                            buf.[0] <- v
                            1
                        | None -> 0
                    else
                        let want = 1 + (expected % 17)
                        q.TryDequeueBatch(Span buf, want)
                if n = 0 then
                    Thread.SpinWait(1)
                else
                    for k in 0 .. n - 1 do
                        if buf.[k] <> expected then
                            Interlocked.Increment(&consErrors) |> ignore
                        expected <- expected + 1
            received <- expected)

    Assert.True(Task.WaitAll([| producer; consumer |], TimeSpan.FromSeconds 30.0))
    Assert.Equal(0, consErrors)
    Assert.Equal(total, received)
    Assert.Equal(0, q.Count)
    Assert.True(q.TryDequeue().IsNone)
