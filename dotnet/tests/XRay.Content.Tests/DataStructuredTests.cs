using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Tests for <see cref="StructuredExtractor"/> (JSON / JSONL / YAML / TOML).
/// Ports the Rust `extraction/structured.rs` unit tests plus C#-specific serialization checks.
/// </summary>
public class DataStructuredTests
{
    private static InternalDocument Extract(string text, string mime) =>
        new StructuredExtractor().Extract(Encoding.UTF8.GetBytes(text), mime, new ExtractionConfig());

    private static string Plain(string text, string mime) => PlainRender(Extract(text, mime));
    private static string PlainRender(InternalDocument doc) => XRay.Content.Rendering.PlainRenderer.Render(doc);

    [Fact]
    public void JsonArray_ScalarsBecomeListItems()
    {
        // A top-level array gets per-item structure rather than an opaque code block.
        string plain = Plain("[1, 2, 3]", "application/json");
        Assert.Equal("1\n2\n3", plain);
    }

    [Fact]
    public void JsonObject_TopLevelKeysBecomeStructure()
    {
        var doc = Extract("{\"title\": \"Hello\", \"count\": 42}", "application/json");
        string plain = PlainRender(doc);
        Assert.Contains("title: Hello", plain);
        Assert.Contains("count: 42", plain);
    }

    [Fact]
    public void JsonFloat_FormattedLikeSerde()
    {
        // serde/ryu keeps a mandatory decimal point and normalizes exponents.
        Assert.Equal("2.0", Plain("[2.0]", "application/json"));
        Assert.Equal("1000.0", Plain("[1.0e3]", "application/json"));
    }

    [Fact]
    public void Json_TextFieldsExtractedToMetadata()
    {
        var doc = Extract("{\"name\": \"John\", \"age\": 30, \"offset\": 5}", "application/json");
        Assert.True(doc.Metadata.Additional.ContainsKey("name"));
        Assert.False(doc.Metadata.Additional.ContainsKey("age"));   // "age" not a keyword
        Assert.Equal("json", doc.Metadata.Additional["data_format"].GetString());
        Assert.Equal(1, doc.Metadata.Additional["field_count"].GetInt32());
    }

    [Fact]
    public void Jsonl_ProducesPerRecordStructureAndSkipsBlankLines()
    {
        // Each record becomes its own "Item N" section; blank lines contribute nothing.
        string plain = Plain("{\"a\": 1}\n\n\n{\"b\": 2}\n", "application/x-ndjson");
        Assert.Equal("Item 1\na: 1\n\nItem 2\nb: 2", plain);
    }

    [Fact]
    public void Jsonl_EmptyInputIsEmptyArray()
    {
        Assert.Equal("[]", Plain("", "application/jsonl"));
    }

    [Fact]
    public void Yaml_ContentIsVerbatimAndTextFieldsDetected()
    {
        string src = "title: Sample\ndatabase:\n  name: testdb\n  port: 8080\n";
        var doc = Extract(src, "application/x-yaml");
        // YAML renders structurally now: a nested mapping becomes a heading, scalars become
        // "key: value" paragraphs. No code-block fallback.
        Assert.DoesNotContain(doc.Elements, e => e.Kind.Tag == ElementKindTag.Code);
        Assert.Equal("title: Sample\n\ndatabase\nname: testdb\n\nport: 8080", PlainRender(doc));
        Assert.Equal("yaml", doc.Metadata.Additional["data_format"].GetString());
        Assert.True(doc.Metadata.Additional.ContainsKey("title"));
        Assert.True(doc.Metadata.Additional.ContainsKey("database.name"));
    }

