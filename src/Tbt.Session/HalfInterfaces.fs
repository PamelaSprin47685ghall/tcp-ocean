namespace Tbt.Session

open System
open Tbt.Contracts
open Tbt.Wire

/// Immutable, bounded owner-thread diagnostic for one active step generation.
[<Struct>]
type TxCauseStep =
    { Step: uint64
      Used: int
      FirstDataMask: uint16
      RepairEverMask: uint16
      PeerKnownMask: uint16 }

/// Latest window-control input and session-cumulative decision counts, read on the owner thread.
[<Struct>]
type RhoControlSnapshot =
    { Rounds: int64
      Mean: float
      P95: float
      PeerErasure: float
      LossBase: float
      Holes: float
      Reports: float
      Floor: float
      Limit: float
      LastBranch: int
      BranchCounts: int64[]
      PreciseLanes: int64
      OtherLanes: int64
      UnknownLanes: int64
      /// Progress-per-byte efficiency EWMA: custody cells newly acknowledged per sealed
      /// cell. A diagnostic only — the control law reads the physics of the reported loss,
      /// never a progress heuristic, so parity is not held hostage to a noisy ratio.
      Eff: float }

/// Contract of the sending half; implementations retain ownership of their state.
type ITxHalf =
    abstract Rho: float
    abstract CellLoss: float
    abstract RhoControl: RhoControlSnapshot
    abstract QueueMemoryBytes: int64
    abstract QueuedBytes: int64
    abstract PeerAck: uint64
    abstract GrantLimit: uint64
    abstract Head: uint64
    abstract Queued: int
    abstract UrgentQueued: int
    abstract UrgentFull: int64
    abstract UrgentSteps: int64
    abstract UrgentSources: int64
    /// True while an interactive cell still waits: the urgent queue, or a step the full
    /// reserve pushed into overflow. A queue fact, not a peek into the bulk head.
    abstract InteractiveWaiting: bool
    /// Steps sealed; how many were partial (`small`) steps; the source symbols those seals
    /// carried. `SealedSources / SealedSteps` is the mean step width and `SmallSteps /
    /// SealedSteps` the fragmentation rate, each from an O(1) counter bumped in `seal`, so a
    /// stats line can say why goodput is short without a second instrumented build.
    abstract SealedSteps: int64
    abstract SmallSteps: int64
    abstract SealedSources: int64
    abstract CellsSent: int64
    abstract WindowParityFrames: int64
    abstract WindowRepairFrames: int64
    abstract WindowRepairRepeatFrames: int64
    /// Successful DATA seals partitioned by whether this identity was sealed before.
    abstract DataFirst: int64
    abstract DataRetry: int64
    /// Window-repair seals partitioned by the first repair of each identity.
    abstract RepairFirst: int64
    abstract RepairRepeat: int64
    /// Subset of RepairFirst that was also the first DATA seal for the identity.
    abstract RepairFirstWasDataFirst: int64
    /// Queued initial parity seals; a parity equation is not a per-slot event.
    abstract ParityInitial: int64
    /// Copy at most maxEntries active step generations on the owner thread.
    abstract CauseSteps: maxEntries: int -> struct (TxCauseStep[] * bool)
    abstract SealedCells: int64
    abstract DroppedAcked: int64
    abstract QueueHigh: int
    abstract UniqueAcked: int64
    abstract UniqueArrived: int64
    abstract UniqueRendered: int64
    /// True when the last TryRenderNext actually rendered a solicited repair (legacy repair
    /// queue or window repair). A repair attempt that Prepare invalidated and that fell through
    /// to ordinary DATA reports false, so the unpaced repair budget is not reset by it.
    abstract LastRenderedWasRepair: bool
    /// True when the last TryRenderNext rendered an INTERACTIVE cell (the urgent queue or its
    /// overflow). The carrier charges such a frame to the interactive reserve and to the
    /// interactive byte counters; a call that Prepare invalidated, or one whose candidate the
    /// urgent path emptied into bulk DATA, reports false. Same shape as
    /// `LastRenderedWasRepair`: the producer states what it produced, so the caller never has
    /// to infer a frame's class from queue state it can no longer observe.
    abstract LastRenderedWasInteractive: bool
    /// Sources in the step that is open right now, 0 when no step is half filled. An open step
    /// cannot render, so it is neither a candidate nor part of `WantsToSend`; a wait query that
    /// would otherwise report a long sleep must consult this and stay short, or the last cells
    /// of a burst wait out a whole timer before they are sealed.
    abstract OpenStepCells: int
    abstract CanFill: bool
    abstract CanFillUrgent: bool
    abstract CanFillClose: bool
    /// One ordinary-source clause, exposed so a stats snapshot can name which resource
    /// closed the gate without restating the expression and drifting from it.
    abstract FillStepOpen: bool
    abstract FillGrantRoom: bool
    abstract FillEncoderRoom: bool
    abstract FillQueueRoom: bool
    abstract NoteUrgentFull: unit -> unit
    abstract TryBeginSource: symbol: byref<Span<byte>> -> bool
    abstract TryBeginSource: symbol: byref<Span<byte>> * interactive: bool * ?forClose: bool -> bool
    abstract CommitSource: SourceEnvelope * bool -> uint64
    abstract Flush: unit -> unit
    /// Seal a partly filled INTERACTIVE step now, leaving an open bulk step untouched. The
    /// carrier calls this the moment a round's interactive bytes are read, so a ping is not
    /// held behind the rest of the round's bulk intake.
    abstract FlushUrgent: unit -> unit
    abstract OnPeerAck: uint64 * uint16 -> unit
    abstract InitialGrant: uint64 -> unit
    abstract OnPeerErasure: q16: uint16 * ?q95: uint16 -> unit
    abstract SrttNs: float
    abstract MinRttNs: int64
    /// True when a baseline RTT sample exists. `MinRttNs` returns Int64.MaxValue as its
    /// "no clean sample" sentinel; every consumer that compared against that literal asks
    /// this instead, so the sentinel has exactly one definition.
    abstract HasMinRttNs: bool
    /// Smoothed RTT (ns) of one path, pushed by the carrier each batch. Repair timers
    /// judge a step by the path that actually carried its copy, not by the session
    /// minimum: on a heterogeneous set the fastest path's minimum declared a healthy
    /// copy on a 400 ms path a proven hole long before it could arrive.
    abstract SetPathRtt: path: uint16 * rttNs: int64 -> unit
    /// Smallest RTT over the LIVE paths, pushed by the carrier once per batch from the
    /// kernel's own per-path minimum. This is the baseline of record for every deadline:
    /// the ack-sample buckets can stay unknown for an entire session, and when they did,
    /// `minrtt_ms` printed `-` in production and the adaptive erasure deadline never left
    /// its floor. Replaces the value rather than taking a monotone minimum, so a route
    /// change that raises the floor is visible instead of being masked forever by a stale
    /// historical low.
    abstract SetCarrierMinRtt: rttNs: int64 -> unit
    abstract RttSkipped: int64
    abstract RepairRepeats: int64
    abstract RepairWaitNs: float
    abstract NewRepair: bool with get, set
    abstract EvidenceRepair: bool with get, set
    abstract ReoWndNs: int64
    abstract PeerSeenHi: uint64
    abstract BoostersSent: int64
    abstract SpuriousRepairs: int64
    abstract OnPeerSeen: uint64 -> unit
    /// `suppressArm` states that the same WIN_ACK also carries an exact missing-slot mask
    /// (NACK bit 1 with a nonzero span). The decoded-bitmap evidence is still recorded —
    /// the peer facts it brings are unconditional — but the proven-hole fast path must not
    /// arm on it: the NACK that follows this call names the holes precisely, and arming here
    /// would ask for a whole step in the same breath. See `Session.onWinAck`.
    abstract OnPeerDecodedBitmap: uint64 * uint64 * uint64 * uint64 * uint64 * bool -> unit
    abstract OnNack: tLo: uint64 * span: int * deficit: int * missingMasks: uint64 -> unit
    abstract HeartbeatDue: bool
    abstract NextHeartbeatNs: int64
    abstract NextRepairNs: int64
    abstract RenderHeartbeat: Span<byte> * uint16 * uint64 * uint16 * uint16 -> unit
    abstract Prepare: unit -> unit
    abstract RepairWaiting: bool
    abstract HasCandidate: bool
    abstract Seal: Span<byte> * uint16 -> unit
    abstract NextCounter: uint64
    abstract LastOnPath: uint16 -> uint64
    abstract SetCutLimit: uint64 * uint64 -> unit
    abstract ClearCutLimit: unit -> unit
    abstract CanSeal: bool
    abstract CanSealPayload: bool
    abstract TryRenderNext: frame: Span<byte> * path: uint16 * ackLo: uint64 * grant: uint16 * erasureQ16: uint16 * ?allowRepair: bool -> bool
    abstract RenderFill: Span<byte> * uint16 * uint64 * uint16 * uint16 -> CellType
    abstract FillsSent: int64
    abstract CarrierWm: uint16 -> uint64

