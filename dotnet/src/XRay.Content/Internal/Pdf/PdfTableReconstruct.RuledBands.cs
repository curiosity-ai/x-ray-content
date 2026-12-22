using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// One ruled table that wide gaps cut into several regions: bands on the same columns, with rules in each and none in
/// the gap. Port of `ruled_bands_continue` and `reconstruct_ruled_band_table` (`pdf/native/table.rs`).
/// </summary>
internal static partial class PdfTableReconstruct
{
    private const uint RuledBandMaxJoinGapHeights = 4;
    private const uint RuledBandTrackTolerance = 8;
    private const int RuledBandMinSharedTracks = 3;
    private const int RuledBandMinSharedTrackPercent = 60;
    private const float RuledBandMinRuleCoverage = 0.80f;
    private const float RuledBandMinColumnGutter = 4.0f;
    private const int RuledBandMaxColumns = 32;
    private const int BridgeWordMaxChars = 12;

    private static bool IsBandRule(PdfPath path) => path.Bbox.Width >= RuleMinLength && path.Bbox.Height <= RuleTolerance;

    private static bool RuledBandsContinue(List<HocrWord> upper, List<HocrWord> lower, List<PdfPath> paths, float pageHeight)
    {
        if (paths.Count == 0 || upper.Count == 0 || lower.Count == 0
            || lower.Min(w => RowCenter(w)) <= upper.Max(w => RowCenter(w))) return false;
        uint upperBottom = upper.Max(w => w.Bottom), lowerTop = lower.Min(w => w.Top);
        uint height = Math.Max(MedianRegionWordHeight(upper), MedianRegionWordHeight(lower));
        if (SaturatingSub(lowerTop, upperBottom) > height * RuledBandMaxJoinGapHeights) return false;

        var upperTracks = WordLeftTracks(upper);
        var lowerTracks = WordLeftTracks(lower);
        int shared = 0;
        for (int i = 0, j = 0; i < upperTracks.Count && j < lowerTracks.Count;)
        {
            if (AbsDiff(upperTracks[i], lowerTracks[j]) <= RuledBandTrackTolerance) { shared++; i++; j++; }
            else if (upperTracks[i] < lowerTracks[j]) i++;
            else j++;
        }
        if (shared < RuledBandMinSharedTracks
            || shared * 100 < Math.Min(upperTracks.Count, lowerTracks.Count) * RuledBandMinSharedTrackPercent) return false;

        static bool HasValueRow(List<HocrWord> region) =>
            NumericRows(region, 3).Exists(row => row.Count(w => PdfTableCore.TextIsValue(w.Text.AsSpan().Trim())) >= 2);
        return HasValueRow(upper) && HasValueRow(lower) && HasContinuousRuling(paths, pageHeight, upper, lower, upperBottom, lowerTop);
    }

    private static List<uint> WordLeftTracks(List<HocrWord> words)
    {
        var tracks = new List<uint>();
        foreach (uint left in words.Select(w => w.Left).Order())
            if (tracks.Count == 0 || left - tracks[^1] > RuledBandTrackTolerance) tracks.Add(left);
        return tracks;
    }

    private static bool HasContinuousRuling(
        List<PdfPath> paths, float pageHeight, List<HocrWord> upper, List<HocrWord> lower, uint upperBottom, uint lowerTop)
    {
        var (upperLeft, upperRight) = HorizontalExtent(upper);
        var (lowerLeft, lowerRight) = HorizontalExtent(lower);
        float left = Math.Min(upperLeft, lowerLeft), right = Math.Max(upperRight, lowerRight);
        if (right <= left) return false;
        float upperTop = upper.Min(w => w.Top), lowerBottom = lower.Max(w => w.Bottom);
        bool inUpper = false, inLower = false;
        foreach (var path in paths)
        {
            if (!IsBandRule(path)) continue;
            double overlap = Math.Min(path.Bbox.Right, right) - Math.Max(path.Bbox.X, left);
            if (overlap / (right - left) < RuledBandMinRuleCoverage) continue;
            double y = pageHeight - path.Bbox.CenterY;
            if (y > upperBottom + 1.0 && y < lowerTop - 1.0) return false;
            inUpper |= y >= upperTop - 1.0 && y <= upperBottom + 1.0;
            inLower |= y >= lowerTop - 1.0 && y <= lowerBottom + 1.0;
        }
        return inUpper && inLower;
    }

