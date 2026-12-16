module Tbt.Cli.Program

open Tbt.Cli.Common

let private usage =
    "usage:\n"
    + "  tbtun client --server HOST:PORT --listen ADDR:PORT --psk-file FILE [--paths 4] [--server-ports PORTS] [--min-active-paths min(paths,16)] [--mss 1448] [--window 1024] [--window-clamp 600000] [--uplink-pace 0] [--tuple-mbit 0] [--rate-group-bdp-exp 0|1 (experimental)] [--policed-passthrough 0|1 (experimental)] [--gate-pass2 262144] [--notsent-lowat 16384] [--tx-slots 64] [--io-threads min(4,cpus)] [--user-timeout-ms 30000] [--path-rotate-s 60] [--no-path-cap-s 90] [--no-path-exit-ms 3000] [--new-repair 0] [--repair-clock srtt|minrtt] [--suites chacha20] [--x25519]\n"
    + "  tbtun server --target HOST:PORT --psk-file FILE [--listen ADDR:PORT | --tun NAME --tun-listen ADDR:PORT] [--listen-ports PORTS] [--tun-txqueuelen 20000] [--tun-drain adaptive|full|main] [--tun-recv-budget 128] [--tun-recv-yield-us 2000] [--tun-sndbuf 2000000] [--max-paths 64] [--no-path-grace-s 105] [--min-active-paths min(max-paths,16)] [--mss 1448] [--window 1024] [--window-clamp 600000] [--pace 0] [--rate-group-bdp-exp 0|1 (experimental)] [--policed-passthrough 0|1 (experimental)] [--gate-pass2 262144] [--notsent-lowat 16384] [--tx-slots 64] [--io-threads min(4,cpus)] [--user-timeout-ms 30000] [--new-repair 0] [--repair-clock srtt|minrtt] [--stats-s 0] [--stats-file PATH]\n"
    + "  tbtun --version            print this build's version label\n"

[<EntryPoint>]
let main argv =
    if argv.Length = 0 then
        System.Console.Error.WriteLine usage
        2
    elif argv.[0] = "-h" || argv.[0] = "--help" then
        // Top-level help is not a role and must not fall through to the unknown-role error.
        // Role-specific help remains in Client.run/Server.run.
        System.Console.Error.WriteLine usage
        0
    elif argv |> Array.exists (fun a -> a = "--version") then
        // Answered before role dispatch, so `tbtun client --version` cannot start a client by
        // accident. No option *value* can equal "--version": the parser treats every --prefixed
        // token as an option name, never as a value, so scanning all of argv cannot misfire.
        System.Console.Out.WriteLine(versionLine ())
        0
    else
        let o = Options(argv.[1..])
        match System.Environment.GetEnvironmentVariable "TBT_TRACE" with
        | null | "" -> ()
        | prefix ->
            Tbt.Contracts.Trace.start (prefix + "." + argv.[0] + "." + string System.Environment.ProcessId)
            System.AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> Tbt.Contracts.Trace.flush ())
        try
            match argv.[0] with
            | "client" -> Client.run o
            | "server" -> Server.run o
            | _ ->
                System.Console.Error.WriteLine usage
                2
        with
        | UsageError message ->
            // A bad invocation is one line for the operator, not a stack trace. Every other
            // exception is a bug in tbtun and is left to the runtime: masking it as a tidy
            // one-liner would hide the stack the bug report needs.
            System.Console.Error.WriteLine("tbtun: " + message)
            2
