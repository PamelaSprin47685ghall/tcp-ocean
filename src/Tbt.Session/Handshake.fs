/// Main handshake and path join at the session level (spec 6.1, 6.5.2-6.5.7, 6.5.9):
/// what each end sends and checks. Byte formats live in Tbt.Crypto.
module Tbt.Session.Handshake

open System
open System.Collections.Generic
open Tbt.Contracts
open Tbt.Crypto
open Tbt.Crypto.Bootstrap
open Tbt.Wire

/// Capabilities this implementation offers (D4: suite 0x02 only by default; D5: FLOWSTATE only with FLOWSTATE2; no LANE).
/// Advertised default: mem_tier = 0 (1024 MiB). Bits 4–5 are a field, not a feature flag, so
/// SupportedCaps leaves them clear; AllowedCaps accepts a known tier in those bits.
let SupportedCaps = Caps.HpMask ||| Caps.StraddleOk ||| Caps.JoinAck2 ||| Caps.FlowState ||| Caps.FlowState2
/// mem_tier and X25519 may be set when offered; reserved bits 11–15 stay rejected.
let AllowedCaps = SupportedCaps ||| Caps.MemTierMask ||| Caps.X25519

/// FLOWSTATE counts only together with FLOWSTATE2 (DECISIONS.md D5).
let private flowStatePair (caps: uint16) =
    let both = Caps.FlowState ||| Caps.FlowState2
    if caps &&& both = both then caps else caps &&& ~~~both

/// The HTTP head of a path (spec 6.1). It ends with CRLF CRLF and is at most 1024 bytes.
let requestHead (host: string) =
    Kdf.ascii ("POST /upload HTTP/1.1\r\nHost: " + host
               + "\r\nContent-Type: application/octet-stream\r\nTransfer-Encoding: chunked\r\n\r\n")

let responseHead =
    Kdf.ascii "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nTransfer-Encoding: chunked\r\n\r\n"

[<Literal>]
let MaxHeadLength = 1024

let private random (entropy: IEntropy) (n: int) =
    let b = Array.zeroCreate<byte> n
    entropy.Fill(Span b)
    b

/// True only when both ends offered bit 11 and echoed the same valid window record.
let windowAgreed (offered: bool) (peerCaps: uint16) (padding: ReadOnlySpan<byte>) (mine: WindowOffer.Params) =
    if not offered then peerCaps &&& Caps.WindowCode = 0us
    else
        peerCaps &&& Caps.WindowCode <> 0us
        && match WindowOffer.tryRead padding with
           | ValueSome peer -> peer = mine
           | ValueNone -> false

