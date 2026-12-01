module Tbt.Tests.WindowRedundancyTests

open System
open Xunit
open Tbt.Session

/// Production FEC parameters with one target hole per report and an explicit smoothing
/// factor, so every case below is decided by the control law and not by EWMA lag.
let private cfg (rhoMin: float) (rhoMax: float) (rhoFloor: float) (smooth: float) =
    { RhoMin = rhoMin
      RhoMax = rhoMax
      RhoFloor = rhoFloor
      TargetHoles = 1.0
      CodeK = 16.0
      Smooth = smooth }

/// No erasure, no holes: the idle evidence.
let private quiet: RedundancyEvidence =
    { PeerMean = 0.0
      PeerBurst = 0.0
      WndHoles = 0.0
      WndNackReports = 0.0 }

/// The same idle evidence with a standing 5 % erasure report.
let private lossy: RedundancyEvidence = { quiet with PeerMean = 0.05; PeerBurst = 0.05 }

let private erasure (mean: float) (burst: float) : RedundancyEvidence =
    { quiet with PeerMean = mean; PeerBurst = burst }

[<Fact>]
let ``initState seeds rho, an empty eight-round ring, and no probe cooldown`` () =
    let s = WindowRedundancy.initState 0.12
    Assert.Equal(0.12, s.Rho)
    // Seeded at zero: a guessed 5 % would charge a lossless link 10.6 % parity at cold start.
    Assert.Equal(0.0, s.PeerErasure)
    Assert.Equal(0.0, s.LossBase)
    Assert.Equal(0, s.HistFill)
    Assert.Equal(0, s.HistIdx)
    Assert.Equal(0, s.ProbeCooldown)
    Assert.True(s.RhoHist.Length = 8, "the rho ring must hold eight rounds")
    Assert.True(s.LossHist.Length = 8, "the loss ring must hold eight rounds")
    Assert.True(s.BranchCounts.Length = 8, "the branch counters must hold eight slots")
    Assert.True(Array.forall (fun v -> v = 0.12) s.RhoHist)
    Assert.True(Array.forall (fun v -> v = 0.0) s.LossHist)
    Assert.True(Array.forall (fun v -> v = 0L) s.BranchCounts)

[<Fact>]
let ``defaultConfig keeps the FEC parameters and derives smoothing from window cells`` () =
    let c = WindowRedundancy.defaultConfig 0.02 0.30 0.01 16
    Assert.Equal(0.02, c.RhoMin)
    Assert.Equal(0.30, c.RhoMax)
    Assert.Equal(0.01, c.RhoFloor)
    Assert.Equal(1.0, c.TargetHoles)
    Assert.Equal(16.0, c.CodeK)
    Assert.Equal(1.0 / 16.0, c.Smooth)
    // A zero cell count must clamp to one instead of dividing by zero.
    Assert.Equal(1.0, (WindowRedundancy.defaultConfig 0.02 0.30 0.01 0).Smooth)

[<Fact>]
let ``the physical law asks for the documented overhead at every erasure rate`` () =
    // rhoTheo(q) = q/(1-q) + sqrt(q(1-q)/k); the whole controller is anchored on this.
    Assert.Equal(0.0, WindowRedundancy.rhoTheo 0.0 16.0, 12)
    Assert.Equal(0.034976, WindowRedundancy.rhoTheo 0.01 16.0, 6)
    Assert.Equal(0.107118, WindowRedundancy.rhoTheo 0.05 16.0, 6)
    Assert.Equal(0.186111, WindowRedundancy.rhoTheo 0.10 16.0, 6)
    Assert.Equal(0.35, WindowRedundancy.rhoTheo 0.20 16.0, 6)
    // The function is total: an impossible report saturates instead of diverging.
    Assert.Equal(WindowRedundancy.rhoTheo 0.85 16.0, WindowRedundancy.rhoTheo 0.99 16.0, 12)
    Assert.Equal(0.0, WindowRedundancy.rhoTheo (-0.5) 16.0, 12)

[<Fact>]
let ``the hole boost is zero below one hole and saturated at twelve percent`` () =
    Assert.Equal(0.0, WindowRedundancy.holeBoost 0.0, 12)
    Assert.Equal(0.0, WindowRedundancy.holeBoost 0.99, 12)
    Assert.Equal(0.015, WindowRedundancy.holeBoost 1.0, 12)
    Assert.Equal(0.06, WindowRedundancy.holeBoost 4.0, 12)
    Assert.Equal(0.12, WindowRedundancy.holeBoost 8.0, 12)
    Assert.Equal(0.12, WindowRedundancy.holeBoost 100.0, 12)

