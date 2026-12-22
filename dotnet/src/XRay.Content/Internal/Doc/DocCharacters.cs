using System.Buffers.Binary;
using XRay.Content.Core;
using XRay.Content.Internal.Cfb;
using XRay.Content.Types;

namespace XRay.Content.Internal.Doc;

internal enum DocScript : byte { Normal, Superscript, Subscript }

/// <summary>
/// Character properties (<c>CHPX</c>) of a <c>.doc</c>: superscripts and subscripts, tracked deletions and
/// where a picture's data is. Ports <c>extraction/doc/chpx.rs</c> and <c>style_scripts.rs</c>. Hidden text is
/// always kept, as upstream does by default.
/// </summary>
internal sealed class DocCharacters
{
    private const int ChpxPair = 12, PageLength = 512;
    private const ushort Script = 0x2A48, CharacterStyle = 0x4A30, Plain = 0x2A33, Deleted = 0x0800,
        Special = 0x0855, BinaryData = 0x0806, PictureLocation = 0x6A03;

    private struct Effect
    {
        public ushort? Style;
        public DocScript? Script;
        public bool? Deleted;
        public uint? Picture;

        public readonly bool IsEmpty => Style is null && Script is null && Deleted is null && Picture is null;
    }

    private List<(uint Start, uint End, Effect Effect)> _runs = new();
    private List<DocScript?> _styles = new();
    private readonly DocPapx.ParagraphListIndex _paragraphs;

    private DocCharacters(DocPapx.ParagraphListIndex paragraphs) => _paragraphs = paragraphs;

    public static DocCharacters Read(
        byte[] word, byte[] table, int pairs, DocPapx.ParagraphListIndex paragraphs, SecurityBudget budget, List<string> warnings)
    {
        var characters = new DocCharacters(paragraphs);
        if (DocPapx.Pair(word, table, pairs, 1) is { } sheet)
        {
            if (ReadStyles(table, sheet.Start, sheet.Length, budget, out bool malformed) is { } styles) characters._styles = styles;
            if (malformed)
                warnings.Add("Malformed DOC style character properties were ignored; text and direct formatting were preserved");
        }

        if (!DocPapx.TryReadFcLcb(word, pairs, ChpxPair, out int start, out int length)) return characters;
        if ((long)start + length <= table.Length && ReadRuns(word, table.AsSpan(start, length), budget) is { } runs)
            characters._runs = runs;
        else
            warnings.Add("Malformed DOC character properties were ignored; paragraph text was preserved");
        return characters;
    }

    private static List<(uint, uint, Effect)>? ReadRuns(byte[] word, ReadOnlySpan<byte> index, SecurityBudget budget)
    {
        if (index.Length < 12 || (index.Length - 4) % 8 != 0) return null;
        int pages = (index.Length - 4) / 8;
        var runs = new List<(uint, uint, Effect)>();
        for (int row = 0; row < pages; row++)
        {
            budget.Step();
            uint first = U32(index, row * 4), last = U32(index, row * 4 + 4);
            long page = (long)(U32(index, 4 * (pages + 1 + row)) & 0x003F_FFFF) * PageLength;
            if (first >= last || page + PageLength > word.Length) return null;
            if (!ReadPage(word.AsSpan((int)page, PageLength), first, last, runs, budget)) return null;
        }
        return runs;
    }

    private static bool ReadPage(
        ReadOnlySpan<byte> page, uint first, uint last, List<(uint, uint, Effect)> runs, SecurityBudget budget)
    {
        int count = page[PageLength - 1], header = 4 * (count + 1) + count;
        if (header > PageLength - 1) return false;
        for (int row = 0; row < count; row++)
        {
            budget.Step();
            uint start = U32(page, row * 4), end = U32(page, row * 4 + 4);
            if (start >= end) return false;
            int offset = page[4 * (count + 1) + row] * 2;
            if (offset == 0) continue;
            if (offset < header || offset + 1 + page[offset] >= PageLength) return false;
            if (ReadEffect(page.Slice(offset + 1, page[offset])) is not { } effect) return false;
            (start, end) = (Math.Max(start, first), Math.Min(end, last));
            if (start < end && !effect.IsEmpty) runs.Add((start, end, effect));
        }
        return true;
    }

    private static Effect? ReadEffect(ReadOnlySpan<byte> properties)
    {
        var effect = new Effect();
        bool special = false, binary = false;
        uint? picture = null;
        var sprms = new DocSprms(properties);
        while (sprms.Next())
        {
            var operand = sprms.Operand;
            switch (sprms.Code)
            {
                case Script: effect.Script = ScriptOf(operand[0]); break;
                case CharacterStyle:
                    effect.Style = BinaryPrimitives.ReadUInt16LittleEndian(operand);
                    effect.Script = null;
                    break;
                case Plain: (effect.Style, effect.Script) = (null, null); break;
                case Deleted: effect.Deleted = IsDeletion(operand[0]); break;
                case Special: special = operand[0] == 1; break;
                case BinaryData: binary = operand[0] != 0; break;
                case PictureLocation: picture = U32(operand, 0) is var at and <= int.MaxValue ? at : null; break;
            }
        }
        if (sprms.Malformed) return null;
        if (special && !binary) effect.Picture = picture;
        return effect;
    }

    private static DocScript ScriptOf(byte value) => value is 1 or 2 ? (DocScript)value : DocScript.Normal;

