module Tbt.Tests.CliTests

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Net
open System.Net.Sockets
open System.Threading
open Xunit
open Tbt.Crypto.Bootstrap
open Tbt.Cli.Common
open Tbt.Session

[<Fact>]
let ``omitting --suites and --x25519 keeps the historical default offer`` () =
    let o = Options([| "--psk-file"; "x"; "--paths"; "4" |])
    let struct (aegis, chacha8, chacha20, x25519) = offerFromOptions o
    Assert.False(aegis)
    Assert.False(chacha8)
    Assert.True(chacha20)
    Assert.False(x25519)
    Assert.Equal(Suite.ChaCha20Poly1305Bit, Suite.advertisedBits chacha8 aegis chacha20)

[<Fact>]
let ``--suites lists the offered suites and --x25519 is a bare flag`` () =
    let o = Options([| "--suites"; "aegis,chacha8,chacha20"; "--x25519" |])
    let struct (aegis, chacha8, chacha20, x25519) = offerFromOptions o
    Assert.True(aegis)
    Assert.True(chacha8)
    Assert.True(chacha20)
    Assert.True(x25519)
    let off = Options([| "--suites"; "chacha20"; "--x25519"; "0" |])
    let struct (_, _, c20, x) = offerFromOptions off
    Assert.True(c20)
    Assert.False(x)

[<Fact>]
let ``describeOffer formats the negotiated suite and X25519 cap`` () =
    Assert.Equal("suite=0x02(chacha20) x25519=0", describeOffer Suite.ChaCha20Poly1305 0us)
    Assert.Equal("suite=0x01(aegis) x25519=1", describeOffer Suite.Aegis128L Caps.X25519)

// ---- PSK file errors: an operator's typo must be one line and exit 2, never a stack dump ----

let private tempDir () =
    let dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tbt-cli-" + System.Guid.NewGuid().ToString("N"))
    System.IO.Directory.CreateDirectory dir |> ignore
    dir

