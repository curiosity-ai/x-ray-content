// The model the ruled-table detector works on, ported from
// `xberg-native-pdf/src/structure/{table_extractor,spatial_table_detector}.rs`.
//
// The reference's geometry is `f32` throughout, and its comparisons sit right at their
// tolerances, so everything here is single precision too.
using System;
using System.Collections.Generic;
using System.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Layout;

namespace XRay.Content.Internal.Pdf;

/// <summary>One cell of a detected table; <c>Spans</c> are the words it was read from.</summary>
internal sealed class RuledCell
{
    public string Text = "";
    public List<TableSpan> Spans = new();
    public int Colspan = 1;
    public int Rowspan = 1;
    public OxRect? Bbox;
    public bool IsHeader;
    /// <summary>Whether the cell's one word stands out of the top of its paint.</summary>
    public bool OverhangsPaint;

    public RuledCell() { }
    public RuledCell(string text, bool isHeader) { Text = text; IsHeader = isHeader; }

    public bool IsBlank => string.IsNullOrWhiteSpace(Text);

    public RuledCell Clone() => new(Text, IsHeader)
    {
        Spans = new List<TableSpan>(Spans), Colspan = Colspan, Rowspan = Rowspan, Bbox = Bbox, OverhangsPaint = OverhangsPaint,
    };
}

internal sealed class RuledRow
{
    public bool IsHeader;
    public List<RuledCell> Cells = new();
    public RuledRow(bool isHeader) { IsHeader = isHeader; }

    public bool IsEmpty => Cells.TrueForAll(c => c.Text.Length == 0);

    public RuledRow Clone() => new(IsHeader) { Cells = Cells.ConvertAll(c => c.Clone()) };

    /// <summary>Declares this row, and each of its cells, a header.</summary>
    public void MarkHeader()
    {
        IsHeader = true;
        foreach (var cell in Cells) cell.IsHeader = true;
    }
}

internal sealed class RuledGrid
{
    public List<RuledRow> Rows = new();
    public bool HasHeader;
    public int ColCount;
    public OxRect? Bbox;
    /// <summary>Whether a box drawn around the grid closes it on every side.</summary>
    public bool ClosedBox;

    /// <summary>
    /// The x of every gridline bounding this table's columns, where it came from a grid that
    /// has them. Null from the cluster tier, which infers columns rather than reading them.
    /// </summary>
    public double[]? ColumnBoundaries;

    /// <summary>
    /// A well-formed grid too small to stand on its own. Emitted only as a candidate
    /// continuation of a table on the page before or after (see
    /// <see cref="PdfTableContinuation"/>) and dropped if nothing claims it.
    /// </summary>
    public bool BelowThreshold;

    /// <summary>
    /// The page's one grid was read as a table only by the double rule painted under it
    /// (`RecoveredIntersection::double_rule`).
    /// </summary>
    public bool FromDoubleRule;

    /// <summary>Whether the rows were read from paint or rules that hold every word on them (`certifies_recovered_rows`).</summary>
    public bool IsRecovered;

    /// <summary>The words whose text was shared out among cells, each with the texts it became.</summary>
    public List<(TableSpan Word, List<string> Parts)>? Moved;

    public IEnumerable<RuledCell> AllCells => Rows.SelectMany(r => r.Cells);
}

/// <summary>
/// A painted path with the facts the detector asks of it over and over worked out once.
/// </summary>
internal sealed class RuledPath
{
    public readonly PdfPath Source;
    public readonly OxRect Bbox;
    /// <summary>The box as painted, the stroke's width included.</summary>
    public readonly OxRect Drawn;
    public readonly bool IsRectangle;
    private readonly bool _axisShape;

    public RuledPath(PdfPath path)
    {
        Source = path;
        Bbox = Rect(path.Bbox);
        Drawn = Rect(path.RenderedBbox());
        IsRectangle = RectangleShape(path);
        _axisShape = IsRectangle || path.IsStraightLine;
    }