    /// <summary>0x80 and 0x81 are the style's value and its opposite; a style never deletes.</summary>
    private static bool? IsDeletion(byte value) => value switch
    {
        0 or 0x80 => false,
        1 or 0x81 => true,
        _ => null,
    };

    /// <summary>What a piece of the text sets for all its characters.</summary>
    internal readonly record struct PieceProperties(DocScript? Script, bool? Deleted, bool Malformed = false);

    /// <summary>One property group of the complex part of a <c>.doc</c>.</summary>
    public static PieceProperties ReadPieceGroup(ReadOnlySpan<byte> properties)
    {
        DocScript? script = null;
        bool? deleted = null;
        var sprms = new DocSprms(properties);
        while (sprms.Next())
        {
            if (sprms.Code == Script) script = ScriptOf(sprms.Operand[0]);
            else if (sprms.Code == Deleted) deleted = IsDeletion(sprms.Operand[0]) ?? deleted;
        }
        return sprms.Malformed ? new PieceProperties(null, null, true) : new PieceProperties(script, deleted);
    }

    /// <summary>A piece's own <c>Prm</c>: one compact property, or the index of a property group.</summary>
    public static PieceProperties OfPiece(int prm, List<PieceProperties> groups)
    {
        if ((prm & 1) != 0)
            return prm >> 1 < groups.Count ? groups[prm >> 1] : new PieceProperties(null, null, true);
        byte value = (byte)(prm >> 8);
        return ((prm >> 1) & 0x7F) switch
        {
            0x68 when value <= 2 => new PieceProperties((DocScript)value, null),
            0x41 => new PieceProperties(null, IsDeletion(value)),
            _ => default,
        };
    }

    private Effect EffectAt(uint end)
    {
        int low = 0, high = _runs.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (_runs[middle].Start < end) low = middle + 1;
            else high = middle;
        }
        return low > 0 && end <= _runs[low - 1].End ? _runs[low - 1].Effect : default;
    }

    /// <summary>Script and deletion of the character that ends at a stream offset.</summary>
    public (DocScript Script, bool Deleted) At(uint end)
    {
        var effect = EffectAt(end);
        var script = effect.Script
            ?? (effect.Style is { } style ? StyleScript(style) : null)
            ?? StyleScript(_paragraphs.StyleAt(end))
            ?? DocScript.Normal;
        return (script, effect.Deleted ?? false);
    }

    /// <summary>Where the picture of the character that ends at a stream offset is in the <c>Data</c> stream.</summary>
    public uint? PictureAt(uint end) => EffectAt(end).Picture;

    private DocScript? StyleScript(ushort style) => style < _styles.Count ? _styles[style] : null;

    // ── styles ────────────────────────────────────────────────────────────────

    private readonly record struct Style(int Kind, int Base, PieceProperties Properties);

    private static List<DocScript?>? ReadStyles(byte[] table, int start, int length, SecurityBudget budget, out bool malformed)
    {
        malformed = true;
        var sheet = table.AsSpan(start, length);
        if (sheet.Length < 6) return null;
        int position = 2 + U16(sheet, 0), count = U16(sheet, 2), baseLength = U16(sheet, 4);
        if (baseLength is not (10 or 18) || count >= 0x0FFE) return null;

        var styles = new List<Style?>();
        for (int i = 0; i < count; i++)
        {
            budget.Step();
            if (position + 2 > sheet.Length) return null;
            int size = U16(sheet, position);
            position += 2;
            if (position + size > sheet.Length) return null;
            styles.Add(size == 0 ? null : ReadStyle(sheet.Slice(position, size), baseLength));
            position += size;
        }

        malformed = false;
        var scripts = new List<DocScript?>(styles.Count);
        for (int i = 0; i < styles.Count; i++)
        {
            budget.Step();
            if (!TryResolve(styles, i, out var script)) malformed = true;
            scripts.Add(script);
        }
        return scripts;
    }

    private static Style? ReadStyle(ReadOnlySpan<byte> record, int baseLength)
    {
        if (record.Length < baseLength + 2) return null;
        int flags = U16(record, 2), kind = flags & 0xF;
        if (kind is not (1 or 2)) return null;
        long at = baseLength + 2 + (U16(record, baseLength) + 1L) * 2;
        if (at > record.Length) return null;
        var rest = record[(int)at..];
        // A paragraph style has its paragraph properties first.
        if (kind == 1 && !TakeProperties(ref rest, out _)) return null;
        return TakeProperties(ref rest, out var properties) ? new Style(kind, flags >> 4, ReadPieceGroup(properties)) : null;
    }

    private static bool TakeProperties(ref ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> properties)
    {
        properties = default;
        if (rest.Length < 2 || 2 + U16(rest, 0) is var end && end > rest.Length) return false;
        properties = rest[2..end];
        rest = rest[Math.Min(end + end % 2, rest.Length)..];
        return true;
    }

    private static bool TryResolve(List<Style?> styles, int index, out DocScript? script)
    {
        const int maxDepth = 64, noBase = 0x0FFF;
        script = null;
        if (styles[index] is not { } first) return true;
        DocScript? found = null;
        for (int depth = 0; depth < maxDepth; depth++)
        {
            if (index >= styles.Count || styles[index] is not { } style || style.Kind != first.Kind || style.Properties.Malformed)
                return false;
            found ??= style.Properties.Script;
            if (style.Base == noBase)
            {
                script = found;
                return true;
            }
            index = style.Base;
        }
        return false;
    }

    private static int U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
    private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
}