    [Fact]
    public void Toml_TablesAndDottedKeys()
    {
        // A TOML table is a sorted map, not an ordered one: two documents differing only in the
        // order their keys were typed parse to the same value, so the keys come out sorted.
        string src = "[package]\nname = \"xberg\"\nversion = \"1.0\"\ncount = 3\n";
        var doc = Extract(src, "application/toml");
        Assert.DoesNotContain(doc.Elements, e => e.Kind.Tag == ElementKindTag.Code);
        Assert.Equal("package\ncount: 3\n\nname: xberg\n\nversion: 1.0", PlainRender(doc));
        Assert.Equal("toml", doc.Metadata.Additional["data_format"].GetString());
        Assert.True(doc.Metadata.Additional.ContainsKey("package.name"));
        Assert.True(doc.Metadata.Additional.ContainsKey("package.version"));
        Assert.False(doc.Metadata.Additional.ContainsKey("package.count"));
    }

    [Fact]
    public void ATomlDatetimeIsNotAString()
    {
        // A datetime is its own TOML type. In the JSON rendering it is a one-entry table under
        // the reserved key, which is how a consumer tells a timestamp from a string that looks
        // like one; the flattened view is built from the parsed value, where it is just a
        // datetime, so the wrapper is not part of its path.
        var doc = Extract("[meta]\ncreated = 2025-02-05\n", "application/toml");
        var flattened = doc.Metadata.Additional["flattened_fields"].EnumerateArray()
            .Select(e => e.GetString()).ToList();
        Assert.Contains("meta.created: 2025-02-05", flattened);
    }

    [Fact]
    public void ATomlFloatKeepsItsPointInTheContentButNotInTheFlattenedView()
    {
        var doc = Extract("[alerts]\ncpu = 80.0\ncount = 80\n", "application/toml");
        // The rendered content distinguishes the two types.
        string plain = PlainRender(doc);
        Assert.Contains("cpu: 80.0", plain);
        Assert.Contains("count: 80", plain);
        // The flattened view is the parsed value's own spelling, where a float has no forced point.
        var flattened = doc.Metadata.Additional["flattened_fields"].EnumerateArray()
            .Select(e => e.GetString()).ToList();
        Assert.Contains("alerts.cpu: 80", flattened);
    }

    /// <summary>
    /// YAML is deserialized into a serde JSON value first, so its floats print serde's way:
    /// always with a fractional part. TOML is flattened from its own value type, whose float
    /// prints through Rust's `Display for f64` and drops the trailing `.0`.
    /// </summary>
    [Fact]
    public void AYamlFloatKeepsItsPointInTheFlattenedViewWhereATomlOneDoesNot()
    {
        var yaml = Extract("size:\n  height: 397.0\n  width: 397\n", "application/yaml");
        var flattened = yaml.Metadata.Additional["flattened_fields"].EnumerateArray()
            .Select(e => e.GetString()).ToList();
        Assert.Contains("size.height: 397.0", flattened);
        Assert.Contains("size.width: 397", flattened);
    }

    /// <summary>
    /// A double-quoted YAML scalar resolves its escapes. The numeric forms matter as much as the
    /// named ones: leaving `’` alone puts the characters `u2019` into the text.
    /// </summary>
    [Fact]
    public void AQuotedYamlScalarResolvesItsEscapes()
    {
        string plain = Plain("orig: \"Let\\u2019s swim!\\tnow\"\n", "application/yaml");
        Assert.Contains("orig: Let’s swim!\tnow", plain);
    }

    /// <summary>
    /// A double-quoted scalar may run past the end of its line: a plain break folds to one space,
    /// and a break the writer escaped with a trailing backslash folds to nothing. Without the
    /// fold the scalar never closes and the rest of the document parses as though inside it.
    /// </summary>
    [Fact]
    public void AQuotedYamlScalarFoldsAcrossLines()
    {
        string plain = Plain(
            "a: \"one\\\n  \\ two\"\nb: \"three\n  four\"\nc: tail\n", "application/yaml");
        Assert.Contains("a: one two", plain);
        Assert.Contains("b: three four", plain);
        Assert.Contains("c: tail", plain);
    }

