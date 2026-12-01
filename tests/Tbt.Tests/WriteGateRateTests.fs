module Tbt.Tests.WriteGateRateTests

open System
open Xunit
open Tbt.Carrier

[<Fact>]
let ``a slow sampled path keeps a 40 ms queue, not a 64 KiB floor`` () =
    // 131 KiB/s * 40 ms = 5240 B, raised to the 6 KiB floor. No cwnd sample, so the floor
    // added for starved paths does not apply and the rate budget stands alone.
    let struct (pass1, pass2) = WriteGate.rateAwareLimits 262144 true true 131_072L 0 0u
    Assert.Equal(4096, pass1)
    Assert.Equal(6144, pass2)
    Assert.True(pass2 <= 8192)
    Assert.True(WriteGate.admitsWith pass2 2 6144)
    Assert.False(WriteGate.admitsWith pass2 2 6145)

[<Fact>]
let ``a fast sampled path opens toward its 40 ms budget and stays capped`` () =
    // 1.3 MiB/s * 40 ms is about 54 KiB; well above the old slow-path floor and below 128 KiB.
    let struct (pass1, pass2) = WriteGate.rateAwareLimits 262144 true true (1_300_000L * 1024L / 1000L) 0 0u
    Assert.True(pass1 > 4096 && pass1 <= 16384)
    Assert.True(pass2 >= 52_000 && pass2 <= 131072)
    let struct (_, huge) = WriteGate.rateAwareLimits 262144 true true Int64.MaxValue 0 0u
    Assert.Equal(131072, huge)

[<Fact>]
let ``recovery tightens the gate and a missing sample stays a probe`` () =
    let struct (_, recovering) = WriteGate.rateAwareLimits 262144 true true 2_000_000L 3 0u
    Assert.True(recovering <= 8192)
    let struct (cold1, cold2) = WriteGate.rateAwareLimits 262144 false false 0L 0 0u
    Assert.Equal(SocketTuning.GatePass1Limit, cold1)
    Assert.Equal(16384, cold2)
    let struct (_, zeroRate) = WriteGate.rateAwareLimits 8192 true true 0L 0 0u
    Assert.Equal(8192, zeroRate)

[<Fact>]
let ``configured ceiling and integer overflow cannot widen or wrap the gate`` () =
    let struct (_, capped) = WriteGate.rateAwareLimits 8192 true true 2_000_000L 0 0u
    Assert.Equal(8192, capped)
    let struct (pass1, pass2) = WriteGate.rateAwareLimits Int32.MaxValue true true Int64.MaxValue 0 0u
    Assert.True(pass1 > 0 && pass2 > 0)
    Assert.Equal(16384, pass1)
    Assert.Equal(131072, pass2)
    for configured in [ 4096; 8192 ] do
        for cwnd in [ 20000u; 32768u; UInt32.MaxValue ] do
            for rate in [ 131_072L; 10_000_000L ] do
                for caState in [ 0; 3; 4 ] do
                    let struct (first, second) = WriteGate.rateAwareLimits configured true true rate caState cwnd
                    Assert.True(first <= configured)
                    Assert.True(second <= configured)
        let struct (unknown1, unknown2) = WriteGate.rateAwareLimits configured false false 131_072L 0 UInt32.MaxValue
        Assert.Equal(4096, unknown1)
        Assert.Equal(min configured 16384, unknown2)
        let struct (zero1, zero2) = WriteGate.rateAwareLimits configured true true 0L 0 UInt32.MaxValue
        Assert.Equal(4096, zero1)
        Assert.Equal(min configured 16384, zero2)
    let struct (limited1, limited2) = WriteGate.rateAwareLimits 8192 true true 131_072L 0 32768u
    Assert.Equal(8192, limited1)
    Assert.Equal(8192, limited2)
    let struct (large1, large2) = WriteGate.rateAwareLimits 262144 true true 131_072L 0 UInt32.MaxValue
    Assert.Equal(32768, large1)
    Assert.Equal(32768, large2)

[<Fact>]
let ``a starved path is floored at its cwnd so the rate budget cannot lock it out`` () =
    // The 40 ms budget is priced at the path's own delivered rate, and that rate is produced
    // by the ceiling it sets: a carrier held at 131 KiB/s measured 131 KiB/s and was therefore
    // allowed 6 KiB of queue for ever. Live, a path with a 407 KiB cwnd at 435 ms RTT sent
    // 1415 bytes in eight seconds and the tunnel ran at 13 Mbit/s on one of four carriers.
    // The cwnd floor breaks the loop with a quantity the kernel measures on its own.
    let struct (_, starved) = WriteGate.rateAwareLimits 262144 true true 131_072L 0 407_232u
    // The floor is capped at 32 KiB so the gate never admits much more per path than one
    // frame of headroom: the 128 KiB floor produced beginFail 1 940 193 against gate1Pass
    // 2 053 378, and every such failure aborted the batch.
    Assert.Equal(32768, starved)
    let struct (_, smallCwnd) = WriteGate.rateAwareLimits 262144 true true 131_072L 0 20_000u
    Assert.Equal(20000, smallCwnd) // the kernel's own cwnd, not a 32 KiB lift
    let struct (_, noCwnd) = WriteGate.rateAwareLimits 262144 true true 131_072L 0 0u
    Assert.Equal(6144, noCwnd) // an absent sample adds no floor
    let struct (_, configuredWins) = WriteGate.rateAwareLimits 8192 true true 131_072L 0 407_232u
    Assert.Equal(8192, configuredWins) // the operator ceiling still closes the gate

