// Port of xberg-native-pdf `src/content/skip.rs`: where reading goes on after a string, array or
// dictionary that is never closed.
using XRay.Content.Core;

namespace XRay.Content.Internal.PdfOxide.Content;

internal static partial class OxContentParser
{
    private const int RecoveryLookahead = 32_767;

    /// <summary>
    /// A string, array or dictionary that is never closed is scanned to the end of the stream before
    /// the parser goes on behind it. This counts the bytes such scans have read, and once a stream has
    /// cost too many it is taken to end where it stopped making sense.
    /// </summary>
    private static class FailedScans
    {
        private const long MaxBytes = 32L * 1024 * 1024;
        private const int MaxRemembered = 1 << 16;

        [ThreadStatic] private static long _bytes;
        [ThreadStatic] private static byte[]? _data;
        [ThreadStatic] private static Dictionary<int, int>? _ends;

        /// <summary>A count of its own for one stream; a form drawn from inside another restores the outer one.</summary>
        internal static Scope Begin()
        {
            var scope = new Scope(_bytes, _data, _ends);
            _bytes = 0;
            _data = null;
            _ends = null;
            return scope;
        }

        internal static bool Spent => _bytes > MaxBytes;

        internal static void Count(int bytes) => _bytes += bytes;

        /// <summary>-1, "not closed", until the budget is spent; then the end of the data.</summary>
        internal static int Unterminated(byte[] data, int start)
        {
            if (!ReferenceEquals(data, _data))
            {
                _data = data;
                _ends = new Dictionary<int, int>();
            }
            if (_ends!.Count < MaxRemembered) _ends.TryAdd(start, 0);
            _bytes += data.Length - start;
            if (!Spent) return -1;
            NoteUnreadable(data, start, insideText: false);
            return data.Length;
        }

        /// <summary>Whether the opener here was already scanned to the end; operands before it are read again.</summary>
        internal static bool IsUnterminated(byte[] data, int start) =>
            ReferenceEquals(data, _data) && !Spent && _ends!.ContainsKey(start);

        internal static bool TryGetRecovery(byte[] data, int start, out int end)
        {
            end = 0;
            return ReferenceEquals(data, _data) && _ends!.TryGetValue(start, out end) && end != 0;
        }

        internal static void SetRecovery(byte[] data, int start, int end)
        {
            if (ReferenceEquals(data, _data) && _ends!.ContainsKey(start)) _ends[start] = end;
        }

        internal readonly ref struct Scope(long outer, byte[]? data, Dictionary<int, int>? ends)
        {
            public void Dispose()
            {
                _bytes = outer;
                _data = data;
                _ends = ends;
            }
        }
    }

    /// <summary>
    /// Where to go on when nothing could be read at <paramref name="i"/>: the next byte, or, at a
    /// string or dictionary that never closes, the line reading recovers at.
    /// </summary>
    private static int Resync(byte[] data, int i)
    {
        if (FailedScans.Spent) return data.Length;
        if (i >= data.Length || data[i] is not ((byte)'(' or (byte)'<')) return i + 1;
        int end = data[i] == (byte)'(' ? SkipLiteralStringRaw(data, i)
            : i + 1 < data.Length && data[i + 1] == (byte)'<' ? SkipDictRaw(data, i)
            : SkipHexStringRaw(data, i);
        if (end >= 0) return i + 1;
        int recovered = RecoveryEnd(data, i);
        return recovered < 0 ? i + 1 : recovered;
    }

    /// <summary>
    /// The first line after an unclosed opener that holds a complete operator with the operands it
    /// takes, within the 32,767 bytes a string may have; -1 when there is none.
    /// </summary>
    private static int RecoveryEnd(byte[] data, int open)
    {
        if (FailedScans.Spent) return -1;
        if (FailedScans.TryGetRecovery(data, open, out int known)) return known;

        int windowEnd = Math.Min(data.Length, open + RecoveryLookahead + 1);
        int found = -1;
        int i = open + 1;
        while (i < windowEnd)
        {
            if (data[i] == (byte)'\\')
            {
                i += i + 2 < data.Length && data[i + 1] == (byte)'\r' && data[i + 2] == (byte)'\n' ? 3 : 2;
                continue;
            }
            if (data[i] is not ((byte)'\r' or (byte)'\n'))
            {
                i++;
                continue;
            }
            Cancel.ThrowIfRequested();
            i += data[i] == (byte)'\r' && i + 1 < data.Length && data[i + 1] == (byte)'\n' ? 2 : 1;
            if (i >= windowEnd) break;
            int rel = data.AsSpan(i, windowEnd - i).IndexOfAny((byte)'\n', (byte)'\r');
            if (rel < 0 && windowEnd < data.Length) break;
            if (IsStopLine(Slice(data, i, rel < 0 ? windowEnd : i + rel)))
            {
                found = i;
                break;
            }
        }
        FailedScans.Count(Math.Min(i, windowEnd) - open);
        FailedScans.SetRecovery(data, open, found);
        return found;
    }

