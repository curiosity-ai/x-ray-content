namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Grouping a page's runs into paragraphs, and joining the pieces one paragraph was cut into.
/// Ported from <c>xberg/src/pdf/structure/pipeline.rs</c> (<c>blocks_to_paragraphs</c>,
/// <c>finalize_paragraph</c>, <c>reattach_detached_list_markers</c>) and
/// <c>paragraphs.rs</c> (<c>merge_continuation_paragraphs</c>, <c>short_entry.rs</c>,
/// <c>display_rows.rs</c>, <c>accent.rs</c>).
/// </summary>
/// <remarks>
/// Not ported: the nested script stacks of <c>document::script_stack</c>, which reorder runs of
/// a formula with a script on a script.
/// </remarks>
public static partial class PdfStructure
{
    private const float INLINE_FONT_SIZE_MAX_FORWARD_GAP_FONT_FACTOR = 1.5f;
    private const float DOMINANT_SIZE_TOLERANCE = 0.1f;

    /// <summary>Runs read back when asking how a word broken over two sizes began.</summary>
    private const int MAX_WORD_RUN_LOOKBACK = 256;

    private const float COLUMN_GUTTER_MIN_FRACTION = 0.02f;
    private const float COLUMN_GUTTER_MIN_PTS = 10.0f;
    private const float COLUMN_GUTTER_MAX_FRACTION = 0.25f;
    private const float FULL_WIDTH_FURNITURE_FRACTION = 0.55f;

    private const float DETACHED_MARKER_BASELINE_TOLERANCE_FONT_FACTOR = 0.6f;
    private const float DETACHED_MARKER_MAX_INDENT_FONT_FACTOR = 6.0f;
    private const float DETACHED_MARKER_MAX_OVERLAP_FONT_FACTOR = 0.5f;
    private const int DETACHED_MARKER_MAX_LOOKAHEAD = 8;
    private const int DETACHED_MARKER_MIN_BODY_WORDS = 2;

    // ── grouping ────────────────────────────────────────────────────────────────

    /// <summary>The text of each visual line, by the index of the runs on it: a section number
    /// drawn as its own run is judged with the title beside it.</summary>
    private static string[] VisualLineTexts(List<SegmentData> lines)
    {
        var texts = new string[lines.Count];
        for (int start = 0; start < lines.Count;)
        {
            int end = start + 1;
            while (end < lines.Count && OnOneBaseline(lines[end - 1], lines[end])) end++;
            string joined = string.Join(" ", lines.Skip(start).Take(end - start)
                .Select(s => s.Text.Trim()).Where(t => t.Length > 0));
            for (int i = start; i < end; i++) texts[i] = joined;
            start = end;
        }
        return texts;
    }