[<Fact>]
let ``rho above RhoMax is clamped by HardMax and the clamp persists`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.50
    match WindowRedundancy.step c quiet s with
    | HardMax r -> Assert.Equal(0.30, r, 12)
    | v -> failwithf "expected HardMax, got %A" v
    Assert.Equal(0.30, s.Rho, 12)
    Assert.Equal(1L, s.BranchCounts.[1])
    Assert.Equal(1, s.HistIdx)
    Assert.Equal(1, s.HistFill)
    Assert.Equal(0.30, s.RhoHist.[0], 12)

[<Fact>]
let ``rho under the erasure floor is raised onto the physical floor`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.0
    // 5 % erasure needs 0.107 parity: the drift term plus the finite-block variance term.
    match WindowRedundancy.step c (erasure 0.05 0.05) s with
    | FloorViolation r -> Assert.Equal(0.107118, r, 6)
    | v -> failwithf "expected FloorViolation, got %A" v
    Assert.Equal(0.107118, s.Rho, 6)
    Assert.Equal(1L, s.BranchCounts.[2])
    Assert.Equal(0.107118, s.Floor, 6)
    Assert.Equal(0.107118, s.Limit, 6)

[<Fact>]
let ``the physical floor saturates at RhoMax instead of running away`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.0
    // 20 % erasure asks for 0.35, which the configured maximum must clamp to 0.30.
    match WindowRedundancy.step c (erasure 0.20 0.20) s with
    | FloorViolation r -> Assert.Equal(0.30, r, 12)
    | v -> failwithf "expected FloorViolation, got %A" v
    Assert.Equal(0.30, s.Floor, 12)
    Assert.Equal(0.30, s.Limit, 12)

[<Fact>]
let ``rho above the live ceiling is lowered by one bounded step, not straight to the floor`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.29
    // Quiet evidence leaves floor and ceiling at 0.01, so 0.29 is a pure ceiling overshoot.
    match WindowRedundancy.step c quiet s with
    | CeilingViolation r -> Assert.Equal(0.27, r, 12)
    | v -> failwithf "expected CeilingViolation, got %A" v
    Assert.Equal(0.27, s.Rho, 12)
    Assert.Equal(1L, s.BranchCounts.[3])

[<Fact>]
let ``a probe that raised rho without improving erasure rolls back to its baseline`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.26
    s.HistFill <- 8
    s.HistIdx <- 3
    s.RhoHist.[3] <- 0.20
    s.LossHist.[3] <- 0.02
    // Rho is 0.06 above its own eight-round value and the peer now reports 0.05 > 1.5 × 0.02.
    match WindowRedundancy.step c (erasure 0.05 0.05) s with
    | SelfHarmRollback (r, restart) ->
        Assert.Equal(0.20, r, 12)
        Assert.True(restart)
    | v -> failwithf "expected SelfHarmRollback, got %A" v
    Assert.Equal(8, s.ProbeCooldown)
    // The restart empties the ring and then records this round as its first entry, so the
    // eight-round detection window refills exactly as the eight-round cooldown expires.
    Assert.Equal(1, s.HistFill)
    Assert.Equal(1L, s.BranchCounts.[4])

[<Fact>]
let ``a rollback never falls below the erasure the code must now cover`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.26
    s.HistFill <- 8
    s.HistIdx <- 5
    s.RhoHist.[5] <- 0.05
    s.LossHist.[5] <- 0.02
    // The baseline is only 0.05, but 10 % erasure now needs 0.186: the rollback is clamped up.
    match WindowRedundancy.step c (erasure 0.10 0.10) s with
    | SelfHarmRollback (r, _) -> Assert.Equal(0.186111, r, 6)
    | v -> failwithf "expected SelfHarmRollback, got %A" v
    Assert.Equal(0.186111, s.Rho, 6)

[<Fact>]
let ``a probe the peer confirms is not rolled back`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.26
    s.HistFill <- 8
    s.HistIdx <- 3
    s.RhoHist.[3] <- 0.20
    s.LossHist.[3] <- 0.02
    // Erasure fell to 0.02, so the extra parity did buy something: the probe must stand.
    WindowRedundancy.step c (erasure 0.02 0.02) s |> ignore
    Assert.Equal(0L, s.BranchCounts.[4])

[<Fact>]
let ``an armed cooldown suppresses the rollback for exactly eight rounds`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.26
    s.ProbeCooldown <- 8
    // Restore the shape a rollback would act on, so the only reason it stays silent is
    // the cooldown itself.
    let rearm () =
        s.HistFill <- 8
        s.HistIdx <- 3
        s.RhoHist.[3] <- 0.20
        s.LossHist.[3] <- 0.02
        s.Rho <- 0.26
    rearm ()
    for round in 1 .. 8 do
        match WindowRedundancy.step c (erasure 0.05 0.05) s with
        | SelfHarmRollback _ -> failwithf "round %d: the cooldown must suppress the rollback" round
        | _ -> ()
        Assert.Equal(8 - round, s.ProbeCooldown)
        rearm ()
    Assert.Equal(0L, s.BranchCounts.[4])
    // The ninth round is free to detect again.
    match WindowRedundancy.step c (erasure 0.05 0.05) s with
    | SelfHarmRollback (r, _) -> Assert.Equal(0.20, r, 12)
    | v -> failwithf "expected the rollback after the cooldown, got %A" v

