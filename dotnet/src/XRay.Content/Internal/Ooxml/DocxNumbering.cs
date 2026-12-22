using System.Globalization;
using System.Text;
using System.Xml.Linq;
using XRay.Content.Core;

namespace XRay.Content.Internal.Ooxml;

/// <summary>
/// <c>word/numbering.xml</c>: which list levels are numbered, and the label Word paints before each
/// list paragraph. Ports <c>NumberingReader</c>, <c>NumberingLevels</c> and <c>assign_list_labels</c>
/// (<c>extraction/docx/parser.rs</c>).
/// </summary>
internal sealed class DocxNumbering
{
    /// <summary>Word's nine list levels, <c>w:ilvl</c> 0 to 8.</summary>
    public const int Levels = 9;

    private sealed class Level
    {
        public long? Start, Restart;
        public string? Format, Text;
        public bool IsLegal;

        /// <summary>Whether the level is numbered; <c>null</c> when it defines neither format nor text.</summary>
        public bool? IsNumbered => Format is null && Text is null ? null : Format is not ("bullet" or "none");
    }

    private readonly Dictionary<(long AbstractId, int Level), Level> _shared = new();
    private readonly Dictionary<(long NumId, int Level), Level> _overrides = new();
    private readonly Dictionary<(long NumId, int Level), long> _startOverrides = new();
    private readonly Dictionary<long, long> _abstractOf = new();

    public static DocxNumbering Read(XElement? root, SecurityBudget budget)
    {
        var numbering = new DocxNumbering();
        if (root is null) return numbering;

        foreach (var el in root.Elements())
        {
            if (!budget.Continue()) break;
            if (el.Name.LocalName == "abstractNum" && AttrLong(el, "abstractNumId") is { } abstractId)
            {
                foreach (var lvl in el.Elements().Where(e => e.Name.LocalName == "lvl"))
                    if (ListLevel(lvl) is { } ilvl) numbering._shared[(abstractId, ilvl)] = ReadLevel(lvl);
            }
            else if (el.Name.LocalName == "num" && AttrLong(el, "numId") is { } numId)
            {
                foreach (var child in el.Elements())
                {
                    if (child.Name.LocalName == "abstractNumId" && DocxReader.ParseLong(DocxReader.Val(child)) is { } shared)
                        numbering._abstractOf[numId] = shared;
                    if (child.Name.LocalName != "lvlOverride" || ListLevel(child) is not { } overridden) continue;

                    foreach (var part in child.Elements())
                    {
                        if (part.Name.LocalName == "startOverride" && DocxReader.ParseLong(DocxReader.Val(part)) is { } start)
                            numbering._startOverrides[(numId, overridden)] = start;
                        if (part.Name.LocalName == "lvl")
                            numbering._overrides[(numId, overridden)] = ReadLevel(part);
                    }
                }
            }
        }
        return numbering;
    }

    private static Level ReadLevel(XElement lvl)
    {
        var level = new Level();
        foreach (var el in lvl.Elements())
        {
            switch (el.Name.LocalName)
            {
                case "numFmt": level.Format = DocxReader.Val(el); break;
                case "lvlText": level.Text = Template(el); break;
                case "start": level.Start = DocxReader.ParseLong(DocxReader.Val(el)); break;
                case "lvlRestart": level.Restart = DocxReader.ParseLong(DocxReader.Val(el)); break;
                case "isLgl": level.IsLegal = DocxReader.FormatEnabled(el); break;
            }
        }
        return level;
    }

    /// <summary>Characters of a level's text; Word writes a few, and every paragraph of the list repeats them.</summary>
    private const int MaxTemplate = 1024;

    private static string? Template(XElement el)
    {
        var value = DocxReader.Val(el);
        if (value is not { Length: > MaxTemplate }) return value;
        LimitWarnings.Note("max_list_label", "docx", $"List labels longer than {MaxTemplate} characters were left out.");
        return null;
    }

    private static long? AttrLong(XElement el, string name) => DocxReader.ParseLong(DocxReader.Attr(el, name));

    private static int? ListLevel(XElement el) => AttrLong(el, "ilvl") is >= 0 and < Levels and var level ? (int)level : null;

    /// <summary>A list's own override of a level, else the level of the definition it shares.</summary>
    private Level? Definition(long numId, int level) =>
        _overrides.TryGetValue((numId, level), out var own) ? own : Shared(numId, level);

    private Level? Shared(long numId, int level) =>
        _abstractOf.TryGetValue(numId, out var id) && _shared.TryGetValue((id, level), out var shared) ? shared : null;

    /// <summary>
    /// Where a level's count begins. Word does not begin a list at its own override's <c>w:start</c>
    /// unless a <c>w:startOverride</c> restarts it.
    /// </summary>
    private long Start(long numId, int level) => Shared(numId, level)?.Start ?? 0;

