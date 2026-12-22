using System.Text;
using System.Xml.Linq;
using XRay.Content.Core;
using XRay.Content.Internal.Ooxml;

namespace XRay.Content.Internal.Hwp;

/// <summary>
/// The paragraph styles of an HWPX header part, and the numbers its numbered paragraphs show. A number is
/// not in a paragraph's text: its shape names a definition and a level, and the paragraphs are counted in
/// order. Ports the <c>unhwp</c> crate (MIT), <c>hwpx/styles.rs</c> and <c>model/numbering.rs</c>.
/// </summary>
internal sealed class HwpxStyles
{
    private const int Levels = 7;
    /// <summary>A longer number format is not one.</summary>
    private const int MaxFormat = 64;

    public enum HeadKind { None, Outline, Number, Bullet }

    public readonly record struct Paragraph(byte HeadingLevel, HeadKind Head, int Level, uint Definition);

    private readonly record struct NumberLevel(string Shape, string Format, uint Start);

    private readonly Dictionary<uint, Paragraph> _paragraphs = new();
    private readonly Dictionary<uint, NumberLevel?[]> _numberings = new();
    private readonly Dictionary<uint, string> _bullets = new();
    private readonly Dictionary<uint, long?[]> _counters = new();

    /// <summary>The definition a section counts its outline paragraphs by.</summary>
    public uint OutlineDefinition { get; set; }

    public HwpxStyles(XDocument? header)
    {
        if (header is null) return;
        foreach (var element in header.Descendants())
        {
            Cancel.ThrowIfRequested();
            switch (element.Name.LocalName)
            {
                case "paraShape" or "paraPr" or "paraProperties":
                    _paragraphs[UInt(element, "id") ?? 0] = ReadParagraph(element);
                    break;
                case "numbering":
                    _numberings[UInt(element, "id") ?? 0] = ReadNumbering(element);
                    break;
                case "bullet" when element.Attribute("char")?.Value is { Length: > 0 } text:
                    string bullet = text.EnumerateRunes().First().ToString();
                    if (bullet.Trim().Length > 0) _bullets[UInt(element, "id") ?? 0] = bullet;
                    break;
            }
        }
    }

    private static Paragraph ReadParagraph(XElement shape)
    {
        int heading = 0, level = 0;
        uint definition = 0;
        var kind = HeadKind.None;
        foreach (var child in shape.Descendants())
        {
            switch (child.Name.LocalName)
            {
                case "heading":
                    kind = child.Attribute("type")?.Value switch
                    {
                        "OUTLINE" => HeadKind.Outline,
                        "NUMBER" => HeadKind.Number,
                        "BULLET" => HeadKind.Bullet,
                        _ => HeadKind.None,
                    };
                    level = (int)Math.Min(UInt(child, "level") ?? 0, byte.MaxValue);
                    definition = UInt(child, "idRef") ?? 0;
                    // An outline level is a heading level; the level of a number or a bullet is not.
                    if (kind == HeadKind.Outline && level > 0) heading = level;
                    break;
                case "outlineLevel" or "level":
                    if ((UInt(child, "val") ?? UInt(child, "level")) is > 0 and var stated) heading = (int)Math.Min(stated, 6);
                    break;
            }
        }
        return new((byte)Math.Min(heading, 6), kind, level, definition);
    }

    private static NumberLevel?[] ReadNumbering(XElement numbering)
    {
        var levels = new NumberLevel?[Levels];
        foreach (var head in numbering.Descendants().Where(e => e.Name.LocalName == "paraHead"))
        {
            if (UInt(head, "level") is not (>= 1 and <= Levels and var level)) continue;
            string format = head.Value.Trim();
            levels[level - 1] = new(
                head.Attribute("numFormat")?.Value ?? "", format.Length > MaxFormat ? "" : format, UInt(head, "start") ?? 1);
        }
        return levels;
    }

