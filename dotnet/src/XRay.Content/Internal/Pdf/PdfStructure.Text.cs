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

        public ParagraphRuns(PdfParagraph para)
        {
            Segments = para.Lines.SelectMany(l => l.Segments).ToList();
            foreach (var line in para.Lines) if (line.Segments.Count > 0) _lineStarts.Add(line.Segments[0]);
            Scripts = PdfScripts.Of(Segments);
            HasScripts = Scripts.Any(s => s.Kind != PdfScripts.Kind.None);
        }

        /// <summary>A script joins its base without a space, whatever the gap between their boxes.</summary>
        public bool JoinsAsScript(SegmentData previous, SegmentData next) =>
            !PdfSegmentSpacing.HasBoundarySpace(previous, next)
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
                builder.SetListItemSourceLabel(item, text[..removedPrefixLen].Trim());
            return item;
        }

        if (para.IsPageFurniture)
        {
            uint furniture = builder.PushParagraph(text, new(), page, bbox);
            builder.SetLayer(furniture, GuessFurnitureLayer(para));
            return furniture;
        }

        if (!PdfMathSentinels.In(text)) return builder.PushParagraph(text, annotations, page, bbox);
        var (resolved, marked) = PdfMathSentinels.Resolve(text, annotations);
        uint paragraph = builder.PushParagraph(resolved, marked, page, bbox);
        KeepPlainSource(builder, paragraph, text, marked);
        return paragraph;
    }

    /// <summary>An element with delimited formulas keeps their undelimited source for plain text.</summary>
    private static void KeepPlainSource(
        InternalDocumentBuilder builder, uint element, string source, List<TextAnnotation> annotations)
    {
        if (annotations.Exists(a => a.Kind.MathDisplay is not null))
            builder.MergeAttribute(element, InternalElement.MarkdownPlainTextAttribute, PdfMathSentinels.Strip(source));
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
                        AppendJoint(text, p.Word, all[p.Segment], word, all[i], witnesses, runs);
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

                AppendJoint(result, previous.Word, previous.Segment, word, seg, witnesses);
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
        ParagraphRuns? runs = null)
    {
        if (ReferenceEquals(previous, next))
        {
            if (PdfSegmentSpacing.NeedsSpaceBetween(previousWord, word)) text.Append(' ');
            return;
        }

        switch (ClassifyLineBreakHyphen(previousWord, word, previous, next, witnesses))
        {
            case WrapHyphen.Weld:
                if (text.Length > 0) text.Remove(text.Length - 1, 1);
                break;
            case WrapHyphen.KeepHyphen:
                break;
            default:
                if (runs?.JoinsAsScript(previous, next) != true
                    && PdfSegmentSpacing.SegmentsNeedSpace(previous, previousWord, next, word))
                    text.Append(' ');
                break;
        }
    }
}
