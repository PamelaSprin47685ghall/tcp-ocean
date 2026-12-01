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
let ``pass 1 never exceeds pass 2 when recovery tightens a small cwnd`` () =
    // caState >= 3 tightens pass 2 down to the kernel cwnd itself. The 12 ms budget could still
    // lift pass 1 above that floor: with a 6 000 B cwnd and 1 MB/s, pass 1 was 12 000 B while
    // pass 2 was 6 000 B, so every path with 6 000 < unsent <= 12 000 was admitted at pass 1 and
    // refused at pass 2 on the next check, spending one BeginFrame attempt per frame and
    // reporting it as beginFail. Pass 1 is now capped by pass 2.
    let struct (pass1, pass2) = WriteGate.rateAwareLimits 262144 true true 1_000_000L 3 6000u
    Assert.Equal(6000, pass2) // recovery still tightens to the kernel floor
    Assert.Equal(6000, pass1) // the 12 000 B budget is capped by that floor, not added to it
    Assert.True(pass1 <= pass2)
    // The same path outside recovery keeps its full 40 ms budget and its uncapped pass 1: the
    // cap only ever narrows pass 1, never widens pass 2.
    let struct (healthy1, healthy2) = WriteGate.rateAwareLimits 262144 true true 1_000_000L 0 6000u
    Assert.Equal(40000, healthy2)
    Assert.Equal(12000, healthy1)
    // Above the 8 KiB recovery cap the floor dominates, and pass 1 matches it instead of
    // sitting above it.
    let struct (big1, big2) = WriteGate.rateAwareLimits 262144 true true 1_000_000L 3 100_000u
    Assert.Equal(32768, big2)
    Assert.Equal(32768, big1)
    Assert.True(big1 <= big2)
    Assert.True(big1 > 0)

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

[<Fact>]
let ``every branch and boundary of rateAwareLimits matches the four-invariant reference`` () =
    // Reference model transcribed independently of the implementation's branch structure. The four
    // invariants the gate owns are (1) ceiling, (2) kernel floor, (3) stale probe, (4) recovery
    // tightening; every Chesterton's-fence constant (4096, 6144, 8192, 16384, 32768, 131072, the
    // 12 ms and 40 ms budgets, caState>=3) appears here exactly once, so any future edit that
    // shifts one shows up as a mismatch instead of passing silently.
    let reference (configuredMax: int) (valid: bool) (rateValid: bool) (rateBps: int64) (caState: int) (cwndBytes: uint32) : struct (int * int) =
        let configured = max SocketTuning.GatePass1Limit configuredMax
        let cwndFloor = int (min cwndBytes 32768u)
        let bytesFor (rate: int64) (delayMs: int64) =
            if rate <= 0L || delayMs <= 0L then 0
            elif rate > System.Int64.MaxValue / delayMs then System.Int32.MaxValue
            else
                let b = rate * delayMs / 1000L
                if b > int64 System.Int32.MaxValue then System.Int32.MaxValue else int b
        let clamp lo hi v = min hi (max lo v)
        if not valid then struct (SocketTuning.GatePass1Limit, min configured 16384)
        elif not rateValid then
            struct (min configured (max 4096 cwndFloor), min configured (max 6144 cwndFloor))
        elif rateBps <= 0L then struct (SocketTuning.GatePass1Limit, min configured 16384)
        else
            let pass1 = min configured (max (clamp 4096 16384 (bytesFor rateBps 12L)) cwndFloor)
            let floorHere = if caState >= 3 then min cwndFloor 32768 else cwndFloor
            let budget2 = clamp 6144 131072 (bytesFor rateBps 40L)
            let tightened = if caState >= 3 then min budget2 (min 8192 floorHere) else budget2
            let pass2 = min configured (max floorHere tightened)
            struct (min pass1 pass2, pass2)

    let configures = [ 0; 4096; 8192; 16384; 262144; Int32.MaxValue ]
    let cwnds = [ 0u; 1u; 4096u; 20_000u; 32_768u; 407_232u; UInt32.MaxValue ]
    let rates = [ Int64.MinValue; -1L; 0L; 1L; 131_072L; 2_000_000L; Int64.MaxValue ]
    for configured in configures do
        for cwnd in cwnds do
            for caState in [ 0; 1; 3; 4 ] do
                for rate in rates do
                    for valid in [ false; true ] do
                        for rateValid in [ false; true ] do
                            let struct (actual1, actual2) =
                                WriteGate.rateAwareLimits configured valid rateValid rate caState cwnd
                            let struct (expect1, expect2) =
                                reference configured valid rateValid rate caState cwnd
                            Assert.Equal(expect1, actual1)
                            Assert.Equal(expect2, actual2)
                            // Invariant 1 (ceiling): neither gate ever exceeds the configured ceiling.
                            let ceiling = max SocketTuning.GatePass1Limit configured
                            let where = sprintf "configuredMax=%d cwndBytes=%d caState=%d rate=%d valid=%b rateValid=%b -> (%d, %d) ceiling=%d" configured cwnd caState rate valid rateValid actual1 actual2 ceiling
                            Assert.True(actual1 <= ceiling && actual2 <= ceiling, "Invariant 1 (ceiling) violated: " + where)
                            // Pass 1 is the shallower gate: it must never exceed pass 2, otherwise a
                            // path that pass 1 admitted is refused by pass 2 on the very next check
                            // and the attempt is wasted. This is checked on every combination.
                            Assert.True(actual1 <= actual2, "Pass 1 must not exceed pass 2: " + where)
                            // Invariant 2 (kernel floor): pass 2 is a floor, so recovery narrowing can
                            // descend only to the kernel cwnd floor. That floor is 0 exactly when
                            // TCP_INFO reported nothing, and caState >= 3 also comes from that same
                            // read, so `caState >= 3` with `cwndBytes = 0` cannot occur on a live path.
                            // Lock that unreachable corner explicitly instead of pretending it is positive,
                            // so any future change to the recovery arithmetic shows up as a mismatch.
                            let rateSensitive = valid && rateValid && rate > 0L
                            if rateSensitive && caState >= 3 && cwnd = 0u then
                                Assert.Equal(0, actual2)
                                // Pass 1 is capped by pass 2, so it descends to the same floor.
                                Assert.Equal(0, actual1)
                            else
                                Assert.True(actual1 > 0, "Pass 1 must stay positive: " + where)
                                Assert.True(actual2 > 0, "Pass 2 must stay positive: " + where)
                            if not valid || (rateValid && rate <= 0L) then
                                Assert.Equal(SocketTuning.GatePass1Limit, actual1)
                                Assert.Equal(min ceiling 16384, actual2)