[<Fact>]
let ``pass 1 is floored at the kernel cwnd, not only pass 2`` () =
    // Pass 1 is the gate a path meets first, and it used to be the bare 12 ms budget with no
    // floor: at 5 % loss the sampled rate fell and the ceiling collapsed to 4-8 KiB, below the
    // kernel socket's unsent bytes, so 96.8 % of admissions were refused while the uplink ran
    // at 5 Mbit/s. The floor must apply here for the loop to break at all.
    let struct (starved1, _) = WriteGate.rateAwareLimits 262144 true true 131_072L 0 407_232u
    Assert.Equal(32768, starved1)
    let struct (smallCwnd1, _) = WriteGate.rateAwareLimits 262144 true true 131_072L 0 20_000u
    Assert.Equal(20000, smallCwnd1)
    // No cwnd sample keeps the plain rate budget: an absent measurement adds no floor.
    let struct (noCwnd1, _) = WriteGate.rateAwareLimits 262144 true true 131_072L 0 0u
    Assert.Equal(4096, noCwnd1)
    // A healthy fast path reaches the pass-1 cap on its budget alone; no cwnd sample adds
    // nothing, so the cap is what binds and the floor cannot widen it beyond 16 KiB.
    let struct (fast1, _) = WriteGate.rateAwareLimits 262144 true true 10_000_000L 0 0u
    Assert.Equal(16384, fast1)

[<Fact>]
let ``rateValid=false uses cwndFloor not deliveryRate for ceiling`` () =
    // When rateValid=false (stale sample), the deliveryRate should not create a low ceiling
    // that starves the path. The cwndFloor should dominate instead.
    let struct (pass1, pass2) = WriteGate.rateAwareLimits 262144 true false 100_000L 0 407_232u
    // Even with a low deliveryRate (100 KiB/s), rateValid=false means we don't trust it
    // The cwndFloor (407232 -> capped at 32768) should dominate
    Assert.Equal(32768, pass1)
    Assert.Equal(32768, pass2)
    
    // A fresh high rate may open the second pass beyond the cwnd floor.
    let struct (validPass1, validPass2) = WriteGate.rateAwareLimits 262144 true true 2_000_000L 0 407_232u
    Assert.Equal(32768, validPass1)
    Assert.Equal(80000, validPass2)
    let struct (stalePass1, stalePass2) = WriteGate.rateAwareLimits 262144 true false 2_000_000L 0 407_232u
    Assert.Equal(pass1, stalePass1)
    Assert.Equal(pass2, stalePass2)

[<Fact>]
let ``stale positive rates cannot change the cwnd based limits`` () =
    for rate in [ 1L; 100_000L; 2_000_000L; Int64.MaxValue ] do
        let struct (first, second) = WriteGate.rateAwareLimits 262144 true false rate 0 20_000u
        Assert.Equal(20000, first)
        Assert.Equal(20000, second)

[<Fact>]
let ``invalid rate values do not change cwnd based limits`` () =
    for configured in [ 4096; 8192; 262144 ] do
        for cwnd in [ 0u; 4096u; 20000u; 32768u; UInt32.MaxValue ] do
            for caState in [ 0; 3; 4 ] do
                for rate in [ -1L; 0L; 1L; Int64.MaxValue ] do
                    let struct (first, second) = WriteGate.rateAwareLimits configured true false rate caState cwnd
                    let floor = int (min cwnd 32768u)
                    Assert.Equal(min configured (max 4096 floor), first)
                    Assert.Equal(min configured (max 6144 floor), second)
    let struct (zeroFirst, zeroSecond) = WriteGate.rateAwareLimits 262144 true false 0L 0 0u
    Assert.Equal(4096, zeroFirst)
    Assert.Equal(6144, zeroSecond)
    let struct (cwndFirst, cwndSecond) = WriteGate.rateAwareLimits 262144 true false 0L 0 32768u
    Assert.Equal(32768, cwndFirst)
    Assert.Equal(32768, cwndSecond)