/// Write `content` to a scratch PSK file and remove it (with its directory) afterwards, so a
/// failing assertion cannot leave files behind in /tmp.
let private withPsk (content: string) (f: string -> 'T) =
    let dir = tempDir ()
    let path = System.IO.Path.Combine(dir, "psk.hex")
    System.IO.File.WriteAllText(path, content)
    try f path
    finally System.IO.Directory.Delete(dir, true)

let private missingPath () =
    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tbt-no-such-" + System.Guid.NewGuid().ToString("N"), "psk.hex")

let private usageMessage (act: unit -> 'T) =
    match (try act () |> Choice1Of2 with e -> Choice2Of2 e) with
    | Choice2Of2 (UsageError message) -> message
    | Choice2Of2 other -> failwith ("expected UsageError, got " + other.GetType().Name)
    | Choice1Of2 _ -> failwith "expected UsageError, got a value"

[<Fact>]
let ``a missing psk-file is a usage error that names the path`` () =
    let path = missingPath ()
    let message = usageMessage (fun () -> readPsks path)
    Assert.Contains("psk-file not found", message)
    Assert.Contains(path, message)

[<Fact>]
let ``a psk-file with no keys, bad hex, or the wrong length is a usage error`` () =
    // Empty / comment-only file: unusable, and used to reach `.[0]` as an IndexOutOfRange.
    withPsk "# nothing here\n\n" (fun p -> Assert.Contains("has no keys", usageMessage (fun () -> readPsks p)))
    withPsk "not-hex\n" (fun p -> Assert.Contains("64 hex digits", usageMessage (fun () -> readPsks p)))
    withPsk (String.replicate 32 "0" + "\n") (fun p ->
        Assert.Contains("64 hex digits", usageMessage (fun () -> readPsks p)))
    // The message must never echo key material back to the operator.
    let secret = String.replicate 16 "ab" // 32 hex digits, invalid length
    withPsk (secret + "\n") (fun p -> Assert.DoesNotContain(secret, usageMessage (fun () -> readPsks p)))

[<Fact>]
let ``a valid psk-file still parses into 32-byte keys with comments stripped`` () =
    let keyA = String.replicate 64 "a"
    let keyB = String.replicate 64 "b"
    withPsk ("# comment\n" + keyA + "  # trailing\n\n" + keyB + "\n") (fun p ->
        let keys = readPsks p
        Assert.Equal(2, keys.Length)
        Assert.Equal(32, keys.[0].Length)
        Assert.All(keys.[0], fun b -> Assert.Equal(0xAAuy, b))
        Assert.All(keys.[1], fun b -> Assert.Equal(0xBBuy, b)))

[<Fact>]
let ``an explicit window codec selects window mode rather than silently running legacy`` () =
    Assert.True(windowCodec (Options([| "--codec"; "window" |])))
    Assert.True(windowCodec (Options([| "--codec"; " WiNdOw " |])))

[<Fact>]
let ``an unknown codec name is a usage error and window stays the default`` () =
    Assert.Contains("legacy or window",
                    usageMessage (fun () -> windowCodec (Options([| "--codec"; "bogus" |]))))
    // The window codec is the product path; legacy is an explicit escape hatch only.
    Assert.True(windowCodec (Options([| |])))
    Assert.False(windowCodec (Options([| "--codec"; "legacy" |])))
    Assert.False(windowCodec (Options([| "--codec"; " LeGaCy " |])))

[<Fact>]
let ``window geometry stays inside the receiver budget and never feeds a legacy span`` () =
    // 1448-byte symbols: 128 windows (512 steps) fit in 16 MiB, so the configured 1024 is capped.
    Assert.Equal(512, WindowGeometry.stepsFor 1448 1024)
    // A large MSS shrinks the window instead of allocating past the budget.
    Assert.Equal(112, WindowGeometry.stepsFor 9000 1024)
    let reserved s = int64 (WindowGeometry.stepsFor s 1024 / 4) * (512L + 65L * int64 s)
    Assert.True(reserved 9000 <= (16L <<< 20))
    // The configured span still binds when it is smaller, rounded down to whole windows.
    Assert.Equal(64, WindowGeometry.stepsFor 1448 64)
    Assert.Equal(64, WindowGeometry.stepsFor 1448 65)
    Assert.Equal(16, WindowGeometry.stepsFor 1448 0)
    Assert.Equal(16, WindowGeometry.stepsFor 64519 1024)
    Assert.True(reserved 64519 <= (16L <<< 20))
    // Four windows just exceed the cap at this size; non-positive sizes are invalid too.
    Assert.Throws<ArgumentException>(fun () -> WindowGeometry.stepsFor 64520 1024 |> ignore) |> ignore
    Assert.Throws<ArgumentException>(fun () -> WindowGeometry.stepsFor 0 1024 |> ignore) |> ignore
    Assert.Throws<ArgumentException>(fun () -> WindowGeometry.stepsFor -1 1024 |> ignore) |> ignore

[<Fact>]
let ``bounded options reject values outside the declared range`` () =
    let o = Options([| "--paths"; "0" |])
    Assert.Contains("1..256", usageMessage (fun () -> bounded o "paths" 4 1 256))
    let ok = Options([| |])
    Assert.Equal(4, bounded ok "paths" 4 1 256)

[<Fact>]
let ``a host name prefers an IPv4 result when the resolver returns both`` () =
    let ep = endpoint "localhost:9"
    Assert.Equal(9, ep.Port)
    Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, ep.AddressFamily)

[<Fact>]
let ``CLI endpoints keep literal families and reject bad ports`` () =
    let ipv6 = endpoint "[::1]:19191"
    Assert.Equal(19191, ipv6.Port)
    Assert.Equal(System.Net.Sockets.AddressFamily.InterNetworkV6, ipv6.AddressFamily)
    let ipv4 = endpoint "127.0.0.1:19191"
    Assert.Equal(19191, ipv4.Port)
    Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, ipv4.AddressFamily)
    Assert.Contains("bad endpoint port", usageMessage (fun () -> endpoint "[::1]:0" |> ignore))
    Assert.Contains("bad endpoint port", usageMessage (fun () -> endpoint "127.0.0.1:70000" |> ignore))

[<Fact>]
let ``min-active-paths defaults to the bundle width capped at 16 and rejects zero`` () =
    Assert.Equal(48, defaultMinActivePaths (Some 48) 64)
    Assert.Equal(64, defaultMinActivePaths (Some 64) 64)
    // At or below the cap the full bundle stays active: small deployments are unchanged.
    Assert.Equal(16, defaultMinActivePaths None 16)
    Assert.Equal(8, defaultMinActivePaths None 8)
    Assert.Equal(1, defaultMinActivePaths None 0)
    // Above the cap the floor stays 16, leaving spare tuples for widening.
    Assert.Equal(16, defaultMinActivePaths None 20)
    Assert.Equal(16, defaultMinActivePaths None 256)
    Assert.Contains("positive integer", usageMessage (fun () -> defaultMinActivePaths (Some 0) 64 |> ignore))

