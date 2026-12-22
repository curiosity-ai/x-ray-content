// Port of xberg-native-pdf `src/fonts/cid_cmap.rs`: the character code -> CID map of a Type0
// font whose /Encoding is an embedded CMap stream (ISO 32000-1 §9.7.5.3), and of
// `font_dict.rs`'s predefined Unicode-keyed CMap names.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using XRay.Content.Core;

namespace XRay.Content.Internal.PdfOxide.Fonts;

/// <summary>Character code to CID, with the code widths the CMap's code space declares.</summary>
internal sealed partial class OxCidCMap
{
    private readonly record struct CodespaceRange(uint Low, uint High, int Bytes);
    private readonly record struct CidRange(uint Start, uint End, ushort StartCid);

    private const int MaxEntries = 1_000_000;

    private readonly Dictionary<uint, ushort> _chars = new();
    private readonly List<CidRange> _ranges = new();
    private readonly List<CodespaceRange> _codespace = new();
    private readonly Dictionary<uint, ushort?> _memo = new();
    private int[] _widths = [];

    public bool IsEmpty => _chars.Count == 0 && _ranges.Count == 0;

    /// <summary>The distinct code lengths of the code space, shortest first.</summary>
    public ReadOnlySpan<int> CodespaceWidths => _widths;

    public ushort? Lookup(uint code)
    {
        if (_chars.TryGetValue(code, out ushort cid)) return cid;
        // Ranges may overlap and the first one wins, so they are walked, once per distinct code.
        if (_memo.TryGetValue(code, out ushort? known)) return known;
        ushort? found = null;
        foreach (CidRange r in _ranges)
        {
            if (code < r.Start || code > r.End || code - r.Start > ushort.MaxValue) continue;
            found = unchecked((ushort)(r.StartCid + (code - r.Start)));
            break;
        }
        if (_memo.Count < 1 << 16) _memo[code] = found;
        return found;
    }

    /// <summary>How many bytes the code at <paramref name="pos"/> takes.</summary>
    public int CodeLength(ReadOnlySpan<byte> bytes, int pos)
    {
        int remaining = bytes.Length - pos;
        if (remaining <= 0) return 0;
        if (_widths.Length == 0) return 1;
        foreach (int width in _widths)
        {
            if (width > remaining) continue;
            uint code = 0;
            for (int i = 0; i < width; i++) code = (code << 8) | bytes[pos + i];
            foreach (CodespaceRange r in _codespace)
            {
                if (r.Bytes == width && code >= r.Low && code <= r.High) return width;
            }
        }
        return Math.Min(_widths[0], remaining);
    }

    /// <summary>Parse an /Encoding CMap stream; null when it holds no code to CID mapping.</summary>
    public static OxCidCMap? Parse(byte[] data)
    {
        string content = Encoding.UTF8.GetString(data);
        var map = new OxCidCMap();

        foreach (string line in SectionLines(content, "begincodespacerange", "endcodespacerange"))
        {
            Match m = PairRegex().Match(line);
            if (!m.Success || map._codespace.Count >= 256) continue;
            int digits = Math.Max(m.Groups[1].Length, m.Groups[2].Length);
            if (TryHex(m.Groups[1].Value, out uint low) && TryHex(m.Groups[2].Value, out uint high) && low <= high)
                map._codespace.Add(new CodespaceRange(low, high, Math.Clamp((digits + 1) / 2, 1, 4)));
        }
        var widths = new SortedSet<int>();
        foreach (CodespaceRange r in map._codespace) widths.Add(r.Bytes);
        map._widths = [.. widths];

        foreach (string line in SectionLines(content, "begincidchar", "endcidchar"))
        {
            foreach (Match m in CharRegex().Matches(line))
            {
                if (map._chars.Count >= MaxEntries) break;
                if (TryHex(m.Groups[1].Value, out uint code)
                    && ushort.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ushort cid))
                    map._chars[code] = cid;
            }
        }

