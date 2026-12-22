using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;

namespace XRay.Content.Internal.Html;

/// <summary>What a structure node holds.</summary>
internal enum StructureKind
{
    /// <summary>A heading and everything under it until a heading of equal or higher rank.</summary>
    Group,
    Heading,
    Paragraph,
    List,
    ListItem,
    Table,
    Image,
    Code,
}

/// <summary>One node of a document structure, in a flat array with index-based links.</summary>
internal sealed class StructureNode
{
    public StructureKind Kind;

    /// <summary>Heading, paragraph or list-item text without its markup, or the text of a code block.</summary>
    public string Text = "";

    /// <summary>The inline markup of <see cref="Text"/>, over UTF-8 byte ranges.</summary>
    public List<TextAnnotation> Annotations = new();

    public byte Level;                    // Heading
    public string? Label;                 // Group
    public bool Ordered;                  // List
    public string? Language;              // Code
    public string? Src;                   // Image
    public string? Description;           // Image
    public HtmlTable? Table;              // Table

    public int Parent = -1;
    public List<int> Children = new();
}

/// <summary>A table as the source marks it up: the dense cells, and the grid with spans and
/// <c>&lt;th&gt;</c> roles they were laid out from.</summary>
internal sealed record HtmlTable(List<List<string>> Cells, TableGrid Grid, List<TableCellAnnotation> Scripts)
{
    /// <summary>
    /// Pushes the table, with the superscripts and subscripts of its cells, or as much of it as the table-cell
    /// limit still allows. The grid and the marks describe the whole table, so a cut one goes without them.
    /// </summary>
    public void Push(InternalDocumentBuilder builder, SecurityBudget budget)
    {
        var cells = budget.Cells.Fit(Cells, $"table {builder.TableCount + 1}");
        if (cells.Count == 0) return;
        if (!ReferenceEquals(cells, Cells))
        {
            builder.PushTableFromCells(cells, null, null);
            return;
        }
        builder.PushTableFromGrid(Cells, Grid, null, null);
        if (Scripts.Count > 0) builder.AnnotateLastTable(Scripts);
    }
}

/// <summary>
/// Builds a document structure during the converter's DOM walk.
/// </summary>
/// <remarks>
/// Ports html-to-markdown's <c>StructureCollector</c> (<c>types/structure_collector.rs</c>): the walk reports the
/// text it reads to the open captures, one per heading, paragraph, list item or cell, with the inline elements around
/// it as annotations. A node so carries what a reader sees and where it is bold or linked, not the Markdown the block
/// was written as.
/// </remarks>
internal sealed class HtmlStructureCollector
{
    /// <summary>What the page says about itself, recorded by the same walk.</summary>
    internal HtmlMeta.Collector Meta { get; } = new();

    internal XRay.Content.Types.HtmlMetadata Metadata => Meta.Metadata;

    internal enum CaptureKind { Heading, Paragraph, ListItem }

    /// <summary>The text of a block being read.</summary>
    internal sealed class Capture(CaptureKind kind)
    {
        public readonly CaptureKind Kind = kind;
        public readonly StringBuilder Text = new();
        public readonly List<TextAnnotation> Annotations = new();
        public readonly List<(int Token, int Start, AnnotationKind Kind)> Open = new();
        public int Bytes;
        public bool Suspended, AfterHeadingBreak;

        /// <summary>A block ended here: a space goes before the next text that does not begin with one.</summary>
        public bool OwesSpace;

        public void Append(ReadOnlySpan<char> text)
        {
            if (OwesSpace && text.Length > 0)
            {
                OwesSpace = false;
                if (!char.IsWhiteSpace(text[0]))
                {
                    for (int i = Open.Count - 1; i >= 0 && Open[i].Start == Bytes; i--) Open[i] = Open[i] with { Start = Bytes + 1 };
                    Text.Append(' ');
                    Bytes++;
                }
            }
            Text.Append(text);
            Bytes += Encoding.UTF8.GetByteCount(text);
            if (text.Length > 0) AfterHeadingBreak = false;
        }

        public void Close(int token)
        {
            int at = Open.FindLastIndex(o => o.Token == token);
            if (at < 0) return;
            var (_, start, kind) = Open[at];
            Open.RemoveAt(at);
            if (start < Bytes) Annotations.Add(new TextAnnotation { Start = (uint)start, End = (uint)Bytes, Kind = kind });
        }
    }

