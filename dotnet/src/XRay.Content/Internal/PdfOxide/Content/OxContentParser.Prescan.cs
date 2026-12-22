// Port of xberg-native-pdf `src/content/parser.rs`, the prescan of large content streams:
// prescan_text_regions, forward_scan_ctm, build_ctm_regions, selects_font_outside,
// lex_do_context, marked_content_operands_start, has_unbalanced_restore.
using XRay.Content.Core;

namespace XRay.Content.Internal.PdfOxide.Content;

internal static partial class OxContentParser
{
    /// <summary>Graphics state captured at a region's start by the forward scan.</summary>
    private struct PrescanState
    {
        internal OxMatrix Ctm;

        /// <summary>The operator that last selected the font: a <c>Tf</c>, or a <c>gs</c> whose dictionary has one.</summary>
        internal OxOperator? Font;
        internal string? FillSpace;
        internal OxOperator? Fill;
        internal float CharSpacing, WordSpacing, HorizontalScaling, Leading, Rise;
        internal byte RenderMode;

        internal readonly IEnumerable<OxOperator> Operators()
        {
            yield return new OxOperator.Cm(Ctm.A, Ctm.B, Ctm.C, Ctm.D, Ctm.E, Ctm.F);
            if (FillSpace is not null) yield return new OxOperator.SetFillColorSpace(FillSpace);
            if (Fill is not null) yield return Fill;
            if (Font is not null) yield return Font;
            if (CharSpacing != 0f) yield return new OxOperator.Tc(CharSpacing);
            if (WordSpacing != 0f) yield return new OxOperator.Tw(WordSpacing);
            if (HorizontalScaling != 100f) yield return new OxOperator.Tz(HorizontalScaling);
            if (Leading != 0f) yield return new OxOperator.TL(Leading);
            if (Rise != 0f) yield return new OxOperator.Ts(Rise);
            if (RenderMode != 0) yield return new OxOperator.Tr(RenderMode);
        }
    }

    private sealed class PrescanResult
    {
        internal List<(int Start, int End)> Regions = new();

        /// <summary>Per region, everything in force at its start; null when the regions hold it themselves.</summary>
        internal List<PrescanState>? RegionStates;

        /// <summary>Per region, the font in force at its start, when an operator between regions selects one.</summary>
        internal List<OxOperator?>? RegionFonts;
    }

    /// <summary>
    /// Locate text-bearing regions. When the backward scan can capture every enclosing q/cm within
    /// 4 KB the regions stand on their own; otherwise a forward scan supplies the graphics state per
    /// region. Null tells the caller to read the whole stream.
    /// </summary>
    private static PrescanResult? PrescanTextRegions(byte[] data, Func<string, bool>? gsSelectsFont)
    {
        int len = data.Length;
        var textPositions = new List<int>();
        for (int pos = 0; pos + 1 < len; pos++)
        {
            int rel = data.AsSpan(pos, len - pos - 1).IndexOfAny((byte)'B', (byte)'D');
            if (rel < 0) break;
            pos += rel;
            bool isText = data[pos] == (byte)'B' && IsBoundedOperator(data, pos, (byte)'T');
            if (isText
                || (data[pos] == (byte)'D' && IsBoundedOperator(data, pos, (byte)'o')
                    && LexOperandContext(data, pos, out _) is not (OperandContext.InComment or OperandContext.InName)))
            {
                Cancel.Every(textPositions.Count, 0xFF);
                textPositions.Add(pos);
            }
        }
        if (textPositions.Count == 0) return new PrescanResult();

        // A stream of figures: its regions would cover most of it, and its forms may hold the text.
        int btCount = textPositions.Count(p => data[p] == (byte)'B');
        int doCount = textPositions.Count - btCount;
        if (doCount > 50 && doCount > btCount * 10) return null;

        var fontStates = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool SelectsFont(string name)
        {
            if (gsSelectsFont is null) return false;
            if (!fontStates.TryGetValue(name, out bool selects)) fontStates[name] = selects = gsSelectsFont(name);
            return selects;
        }

        var ends = new RegionEnds(data);
        var regions = new List<(int Start, int End)>();
        foreach (int tp in textPositions)
        {
            Cancel.Every(regions.Count, 0xFF);
            (int start, bool hitLimit) = FindRegionStart(data, tp);
            if (hitLimit) return BuildCtmRegions(data, textPositions, SelectsFont);
            if (data[tp] == (byte)'D') start = Math.Min(start, OperandStart(data, tp));
            regions.Add((start, ends.After(tp)));
        }

        var merged = new PrescanResult();
        foreach ((int start, int end) in regions.OrderBy(r => r.Start))
        {
            if (merged.Regions.Count > 0 && start <= merged.Regions[^1].End)
                merged.Regions[^1] = (merged.Regions[^1].Start, Math.Max(merged.Regions[^1].End, end));
            else
                merged.Regions.Add((start, end));
        }

        if (SelectsFontOutside(data, merged.Regions, SelectsFont))
        {
            merged.RegionFonts = ForwardScan(data, merged.Regions.ConvertAll(r => r.Start), SelectsFont)
                .ConvertAll(state => state.Font);
        }
        return merged;
    }

