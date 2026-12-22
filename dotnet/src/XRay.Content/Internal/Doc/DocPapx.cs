using XRay.Content.Internal.Cfb;

namespace XRay.Content.Internal.Doc;

/// <summary>
/// Paragraph properties (<c>PAPX</c>) for legacy <c>.doc</c>: which paragraphs are bound to an
/// automatic list, at what depth, which carry a heading style, and which are in a table.
/// </summary>
/// <remarks>
/// <para>
/// [MS-DOC] stores paragraph formatting in <c>PAPX</c> grpprls held in 512-byte <c>PapxFkp</c>
/// pages, indexed by byte offset (<c>FC</c>) through the FIB's <c>PlcfBtePapx</c>. This reads only
/// what the element stream needs: list membership (<c>sprmPIlfo</c>), nesting depth
/// (<c>sprmPIlvl</c>), the paragraph's style index, and its place in a table. The <em>number</em>
/// Word paints is counted by <see cref="DocListNumbers"/>.
/// </para>
/// <para>
/// Ports upstream's <c>extraction/doc/papx.rs</c> (xberg-io/xberg#1550, #1553). PAPX is
/// FC-addressed and text is CP-addressed, so binding one to the other needs the piece table's
/// mapping — which is why none of this was reachable until the <c>fcClx</c> pair was read from
/// the offset the spec gives it (#1551).
/// </para>
/// </remarks>
internal static class DocPapx
{
    // ── FibRgFcLcb97 pair indices ─────────────────────────────────────────────

    /// <summary><c>fcStshf</c> — the style sheet.</summary>
    private const int FibFcLcbIdxStshf = 1;

    /// <summary><c>fcPlcfBtePapx</c> — the paragraph-property bin table.</summary>
    private const int FibFcLcbIdxPlcfBtePapx = 13;

    // ── record sizes ──────────────────────────────────────────────────────────

    /// <summary>Every <c>PapxFkp</c> is exactly one 512-byte page; its entry count is the last byte.</summary>
    private const int FkpPageLen = 512;

    /// <summary><c>BxPap</c> in the Word 97 FKP layout: a 1-byte word offset then 12 reserved bytes.</summary>
    private const int BxPapLen = 13;

    // ── styles ────────────────────────────────────────────────────────────────

    /// <summary><c>STD.istdBase</c> value meaning "this style has no base style".</summary>
    private const ushort IstdNoBase = 0x0FFF;

    /// <summary>
    /// Built-in style identifiers 1..9 are <c>heading 1</c>..<c>heading 9</c>. [MS-DOC] reserves
    /// the low <c>sti</c> range for fixed built-in styles, so this mapping is specified rather
    /// than conventional.
    /// </summary>
    private const ushort StiHeadingMin = 1;
    private const ushort StiHeadingMax = 9;

    /// <summary>
    /// How far a style's base chain is followed. Chains are shallow in practice; the bound exists
    /// so a malformed self- or cycle-referencing sheet cannot spin.
    /// </summary>
    private const int MaxStyleBaseDepth = 8;

    // ── sprms ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>sprmPIlfo</c> — the 1-based list index binding a paragraph to a list. Zero means the
    /// paragraph is not in a list. <c>spra</c> 2, so a 2-byte operand.
    /// </summary>
    private const ushort SprmPIlfo = 0x460B;

    /// <summary><c>sprmPIlvl</c> — zero-based nesting depth. <c>spra</c> 1, so a 1-byte operand.</summary>
    private const ushort SprmPIlvl = 0x260A;

    private const ushort SprmPFInTable = 0x2416, SprmPFTtp = 0x2417, SprmPItap = 0x6649,
        SprmPFInnerTableCell = 0x244B, SprmPFInnerTtp = 0x244C;

