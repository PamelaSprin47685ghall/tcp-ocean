namespace Tbt.Carrier

/// Pure path-health ranking: tier (`healthTier`) decides eligibility, rank
/// (`healthRank`) orders inside a tier. Zero captures, zero allocation — the
/// warm-round zero-byte assertion in BridgeTests covers every caller.
[<AutoOpen>]
module internal PathHealthRank =
    /// The one health source. Every path that owns a kernel socket declares `IPathHealth`;
    /// the rest (TUN, unit-test stubs) are neutral by definition, so this is one case and a
    /// fallback rather than a type ladder that has to grow with each new path kind.
    let healthOf (link: IPath) : PathHealth =
        match link with
        | :? IPathHealth as h -> h.Health
        | _ -> PathHealth.unknown

    let refreshPathHealth (link: IPath) (nowNs: int64) (minIntervalNs: int64) =
        match link with
        | :? IPathHealth as h -> h.RefreshHealth(nowNs, minIntervalNs)
        | _ -> ()

    /// Tier 0 = healthy Open with headroom (or neutral non-kernel path),
    /// Tier 1 = CWR / SACK Recovery / reordering / queueing: normal on a lossy link,
    /// Tier 2 = TCP_CA_Loss (a real RTO stall) only.
    ///
    /// `TCP_CA_Recovery` (3) and `TCP_CA_CWR` (2) are what Linux does continuously at 24 %
    /// packet loss while still carrying line rate. Treating them as sick put nearly every
    /// socket of the live 24 %-loss link into Tier 2, so the write loop skipped them all,
    /// output froze for seconds and `hskip` reached 28 million. Only a socket stuck in
    /// `TCP_CA_Loss` (4) is genuinely not moving right now.
    let healthTier (h: PathHealth) =
        if not h.Valid then 0
        // A path retransmitting more than it delivers is not "lossy but working": it spends
        // capacity without carrying payload (live: 1.09 retransmissions per byte sent, 14.3 %
        // of the queued bytes, cwnd 29, 205 kbit/s). Tier 2 lets the write loop skip it until
        // the kernel's retransmission count falls back below the line.
        elif h.CaState >= 4uy || h.RetransRate > 0.5 then 2
        elif h.CaState >= 2uy || h.Lost > 0u then 1
        elif h.CaState = 0uy && h.Retrans = 0u && h.RetransRate < 0.15
             && (h.CwndBytes = 0u || h.UnackedBytes < (h.CwndBytes * 9u) / 10u)
             && PathHealth.rttNearFloor h then 0
        else 1

    let healthRank (h: PathHealth) =
        if not h.Valid then 0L
        else
            let lossPenalty = int64 (h.RetransRate * 10000.0) * 1_000_000L
            let rttTerm = int64 h.RttUs
            // Stale rate evidence earns no ranking bonus: a path that was once fast
            // but stopped ACKing must not keep winning rank on its history.
            let rateBonus = if h.RateValid then min 500_000L (h.DeliveryRate / 1000L) else 0L
            lossPenalty + rttTerm - rateBonus

    // Calculate credits outside the batch loop so the compiler does not need to
    // infer these helpers inside the scheduler's large control-flow expression.
    let effectiveDeliveryRate (h: PathHealth) : int64 =
        if h.Valid && h.RateValid && h.DeliveryRate > 0L then
            int64 (float h.DeliveryRate * (1.0 - min 1.0 h.RetransRate))
        else 0L
