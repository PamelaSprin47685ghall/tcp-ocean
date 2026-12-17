namespace Tbt.Carrier

open Tbt.Session

/// One session-level member of the client uplink RateGroup. Delivery for rate
/// samples is arrival evidence (WIN_ACK t_hi / UniqueArrived), not only
/// cumulative peer_ack: a later-seen step means the bottleneck already carried
/// those cells even if a hole still sits at the frontier. Inflight stays
/// custody-based so a hole cannot shrink the 1.25 BDP cap. Not kernel TCP ACK:
/// the kernel can ACK while the server decoder lags.
type internal SessionRateMember(session: Session, frameOf: unit -> int, uniqueOut: unit -> int64, wireOut: unit -> int64) =
    let mutable lastAck = 0UL
    let mutable lastSeen = 0UL
    let mutable lastNs = 0L
    interface IRateMember with
        // Unique payload still awaiting custody, not every BOOSTER copy: counting copies
        // against cwnd left the group unable to send after a repair burst.
        member _.Inflight =
            let fl = int64 (frameOf())
            int (max 0L (uniqueOut() - session.Tx.UniqueAcked * fl))
        member _.Delivered = session.Tx.UniqueArrived * int64 (frameOf())
        member _.CopyEstimate = max 0L (wireOut() - uniqueOut())
        // RateGroup.Service will not take a bw sample while minRTT is unknown.
        // Karn can skip every seal-to-custody sample when BOOSTERs start before
        // the first ack (8-path rtt400 sat at the 64-frame startup cap for 40 s
        // with pace_bw=0). Fall back to SRTT so the group can still estimate.
        member _.MinRttNs =
            // One predicate for "a baseline RTT sample exists". The sentinel is
            // represented exactly once inside TxHalf; asking HasMinRttNs here keeps a
            // second, drift-prone copy of `<> Int64.MaxValue` out of the carrier. The
            // production `minrtt_ms=-` incident was this same sentinel written three ways.
            if session.Tx.HasMinRttNs then session.Tx.MinRttNs else max 1L (int64 session.Tx.SrttNs)
        member _.LastDeliveredNs =
            if session.Tx.PeerAck > lastAck || session.Tx.PeerSeenHi > lastSeen then
                lastAck <- session.Tx.PeerAck
                lastSeen <- session.Tx.PeerSeenHi
                lastNs <- session.Clock.NowNs()
            lastNs