    /// <summary>Where the text object or <c>Do</c> at an ascending series of positions ends.</summary>
    private struct RegionEnds(byte[] data)
    {
        private int _from = -1, _end = -1;

        internal int After(int pos)
        {
            if (data[pos] != (byte)'B') return pos + 2;
            // The next ET answers for every BT before it.
            if (_from < 0 || pos < _from || pos + 2 > _end - 2)
            {
                int et = _from >= 0 && pos >= _from && _end == data.Length ? -1 : FindMatchingEt(data, pos + 2);
                _from = pos;
                _end = et < 0 ? data.Length : et;
            }
            return _end;
        }
    }

    /// <summary>
    /// Regions that start at the BT/Do itself, extended over marked content, each with the graphics
    /// state the whole stream before it leaves.
    /// </summary>
    private static PrescanResult? BuildCtmRegions(byte[] data, List<int> textPositions, Func<string, bool> gsSelectsFont)
    {
        // Text objects may share one end; the bytes read to look for a restore stay in proportion.
        long budget = 8L * data.Length;
        var starts = new List<int>(textPositions.Count);
        foreach (int tp in textPositions)
        {
            int marked = FindPrecedingMarkedContent(data, tp);
            int start = HasUnbalancedRestore(data, marked, tp) ? tp : marked;
            starts.Add(data[tp] == (byte)'D' ? Math.Min(start, OperandStart(data, tp)) : start);
        }
        List<PrescanState> states = ForwardScan(data, starts, gsSelectsFont);

        var ends = new RegionEnds(data);
        var indexed = new List<(int Start, int End, int Index)>(starts.Count);
        for (int k = 0; k < starts.Count; k++)
        {
            Cancel.Every(k, 0xFF);
            int tp = textPositions[k];
            int end = ends.After(tp);
            if (data[tp] == (byte)'B') end = FindFollowingEmc(data, end);
            budget -= end - starts[k];
            // A Q that belongs to a q before the region: the state recorded for it would be wrong
            // from there on.
            if (budget < 0 || HasUnbalancedRestore(data, starts[k], end)) return null;
            indexed.Add((starts[k], end, k));
        }

        var merged = new PrescanResult { RegionStates = new List<PrescanState>() };
        foreach ((int start, int end, int index) in indexed.OrderBy(r => r.Start))
        {
            if (merged.Regions.Count > 0 && start <= merged.Regions[^1].End)
            {
                merged.Regions[^1] = (merged.Regions[^1].Start, Math.Max(merged.Regions[^1].End, end));
                continue; // the first region's state stays in force
            }
            merged.Regions.Add((start, end));
            merged.RegionStates.Add(states[index]);
        }
        return merged;
    }