    /// <summary>The one empty strip that divides the page's text into two columns, if there is
    /// exactly one (Rust <c>page_column_corridor</c>).</summary>
    private static (float Left, float Right)? PageColumnCorridor(List<SegmentData> lines)
    {
        var extents = new List<(float Left, float Right)>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.Text)) continue;
            var (left, right) = line.UprightAdvanceExtent();
            if (float.IsFinite(left) && float.IsFinite(right) && right > left) extents.Add((left, right));
        }
        if (extents.Count < 2) return null;
        float width = extents.Max(e => e.Right) - extents.Min(e => e.Left);
        if (!(float.IsFinite(width) && width > 0f)) return null;
        // A title or a running head straddles any real corridor by construction.
        extents.RemoveAll(e => !(e.Right - e.Left < width * FULL_WIDTH_FURNITURE_FRACTION));
        if (extents.Count < 2) return null;

        float minGutter = Math.Max(width * COLUMN_GUTTER_MIN_FRACTION, COLUMN_GUTTER_MIN_PTS);
        float maxGutter = width * COLUMN_GUTTER_MAX_FRACTION;
        extents.Sort((a, b) => a.Left.CompareTo(b.Left));
        (float, float)? found = null;
        float runningRight = extents[0].Right;
        foreach (var (left, right) in extents)
        {
            float gutter = left - runningRight;
            if (gutter >= minGutter && gutter <= maxGutter)
            {
                if (found is not null) return null;
                found = (runningRight, left);
            }
            runningRight = Math.Max(runningRight, right);
        }
        return found;
    }

    /// <summary>A list marker the page delivers after the text it stands in front of goes back
    /// before it.</summary>
    private static List<SegmentData> PlaceMarkersBeforeTheirRowBodies(List<SegmentData> lines)
    {
        List<SegmentData>? moved = null;
        for (int i = 1; i < lines.Count; i++)
        {
            var current = moved ?? lines;
            if (!MarkerStandsLeftOfRowBody(current[i], current[i - 1])) continue;
            moved ??= new List<SegmentData>(lines);
            (moved[i], moved[i - 1]) = (moved[i - 1], moved[i]);
        }
        return moved ?? lines;
    }

    private static bool MarkerStandsLeftOfRowBody(SegmentData marker, SegmentData body)
    {
        if (!IsBareDetachedListMarker(marker.Text) || IsBareListMarker(body.Text)
            || !marker.HasSameRotation(body))
            return false;
        float bodyStart = body.UprightAdvanceExtent().Start;
        return MarkerFitsRow(marker, bodyStart, body.UprightBaseline(), Math.Max(marker.FontSize, body.FontSize));
    }

    private static bool MarkerFitsRow(SegmentData marker, float bodyStart, float bodyBaseline, float fontSize)
    {
        var (markerStart, markerEnd) = marker.UprightAdvanceExtent();
        float delta = Math.Abs(marker.UprightBaseline() - bodyBaseline);
        float indent = bodyStart - markerEnd;
        return float.IsFinite(fontSize) && fontSize > 0f
            && delta <= fontSize * DETACHED_MARKER_BASELINE_TOLERANCE_FONT_FACTOR
            && bodyStart > markerStart
            && indent >= -(fontSize * DETACHED_MARKER_MAX_OVERLAP_FONT_FACTOR)
            && indent <= fontSize * DETACHED_MARKER_MAX_INDENT_FONT_FACTOR;
    }

    /// <summary>`*` is a footnote mark and `[12]` a citation as often as either is a list
    /// marker, so neither is moved.</summary>
    private static bool IsBareDetachedListMarker(string text)
    {
        if (!IsBareListMarker(text)) return false;
        string t = text.Trim();
        return t != "*"
            && !(t.Length > 2 && t[0] == '[' && t[^1] == ']' && t.AsSpan(1, t.Length - 2).IndexOfAnyExceptInRange('0', '9') < 0);
    }

    private static List<PdfParagraph> BlocksToParagraphs(
        List<SegmentData> lines, List<(float centroid, byte? level)> headingMap, List<float> gapYs)
    {
        if (lines.Count == 0) return new();
        lines = PlaceMarkersBeforeTheirRowBodies(lines);
        float avgGap = PrecomputeAvgGap(headingMap);
        var gaps = gapYs.ToArray();
        Array.Sort(gaps);
        var lineTexts = VisualLineTexts(lines);
        var corridor = PageColumnCorridor(lines);
        bool leftColumnHasCapitalisedLine = corridor is { } strip
            && lines.Exists(l => l.UprightAdvanceExtent().End <= strip.Left && TextStartsUppercase(l.Text));

        var paragraphs = new List<PdfParagraph>();
        var current = new List<SegmentData>();
        bool singleVisualLine = true;
        PdfScriptRun.VisualRow? row = null;
        // The nested script stack the runs being read belong to, by the index of its base.
        List<int>? stack = null;
        int stackBase = -1, stackEnd = -1;
        bool stackExceedsRow = false;

        void Close()
        {
            if (FinalizeParagraph(current, headingMap, avgGap) is { } paragraph) paragraphs.Add(paragraph);
            current = new List<SegmentData>();
            singleVisualLine = true;
            row = null;
        }

        for (int lineIdx = 0; lineIdx < lines.Count; lineIdx++)
        {
            Cancel.Every(lineIdx, 0xFF);
            var line = lines[lineIdx];
            if (lineIdx > stackEnd)
            {
                stack = null;
                if (lineIdx > 0 && line.FontSize < lines[lineIdx - 1].FontSize
                    && PdfScriptStack.MembersAt(lines, lineIdx - 1) is { } members && members.Contains(lineIdx))
                {
                    (stack, stackBase, stackEnd) = (members, lineIdx - 1, members.Max());
                    stackExceedsRow = members.Exists(m => PdfScriptStack.ExceedsRowReach(lines[stackBase], lines[m]));
                }
            }
            bool inStack = stack is not null && stack.Contains(lineIdx);
            // A sign that hangs from another script may lie beyond the row of the base, and stays with it.
            bool inExtendedStack = inStack && stackExceedsRow && stackBase >= lineIdx - current.Count
                && lines[stackBase].HasSameRotation(line) && lines[stackBase].AssignedRole == line.AssignedRole;
            bool isRowScript = inExtendedStack || (row is not null && row.CarriesScript(line, inStack));
            if (current.Count > 0 && StartsNewParagraph(lineIdx, line, isRowScript, inExtendedStack)) Close();

            if (row is not null && (isRowScript || OnOneBaseline(row.Anchor, line))) row.Include(line);
            else row = new PdfScriptRun.VisualRow(line);
            if (current.Count > 0) singleVisualLine &= OnOneBaseline(current[0], line);
            current.Add(line);
        }
        if (current.Count > 0) Close();

        KeepAdjacentNumberedEntriesAsList(paragraphs);
        DemoteSectionLabelCells(paragraphs);
        return paragraphs;

        bool StartsNewParagraph(int index, SegmentData line, bool isRowScript, bool inExtendedStack)
        {
            var prev = current[^1];
            // A run drawn in a different frame is a sideways caption or axis label, never a
            // wrapped continuation; its baseline is not even on the same axis.
            if (!line.HasSameRotation(prev) || line.AssignedRole != prev.AssignedRole) return true;

            // What follows a script is compared with the row's text, not with the script.
            var reference = row is not null && row.CarriesScript(prev) ? row.Anchor : prev;
            float referenceSize = ContinuesWordInAnotherSize(current) ? DominantSize(current) : reference.FontSize;
            if (Math.Abs(line.FontSize - referenceSize) > 1.5f
                && !isRowScript
                && !IsInlineStyleTransition(singleVisualLine, prev, line, INLINE_FONT_SIZE_MAX_FORWARD_GAP_FONT_FACTOR)
                && !ContinuesWordOnBaseline(prev, line)
                && !IsScriptOfRecentRun(line))
                return true;
            // A change of weight ends the paragraph unless it is an inline run on one line: a
            // bold lead-in and the prose after it are one paragraph with two styled runs.
            if (line.IsBold != reference.IsBold
                && !isRowScript
                && !IsInlineStyleTransition(singleVisualLine, prev, line, INLINE_STYLE_MAX_FORWARD_GAP_FONT_FACTOR))
                return true;

            bool startsNewLine = !inExtendedStack && !OnOneBaseline(prev, line) && !PdfScriptRun.IsScriptRunOf(prev, line);
            string wholeLine = lineTexts[index];
            bool continuesHeading = false;
            if (startsNewLine)
            {
                bool followedOnLine = index + 1 < lines.Count && OnOneBaseline(line, lines[index + 1]);
                if (!PdfListMarker.OpensMiddleDotEllipsis(wholeLine)
                    && (LooksLikeListItem(line.Text) || (followedOnLine && IsBareListMarker(line.Text))))
                    return true;
                // A numbered section heading always begins a new element: in a run of same-size,
                // evenly spaced headings nothing else marks the boundary.
                if (IsNumberedSectionHeading(wholeLine)) return true;
                if (AccentLetterOverFormulaStart(prev, line, wholeLine)) return true;
            }

            // It also ends the element it opens, however many lines it wrapped onto, at the first
            // line that does not continue it.
            bool headingLineBefore = singleVisualLine && IsNumberedSectionHeading(lineTexts[index - 1]);
            bool headingChainOpen = !singleVisualLine && IsNumberedSectionHeading(current[0].Text.Trim());
            if (headingLineBefore || headingChainOpen)
                continuesHeading =
                    (headingLineBefore && HeadingWrapsOnto(prev, line))
                    || HeadingContinuationAtMargin(current[0], prev, line, lines, index);
            continuesHeading = continuesHeading || HeadingContinuationIsHangingIndent(current[0], prev, line);
            if (startsNewLine && (headingLineBefore || headingChainOpen) && !continuesHeading) return true;

            // Two lines on opposite sides of the column corridor are one paragraph only when the
            // sentence at the foot of the left column carries on in lowercase on the right.
            bool runsOnInNextColumn = false;
            if (startsNewLine && corridor is { } gutter)
            {
                var (prevLeft, prevRight) = prev.UprightAdvanceExtent();
                var (lineLeft, lineRight) = line.UprightAdvanceExtent();
                bool ontoRight = prevRight <= gutter.Left && lineLeft >= gutter.Right;
                bool ontoLeft = lineRight <= gutter.Left && prevLeft >= gutter.Right;
                runsOnInNextColumn = ontoRight && leftColumnHasCapitalisedLine
                    && !TextEndsSentence(prev.Text) && TextStartsLowercase(line.Text);
                if ((ontoRight || ontoLeft) && !runsOnInNextColumn) return true;
            }
            // A heading's own leading is wider than the body's, so an accepted continuation may
            // cross a gap.
            if (!continuesHeading && !runsOnInNextColumn && !inExtendedStack
                && CrossesGap(gaps, prev.UprightBaseline(), line.UprightBaseline()))
                return true;
            return startsNewLine && EndsItalicOutlineHeading(current, line);
        }

        bool IsScriptOfRecentRun(SegmentData line)
        {
            for (int back = 1; back <= PdfScriptRun.BaseLookback && back <= current.Count; back++)
                if (PdfScriptRun.IsScriptRunOf(current[^back], line)) return true;
            return false;
        }
    }

    /// <summary>Whether a gap lies strictly between two baselines.</summary>
    private static bool CrossesGap(float[] sortedGaps, float a, float b)
    {
        float lower = Math.Min(a, b), upper = Math.Max(a, b);
        int lo = 0, hi = sortedGaps.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (sortedGaps[mid] > lower) hi = mid; else lo = mid + 1;
        }
        return lo < sortedGaps.Length && sortedGaps[lo] < upper;
    }

    /// <summary>
    /// Whether <paramref name="next"/> continues the same visual line as
    /// <paramref name="previous"/> in a different style: a bold lead-in and the prose after it,
    /// a small-capital word, or a script beside its base.
    /// </summary>
    private static bool IsInlineStyleTransition(
        bool currentIsSingleVisualLine, SegmentData previous, SegmentData next, float maxForwardGapFontFactor)
    {
        if (previous.IsMonospace || next.IsMonospace || previous.AssignedRole != next.AssignedRole) return false;
        if (!previous.HasSameRotation(next)) return false;
        if (!float.IsFinite(previous.FontSize) || !float.IsFinite(next.FontSize)
            || previous.FontSize <= 0f || next.FontSize <= 0f
            || !float.IsFinite(previous.UprightBaseline()) || !float.IsFinite(next.UprightBaseline())
            || !float.IsFinite(previous.X) || !float.IsFinite(next.X)
            || !float.IsFinite(previous.Width) || !float.IsFinite(next.Width)
            || previous.Width < 0f || next.Width < 0f)
            return false;
        // A script is judged against the run it abuts, so it does not matter that the paragraph
        // has already wrapped.
        if (PdfScriptRun.IsScriptRunOf(previous, next)) return true;
        if (!currentIsSingleVisualLine || !OnOneBaseline(previous, next)) return false;

        float fontSize = Math.Max(previous.FontSize, next.FontSize);
        var (previousStart, previousEnd) = previous.UprightAdvanceExtent();
        float nextStart = next.UprightAdvanceExtent().Start;
        float advanceGap = nextStart - previousEnd;
        return nextStart >= previousStart
            && advanceGap >= -(fontSize * INLINE_STYLE_MAX_OVERLAP_FONT_FACTOR)
            && advanceGap <= fontSize * maxForwardGapFontFactor;
    }

    /// <summary>Whether two touching runs on one baseline are one word drawn in two sizes.</summary>
    private static bool ContinuesWordOnBaseline(SegmentData previous, SegmentData next)
    {
        if (previous.IsMonospace || next.IsMonospace || previous.AssignedRole != next.AssignedRole
            || previous.Text.Length == 0 || char.IsWhiteSpace(previous.Text[^1])
            || !OnOneBaseline(previous, next))
            return false;
        float fontSize = Math.Min(previous.FontSize, next.FontSize);
        var (previousStart, previousEnd) = previous.UprightAdvanceExtent();
        float nextStart = next.UprightAdvanceExtent().Start;
        return float.IsFinite(fontSize) && fontSize > 0f
            && nextStart >= previousStart
            && Math.Abs(nextStart - previousEnd) <= fontSize * INLINE_STYLE_MAX_OVERLAP_FONT_FACTOR;
    }

    private static bool ContinuesWordInAnotherSize(List<SegmentData> current)
    {
        int first = Math.Max(1, current.Count - MAX_WORD_RUN_LOOKBACK);
        for (int i = current.Count - 1; i >= first && ContinuesWordOnBaseline(current[i - 1], current[i]); i--)
            if (Math.Abs(current[i].FontSize - current[i - 1].FontSize) > 1.5f) return true;
        return false;
    }

    /// <summary>The size most of the text is set in.</summary>
    private static float DominantSize(List<SegmentData> current)
    {
        var sizes = new List<(float Size, int Count)>();
        for (int i = Math.Max(0, current.Count - MAX_WORD_RUN_LOOKBACK); i < current.Count; i++)
        {
            int glyphs = current[i].Text.Count(c => !char.IsWhiteSpace(c));
            float size = current[i].FontSize;
            int at = sizes.FindIndex(s => Math.Abs(s.Size - size) <= DOMINANT_SIZE_TOLERANCE);
            if (at >= 0) sizes[at] = (sizes[at].Size, sizes[at].Count + glyphs);
            else sizes.Add((size, glyphs));
        }
        return sizes.MaxBy(s => s.Count).Size;
    }

    /// <summary>An italic outline heading (`B. Budgets and Conformity`) ends where the upright
    /// body under it begins; the two share size, weight and pitch.</summary>
    private static bool EndsItalicOutlineHeading(List<SegmentData> current, SegmentData line)
    {
        if (line.IsItalic || string.IsNullOrWhiteSpace(line.Text) || !current[0].IsItalic && !current[^1].IsItalic)
            return false;
        int words = 0;
        foreach (var segment in current)
            if ((words += WordCount(segment.Text)) > MAX_HEADING_WORD_COUNT) return false;
        if (!SegmentsAllEmphasized(current, s => s.IsItalic)) return false;
        string text = string.Join(" ", current.Select(s => s.Text.Trim()).Where(t => t.Length > 0));
        return ParseOutlineEnumerator(text) is not null && !EndsWithSentencePeriod(text);
    }

    /// <summary>A lone lowercase letter is a hat or bar drawn over the formula line under it.</summary>
    private static bool AccentLetterOverFormulaStart(SegmentData prev, SegmentData next, string nextLine)
    {
        string prevWord = LastWhitespaceSeparatedWord(prev.Text);
        return prevWord.Length == 1 && char.IsLower(prevWord[0])
            && IsFormulaLine(nextLine)
            && !PdfSegmentSpacing.SegmentsNeedSpace(prev, prevWord, next, FirstWhitespaceSeparatedWord(next.Text));
    }

    /// <summary>Numbered lines in a row, each numbered by a single integer, are the entries of a
    /// list rather than a run of headings.</summary>
    private static void KeepAdjacentNumberedEntriesAsList(List<PdfParagraph> paragraphs)
    {
        var entries = paragraphs.ConvertAll(p => p.HeadingLevel is not null && OpensWithSingleLevelNumber(p));
        for (int i = 0; i < paragraphs.Count; i++)
            if (entries[i] && ((i > 0 && entries[i - 1]) || (i + 1 < entries.Count && entries[i + 1])))
            {
                paragraphs[i].HeadingLevel = null;
                paragraphs[i].IsListItem = true;
            }
    }

    private static bool OpensWithSingleLevelNumber(PdfParagraph paragraph)
    {
        string number = FirstWhitespaceSeparatedWord(ParagraphTextRaw(paragraph)).TrimEnd('.', ')');
        return number.Length is >= 1 and <= MAX_SECTION_NUMBER_COMPONENT_DIGITS && number.All(char.IsAsciiDigit);
    }

    // ── lines ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// Regroup a paragraph's segments into visual lines (Rust <c>pdf_line_spans</c>,
    /// <c>finish_pdf_line</c>). A baseline a fraction of the font size away is the same line, so
    /// a script stays on the line of its base, and a line of left-to-right text is put in the
    /// order its runs are drawn across.
    /// </summary>
    private static List<PdfLine> ReconstructPdfLines(List<SegmentData> segments)
    {
        const float MaxLineTolerancePt = 3.0f;
        const float LineToleranceScaleFactor = 0.25f;
        var lines = new List<PdfLine>();
        if (segments.Count == 0) return lines;
        float baseline = segments[0].UprightBaseline(), scale = 0f;
        var current = new List<SegmentData>();
        foreach (var segment in segments)
        {
            float segmentScale = Math.Abs(Math.Max(segment.FontSize, segment.Height));
            if (current.Count > 0)
            {
                float tolerance = Math.Min(Math.Max(scale, segmentScale) * LineToleranceScaleFactor, MaxLineTolerancePt);
                if (!current[0].HasSameRotation(segment)
                    || Math.Abs(segment.UprightBaseline() - baseline) > tolerance)
                {
                    lines.Add(FinishPdfLine(current, baseline));
                    current = new List<SegmentData>();
                    baseline = segment.UprightBaseline();
                    scale = 0f;
                }
            }
            scale = Math.Max(scale, segmentScale);
            current.Add(segment.Clone());
        }
        lines.Add(FinishPdfLine(current, baseline));
        return lines;
    }

    internal static PdfLine FinishPdfLine(List<SegmentData> segments, float baseline)
    {
        if (segments.Count > 1 && !segments.Exists(s => ContainsRtl(s.Text)))
            segments = segments.OrderBy(s => s.UprightAdvanceExtent().Start).ToList();
        float dominant = 0f;
        foreach (var s in segments)
            dominant = dominant > 0f && s.FontSize > dominant / 2f && s.FontSize < dominant * 2f
                ? (dominant + s.FontSize) / 2f
                : Math.Max(dominant, s.FontSize);
        return new PdfLine
        {
            Segments = segments,
            BaselineY = baseline,
            DominantFontSize = dominant,
            IsBold = segments.Count(s => s.IsBold) > segments.Count / 2,
            IsMonospace = segments.TrueForAll(s => s.IsMonospace),
        };
    }

    private static bool ContainsRtl(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (PdfBidi.IsRtlText(rune.Value)) return true;
        return false;
    }

    // ── classification of one paragraph ─────────────────────────────────────────

    private static PdfParagraph? FinalizeParagraph(
        List<SegmentData> lines, List<(float centroid, byte? level)> headingMap, float avgGap)
    {
        if (lines.Count == 0) return null;
        string text = ParagraphText(lines);
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return null;

        var first = lines[0];
        int wordCount = WordCount(trimmed);
        bool isBold = lines.Count(l => l.IsBold) > lines.Count / 2;
        var pdfLines = ReconstructPdfLines(lines);
        float bodyFont = BodyFontSize(headingMap);

        // A bare marker on its own line followed, at the same baseline, by the item's body is
        // one list item split across two segments — the marker alone never reads as a list.
        bool startsWithSplitListMarker = lines.Count > 1
            && IsBareListMarker(first.Text)
            && OnOneBaseline(first, lines[1])
            && lines[1].Text.Trim().Length != 0;
        // A turned run is an item only when space sets its marker apart: the axis label `(0)i`
        // is not one.
        bool isListCandidate = (first.IsUnrotated || ListMarkerIsSpaced(trimmed))
            && !IsMarkerPastNextLine(lines)
            && !PdfListMarker.OpensMiddleDotEllipsis(trimmed)
            && (LooksLikeListItem(trimmed) || startsWithSplitListMarker);

        // Shape-only page-number test. It is used here purely to *suppress* heading
        // promotion, which is non-destructive.
        bool pageNumberLike = wordCount <= MAX_PAGE_NUMBER_WORD_COUNT
            && PdfPageNumber.ClassifyPageNumberText(trimmed) is not null;

        byte? headingLevel = PdfTaggedHeadings.MostFrequentLevel(lines.Select(l => l.AssignedRole))?.Level
            ?? HeadingLevelOf(trimmed, wordCount, first.FontSize, bodyFont,
                FindHeadingLevel(first.FontSize, headingMap, avgGap), isBold, lines.Count, pdfLines.Count,
                isListCandidate, pageNumberLike);
        bool isListItem = headingLevel is null && isListCandidate;
        // Page-number furniture is decided document-wide by MarkValidatedPageNumbers, which
        // needs every page in hand: shape alone matches table cells, list markers and footnote
        // references, and furniture under 80 alphanumeric characters is physically deleted.
        return new PdfParagraph
        {
            Text = trimmed,
            Lines = pdfLines,
            DominantFontSize = first.FontSize,
            HeadingLevel = headingLevel,
            IsBold = isBold,
            IsListItem = isListItem,
            IsCodeBlock = headingLevel is null && !isListItem && lines.Count >= 2 && lines.TrueForAll(l => l.IsMonospace),
            BlockBbox = (lines.Min(l => l.X), lines.Min(l => l.BaselineY),
                lines.Max(l => l.X + l.Width), lines.Max(l => l.BaselineY + l.Height)),
            WordCount = ComputeWordCount(trimmed, pdfLines),
        };
    }

    private static byte? HeadingLevelOf(
        string text, int wordCount, float fontSize, float bodyFont, byte? sizeLevel, bool isBold,
        int runCount, int lineCount, bool isListCandidate, bool pageNumberLike)
    {
        // By size, unless the text reads as a sentence, a table row or the rest of a sentence.
        byte? level = sizeLevel;
        if (level is not null
            && (wordCount > MAX_HEADING_WORD_COUNT || IsSeparatorText(text) || pageNumberLike
                || ReadsAsBodyContent(text, wordCount)
                || (StartsWithLowercaseOrContinuation(text)
                    && !IsTitleScaleCapitalizedOpener(text, fontSize, bodyFont))))
            level = null;

        // A bold line is only a heading candidate when its font is also meaningfully larger than
        // the document's body font: body-sized bold is emphasis.
        bool clearsBoldFontGate = bodyFont > 0f
            && fontSize >= bodyFont * MIN_HEADING_FONT_RATIO
            && fontSize >= bodyFont + MIN_HEADING_FONT_GAP;

        // A bold, oversized line of a few words, however many runs it is drawn in.
        if (level is null && isBold && clearsBoldFontGate
            && wordCount is >= 1 and <= 8
            && (runCount == 1 || (lineCount == 1 && !isListCandidate))
            && text[^1] is not ('.' or ':' or ',' or ';')
            && !text.Contains('@') && !text.Contains('(') && !text.Contains(',')
            && (char.IsUpper(text[0]) || char.IsAsciiDigit(text[0]))
            && !IsSeparatorText(text) && !LooksLikeFigureLabel(text))
            level = 2;

        // A bold numbered title, at the level of its number.
        if (level is null && isBold && !pageNumberLike
            && lineCount <= MAX_NUMBERED_HEADING_LINES
            && wordCount <= MAX_BOLD_HEADING_WORD_COUNT
            && IsBoldNumberedSectionHeading(text, wordCount, fontSize, bodyFont, clearsBoldFontGate))
            level = InferSectionLevel(text);

        // An oversized run that reads as a section marker: numbered, all capitals, or one of the
        // structural words a document divides itself with.
        if (level is null && bodyFont > 0f
            && fontSize >= bodyFont * MIN_HEADING_FONT_RATIO
            && wordCount <= MAX_BOLD_HEADING_WORD_COUNT
            && runCount <= 2
            && !text.EndsWith(':') && !text.Contains('@')
            && (IsSectionPattern(text) || IsStructuralHeadingWord(text))
            && !IsSeparatorText(text) && !LooksLikeFigureLabel(text)
            && !isListCandidate && !pageNumberLike)
            level = 2;

        return level is not null && NamesASection(text) ? level : null;
    }

    /// <summary>A marker drawn to the right of the line under it does not open an item.</summary>
    private static bool IsMarkerPastNextLine(List<SegmentData> lines) =>
        lines.Count > 1
        && IsBareListMarker(lines[0].Text)
        && lines[1].HasSameRotation(lines[0])
        && !OnOneBaseline(lines[0], lines[1])
        && lines[0].UprightAdvanceExtent().Start >= lines[1].UprightAdvanceExtent().End;

    private static bool ListMarkerIsSpaced(string text)
    {
        text = text.TrimStart();
        if (PdfListMarker.Parse(text) is { } marker) return marker.HasSeparator;
        return text.Length > 1
            && (PdfListMarker.IsBulletGlyph(text[0]) || text[0] is '-' or '\u2013' or '\u2014')
            && char.IsWhiteSpace(text[1]);
    }

    // ── detached markers ────────────────────────────────────────────────────────

    /// <summary>
    /// Join a list marker that stands as a paragraph of its own to the paragraph on its row,
    /// when the page delivered the two apart.
    /// </summary>
    private static void ReattachDetachedListMarkers(List<PdfParagraph> paragraphs)
    {
        if (paragraphs.Count < 2) return;
        var consumed = new bool[paragraphs.Count];
        var remove = new HashSet<PdfParagraph>();
        for (int i = 0; i < paragraphs.Count; i++)
        {
            if (consumed[i] || DetachedListMarker(paragraphs[i]) is not { } marker) continue;
            int limit = Math.Min(i + 1 + DETACHED_MARKER_MAX_LOOKAHEAD, paragraphs.Count);
            for (int j = i + 1; j < limit; j++)
            {
                if (consumed[j] || !AcceptsDetachedListMarker(paragraphs[j], marker)) continue;
                consumed[i] = consumed[j] = true;
                var body = paragraphs[j];
                body.Lines[0].Segments.Insert(0, marker.Clone());
                body.IsListItem = true;
                body.BlockBbox = UnionBlockBbox(body.BlockBbox, paragraphs[i].BlockBbox);
                body.Text = "";
                body.WordCount = ComputeWordCount("", body.Lines);
                remove.Add(paragraphs[i]);
                break;
            }
        }
        if (remove.Count > 0) paragraphs.RemoveAll(remove.Contains);
    }

    private static SegmentData? DetachedListMarker(PdfParagraph paragraph)
    {
        if (paragraph.HeadingLevel is not null || paragraph.IsListItem || paragraph.IsCodeBlock
            || paragraph.IsFormula || paragraph.Lines.Count != 1 || paragraph.Lines[0].Segments.Count != 1)
            return null;
        var segment = paragraph.Lines[0].Segments[0];
        return IsBareDetachedListMarker(segment.Text)
            && float.IsFinite(segment.X) && float.IsFinite(segment.Width) && segment.Width >= 0f
            && float.IsFinite(segment.FontSize) && segment.FontSize > 0f
            && float.IsFinite(segment.UprightBaseline())
            ? segment
            : null;
    }

    private static bool AcceptsDetachedListMarker(PdfParagraph paragraph, SegmentData marker)
    {
        if (paragraph.HeadingLevel is not null || paragraph.IsListItem || paragraph.IsCodeBlock
            || paragraph.IsFormula || paragraph.IsPageFurniture
            || paragraph.Lines.Count == 0 || paragraph.Lines[0].Segments.Count == 0)
            return false;
        string firstLine = FirstLineJoined(paragraph);
        if (LooksLikeListItem(firstLine) || IsBareListMarker(firstLine)
            || ComputeWordCount("", paragraph.Lines) < DETACHED_MARKER_MIN_BODY_WORDS)
            return false;
        var anchor = paragraph.Lines[0].Segments[0];
        return anchor.HasSameRotation(marker)
            && MarkerFitsRow(marker, paragraph.Lines[0].Segments.Min(s => s.UprightAdvanceExtent().Start),
                anchor.UprightBaseline(), Math.Max(anchor.FontSize, marker.FontSize));
    }

    // ── continuation ────────────────────────────────────────────────────────────

    private const float HEADING_WRAP_FONT_TOLERANCE = 0.5f;
    private const int MAX_HEADING_WRAP_WORDS = 12;

    private static void MergeContinuationParagraphs(
        List<PdfParagraph> paragraphs, List<float> gapYs, HashSet<(PdfParagraph, PdfParagraph)> rowBreaks)
    {
        if (paragraphs.Count < 2) return;
        var old = new List<PdfParagraph>(paragraphs);
        var gaps = gapYs.ToArray();
        Array.Sort(gaps);
        var stacked = EntriesNotContinued(old);
        paragraphs.Clear();
        var current = old[0];
        for (int idx = 1; idx < old.Count; idx++)
        {
            var next = old[idx];
            if (!rowBreaks.Contains((old[idx - 1], next)) && IsContinuation(current, next, gaps, stacked[idx - 1]))
            {
                current.Text = "";
                current.BlockBbox = UnionBlockBbox(current.BlockBbox, next.BlockBbox);
                current.Lines.AddRange(next.Lines);
            }
            else { paragraphs.Add(current); current = next; }
        }
        paragraphs.Add(current);
    }

    private static bool IsContinuation(PdfParagraph current, PdfParagraph next, float[] gaps, bool isStackedEntry)
    {
        bool bothBody = current.HeadingLevel is null && next.HeadingLevel is null
            && !current.IsListItem && !next.IsListItem
            && !current.IsCodeBlock && !next.IsCodeBlock
            && !current.IsFormula && !next.IsFormula;
        // A change of weight is a formatting break — an emphasized heading, a list item's bold
        // lead-in — not a wrapped continuation.
        if (!(bothBody || ContinuesHeadingLine(current, next))
            || Math.Abs(current.DominantFontSize - next.DominantFontSize) >= 2.0f
            || current.IsBold != next.IsBold
            || (EndsWithSentenceTerminator(current) && !StartsWithLowercaseContinuation(next))
            || !ParagraphsShareRotation(current, next)
            || !BaselinesWithinContinuationGap(current, next)
            || StartsNumberedSection(next)
            || IsIndexedDisplayRow(next) || IsIndexedDisplayRow(current))
            return false;

        var boundaryPrev = current.Lines.LastOrDefault()?.Segments.LastOrDefault();
        var boundaryNext = next.Lines.FirstOrDefault()?.Segments.FirstOrDefault();
        if (boundaryPrev is not null && boundaryNext is not null
            && AccentLetterOverFormulaStart(boundaryPrev, boundaryNext, FirstLineJoined(next)))
            return false;
        if (isStackedEntry && current.Lines.Count > 0 && next.Lines.Count > 0
            && next.Lines[0].BaselineY < current.Lines[^1].BaselineY
            && CrossesGap(gaps, next.Lines[0].BaselineY, current.Lines[^1].BaselineY))
            return false;
        if (PageNumberBeforeGap(current, next, gaps)) return false;
        if (UnpunctuatedBeforeGap(current, next, gaps)) return false;

        // A numbered section heading is not joined to what follows it unless it is still wrapping:
        // both lines end at one edge, or its line fills the column and the next opens in lowercase.
        if (!StartsNumberedSection(current)) return true;
        if (boundaryPrev is null) return false;
        if (boundaryNext is not null && HeadingWrapsOnto(boundaryPrev, boundaryNext)) return true;
        float nextRightEdge = float.NegativeInfinity;
        foreach (var line in next.Lines)
            if (line.Segments.Count > 0 && line.Segments[^1].UprightAdvanceExtent().End is var end && float.IsFinite(end))
                nextRightEdge = Math.Max(nextRightEdge, end);
        return StartsWithLowercaseContinuation(next) && HeadingFillsColumn(boundaryPrev, nextRightEdge);
    }

    /// <summary>
    /// A lone page number above a measured gap: a nested stack kept together below it no longer leaves
    /// the fragment that used to hold the two apart.
    /// </summary>
    private static bool PageNumberBeforeGap(PdfParagraph current, PdfParagraph next, float[] gaps)
    {
        if (current.Lines.Count != 1 || current.Lines[0].Segments.Count != 1 || next.Lines.Count == 0
            || PdfPageNumber.ClassifyPageNumberText(current.Lines[0].Segments[0].Text)?.Convention != PageNumberConvention.BareDigits
            || !(next.Lines[0].BaselineY < current.Lines[0].BaselineY)
            || !CrossesGap(gaps, next.Lines[0].BaselineY, current.Lines[0].BaselineY))
            return false;
        var segments = new List<SegmentData>();
        foreach (var line in next.Lines) segments.AddRange(line.Segments);
        for (int i = 2; i < segments.Count; i++)
            if (PdfScriptStack.OuterSignParent(segments, i) is not null) return true;
        return false;
    }

    /// <summary>
    /// Thai, Lao, Burmese or Khmer text above a measured gap. Thai and Lao do not mark the end of a sentence and the others
    /// not always, so the missing mark does not say that the paragraph goes on, and the gap decides. Not upstream's, which joins such paragraphs.
    /// </summary>
    private static bool UnpunctuatedBeforeGap(PdfParagraph current, PdfParagraph next, float[] gaps)
    {
        string text = current.Lines.LastOrDefault()?.Segments.LastOrDefault()?.Text.TrimEnd() ?? "";
        return text.Length > 0 && next.Lines.Count > 0
            && System.Text.Rune.DecodeLastFromUtf16(text, out var last, out _) == System.Buffers.OperationStatus.Done
            && PdfSegmentSpacing.IsSoutheastAsian(last)
            && next.Lines[0].BaselineY < current.Lines[^1].BaselineY
            && CrossesGap(gaps, next.Lines[0].BaselineY, current.Lines[^1].BaselineY);
    }

    /// <summary>The rest of a heading whose last line fell under the size gate.</summary>
    private static bool ContinuesHeadingLine(PdfParagraph current, PdfParagraph next) =>
        current.HeadingLevel is not null && next.HeadingLevel is null
        && !next.IsListItem && !next.IsCodeBlock && !next.IsFormula
        && current.IsBold == next.IsBold
        && Math.Abs(current.DominantFontSize - next.DominantFontSize) < HEADING_WRAP_FONT_TOLERANCE
        && next.WordCount <= MAX_HEADING_WRAP_WORDS
        && StartsWithLowercaseContinuation(next)
        && !EndsWithSentenceTerminator(current);

    private static string FirstLineJoined(PdfParagraph para) =>
        para.Lines.Count == 0
            ? ""
            : string.Join(" ", para.Lines[0].Segments.Select(s => s.Text.Trim()).Where(t => t.Length > 0));

    // Stacks of one-line entries (paragraphs/short_entry.rs).
    private const int SHORT_ENTRY_MIN_COLUMN_LINES = 2;
    private const float SHORT_ENTRY_SHORT_OF_EDGE_FONT_FACTOR = 2.0f;
    private const float SHORT_ENTRY_COLUMN_LEFT_EDGE_FONT_FACTOR = 2.0f;
    private const float SHORT_ENTRY_LEFT_EDGE_FONT_FACTOR = 0.5f;
    private const float SHORT_ENTRY_MAX_WIDTH_FONT_FACTOR = 20.0f;
    private const int SHORT_ENTRY_MIN_STACK = 3;

    /// <summary>
    /// Paragraphs that are entries of a stack of one-line entries, so the line after them is the
    /// next entry and not their continuation: each ends short of the column its neighbours fill,
    /// opens with a capital and starts at one left edge.
    /// </summary>
    private static bool[] EntriesNotContinued(List<PdfParagraph> paragraphs)
    {
        var wrapped = new List<(float Left, float Right)>();
        foreach (var paragraph in paragraphs)
            for (int i = 0; i + 1 < paragraph.Lines.Count; i++)
            {
                var segments = paragraph.Lines[i].Segments;
                if (segments.Count == 0) continue;
                float left = segments[0].UprightAdvanceExtent().Start, right = segments[^1].UprightAdvanceExtent().End;
                if (float.IsFinite(left) && float.IsFinite(right)) wrapped.Add((left, right));
            }

        var stacked = new bool[paragraphs.Count];
        var links = new bool[paragraphs.Count];
        for (int i = 0; i + 1 < paragraphs.Count; i++)
        {
            Cancel.ThrowIfRequested();
            links[i] = OpensBelowAligned(paragraphs[i], paragraphs[i + 1])
                && EndsShortOfItsColumn(paragraphs[i], wrapped);
        }
        for (int start = 0; start < links.Length;)
        {
            if (!links[start]) { start++; continue; }
            int end = start;
            while (end < links.Length && links[end]) end++;
            if (end - start >= SHORT_ENTRY_MIN_STACK) Array.Fill(stacked, true, start, end - start);
            start = end;
        }
        return stacked;
    }

    private static bool EndsShortOfItsColumn(PdfParagraph paragraph, List<(float Left, float Right)> wrapped)
    {
        if (paragraph.Lines.Count != 1 || paragraph.Lines[0].Segments.Count == 0) return false;
        var segments = paragraph.Lines[0].Segments;
        float size = paragraph.DominantFontSize;
        float left = segments[0].UprightAdvanceExtent().Start, right = segments[^1].UprightAdvanceExtent().End;
        if (!float.IsFinite(right)) return false;
        int inColumn = 0;
        float edge = float.NegativeInfinity;
        foreach (var line in wrapped)
            if (Math.Abs(line.Left - left) <= size * SHORT_ENTRY_COLUMN_LEFT_EDGE_FONT_FACTOR)
            {
                inColumn++;
                edge = Math.Max(edge, line.Right);
            }
        return inColumn < SHORT_ENTRY_MIN_COLUMN_LINES
            ? right - left < size * SHORT_ENTRY_MAX_WIDTH_FONT_FACTOR
            : right < edge - size * SHORT_ENTRY_SHORT_OF_EDGE_FONT_FACTOR;
    }

    private static bool OpensBelowAligned(PdfParagraph current, PdfParagraph next)
    {
        var a = current.Lines.FirstOrDefault()?.Segments.FirstOrDefault();
        var b = next.Lines.FirstOrDefault()?.Segments.FirstOrDefault();
        return a is not null && b is not null && TextStartsUppercase(b.Text)
            && Math.Abs(current.DominantFontSize - next.DominantFontSize) < LOOSE_ENTRY_SAME_SIZE_TOLERANCE_PT
            && Math.Abs(a.UprightAdvanceExtent().Start - b.UprightAdvanceExtent().Start)
                <= current.DominantFontSize * SHORT_ENTRY_LEFT_EDGE_FONT_FACTOR;
    }

    /// <summary>A display row of three or more indexed assignments (`x₁ = 2   x₂ = 5`), each four
    /// runs, stays on its own (Rust <c>display_rows::is_indexed_display_row</c>).</summary>
    private static bool IsIndexedDisplayRow(PdfParagraph paragraph)
    {
        const int Runs = 4, MaxRunLength = 32;
        if (paragraph.IsPageFurniture || paragraph.Lines.Count != 1) return false;
        var s = paragraph.Lines[0].Segments;
        if (s.Count % Runs != 0 || s.Count / Runs is < 3 or > 10 || s.Exists(r => r.Text.Length > MaxRunLength))
            return false;
        float em = s[0].FontSize;
        var indexes = new HashSet<string>(StringComparer.Ordinal);
        for (int lane = 0; lane < s.Count; lane += Runs)
        {
            var (b, index, separator, value) = (s[lane], s[lane + 1], s[lane + 2], s[lane + 3]);
            if (b.Text.Trim() != s[0].Text.Trim() || separator.Text.Trim() != s[2].Text.Trim()
                || separator.Width > em || !indexes.Add(index.Text.Trim()))
                return false;
            for (int i = lane; i < lane + Runs; i++)
            {
                var run = s[i];
                if (string.IsNullOrWhiteSpace(run.Text) || !run.IsUnrotated || !float.IsFinite(run.X)
                    || !float.IsFinite(run.Width) || run.Width <= 0f)
                    return false;
                if (i != lane + 1
                    && (Math.Abs(run.BaselineY - s[0].BaselineY) > INLINE_STYLE_BASELINE_TOLERANCE || run.FontSize != em))
                    return false;
                if (i == lane) continue;
                float gap = run.X - s[i - 1].UprightAdvanceExtent().End;
                if (!(s[i - 1].X < run.X) || !(gap >= -em * 0.25f && gap <= em)) return false;
            }
            if (!(b.BaselineY - index.BaselineY > INLINE_STYLE_BASELINE_TOLERANCE)
                || !(index.FontSize < b.FontSize) || !PdfScriptRun.IsScriptRunOf(b, index))
                return false;
            // Between assignments there is a full font size of space; an inline list has a word space.
            if (lane > 0 && !(b.X - s[lane - 1].UprightAdvanceExtent().End >= em)) return false;
        }
        return true;
    }
}
