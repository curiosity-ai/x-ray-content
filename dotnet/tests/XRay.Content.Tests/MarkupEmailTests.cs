using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

public class MarkupEmailTests
{
    private static string[] Body(string headers, string body) =>
        [.. new EmailExtractor().Extract(Encoding.UTF8.GetBytes($"Subject: S\r\nMIME-Version: 1.0\r\n{headers}\r\n\r\n{body}"),
            "message/rfc822", new ExtractionConfig()).Elements.Where(e => e.Kind.Tag != ElementKindTag.MetadataBlock).Select(e => e.Text)];

    private static string[] Html(string html) => Body("Content-Type: text/html; charset=utf-8", html);

    private static string Text(string encoding, string body) =>
        string.Join("\n", Body($"Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: {encoding}", body)).Trim();

    [Theory]
    [InlineData("SGVsbG8gQm9iLCB0aGUgZmln\r\ndXJlcyBhcmUgYXR0YWNoZWQu>\r\n", "Hello Bob, the figures are attached.")]
    [InlineData("Hello Bob, the figures are attached.\r\n", "Hello Bob, the figures are attached.")]
    [InlineData("SGVs >b> G8=\r\n", "Hello")]
    [InlineData("SGVs>bG8=\r\nV29ybGQ=\r\n", "Hello")]
    [InlineData("SGVsbG8gV2>\r\n", "Hello W")]
    [InlineData("SGVsbG8=\r\n", "Hello")]
    [InlineData("SGVsbG9=\r\n", "Hello")]
    [InlineData("SGVsbG8gVx==\r\n", "Hello W")]
    public void MalformedBase64IsReadAsFarAsItGoes(string body, string expected) => Assert.Equal(expected, Text("base64", body));

    [Fact]
    public void OnlyBase64IsRecovered() => Assert.Equal("if (a==b) return;", Text("quoted-printable", "if (a==b) return;\r\n"));

    [Fact]
    public void TheHeadScriptsAndStylesAreNotMessageText() => Assert.Equal(["Hello", "Chart name"], Html(
        "<html><head><meta name=\"generator\" content=\"X\"><title>Page</TITLE ><style>p{}</style></head>" +
        "<body><p>Hello</p><script>var a;</SCRIPT ><svg><title>Chart name</title></svg></body></html>"));

    [Theory]
    [InlineData("<script>const b = \"<body>\";</script>")]
    [InlineData("<STYLE>p::before { content: \"</head>\"; }</STYLE >")]
    [InlineData("<!-- <body> -->")]
    public void TheHeadEndsAtItsOwnClosingTagOrTheBody(string hidden) => Assert.Equal(["KEPT", "SVG"], Html(
        $"<html><head>{hidden}<title>Page</title><body><p>KEPT</p><svg><title>SVG</title></svg></body></html>"));

    [Fact]
    public void AnUnclosedTitleKeepsTheBody() => Assert.Equal(["Page", "KEPT"], Html("<head><title>Page</head><body><p>KEPT</p></body>"));

    [Fact]
    public void MathIsAFormula() => Assert.Equal(["a", "x^{2}", "b"], Html("<p>a</p><math><msup><mi>x</mi><mn>2</mn></msup></math><p>b</p>"));

    [Fact]
    public void ManyUnclosedOrInlineElementsAreReadInLinearTime()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Html(string.Concat(Enumerable.Repeat("<script>x ", 50_000)));
        Html("<p>" + string.Concat(Enumerable.Repeat("<b>word</b> ", 50_000)));
        Html(string.Concat(Enumerable.Repeat("<head><title>t", 50_000)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }
}