    /// <summary>
    /// The graphics state at each of <paramref name="positions"/>, from one walk over the stream
    /// that follows only the operators which set it.
    /// </summary>
    private static List<PrescanState> ForwardScan(byte[] data, List<int> positions, Func<string, bool> gsSelectsFont)
    {
        var results = new PrescanState[positions.Count];
        int[] order = [.. Enumerable.Range(0, positions.Count).OrderBy(k => positions[k])];
        int nextPosition = 0;

        var stack = new Stack<PrescanState>();
        var state = new PrescanState { Ctm = OxMatrix.Identity, HorizontalScaling = 100f };
        var numbers = new float[6];
        int count = 0;
        string? lastName = null;

        int len = data.Length;
        int i = 0;
        int tick = 0;
        while (i < len)
        {
            Cancel.Every(tick++, 0xFFF);
            while (nextPosition < order.Length && positions[order[nextPosition]] <= i) results[order[nextPosition++]] = state;
            if (nextPosition >= order.Length) break;

            byte b = data[i];
            if (IsWhitespace(b))
            {
                i++;
            }
            else if (IsAsciiDigit(b) || b == (byte)'-' || b == (byte)'+'
                || (b == (byte)'.' && i + 1 < len && IsAsciiDigit(data[i + 1])))
            {
                int start = i++;
                while (i < len && (IsAsciiDigit(data[i]) || data[i] == (byte)'.')) i++;
                if (!TryParseFloatToken(data, start, i, out float value)) continue;
                if (count == 6) Array.Copy(numbers, 1, numbers, 0, 5);
                else count++;
                numbers[count - 1] = value;
            }
            else if (IsAsciiAlpha(b))
            {
                int start = i++;
                while (i < len && (IsAsciiAlpha(data[i]) || data[i] is (byte)'*' or (byte)'\'' or (byte)'"')) i++;
                if (Matches(data, start, i, "BI")) i = SkipInlineImageScan(data, i);
                else Apply(AsciiString(data, start, i));
                count = 0;
                lastName = null;
            }
            else if (b is (byte)'"' or (byte)'\'')
            {
                // `aw ac string "` sets both spacings as Tw and Tc do (§9.4.3).
                if (b == (byte)'"' && count >= 2)
                {
                    state.WordSpacing = numbers[count - 2];
                    state.CharSpacing = numbers[count - 1];
                }
                count = 0;
                lastName = null;
                i++;
            }
            else if (b is (byte)'(' or (byte)'<')
            {
                bool dict = b == (byte)'<' && i + 1 < len && data[i + 1] == (byte)'<';
                int end = b == (byte)'(' ? SkipLiteralStringRaw(data, i) : dict ? SkipDictRaw(data, i) : SkipHexStringRaw(data, i);
                if (end < 0)
                {
                    end = RecoveryEnd(data, i);
                    if (end < 0) end = len;
                    count = 0;
                    lastName = null;
                }
                else if (dict)
                {
                    count = 0;
                }
                i = end;
            }
            else if (b == (byte)'/')
            {
                (lastName, i) = ParseNameWithEscapes(data, i);
                count = 0;
            }
            else if (b == (byte)'%')
            {
                i = SkipComment(data, i);
            }
            else
            {
                i++;
            }
        }
        while (nextPosition < order.Length) results[order[nextPosition++]] = state;
        return [.. results];

        float Last(int back) => numbers[count - 1 - back];

        void Apply(string op)
        {
            switch (op)
            {
                case "q": stack.Push(state); break;
                case "Q": if (stack.TryPop(out PrescanState saved)) state = saved; break;
                case "cm" when count >= 6:
                    state.Ctm = new OxMatrix(numbers[0], numbers[1], numbers[2], numbers[3], numbers[4], numbers[5])
                        .Multiply(state.Ctm);
                    break;
                case "Tf" when count >= 1 && lastName is not null:
                    state.Font = new OxOperator.Tf(lastName, Last(0));
                    break;
                case "gs" when lastName is not null && gsSelectsFont(lastName):
                    state.Font = new OxOperator.SetExtGState(lastName);
                    break;
                case "Tc" when count >= 1: state.CharSpacing = Last(0); break;
                case "Tw" when count >= 1: state.WordSpacing = Last(0); break;
                case "Tz" when count >= 1: state.HorizontalScaling = Last(0); break;
                case "TL" when count >= 1: state.Leading = Last(0); break;
                case "Ts" when count >= 1: state.Rise = Last(0); break;
                case "Tr" when count >= 1: state.RenderMode = (byte)Math.Clamp(Last(0), 0f, 255f); break;
                case "TD" when count >= 2: state.Leading = -Last(0); break;
                case "rg" when count >= 3:
                    state.Fill = new OxOperator.SetFillRgb(Last(2), Last(1), Last(0));
                    state.FillSpace = null;
                    break;
                case "g" when count >= 1:
                    state.Fill = new OxOperator.SetFillGray(Last(0));
                    state.FillSpace = null;
                    break;
                case "k" when count >= 4:
                    state.Fill = new OxOperator.SetFillCmyk(Last(3), Last(2), Last(1), Last(0));
                    state.FillSpace = null;
                    break;
                case "cs" when lastName is not null:
                    state.FillSpace = lastName;
                    state.Fill = null;
                    break;
                case "sc" when count is >= 1 and <= 4:
                    state.Fill = new OxOperator.SetFillColor([.. numbers[..count]]);
                    break;
                case "scn" when count is >= 1 and <= 4 || (count == 0 && lastName is not null):
                    state.Fill = new OxOperator.SetFillColorN([.. numbers[..count]], lastName);
                    break;
            }
        }
    }