    [Theory]
    // serde_json's default (non-float_roundtrip) fast-path parser double-rounds: it scales a
    // u64 significand by an exact power of ten, so many-digit inputs land 1 ULP off the
    // correctly-rounded double and then print shorter. These pairs come from docling goldens.
    [InlineData("498.92708999999996", "498.92709")]
    [InlineData("252.05723999999998", "252.05724")]
    [InlineData("478.30521000000005", "478.3052100000001")]
    [InlineData("126.95307000000003", "126.95307000000004")]
    [InlineData("61.569008000000004", "61.569008")]
    [InlineData("159.48581000000001", "159.48581")]
    // Plain / already-shortest values must round-trip unchanged.
    [InlineData("96.301003", "96.301003")]
    [InlineData("1.5", "1.5")]
    [InlineData("0.0", "0.0")]
    [InlineData("-2.25", "-2.25")]
    public void SerdeFloatFormatting_MatchesSerdeJson(string input, string expected)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(input);
        Assert.Equal(expected, SerdeJson.Compact(doc.RootElement));
    }

    [Fact]
    public void SupportedMimeTypes_MatchRust()
    {
        var mimes = new StructuredExtractor().SupportedMimeTypes.ToList();
        Assert.Equal(13, mimes.Count);
        Assert.Contains("application/json", mimes);
        Assert.Contains("application/toml", mimes);
        Assert.Contains("application/x-ndjson", mimes);
        Assert.Contains(Mime.GeoJsonMimeType, mimes);
    }

    /// <summary>
    /// Upstream <c>feat(formats): add KML and GeoJSON support</c>. GeoJSON is JSON, so it takes
    /// the JSON extraction path and reports <c>json</c> as its data format, while keeping its own
    /// MIME type.
    /// </summary>
    [Fact]
    public void GeoJsonUsesJsonExtractionAndKeepsItsMimeType()
    {
        var doc = Extract("{\"type\":\"Point\",\"coordinates\":[13.4,52.5]}", Mime.GeoJsonMimeType);

        Assert.Equal(Mime.GeoJsonMimeType, doc.MimeType);
        Assert.Equal("json", doc.Metadata.Additional["data_format"].GetString());
        Assert.Equal(
            "type: Point\n\ncoordinates\n13.4\n52.5",
            Derive.DeriveExtractionResult(doc, includeDocumentStructure: false, OutputFormat.Plain).Content);
    }

    /// <summary>KML is XML, so it takes the XML extraction path and keeps its own MIME type.</summary>
    [Fact]
    public void KmlUsesXmlExtractionAndKeepsItsMimeType()
    {
        var doc = new XmlExtractor().Extract(
            Encoding.UTF8.GetBytes(
                "<kml xmlns=\"http://www.opengis.net/kml/2.2\"><Placemark><name>Berlin</name></Placemark></kml>"),
            Mime.KmlMimeType,
            new ExtractionConfig());

        Assert.Equal(Mime.KmlMimeType, doc.MimeType);
        Assert.Equal(
            "kml\n  Placemark\n    name\n    Berlin",
            Derive.DeriveExtractionResult(doc, includeDocumentStructure: false, OutputFormat.Plain).Content);
    }

    /// <summary>These gave the message of an argument exception from inside the parser.</summary>
    [Theory]
    [InlineData("a = 1\n[ocr\nbackend = 1", "line 2")]
    [InlineData("[[ocr]\n", "line 1")]
    [InlineData("a = \"\\u12\"", "'12\"'")]
    [InlineData("a = \"\\U00110000\"", "'00110000'")]
    public void BrokenTomlSaysWhatIsWrong(string toml, string expected)
    {
        var error = Assert.Throws<InvalidDataException>(() => Extract(toml, "application/toml"));
        Assert.Contains("Invalid TOML", error.Message);
        Assert.Contains(expected.TrimEnd('"', '\''), error.Message);
    }
}