    /// <summary>Whether a line starts with whole operands and an operator that takes exactly those.</summary>
    private static bool IsStopLine(byte[] line)
    {
        using var scans = FailedScans.Begin(); // the line is data of its own
        var operands = new List<OxOperand>();
        int i = 0;
        while (operands.Count <= MaxOperands)
        {
            i = SkipWhitespaceAndComments(line, i);
            if (i >= line.Length) return false;
            if (IsOperatorStart(line[i]))
            {
                int start = i;
                while (i < line.Length && IsOperatorNameByte(line[i])) i++;
                return IsStopOperator(AsciiString(line, start, i), operands);
            }
            if (!OpensAndCloses(line, i) || !TryParseOperand(line, i, out i, out OxOperand? operand)) return false;
            operands.Add(operand!);
        }
        return false;
    }

    /// <summary>Whether a string or dictionary that starts here ends on the line; true for anything else.</summary>
    private static bool OpensAndCloses(byte[] line, int i)
    {
        if (line[i] == (byte)'(') return ClosingParenthesis(line, i, line.Length) > i + 1 || StartsWith(line, i, "()");
        return line[i] != (byte)'<' || line.AsSpan(i).IndexOf((byte)'>') >= 0;
    }

    private static bool IsStopOperator(string name, List<OxOperand> operands)
    {
        string? signature = name switch
        {
            "q" or "Q" or "BT" or "ET" or "T*" or "EMC" or "h" or "S" or "s" or "f" or "F" or "f*" or "B" or "B*"
                or "b" or "b*" or "n" or "W" or "W*" or "BI" or "BX" or "EX" => "",
            "Tf" => "an",
            "Tr" => "r",
            "Tj" or "'" => "s",
            "TJ" => "t",
            "\"" => "nns",
            "Td" or "TD" or "m" or "l" => "nn",
            "Tm" or "cm" or "c" => "nnnnnn",
            "v" or "y" or "re" or "k" or "K" => "nnnn",
            "rg" or "RG" => "nnn",
            "Tc" or "Tw" or "Tz" or "TL" or "Ts" or "w" or "M" or "i" or "g" or "G" => "n",
            "j" or "J" => "j",
            "d" => "dn",
            "gs" or "Do" or "BMC" or "ri" => "a",
            "BDC" => "ap",
            "cs" or "CS" or "sh" or "MP" => "*",
            "DP" => "**",
            _ => null,
        };
        if (signature is null) return name is "sc" or "SC" or "scn" or "SCN" && operands.Count > 0;
        if (operands.Count != signature.Length) return false;
        for (int i = 0; i < signature.Length; i++)
        {
            OxOperand operand = operands[i];
            bool fits = signature[i] switch
            {
                'n' => operand.AsNumber is float n && float.IsFinite(n),
                'r' => operand.AsInteger is >= 0 and <= 7,
                'j' => operand.AsInteger is >= 0 and <= 2,
                'a' => operand.AsName is not null,
                's' => operand is OxOperand.Str,
                'p' => operand is OxOperand.Name or OxOperand.Dict,
                'd' => operand.AsArray is { } dashes && dashes.TrueForAll(d => d.AsNumber is not null),
                // A line that shows text: numbers alone are no sign of one.
                't' => operand.AsArray is { } shown && shown.Exists(s => s is OxOperand.Str)
                    && shown.TrueForAll(s => s is OxOperand.Str || s.AsNumber is not null),
                _ => true,
            };
            if (!fits) return false;
        }
        return true;
    }
}
