namespace Tbt.Carrier

/// Pure accounting for the unpaced repair budget, the freshness window of a per-path BDP
/// sample and the BDP sum over a published health snapshot.
///
/// These are decisions the carrier makes about *numbers*, not about sockets, frames or
/// threads, so they live outside the scheduler: a unit test can call them with a synthetic
/// snapshot and no live session. The module name and the signatures are part of the tests'
/// contract (`Tbt.Carrier.SessionCarrierInternals`), so moving the code here changes only
/// which file it is compiled from.
module SessionCarrierInternals =
    let advanceRepairCredit (previous: int) (renderedRepair: bool) (renderedData: bool) =
        if renderedRepair then 0
        elif renderedData then previous + 1
        else previous

    /// Freshness window of a per-path BDP sample, in ns. refreshHealthAndRank refreshes
    /// `batch` paths per 50 ms tick and rotates its cursor, so one full sweep of `n` paths
    /// takes `ticks` ticks. The window is twice that period: a shorter one would
    /// systematically discard paths that merely wait their turn in the rotation, and a
    /// hardcoded constant would break as soon as the batch formula changed. No paths,
    /// no window.
    let freshnessWindowNs (paths: int) : int64 =
        if paths <= 0 then 0L
        else
            let batch = if paths <= 128 then paths else max 64 (paths / 3)
            let ticks = (paths + batch - 1) / batch
            int64 ticks * 2L * 50_000_000L

    /// Sum the capacity BDP (bytes) of the paths whose health sample is fresh enough to use:
    /// deliveryRate (B/s) times minRtt (us) over 1e6 for samples with a positive rate and
    /// min RTT whose age (now - SampledNs) lies in [0, window]. A negative age (clock stepped
    /// back) and an age beyond the window (clock jumped forward or the path stopped being
    /// sampled) are both excluded; a 0 here leaves the group cap on its plain product. Reads
    /// a published snapshot, so it allocates nothing.
    let freshBdpSumFromSnap (nowNs: int64) (windowNs: int64) (snap: struct (uint16 * PathHealth)[]) : int64 =
        let mutable sum = 0.0
        for i in 0 .. snap.Length - 1 do
            let struct (_, h) = snap.[i]
            if h.Valid && h.RateValid && h.DeliveryRate > 0L && h.MinRttUs > 0u then
                let age = nowNs - h.SampledNs
                if age >= 0L && age <= windowNs then
                    sum <- sum + float h.DeliveryRate * float h.MinRttUs / 1e6
        int64 sum
