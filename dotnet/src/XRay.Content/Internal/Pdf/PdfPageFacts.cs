// Ported from crates/xberg/src/types/coordinate_frame.rs, crates/xberg/src/pdf/scan_detect.rs
// (fabricated_char_counts, fabricated_provenance_page_indices_from_counts) and
// crates/xberg/src/pdf/native/metadata.rs (ocr_routing_pages).
using System.Text.Json;
using System.Text.Json.Serialization;
using XRay.Content.Core;
using XRay.Content.Internal.PdfOxide;
using XRay.Content.Internal.PdfOxide.Fonts;
using XRay.Content.Types;

namespace XRay.Content.Internal.Pdf;

/// <summary>What the metadata says of each page: the coordinates its boxes use, and whether its text can be believed.</summary>
internal static class PdfPageFacts
{
    private const double MinUnmappedShare = 0.5;
    private const int MinCharacters = 64;

    /// <summary>The characters of a page, and those whose font says nothing about what its codes mean.</summary>
    internal static (int Unmapped, int Total) MappingCounts(List<OxTextSpan> spans)
    {
        int unmapped = 0, total = 0;
        foreach (var span in spans)
        {
            int characters = 0;
            foreach (var rune in span.Text.EnumerateRunes()) if (!System.Text.Rune.IsWhiteSpace(rune)) characters++;
            total += characters;
            if (span.Provenance == OxMappingProvenance.Fallback) unmapped += characters;
        }
        return (unmapped, total);
    }

    /// <summary>One-based numbers of the pages at least half of whose text (of 64 characters or more) has no mapping.</summary>
    internal static List<uint> UnmappedPages(PdfDocument pdf)
    {
        var pages = new List<uint>();
        foreach (var (page, (unmapped, total)) in pdf.MappingCounts)
            if (total >= MinCharacters && unmapped >= total * MinUnmappedShare) pages.Add((uint)page + 1);
        pages.Sort();
        return pages;
    }

    /// <summary>
    /// <c>pdf_page_coordinate_frames</c>: each page's MediaBox and <c>/Rotate</c>. A page whose box has no extent or
    /// whose rotation is not a quarter turn is left out rather than described wrongly.
    /// </summary>
    internal static JsonElement CoordinateFrames(PdfDocument pdf)
    {
        var frames = new List<Frame>(pdf.PageCount);
        for (int i = 0; i < pdf.PageCount; i++)
        {
            Cancel.Every(i, 0xFF);
            if (Rotation(pdf, i) is not { } rotation) continue;
            var (llx, lly, urx, ury) = pdf.GetPageMediaBox(i);
            float width = (float)urx - (float)llx, height = (float)ury - (float)lly;
            if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 0f || height <= 0f) continue;
            frames.Add(new Frame(i + 1, (float)llx, (float)lly, width, height, "point", "bottom_left", rotation));
        }
        return JsonSerializer.SerializeToElement(frames);
    }

    private sealed record Frame(
        [property: JsonPropertyName("page_number")] int PageNumber,
        [property: JsonPropertyName("origin_x"), JsonConverter(typeof(SerdeDoubleConverter))] double OriginX,
        [property: JsonPropertyName("origin_y"), JsonConverter(typeof(SerdeDoubleConverter))] double OriginY,
        [property: JsonPropertyName("width"), JsonConverter(typeof(SerdeDoubleConverter))] double Width,
        [property: JsonPropertyName("height"), JsonConverter(typeof(SerdeDoubleConverter))] double Height,
        [property: JsonPropertyName("unit")] string Unit,
        [property: JsonPropertyName("origin")] string Origin,
        [property: JsonPropertyName("clockwise_rotation")] int ClockwiseRotation);

    private static int? Rotation(PdfDocument pdf, int page)
    {
        if (!pdf.Pages[page].Has("Rotate")) return 0;
        if (pdf.Resolve(pdf.Pages[page].Get("Rotate")).AsNumber() is not { } raw || raw % 90 != 0) return null;
        return (int)((raw % 360 + 360) % 360);
    }
}