/// Client side of the main handshake on path 0. The CLIENT_INIT is rendered once (frozen).
/// windowOffer, when set, stamps bit 11 and the parameter record. The peer must echo both
/// or the handshake fails; a peer that does not understand the bit is rejected, not decoded
/// as the legacy code. Default leaves bit 11 clear so an old peer still completes.
[<Sealed>]
type ClientOffer(psk: byte[], clientId: Guid, entropy: IEntropy, unixTimeMs: uint64, mssClient: int, maxPaths: int,
                 ?memTier: uint16, ?offerX25519: bool, ?offerChaCha8: bool, ?offerAegis: bool, ?offerChaCha20: bool,
                 ?windowOffer: WindowOffer.Params) =
    let tier = defaultArg memTier MemTier.Ti1024
    let wantDh = defaultArg offerX25519 false
    let wantChaCha8 = defaultArg offerChaCha8 false
    let wantAegis = defaultArg offerAegis false
    let wantChaCha20 = defaultArg offerChaCha20 true
    let window = match windowOffer with | Some p when WindowOffer.isValid p -> ValueSome p | Some _ -> invalidArg "windowOffer" "invalid window record" | None -> ValueNone
    do if not (MemTier.isKnown tier) then invalidArg "memTier" "unknown mem_tier"
    let clientNonce = random entropy 32
    let dhSecret, dhPublic =
        if wantDh then
            let sk = random entropy 32
            let pk = Array.zeroCreate X25519.KeyLength
            X25519.publicKey (ReadOnlySpan sk) (Span pk) |> ignore
            sk, pk
        else [||], Array.empty
    let advertised = SupportedCaps ||| (if wantDh then Caps.X25519 else 0us) ||| (if window.IsSome then Caps.WindowCode else 0us)
    let allowed =
        (AllowedCaps &&& (if wantDh then ~~~0us else ~~~Caps.X25519))
        ||| (if window.IsSome then Caps.WindowCode else 0us)
    let hello =
        { Version = 2uy; Suites = Suite.advertisedBits wantChaCha8 wantAegis wantChaCha20; Caps = MemTier.set advertised tier; ClientId = clientId
          UnixTimeMs = unixTimeMs; MssClient = uint16 mssClient; MaxPaths = uint16 maxPaths }
    let pad = random entropy (ClientInit.BodyLength - 64)
    let content =
        match window with
        | ValueSome p -> WindowOffer.stamp pad p |> ignore
        | ValueNone -> ()
        ClientInit.build (ReadOnlySpan psk) (ReadOnlySpan clientNonce) hello (ReadOnlySpan dhPublic)
                         (ReadOnlySpan pad)

    member _.Frame = Bootstrap.frame (ReadOnlySpan content)
    member _.Hello = hello

    /// Check SERVER_INIT and derive the session keys. ValueNone fails the handshake.
    member _.TryAccept(frame: ReadOnlySpan<byte>) =
        let si = Bootstrap.content frame
        if si.IsEmpty then ValueNone
        else
            match ServerInit.tryOpenFull (ReadOnlySpan psk) (ReadOnlySpan clientNonce) si with
            | ValueSome(struct (h, serverPub, pad)) when h.Status = ServerStatus.Ok && Suite.isImplemented h.Suite
                               && Suite.offers hello.Suites h.Suite && h.PathId = 0us
                               && Layout.isLegalSymbol (int h.Symbol) && h.Caps &&& ~~~allowed = 0us
                               && MemTier.isKnown (MemTier.ofCaps h.Caps)
                               && h.Caps &&& Caps.JoinAck2 <> 0us
                               && windowAgreed window.IsSome h.Caps (ReadOnlySpan pad) (match window with ValueSome p -> p | ValueNone -> WindowOffer.defaults) ->
                let useDh = wantDh && (h.Caps &&& Caps.X25519) <> 0us
                let mutable ikm = psk
                let shared = Array.zeroCreate X25519.KeyLength
                let ok =
                    if not useDh then true
                    elif X25519.isZero (ReadOnlySpan serverPub) then false
                    elif not (X25519.compute (ReadOnlySpan dhSecret) (ReadOnlySpan serverPub) (Span shared)) then false
                    else
                        ikm <- X25519.ikm (ReadOnlySpan psk) (ReadOnlySpan shared)
                        true
                if not ok then ValueNone
                else
                    let keys =
                        SessionKeys(ikm, clientNonce, si.Slice(0, 32).ToArray(), h.SessionId, clientId, h.Suite,
                                    Layout.frameLength (int h.Symbol), content, si.ToArray())
                    ValueSome(struct ({ Keys = keys; Symbol = int h.Symbol; Caps = h.Caps; Grant0 = h.RxWinGrant0 }, h))
            | _ -> ValueNone

/// Recent client nonces per PSK inside the +-120 s window (spec 6.5.3), at most 4096.
[<Sealed>]
type ReplayCache() =
    let seen = HashSet<UInt128>()
    let order = Queue<struct (int64 * UInt128)>()
    let limit = 4096

    /// False on a replay or a full table (no new session then).
    member _.TryAdd(nonce: ReadOnlySpan<byte>, nowMs: int64) =
        while order.Count > 0 && (let struct (exp, _) = order.Peek() in exp < nowMs) do
            let struct (_, k) = order.Dequeue()
            seen.Remove k |> ignore
        let key = Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian nonce
        if seen.Count >= limit || seen.Contains key then false
        else
            seen.Add key |> ignore
            order.Enqueue(struct (nowMs + 250_000L, key))
            true

/// What the server learned from an accepted CLIENT_INIT.
[<Struct>]
type ServerAccept =
    { Params: SessionParams
      Hello: ClientHello
      /// SERVER_INIT bootstrap frame to send after the HTTP head.
      Reply: byte[] }

