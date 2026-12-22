using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The raised and lowered marks of table cells, as <see cref="Table.CellAnnotations"/>. Tables read their words with
/// scripts folded into the line, so a mark is found again by what it follows: the end of its base's text and its own.
/// A mark counts only when a table spells that pair exactly as often as the page draws it there, so equal text that is
/// no script is never marked. The evidence is that of <c>xberg/src/pdf/native/table/scripts.rs</c>.
/// </summary>
internal static class PdfTableScripts
{
    private const float MaxBaselineEm = 0.5f, MaxGapEm = 0.25f, MaxSizeRatio = 0.85f, MinSizeRatio = 0.3f;
    /// <summary>How much of the base's text is compared, in characters without spaces.</summary>
    private const int TailLength = 12;
    private const int MaxScriptLength = 8;
    /// <summary>Runs one page may have looked at while its marks are placed.</summary>
    private const long MaxVisits = 5_000_000;
    /// <summary>How far outside a table's box a mark may be drawn, in points.</summary>
    private const double BoxMargin = 6;

    /// <summary>A mark: the text it ends with its base's, how much of it is the mark, and where it is drawn.</summary>
    internal readonly record struct Mark(string Text, int Length, bool Raised, float X, float Y);

    /// <summary>The marks among a page's runs, each run on the baseline it was drawn on.</summary>
    public static List<Mark> Of(IReadOnlyList<OxTextSpan> spans)
    {
        var marks = new List<Mark>();
        var runs = new List<(OxTextSpan Span, float Start, float End, float Base)>();
        float largest = 0f, smallest = float.MaxValue;
        foreach (var span in spans)
        {
            if (span.IsMonospace || span.ArtifactType is not null || !float.IsFinite(span.FontSize) || span.FontSize <= 0f
                || !(span.Bbox.Width >= 0f) || string.IsNullOrWhiteSpace(span.Text)) continue;
            var (sin, cos) = MathF.SinCos(-span.RotationDegrees * MathF.PI / 180f);
            float start = span.Bbox.X * cos - span.Bbox.Y * sin;
            float baseline = span.Bbox.X * sin + span.Bbox.Y * cos + span.TextRise * span.FontSize;
            if (!float.IsFinite(start) || !float.IsFinite(baseline)) continue;
            runs.Add((span, start, start + span.Bbox.Width, baseline));
            (largest, smallest) = (Math.Max(largest, span.FontSize), Math.Min(smallest, span.FontSize));
        }
        if (smallest > largest * MaxSizeRatio) return marks;
        runs.Sort((a, b) => a.Base.CompareTo(b.Base));
        long visits = MaxVisits;
        float reach = largest * MaxBaselineEm;
        int low = 0;
        for (int i = 0; i < runs.Count; i++)
        {
            Cancel.Every(i, 0xFF);
            var script = runs[i];
            while (runs[low].Base < script.Base - reach) low++;
            string text = Dense(script.Span.Text);
            if (script.Span.FontSize > largest * MaxSizeRatio || text.Length > MaxScriptLength) continue;
            int found = -1;
            for (int j = low; j < runs.Count && runs[j].Base <= script.Base + reach; j++)
            {
                if (--visits < 0) return marks;
                if (IsScriptOf(script, runs[j]) && (found < 0 || Math.Abs(runs[j].End - script.Start) < Math.Abs(runs[found].End - script.Start)))
                    found = j;
            }
            if (found < 0) continue;
            string before = Dense(PdfOxideSegments.TextBefore(runs[found].Span, script.Span));
            if (before.Length == 0) continue;
            string tail = before.Length > TailLength ? before[^TailLength..] : before;
            marks.Add(new Mark(tail + text, text.Length, script.Base > runs[found].Base, script.Span.Bbox.X, script.Span.Bbox.Y));
        }
        return marks;
    }

    private static bool IsScriptOf(
        in (OxTextSpan Span, float Start, float End, float Base) script, in (OxTextSpan Span, float Start, float End, float Base) run)
    {
        float size = run.Span.FontSize, ratio = script.Span.FontSize / size, shift = Math.Abs(script.Base - run.Base);
        return ratio is <= MaxSizeRatio and >= MinSizeRatio && shift > 0f && shift <= size * MaxBaselineEm
            && Math.Abs(run.Span.RotationDegrees - script.Span.RotationDegrees) < 0.01f
            && script.Start >= run.Start && script.Start - run.End <= size * MaxGapEm;
    }

