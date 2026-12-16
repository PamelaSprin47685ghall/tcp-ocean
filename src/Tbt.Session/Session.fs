/// One TBTun session at one end (spec 3.11, 6.9, 6.10): the sending half of one direction,
/// the receiving half of the other, and the flows. Single owner thread; no I/O here. The
/// host gives it whole frames from paths and asks it for frames when a path may send.
namespace Tbt.Session

open System
open System.Buffers.Binary
open System.Threading
open Tbt.Contracts
open Tbt.Codec
open Tbt.Crypto
open Tbt.Crypto.Bootstrap
open Tbt.Wire

type Role =
    | Client = 0
    | Server = 1

/// The session close transaction (spec 6.10a rule 6).
type CloseState =
    | Open = 0
    /// We sent SESSION_CLOSE and wait for SESSION_CLOSED.
    | Closing = 1
    /// The peer sent SESSION_CLOSE; our SESSION_CLOSED waits for its acknowledgement.
    | Draining = 2
    | Closed = 3

/// Why the close transaction reached its terminal state (rule 6).
///
/// `Closed` alone cannot tell a peer-confirmed close from a local retry limit, and those
/// are different facts to an operator: one means the peer agreed, the other means we gave
/// up. The reason is recorded once, when the state first becomes Closed, and is never
/// rewritten by a later tick.
type CloseOutcome =
    | NoneYet = 0
    /// We sent SESSION_CLOSE and the peer's SESSION_CLOSED arrived.
    | PeerConfirmed = 1
    /// The peer sent SESSION_CLOSE and our SESSION_CLOSED was acknowledged.
    | PeerResponseAcknowledged = 2
    /// The control retry limit passed without the peer's answer.
    | RetryExhausted = 3

/// PATH_CLOSE / PATH_CLOSED (spec 6.10a). A path_id stays blocked until the
/// transaction ends and the host notes a new join of that id.
type PathCloseState =
    | Idle = 0
    /// PATH_CLOSE was started or received; PATH_CLOSED is still in flight.
    | Closing = 1
    /// The transaction ended; the id is not reusable until NotePathJoined.
    | Closed = 2

[<Struct>]
type SessionConfig =
    { /// Parity ratio of full steps (spec 5.7).
      Rho: float
      /// Steps in the send window and in the decode window.
      WindowSteps: int
      /// Pending equations in the decoder.
      MaxRows: int
      /// Path id bound (256 bulk paths, 288 with lanes).
      MaxPaths: int
      /// Ordinary candidates that may wait before admitting a new bulk step.
      TxQueueCells: int
      /// Independent ordinary bulk admission threshold; a lower TxQueueCells still applies.
      OrdinaryQueueCells: int
      /// Per-flow byte credit; it is on only when caps bit8 and bit9 are both negotiated.
      Credit: CreditPolicy
      /// Per-step / evidence-driven repair scheduler (default off = main's span OnNack).
      NewRepair: bool
      /// Clock basis for window repair deadlines.
      RepairClockMode: RepairClockMode
      /// Parity ratio follows the cell loss this direction measures (NACK deficit
      /// over acked first copies). Off keeps the fixed `Rho`.
      FecAdaptive: bool
      /// Bounds and law of the adaptive ratio:
      /// target = clamp(RhoMin, RhoMax, RhoGain * loss / (1 - loss)).
      RhoMin: float
      RhoMax: float
      RhoFloor: float
      RhoGain: float
      /// EWMA time constant, in received frames, for the peer's erasure report.
      FecWindowCells: int }

module SessionConfig =
    let defaults =
        { Rho = 0.25; WindowSteps = 4096; MaxRows = 16384; MaxPaths = 288; TxQueueCells = 512
          OrdinaryQueueCells = 64
          Credit = CreditPolicy.defaults; NewRepair = false; RepairClockMode = RepairClockMode.Srtt
          // RhoMax 0.55: the hole-driven window controller cannot overrun this into a queueing
          // spiral because it only climbs while windows verifiably fail first-round decode; at 15 %
          // loss rho 0.55 leaves 0.3 % of windows undecoded against 7.4 % at the old 0.38 cap.
          // The legacy path keeps RhoGain-driven targets below the cap as before.
          // RhoMax 0.38 / RhoGain 1.05: the earlier 0.45/1.35 pair was sized from a *reported*
          // erasure that a queueing path inflates well above its physical loss (live: 16 % on the
          // wire, 0.32-0.64 reported, because a 32-path set queues past the cell deadline). With
          // gain 1.35 a 0.32 report already asks for 1.35*0.32/0.68 = 0.64 of parity, i.e. the cap,
          // and that parity is itself queue: 40 % extra frames on a link whose problem is queueing
          // is a self-feeding loop (live: rho 0.406, srtt 748-825 ms, probes p50 829 ms). 0.38 still
          // leaves 5-6 parities per 16 sources for genuine 24 % loss, and 1.05 keeps a 0 % link at
          // the floor.
          FecAdaptive = false; RhoMin = 0.01; RhoMax = 0.55; RhoFloor = 0.02; RhoGain = 1.05
          FecWindowCells = 64 }

    /// Both queue limits gate admission on every call and are compared, never clamped: a
    /// non-positive value would silently refuse every ordinary source, so the session would
    /// look alive with no bulk egress. Reject it at the boundary instead.
    let validateQueueLimits (c: SessionConfig) =
        if c.TxQueueCells < 1 then
            invalidArg "config" (String.Format("TxQueueCells must be at least 1 (got {0})", c.TxQueueCells))
        if c.OrdinaryQueueCells < 1 then
            invalidArg "config" (String.Format("OrdinaryQueueCells must be at least 1 (got {0})", c.OrdinaryQueueCells))

/// The negotiated result of the main handshake that a session needs.
[<Struct>]
type SessionParams =
    { Keys: SessionKeys
      Symbol: int
      Caps: uint16
      /// SERVER_INIT rx_win_grant0: the client may send up steps below it at once.
      Grant0: uint16 }

/// Geometry of the sliding-window codec, shared by the session and the CLI grant so the
/// initial window can never promise more steps than the receiver keeps.
module WindowGeometry =
    /// Steps (4-step windows x 16 slots) that fit the receiver's byte budget at this symbol
    /// size, capped at 128 windows and by the configured span. Raises when not even four
    /// windows fit: a window session at that MSS cannot stay inside MaxDecoderBytes.
    let stepsFor (symbolSize: int) (configuredSteps: int) =
        let perWindow = WindowCodec.decoderPayloadBytes WindowCodec.WindowSessionCodec.MaxSymbols symbolSize
        let fit = int (WindowCodec.WindowSessionCodec.MaxDecoderBytes / perWindow)
        if fit < 4 then
            invalidArg "symbolSize"
                (String.Format("window codec does not fit: {0}-byte symbols leave room for {1} windows", symbolSize, fit))
        min 128 (min (max 4 (configuredSteps / 4)) fit) * 4

[<Sealed>]
type private DecoderStore(decoder: ICodecDecoder) =
    interface ISourceStore with
        member _.Source(step, slot) = decoder.Source(step, slot)

/// Opens frames on an IO thread: authenticate and decrypt with a private copy of the
/// receive keys, reloaded whenever the session publishes a key change. A false result
/// leaves the frame as it was (the session thread then opens it the normal way, which
/// also covers a key installed after the copy was taken).
/// One atomic publication of the receive key material. The epoch travels inside the same
/// immutable value as the array, so a reader can never pair a new epoch with an old array
/// (or the reverse); the two-field publish this replaces could tear between them.
type RxKeysSnapshot = { Epoch: int; Material: struct (uint32 * uint64 * byte[])[] }

[<Sealed>]
type RxPreOpener(pre: CellPreOpener, current: unit -> RxKeysSnapshot) =
    let mutable seen = -1
    member _.TryOpen(frame: Span<byte>, path: uint16, counter: byref<uint64>) =
        let snap = current ()
        if snap.Epoch <> seen then
            pre.Keys.Load(snap.Material)
            seen <- snap.Epoch
        pre.TryDecrypt(frame, path, &counter)

