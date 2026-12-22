# Upstream 2.0.0: what the port still lacks

Every entry of upstream's changelog between 1.1.3 (`5717407b`, the previous sync) and 2.0.0 (`97c2defb`) that is about content
extraction was compared with the C# code on 2026-12-22: 1,042 entries, of which 398 are gaps, 91 could not be settled by reading,
58 are already right here and 495 do not apply. `TODO.md` ("Upstream sync, 2026-12-22") has the summary, the
measurements and the order to work in. This is the list behind it.

- **Verdicts come from reading the code, not from running it**, except where `TODO.md` says a gap was reproduced. Reproduce one before
  fixing it. Several entries often share one cause.
- Entry ids number the entries of four working lists and mean nothing outside this file; the C# and Rust locations are what to use.
- Entries about limits on hostile input are not listed here. They belong with the security work.
- C# paths are under `dotnet/src/XRay.Content/`, Rust paths under `vendor/xberg/crates/`.

## Value H (93)

| Entry | Effort | C# | Rust | Reason |
|---|---|---|---|---|
| pdf1-75 | M | Internal/PdfOxide/Text/OxTextExtractor.Core.cs:159; OxTextExtractor.Showing.cs:319 | xberg-native-pdf/src/extractors/text/adaptive_spacing.rs (tj_offset_glyph_gap) | TJ offset compared with a fixed threshold without taking back a negative Tc: InDesign-tracked body text splits words |
| pdf1-82 | S | Internal/Pdf/PdfStructure.cs:720 | xberg/src/pdf/structure/pipeline.rs / paragraphs.rs | break threshold is a leading multiple only; paragraphs set apart by fixed spacing (LibreOffice Text body) merge |
| pdf1-145 | S | Internal/PdfOxide/Content/OxContentParser.cs:1472,1021-1040 | xberg-native-pdf/src/content/parser.rs | streams >256 KB: a Do region starts at the operator when no q/BDC precedes it, so the /Name operand is cut off and the form's text is lost |
| pdf1-185 | S | Internal/PdfOxide/Fonts/OxFontInfo.Loading.cs:551 | xberg-native-pdf/src/fonts/font_dict.rs:3150 | same defect as 186 for compound names at printable codes; one fix |
| pdf1-186 | S | Internal/PdfOxide/Fonts/OxGlyphNames.cs:128,166; OxFontInfo.Loading.cs:551 | xberg-native-pdf/src/fonts/font_dict.rs:5995,6068 | GlyphNameToUnicode returns the first part of f_f_i, so /Differences stores "f" and the full expansion is never reached: ligature letters lost |
| pdf1-190 | S | Internal/Pdf/PdfStructure.cs:2452-2473 | xberg/src/pdf/structure/classify.rs:2665-2697 | an arXiv id in a short paragraph on pages 1-2 deletes the paragraph, and the trailing strip removes up to 8 words before it: citations lost |
| pdf1-203 | S | Internal/Pdf/PdfStructure.cs:2452-2473 | xberg/src/pdf/structure/classify.rs:2665-2697 | an arXiv id in a short paragraph on pages 1-2 deletes the paragraph, and the trailing strip removes up to 8 words before it: citations lost |
| pdf1-262 | S | Internal/Pdf/PdfStructure.cs:2492 | xberg/src/pdf/structure/classify.rs (paragraph dedupe) | equal paragraphs of 15+ characters are deleted anywhere on the page regardless of position: repeated body text lost |
| pdf1-278 | M | Internal/Pdf/PdfTableReconstruct.cs:235,1580 | xberg/src/pdf/table_reconstruct.rs | regions are clustered by vertical gap over the full page width, so a table beside prose, or two tables with a heading between, become one region (TODO #1545) |
| pdf1-286 | L | Internal/Pdf/PdfColumnReorder.cs:266 | xberg-native-pdf/src/document/columns.rs; xberg/src/pdf/native/text.rs | split is the median of each line's widest gap, with no table exclusion, so table rows move the gutter |
| pdf1-294 | L | Internal/Pdf/PdfColumnReorder.cs:266,298 | xberg-native-pdf/src/document/columns.rs | no check that the split runs through a caption or a line crossing the gutter in one column |
| pdf1-296 | L | Internal/Pdf/PdfColumnReorder.cs:266 | xberg-native-pdf/src/document/columns.rs; xberg/src/pdf/native/text.rs | split is the median of each line's widest gap, with no table exclusion, so table rows move the gutter |
| pdf1-298 | L | Internal/Pdf/PdfColumnReorder.cs:266 | xberg-native-pdf/src/document/columns.rs; xberg/src/pdf/native/text.rs | split is the median of each line's widest gap, with no table exclusion, so table rows move the gutter |
| pdf1-312 | L | Internal/Pdf/PdfColumnReorder.cs:266,298 | xberg-native-pdf/src/document/columns.rs | no check that the split runs through a caption or a line crossing the gutter in one column |
| pdf1-319 | M | Internal/Pdf/PdfTableReconstruct.cs:235,1580 | xberg/src/pdf/table_reconstruct.rs | regions are clustered by vertical gap over the full page width, so a table beside prose, or two tables with a heading between, become one region (TODO #1545) |
| pdf2-36 | S | Internal/Pdf/PdfStructure.cs:1386 | xberg/src/pdf/structure/paragraphs.rs:353 | a paragraph is split into list items at every middle dot once two occur |
| pdf2-54 | S | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs:69 | xberg-native-pdf/src/extractors/text/operators.rs | the gs operator is parsed but never executed, so a font set through ExtGState is ignored |
| pdf2-59 | S | Internal/Pdf/PdfStructure.cs:3273 | xberg/src/pdf/structure/text_repair.rs | IsCjkChar includes Hangul, so Korean word spaces are dropped when segments join |
| pdf2-60 | M | Internal/Pdf/PdfOxideSegments.cs:72 | xberg/src/pdf/native/hierarchy.rs:1304 | structure output drops every artifact-tagged span; Rust types an untyped pagination tag by its position and keeps body and table lines |
| pdf2-86 | M | Internal/Pdf/PdfOxideSegments.cs:72 | xberg/src/pdf/native/hierarchy.rs:1304 | structure output drops every artifact-tagged span; Rust types an untyped pagination tag by its position and keeps body and table lines |
| pdf2-99 | S | Internal/Pdf/PdfStructure.cs:1386 | xberg/src/pdf/structure/paragraphs.rs:353 | a paragraph is split into list items at every middle dot once two occur |
| pdf2-104 | M | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs:105 | xberg-native-pdf/src/extractors/text/operators.rs | Tm on the same line keeps the open buffer and widens it without inserting a word space, so separately placed words fuse |
| pdf2-151 | S | Internal/Pdf/PdfSpatialTables.cs:1513 | xberg-native-pdf/src/structure/spatial_table_detector.rs | tables within 20pt and two columns of each other are merged with no check for separate outlines (Rust separated_ruled_grids); rows are also joined lowest table first and no counterpart of Rust order_stacked_fragments was found |
| pdf2-157 | S | Internal/Pdf/PdfSpatialTables.cs:1513 | xberg-native-pdf/src/structure/spatial_table_detector.rs | tables within 20pt and two columns of each other are merged with no check for separate outlines (Rust separated_ruled_grids); rows are also joined lowest table first and no counterpart of Rust order_stacked_fragments was found |
| pdf2-262 | M | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs:105 | xberg-native-pdf/src/extractors/text/operators.rs | Tm on the same line keeps the open buffer and widens it without inserting a word space, so separately placed words fuse |
| pdf2-290 | S | Internal/Pdf/PdfSpatialTables.Cluster.cs:788 | xberg-native-pdf/src/structure/spatial_table_detector.rs (merged_grid_span_indices) | a cell marked covered by a span is skipped together with its own words |
| pdf2-315 | S | Internal/Pdf/PdfStructure.cs:2492 | xberg/src/pdf/structure/pipeline.rs:8482 | a body paragraph repeated anywhere on the page is deleted, whatever its position |
| pdf2-316 | M | Internal/Pdf/PdfStructure.cs:2783 | xberg/src/pdf/structure/pipeline.rs | a segment half inside a table box is dropped without checking that the grid holds its text |
| office-23 | M | Extractors/DocxExtractor.cs:80 | extraction/docx/parser.rs | Numbered headings lose the number Word paints; the heading branch ignores NumId. Changes heading text, DISCUSS. |
| office-26 | M | Extractors/DocxExtractor.cs:80 | extraction/docx/parser.rs | Same as office-23 (also source_heading_level for levels 7-9). |
| office-36 | M | Extractors/HwpExtractor.cs:101 | extraction/hwp/reader.rs | Walk paths start with '/', so StartsWith("BinData/") never matches and no HWP picture is extracted; BIN_DATA records and inflation are also missing. |
| office-38 | S | Extractors/HwpExtractor.cs:222 | extraction/hwp/parser.rs | Codes 0x18-0x1F skip seven more code units, so each hyphen/fixed-width/non-breaking space swallows the next seven characters. |
| office-41 | S | Extractors/HwpxExtractor.cs:212 | extractors/hwpx.rs | Cells are laid out by index in the row; cellAddr/cellSpan are ignored, so values shift left under a rowspan. |
| office-42 | M | Extractors/HwpExtractor.cs:141 | extraction/hwp/parser.rs | HWP tables are not read at all: cell paragraphs come out as loose body paragraphs. Port the table model with the new position rule. |
| office-45 | S | Internal/Ooxml/PptxReader.cs:433 | extraction/pptx/elements.rs | JoinRuns inserts a space at every run boundary (breaks words) and the order is a plain (y,x) sort. Dropping notes from plain output (:697) is to DISCUSS. |
| office-58 | M | Extractors/DocExtractor.cs:436 | extraction/doc/chpx.rs | Tracked-deleted text is extracted beside its replacement; no CHPX is read. |
| office-60 | S | Internal/Excel/ExcelNumberFormat.cs:517 | extraction/excel/datetime.rs | The 1904 date system is never read, so with C#'s default formatting EVERY date of such a workbook is about four years off (not only serial 0). |
| office-64 | S | Internal/Ooxml/DocxReader.cs:503 | extraction/docx/table/mod.rs | w:trPr/w:del is ignored, so tracked-deleted rows are extracted (as text or as empty rows). |
| office-69 | S | Internal/Rtf/RtfParser.cs:748 | extractors/rtf/ | Closing a group that produced text inserts a space, so 12{\i 34}56 becomes "12 34 56" style output. |
| office-71 | S | Internal/Rtf/RtfParser.cs:1185 | extractors/rtf/ | \deleted is not handled, so tracked-deleted text is extracted. |
| office-76 | S | Rendering/PlainRenderer.cs:234 | rendering/plain.rs | Plain output prints only definitions on the Footnote layer; WordPerfect (WordPerfectExtractor.cs:320) never sets it, so notes are lost. By the same reading RST, Org, Typst, Markdown, Djot, FB2 definitions and PPT notes are too. |
| office-77 | M | Extractors/DocxExtractor.cs:92 | extraction/docx/parser.rs | Inline equations are pulled out of their sentence and pushed as separate formulas before the paragraph. |
| office-80 | M | Internal/Doc/DocPapx.cs | extraction/doc/list_numbers.rs | List paragraphs carry no computed number/label. |
| office-81 | S | Extractors/DocxExtractor.cs:598 | extractors/docx.rs | Plain output contains inline Markdown markup in table cells and notes, and [Image: name] placeholders for unnamed drawings. |
| office-92 | M | Internal/Ooxml/DocxReader.cs:652 | extraction/docx/parser.rs | List labels (Q4., (b), 3.2) are not computed; the reader keeps only an ordered flag. Renderers already support ListItemSourceLabel. |
| office-95 | M | Internal/Odf/OdfContentParser.cs:160 | extractors/odt.rs | ODT formulas are pushed before the paragraph rather than kept in the sentence (DOCX: office-77). |
| office-100 | L | Extractors/DocExtractor.cs:784 | extraction/doc/papx.rs | Tables become tab-separated text; no rows or cells. |
| office-101 | S | Internal/Odf/OdfContentParser.cs:529 | extractors/odt.rs | text:s emits nothing, joining words; ExtractNodeText (:556) reads only the first text node of a child, so table cells and list items with styled spans lose text. |
| office-102 | S | Internal/Rtf/RtfParser.cs:761 | extractors/rtf/ | \~ and \_ come out as literal ~ and _; an escaped brace/backslash inside a table row is written to the body, not the cell. |
| office-105 | S | Internal/Ooxml/DocxReader.cs:414 | extractors/docx.rs | [^N] is written into the text AND a FootnoteReference node is emitted, with raw ids rather than renumbered ones; same in ODT (OdfContentParser.cs:235 and :298). |
| office-107 | S | Internal/Ooxml/DocxReader.cs:326 | extraction/docx/parser.rs | w:moveTo is not descended, so moved text is missing altogether. |
| office-108 | S | Internal/Ooxml/PptxReader.cs:547 | extraction/pptx/container.rs | Notes are matched by file number, not relationship, so they can land on the wrong slide. |
| office-112 | S | Internal/Ooxml/PptxReader.cs:331 | extraction/pptx/parser.rs | p:xfrm is not read, so every table, chart and SmartArt sorts to the top of its slide. |
| office-115 | S | Internal/Rtf/RtfImages.cs:71 | extractors/rtf/images.rs | \bin payloads are skipped, hex in nested groups (\blipuid) is mixed into the picture bytes, and \nonshppict copies are returned twice. |
| office-117 | S | Extractors/DocExtractor.cs:508 | extraction/doc/piece_table.rs | A UTF-16 piece that is over 25% CJK is re-read as CP1252, garbling Chinese and Japanese documents. |
| office-119 | S | Extractors/DocxExtractor.cs:222 | extractors/docx.rs | Footnotes and endnotes share the key fn{id}; one definition replaces the other. |
| office-121 | S | Internal/Ooxml/DocxReader.cs:414 | extraction/docx/parser.rs | Id 1 is skipped as reserved, so Word's first footnote/endnote is lost. |
| office-124 | S | Internal/Odf/OdfContentParser.cs:89 | extractors/odt.rs | A draw:frame directly under office:text (page-anchored) is skipped with its text; an encrypted file gives a generic XML error. |
| office-128 | S | Internal/Ooxml/DocxReader.cs:585 | extraction/docx/styles/mod.rs | Style definitions keep no numPr, so List Bullet / List Number paragraphs are not list items. |
| office-130 | M | Extractors/PptExtractor.cs:99 | extraction/ppt/mod.rs | Title is guessed from the first line of up to 80 characters; the placeholder type is not read. |
| office-131 | M | Extractors/PptExtractor.cs:129 | extraction/ppt/mod.rs | All RT_SLIDE records are scanned linearly; UserEdit/persist directory is ignored, so old revisions are emitted. |
| office-132 | M | Extractors/PptExtractor.cs:118 | extraction/ppt/mod.rs | Notes are matched by list index and the notes master is not excluded. |
| office-134 | M | Extractors/PptExtractor.cs:129 | extraction/ppt/mod.rs | Same cause as office-131: deleted slides and wrong order. |
| office-135 | M | Extractors/PptExtractor.cs:262 | extraction/ppt/mod.rs | Titles held in the outline go to the loose texts, which are ignored once slides exist. |
| other-79 | S | Internal/Commonmark/ComrakBridge.cs:150,581 | rendering/markdown.rs; rendering/comrak_bridge | "14. März" in a bullet loses its number: the marker strip runs on unordered items too |
| other-81 | S-M | Internal/Email/MimeParser.cs:338; HeaderDecoder.cs | extractors/email | raw 8-bit header text is kept as Latin-1 (message decoded as Latin-1, only =?..?= decoded) |
| other-86 | M | Extractors/MarkdownExtractor.cs:49, RstExtractor.cs:24, OrgExtractor.cs:25, TypstExtractor.cs:31, MdxExtractor.cs:38, DjotExtractor.cs:32; XmlExtractor.cs:547 | shared decoder (utils, `quality`) | bytes are decoded as UTF-8 unconditionally; CsvExtractor.cs:154-205 already has a charset helper to share. Upstream needs its `quality` feature for this |
| other-87 | M | Extractors/MarkdownExtractor.cs:49, RstExtractor.cs:24, OrgExtractor.cs:25, TypstExtractor.cs:31, MdxExtractor.cs:38, DjotExtractor.cs:32; XmlExtractor.cs:547 | shared decoder (utils, `quality`) | bytes are decoded as UTF-8 unconditionally; CsvExtractor.cs:154-205 already has a charset helper to share. Upstream needs its `quality` feature for this |
| other-93 | M | Rendering/MarkdownRenderer.cs:56,76,127,193; Internal/Commonmark/CommonMarkFormatter.cs:629 | rendering/markdown.rs (finish_markdown, literal_span) | whole-output unescape and blank-line passes also run over code and math; upstream masks literals first; display math is written on one line |
| other-114 | S | Internal/Commonmark/CommonMarkFormatter.cs:280-281; DOCX cell/footnote text and Internal/Html/HtmlToMarkdown.cs:1403 | rendering/markdown.rs; docx + html paths | superscript written ^x^; end state is &lt;sup>/&lt;sub> everywhere |
| other-115 | S | Internal/Commonmark/CommonMarkFormatter.cs:280-281; DOCX cell/footnote text and Internal/Html/HtmlToMarkdown.cs:1403 | rendering/markdown.rs; docx + html paths | superscript written ^x^; end state is &lt;sup>/&lt;sub> everywhere |
| other-116 | S | Internal/Commonmark/CommonMarkFormatter.cs:280-281; DOCX cell/footnote text and Internal/Html/HtmlToMarkdown.cs:1403 | rendering/markdown.rs; docx + html paths | superscript written ^x^; end state is &lt;sup>/&lt;sub> everywhere |
| other-122 | S | Core/Security.cs:364,393 | extractors/security.rs:373 | per-member ratio check starts at 1 MiB and the archive total has no floor (upstream 32 MiB for both), so documents with large compressible EMF/WMF parts are rejected |
| other-123 | S | Internal/Commonmark/CommonMarkFormatter.cs:280 | rendering/comrak_bridge | subscript written ~x~ (strikethrough in GFM); upstream writes &lt;sub> |
| other-124 | S | Internal/Commonmark/CommonMarkFormatter.cs:280 | rendering/comrak_bridge | subscript written ~x~ (strikethrough in GFM); upstream writes &lt;sub> |
| other-151 | S | Internal/Html/HtmlToMarkdown.cs:3387-3432 | extraction/html (markdown normalizer) | normalizer has no fence tracking: a "---"/"===" line or "# comment" in a code block is turned into headings or gains blank lines |
| other-165 | M | Internal/Commonmark/ComrakBridge.cs:143 | rendering/comrak_bridge/source_lists.rs | ordered lists always start at 1 |
| other-166 | S | Internal/Commonmark/CommonMarkFormatter.cs:279,281 | rendering/comrak_bridge | underline is written __x__, i.e. bold; upstream writes &lt;u> |
| other-182 | S | Internal/Html/HtmlToMarkdown.cs:825,1403 | extraction/html | HTML sup/sub markers are dropped, so 10&lt;sup>9&lt;/sup> reads 109; end state is &lt;sup>/&lt;sub> |
| other-184 | S | Extractors/XmlExtractor.cs:547-556 (XmlPullReader.Decode) | extractors/html, shared decoder | only BOMs are honoured, a &lt;meta charset> is not |
| other-190 | S | Extractors/LatexExtractor.cs:238-260 | extractors/latex | accent and letter commands are not decoded (Schr\"odinger) |
| other-204 | S | Extractors/JatsExtractor.cs:262-266 | extractors/jats | text runs are trimmed and joined by a space (H 2 O); tr outside thead/tbody ignored |
| other-209 | M | Extractors/LatexExtractor.cs:611 | extractors/latex | one paragraph per source line; ~ is copied as is |
| other-211 | S | Rendering/PlainRenderer.cs:235-245; Rendering/StyledHtmlRenderer.cs:118; Types/InternalBuilder.cs:94 | rendering/plain.rs, html_styled.rs | only Footnote-layer definitions are printed and only DOCX/ODF/DocTags set that layer, so other formats lose footnotes in plain text; styled HTML skips that layer |
| other-215 | M | Extractors/MarkdownExtractor.cs:312-329; Internal/Commonmark/MarkdownParser.cs:712-716 | extractors/markdown.rs:222-265,577-612 | StartItem clears the shared item buffer and StartList never flushes it, so the text of an item holding a nested list is LOST; code/tables in an item precede its text |
| other-216 | S | Extractors/MarkdownExtractor.cs:155,165-173 | extractors/markdown.rs | paragraphs within one item are concatenated with no separator (AB) |
| other-223 | M | Rendering/MarkdownRenderer.cs:56,76,127,193; Internal/Commonmark/CommonMarkFormatter.cs:629 | rendering/markdown.rs (finish_markdown, literal_span) | whole-output unescape and blank-line passes also run over code and math; upstream masks literals first; display math is written on one line |
| other-226 | M | Rendering/MarkdownRenderer.cs:56,76,127,193; Internal/Commonmark/CommonMarkFormatter.cs:629 | rendering/markdown.rs (finish_markdown, literal_span) | whole-output unescape and blank-line passes also run over code and math; upstream masks literals first; display math is written on one line |
| other-227 | M | Extractors/StructuredExtractor.cs:240,300; XmlExtractor.cs; CsvExtractor.cs | extractors/structured.rs, xml, csv; core config strict_parse | unparseable YAML/JSON/TOML/XML (Helm templates) and over-limit CSV/XML fail instead of falling back to text with a warning |
| other-229 | M | Extractors/StructuredExtractor.cs:240,300; XmlExtractor.cs; CsvExtractor.cs | extractors/structured.rs, xml, csv; core config strict_parse | unparseable YAML/JSON/TOML/XML (Helm templates) and over-limit CSV/XML fail instead of falling back to text with a warning |
| other-230 | M | Extractors/StructuredExtractor.cs:240,300; XmlExtractor.cs; CsvExtractor.cs | extractors/structured.rs, xml, csv; core config strict_parse | unparseable YAML/JSON/TOML/XML (Helm templates) and over-limit CSV/XML fail instead of falling back to text with a warning |
| other-235 | M | Extractors/TypstExtractor.cs:303 | extractors/typst.rs | #figure( keeps only an image path and caption, so a table inside is lost |
| other-236 | S | Extractors/LatexExtractor.cs:628,650,954 | extractors/latex | a section title that wraps returns null and the line is dropped |

## Value M-H (3)

| Entry | Effort | C# | Rust | Reason |
|---|---|---|---|---|
| other-74 | M | Internal/Html/HtmlToMarkdown.cs:1801; Extractors/HtmlExtractor.cs:118 | extraction/html, MathML conversion | Markdown shows a MathML comment plus flattened text; other formats append formulas at the document end |
| other-192 | S | Extractors/JupyterExtractor.cs:27 and the bare Encoding.UTF8.GetString sites (Markdown:49, Rst:24, Org:25, Rtf:28, DocTags:22 ...) | extractors/* | UTF-8 BOM is kept: a first heading/front matter is not recognised and a notebook fails to parse |
| other-206 | S | Extractors/TypstExtractor.cs (no comment handling) | extractors/typst.rs | // and /* */ comments are emitted as text and escapes are not decoded |

## Value M (217)

| Entry | Effort | C# | Rust | Reason |
|---|---|---|---|---|
| pdf1-37 | S | Internal/Pdf/PdfStructure.cs:1658,2341 | xberg/src/pdf/structure/classify.rs, pipeline.rs | running heads over 80 characters are put back into the body on every page |
| pdf1-38 | M | Internal/Pdf/PdfTextRepair.cs:184 | xberg/src/pdf/structure/text_repair.rs + SegmentData inferred-space offsets | RepairLigatureSpaces cannot tell an encoded space from an inferred one; `relief for` still welds in a document that uses the word once |
| pdf1-42 | M | Internal/Pdf/PdfContentExtractor.cs:296-325 | xberg-native-pdf/src/extractors/paths.rs | W/W* ignored: paths clipped away still reach the table detector |
| pdf1-43 | S | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs:1421; Content/OxGraphicsState.cs:228 | xberg-native-pdf/src/extractors/text/xobjects.rs, extractors/paths.rs | after a form one Restore pops one level, whatever the form left: an unbalanced q leaks its CTM and font, an extra Q pops the caller state (the clip part itself is NA) |
| pdf1-46 | M | Internal/Pdf/PdfStructure.cs:1179,3362 | xberg/src/pdf/structure/paragraphs.rs, pipeline.rs | no numbered-listing detection, and !/# are rewritten inside code blocks; the ligature rewrite of code is the part to fix first |
| pdf1-52 | S | Internal/Pdf/PdfTextRepair.cs:184; PdfTextRepairWitnesses.cs | xberg/src/pdf/structure/text_repair.rs | unwitnessed `of inbound` -> `ofinbound`, monospace text not exempt |
| pdf1-55 | S | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs:695 (default arm) | xberg-native-pdf/src/extractors/text/operators.rs:15 (ext_g_state_font) | gs is ignored, so a font set through ExtGState /Font keeps the previous font (wrong decoding and widths); base support is missing, not just the prescan |
| pdf1-60 | S | Internal/Pdf/PdfStructure.cs:3273 | xberg/src/pdf/structure/lines.rs:252,264 (is_unspaced_script_char) | Hangul is treated like Han/kana, so Korean words fuse at line breaks |
| pdf1-62 | M | Internal/Pdf/PdfStructure.cs:720 | xberg/src/pdf/structure/paragraphs.rs, pipeline.rs | no stack-of-short-entries rule, so double-spaced one-line entries merge |
| pdf1-63 | M | Internal/Pdf/PdfStructure.cs:720 | xberg/src/pdf/structure/paragraphs.rs, pipeline.rs | no stack-of-short-entries rule, so double-spaced one-line entries merge |
| pdf1-64 | S | Internal/PdfOxide/Content/OxContentParser.cs:977,1472 | xberg-native-pdf/src/content/parser.rs | same prescan: BT/Do inside % comments counted as operators, name not recovered; port with 145 |
| pdf1-68 | S | Extractors/PdfExtractor.cs:551 | xberg/src/pdf/structure/pipeline.rs | any `/>` marks the text as HTML, so bracketed addresses and the lines between them are lost |
| pdf1-69 | M | Internal/Pdf/PdfStructure.cs:2783 | xberg/src/pdf/structure/pipeline.rs, assembly.rs | page text is dropped by 50% overlap with the table box and never compared with cell text: words missing from the grid are lost, and copies outside the box stay |
| pdf1-77 | M | Internal/Pdf/PdfColumnReorder.cs:305-349 | xberg-native-pdf/src/document/columns.rs | margin notes and vertically separate blocks have no rule; each band is only left then right |
| pdf1-78 | S | Internal/PdfOxide/Text/OxTextExtractor.Core.cs:451 | xberg-native-pdf/src/extractors/text/marked_content.rs:367 | PlacedPDF duplicate test tokenises raw bytes, so high-byte and Identity-H text has no tokens to compare |
| pdf1-83 | M | Internal/Pdf/PdfStructure.cs:2783 | xberg/src/pdf/structure/pipeline.rs, assembly.rs | page text is dropped by 50% overlap with the table box and never compared with cell text: words missing from the grid are lost, and copies outside the box stay |
| pdf1-87 | M | Internal/Pdf/PdfStructure.cs:2783 | xberg/src/pdf/structure/pipeline.rs, assembly.rs | page text is dropped by 50% overlap with the table box and never compared with cell text: words missing from the grid are lost, and copies outside the box stay |
| pdf1-95 | M | Internal/Pdf/PdfTableReconstruct.cs:377,1892 | xberg/src/pdf/table_reconstruct.rs | unruled regions reach the heuristic without the new admission rule (3+ multi-cell rows, numeric rows or a rule) |
| pdf1-98 | S | Internal/PdfOxide/Fonts/OxEncodingTables.cs:504 (Symbol table) | xberg-native-pdf/src/fonts/symbol_brackets.rs | no mapping of U+F8EB-F8FE bracket pieces to U+239B-23AD; private-use characters reach the output |
| pdf1-100 | S | Internal/Pdf/PdfListMarker.cs:52 | xberg/src/pdf/structure/list_marker.rs | `14. März:` parses as item 14 of an ordered list |
| pdf1-102 | M | Internal/Pdf/PdfStructure.cs:2783 | xberg/src/pdf/structure/pipeline.rs, assembly.rs | page text is dropped by 50% overlap with the table box and never compared with cell text: words missing from the grid are lost, and copies outside the box stay |
| pdf1-106 | M | Internal/PdfOxide/Text/OxTextExtractor.Spans.cs:444,521 | xberg-native-pdf/src/extractors/text/redraw.rs | span-level dedupe needs equal text; a redraw cut into different runs, or shown by one operator, is not compared glyph by glyph |
| pdf1-108 | S | Internal/PdfOxide/Text/OxTextExtractor.Spans.cs:918 | xberg-native-pdf/src/extractors/text/span_merging.rs | small-caps glue requires the same MCID and nothing prevents the initial/rest duplicate across marked-content sequences; the exact duplicate path was not run |
| pdf1-110 | M | Extractors/PdfExtractor.cs; Internal/PdfOxide/Text/OxPageAssembler.cs | xberg/src/pdf/native/text.rs | no rule that carries a sentence across a column change in plain output |
| pdf1-111 | M | Internal/Pdf/PdfStructure.cs (no counterpart) | xberg/src/pdf/structure/references.rs:42 | author-year bibliographies are loose paragraphs |
| pdf1-113 | S | Extractors/StructuredExtractor.cs:198-228 | xberg/src/extractors/structured.rs | `Item N` headings are still invented; DISCUSS (deliberate output change) |
| pdf1-114 | M | Internal/Pdf/PdfStructure.cs:3232; Extractors/PdfExtractor.cs plain path | xberg/src/pdf/native/text.rs:4261 | rejoining line-wrap hyphens runs on the structured path only and does not handle a U+2010/2011 wrap; DISCUSS U+2010 -> ASCII in plain |
| pdf1-115 | L | Internal/Pdf/PdfStructure.cs:2690; Internal/Pdf/PdfBodySizeBoldHeadings.cs | xberg/src/pdf/structure/classify.rs, pipeline.rs | roman/lettered level rules and narrow-column bold titles are partly missing (level is dot count only) |
| pdf1-123 | M | Internal/Pdf/PdfSpatialTables.cs:954; PdfTableNormalize.cs:22 | xberg-native-pdf/src/structure/spatial_table_detector.rs | ruled columns are not split at unruled gutters; only one merged numeric column repair exists |
| pdf1-124 | S | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs:319 | xberg-native-pdf/src/extractors/text/adaptive_spacing.rs:147 | no is_monospace_letter_spacing test on a TJ offset before the space is inserted |
| pdf1-131 | M | Internal/Pdf/PdfSubSuperscript.cs; Internal/PdfOxide/Text/OxTextExtractor.Spans.cs:142 | xberg-native-pdf/src/extractors/text/script_stack.rs | scripts snap only to a larger base within half an em; subscripts and script stacks are not grouped |
| pdf1-132 | M | Internal/Pdf/PdfColumnReorder.cs:298 | xberg-native-pdf/src/document/columns.rs | only a full-width or gutter-straddling line is a boundary; titles and page tags in the header band have no rule |
| pdf1-133 | M | Internal/Pdf/PdfColumnReorder.cs:298 | xberg-native-pdf/src/document/columns.rs | only a full-width or gutter-straddling line is a boundary; titles and page tags in the header band have no rule |
| pdf1-140 | S | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs:1200; OxTextExtractor.Decoding.cs:488 | xberg-native-pdf/src/extractors/text/xobjects.rs | XObject key rounds the CTM to 1/1000 so small scales collide and the second placement is dropped; UTF-8 CMap fonts are decoded per character but advanced through OxTextCharIter. Predictor part: HAVE |
| pdf1-146 | M | Internal/Pdf/PdfSpatialTables.cs:1356 | xberg-native-pdf/src/structure/spatial_table_detector.rs | tables split at section dividers only, not at repeated titles |
| pdf1-147 | S | Internal/Pdf/PdfSpatialTables.cs:1684-1745 | xberg-native-pdf/src/structure/spatial_table_detector.rs | no letterhead rejection |
| pdf1-150 | L | (no counterpart) | xberg/src/pdf/structure/display_math.rs, math_inline.rs; xberg/src/pdf/native/math_latex.rs | no native equation output; DISCUSS (deliberate $$/$ in Markdown) |
| pdf1-153 | M | Internal/Pdf/PdfStructure.cs (no counterpart) | xberg/src/pdf/structure/paragraphs.rs, lines.rs:271 | PDF footnotes are never separated from paragraphs (no Footnote layer or definition for PDF); DISCUSS dropping them from Markdown |
| pdf1-155 | S | Internal/Pdf/PdfTableReconstruct.cs:1905 | xberg/src/pdf/table_reconstruct.rs | no tick-label rejection; a dense numeric grid is accepted |
| pdf1-164 | S | Extractors/PdfExtractor.cs (plain path) | xberg-native-pdf/src/fonts/unicode_decode.rs | plain output keeps U+FB00-FB06 while Markdown expands them; DISCUSS (output change) |
| pdf1-174 | M | Internal/PdfOxide/Layout/OxReadingOrder.cs (no two-up rule) | xberg-native-pdf/src/document/columns.rs | no two-up page detection |
| pdf1-181 | M | Internal/PdfOxide/Text/OxTextExtractor.Spans.cs:142 | xberg-native-pdf/src/extractors/text/script_stack.rs, ordering_snap.rs | nested scripts are not chained to their base's line |
| pdf1-183 | M | Internal/Pdf/PdfSubSuperscript.cs; Internal/PdfOxide/Text/OxTextExtractor.Spans.cs:142 | xberg-native-pdf/src/extractors/text/script_stack.rs | scripts snap only to a larger base within half an em; subscripts and script stacks are not grouped |
| pdf1-188 | M | Internal/Pdf/PdfColumnReorder.cs:305-349 | xberg-native-pdf/src/document/columns.rs | margin notes and vertically separate blocks have no rule; each band is only left then right |
| pdf1-194 | S | Internal/PdfOxide/Text/OxSpaceDecisionRules.cs:143; Text/OxTextHelpers.cs:47 | xberg-native-pdf/src/extractors/text/mod.rs:1016 (is_ligature_boundary) | a ligature run only widens the threshold 1.5x; no ligature_glyph flag for glyphs decoded to plain ASCII letters |
| pdf1-200 | S | Internal/Pdf/PdfTextRepair.cs:88; Internal/Pdf/PdfStructure.cs:3410 | xberg/src/pdf/structure/text_repair.rs | a space after any ligature code point is absorbed when a letter follows (`staff only` -> `staffonly`) |
| pdf1-205 | M | Internal/Pdf/PdfStructure.cs:2783 | xberg/src/pdf/structure/pipeline.rs, assembly.rs | page text is dropped by 50% overlap with the table box and never compared with cell text: words missing from the grid are lost, and copies outside the box stay |
| pdf1-222 | S | Internal/PdfOxide/Text/OxTextExtractor.Spans.cs (MergeAdjacentSpans) | xberg-native-pdf/src/extractors/text/span_merging.rs | merge floor is one fixed severe-overlap value; no allowance for coordinates rounded to a tiny overlap (not reproduced) |
| pdf1-226 | M | Internal/PdfOxide/Text/OxTextExtractor.Core.cs:301 | xberg-native-pdf/src/extractors/text/marked_content.rs | PlacedPDF keep decision scans only the page stream; body text inside a placed Form XObject counts as zero and is suppressed (the C# comment says so) |
| pdf1-242 | S | Internal/PdfOxide/Content/OxContentParser.cs:781-855 | xberg-native-pdf/src/content/parser.rs | inside a text object the loop skips whitespace but not % comments; on failure it steps a byte and may read comment text as operators |
| pdf1-244 | S | Internal/Pdf/PdfStructure.cs:1386 | xberg/src/pdf/structure/paragraphs.rs | two middle dots in a paragraph split it into list items, multiplication dots included |
| pdf1-249 | S | Internal/PdfOxide/Fonts/OxFontInfo.Metrics.cs:150 | xberg-native-pdf/src/fonts/font_dict.rs | 0x20 outside /Widths falls to DefaultWidth (~550) unless the font is a standard 14, so the space threshold is twice too wide and words glue; only a width &lt;50 is corrected |
| pdf1-251 | M | Internal/PdfOxide/Layout/OxReadingOrder.cs (no two-up rule) | xberg-native-pdf/src/document/columns.rs | no two-up page detection |
| pdf1-265 | M | Internal/Pdf/PdfColumnReorder.cs:305-349 | xberg-native-pdf/src/document/columns.rs | margin notes and vertically separate blocks have no rule; each band is only left then right |
| pdf1-269 | S | Internal/Pdf/PdfSpatialTables.cs:1653 | xberg-native-pdf/src/structure/spatial_table_detector.rs | no rule keeping separators (Arabic ones included) attached to digits across spans |
| pdf1-275 | M | Internal/Pdf/PdfStructure.cs (no counterpart) | xberg/src/pdf/structure/paragraphs.rs, lines.rs:271 | PDF footnotes are never separated from paragraphs (no Footnote layer or definition for PDF); DISCUSS dropping them from Markdown |
| pdf1-276 | S | Internal/Pdf/PdfSpatialTables.cs:1653 | xberg-native-pdf/src/structure/spatial_table_detector.rs | cell spacing is a fixed 0.15 em gap, page text uses the font's space width: the two disagree |
| pdf1-288 | S | Internal/Pdf/PdfStructure.cs:2529,2552 | xberg/src/pdf/structure/list_marker.rs | arrow bullet U+27A2 is not a list marker |
| pdf1-290 | M | Internal/Pdf/PdfStructure.cs (no counterpart) | xberg/src/pdf/structure/paragraphs.rs, lines.rs:271 | PDF footnotes are never separated from paragraphs (no Footnote layer or definition for PDF); DISCUSS dropping them from Markdown |
| pdf1-291 | S | Internal/Pdf/PdfDocument.cs:183,41 | xberg-native-pdf/src/xref.rs:975, xref_reconstruction.rs | a truncated xref stream stops silently and no reconstruction runs, so objects are missing |
| pdf1-292 | S | Internal/Pdf/PdfDocument.cs:537,543 | xberg-native-pdf/src/document/pages.rs:10 | a dangling /Resources or /MediaBox reference on a page hides the inherited value |
| pdf1-309 | S | Internal/Pdf/PdfSpatialTables.cs:332,556 | xberg-native-pdf/src/structure/spatial_table_detector.rs | page-size background rectangle counts as table edges; no size test |
| pdf1-311 | S | Internal/Pdf/PdfStructure.cs:1618,910 | xberg/src/pdf/structure/paragraphs.rs | HeadingWrapsOnto needs both lines to end at the same right edge, so a shorter second line is split off |
| pdf1-316 | M | Internal/Pdf/PdfStructure.cs:2783 | xberg/src/pdf/structure/pipeline.rs, assembly.rs | page text is dropped by 50% overlap with the table box and never compared with cell text: words missing from the grid are lost, and copies outside the box stay |
| pdf1-320 | S | Internal/Pdf/PdfStructure.cs:1618,910 | xberg/src/pdf/structure/paragraphs.rs | HeadingWrapsOnto needs both lines to end at the same right edge, so a shorter second line is split off |
| pdf1-321 | S | Internal/Pdf/PdfStructure.cs:2654,2663 | xberg/src/pdf/structure/classify.rs / paragraphs.rs | no `ARTIKEL 1.`, `Chapter 1`, `Annex III`, `Exhibit A` patterns |
| pdf2-4 | M | Types/Tables.cs:6 | xberg/src/types/tables.rs | old table model: Markdown kept, no HasHeader or CellAnnotations; discuss |
| pdf2-8 | M | Types/Tables.cs:6 | xberg/src/types/tables.rs | old table model: Markdown kept, no HasHeader or CellAnnotations; discuss |
| pdf2-37 | S | Internal/Pdf/PdfTableReconstruct.cs:1905 | xberg/src/pdf/native/hierarchy/side_by_side_bullets.rs | no check that rejects side-by-side bullet columns as a table |
| pdf2-45 | S | Internal/Pdf/PdfSpatialTables.cs:196 | xberg/src/pdf/hierarchy/types.rs:224 | table words are taken from all spans with no oblique-text filter |
| pdf2-46 | L | Internal/Pdf/PdfStructure.cs:3023 | xberg/src/pdf/native/hierarchy/script_evidence.rs | the native PDF path emits no superscript/subscript annotations (DOCX half of 252 not judged here) |
| pdf2-48 | M | Internal/Commonmark/ComrakBridge.cs:214 | xberg/src/pdf/table_reconstruct.rs | headerless tables still promote row one; the rotated-label and Fortran parts were not settled |
| pdf2-52 | M | Internal/Pdf/PdfStructure.cs:46 | xberg/src/pdf/hierarchy/types.rs:162 | untagged diagonal watermarks stay in the text; discuss, upstream drops them |
| pdf2-55 | S | Internal/PdfOxide/Content/OxContentParser.cs:1424 | xberg-native-pdf/src/content/parser.rs | font state set before the first text region can be lost in the prescan |
| pdf2-57 | S | Internal/PdfOxide/Fonts/OxFontInfo.Loading.cs:175 | xberg-native-pdf/src/fonts/encoding.rs | the font program encoding overrides a named /Encoding instead of filling undefined codes |
| pdf2-61 | M | Internal/Pdf/PdfStructure.cs:1507 | xberg/src/pdf/structure/paragraphs/short_entry.rs | no space-after, short-entry or display-row rule when paragraphs merge (62, 69 and 82 refine 61) |
| pdf2-62 | M | Internal/Pdf/PdfStructure.cs:1507 | xberg/src/pdf/structure/paragraphs/short_entry.rs | no space-after, short-entry or display-row rule when paragraphs merge (62, 69 and 82 refine 61) |
| pdf2-63 | S | Internal/PdfOxide/Content/OxContentParser.cs:1472 | xberg-native-pdf/src/content/parser.rs | the BDC lookback stops at the line start, not at its operands |
| pdf2-69 | M | Internal/Pdf/PdfStructure.cs:1507 | xberg/src/pdf/structure/paragraphs/short_entry.rs | no space-after, short-entry or display-row rule when paragraphs merge (62, 69 and 82 refine 61) |
| pdf2-70 | S | Internal/PdfOxide/Structure/OxActualText.cs | xberg-native-pdf/src/document/reading_order.rs:715 | no coverage test before ActualText replaces the shown text |
| pdf2-72 | M | Internal/PdfOxide/Text/OxTextExtractor.Core.cs:159 | xberg-native-pdf/src/extractors/text/adaptive_spacing.rs | the TJ space threshold ignores a negative Tc |
| pdf2-76 | S | Internal/PdfOxide/Text/OxSpanPostprocess.cs:681 | xberg-native-pdf/src/document/span_postprocess.rs | folds a leading spacing accent into the next letter without checking position |
| pdf2-80 | M | Internal/Commonmark/ComrakBridge.cs:214 | xberg/src/types/tables.rs | the first row is a header for every format except csv/org/typst; no declared header roles; discuss |
| pdf2-82 | M | Internal/Pdf/PdfStructure.cs:1507 | xberg/src/pdf/structure/paragraphs/short_entry.rs | no space-after, short-entry or display-row rule when paragraphs merge (62, 69 and 82 refine 61) |
| pdf2-83 | M | Internal/PdfOxide/Structure/OxStructTree.cs | xberg-native-pdf/src/structure/table_extractor.rs | no reader for tagged Table/TR/TH/TD |
| pdf2-96 | S | Internal/Pdf/PdfStructure.cs:1507 | xberg/src/pdf/structure/paragraphs.rs | a continuation never merges into a list item |
| pdf2-97 | S | Rendering/MarkdownRenderer.cs:18 | xberg/src/rendering/markdown.rs | underscores are escaped by the formatter, then un-escaped unconditionally |
| pdf2-100 | M | Internal/PdfOxide/Text/OxPageAssembler.cs:825 | xberg/src/pdf/native/hierarchy.rs | no side-by-side code listing handling |
| pdf2-103 | M | Internal/PdfOxide/Content/OxContentParser.cs:1755 | xberg-native-pdf/src/content/parser.rs | an unclosed string has byte-stepping recovery only |
| pdf2-105 | S | Internal/PdfOxide/Fonts/OxFontInfo.Metrics.cs:260 | xberg-native-pdf/src/extractors/text/span_merging.rs:250 | standard-14 fonts count as having no explicit widths, so a tiny overlap becomes a space |
| pdf2-110 | L | Internal/Pdf/PdfStructure.cs:3023 | xberg/src/pdf/structure/math_inline.rs | native TeX math is absent; discuss |
| pdf2-111 | M | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs:482 | xberg-native-pdf/src/document/painted.rs:58 | no white-text handling; discuss, upstream now drops it by default |
| pdf2-113 | L | Extractors/PdfExtractor.cs:718 | xberg-native-pdf/src/pipeline/reading_order/ | plain text keeps its own assembler order; discuss, upstream made it follow markdown |
| pdf2-114 | M | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs:482 | xberg-native-pdf/src/document/painted.rs:58 | no white-text handling; discuss, upstream now drops it by default |
| pdf2-124 | S | Internal/Pdf/PdfStructure.cs:874 | xberg/src/pdf/structure/paragraphs.rs | a font-size change over 1.5pt ends the paragraph even on the same visual line |
| pdf2-130 | S | Internal/Pdf/PdfStructure.cs:874 | xberg/src/pdf/structure/paragraphs.rs | a font-size change over 1.5pt ends the paragraph even on the same visual line |
| pdf2-144 | S | Internal/PdfOxide/Content/OxContentParser.cs:1638 | xberg-native-pdf/src/content/parser.rs | operands are read from the front, not the trailing ones |
| pdf2-150 | S | Internal/Pdf/PdfStructure.cs:2341 | xberg/src/pdf/structure/pipeline.rs | running heads are matched with their page digits, so one that differs only by number stays |
| pdf2-173 | S | Internal/Pdf/PdfStructure.cs:1386 | xberg/src/pdf/structure/paragraphs.rs:353 | same splitter breaks a table row that holds bullets |
| pdf2-189 | M | Internal/PdfOxide/Fonts/OxFontInfo.cs:545 | xberg-native-pdf/src/fonts/ligature_components.rs | no GSUB lookup for unmapped ligature glyphs |
| pdf2-190 | S | Internal/PdfOxide/Fonts/OxFontInfo.cs:545 | xberg-native-pdf/src/fonts/font_dict.rs | a ToUnicode of U+0000 gives U+FFFD instead of the /Differences name |
| pdf2-197 | M | Internal/Pdf/PdfContentExtractor.cs:247 | xberg-native-pdf/src/extractors/paths.rs | the path interpreter ignores gs and d |
| pdf2-198 | S | Internal/Pdf/PdfStructure.cs:2663 | xberg/src/pdf/structure/classify.rs:1332 | no math-operator check, so "X = Y" and "3.2 ± 0.1" count as numbered headings |
| pdf2-204 | S | Internal/Pdf/PdfStructure.cs:874 | xberg/src/pdf/structure/paragraphs.rs | a font-size change over 1.5pt ends the paragraph even on the same visual line |
| pdf2-219 | S | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs:1412 | xberg-native-pdf/src/extractors/text/xobjects.rs:660 | after a form the current font is looked up while the form fonts are still installed |
| pdf2-227 | S | Internal/PdfOxide/Fonts/OxCMap.cs:274 | xberg-native-pdf/src/fonts/cmap.rs | bfchar/bfrange are parsed line by line, so an entry broken over lines is lost |
| pdf2-233 | M | Internal/Commonmark/ComrakBridge.cs:214 | xberg/src/types/tables.rs | the first row is a header for every format except csv/org/typst; no declared header roles; discuss |
| pdf2-243 | M | Internal/Commonmark/ComrakBridge.cs:214 | xberg/src/types/tables.rs | the first row is a header for every format except csv/org/typst; no declared header roles; discuss |
| pdf2-247 | M | Internal/Commonmark/ComrakBridge.cs:214 | xberg/src/types/tables.rs | the first row is a header for every format except csv/org/typst; no declared header roles; discuss |
| pdf2-250 | L | Internal/Pdf/PdfStructure.cs:3023 | xberg/src/pdf/native/hierarchy/script_evidence.rs | the native PDF path emits no superscript/subscript annotations (DOCX half of 252 not judged here) |
| pdf2-252 | L | Internal/Pdf/PdfStructure.cs:3023 | xberg/src/pdf/native/hierarchy/script_evidence.rs | the native PDF path emits no superscript/subscript annotations (DOCX half of 252 not judged here) |
| pdf2-266 | M | Internal/PdfOxide/Text/OxPageAssembler.cs:825 | xberg/src/pdf/native/text/margin_notes.rs | no margin-note ordering |
| pdf2-270 | M | Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/document/key_value_rows.rs | no key-value row repair |
| pdf2-274 | S | Internal/Pdf/PdfLexer.cs:365 | xberg-native-pdf/src/document/objects.rs:1537 | the object number found is never compared with the one asked for |
| pdf2-278 | S | Internal/Pdf/PdfTableReconstruct.cs:1267 | xberg/src/pdf/table_reconstruct.rs:4023 | the numeric mantissa rejects thousands commas |
| pdf2-291 | S | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs:105 | xberg-native-pdf/src/extractors/text/operators.rs | no fixed-pitch word-gap recovery at the same place |
| pdf2-295 | S | Internal/Pdf/PdfPath.cs:188 | xberg-native-pdf/src/extractors/paths.rs | a stray MoveTo is counted in the path box |
| pdf2-296 | M | Internal/Pdf/PdfStructure.cs:1618 | xberg/src/pdf/structure/pipeline.rs:3299 | heading wrap compares right edges only; no hanging-indent, lowercase or chain rule |
| pdf2-304 | M | Internal/Pdf/PdfStructure.cs:1618 | xberg/src/pdf/structure/pipeline.rs:3299 | heading wrap compares right edges only; no hanging-indent, lowercase or chain rule |
| pdf2-305 | S | Internal/PdfOxide/Text/OxPageAssembler.cs:705 | xberg/src/pdf/native/text.rs:1943 | table rows vote for the column split; Rust filters grid rows first |
| pdf2-309 | S | Internal/PdfOxide/Text/OxPageAssembler.cs:705 | xberg/src/pdf/native/text.rs:1943 | the split vote has no blank-line, maximum-gap or hanging-number guard |
| pdf2-311 | S | Internal/PdfOxide/Text/OxPageExtractor.cs:73 | xberg/src/pdf/native/hierarchy.rs | page size is taken as urx/ury, not the extent, so a MediaBox off the origin skews width and margin tests |
| pdf2-312 | S | Internal/Pdf/PdfStructure.cs:1618 | xberg/src/pdf/structure/pipeline.rs:3327 | the same right-edge-only test has no closing rule for a run-in sub-heading; port with 296 |
| pdf2-314 | M | Internal/PdfOxide/Fonts/OxFontInfo.Metrics.cs:35 | xberg-native-pdf/src/fonts/font_dict.rs:3350 | Type0 widths are looked up by character code; Rust maps code to CID first |
| pdf2-317 | M | Internal/Pdf/PdfStructure.cs:1618 | xberg/src/pdf/structure/pipeline.rs:3299 | heading wrap compares right edges only; no hanging-indent, lowercase or chain rule |
| pdf2-319 | S | Internal/PdfOxide/Text/OxPageAssembler.cs:705 | xberg/src/pdf/native/text.rs:1943 | the split vote has no blank-line, maximum-gap or hanging-number guard |
| office-21 | M | Core/Derive.cs:99 | rendering/ | Opt-in per-page rendering slices elements per page, so ordered lists restart and footnote definitions repeat per page. |
| office-22 | S | Rendering/DjotRenderer.cs:125 | extractors/docx.rs | Djot uses the flat RenderAnnotatedText, which drops an annotation overlapping an earlier one, losing the italic of bold-italic text. |
| office-24 | M | Core/Derive.cs:525 | extraction/docx/table/mod.rs | RowSpan/ColSpan are always 1 in the document structure and HTML; short rows are not padded in cells. |
| office-25 | S | Extractors/DocxExtractor.cs:589 | extraction/docx/table/mod.rs | Cell paragraphs are joined with a space, upstream uses a newline / &lt;br>. DISCUSS. |
| office-27 | S | Extractors/DocxExtractor.cs:589 | extraction/docx/table/mod.rs | Same as office-25, with a space in Djot and w:br inside a cell. |
| office-28 | S | Extractors/AsciiDocExtractor.cs:781 | extractors/asciidoc/ | CountColumns reads [cols=3] as one column and does not split on ';'; repeat counts sum in an unchecked int. |
| office-29 | S | Extractors/AsciiDocExtractor.cs:225 | extractors/asciidoc/ | '&lt;&lt;&lt;' and ''' lines fall through to ParseParagraph and stay as text. |
| office-30 | S | Extractors/AsciiDocExtractor.cs:761 | extractors/asciidoc/ | ListMarker knows only '*', '.', '-': '1. first' items run together into one paragraph. |
| office-32 | M | Extractors/AsciiDocExtractor.cs:435 | extractors/asciidoc/ | A row line opening with a specifier ('3+ ', 'h ') is glued to the previous cell; spans are ignored; no cell budget in the parser. |
| office-33 | S | Extractors/AsciiDocExtractor.cs:798 | extractors/asciidoc/ | line.Split(' ') splits on an escaped pipe. |
| office-37 | S | Extractors/DocxExtractor.cs:100 | extraction/docx/parser.rs | pPrChange and missing ilvl are right, but numId=0 (numbering removed) is still treated as a list item. |
| office-40 | M | Extractors/DocExtractor.cs:784 | extraction/doc/papx.rs | No .doc table support at all, so no nested tables (needs office-100 first). |
| office-43 | M | Extractors/HwpxExtractor.cs:174 | extractors/hwpx.rs | HWPX: nested tables are emitted and their text is repeated in the outer cell (:221); HWP: none. |
| office-46 | S | Internal/Ooxml/DocxReader.cs:701 | extraction/docx/parser.rs | FormatEnabled treats w:val="off" as on. |
| office-50 | S | Internal/Ooxml/DocxReader.cs:507 | extraction/docx/table/mod.rs | w:cellDel is ignored, so a tracked-deleted cell stays in the row. |
| office-54 | S | Internal/Ooxml/XlsxReader.cs:301 | extraction/excel/unavailable_formulas.rs | A formula cell without a cached value is dropped silently (also .xls/.xlsb/.ods). |
| office-56 | S | Internal/Rtf/RtfParser.cs:124 | extractors/rtf/ | Adjacent spans with the same formatting are not merged, so Markdown gets **pre****fix**. |
| office-57 | S | Internal/Rtf/RtfParser.cs:1151 | extractors/rtf/ | Notes are literal [^N] text and "[^N]: ..." paragraphs, which Markdown then escapes. |
| office-59 | M | Extractors/DocExtractor.cs:784 | extraction/doc/papx.rs | See office-40; end state is office-40. |
| office-63 | S | Extractors/DocxExtractor.cs:598 | extraction/docx/table/mod.rs | Cells, notes and headers hold RunsToMarkdown text rendered through MkText, so &lt;u>/~~ markup can come out escaped, and Table.Cells carries markup. |
| office-65 | M | Internal/Ooxml/XlsxReader.cs:249 | extraction/excel/table_budget/ | Over-budget sheets fail the whole workbook instead of keeping the leading rows with a warning. |
| office-72 | S | Extractors/XlsxExtractor.cs:62 | extraction/excel/table_budget.rs | ChargeSheets throws for the workbook; superseded upstream by office-84/65 (skip or truncate per sheet). |
| office-78 | S | Internal/Ooxml/OmmlMath.cs:59 | extraction/docx/math/ | No groupChr case (its content is lost) and n-th root degree is dropped when degHide is absent; PPTX reads no math at all (PptxReader.cs:293). |
| office-79 | M | Extractors/PptExtractor.cs:129 | extraction/ppt/mod.rs | Tables on .ppt slides are not extracted as tables. |
| office-82 | M | Extractors/XlsxExtractor.cs:155 | extraction/derive.rs | Sheet pages hold Markdown even for plain output, with the "## name" heading twice; DOCX/PPTX return no real pages. |
| office-83 | S | Extractors/DocxExtractor.cs:192 | extraction/docx/drawing.rs | A drawn shape without an image relationship is skipped, so its description is lost. |
| office-84 | S | Core/Security.cs | extraction/excel/table_budget.rs | One sheet over the limit fails the whole workbook. |
| office-85 | S | Extractors/DocxExtractor.cs:139 | extraction/docx/parser.rs | A URI is pushed per run and de-duplicated on the first, so the label is only the first run's text. |
| office-86 | S | Extractors/DocxExtractor.cs:127 | extraction/docx/parser.rs | The item kind is the first level's, not the item's own level's. |
| office-89 | M | Extractors/DocExtractor.cs:436 | extraction/doc/chpx.rs | Super/subscript is not read (needs the CHPX reader of office-58). |
| office-90 | M | Extractors/PptxExtractor.cs:112 | extractors/pptx.rs | With plain output the document is built by re-parsing the plain string, so slide titles and tables are not headings/tables in the structure or in Tables. |
| office-94 | S | Extractors/DocxExtractor.cs:598 | extraction/docx/table/mod.rs | Equations in cells travel as literal $...$ in cell text, which goes through text escaping instead of a math node. |
| office-97 | M | Extractors/DocExtractor.cs:787 | extraction/doc/images.rs | .doc pictures are not extracted; picture characters are dropped. |
| office-98 | S | Internal/Ooxml/XlsxReader.cs:330 | extraction/excel.rs | General floats print the shortest round trip (0.30000000000000004); same at BiffReader.cs:487 and OdsExtractor.cs:433. |
| office-99 | M | Extractors/AsciiDocExtractor.cs:634 | extractors/asciidoc/ | No &lt;&lt;xref>>, pass:/+...+ passthrough, backslash escape or ' +' hard-break handling; the markup stays in the text. |
| office-103 | S | Extractors/DocExtractor.cs:436 | extraction/doc/mod.rs | Field state is per paragraph, so a TOC field spanning paragraphs can leak its instruction. |
| office-104 | S | Extractors/PptExtractor.cs:119 | extractors/ppt.rs | Notes are pushed as definitions with no reference and no Footnote layer, so plain output drops them. |
| office-109 | S | Extractors/CsvExtractor.cs:233 | extractors/csv/ | Table.Markdown does not escape ' ' or line breaks (rendered output goes through the renderer). |
| office-110 | S | Internal/Ooxml/DocxReader.cs:503 | extraction/docx/table/mod.rs | gridBefore/gridAfter are ignored, so cells shift columns. |
| office-111 | S | Internal/Ooxml/DocxReader.cs:652 | extraction/docx/parser.rs | Whitelist of six formats; other numbered formats become bullets. |
| office-113 | S | Internal/Ooxml/DocxReader.cs:399 | extraction/docx/parser.rs | w:cr and w:ptab are ignored, joining words; so are noBreakHyphen and sym. |
| office-114 | M | Extractors/HwpxExtractor.cs:199 | extractors/hwpx.rs | HWPX pictures are not extracted at all. |
| office-118 | S | Extractors/DocExtractor.cs:563 | extraction/doc/mod.rs | Most subdocuments are emitted, endnotes and header text boxes are not. |
| office-120 | S | Internal/Excel/ExcelNumberFormat.cs:512 | extraction/excel/datetime.rs | Dates and times are rendered, but elapsed time ([h]:mm) falls back to the raw serial, and ODS durations print as "DURATION: PT..." (OdsExtractor.cs:318; upstream still does for ISO durations). |
| office-123 | S | Extractors/OdsExtractor.cs:351 | extraction/excel/table_budget/ods.rs | XLSX row-only dimensions are fine; in ODS, indentation whitespace between elements of a string cell is appended to its text. |
| office-127 | S | Extractors/DocExtractor.cs:58 | extraction/doc/mod.rs | Magic 0xA5DC (Word 6/95) is rejected, so those files always fail; no fast-saved error. |
| office-129 | M | Extractors/PptExtractor.cs:129 | extraction/ppt/embedded.rs | Embedded OLE objects are not extracted into Children. |
| other-1 | M | Extractors/XmlExtractor.cs; Internal/Commonmark/ComrakBridge.cs (attributes only read for list label, language, admonition) | extractors/xml.rs | prose attributes appear only in plain text |
| other-7 | M | Core/Mime.cs:662 (KML only) | extractors/gpx, kmz | no GPX or KMZ |
| other-9 | M | none | extractors/dxf | no DXF text extraction |
| other-11 | M-L | none | extractors/step/ifc | no IFC/STEP |
| other-62 | S | Extractors/OrgExtractor.cs (no ": " handling) | extractors/orgmode.rs | fixed-width lines are read as paragraph text |
| other-63 | S | Extractors/OrgExtractor.cs:180-198 | extractors/orgmode.rs | priority cookie stays in the heading; tags right after it not split |
| other-64 | S | Extractors/LatexExtractor.cs:74 | extractors/latex | \title is read from one line only and keeps inline commands |
| other-65 | S | Extractors/RstExtractor.cs:689-692; DocbookExtractor.cs:203-208 | extractors/rst.rs, docbook.rs | ".. note:: Text" keeps the text in the admonition kind; DocBook title folded into the body |
| other-66 | S | Extractors/RstExtractor.cs:243 | extractors/rst.rs | simple-table columns are cut at byte offsets and the last column is truncated |
| other-69 | S | Internal/Math/MathMl.cs:141 | formula delimiter stripping | \( \) not stripped and $$$$ kept |
| other-82 | S | Extractors/XmlExtractor.cs:171-180,547-556 | shared decoder | no declared-encoding or detected-charset decoding |
| other-88 | S | no GPX/KMZ extractor | extractors/gpx, kmz | rules to follow when porting 7 |
| other-89 | S | no GPX/KMZ extractor | extractors/gpx, kmz | rules to follow when porting 7 |
| other-90 | S | no GPX/KMZ extractor | extractors/gpx, kmz | rules to follow when porting 7 |
| other-112 | M | Extractors/MarkdownExtractor.cs:312-329 | extractors/markdown.rs | text after a block inside an item is not kept as its own part of the item; same rewrite as 215 |
| other-113 | M | Extractors/RtfExtractor.cs:222-230; Core/Config.cs | extractors/rtf, hwpx, wordperfect | no include_headers/include_footers option; HWPX headers and footers never read (RTF already has header layers, no text at body start) |
| other-156 | M | Rendering/DjotRenderer.cs:37-46,97-98,122-133 | rendering/djot | Djot text is emitted unescaped |
| other-157 | M | Rendering/DjotRenderer.cs:37-46,97-98,122-133 | rendering/djot | Djot text is emitted unescaped |
| other-158 | M | Rendering/DjotRenderer.cs:37-46,97-98,122-133 | rendering/djot | Djot text is emitted unescaped |
| other-159 | M | Rendering/DjotRenderer.cs:37-46,97-98,122-133 | rendering/djot | Djot text is emitted unescaped |
| other-160 | M | Rendering/DjotRenderer.cs:37-46,97-98,122-133 | rendering/djot | Djot text is emitted unescaped |
| other-168 | S | Internal/Commonmark/ComrakBridge.cs:213-218,602-630 | rendering/comrak_bridge | header row decided by source format only, not by table header metadata |
| other-174 | S | Internal/Html/HtmlToMarkdown.cs:3387-3432 | extraction/html (markdown normalizer) | same normalizer rewrites the closing --- of a leading YAML block as a setext heading |
| other-177 | S | Internal/Email/ContentTransferDecoder.cs:37-57; HtmlStructure.cs:529,567 | extractors/email | a base64 body with one stray byte is returned undecoded; &lt;title> text passes through |
| other-180 | S-M | Extractors/JupyterExtractor.cs:231,269,290 | extractors/jupyter | no ANSI removal or carriage-return overwrite in any output kind |
| other-185 | S | Extractors/MarkdownExtractor.cs:314+ (image/link handling) | extractors/markdown.rs | images inside a paragraph are pushed as separate elements before the paragraph text |
| other-186 | S-M | Internal/Math/MathMl.cs:697 | extraction math/mathml | no mmultiscripts or invisible-operator handling; munderover becomes nested \overset/\underset |
| other-187 | S | Extractors/StructuredExtractor.cs:381; Internal/Toml/TomlParser.cs:16 | extractors/structured.rs | TOML dates print under $__toml_private_datetime |
| other-189 | S | Extractors/LatexExtractor.cs:658-659,734 | extractors/latex | each \ref/\cite is pushed as its own [key] paragraph before the text |
| other-191 | S | Internal/Archive/ZipReader.cs:49,64 | extractors/archive | no guard around reading a member, so one encrypted entry fails the archive |
| other-193 | S-M | Extractors/JupyterExtractor.cs:231,269,290 | extractors/jupyter | no ANSI removal or carriage-return overwrite in any output kind |
| other-195 | S | Core/Mime.cs:687-691; Extractors/LatexExtractor.cs:16 | core/mime.rs | standard LaTeX, shell and Apple iWork MIME aliases missing |
| other-196 | S | Core/Extractor.cs:159-166; Core/Mime.cs:101 | core/mime.rs | octet-stream given by the caller is never re-detected; non-UTF-8 text bytes give null rather than text/plain |
| other-198 | S | Extractors/WebVttExtractor.cs:339-345 | extractors/webvtt | numeric references, &quot;, &apos; not decoded; ruby text kept |
| other-200 | S | Internal/Commonmark/CommonMarkFormatter.cs:271 | rendering/markdown.rs | Raw node is written with no line end or blank line after it, so the next block can join the raw HTML block |
| other-203 | S | Extractors/FictionBookExtractor.cs:272-440,512 | extractors/fictionbook.rs | note references split the paragraph; the note title is repeated in the definition |
| other-205 | M | Extractors/RstExtractor.cs (inline parsing) | extractors/rst.rs | named references keep their markup and replace:: is not applied |
| other-207 | S-M | Extractors/JupyterExtractor.cs:231,269,290 | extractors/jupyter | no ANSI removal or carriage-return overwrite in any output kind |
| other-208 | S | Extractors/RstExtractor.cs:120,979-981 | extractors/rst.rs | "Text::" loses its colon; line blocks are joined with their bars |
| other-210 | S | Extractors/OrgExtractor.cs:264-287 | extractors/orgmode.rs | comment lines and BEGIN_COMMENT blocks are extracted |
| other-212 | M | Internal/Html/HtmlToMarkdown.cs:1801; Extractors/HtmlExtractor.cs:118 | extraction/html | inline MathML loses its place (same fix as 74); the bold-cell and pre-link parts not verified |
| other-219 | S | Internal/Commonmark/ComrakBridge.cs:254-261 | rendering/comrak_bridge | a footnote reference attaches only when the last child is a Paragraph; after a list item, heading or table it starts its own block |
| other-241 | S | Internal/Commonmark/CommonMarkFormatter.cs:171; Rendering/Common.cs:254-276 | rendering/markdown.rs | a tab in text is written &#9; |
| other-258 | S | Core/Extractor.cs:159-166; Core/Mime.cs:101 | core/mime.rs | octet-stream given by the caller is never re-detected; non-UTF-8 text bytes give null rather than text/plain |

## Value L-M (14)

| Entry | Effort | C# | Rust | Reason |
|---|---|---|---|---|
| other-8 | L | none | extractors/shapefile | no Shapefile support |
| other-10 | M | none | extractors/gml | GML read as generic XML only |
| other-13 | M | none | extractors/dxf, iges | no binary DXF or IGES |
| other-91 | M | Extractors/ImageExtractor.cs | tiff frames | frames are counted, not surfaced as images |
| other-95 | S | Internal/Commonmark/CommonMarkFormatter.cs:143-171 | rendering/markdown.rs | an underscore-only line is not specially escaped |
| other-125 | S | Internal/Email/MimeParser.cs (CleanHtmlContent:514) | mail-parser | block tags removed with nothing between (OneTwo); affects the message's plain body field, the element stream uses HtmlStructure |
| other-138 | M | Types/DocumentStructure.cs:46-60 | types/annotations, rendering | no math annotation kind; inline math travels as literal $..$ text (Extractors/MarkdownExtractor.cs:431) |
| other-170 | M | Extractors/DjotExtractor.cs:84-88,345-404; Internal/Djot/DjotParser.cs:15,44,464 | extractors/djot | captions and smart punctuation are deliberately dropped (straight quotes disappear from text) and footnote blocks share one buffer; judged from the parser, individual sub-cases not traced |
| other-175 | M | Extractors/DjotExtractor.cs:84-88,345-404; Internal/Djot/DjotParser.cs:15,44,464 | extractors/djot | captions and smart punctuation are deliberately dropped (straight quotes disappear from text) and footnote blocks share one buffer; judged from the parser, individual sub-cases not traced |
| other-176 | M | Extractors/DjotExtractor.cs:84-88,345-404; Internal/Djot/DjotParser.cs:15,44,464 | extractors/djot | captions and smart punctuation are deliberately dropped (straight quotes disappear from text) and footnote blocks share one buffer; judged from the parser, individual sub-cases not traced |
| other-178 | M | Extractors/DjotExtractor.cs:84-88,345-404; Internal/Djot/DjotParser.cs:15,44,464 | extractors/djot | captions and smart punctuation are deliberately dropped (straight quotes disappear from text) and footnote blocks share one buffer; judged from the parser, individual sub-cases not traced |
| other-181 | M | Extractors/DjotExtractor.cs:84-88,345-404; Internal/Djot/DjotParser.cs:15,44,464 | extractors/djot | captions and smart punctuation are deliberately dropped (straight quotes disappear from text) and footnote blocks share one buffer; judged from the parser, individual sub-cases not traced |
| other-201 | M | Extractors/DjotExtractor.cs:84-88,345-404; Internal/Djot/DjotParser.cs:15,44,464 | extractors/djot | captions and smart punctuation are deliberately dropped (straight quotes disappear from text) and footnote blocks share one buffer; judged from the parser, individual sub-cases not traced |
| dropped-430 | L | Internal/Rtf/RtfImages.cs:61-62 | EMF/WMF text | no native text from EMF/WMF pictures |

## Value L (57)

| Entry | Effort | C# | Rust | Reason |
|---|---|---|---|---|
| pdf1-6 | S | Core/PdfOptions.cs | xberg-native-pdf/src/document/pages.rs:20 (limit_pages) | no option to read only the first N pages (feature) |
| pdf1-47 | S | Internal/Pdf/PdfStructure.cs:1179 | xberg/src/pdf/structure/paragraphs.rs | blank rows of a numbered listing; depends on 46 |
| pdf1-61 | M | Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/document/columns.rs | no rule for two copies of one table side by side |
| pdf1-86 | M | Internal/Pdf/PdfStructure.cs:2654; Internal/Pdf/PdfPageNumber.cs:160 | xberg/src/pdf/structure/page_number.rs | any text starting with a section sign is a section pattern; running section labels stay as headings |
| pdf1-107 | M | Internal/PdfOxide/Content/OxContentParser.cs:3068,3288 | xberg-native-pdf/src/content/parser.rs | an unclosed &lt;&lt; or &lt; hex string is not bounded at the next complete operator line |
| pdf1-136 | S | Internal/Pdf/PdfStructure.cs:2845 | xberg/src/pdf/structure/assembly.rs | table slot uses the top edge only; formula part is NA |
| pdf1-139 | M | Internal/Pdf/PdfStructure.cs (table tiers) | xberg/src/pdf/structure/assembly.rs | raised mark in a short cell loses its superscript; the math part belongs to 150 |
| pdf1-142 | M | Types/Annotations.cs:32; Internal/Pdf/PdfAnnotations.cs | xberg/src/pdf/native/annotations.rs | no vertices, ink list, /Measure or viewport data (feature) |
| pdf1-148 | M | Internal/Pdf/PdfSpatialTables.Cluster.cs:846 | xberg/src/pdf/structure/table_grid.rs | PDF tables reach renderers as a plain string grid: no multi-row headers or spans |
| pdf1-158 | M | Internal/Pdf/PdfSpatialTables.Cluster.cs:846 | xberg/src/pdf/structure/table_grid.rs | PDF tables reach renderers as a plain string grid: no multi-row headers or spans |
| pdf1-159 | M | Internal/Pdf/PdfSpatialTables.Cluster.cs:846 | xberg/src/pdf/structure/table_grid.rs | PDF tables reach renderers as a plain string grid: no multi-row headers or spans |
| pdf1-195 | S | Internal/Pdf/PdfStructure.cs:2341 | xberg/src/pdf/structure/classify.rs | repeat match is on the exact normalised text, so word order matters |
| pdf1-197 | M | Internal/Pdf/PdfSpatialTables.cs (no counterpart) | xberg/src/pdf/structure/pipeline.rs | no exact-geometry handling of glyphs beside a table |
| pdf1-198 | M | Internal/Pdf/PdfSpatialTables.Cluster.cs:846 | xberg/src/pdf/structure/table_grid.rs | PDF tables reach renderers as a plain string grid: no multi-row headers or spans |
| pdf1-213 | M | Internal/Pdf/PdfSpatialTables.cs (no counterpart) | xberg/src/pdf/structure/pipeline.rs | no exact-geometry handling of glyphs beside a table |
| pdf1-225 | S | Internal/Pdf/PdfStructure.cs (ParagraphText) | xberg/src/pdf/structure/lines.rs:271 | no word gap kept after a raised note number |
| pdf1-229 | M | Internal/Pdf/PdfSpatialTables.cs (no counterpart) | xberg/src/pdf/structure/pipeline.rs | no exact-geometry handling of glyphs beside a table |
| pdf1-240 | S | Internal/PdfOxide/Text/OxTextExtractor.Core.cs:287 | xberg-native-pdf/src/extractors/text/marked_content.rs:305 | raw byte search for "PlacedPDF" misses an escaped tag name |
| pdf1-308 | M | Extractors/PdfExtractor.cs:143-158 | xberg/src/extractors/pdf | structured elements are built only for Markdown/Djot/HTML, so IncludeDocumentStructure with Plain has a flat tree; DISCUSS (changes plain content) |
| pdf2-3 | S | Core/PdfOptions.cs | xberg/src/core/config/ | no annotations_in_content option; discuss |
| pdf2-34 | S | Extractors/StructuredExtractor.cs:82 | xberg/src/extractors/structured.rs | still writes flattened_fields and per-path keys; discuss |
| pdf2-56 | S | Internal/PdfOxide/Content/OxContentParser.cs:2451 | xberg-native-pdf/src/content/parser.rs | the fast name parser does not decode #xx |
| pdf2-75 | S | Internal/PdfOxide/Fonts/OxFontTypes.cs:941 | xberg-native-pdf/src/fonts/font_dict.rs | standard-14 widths have no accent codes, so they get the default |
| pdf2-155 | M | Internal/Pdf/PdfSpatialTables.Cluster.cs:846 | xberg-native-pdf/src/structure/spatial_table_detector.rs | header roles come from font size only, and there is no header rowspan |
| pdf2-170 | M | Internal/PdfOxide/Fonts/OxFontInfo.cs:787 | xberg-native-pdf/src/fonts/unmapped_minus.rs | no unmapped-minus recovery (needs glyph outlines) |
| pdf2-212 | S | Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut_legend.rs | no legend handling in heading synthesis |
| pdf2-213 | S | Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut_legend.rs | no legend handling in heading synthesis |
| pdf2-216 | M | Internal/Pdf/PdfSpatialTables.Cluster.cs:846 | xberg-native-pdf/src/structure/spatial_table_detector.rs | header roles come from font size only, and there is no header rowspan |
| pdf2-218 | S | Internal/Pdf/PdfContentExtractor.cs | xberg-native-pdf/src/extractors/paths.rs | dash pattern is not recorded; the grouped-leaf-header part goes with 155 |
| pdf2-220 | M | Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs:651 | no stepped-baseline prose handling |
| pdf2-229 | S | Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut_legend.rs | no legend handling in heading synthesis |
| pdf2-230 | M | Internal/Pdf/PdfSpatialTables.Cluster.cs:659 | xberg-native-pdf/src/structure/spatial_table_detector.rs | no recovery of painted double-rule grids |
| pdf2-240 | S | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs:1412 | xberg-native-pdf/src/extractors/text/xobjects.rs | spans cached from a form cut at the depth limit are reused |
| pdf2-241 | S | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs:1412 | xberg-native-pdf/src/extractors/text/xobjects.rs | the form cache key has no clip context |
| pdf2-276 | M | Types/Tables.cs:6 | xberg/src/types/tables.rs | the table model carries no header spans; goes with 4/8 |
| pdf2-289 | M | Internal/Pdf/PdfScanDetect.cs:99 | xberg/src/pdf/ | the scan score uses no native-text coverage |
| office-1 | M | Extractors/XlsxExtractor.cs:15 | extraction/excel/final_view.rs | Opt-in "as a reader sees it" view is absent (number formats are already rendered, hidden sheets are only labelled); upstream default is unchanged. |
| office-11 | S | Internal/Odf/OdfContentParser.cs:692 | extractors/odt.rs | Image bytes are attached unconditionally; deliberate here (CLAUDE.md, "ExtractImages"), DISCUSS rather than copy. |
| office-20 | S | Core/Derive.cs:39 | extraction/derive.rs | C# always returns Pages; upstream now returns them only on request, DISCUSS (breaking for consumers). |
| office-44 | M | Core/Config.cs | extraction/docx/hidden_text.rs | No content filter exists in C#; opt-in feature with unchanged default. |
| office-47 | S | Internal/Ooxml/DocxReader.cs:131 | extraction/docx/section.rs | Header/footer type (first/even/default) is not recorded. |
| office-48 | M | Internal/Ooxml/DocxReader.cs:131 | extraction/docx/section.rs | Every header/footer part is taken, referenced or not; visible only on the structure's header/footer layers. |
| office-49 | S | Internal/Ooxml/DocxReader.cs:131 | extraction/docx/section.rs | Follows office-48. |
| office-51 | S | Internal/Ooxml/PptxReader.cs:217 | extraction/pptx/parser.rs | Mostly LocalName-based, but table/chart/SmartArt URIs, xfrm and r:id use transitional namespaces only, so a strict ISO deck loses them. |
| office-61 | M | Core/Config.cs | extractors/docx.rs | No include_headers/include_footers options; default output is the same as upstream's. |
| office-88 | S | Internal/Ooxml/XlsxReader.cs:216 | extraction/excel.rs | A missing worksheet part becomes an empty sheet without a warning; other sheets survive. |
| office-91 | S | Internal/Ooxml/PptxReader.cs:519 | extraction/pptx/parser.rs | Chart values are copied raw, with binary noise digits. |
| office-96 | S | Extractors/DocxExtractor.cs:74 | extractors/docx.rs | Whitespace-only text beside a display equation still becomes a paragraph or list item. |
| office-106 | S | Internal/Ooxml/DocxReader.cs:524 | extraction/docx/parser.rs | showingPlcHdr is not checked where controls are read (cells, headers); do together with w:sdt support (see EXTRA). |
| other-12 | M | Extractors/ImageExtractor.cs | extractors/image.rs | no GeoTIFF summary |
| other-100 | S | Internal/Html/HtmlToMarkdown.cs:817 | extraction/html options | &lt;u> is unmarked and there is no option (upstream default is also unmarked) |
| other-109 | S | - | - | DISCUSS: &lt;br> as backslash instead of two spaces (HtmlToMarkdown.cs:2135) |
| other-143 | S | - | - | DISCUSS: $..$ is already what the port writes; the prose \$ and TeX escaping part is a decision with 93 |
| other-169 | S | Extractors/WebVttExtractor.cs (ParseTimestamp, ParseVoiceTag) | extractors/webvtt | unchecked timestamp arithmetic; speaker names not decoded |
| other-217 | S | Core/Mime.cs:603 vs Internal/Code/CodeLanguages.cs:116 | core/mime.rs | .dot always maps to Word, so Graphviz never reaches the code extractor |
| other-237 | S | Internal/Code/CodeLanguages.cs | core/formats.rs | .baml absent |
| other-240 | S | Internal/Html/HtmlToMarkdown.cs:843 | html conversion options | no option to replace or drop inline data: images |

## Unsure (91)

| Entry | Effort | C# | Rust | Reason |
|---|---|---|---|---|
| pdf1-36 | - | Internal/Pdf/PdfStructure.cs (ParagraphText) | xberg/src/pdf/structure/paragraphs.rs | C# joins over all words of a paragraph; needs a before/after run on goldens to see whether any output differs |
| pdf1-39 | - | Internal/Pdf/PdfStructure.cs:2783 | xberg/src/pdf/structure/pipeline.rs | turned heading inside a table box; the box filter would drop it, but needs the fixture |
| pdf1-41 | - | Internal/PdfOxide/Text/OxTextExtractor.Spans.cs:776 | xberg-native-pdf/src/extractors/text/ocr_layer_rows.rs | word size across a gutter in an invisible OCR text layer; needs the fixture |
| pdf1-49 | - | Extractors/PdfExtractor.cs (tables); Internal/Pdf/PdfStructure.cs:2783 | xberg/src/pdf/structure/pipeline.rs | table boxes on turned pages: open in dotnet/TODO.md as rotated table frames; needs the fixture |
| pdf1-59 | - | Internal/PdfOxide/Text/OxTextExtractor.Core.cs:509 | xberg-native-pdf/src/extractors/text/marked_content.rs | untyped pagination artifacts on large streams; needs IRS 15-T |
| pdf1-79 | - | Internal/Pdf/PdfDocument.cs:480 | xberg-native-pdf/src/document/pages.rs | pages are counted by walking Kids; pages outside the tree are not recovered (needs a file with a wrong tree) |
| pdf1-80 | - | Internal/Pdf/PdfSpatialTables.cs:1606 | xberg-native-pdf/src/extractors/text/span_merging.rs | bullet space taken from the item text; needs the fixture |
| pdf1-88 | - | Internal/PdfOxide/Text/OxTextExtractor.Decoding.cs:150-177 | xberg-native-pdf/src/extractors/text/turned_runs.rs | turned text with unequal scales, scripts beside turned runs, or runs cut at the page edge; needs a synthetic rotated PDF |
| pdf1-89 | - | Internal/PdfOxide/Text/OxTextExtractor.Decoding.cs:150-177 | xberg-native-pdf/src/extractors/text/turned_runs.rs | turned text with unequal scales, scripts beside turned runs, or runs cut at the page edge; needs a synthetic rotated PDF |
| pdf1-90 | - | Internal/PdfOxide/Text/OxTextExtractor.Decoding.cs:150-177 | xberg-native-pdf/src/extractors/text/turned_runs.rs | turned text with unequal scales, scripts beside turned runs, or runs cut at the page edge; needs a synthetic rotated PDF |
| pdf1-91 | - | Internal/Pdf/PdfStructure.cs | xberg/src/pdf/structure/classify.rs | sentence-heading rule opening with an article; needs the fixture |
| pdf1-97 | - | Internal/Pdf/PdfColumnReorder.cs; Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column edge cases in an algorithm that differs from upstream; each needs its fixture, port with the column group |
| pdf1-105 | - | Internal/Pdf/PdfSpatialTables*.cs, PdfTableReconstruct*.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs, table_extractor.rs; xberg/src/pdf/table_reconstruct.rs | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-127 | - | Internal/Pdf/PdfSpatialTables*.cs, PdfTableReconstruct*.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs, table_extractor.rs; xberg/src/pdf/table_reconstruct.rs | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-149 | - | Internal/PdfOxide/Text/OxTextExtractor.Spans.cs:142 | xberg-native-pdf/src/extractors/text/span_ordering.rs | raised ordinals, signed powers, primes and suffixes: partly covered by the half-em snap; need fixtures |
| pdf1-170 | - | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs | xberg-native-pdf/src/extractors/text/tj_arrays.rs | one string spanning a wide tracking gap; needs a fixture |
| pdf1-178 | - | Internal/Pdf/PdfColumnReorder.cs; Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column edge cases in an algorithm that differs from upstream; each needs its fixture, port with the column group |
| pdf1-202 | - | Internal/Pdf/PdfStructure.cs | xberg/src/pdf/structure/paragraphs.rs | list items moved out of a sentence; needs the GH#2658 fixture |
| pdf1-210 | - | Internal/Pdf/PdfSpatialTables*.cs, PdfTableReconstruct*.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs, table_extractor.rs; xberg/src/pdf/table_reconstruct.rs | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-211 | - | Internal/PdfOxide/Text/OxPageAssembler.cs | xberg-native-pdf/src/document/text_assembly.rs | plain-text row and panel ordering; needs fixtures |
| pdf1-214 | - | Internal/Pdf/PdfSpatialTables*.cs, PdfTableReconstruct*.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs, table_extractor.rs; xberg/src/pdf/table_reconstruct.rs | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-218 | - | Internal/Pdf/PdfSpatialTables*.cs, PdfTableReconstruct*.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs, table_extractor.rs; xberg/src/pdf/table_reconstruct.rs | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-220 | - | Internal/PdfOxide/Text/OxTextExtractor.Spans.cs:142 | xberg-native-pdf/src/extractors/text/span_ordering.rs | raised ordinals, signed powers, primes and suffixes: partly covered by the half-em snap; need fixtures |
| pdf1-224 | - | Internal/Pdf/PdfSpatialTables*.cs, PdfTableReconstruct*.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs, table_extractor.rs; xberg/src/pdf/table_reconstruct.rs | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-227 | - | Internal/Pdf/PdfSpatialTables*.cs, PdfTableReconstruct*.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs, table_extractor.rs; xberg/src/pdf/table_reconstruct.rs | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-228 | - | Internal/PdfOxide/Text/OxPageAssembler.cs | xberg-native-pdf/src/document/text_assembly.rs | plain-text row and panel ordering; needs fixtures |
| pdf1-230 | - | Internal/PdfOxide/Text/OxPageAssembler.cs | xberg-native-pdf/src/document/text_assembly.rs | plain-text row and panel ordering; needs fixtures |
| pdf1-233 | - | Internal/Pdf/PdfSpatialTables*.cs, PdfTableReconstruct*.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs, table_extractor.rs; xberg/src/pdf/table_reconstruct.rs | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-237 | - | Internal/PdfOxide/Text/OxTextExtractor.Spans.cs:142 | xberg-native-pdf/src/extractors/text/span_ordering.rs | raised ordinals, signed powers, primes and suffixes: partly covered by the half-em snap; need fixtures |
| pdf1-238 | - | Internal/PdfOxide/Text/OxTextExtractor.Spans.cs:142 | xberg-native-pdf/src/extractors/text/span_ordering.rs | raised ordinals, signed powers, primes and suffixes: partly covered by the half-em snap; need fixtures |
| pdf1-243 | - | Internal/Pdf/PdfSpatialTables*.cs, PdfTableReconstruct*.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs, table_extractor.rs; xberg/src/pdf/table_reconstruct.rs | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-247 | - | Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/document/text_assembly.rs | fused adjacent values on leftward jumps; needs the fixture |
| pdf1-258 | - | Internal/Pdf/PdfSpatialTables*.cs, PdfTableReconstruct*.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs, table_extractor.rs; xberg/src/pdf/table_reconstruct.rs | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-259 | - | Extractors/PdfExtractor.cs (tables); Internal/Pdf/PdfStructure.cs:2783 | xberg/src/pdf/structure/pipeline.rs | table boxes on turned pages: open in dotnet/TODO.md as rotated table frames; needs the fixture |
| pdf1-267 | - | Internal/Pdf/PdfColumnReorder.cs; Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column edge cases in an algorithm that differs from upstream; each needs its fixture, port with the column group |
| pdf1-272 | - | Internal/PdfOxide/Layout/OxPageOrder.cs:200 | xberg-native-pdf/src/text/bidi.rs | RTL word runs are reordered after the MCID order; needs a tagged Arabic/Hebrew PDF |
| pdf1-274 | - | Internal/PdfOxide/Text/OxTextExtractor.Spans.cs:826 | xberg-native-pdf/src/extractors/text/span_merging.rs | C# only refuses to merge +/-90 degree runs; mixed pages need the GH#2049 fixture |
| pdf1-297 | - | Internal/Pdf/PdfColumnReorder.cs; Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column edge cases in an algorithm that differs from upstream; each needs its fixture, port with the column group |
| pdf1-299 | - | Internal/Pdf/PdfColumnReorder.cs; Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column edge cases in an algorithm that differs from upstream; each needs its fixture, port with the column group |
| pdf1-305 | - | Internal/Pdf/PdfColumnReorder.cs; Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column edge cases in an algorithm that differs from upstream; each needs its fixture, port with the column group |
| pdf1-310 | - | Internal/Pdf/PdfSpatialTables*.cs, PdfTableReconstruct*.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs, table_extractor.rs; xberg/src/pdf/table_reconstruct.rs | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-313 | - | Internal/Pdf/PdfStructure.cs:890-930,1170 | xberg/src/pdf/structure/paragraphs.rs, classify.rs | hanging-number heading absorbing body text, body promoted to heading; heading chain diverged since 1.1.4, needs goldens |
| pdf1-315 | - | Internal/Pdf/PdfSpatialTables*.cs, PdfTableReconstruct*.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs, table_extractor.rs; xberg/src/pdf/table_reconstruct.rs | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-317 | - | Internal/Pdf/PdfStructure.cs:890-930,1170 | xberg/src/pdf/structure/paragraphs.rs, classify.rs | hanging-number heading absorbing body text, body promoted to heading; heading chain diverged since 1.1.4, needs goldens |
| pdf2-88 | M | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs | xberg-native-pdf/src/extractors/text/ | glyph and run joining was not traced to a verdict; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-89 | M | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs | xberg-native-pdf/src/extractors/text/ | glyph and run joining was not traced to a verdict; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-91 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-94 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-95 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-101 | M | Internal/Pdf/PdfOxideSegments.cs:72 | xberg/src/pdf/native/hierarchy.rs | tag typing part is covered by 86; the shared-baseline headings need the fixture |
| pdf2-107 | M | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs | xberg-native-pdf/src/extractors/text/ | glyph and run joining was not traced to a verdict; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-109 | M | Internal/PdfOxide/Text/OxPageAssembler.cs / Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-115 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-132 | M | Internal/PdfOxide/Text/OxPageAssembler.cs / Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-133 | M | Internal/PdfOxide/Text/OxPageAssembler.cs / Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-139 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-145 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-146 | M | Internal/Pdf/PdfSpatialTables.cs:1513 | xberg-native-pdf/src/structure/spatial_table_detector.rs | the C# merge is purely by gap and column count; outcome depends on the fixture, revisit with 151 |
| pdf2-147 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-154 | M | Internal/PdfOxide/Text/OxPageAssembler.cs / Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-172 | M | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs | xberg-native-pdf/src/extractors/text/ | glyph and run joining was not traced to a verdict; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-184 | M | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs | xberg-native-pdf/src/extractors/text/ | glyph and run joining was not traced to a verdict; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-186 | M | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs | xberg-native-pdf/src/extractors/text/ | glyph and run joining was not traced to a verdict; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-194 | M | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs | xberg-native-pdf/src/extractors/text/ | glyph and run joining was not traced to a verdict; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-199 | M | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs | xberg-native-pdf/src/extractors/text/ | glyph and run joining was not traced to a verdict; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-202 | M | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs | xberg-native-pdf/src/extractors/text/ | glyph and run joining was not traced to a verdict; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-205 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-210 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-217 | M | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs | xberg-native-pdf/src/extractors/text/ | glyph and run joining was not traced to a verdict; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-239 | S | Internal/PdfOxide/Text/OxTextExtractor.Operators.cs | xberg-native-pdf/src/extractors/text/xobjects.rs | the text-free form skip matches Rust; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-261 | M | Internal/Pdf/PdfSpatialTables.cs:1513 | xberg-native-pdf/src/structure/spatial_table_detector.rs | the C# merge is purely by gap and column count; outcome depends on the fixture, revisit with 151 |
| pdf2-265 | M | Internal/PdfOxide/Text/OxPageAssembler.cs / Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-269 | M | Internal/PdfOxide/Text/OxPageAssembler.cs / Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-275 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-286 | M | Internal/PdfOxide/Text/OxTextExtractor.Showing.cs | xberg-native-pdf/src/extractors/text/ | glyph and run joining was not traced to a verdict; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-287 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-297 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-298 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-308 | M | Internal/Pdf/PdfSpatialTables.cs / Internal/Pdf/PdfTableReconstruct.cs | xberg-native-pdf/src/structure/spatial_table_detector.rs / xberg/src/pdf/table_reconstruct.rs | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-318 | M | Internal/PdfOxide/Text/OxPageAssembler.cs / Internal/PdfOxide/Layout/OxReadingOrder.cs | xberg-native-pdf/src/pipeline/reading_order/xycut.rs | column heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-320 | S | Internal/Pdf/PdfStructure.cs:2663 | xberg/src/pdf/structure/pipeline.rs | a bare "1." segment beside its title looks unrecognised; settle on the fixture |
| other-61 | S | Internal/Html (table matching) | extraction/html | not traced whether header roles survive an omitted &lt;nav> table; run a fixture |
| other-80 | S | Extractors/MarkdownExtractor.cs | extractors/markdown_footnotes | no definition offset found in the port, probably NA; confirm no public field needs it |
| other-110 | S | Internal/Commonmark/CommonMarkFormatter.cs:559 | rendering/markdown.rs | FormatTable always writes a blank line, but items built from flat elements may never contain a table; settle with an item-with-table fixture |
| other-117 | ? | Internal/Pdf, Internal/PdfOxide | pdf/ | PDF entries: not checked here, left to the PDF review |
| other-119 | ? | Internal/Pdf, Internal/PdfOxide | pdf/ | PDF entries: not checked here, left to the PDF review |
| other-120 | ? | Internal/Pdf, Internal/PdfOxide | pdf/ | PDF entries: not checked here, left to the PDF review |
| other-121 | ? | Internal/Pdf, Internal/PdfOxide | pdf/ | PDF entries: not checked here, left to the PDF review |
| other-142 | S | Internal/Html/HtmlMeta.cs:58-81 | extraction/html | whether header text carries sup/sub markup not traced |
| other-167 | S | Extractors/MarkdownExtractor.cs:75-87 | extractors/markdown.rs:151 | port pushes a metadata block into the elements; upstream still calls push_metadata_block too, so its rendering (layer) must be compared with a golden |
| other-194 | S | Internal/Html/HtmlToMarkdown.cs:1539 | extraction/html | HandleLink with a whitespace-only formatted label not traced to output; run a fixture |
