using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// A paragraph as text with its emphasis and scripts, and the element it becomes.
/// Ported from <c>xberg/src/pdf/structure/assembly.rs</c> (<c>push_paragraph_element_by_kind</c>,
/// <c>extract_text_with_glyph_offset</c>, <c>annotated_segments_need_space</c>).
/// </summary>
public static partial class PdfStructure
{
    /// <summary>The runs of a paragraph with what each is to its neighbours.</summary>
    private sealed class ParagraphRuns
    {
        public readonly List<SegmentData> Segments;
        public readonly PdfScripts.Script[] Scripts;
        public readonly bool HasScripts;
        private readonly HashSet<SegmentData> _lineStarts = new(ReferenceEqualityComparer.Instance);

        /// <summary>The line each of <see cref="Segments"/> is in.</summary>
        public readonly List<int> LineOf;

        public ParagraphRuns(PdfParagraph para)
        {
            Segments = para.Lines.SelectMany(l => l.Segments).ToList();
            LineOf = new List<int>(Segments.Count);
            for (int li = 0; li < para.Lines.Count; li++)
            {
                var line = para.Lines[li].Segments;
                if (line.Count > 0) _lineStarts.Add(line[0]);
                for (int i = 0; i < line.Count; i++) LineOf.Add(li);
            }
            Scripts = PdfScripts.Of(Segments);
            HasScripts = Scripts.Any(s => s.Kind != PdfScripts.Kind.None);
        }

        /// <summary>A script joins its base without a space, whatever the gap between their boxes.</summary>
        public bool JoinsAsScript(SegmentData previous, SegmentData next) =>
            PdfScriptPart.Joins(previous, next) || !PdfSegmentSpacing.HasBoundarySpace(previous, next)
            && !(_lineStarts.Contains(previous) && PdfScripts.RaisedNumberHasWordGap(previous, next))
            && (PdfScriptRun.IsScriptRunOf(previous, next) || PdfScripts.IsEdgePlaced(previous, next));
    }

    private static uint PushParagraphElement(
        InternalDocumentBuilder builder, PdfParagraph para, uint page, PdfTextRepairWitnesses witnesses)
    {
        var bbox = Bbox(para);
        if (para.IsCodeBlock && para.HeadingLevel is null)
        {
            string code = para.Text.Length > 0 ? para.Text
                : string.Join("\n", para.Lines.Select(l => CollapseInnerSpaces(string.Join(" ", l.Segments.Select(s => s.Text)))));
            return builder.PushCode(code, null, page, bbox);
        }

        var runs = new ParagraphRuns(para);
        string text;
        List<TextAnnotation> annotations;
        if (runs.HasScripts) (text, annotations) = ExtractTextAndAnnotations(runs, witnesses);
        else if (para.Text.Length > 0)
        {
            text = para.Text;
            annotations = para.IsBold
                ? new() { new TextAnnotation { Start = 0, End = (uint)Utf8Len(text), Kind = AnnotationKind.Bold } }
                : new();
        }
        else
        {
            // Annotations are byte offsets into the text they were read with. Where the plain join
            // disagrees with it, an offset into the wrong string is worse than no emphasis at all.
            text = JoinLineTextsPlain(para.Lines, witnesses);
            var annotated = ExtractTextAndAnnotations(runs, witnesses);
            bool body = para.HeadingLevel is null && !para.IsFormula && !para.IsListItem && !para.IsPageFurniture;
            if (body) (text, annotations) = annotated;
            else annotations = annotated.Text == text ? annotated.Annotations : new();
        }

        if (para.HeadingLevel is byte level)
        {
            uint heading = builder.PushHeading(level, text, page, bbox);
            if (runs.HasScripts) builder.SetAnnotations(heading, annotations);
            return heading;
        }
        if (para.IsFormula)
        {
            // Display math carries only text, so its scripts are written into the source.
            string? tex = runs.HasScripts ? PdfScripts.AsTex(text, annotations) : text;
            if (tex is not null) return builder.PushFormula(tex, page, bbox);
        }

        if (para.IsListItem)
        {
            bool ordered = ListItemIsOrdered(para);
            var (normalized, removedPrefixLen) = NormalizeListText(text);
            annotations = ShiftAnnotationsAfterPrefixRemoval(annotations, removedPrefixLen, Utf8Len(normalized));
            var (itemText, itemAnnotations) = PdfMathSentinels.In(normalized)
                ? PdfMathSentinels.Resolve(normalized, annotations) : (normalized, annotations);
            uint item = builder.PushListItem(itemText, ordered, itemAnnotations, page, bbox);
            KeepPlainSource(builder, item, normalized, itemAnnotations);
            // The marker just stripped off `text` is the document's own label. Keep it: an
            // ordinance is cross-referenced by printed clause number, so a synthesized sequence
            // position is not an acceptable substitute — "B." rendering as "1." renumbers the text.
            if (ordered && removedPrefixLen > 0)
                builder.SetListItemSourceLabel(item, text[..(text.Length - normalized.Length)].Trim());
            return item;
        }

        if (para.IsPageFurniture)
        {
            uint furniture = builder.PushParagraph(text, new(), page, bbox);
            builder.SetLayer(furniture, GuessFurnitureLayer(para));
            return furniture;
        }

        if (!PdfMathSentinels.In(text))
        {
            // TeX sets a formula in a math font and code in a typewriter face, whatever its relations read as.
            bool typewriter = runs.Segments.TrueForAll(s => s.IsMonospace || string.IsNullOrWhiteSpace(s.Text));
            var marks = typewriter ? null : MarkInlineMath(text, annotations);
            if (marks is null) return builder.PushParagraph(text, annotations, page, bbox);
            uint prose = builder.PushParagraph(marks.Value.Text, marks.Value.Annotations, page, bbox);
            builder.SetAttribute(prose, InternalElement.PlainTextAttribute, text);
            return prose;
        }
        var (resolved, marked) = PdfMathSentinels.Resolve(text, annotations);
        uint paragraph = builder.PushParagraph(resolved, marked, page, bbox);
        KeepPlainSource(builder, paragraph, text, marked);
        return paragraph;
    }

