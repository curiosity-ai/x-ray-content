using System.Buffers.Binary;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Ooxml;

namespace XRay.Content.Internal.Doc;

/// <summary>A paragraph's place in an automatic list.</summary>
/// <param name="Level">Zero-based nesting depth.</param>
/// <param name="Ordered">Whether the level paints numbers rather than bullets.</param>
/// <param name="Label">What Word paints before the paragraph (<c>1.</c>, <c>(b)</c>, <c>3.2</c>), or null for
/// a bullet and a number that cannot be read.</param>
internal sealed record DocListMembership(byte Level, bool Ordered, string? Label);

/// <summary>
/// The list tables of a <c>.doc</c> and the numbers they give its paragraphs, by [MS-DOC] "Determining Level
/// Number of a Paragraph". A list's sequence runs on across the headings between its paragraphs. Ports
/// <c>extraction/doc/list_numbers.rs</c>.
/// </summary>
internal sealed class DocListNumbers
{
    private const int DefinitionsPair = 73, OverridesPair = 74;
    private const int ListLength = 28, OverrideLength = 16, LevelLength = 28, Levels = 9;
    private const byte Bullet = 23, NoMarker = 255;

    /// <summary>A label is painted for every paragraph, so a longer template paints none.</summary>
    private const int MaxTemplate = 64;

    /// <summary>The longest label such a template can paint: its text and nine 15-letter roman numbers.</summary>
    private const int MaxLabel = MaxTemplate + Levels * 15;

    private const int MaxStart = 0x7FFF;

    /// <param name="Format">The numbering scheme.</param>
    /// <param name="Restart">Levels above this one restart its sequence.</param>
    /// <param name="Template">Label text, in which a character up to 8 stands for that level's number.</param>
    private sealed record Level(byte Format, int Start, int Restart, string Template);

    private sealed record LevelOverride(int? Start, Level? Level);

    private sealed record ListOverride(uint List, Dictionary<int, LevelOverride> Levels);

    private readonly Dictionary<uint, List<Level>> _lists = new();
    private readonly List<ListOverride> _overrides = new();

    /// <summary>The number last painted per list and level; absent until the sequence (re)starts.</summary>
    private readonly Dictionary<(uint List, int Level), int> _counters = new();

    /// <summary>A start override applies once, to the first paragraph that uses it.</summary>
    private readonly HashSet<(ushort Override, int Level)> _started = new();

    public static DocListNumbers Build(byte[] word, byte[] table, int pairs)
    {
        var numbers = new DocListNumbers();
        if (!DocPapx.TryReadFcLcb(word, pairs, DefinitionsPair, out int lists, out int listsLength) || lists >= table.Length
            || DocPapx.Pair(word, table, pairs, OverridesPair) is not var (overrides, overridesLength))
            return numbers;
        // The length covers the array of lists only; their levels follow it in the stream.
        numbers.ReadLists(table.AsSpan(lists), listsLength);
        numbers.ReadOverrides(table.AsSpan(overrides, overridesLength));
        return numbers;
    }

    private void ReadLists(ReadOnlySpan<byte> data, int declared)
    {
        if (data.Length < 2) return;
        int count = U16(data, 0), at = 2 + count * ListLength;
        if (at > declared || at > data.Length) return;
        for (int i = 0; i < count; i++)
        {
            Cancel.ThrowIfRequested();
            var list = data.Slice(2 + i * ListLength, ListLength);
            var levels = new List<Level>();
            for (int level = 0; level < ((list[26] & 1) != 0 ? 1 : Levels); level++)
            {
                if (ReadLevel(data, ref at, level) is not { } read) return;
                levels.Add(read);
            }
            _lists[BinaryPrimitives.ReadUInt32LittleEndian(list)] = levels;
        }
    }

    private static Level? ReadLevel(ReadOnlySpan<byte> data, ref int position, int level)
    {
        if (position + LevelLength > data.Length) return null;
        var header = data.Slice(position, LevelLength);
        int at = position + LevelLength + header[24] + header[25];
        if (at + 2 > data.Length) return null;
        int length = U16(data, at);
        at += 2;
        if (at + length * 2 > data.Length) return null;
        position = at + length * 2;
        return new Level(header[4], BinaryPrimitives.ReadInt32LittleEndian(header),
            (header[5] & 0x08) != 0 ? Math.Min((int)header[26], level) : level,
            length > MaxTemplate ? "" : Encoding.Unicode.GetString(data.Slice(at, length * 2)));
    }