[<Fact>]
let ``a history shorter than eight rounds cannot roll back`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.26
    s.HistFill <- 7
    s.HistIdx <- 3
    s.RhoHist.[3] <- 0.05
    s.LossHist.[3] <- 0.02
    WindowRedundancy.step c (erasure 0.05 0.05) s |> ignore
    Assert.Equal(0L, s.BranchCounts.[4])
    Assert.True(s.Rho >= s.Floor - 1e-9, "a short history must still respect the floor")

[<Fact>]
let ``hole pressure steps rho up by a bounded increment under the ceiling`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.12
    // Eight holes over two reports: four per report against a target of one, a 3.0 error.
    let ev = { lossy with WndHoles = 8.0; WndNackReports = 2.0 }
    match WindowRedundancy.step c ev s with
    | HoleResponse (r, decay) ->
        Assert.Equal(0.17, r, 9)
        Assert.True(decay)
    | v -> failwithf "expected HoleResponse, got %A" v
    Assert.Equal(0.17, s.Rho, 9)
    Assert.Equal(1L, s.BranchCounts.[5])
    Assert.True(s.Rho <= s.Limit + 1e-9, "the hole step must respect the ceiling")

[<Fact>]
let ``parity the peer barely needs is drained faster than the idle rate`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.15
    // Four holes over fourteen reports is 0.29 per report, far under the target of one.
    let ev = { lossy with WndHoles = 4.0; WndNackReports = 14.0 }
    match WindowRedundancy.step c ev s with
    | HoleResponse (r, _) -> Assert.Equal(0.13, r, 9)
    | v -> failwithf "expected HoleResponse, got %A" v
    Assert.Equal(0.13, s.Rho, 9)

[<Fact>]
let ``rho inside the band decays at the idle rate, not the ceiling rate`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.13
    // Four holes open a band 0.107..0.167 without qualifying as hole pressure.
    let ev = { lossy with WndHoles = 4.0; WndNackReports = 1.0 }
    match WindowRedundancy.step c ev s with
    | IdleDecay (r, decay) ->
        Assert.Equal(0.125, r, 12)
        Assert.True(decay)
    | v -> failwithf "expected IdleDecay, got %A" v
    Assert.Equal(0.125, s.Rho, 12)
    Assert.Equal(1L, s.BranchCounts.[6])

[<Fact>]
let ``rho resting on the floor holds instead of decaying below it`` () =
    let c = cfg 0.02 0.30 0.02 1.0
    let s = WindowRedundancy.initState 0.02
    match WindowRedundancy.step c quiet s with
    | Hold -> ()
    | v -> failwithf "expected Hold at the floor, got %A" v
    Assert.Equal(0.02, s.Rho, 12)
    Assert.Equal(1L, s.BranchCounts.[0])

[<Fact>]
let ``a lossless steady link converges to the floor and parks there`` () =
    let c = cfg 0.02 0.30 0.02 (1.0 / 16.0)
    let s = WindowRedundancy.initState 0.20
    for _ in 1 .. 200 do
        WindowRedundancy.step c quiet s |> ignore
        Assert.True(s.Rho >= 0.02 - 1e-9, sprintf "rho %f fell under the floor" s.Rho)
        Assert.True(s.Rho <= 0.30 + 1e-9, sprintf "rho %f exceeded RhoMax" s.Rho)
    Assert.Equal(0.02, s.Rho, 12)
    Assert.Equal(8, s.HistFill)
    Assert.Equal(0, s.HistIdx)
    // The law ends holding at the floor, and the retired pump slot stays empty.
    Assert.True(s.BranchCounts.[0] > 0L, "a parked link must report Hold")
    Assert.Equal(0L, s.BranchCounts.[7])

[<Fact>]
let ``a steady five percent loss parks on the physical floor`` () =
    let c = cfg 0.02 0.30 0.02 (1.0 / 16.0)
    let s = WindowRedundancy.initState 0.04
    for _ in 1 .. 400 do
        WindowRedundancy.step c (erasure 0.05 0.05) s |> ignore
    // 5 % erasure needs exactly rhoTheo(0.05) = 0.107118 of parity: not 2 × 0.05, not a
    // ratchet left behind by a past burst.
    Assert.Equal(0.107118, s.Rho, 6)
    Assert.Equal(0.107118, s.Floor, 6)
    Assert.True(s.Rho <= 0.30 + 1e-9, sprintf "rho %f must stay under RhoMax" s.Rho)