/// Server side of the main handshake. psks: the configured client keys.
[<Sealed>]
type ServerOffer(psks: byte[][], entropy: IEntropy, grant0: uint16, maxPaths: int,
                 ?offerX25519: bool, ?offerChaCha8: bool, ?offerAegis: bool, ?offerChaCha20: bool,
                 ?windowOffer: WindowOffer.Params) =
    let wantDh = defaultArg offerX25519 false
    let wantChaCha8 = defaultArg offerChaCha8 false
    let wantAegis = defaultArg offerAegis false
    let wantChaCha20 = defaultArg offerChaCha20 true
    let window = match windowOffer with | Some p when WindowOffer.isValid p -> ValueSome p | Some _ -> invalidArg "windowOffer" "invalid window record" | None -> ValueNone
    let allowed =
        (AllowedCaps &&& (if wantDh then ~~~0us else ~~~Caps.X25519))
        ||| (if window.IsSome then Caps.WindowCode else 0us)
    let caches = Array.init psks.Length (fun _ -> ReplayCache())

    /// Try the bootstrap frame as CLIENT_INIT (spec 6.5.9 step 1). ValueNone: not ours, or
    /// rejected; the caller stays silent.
    member _.TryAccept(frame: ReadOnlySpan<byte>, unixTimeMs: int64, mssServer: int) =
        let ci = Bootstrap.content frame
        if ci.IsEmpty then ValueNone
        else
            let cn = ClientInit.clientNonce ci
            let mutable result = ValueNone
            let mutable i = 0
            while result.IsNone && i < psks.Length do
                let psk = psks.[i]
                if (ReadOnlySpan(keyHint (ReadOnlySpan psk) cn)).SequenceEqual(ClientInit.hint ci) then
                    match ClientInit.tryOpenFull (ReadOnlySpan psk) ci with
                    | ValueSome(struct (h, clientPub, pad)) when abs (int64 h.UnixTimeMs - unixTimeMs) <= 120_000L
                                           && Suite.select h.Suites wantAegis wantChaCha8 wantChaCha20 <> 0uy
                                           && h.Caps &&& Caps.JoinAck2 <> 0us && h.MssClient > 0us
                                           // Unknown wire capabilities may change decoding semantics. Do not
                                           // silently negotiate them away and accept a different protocol.
                                           // Bit 11 is reserved unless this end offered the same window record.
                                           && h.Caps &&& (Caps.Reserved &&& ~~~(if window.IsSome then Caps.WindowCode else 0us)) = 0us
                                           && windowAgreed window.IsSome h.Caps (ReadOnlySpan pad) (match window with ValueSome p -> p | ValueNone -> WindowOffer.defaults)
                                           && MemTier.isKnown (MemTier.ofCaps h.Caps)
                                           && caches.[i].TryAdd(cn, unixTimeMs) ->
                        let symbol = FrameMath.symbolForMss (min (int h.MssClient) mssServer)
                        let caps = flowStatePair (h.Caps &&& allowed) ||| (if window.IsSome then Caps.WindowCode else 0us)
                        let useDh = wantDh && (caps &&& Caps.X25519) <> 0us
                        let suite = Suite.select h.Suites wantAegis wantChaCha8 wantChaCha20
                        let mutable ikm = psks.[i]
                        let serverPub = Array.zeroCreate X25519.KeyLength
                        let ok =
                            if not useDh then true
                            elif X25519.isZero (ReadOnlySpan clientPub) then false
                            else
                                let sk = random entropy 32
                                X25519.publicKey (ReadOnlySpan sk) (Span serverPub) |> ignore
                                let shared = Array.zeroCreate X25519.KeyLength
                                if not (X25519.compute (ReadOnlySpan sk) (ReadOnlySpan clientPub) (Span shared)) then false
                                else
                                    ikm <- X25519.ikm (ReadOnlySpan psk) (ReadOnlySpan shared)
                                    true
                        if ok then
                            let paths = min maxPaths (min (int h.MaxPaths) (MemTier.maxBulkPaths (MemTier.ofCaps caps)))
                            let sid = Guid(ReadOnlySpan(random entropy 16), true)
                            let sh =
                                { Status = ServerStatus.Ok; Suite = suite; Caps = caps; SessionId = sid
                                  Symbol = uint16 symbol; PathId = 0us; MaxPaths = uint16 paths
                                  RxWinGrant0 = grant0; EchoTimeMs = h.UnixTimeMs; Cookie = UInt128.Zero }
                            let sn = random entropy 32
                            let replyPad = random entropy (ServerInit.BodyLength - 84)
                            match window with
                            | ValueSome p -> WindowOffer.stamp replyPad p |> ignore
                            | ValueNone -> ()
                            let si = ServerInit.build (ReadOnlySpan psk) cn (ReadOnlySpan sn) sh (ReadOnlySpan serverPub)
                                                      (ReadOnlySpan replyPad)
                            let keys = SessionKeys(ikm, cn.ToArray(), sn, sid, h.ClientId, sh.Suite, Layout.frameLength symbol,
                                                   ci.ToArray(), si)
                            result <- ValueSome
                                { Params = { Keys = keys; Symbol = symbol; Caps = caps; Grant0 = grant0 }
                                  Hello = h
                                  Reply = Bootstrap.frame (ReadOnlySpan si) }
                    | _ -> ()
                i <- i + 1
            result

