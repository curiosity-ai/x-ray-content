using System.Text;
using static XRay.Content.Internal.Geo.SummaryText;

namespace XRay.Content.Internal.Geo;

/// <summary>
/// The coordinate reference system a <c>.prj</c> file names, in ESRI, OGC 1 or OGC 2 well-known text. Ported from Rust
/// `extractors/shapefile/crs.rs`.
/// </summary>
/// <param name="Epsg">Only the code the text states for the whole system; ESRI files state none.</param>
internal sealed record CoordinateSystem(string Kind, string Name, uint? Epsg)
{
    /// <summary>A definition is a few kilobytes at most.</summary>
    private const int MaxBytes = 64 * 1024;

    private enum TokenKind { End, Word, Quoted, Open, Close }

    public string Label => Epsg is { } code ? $"{Name} (EPSG:{code})" : Name;

    public Dictionary<string, object?> Metadata()
    {
        var value = new Dictionary<string, object?> { ["type"] = Kind, ["name"] = Name };
        if (Epsg is { } code) value["epsg"] = code;
        return value;
    }

    public static CoordinateSystem Parse(byte[] content)
    {
        if (content.Length > MaxBytes) throw new InvalidDataException($"larger than {MaxBytes} bytes");
        return ParseText(Encoding.UTF8.GetString(content).TrimStart('\uFEFF'))
            ?? throw new InvalidDataException("not a well-known text coordinate reference system");
    }

    private static string? KindOf(string keyword) => keyword.ToUpperInvariant() switch
    {
        "GEOGCS" or "GEOGCRS" or "GEOGRAPHICCRS" => "geographic",
        "PROJCS" or "PROJCRS" or "PROJECTEDCRS" => "projected",
        "GEODCRS" or "GEODETICCRS" => "geodetic",
        "GEOCCS" => "geocentric",
        "COMPD_CS" or "COMPOUNDCRS" => "compound",
        "VERT_CS" or "VERTCRS" or "VERTICALCRS" => "vertical",
        "LOCAL_CS" or "ENGCRS" or "ENGINEERINGCRS" => "engineering",
        _ => null,
    };

    /// <summary>Null unless the text is one complete node whose keyword names a reference system.</summary>
    private static CoordinateSystem? ParseText(string text)
    {
        int at = 0;
        if (Next(text, ref at, out string keyword) != TokenKind.Word || KindOf(keyword) is not { } kind
            || Next(text, ref at, out _) != TokenKind.Open || Next(text, ref at, out string name) != TokenKind.Quoted) return null;
        uint? epsg = null;
        for (int depth = 1; depth > 0;)
        {
            switch (Next(text, ref at, out string word))
            {
                case TokenKind.End: return null;
                case TokenKind.Open: depth++; break;
                case TokenKind.Close: depth--; break;
                case TokenKind.Word when depth == 1 && word.ToUpperInvariant() is ("AUTHORITY" or "ID"):
                    epsg ??= EpsgCode(text, at);
                    break;
            }
        }
        return new CoordinateSystem(kind, Clip(name, 256), epsg);
    }

    /// <summary>The code of <c>["EPSG","4326"]</c> or <c>["EPSG",4326]</c>.</summary>
    private static uint? EpsgCode(string text, int at)
    {
        if (Next(text, ref at, out _) != TokenKind.Open || Next(text, ref at, out string authority) != TokenKind.Quoted) return null;
        if (Next(text, ref at, out string code) is not (TokenKind.Quoted or TokenKind.Word)) return null;
        return authority.Equals("EPSG", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(code, System.Globalization.NumberStyles.None, null, out uint value) ? value : null;
    }

    /// <summary>The next token, past commas and white space. <c>End</c> also inside an unterminated string.</summary>
    private static TokenKind Next(string text, ref int at, out string value)
    {
        value = "";
        while (at < text.Length && (text[at] == ',' || char.IsWhiteSpace(text[at]))) at++;
        if (at >= text.Length) return TokenKind.End;
        switch (text[at])
        {
            case '[' or '(': at++; return TokenKind.Open;
            case ']' or ')': at++; return TokenKind.Close;
            case '"':
                // A quote inside a string is written as two (OGC 18-010, 6.3.5).
                int start = ++at;
                while (true)
                {
                    int close = at <= text.Length ? text.IndexOf('"', at) : -1;
                    if (close < 0) { at = text.Length; return TokenKind.End; }
                    at = close + 1;
                    if (at < text.Length && text[at] == '"') { at++; continue; }
                    value = text[start..close].Replace("\"\"", "\"");
                    return TokenKind.Quoted;
                }
        }
        int first = at;
        while (at < text.Length && text[at] is not (',' or '[' or ']' or '(' or ')' or '"') && !char.IsWhiteSpace(text[at])) at++;
        value = text[first..at];
        return TokenKind.Word;
    }
}