[<Fact>]
let ``operator mistakes are usage errors, not internal errors`` () =
    // These used to raise plain `failwith`, which the old top-level catch labelled
    // "internal error" and exited 1 — a different contract from a missing PSK (exit 2).
    Assert.Contains("bad option: -x", usageMessage (fun () -> Options [| "-x" |] |> ignore))
    Assert.Contains("missing option --psk-file", usageMessage (fun () -> Options([||]).Text "psk-file" |> ignore))
    let badNumber = Options [| "--paths"; "abc" |]
    Assert.Contains("needs an integer", usageMessage (fun () -> badNumber.Int("paths", 4) |> ignore))
    Assert.Contains("bad endpoint: nope", usageMessage (fun () -> endpoint "nope" |> ignore))

[<Fact>]
let ``the client exits 2 on a missing psk-file instead of aborting with a stack`` () =
    // Regression: this used to throw DirectoryNotFoundException out of `Client.runCore` →
    // unhandled exception → .NET abort (exit 134) with a full stack trace.
    let args =
        [| "client"; "--server"; "127.0.0.1:9"; "--listen"; "127.0.0.1:9"; "--psk-file"; missingPath () |]
    Assert.Equal(2, Tbt.Cli.Program.main args)

[<Fact>]
let ``invalid recovery options fail before waiting for a peer`` () =
    withPsk (String.replicate 32 "ab") (fun path ->
        for name, value in [ "--no-path-cap-s", "-1"; "--min-active-paths", "0"; "--server-ports", "" ] do
            let args =
                [| "client"; "--server"; "127.0.0.1:9"; "--listen"; "127.0.0.1:9"; "--psk-file"; path; name; value |]
            Assert.Equal(2, Tbt.Cli.Program.main args))

[<Fact>]
let ``the spawned CLI is the same configuration and framework as these tests`` () =
    // The previous resolver searched `src/Tbt.Cli/bin` recursively and ranked only by target
    // framework, so a stale `Debug` build tied with the `Release` one and filesystem order
    // decided. This pins the property that makes the result deterministic: the CLI directory is
    // declared at build time and matches this test assembly's own `bin/<Configuration>/<tfm>`.
    let asm = System.Reflection.Assembly.GetExecutingAssembly()
    let metadata =
        asm.GetCustomAttributes(typeof<System.Reflection.AssemblyMetadataAttribute>, false)
        |> Array.map (fun a -> a :?> System.Reflection.AssemblyMetadataAttribute)
        |> Array.tryFind (fun a -> a.Key = "TbtCliOutput")
    let declared =
        match metadata with
        | Some a when not (System.String.IsNullOrWhiteSpace a.Value) -> a.Value
        | _ -> failwith "no TbtCliOutput metadata on the test assembly (see Tbt.Session.Tests.fsproj)"
    // .../bin/Release/net10.0/Tbt.Session.Tests.dll -> configuration "Release", framework "net10.0"
    // The leaf is the target framework and its parent is the configuration; reading them in the
    // other order would compare against "net10.0/Release", which no output path ever ends with.
    let tfmDir = System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)
    let configDir = System.IO.Path.GetDirectoryName tfmDir
    let expected = System.IO.Path.GetFileName configDir + "/" + System.IO.Path.GetFileName tfmDir
    let declaredUnix = declared.Replace('\\', '/')
    Assert.EndsWith(expected, declaredUnix)
    // ... and it must be the CLI's tree, not, say, this test project's own output that happens to
    // share the same "<Configuration>/<tfm>" tail.
    Assert.Contains("/src/Tbt.Cli/bin/", declaredUnix)
    Assert.True(System.IO.Directory.Exists declared, "declared CLI output directory does not exist: " + declared)

/// Resolve the built CLI through build-time metadata, not through the filesystem.
///
/// The test assembly carries `TbtCliOutput` (injected by Tbt.Session.Tests.fsproj as
/// `$(Configuration)/$(TargetFramework)`), so there is exactly one candidate and it is the
/// build the tests were compiled against. A recursive search under `src/Tbt.Cli/bin` is not
/// reproducible: it also matches a stale `Debug` output or a leftover `-r <rid>` publish, and
/// F# `Seq.sortBy` preserves enumeration order for ties, so which one won would depend on the
/// filesystem rather than on the code under test. `TBTUN_CLI_DLL` remains the explicit
/// escape hatch for an unusual output path.
let private cliDll () =
    let overridePath = System.Environment.GetEnvironmentVariable "TBTUN_CLI_DLL"
    if not (System.String.IsNullOrWhiteSpace overridePath) then
        if System.IO.File.Exists overridePath then overridePath
        else failwith ("TBTUN_CLI_DLL points at no file: " + overridePath)
    else
        let declared =
            System.Reflection.Assembly.GetExecutingAssembly()
                .GetCustomAttributes(typeof<System.Reflection.AssemblyMetadataAttribute>, false)
            |> Array.map (fun a -> a :?> System.Reflection.AssemblyMetadataAttribute)
            |> Array.tryFind (fun a -> a.Key = "TbtCliOutput")
            |> Option.map (fun a -> a.Value)
        match declared with
        | None ->
            failwith
                "the test assembly carries no TbtCliOutput metadata; build it from tests/Tbt.Session.Tests \\
                 or set TBTUN_CLI_DLL"
        | Some dir ->
            let candidate = System.IO.Path.Combine(dir, "tbtun.dll")
            if not (System.IO.File.Exists candidate) then
                failwith ("no tbtun.dll at " + candidate + "; build src/Tbt.Cli in the same configuration")
            if not (System.IO.File.Exists(System.IO.Path.ChangeExtension(candidate, ".runtimeconfig.json"))) then
                failwith ("tbtun.dll at " + candidate + " has no runtimeconfig.json")
            candidate

