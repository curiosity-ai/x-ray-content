# Upstream 2.0.0: what the port still lacks

1,042 changelog entries between upstream 1.1.3 (`5717407b`) and 2.0.0 (`97c2defb`) are about content extraction. The 398 that were gaps
and the 91 that reading could not settle were worked through on 2026-12-22 (`TODO.md`). This lists what is left. Entry ids number
the working lists and mean nothing outside this file. C# paths are under `dotnet/src/XRay.Content/`, Rust paths under
`vendor/xberg/crates/`.

## PDF

The table, script and heading entries that stood here were ported in a second pass on the same day. What is left:

| What | Why |
|---|---|
| `classify_isolated_folio_header` (pdf1-115, `structure/classify.rs`) | upstream runs it only on pages a layout model measured, which the port's structure pass never receives |
| `literal_prime.rs`, `decimal_power.rs` | formula pages; the corpus has one, `ntrs-20040081236-p36` |
| the oblique overlay check over a whole page, and the joined `Columns` rule, when table fragments are joined | no file of the corpus shows them |
| the guard that leaves the text around a wide table alone on pages with linked captions or images | the port's PDF structure does not record those links |
| `scanned_confidence` | differs on `image_only_german_pdf`, `nougat_046`, `nougat_048`, `pdfa_021` and `pdfa_023` |
| pdf1-308 | `IncludeDocumentStructure` would change the content of plain output; needs a decision |

`wide_ruled_ownership` is left out because it cannot apply: tables are capped at 15 columns before it, and it needs 16.

These are ported by rule only, with synthetic tests, because no file of the corpus shows them: table bodies read back from their paint
(`body_paint.rs`), decimals of ruled columns split and taken from the text, recovered lines of wide tables, the `complete` flag, and
columns no rule closes (`restore_open_year_columns`, `open_columns.rs`). Twelve further entries are ported by rule, but their own input
was not identified, so only the corpus figures support them.

In about 15 files the port differs on purpose: upstream runs neighbouring rows together there.

## Not on the changelog, found on the way

- HTML input: white space from page layout in plain output, attribute order in `XmlExtractor`, separators between adjacent lists of
  one kind, empty task items, ruby.
- SQLite and GeoPackage (they need a managed reader), Jupytext scripts (upstream uses tree-sitter), FictionBook images and links.
- E-mail: nested `message/rfc822` bodies, RFC 2231 continued file names, encoded words split inside a character.
- DOCX and PPTX revisions and comments, and OOXML embedded objects as child documents.
