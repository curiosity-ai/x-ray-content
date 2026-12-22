using System.Text;
using Xunit;
using XRay.Content.Core;
using XRay.Content.Internal.Toml;
using XRay.Content.Internal.Yaml;
using XRay.Content.Types;

namespace XRay.Content.Tests;

/// <summary>The YAML and TOML readers, and reading a data file as text when it does not parse.</summary>
public class MarkupDataFormatTests
{
    private static string Yaml(string text) => YamlParser.Parse(text)?.ToJsonString(Relaxed) ?? "null";

    private static string Toml(string text) => TomlParser.Parse(text).ToJsonString(Relaxed);

    private static readonly System.Text.Json.JsonSerializerOptions Relaxed =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Theory]
    [InlineData("a: 1\nb:\n- x\n- y: 2\n  z: 3\nc: d", """{"a":1,"b":["x",{"y":2,"z":3}],"c":"d"}""")]
    [InlineData("- - a\n  - b\n-\n  k: v\n-", """[["a","b"],{"k":"v"},null]""")]
    [InlineData("t: |\n  one\n    two\n\n  three\nu: >-\n  folded\n  text\n\n  next\nv: |+\n  x\n\nw: 1", """{"t":"one\n  two\n\nthree\n","u":"folded text\nnext","v":"x\n\n","w":1}""")]
    [InlineData("k: plain text\n  goes on\n\n  here # comment\nl: a#b", """{"k":"plain text goes on\nhere","l":"a#b"}""")]
    [InlineData("a: 'it''s'\nb: \"tab\\there \\\n  joined\"\n\"q: k\": \"two\n\n  lines\"", """{"a":"it's","b":"tab\there joined","q: k":"two\nlines"}""")]
    [InlineData("f: [a, 'b, c', {x: 1, y: [2, 3]},\n  k: v, ]\ng: {a, \"b\":2, c: }", """{"f":["a","b, c",{"x":1,"y":[2,3]},{"k":"v"}],"g":{"a":null,"b":2,"c":null}}""")]
    [InlineData("base: &b {x: 1}\ncopy: *b\nn: &n 5\nm: *n", """{"base":{"x":1},"copy":{"x":1},"n":5,"m":5}""")]
    [InlineData("%YAML 1.2\n---\na: !!str x\n...\n---\nb\n---\n", """[{"a":"x"},"b",null]""")]
    [InlineData("? one\n: 1\n? two\nthree: 3", """{"one":1,"two":null,"three":3}""")]
    [InlineData("a: 0x1F\nb: 007\nc: +12\nd: .5\ne: ~\nf: True\ng: 1_000\nh: .inf\ni: 2024-01-02\nj: 18446744073709551616", """{"a":31,"b":"007","c":12,"d":0.5,"e":null,"f":true,"g":"1_000","h":null,"i":"2024-01-02","j":18446744073709551616}""")]
    [InlineData("url: http://x.org:80/a\ntime: 12:30:45", """{"url":"http://x.org:80/a","time":"12:30:45"}""")]
    [InlineData("", "null")]
    public void YamlReadsItsForms(string yaml, string json) => Assert.Equal(json, Yaml(yaml));

    [Theory]
    [InlineData("a: b: c")]
    [InlineData("a: [1, 2")]
    [InlineData("a: \"open")]
    [InlineData("a:\n\tb: 1")]
    [InlineData("a: 1\n  b: 2")]
    [InlineData("key: value\nnot a key")]
    [InlineData("a: *nowhere")]
    [InlineData("name: {{ .Values.name }}")]
    [InlineData("{{- if .Values.on }}\na: 1\n{{- end }}")]
    [InlineData("a: @at")]
    [InlineData("a: \"\\q\"")]
    public void YamlThatIsNotWellFormedIsAnError(string yaml) =>
        Assert.Throws<FormatException>(() => YamlParser.Parse(yaml));

    [Fact]
    public void YamlNestingAndAliasesAreBounded()
    {
        Assert.Throws<FormatException>(() => YamlParser.Parse(new string('[', 100_000)));
        Assert.Throws<FormatException>(() => YamlParser.Parse(string.Concat(Enumerable.Repeat("- ", 50_000)) + "x"));
        var text = new StringBuilder("a0: &a0 [x, x, x, x, x, x, x, x, x]\n");
        for (int i = 1; i < 12; i++)
            text.Append($"a{i}: &a{i} [{string.Join(", ", Enumerable.Repeat($"*a{i - 1}", 9))}]\n");
        Assert.Throws<FormatException>(() => YamlParser.Parse(text.ToString()));
    }

    [Theory]
    [InlineData("b = 1\na.c = 'x'\n[t.u]\nk = [1, 2.0,\n  # note\n  {z = true},\n]", """{"a":{"c":"x"},"b":1,"t":{"u":{"k":[1,2.0,{"z":true}]}}}""")]
    [InlineData("[[p]]\nn = 1\n[p.q]\nr = 2\n[[p]]\nn = 3", """{"p":[{"n":1,"q":{"r":2}},{"n":3}]}""")]
    [InlineData("a = \"\"\"\none \\\n   two \"quoted\"\"\"\"\nb = '''\nraw \\n'''\nc = \"\\u00e9\"", """{"a":"one two \"quoted\"","b":"raw \\n","c":"é"}""")]
    [InlineData("a = 0xFF\nb = 1_000\nc = -1.5e3\nd = inf\ne = 07:32:00.5\n\"q r\" = 1", """{"a":255,"b":1000,"c":-1.5e3,"d":null,"e":"07:32:00.5","q r":1}""")]
    public void TomlReadsItsForms(string toml, string json) => Assert.Equal(json, Toml(toml));

    [Theory]
    [InlineData("a = ")]
    [InlineData("a = 1 2")]
    [InlineData("a = 1\na = 2")]
    [InlineData("[t]\n[t]")]
    [InlineData("a = {b = 1}\n[a]\nc = 2")]
    [InlineData("a = [1, 2")]
    [InlineData("a = \"open\nb = 1")]
    [InlineData("just text")]
    [InlineData("[open")]
    [InlineData("a = 012")]
    public void TomlThatIsNotWellFormedIsAnError(string toml) =>
        Assert.Throws<FormatException>(() => TomlParser.Parse(toml));

    private static ExtractionResult Run(string text, string mime, bool strict = false, SecurityLimits? limits = null) =>
        new Extractor().Extract(ExtractInput.FromBytes(Encoding.UTF8.GetBytes(text), mime, "file"),
            new ExtractionConfig { StrictParse = strict, SecurityLimits = limits });

    [Theory]
    [InlineData("name: {{ .Values.name }}\nkind: Service", "application/yaml")]
    [InlineData("{\"a\": 1,", "application/json")]
    [InlineData("{\"a\": \"\\ud800\"}", "application/json")]
    [InlineData("{\"a\": 1}\n{oops}", "application/x-ndjson")]
    [InlineData("a = = 1", "application/toml")]
    public void ADataFileThatDoesNotParseIsReadAsText(string text, string mime)
    {
        var result = Assert.Single(Run(text, mime).Results);
        Assert.Equal(text, result.Content);
        Assert.Equal(mime, result.MimeType);
        var warning = Assert.Single(result.ProcessingWarnings);
        Assert.Equal("parse-fallback", warning.Source);
        Assert.StartsWith($"structured parsing of {mime} failed (", warning.Message);

        Assert.Single(Run(text, mime, strict: true).Errors);
    }

    [Fact]
    public void ADataFilePastTheContentLimitIsReadUpToIt()
    {
        var result = Assert.Single(Run("{\"a\": \"ééé\"}", "application/json", limits: new SecurityLimits { MaxContentSize = 8 }).Results);
        // The limit counts the text that comes out, so the document keeps its structure.
        Assert.Equal("a: éé", result.Content);
        Assert.Contains("max_content_size", Assert.Single(result.ProcessingWarnings).Message);
    }

    [Fact]
    public void ItemsOfAnArrayAreSetApartInMarkdown()
    {
        var result = new Extractor().Extract(
            ExtractInput.FromBytes(Encoding.UTF8.GetBytes("\uFEFF[{\"name\": \"A\"}, {\"name\": \"B\"}]"), "application/json", "f.json"),
            new ExtractionConfig { OutputFormat = OutputFormat.Markdown });
        Assert.Equal("name: A\n\n-----\n\nname: B", Assert.Single(result.Results).Content.TrimEnd());
    }
}