    /// <summary>
    /// Past the first whitespace-bounded EI (§8.9.7): an inline image's data can hold bytes that
    /// read as q, Q or cm.
    /// </summary>
    private static int SkipInlineImageScan(byte[] data, int i)
    {
        for (; i + 1 < data.Length; i++)
        {
            if (data[i] != (byte)'E' || data[i + 1] != (byte)'I') continue;
            bool beforeOk = i == 0 || IsAsciiWhitespace(data[i - 1]);
            bool afterOk = i + 2 >= data.Length || IsAsciiWhitespace(data[i + 2])
                || data[i + 2] is (byte)'(' or (byte)'<' or (byte)'[' or (byte)'/' or (byte)'%';
            if (beforeOk && afterOk) return i + 2;
        }
        return data.Length;
    }

    /// <summary>Whether a <c>Tf</c>, or a <c>gs</c> that selects a font, stands between or before the regions.</summary>
    private static bool SelectsFontOutside(byte[] data, List<(int Start, int End)> regions, Func<string, bool> gsSelectsFont)
    {
        int gapStart = 0;
        foreach ((int start, int end) in regions)
        {
            for (int pos = gapStart; pos < start; pos++)
            {
                if (data[pos] == (byte)'T')
                {
                    if (IsBoundedOperator(data, pos, (byte)'f')) return true;
                }
                else if (data[pos] == (byte)'g' && IsBoundedOperator(data, pos, (byte)'s'))
                {
                    switch (LexOperandContext(data, pos, out int operand))
                    {
                        // Out of reach of the look back; the forward scan will tell.
                        case OperandContext.Unknown or OperandContext.EmptyWindow:
                            return true;
                        case OperandContext.Operator when operand >= 0 && gsSelectsFont(ParseNameWithEscapes(data, operand).Name):
                            return true;
                    }
                }
            }
            gapStart = end;
        }
        return false;
    }

    private static bool IsBoundedOperator(byte[] data, int pos, byte second) =>
        pos + 1 < data.Length && data[pos + 1] == second
        && (pos == 0 || IsWhitespaceOrDelimiter(data[pos - 1]))
        && (pos + 2 >= data.Length || IsWhitespaceOrDelimiter(data[pos + 2]));

    private enum OperandContext
    {
        /// <summary>A real operator; its name operand, if one stands right before it, was found.</summary>
        Operator,
        InComment,
        InName,
        /// <summary>No line starts within reach, so nothing says whether the bytes are in a comment.</summary>
        Unknown,
        EmptyWindow,
    }