        // The ranges are searched one by one, so their number is what bounds a lookup.
        foreach (string line in SectionLines(content, "begincidrange", "endcidrange"))
        {
            if (map._ranges.Count >= 1 << 14) break;
            Match m = RangeRegex().Match(line);
            if (m.Success && TryHex(m.Groups[1].Value, out uint start) && TryHex(m.Groups[2].Value, out uint end)
                && start <= end
                && ushort.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ushort cid))
                map._ranges.Add(new CidRange(start, end, cid));
        }

        return map.IsEmpty ? null : map;
    }

    private static IEnumerable<string> SectionLines(string content, string begin, string end)
    {
        int pos = 0;
        while (true)
        {
            int start = content.IndexOf(begin, pos, StringComparison.Ordinal);
            if (start < 0) yield break;
            start += begin.Length;
            int stop = content.IndexOf(end, start, StringComparison.Ordinal);
            if (stop < 0) yield break;
            pos = stop + end.Length;
            foreach (string raw in content[start..stop].Split('\n'))
            {
                Cancel.ThrowIfRequested();
                string line = raw.Trim();
                if (line.Length > 0 && line[0] != '%') yield return line;
            }
        }
    }

    private static bool TryHex(string s, out uint value) =>
        uint.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);

    [GeneratedRegex(@"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>")]
    private static partial Regex PairRegex();

    [GeneratedRegex(@"<([0-9A-Fa-f]+)>\s*(\d+)")]
    private static partial Regex CharRegex();

    [GeneratedRegex(@"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*(\d+)")]
    private static partial Regex RangeRegex();
}

/// <summary>The predefined CMaps whose codes are Unicode values (ISO 32000-1 Table 118).</summary>
internal static class OxUnicodeKeyedCMaps
{
    private static readonly string[] Prefixes = ["UniGB-", "UniJIS-", "UniCNS-", "UniKS-"];

    /// <summary>A <c>-UCS2-</c> or <c>-UTF16-</c> CMap of one of the four Adobe collections.</summary>
    public static bool IsTwoByte(string name) => HasForm(name, "UCS2-") || HasForm(name, "UTF16-");

    /// <summary>A <c>-UTF8-</c> CMap of one of the four Adobe collections.</summary>
    public static bool IsUtf8(string name) => HasForm(name, "UTF8-");

    private static bool HasForm(string name, string form)
    {
        foreach (string prefix in Prefixes)
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string rest = name[prefix.Length..];
            return rest.StartsWith(form, StringComparison.Ordinal) && rest[form.Length..] is "H" or "V";
        }
        return false;
    }

    /// <summary>The CID an Adobe collection gives a Unicode value, the lowest where several share it.</summary>
    public static ushort? UnicodeToCid(string cmapName, OxCIDSystemInfo? info, uint unicode)
    {
        int collection = info?.Ordering switch
        {
            "GB1" => 0,
            "Japan1" => 1,
            "CNS1" => 2,
            "Korea1" => 3,
            _ => Array.FindIndex(Prefixes, p => cmapName.StartsWith(p, StringComparison.Ordinal)),
        };
        if (collection < 0) return null;
        return Reverse[collection].Value.TryGetValue(unicode, out ushort cid) ? cid : null;
    }

    private static readonly Lazy<Dictionary<uint, ushort>>[] Reverse =
    [
        new(() => Build(OxCidMappings.LookupAdobeGb1)),
        new(() => Build(OxCidMappings.LookupAdobeJapan1)),
        new(() => Build(OxCidMappings.LookupAdobeCns1)),
        new(() => Build(OxCidMappings.LookupAdobeKorea1)),
    ];

    private static Dictionary<uint, ushort> Build(Func<ushort, uint?> forward)
    {
        var map = new Dictionary<uint, ushort>();
        for (int cid = 0; cid <= ushort.MaxValue; cid++)
        {
            if (forward((ushort)cid) is { } unicode) map.TryAdd(unicode, (ushort)cid);
        }
        return map;
    }

    /// <summary>The Unicode value of a character code made of its UTF-8 bytes.</summary>
    public static uint? ScalarOfUtf8Code(uint code)
    {
        Span<byte> bytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, code);
        int start = 0;
        while (start < 3 && bytes[start] == 0) start++;
        ReadOnlySpan<byte> significant = bytes[start..];
        return Rune.DecodeFromUtf8(significant, out Rune rune, out int used) == System.Buffers.OperationStatus.Done
            && used == significant.Length
            ? (uint)rune.Value
            : null;
    }
}
