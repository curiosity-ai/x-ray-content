using XRay.Content.Core;
using System.Text;
using XRay.Content.Internal.Tables;

namespace XRay.Content.Internal.Excel;

/// <summary>
/// A sheet's formulas as the <c>cell=formula</c> list upstream keeps in the workbook's metadata.
/// </summary>
/// <remarks>
/// A cell reference here is relative to the top-left of the cells that carry formulas, not to the
/// sheet: a lone formula anywhere is reported as <c>A1</c>. That is what the reference
/// implementation's formula range gives, and the entries summarise what the sheet computes rather
/// than map where. The origin therefore depends on every formula, the entries only on the first few.
/// </remarks>
internal sealed class FormulaSummary
{
    /// <summary>Entries one sheet contributes to workbook metadata before it is truncated.</summary>
    internal const int MaxEntries = 200;

    private readonly List<PlacedCell> _entries = new();
    private int _firstRow = int.MaxValue, _firstCol = int.MaxValue;

    /// <summary>Whether another formula's text would still be listed.</summary>
    public bool WantsText => _entries.Count < MaxEntries;

    /// <summary>
    /// Record a formula cell. A formula with no text of its own (a shared formula defined in
    /// another cell) is not listed and still counts towards the origin.
    /// </summary>
    /// <param name="text">Null for a formula that was not decoded because <see cref="WantsText"/> is false.</param>
    public void Add(int row, int col, string? text)
    {
        _firstRow = Math.Min(_firstRow, row);
        _firstCol = Math.Min(_firstCol, col);
        if (text is "") return;
        if (WantsText) _entries.Add(new PlacedCell(row, col, text ?? ""));
        else
            LimitWarnings.Note("max_formulas", "excel",
                $"Only the first {MaxEntries} formulas of a sheet are listed in the metadata. The values of all cells were "
                + "extracted.");
    }

    /// <summary>The list, or null when the sheet has no formula with text.</summary>
    public string? Describe() => _entries.Count == 0
        ? null
        : string.Join("; ", _entries.Select(e =>
            $"{CellReference.Format(e.Row - _firstRow, e.Col - _firstCol)}={e.Text}"));
}

/// <summary>Links a sheet's cells carry, whichever container they came from.</summary>
internal static class SheetLinks
{
    /// <summary>
    /// The <c>cell=target</c> list upstream keeps in the workbook's metadata, or null.
    /// </summary>
    public static string? Describe(IReadOnlyList<SheetLink> links)
    {
        var onCells = links.Where(l => l.Cell is not null).Take(FormulaSummary.MaxEntries).ToList();
        return onCells.Count == 0
            ? null
            : string.Join("; ", onCells.Select(l => $"{l.Cell}={(l.Internal ? l.Url[1..] : l.Url)}"));
    }

    /// <summary>
    /// The address a <c>HYPERLINK("address", "text")</c> formula opens. Null when the formula is
    /// something else, or when the address is computed rather than written out.
    /// </summary>
    public static string? FromFormula(string formula)
    {
        var rest = formula.AsSpan().TrimStart().TrimStart('=').TrimStart();
        if (!rest.StartsWith("HYPERLINK", StringComparison.OrdinalIgnoreCase)) return null;
        rest = rest["HYPERLINK".Length..].TrimStart();
        if (rest.Length == 0 || rest[0] != '(') return null;
        rest = rest[1..].TrimStart();
        if (rest.Length == 0 || rest[0] != '"') return null;

        var url = new StringBuilder();
        int i = 1;
        for (; i < rest.Length; i++)
        {
            if (rest[i] != '"') { url.Append(rest[i]); continue; }
            if (i + 1 < rest.Length && rest[i + 1] == '"') { url.Append('"'); i++; continue; }
            break;
        }
        if (i >= rest.Length) return null;
        // `"http://host/" & A1` is an address this cannot finish.
        var after = rest[(i + 1)..].TrimStart();
        if (after.Length > 0 && after[0] is not (',' or ')' or ';')) return null;
        string address = url.ToString().Trim();
        return address.Length == 0 ? null : address;
    }

    /// <summary>Build a link from its address: one that starts with <c>#</c> stays in the workbook.</summary>
    public static SheetLink Create(string url, string? label, string? cell) =>
        new(url, label, cell, url.StartsWith('#'));
}

/// <summary>Excel's error values, by the number the binary formats store them as.</summary>
internal static class ExcelError
{
    /// <summary>BErr [MS-XLS 2.5.10]; an unknown number is shown as such.</summary>
    public static string Text(int code) => code switch
    {
        0x00 => "#NULL!",
        0x07 => "#DIV/0!",
        0x0F => "#VALUE!",
        0x17 => "#REF!",
        0x1D => "#NAME?",
        0x24 => "#NUM!",
        0x2A => "#N/A",
        0x2B => "#GETTING_DATA",
        _ => $"#ERR: {code}",
    };
}
