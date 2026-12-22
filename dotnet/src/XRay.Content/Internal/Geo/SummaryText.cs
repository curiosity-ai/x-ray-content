using System.Globalization;
using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Geo;

/// <summary>What the extractors that summarise a geographic or CAD file share.</summary>
internal static class SummaryText
{
    private static readonly JsonSerializerOptions JsonOptions = new() { Converters = { new SerdeDoubleConverter() } };

    /// <summary>The text trimmed and cut to <paramref name="maxBytes"/> of UTF-8 at a character boundary.</summary>
    public static string Clip(string text, int maxBytes = 1024) => Cut(text.Trim(), maxBytes);

    /// <summary>The text cut to <paramref name="maxBytes"/> of UTF-8 at a character boundary.</summary>
    public static string Cut(string text, int maxBytes)
    {
        if (text.Length <= maxBytes / 3) return text;
        int bytes = 0, at = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > maxBytes) return text[..at];
            at += rune.Utf16SequenceLength;
        }
        return text;
    }

    /// <summary>
    /// A number with a fixed count of decimals. A value exactly half-way between two rounds to the even one, as
    /// upstream's formatter does.
    /// </summary>
    public static string Fixed(double value, int decimals)
    {
        double power = Math.Pow(10, decimals), scaled = value * power;
        if (Math.Abs(scaled) < 1e15 && Math.Abs(scaled - Math.Truncate(scaled)) == 0.5 && Math.FusedMultiplyAdd(value, power, -scaled) == 0)
            value = Math.Round(scaled, MidpointRounding.ToEven) / power;
        return value.ToString("F" + decimals, CultureInfo.InvariantCulture);
    }

    /// <summary>A finite number, or null.</summary>
    public static double? Number(string? text) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value)
            ? value : null;

    /// <summary>A table of names and how often each occurs.</summary>
    public static void PushCounts<TKey>(
        InternalDocumentBuilder builder, string heading, string nameLabel, string countLabel, IEnumerable<KeyValuePair<TKey, int>> counts)
    {
        var rows = new List<List<string>> { new() { nameLabel, countLabel } };
        foreach (var (name, count) in counts) rows.Add([name!.ToString()!, count.ToString(CultureInfo.InvariantCulture)]);
        if (rows.Count == 1) return;
        builder.PushHeading(2, heading, null, null);
        builder.PushTableFromCells(rows, null, null);
    }

    /// <summary>JSON has no infinities.</summary>
    public static double? Finite(double value) => double.IsFinite(value) ? value : null;

    /// <summary>A value of <see cref="Metadata.Additional"/>; a whole number that is a coordinate keeps its <c>.0</c>.</summary>
    public static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, JsonOptions);

    /// <summary>"Only the first … are listed", when some are not.</summary>
    public static void WarnTruncated(InternalDocumentBuilder builder, string source, string kind, long total, long limit)
    {
        if (total > limit) Warn(builder, source, $"Only the first {limit} of {total} {kind} are listed");
    }

    public static void Warn(InternalDocumentBuilder builder, string source, string message) =>
        builder.AddWarning(new ProcessingWarning { Source = source, Message = message });

    /// <summary>A table with its header, or as much of it as the document's cell budget still allows.</summary>
    public static void PushTable(InternalDocumentBuilder builder, SecurityBudget budget, List<List<string>> rows)
    {
        rows = budget.Cells.Fit(rows, $"table {builder.TableCount + 1}");
        if (rows.Count > 0) builder.PushTableFromCells(rows, null, null);
        budget.Cells.Report(builder.Warnings, "xml");
    }

    /// <summary>The text nodes of the file after its summary, so nothing in it is lost.</summary>
    public static void PushFullText(InternalDocumentBuilder builder, InternalDocument text)
    {
        if (text.Elements.Count > 0) builder.PushHeading(2, "Full text", null, null);
        builder.AppendDocument(text);
        foreach (var warning in text.ProcessingWarnings) builder.AddWarning(warning);
    }
}
