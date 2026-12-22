// Port of `document/tables/source_ownership/visible_paint.rs`.
using System;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Content;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// The bounds of a page that is nothing but plain strokes and text. With no clip, graphics state or colour space on
/// it, the media box is the only thing that can hide a rule, so what the content stream draws is what a reader sees.
/// </summary>
internal static class PdfPlainPage
{
    private const int MaxContentBytes = 64 * 1024;
    private const int MaxOperators = 2048;
    private const int MaxDepth = 16;
    private const int MaxFonts = 32;
    private const int MinRules = 21;

    /// <summary>The media box of a page, or null where anything on the page could hide a part of it.</summary>
    public static OxRect? Bounds(PdfDocument doc, int page)
    {
        if (page < 0 || page >= doc.Pages.Count || doc.IsEncrypted) return null;
        var dict = doc.Pages[page];
        if (dict.Has("Annots") || dict.Has("Group") || dict.Has("UserUnit") || (doc.Resolve(dict.Get("Rotate")).AsLong() ?? 0) != 0
            || Box(doc, dict.Get("MediaBox")) is not { } media)
            return null;
        if (dict.Get("CropBox") is { } cropBox
            && (Box(doc, cropBox) is not { } crop || crop.X != media.X || crop.Y != media.Y
                || crop.Width != media.Width || crop.Height != media.Height))
            return null;
        if (doc.Resolve(dict.Get("Contents")) is not PdfStream stream || stream.RawData.Length > MaxContentBytes
            || stream.Dict.Has("DecodeParms")
            || (stream.Dict.Get("Filter") is { } filter && doc.Resolve(filter).AsName() != "FlateDecode"))
            return null;
        var resources = doc.Resolve(dict.Get("Resources")).AsDict();
        if (resources is null || resources.Has("ColorSpace") || resources.Has("ExtGState") || resources.Has("Properties")
            || doc.Resolve(resources.Get("Font")).AsDict() is not { } fonts || fonts.Map.Count > MaxFonts)
            return null;
        foreach (var font in fonts.Map.Values)
            if (doc.Resolve(doc.Resolve(font).AsDict()?.Get("Subtype")).AsName() is not ("Type1" or "TrueType")) return null;

        byte[] content = doc.GetPageContent(page);
        return content.Length <= MaxContentBytes && IsWhole(stream.RawData, content, stream.Dict.Has("Filter")) && IsPlain(content, fonts.Has)
            ? media : null;
    }

    /// <summary>
    /// Whether the decoded content is all of the stored stream (`matches_source_stream`): a deflated one ends with the
    /// checksum of its content, which neither a cut stream nor one with bytes behind it does.
    /// </summary>
    internal static bool IsWhole(ReadOnlySpan<byte> raw, ReadOnlySpan<byte> content, bool deflated)
    {
        if (!deflated) return raw.SequenceEqual(content);
        if (raw.Length < 6) return false;
        uint a = 1, b = 0;
        foreach (byte value in content)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(raw[^4..]) == ((b << 16) | a);
    }

    private static OxRect? Box(PdfDocument doc, PdfObject? value)
    {
        if (doc.Resolve(value).AsArray() is not { Items.Count: 4 } box) return null;
        Span<float> at = stackalloc float[4];
        for (int i = 0; i < 4; i++)
        {
            if (doc.Resolve(box.Items[i]).AsNumber() is not { } n || !float.IsFinite((float)n)) return null;
            at[i] = (float)n;
        }
        return at[2] == at[0] || at[3] == at[1] ? null : new OxRect(at[0], at[1], at[2] - at[0], at[3] - at[1]);
    }

    /// <summary>Whether a content stream only strokes single dark lines and shows dark text, and strokes enough of them for a wide grid.</summary>
    internal static bool IsPlain(byte[] content, Func<string, bool> knownFont)
    {
        int saved = 0, marked = 0, points = 0, rules = 0;
        bool inText = false;

        static bool Dark(float r, float g, float b) => PdfRuledTables.IsDarkOnWhite(new OxColor(r, g, b));
        static bool Change(ref int depth, int by)
        {
            depth += by;
            return depth is >= 0 and <= MaxDepth;
        }

        bool Path(OxOperator op)
        {
            if (inText) return false;
            switch (op)
            {
                case OxOperator.SaveState: return points == 0 && Change(ref saved, 1);
                case OxOperator.RestoreState: return points == 0 && Change(ref saved, -1);
                case OxOperator.MoveTo m when points == 0: points = 1; return float.IsFinite(m.X) && float.IsFinite(m.Y);
                case OxOperator.LineTo l when points == 1: points = 2; return float.IsFinite(l.X) && float.IsFinite(l.Y);
                case OxOperator.Stroke when points == 2: points = 0; rules++; return true;
                case OxOperator.Cm c:
                    return points == 0 && c.B == 0f && c.C == 0f && c.A > 0f && c.D > 0f && float.IsFinite(c.A)
                        && float.IsFinite(c.D) && float.IsFinite(c.E) && float.IsFinite(c.F);
                case OxOperator.SetLineWidth w: return float.IsFinite(w.Width) && w.Width > 0f;
                case OxOperator.SetLineCap or OxOperator.SetLineJoin: return true;
                case OxOperator.SetStrokeGray g: return Dark(g.Gray, g.Gray, g.Gray);
                case OxOperator.SetStrokeRgb c: return Dark(c.R, c.G, c.B);
                default: return false;
            }
        }

        bool Text(OxOperator op)
        {
            switch (op)
            {
                case OxOperator.BeginMarkedContent m: return m.Tag != "OC" && Change(ref marked, 1);
                case OxOperator.BeginMarkedContentDict m:
                    return m.Tag != "OC" && m.Properties is OxOperand.Dict d && !d.Entries.ContainsKey("OC") && Change(ref marked, 1);
                case OxOperator.EndMarkedContent: return Change(ref marked, -1);
                case OxOperator.BeginText: if (inText || points != 0) return false; inText = true; return true;
                case OxOperator.EndText: if (!inText) return false; inText = false; return true;
                case OxOperator.SetFillGray g: return Dark(g.Gray, g.Gray, g.Gray);
                case OxOperator.SetFillRgb c: return Dark(c.R, c.G, c.B);
                case OxOperator.Tf f: return inText && float.IsFinite(f.Size) && f.Size > 0f && knownFont(f.Font);
                case OxOperator.Tr r: return inText && r.Render == 0;
                case OxOperator.Td or OxOperator.TD or OxOperator.Tm or OxOperator.TStar or OxOperator.Tj or OxOperator.TJ
                    or OxOperator.Tc or OxOperator.Tw or OxOperator.Tz or OxOperator.TL or OxOperator.Ts:
                    return inText;
                default: return false;
            }
        }

        return OxContentParser.VisitComplete(content, MaxOperators, op => Path(op) || Text(op))
            && saved == 0 && marked == 0 && !inText && points == 0 && rules >= MinRules;
    }
}