[<Fact>]
let ``unknown health and fresh nonpositive rates retain probe limits`` () =
    for configured in [ 4096; 8192; 262144 ] do
        for cwnd in [ 0u; 4096u; 20000u; 32768u; UInt32.MaxValue ] do
            for caState in [ 0; 3; 4 ] do
                for rate in [ -1L; 0L; 1L; Int64.MaxValue ] do
                    for rateValid in [ false; true ] do
                        let struct (first, second) = WriteGate.rateAwareLimits configured false rateValid rate caState cwnd
                        Assert.Equal(SocketTuning.GatePass1Limit, first)
                        Assert.Equal(min configured 16384, second)
                for rate in [ -1L; 0L ] do
                    let struct (first, second) = WriteGate.rateAwareLimits configured true true rate caState cwnd
                    Assert.Equal(SocketTuning.GatePass1Limit, first)
                    Assert.Equal(min configured 16384, second)

[<Fact>]
let ``stale rate limits respect the configured ceiling`` () =
    let struct (first, second) = WriteGate.rateAwareLimits 8192 true false 2_000_000L 0 407_232u
    Assert.Equal(8192, first)
    Assert.Equal(8192, second)

[<Fact>]
let ``stale rate with no cwnd uses minimum gate limits`` () =
    let struct (first, second) = WriteGate.rateAwareLimits 262144 true false 2_000_000L 0 0u
    Assert.Equal(4096, first)
    Assert.Equal(6144, second)

[<Fact>]
let ``canBegin admits exactly the sound path resource state`` () =
    // ready, a positive frame length inside the path maximum, and room. Every carrier's
    // CanBeginFrame and TryBeginFrame share this predicate, so a false result must be a
    // promise that the frame start would also refuse.
    Assert.True(WriteGate.canBegin true 100 1000 true)
    Assert.False(WriteGate.canBegin false 100 1000 true)
    Assert.False(WriteGate.canBegin true 0 1000 true)
    Assert.False(WriteGate.canBegin true (-1) 1000 true)
    Assert.False(WriteGate.canBegin true 1001 1000 true)
    Assert.False(WriteGate.canBegin true 100 1000 false)
    // Boundary: a frame exactly at the path maximum is admitted.
    Assert.True(WriteGate.canBegin true 1000 1000 true)
    // A zero maximum cannot admit any non-empty frame.
    Assert.False(WriteGate.canBegin true 1 0 true)

[<Fact>]
let ``admitFirst refuses a backed up path and an unavailable probe`` () =
    Assert.True(WriteGate.admitFirst 4096 0)
    Assert.True(WriteGate.admitFirst 4096 4096)
    Assert.False(WriteGate.admitFirst 4096 4097)
    // A negative probe is not an admitted path: pass 1 needs a real backlog reading.
    Assert.False(WriteGate.admitFirst 4096 (-1))
    Assert.True(WriteGate.admitFirst 0 0)
    Assert.False(WriteGate.admitFirst 0 1)

[<Fact>]
let ``admitAgainst keeps pass one tight and lets pass two survive a missing probe`` () =
    // Pass 1 is admitFirst at the caller's own bound.
    Assert.True(WriteGate.admitAgainst 4096 262144 1 4096)
    Assert.False(WriteGate.admitAgainst 4096 262144 1 4097)
    Assert.False(WriteGate.admitAgainst 4096 262144 1 (-1))
    // Pass 2 admits up to its own bound and reads a negative probe as unknown, not as backlog,
    // so a platform without SIOCOUTQNSD does not freeze.
    Assert.True(WriteGate.admitAgainst 4096 262144 2 262144)
    Assert.False(WriteGate.admitAgainst 4096 262144 2 262145)
    Assert.True(WriteGate.admitAgainst 4096 262144 2 (-1))
    // A pass at or below one is pass 1, so it inherits the tight check.
    Assert.True(WriteGate.admitAgainst 4096 262144 0 4096)
    Assert.False(WriteGate.admitAgainst 4096 262144 0 262144)

[<Fact>]
let ``admitsWith and admits are admitAgainst at the product bounds`` () =
    let bounds = [ (-2); (-1); 0; 1; SocketTuning.GatePass1Limit - 1; SocketTuning.GatePass1Limit; SocketTuning.GatePass1Limit + 1 ]
    for notSent in bounds do
        for pass in [ 0; 1; 2; 3 ] do
            let direct = WriteGate.admitAgainst SocketTuning.GatePass1Limit SocketTuning.GatePass2Limit pass notSent
            Assert.Equal<bool>(direct, WriteGate.admitsWith SocketTuning.GatePass2Limit pass notSent)
            Assert.Equal<bool>(direct, WriteGate.admits pass notSent)
    // Pass 2 at the product bound is the documented default ceiling and one byte past it is not.
    Assert.True(WriteGate.admits 2 SocketTuning.GatePass2Limit)
    Assert.False(WriteGate.admits 2 (SocketTuning.GatePass2Limit + 1))