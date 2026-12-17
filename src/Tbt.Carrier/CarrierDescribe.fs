namespace Tbt.Carrier

open System.Text
open Tbt.Session

/// Pure `Describe()` fragments with explicit parameters: no captures, no
/// `StringBuilder` allocated here — the carrier-owned reusable buffers are
/// passed in, so the periodic snapshot keeps its zero-allocation profile.
module internal CarrierDescribe =
    let appendFlowDiagnostics (session: Session) (now: int64) (creditDiag: StringBuilder) (peerDiag: StringBuilder) (pendDiag: StringBuilder) : unit =
        let mutable shown = 0
        let mutable fs = 0
        while fs < 256 && shown < 4 do
            let f = session.Flows.[fs]
            if f.Active then
                if creditDiag.Length > 0 then creditDiag.AppendValue(' ') |> ignore
                creditDiag.AppendValue(fs).AppendValue(':').AppendValue(f.Gen).AppendValue(':')
                    .AppendValue(f.TxOffset).AppendValue('/').AppendValue(f.TxLimit).AppendValue(':')
                    .AppendValue(f.RxDelivered).AppendValue('/').AppendValue(f.Reserve.Count) |> ignore
                if peerDiag.Length > 0 then peerDiag.AppendValue(' ') |> ignore
                // `TxDeliveredReported` is the peer's rx CUSTODY frontier as last reported, so it
                // lags by one FLOW_STATE page and is not its read position. `ageMs` is a LOCAL
                // age of that acceptance (needs no clock agreement with the peer); `-` means no
                // report has been accepted for this generation yet. stale/foreign/regr are
                // cumulative counters, so read their deltas between stats lines.
                peerDiag.AppendValue(fs).AppendValue(':').AppendValue(f.Gen).AppendValue(':')
                    .AppendValue(f.TxDeliveredReported).AppendValue(':')
                    .AppendValue(if f.TxReportNs > 0L then (now - f.TxReportNs) / 1_000_000L else -1L).AppendValue(':')
                    .AppendValue(f.TxReportsStale).AppendValue('/').AppendValue(f.TxReportsForeign).AppendValue('/')
                    .AppendValue(f.TxDeliveredRegressions) |> ignore
                if pendDiag.Length > 0 then pendDiag.AppendValue(' ') |> ignore
                let head = f.PendingHeadOffset
                pendDiag.AppendValue(fs).AppendValue(':').AppendValue(f.Gen).AppendValue(':').AppendValue(f.Pending.Count).AppendValue(':')
                    .AppendValue(if head = System.UInt64.MaxValue then -1L else int64 head) |> ignore
                shown <- shown + 1
            fs <- fs + 1

    let sessionKindText (kind: PathKind) : string =
        match kind with
        | PathKind.Physical -> "Physical"
        | PathKind.Policed -> "Policed"
        | PathKind.Mixed -> "Mixed"
        | _ -> "Unknown"

    let hintText (hint: bool option) : string =
        match hint with
        | None -> "none"
        | Some true -> "true"
        | Some false -> "false"

    let evidenceText (evidence: WidenEvidence) : string =
        match evidence with
        | WidenEvidence.Inconclusive -> "Inconclusive"
        | WidenEvidence.Raised -> "Raised"
        | WidenEvidence.Stalled -> "Stalled"
