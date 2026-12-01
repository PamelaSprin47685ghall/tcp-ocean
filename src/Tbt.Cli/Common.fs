/// Process-level parts shared by client and server: clock, entropy, options, logging.
module Tbt.Cli.Common

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Security.Cryptography
open Tbt.Contracts
open Tbt.Crypto.Bootstrap
open Tbt.Session

[<Sealed>]
type SystemClock() =
    static let factor = 1_000_000_000.0 / float Stopwatch.Frequency
    interface IClock with
        member _.NowNs() = int64 (float (Stopwatch.GetTimestamp()) * factor)
        member this.FreshNs() = (this :> IClock).NowNs()

[<Sealed>]
type SystemEntropy() =
    interface IEntropy with
        member _.Fill(d) = RandomNumberGenerator.Fill d

/// A stable, pseudonymous handle for correlating the two ends of a session.
let sessionTag (sessionId: Guid) =
    let bytes = Text.Encoding.ASCII.GetBytes("tbtun cli session stats v1:" + sessionId.ToString("N"))
    Convert.ToHexString(SHA256.HashData(bytes).AsSpan(0, 16)).ToLowerInvariant()

let unixMs () = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()

let log (text: string) =
    Console.Error.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + text)

/// A rejected invocation: the message is written for the operator, not for a stack trace.
/// Raised while options are being resolved, before any socket exists, so `Program.main` can
/// turn it into one line of stderr and exit 2 instead of an unhandled-exception dump.
exception UsageError of message: string

let failUsage (message: string) : 'T = raise (UsageError message)

