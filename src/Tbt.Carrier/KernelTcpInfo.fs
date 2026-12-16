/// Read the local sender's Linux TCP_INFO. These counters do not change TCP.
namespace Tbt.Carrier

open System
open System.Net.Sockets

/// Rates are bytes per second; times are microseconds. A negative value means
/// that the running kernel did not supply the field. RtoUs is the timer interval,
/// not the remaining time until its next expiry.
///
/// The first block is the 200-byte prefix every kernel since 2.6 returns. The
/// second block is the diagnostic tail that Linux 6.1 added; a shorter record
/// leaves those fields negative, so a reader must treat "unknown" differently
/// from "zero".
[<Struct>]
type KernelTcpInfo =
    { CwndBytes: int64
      SsthreshBytes: int64
      UnackedBytes: int64
      SendWindowBytes: int64
      NotSentBytes: int64
      RttUs: int64
      RtoUs: int64
      TotalRetrans: int64
      /// `tcpi_total_rto`: RTO expiries this socket has seen, SYN included.
      /// Linux 6.5 added it as `__u16` at byte 240, after `tcpi_snd_wnd`@228,
      /// `tcpi_rcv_wnd`@232 and `tcpi_rehash`@236. It is a real counter on the
      /// kernels this ships against; do not delete it as "undefined tail".
      TotalRto: int64
      CaState: int
      AppLimited: int64
      BytesAcked: int64
      DeliveryRate: int64
      PacingRate: int64
      BusyUs: int64
      RwndLimitedUs: int64
      SendBufferLimitedUs: int64
      /// Segments held in the SACK scoreboard, i.e. arrived but out of order.
      Sacked: int64
      /// Segments the sender has declared lost.
      Lost: int64
      /// Segments retransmitted in the current recovery episode.
      Retrans: int64
      /// Segments this socket has sent, the denominator of a retransmit ratio.
      SegsOut: int64
      /// The smallest RTT the kernel has measured. Comparing RttUs with this
      /// separates self-inflicted queueing from a genuine path change.
      MinRttUs: int64
      /// Delivery-rate samples, the BBR clock.
      Delivered: int64
      /// Data segments handed to the network, retransmissions excluded.
      DataSegsOut: int64
      BytesSent: int64
      BytesRetrans: int64
      /// Duplicate SACKs seen: the kernel had to infer a spurious retransmit.
      DsackDups: int64
      /// Reordering events seen: evidence for an adaptive RACK reordering window.
      ReordSeen: int64 }

/// Additive aliases kept for readers that name the segment counters by their
/// Linux spelling. Both spellings read the same snapshot field.
type KernelTcpInfo with
    member this.LostSegs = this.Lost
    member this.RetransSegs = this.Retrans

/// One reusable 280-byte read buffer per thread.
///
/// `struct tcp_info` is 248 bytes through `tcpi_total_rto_time` and 280 with the
/// kernel's tail padding, so a 256-byte buffer silently truncated the newest
/// fields. Allocating it per call cost 2048 arrays and 2048 `getsockopt` calls
/// per second on an idle 256-path server; a thread-local buffer makes the read
/// allocation-free without sharing a buffer across threads.
[<Sealed>]
type private TcpInfoScratch() =
    // Nullability is annotated because the repository enables `Nullable` with
    // warnings-as-errors: an uninitialized ThreadStatic field is null until the
    // first read on that thread.
    [<ThreadStatic; DefaultValue>]
    static val mutable private buffer: byte[] | null

    static member Get() : byte[] =
        match TcpInfoScratch.buffer with
        | null ->
            let fresh = Array.zeroCreate<byte> 280
            TcpInfoScratch.buffer <- fresh
            fresh
        | existing -> existing

