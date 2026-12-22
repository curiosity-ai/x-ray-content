// Port of xberg-native-pdf `src/fonts/ligature_components.rs`, with a GSUB reader for the one
// lookup type it needs (OpenType GSUB, lookup type 4, behind type 7 extensions as well).
using System;
using System.Collections.Generic;
using System.Text;

namespace XRay.Content.Internal.PdfOxide.Fonts;

/// <summary>The letters of a ligature glyph, by the font's own substitution rules.</summary>
internal static class OxLigatureComponents
{
    /// <summary>A lookup has a few hundred rules; a table that claims more is walked no further.</summary>
    private const int MaxRules = 1 << 16;

    /// <summary>
    /// Every ligature glyph of the font's letter features with the glyphs it replaces, each rule in
    /// table order.
    /// </summary>
    public static Dictionary<ushort, List<ushort[]>> Rules(byte[] font)
    {
        var rules = new Dictionary<ushort, List<ushort[]>>();
        int gsub = FindTable(font, "GSUB");
        if (gsub < 0) return rules;
        int features = gsub + U16(font, gsub + 6), lookups = gsub + U16(font, gsub + 8);

        var indices = new SortedSet<int>();
        int featureCount = U16(font, features);
        for (int i = 0; i < featureCount; i++)
        {
            int record = features + 2 + i * 6;
            if (record + 6 > font.Length) break;
            if (Encoding.ASCII.GetString(font, record, 4) is not ("liga" or "clig" or "dlig" or "hlig")) continue;
            int feature = features + U16(font, record + 4);
            int n = U16(font, feature + 2);
            for (int k = 0; k < n && feature + 6 + k * 2 <= font.Length; k++) indices.Add(U16(font, feature + 4 + k * 2));
        }

        int budget = MaxRules, lookupCount = U16(font, lookups);
        foreach (int index in indices)
        {
            if (index >= lookupCount) continue;
            int lookup = lookups + U16(font, lookups + 2 + index * 2);
            int type = U16(font, lookup), subtables = U16(font, lookup + 4);
            for (int s = 0; s < subtables && budget > 0 && lookup + 8 + s * 2 <= font.Length; s++)
            {
                budget--;
                int subtable = lookup + U16(font, lookup + 6 + s * 2);
                if (type == 7)
                {
                    if (U16(font, subtable + 2) != 4) continue;
                    long far = subtable + (((long)U16(font, subtable + 4) << 16) | (uint)U16(font, subtable + 6));
                    if (far >= font.Length) continue;
                    subtable = (int)far;
                }
                else if (type != 4)
                {
                    continue;
                }
                ReadSubtable(font, subtable, rules, ref budget);
            }
        }
        return rules;
    }

    private static void ReadSubtable(byte[] font, int at, Dictionary<ushort, List<ushort[]>> rules, ref int budget)
    {
        if (U16(font, at) != 1) return;
        List<ushort> firsts = Coverage(font, at + U16(font, at + 2));
        int sets = Math.Min(U16(font, at + 4), firsts.Count);
        for (int i = 0; i < sets; i++)
        {
            int set = at + U16(font, at + 6 + i * 2);
            int count = U16(font, set);
            for (int k = 0; k < count && budget > 0; k++, budget--)
            {
                int ligature = set + U16(font, set + 2 + k * 2);
                int components = U16(font, ligature + 2);
                if (components is 0 or > 16 || ligature + 2 + components * 2 > font.Length) continue;
                var glyphs = new ushort[components];
                glyphs[0] = firsts[i];
                for (int c = 1; c < components; c++) glyphs[c] = (ushort)U16(font, ligature + 2 + c * 2);
                ushort gid = (ushort)U16(font, ligature);
                if (!rules.TryGetValue(gid, out List<ushort[]>? list)) rules[gid] = list = [];
                list.Add(glyphs);
            }
        }
    }

    private static List<ushort> Coverage(byte[] font, int at)
    {
        var glyphs = new List<ushort>();
        int format = U16(font, at), count = U16(font, at + 2);
        for (int i = 0; i < count; i++)
        {
            if (format == 1)
            {
                if (at + 6 + i * 2 > font.Length) break;
                glyphs.Add((ushort)U16(font, at + 4 + i * 2));
            }
            else if (format == 2)
            {
                int range = at + 4 + i * 6;
                if (range + 6 > font.Length) break;
                for (int g = U16(font, range); g <= U16(font, range + 2) && glyphs.Count <= ushort.MaxValue; g++) glyphs.Add((ushort)g);
            }
        }
        return glyphs;
    }

    private static int FindTable(byte[] font, string tag)
    {
        int tables = U16(font, 4);
        for (int i = 0; i < tables; i++)
        {
            int record = 12 + i * 16;
            if (record + 16 > font.Length) return -1;
            if (Encoding.ASCII.GetString(font, record, 4) != tag) continue;
            long offset = ((long)U16(font, record + 8) << 16) | (uint)U16(font, record + 10);
            return offset < font.Length ? (int)offset : -1;
        }
        return -1;
    }

    /// <summary>A big-endian 16-bit value, 0 past the end of the font.</summary>
    private static int U16(byte[] font, int at) =>
        at >= 0 && at + 2 <= font.Length ? (font[at] << 8) | font[at + 1] : 0;
}