/// Options of the form --name value.
[<Sealed>]
type Options(args: string[]) =
    let values = Dictionary<string, string>()
    do
        let mutable i = 0
        while i < args.Length do
            let a = args.[i]
            if a = "-h" || a = "--help" then
                values.["help"] <- "1"
                i <- i + 1
            elif not (a.StartsWith "--") || a.Length < 3 then failUsage ("bad option: " + a)
            else
                let name = a.Substring 2
                // A bare flag is allowed when it is last, or the next token is another --option.
                if i + 1 < args.Length && not (args.[i + 1].StartsWith "--") then
                    values.[name] <- args.[i + 1]
                    i <- i + 2
                else
                    values.[name] <- "1"
                    i <- i + 1
    member _.Text(name: string) =
        match values.TryGetValue name with
        | true, v -> v
        | _ -> failUsage ("missing option --" + name)
    member _.TextOr(name: string, fallback: string) =
        match values.TryGetValue name with
        | true, v -> v
        | _ -> fallback
    member _.Int(name: string, fallback: int) =
        match values.TryGetValue name with
        | true, v ->
            // A typo'd number is the operator's mistake, not a bug: report it as one.
            match Int32.TryParse v with
            | true, n -> n
            | _ -> failUsage ("option --" + name + " needs an integer, got: " + v)
        | _ -> fallback
    member _.Float(name: string, fallback: float) =
        match values.TryGetValue name with
        | true, v ->
            match Double.TryParse(v, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
            | true, n -> n
            | _ -> failUsage ("option --" + name + " needs a number, got: " + v)
        | _ -> fallback
    member _.Has(name: string) = values.ContainsKey name

/// --carrier kernel|udp. "kernel" (or "tcp") is the kernel TCP carrier and the default;
/// "udp" the datagram carrier. Both ends resolve the name through this one function, so a
/// typo fails on either side instead of silently selecting a different transport.
let isUdpCarrier (o: Options) =
    match (o.TextOr("carrier", "kernel")).Trim().ToLowerInvariant() with
    | "" | "kernel" | "tcp" -> false
    | "udp" -> true
    | other -> failUsage ("--carrier must be kernel or udp; got: " + other)

/// The build's version label, for `--version`. Answering "what am I" needs the assembly
/// identity, and `GetName()` is the one reflection call NativeAOT cannot trim: the runtime
/// needs that metadata to load the assembly at all. Nothing else here reads attributes —
/// `GetCustomAttributesData()` and `GetCustomAttribute<T>` are trimming-sensitive (ILC drops
/// unreferenced attribute blobs, and the generic overload is RequiresUnreferencedCode), so they
/// would silently degrade to the fallback in the published AOT image.
/// This repo bakes no source revision, so the label identifies the version only; per-build
/// identity stays the sha256 of the artifact. If a revision is ever baked in, extend this from a
/// build-generated literal, not from attribute reflection. `typeof<Options>` binds this assembly
/// at compile time, so no `GetEntryAssembly()` (whose result is nullable) is involved.
let versionLine () =
    match typeof<Options>.Assembly.GetName().Version with
    | null -> "tbtun 0.0.0.0"
    | v -> "tbtun " + v.ToString()

/// --codec legacy|window. Bit 11 and the window record are offered only for "window";
/// an unknown name is the operator's mistake and must not silently run legacy.
/// SO_MARK for the carrier sockets: `--mark 1` or `--mark 0x1`. Absent leaves
/// `TBTUN_SO_MARK` in charge (SocketTuning reads it when the first path socket opens).
/// The option wins by publishing the value into that variable, so there is one owner of
/// the parse and the carrier code needs no extra plumbing.
let markFromOptions (o: Options) =
    match o.TextOr("mark", "").Trim().ToLowerInvariant() with
    | "" -> ()
    | text ->
        let hex = text.StartsWith "0x"
        let body = if hex then text.Substring 2 else text
        let style =
            if hex then Globalization.NumberStyles.HexNumber
            else Globalization.NumberStyles.Integer
        match Int32.TryParse(body, style, Globalization.CultureInfo.InvariantCulture) with
        | true, v -> Environment.SetEnvironmentVariable("TBTUN_SO_MARK", string v)
        | _ -> failUsage ("option --mark needs a mark (decimal or 0x hex), got: " + text)

let repairClockMode (o: Options) =
    match o.TextOr("repair-clock", "srtt").Trim().ToLowerInvariant() with
    | "srtt" -> RepairClockMode.Srtt
    | "minrtt" -> RepairClockMode.MinRtt
    | _ -> failUsage "option --repair-clock must be srtt or minrtt"

let windowCodec (o: Options) =
    match o.TextOr("codec", "window").Trim().ToLowerInvariant() with
    | "legacy" -> false
    | "window" -> true
    | _ -> failUsage "option --codec must be legacy or window"

/// FEC/rho experiment tuning, identical on both ends. The e2e harness forwards these
/// variables unconditionally, so empty counts as unset: TBTUN_FEC_ADAPTIVE=0 turns
/// adaptive FEC off, and TBTUN_RHO overrides the fixed working point for sweeps.
let fecTuning () : struct (bool * float) =
    let fecAdaptive =
        match Environment.GetEnvironmentVariable "TBTUN_FEC_ADAPTIVE" with
        | null
        | "" -> true
        | v -> v <> "0"
    let rho0 =
        match Environment.GetEnvironmentVariable "TBTUN_RHO" with
        | null | "" -> SessionConfig.defaults.Rho
        | v -> float v
    struct (fecAdaptive, rho0)

/// The floor that keeps enough independent tuples open: explicit when given,
/// otherwise the bundle width, capped at 16.
///
/// The cap is the working-set floor, not the bundle width: a floor equal to the
/// bundle leaves no spare tuple, so the expansion gate (`scanLimit < n`) can never
/// hold and widening is dead code. At or below 16 paths the default stays the full
/// bundle, so small deployments behave exactly as before.
///
/// Cost above 16 paths: the first scan limit is 16, so a 64-path bundle reaches its
/// full width only through the expansion gate. That is the intended elastic working
/// set, but it must be measured at 64 paths before a >16-path rollout.
let minActivePathsDefaultCap = 16

let defaultMinActivePaths (explicitValue: int option) (bundleWidth: int) =
    match explicitValue with
    | Some n when n < 1 -> failUsage "--min-active-paths needs a positive integer"
    | Some n -> n
    | None -> min (max 1 bundleWidth) minActivePathsDefaultCap

/// CLI offer flags. Default (no --suites / --x25519): suite 0x02 only, no X25519.
/// --suites is a comma-separated list (aegis, chacha8, chacha20). --x25519 is a
/// bare flag, or --x25519 0 to turn it off explicitly.
/// Per-flow receive credit (what this end lets the peer have in flight per flow).
/// --flow-window-mib caps one flow's window; --credit-pool-mib is the session's
/// receive budget, which includes C0 for all 256 slots (16 MiB). Defaults are the
/// spec values (8 / 32 MiB). The window only binds when in-order delivery lags
/// receipt by window / rate: 8 MiB at 60 Mbit/s is ~1.1 s, which the lossy CN->JP
/// uplink (kernel retransmits on single paths) reaches.
let creditFromOptions (o: Options) =
    let d = Tbt.Session.CreditPolicy.defaults
    let win = max 1 (o.Int("flow-window-mib", d.FlowWindowMax >>> 20)) <<< 20
    let pool = max ((256 * Tbt.Session.CreditPolicy.C0) + win) (o.Int("credit-pool-mib", d.PoolBytes >>> 20) <<< 20)
    { d with FlowWindowMax = win; PoolBytes = pool }

/// The `--window` fallback, and the only place this number is written.
///
/// It is NOT a copy of `SessionConfig.defaults.WindowSteps` (4096), and must not be
/// unified with it: the two mean different things.
///   * Window mode clamps any value to at most 512 steps (`WindowGeometry.stepsFor`),
///     so here 1024 and 4096 are bit-identical — the number only has to be "big enough".
///   * The legacy codec uses it verbatim as the encoder/decoder window (`Encoder`,
///     `Decoder`, `RxHalf`, and the `decoderBytes` accounting), so inflating it to 4096
///     would quadruple a legacy session's decode memory and widen its granted window.
/// The library default stays larger because a direct-API caller never passes through
/// the CLI's window-mode clamp.
let defaultWindowSteps = 1024

let windowStepsFrom (o: Options) = o.Int("window", defaultWindowSteps)

/// The one place a CLI invocation becomes a `SessionConfig`. Client and server both
/// call it, so a new field can no longer be added to one and forgotten in the other.
/// `maxPaths` is the server-only ceiling; `None` keeps the library value, because a
/// client never advertises a path count of its own.
let sessionConfigFrom (o: Options) (maxPaths: int option) : SessionConfig =
    let struct (fecAdaptive, rho0) = fecTuning ()
    let config =
        { SessionConfig.defaults with
            Credit = creditFromOptions o; WindowSteps = windowStepsFrom o
            NewRepair = o.Int("new-repair", 0) <> 0; RepairClockMode = repairClockMode o
            FecAdaptive = fecAdaptive; Rho = rho0 }
    match maxPaths with
    | Some n -> { config with MaxPaths = n }
    | None -> config

let offerFromOptions (o: Options) =
    let struct (aegis, chacha8, chacha20) =
        if o.Has "suites" then Suite.parseOfferList (o.TextOr("suites", ""))
        else struct (false, false, true)
    let x25519 =
        if not (o.Has "x25519") then false
        else
            match o.TextOr("x25519", "1").Trim().ToLowerInvariant() with
            | "0" | "false" | "no" | "off" -> false
            | _ -> true
    struct (aegis, chacha8, chacha20, x25519)

let describeOffer (suite: byte) (caps: uint16) =
    let dh = if (caps &&& Caps.X25519) <> 0us then "1" else "0"
    "suite=0x" + suite.ToString("x2") + "(" + Suite.name suite + ") x25519=" + dh

/// Comma-separated TCP ports. Empty text is an empty list. A bad token is a usage error.
let portList (text: string) =
    if String.IsNullOrWhiteSpace text then Array.empty
    else
        let parts = text.Split(',')
        Array.init parts.Length (fun i ->
            let token = parts.[i].Trim()
            match Int32.TryParse token with
            | true, p when p >= 1 && p <= 65535 -> p
            | _ -> failUsage ("bad port list: " + text))

/// Inclusive integer option. A missing option uses `fallback`.
let bounded (o: Options) (name: string) (fallback: int) (lo: int) (hi: int) =
    let n = o.Int(name, fallback)
    if n < lo || n > hi then failUsage ("option --" + name + " must be " + string lo + ".." + string hi + ", got: " + string n)
    n

/// host:port, or [IPv6]:port. Literal addresses keep their family. A host name
/// prefers an IPv4 result when one exists, and falls back to the first address
/// otherwise: a machine with no working IPv6 route must not be stuck on AAAA.
let endpoint (text: string) : IPEndPoint =
    let at = text.LastIndexOf ':'
    if at <= 0 then failUsage ("bad endpoint: " + text)
    let host = text.Substring(0, at)
    let portText = text.Substring(at + 1)
    let mutable port = 0
    if not (Int32.TryParse(portText, &port)) || port < 1 || port > 65535 then
        failUsage ("bad endpoint port: " + text)
    let mutable address = Unchecked.defaultof<IPAddress>
    let literal =
        IPAddress.TryParse(host, &address)
        || (host.StartsWith "[" && host.EndsWith "]" && IPAddress.TryParse(host.Substring(1, host.Length - 2), &address))
    if literal then IPEndPoint(address, port)
    else
        let addresses =
            try Dns.GetHostAddresses host
            with :? System.Net.Sockets.SocketException ->
                failUsage ("endpoint did not resolve: " + text)
        if addresses.Length = 0 then failUsage ("endpoint did not resolve: " + text)
        let chosen =
            match Array.tryFind (fun (a: IPAddress) -> a.AddressFamily = AddressFamily.InterNetwork) addresses with
            | Some v4 -> v4
            | None -> addresses.[0]
        IPEndPoint(chosen, port)

/// PSK file: one key per line, 64 hex digits; '#' starts a comment.
/// Every failure here is the operator's typing (path, permissions, digits), so each one is a
/// `UsageError` naming the file — never the key material, and never a raw exception.
let readPsks (path: string) =
    let lines =
        try File.ReadAllLines path
        with
        | :? UnauthorizedAccessException -> failUsage ("psk-file is not readable: " + path)
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> failUsage ("psk-file not found: " + path)
        | :? IOException as e -> failUsage ("psk-file cannot be read: " + path + ": " + e.Message)
    let keys =
        lines
        |> Array.map (fun l -> (match l.IndexOf '#' with -1 -> l | i -> l.Substring(0, i)).Trim())
        |> Array.filter (fun l -> l.Length > 0)
        |> Array.map (fun l ->
            let k =
                try Convert.FromHexString l
                with :? FormatException -> failUsage ("a PSK has 32 bytes (64 hex digits): " + path)
            if k.Length <> 32 then failUsage ("a PSK has 32 bytes (64 hex digits): " + path)
            k)
    if keys.Length = 0 then failUsage ("psk-file has no keys: " + path)
    keys

/// Resident set size in KiB. Linux uses /proc/self/status; elsewhere WorkingSet64. -1 if unknown.
let rssKiB () =
    try
        File.ReadAllLines "/proc/self/status"
        |> Array.tryFind (fun l -> l.StartsWith "VmRSS:")
        |> Option.map (fun l -> Int64.Parse(l.Substring(6).Trim().Split(' ').[0]))
        |> Option.defaultValue -1L
    with :? IOException ->
        try Process.GetCurrentProcess().WorkingSet64 / 1024L
        with _ -> -1L

/// Register SIGINT/SIGTERM on POSIX, or Console.CancelKeyPress on Windows.
/// The callback must be safe to run from a signal / console handler.
let onInterrupt (action: unit -> unit) : IDisposable =
    let mutable posix = true
    try
        let handle (c: Runtime.InteropServices.PosixSignalContext) =
            c.Cancel <- true
            action ()
        let a = Runtime.InteropServices.PosixSignalRegistration.Create(Runtime.InteropServices.PosixSignal.SIGINT, handle)
        let b = Runtime.InteropServices.PosixSignalRegistration.Create(Runtime.InteropServices.PosixSignal.SIGTERM, handle)
        { new IDisposable with
            member _.Dispose() = a.Dispose(); b.Dispose() }
    with :? PlatformNotSupportedException ->
        posix <- false
        let handler = ConsoleCancelEventHandler(fun _ ev -> ev.Cancel <- true; action ())
        Console.CancelKeyPress.AddHandler handler
        { new IDisposable with
            member _.Dispose() = Console.CancelKeyPress.RemoveHandler handler }

/// Accept from a non-blocking listener; null when nothing waits.
let tryAccept (listener: System.Net.Sockets.Socket) : System.Net.Sockets.Socket | null =
    try listener.Accept() with :? System.Net.Sockets.SocketException -> null

/// Rotate the JSONL stats file at this size: the full file moves aside as `.1`
/// (single generation, the older one is dropped) and a fresh file starts.
/// Bounded by construction: at most cap + one period's lines on disk, times two files.
[<Literal>]
let statsFileCapBytes = 8L * 1024L * 1024L

/// Minimal correct JSON string escaping onto a buffer: quotes, backslash and
/// control characters; everything else passes through (UTF-8 encoded at write).
let private appendJsonEscaped (sb: Text.StringBuilder) (text: string) =
    for c in text do
        match c with
        | '"' -> sb.Append "\\\"" |> ignore
        | '\\' -> sb.Append "\\\\" |> ignore
        | '\b' -> sb.Append "\\b" |> ignore
        | '\f' -> sb.Append "\\f" |> ignore
        | '\n' -> sb.Append "\\n" |> ignore
        | '\r' -> sb.Append "\\r" |> ignore
        | '\t' -> sb.Append "\\t" |> ignore
        | c when c < ' ' -> sb.Append("\\u" + (int c).ToString("x4")) |> ignore
        | c -> sb.Append c |> ignore

/// Append-only JSONL stats sink for `--stats-file`. One line per record, written in
/// a single Write so a crash can lose or truncate only the last line; readers skip a
/// trailing partial line. Rotation keeps the file bounded. Writes serialise on a lock
/// because several coordinator threads can share one file on the server.
///
/// An empty path is a valid permanently-disabled sink, so callers need no option
/// plumbing and no nullable disposal. The file never gates the data path:
/// open/write/dispose failures disable the sink after one stderr warning instead of
/// raising. The open is lazy at the first line, so a unit that never reaches a stats
/// tick never creates the file.
[<Sealed>]
type StatsFile(path: string) =
    let gate = obj ()
    let sb = Text.StringBuilder 1024
    let enabled = path.Length > 0
    let mutable stream: FileStream | null = null
    let mutable rotate = false
    let mutable disabled = false
    let mutable warned = false
    member private _.Open() : FileStream =
        if rotate then
            rotate <- false
            let rotated = path + ".1"
            if File.Exists rotated then File.Delete rotated
            File.Move(path, rotated)
        match stream with
        | null ->
            let mode = if File.Exists path then FileMode.Append else FileMode.Create
            let s = new FileStream(path, mode, FileAccess.Write, FileShare.ReadWrite)
            stream <- s
            s
        | s -> s
    /// One self-contained JSON record per call: ts (unix ms), role, tag, and the stats line
    /// itself as one string field. The line stays the single source of truth — this file is
    /// an outlet for it, not a parallel accounting.
    member this.WriteLine (role: string) (tag: string) (line: string) =
        if enabled && not disabled then
            lock gate (fun () ->
                if not disabled then
                    try
                        let s = this.Open()
                        sb.Clear() |> ignore
                        sb.Append "{\"ts\":" |> ignore
                        sb.Append(unixMs ()) |> ignore
                        sb.Append ",\"role\":\"" |> ignore
                        appendJsonEscaped sb role
                        sb.Append "\",\"tag\":\"" |> ignore
                        appendJsonEscaped sb tag
                        sb.Append "\",\"line\":\"" |> ignore
                        appendJsonEscaped sb line
                        sb.Append "\"}\n" |> ignore
                        let text = sb.ToString()
                        let bytes = Text.Encoding.UTF8.GetBytes text
                        s.Write(bytes, 0, bytes.Length)
                        s.Flush true
                        if s.Length >= statsFileCapBytes then
                            s.Dispose()
                            stream <- null
                            rotate <- true
                    with _ ->
                        disabled <- true
                        match stream with
                        | null -> ()
                        | s -> (try s.Dispose() with _ -> ())
                        stream <- null
                        if not warned then
                            warned <- true
                            log ("stats-file disabled after write failure: " + path))
    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                match stream with
                | null -> ()
                | s -> (try s.Dispose() with _ -> ())
                stream <- null)

/// `--stats-file PATH` shared resolution: empty or absent means the sink is disabled
/// (the object still exists, so no caller handles an option or a null).
let statsFileFromOptions (o: Options) =
    new StatsFile(o.TextOr("stats-file", "").Trim())