[<Sealed>]
type Session(role: Role, p: SessionParams, port: IFlowPort, clock: IClock, config: SessionConfig) =
    do SessionConfig.validateQueueLimits config
    let s = p.Symbol
    let keys = p.Keys
    let client = role = Role.Client
    let txDir = if client then Direction.Up else Direction.Down
    let rxDir = if client then Direction.Down else Direction.Up
    /// Bit 11 plus the echoed window record: both ends run the sliding-window sparse GF(2)
    /// codec instead of the fixed-stride CodeGraph. The handshake already refused any peer
    /// that did not echo the same record (Handshake.windowAgreed), so the bit here is final.
    let windowMode = p.Caps &&& Caps.WindowCode <> 0us
    /// The step span of the window codec: 4-step windows inside the receiver's byte budget,
    /// capped at 128 windows. `WindowGeometry` is shared with the CLI so the granted initial
    /// window can never exceed what the session actually keeps.
    let effectiveSteps = if windowMode then WindowGeometry.stepsFor s config.WindowSteps else config.WindowSteps
    let windowWindows = effectiveSteps / 4
    // URG-1 aside, bulk steps use GF(16) up and GF(2) down unless DL16 is on (spec 5.6a).
    // The window codec is sparse GF(2) only.
    let fieldOf (d: Direction) =
        if windowMode then CodeField.Gf2
        elif d = Direction.Up || p.Caps &&& Caps.Dl16 <> 0us then CodeField.Gf16 else CodeField.Gf2
    let mask (hp: byte[]) : IHeaderMask =
        if p.Caps &&& Caps.HpMask = 0us then NoHeaderMask()
        else HeaderMasks.Create(p.Keys.Suite, ReadOnlySpan hp)
    let txKeys = KeyTable(p.Keys.Suite)
    let rxKeys = KeyTable(p.Keys.Suite)
    // Receive key material, published for the per-path pre-openers on IO threads:
    // a new array per change, then the epoch moves.
    let rxMaterial = ResizeArray<struct (uint32 * uint64 * byte[])>()
    /// Published receive key material paired with its epoch. Deliberately NOT named `rxKeys`:
    /// that name is the live KeyTable above, and a shadowing binding would silently capture it.
    let mutable rxKeySnapshot : RxKeysSnapshot = { Epoch = 0; Material = [||] }
    /// Single atomic publish: epoch and material change together or not at all. Only the
    /// owner thread writes; IO threads read one snapshot through `Volatile.Read`.
    let publishRx () =
        Volatile.Write(&rxKeySnapshot, { Epoch = rxKeySnapshot.Epoch + 1; Material = rxMaterial.ToArray() })
    do
        txKeys.Install(0u, ReadOnlySpan(if client then keys.UpKey 0u else keys.DownKey 0u), 0UL)
        let rx0 = Array.copy (if client then keys.DownKey 0u else keys.UpKey 0u)
        rxKeys.Install(0u, ReadOnlySpan rx0, 0UL)
        rxMaterial.Add(struct (0u, 0UL, rx0))
        publishRx ()
    let sealer = CellSealer(txDir, s, txKeys, mask (if client then keys.HpUp else keys.HpDown))
    let opener = CellOpener(rxDir, s, rxKeys, mask (if client then keys.HpDown else keys.HpUp))
    let encoder: ICodecEncoder =
        if windowMode then WindowStepEncoder(s, effectiveSteps) :> ICodecEncoder
        else Encoder((if client then keys.GraphSeedUp else keys.GraphSeedDown), s, config.WindowSteps) :> ICodecEncoder
    /// The window receiver has no legacy `ICodecDecoder` surface: it keeps its own
    /// authenticated snapshot metadata, custody and grant. Only one of the two exists.
    let windowDecoder =
        if windowMode then Some (WindowSnapshotDecoder(s, windowWindows, WindowCodec.WindowSessionCodec.MaxDecoderBytes)) else None
    /// The receive codec, chosen once. The sum type carries the invariant that exactly one
    /// decoder exists, so no call site has to pass a null sentinel for the absent one.
    let rxCodec : RxCodec =
        match windowDecoder with
        | Some wd -> WindowRx wd
        | None -> LegacyRx (Decoder((if client then keys.GraphSeedDown else keys.GraphSeedUp), s, config.WindowSteps, config.MaxRows) :> ICodecDecoder)
    let tx =
        TxHalf(txDir, s, fieldOf txDir, encoder, sealer, config.Rho, config.FecAdaptive,
               config.RhoMin, config.RhoMax, config.RhoFloor, config.RhoGain,
               config.FecWindowCells, config.MaxPaths, config.TxQueueCells, clock,
               useWindowCodec = windowMode, ordinaryQueueLimit = config.OrdinaryQueueCells,
               repairClockMode = config.RepairClockMode) :> ITxHalf
    do
        // The new per-step / evidence / tail-timer scheduler is opt-in. Off is
        // main's span OnNack exactly. When on, the server also uses RACK evidence.
        if config.NewRepair then
            tx.NewRepair <- true
            if not client then tx.EvidenceRepair <- true
    let rx: IRxHalf =
        match rxCodec with
        | WindowRx _ -> RxHalf(s, CodeField.Gf2, rxCodec, opener, effectiveSteps, config.MaxPaths) :> IRxHalf
        | LegacyRx _ -> RxHalf(s, fieldOf rxDir, rxCodec, opener, config.WindowSteps, config.MaxPaths) :> IRxHalf
    let both = Caps.FlowState ||| Caps.FlowState2
    let credit = { config.Credit with Enabled = config.Credit.Enabled && p.Caps &&& both = both }
    let hhfWindowNs = 100_000_000L
    let interactiveBytes = 16384
    let hhfStart: int64[] = Array.zeroCreate 256
    let hhfBytes: int[] = Array.zeroCreate 256
    let hhfLast: int[] = Array.zeroCreate 256
    let mutable beganInteractive = false
    let mutable reportedEncoder = -1L
    let mutable reportedDecoder = -1L
    let mutable reportedRows = -1L
    let mutable reportedFlow = -1L
    let mutable reportedTxQueues = -1L
    let mutable windowsShrunk = false
    let mutable interactiveSources = 0L
    /// Sources are borrowed from whichever decoder owns them; the flow table registers the
    /// bytes it keeps and the window receiver releases a window only once nothing holds it.
    let sourceStore: ISourceStore =
        match rxCodec with
        | WindowRx wd -> wd :> ISourceStore
        | LegacyRx d -> DecoderStore d :> ISourceStore
    let flows = FlowTable(port, sourceStore, Action<uint64, int>(fun t d -> rx.StepUndelivered(t, d)), credit)
    let governor = MemoryGovernor(MemTier.budgetBytes (MemTier.ofCaps p.Caps))
    let flowStatePeriodNs = 10_000_000L
    let snapshotPeriodNs = 1_000_000_000L
    let mutable stateSeq = 0u
    let mutable stateEpoch = 0u
    let mutable lastFlowStateNs = 0L
    let mutable lastSnapshotNs = 0L
    let mutable flowStateDue = false
    // A snapshot is frozen when it starts (spec 6.10b.3 rule 3), then sent page by page.
    let snapshot = Array.zeroCreate<FlowRecord> 256
    let mutable snapshotCount = 0
    let mutable snapshotSent = 0
    let mutable snapshotPage = 0
    let mutable snapshotSeq = 0u
    let mutable flowStatesSent = 0L
    let mutable flowStatesRejected = 0L
    let resets = Collections.Generic.Queue<int>()
    let reapReset = Action<int>(fun slot -> if flows.ResetPending slot then resets.Enqueue slot)
    let winAckPeriodNs = 10_000_000L
    let keepAliveNs = 1_000_000_000L
    let mutable lastAckLo = 0UL
    let mutable lastGrantLimit = 0UL
    let mutable lastSeenEnd = 0UL
    let mutable lastAckNs = 0L
    let mutable ackDue = false
    let mutable peerSeen = false
    /// Last tx.MinRttNs value injected into rx.SetMinRttNs (0 = never fed). Cached so an
    /// unchanged value costs no call and no reorder-tolerance push. The transmit half
    /// reports Int64.MaxValue until its first clean sample; that sentinel is filtered
    /// out here so the receive clock formula can never overflow.
    let mutable lastFedMinRttNs = 0L
    /// Window-mode erasure feedback is applied at most once per WIN_ACK period. A data
    /// frame can arrive thousands of times per second; feeding every header mean would
    /// collapse the control law's eight-round history and cooldown to a few milliseconds
    /// and would overwrite the authoritative WIN_ACK p95 tail with the header mean.
    /// Seeded one period in the past so a virtual clock reading 0 still admits the first
    /// frame, with no sentinel special case. Owner-thread only.
    let mutable lastErasureFedNs = -winAckPeriodNs
    let mutable fault = ""
    // Reliable control (spec 6.10a) and the session close transaction (op 7/8).
    let ctrl = ControlLog()
    let ctrlBody = Array.zeroCreate<byte> 16
    let mutable closeState = CloseState.Open
    let mutable closeOutcome = CloseOutcome.NoneYet
    let mutable closeSeq = 0u
    let mutable replySeq = 0u
    let mutable peerCloseReason = -1
    let mutable ctrlSent = 0L
    let mutable ctrlExecuted = 0L
    let mutable ctrlRejected = 0L
    // Rekey (spec 6.5.6): one outstanding PREPARE/READY/RETIRE per direction.
    let Rcut = 4096UL
    let rekeyReserve = 256UL
    let mutable rekeyAgeNs = 24L * 3600L * 1_000_000_000L
    let mutable rekeyCells = 1UL <<< 32
    let txKey (g: uint32) = if client then keys.UpKey g else keys.DownKey g
    let rxKey (g: uint32) = if client then keys.DownKey g else keys.UpKey g
    let mutable txCut = 0UL
    let mutable txAwaitingReady = false
    let mutable txNextGen = 0u
    let mutable retireSeq = 0u
    let mutable crossedCutNs = 0L
    let mutable genStartedNs = clock.NowNs()
    // Path close (spec 6.10a): one transaction per path_id.
    let pathState: PathCloseState[] = Array.zeroCreate config.MaxPaths
    let pathCloseSeq: uint32[] = Array.zeroCreate config.MaxPaths
    let pathReplySeq: uint32[] = Array.zeroCreate config.MaxPaths
    let pathGotClosed: bool[] = Array.zeroCreate config.MaxPaths
    let mutable pathClosePending = 0
    // CAPACITY_CHANGE (spec 6.10a op 6): this end's rx budget, and the peer's last announcement.
    let mutable rxBudget = int64 credit.PoolBytes
    let mutable peerRxBudget = UInt64.MaxValue
    let mutable capacitySeq = 0u
    // MSS_NOTICE (spec 6.10a op 9): last announced effective MSS per path_id.
    let pathMss: uint16[] = Array.zeroCreate config.MaxPaths
    let localPathMss: uint16[] = Array.zeroCreate config.MaxPaths
    let pathMssSeq: uint32[] = Array.zeroCreate config.MaxPaths
    let mutable winAcksSent = 0L
    // WIN_ACK cells that authenticated as cell type WinAck but whose head did not parse.
    // Without it "never arrived" and "arrived and unreadable" print identically: the frame
    // entered OnOpened, matched CellType.WinAck, and vanished in the else branch.
    let mutable winAcksRejected = 0L
    let mutable nackSpan = 0
    let mutable nackDeficit = 0
    let mutable lastNackNs = 0L
    do
        rx.Attach flows
        // The client may send at once within rx_win_grant0. The server sends no down step
        // before the first authenticated client cell gives a grant (DECISIONS.md D6).
        if client then tx.InitialGrant(uint64 p.Grant0)

    let noteAckSent (now: int64) =
        lastAckLo <- rx.AckStepLo
        lastGrantLimit <- rx.AckStepLo + uint64 rx.Grant
        lastSeenEnd <- rx.SeenEnd
        lastAckNs <- now
        ackDue <- false

    /// True when the advertisement differs from the last one written. The observed end
    /// belongs here: a stalled frontier with a young gap is refused a NACK, so without
    /// this term the receiver answers only the 1 s keep-alive, and the decoded bitmap
    /// that lets the sender repair a proven hole leaves up to a second late.
    let ackStateChanged () =
        rx.AckStepLo <> lastAckLo
        || rx.AckStepLo + uint64 rx.Grant <> lastGrantLimit
        || rx.SeenEnd <> lastSeenEnd

    let renderWinAck (frame: Span<byte>) (path: uint16) (now: int64) =
        let symbol = frame.Slice(Layout.SymbolOffset, s)
        // Selective ack and the burst quantile ride the fields the format already has
        // (spec 6.10). Leaving the bitmap at zero forced the sender to learn about every
        // hole from a NACK one round trip later, and sending the mean in the p95 slot hid
        // the bursts the FEC controller has to size for.
        // The timer grants an opportunity to request repair, not a range that can be
        // shifted to a later frontier. Recheck the window tracker at emission: its
        // frontier, observed end, deficit and masks must describe the same range.
        // Leave the timer's latch intact so a newly delayed gap is checked again.
        let mutable reportSpan = nackSpan
        let mutable reportDeficit = nackDeficit
        match windowDecoder with
        | Some wd when nackDeficit > 0 ->
            if wd.TryNackRange(now, &reportSpan) then
                reportDeficit <- max 1 (wd.Deficit(wd.Frontier, reportSpan))
            else
                reportSpan <- 0
                reportDeficit <- 0
        | _ -> ()
        let tLo = rx.AckStepLo
        let struct (bmp0, bmp1, bmp2, bmp3) = rx.FillDecodedBitmap()
        let head =
            { TLo = tLo; Deficit = uint16 reportDeficit; Span = byte (max 1 reportSpan)
              NackFlags = (if reportDeficit > 0 then 1uy else 0uy)
                          ||| (if reportDeficit > 0 && windowMode then 2uy else 0uy)
              ErasureMeanQ16 = rx.ErasureQ16; ErasureP95Q16 = rx.ErasureP95Q16
              THi = (if rx.SeenEnd > 0UL then rx.SeenEnd - 1UL else 0UL)
              RxTimeUs = uint64 (now / 1000L); PathCount = 0
              DecodedBitmap0 = bmp0; DecodedBitmap1 = bmp1; DecodedBitmap2 = bmp2; DecodedBitmap3 = bmp3
              CtrlAckHi = ctrl.AckHi; CtrlAckBitmap = ctrl.AckBitmap
              MissingMasks =
                  (if reportDeficit > 0 && windowMode then
                       let masks = rx.MissingBitmaps tLo
                       if reportSpan >= 4 then masks
                       else masks &&& ((1UL <<< (reportSpan * 16)) - 1UL)
                   else 0UL) }
        symbol.Clear()
        WinAck.writeHead head symbol
        // Render only, and only when the header actually carries a request: this is the point
        // where "the receiver decided to ask" becomes "a frame was built that asks".
        if Tbt.Contracts.TraceGate.On && (head.NackFlags &&& 1uy) <> 0uy then
            Tbt.Contracts.Trace.record
                Tbt.Contracts.Trace.NackRendered head.TLo (uint16 head.Span) (int head.Deficit)
        let meta =
            { Type = CellType.WinAck; Flags = MetaFlags.None; Slot = 0uy; StepUsed = 0uy; Aux = 0us
              RxWinGrant = rx.Grant; StepId = 0UL; AckStepLo = rx.AckStepLo; CarrierWm = tx.CarrierWm path
              KHist = 0u; ErasureQ16 = rx.ErasureQ16 }
        FrameMath.writeChunkHeader s frame
        Meta.write meta (frame.Slice(Layout.MetaOffset, Layout.MetaLength))
        frame.[frame.Length - 2] <- 13uy
        frame.[frame.Length - 1] <- 10uy
        // The counter the seal is about to consume: Seal bumps NextCounter, so reading after it
        // would name the next frame instead of this one.
        let sealedCounter = tx.NextCounter
        tx.Seal(frame, path)
        if Tbt.Contracts.TraceGate.On && (head.NackFlags &&& 1uy) <> 0uy then
            Tbt.Contracts.Trace.record
                Tbt.Contracts.Trace.NackFrameSealed sealedCounter path 0
        winAcksSent <- winAcksSent + 1L

    let renderCtrl (frame: Span<byte>) (path: uint16) (now: int64) =
        let symbol = frame.Slice(Layout.SymbolOffset, s)
        if ctrl.Pending > 0 && ctrl.TryRenderDue(now, int64 tx.SrttNs, symbol) then
            let meta =
                { Type = CellType.Ctrl; Flags = MetaFlags.None; Slot = 0uy; StepUsed = 0uy; Aux = 0us
                  RxWinGrant = rx.Grant; StepId = 0UL; AckStepLo = rx.AckStepLo; CarrierWm = tx.CarrierWm path
                  KHist = 0u; ErasureQ16 = rx.ErasureQ16 }
            FrameMath.writeChunkHeader s frame
            Meta.write meta (frame.Slice(Layout.MetaOffset, Layout.MetaLength))
            frame.[frame.Length - 2] <- 13uy
            frame.[frame.Length - 1] <- 10uy
            tx.Seal(frame, path)
            ctrlSent <- ctrlSent + 1L
            true
        else false

    let writeU32 (v: uint32) =
        BinaryPrimitives.WriteUInt32LittleEndian(Span(ctrlBody, 0, 4), v)

    let writePrepare (gen: uint32) (cut: uint64) =
        BinaryPrimitives.WriteUInt32LittleEndian(Span(ctrlBody, 0, 4), gen)
        BinaryPrimitives.WriteUInt64LittleEndian(Span(ctrlBody, 4, 8), cut)

    let writePathClose (path: uint16) (last: uint64) (reason: byte) =
        BinaryPrimitives.WriteUInt16LittleEndian(Span(ctrlBody, 0, 2), path)
        BinaryPrimitives.WriteUInt64LittleEndian(Span(ctrlBody, 2, 8), last)
        ctrlBody.[10] <- reason

    let writePathClosed (path: uint16) =
        BinaryPrimitives.WriteUInt16LittleEndian(Span(ctrlBody, 0, 2), path)

    let writeCapacity (budget: uint64) =
        Ctrl.writeCapacityBody budget (Span(ctrlBody, 0, 8))

    let writeMssNotice (path: uint16) (mss: uint16) =
        Ctrl.writeMssNoticeBody path mss (Span(ctrlBody, 0, 4))

    let pathFits (mss: uint16) = FrameMath.fitsOneSegment s (int mss)

    /// A notice is acceptable when the path_id is live, mss is nonzero, and either
    /// the session frame still fits one segment or STRADDLE_OK was negotiated.
    let mssAcceptable (path: uint16) (mss: uint16) =
        let i = int path
        uint32 i < uint32 config.MaxPaths
        && pathState.[i] = PathCloseState.Idle
        && mss > 0us
        && (pathFits mss || (p.Caps &&& Caps.StraddleOk) <> 0us)

    /// End the close transaction with its reason. The first terminal reason stands: a later
    /// tick may observe the same closed session again but must not relabel why it closed.
    let closeWith (reason: CloseOutcome) =
        closeState <- CloseState.Closed
        if closeOutcome = CloseOutcome.NoneYet then closeOutcome <- reason

    let markPath (i: int) (st: PathCloseState) =
        let was = pathState.[i]
        if was <> PathCloseState.Idle && st = PathCloseState.Idle then
            pathClosePending <- pathClosePending - 1
        elif was = PathCloseState.Idle && st <> PathCloseState.Idle then
            pathClosePending <- pathClosePending + 1
        pathState.[i] <- st

    let startRekey () =
        if closeState <> CloseState.Open || txAwaitingReady || retireSeq <> 0u
           || txKeys.Count <> 1 || txKeys.NewestGeneration = UInt32.MaxValue then false
        else
            let cut = tx.NextCounter + Rcut
            if cut < tx.NextCounter then false
            else
                txNextGen <- txKeys.NewestGeneration + 1u
                writePrepare txNextGen cut
                let seq = ctrl.Start(CtrlOp.KeyPrepare, ReadOnlySpan(ctrlBody, 0, 12))
                if seq = 0u then false
                else
                    txCut <- cut
                    txAwaitingReady <- true
                    crossedCutNs <- 0L
                    tx.SetCutLimit(cut, rekeyReserve)
                    true

    let startRetire () =
        if retireSeq <> 0u || txKeys.Count <> 2 then false
        else
            writeU32 txKeys.OldestGeneration
            let seq = ctrl.Start(CtrlOp.KeyRetire, ReadOnlySpan(ctrlBody, 0, 4))
            if seq = 0u then false
            else
                retireSeq <- seq
                txKeys.RetireOldest()
                true

    /// Execute one CTRL operation (rules 1, 2, 4). The acknowledgement rides the next WIN_ACK.
    let onCtrl (symbol: ReadOnlySpan<byte>) =
        let mutable h = Unchecked.defaultof<CtrlHead>
        if not (Ctrl.tryReadHead symbol &h) then ctrlRejected <- ctrlRejected + 1L
        else
            match ctrl.Arrive h.ControlSeq with
            | ControlArrival.Fresh ->
                let body = symbol.Slice(Ctrl.HeadLength, h.BodyLength)
                match h.Op with
                | CtrlOp.SessionClose ->
                    // Accept only with room for the reply (rule 5); else the peer retries.
                    if ctrl.CanReply then
                        replySeq <- ctrl.Reply(CtrlOp.SessionClosed, ReadOnlySpan.Empty)
                        peerCloseReason <- int symbol.[Ctrl.HeadLength]
                        ctrl.Executed h.ControlSeq
                        ctrlExecuted <- ctrlExecuted + 1L
                        if closeState = CloseState.Open then closeState <- CloseState.Draining
                | CtrlOp.SessionClosed ->
                    ctrl.Executed h.ControlSeq
                    ctrlExecuted <- ctrlExecuted + 1L
                    if closeSeq <> 0u then closeWith CloseOutcome.PeerConfirmed
                | CtrlOp.KeyPrepare ->
                    let next = BinaryPrimitives.ReadUInt32LittleEndian body
                    let cut = BinaryPrimitives.ReadUInt64LittleEndian(body.Slice 4)
                    let maxSeen = if opener.HasCommit then opener.RightEdge else 0UL
                    if not ctrl.CanReply then ()
                    elif rxKeys.Count <> 1 || next <> rxKeys.NewestGeneration + 1u
                         || next = 0u || cut <= maxSeen || cut <= rxKeys.NewestStart then
                        ctrlRejected <- ctrlRejected + 1L
                    else
                        let k = Array.copy (rxKey next)
                        rxKeys.Install(next, ReadOnlySpan k, cut)
                        rxMaterial.Add(struct (next, cut, k))
                        publishRx ()
                        writeU32 next
                        ctrl.Reply(CtrlOp.KeyReady, ReadOnlySpan(ctrlBody, 0, 4)) |> ignore
                        ctrl.Executed h.ControlSeq
                        ctrlExecuted <- ctrlExecuted + 1L
                | CtrlOp.KeyReady ->
                    let next = BinaryPrimitives.ReadUInt32LittleEndian body
                    if not txAwaitingReady || next <> txNextGen || txKeys.Count <> 1 then
                        ctrlRejected <- ctrlRejected + 1L
                    else
                        txKeys.Install(next, ReadOnlySpan(txKey next), txCut)
                        tx.ClearCutLimit()
                        txAwaitingReady <- false
                        genStartedNs <- clock.NowNs()
                        ctrl.Executed h.ControlSeq
                        ctrlExecuted <- ctrlExecuted + 1L
                | CtrlOp.KeyRetire ->
                    let g = BinaryPrimitives.ReadUInt32LittleEndian body
                    if rxKeys.Count <> 2 || g <> rxKeys.OldestGeneration then
                        ctrlRejected <- ctrlRejected + 1L
                    else
                        rxKeys.RetireOldest()
                        rxMaterial.RemoveAt 0
                        publishRx ()
                        ctrl.Executed h.ControlSeq
                        ctrlExecuted <- ctrlExecuted + 1L
                | CtrlOp.PathClose ->
                    let path = BinaryPrimitives.ReadUInt16LittleEndian body
                    let i = int path
                    if uint32 i >= uint32 config.MaxPaths then ctrlRejected <- ctrlRejected + 1L
                    elif not ctrl.CanReply then ()
                    else
                        writePathClosed path
                        let seq = ctrl.Reply(CtrlOp.PathClosed, ReadOnlySpan(ctrlBody, 0, 2))
                        pathReplySeq.[i] <- seq
                        pathCloseSeq.[i] <- 0u
                        pathGotClosed.[i] <- false
                        if pathState.[i] = PathCloseState.Idle then markPath i PathCloseState.Closing
                        ctrl.Executed h.ControlSeq
                        ctrlExecuted <- ctrlExecuted + 1L
                | CtrlOp.PathClosed ->
                    let path = BinaryPrimitives.ReadUInt16LittleEndian body
                    let i = int path
                    if uint32 i >= uint32 config.MaxPaths || pathState.[i] <> PathCloseState.Closing
                       || pathCloseSeq.[i] = 0u then
                        ctrlRejected <- ctrlRejected + 1L
                    else
                        pathGotClosed.[i] <- true
                        ctrl.Executed h.ControlSeq
                        ctrlExecuted <- ctrlExecuted + 1L
                | CtrlOp.CapacityChange ->
                    // The peer announces its rx budget. We record it; we do not
                    // retract our own issued grants. A stale seq is ACKed but does not roll back.
                    let budget = Ctrl.readCapacityBody body
                    if budget = 0UL then ctrlRejected <- ctrlRejected + 1L
                    else
                        if h.ControlSeq > capacitySeq then
                            peerRxBudget <- budget
                            capacitySeq <- h.ControlSeq
                        ctrl.Executed h.ControlSeq
                        ctrlExecuted <- ctrlExecuted + 1L
                | CtrlOp.MssNotice ->
                    let struct (path, mss) = Ctrl.readMssNoticeBody body
                    let i = int path
                    if not (mssAcceptable path mss) then ctrlRejected <- ctrlRejected + 1L
                    else
                        if h.ControlSeq > pathMssSeq.[i] then
                            pathMss.[i] <- mss
                            pathMssSeq.[i] <- h.ControlSeq
                        ctrl.Executed h.ControlSeq
                        ctrlExecuted <- ctrlExecuted + 1L
                | _ ->
                    // Not supported here: not executed and not acknowledged (rule 1).
                    ctrlRejected <- ctrlRejected + 1L
            | ControlArrival.Duplicate -> ()
            | _ -> ctrlRejected <- ctrlRejected + 1L
            ackDue <- true

    let nextSeq () =
        if stateSeq = UInt32.MaxValue then
            stateEpoch <- stateEpoch + 1u
            stateSeq <- 0u
        stateSeq <- stateSeq + 1u
        stateSeq

    let startSnapshot () =
        snapshotCount <- 0
        for slot in 0 .. 255 do
            if flows.Reportable slot then
                snapshot.[snapshotCount] <- flows.Record slot
                snapshotCount <- snapshotCount + 1
        snapshotSent <- 0
        snapshotPage <- 0
        snapshotSeq <- nextSeq ()

    let snapshotPending () = snapshotSeq <> 0u

    /// One FLOW_STATE page: the next snapshot page when one is open, else an increment
    /// with the flows whose limit grew.
    let renderFlowState (frame: Span<byte>) (path: uint16) =
        let symbol = frame.Slice(Layout.SymbolOffset, s)
        let room = FlowState.maxRecords s
        if snapshotPending () then
            let n = min room (snapshotCount - snapshotSent)
            let last = snapshotSent + n = snapshotCount
            FlowState.writeHead
                { Snapshot = true; LastPage = last; RecordCount = n; TotalFlows = snapshotCount
                  PageIndex = snapshotPage; StateSeq = snapshotSeq; StateEpoch = stateEpoch
                  SnapshotId = snapshotSeq; AllKindsKnown = true } symbol
            for i in 0 .. n - 1 do FlowState.writeFlow i snapshot.[snapshotSent + i] symbol
            snapshotSent <- snapshotSent + n
            snapshotPage <- snapshotPage + 1
            if last then snapshotSeq <- 0u
        else
            let seq = nextSeq ()
            let mutable n = 0
            let mutable slot = 0
            symbol.Clear()
            while n < room && slot < 256 do
                if flows.TakeReport slot then
                    FlowState.writeFlow n (flows.Record slot) symbol
                    n <- n + 1
                slot <- slot + 1
            // writeHead clears its span: give it the head bytes only.
            FlowState.writeHead
                { Snapshot = false; LastPage = false; RecordCount = n; TotalFlows = 0; PageIndex = 0
                  StateSeq = seq; StateEpoch = stateEpoch; SnapshotId = 0u; AllKindsKnown = true }
                (symbol.Slice(0, FlowState.HeadLength))
        let meta =
            { Type = CellType.FlowState; Flags = MetaFlags.None; Slot = 0uy; StepUsed = 0uy; Aux = 0us
              RxWinGrant = rx.Grant; StepId = 0UL; AckStepLo = rx.AckStepLo; CarrierWm = tx.CarrierWm path
              KHist = 0u; ErasureQ16 = rx.ErasureQ16 }
        FrameMath.writeChunkHeader s frame
        Meta.write meta (frame.Slice(Layout.MetaOffset, Layout.MetaLength))
        frame.[frame.Length - 2] <- 13uy
        frame.[frame.Length - 1] <- 10uy
        tx.Seal(frame, path)
        flowStatesSent <- flowStatesSent + 1L

    member _.Role = role
    /// Owner-thread snapshot of first-known window identities in the receive direction.
    member _.WindowKnownCauses =
        match windowDecoder with
        | Some wd -> struct (wd.KnownDirect, wd.KnownRecovered)
        | None -> struct (0L, 0L)
    /// Owner-thread snapshot of window codec payload, excluding object headers and other buffers.
    /// None means that the session uses the legacy codec.
    member _.WindowResidentPayloadBytes =
        match encoder, windowDecoder with
        | (:? WindowStepEncoder as we), Some wd ->
            let decoderBytes = wd.AllocatedBytes + int64 wd.IdleReservedCount * WindowCodec.decoderPayloadBytes 64 s
            ValueSome(struct (we.ResidentPayloadBytes, decoderBytes))
        | _ -> ValueNone
    /// The session failed (a protocol error of the peer, or an internal exception caught by
    /// the host): it is torn down instead of left stuck. Empty while healthy.
    member _.Fault = fault
    member _.Faulted = fault.Length > 0
    member _.Fail(reason: string) = if fault.Length = 0 then fault <- (if reason.Length > 0 then reason else "failed")
    member _.SymbolSize = s
    /// Start the close transaction (SESSION_CLOSE, spec 6.10a op 7). False when the
    /// session already closes or the log has no room.
    member _.Close(reason: byte) =
        if closeState <> CloseState.Open || closeSeq <> 0u then false
        else
            ctrlBody.[0] <- reason
            closeSeq <- ctrl.Start(CtrlOp.SessionClose, ReadOnlySpan(ctrlBody, 0, 1))
            if closeSeq <> 0u then closeState <- CloseState.Closing
            closeSeq <> 0u
    member _.CloseState = closeState
    /// Why the close ended, or NoneYet while it is still running. Diagnostic only: no
    /// decision in the session reads it.
    member _.CloseOutcome = closeOutcome
    /// The close transaction ended: the carrier may close the last path.
    member _.Closed = closeState = CloseState.Closed
    /// The reason byte of the peer's SESSION_CLOSE, or -1.
    member _.PeerCloseReason = peerCloseReason
    /// Start KEY_PREPARE for this direction (spec 6.5.6). Also used by the 2^32-cell / 24 h trigger.
    member _.BeginRekey() = startRekey()
    /// Test hook: lower the automatic rekey trigger (production is 2^32 cells or 24 h).
    /// R_cut stays 4096. Zero or a negative age leaves that trigger disabled.
    member _.SetRekeyTrigger(cells: uint64, ageNs: int64) =
        if cells > 0UL then rekeyCells <- cells
        if ageNs > 0L then rekeyAgeNs <- ageNs
    /// CutCounter of the outstanding or last started rekey, or 0.
    member _.RekeyCut = txCut
    member _.RekeyPending = txAwaitingReady
    member _.TxKeyCount = txKeys.Count
    member _.RxKeyCount = rxKeys.Count
    member _.TxGeneration = txKeys.NewestGeneration
    member _.RxGeneration = rxKeys.NewestGeneration
    /// Start PATH_CLOSE for path (spec 6.10a). False when the id is busy or the log is full.
    member _.BeginPathClose(path: uint16, reason: byte) =
        let i = int path
        if uint32 i >= uint32 config.MaxPaths || pathState.[i] <> PathCloseState.Idle
           || closeState = CloseState.Closed then false
        else
            writePathClose path (tx.LastOnPath path) reason
            let seq = ctrl.Start(CtrlOp.PathClose, ReadOnlySpan(ctrlBody, 0, 11))
            if seq = 0u then false
            else
                pathCloseSeq.[i] <- seq
                pathReplySeq.[i] <- 0u
                pathGotClosed.[i] <- false
                markPath i PathCloseState.Closing
                true
    member _.PathState(path: uint16) =
        let i = int path
        if uint32 i >= uint32 config.MaxPaths then PathCloseState.Closed else pathState.[i]
    /// Allow path_id reuse after the close transaction ended (a new JOIN of this id).
    member _.NotePathJoined(path: uint16) =
        let i = int path
        if uint32 i >= uint32 config.MaxPaths || pathState.[i] = PathCloseState.Closing then false
        elif pathState.[i] = PathCloseState.Idle then true
        else
            pathCloseSeq.[i] <- 0u
            pathReplySeq.[i] <- 0u
            pathGotClosed.[i] <- false
            pathMss.[i] <- 0us
            localPathMss.[i] <- 0us
            pathMssSeq.[i] <- 0u
            markPath i PathCloseState.Idle
            true
    /// Start CAPACITY_CHANGE: this end's new rx budget cap in bytes (spec 6.10a op 6).
    /// False when the cap cannot cover already issued commitments, the budget is 0,
    /// the session is closed, or the log is full. Issued RxLimit values are kept.
    member _.BeginCapacityChange(budget: uint64) =
        if closeState = CloseState.Closed || budget = 0UL then false
        else
            let cap = if budget > uint64 Int64.MaxValue then Int64.MaxValue else int64 budget
            if cap < flows.CommittedBytes then false
            else
                writeCapacity budget
                let seq = ctrl.Start(CtrlOp.CapacityChange, ReadOnlySpan(ctrlBody, 0, 8))
                if seq = 0u then false
                else
                    flows.TrySetBudgetCap cap |> ignore
                    rxBudget <- cap
                    true
    /// This end's current rx budget cap in bytes.
    member _.RxBudget = uint64 rxBudget
    /// The peer's last announced rx budget, or UInt64.MaxValue before any notice.
    member _.PeerRxBudget = peerRxBudget
    /// Start MSS_NOTICE for path (spec 6.10a op 9). Session S is unchanged.
    member _.BeginMssNotice(path: uint16, mss: uint16) =
        if closeState = CloseState.Closed || not (mssAcceptable path mss) then false
        else
            writeMssNotice path mss
            let seq = ctrl.Start(CtrlOp.MssNotice, ReadOnlySpan(ctrlBody, 0, 4))
            if seq = 0u then false
            else
                localPathMss.[int path] <- mss
                true
    /// Last MSS the peer announced for path, or 0 if none.
    member _.PathMss(path: uint16) =
        let i = int path
        if uint32 i >= uint32 config.MaxPaths then 0us else pathMss.[i]
    /// Last MSS this end announced for path, or 0 if none.
    member _.LocalPathMss(path: uint16) =
        let i = int path
        if uint32 i >= uint32 config.MaxPaths then 0us else localPathMss.[i]
    /// True when every known MSS for path still carries a session frame in one segment.
    /// An unset (0) MSS does not disqualify the path.
    member _.PathFitsOneSegment(path: uint16) =
        let i = int path
        if uint32 i >= uint32 config.MaxPaths then false
        else
            let peer = pathMss.[i]
            let local = localPathMss.[i]
            (peer = 0us || pathFits peer) && (local = 0us || pathFits local)
    member _.CtrlSent = ctrlSent
    member _.CtrlExecuted = ctrlExecuted
    member _.CtrlRejected = ctrlRejected
    member _.FrameLength = Layout.frameLength s
    member _.Keys = keys
    member _.Caps = p.Caps
    member _.Tx = tx
    member _.Clock = clock
    member _.NowNs() = clock.NowNs()
    member _.Rx = rx
    member _.Flows = flows
    member _.Governor = governor
    member _.MemTier = MemTier.ofCaps p.Caps
    member _.InteractiveSources = interactiveSources
    member _.WinAcksSent = winAcksSent
    member _.WinAcksRejected = winAcksRejected
    member _.Opener = opener
    /// Decode frontier t_lo of the receive half.
    member _.Frontier = rx.AckStepLo

    /// Receive pipeline for one whole data frame of path (spec 6.6). Returns the cell's
    /// authenticated carrier_wm, or UInt64.MaxValue when the frame did not authenticate.
    member this.OnFrame(path: uint16, frame: Span<byte>) : uint64 =
        let mutable counter = 0UL
        match rx.OpenCounted(frame, path, &counter) with
        | ValueNone -> UInt64.MaxValue
        | ValueSome m -> this.OnOpened(path, frame, m, counter)

    /// OnFrame for a frame a pre-opener already authenticated and decrypted.
    member this.OnFramePreOpened(path: uint16, frame: Span<byte>, counter: uint64) : uint64 =
        match rx.OpenPre(frame, counter) with
        | ValueNone -> UInt64.MaxValue
        | ValueSome m -> this.OnOpened(path, frame, m, counter)

    /// A pre-opener for one IO-thread path: its own mask, buffers and key copy, kept in
    /// step with the receive key table through the published snapshot.
    member _.CreatePreOpener() =
        let table = KeyTable(p.Keys.Suite)
        let pre = CellPreOpener(rxDir, s, table, mask (if client then keys.HpDown else keys.HpUp))
        RxPreOpener(pre, (fun () -> Volatile.Read(&rxKeySnapshot)))

    member private _.OnOpened(path: uint16, frame: Span<byte>, m: Meta, counter: uint64) : uint64 =
            peerSeen <- true
            let mutable winAck = Unchecked.defaultof<WinAckHead>
            let validWinAck =
                m.Type = CellType.WinAck
                && WinAck.tryReadHead (Span<byte>.op_Implicit (frame.Slice(Layout.SymbolOffset, s))) &winAck
            tx.OnPeerAck(m.AckStepLo, m.RxWinGrant)
            // A valid WIN_ACK normally repeats the header mean in its body. Apply that
            // observation once, with its p95, at the existing body feedback point.
            if windowMode then
                // The window control law steps once per observation. A WIN_ACK body is the
                // authoritative sample (mean and p95); the header mean on a data frame is
                // only a fallback for when no WIN_ACK is arriving, so it is rate limited to
                // one per WIN_ACK period. Without this gate a bulk data rate steps the law
                // thousands of times per second.
                if not validWinAck then
                    let now = clock.NowNs()
                    if now - lastErasureFedNs >= winAckPeriodNs then
                        tx.OnPeerErasure m.ErasureQ16
                        lastErasureFedNs <- now
            elif not validWinAck || winAck.ErasureMeanQ16 <> m.ErasureQ16 then
                tx.OnPeerErasure m.ErasureQ16
            flows.OnPeerAck tx.PeerAck
            match m.Type with
            | CellType.Data
            | CellType.Parity
            | CellType.Booster ->
                rx.OnCoded(m, Span<byte>.op_Implicit (frame.Slice(Layout.SymbolOffset, s)), path, clock.NowNs())
                rx.Release()
                // Two k for one step can never decode: fail now, not stall forever.
                if rx.KConflicts > 0L && fault.Length = 0 then fault <- "peer step_used conflict"
            | CellType.WinAck ->
                if validWinAck then
                    let h = winAck
                    ctrl.OnAck(h.CtrlAckHi, h.CtrlAckBitmap)
                    tx.OnPeerSeen h.THi
                    tx.OnPeerErasure(h.ErasureMeanQ16, q95 = h.ErasureP95Q16)
                    if windowMode then lastErasureFedNs <- clock.NowNs()
                    // This WIN_ACK may carry an exact missing-slot mask on the next line. When
                    // it does, the bitmap evidence is still recorded here (the peer facts are
                    // unconditional) but the proven-hole path must not arm: `OnNack` names the
                    // holes precisely, and arming in the same breath asked for a whole step.
                    tx.OnPeerDecodedBitmap(
                        h.TLo, h.DecodedBitmap0, h.DecodedBitmap1, h.DecodedBitmap2, h.DecodedBitmap3,
                        h.NackFlags &&& 1uy <> 0uy && h.Span > 0uy)
                    if h.NackFlags &&& 1uy <> 0uy then
                        let masks = if h.NackFlags &&& 2uy <> 0uy then h.MissingMasks else 0UL
                        // Authenticated inbound request, before the transmit half decides:
                        // recorded here so "never asked" and "asked and refused" differ.
                        if Tbt.Contracts.TraceGate.On then
                            Tbt.Contracts.Trace.record
                                Tbt.Contracts.Trace.NackReceived (uint64 h.TLo) (uint16 h.Span) (int h.Deficit)
                            // The exact frame, not just the step: this counter is the one the
                            // sender sealed under, so a reader can match it to that seal and
                            // tell "never authenticated here" apart from "never asked".
                            Tbt.Contracts.Trace.record
                                Tbt.Contracts.Trace.NackFrameAccepted counter path 0
                        tx.OnNack(h.TLo, int h.Span, int h.Deficit, masks)
                else winAcksRejected <- winAcksRejected + 1L
            | CellType.Heartbeat -> rx.OnHeartbeat m.StepId
            | CellType.Ctrl -> onCtrl (Span<byte>.op_Implicit (frame.Slice(Layout.SymbolOffset, s)))
            | CellType.FlowState when credit.Enabled ->
                let page = Span<byte>.op_Implicit (frame.Slice(Layout.SymbolOffset, s))
                let mutable h = Unchecked.defaultof<FlowStateHead>
                // A bad page is dropped whole (spec 6.10b.2). Absence of a flow means nothing
                // (rule 5), so each FLOW record stands alone and snapshots need no assembly.
                if FlowState.tryReadHead page &h then
                    // One page, one atomic decision: Flows validates every record against its
                    // own slot space before applying any of them (spec 6.10b.2).
                    if not (flows.OnPeerPage(h.StateEpoch, h.StateSeq, page, h.RecordCount, clock.NowNs())) then
                        flowStatesRejected <- flowStatesRejected + 1L
                else flowStatesRejected <- flowStatesRejected + 1L
            | _ -> ()
            m.CarrierWm

    /// True when a cell waits for a path.
    member _.WantsToSend =
        ackDue || (ctrl.Pending > 0 && ctrl.IsDue(clock.NowNs(), int64 tx.SrttNs))
        || (tx.CanSealPayload && (flowStateDue || (tx.Prepare(); tx.HasCandidate) || (peerSeen && tx.HeartbeatDue)))

    /// WIN_ACK, CTRL, FLOW_STATE, or heartbeat: not paced by the uplink group.
    member _.ControlWaiting =
        ackDue || (ctrl.Pending > 0 && ctrl.IsDue(clock.NowNs(), int64 tx.SrttNs))
        || (tx.CanSealPayload && (flowStateDue || (peerSeen && tx.HeartbeatDue)))

    /// A BOOSTER is at the front of the send queue (no control cell waits).
    member this.RepairWaiting = not this.ControlWaiting && tx.RepairWaiting

    member _.FlowStatesSent = flowStatesSent
    member _.FlowStatesRejected = flowStatesRejected

    /// Render and seal the next cell for path. False when nothing waits.
    /// `allowRepair` false skips BOOSTERs so a dry recovery reserve can still send new data.
    member this.TryProduce(path: uint16, frame: Span<byte>) = this.TryProduce(path, frame, true)
    member _.TryProduce(path: uint16, frame: Span<byte>, allowRepair: bool) =
        let now = clock.NowNs()
        let i = int path
        if uint32 i >= uint32 config.MaxPaths || pathState.[i] = PathCloseState.Closed then false
        elif not tx.CanSeal then false
        else
            let payload = pathState.[i] = PathCloseState.Idle && tx.CanSealPayload
            if ackDue && peerSeen then
                renderWinAck frame path now
                noteAckSent now
                true
            elif renderCtrl frame path now then true
            elif payload && flowStateDue then
                renderFlowState frame path
                lastFlowStateNs <- now
                flowStateDue <- snapshotPending ()
                true
            elif payload && tx.TryRenderNext(frame, path, rx.AckStepLo, rx.Grant, rx.ErasureQ16, allowRepair) then
                noteAckSent now
                true
            elif payload && peerSeen && tx.HeartbeatDue then
                tx.RenderHeartbeat(frame, path, rx.AckStepLo, rx.Grant, rx.ErasureQ16)
                true
            elif ackDue then
                renderWinAck frame path now
                noteAckSent now
                true
            else false

    /// Content for a whole-frame hole of path (borrowed shell, spec 6.7.2): BOOSTER, else an
    /// extra parity of the oldest unacknowledged step, else PAD; new cell_seq, flags FILL.
    member _.ProduceFill(path: uint16, frame: Span<byte>) =
        // Last 256 numbers of a rekey, and a path in PATH_CLOSE, must not take a
        // DATA/PARITY/BOOSTER/PAD (spec 6.5.6, 6.10a). False: the caller must not send
        // the buffer (it was not sealed).
        let i = int path
        if uint32 i < uint32 config.MaxPaths && pathState.[i] = PathCloseState.Idle && tx.CanSealPayload then
            tx.RenderFill(frame, path, rx.AckStepLo, rx.Grant, rx.ErasureQ16) |> ignore
            true
        else false

    /// Timers: WIN_ACK at most every 10 ms while the ack state changes, else every second.
    member _.Tick() =
        let now = clock.NowNs()
        tx.Prepare()
        // Close transaction (rule 6): our close ends with the peer's SESSION_CLOSED; the
        // peer's close ends when our SESSION_CLOSED is acknowledged or the retry limit passes.
        if ctrl.Pending > 0 && ctrl.CheckLimit now then
            // Unanswered past the retry limit: this is a local give-up, not a peer agreement.
            if closeState <> CloseState.Open then closeWith CloseOutcome.RetryExhausted
            elif fault.Length = 0 then fault <- "control retry limit"
        if closeState = CloseState.Draining && not (ctrl.Contains replySeq) then
            closeWith CloseOutcome.PeerResponseAcknowledged
        if txAwaitingReady && not tx.CanSeal && fault.Length = 0 then fault <- "rekey failed"
        if closeState = CloseState.Open && not txAwaitingReady && retireSeq = 0u && txKeys.Count = 1 then
            if now - genStartedNs >= rekeyAgeNs || tx.NextCounter - txKeys.NewestStart >= rekeyCells then
                startRekey() |> ignore
        if not txAwaitingReady && txKeys.Count = 2 && retireSeq = 0u && tx.NextCounter >= txCut then
            if crossedCutNs = 0L then crossedCutNs <- now
            elif now - crossedCutNs >= 3L * int64 tx.SrttNs then startRetire() |> ignore
        if pathClosePending > 0 then
            for i in 0 .. config.MaxPaths - 1 do
                if pathState.[i] = PathCloseState.Closing then
                    let initiated = pathCloseSeq.[i] <> 0u
                    let replied = pathReplySeq.[i] <> 0u
                    if initiated && pathGotClosed.[i] && not (ctrl.Contains pathCloseSeq.[i]) then
                        markPath i PathCloseState.Closed
                    elif replied && not (ctrl.Contains pathReplySeq.[i]) then
                        markPath i PathCloseState.Closed
        rx.Service now
        rx.Release()
        // Reclaim half-open flows. tryClose needs both directions done, and a peer that drops
        // its connection without a FIN leaves a slot Active forever, still charged for its C0
        // of the shared pool. Live: flows=55 with zero established sockets, a live flow capped
        // at C0, the carrier buffer full and the peer's cwnd at 1-2 MSS. A minute is far above
        // any carrier RTT seen live, and Reap refreshes on byte progress, so a slow flow lives.
        // Reclaim half-open flows only; live full-duplex flows are never cut on silence.
        // If our send side has not yet sent FIN/RST, queue an RST so the peer closes too.
        flows.Reap(now, 60_000_000_000L, reapReset)
        // StepRing allocates capacity * 16 * symbol once and never returns it.
        // Decoder rows have no public byte owner, so they are not guessed.
        // PoolUsed is a credit promise and is never reported as memory.
        // ReserveBytes is the delivery queue's rented chunks, not its credit commitment.
        let stride = int64 encoder.SymbolSize * int64 Tbt.Codec.CodeGraph.SlotsPerStep
        let encoderBytes = stride * int64 encoder.Capacity
        // Window mode owns its matrix accounting (the custody pool); there is no ring decoder.
        let decoderBytes = if windowMode then 0L else stride * int64 config.WindowSteps
        let flowBytes = flows.ReserveBytes
        let rowBytes =
            match windowDecoder with
            | Some wd -> wd.AllocatedBytes
            | None -> match rxCodec with LegacyRx d -> d.RowMemoryBytes | WindowRx _ -> 0L
        if encoderBytes <> reportedEncoder then
            governor.Report(GovernorModules.EncoderRing, encoderBytes)
            reportedEncoder <- encoderBytes
        if decoderBytes <> reportedDecoder then
            governor.Report(GovernorModules.DecoderRing, decoderBytes)
            reportedDecoder <- decoderBytes
        if rowBytes <> reportedRows then
            governor.Report(GovernorModules.DecoderRows, rowBytes)
            reportedRows <- rowBytes
        if flowBytes <> reportedFlow then
            governor.Report(GovernorModules.FlowRxBuffers, flowBytes)
            reportedFlow <- flowBytes
        // Candidate queue slots, not encoder symbols. Reporting the same payload twice
        // would trip pressure while the bytes have one owner.
        let txQueueBytes = tx.QueueMemoryBytes
        if txQueueBytes <> reportedTxQueues then
            governor.Report(GovernorModules.TxQueues, txQueueBytes)
            reportedTxQueues <- txQueueBytes
        let shrink = governor.Order.ShrinkNewWindows
        if shrink <> windowsShrunk then
            // C0 stops future growth. MaxValue restores the configured ceiling.
            // SetNewWindowCap does not rewrite an RxLimit already promised.
            flows.SetNewWindowCap(if shrink then CreditPolicy.C0 else Int32.MaxValue)
            windowsShrunk <- shrink
        let changed = ackStateChanged ()
        // Feed the transmit half's per-path minimum RTT into the receive clock so the
        // erasure deadline and the reorder tolerance judge lateness against the path's
        // own RTT class instead of a fixed constant (spec: 400 ms carriers otherwise
        // read every kernel retransmission as loss). Int64.MaxValue is the transmit
        // half's "no clean sample yet" sentinel and must never reach the formula.
        let minRtt = tx.MinRttNs
        if tx.HasMinRttNs && minRtt > 0L && minRtt <> lastFedMinRttNs then
            rx.SetMinRttNs minRtt
            lastFedMinRttNs <- minRtt
        if (changed && now - lastAckNs >= winAckPeriodNs) || now - lastAckNs >= keepAliveNs then ackDue <- true
        // A NACK is state: repeat it every 10 ms while the frontier lacks rank (spec 5.8).
        if now - lastNackNs >= winAckPeriodNs then
            let mutable span = 0
            let mutable deficit = 0
            if rx.TryNack(now, &span, &deficit) then
                nackSpan <- span
                nackDeficit <- deficit
                lastNackNs <- now
                ackDue <- true
                // Local handoff only: the frame that carries this is rendered below.
                if Tbt.Contracts.TraceGate.On then
                    Tbt.Contracts.Trace.record
                        Tbt.Contracts.Trace.NackRequested (uint64 rx.AckStepLo) 0us deficit
            else nackDeficit <- 0
        // FLOW_STATE (spec 6.10b.4, FST-1): changes at most every 10 ms, a snapshot every 1 s.
        if credit.Enabled && not flowStateDue then
            if now - lastSnapshotNs >= snapshotPeriodNs && (flows.ReportsDue > 0 || flows.RxActive > 0) then
                lastSnapshotNs <- now
                startSnapshot ()
                flowStateDue <- true
            elif flows.ReportsDue > 0 && now - lastFlowStateNs >= flowStatePeriodNs then
                flowStateDue <- true

    /// Only failure deadlines pause while no path can carry a reply. Do not
    /// rewind the wire clock, key age, send counters or repair deadlines.
    member _.ResumeTransport(outageNs: int64) =
        if outageNs > 0L then
            ctrl.ResumeAfter outageNs
            for i in 0 .. flows.SlotCount - 1 do
                let f = flows.[i]
                if f.Active && f.IdleSinceNs > 0L then
                    f.IdleSinceNs <- f.IdleSinceNs + outageNs

    /// Microseconds until a protocol timer needs this thread: WIN_ACK, NACK,
    /// FLOW_STATE, control retransmission, or a heartbeat. -1 when nothing is
    /// pending. A wait can then block on descriptors and wake exactly at the next
    /// deadline, instead of re-running the loop on a fixed interval.
    member _.NextTimerUs() =
        let now = clock.NowNs()
        let mutable next = Int64.MaxValue
        let at (deadline: int64) = if deadline < next then next <- deadline
        // A stamp of 0 means the timer has never fired. Adding a period to it would
        // name an instant long in the past, and the caller would treat that as "run
        // now" on every round: a spin. An unset timer starts counting from now.
        let stampOr (stamp: int64) (period: int64) = if stamp <= 0L then now + period else stamp + period
        if ackDue then next <- now
        elif peerSeen || rx.AckStepLo > 0UL then
            let changed = ackStateChanged ()
            at (stampOr lastAckNs (if changed then winAckPeriodNs else keepAliveNs))
        if nackDeficit > 0 then at (stampOr lastNackNs winAckPeriodNs)
        if credit.Enabled && not flowStateDue then
            if flows.ReportsDue > 0 then at (stampOr lastFlowStateNs flowStatePeriodNs)
            if flows.ReportsDue > 0 || flows.RxActive > 0 then at (stampOr lastSnapshotNs snapshotPeriodNs)
        at tx.NextRepairNs
        if peerSeen && tx.CanSealPayload then at tx.NextHeartbeatNs
        if ctrl.Pending > 0 then at (now + 10_000_000L)
        if next = Int64.MaxValue then -1L
        elif next <= now then 0L
        else max 1L ((next - now + 999L) / 1000L)

    // ---- local flows ------------------------------------------------------------------

    /// Client: a new local connection. False when all 256 slots are busy.
    member _.TryOpenFlow(slot: byref<int>) =
        if governor.Order.RejectNewFlows then false else flows.TryAllocate(&slot)

    /// Bytes slot may still send under the peer's flow limit.
    member _.FlowRoom(slot: int) = flows.TxRoom slot

    /// True while the tx side of slot takes bytes.
    member _.FlowSending(slot: int) = flows.[slot].Active && not flows.[slot].TxEndSent

    member _.CanFill = tx.CanFill
    member _.CanFillInteractive = tx.CanFillUrgent
    member _.CanFillClose = tx.CanFillClose

    /// Heavy-hitter filter (spec 16.1, HHF): a flow is interactive while it sent at most
    /// InteractiveBytes in the current and in the last 100 ms window.
    member _.IsInteractive(slot: int) =
        let now = clock.NowNs()
        let age = now - hhfStart.[slot]
        let current, last =
            if age >= 2L * hhfWindowNs then 0, 0
            elif age >= hhfWindowNs then 0, hhfBytes.[slot]
            else hhfBytes.[slot], hhfLast.[slot]
        current <= interactiveBytes && last <= interactiveBytes

    /// The user-byte area (S - 16 bytes) of the next source. False when window or grant is full.
    member _.TryBeginSource(app: byref<Span<byte>>) =
        let mutable symbol = Span<byte>.Empty
        beganInteractive <- false
        if governor.Order.StopIntake then false
        elif tx.TryBeginSource(&symbol) then
            app <- symbol.Slice Layout.EnvelopeLength
            true
        else false

    /// A FIN or RST source: uses the close reserve (spec 6.10b.4) and an interactive step
    /// (spec 16.3) so a full bulk queue cannot hold up the end of a flow.
    member this.TryBeginSourceClose(app: byref<Span<byte>>) =
        let mutable symbol = Span<byte>.Empty
        beganInteractive <- false
        if tx.TryBeginSource(&symbol, true, true) then
            beganInteractive <- true
            app <- symbol.Slice Layout.EnvelopeLength
            true
        else false

    /// As TryBeginSource, for slot: an interactive flow uses the interactive reserve and its
    /// step goes before bulk cells (spec 16.3).
    member this.TryBeginSourceFor(slot: int, app: byref<Span<byte>>) =
        // An interactive flow prefers the reserve; a full reserve still admits the source
        // on the bulk path. Charge NoteUrgentFull only when such a source was actually
        // admitted - a retry that admits nothing must not inflate the overflow counter.
        let wantUrgent = this.IsInteractive slot
        let canUrgent = wantUrgent && tx.CanFillUrgent
        let mutable symbol = Span<byte>.Empty
        if governor.Order.StopIntake && not wantUrgent then false
        elif tx.TryBeginSource(&symbol, canUrgent) then
            if wantUrgent && not canUrgent then tx.NoteUrgentFull()
            beganInteractive <- canUrgent
            app <- symbol.Slice Layout.EnvelopeLength
            true
        else
            // Back-pressure: CommitSource never runs, so the HHF window would age out
            // and whitewash a stalled heavy hitter into an interactive flow. Nudge the
            // window forward (keeping the heavy byte total in the last window) so the
            // flow stays non-interactive across the stall.
            if not wantUrgent then
                let now = clock.NowNs()
                let age = now - hhfStart.[slot]
                if age >= hhfWindowNs then
                    hhfLast.[slot] <- max hhfBytes.[slot] hhfLast.[slot]
                    hhfStart.[slot] <- now - (age % hhfWindowNs)
            false

    /// Commit the source begun last: len user bytes of slot; fin ends the stream.
    member _.CommitSource(slot: int, len: int, fin: bool) =
        let e = flows.NextEnvelope(slot, len, fin)
        // Meter the flow's bytes in 100 ms windows.
        let now = clock.NowNs()
        let age = now - hhfStart.[slot]
        if age >= hhfWindowNs then
            hhfLast.[slot] <- (if age >= 2L * hhfWindowNs then 0 else hhfBytes.[slot])
            hhfBytes.[slot] <- 0
            hhfStart.[slot] <- now
        hhfBytes.[slot] <- hhfBytes.[slot] + len
        let interactive = beganInteractive
        beganInteractive <- false
        if interactive then interactiveSources <- interactiveSources + 1L
        let t = tx.CommitSource(e, interactive)
        if Tbt.Contracts.TraceGate.On then
            // Opt-in send-side pairing, the mirror of Bind/Deliver on the receive side:
            // `Fill` names the encoding step these bytes entered (path = flow slot,
            // aux = generation), `Put` carries the flow's cumulative stream offset AFTER this
            // source, so consecutive `Put` deltas for one (slot, generation) are exactly the
            // byte range the preceding `Fill` explains.
            //
            // Why here: this member is the single funnel for every send path — OPEN
            // (FlowBridge.TryAdd), bulk reads (FlowBridge.Read) and close (Error: unclosed) —
            // and it is the only place where the envelope's flow identity and the encoder's
            // step number coexist. `Seal` alone cannot serve, because it is recorded for
            // urgent/interactive steps only, so a bulk step had no send-side record at all.
            // Cost with the gate off: one static load, no allocation, no branch taken further.
            Tbt.Contracts.Trace.record Tbt.Contracts.Trace.Fill t (uint16 e.FlowSlot) (int e.FlowGeneration)
            Tbt.Contracts.Trace.record
                Tbt.Contracts.Trace.Put
                (e.StreamOffset + uint64 e.RealLength)
                (uint16 e.FlowSlot)
                (int e.FlowGeneration)
        if e.Flags &&& (StreamFlags.Fin ||| StreamFlags.Rst) <> StreamFlags.None then flows.NoteEndStep(slot, t)

    /// The local connection of slot failed: deliver nothing more, send RST.
    member _.FailFlow(slot: int) =
        flows.Fail slot
        if flows.ResetPending slot then resets.Enqueue slot

    /// The local connection of slot may take bytes again.
    member _.PumpFlow(slot: int) =
        flows.Pump slot
        rx.Release()

    /// Drain the reserved bytes of every flow. The owner thread calls this once per service
    /// round: reserved custody is not in the bridge's writable set, so no socket event will
    /// ever ask for it (see `FlowTable.PumpReserved`).
    member _.PumpReserved() =
        flows.PumpReserved()
        rx.Release()

    /// True when some flow holds reserved bytes that the local socket has not taken.
    member _.HasFlowReserve = flows.HasReserve

    /// Send pending RSTs; seal a partly filled step unless sealPartial is false.
    /// RST uses the close reserve, not the bulk fill path: a full data queue must not
    /// delay the end (spec 6.10b.4).
    member this.Flush(?sealPartial: bool) =
        this.FlushPendingResets()
        if defaultArg sealPartial true then tx.Flush()

    /// Seal a partly filled interactive step now, leaving an open bulk step untouched. The
    /// carrier calls this as soon as a round's interactive bytes are read, so a ping is not
    /// held behind the rest of the round's bulk intake. No optional-argument object is
    /// allocated on this path.
    member _.FlushInteractive() = tx.FlushUrgent()

    /// Drain pending RSTs only, without the optional-argument call of `Flush`. The carrier
    /// calls this once per service pass: `Flush()` allocates its optional-argument object on
    /// every call even when it seals nothing.
    member this.FlushPendingResets() =
        let mutable app = Span<byte>.Empty
        while resets.Count > 0 && this.TryBeginSourceClose(&app) do
            let slot = resets.Dequeue()
            if flows.ResetPending slot then this.CommitSource(slot, 0, false)
