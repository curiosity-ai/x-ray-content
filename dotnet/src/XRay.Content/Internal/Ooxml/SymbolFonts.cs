namespace XRay.Content.Internal.Ooxml;

/// <summary>
/// The Unicode characters behind the byte codes of the symbol fonts Office documents use.
/// </summary>
/// <remarks>
/// <c>w:sym</c> names a character by its code in a font whose glyphs are not where Unicode has them: 0xB4 in Symbol
/// is a multiplication sign, 0xFC in Wingdings a check mark. Word writes the code shifted into the private use area
/// (<c>F0B4</c>), where it means nothing without the font.
/// </remarks>
internal static class SymbolFonts
{
    /// <summary>What <see cref="Decode"/> gives for a code that is no character.</summary>
    public const string Unknown = "\uFFFD";

    /// <summary>Adobe's Symbol encoding from 0x20 to 0xFE; a space stands for a code with no character.</summary>
    private const string SymbolLow =
        " !∀#∃%&∋()∗+,−./0123456789:;<=>?" +
        "≅ΑΒΧΔΕΦΓΗΙϑΚΛΜΝΟΠΘΡΣΤΥςΩΞΨΖ[∴]⊥_" +
        "‾αβχδεφγηιϕκλμνοπθρστυϖωξψζ{|}∼ ";
    private const string SymbolHigh =
        "€ϒ′≤⁄∞ƒ♣♦♥♠↔←↑→↓°±″≥×∝∂•÷≠≡≈…⏐⎯↵" +
        "ℵℑℜ℘⊗⊕∅∩∪⊃⊇⊄⊂⊆∈∉∠∇®©™∏√⋅¬∧∨⇔⇐⇑⇒⇓" +
        "◊⟨®©™∑⎛⎜⎝⎡⎢⎣⎧⎨⎩⎪ ⟩∫⌠⎮⌡⎞⎟⎠⎤⎥⎦⎫⎬⎭ ";

    /// <summary>The Wingdings codes that carry meaning in a text: marks, boxes, bullets, arrows, numbers.</summary>
    private static readonly Dictionary<int, char> Wingdings = new()
    {
        [0x20] = ' ', [0x21] = '✏', [0x22] = '✂', [0x28] = '☎', [0x2A] = '✉', [0x36] = '⌛', [0x3F] = '✍',
        [0x45] = '☜', [0x46] = '☞', [0x47] = '☝', [0x48] = '☟', [0x4A] = '☺', [0x4C] = '☹',
        [0x6C] = '●', [0x6D] = '❍', [0x6E] = '■', [0x6F] = '□', [0x71] = '❑', [0x72] = '❒', [0x75] = '◆', [0x76] = '❖',
        [0x80] = '⓪', [0x81] = '①', [0x82] = '②', [0x83] = '③', [0x84] = '④', [0x85] = '⑤', [0x86] = '⑥',
        [0x87] = '⑦', [0x88] = '⑧', [0x89] = '⑨', [0x8A] = '⑩', [0x8B] = '⓿', [0x8C] = '❶', [0x8D] = '❷',
        [0x8E] = '❸', [0x8F] = '❹', [0x90] = '❺', [0x91] = '❻', [0x92] = '❼', [0x93] = '❽', [0x94] = '❾', [0x95] = '❿',
        [0x9E] = '·', [0x9F] = '•', [0xA1] = '○', [0xA7] = '▪', [0xA8] = '□', [0xAB] = '★',
        [0xD8] = '➢', [0xDF] = '←', [0xE0] = '→', [0xE1] = '↑', [0xE2] = '↓', [0xE3] = '↖', [0xE4] = '↗',
        [0xE5] = '↙', [0xE6] = '↘', [0xE8] = '➔', [0xEF] = '⇦', [0xF0] = '⇨', [0xF1] = '⇧', [0xF2] = '⇩',
        [0xFB] = '✗', [0xFC] = '✓', [0xFD] = '☒', [0xFE] = '☑',
    };

    private static readonly Dictionary<int, char> Wingdings2 = new()
    {
        [0x20] = ' ', [0x4F] = '✗', [0x50] = '✓', [0x51] = '☒', [0x52] = '☑', [0x53] = '☒', [0x54] = '☒', [0xA3] = '□',
    };

    /// <summary>
    /// The character a <c>w:sym</c> stands for. A font without a table here, or a code its table lacks, gives the
    /// code itself, as upstream does; a code that is no character gives U+FFFD, so the loss shows.
    /// </summary>
    public static string Decode(string? font, string? hexCode)
    {
        if (hexCode?.StartsWith("0x", StringComparison.OrdinalIgnoreCase) == true) hexCode = hexCode[2..];
        if (!int.TryParse(hexCode, System.Globalization.NumberStyles.AllowHexSpecifier, null, out int code)
            || code is <= 0 or > 0xFFFF || char.IsSurrogate((char)code) || (code < 0x20 && code != '\t'))
            return Unknown;

        int index = code is >= 0xF000 and <= 0xF0FF ? code - 0xF000 : code;
        char? mapped = font?.Trim().ToLowerInvariant() switch
        {
            "symbol" => Symbol(index),
            "wingdings" => Wingdings.TryGetValue(index, out char w) ? w : null,
            "wingdings 2" => Wingdings2.TryGetValue(index, out char w) ? w : null,
            _ => null,
        };
        return (mapped ?? (char)code).ToString();
    }

    /// <summary>
    /// Whether a PDF font of this name is encoded as Adobe's Symbol font. TeX's math symbol fonts
    /// (<c>LMMathSymbols10-Regular</c>) only share the word: their codes mean something else.
    /// </summary>
    internal static bool IsSymbolFont(string baseFont) =>
        baseFont.Contains("symbol", StringComparison.OrdinalIgnoreCase)
        && !baseFont.Contains("mathsymbol", StringComparison.OrdinalIgnoreCase);

    /// <summary>The character of a Symbol code, or null for a code without one. The PDF reader uses it too.</summary>
    internal static char? Symbol(int code)
    {
        char mapped = code switch
        {
            >= 0x20 and < 0x80 => SymbolLow[code - 0x20],
            >= 0xA0 and < 0x100 => SymbolHigh[code - 0xA0],
            _ => ' ',
        };
        return mapped != ' ' || code == 0x20 ? mapped : null;
    }
}