[<Fact>]
let ``hole pressure under a lossy report never leaves the band`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.20
    // The shape that used to arm the retired W4 progress pump: holes with no custody ack.
    for _ in 1 .. 24 do
        WindowRedundancy.step c { quiet with WndHoles = 4.0; WndNackReports = 1.0 } s |> ignore
        Assert.True(s.Rho >= s.Floor - 1e-9, sprintf "rho %f fell under floor %f" s.Rho s.Floor)
        Assert.True(s.Rho <= 0.30 + 1e-9, sprintf "rho %f left the band" s.Rho)
    Assert.Equal(0L, s.BranchCounts.[7])

// ---- Regression guards for the adversarial counterexamples on the control law ----

[<Fact>]
let ``a lossless link is never charged a cold-start erasure it did not report`` () =
    // The state once seeded PeerErasure at 5 %, so a 0 %-loss link opened on a 0.106 physics
    // floor and spent 163 rounds walking it back down.
    let c = cfg 0.02 0.30 0.02 (1.0 / 16.0)
    let s = WindowRedundancy.initState 0.02
    Assert.Equal(0.0, s.PeerErasure)
    match WindowRedundancy.step c quiet s with
    | Hold -> ()
    | v -> failwithf "a cold lossless round must hold at the floor, got %A" v
    Assert.Equal(0.02, s.Rho, 12)
    Assert.Equal(0L, s.BranchCounts.[2])
    // And it stays parked: no erasure is ever invented, however many rounds pass.
    for _ in 1 .. 64 do
        WindowRedundancy.step c quiet s |> ignore
    Assert.Equal(0.0, s.PeerErasure)
    Assert.Equal(0.02, s.Rho, 12)
    Assert.Equal(0.02, s.Floor, 12)

[<Fact>]
let ``a non-finite peer report cannot poison the control state`` () =
    let c = cfg 0.02 0.30 0.05 1.0
    let s = WindowRedundancy.initState 0.12
    let poisoned =
        { PeerMean = nan
          PeerBurst = infinity
          WndHoles = nan
          WndNackReports = infinity }
    for _ in 1 .. 5 do
        WindowRedundancy.step c poisoned s |> ignore
    Assert.True(Double.IsFinite s.PeerErasure, "the erasure estimate must stay finite")
    Assert.True(Double.IsFinite s.Rho, "rho must stay finite")
    Assert.True(Double.IsFinite s.Floor && Double.IsFinite s.Limit, "the band must stay finite")
    Assert.True(s.Rho >= s.Floor - 1e-9 && s.Rho <= 0.30 + 1e-9,
                sprintf "a poisoned report must not push rho out of band: %f" s.Rho)

[<Fact>]
let ``a degenerate target hole count cannot invert or divide by zero`` () =
    // TargetHoles = 0 used to make the proportional error 0/0 (NaN) or +inf.
    let bad = { cfg 0.02 0.30 0.01 1.0 with TargetHoles = 0.0 }
    let s = WindowRedundancy.initState 0.12
    let ev = { quiet with WndHoles = 8.0; WndNackReports = 2.0 }
    WindowRedundancy.step bad ev s |> ignore
    Assert.True(Double.IsFinite s.Rho, "rho must stay finite under a zero target")
    Assert.True(s.Rho >= s.Floor - 1e-9 && s.Rho <= 0.30 + 1e-9,
                sprintf "rho must stay in the band under a zero target: %f" s.Rho)

[<Fact>]
let ``genuine rising loss just above the floor is not mistaken for a self-inflicted probe`` () =
    let c = cfg 0.02 0.30 0.01 1.0
    let s = WindowRedundancy.initState 0.116
    s.HistFill <- 8
    s.HistIdx <- 3
    s.RhoHist.[3] <- 0.06
    s.LossHist.[3] <- 0.02
    // Erasure really rose 2 % -> 5.5 %, lifting the physics floor to 0.115. rho sits just above
    // that raised floor: the protection was bought by real loss, not by padding, and rolling it
    // back would discard evidence and yield no reduction at all.
    match WindowRedundancy.step c (erasure 0.055 0.055) s with
    | SelfHarmRollback _ -> failwith "a real loss rise must never be treated as self-harm"
    | _ -> ()
    Assert.Equal(0L, s.BranchCounts.[4])
    Assert.True(s.Rho >= s.Floor - 1e-9, sprintf "rho %f must stay on the raised floor" s.Rho)