/// Receive counters (spec 6.6 failure targets).
[<Sealed>]
type RxCounters() =
    member val Cells = 0L with get, set
    member val FramingErrors = 0L with get, set
    member val ProtoErrors = 0L with get, set
    member val EnvelopeErrors = 0L with get, set
    member val Recovered = 0L with get, set
    member val Unsupported = 0L with get, set
    /// Parities given to the decoder, and parities dropped unused (spec 5.9 note in ParityHold).
    member val ParitiesUsed = 0L with get, set
    member val ParitiesUnused = 0L with get, set
    /// Cumulative erasure evidence for this receive direction, split by what proved it.
    ///
    /// `ErasureQ16` says how much was erased; these say why, which is the difference between
    /// a link that loses cells and a link that only delivers them out of order. A source the
    /// decoder had to rebuild is certain proof the cell did not arrive; a source marked late
    /// by the step clock alone is weaker, because normal multi-path queueing also puts a cell
    /// after its step's deadline. Splitting the two turns "reported loss is 0.24 on a lossless
    /// link" from an unattributable number into a measurement.
    ///
    /// All three are session-cumulative. The rate the controller reads is the 10 ms window in
    /// `ErasureQ16`/`ErasureP95Q16`, not a ratio of these; compare their deltas between two
    /// stats lines to see what the recent erasures were made of.
    member val TimelyDue = 0L with get, set
    member val ErasureRecovered = 0L with get, set
    member val ErasureLateClock = 0L with get, set
    /// Rebuilds withdrawn because the source's own DATA cell arrived inside the deadline.
    /// A rebuild means the decoder solved the slot by elimination before the cell showed up;
    /// the spec's erasure is "not delivered and authenticated before the deadline", so an
    /// arrival inside the deadline makes that rebuild a latency artefact, not an erasure.
    member val ErasureCancelled = 0L with get, set
    /// Sources booked into the 10 ms windows by `settlePendingSlot` — i.e. the deadline
    /// settlements of PENDING REBUILDS only.
    ///
    /// This is deliberately NOT the whole window. A source that arrives directly is booked by
    /// `observeTimely` (one accounted source, erased or not) and never passes through
    /// `settlePendingSlot`, so `Missing/Due` here is a strict subset of what `winDue`/
    /// `winErased` contain. Do not present it as the window's own total, and do not divide it
    /// and call the result the reported erasure rate: `ErasureQ16`/`ErasureP95Q16` are the
    /// window's answer, this pair only says how the rebuild part settled.
    ///
    /// `due` counts every accounted source of the settled step (missing + vindicated), `missing`
    /// only those whose cell never arrived by the deadline. `ErasureRecovered` above counts
    /// reports, not outcomes: a rebuild is reported before its deadline decides, and
    /// `ErasureCancelled` subtracts the ones a timely arrival vindicated.
    member val RebuildSettledDue = 0L with get, set
    member val RebuildSettledMissing = 0L with get, set

