// Ported from crates/xberg/src/extractors/rtf/parser/{mod,text_extract,formatting_extract}.rs
// The group-scoped state both RTF passes keep, and what they read from a run of escapes.

namespace XRay.Content.Internal.Rtf;

/// <summary>
/// The state an RTF group inherits from the one around it and gives back when it closes, and the group from which
/// text is skipped.
/// </summary>
internal sealed class RtfScope
{
    private readonly record struct Group(int UnicodeFallback, uint Codepage, ushort? Font, bool Hidden, bool Deleted);

    private readonly Stack<Group> _groups = new();
    private readonly Dictionary<ushort, uint> _fontCodepages;
    private Group _group = new(1, 1252, null, false, false);
    private ushort? _defaultFont;

    public RtfScope(string content) => _fontCodepages = RtfEncoding.ParseFontCharsetTable(content);

    public int Depth { get; private set; }

    /// <summary>The depth of the group whose text is skipped, or 0.</summary>
    public int SkipDepth { get; private set; }

    /// <summary>The next control word may name the destination of the group just opened.</summary>
    public bool ExpectDestination { get; set; }

    /// <summary>After <c>\*</c>: a destination a reader that does not know it leaves out.</summary>
    public bool IgnorablePending { get; set; }

    public bool Skipping => SkipDepth > 0;
    public bool Hidden => _group.Hidden;
    public bool Deleted => _group.Deleted;

    public void Open()
    {
        Depth++;
        ExpectDestination = true;
        _groups.Push(_group);
    }

    public void Close()
    {
        Depth--;
        ExpectDestination = false;
        IgnorablePending = false;
        if (_groups.Count > 0) _group = _groups.Pop();
        if (Depth < SkipDepth) SkipDepth = 0;
    }

    public void StartSkip()
    {
        if (SkipDepth == 0) SkipDepth = Depth;
    }

    /// <summary>Apply a control word that changes the scope; false for any other.</summary>
    public bool Apply(string word, int? parameter)
    {
        int value = Math.Max(parameter ?? 0, 0);
        switch (word)
        {
            case "f": if (parameter is not null) _group = _group with { Font = (ushort)value }; return true;
            case "deff": if (parameter is not null) _defaultFont = (ushort)value; return true;
            case "uc": if (parameter is not null) _group = _group with { UnicodeFallback = value }; return true;
            case "ansicpg": if (value > 0) _group = _group with { Codepage = (uint)value }; return true;
            case "v": _group = _group with { Hidden = parameter != 0 }; return true;
            case "deleted": _group = _group with { Deleted = parameter != 0 }; return true;
            default: return false;
        }
    }

    /// <summary><c>\plain</c> also ends hidden text.</summary>
    public void Show() => _group = _group with { Hidden = false };

    /// <summary>
    /// The rest of a <c>\'hh</c> escape and the escapes right after it, decoded together, since a character may take
    /// several bytes. The code page is that of the active font, the default font, <c>\ansicpg</c>, or 1252.
    /// </summary>
    public string? ReadHexEscapes(CharCursor chars)
    {
        int high = chars.Next(), low = chars.Next();
        if (high is < 0 or > 0x7F || low is < 0 or > 0x7F || RtfEncoding.ParseHexByte((byte)high, (byte)low) is not { } first) return null;

        var bytes = new List<byte> { first };
        while (RtfEncoding.ConsumeAdjacentHexEscape(chars) is { } next) bytes.Add(next);
        uint codepage = (_group.Font ?? _defaultFont) is { } font && _fontCodepages.TryGetValue(font, out uint ofFont)
            ? ofFont
            : _group.Codepage;
        return RtfEncoding.DecodeAnsiBytes(bytes, codepage);
    }

    /// <summary>
    /// The character of <c>\uN</c>, null for half of a pair. The <c>\ucN</c> characters or <c>\'hh</c> escapes after
    /// it are its fallback and are passed over; a control word or a brace ends them.
    /// </summary>
    public string? ReadUnicode(int? parameter, CharCursor chars)
    {
        if (parameter is not { } code) return null;

        for (int skipped = 0; skipped < _group.UnicodeFallback; skipped++)
        {
            int next = chars.Peek();
            if (next is < 0 or '{' or '}') break;
            int mark = chars.Position;
            chars.Next();
            if (next != '\\') continue;
            if (chars.Next() != '\'')
            {
                chars.Position = mark;
                break;
            }
            chars.Next();
            chars.Next();
        }

        long value = code < 0 ? code + 65536L : code;
        return RtfChars.IsValidScalar(value) ? char.ConvertFromUtf32((int)value) : null;
    }

    /// <summary>The character a control word stands for.</summary>
    public static string? Literal(string word) => word switch
    {
        "tab" => "\t",
        "bullet" => "•",
        "lquote" => "‘",
        "rquote" => "’",
        "ldblquote" => "“",
        "rdblquote" => "”",
        "endash" => "–",
        "emdash" => "—",
        _ => null,
    };

    /// <summary>Destinations that hold no text of the document.</summary>
    public static bool IsSkippedDestination(string word) => SkippedDestinations.Contains(word);

    private static readonly HashSet<string> SkippedDestinations = new(StringComparer.Ordinal)
    {
        "fonttbl", "colortbl", "stylesheet", "info", "listtable", "listoverridetable", "generator",
        "filetbl", "revtbl", "rsidtbl", "xmlnstbl", "mmathPr", "themedata", "colorschememapping",
        "datastore", "latentstyles", "datafield", "objdata", "objclass", "panose", "bkmkstart",
        "bkmkend", "wgrffmtfilter", "fcharset", "pgdsctbl",
    };

    public static bool IsHeader(string word) => word is "header" or "headerl" or "headerr" or "headerf";
    public static bool IsFooter(string word) => word is "footer" or "footerl" or "footerr" or "footerf";
}
