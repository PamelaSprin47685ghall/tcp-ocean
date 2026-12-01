/// The carrier interface of one path (spec 3.11): kernel TCP (PathLink) or the server's
/// user-space TCP on TUN (TunPath). The session carrier sees only this.
namespace Tbt.Carrier

open System

/// The side of a path that owns the session.
type IPathOwner =
    /// One whole received frame of path. Returns its authenticated carrier_wm, or
    /// UInt64.MaxValue when it did not authenticate.
    abstract OnFrame: path: uint16 * frame: Span<byte> -> uint64
    /// Decode frontier t_lo of the receive half (hole swallow fast path, spec 6.8.2).
    abstract Frontier: uint64
    /// Content for a whole-frame hole of path (borrowed shell); renders into frame.
    /// False when the session cannot allocate a payload counter (rekey reserve or a
    /// closed path): the caller must not send the buffer.
    abstract ProduceFill: path: uint16 * frame: Span<byte> -> bool
    /// An exception escaped while this path worked for the owner: the owner fails.
    abstract Fail: reason: string -> unit

type IPath =
    abstract PathId: uint16 with get, set
    /// Whole frame length of the session.
    abstract FrameLength: int with get, set
    abstract Alive: bool
    abstract Attach: owner: IPathOwner -> unit
    /// Cells the session holds for sending, before a send round (rate probing).
    abstract Backlog: int with set
    /// Register descriptors for the next wait (kernel paths).
    abstract Watch: poller: Poller * sending: bool -> unit
    /// Take what the last wait reported; whole frames go to the owner.
    abstract Receive: poller: Poller -> unit
    /// Unsent bytes for two-pass gating (spec 3.14): 0 = empty, -1 = unknown. This is the
    /// path's whole backlog, so a carrier with a user-space ring must count that ring as
    /// well as the kernel queue; a path that keeps at most one frame in flight is already
    /// complete while that frame is idle. TUN paths report 0 so the first pass keeps the
    /// existing send checks.
    abstract UnsentBytes: int
    /// Write admission, asked before a frame is offered. `false` guarantees that
    /// `TryBeginFrame` refuses it now; a caller never admits a path and fails afterwards,
    /// which began beginfail at 97 % of gate1 on a live 5 %-loss run and crowded out healthy
    /// carriers. It covers the path's own resources only, derived from `WriteGate.canBegin`
    /// alongside `TryBeginFrame` so the two cannot drift apart. The per-path queue ceiling
    /// belongs to the carrier, which applies it once through `UnsentBytes` and
    /// `WriteGate.admitAgainst` / `WriteGate.admitFirst`; a path must not duplicate it.
    abstract CanBeginFrame: bool
    /// The frame area of the next send, when the path takes one more frame now.
    abstract TryBeginFrame: frame: byref<Span<byte>> -> bool
    /// Send the frame begun last.
    abstract CommitFrame: unit -> unit
    /// Send the frame begun last without waking the IO thread. A batched carrier commits every
    /// frame of one round this way and calls `FlushTxWake` once afterwards, so a batch costs one
    /// wake instead of one per frame. Synchronous and single-owner paths do the same work as
    /// `CommitFrame`, because their commit is the send itself.
    abstract CommitFrameDeferred: unit -> unit
    /// Deliver the wake that `CommitFrameDeferred` deferred. It costs one cached read when no
    /// deferred commit is pending, so a carrier may call it on every round without measuring.
    abstract FlushTxWake: unit -> unit
    abstract Close: unit -> unit

/// Optional per-path TCP health source for health-aware scheduling and targeted
/// recovery. Paths that do not implement it (TUN paths, unit-test stubs) stay neutral.
type IPathHealth =
    abstract Health: PathHealth
    abstract RefreshHealth: nowNs: int64 * minIntervalNs: int64 -> unit