    /// <summary>
    /// Read the tokens before an operator from the start of a line within the last 1024 bytes, for
    /// the name it takes. A comment or a NUL may stand in between.
    /// </summary>
    private static OperandContext LexOperandContext(byte[] data, int pos, out int nameStart)
    {
        nameStart = -1;
        int floor = Math.Max(0, pos - 1024);
        int i = floor;
        if (floor > 0)
        {
            int rel = data.AsSpan(floor, pos - floor).IndexOfAny((byte)'\n', (byte)'\r');
            if (rel < 0) return OperandContext.Unknown;
            i = floor + rel + 1;
        }

        bool sawToken = false;
        while (i < pos)
        {
            byte b = data[i];
            if (IsWhitespace(b))
            {
                i++;
                continue;
            }
            if (b == (byte)'%')
            {
                i = SkipComment(data, i);
                if (i >= pos) return OperandContext.InComment;
                continue;
            }

            sawToken = true;
            nameStart = -1;
            switch (b)
            {
                case (byte)'/':
                    nameStart = i;
                    i = SkipNameRaw(data, i);
                    if (i > pos) return OperandContext.InName;
                    break;
                case (byte)'(':
                    i = ClosingParenthesis(data, i, pos);
                    break;
                case (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)')' or (byte)'{' or (byte)'}':
                    i++;
                    break;
                default:
                    while (i < pos && !IsWhitespaceOrDelimiter(data[i])) i++;
                    break;
            }
        }
        return floor > 0 && !sawToken ? OperandContext.EmptyWindow : OperandContext.Operator;
    }

    /// <summary>Past the string at <paramref name="open"/>, or past its parenthesis when it does not close before <paramref name="end"/>.</summary>
    private static int ClosingParenthesis(byte[] data, int open, int end)
    {
        int depth = 0;
        for (int i = open; i < end; i++)
        {
            if (data[i] == (byte)'\\') i++;
            else if (data[i] == (byte)'(') depth++;
            else if (data[i] == (byte)')' && --depth == 0) return i + 1;
        }
        return open + 1;
    }

    /// <summary>Start of the <c>/Name</c> a Do takes, or the operator itself when it has none.</summary>
    private static int OperandStart(byte[] data, int pos)
    {
        OperandContext context = LexOperandContext(data, pos, out int name);
        if (context == OperandContext.Operator && name >= 0) return name;
        if (context != OperandContext.Unknown) return pos;

        int end = pos;
        while (end > 0 && IsWhitespace(data[end - 1])) end--;
        int start = end;
        while (start > 0 && !IsWhitespaceOrDelimiter(data[start - 1])) start--;
        return start > 0 && data[start - 1] == (byte)'/' ? start - 1 : pos;
    }

    /// <summary>
    /// Scan backwards for the nearest unmatched q within a 4 KB window. The flag says that q or cm
    /// operators outside the region may still transform it.
    /// </summary>
    private static (int Start, bool HitLimit) FindRegionStart(byte[] data, int pos)
    {
        int scanStart = Math.Max(0, pos - 4096);
        if (scanStart > 0) return (pos, true);

        int depth = 0;
        bool topLevelCm = false;
        for (int i = pos - 1; i >= 0; i--)
        {
            byte b = data[i];
            if (b == (byte)'m' && i > 0 && data[i - 1] == (byte)'c' && depth == 0)
            {
                topLevelCm |= BoundedBefore(i - 1) && BoundedAfter(i);
                continue;
            }
            if ((b != (byte)'q' && b != (byte)'Q') || !BoundedBefore(i) || !BoundedAfter(i)) continue;
            if (b == (byte)'Q') depth++;
            else if (depth > 0) depth--;
            else return (i, topLevelCm);
        }
        return (pos, topLevelCm);

        bool BoundedBefore(int i) => i == 0 || IsAsciiWhitespace(data[i - 1]) || data[i - 1] is (byte)')' or (byte)'>' or (byte)']';

        bool BoundedAfter(int i) => i + 1 >= pos || IsAsciiWhitespace(data[i + 1])
            || data[i + 1] is (byte)'(' or (byte)'<' or (byte)'[' or (byte)'/' or (byte)'%' or (byte)'-' or (byte)'.'
            || IsAsciiDigit(data[i + 1]);
    }

