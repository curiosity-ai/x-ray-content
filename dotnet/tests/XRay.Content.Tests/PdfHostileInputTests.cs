using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Small PDFs written to exhaust the stack, the clock or the memory of whoever opens them. A stack overflow
/// cannot be caught, so a regression in one of the nesting cases ends the test process rather than
/// failing a test.
/// </summary>
public class PdfHostileInputTests
{
    private const string Hello = "BT /F1 12 Tf 10 50 Td (Hello) Tj ET";

    /// <summary>A one-page document that says Hello, with whatever is added to it.</summary>
    private static byte[] Pdf(string content = Hello, string catalog = "", string resources = "", string objects = "",
        byte[]? stream = null, string filter = "", string font = "<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>")
    {
        var ms = new MemoryStream();
        void Text(string s) => ms.Write(Encoding.Latin1.GetBytes(s));
        stream ??= Encoding.Latin1.GetBytes(content);
        Text($"%PDF-1.7\n1 0 obj<</Type/Catalog/Pages 2 0 R {catalog}>>endobj\n2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj\n");
        Text($"3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 200 200]/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>{resources}>>>>endobj\n");
        Text($"4 0 obj<</Length {stream.Length}{filter}>>stream\n");
        ms.Write(stream);
        Text($"\nendstream endobj\n5 0 obj{font}endobj\n{objects}\ntrailer<</Root 1 0 R>>\n");
        return ms.ToArray();
    }

    private static string Stream(int number, string dict, string data) =>
        $"{number} 0 obj<<{dict}/Length {data.Length}>>stream\n{data}\nendstream endobj\n";