/// Classification of one authenticated JOIN_ACK. The status is the point: a server that is
/// closing the session answers with a MAC'd refusal, and the client must be able to act on
/// that instead of retrying it exactly like an unauthenticated or transient failure.
/// Field mismatches on an otherwise authenticated frame are `Invalid`, never a status: the
/// reply then came from something that is not this session's peer.
[<Struct>]
type JoinReply =
    | Accepted of ack: Join.JoinAck
    | SessionClosing
    | Rejected of status: Join.JoinStatus
    | Invalid

/// Client side of one path join (spec 6.5.7). The JOIN is rendered once (frozen).
[<Sealed>]
type JoinOffer(kPath: byte[], entropy: IEntropy, sessionId: Guid, symbol: int, caps: uint16, maxPaths: int,
               pathId: uint16, incarnation: uint32, mssClient: int, ?suite: byte) =
    let suite = defaultArg suite Suite.ChaCha20Poly1305
    let nonce = random entropy 16
    let request: Join.JoinRequest = { PathId = pathId; Incarnation = incarnation; MssClient = uint16 mssClient; Role = Join.JoinRole.Bulk }
    let wire = Join.buildRequest (ReadOnlySpan kPath) (ReadOnlySpan nonce) request (ReadOnlySpan(random entropy 1031))
    let jth = Join.transcriptHash (ReadOnlySpan wire)

    member _.Frame = wire
    member _.PathId = pathId

    /// Open a JOIN_ACK for this request whatever its status (ValueNone: not ours or broken).
    member _.TryOpen(frame: ReadOnlySpan<byte>) =
        Join.tryOpenAck (ReadOnlySpan kPath) (ReadOnlySpan nonce) (ReadOnlySpan jth) frame

    /// Classify an authenticated JOIN_ACK for this request (single source for both the
    /// accept check and the refusal statuses). `Invalid`: not ours, tampered, or a field
    /// mismatch — never actionable, so it cannot become a DoS oracle.
    member _.TryClassify(frame: ReadOnlySpan<byte>) : JoinReply =
        match Join.tryOpenAck (ReadOnlySpan kPath) (ReadOnlySpan nonce) (ReadOnlySpan jth) frame with
        | ValueSome a when a.SessionId = sessionId && a.PathId = pathId && a.Incarnation = incarnation ->
            if a.Status = Join.JoinStatus.SessionClosing then JoinReply.SessionClosing
            elif a.Status <> Join.JoinStatus.Accept then JoinReply.Rejected a.Status
            elif a.Role = request.Role && a.Suite = suite && int a.Symbol = symbol && int a.MaxPaths = maxPaths
                 && a.Caps = caps && a.MssClient = request.MssClient && a.MssServer > 0us then JoinReply.Accepted a
            else JoinReply.Invalid
        | _ -> JoinReply.Invalid

    /// Check JOIN_ACK field by field (spec 6.5.7.3). ValueNone closes the new path.
    member this.TryAccept(frame: ReadOnlySpan<byte>) =
        match this.TryClassify frame with
        | JoinReply.Accepted a -> ValueSome a
        | _ -> ValueNone

