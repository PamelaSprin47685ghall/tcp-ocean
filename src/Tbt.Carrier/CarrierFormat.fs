namespace Tbt.Carrier

// A finite overload set avoids a nullable constraint-solver slowdown in Describe.
// Each overload delegates to the matching StringBuilder overload without changing formatting.
// Internal rather than private so the carrier's Describe can live in its own file; the
// overload set itself is unchanged, which is what keeps the solver fast.
[<AutoOpen>]
module internal DescribeBuilderExtensions =
    type System.Text.StringBuilder with
        member sb.AppendValue(value: string) : System.Text.StringBuilder = sb.Append(value)
        member sb.AppendValue(value: char) : System.Text.StringBuilder = sb.Append(value)
        member sb.AppendValue(value: int) : System.Text.StringBuilder = sb.Append(value)
        member sb.AppendValue(value: int64) : System.Text.StringBuilder = sb.Append(value)
        member sb.AppendValue(value: uint64) : System.Text.StringBuilder = sb.Append(value)
        member sb.AppendValue(value: uint32) : System.Text.StringBuilder = sb.Append(value)
        member sb.AppendValue(value: uint16) : System.Text.StringBuilder = sb.Append(value)
        member sb.AppendValue(value: byte) : System.Text.StringBuilder = sb.Append(value)
        member sb.AppendValue(value: float) : System.Text.StringBuilder = sb.Append(value)
        member sb.AppendValue(value: bool) : System.Text.StringBuilder = sb.Append(value)
