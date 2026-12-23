![X-Ray](https://raw.githubusercontent.com/curiosity-ai/x-ray-content/main/dotnet/src/XRay.Content/logo.png)

# X-Ray.Content

[![NuGet](https://img.shields.io/nuget/v/X-Ray.Content?label=NuGet&color=5c2d91&logo=nuget&logoColor=white)](https://www.nuget.org/packages/X-Ray.Content/)
[![Downloads](https://img.shields.io/nuget/dt/X-Ray.Content?label=downloads&color=5c2d91)](https://www.nuget.org/packages/X-Ray.Content/)
[![License](https://img.shields.io/badge/license-MIT%20AND%20Apache--2.0-007ec6)](https://github.com/curiosity-ai/x-ray-content/blob/main/dotnet/THIRD_PARTY_NOTICES.md)

Content extraction for .NET. Point it at a document — Office, PDF, HTML, email, an archive —
and get back the text, metadata, tables, images and a structured element tree, in whichever
output format you ask for.

`X-Ray.Content` is the content-extraction package of the **X-Ray** family of .NET libraries.
The engine is a native C# port of the Rust [`xberg`](https://github.com/xberg-io/xberg)
extraction engine: every extractor, type and renderer is reimplemented in managed C#, not
wrapped over a native library.

## Install

```sh
dotnet add package X-Ray.Content
```

The package id is hyphenated; the API lives under the `XRay.Content` namespace, since a hyphen is not
valid in a C# identifier.

Targets `net11.0`.

## Extract a document

```csharp
using XRay.Content.Core;

var extractor = new Extractor();

var result = extractor.Extract(
    ExtractInput.FromUri("quarterly-report.pdf"),
    new ExtractionConfig { OutputFormat = OutputFormat.Markdown });

var doc = result.Results[0];

Console.WriteLine(doc.MimeType);              // application/pdf
Console.WriteLine(doc.Content);               // the rendered Markdown
Console.WriteLine(doc.Metadata.Title);
Console.WriteLine(doc.Tables.Count);
```

Bytes work the same way when you already hold the file:

```csharp
var input = ExtractInput.FromBytes(bytes, "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
```

`Extract` never throws for a bad document: a failure lands in `result.Errors` with a type and
code, and an unsupported MIME type comes back as an empty document carrying a
`ProcessingWarning`. `ExtractAsync` is available for the same call. Both take an optional
`CancellationToken`; see [Cancellation](#cancellation).

## Output formats

`OutputFormat` selects how `ExtractedDocument.Content` is rendered — the extracted document
model is the same either way:

| Format | Value |
|---|---|
| Plain text (default) | `OutputFormat.Plain` |
| Markdown (GFM) | `OutputFormat.Markdown` |
| HTML | `OutputFormat.Html` |
| Djot | `OutputFormat.Djot` |
| JSON section tree | `OutputFormat.Json` |
| Structured element list | `OutputFormat.Structured` |
| DocTags | `OutputFormat.DocTags` |

Set `IncludeDocumentStructure = true` to also get the `Document` heading tree, and
`ResultFormat.ElementBased` to get the flat element stream instead of one rendered string.

## Formats it reads

Word, Excel, PowerPoint (modern and legacy binary), OpenDocument, RTF, WordPerfect, PDF,
HTML/XML, Markdown/Djot/AsciiDoc/reStructuredText/Org/Typst/LaTeX, EPUB and FictionBook,
email (EML, MSG, PST), iWork, HWP/HWPX, images (metadata and EXIF), Photoshop PSD/PSB (layer tree
and type-layer text), Computer Graphics Metafiles (text, layers and hotspots),
Microsoft Project (MPP, MPT, MPX and Project XML), saved web pages (MHTML and Safari web archives), CSV/TSV/DBF, JSON/YAML/TOML,
BibTeX and citation formats, Jupyter notebooks, source code, and ZIP/TAR/7z/GZip archives
(extracted recursively as child documents).

## Spreadsheets

A workbook extracts as a heading and a table per sheet. Numbers read as the sheet shows them (dates, percentages,
currency), and errors as `#DIV/0!`, `#N/A` and so on. Besides the cells of XLSX, XLSB, XLS and ODS files:

- **Hyperlinks** of cells and shapes, and of `HYPERLINK` formulas with a written-out address, are in
  `ExtractedDocument.Uris` with the cell's text as label and the sheet's number as page.
- **Comments**, notes and threaded replies follow the sheets, each naming its cell and author.
- **Shapes and charts**: the text of text boxes, shapes and diagrams, and a chart's title, axis titles and series
  names. A chart's numbers are added as a table only when no cell of the workbook holds them.

**Large tables are cut, not refused.** `SecurityLimits.MaxTableCells` (1,000,000 by default) counts the filled cells of a
document's tables. Past it, extraction keeps the cells in reading order up to the limit, succeeds, and adds a
`ProcessingWarning` that names the limit, how many cells were kept, and which sheets or tables were cut short or left
out. Sheet names and counts still describe the whole workbook.

```csharp
var config = new ExtractionConfig { SecurityLimits = new SecurityLimits { MaxTableCells = 5_000_000 } };
```

## Limits

`SecurityLimits` bounds what one file may cost. Reaching one of these keeps what was read up to there and adds a
`ProcessingWarning` that names the limit, once per document:

| Limit | Default | Past it |
|---|---|---|
| `MaxContentSize` | 100 MiB of text (not counted for plain text, DOCX, EPUB and e-mail) | the rest of the text is left out |
| `MaxIterations` | 10,000,000 processing steps | reading stops |
| `MaxTableCells` | 1,000,000 filled cells | the rest of the cells are left out |
| `MaxArchiveSize` | 2 GiB unpacked | entries that do not fit are left out; a gzip keeps its start |
| `MaxFilesInArchive` | 100,000 entries | the rest are left out |
| `MaxCompressionRatio` | 100:1, for entries of 32 MiB or more | the entry is skipped |
| `MaxHtmlElements` | 1,000,000 tags | the rest of the page is left out; an e-mail's HTML body is read as text |

The archive limits count the bytes really unpacked and include archives nested in the archive. They also hold for the
formats that are ZIP files inside (Office, OpenDocument, EPUB, HWPX, iWork), where a part may compress to 500:1, or
to anything below 256 MiB. There a picture, a chart or a slide over a limit is skipped with a warning; a file whose
main part is over it fails with a `security` error, because nothing could be read without that part.

`MaxPages` (none by default), the nesting limits and `MaxEntityLength` refuse the document instead.

Some limits are fixed, among them 10,000 bookmarks, 1,000,000 instructions in a PDF page's content, archives and
attachments nested three deep, 500 MiB of text from the files of one archive, and 100,000 listed links. They add a warning in the same way. A document inside an
archive has warnings of its own, in `Children[i].Result`, and the archive's warnings name each child that was cut.

## PDF features

```csharp
var config = new ExtractionConfig
{
    OutputFormat = OutputFormat.Markdown,
    Pdf = new PdfOptions
    {
        Password = "secret",            // user or owner password; Passwords tries several
        ExtractAnnotations = true,      // comments, highlights with the text they cover, links
        AttachEmbeddedFileBytes = true, // keep each attachment's bytes, not only its text
    },
};
```

- **Passwords.** The standard security handler is read for RC4-40, RC4-128, AES-128 and AES-256
  (revisions 2 to 6), as the user password or the owner password. A document no password opens
  fails with `PdfPasswordRequiredException`; through `Extract` that is an error item of type
  `password_required` (nothing supplied) or `invalid_password` (a password was tried), never the
  generic parse failure a corrupt file gets. `PdfMetadata` reports `IsEncrypted`,
  `RequiresPassword`, `AuthenticatedAs`, the algorithm, the key length and the permission flags.
- **Annotations** (`ExtractionConfig.Pdf.ExtractAnnotations`, off by default as upstream has it).
  `ExtractedDocument.Annotations` lists every non-widget annotation with its subtype, comment,
  author, dates, colour, rectangle and flags; text markup (highlight, underline, strike-out,
  squiggly) carries its quad boxes and the page text underneath. They are appended to the
  rendered content, and link annotations become `Uris`.
- **Embedded files.** Attachments from the `/EmbeddedFiles` name tree, file-attachment
  annotations, PDF portfolios and the catalog's `/AF` list are decoded under size and
  compression-ratio ceilings, listed in `ExtractedDocument.Attachments` (name, type, size,
  description, relationship, optionally the bytes) and extracted into `Children` through the
  normal pipeline, to the same recursion depth archives get.
- **Form fields.** `ExtractedDocument.FormFields` types every AcroForm field (text, checkbox,
  radio, choice with its display text, button, signature) with value, options, page and
  rectangle.
- **Document facts.** The outline (`PdfMetadata.Outline`, and its destinations as `Uris`), page
  labels, the catalog language, custom Info entries and further XMP properties (rights, PDF/A
  conformance) sit beside the title, author, dates and producer.

## Saved web pages

A web page saved as `.mht`, `.mhtml` or Safari's `.webarchive` is extracted like any other file. To show one, `WebArchive` makes a
single HTML document of it:

```csharp
using XRay.Content.Core;

using var file = File.OpenRead("page.mhtml");
WebArchive page = WebArchive.Open(file);
string html = page.ToHtml(new WebArchiveHtmlOptions { MaxLength = 10_000_000 }, cancellationToken);
```

Style sheets, pictures, fonts and frames are inside it. Scripts, event handlers and every address a browser would fetch are gone, and
a content security policy in the document forbids them too. Links stay and open in a new window. What did not fit into `MaxLength`
(32 million characters by default) is left out and named in `page.Warnings`. Show it in an `iframe` with the `sandbox` attribute.

## Cancellation

Every entry point that does real work takes a `CancellationToken`:

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var result = extractor.Extract(input, config, cts.Token);          // or ExtractAsync(...)
```

The token is polled at the loop boundaries that bound latency — PDF pages and content operators,
archive entries and decompression chunks, OOXML parts and spreadsheet rows, binary record loops,
email parts, HTML and Markdown parsing, the ONNX runtime's operators and parallel tiles, the OCR
pass, and the derive and render stages — so a cancelled extraction returns within a bounded slice
of work, not at the end of the document. Cancellation always surfaces as
`OperationCanceledException`; it is never turned into an error item or a warning. A few calls
into other libraries cannot be interrupted once started (`System.Text.Json` parsing one large
document, image decoding, `X-Ray.Psd`'s load, the drawing of a scanned page), so the latency there is
that one call. The lower-level APIs have cancellable counterparts in `CancellableApi`
(`IExtractor.Extract(..., token)`, `RenderMarkdown`, `DeriveExtractionResult`, ...).

## Optional OCR

Extraction is pure managed and pulls no native dependencies. OCR is the one exception, and it
is **off by default**:

```csharp
var config = new ExtractionConfig
{
    Ocr = new OcrOptions { Mode = OcrMode.ScanOnly },   // or AllImages
};
```

`ScanOnly` recognises the PDF pages a scan detector flags; `AllImages` also reads every
embedded image and inserts its text inline after the image it came from. OCR is additive —
native text is never replaced — and never fatal: missing models or an undecodable image
becomes a `ProcessingWarning`, not an exception.

The recognizer is [NanoOCR](https://github.com/curiosity-ai/nano-ocr) unless
`OcrOptions.Engine` says otherwise. Its models are not in this package: reference
`NanoOCR.Models` (embedded, 53 MB) or set `OcrOptions.NanoOcrModelDirectory`. `OcrEngineKind.PaddleOcrVL`
selects [PaddleOCR-VL](https://github.com/curiosity-ai/PaddleOCR/) (a checkpoint at
`OcrOptions.ModelDirectory`), and `NanoOcrWithPaddleOcrVL` sends the images NanoOCR classifies as
handwriting or photographed documents to PaddleOCR-VL. Turning OCR on loads SkiaSharp, which is native
code; a caller that never sets `Ocr` does not load it. Nothing is downloaded on your behalf.

## Links

- [Source](https://github.com/curiosity-ai/x-ray-content/tree/main/dotnet) — the port lives under `dotnet/` in the `curiosity-ai/x-ray-content` repository
- [Architecture, scope and conventions](https://github.com/curiosity-ai/x-ray-content/blob/main/CLAUDE.md)
- [Port status and work breakdown](https://github.com/curiosity-ai/x-ray-content/blob/main/dotnet/TODO.md)
- [Issues](https://github.com/curiosity-ai/x-ray-content/issues)

## License

`MIT AND Apache-2.0`. The package is MIT, except for a handful of files that are derivative
works of Apache-2.0-only Rust crates and remain under that license — see
[THIRD_PARTY_NOTICES.md](https://github.com/curiosity-ai/x-ray-content/blob/main/dotnet/THIRD_PARTY_NOTICES.md)
for exactly which files and which upstreams.
