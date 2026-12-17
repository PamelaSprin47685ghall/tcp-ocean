module Tbt.Cli.Program

open Tbt.Cli.Common

let private usage = usageText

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
        try
            let o = Options(argv.[1..])
            match System.Environment.GetEnvironmentVariable "TBT_TRACE" with
            | null | "" -> ()
            | prefix ->
                Tbt.Contracts.Trace.start (prefix + "." + argv.[0] + "." + string System.Environment.ProcessId)
                System.AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> Tbt.Contracts.Trace.flush ())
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
        | CheckPassed summary ->
            System.Console.Error.WriteLine summary
            0
