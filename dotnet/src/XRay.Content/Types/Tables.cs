using System.Text.Json.Serialization;

namespace XRay.Content.Types;

/// <summary>
/// A structured table. `cells` is always serialized (even when empty).
/// </summary>
/// <remarks>
/// Whether the first row of <see cref="Cells"/> is a header is <em>declared</em>, never guessed
/// (upstream <c>types/tables.rs</c>): <see cref="Columns"/> names the header labels the source
/// marked, and <see cref="HasHeader"/> is false where the source proved there is no header row. See
/// <see cref="HasHeaderRow"/>.
/// </remarks>
public sealed class Table
{
    public List<List<string>> Cells { get; set; } = new();
    public string Markdown { get; set; } = "";
    public uint PageNumber { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BoundingBox? BoundingBox { get; set; }

    /// <summary>Column labels the source declares for this fragment. They usually repeat the first
    /// row of <see cref="Cells"/>; for a fragment whose header row sits elsewhere they do not.
    /// <c>null</c> when the source declares no column headers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Columns { get; set; }

    /// <summary>Stable identifier shared by every <c>tables[]</c> entry representing a fragment
    /// of the same physical table. Assigned deterministically in document order; <c>null</c>
    /// when the extractor did not assign one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TableId { get; set; }

    /// <summary>
    /// Whether the first row of <see cref="Cells"/> can be a header row. False when the extractor
    /// proved the table has none: Markdown then writes an empty header row and no cell is marked as a
    /// header. True does not by itself declare a header; <see cref="Columns"/> does. In JSON the
    /// member is <c>has_header</c>, written only when false.
    /// </summary>
    [JsonIgnore]
    public bool HasHeader { get; set; } = true;

    [JsonInclude, JsonPropertyName("has_header"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal bool? HasHeaderJson
    {
        get => HasHeader ? null : false;
        set => HasHeader = value ?? true;
    }

    /// <summary>
    /// Inline equations, superscripts, subscripts, underlines and strikethroughs of single cells, for
    /// the cells that have one, ordered by row and column. <see cref="Cells"/> keeps the plain text;
    /// the offsets are UTF-8 byte offsets into it. <c>null</c> when no cell has one.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<TableCellAnnotation>? CellAnnotations { get; set; }

    /// <summary>Paragraph styles carried by single cells, for the cells that have one: a heading
    /// written inside a banner row, say. <c>null</c> when no cell has one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<TableCellStyle>? CellStyles { get; set; }

    /// <summary>
    /// Whether the first row of <see cref="Cells"/> is a declared header row:
    /// <see cref="HasHeader"/> does not rule one out and <see cref="Columns"/> names exactly that row.
    /// </summary>
    [JsonIgnore]
    public bool HasHeaderRow
    {
        get
        {
            if (!HasHeader || Columns is not { Count: > 0 } columns || Cells.Count == 0) return false;

            var first = Cells[0];
            if (first.Count != columns.Count) return false;

            bool anyLabel = false;
            for (int i = 0; i < first.Count; i++)
            {
                var label = columns[i].AsSpan().Trim();
                if (!first[i].AsSpan().Trim().SequenceEqual(label)) return false;
                anyLabel |= label.Length > 0;
            }
            return anyLabel;
        }
    }

    /// <summary>
    /// The source's own grid, with merged cells and per-cell header roles, for a format that records
    /// one. Renderers use it only while it still describes <see cref="Cells"/>
    /// (<see cref="RetainedGridOccupancy"/>), so a producer sets it and need not keep it in step.
    /// </summary>
    [JsonIgnore]
    internal TableGrid? RetainedGrid { get; set; }

    /// <summary>Whether drawn rules made this a table.</summary>
    [JsonIgnore]
    internal bool IsRuled { get; set; }

    /// <summary>Whether the table already holds its logical rows, so that joining it with a neighbour would lose them.</summary>
    [JsonIgnore]
    internal bool IsComplete { get; set; }

    /// <summary>The words a PDF table was read from, until the page's own text has been checked against them.</summary>
    [JsonIgnore]
    internal List<Internal.Pdf.PdfTableSources.Run>? SourceRuns { get; set; }

    /// <summary>What the page's own text holds of cells that were read differently from it; kept as long as <see cref="SourceRuns"/>.</summary>
    [JsonIgnore]
    internal Internal.Pdf.PdfTableSources.Reread? SourceReread { get; set; }

    /// <summary>
    /// Whether the line breaks inside the cells are breaks the source asked for, which renderers keep
    /// as <c>&lt;br&gt;</c> instead of folding them into a space.
    /// </summary>
    [JsonIgnore]
    internal bool HardLineBreaks { get; set; }

    /// <summary>
    /// The slots <see cref="RetainedGrid"/> covers, or <c>null</c> when there is no grid or it does
    /// not describe <see cref="Cells"/>: other dimensions, a span past the edge, overlapping cells or
    /// a text that differs. Port of <c>validated_table_grid_occupancy</c>
    /// (<c>extraction/derive/mod.rs</c>).
    /// </summary>
    internal bool[,]? RetainedGridOccupancy()
    {
        if (RetainedGrid is not { Rows: > 0, Cols: > 0 } grid || grid.Rows != Cells.Count) return null;

        int nonEmptyCells = 0;
        foreach (var row in Cells)
        {
            if (row.Count != grid.Cols) return null;
            foreach (var text in row) if (text.Length > 0) nonEmptyCells++;
        }

        var occupied = new bool[grid.Rows, grid.Cols];
        int nonEmptyAnchors = 0;
        foreach (var cell in grid.Cells)
        {
            ulong rowEnd = (ulong)cell.Row + cell.RowSpan, colEnd = (ulong)cell.Col + cell.ColSpan;
            if (cell.RowSpan == 0 || cell.ColSpan == 0 || rowEnd > grid.Rows || colEnd > grid.Cols) return null;
            if (Cells[(int)cell.Row][(int)cell.Col] != cell.Content) return null;
            if (cell.Content.Length > 0) nonEmptyAnchors++;

            for (int r = (int)cell.Row; r < (int)rowEnd; r++)
            {
                for (int c = (int)cell.Col; c < (int)colEnd; c++)
                {
                    bool anchor = r == cell.Row && c == cell.Col;
                    if (occupied[r, c] || (!anchor && Cells[r][c].Length > 0)) return null;
                    occupied[r, c] = true;
                }
            }
        }
        return nonEmptyAnchors == nonEmptyCells ? occupied : null;
    }
}

/// <summary>An inline annotation of one table cell's text. See <see cref="Table.CellAnnotations"/>.</summary>
public sealed class TableCellAnnotation
{
    /// <summary>Zero-based row of the cell.</summary>
    public uint Row { get; set; }

    /// <summary>Zero-based column of the cell.</summary>
    public uint Col { get; set; }

    /// <summary>The annotated UTF-8 byte range of the cell's text, and its kind.</summary>
    public TextAnnotation Annotation { get; set; } = new();
}

/// <summary>The paragraph style of one table cell. See <see cref="Table.CellStyles"/>.</summary>
public sealed class TableCellStyle
{
    /// <summary>Zero-based row of the cell.</summary>
    public uint Row { get; set; }

    /// <summary>Zero-based column of the cell.</summary>
    public uint Col { get; set; }

    /// <summary>Outline level 1 to 6 when the style is a heading.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte? HeadingLevel { get; set; }

    /// <summary>Readable style name, such as <c>heading 2</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StyleName { get; set; }
}

/// <summary>Future/unused per-cell table extension point (mirrors Rust `TableCell`).</summary>
public sealed class TableCell
{
    public string Content { get; set; } = "";
    public uint RowSpan { get; set; } = 1;
    public uint ColSpan { get; set; } = 1;
    public bool IsHeader { get; set; }
}
