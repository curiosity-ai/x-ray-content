// Ported from crates/xberg/src/types/annotations.rs, plus the fields a consumer of this port
// asked for beyond upstream's model (flags, creation date, link destination, page size).
using System.Text.Json.Serialization;

namespace XRay.Content.Types;

/// <summary>Type of PDF annotation. Serialized as a bare snake_case string.</summary>
public enum PdfAnnotationType
{
    /// <summary>Sticky note or free-text annotation.</summary>
    Text,
    Highlight,
    Link,
    Stamp,
    Underline,
    StrikeOut,
    Squiggly,
    Ink,
    Square,
    Circle,
    Polygon,
    PolyLine,
    Line,
    Caret,
    FileAttachment,
    Sound,
    Movie,
    Other,
}

/// <summary>A PDF annotation extracted from a document page.</summary>
public sealed class PdfAnnotation
{
    public PdfAnnotationType AnnotationType { get; set; }

    /// <summary>
    /// The PDF <c>/Subtype</c> exactly as written (<c>FreeText</c>, <c>Caret</c>, <c>Redact</c>…),
    /// which <see cref="AnnotationType"/> collapses (a free-text box is <c>Text</c>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subtype { get; set; }

    /// <summary>Text content of the annotation: the comment, or the URI of a link.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Content { get; set; }

    /// <summary>Page the annotation is on, 1-based.</summary>
    public uint PageNumber { get; set; }

    /// <summary>The annotation's <c>/Rect</c> in default user space (origin bottom-left).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BoundingBox? BoundingBox { get; set; }

    /// <summary>Author (<c>/T</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Author { get; set; }

    /// <summary>Last modification date (<c>/M</c>) as the raw PDF date string.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Modified { get; set; }

    /// <summary>Creation date (<c>/CreationDate</c>) as the raw PDF date string.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Created { get; set; }

    /// <summary>Colour (<c>/C</c>) as <c>#rrggbb</c>; gray and CMYK are converted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Color { get; set; }

    /// <summary>Subject (<c>/Subj</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subject { get; set; }

    /// <summary>Per-line boxes from <c>/QuadPoints</c>, for the four text-markup types.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<BoundingBox>? QuadPoints { get; set; }

    /// <summary>The page text under <see cref="QuadPoints"/>, when it could be recovered.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MarkedText { get; set; }

    /// <summary>The <c>/F</c> flag bits (1 invisible, 2 hidden, 4 print, 32 no-view…).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? Flags { get; set; }

    /// <summary>
    /// For a link that points inside the document, the destination as the anchor URI
    /// (<c>#name</c> or <c>#page=N</c>) that also lands in <see cref="ExtractedDocument.Uris"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Destination { get; set; }

    /// <summary>Width and height of the page's visible box, to normalise <see cref="BoundingBox"/> against.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PageWidth { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PageHeight { get; set; }

    /// <summary>
    /// The page's visible box (crop box, else media box) in default user space: the origin to subtract
    /// from <see cref="BoundingBox"/> to place it on the page.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BoundingBox? PageBox { get; set; }

    /// <summary>The page's <c>/Rotate</c> (0, 90, 180 or 270). <see cref="BoundingBox"/> is in the unrotated space.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PageRotation { get; set; }

    /// <summary>
    /// The two ends of a line annotation (<c>/L</c>) or the corners of a polygon or polyline (<c>/Vertices</c>), in the
    /// frame of <see cref="BoundingBox"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AnnotationPoint>? Vertices { get; set; }

    /// <summary>One list of points per stroke of an ink annotation (<c>/InkList</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<List<AnnotationPoint>>? InkList { get; set; }

    /// <summary>The scale a measuring tool saved with the annotation (<c>/Measure</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MeasureData? Measure { get; set; }

    /// <summary>
    /// Whether a viewer would draw it: not invisible, hidden or no-view, and not zero opacity.
    /// Most consumers want only these.
    /// </summary>
    [JsonIgnore]
    public bool IsVisible => Flags is not { } f || (f & (1u | 2u | 32u)) == 0;
}

/// <summary>A point in PDF page points, y increasing upwards.</summary>
public readonly record struct AnnotationPoint(double X, double Y);

/// <summary>
/// A measurement dictionary (ISO 32000-1 12.9). Number format arrays are given as the numbers they hold, in order;
/// what each means depends on the producer.
/// </summary>
public sealed class MeasureData
{
    /// <summary><c>RL</c> for a rectilinear drawing, <c>GEO</c> for geospatial data.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subtype { get; set; }

    /// <summary>The producer's own scale text (<c>/R</c>), such as <c>3/8 in = 1 ft</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScaleRatio { get; set; }

    /// <summary>Numbers of the <c>/X</c> format array.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<double>? X { get; set; }

    /// <summary>Numbers of the <c>/Y</c> format array.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<double>? Y { get; set; }

    /// <summary>Numbers of the <c>/D</c> (distance) format array.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<double>? Distance { get; set; }

    /// <summary>Numbers of the <c>/A</c> (area) format array.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<double>? Area { get; set; }

    /// <summary>Numbers of the <c>/T</c> (angle) format array.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<double>? Angle { get; set; }

    /// <summary>Numbers of the <c>/S</c> (slope) format array.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<double>? Slope { get; set; }

    /// <summary>Name of the coordinate origin (<c>/O</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Origin { get; set; }
}

/// <summary>
/// A page viewport (<c>/VP</c>): a region of a drawing with its own scale, one per plan, detail or elevation.
/// </summary>
public sealed class PageViewport
{
    /// <summary>The region, in PDF page points.</summary>
    public BoundingBox BoundingBox { get; set; } = new();

    /// <summary><c>/Name</c>, else <c>/NM</c>, else <c>/T</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    /// <summary>The scale that applies inside the region.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MeasureData? Measure { get; set; }
}

/// <summary>
/// A file attached to a PDF: an entry of the <c>/EmbeddedFiles</c> name tree, a file-attachment
/// annotation or a member of a PDF portfolio. The same file is also extracted into
/// <see cref="ExtractedDocument.Children"/> when its type is one this package reads.
/// </summary>
public sealed class ExtractedAttachment
{
    /// <summary>File name as the filespec gives it (<c>/UF</c>, else <c>/F</c>, else the tree key).</summary>
    public string Name { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MimeType { get; set; }

    /// <summary>Decompressed size in bytes.</summary>
    public long Size { get; set; }

    /// <summary>Size of the stream as stored, before its filters.</summary>
    public long CompressedSize { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary><c>/AFRelationship</c> (Source, Data, Alternative…), when the filespec has one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Relationship { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Created { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Modified { get; set; }

    /// <summary><c>name_tree</c>, <c>file_attachment_annotation</c> or <c>portfolio</c>.</summary>
    public string Source { get; set; } = "name_tree";

    /// <summary>Page of the file-attachment annotation, 1-based.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? PageNumber { get; set; }

    /// <summary>
    /// Why the file was not extracted into <c>Children</c> (a size or ratio limit, an unknown
    /// type, a recursion limit); null when it was, or when it was skipped for no reason worth
    /// reporting.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SkippedReason { get; set; }

    /// <summary>
    /// The file's bytes, only when <see cref="Core.PdfOptions.AttachEmbeddedFileBytes"/> asked for
    /// them. Never serialized.
    /// </summary>
    [JsonIgnore]
    public byte[]? Data { get; set; }
}