/// Server side of a path join: does this bootstrap frame carry a JOIN for kPath?
let tryJoin (kPath: byte[]) (frame: ReadOnlySpan<byte>) =
    let c = Bootstrap.content frame
    if c.IsEmpty then ValueNone
    elif not ((ReadOnlySpan(Join.joinTag (ReadOnlySpan kPath) (c.Slice(0, 16)))).SequenceEqual(c.Slice(16, 8))) then ValueNone
    else Join.tryOpenRequest (ReadOnlySpan kPath) frame

/// Server: the JOIN_ACK for an accepted request.
let joinAck (kPath: byte[]) (entropy: IEntropy) (sessionId: Guid) (symbol: int) (caps: uint16) (maxPaths: int)
            (joinFrame: ReadOnlySpan<byte>) (r: Join.JoinRequest) (status: Join.JoinStatus) (mssServer: int) (suite: byte) =
    let ack: Join.JoinAck =
        { Status = status; Role = r.Role; Suite = suite; SessionId = sessionId
          PathId = r.PathId; Incarnation = r.Incarnation; Symbol = uint16 symbol; MaxPaths = uint16 maxPaths
          Caps = caps; MssClient = r.MssClient; MssServer = uint16 mssServer }
    Join.buildAck (ReadOnlySpan kPath) (Bootstrap.content(joinFrame).Slice(0, 16)) (ReadOnlySpan(Join.transcriptHash joinFrame))
                  ack (ReadOnlySpan(random entropy 968))

/// What the server does with one authenticated JOIN (spec 6.5.7.4).
type JoinVerdict =
    /// Close the new connection; no bytes.
    | Close = 0
    /// New decision ACCEPT: send Ack, then register the path (replacing its old incarnation).
    | Accept = 1
    /// New decision with a refusal status: send Ack, then close the new connection.
    | Reject = 2
    /// The same request again: send the frozen Ack bytes of its decision, then close; never activate.
    | Replay = 3

[<Struct>]
type JoinDecision =
    { Verdict: JoinVerdict
      /// The frozen JOIN_ACK frame (empty for Close).
      Ack: byte[]
      Request: Join.JoinRequest }