let private runCliCapturing (args: string list) =
    // A child process owns its stderr, so parallel xUnit tests cannot race on Console.Error.
    let dll = cliDll ()
    let psi = System.Diagnostics.ProcessStartInfo "dotnet"
    for a in dll :: args do psi.ArgumentList.Add a
    psi.UseShellExecute <- false
    psi.RedirectStandardError <- true
    psi.RedirectStandardOutput <- true
    use p = System.Diagnostics.Process.Start psi
    // Drain both pipes while the child runs. Reading one to the end first serialises the two
    // reads and can block a child that fills the other pipe; the reads are independent.
    let errTask = p.StandardError.ReadToEndAsync()
    let outTask = p.StandardOutput.ReadToEndAsync()
    Assert.True(p.WaitForExit 60000, "the CLI process did not exit within 60 s")
    let err = errTask.GetAwaiter().GetResult()
    outTask.GetAwaiter().GetResult() |> ignore
    p.ExitCode, err

[<Fact>]
let ``top-level help flags exit zero in-process while no arguments still exit two`` () =
    // In-process calls only assert the exit code: Console.Error is process-global and xUnit may
    // run tests in parallel. Usage text is checked through a child process below.
    Assert.Equal(0, Tbt.Cli.Program.main [| "--help" |])
    Assert.Equal(0, Tbt.Cli.Program.main [| "-h" |])
    Assert.Equal(2, Tbt.Cli.Program.main [||])

[<Fact>]
let ``top-level help prints usage as a real process while no arguments still exit two`` () =
    // The three invocations are independent child processes with private pipes, so they run
    // concurrently: the fact then costs one process start of latency instead of three. Each
    // keeps its own exit code and text assertions, unchanged and in the same order.
    // `async { return <sync call> }` only wraps the blocking spawn — it never yields, so the
    // three children would start one after another. Start each on its own thread instead: three
    // concurrent process starts cost the wall-clock of one.
    let results =
        [ [ "--help" ]; [ "-h" ]; [] ]
        |> List.map (fun args ->
            async {
                return! Async.AwaitTask(System.Threading.Tasks.Task.Run(fun () -> runCliCapturing args)) })
        |> Async.Parallel
        |> Async.RunSynchronously
    let longRc, longErr = results.[0]
    Assert.Equal(0, longRc)
    Assert.Contains("usage:", longErr)
    Assert.DoesNotContain("   at ", longErr)

    let shortRc, shortErr = results.[1]
    Assert.Equal(0, shortRc)
    Assert.Contains("usage:", shortErr)
    Assert.DoesNotContain("   at ", shortErr)

    // The existing CI contract remains: no arguments are an error and still print usage.
    let bareRc, bareErr = results.[2]
    Assert.Equal(2, bareRc)
    Assert.Contains("usage:", bareErr)
    Assert.DoesNotContain("   at ", bareErr)

[<Fact>]
let ``the real process exits 2 with one readable line for a missing psk-file`` () =
    // In-process `Program.main` cannot prove what the OS sees. This spawns the built CLI, so a
    // regression back to an unhandled exception (abort, exit 134, stack dump) fails here.
    let rc, err = runCliCapturing [ "client"; "--server"; "127.0.0.1:9"; "--listen"; "127.0.0.1:9"; "--psk-file"; missingPath () ]
    Assert.Equal(2, rc)
    Assert.Contains("tbtun: psk-file not found", err)
    Assert.DoesNotContain("   at ", err) // a stack frame means the unhandled-exception path is back

// ---- SIGTERM must wake the poller and drain in bounded time, not linger for 100 s ----