    private static string Dense(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    /// <summary>Marks the cells of a table that has no annotations yet.</summary>
    public static void Annotate(Table table, IReadOnlyList<List<Mark>> marksByPage)
    {
        if (table.CellAnnotations is not null || table.PageNumber < 1 || table.PageNumber > marksByPage.Count) return;
        var byText = new Dictionary<string, (int Drawn, int Length, bool Raised, bool Clear)>(StringComparer.Ordinal);
        foreach (var mark in marksByPage[(int)table.PageNumber - 1])
        {
            if (table.BoundingBox is { } box && !(mark.X >= box.X0 - BoxMargin && mark.X <= box.X1 + BoxMargin
                && mark.Y >= box.Y0 - BoxMargin && mark.Y <= box.Y1 + BoxMargin)) continue;
            byText[mark.Text] = byText.TryGetValue(mark.Text, out var known)
                ? (known.Drawn + 1, known.Length, known.Raised, known.Clear && known.Length == mark.Length && known.Raised == mark.Raised)
                : (1, mark.Length, mark.Raised, true);
        }
        if (byText.Count == 0) return;

        var lengths = byText.Keys.Select(k => k.Length).Distinct().ToList();
        var lookup = byText.GetAlternateLookup<ReadOnlySpan<char>>();
        var spelled = new Dictionary<string, List<TableCellAnnotation?>>(StringComparer.Ordinal);
        for (int r = 0; r < table.Cells.Count; r++)
        {
            Cancel.Every(r, 0xFF);
            for (int c = 0; c < table.Cells[r].Count; c++)
            {
                string cell = table.Cells[r][c], dense = Dense(cell);
                int[]? at = null;
                foreach (int length in lengths)
                {
                    for (int i = 0; i + length <= dense.Length; i++)
                    {
                        if (!lookup.TryGetValue(dense.AsSpan(i, length), out string? key, out var mark)) continue;
                        at ??= Offsets(cell, dense.Length);
                        if (!spelled.TryGetValue(key, out var places)) spelled[key] = places = [];
                        int start = at[i + length - mark.Length], end = at[i + length - 1] + 1;
                        // Set apart by a space, the mark was read as a word of its own.
                        bool apart = char.IsWhiteSpace(cell[start - 1]);
                        places.Add(apart ? null : new TableCellAnnotation
                        {
                            Row = (uint)r, Col = (uint)c,
                            Annotation = new TextAnnotation
                            {
                                Start = (uint)Encoding.UTF8.GetByteCount(cell.AsSpan(0, start)),
                                End = (uint)Encoding.UTF8.GetByteCount(cell.AsSpan(0, end)),
                                Kind = new AnnotationKind { Which = mark.Raised ? AnnotationKind.Tag.Superscript : AnnotationKind.Tag.Subscript },
                            },
                        });
                    }
                }
            }
        }

        var annotations = spelled.Where(p => byText[p.Key] is { Clear: true } mark && mark.Drawn == p.Value.Count).SelectMany(p => p.Value)
            .OfType<TableCellAnnotation>().OrderBy(a => a.Row).ThenBy(a => a.Col).ThenBy(a => a.Annotation.Start).ToList();
        for (int i = annotations.Count - 1; i > 0; i--)
            if (annotations[i].Row == annotations[i - 1].Row && annotations[i].Col == annotations[i - 1].Col
                && annotations[i].Annotation.Start < annotations[i - 1].Annotation.End) annotations.RemoveAt(i);
        if (annotations.Count > 0) table.CellAnnotations = annotations;
    }

    /// <summary>Where each character that is not white space stands in the cell.</summary>
    private static int[] Offsets(string cell, int count)
    {
        var at = new int[count];
        for (int i = 0, n = 0; i < cell.Length; i++) if (!char.IsWhiteSpace(cell[i])) at[n++] = i;
        return at;
    }

    /// <summary>The annotations of two tables written one below the other.</summary>
    public static List<TableCellAnnotation>? Joined(Table head, Table tail)
    {
        if (tail.CellAnnotations is null) return head.CellAnnotations;
        var joined = new List<TableCellAnnotation>(head.CellAnnotations ?? []);
        foreach (var a in tail.CellAnnotations)
            joined.Add(new TableCellAnnotation { Row = a.Row + (uint)head.Cells.Count, Col = a.Col, Annotation = a.Annotation });
        return joined;
    }
}