    /// <summary>
    /// A paragraph's place in a table. The cells and rows of a table inside a cell end with ordinary
    /// paragraph marks that properties tell apart; <paramref name="InnerCellEnd"/> is set for those only.
    /// </summary>
    /// <param name="RowEnd">The paragraph holds only the mark that ends a row.</param>
    /// <param name="InnerCellEnd">The paragraph ends a cell of a nested table.</param>
    /// <param name="Depth">1 for an outermost table.</param>
    internal readonly record struct TableParagraph(bool RowEnd, bool InnerCellEnd, byte Depth);

    /// <summary>Read table membership from a <c>grpprl</c>; null when the paragraph is not in a table.</summary>
    internal static TableParagraph? TableFromGrpprl(ReadOnlySpan<byte> grpprl)
    {
        bool inTable = false, rowEnd = false, innerRowEnd = false, innerCellEnd = false;
        uint depth = 0;
        var sprms = new DocSprms(grpprl);
        while (sprms.Next())
        {
            bool set = sprms.Operand[0] != 0;
            switch (sprms.Code)
            {
                case SprmPFInTable: inTable = set; break;
                case SprmPFTtp: rowEnd = set; break;
                case SprmPFInnerTtp: innerRowEnd = set; break;
                case SprmPFInnerTableCell: innerCellEnd = set; break;
                case SprmPItap: depth = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sprms.Operand); break;
            }
        }
        rowEnd |= innerRowEnd;
        return inTable || rowEnd || innerCellEnd || depth > 0
            ? new TableParagraph(rowEnd, innerCellEnd, (byte)Math.Clamp(depth, 1, byte.MaxValue))
            : null;
    }

    /// <summary>A paragraph's binding to an automatic list.</summary>
    /// <param name="Ilfo">
    /// 1-based index into the list-format overrides. Never zero: a zero <c>ilfo</c> means "not in
    /// a list" and yields no binding at all.
    /// </param>
    /// <param name="Ilvl">Zero-based nesting depth. An absent <c>sprmPIlvl</c> means level 0.</param>
    internal readonly record struct ListBinding(ushort Ilfo, byte Ilvl);

    /// <summary>
    /// Operand length in bytes for a sprm, from its <c>spra</c> field (bits 13-15).
    /// </summary>
    /// <remarks>
    /// <c>spra</c> 6 is variable-length, where the first operand byte is the count; returning null
    /// lets the caller read it. Any other value is a malformed sprm and stops the walk rather than
    /// guessing a stride.
    /// </remarks>
    internal static int? SprmOperandLen(ushort sprm) => (sprm >> 13) switch
    {
        0 or 1 => 1,
        2 or 4 or 5 => 2,
        3 => 4,
        7 => 3,
        _ => null,
    };

    /// <summary>Scan a <c>grpprl</c> for the two sprms that describe list membership.</summary>
    internal static ListBinding? ListBindingFromGrpprl(ReadOnlySpan<byte> grpprl)
    {
        int ilfo = 0;
        byte ilvl = 0;
        var sprms = new DocSprms(grpprl);
        while (sprms.Next())
        {
            if (sprms.Code == SprmPIlfo) ilfo = sprms.Operand[0] | (sprms.Operand[1] << 8);
            else if (sprms.Code == SprmPIlvl) ilvl = sprms.Operand[0];
        }

        // 2047 and the negative values are how Word records a paragraph taken out of a list.
        return ilfo is > 0 and < 0x8000 and not 0x07FF ? new ListBinding((ushort)ilfo, ilvl) : null;
    }

    /// <summary>
    /// Extract one <c>BxPap</c> entry's <c>GrpPrlAndIstd</c>: the paragraph's style index and the
    /// grpprl that overrides it.
    /// </summary>
    /// <remarks>
    /// <paramref name="bOffset"/> is a <em>word</em> offset into the page; zero means the paragraph
    /// has no <c>PAPX</c> at all. That is returned as absent rather than defaulted, so a document
    /// that does have one is not silently attributed style 0.
    /// </remarks>
    private static bool TryStyleAndGrpprlAt(byte[] page, byte bOffset, out ushort istd, out int grpprlStart, out int grpprlLen)
    {
        istd = 0;
        grpprlStart = 0;
        grpprlLen = 0;
        if (bOffset == 0) return false;

        int at = bOffset * 2;
        if (at >= page.Length) return false;
        byte cb = page[at];

        int start, len;
        if (cb != 0)
        {
            start = at + 1;
            len = cb * 2 - 1;
        }
        else
        {
            if (at + 1 >= page.Length) return false;
            start = at + 2;
            len = page[at + 1] * 2;
        }

        if (len < 2 || start + len > page.Length) return false;
        istd = (ushort)(page[start] | (page[start + 1] << 8));
        grpprlStart = start + 2;
        grpprlLen = len - 2;
        return true;
    }

    /// <summary>Read one <c>FibRgFcLcb97</c> pair, rejecting an absent or empty structure.</summary>
    internal static bool TryReadFcLcb(byte[] wordDoc, int rgFcLcbOffset, int index, out int fc, out int lcb)
    {
        fc = 0;
        lcb = 0;
        int at = rgFcLcbOffset + index * 8;
        if (at < 0 || at + 8 > wordDoc.Length) return false;
        fc = (int)OleUtil.U32(wordDoc, at);
        lcb = (int)OleUtil.U32(wordDoc, at + 4);
        return lcb > 0 && fc >= 0;
    }

    /// <summary>A structure of the table stream, or null when it is absent or does not fit.</summary>
    internal static (int Start, int Length)? Pair(byte[] wordDoc, byte[] table, int rgFcLcbOffset, int index) =>
        TryReadFcLcb(wordDoc, rgFcLcbOffset, index, out int start, out int length) && (long)start + length <= table.Length
            ? (start, length) : null;

    /// <summary>
    /// The document's style sheet, reduced to the one question asked of it: does a given
    /// <c>istd</c> denote a heading, and at what level.
    /// </summary>
    /// <remarks>
    /// Resolution follows <c>istdBase</c>, so a custom style derived from a built-in heading
    /// resolves too. That case is real: a corpus document carries <c>istd</c> 97 = <c>TOC
    /// Heading</c>, whose <c>sti</c> is 46 but whose base is <c>heading 1</c>. Testing
    /// <c>sti</c> 1..9 alone would miss it.
    /// </remarks>
    internal sealed class StyleSheet
    {
        private readonly record struct StyleEntry(ushort Sti, ushort IstdBase);

        /// <summary>Indexed by <c>istd</c>; absent for an unparseable or empty slot.</summary>
        private readonly List<StyleEntry?> _styles = new();

        public static StyleSheet Build(byte[] wordDoc, byte[] tableStream, int rgFcLcbOffset)
        {
            var sheet = new StyleSheet();
            if (Pair(wordDoc, tableStream, rgFcLcbOffset, FibFcLcbIdxStshf) is not var (fc, lcb)) return sheet;
            var stsh = tableStream.AsSpan(fc, lcb);

            // STSH: cbStshi, then STSHI (whose first field is cstd), then one LPStd per style —
            // a 16-bit length followed by that many bytes.
            if (stsh.Length < 4) return sheet;
            int cbStshi = stsh[0] | (stsh[1] << 8);
            int cstd = stsh[2] | (stsh[3] << 8);

            int pos = 2 + cbStshi;
            for (int i = 0; i < cstd; i++)
            {
                if (pos < 0 || pos + 2 > stsh.Length) break;
                int cbStd = stsh[pos] | (stsh[pos + 1] << 8);
                pos += 2;
                if (cbStd == 0)
                {
                    // An empty slot: the istd exists but names no style.
                    sheet._styles.Add(null);
                    continue;
                }
                if (pos + cbStd > stsh.Length) break;
                var std = stsh.Slice(pos, cbStd);
                pos += cbStd;

                // STDFBase's first two 16-bit words: sti in the low 12 bits of the first,
                // istdBase in the high 12 bits of the second.
                sheet._styles.Add(std.Length >= 4
                    ? new StyleEntry(
                        (ushort)((std[0] | (std[1] << 8)) & 0x0FFF),
                        (ushort)(((std[2] | (std[3] << 8)) >> 4) & 0x0FFF))
                    : null);
            }

            return sheet;
        }

        /// <summary>Heading level for a paragraph style, or null when it is not a heading.</summary>
        public byte? HeadingLevel(ushort istd)
        {
            ushort current = istd;
            for (int i = 0; i < MaxStyleBaseDepth; i++)
            {
                if (current >= _styles.Count) return null;
                if (_styles[current] is not { } entry) return null;
                if (entry.Sti >= StiHeadingMin && entry.Sti <= StiHeadingMax) return (byte)entry.Sti;
                if (entry.IstdBase == IstdNoBase || entry.IstdBase == current) return null;
                current = entry.IstdBase;
            }
            return null;
        }
    }

    /// <summary>
    /// List bindings and style indices for a document, keyed by the byte offset (<c>FC</c>) one
    /// past each paragraph mark.
    /// </summary>
    internal sealed class ParagraphListIndex
    {
        private readonly Dictionary<uint, ListBinding> _byEndFc = new();

        /// <summary>Style index for every paragraph carrying a <c>PAPX</c>, not only bound ones.</summary>
        private readonly Dictionary<uint, ushort> _styleByEndFc = new();

        private readonly record struct Run<T>(uint Start, uint End, T Value);

        /// <summary>Runs sorted by their end. One run covers every consecutive paragraph that shares its
        /// properties, so they are looked up by range.</summary>
        private readonly List<Run<ushort>> _styleRuns = new();
        private readonly List<Run<TableParagraph>> _tableRuns = new();

        /// <summary>
        /// Build the index from the <c>PlcfBtePapx</c> plex and the FKP pages it names.
        /// </summary>
        /// <remarks>
        /// Returns an empty index rather than throwing whenever the structures are absent or
        /// malformed: list membership is additive, and a document whose paragraph properties
        /// cannot be read must still yield its text.
        /// </remarks>
        public static ParagraphListIndex Build(byte[] wordDoc, byte[] tableStream, int rgFcLcbOffset)
        {
            var index = new ParagraphListIndex();
            if (Pair(wordDoc, tableStream, rgFcLcbOffset, FibFcLcbIdxPlcfBtePapx) is not var (fc, lcb) || lcb < 4) return index;
            var plex = tableStream.AsSpan(fc, lcb);

            // PlcfBtePapx: (n+1) FCs then n 4-byte page numbers, whose low 22 bits are the FKP
            // page index.
            int n = (lcb - 4) / 8;
            for (int i = 0; i < n; i++)
            {
                int pnAt = (n + 1) * 4 + i * 4;
                if (pnAt + 4 > plex.Length) break;
                int pn = (int)((uint)(plex[pnAt] | (plex[pnAt + 1] << 8) | (plex[pnAt + 2] << 16)
                    | (plex[pnAt + 3] << 24)) & 0x003F_FFFF);
                index.AbsorbFkpPage(wordDoc, pn);
            }
            index._styleRuns.Sort((a, b) => a.End.CompareTo(b.End));
            index._tableRuns.Sort((a, b) => a.End.CompareTo(b.End));

            return index;
        }

        private void AbsorbFkpPage(byte[] wordDoc, int pn)
        {
            long start = (long)pn * FkpPageLen;
            if (start < 0 || start + FkpPageLen > wordDoc.Length) return;
            Cancel.ThrowIfRequested();
            var page = new byte[FkpPageLen];
            Array.Copy(wordDoc, start, page, 0, FkpPageLen);

            int crun = page[FkpPageLen - 1];
            if (crun == 0) return;

            // rgfc holds crun+1 FCs, then rgbx holds crun BxPap entries.
            int rgbxAt = (crun + 1) * 4;
            if (rgbxAt + crun * BxPapLen > FkpPageLen - 1) return;

            for (int i = 0; i < crun; i++)
            {
                // The FKP's rgfc entry i+1 is the FC one past the paragraph's last character,
                // that is, just past its paragraph mark.
                uint startFc = OleUtil.U32(page, i * 4), endFc = OleUtil.U32(page, (i + 1) * 4);
                byte bOffset = page[rgbxAt + i * BxPapLen];
                if (!TryStyleAndGrpprlAt(page, bOffset, out ushort istd, out int grpprlStart, out int grpprlLen))
                    continue;

                _styleByEndFc[endFc] = istd;
                if (ListBindingFromGrpprl(page.AsSpan(grpprlStart, grpprlLen)) is { } binding)
                    _byEndFc[endFc] = binding;
                if (startFc >= endFc) continue;
                _styleRuns.Add(new(startFc, endFc, istd));
                if (TableFromGrpprl(page.AsSpan(grpprlStart, grpprlLen)) is { } table)
                    _tableRuns.Add(new(startFc, endFc, table));
            }
        }

        private static bool TryFind<T>(List<Run<T>> runs, uint endFc, out T value)
        {
            int low = 0, high = runs.Count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (runs[middle].End < endFc) low = middle + 1;
                else high = middle;
            }
            bool found = low < runs.Count && runs[low].Start < endFc;
            value = found ? runs[low].Value : default!;
            return found;
        }

        /// <summary>The place in a table of the paragraph that holds the character ending at an offset.</summary>
        public TableParagraph? TableAt(uint endFc) => TryFind(_tableRuns, endFc, out var table) ? table : null;

        /// <summary>The paragraph style of the character ending at an offset; 0 (Normal) when unknown.</summary>
        public ushort StyleAt(uint endFc) => TryFind(_styleRuns, endFc, out ushort style) ? style : (ushort)0;

        public ListBinding? BindingForParagraphEnd(uint endFc) =>
            _byEndFc.TryGetValue(endFc, out var binding) ? binding : null;

        public ushort? StyleForParagraphEnd(uint endFc) =>
            _styleByEndFc.TryGetValue(endFc, out ushort istd) ? istd : null;
    }

    /// <summary>
    /// The three structures a paragraph needs: which paragraphs are bound to a list, what each
    /// level paints, and which styles are headings.
    /// </summary>
    internal sealed class ListTables
    {
        public required ParagraphListIndex Index { get; init; }
        public required DocListNumbers Numbers { get; init; }
        public required StyleSheet Styles { get; init; }

        public static ListTables Build(byte[] wordDoc, byte[] tableStream, int rgFcLcbOffset) => new()
        {
            Index = ParagraphListIndex.Build(wordDoc, tableStream, rgFcLcbOffset),
            Numbers = DocListNumbers.Build(wordDoc, tableStream, rgFcLcbOffset),
            Styles = StyleSheet.Build(wordDoc, tableStream, rgFcLcbOffset),
        };

        /// <summary>Declared heading level for the paragraph whose mark ends at <paramref name="endFc"/>.</summary>
        public byte? HeadingLevelForParagraphEnd(uint endFc) =>
            Index.StyleForParagraphEnd(endFc) is { } istd ? Styles.HeadingLevel(istd) : null;

        /// <summary>
        /// List membership for the paragraph whose mark ends at <paramref name="endFc"/>, with the label Word
        /// paints. Counts the paragraph, so it is asked once per paragraph in document order.
        /// </summary>
        public DocListMembership? CountParagraphEnd(uint endFc) =>
            Index.BindingForParagraphEnd(endFc) is { } binding ? Numbers.Count(binding) : null;
    }
}