    private long? RestartAt(long numId, int level) =>
        _startOverrides.TryGetValue((numId, level), out var start)
            ? _overrides.TryGetValue((numId, level), out var own) && own.Start is { } ownStart ? ownStart : start
            : null;

    /// <summary>Whether each level of each list is numbered (true) or a bullet.</summary>
    public Dictionary<(long, long), bool> OrderedLevels()
    {
        var ordered = new Dictionary<(long, long), bool>();
        foreach (long numId in _abstractOf.Keys)
            for (int level = 0; level < Levels; level++)
                if (Definition(numId, level)?.IsNumbered is { } numbered) ordered[(numId, level)] = numbered;
        return ordered;
    }

    /// <summary>
    /// Count the list paragraphs in reading order, table cells included, and store the label Word
    /// paints on each numbered body paragraph. Lists that share a definition share its counters.
    /// </summary>
    public void AssignLabels(DocxDocument doc, SecurityBudget budget)
    {
        var counters = new Dictionary<long, long?[]>();
        var used = new HashSet<(long, int)>();
        foreach (var element in doc.Elements)
        {
            if (element.Paragraph is { } paragraph) paragraph.ListLabel = Count(paragraph, counters, used, budget);
            if (element.Table is not { } table) continue;
            foreach (var cell in table.Rows.SelectMany(row => row.Cells))
                foreach (var inCell in cell.Paragraphs) Count(inCell, counters, used, budget);
        }
    }

    private string? Count(
        DocxParagraph paragraph, Dictionary<long, long?[]> counters, HashSet<(long, int)> used, SecurityBudget budget)
    {
        if (paragraph.NumId is not { } numId || paragraph.NumLevel is not { } ilvl) return null;
        if (!_abstractOf.TryGetValue(numId, out var definitionId)) return null;

        int level = (int)Math.Clamp(ilvl, 0, Levels - 1);
        if (!counters.TryGetValue(definitionId, out var list)) counters[definitionId] = list = new long?[Levels];

        long? restart = used.Add((numId, level)) ? RestartAt(numId, level) : null;
        list[level] = restart ?? (list[level] is { } count ? count == long.MaxValue ? count : count + 1 : Start(numId, level));
        for (int deeper = level + 1; deeper < Levels; deeper++)
        {
            // `w:lvlRestart` names the shallowest level (one-based) that restarts this one; 0 is never,
            // and a value that is not above the level is ignored.
            bool restarts = Definition(numId, deeper)?.Restart switch
            {
                0 => false,
                { } at when at >= 1 && at <= deeper => level < at,
                _ => true,
            };
            if (restarts) list[deeper] = null;
        }

        return Definition(numId, level) is { IsNumbered: true, Text: { } template } definition
            ? Paint(numId, level, template, definition.IsLegal, list, budget)
            : null;
    }

    /// <summary>Fill the <c>%N</c> placeholders of a level's text; <c>null</c> when a counter has a format with no known label.</summary>
    private string? Paint(long numId, int level, string template, bool isLegal, long?[] list, SecurityBudget budget)
    {
        var label = new StringBuilder();
        for (int i = 0; i < template.Length; i++)
        {
            if (template[i] != '%' || i + 1 >= template.Length || template[i + 1] is not (>= '1' and <= '9'))
            {
                label.Append(template[i]);
                continue;
            }

            int at = template[++i] - '1';
            if (at > level) continue;
            string? format = isLegal ? "decimal" : Definition(numId, at)?.Format;
            if (FormatCounter(list[at] ?? Start(numId, at), format) is not { } counter) return null;
            label.Append(counter);
        }

        string painted = label.ToString().Trim();
        return painted.Length == 0 || budget.Fit(painted).Length < painted.Length ? null : painted;
    }

    internal static string? FormatCounter(long value, string? format)
    {
        string number = value.ToString(CultureInfo.InvariantCulture);
        return (format ?? "decimal") switch
        {
            "decimal" => number,
            "decimalZero" => value is >= 0 and < 10 ? "0" + number : number,
            "lowerLetter" => Letters(value, 'a'),
            "upperLetter" => Letters(value, 'A'),
            "lowerRoman" => Roman(value)?.ToLowerInvariant(),
            "upperRoman" => Roman(value),
            "none" => "",
            _ => null,
        };
    }

    /// <summary>Word repeats the letter past 26: <c>z</c>, <c>aa</c>, <c>bb</c>.</summary>
    private static string? Letters(long value, char first) =>
        value is >= 1 and <= 26 * 32 ? new string((char)(first + (value - 1) % 26), (int)((value - 1) / 26 + 1)) : null;

    private static readonly (int Amount, string Symbol)[] Numerals =
    {
        (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"),
        (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I"),
    };

    private static string? Roman(long value)
    {
        if (value is < 1 or > 3999) return null;
        var numeral = new StringBuilder();
        foreach (var (amount, symbol) in Numerals)
            for (; value >= amount; value -= amount) numeral.Append(symbol);
        return numeral.ToString();
    }
}