let private freeLoopbackPort () =
    // Reserve an ephemeral port and release it: the same narrow-window idiom the socket
    // fixtures use. The server binds it immediately afterwards.
    use probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    probe.Bind(IPEndPoint(IPAddress.Loopback, 0))
    (probe.LocalEndPoint :?> IPEndPoint).Port

[<Fact>]
let ``server exits promptly on SIGTERM and logs graceful shutdown`` () =
    withPsk (String.replicate 32 "ab") (fun pskPath ->
        let dll = cliDll ()
        let port = freeLoopbackPort ()
        let psi = ProcessStartInfo "dotnet"
        for a in
            [ dll
              "server"
              "--listen"; sprintf "127.0.0.1:%d" port
              "--target"; "127.0.0.1:9"
              "--psk-file"; pskPath ] do
            psi.ArgumentList.Add a
        psi.UseShellExecute <- false
        psi.RedirectStandardError <- true
        psi.RedirectStandardOutput <- true
        use p = Process.Start psi
        // Consume both streams on their own readers; a full pipe would block the child
        // before it ever reached the shutdown path we are measuring.
        let lines = ConcurrentQueue<string>()
        use ready = new ManualResetEventSlim(false)
        let recordLine (line: string) =
            if not (isNull line) then
                lines.Enqueue line
                if line.Contains "server on" then ready.Set()
        p.OutputDataReceived.Add(fun e -> recordLine e.Data)
        p.ErrorDataReceived.Add(fun e -> recordLine e.Data)
        p.BeginOutputReadLine()
        p.BeginErrorReadLine()
        let logText () = String.concat "\n" (lines.ToArray())
        try
            Assert.True(ready.Wait(10_000), "server never printed 'server on': " + logText ())
            // SIGTERM, not Kill(): the whole point is the cooperative, wake-driven drain.
            use killer = Process.Start(ProcessStartInfo("/bin/kill", sprintf "-TERM %d" p.Id))
            Assert.True(killer.WaitForExit(5000), "kill -TERM did not return")
            Assert.Equal(0, killer.ExitCode)
            let sent = Stopwatch.StartNew()
            let exited = p.WaitForExit(5000)
            sent.Stop()
            Assert.True(exited, sprintf "server ignored SIGTERM after %.0f ms: %s" sent.Elapsed.TotalMilliseconds (logText ()))
            p.WaitForExit() // flush the async stdout/stderr callbacks before reading
            Assert.Equal(0, p.ExitCode)
            let text = logText ()
            Assert.Contains("shutdown requested", text)
            Assert.Contains("draining", text)
            Assert.Contains("stopped", text)
        finally
            if not p.HasExited then
                try p.Kill(true) with _ -> ()
                p.WaitForExit(2000) |> ignore
        )

// ---- 0.3.0 maturation contract: version provenance, config/profile/check, drain bounds, stats schema ----

let private validPskContent = String.replicate 32 "ab"

