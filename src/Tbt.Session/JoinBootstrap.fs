/// Client bootstrap timing. A handshake wave has one deadline, including its
/// backoffs. A JOIN is one attempt: PathPool owns its retry and incarnation.
module Tbt.Session.JoinBootstrap

open System
open System.Threading
open System.Threading.Tasks

[<Literal>]
let DefaultRttMs = 400

[<Literal>]
let DefaultLoss = 0.30

/// Leave time for independent attempts before the server drops a pending
/// bootstrap (15 s). A silent peer does not get a fresh timeout for each read.
[<Literal>]
let HandshakeBudgetMs = 12_000

/// Two RTTs for TCP + the offer/reply, plus room for retransmission. At higher
/// loss allow both the 1 s and 2 s RTO, not five consecutive doublings on one
/// tuple. Clamp before multiplying: RTT comes from the command line.
let socketTimeoutMs (rttMs: int) (loss: float) =
    let rtt = min 4000 (max 0 rttMs)
    let retry = if loss >= 0.2 then 3000 else 1000
    min 8000 (max 2000 (2 * rtt + retry))

/// Bound a JOIN by the measured RTT, a third of the no-path cap and the
/// server's pending deadline. Even a short explicit cap must allow a retry.
let rejoinTimeoutMs (srttMs: int) (capMs: int) (serverPendingMs: int) =
    let baseBudget =
        if srttMs > 0 then max 4000 (8 * min 1000 srttMs + 2000)
        else 8000
    let pendingCap = if serverPendingMs > 0 then max 1 (serverPendingMs - 2000) else baseBudget
    let capThird = if capMs > 0 then max 1 (capMs / 3) else baseBudget
    min baseBudget (min pendingCap capThird)

/// Number of independent offers in a handshake wave.
let maxAttempts (loss: float) =
    if loss >= 0.2 then 5 elif loss >= 0.05 then 4 else 3

/// Delay before retry `attempt` (0-based, after the first failure).
let backoffMs (rttMs: int) (attempt: int) =
    let r = min 2000 (max 200 rttMs)
    min 2000 (r <<< min 4 (max 0 attempt))

/// Retry only explicit transport/handshake failures. Programming and option
/// errors must escape, not turn into an endless reconnect. The caller retains
/// its PSK/port cursor across waves. A successful result transfers ownership
/// even when cancellation races its publication.
let tryRepeatedAsync attempts (budgetMs: int) (backoff: int -> int) (stop: CancellationToken)
                     (tryOnce: CancellationToken -> Task<Result<'T, string>>) =
    task {
        use wave = CancellationTokenSource.CreateLinkedTokenSource stop
        wave.CancelAfter budgetMs
        let mutable result = Error "handshake timed out"
        let mutable attempt = 0
        try
            while attempt < attempts && Result.isError result && not wave.IsCancellationRequested do
                if attempt > 0 then do! Task.Delay(backoff (attempt - 1), wave.Token)
                let! outcome = tryOnce wave.Token
                result <- outcome
                attempt <- attempt + 1
        with :? OperationCanceledException when wave.IsCancellationRequested -> ()
        return result
    }

[<Literal>]
let DefaultConcurrency = 32

/// In-flight JOIN cap used by the client (at least 1, at most 64).
let clampConcurrency (n: int) = min 64 (max 1 n)

/// Waves needed to join `remaining` paths at this concurrency.
let waves (remaining: int) (concurrency: int) =
    let c = clampConcurrency concurrency
    let n = max 0 remaining
    if n = 0 then 0 else (n + c - 1) / c
