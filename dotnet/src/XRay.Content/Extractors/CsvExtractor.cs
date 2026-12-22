using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// CSV / TSV extractor with delimiter sniffing, header detection, column-type inference,
/// and table extraction. Ported from Rust `extractors/csv.rs`.
/// </summary>
public sealed partial class CsvExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "text/csv", "text/tab-separated-values" };

    public int Priority => 60;

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}")] private static partial Regex DateIso();
    [GeneratedRegex(@"^\d{1,2}/\d{1,2}/\d{2,4}")] private static partial Regex DateUs();
    [GeneratedRegex(@"^\d{1,2}\.\d{1,2}\.\d{2,4}")] private static partial Regex DateEu();

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        string text = DecodeCsvBytes(content);
        char delimiter = mimeType == "text/tab-separated-values" ? '\t' : DetectDelimiter(text);

        // A CSV's cost is its cells, not its bytes, so rows past the limit are counted and not kept.
        // One cell more than fits is, which is how the allowance sees that there is more.
        var budget = SecurityBudget.FromConfig(config);
        var rows = ParseCsv(text, delimiter, budget.Cells.Remaining, out int rowCount, out int colCount);
        rows = budget.Cells.Fit(rows, "the table");
        for (int r = 0; r < rows.Count; r++)
        {
            Cancel.ThrowIfRequested();
            var row = rows[r];
            for (int c = budget.Continue() ? 0 : -1; c >= 0 && c < row.Count && !budget.Stopped; c++)
            {
                budget.CheckEntity(row[c]);
                row[c] = budget.Fit(row[c]);
                if (budget.Stopped) row.RemoveRange(c + 1, row.Count - c - 1);
            }
            if (!budget.Stopped) continue;
            // A row the step limit stopped at was not read at all.
            bool started = row.Count > 0 && budget.RanOutOfText;
            rows.RemoveRange(started ? r + 1 : r, rows.Count - (started ? r + 1 : r));
        }

        Cancel.ThrowIfRequested();
        bool hasHeader = DetectHeader(rows);
        var columnTypes = InferColumnTypes(rows, hasHeader);

        Cancel.ThrowIfRequested();
        string markdown = BuildMarkdownTable(rows, hasHeader);
        Cancel.ThrowIfRequested();

        var csvMeta = new CsvMetadata
        {
            RowCount = (uint)rowCount,
            ColumnCount = (uint)colCount,
            Delimiter = delimiter != ',' ? delimiter.ToString() : null,
            HasHeader = hasHeader,
            ColumnTypes = columnTypes.Count == 0 ? null : columnTypes,
        };

        var builder = new InternalDocumentBuilder("csv");
        var table = new Table
        {
            Cells = rows,
            Markdown = markdown,
            PageNumber = 1,
            BoundingBox = null,
            Columns = hasHeader && rows.Count > 0 ? new List<string>(rows[0]) : null,
        };

        // The table is pushed as a real element (so every renderer sees a table, not a
        // paragraph) and carries the canonical plain text the plain renderer prefers.
        string contentText = RenderTablePlainCsv(rows);
        Cancel.ThrowIfRequested();
        uint tableElement = builder.PushTable(table, null, null);
        builder.SetText(tableElement, contentText);

        var doc = builder.Build();
        doc.MimeType = mimeType;
        doc.Metadata = new Metadata { Format = FormatMetadata.Csv(csvMeta) };
        budget.Cells.Report(doc.ProcessingWarnings, "csv");
        return doc;
    }

    private static char DetectDelimiter(string text)
    {
        char[] candidates = { ',', '\t', '|', ';' };
        char best = ',';
        int bestScore = 0;
        int end = -1;
        for (int line = 0; line < 10; line++)
        {
            int next = text.IndexOf('\n', end + 1);
            if (next < 0) { end = text.Length; break; }
            end = next;
        }
        string sample = text[..end];

        foreach (var candidate in candidates)
        {
            var rows = ParseCsv(sample, candidate, long.MaxValue, out _, out _);
            if (rows.Count < 2) continue;
            int firstCount = rows[0].Count;
            if (firstCount <= 1) continue;
            int consistent = rows.Count(r => r.Count == firstCount);
            int score = consistent * firstCount;
            if (score > bestScore) { bestScore = score; best = candidate; }
        }
        return best;
    }

    /// <summary>
    /// Split text into rows, dropping the wholly empty ones. Rows are kept until more than
    /// <paramref name="maxFilled"/> filled cells are; <paramref name="rowCount"/> and
    /// <paramref name="colCount"/> describe the whole text regardless.
    /// </summary>
    private static List<List<string>> ParseCsv(
        string text, char delimiter, long maxFilled, out int rowCount, out int colCount)
    {
        var rows = new List<List<string>>();
        int allRows = 0, widest = 0;
        long filled = 0;

        void EndRow(List<string> row)
        {
            int cells = row.Count(f => f.Length > 0);
            if (cells == 0) return;
            allRows++;
            widest = Math.Max(widest, row.Count);
            if (filled > maxFilled) return;
            filled += cells;
            rows.Add(row);
        }

        var currentRow = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < text.Length; i++)
        {
            Cancel.Every(i, 0xFFFF);
            char c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else inQuotes = false;
                }
                else field.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == delimiter) { currentRow.Add(field.ToString()); field.Clear(); }
            else if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                currentRow.Add(field.ToString()); field.Clear();
                EndRow(currentRow);
                currentRow = new List<string>();
            }
            else if (c == '\n')
            {
                currentRow.Add(field.ToString()); field.Clear();
                EndRow(currentRow);
                currentRow = new List<string>();
            }
            else field.Append(c);
        }

        if (field.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(field.ToString());
            EndRow(currentRow);
        }
        rowCount = allRows;
        colCount = widest;
        return rows;
    }

    // Ordered fallback labels, mirroring Rust `decode_csv_bytes_fallback` (encoding_rs).
    private static readonly string[] CsvEncodingLabels =
        { "shift_jis", "windows-31j", "windows-1252", "iso-8859-1", "gb18030", "big5" };

    /// <summary>
    /// Decode raw CSV bytes with encoding detection, porting Rust `decode_csv_bytes`.
    /// UTF-8 fast path first; otherwise try the fallback labels in order and pick the first
    /// that decodes without producing replacement characters (matching encoding_rs's
    /// <c>had_errors == false</c> check). Legacy code pages are enabled by the module
    /// initializer in <see cref="Core.Encodings"/>.
    /// </summary>
    private static string DecodeCsvBytes(ReadOnlySpan<byte> content)
    {
        // Fast path: valid UTF-8.
        try
        {
            var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strict.GetString(content);
        }
        catch (DecoderFallbackException)
        {
            // continue to legacy-charset detection
        }

        byte[] bytes = content.ToArray();

        // First label that decodes cleanly (no U+FFFD replacement) wins.
        foreach (var label in CsvEncodingLabels)
        {
            if (TryDecodeWithoutErrors(label, bytes, out string decoded))
                return decoded;
        }

        // All candidates had errors: decode as Shift-JIS anyway (lossy), matching Rust,
        // then fall back to lossy UTF-8.
        try { return Encoding.GetEncoding("shift_jis").GetString(bytes); }
        catch (ArgumentException) { return Encoding.UTF8.GetString(bytes); }
    }

    /// <summary>
    /// Decode <paramref name="bytes"/> with <paramref name="label"/> using the encoding's
    /// default replacement fallback, returning false when the label is unknown or the decoded
    /// text contains a U+FFFD replacement character (i.e. the encoding had decode errors).
    /// Note: we deliberately do NOT use <see cref="DecoderFallback.ExceptionFallback"/> — .NET's
    /// CP932 flags valid NEC/IBM-extension characters (e.g. 髙, bytes EE E0) as best-fit and
    /// would throw on them, unlike WHATWG shift_jis / encoding_rs which decode them correctly.
    /// </summary>
    private static bool TryDecodeWithoutErrors(string label, byte[] bytes, out string decoded)
    {
        decoded = "";
        Encoding enc;
        try { enc = Encoding.GetEncoding(label); }
        catch (ArgumentException) { return false; }
        string s = enc.GetString(bytes);
        if (s.Contains('�')) return false;
        decoded = s;
        return true;
    }

    /// <summary>
    /// Whether the first row names the columns.
    /// </summary>
    /// <remarks>
    /// A numeric cell anywhere in the first row makes it data: column names are words. An all-text
    /// first row is a header even where the rows under it are also all text — reading
    /// <c>Name,City / Alice,NYC</c> as headerless would render a blank header row over a table
    /// that plainly has one.
    /// </remarks>
    private static bool DetectHeader(List<List<string>> rows)
    {
        if (rows.Count < 2) return false;
        var first = rows[0];
        if (first.Count < 2) return false;
        return !first.Any(IsCsvNumber);
    }

    /// <summary>
    /// Whether a cell is a real number.
    /// </summary>
    /// <remarks>
    /// A float parse also accepts "NaN", "inf" and "infinity", so a header cell or a column of
    /// those words would read as numeric and flip both header and column-type detection.
    /// </remarks>
    private static bool IsCsvNumber(string cell)
    {
        string trimmed = cell.Trim();
        if (trimmed.Length == 0) return false;
        string lower = trimmed.ToLowerInvariant();
        if (lower.Length > 0 && (lower[0] == '+' || lower[0] == '-')) lower = lower[1..];
        if (lower is "nan" or "inf" or "infinity") return false;
        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    private static List<string> InferColumnTypes(List<List<string>> rows, bool hasHeader)
    {
        if (rows.Count == 0) return new();
        int colCount = rows.Max(r => r.Count);
        if (colCount == 0) return new();

        int dataStart = hasHeader ? 1 : 0;
        int scanEnd = Math.Min(rows.Count, dataStart + 20);
        if (dataStart >= scanEnd)
            return Enumerable.Repeat("text", colCount).ToList();

        var datePatterns = new[] { DateIso(), DateUs(), DateEu() };
        var result = new List<string>(colCount);

        for (int col = 0; col < colCount; col++)
        {
            int numeric = 0, date = 0, nonEmpty = 0;
            for (int r = dataStart; r < scanEnd; r++)
            {
                Cancel.Every(r, 0x3FF);
                string cell = col < rows[r].Count ? rows[r][col].Trim() : "";
                if (cell.Length == 0) continue;
                nonEmpty++;
                if (double.TryParse(cell, NumberStyles.Any, CultureInfo.InvariantCulture, out _)) numeric++;
                else if (datePatterns.Any(re => re.IsMatch(cell))) date++;
            }

            if (nonEmpty == 0) result.Add("text");
            else if (numeric * 2 >= nonEmpty) result.Add("numeric");
            else if (date * 2 >= nonEmpty) result.Add("date");
            else result.Add("text");
        }
        return result;
    }

    /// <summary>
    /// Render rows as canonical space-separated plain text for <c>result.Content</c>.
    /// Matches <see cref="Rendering.RenderCommon.RenderTablePlain"/> except that rows where every
    /// cell is empty after trimming are omitted entirely, rather than surviving as a blank-looking
    /// line of bare separators. The Markdown table and <c>result.Tables</c> keep such rows, since
    /// they still convey real structure there. (Rust `extractors/csv.rs::render_plain_text`.)
    /// </summary>
    private static string RenderTablePlainCsv(List<List<string>> cells)
    {
        var sb = new StringBuilder();
        int rowCounter = 0;
        foreach (var row in cells)
        {
            Cancel.Every(rowCounter++, 0x3FF);
            if (row.All(c => c.Trim().Length == 0)) continue;
            sb.Append(string.Join(" ", row));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string BuildMarkdownTable(List<List<string>> rows, bool hasHeader)
    {
        if (rows.Count == 0) return "";
        int colCount = rows.Max(r => r.Count);
        if (colCount == 0) return "";

        var md = new StringBuilder();
        if (!hasHeader)
        {
            md.Append('|');
            for (int j = 0; j < colCount; j++) md.Append("  |");
            md.Append('\n');
            md.Append('|');
            for (int j = 0; j < colCount; j++) md.Append(" --- |");
            md.Append('\n');
        }

        for (int i = 0; i < rows.Count; i++)
        {
            Cancel.Every(i, 0x3FF);
            md.Append('|');
            for (int j = 0; j < colCount; j++)
            {
                string cell = j < rows[i].Count ? rows[i][j].Trim() : "";
                md.Append(' ').Append(cell).Append(" |");
            }
            md.Append('\n');
            if (hasHeader && i == 0)
            {
                md.Append('|');
                for (int j = 0; j < colCount; j++) md.Append(" --- |");
                md.Append('\n');
            }
        }
        return md.ToString();
    }
}