    private readonly List<StructureNode> _nodes = new();

    /// <summary>Open heading groups: (level, node index).</summary>
    private readonly List<(byte Level, int Index)> _sections = new();

    /// <summary>Open list containers, innermost last.</summary>
    private readonly List<int> _lists = new();

    /// <summary>Open tables, innermost last; -1 for one that is not reported.</summary>
    private readonly List<int> _tables = new();

    private readonly List<Capture> _captures = new();
    private readonly List<(int Token, AnnotationKind Kind)> _elements = new();
    private Capture? _loose;
    private int _nextToken;

    public IReadOnlyList<StructureNode> Nodes => _nodes;

    /// <summary>Whether the page nested deeper than the conversion follows, so that its structure was flattened.</summary>
    public bool DepthLimitReached { get; set; }

    // ── text ─────────────────────────────────────────────────────────────────
    public Capture BeginCapture(CaptureKind kind)
    {
        var capture = new Capture(kind);
        foreach (var (token, annotation) in _elements) capture.Open.Add((token, 0, annotation));
        _captures.Add(capture);
        return capture;
    }

    /// <summary>Ends a capture: its text without the white space around it, and its annotations moved along.</summary>
    public (string Text, List<TextAnnotation> Annotations) EndCapture(Capture capture)
    {
        _captures.Remove(capture);
        for (int i = capture.Open.Count - 1; i >= 0; i--) capture.Close(capture.Open[i].Token);

        string text = capture.Text.ToString();
        string trimmed = text.Trim();
        int start = Encoding.UTF8.GetByteCount(text.AsSpan(0, text.Length - text.AsSpan().TrimStart().Length));
        int end = start + Encoding.UTF8.GetByteCount(trimmed);
        var annotations = new List<TextAnnotation>(capture.Annotations.Count);
        foreach (var a in capture.Annotations)
        {
            int from = Math.Max((int)a.Start, start), to = Math.Min((int)a.End, end);
            if (from < to) annotations.Add(new TextAnnotation { Start = (uint)(from - start), End = (uint)(to - start), Kind = a.Kind });
        }
        return (trimmed, annotations);
    }

    public bool HasActiveCapture
    {
        get
        {
            foreach (var capture in _captures) if (!capture.Suspended) return true;
            return false;
        }
    }

    public bool HasActiveCaptureWithContent
    {
        get
        {
            foreach (var capture in _captures)
                if (!capture.Suspended)
                    for (int i = 0; i < capture.Text.Length; i++)
                        if (!char.IsWhiteSpace(capture.Text[i])) return true;
            return false;
        }
    }

    public void AppendText(string text)
    {
        foreach (var capture in _captures) if (!capture.Suspended) capture.Append(text);
    }

    public void AppendHeadingText(string text)
    {
        foreach (var capture in _captures)
            if (!capture.Suspended)
                capture.Append(capture.AfterHeadingBreak ? text.AsSpan().TrimStart(" \t\n\r") : text);
    }

    /// <summary>A line break in a heading: one space.</summary>
    public void AppendHeadingBreak()
    {
        foreach (var capture in _captures)
        {
            if (capture.Suspended) continue;
            if (capture.Text.Length == 0 || capture.Text[^1] is not (' ' or '\t')) capture.Append(" ");
            capture.AfterHeadingBreak = true;
        }
    }

    /// <summary>
    /// A space between two blocks of a cell. Upstream joins their texts without one; a cell is read as a line, so
    /// this port keeps the words apart.
    /// </summary>
    public void SeparateWords()
    {
        foreach (var capture in _captures)
            if (!capture.Suspended && capture.Text.Length > 0 && !char.IsWhiteSpace(capture.Text[^1])) capture.OwesSpace = true;
    }

    // ── elements ─────────────────────────────────────────────────────────────
    /// <summary>Opens an inline element; the text read until <see cref="EndElement"/> carries its annotation.</summary>
    public int BeginElement(AnnotationKind kind)
    {
        int token = _nextToken++;
        foreach (var capture in _captures) if (!capture.Suspended) capture.Open.Add((token, capture.Bytes, kind));
        _elements.Add((token, kind));
        return token;
    }