let private withTempFile (name: string) (content: string) (f: string -> 'T) =
    let dir = tempDir ()
    let path = System.IO.Path.Combine(dir, name)
    System.IO.File.WriteAllText(path, content)
    try f path
    finally System.IO.Directory.Delete(dir, true)

let private clientMainArgs (pskPath: string) (port: int) (extra: string[]) =
    Array.append
        [| "client"; "--server"; "127.0.0.1:9"; "--listen"; sprintf "127.0.0.1:%d" port; "--psk-file"; pskPath |]
        extra

let private serverMainArgs (pskPath: string) (port: int) (extra: string[]) =
    Array.append
        [| "server"; "--target"; "127.0.0.1:9"; "--psk-file"; pskPath; "--listen"; sprintf "127.0.0.1:%d" port |]
        extra

let private clientCheckChildArgs (pskPath: string) (port: int) (extra: string list) =
    [ "client"; "--server"; "127.0.0.1:9"; "--listen"; sprintf "127.0.0.1:%d" port; "--psk-file"; pskPath; "--check" ]
    @ extra

[<Fact>]
let ``versionLine carries the baked SemVer plus source revision`` () =
    let line = versionLine ()
    Assert.True(line.StartsWith "tbtun 0.3.0+", "versionLine lost its SemVer+sha shape: " + line)
    Assert.DoesNotContain("0.0.0.0", line)
    Assert.Equal(0, Tbt.Cli.Program.main [| "--version" |])

[<Fact>]
let ``unknown and removed K3 options are usage errors on both roles`` () =
    withPsk validPskContent (fun pskPath ->
        let port = freeLoopbackPort ()
        Assert.Equal(2, Tbt.Cli.Program.main (clientMainArgs pskPath port [| "--bogus-unknown-flag"; "1" |]))
        Assert.Equal(2, Tbt.Cli.Program.main (serverMainArgs pskPath port [| "--bogus-unknown-flag"; "1" |]))
        // DECISIONS K3: --rate-group-bdp-exp was permanently rejected and removed in 0.3.0.
        Assert.Equal(2, Tbt.Cli.Program.main (clientMainArgs pskPath port [| "--rate-group-bdp-exp"; "1" |]))
        Assert.Equal(2, Tbt.Cli.Program.main (serverMainArgs pskPath port [| "--rate-group-bdp-exp"; "1" |])))

[<Fact>]
let ``check mode validates profiles without binding the listen port`` () =
    withPsk validPskContent (fun pskPath ->
        for profile in [ "production"; "low-mem" ] do
            let port = freeLoopbackPort ()
            Assert.Equal(0, Tbt.Cli.Program.main (clientMainArgs pskPath port [| "--profile"; profile; "--check" |]))
            // --check must not have bound (or left bound) the listen endpoint.
            use probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            probe.Bind(IPEndPoint(IPAddress.Loopback, port))
        let port = freeLoopbackPort ()
        Assert.Equal(0, Tbt.Cli.Program.main (serverMainArgs pskPath port [| "--profile"; "production"; "--check" |]))
        use probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        probe.Bind(IPEndPoint(IPAddress.Loopback, port)))

[<Fact>]
let ``unknown profiles and missing or nested config files are usage errors`` () =
    withPsk validPskContent (fun pskPath ->
        let port = freeLoopbackPort ()
        Assert.Equal(2, Tbt.Cli.Program.main (clientMainArgs pskPath port [| "--profile"; "unknown-prof"; "--check" |]))
        Assert.Equal(2, Tbt.Cli.Program.main (serverMainArgs pskPath port [| "--profile"; "unknown-prof"; "--check" |]))
        Assert.Equal(2, Tbt.Cli.Program.main [| "client"; "--config"; "/nonexistent/tbt-missing.conf"; "--check" |])
        // A config file must not point at another config file.
        withTempFile "nested.conf" "config = other.conf\n" (fun cfg ->
            Assert.Equal(2, Tbt.Cli.Program.main (clientMainArgs pskPath port [| "--config"; cfg; "--check" |])))
        withTempFile "malformed.conf" "= orphan-value\n" (fun cfg ->
            Assert.Equal(2, Tbt.Cli.Program.main (clientMainArgs pskPath port [| "--config"; cfg; "--check" |]))))

[<Fact>]
let ``a config file supplies required values including comments blanks and boolean text`` () =
    withPsk validPskContent (fun pskPath ->
        let port = freeLoopbackPort ()
        let content =
            "# full-line comment\n\nserver = 127.0.0.1:9\nlisten 127.0.0.1:" + string port
            + "\npsk-file = " + pskPath + "\ncodec = window\ncarrier = kernel\nx25519 = false\n"
        withTempFile "client.conf" content (fun cfg ->
            Assert.Equal(0, Tbt.Cli.Program.main [| "client"; "--config"; cfg; "--check" |])))

[<Fact>]
let ``config file keys are role-validated including boolean-off and wrong-role names`` () =
    withPsk validPskContent (fun pskPath ->
        let port = freeLoopbackPort ()
        // A misspelled key in --config is a usage error on both roles, not silently ignored.
        withTempFile "bogus.conf" "bogus-unknown-flag = 1\n" (fun cfg ->
            Assert.Equal(2, Tbt.Cli.Program.main (clientMainArgs pskPath port [| "--config"; cfg; "--check" |]))
            Assert.Equal(2, Tbt.Cli.Program.main (serverMainArgs pskPath port [| "--config"; cfg; "--check" |])))
        // Boolean-off still names the key: removal from the values must not smuggle it past validation.
        withTempFile "bogus-off.conf" "bogus-unknown-flag = false\n" (fun cfg ->
            Assert.Equal(2, Tbt.Cli.Program.main (clientMainArgs pskPath port [| "--config"; cfg; "--check" |])))
        // A server-only key named by a client config is rejected for the client role...
        withTempFile "serverkey.conf" "max-paths = 64\n" (fun cfg ->
            Assert.Equal(2, Tbt.Cli.Program.main (clientMainArgs pskPath port [| "--config"; cfg; "--check" |])))
        // ...and a client-only key named by a server config is rejected for the server role.
        withTempFile "clientkey.conf" "paths = 4\n" (fun cfg ->
            Assert.Equal(2, Tbt.Cli.Program.main (serverMainArgs pskPath port [| "--config"; cfg; "--check" |]))))

[<Fact>]
let ``config precedence is CLI over config over profile over default`` () =
    withPsk validPskContent (fun pskPath ->
        let port = freeLoopbackPort ()
        // Config beats the production profile's 16777216 clamp.
        withTempFile "clamp.conf" (sprintf "window-clamp = 1111111\n") (fun cfg ->
            let rc, err = runCliCapturing (clientCheckChildArgs pskPath port [ "--config"; cfg; "--profile"; "production" ])
            Assert.Equal(0, rc)
            Assert.Contains("1111111", err)
            Assert.DoesNotContain("16777216", err)
            // An explicit CLI value beats the config file.
            let rc2, err2 =
                runCliCapturing (clientCheckChildArgs pskPath port [ "--config"; cfg; "--profile"; "production"; "--window-clamp"; "2222222" ])
            Assert.Equal(0, rc2)
            Assert.Contains("2222222", err2)
            Assert.DoesNotContain("1111111", err2))
        // The profile beats the compiled-in default when neither CLI nor config sets the value.
        let rc3, err3 = runCliCapturing (clientCheckChildArgs pskPath port [ "--profile"; "low-mem" ])
        Assert.Equal(0, rc3)
        Assert.Contains("2097152", err3)
        Assert.DoesNotContain("600000", err3)
        // With nothing layered on top, the historical default is what the summary reports.
        let rc4, err4 = runCliCapturing (clientCheckChildArgs pskPath port [])
        Assert.Equal(0, rc4)
        Assert.Contains("600000", err4))

[<Fact>]
let ``server carrier and listener contradictions exit two instead of an unhandled exception`` () =
    withPsk validPskContent (fun pskPath ->
        let port = freeLoopbackPort ()
        let listenArg = sprintf "127.0.0.1:%d" port
        // udp + tun were a failwith pair; both must now be the exit-2 usage contract.
        Assert.Equal(2, Tbt.Cli.Program.main
            [| "server"; "--target"; "127.0.0.1:9"; "--psk-file"; pskPath
               "--listen"; listenArg; "--tun"; "tbt0"; "--tun-listen"; listenArg; "--carrier"; "udp" |])
        Assert.Equal(2, Tbt.Cli.Program.main
            [| "server"; "--target"; "127.0.0.1:9"; "--psk-file"; pskPath
               "--listen"; listenArg; "--listen-ports"; "19192"; "--carrier"; "udp" |])
        Assert.Equal(2, Tbt.Cli.Program.main
            [| "server"; "--target"; "127.0.0.1:9"; "--psk-file"; pskPath |])
        Assert.Equal(2, Tbt.Cli.Program.main
            [| "server"; "--target"; "127.0.0.1:9"; "--psk-file"; pskPath; "--carrier"; "udp" |]))

[<Fact>]
let ``shutdown drain bounds are enforced before any socket is opened`` () =
    withPsk validPskContent (fun pskPath ->
        let port = freeLoopbackPort ()
        Assert.Equal(2, Tbt.Cli.Program.main (clientMainArgs pskPath port [| "--shutdown-drain-ms"; "50"; "--check" |]))
        Assert.Equal(2, Tbt.Cli.Program.main (clientMainArgs pskPath port [| "--shutdown-drain-ms"; "99999"; "--check" |]))
        Assert.Equal(0, Tbt.Cli.Program.main (clientMainArgs pskPath port [| "--shutdown-drain-ms"; "500"; "--check" |]))
        Assert.Equal(2, Tbt.Cli.Program.main (serverMainArgs pskPath port [| "--shutdown-drain-ms"; "50"; "--check" |]))
        Assert.Equal(0, Tbt.Cli.Program.main (serverMainArgs pskPath port [| "--shutdown-drain-ms"; "500"; "--check" |])))

[<Fact>]
let ``role help advertises config profile check and drain without the removed K3 flag`` () =
    let clientRc, clientErr = runCliCapturing [ "client"; "--help" ]
    Assert.Equal(0, clientRc)
    Assert.Contains("--config", clientErr)
    Assert.Contains("--profile", clientErr)
    Assert.Contains("--check", clientErr)
    Assert.Contains("--shutdown-drain-ms", clientErr)
    Assert.DoesNotContain("--rate-group-bdp-exp", clientErr)
    let serverRc, serverErr = runCliCapturing [ "server"; "--help" ]
    Assert.Equal(0, serverRc)
    Assert.Contains("--config", serverErr)
    Assert.Contains("--shutdown-drain-ms", serverErr)
    Assert.DoesNotContain("--rate-group-bdp-exp", serverErr)

[<Fact>]
let ``stats file emits schema one and the build label with a cleaned tag`` () =
    let dir = tempDir ()
    try
        let path = System.IO.Path.Combine(dir, "stats.jsonl")
        use sf = new StatsFile(path)
        sf.WriteLine "client" " session_tag=abc123" "payload \"quoted\" value"
        sf.WriteLine "server" "plain-tag" "second line"
        let text = System.IO.File.ReadAllText(path)
        Assert.Contains("\"schema\":1", text)
        Assert.Contains("\"build\":\"tbtun 0.3.0+", text)
        Assert.Contains("\"tag\":\"abc123\"", text)
        Assert.DoesNotContain("session_tag=", text)
        Assert.Contains("\"tag\":\"plain-tag\"", text)
        use doc = System.Text.Json.JsonDocument.Parse(text.Trim().Split('\n').[0])
        Assert.Equal(1, doc.RootElement.GetProperty("schema").GetInt32())
        Assert.True(doc.RootElement.GetProperty("build").GetString().StartsWith "tbtun 0.3.0+")
        Assert.Equal("abc123", doc.RootElement.GetProperty("tag").GetString())
        Assert.Contains("quoted", doc.RootElement.GetProperty("line").GetString())
    finally
        System.IO.Directory.Delete(dir, true)

[<Fact>]
let ``stats file to an unwritable path disables itself without throwing`` () =
    let dir = tempDir ()
    try
        let path = System.IO.Path.Combine(dir, "no-such-dir", "stats.jsonl")
        use sf = new StatsFile(path)
        sf.WriteLine "client" "tag" "must not throw"
        sf.WriteLine "client" "tag" "second write stays disabled"
    finally
        System.IO.Directory.Delete(dir, true)

let private runClientSignal (signal: string) =
    withPsk validPskContent (fun pskPath ->
        let dll = cliDll ()
        let port = freeLoopbackPort ()
        let clientArgs =
            [ dll
              "client"
              "--server"; "127.0.0.1:9"
              "--listen"; sprintf "127.0.0.1:%d" port
              "--psk-file"; pskPath ]
        // A non-interactive shell runs background jobs with SIGINT (and SIGQUIT)
        // set to SIG_IGN, and that ignored disposition is inherited across exec.
        // .NET deliberately preserves an inherited SIG_IGN for SIGINT/SIGQUIT, so
        // a client started that way never installs its handler and ignores -INT.
        // The product must not override the inherited disposition (a daemonized
        // client may rely on it); instead the test resets SIGINT to its default
        // at the launch boundary, restoring the interactive-terminal semantics
        // the test means to exercise. SIGTERM is never ignored by shells, so it
        // needs no reset.
        let psi =
            if System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux)
               && System.IO.File.Exists "/usr/bin/env" then
                let p = ProcessStartInfo "/usr/bin/env"
                p.ArgumentList.Add "--default-signal=INT"
                p.ArgumentList.Add "dotnet"
                for a in clientArgs do p.ArgumentList.Add a
                p
            else
                let p = ProcessStartInfo "dotnet"
                for a in clientArgs do p.ArgumentList.Add a
                p
        psi.UseShellExecute <- false
        psi.RedirectStandardError <- true
        psi.RedirectStandardOutput <- true
        use p = Process.Start psi
        let lines = ConcurrentQueue<string>()
        use ready = new ManualResetEventSlim(false)
        let recordLine (line: string) =
            if not (isNull line) then
                lines.Enqueue line
                if line.Contains "client listening" then ready.Set()
        p.OutputDataReceived.Add(fun e -> recordLine e.Data)
        p.ErrorDataReceived.Add(fun e -> recordLine e.Data)
        p.BeginOutputReadLine()
        p.BeginErrorReadLine()
        let logText () = String.concat "\n" (lines.ToArray())
        try
            Assert.True(ready.Wait(10_000), "client never printed 'client listening': " + logText ())
            use killer = Process.Start(ProcessStartInfo("/bin/kill", signal + " " + string p.Id))
            Assert.True(killer.WaitForExit(5000), "kill did not return")
            Assert.Equal(0, killer.ExitCode)
            Assert.True(p.WaitForExit(5000), sprintf "client ignored %s: %s" signal (logText ()))
            p.WaitForExit() |> ignore
            Assert.Equal(0, p.ExitCode)
            logText ()
        finally
            if not p.HasExited then
                try p.Kill(true) with _ -> ()
                p.WaitForExit(2000) |> ignore)

[<Fact>]
let ``client exits promptly on SIGTERM in the handshake wait`` () =
    let text = runClientSignal "-TERM"
    Assert.Contains("client listening", text)

[<Fact>]
let ``client exits promptly on SIGINT in the handshake wait`` () =
    let text = runClientSignal "-INT"
    Assert.Contains("client listening", text)
