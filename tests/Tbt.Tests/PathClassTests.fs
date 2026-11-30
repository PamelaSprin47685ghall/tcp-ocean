module Tbt.Tests.PathClassTests

open Xunit
open Tbt.Carrier

let private health rate retrans ca rtt minRtt demand =
    { PathHealth.unknown with
        Valid = true
        RateValid = rate > 0L
        DeliveryRate = rate
        RetransRate = retrans
        CaState = ca
        RttUs = rtt
        MinRttUs = minRtt
        NotSentBytes = if demand then 1 else 0
        SampledNs = 1L }

[<Fact>]
let ``a flat quiet rate is a policer candidate and a lossy rate is not`` () =
    let flat = Array.create 6 400_000L
    let quiet = PathClass.ofSamples flat 6 0.01 0uy true
    Assert.Equal(PathKind.Policed, quiet.Kind)
    Assert.Equal(400_000L, quiet.CapBps)
    // A flat rate alone may be application-limited; do not activate the gate.
    Assert.True(quiet.Confidence < 600)
    let lossy = PathClass.ofSamples flat 6 0.40 4uy true
    Assert.NotEqual(PathKind.Policed, lossy.Kind)
    let cold = PathClass.ofSamples flat 2 0.0 0uy true
    Assert.Equal(PathKind.Unknown, cold.Kind)

[<Fact>]
let ``uniform plateaus are not a shared bottleneck and correlated stalls are`` () =
    let policed = [| PathKind.Policed; PathKind.Policed; PathKind.Policed; PathKind.Unknown |]
    let kind, _ = PathClass.sessionHint policed 0 4 None
    Assert.Equal(PathKind.Unknown, kind)
    let noGain, _ = PathClass.sessionHint policed 0 4 (Some false)
    Assert.Equal(PathKind.Unknown, noGain)
    let confirmed, conf = PathClass.sessionHint policed 0 4 (Some true)
    Assert.Equal(PathKind.Policed, confirmed)
    Assert.True(conf >= 400)
    let mixed = [| PathKind.Physical; PathKind.Physical; PathKind.Policed |]
    let stalled, _ = PathClass.sessionHint mixed 3 3 (Some false)
    Assert.Equal(PathKind.Physical, stalled)
    let unknown, _ = PathClass.sessionHint [| PathKind.Unknown |] 0 1 None
    Assert.Equal(PathKind.Unknown, unknown)

[<Fact>]
let ``a plateau does not need a median outlier and rotation still runs when idle is false`` () =
    let h = health 500_000L 0.01 0uy 200_000u 180_000u true
    Assert.True(PathRefresher.IsPlateau(h, 0.05))
    Assert.False(PathRefresher.IsPlateau(h, 0.90))
    Assert.False(PathRefresher.IsPlateau({ h with RetransRate = 0.5 }, 0.05))
    let s = 1_000_000_000L
    let r = PathRefresher(60L * s, 1, 0, 1L, 4, 10L * s)
    let peers = [| struct (1us, h); struct (2us, h); struct (3us, h) |]
    for i in 1 .. 3 do r.NoteJoined(uint16 i, 0L)
    Assert.Empty(r.DueRotation(61L * s, peers, [| 2us |], true, true, 60L * s))
    Assert.Equal<uint16[]>([| 2us |], r.DueRotation(61L * s, peers, [| 2us |], true, false, 60L * s))

[<Fact>]
let ``rotation respects age and failed refresh retry for plateau and ordinary paths`` () =
    let h = health 500_000L 0.01 0uy 200_000u 180_000u true
    let s = 1_000_000_000L
    let r = PathRefresher(60L * s, 1, 0, s, 4, 10L * s)
    let peers = [| struct (1us, h) |]
    r.NoteJoined(1us, 0L)
    Assert.Empty(r.DueRotation(2L * s, peers, [| 1us |], true, false, 60L * s))
    Assert.Equal<uint16[]>([| 1us |], r.DueRotation(61L * s, peers, [| 1us |], true, false, 60L * s))
    r.OnFailed(1us, 61L * s)
    Assert.Empty(r.DueRotation(62L * s, peers, [| 1us |], true, false, 60L * s))
    Assert.Empty(r.DueRotation(63L * s, peers, [||], true, false, 60L * s))
    Assert.Equal<uint16[]>([| 1us |], r.DueRotation(71L * s, peers, [| 1us |], true, false, 60L * s))

[<Fact>]
let ``rotation defaults to age fallback for healthy mature paths`` () =
    let s = 1_000_000_000L
    let h = health 500_000L 0.01 0uy 200_000u 180_000u true
    let r = PathRefresher(60L * s, 2, 0, s, 4, 10L * s)
    let peers = [| struct (1us, h); struct (2us, h) |]
    r.NoteJoined(1us, 0L)
    r.NoteJoined(2us, s)
    Assert.Equal<uint16[]>([| 1us; 2us |], r.DueRotation(62L * s, peers, [||], true, false, 60L * s))

[<Fact>]
let ``rotation without age fallback leaves healthy mature paths alone`` () =
    let s = 1_000_000_000L
    let h = health 500_000L 0.01 0uy 200_000u 180_000u true
    let r = PathRefresher(60L * s, 2, 0, s, 4, 10L * s)
    let peers = [| struct (1us, h); struct (2us, h) |]
    r.NoteJoined(1us, 0L)
    r.NoteJoined(2us, 0L)
    Assert.Empty(r.DueRotation(61L * s, peers, [||], true, false, 60L * s, allowAgeFallback = false))

[<Fact>]
let ``rotation without age fallback selects only mature plateau paths`` () =
    let s = 1_000_000_000L
    let h = health 500_000L 0.01 0uy 200_000u 180_000u true
    let r = PathRefresher(60L * s, 3, 0, s, 4, 10L * s)
    let peers = [| struct (1us, h); struct (2us, h); struct (3us, h) |]
    r.NoteJoined(1us, 0L)
    r.NoteJoined(2us, 0L)
    r.NoteJoined(3us, 50L * s)
    Assert.Equal<uint16[]>([| 2us |], r.DueRotation(61L * s, peers, [| 3us; 2us |], true, false, 60L * s, allowAgeFallback = false))

[<Fact>]
let ``explicit age fallback rotates mature paths only when rotation is enabled and active`` () =
    let s = 1_000_000_000L
    let h = health 500_000L 0.01 0uy 200_000u 180_000u true
    let r = PathRefresher(60L * s, 2, 0, s, 4, 10L * s)
    let peers = [| struct (1us, h); struct (2us, h) |]
    r.NoteJoined(1us, 0L)
    r.NoteJoined(2us, s)
    Assert.Empty(r.DueRotation(62L * s, peers, [||], true, false, 0L, allowAgeFallback = true))
    Assert.Empty(r.DueRotation(62L * s, peers, [||], true, false, -s, allowAgeFallback = true))
    Assert.Empty(r.DueRotation(62L * s, peers, [||], false, false, 60L * s, allowAgeFallback = true))
    Assert.Empty(r.DueRotation(62L * s, peers, [||], true, true, 60L * s, allowAgeFallback = true))
    Assert.Equal<uint16[]>([| 1us; 2us |], r.DueRotation(62L * s, peers, [||], true, false, 60L * s, allowAgeFallback = true))