/// Backend-neutral receive operations and diagnostics.
type IRxHalf =
    abstract Counters: RxCounters
    abstract AckStepLo: uint64
    abstract Grant: uint16
    abstract ErasureQ16: uint16
    abstract ErasureP95Q16: uint16
    abstract P95Candidates: int
    abstract P95SmallWindows: int
    abstract P95PickDue: int
    abstract P95PickErased: int
    abstract EstimateFloor: uint64
    abstract EstimateFolds: int64
    abstract LastFoldedStep: uint64
    abstract LastFoldedExpected: int
    abstract LastFoldedReceived: int
    abstract PendingRows: int
    abstract FreeRows: int
    abstract RowsAllocated: int
    abstract StaleRows: int64
    abstract BaseStep: uint64
    abstract KConflicts: int64
    abstract SeenEnd: uint64
    abstract IsStepComplete: uint64 -> bool
    abstract Attach: FlowTable -> unit
    abstract FillDecodedBitmap: unit -> struct (uint64 * uint64 * uint64 * uint64)
    abstract MissingBitmaps: uint64 -> uint64
    abstract StepUndelivered: uint64 * int -> unit
    /// The sending half's windowed minimum RTT in nanoseconds (Int64.MaxValue before the
    /// first clean sample). The receiver judges "late" and "out of order" against the path's
    /// own RTT class, not a fixed constant: on a 400 ms carrier every TCP retransmission
    /// arrives later than any 30 ms-derived deadline, so a constant deadline reads normal
    /// arrivals as erasures and inflates the report the sender's parity law consumes.
    abstract SetMinRttNs: rttNs: int64 -> unit
    abstract Release: unit -> unit
    abstract Open: Span<byte> * uint16 -> Meta voption
    /// Open, also reporting the counter the frame authenticated under. The AEAD nonce carries
    /// that counter, so it identifies the frame exactly; a byref keeps the plain Open free.
    abstract OpenCounted: Span<byte> * uint16 * byref<uint64> -> Meta voption
    abstract OpenPre: Span<byte> * uint64 -> Meta voption
    abstract OnCoded: Meta * ReadOnlySpan<byte> * uint16 * int64 -> unit
    abstract Service: int64 -> unit
    abstract OnHeartbeat: uint64 -> unit
    abstract TryNack: int64 * byref<int> * byref<int> -> bool

