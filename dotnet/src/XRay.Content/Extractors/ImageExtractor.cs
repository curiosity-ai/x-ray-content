// Ported from Rust `crates/xberg/src/extractors/image.rs` + `extraction/image.rs`.
//
// Metadata/EXIF only — recognition is not done here (the port runs OCR as a later pass). This
// mirrors the Rust `config.effective_disable_ocr()` branch: build a metadata-only document
// carrying an Image element plus `ImageMetadata` (width, height, format, exif), attaching the
// image's bytes when `config.needs_image_data()`. Dimensions and format come from
// the file's own headers (ImageHeader — no pixel is decoded and no native library is loaded);
// EXIF from the TIFF block they carry (see ExifReader).

using XRay.Content.Core;
using XRay.Content.Internal.Exif;
using XRay.Content.Internal.Geo;
using XRay.Content.Internal.Heif;
using XRay.Content.Internal.Imaging;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>Image metadata extractor (PNG/JPEG/WebP/BMP/TIFF/GIF). No OCR.</summary>
public sealed class ImageExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[]
    {
        "image/png",
        "image/jpeg",
        "image/jpg",
        "image/pjpeg",
        "image/webp",
        "image/bmp",
        "image/x-bmp",
        "image/x-ms-bmp",
        "image/tiff",
        "image/x-tiff",
        "image/gif",

        // HEIF-family containers. The raster header reader cannot read these, so their metadata comes from
        // the container description instead; see HeifContainer for what that does and does not
        // cover.
        "image/heic",
        "image/heic-sequence",
        "image/heif",
        "image/heif-sequence",
        "image/avif",
    };

    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        byte[] bytes = content.ToArray();
        EnforceImagePageLimit(bytes, mimeType, config.SecurityLimits);
        var imageMeta = HeifContainer.IsHeifContainer(bytes)
            ? HeifMetadata(bytes)
            : RasterMetadata(bytes);

        // build_image_internal_document(None, attach_image), where upstream's attach_image is
        // `Some(extracted_image)` when config.needs_image_data() and None otherwise.
        var builder = new InternalDocumentBuilder("image");
        var tiff = TiffFile.Open(bytes);
        var (frames, broken) = tiff?.Walk(TiffFile.DefaultMaxFrames) ?? default;
        bool readByFrame = frames is { Count: > 1 } || frames is { Count: 1 } && broken is not null;

        if (config.NeedsImageData() && readByFrame)
        {
            PushFrames(builder, tiff!, frames!, bytes.Length, imageMeta);
        }
        else if (config.NeedsImageData())
        {
            bool measured = imageMeta.Width > 0 && imageMeta.Height > 0;

            builder.PushImage(null, new ExtractedImage
            {
                Data = bytes,
                Format = imageMeta.Format,
                ImageIndex = 0,
                // Left unset when the dimensions could not be read — a HEIF container's often
                // cannot — because zero would read as "smaller than the floor" to the OCR pass's
                // size filter and skip the image, where unknown means "recognise it anyway".
                Width = measured ? imageMeta.Width : null,
                Height = measured ? imageMeta.Height : null,
                IsMask = false,
                // image_kind::classify is skipped, as in the other extractors: the classifier is
                // not ported, so ImageKind / KindConfidence stay null.
            }, null, null);
        }
        else
        {
            // push_image_placeholder: an Image element referencing index 0 with nothing behind it.
            var kind = ElementKind.Image(0);
            builder.PushElement(new InternalElement
            {
                Id = InternalElementId.Generate(kind.Discriminant(), "", null, 0),
                Kind = kind,
                Text = "",
                Depth = 0,
                Layer = ContentLayer.Body,
            });
        }

        var doc = builder.Build();
        doc.Metadata = new Metadata { Format = FormatMetadata.Image(imageMeta) };
        doc.MimeType = mimeType;
        if (tiff is not null && GeoTiff.Read(tiff) is { } georeferencing)
            doc.Metadata.Additional["geotiff_summary"] = System.Text.Json.JsonSerializer.SerializeToElement(georeferencing);
        if (readByFrame)
        {
            doc.Metadata.Pages = new PageStructure { TotalCount = (uint)frames!.Count, UnitType = PageUnitType.Page };
            if (broken is not null)
                doc.ProcessingWarnings.Add(new ProcessingWarning
                {
                    Source = FrameWarningSource,
                    Message = $"TIFF frame {frames.Count + 1} and any frames after it were not read: {broken}; {frames.Count} frames were read",
                });
        }

        return doc;
    }

    private const string FrameWarningSource = "tiff_frames";

    /// <summary>One image per TIFF frame, on the page of its number (<c>image_tiff_frames.rs</c>).</summary>
    private static void PushFrames(
        InternalDocumentBuilder builder, TiffFile tiff, List<ulong> frames, long fileSize, ImageMetadata file)
    {
        // Frames may share their pixels, so the copies together are held to twice the file.
        long budget = fileSize * 2 + 65_536;
        int dropped = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            Cancel.ThrowIfRequested();
            byte[]? data = tiff.ExtractFrame(frames[i], budget);
            budget -= data?.Length ?? 0;
            if (data is null) dropped++;
            var (width, height) = ImageHeader.TiffFrameSize(tiff, frames[i]);
            bool measured = width > 0 && height > 0;
            uint page = (uint)i + 1;
            builder.PushImage(null, new ExtractedImage
            {
                Data = data ?? [],
                Format = file.Format,
                ImageIndex = (uint)i,
                PageNumber = page,
                Width = measured ? (uint)width : file.Width,
                Height = measured ? (uint)height : file.Height,
            }, page, null);
        }
        if (dropped > 0)
            builder.AddWarning(new ProcessingWarning
            {
                Source = FrameWarningSource,
                Message = $"{dropped} TIFF frames could not be copied out of the file; their image bytes were dropped and their page placeholders kept",
            });
    }

    /// <summary>
    /// Reject a multi-frame TIFF whose frame count exceeds the configured ceiling.
    /// </summary>
    /// <remarks>
    /// A page here is a TIFF frame; every other supported raster format is single-frame, so the
    /// check is scoped to TIFF. Frames are counted from the header alone — no raster data is
    /// decoded. A file that will not identify is left to the extraction path to report, rather than
    /// turned into a spurious page-limit rejection that masks the real error.
    /// </remarks>
    private static void EnforceImagePageLimit(byte[] bytes, string mimeType, SecurityLimits? limits)
    {
        if (limits?.MaxPages is null) return;
        if (!mimeType.Contains("tiff", StringComparison.OrdinalIgnoreCase)) return;

        int frameCount;
        try { frameCount = ImageHeader.Read(bytes).FrameCount; }
        catch (InvalidDataException) { return; }

        DocumentLimits.EnforcePageCount(frameCount, limits);
    }

    private static ImageMetadata RasterMetadata(byte[] bytes)
    {
        ImageHeader header = ImageHeader.Read(bytes);
        return new ImageMetadata
        {
            Width = (uint)header.Width,
            Height = (uint)header.Height,
            Format = header.Format,
            Exif = ExifReader.Extract(header.Exif.Span),
        };
    }

    /// <summary>
    /// Metadata for a HEIF-family container, read from its description rather than its pixels.
    /// </summary>
    /// <remarks>
    /// Upstream reports the dimensions libheif hands back after decoding; those are the coded
    /// extent with the clean aperture and rotation applied, which is exactly what the container
    /// itself states, so no picture has to be decoded to agree with it.
    /// </remarks>
    private static ImageMetadata HeifMetadata(byte[] bytes)
    {
        var info = HeifContainer.TryRead(bytes)
            ?? throw new InvalidDataException("Failed to read HEIF container metadata");

        return new ImageMetadata
        {
            Width = info.Width,
            Height = info.Height,
            Format = "HEIF",
            // A file with no EXIF item yields an empty map, the same as a raster image
            // whose profile is absent.
            Exif = ExifReader.Extract(info.Exif is { Length: > 0 } exif ? exif : ReadOnlySpan<byte>.Empty),
        };
    }
}
