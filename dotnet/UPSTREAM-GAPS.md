# Upstream 2.0.0: what the port still lacks

1,042 changelog entries between upstream 1.1.3 (`5717407b`) and 2.0.0 (`97c2defb`) are about content extraction. The 398 that were gaps
and the 91 that reading could not settle were worked through on 2026-12-22 (`TODO.md`). This lists what is left. Entry ids number
the working lists and mean nothing outside this file. C# paths are under `dotnet/src/XRay.Content/`, Rust paths under
`vendor/xberg/crates/`.

## PDF

Rust paths are under `xberg-native-pdf/src/structure/` unless they say otherwise.

| Entry | What is missing |
|---|---|
| pdf1-80 | cell bullet space: no file of the corpus shows it, and the word matching of the reference was not ported for it |
| pdf1-115 | three rules left of an entry otherwise ported: changelog version headings, demote_section_label_cells, classify_isolated_folio_header (structure/classify.rs) |
| pdf1-147 | letterhead rejection |
| pdf1-158 | decimal column headers: tagged_decimal_roles, centered_decimal_leaf_band and the cluster-tier decimal rules are missing |
| pdf1-181 | nested script stacks: script_stack.rs, ordering_script_stacks, place_script_stacks_after_bases; read, not started. Ink extents of segments (SegmentData.ink_extent) are missing too: nist-sp811 p18 |
| pdf1-197 | glyphs and tick labels beside a table by exact geometry (document/tables/source_ownership.rs) |
| pdf1-210 | painted tables: filled_cells.rs prepare/accept, record_bands, painted_double_rule_grid, body_paint; pdf2-210 also needs the source-spanned certification of wide tables |
| pdf1-213 | glyphs and tick labels beside a table by exact geometry (document/tables/source_ownership.rs) |
| pdf1-214 | no matching rule was identified in the port and no input was found to check; treat as open |
| pdf1-229 | glyphs and tick labels beside a table by exact geometry (document/tables/source_ownership.rs) |
| pdf1-230 | painted tables: filled_cells.rs prepare/accept, record_bands, painted_double_rule_grid, body_paint; pdf2-210 also needs the source-spanned certification of wide tables |
| pdf2-91 | partly there (outer column edges are closed, as in the reference), but the admission of a header band beside the line cluster and the leftover-rules reading (tables_from_leftover_rules) are missing; openstax-statistics p509 shows it |
| pdf2-139 | partly there (outer column edges are closed, as in the reference), but the admission of a header band beside the line cluster and the leftover-rules reading (tables_from_leftover_rules) are missing; openstax-statistics p509 shows it |
| pdf2-210 | painted tables: filled_cells.rs prepare/accept, record_bands, painted_double_rule_grid, body_paint; pdf2-210 also needs the source-spanned certification of wide tables |
| pdf2-230 | painted tables: filled_cells.rs prepare/accept, record_bands, painted_double_rule_grid, body_paint; pdf2-210 also needs the source-spanned certification of wide tables |
| pdf2-287 | no matching rule was identified in the port and no input was found to check; treat as open |
| pdf1-308 | `IncludeDocumentStructure` would change the content of plain output; needs a decision |

Also open: joining the fragments of a turned table, and the stop-word rule for ligature spaces. Twelve further entries are ported by
rule, but their own input was not identified, so only the corpus figures support them.

## Not on the changelog, found on the way

- HTML input: white space from page layout in plain output, attribute order in `XmlExtractor`, separators between adjacent lists of
  one kind, empty task items, ruby.
- SQLite and GeoPackage (they need a managed reader), Jupytext scripts (upstream uses tree-sitter), FictionBook images and links.
- E-mail: nested `message/rfc822` bodies, RFC 2231 continued file names, encoded words split inside a character.
- DOCX and PPTX revisions and comments, and OOXML embedded objects as child documents.