[<Fact>]
let ``a kernel min-RTT sentinel becomes unknown at one boundary and cannot wrap`` () =
    // Linux reports `tcpi_min_rtt = ~0U` while it holds no sample, and a short TCP_INFO record
    // leaves the field at -1. Both used to pass `MinRttUs > 0u`, turning the sentinel into a
    // 4294-second minimum RTT and wrapping `MinRttUs * 3u / 2u` in uint32 arithmetic. One
    // boundary in PathHealth.ofInfo now makes `MinRttUs = 0u <=> unknown` true everywhere.
    let infoWithMinRtt (minRttUs: int64) : Tbt.Carrier.KernelTcpInfo =
        { CwndBytes = 40L * 1448L; SsthreshBytes = -1L; UnackedBytes = 0L
          SendWindowBytes = 65_536L; NotSentBytes = 0L; RttUs = 40_000L; RtoUs = 200_000L
          TotalRetrans = 0L; TotalRto = 0L; CaState = 0; AppLimited = 0L; BytesAcked = 1_000L
          DeliveryRate = 1_000_000L; PacingRate = 0L; BusyUs = 0L; RwndLimitedUs = 0L
          SendBufferLimitedUs = 0L; Sacked = 0L; Lost = 0L; Retrans = 0L; SegsOut = 100L
          MinRttUs = minRttUs; Delivered = 0L; DataSegsOut = 100L; BytesSent = 100_000L
          BytesRetrans = 0L; DsackDups = 0L; ReordSeen = 0L }
    let health (minRttUs: int64) =
        Tbt.Carrier.PathHealth.ofInfo 1L (infoWithMinRtt minRttUs) 0.0 false
    let cap = Tbt.Carrier.PathHealth.MaxValidMinRttUs
    // -1 (short record), 0 (never measured), the kernel's ~0U sentinel and anything past the
    // ceiling all mean "unknown" and must not reach a reader as a huge positive RTT.
    for unknown in [ -1L; 0L; int64 System.UInt32.MaxValue; cap + 1L ] do
        Assert.Equal(0u, (health unknown).MinRttUs)
    // Real samples survive intact, including the ceiling itself.
    for known in [ 40_000L; 100_000L; cap ] do
        Assert.Equal(uint32 known, (health known).MinRttUs)
    // The whole usable range is wrap-free: 60 s * 3 / 2 = 90 s, far below uint32 max, so the
    // `MinRttUs * 3u / 2u` comparisons in SessionCarrier cannot overflow.
    Assert.True(uint32 cap * 3u / 2u > uint32 cap)