    private void ReadOverrides(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) return;
        int count = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data), (uint)(data.Length - 4) / OverrideLength);
        int at = 4 + count * OverrideLength;
        for (int i = 0; i < count && i < ushort.MaxValue; i++)
        {
            Cancel.ThrowIfRequested();
            var record = data.Slice(4 + i * OverrideLength, OverrideLength);
            int levels = record[12];
            var entry = new ListOverride(BinaryPrimitives.ReadUInt32LittleEndian(record), new());
            if (at + 4 > data.Length && levels > 0) return;
            // Each record's data opens with a character position, which some writers pad.
            at += 4;
            if (levels > 0)
                while (at + 4 <= data.Length && BinaryPrimitives.ReadUInt32LittleEndian(data[at..]) == uint.MaxValue) at += 4;
            for (int k = 0; k < levels && at + 5 <= data.Length; k++)
            {
                int start = BinaryPrimitives.ReadInt32LittleEndian(data[at..]);
                byte bits = data[at + 4];
                int level = bits & 0x0F;
                at += 8;
                Level? own = (bits & 0x20) != 0 ? ReadLevel(data, ref at, level) : null;
                if (level < Levels)
                    entry.Levels[level] = new LevelOverride((bits & 0x10) != 0 && start is >= 0 and <= MaxStart ? start : null, own);
            }
            _overrides.Add(entry);
        }
    }

    /// <summary>Count one paragraph; null when it is in no list, or in one that paints no marker.</summary>
    public DocListMembership? Count(DocPapx.ListBinding binding)
    {
        if (binding.Ilfo > _overrides.Count) return null;
        var list = _overrides[binding.Ilfo - 1];
        int level = binding.Ilvl;
        var levels = _lists.GetValueOrDefault(list.List);
        var changed = list.Levels.GetValueOrDefault(level);
        var format = changed?.Level ?? LevelAt(levels, level);

        // The numbers of deeper levels start again.
        for (int deeper = level + 1; deeper < (levels?.Count ?? 0); deeper++)
            if (level < levels![deeper].Restart) _counters.Remove((list.List, deeper));

        var key = (list.List, level);
        if (_started.Add((binding.Ilfo, level)) && changed?.Start is { } start) _counters[key] = start;
        else if (_counters.TryGetValue(key, out int last)) _counters[key] = last + 1;
        else if (format?.Start is >= 0 and <= MaxStart) _counters[key] = format.Start;

        if (format?.Format == NoMarker) return null;
        bool ordered = format?.Format != Bullet;
        return new DocListMembership(binding.Ilvl, ordered, ordered && format is not null ? Label(list.List, levels, format, level) : null);
    }

    private static Level? LevelAt(List<Level>? levels, int level) => level < levels?.Count ? levels[level] : null;

    private string? Label(uint list, List<Level>? levels, Level format, int level)
    {
        if (format.Template.Length == 0) return null;
        var label = new StringBuilder();
        foreach (char c in format.Template)
        {
            if (c >= Levels)
            {
                label.Append(c);
            }
            else
            {
                if ((c == level ? format : LevelAt(levels, c)) is not { } other) return null;
                // A level that has not counted yet shows the number it starts at.
                if (!_counters.TryGetValue((list, c), out int number)) number = other.Start;
                if (number < 0 || Painted(number, other.Format) is not { } painted) return null;
                label.Append(painted);
            }
            if (label.Length > MaxLabel) return null;
        }
        return label.ToString();
    }

    private static string? Painted(int number, byte format)
    {
        string? name = format switch
        {
            0 => "decimal",
            1 => "upperRoman",
            2 => "lowerRoman",
            3 => "upperLetter",
            4 => "lowerLetter",
            22 => "decimalZero",
            _ => null,
        };
        return name is null ? null : DocxNumbering.FormatCounter(number, name);
    }

    private static int U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
}