    /// <summary>
    /// Start of the operands of a BDC/BMC within the 256 bytes before <paramref name="pos"/>, else
    /// <paramref name="pos"/>.
    /// </summary>
    private static int FindPrecedingMarkedContent(byte[] data, int pos)
    {
        int floor = Math.Max(0, pos - 256);
        for (int i = pos - 1; i > floor; i--)
        {
            if (data[i] != (byte)'C' || i < 2 || data[i - 2] != (byte)'B'
                || (data[i - 1] != (byte)'D' && data[i - 1] != (byte)'M'))
            {
                continue;
            }
            int op = i - 2;
            bool beforeOk = op == 0 || !IsAsciiAlphanumeric(data[op - 1]);
            bool afterOk = i + 1 >= data.Length || !IsAsciiAlphanumeric(data[i + 1]);
            if (beforeOk && afterOk) return MarkedContentOperandsStart(data, op, floor);
        }
        return pos;
    }

    private static int MarkedContentOperandsStart(byte[] data, int op, int floor)
    {
        int operands = Operands();
        if (operands >= 0) return operands;
        int line = op;
        while (line > floor && data[line - 1] != (byte)'\n' && data[line - 1] != (byte)'\r') line--;
        return line;

        int Operands()
        {
            int p = SkipBack(op);
            if (data[op + 1] != (byte)'D') return NameStart(p);
            p = p >= floor + 2 && data[p - 1] == (byte)'>' && data[p - 2] == (byte)'>' ? DictStart(p) : NameStart(p);
            if (p < 0) return -1;
            int tagEnd = SkipBack(p);
            return tagEnd == p ? -1 : NameStart(tagEnd);
        }

        int SkipBack(int p)
        {
            while (p > floor && IsWhitespace(data[p - 1])) p--;
            return p;
        }

        int NameStart(int p)
        {
            while (p > floor && !IsWhitespaceOrDelimiter(data[p - 1])) p--;
            return p > floor && data[p - 1] == (byte)'/' ? p - 1 : -1;
        }

        int DictStart(int p)
        {
            int depth = 0;
            while (p >= floor + 2)
            {
                if (data[p - 1] == (byte)'>' && data[p - 2] == (byte)'>')
                {
                    depth++;
                    p -= 2;
                }
                else if (data[p - 1] == (byte)'<' && data[p - 2] == (byte)'<')
                {
                    p -= 2;
                    if (--depth == 0) return p;
                }
                else
                {
                    p--;
                }
            }
            return -1;
        }
    }

    /// <summary>Whether a Q between the two positions restores a state saved before them.</summary>
    private static bool HasUnbalancedRestore(byte[] data, int start, int end)
    {
        int depth = 0;
        for (int i = start; i < end;)
        {
            byte b = data[i];
            bool bounded = i == 0 || IsWhitespaceOrDelimiter(data[i - 1]);
            if (b == (byte)'(')
            {
                i = ClosingParenthesis(data, i, end);
            }
            else if (b == (byte)'%')
            {
                i = SkipComment(data, i);
            }
            else if (b == (byte)'/')
            {
                i = SkipNameRaw(data, i);
            }
            else if (b == (byte)'I' && bounded && i + 2 < end && data[i + 1] == (byte)'D' && IsWhitespace(data[i + 2]))
            {
                i = SkipInlineImageScan(data, i + 2);
            }
            else
            {
                i++;
                if ((b != (byte)'q' && b != (byte)'Q') || !bounded || (i < data.Length && !IsWhitespaceOrDelimiter(data[i]))) continue;
                depth += b == (byte)'q' ? 1 : -1;
                if (depth < 0) return true;
            }
        }
        return false;
    }

    private static int SkipComment(byte[] data, int i)
    {
        int rel = data.AsSpan(i).IndexOfAny((byte)'\n', (byte)'\r');
        return rel < 0 ? data.Length : i + rel;
    }
}