    private static Table? ReconstructRuledBandTable(
        List<HocrWord> region, float pageHeight, uint pageNumber, bool allowSingleColumn, List<PdfPath> paths)
    {
        uint height = MedianRegionWordHeight(region);
        var columns = RuledBandColumns(region, height);
        if (columns.Count is < 2 or > RuledBandMaxColumns) return null;
        var rows = PdfTableCore.DetectRows(region, RegionRowThresholdRatio);
        if (rows.Count < 2) return null;

        var words = new List<string>[rows.Count, columns.Count];
        void Put(int row, int column, string text) => (words[row, column] ??= new List<string>()).Add(text);
        foreach (var word in region)
        {
            int row = NearestRow(rows, (uint)word.YCenter);
            if (IsBridgeNumber(word, height)) PutBridgeNumber(word, columns, (column, text) => Put(row, column, text));
            else Put(row, ColumnAt(columns, word.Left + word.Width / 2.0f), word.Text);
        }
        var cells = new List<List<string>>(rows.Count);
        for (int r = 0; r < rows.Count; r++)
            cells.Add(Enumerable.Range(0, columns.Count)
                .Select(c => words[r, c] is { } parts ? string.Join(' ', parts).Trim() : "").ToList());

        int firstData = Math.Max(0, cells.FindIndex(row => row.Exists(cell => PdfTableCore.TextIsValue(cell.AsSpan().Trim()))));
        bool hasHeader = firstData > 0;
        if (firstData > 1)
        {
            var header = MergeRowsColumnwise(cells.GetRange(0, firstData), columns.Count);
            cells.RemoveRange(0, firstData);
            cells.Insert(0, header);
        }
        cells.RemoveAll(row => !row.Exists(Filled));
        if (cells.Count < 3) return null;
        var kept = Enumerable.Range(0, columns.Count).Where(c => cells.Exists(row => Filled(row[c]))).ToList();
        cells = cells.ConvertAll(row => kept.ConvertAll(c => row[c]));

        var positions = columns.ConvertAll(column => (uint)column.Left);
        if (PostProcessTable(cells.ConvertAll(row => new List<string>(row)), layoutGuided: true, allowSingleColumn,
                positions, definitionGrid: false) is null
            || LooksLikeCodeListing(cells) || IsAxisTickGrid(cells)
            || !IsWellFormedBorderlessTable(cells, region, positions, paths.Count(IsBandRule))) return null;

        string markdown = XRay.Content.Rendering.RenderCommon.RenderTableMarkdown(cells, hasHeader);
        if (markdown.Trim().Length == 0) return null;
        return new Table
        {
            Cells = cells,
            Markdown = markdown,
            PageNumber = pageNumber,
            BoundingBox = RegionBoundingBox(region, pageHeight),
            Columns = hasHeader ? new List<string>(cells[0]) : null,
            HasHeader = hasHeader,
            IsComplete = true,
            RetainedGrid = RuledBandGrid(cells, hasHeader),
        };
    }

    /// <summary>The grid with each first-column label spanning the rows below it that have none.</summary>
    private static TableGrid RuledBandGrid(List<List<string>> cells, bool hasHeader)
    {
        var grid = new TableGrid { Rows = (uint)cells.Count, Cols = (uint)cells[0].Count };
        for (int row = 0; row < cells.Count; row++)
            for (int column = 0; column < cells[row].Count; column++)
            {
                if (!Filled(cells[row][column])) continue;
                int end = row + 1;
                if (column == 0 && !(hasHeader && row == 0))
                    while (end < cells.Count && !Filled(cells[end][0])) end++;
                grid.Cells.Add(new XRay.Content.Types.GridCell
                {
                    Content = cells[row][column], Row = (uint)row, Col = (uint)column,
                    RowSpan = (uint)(end - row), IsHeader = hasHeader && row == 0,
                });
            }
        return grid;
    }

    private static List<(float Left, float Right)> RuledBandColumns(List<HocrWord> region, uint height)
    {
        var columns = new List<(float Left, float Right)>();
        foreach (var word in region.Where(w => !IsBridgeNumber(w, height)).OrderBy(w => w.Left))
        {
            float right = word.Left + Math.Max(word.Width, 1u);
            if (columns.Count > 0 && word.Left - columns[^1].Right < RuledBandMinColumnGutter)
                columns[^1] = (columns[^1].Left, Math.Max(columns[^1].Right, right));
            else columns.Add((word.Left, right));
        }
        return columns;
    }

    private static int ColumnAt(List<(float Left, float Right)> columns, float x)
    {
        int nearest = 0;
        float best = float.PositiveInfinity;
        for (int i = 0; i < columns.Count; i++)
        {
            float distance = Math.Max(0f, Math.Max(columns[i].Left - x, x - columns[i].Right));
            if (distance < best) (nearest, best) = (i, distance);
        }
        return nearest;
    }

    /// <summary>A short number drawn far too wide: the values of several columns in one run.</summary>
    private static bool IsBridgeNumber(HocrWord word, uint height)
    {
        string text = word.Text.Trim();
        return text.Length is > 0 and <= BridgeWordMaxChars && word.Width > height * 4
            && text.All(c => char.IsAsciiDigit(c) || c is '.' or ',' or '%' or '-' or '+' or '$');
    }

    private static void PutBridgeNumber(HocrWord word, List<(float Left, float Right)> columns, Action<int, string> put)
    {
        float advance = word.Width / (float)word.Text.Length;
        var split = new List<(int Column, char Character)>();
        for (int i = 0; i < word.Text.Length; i++)
            if (!char.IsWhiteSpace(word.Text[i])) split.Add((ColumnAt(columns, word.Left + i * advance), word.Text[i]));
        bool oneEach = true;
        for (int i = 1; i < split.Count; i++) oneEach &= split[i].Column > split[i - 1].Column;
        if (oneEach)
        {
            foreach (var (column, character) in split) put(column, character.ToString());
            return;
        }
        string text = word.Text.Trim();
        put(ColumnAt(columns, word.Left + advance * text.Length / 2.0f), text);
    }
}
