<img src="dotnet/src/XRay.Content/logo.png" alt="X-Ray" width="160" align="right" />

# X-Ray.Content

[![X-Ray.Content](https://img.shields.io/nuget/v/X-Ray.Content?label=X-Ray.Content&color=5c2d91&logo=nuget&logoColor=white)](https://www.nuget.org/packages/X-Ray.Content/)
[![License](https://img.shields.io/badge/license-MIT%20AND%20Apache--2.0-007ec6)](dotnet/THIRD_PARTY_NOTICES.md)

Content extraction for .NET. Point it at a document — Office, PDF, HTML, email, an archive —
and get back the text, metadata, tables, images and a structured element tree, in whichever
output format you ask for.

`X-Ray.Content` is the content-extraction package of the **X-Ray** family of .NET libraries.
Extraction is **pure managed**: no P/Invoke, no native binaries, portable anywhere .NET runs.
The optional OCR pass is the one documented exception, and it is off by default.

## Install

```sh
dotnet add package X-Ray.Content
```

The whole family is also available through its umbrella package,
[`X-Ray`](https://www.nuget.org/packages/X-Ray/), which contains no code and installs every X-Ray
package. It is built in its own repository, [curiosity-ai/x-ray](https://github.com/curiosity-ai/x-ray).

Package ids are hyphenated; the API lives under the `XRay.Content` namespace, since a hyphen is
not valid in a C# identifier. Targets `net11.0`.

## Extract a document

```csharp
using XRay.Content.Core;

var extractor = new Extractor();

var result = extractor.Extract(
    ExtractInput.FromUri("quarterly-report.pdf"),
    new ExtractionConfig { OutputFormat = OutputFormat.Markdown });

var doc = result.Results[0];

Console.WriteLine(doc.MimeType);      // application/pdf
Console.WriteLine(doc.Content);       // the rendered Markdown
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

- **Office** — Word, Excel, PowerPoint (modern and legacy binary), OpenDocument, RTF,
  WordPerfect, HWP/HWPX, iWork
- **PDF** — text, geometry, tables, encrypted files (user and owner passwords), annotations,
  embedded files and portfolios, form fields, bookmarks, page labels, XMP
- **Markup & web** — HTML, XML, Markdown, MDX, Djot, AsciiDoc, reStructuredText, Org, Typst,
  LaTeX, DocBook, JATS, OPML
- **Email** — EML, MSG, PST
- **Books** — EPUB, FictionBook
- **Data** — CSV/TSV, DBF, JSON/JSONL, YAML, TOML, Jupyter notebooks
- **Academic** — BibTeX and citation formats
- **Subtitles** — WebVTT
- **Maps and drawings** — GeoJSON, GPX, KML/KMZ, GML, shapefiles, DXF, IGES, IFC and STEP: title, metadata and
  tables, not geometry
- **Images** — metadata and EXIF (pixels are read only by the opt-in OCR pass)
- **Photoshop** — PSD and PSB: the layer tree as headings, type-layer text beneath its layer,
  embedded smart objects, and document facts as metadata, read through
  [`X-Ray.Psd`](https://github.com/curiosity-ai/x-ray-others) without decoding a pixel. An X-Ray
  addition: upstream Xberg does not extract Photoshop files
- **Computer Graphics Metafiles** — CGM and WebCGM: the text of each picture, and its named layers and
  hotspots as a list, read through [`X-Ray.Cgm`](https://github.com/curiosity-ai/x-ray-others). Also an X-Ray addition
- **Saved web pages** — MHTML (`.mht`, `.mhtml`) of Chrome, Edge, Internet Explorer and Word, and Safari's `.webarchive`: what
  the same page as HTML gives, with full addresses and the pages of its frames. `WebArchive` also makes one safe HTML document of it for a preview
- **Microsoft Project** — MPP and MPT (Project 98 to today), MPX and Project XML: the tasks in outline order with
  dates, duration, progress, predecessors and resources as a table, the resources, and the notes. Also an X-Ray addition
- **Archives** — ZIP, TAR, 7z, GZip, extracted recursively as child documents
- **Source code** — resolved by extension or shebang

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
document, image decoding, `X-Ray.Psd`'s load, PDFium's page render), so the latency there is
that one call. The lower-level APIs have cancellable counterparts in `CancellableApi`
(`IExtractor.Extract(..., token)`, `RenderMarkdown`, `DeriveExtractionResult`, ...).

Extraction also has two time limits of its own, on by default: a PDF gets 25 seconds plus 50 ms per
page, and OCR gets two minutes per image. If your token already bounds the call, turn them off with
`Options = new XRayOptions { EnforceTimeLimits = false }` on the config, or once for the process
through `XRayOptions.Default`. The size and count limits in `SecurityLimits` stay in force.

## Optional OCR

Off by default. Turning it on is the only way this package loads native code:

```csharp
var config = new ExtractionConfig
{
    Ocr = new OcrOptions { Mode = OcrMode.ScanOnly },   // or AllImages
};
```

`ScanOnly` recognises the PDF pages a scan detector flags. `AllImages` also reads every
embedded image and inserts its text inline after the image it came from. OCR is **additive** —
native text is never replaced — and **never fatal**: a missing checkpoint, an undecodable
image, or a recognition that outruns its timeout becomes a `ProcessingWarning`, not an
exception. A document is not a failure for lacking OCR.

The recognizer is [NanoOCR](https://github.com/curiosity-ai/nano-ocr) unless
`OcrOptions.Engine` says otherwise: layout, tables, formulas and 26 scripts in a second or two a
page on a CPU. Its models are not in this package; reference `NanoOCR.Models` (the 53 MB model
folder, embedded) or point `OcrOptions.NanoOcrModelDirectory` at a model folder.
`OcrEngineKind.PaddleOcrVL` selects [PaddleOCR-VL](https://github.com/curiosity-ai/PaddleOCR/)
instead (a 2 GB checkpoint at `OcrOptions.ModelDirectory`, minutes a page), and
`NanoOcrWithPaddleOcrVL` has NanoOCR read every image and PaddleOCR-VL re-read the ones NanoOCR classifies as
handwriting or photographed documents. Enabling OCR loads SkiaSharp, and PDFium to rasterise
scanned pages; a caller that never sets `Ocr` loads neither. Nothing is downloaded on your behalf.

## Repository layout

```
dotnet/
  src/XRay.Content/   the content-extraction package
  tests/, tools/      unit tests, the corpus parity runner, dev helpers
vendor/xberg/           the upstream Xberg tree, verbatim — not built, not published
test_documents/       the fixture corpus (submodule; binaries fetched separately)
CLAUDE.md             architecture, scope, porting conventions
.devops/              the Azure Pipelines job that publishes X-Ray.Content
```

## Building from source

```sh
cd dotnet
dotnet build XRay.Content.sln -c Release
dotnet test  tests/XRay.Content.Tests/XRay.Content.Tests.csproj -c Release
```

The PSD/PSB extractor builds against [`X-Ray.Psd`](https://github.com/curiosity-ai/x-ray-others),
whose version is the `XRayPsdVersion` property in `src/XRay.Content/XRay.Content.csproj`. Until
that version is on nuget.org, pack the library into a local feed and point restore at it with
`-p:RestoreAdditionalProjectSources=<feed>`; the csproj comment has the commands.

A handful of tests read binary fixtures from the `test_documents` corpus, a submodule:

```sh
git submodule update --init --depth 1 test_documents
```

`tools/XRay.Content.TestRunner` runs the whole corpus and diffs each fixture against a golden
reference, which is the primary parity signal:

```sh
dotnet run --project tools/XRay.Content.TestRunner -c Release -- ../test_documents --ext docx --diff
```

See [`CLAUDE.md`](CLAUDE.md) for the architecture, the porting conventions and how
goldens are regenerated, and [`dotnet/TODO.md`](dotnet/TODO.md) for per-format status.

## Relationship to Xberg

This repository is a fork of **[xberg-io/xberg](https://github.com/xberg-io/xberg)**, a polyglot
document-intelligence framework with a Rust core. `X-Ray.Content` is a **native C# port** of its
extraction engine — every extractor, type and renderer reimplemented in managed C#, not a
wrapper over the Rust library or a binding to it.

The whole upstream tree is retained under [`vendor/xberg/`](vendor/xberg), byte-identical and
deliberately untouched, so upstream work can be pulled in and the port re-derived against it.
Nothing there is built, published, or part of this package — see
[`vendor/xberg/UPSTREAM.md`](vendor/xberg/UPSTREAM.md) for its sync state, and
[`.claude/skills/sync-upstream-reference`](.claude/skills/sync-upstream-reference/SKILL.md) for how
upstream commits are replayed onto it. For the Rust engine, its CLI and server, and its bindings
for Python, Node, Go, Java, C# and others, use the upstream project itself and
[docs.xberg.io](https://docs.xberg.io).

Upstream also publishes `XbergIo.Xberg` on NuGet. That is an FFI binding over the Rust core and
is unrelated to this package — different implementation, different maintainers.

## Scope

Content extraction only. Audio and video transcription, embeddings, NER, LLM-backed structured
extraction, reranking, chunking-for-RAG, keyword extraction and the REST/MCP server modes are
all upstream features that this port deliberately does not carry.

## License

`MIT AND Apache-2.0`. The port is MIT, except for a handful of files that are derivative works
of Apache-2.0-only Rust crates and remain under that license — see
[`dotnet/THIRD_PARTY_NOTICES.md`](dotnet/THIRD_PARTY_NOTICES.md) for exactly which files and
which upstreams. The retained upstream tree is MIT, © Kreuzberg, Inc.; see [`LICENSE`](LICENSE).