module KernelTcpInfo =
    let private u32 (data: ReadOnlySpan<byte>) offset =
        if data.Length < offset + 4 then -1L
        else int64 (BitConverter.ToUInt32(data.Slice(offset, 4)))

    let private u64 (data: ReadOnlySpan<byte>) offset =
        if data.Length < offset + 8 then -1L
        else
            let value = BitConverter.ToUInt64(data.Slice(offset, 8))
            // Linux uses all bits set for an unlimited pacing rate.
            if value > uint64 Int64.MaxValue then -1L else int64 value

    /// The stable prefix and optional tails from include/uapi/linux/tcp.h.
    /// Check each field's end: old kernels return a shorter TCP_INFO record.
    let parse (data: ReadOnlySpan<byte>) =
        if data.Length < 104 then ValueNone
        else
            let mss = u32 data 16
            ValueSome
                { CwndBytes = u32 data 80 * mss
                  SsthreshBytes = u32 data 76 * mss
                  // This is unacked segments times MSS, not exact wire inflight.
                  UnackedBytes = u32 data 24 * mss
                  SendWindowBytes = u32 data 228
                  NotSentBytes = u32 data 144
                  RttUs = u32 data 68
                  RtoUs = u32 data 8
                  TotalRetrans = u32 data 100
                  // Byte 240, `__u16 tcpi_total_rto` (Linux 6.5+). A record that
                  // ends at 228 snd_wnd cannot carry it, so require 242 bytes.
                  TotalRto =
                    if data.Length < 242 then -1L
                    else int64 (BitConverter.ToUInt16(data.Slice(240, 2)))
                  CaState = int data.[1]
                  AppLimited = if data.Length < 168 then -1L else int64 (data.[7] &&& 1uy)
                  BytesAcked = u64 data 120
                  DeliveryRate = u64 data 160
                  PacingRate = u64 data 104
                  BusyUs = u64 data 168
                  RwndLimitedUs = u64 data 176
                  SendBufferLimitedUs = u64 data 184
                  // Without these counters a path cannot be ranked: there is no
                  // min-RTT to separate self-queueing from a real path change, no
                  // per-path retransmit ratio, and no reordering evidence.
                  Sacked = u32 data 28
                  Lost = u32 data 32
                  Retrans = u32 data 36
                  SegsOut = u32 data 136
                  MinRttUs = u32 data 148
                  Delivered = u32 data 192
                  DataSegsOut = u32 data 156
                  BytesSent = u64 data 200
                  BytesRetrans = u64 data 208
                  DsackDups = u32 data 216
                  ReordSeen = u32 data 220 }

    /// Called by diagnostics and by the path health sampler, never by the send
    /// gate. Reading once gives all fields from the same socket snapshot.
    let tryRead (socket: Socket) =
        if not Platform.current.Value.HasLinuxTcpInfo then ValueNone
        else
            try
                let buffer = TcpInfoScratch.Get()
                let count = socket.GetRawSocketOption(6, 11, Span buffer)
                if count <= 0 then ValueNone
                else parse (ReadOnlySpan(buffer, 0, count))
            with
            | :? SocketException -> ValueNone
            | :? ObjectDisposedException -> ValueNone

    let private number value = if value < 0L then "-" else string value

    /// SsthreshBytes is tcpi_snd_ssthresh times MSS, and Linux parks that counter at
    /// 0x7FFFFFFF to mean "no ceiling yet". A path that has never lost therefore prints
    /// 0x7FFFFFFF * 1380 = 2 963 527 432 860, a 2.96 TB congestion window that reads like a
    /// unit bug. It was misread here once already as a corrupted min_rtt, so the sentinel is
    /// now spelled out. No real ssthresh reaches 500 GB.
    let private ssthresh value =
        if value < 0L then "-"
        elif value > 500_000_000_000L then "inf"
        else string value

    /// Fixed order, documented in docs/cases/uplink-observation.md.
    let describePath (info: KernelTcpInfo) =
        [| info.CwndBytes; info.SsthreshBytes; info.UnackedBytes
           info.SendWindowBytes; info.NotSentBytes; info.RttUs; info.RtoUs
           info.TotalRetrans; info.TotalRto; int64 info.CaState
           info.AppLimited; info.DeliveryRate; info.PacingRate |]
        |> Array.mapi (fun i v -> if i = 1 then ssthresh v else number v)
        |> String.concat "/"

