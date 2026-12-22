// Port of xberg-native-pdf `src/fonts/unmapped_minus.rs`.
using System;
using System.Collections.Generic;

namespace XRay.Content.Internal.PdfOxide.Fonts;

/// <summary>
/// The minus sign of a TeX symbol subset whose code has no name anywhere: recognised by its
/// outline, a single thin rectangle on the mathematical axis.
/// </summary>
internal static class OxUnmappedMinus
{
    private const int MaxFontBytes = 1024 * 1024;
    private const int SymbolicFlag = 1 << 2;
    private const int NonsymbolicFlag = 1 << 5;

    public static bool IsMinus(OxFontInfo font, uint code)
    {
        if (font.Subtype != "Type1" || code is not (<= 8 or 11 or 12 or (>= 14 and <= 31))) return false;
        if (font.Flags is not { } flags || (flags & (SymbolicFlag | NonsymbolicFlag)) != SymbolicFlag) return false;
        if (font.CffGidMap is null || !font.CffGidMap.TryGetValue((byte)code, out ushort gid) || gid == 0) return false;
        if (font.EmbeddedFontData is not { } data || data.Length > MaxFontBytes) return false;

        ReadOnlySpan<byte> charString = OxCffEncoding.CharStringOf(data, gid);
        double scale = OxCffEncoding.FontMatrixScale(OxCffEncoding.CffTable(data)) ?? 0.001;
        return Outline(charString) is { } points && IsMathBar(points, 1.0 / scale);
    }

    /// <summary>
    /// The corners of a glyph drawn as one closed polygon of straight lines; null for any other
    /// outline, one that calls a subroutine included.
    /// </summary>
    private static List<(double X, double Y)>? Outline(ReadOnlySpan<byte> code)
    {
        var points = new List<(double X, double Y)>();
        var stack = new List<double>();
        double x = 0, y = 0;
        int hints = 0;
        bool started = false;

        bool Line(double dx, double dy)
        {
            if (!started || points.Count >= 5) return false;
            x += dx;
            y += dy;
            points.Add((x, y));
            return true;
        }

        for (int i = 0; i < code.Length;)
        {
            byte b = code[i++];
            if (b >= 32 || b == 28)
            {
                if (stack.Count >= 48) return null;
                if (b == 28)
                {
                    if (i + 2 > code.Length) return null;
                    stack.Add((short)((code[i] << 8) | code[i + 1]));
                    i += 2;
                }
                else if (b <= 246)
                {
                    stack.Add(b - 139);
                }
                else if (b <= 254)
                {
                    if (i >= code.Length) return null;
                    int low = code[i++];
                    stack.Add(b <= 250 ? (b - 247) * 256 + low + 108 : -(b - 251) * 256 - low - 108);
                }
                else
                {
                    if (i + 4 > code.Length) return null;
                    stack.Add(((code[i] << 24) | (code[i + 1] << 16) | (code[i + 2] << 8) | code[i + 3]) / 65536.0);
                    i += 4;
                }
                continue;
            }

            switch (b)
            {
                case 1 or 3 or 18 or 23: // stems
                    hints += stack.Count / 2;
                    break;
                case 19 or 20: // hintmask, cntrmask: the operands left over are stems
                    hints += stack.Count / 2;
                    i += (hints + 7) / 8;
                    break;
                case 21 or 22 or 4: // rmoveto, hmoveto, vmoveto; a width may come first
                    if (started || stack.Count < (b == 21 ? 2 : 1)) return null;
                    started = true;
                    if (b == 21) { x += stack[^2]; y += stack[^1]; }
                    else if (b == 22) x += stack[^1];
                    else y += stack[^1];
                    points.Add((x, y));
                    break;
                case 5: // rlineto
                    if (stack.Count == 0 || stack.Count % 2 != 0) return null;
                    for (int k = 0; k < stack.Count; k += 2)
                        if (!Line(stack[k], stack[k + 1])) return null;
                    break;
                case 6 or 7: // hlineto, vlineto: alternating
                    if (stack.Count == 0) return null;
                    bool horizontal = b == 6;
                    foreach (double d in stack)
                    {
                        if (!Line(horizontal ? d : 0, horizontal ? 0 : d)) return null;
                        horizontal = !horizontal;
                    }
                    break;
                case 14: // endchar
                    return started ? points : null;
                default:
                    return null;
            }
            stack.Clear();
        }
        return null;
    }

    private static bool IsMathBar(List<(double X, double Y)> points, double unitsPerEm)
    {
        int count = points.Count == 5 && points[0] == points[4] ? 4 : points.Count;
        if (count != 4) return false;
        for (int i = 0; i < 4; i++)
        {
            var (cx, cy) = points[i];
            var (nx, ny) = points[(i + 1) % 4];
            if (cx == nx == (cy == ny)) return false;
            for (int k = 0; k < i; k++)
                if (points[k] == points[i]) return false;
        }

        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        for (int i = 0; i < 4; i++)
        {
            minX = Math.Min(minX, points[i].X);
            maxX = Math.Max(maxX, points[i].X);
            minY = Math.Min(minY, points[i].Y);
            maxY = Math.Max(maxY, points[i].Y);
        }
        double width = (maxX - minX) / unitsPerEm;
        double thickness = (maxY - minY) / unitsPerEm;
        double axis = (minY + maxY) / (2 * unitsPerEm);
        return width is >= 0.3 and <= 0.9 && thickness is >= 0.015 and <= 0.09 && axis is >= 0.15 and <= 0.4
            && width >= thickness * 6 && minX >= 0 && maxX <= unitsPerEm;
    }
}