/// Server admission of path joins for one session (spec 6.5.7.4); single owner (the server loop).
/// Per path: highest_seen and active incarnation until the session ends. Each decision is
/// recorded with its JTH and nonce and its JOIN_ACK is rendered exactly once; a repeat of the
/// same request only replays those bytes (a re-render would put new padding under the same key
/// and zero nonce: AEAD nonce reuse). Bounded: 1024 decision digests, 288 frozen ACKs kept for
/// FrozenNs (a proxy for the ACK's TCP delivery); when no slot is free, new admissions are refused without any state change, and
/// nothing that still holds a frozen ACK is forgotten.
[<Sealed>]
type JoinAdmission(kPath: byte[], entropy: IEntropy, clock: IClock, sessionId: Guid, symbol: int, caps: uint16,
                   maxPaths: int, mssServer: int, idLimit: int, ?suite: byte) =
    let suite = defaultArg suite Suite.ChaCha20Poly1305
    static let pathLimit = 288
    static let recordLimit = 1024
    static let frozenLimit = 288
    let highest = Array.zeroCreate<uint32> pathLimit
    let active = Array.zeroCreate<uint32> pathLimit
    let records = Collections.Generic.Dictionary<string, struct (int64 * byte[])>()
    let nonces = Collections.Generic.Dictionary<string, string>()
    let order = Collections.Generic.Queue<struct (string * string)>()
    let mutable frozen = 0
    let mutable refused = 0L

    /// How long a frozen JOIN_ACK is kept for replay (bounds the original TCP delivery).
    static member FrozenNs = 30_000_000_000L

    member _.Highest(path: uint16) = highest.[int path]
    member _.Active(path: uint16) = active.[int path]
    /// New admissions refused because the decision cache had no free slot.
    member _.Refused = refused
    member _.FrozenCount = frozen
    member _.Records = records.Count

    member private _.Expire(now: int64) =
        // Frozen bytes past their time keep only the digest (spec 6.5.7.4 rule 8).
        if frozen > 0 then
            for struct (jth, _) in order do
                match records.TryGetValue jth with
                | true, struct (at, ack) when ack.Length > 0 && now - at >= JoinAdmission.FrozenNs ->
                    records.[jth] <- struct (at, Array.Empty<byte>())
                    frozen <- frozen - 1
                | _ -> ()

    /// Decide on an authenticated JOIN frame with request r. activePaths: paths the session
    /// serves now; pathAlive: whether r's path id is among them; closing: the session closes.
    ///
    /// Precondition: the frame is one `tryJoin` accepted (that is how `Server.decideJoin` calls
    /// it — `tryJoin` first rejects a frame whose 1087-byte bootstrap wrapper is malformed, before
    /// any decision is made). A peer therefore cannot reach this function with an unusable wrapper.
    ///
    /// The check below is a contract at the API boundary, not a fix for a peer-triggered crash:
    /// if a future caller passes a frame it has not authenticated, the decision is `Close` — the
    /// verdict the spec has for a frame that cannot be acted on — rather than an exception out of
    /// a decision function. It deliberately does not claim to explain any past test-run exception:
    /// an empty `Bootstrap.content` from a well-formed offer is still unexplained, and turning it
    /// into `Close` here must not be counted as having diagnosed it (see the design record §5.8a).
    member this.Decide(frame: ReadOnlySpan<byte>, r: Join.JoinRequest, activePaths: int, pathAlive: bool, closing: bool) =
        let close = { Verdict = JoinVerdict.Close; Ack = Array.Empty<byte>(); Request = r }
        let p = int r.PathId
        let c = Bootstrap.content frame
        if p >= pathLimit || c.IsEmpty then close
        else
            let now = clock.NowNs()
            this.Expire now
            let jthBytes = Join.transcriptHash frame
            let jth = Convert.ToHexString jthBytes
            let nonce = Convert.ToHexString(c.Slice(0, 16))
            match records.TryGetValue jth with
            | true, struct (_, ack) ->
                if ack.Length = 0 then close else { Verdict = JoinVerdict.Replay; Ack = ack; Request = r }
            | _ ->
                if nonces.ContainsKey nonce || r.Incarnation = 0u || r.Incarnation <= highest.[p] then close
                else
                    // Reserve a frozen-ACK buffer and a digest slot first (rule 3).
                    let mutable room = frozen < frozenLimit
                    while room && records.Count >= recordLimit do
                        let struct (oldJth, oldNonce) = order.Peek()
                        let struct (_, ack) = records.[oldJth]
                        if ack.Length = 0 then
                            order.Dequeue() |> ignore
                            records.Remove oldJth |> ignore
                            nonces.Remove oldNonce |> ignore
                        else room <- false
                    if not room then
                        refused <- refused + 1L
                        close
                    else
                        let status =
                            // No LANE support: role 1 is invalid. idLimit: path ids this
                            // session's tables hold (SessionConfig.MaxPaths).
                            if r.Role <> Join.JoinRole.Bulk || p >= 256 || p >= idLimit then Join.JoinStatus.InvalidRequest
                            elif closing then Join.JoinStatus.SessionClosing
                            elif not pathAlive && activePaths >= maxPaths then Join.JoinStatus.Capacity
                            else Join.JoinStatus.Accept
                        highest.[p] <- r.Incarnation
                        if status = Join.JoinStatus.Accept then active.[p] <- r.Incarnation
                        let ack = joinAck kPath entropy sessionId symbol caps maxPaths frame r status mssServer suite
                        records.[jth] <- struct (now, ack)
                        nonces.[nonce] <- jth
                        order.Enqueue(struct (jth, nonce))
                        frozen <- frozen + 1
                        { Verdict = (if status = Join.JoinStatus.Accept then JoinVerdict.Accept else JoinVerdict.Reject)
                          Ack = ack; Request = r }
