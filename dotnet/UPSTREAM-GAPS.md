# Upstream 2.0.0: what the port still lacks

1,042 changelog entries between upstream 1.1.3 (`5717407b`) and 2.0.0 (`97c2defb`) are about content extraction. The 398 that were gaps
and the 91 that reading could not settle were worked through on 2026-12-22 (`TODO.md`). This lists what is left. Entry ids number
the working lists and mean nothing outside this file. C# paths are under `dotnet/src/XRay.Content/`, Rust paths under
`vendor/xberg/crates/`.

## PDF: the ruled-table detector

`xberg-native-pdf/src/structure/spatial_table_detector.rs` and its submodules, one piece of work replacing
`Internal/Pdf/PdfSpatialTables*.cs`: 39 entries.

| Entry | What the port gets wrong |
|---|---|
| other-117 | PDF entries: not checked here, left to the PDF review |
| pdf1-80 | bullet space taken from the item text; needs the fixture |
| pdf1-105 | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-123 | ruled columns are not split at unruled gutters; only one merged numeric column repair exists |
| pdf1-127 | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-147 | no letterhead rejection |
| pdf1-158 | PDF tables reach renderers as a plain string grid: no multi-row headers or spans |
| pdf1-159 | PDF tables reach renderers as a plain string grid: no multi-row headers or spans |
| pdf1-197 | no exact-geometry handling of glyphs beside a table |
| pdf1-198 | PDF tables reach renderers as a plain string grid: no multi-row headers or spans |
| pdf1-210 | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-213 | no exact-geometry handling of glyphs beside a table |
| pdf1-214 | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-218 | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-224 | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-229 | no exact-geometry handling of glyphs beside a table |
| pdf1-230 | plain-text row and panel ordering; needs fixtures |
| pdf1-233 | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-243 | detector refinements with no obvious counterpart in C#, but the failing input was not reproduced; needs regenerated goldens |
| pdf1-269 | no rule keeping separators (Arabic ones included) attached to digits across spans |
| pdf1-276 | cell spacing is a fixed 0.15 em gap, page text uses the font's space width: the two disagree |
| pdf1-309 | page-size background rectangle counts as table edges; no size test |
| pdf2-91 | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-139 | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-145 | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-146 | the C# merge is purely by gap and column count; outcome depends on the fixture, revisit with 151 |
| pdf2-151 | tables within 20pt and two columns of each other are merged with no check for separate outlines (Rust separated_ruled_grids); rows are also joined lowest table first and no counterpart of Rust order_stacked_fragments was found |
| pdf2-155 | header roles come from font size only, and there is no header rowspan |
| pdf2-205 | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-210 | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-216 | header roles come from font size only, and there is no header rowspan |
| pdf2-218 | dash pattern is not recorded; the grouped-leaf-header part goes with 155 |
| pdf2-230 | no recovery of painted double-rule grids |
| pdf2-261 | the C# merge is purely by gap and column count; outcome depends on the fixture, revisit with 151 |
| pdf2-276 | the table model carries no header spans; goes with 4/8 |
| pdf2-287 | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-290 | a cell marked covered by a span is skipped together with its own words |
| pdf2-298 | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |
| pdf2-308 | table heuristic whose outcome cannot be read off the code; needs goldens regenerated and the fixture run through the TestRunner |

## Other entries

| Entry | What is missing |
|---|---|
| pdf1-308 | IncludeDocumentStructure would change the content of Plain; needs a decision |
| pdf1-47 | blank rows of a numbered listing: needs numbered_listing.rs, see pdf1-46 |
| pdf1-111 | mark_author_year_bibliography_entries (references.rs): not started |
| pdf1-153 | linked_footnote.rs: PDF footnotes stay paragraphs with a raised number; their text is kept |
| pdf1-181 | a script on a script is joined to the line but not as a second level; stack_segments/script_parents (stray_scripts.rs) and script_evidence.rs are missing |
| pdf1-275 | linked_footnote.rs: PDF footnotes stay paragraphs with a raised number; their text is kept |
| pdf1-290 | linked_footnote.rs: PDF footnotes stay paragraphs with a raised number; their text is kept |

## Parts of ported entries

- `numbered_listing.rs`: numbered listings as code blocks.
- Raised and lowered text inside PDF table cells (`Table.CellAnnotations` is not filled).
- Three small heading rules, `rewrite_page_math` for plain output, and chart-legend markers.
- PDF ligature spaces: the stop-word rule. Generation numbers in the structure tree's object references.

## Not on the changelog, found on the way

- HTML input: white space from page layout in plain output, attribute order in `XmlExtractor`, separators between adjacent lists of
  one kind, empty task items, ruby.
- SQLite and GeoPackage (they need a managed reader), Jupytext scripts (upstream uses tree-sitter), FictionBook images and links.
- E-mail: nested `message/rfc822` bodies, RFC 2231 continued file names, encoded words split inside a character.
- DOCX and PPTX revisions and comments, and OOXML embedded objects as child documents.