/// One aggregate snapshot. Any missing member makes that sum unknown; a known
/// partial sum would hide an old kernel or a path that closed during the read.
[<Sealed>]
type KernelTcpTotals() =
    let values = Array.zeroCreate<int64> 13
    let mutable count = 0
    let add index value =
        if value < 0L || values.[index] < 0L || Int64.MaxValue - values.[index] < value then values.[index] <- -1L
        else values.[index] <- values.[index] + value

    member _.Count = count
    member _.BytesAcked = values.[0]

    member _.Add(info: KernelTcpInfo voption) =
        count <- count + 1
        match info with
        | ValueNone -> Array.Fill(values, -1L)
        | ValueSome info ->
            add 0 info.BytesAcked
            add 1 info.CwndBytes
            add 2 info.UnackedBytes
            add 3 info.NotSentBytes
            add 4 info.DeliveryRate
            add 5 info.PacingRate
            add 6 info.TotalRetrans
            add 7 info.TotalRto
            add 8 info.BusyUs
            add 9 info.RwndLimitedUs
            add 10 info.SendBufferLimitedUs
            add 11 info.SendWindowBytes
            add 12 info.AppLimited

    member _.Describe() =
        let number index = if values.[index] < 0L then "-" else string values.[index]
        let rate index =
            if values.[index] < 0L then "-"
            else (float values.[index] * 8.0 / 1_000_000.0).ToString("F3", Globalization.CultureInfo.InvariantCulture)
        " kernel_paths=" + string count
        + " kernel_cwnd_b=" + number 1 + " kernel_unacked_b=" + number 2
        + " kernel_notsent_b=" + number 3 + " kernel_delivery_mbit=" + rate 4
        + " kernel_pacing_mbit=" + rate 5 + " kernel_retrans=" + number 6
        + " kernel_rto=" + number 7 + " kernel_busy_us=" + number 8
        + " kernel_rwnd_us=" + number 9 + " kernel_sndbuf_us=" + number 10
        + " kernel_send_window_b=" + number 11 + " kernel_app_limited=" + number 12

/// A cached snapshot of one carrier socket, refreshed by the session thread at
/// most once per interval. This is the whole input of health-aware path
/// selection: no `getsockopt` on the frame path, no allocation, and no shared
/// state between the session thread and the IO thread that owns the socket.
///
/// An unsigned field reports 0 when the kernel did not supply it; `Valid` says
/// whether the sample is complete, so a ranking never mistakes "unknown" for
/// "perfectly healthy".
[<Struct>]
type PathHealth =
    { SampledNs: int64
      CaState: byte
      RttUs: uint32
      MinRttUs: uint32
      CwndBytes: uint32
      UnackedBytes: uint32
      Lost: uint32
      Retrans: uint32
      TotalRetrans: uint32
      TotalRto: uint16
      DeliveryRate: int64
      BytesSent: uint64
      BytesRetrans: uint64
      NotSentBytes: int
      /// tcpi_bytes_acked: payload the peer has cumulatively ACKed, or -1 when
      /// the kernel does not supply it. Used to detect real ACK progress.
      BytesAcked: int64
      /// True when the kernel reports the connection was application-limited
      /// during the sampling interval.
      AppLimited: bool
      /// True only when this sample carries fresh rate evidence: either the
      /// first sample on this path, or BytesAcked advanced since the previous
      /// sample and the interval was not application-limited. A stale sample
      /// copies the kernel's held DeliveryRate unchanged and must not steer
      /// rate-aware gating or ranking.
      RateValid: bool
      /// Set only in the carrier's published health snapshot, on the last sending
      /// path while custody is outstanding and authenticated feedback is silent.
      FeedbackStalled: bool
      /// Retransmitted segments divided by sent segments between two samples,
      /// clamped to [0, 1]. Zero until a second sample exists.
      RetransRate: float
      Valid: bool }

