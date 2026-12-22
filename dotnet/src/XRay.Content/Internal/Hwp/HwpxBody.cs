using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.Tables;
using XRay.Content.Types;

namespace XRay.Content.Internal.Hwp;

/// <summary>
/// Reads the section parts of an HWPX package into the document: paragraphs with the number they show,
/// notes, equations, pictures, tables with their merged cells and the tables nested in them, text boxes,
/// captions, headers and footers. Ports <c>extractors/hwpx.rs</c> and the section reader it uses, the MIT-licensed
/// <c>unhwp</c> crate (<c>hwpx/section.rs</c>).
/// </summary>
internal sealed class HwpxBody(
    ZipArchive archive, InternalDocumentBuilder builder, HwpxStyles styles, SecurityLimits limits, long maxMember)
{
    private const string WarningSource = "hwpx";
    private const string PictureFolder = "BinData/";
    private const int MaxNesting = 64;
    /// <summary>The grid positions one table is laid out on.</summary>
    private const long MaxGridCells = 100_000;

    private readonly Dictionary<string, List<ZipArchiveEntry>> _pictures = archive.Entries
        .Where(e => e.FullName.StartsWith(PictureFolder, StringComparison.Ordinal) && e.Name.Length > 0)
        .GroupBy(e => Path.GetFileNameWithoutExtension(e.Name), StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

    private readonly Dictionary<ZipArchiveEntry, byte[]?> _pictureData = new();
    private readonly List<(ContentLayer Layer, List<string> Paragraphs)> _furniture = new();
    private readonly TablePadding _padding = new();
    private uint _notes;
    private uint _images;

    /// <summary>What a paragraph holds beside its text, which follows it: tables and the paragraphs of text boxes.</summary>
    private sealed class Anchored
    {
        public readonly List<string> Pictures = new();
        public readonly List<XElement> Blocks = new();
    }

    private sealed record Cell(string Text, int ColSpan, int RowSpan);

    public void ReadSection(XElement section)
    {
        foreach (var child in section.Elements()) Block(child, 0);

        foreach (var area in Outermost(section, e => e.Name.LocalName is "header" or "footer"))
        {
            var paragraphs = Paragraphs(area).Select(p => OwnText(p).Trim()).Where(t => t.Length > 0).ToList();
            if (paragraphs.Count > 0)
                _furniture.Add((area.Name.LocalName == "header" ? ContentLayer.Header : ContentLayer.Footer, paragraphs));
        }
    }

    /// <summary>Headers and footers follow the body, each distinct one once: a section repeats what the one before has.</summary>
    public void Finish()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (layer, paragraphs) in _furniture)
        {
            if (!seen.Add(layer + "\0" + string.Join('\0', paragraphs))) continue;
            foreach (string text in paragraphs) builder.SetLayer(builder.PushParagraph(text, new(), null, null), layer);
        }
    }

    private void Block(XElement element, int depth)
    {
        switch (element.Name.LocalName)
        {
            case "p": Paragraph(element, depth); break;
            case "tbl": Table(element, depth); break;
            // The paragraphs of a text box or of a caption.
            case "drawText" or "caption" when depth < MaxNesting:
                foreach (var p in Paragraphs(element)) Paragraph(p, depth + 1);
                break;
        }
    }

    private void Paragraph(XElement p, int depth)
    {
        Cancel.ThrowIfRequested();
        var anchored = new Anchored();
        var (heading, text) = Text(p, anchored);
        if (text.Length > 0)
        {
            if (heading > 0) builder.PushHeading(heading, text, null, null);
            else builder.PushParagraph(text, new(), null, null);
        }
        foreach (string id in anchored.Pictures) Picture(id);
        // An equation is an object of its own, wherever in the paragraph it sits. A text box's paragraphs are
        // inside this one, so only the outermost paragraph looks for them.
        if (depth == 0)
        {
            foreach (var equation in Outermost(p, IsEquation))
            {
                string script = string.Concat(equation.Descendants().Where(e => e.Name.LocalName == "script").Select(e => e.Value));
                string latex = HwpEquation.ToLatex(script.Trim());
                if (latex.Length > 0) builder.PushFormula(latex, null, null);
            }
        }
        foreach (var block in anchored.Blocks) Block(block, depth);
    }

    // ── paragraph text ────────────────────────────────────────────────────────

    private (byte Heading, string Text) Text(XElement p, Anchored anchored)
    {
        // Counted when the paragraph starts, so that one anchored in it is counted after it.
        var (heading, label) = styles.Next(HwpxStyles.UInt(p, "paraPrIDRef"), HwpxStyles.UInt(p, "styleIDRef"));
        var sb = new StringBuilder();
        bool afterEquation = false;
        foreach (var child in p.Elements())
        {
            if (child.Name.LocalName == "run") Run(child, sb, anchored, false, ref afterEquation);
            else if (child.Name.LocalName == "ctrl") Control(child, sb, anchored, true);
        }
        string text = sb.ToString().Trim();
        return (heading, label is not null && text.Length > 0 ? $"{label} {text}" : text);
    }

    private void Run(XElement node, StringBuilder sb, Anchored anchored, bool inPicture, ref bool afterEquation)
    {
        foreach (var child in node.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "secPr":
                    if (HwpxStyles.UInt(child, "outlineShapeIDRef") is { } definition) styles.OutlineDefinition = definition;
                    break;
                case "t":
                    int start = sb.Length;
                    AppendText(child, sb);
                    // The equation left the text, so the spaces around it would meet.
                    if (afterEquation && start > 0 && char.IsWhiteSpace(sb[start - 1]))
                    {
                        int end = start;
                        while (end < sb.Length && char.IsWhiteSpace(sb[end])) end++;
                        sb.Remove(start, end - start);
                    }
                    if (sb.Length > start) afterEquation = false;
                    break;
                case "tab": sb.Append(' '); break;
                case "lineBreak": sb.Append('\n'); break;
                case "ctrl": Control(child, sb, anchored, false); break;
                case "tbl" or "drawText" or "caption": anchored.Blocks.Add(child); break;
                case "equation" or "eqEdit": afterEquation = true; break;
                case "img" when inPicture:
                    if (child.Attribute("binaryItemIDRef")?.Value is { } id) anchored.Pictures.Add(id);
                    break;
                default: Run(child, sb, anchored, inPicture || child.Name.LocalName == "pic", ref afterEquation); break;
            }
        }
    }

    private static void AppendText(XElement t, StringBuilder sb)
    {
        foreach (var node in t.Nodes())
        {
            if (node is XText text) sb.Append(text.Value);
            else if (node is XElement element)
            {
                switch (element.Name.LocalName)
                {
                    case "tab" or "nbSpace" or "fwSpace": sb.Append(' '); break;
                    case "lineBreak": sb.Append('\n'); break;
                    default: AppendText(element, sb); break;
                }
            }
        }
    }

    /// <summary>
    /// A control: notes go into the text where they are referenced. A control of the paragraph itself may hold a
    /// picture or a table of the body too; what else one inside a run holds belongs to it.
    /// </summary>
    private void Control(XElement ctrl, StringBuilder sb, Anchored anchored, bool ofParagraph)
    {
        foreach (var child in ctrl.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "footNote" or "endNote" or "fn" or "footnote" or "en" or "endnote":
                    string note = string.Join(' ', Paragraphs(child).Select(p => OwnText(p).Trim()).Where(t => t.Length > 0));
                    if (note.Length == 0) break;
                    _notes++;
                    sb.Append(CultureInfo.InvariantCulture, $"[^{_notes}]");
                    builder.SetLayer(builder.PushFootnoteDefinition(note, $"hwpx-fn{_notes}", null), ContentLayer.Footnote);
                    break;
                case "tbl" when ofParagraph: anchored.Blocks.Add(child); break;
                case "pic" when ofParagraph:
                    foreach (var image in child.Descendants().Where(e => e.Name.LocalName == "img"))
                        if (image.Attribute("binaryItemIDRef")?.Value is { } id) anchored.Pictures.Add(id);
                    break;
            }
        }
    }

    // ── tables ────────────────────────────────────────────────────────────────

    /// <summary>The table, then the tables nested in its cells; its caption before it when it is set above or beside it.</summary>
    private void Table(XElement tbl, int depth)
    {
        if (depth >= MaxNesting) return;
        var caption = tbl.Elements().FirstOrDefault(e => e.Name.LocalName == "caption");
        bool captionFirst = caption?.Attribute("side")?.Value is "TOP" or "LEFT";
        if (caption is not null && captionFirst) Block(caption, depth + 1);

        var nested = new List<XElement>();
        var rows = tbl.Elements().Where(e => e.Name.LocalName == "tr")
            .Select(tr => tr.Elements().Where(e => e.Name.LocalName == "tc").Select(tc => ReadCell(tc, nested)).ToList()).ToList();
        if (rows.Count > 0)
        {
            var cells = Grid(rows);
            // The format has no mark for a header row that its writers set reliably, and upstream takes the first.
            builder.PushTableFromCells(cells, cells[0], null, null);
        }
        foreach (var inner in nested) Table(inner, depth + 1);
        if (caption is not null && !captionFirst) Block(caption, depth + 1);
    }

    private Cell ReadCell(XElement tc, List<XElement> nested)
    {
        Cancel.ThrowIfRequested();
        var lines = new List<string>();
        bool hasPicture = false;
        var pending = new Stack<XElement>(Paragraphs(tc).Reverse());
        while (pending.TryPop(out var p))
        {
            var anchored = new Anchored();
            lines.Add(Text(p, anchored).Text);
            hasPicture |= anchored.Pictures.Count > 0;
            // The paragraphs of a text box follow the one that anchors them; a table is a table of its own.
            nested.AddRange(anchored.Blocks.Where(b => b.Name.LocalName == "tbl"));
            foreach (var inner in anchored.Blocks.Where(b => b.Name.LocalName != "tbl").SelectMany(Paragraphs).Reverse()) pending.Push(inner);
        }
        if (hasPicture) Warn("A table cell contains an image; images inside table cells are not extracted and were omitted from the output");

        var span = tc.Elements().FirstOrDefault(e => e.Name.LocalName == "cellSpan");
        return new(string.Join('\n', lines).Trim('\n'), Span(span, "colSpan", GridFlatten.MaxColSpan), Span(span, "rowSpan", GridFlatten.MaxRowSpan));
    }

    private static int Span(XElement? span, string name, int max) =>
        span is null ? 1 : (int)Math.Clamp(HwpxStyles.UInt(span, name) ?? 1, 1, (uint)max);

    /// <summary>
    /// The cells on the table's grid. A merge is stated once, on the cell that owns it, so a cell's place in its
    /// row is not its column once a merge from a row above sits to its left. A table that could be larger than
    /// the limit, judged before it is laid out, keeps its cells in row order.
    /// </summary>
    private List<List<string>> Grid(List<List<Cell>> rows)
    {
        long widest = 0, spanningDown = 0;
        foreach (var row in rows)
        {
            widest = Math.Max(widest, row.Sum(c => (long)c.ColSpan));
            spanningDown += row.Where(c => c.RowSpan > 1).Sum(c => (long)c.ColSpan);
        }
        long width = widest + spanningDown, maxCells = Math.Min(MaxGridCells, limits.MaxTableCells);
        if (rows.Count * width > maxCells || !_padding.TryTake(rows.Count * width - rows.Sum(r => (long)r.Count)))
        {
            Warn($"A table of {rows.Count} rows and up to {width} columns exceeds the {maxCells}-cell grid limit; "
                + "its cells were kept in row order without their merged-cell positions");
            return rows.ConvertAll(row => row.ConvertAll(c => c.Text));
        }
        return GridFlatten.FlattenSpannedRows(rows, c => c.ColSpan, c => c.RowSpan, c => c.Text);
    }

    // ── pictures ──────────────────────────────────────────────────────────────

    /// <summary>A picture names its file under BinData, with or without the extension.</summary>
    private void Picture(string id)
    {
        if (!_pictures.TryGetValue(id, out var found)
            && _pictures.TryGetValue(Path.GetFileNameWithoutExtension(id), out found))
            found = found.Where(e => e.Name == id).ToList();

        if (found is not { Count: > 0 })
        {
            Warn($"Image reference '{id}' has no corresponding entry in the document's resources; the image could not be extracted");
            return;
        }
        if (found.Count > 1)
        {
            Warn($"Image reference '{id}' matches multiple resource filenames by stem; image extraction is ambiguous and was skipped");
            return;
        }

        var entry = found[0];
        if (!_pictureData.TryGetValue(entry, out byte[]? data))
        {
            try { data = ZipBombValidator.ReadBounded(entry, maxMember); }
            catch (Exception e) when (e is InvalidDataException or SecurityException && Cancel.NotCancelling)
            {
                Warn($"Image '{entry.FullName}' could not be read: {e.Message}");
            }
            _pictureData[entry] = data;
        }
        if (data is null) return;
        builder.PushImage(null, new ExtractedImage
        {
            Data = data,
            Format = Path.GetExtension(entry.Name).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "jpeg",
                ".tif" or ".tiff" => "tiff",
                ".png" or ".gif" or ".bmp" or ".webp" or ".svg" or ".wmf" or ".emf" => Path.GetExtension(entry.Name)[1..].ToLowerInvariant(),
                _ => "bin",
            },
            ImageIndex = _images++,
        }, null, null);
    }

    // ── walking ───────────────────────────────────────────────────────────────

    private static bool IsEquation(XElement e) => e.Name.LocalName is "equation" or "eqEdit";

    /// <summary>The paragraphs of an element that holds a list of them, not those inside another paragraph.</summary>
    private static IEnumerable<XElement> Paragraphs(XElement element) => Outermost(element, e => e.Name.LocalName == "p");

    /// <summary>All text under a paragraph, a nested paragraph's set off by a space.</summary>
    private static string OwnText(XElement paragraph)
    {
        var sb = new StringBuilder();
        foreach (var element in paragraph.Descendants())
        {
            if (element.Name.LocalName == "t") AppendText(element, sb);
            else if (element.Name.LocalName == "p" && sb.Length > 0 && !char.IsWhiteSpace(sb[^1])) sb.Append(' ');
            else if (element.Name.LocalName == "tab" && element.Parent?.Name.LocalName != "t") sb.Append(' ');
        }
        return sb.ToString();
    }

    private static IEnumerable<XElement> Outermost(XElement root, Func<XElement, bool> matches)
    {
        var pending = new Stack<IEnumerator<XElement>>();
        pending.Push(root.Elements().GetEnumerator());
        while (pending.Count > 0)
        {
            if (!pending.Peek().MoveNext()) { pending.Pop().Dispose(); continue; }
            var element = pending.Peek().Current;
            if (matches(element)) yield return element;
            else pending.Push(element.Elements().GetEnumerator());
        }
    }

    private void Warn(string message) => builder.AddWarning(new ProcessingWarning { Source = WarningSource, Message = message });
}