    /// <summary>
    /// Writes <c>$..$</c> around each formula a line of prose holds, with its scripts as TeX and a math
    /// annotation over it, or null when there is none. Ports <c>push_text_with_inline_math</c>.
    /// </summary>
    internal static (string Text, List<TextAnnotation> Annotations)? MarkInlineMath(
        string text, List<TextAnnotation> annotations)
    {
        if (text.Contains('$')) return null;
        var spans = PdfInlineMath.Spans(text);
        if (spans.Count == 0) return null;

        var marked = new StringBuilder(text.Length + 2 * spans.Count);
        var math = new List<TextAnnotation>();
        // Where each formula was, and how much longer the text is behind it.
        var moves = new List<(uint Start, uint End, uint Shift)>();
        var inOrder = annotations.OrderBy(a => a.Start).ToList();
        int copied = 0, first = 0;
        uint source = 0, target = 0;
        foreach (var (from, to) in spans)
        {
            uint start = source + (uint)Encoding.UTF8.GetByteCount(text.AsSpan(copied, from - copied));
            uint end = start + (uint)Encoding.UTF8.GetByteCount(text.AsSpan(from, to - from));
            target += start - source;
            marked.Append(text, copied, from - copied);
            copied = from;
            source = start;

            while (first < inOrder.Count && inOrder[first].End <= start) first++;
            var touching = new List<TextAnnotation>();
            for (int i = first; i < inOrder.Count && inOrder[i].Start < end; i++)
                if (inOrder[i].End > start) touching.Add(inOrder[i]);
            // Delimiters inside a run that begins or ends in the formula would interleave with its markers.
            bool holds = touching.TrueForAll(a => (a.Start >= start && a.End <= end)
                || (a.Start <= start && a.End >= end && a.Kind.Which is AnnotationKind.Tag.Bold or AnnotationKind.Tag.Italic));
            var scripts = touching
                .Where(a => a.Kind.Which is AnnotationKind.Tag.Superscript or AnnotationKind.Tag.Subscript)
                .Select(a => new TextAnnotation { Start = a.Start - start, End = a.End - start, Kind = a.Kind })
                .ToList();
            if (!holds || PdfScripts.AsTex(text[from..to], scripts) is not { } tex) continue;

            marked.Append('$').Append(tex).Append('$');
            uint length = (uint)Utf8Len(tex) + 2;
            math.Add(new TextAnnotation { Start = target, End = target + length, Kind = AnnotationKind.Math(false) });
            target += length;
            source = end;
            copied = to;
            moves.Add((start, end, target - end));
        }
        if (math.Count == 0) return null;
        marked.Append(text, copied, text.Length - copied);

        uint Shift(uint offset)
        {
            int low = 0, high = moves.Count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (moves[middle].End <= offset) low = middle + 1;
                else high = middle;
            }
            return offset + (low == 0 ? 0 : moves[low - 1].Shift);
        }
        bool Inside(TextAnnotation a)
        {
            int low = 0, high = moves.Count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (moves[middle].End < a.End) low = middle + 1;
                else high = middle;
            }
            return low < moves.Count && moves[low].Start <= a.Start;
        }
        var result = annotations.Where(a => !Inside(a))
            .Select(a => new TextAnnotation { Start = Shift(a.Start), End = Shift(a.End), Kind = a.Kind })
            .Concat(math).OrderBy(a => a.Start).ThenByDescending(a => a.End).ToList();
        return (marked.ToString(), result);
    }

    /// <summary>An element with delimited formulas keeps their undelimited source for plain text.</summary>
    private static void KeepPlainSource(
        InternalDocumentBuilder builder, uint element, string source, List<TextAnnotation> annotations)
    {
        if (annotations.Exists(a => a.Kind.MathDisplay is not null))
            builder.SetAttribute(element, InternalElement.PlainTextAttribute, PdfMathSentinels.Strip(source));
    }

    private static (string Text, List<TextAnnotation> Annotations) ExtractTextAndAnnotations(
        ParagraphRuns runs, PdfTextRepairWitnesses witnesses)
    {
        var all = runs.Segments;
        var annotations = new List<TextAnnotation>();
        if (all.Count == 0) return ("", annotations);
        var text = new StringBuilder();
        // The length of `text` in UTF-8, which is what annotations count in.
        int bytes = 0;
        void Annotate(int start, int end, AnnotationKind kind)
        {
            if (start < end) annotations.Add(new TextAnnotation { Start = (uint)start, End = (uint)end, Kind = kind });
        }

        (string Word, int Segment)? previous = null;
        int i = 0;
        while (i < all.Count)
        {
            bool bold = all[i].IsBold, italic = all[i].IsItalic;
            var kind = runs.Scripts[i].Kind;
            int runStart = i, spanStart = -1, scriptStart = -1, wordEnd = 0;
            for (; i < all.Count && all[i].IsBold == bold && all[i].IsItalic == italic && runs.Scripts[i].Kind == kind; i++)
            {
                Cancel.Every(i, 0xFF);
                foreach (string word in all[i].Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (previous is { } p)
                    {
                        int length = text.Length;
                        char last = text[^1];
                        AppendJoint(text, p.Word, all[p.Segment], word, all[i], witnesses, runs.LineOf[p.Segment] == runs.LineOf[i], runs);
                        if (text.Length > length) bytes++;
                        else if (text.Length < length)
                        {
                            // The wrap hyphen went; emphasis that ended with it ends before it.
                            bytes -= Encoding.UTF8.GetByteCount([last]);
                            wordEnd = Math.Min(wordEnd, bytes);
                            for (int a = annotations.Count - 1; a >= 0 && annotations[a].End > bytes; a--)
                                annotations[a].End = (uint)bytes;
                        }
                    }
                    int start = bytes;
                    if (spanStart < 0) spanStart = start;
                    if (runs.Scripts[i].Annotate) { if (scriptStart < 0) scriptStart = start; }
                    else if (scriptStart >= 0)
                    {
                        Annotate(scriptStart, wordEnd, PdfScripts.Annotation(kind));
                        scriptStart = -1;
                    }
                    text.Append(word);
                    wordEnd = bytes += Utf8Len(word);
                    previous = (word, i);
                }
            }
            if (spanStart < 0) continue;
            if (scriptStart >= 0) Annotate(scriptStart, wordEnd, PdfScripts.Annotation(kind));
            if (bold) Annotate(spanStart, wordEnd, AnnotationKind.Bold);
            if (italic) Annotate(spanStart, wordEnd, AnnotationKind.Italic);
        }

        annotations.RemoveAll(a => a.Start >= a.End);
        string result = text.ToString();
        PdfScripts.MergeAdjacent(result, annotations);
        return (result, annotations);
    }

    private static string JoinLineTextsPlain(List<PdfLine> lines, PdfTextRepairWitnesses witnesses)
    {
        if (lines.Count == 0) return "";
        var wordsPerLine = lines
            .Select(l => l.Segments
                .SelectMany(seg => seg.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Select(word => (Word: word, Segment: seg)))
                .ToList())
            .ToList();
        var result = new StringBuilder();
        for (int li = 0; li < wordsPerLine.Count; li++)
        {
            var lineWords = wordsPerLine[li];
            for (int wi = 0; wi < lineWords.Count; wi++)
            {
                var (word, seg) = lineWords[wi];
                if (result.Length == 0) { result.Append(word); continue; }

                (string Word, SegmentData Segment)? prev = null;
                if (wi > 0) prev = lineWords[wi - 1];
                else
                    for (int p = li - 1; p >= 0; p--)
                        if (wordsPerLine[p].Count > 0) { prev = wordsPerLine[p][^1]; break; }
                if (prev is not { } previous) { result.Append(word); continue; }

                AppendJoint(result, previous.Word, previous.Segment, word, seg, witnesses, sameLine: wi > 0);
                result.Append(word);
            }
        }
        return result.ToString();
    }

    /// <summary>Writes what goes between two words: a space, nothing, or the end of a wrap hyphen.</summary>
    private static void AppendJoint(
        StringBuilder text,
        string previousWord,
        SegmentData previous,
        string word,
        SegmentData next,
        PdfTextRepairWitnesses witnesses,
        bool sameLine,
        ParagraphRuns? runs = null)
    {
        if (ReferenceEquals(previous, next))
        {
            if (PdfSegmentSpacing.NeedsSpaceBetween(previousWord, word)) text.Append(' ');
            return;
        }

        // Within one line a raised run changes the baseline, not the line.
        switch (sameLine ? WrapHyphen.NotApplicable : ClassifyLineBreakHyphen(previousWord, word, previous, next, witnesses))
        {
            case WrapHyphen.Weld:
                if (text.Length > 0) text.Remove(text.Length - 1, 1);
                break;
            case WrapHyphen.KeepHyphen:
                break;
            default:
                if (runs?.JoinsAsScript(previous, next) != true
                    && (sameLine || !PdfSegmentSpacing.WrapsWithoutSpace(previous, previousWord, next, word))
                    && PdfSegmentSpacing.SegmentsNeedSpace(previous, previousWord, next, word, sameLine ? true : null))
                    text.Append(' ');
                break;
        }
    }
}
