using System.Text;
using XRay.Content.Internal.Pdf;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Covers the path isolation pdf_oxide applies at both Form XObject boundaries
/// (`process_form_xobject_paths`, document.rs:18025 and :18204): whatever path
/// construction is pending is discarded on the way in and on the way out.
/// </summary>
/// <remarks>
/// Without the boundary discard, subpaths a stream leaves unpainted leak out of the form and
/// are emitted as part of whatever the page strokes next — one primitive spanning the whole
/// form, which bridges unrelated ruling-line clusters and widens the table bounding boxes
/// built from them. Also covers which painting shows: clips, opacity and every fill-and-stroke.
/// </remarks>
public class PdfFormXObjectPathTests
{
    /// <summary>A one-page document whose page content is <paramref name="pageContent"/> and
    /// whose `/Fx` Form XObject content is <paramref name="formContent"/>.</summary>
    private static byte[] BuildDocument(string pageContent, string formContent)
    {
        var objs = new List<string>
        {
            "<</Type/Catalog/Pages 2 0 R>>",
            "<</Type/Pages/Kids[3 0 R]/Count 1>>",
            "<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]"
                + "/Resources<</XObject<</Fx 5 0 R>>/ExtGState<</Off<</CA 0/ca 0>>>>>>/Contents 4 0 R>>",
            $"<</Length {Encoding.ASCII.GetByteCount(pageContent)}>>\nstream\n{pageContent}\nendstream",
            $"<</Type/XObject/Subtype/Form/BBox[0 0 612 792]"
                + $"/Length {Encoding.ASCII.GetByteCount(formContent)}>>\nstream\n{formContent}\nendstream",
        };

        var sb = new StringBuilder();
        sb.Append("%PDF-1.5\n");
        var offsets = new List<int>();
        for (int i = 0; i < objs.Count; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
            sb.Append($"{i + 1} 0 obj\n{objs[i]}\nendobj\n");
        }
        int xrefPos = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append("xref\n");
        sb.Append($"0 {objs.Count + 1}\n0000000000 65535 f \n");
        foreach (var off in offsets) sb.Append(off.ToString("D10") + " 00000 n \n");
        sb.Append($"trailer\n<</Size {objs.Count + 1}/Root 1 0 R>>\nstartxref\n{xrefPos}\n%%EOF");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static List<PdfPath> PagePaths(string pageContent, string formContent)
    {
        var doc = PdfDocument.Open(BuildDocument(pageContent, formContent));
        var extractor = new PdfContentExtractor(doc, long.MaxValue);
        var resources = doc.Resolve(doc.Pages[0].Get("Resources")).AsDict();
        extractor.Extract(doc.GetPageContent(0), resources);
        return extractor.Paths;
    }

    /// <summary>A 200x200 box left without a painting operator.</summary>
    private const string UnpaintedBoxForm = "10 10 200 200 re\n";

    [Fact]
    public void APendingFormSubpathDoesNotLeakIntoTheNextStrokedPagePath()
    {
        // The page strokes one short rule after the form. Only that rule may be emitted,
        // and only with its own geometry.
        var paths = PagePaths("q\n/Fx Do\nQ\n2 w\n400 100 m 480 100 l S\n", UnpaintedBoxForm);

        var path = Assert.Single(paths);
        Assert.Equal(2, path.Operations.Count);
        Assert.Equal(400, path.Bbox.X, 3);
        Assert.Equal(80, path.Bbox.Width, 3);
        Assert.Equal(0, path.Bbox.Height, 3);
    }

    [Fact]
    public void APendingPageSubpathDoesNotLeakIntoTheForm()
    {
        // The page leaves a box pending, then invokes the form, which strokes a
        // rule of its own. The pending page box must not join it.
        var paths = PagePaths("10 600 200 100 re\n/Fx Do\n", "2 w\n400 100 m 480 100 l S\n");

        var path = Assert.Single(paths);
        Assert.Equal(2, path.Operations.Count);
        Assert.Equal(400, path.Bbox.X, 3);
        Assert.Equal(80, path.Bbox.Width, 3);
    }

    [Fact]
    public void AFormPathThatIsActuallyPaintedIsStillCollected()
    {
        // The discard is only for construction left pending at the boundary: a form
        // subpath the form itself strokes is emitted normally, in page space.
        var paths = PagePaths("q\n/Fx Do\nQ\n", "2 w\n100 700 m 300 700 l S\n");

        var path = Assert.Single(paths);
        Assert.Equal(100, path.Bbox.X, 3);
        Assert.Equal(200, path.Bbox.Width, 3);
    }

    [Theory]
    [InlineData("B")]
    [InlineData("B*")]
    [InlineData("b")]
    [InlineData("b*")]
    public void EveryFillAndStrokePaintsItsOwnPath(string paint)
    {
        var paths = PagePaths($"10 10 100 50 re {paint} 200 10 100 50 re {paint}", "");

        Assert.Equal(2, paths.Count);
        Assert.All(paths, path => Assert.True(path is { Stroked: true, Filled: true }));
    }

    [Fact]
    public void AClipCutsWhatIsPaintedAfterItUntilRestored()
    {
        var paths = PagePaths(
            "q 100 100 50 50 re W n 0 120 m 400 120 l S 0 300 m 400 300 l S Q 0 400 m 400 400 l S", "");

        Assert.Equal(2, paths.Count);
        Assert.Equal((100.0, 50.0), (paths[0].Bbox.X, paths[0].Bbox.Width));
        Assert.Equal((0.0, 400.0), (paths[1].Bbox.X, paths[1].Bbox.Width));
    }

    [Fact]
    public void AFormsSpareRestoreAndItsClipStayInTheForm()
    {
        var paths = PagePaths(
            "q 2 0 0 2 0 0 cm /Fx Do 0 50 m 100 50 l S Q", "Q Q 10 10 20 20 re W n");

        Assert.Equal(200.0, Assert.Single(paths).Bbox.Width, 3);
    }

    [Fact]
    public void AStrokeWithoutOpacityIsNotAStroke()
    {
        var path = Assert.Single(PagePaths("/Off gs 0 50 m 100 50 l S", ""));

        Assert.False(path.HasStroke);
    }

    [Fact]
    public void ATurnedRectangleKeepsItsCorners()
    {
        var path = Assert.Single(PagePaths("0.8 0.6 -0.6 0.8 300 300 cm 0 0 100 50 re f", ""));

        Assert.Equal((270.0, 110.0), (System.Math.Round(path.Bbox.X), System.Math.Round(path.Bbox.Width)));
    }

    [Fact]
    public void AMoveNothingFollowsDoesNotWidenThePath()
    {
        var path = Assert.Single(PagePaths("50 20 400 10 re 0 842 m f", ""));

        Assert.Equal((20.0, 10.0), (path.Bbox.Y, path.Bbox.Height));
    }
}