module PathHealth =
    let unknown =
        { SampledNs = 0L
          CaState = 0uy
          RttUs = 0u
          MinRttUs = 0u
          CwndBytes = 0u
          UnackedBytes = 0u
          Lost = 0u
          Retrans = 0u
          TotalRetrans = 0u
          TotalRto = 0us
          DeliveryRate = 0L
          BytesSent = 0UL
          BytesRetrans = 0UL
          NotSentBytes = 0
          BytesAcked = -1L
          AppLimited = false
          RateValid = false
          FeedbackStalled = false
          RetransRate = 0.0
          Valid = false }

    /// Linux reports `tcpi_min_rtt = ~0U` while it holds no sample, and a short
    /// TCP_INFO record leaves the field at -1. Both mean "unknown", but they arrive
    /// as two different numbers, so a reader that tested `MinRttUs > 0u` treated the
    /// sentinel as a real 4294-second minimum RTT (and `MinRttUs * 3u` wrapped uint32).
    /// One boundary now decides: a minimum RTT is usable only inside (0, 60 s], which
    /// is far above any usable path and far below the sentinel. 60 s * 3 = 180 s cannot
    /// wrap uint32, so the `MinRttUs * 3u / 2u` comparisons are overflow-free.
    let [<Literal>] MaxValidMinRttUs = 60_000_000L

    /// The path's RTT has climbed to at least 3/2 of its own minimum: the queue in front of
    /// it, not the link, is holding the bytes. `MinRttUs = 0u` means "no sample" (see
    /// `minRtt`), so an unsampled path is never reported as inflated.
    ///
    /// This is the *statistic*: `publishClass` pairs it with a loss rate to count genuinely
    /// queueing paths. `rttNearFloor` below is the different question the health tier asks,
    /// and its boundary is `>=` against `<=` on purpose — a path exactly at 1.5 × minRTT is
    /// inflated for the statistic and still near its floor for tiering. Do not merge them.
    let rttInflated (h: PathHealth) = h.MinRttUs > 0u && h.RttUs >= h.MinRttUs * 3u / 2u

    /// The complement boundary used by `healthTier`: an unsampled path, or one whose RTT is
    /// still at or below 3/2 of its minimum, is not queueing. Kept as its own predicate so
    /// neither caller has to reproduce the 3/2 expression inline.
    let rttNearFloor (h: PathHealth) = h.MinRttUs = 0u || h.RttUs <= h.MinRttUs * 3u / 2u

    let private u32 (value: int64) =
        if value <= 0L then 0u
        elif value > int64 UInt32.MaxValue then UInt32.MaxValue
        else uint32 value

    let private u64 (value: int64) =
        if value <= 0L then 0UL else uint64 value

    /// A minimum RTT is a sample only inside (0, MaxValidMinRttUs]; every other value
    /// (−1 from a short record, 0, or the kernel's `~0U` "no sample" sentinel) is
    /// unknown and becomes 0u. That makes `MinRttUs = 0u <=> unknown` the single
    /// invariant every reader can rely on.
    let private minRtt (value: int64) =
        if value > 0L && value <= MaxValidMinRttUs then uint32 value else 0u

    let ofInfo (sampledNs: int64) (info: KernelTcpInfo) (retransRate: float) (rateValid: bool) =
        { SampledNs = sampledNs
          CaState = byte (max 0 (min 255 info.CaState))
          RttUs = u32 info.RttUs
          MinRttUs = minRtt info.MinRttUs
          CwndBytes = u32 info.CwndBytes
          UnackedBytes = u32 info.UnackedBytes
          Lost = u32 info.Lost
          Retrans = u32 info.Retrans
          TotalRetrans = u32 info.TotalRetrans
          TotalRto = uint16 (max 0L (min 65535L info.TotalRto))
          DeliveryRate = max 0L info.DeliveryRate
          BytesSent = u64 info.BytesSent
          BytesRetrans = u64 info.BytesRetrans
          NotSentBytes = int (max 0L (min (int64 Int32.MaxValue) info.NotSentBytes))
          BytesAcked = info.BytesAcked
          AppLimited = info.AppLimited = 1L
          RateValid = rateValid
          FeedbackStalled = false
          RetransRate = retransRate
          Valid = info.CwndBytes >= 0L && info.MinRttUs >= 0L && info.SegsOut >= 0L }