    private static byte[] Deflate(byte[] data, CompressionLevel level = CompressionLevel.SmallestSize)
    {
        var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, level)) z.Write(data);
        return ms.ToArray();
    }

    /// <summary>Extracts on a stack of 1 MB, what a server thread may have, and fails when it takes long.</summary>
    private static ExtractedDocument? Extract(byte[] pdf)
    {
        ExtractionResult? result = null;
        Exception? error = null;
        var clock = Stopwatch.StartNew();
        var thread = new Thread(() =>
        {
            try { result = new Extractor().Extract(ExtractInput.FromBytes(pdf, "application/pdf"), new ExtractionConfig()); }
            catch (Exception e) { error = e; }
        }, 1024 * 1024);
        thread.Start();
        thread.Join();
        Assert.Null(error);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        return result!.Results.FirstOrDefault();
    }

    private static void AssertReads(byte[] pdf) => Assert.Contains("Hello", Extract(pdf)?.Content);

    [Fact]
    public void A_stream_whose_length_is_itself_is_read_to_its_end_marker() =>
        AssertReads(Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(Pdf()).Replace($"/Length {Hello.Length}", "/Length 4 0 R")));

    [Fact]
    public void A_long_chain_of_streams_each_giving_the_length_of_the_last_is_abandoned()
    {
        var chain = new StringBuilder();
        for (int i = 10; i < 20_000; i++) chain.Append($"{i} 0 obj<</Length {i + 1} 0 R>>stream\nx\nendstream endobj\n");
        string pdf = Encoding.Latin1.GetString(Pdf(objects: chain.ToString()));

        AssertReads(Encoding.Latin1.GetBytes(pdf.Replace($"/Length {Hello.Length}", "/Length 10 0 R")));
    }

    [Fact]
    public void Object_streams_that_need_one_another_are_abandoned()
    {
        // Each one's filter is an object held by the next.
        var chain = new StringBuilder();
        for (int i = 0; i < 5_000; i++)
            chain.Append(Stream(20_000 + i, $"/Type/ObjStm/N 1/First 8/Filter {40_000 + i + 1} 0 R", $"{40_000 + i} 0 null"));

        AssertReads(Pdf(objects: chain.ToString()));
    }

    [Theory]
    [InlineData("[")]
    [InlineData("<</A")]
    [InlineData("[<</A ")]
    public void Deep_nesting_in_an_object_or_a_content_stream_is_cut_off(string open)
    {
        string nested = string.Concat(Enumerable.Repeat(open, 60_000));

        AssertReads(Pdf(objects: "10 0 obj" + nested));
        AssertReads(Pdf(catalog: "/X 10 0 R/Outlines 10 0 R", objects: "10 0 obj" + nested));
        AssertReads(Pdf(content: Hello + " " + nested));
    }

    [Fact]
    public void Ordinary_nesting_is_read()
    {
        string pdf = Encoding.Latin1.GetString(Pdf());
        string nested = new string('[', 200) + new string(']', 200);

        AssertReads(Encoding.Latin1.GetBytes(pdf.Replace("/MediaBox", "/Y " + nested + "/MediaBox")));
    }

    [Fact]
    public void A_deep_structure_tree_is_cut_off()
    {
        var tree = new StringBuilder("10 0 obj<</Type/StructTreeRoot/K 11 0 R>>endobj\n");
        for (int i = 11; i < 40_000; i++) tree.Append($"{i} 0 obj<</Type/StructElem/S/P/ActualText(x)/K {i + 1} 0 R>>endobj\n");

        AssertReads(Pdf("/P <</MCID 0>> BDC " + Hello + " EMC", "/MarkInfo<</Marked true>>/StructTreeRoot 10 0 R", objects: tree.ToString()));
    }

    [Theory]
    [InlineData("/PageLabels 10 0 R")]
    [InlineData("/AcroForm<</Fields[10 0 R]>>")]
    public void A_tree_whose_node_lists_itself_twice_is_walked_once(string catalog) =>
        AssertReads(Pdf(catalog: catalog, objects: "10 0 obj<</T(a)/FT/Tx/Kids[10 0 R 10 0 R]>>endobj\n"));

    [Fact]
    public void A_form_that_draws_itself_is_drawn_once() =>
        AssertReads(Pdf("/A Do /A Do " + Hello, resources: "/XObject<</A 10 0 R>>",
            objects: Stream(10, "/Type/XObject/Subtype/Form/BBox[0 0 9 9]/Resources<</XObject<</A 10 0 R>>>>", string.Concat(Enumerable.Repeat("/A Do ", 8)))));

    [Fact]
    public void Forms_that_each_draw_the_next_many_times_run_out_of_budget()
    {
        var forms = new StringBuilder();
        for (int i = 10; i < 22; i++)
            forms.Append(Stream(i, $"/Type/XObject/Subtype/Form/BBox[0 0 9 9]/Resources<</XObject<</A {i + 1} 0 R>>>>", string.Concat(Enumerable.Repeat("/A Do ", 20))));

        Extract(Pdf("/A Do", resources: "/XObject<</A 10 0 R>>", objects: forms.ToString()));
    }

    [Theory]
    [InlineData("0 2147483647 500")]
    [InlineData("0 [500 500] 2147483600 [1 2 3]")]
    public void Glyph_width_ranges_stay_within_the_code_space(string widths) =>
        Assert.NotNull(Extract(Type0(widths, "")));

    [Fact]
    public void Overlapping_glyph_width_ranges_are_not_expanded_without_end() =>
        Assert.NotNull(Extract(Type0(string.Concat(Enumerable.Repeat("0 65535 5 ", 50_000)), "")));

    [Fact]
    public void An_unclosed_destination_array_in_a_character_map_is_given_up_on_quickly() =>
        Assert.NotNull(Extract(Type0("0 [500]", "1 beginbfrange\n<0041> <0042> [" + string.Concat(Enumerable.Repeat("<0041> ", 20_000)) + "\nendbfrange")));

    [Fact]
    public void A_character_map_array_still_maps() =>
        Assert.Contains("ff", Extract(Type0("0 [500]", "1 beginbfrange\n<0041> <0042> [ <00660066> <0062> ]\nendbfrange"))!.Content);

    [Fact]
    public void Repeated_character_map_ranges_are_not_expanded_without_end() =>
        Assert.NotNull(Extract(Type0("0 [500]", "9 beginbfrange\n" + string.Concat(Enumerable.Range(1, 3_000).Select(i => $"<{i:X4}0000> <{i:X4}FFFF> <0041>\n")) + "endbfrange")));

    [Theory]
    [InlineData("/Filter/FlateDecode", 1)]
    [InlineData("/Filter[/FlateDecode/FlateDecode]", 2)]
    public void A_stream_that_inflates_without_proportion_is_skipped_with_a_warning(string filter, int passes)
    {
        byte[] data = new byte[300 * 1024 * 1024];
        for (int i = 0; i < passes; i++) data = Deflate(data);

        var doc = Extract(Pdf(stream: data, filter: filter));

        Assert.Contains(doc!.ProcessingWarnings!, w => w.Source == "pdf" && w.Message.Contains("skipped"));
    }

    [Fact]
    public void A_stream_of_moderate_size_that_compresses_very_well_is_read()
    {
        byte[] data = Encoding.Latin1.GetBytes(new string(' ', 8 * 1024 * 1024) + Hello);

        AssertReads(Pdf(stream: Deflate(data), filter: "/Filter/FlateDecode"));
    }

    [Fact]
    public void A_large_stream_that_compresses_no_better_than_drawing_does_is_read()
    {
        // 150 MB in about 19 MB, the proportions of a real page that plots a few million points.
        var random = new Random(1);
        byte[] data = new byte[150 * 1024 * 1024];
        data.AsSpan().Fill((byte)' ');
        for (int i = 0; i < data.Length - Hello.Length - 1; i += 16) data[i] = (byte)('0' + random.Next(10));
        Encoding.Latin1.GetBytes(Hello).CopyTo(data, data.Length - Hello.Length);
        data[data.Length - Hello.Length - 1] = (byte)'\n';
        byte[] stored = Deflate(data, CompressionLevel.Fastest);
        var stream = new XRay.Content.Internal.Pdf.PdfStream(new XRay.Content.Internal.Pdf.PdfDict { Map = { ["Filter"] = new XRay.Content.Internal.Pdf.PdfName("FlateDecode") } }, stored);

        Assert.InRange(data.Length / stored.Length, 4, 19);
        byte[] decoded = XRay.Content.Internal.Pdf.PdfFilters.Decode(stream, XRay.Content.Internal.Pdf.PdfDocument.Open(Pdf()));

        Assert.Equal(data.Length, decoded.Length);
    }

    [Theory]
    [InlineData("/Predictor 12/Columns 268000000")]
    [InlineData("/Predictor 12/Columns 2147483647/Colors 2147483647/BitsPerComponent 32")]
    [InlineData("/Predictor 2/Columns 2147483647/Colors 2147483647")]
    [InlineData("/Predictor 15/Columns 0")]
    public void Predictor_rows_are_no_longer_than_the_data(string parms) =>
        Assert.NotNull(Extract(Pdf(stream: Deflate(new byte[64]), filter: $"/Filter/FlateDecode/DecodeParms<<{parms}>>")));

    [Theory]
    [InlineData("/S/R/St 2147000000")]
    [InlineData("/S/r/St 4294967295")]
    public void Large_roman_page_labels_are_written_as_digits(string label) =>
        AssertReads(Pdf(catalog: $"/PageLabels<</Nums[0<<{label}>>]>>"));

    private static byte[] Type0(string widths, string cmap) => Pdf(
        content: "BT /F1 12 Tf 10 50 Td <00410042> Tj ET",
        font: "<</Type/Font/Subtype/Type0/BaseFont/X/Encoding/Identity-H/DescendantFonts[6 0 R]/ToUnicode 7 0 R>>",
        objects: $"6 0 obj<</Type/Font/Subtype/CIDFontType2/BaseFont/X/W[{widths}]/CIDSystemInfo<</Registry(Adobe)/Ordering(Identity)/Supplement 0>>>>endobj\n"
            + Stream(7, "", "begincmap 1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n" + cmap + "\nendcmap"));
}