    public void EndElement(int token)
    {
        _elements.RemoveAt(_elements.Count - 1);
        foreach (var capture in _captures) if (!capture.Suspended) capture.Close(token);
    }

    /// <summary>A nested list is its own node: its text is not part of the item that holds it.</summary>
    public List<Capture> SuspendListItems()
    {
        var suspended = new List<Capture>();
        foreach (var capture in _captures)
            if (capture is { Kind: CaptureKind.ListItem, Suspended: false })
            {
                capture.Suspended = true;
                suspended.Add(capture);
            }
        return suspended;
    }

    /// <summary>A table's text is its cells', not the paragraph's or the item's it stands in.</summary>
    public List<Capture> SuspendAll()
    {
        SeparateWords();
        var suspended = _captures.FindAll(c => !c.Suspended);
        foreach (var capture in suspended) capture.Suspended = true;
        return suspended;
    }

    /// <summary>Text outside any block is a paragraph of its own.</summary>
    public void BeginLooseParagraph()
    {
        if (_lists.Count > 0 || _tables.Count > 0 || HasActiveCapture) return;
        _loose = BeginCapture(CaptureKind.Paragraph);
    }

    public void EndLooseParagraph()
    {
        if (_loose is not { } capture) return;
        _loose = null;
        var (text, annotations) = EndCapture(capture);
        PushParagraph(text, annotations);
    }

    // ── nodes ────────────────────────────────────────────────────────────────
    /// <summary>
    /// Record a heading, opening the group that owns everything under it. Groups of equal or
    /// higher rank close first.
    /// </summary>
    public void PushHeading(byte level, string text, List<TextAnnotation> annotations)
    {
        while (_sections.Count > 0 && _sections[^1].Level >= level) _sections.RemoveAt(_sections.Count - 1);

        int group = Add(new StructureNode
        {
            Kind = StructureKind.Group,
            Label = text,
            Level = level,
        });
        _sections.Add((level, group));

        Add(new StructureNode { Kind = StructureKind.Heading, Level = level, Text = text, Annotations = annotations }, group);
    }

    public void PushParagraph(string text, List<TextAnnotation> annotations)
    {
        if (text.Length == 0) return;
        Add(new StructureNode { Kind = StructureKind.Paragraph, Text = text, Annotations = annotations });
    }

    public void PushListStart(bool ordered)
    {
        int idx = Add(new StructureNode { Kind = StructureKind.List, Ordered = ordered });
        _lists.Add(idx);
    }

    public void PushListEnd()
    {
        if (_lists.Count > 0) _lists.RemoveAt(_lists.Count - 1);
    }

    public void PushListItem(string text, List<TextAnnotation> annotations)
    {
        if (text.Length == 0) return;
        int parent = _lists.Count > 0 ? _lists[^1] : CurrentParent();
        Add(new StructureNode { Kind = StructureKind.ListItem, Text = text, Annotations = annotations }, parent);
    }

    /// <summary>Places a table before the tables of its cells; <see cref="EndTable"/> fills it.</summary>
    public void BeginTable(bool report)
    {
        int outer = _tables.FindLastIndex(t => t >= 0);
        int parent = outer >= 0 ? _tables[outer] : CurrentParent();
        _tables.Add(report ? Add(new StructureNode { Kind = StructureKind.Table }, parent) : -1);
    }

    public void EndTable(HtmlTable? table)
    {
        int index = _tables[^1];
        _tables.RemoveAt(_tables.Count - 1);
        if (index >= 0) _nodes[index].Table = table;
    }

    public void PushImage(string? src, string? description) =>
        Add(new StructureNode
        {
            Kind = StructureKind.Image,
            Src = string.IsNullOrEmpty(src) ? null : src,
            Description = string.IsNullOrEmpty(description) ? null : description,
        });

    public void PushCode(string text, string? language) =>
        Add(new StructureNode { Kind = StructureKind.Code, Text = text, Language = language });

    /// <summary>The structural parent for a new node: the innermost open group, if any.</summary>
    private int CurrentParent() => _sections.Count > 0 ? _sections[^1].Index : -1;

    private int Add(StructureNode node, int? parentOverride = null)
    {
        int parent = parentOverride ?? CurrentParent();
        node.Parent = parent;
        int idx = _nodes.Count;
        _nodes.Add(node);
        if (parent >= 0) _nodes[parent].Children.Add(idx);
        return idx;
    }
}
