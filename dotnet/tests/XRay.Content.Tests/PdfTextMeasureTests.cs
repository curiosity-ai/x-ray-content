using System.Linq;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>Geometry and scales of a measured drawing (xberg-native-pdf <c>annotations/geometry.rs</c>).</summary>
public class PdfTextMeasureTests
{
    private static ExtractedDocument Extract(string page) =>
        new Extractor().Extract(
            ExtractInput.FromBytes(SyntheticPdf.OnePage("BT /F1 10 Tf 72 700 Td (Plan) Tj ET",
                "/Resources<</Font<</F1<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>>>>>" + page).Build(), "application/pdf"),
            new ExtractionConfig { Pdf = new PdfOptions { ExtractAnnotations = true }, OutputFormat = OutputFormat.Markdown }).Results[0];

    [Fact]
    public void AnnotationsCarryTheirGeometryAndScale()
    {
        var annotations = Extract("/Annots["
            + "<</Type/Annot/Subtype/Polygon/Rect[0 0 20 20]/Vertices[1 2 3 4 5 6 7]/Measure<</Subtype/RL/R(1/4 in = 1 ft)/A[1 [144]]/O/Center>>>>"
            + "<</Type/Annot/Subtype/Line/Rect[0 0 20 20]/L[1 2 3 4]>>"
            + "<</Type/Annot/Subtype/Line/Rect[0 0 20 20]/L[1 2]>>"
            + "<</Type/Annot/Subtype/Ink/Rect[0 0 20 20]/InkList[[1 2 3 4][][5 6]]>>]").Annotations!;
        Assert.Equal(new AnnotationPoint[] { new(1, 2), new(3, 4), new(5, 6) }, annotations[0].Vertices);
        Assert.Equal("1/4 in = 1 ft", annotations[0].Measure!.ScaleRatio);
        Assert.Equal("RL", annotations[0].Measure!.Subtype);
        Assert.Equal("Center", annotations[0].Measure!.Origin);
        Assert.Equal(new[] { 1.0, 144.0 }, annotations[0].Measure!.Area);
        Assert.Null(annotations[0].Measure!.X);
        Assert.Equal(2, annotations[1].Vertices!.Count);
        Assert.Null(annotations[2].Vertices);
        Assert.Equal(new[] { 2, 1 }, annotations[3].InkList!.Select(stroke => stroke.Count));
        Assert.Null(annotations[3].Measure);
    }

    [Fact]
    public void APageListsItsViewports()
    {
        var page = Assert.Single(Extract("/VP[<</Type/Viewport/BBox[10 20 300 400]/Name(Floor plan)/Measure<</R(1:50)>>>><</Name(No box)>>]").Pages!);
        var viewport = Assert.Single(page.Viewports!);
        Assert.Equal((10.0, 400.0), (viewport.BoundingBox.X0, viewport.BoundingBox.Y1));
        Assert.Equal("Floor plan", viewport.Name);
        Assert.Equal("1:50", viewport.Measure!.ScaleRatio);
        Assert.Null(Assert.Single(Extract("").Pages!).Viewports);
    }
}