    private static OxRect Rect(in PathRect r) => new((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);

    public OxColor? Fill => Source.FillColor ?? (Source.Filled ? OxColor.Black : null);
    public OxColor? Stroke => Source.StrokeColor ?? (Source.Stroked ? OxColor.Black : null);
    public bool HasFill => Source.Filled;
    public bool HasStroke => Source.HasStroke;
    public float StrokeWidth => (float)Source.StrokeWidth;

    /// <summary>elements/path.rs, <c>is_horizontal_line</c>.</summary>
    public bool IsHorizontal(float tolerance) =>
        _axisShape && Bbox.Height < tolerance && Drawn.Width >= Drawn.Height;

    /// <summary>elements/path.rs, <c>is_vertical_line</c>.</summary>
    public bool IsVertical(float tolerance) =>
        _axisShape && Bbox.Width < tolerance && Drawn.Height >= Drawn.Width;

    /// <summary>
    /// <paramref name="paths"/> without the rectangles that cover nine tenths of the page each way: a page's
    /// background or frame, not a table's (elements/path.rs, <c>is_page_frame_rectangle</c>).
    /// </summary>
    public static List<PdfPath> WithoutPageFrames(List<PdfPath> paths, double pageWidth, double pageHeight)
    {
        const double coverage = 0.9;
        if (!(pageWidth > 0) || !(pageHeight > 0) || !double.IsFinite(pageWidth) || !double.IsFinite(pageHeight)) return paths;
        return paths.FindAll(p =>
            !(Math.Abs(p.Bbox.Width) >= pageWidth * coverage && Math.Abs(p.Bbox.Height) >= pageHeight * coverage
              && RectangleShape(p)));
    }

    private static bool RectangleShape(PdfPath path)
    {
        var ops = path.Operations;
        if (ops.Count is 1 or 2 && ops[0].Kind == PathOpKind.Rectangle)
            return ops.Count == 1 || ops[1].Kind == PathOpKind.ClosePath;
        if (ops.Count != 4 && !(ops.Count == 5 && ops[4].Kind == PathOpKind.ClosePath)) return false;
        if (ops[0].Kind != PathOpKind.MoveTo) return false;
        for (int i = 1; i <= 3; i++) if (ops[i].Kind != PathOpKind.LineTo) return false;
        for (int i = 0; i < 3; i++)
            if (Math.Abs(ops[i].X1 - ops[i + 1].X1) >= 0.1 && Math.Abs(ops[i].Y1 - ops[i + 1].Y1) >= 0.1)
                return false;
        return true;
    }
}

/// <summary>Raised when a page's rules ask for more work than any real table needs.</summary>
internal sealed class RuledWorkExceededException : Exception { }

/// <summary>
/// The work one page's detection may do. The detector compares rules with rules and words in
/// nested loops; a real table is far below the ceiling, and a page that reaches it is reported
/// as having no ruled tables.
/// </summary>
internal sealed class RuledWork
{
    public const long PageCeiling = 60_000_000;
    private const long PollEvery = 1 << 18;
    private long _left;
    private long _nextPoll;

    public RuledWork(long ceiling = PageCeiling)
    {
        _left = ceiling;
        _nextPoll = ceiling - PollEvery;
    }

    public void Spend(long steps)
    {
        _left -= steps;
        if (_left < 0) throw new RuledWorkExceededException();
        if (_left > _nextPoll) return;
        _nextPoll = _left - PollEvery;
        Cancel.ThrowIfRequested();
    }
}

/// <summary>Small numeric and grouping helpers shared by the detector's parts.</summary>
internal static class RuledMath
{
    /// <summary>
    /// Sorted, with each value within <paramref name="tolerance"/> of the last kept one dropped
    /// (Rust's <c>sort_by</c> then <c>dedup_by</c>).
    /// </summary>
    public static List<float> Distinct(List<float> values, float tolerance)
    {
        values.Sort(OxSpanCompare.SafeFloatCmp);
        var kept = new List<float>(values.Count);
        foreach (float v in values)
            if (kept.Count == 0 || !(MathF.Abs(v - kept[^1]) <= tolerance)) kept.Add(v);
        return kept;
    }

    public static OxRect? Union(IEnumerable<OxRect> boxes)
    {
        OxRect? all = null;
        foreach (var box in boxes) all = all is { } a ? a.Union(box) : box;
        return all;
    }

    public static OxRect? Union(IEnumerable<RuledCell> cells) =>
        Union(cells.Where(c => c.Bbox is not null).Select(c => c.Bbox!.Value));

    public static bool IsFinite(in OxRect r) =>
        float.IsFinite(r.Left) && float.IsFinite(r.Right) && float.IsFinite(r.Top) && float.IsFinite(r.Bottom);
}

/// <summary>Disjoint sets over cell indices.</summary>
internal sealed class RuledUnionFind
{
    private readonly int[] _parent;
    public RuledUnionFind(int n) { _parent = new int[n]; for (int i = 0; i < n; i++) _parent[i] = i; }

    public int Find(int i)
    {
        while (_parent[i] != i) { _parent[i] = _parent[_parent[i]]; i = _parent[i]; }
        return i;
    }

    public void Union(int i, int j)
    {
        int ri = Find(i), rj = Find(j);
        if (ri != rj) _parent[ri] = rj;
    }

    /// <summary>The sets, each ascending, ordered by their smallest member.</summary>
    public List<List<int>> Groups()
    {
        var byRoot = new Dictionary<int, List<int>>();
        var result = new List<List<int>>();
        for (int i = 0; i < _parent.Length; i++)
        {
            int root = Find(i);
            if (!byRoot.TryGetValue(root, out var members))
            {
                byRoot[root] = members = new List<int>();
                result.Add(members);
            }
            members.Add(i);
        }
        return result;
    }
}