    /// <summary>The heading level of a paragraph, 0 for none, and the number or bullet it shows. Counts it.</summary>
    public (byte HeadingLevel, string? Label) Next(uint? shape, uint? style)
    {
        var paragraph = shape is { } id ? _paragraphs.GetValueOrDefault(id) : default;
        byte heading = paragraph.HeadingLevel;
        if (style is { } named && _paragraphs.GetValueOrDefault(named).HeadingLevel is > 0 and var stated) heading = stated;
        return (heading, Label(paragraph));
    }

    private string? Label(Paragraph paragraph)
    {
        if (paragraph.Head == HeadKind.None) return null;
        if (paragraph.Head == HeadKind.Bullet) return _bullets.GetValueOrDefault(paragraph.Definition);

        uint definition = paragraph.Head == HeadKind.Outline ? OutlineDefinition : paragraph.Definition;
        int level = paragraph.Level;
        if (!_numberings.TryGetValue(definition, out var levels) || level >= Levels || levels[level] is not { } own) return null;
        if (!_counters.TryGetValue(definition, out var counters)) _counters[definition] = counters = new long?[Levels];
        counters[level] = counters[level] is { } count ? count + 1 : own.Start;
        Array.Clear(counters, level + 1, Levels - level - 1);

        // "^1." is the number of the first level, then a period.
        var sb = new StringBuilder();
        for (int i = 0; i < own.Format.Length; i++)
        {
            char c = own.Format[i];
            if (c != '^' || i + 1 >= own.Format.Length || own.Format[i + 1] is not (>= '1' and <= '7' and var digit)) { sb.Append(c); continue; }
            i++;
            int at = digit - '1';
            // A level above this one that was never counted shows its first number.
            if (levels[at] is { } shown) sb.Append(Write(shown.Shape, counters[at] ?? shown.Start));
        }
        string label = sb.ToString().Trim();
        return label.Length > 0 ? label : null;
    }

    private static string Write(string shape, long n)
    {
        string? written = shape switch
        {
            "CIRCLED_DIGIT" => n switch
            {
                <= 20 => Nth(n, 0x2460, 20),
                <= 35 => Nth(n - 20, 0x3251, 15),
                _ => Nth(n - 35, 0x32B1, 15),
            },
            "ROMAN_CAPITAL" => DocxNumbering.FormatCounter(n, "upperRoman"),
            "ROMAN_SMALL" => DocxNumbering.FormatCounter(n, "lowerRoman"),
            "LATIN_CAPITAL" => DocxNumbering.FormatCounter(n, "upperLetter"),
            "LATIN_SMALL" => DocxNumbering.FormatCounter(n, "lowerLetter"),
            "CIRCLED_LATIN_CAPITAL" => Nth(n, 0x24B6, 26),
            "CIRCLED_LATIN_SMALL" => Nth(n, 0x24D0, 26),
            "HANGUL_SYLLABLE" => Of(n, "가나다라마바사아자차카타파하"),
            "CIRCLED_HANGUL_SYLLABLE" => Nth(n, 0x326E, 14),
            "HANGUL_JAMO" => Of(n, "ㄱㄴㄷㄹㅁㅂㅅㅇㅈㅊㅋㅌㅍㅎ"),
            "CIRCLED_HANGUL_JAMO" => Nth(n, 0x3260, 14),
            "HANGUL_PHONETIC" => Of(n, "일이삼사오육칠팔구십"),
            "IDEOGRAPH" => Of(n, "一二三四五六七八九十"),
            "CIRCLED_IDEOGRAPH" => Nth(n, 0x3280, 10),
            "DECAGON_CIRCLE" => Of(n, "갑을병정무기경신임계"),
            "DECAGON_CIRCLE_HANJA" => Of(n, "甲乙丙丁戊己庚辛壬癸"),
            _ => null,
        };
        return written ?? n.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string? Nth(long n, int first, int count) => n >= 1 && n <= count ? ((char)(first + n - 1)).ToString() : null;

    private static string? Of(long n, string run) => n >= 1 && n <= run.Length ? run[(int)n - 1].ToString() : null;

    public static uint? UInt(XElement element, string name) => uint.TryParse(element.Attribute(name)?.Value, out uint value) ? value : null;
}
