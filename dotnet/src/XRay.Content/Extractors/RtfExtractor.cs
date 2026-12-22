// Ported from crates/xberg/src/extractors/rtf/mod.rs
// Native RTF (Rich Text Format) extractor. Builds an InternalDocument from RTF content:
// paragraphs, headings, lists, tables, images, hyperlinks, footnotes, formatting
// annotations, and header/footer content, plus \info metadata.

using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Internal.Rtf;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>Native RTF extractor. Ports Rust `RtfExtractor`.</summary>
public sealed class RtfExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => new[] { "application/rtf", "text/rtf" };

    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        // Upstream's one-line growth guard: the input's own size is charged against
        // `max_content_size` before parsing, so a document too large to render is refused
        // rather than rendered and then found to be too large.
        var budget = SecurityBudget.FromConfig(config);
        budget.AccountText(content.Length);
        if (content.StartsWith("\uFEFF"u8)) content = content[3..];

        byte[]? expanded = RtfParser.ExpandBinaryPayloads(content, budget);
        // Rust uses String::from_utf8_lossy; UTF8.GetString applies replacement fallback.
        string rtfContent = Encoding.UTF8.GetString(expanded ?? content);
        var textResult = RtfTextPass.Read(rtfContent);
        var metadataMap = RtfMetadata.ExtractRtfMetadata(rtfContent, textResult.Text);

        string? title = TakeStr(metadataMap, "title");
        string? subject = TakeStr(metadataMap, "subject");
        List<string>? authors = TakeList(metadataMap, "authors");
        string? createdBy = TakeStr(metadataMap, "created_by");
        string? modifiedBy = TakeStr(metadataMap, "modified_by");
        string? createdAt = TakeStr(metadataMap, "created_at");
        string? modifiedAt = TakeStr(metadataMap, "modified_at");

        var doc = BuildInternalDocument(rtfContent, textResult);

        doc.MimeType = mimeType;
        doc.Metadata = new Metadata
        {
            Title = title,
            Subject = subject,
            Authors = authors,
            CreatedBy = createdBy,
            ModifiedBy = modifiedBy,
            CreatedAt = createdAt,
            ModifiedAt = modifiedAt,
            Additional = ToAdditional(metadataMap),
        };
        // Writers often put raw 8-bit characters in the file instead of escapes.
        if (!System.Text.Unicode.Utf8.IsValid(expanded ?? content))
            doc.ProcessingWarnings.Add(new ProcessingWarning
            {
                Source = "rtf",
                Message = "RTF source contained bytes that are not valid UTF-8; they were replaced with U+FFFD",
            });
        return doc;
    }

    private static InternalDocument BuildInternalDocument(string rtfContent, RtfTextResult tr)
    {
        string extractedText = tr.Text;
        var tables = tr.Tables;
        var rtfImages = tr.Images;
        var paraMetas = tr.ParaMetas;
        var formatting = tr.Formatting;

        var builder = new InternalDocumentBuilder("rtf");

        byte[] textBytes = Encoding.UTF8.GetBytes(extractedText);

        // Extract URIs from hyperlinks found during RTF parsing.
        foreach (var (start, end, url) in formatting.Hyperlinks)
        {
            if (url.Length == 0) continue;
            string? label = SliceBytes(textBytes, start, end);
            builder.PushUri(new ExtractedUri { Url = url, Label = label, Kind = UriKind.Hyperlink });
        }

        int tableIdx = 0;
        int metaIdx = 0;
        int byteOffset = 0;
        bool inTableRows = false;

        bool inList = false;
        ushort? listId = null;
        byte listDepth = 0;

        // A reference attaches to the block it follows, so it is written before the first block that starts after it.
        var noteRefs = formatting.Footnotes.Select((note, i) => (note.Offset, Index: i))
            .Where(n => n.Offset is not null).OrderBy(n => n.Offset).ToList();
        int nextRef = 0;
        void PushNoteRefsBefore(int limit)
        {
            for (; nextRef < noteRefs.Count && noteRefs[nextRef].Offset < limit; nextRef++)
                builder.PushFootnoteRef((noteRefs[nextRef].Index + 1).ToString(), NoteKey(noteRefs[nextRef].Index), null);
        }

        void PushNextTable()
        {
            if (tableIdx < tables.Count) builder.PushTableFromCells(tables[tableIdx++].Cells, null, null);
        }

        void CloseList()
        {
            if (!inList) return;
            for (int i = 0; i <= listDepth; i++) builder.EndList();
            inList = false;
            listId = null;
            listDepth = 0;
        }

        foreach (var paragraph in SplitDoubleNewline(extractedText))
        {
            Cancel.ThrowIfRequested();
            if (!inTableRows) PushNoteRefsBefore(byteOffset);
            int paraLen = ByteLen(paragraph);
            string trimmed = paragraph.Trim();
            if (trimmed.Length == 0)
            {
                byteOffset += paraLen + 2;
                metaIdx += 1;
                continue;
            }

            ParagraphMeta meta = metaIdx < paraMetas.Count ? paraMetas[metaIdx] : new ParagraphMeta();
            metaIdx += 1;

            if (meta.IsTable)
            {
                CloseList();
                inTableRows = true;
                byteOffset += paraLen + 2;
                continue;
            }

            if (inTableRows)
            {
                inTableRows = false;
                PushNextTable();
                PushNoteRefsBefore(byteOffset);
            }

            var lines = trimmed.Split('\n');
            bool isTableLike = lines.Length >= 2 && lines.All(l => l.Contains('|'));
            if (isTableLike && tableIdx < tables.Count)
            {
                CloseList();
                PushNextTable();
                byteOffset += paraLen + 2;
                continue;
            }

            int trimOffset = byteOffset + (paraLen - ByteLen(paragraph.TrimStart()));
            var annotations = RtfParser.SpansToAnnotations(trimOffset, trimOffset + ByteLen(trimmed), formatting);

            if (meta.HeadingLevel > 0 && meta.HeadingLevel <= 6)
            {
                CloseList();
                builder.PushHeading(meta.HeadingLevel, trimmed, null, null);
            }
            else if (meta.ListLevel is byte level)
            {
                ushort? newListId = meta.ListId;
                bool ordered = meta.Ordered;

                if (!inList || listId != newListId)
                {
                    if (inList)
                    {
                        for (int i = 0; i <= listDepth; i++) builder.EndList();
                    }
                    builder.PushList(ordered);
                    for (int i = 0; i < level; i++) builder.PushList(ordered);
                    inList = true;
                    listId = newListId;
                    listDepth = level;
                }
                else if (level > listDepth)
                {
                    for (int i = listDepth; i < level; i++) builder.PushList(ordered);
                    listDepth = level;
                }
                else if (level < listDepth)
                {
                    for (int i = level; i < listDepth; i++) builder.EndList();
                    listDepth = level;
                }

                builder.PushListItem(trimmed, ordered, annotations, null, null);
            }
            else
            {
                CloseList();
                builder.PushParagraph(trimmed, annotations, null, null);
            }

            byteOffset += paraLen + 2;
        }

        // With a table still to come, the references past the last paragraph follow it.
        if (!inTableRows && tableIdx >= tables.Count) PushNoteRefsBefore(int.MaxValue);
        CloseList();
        while (tableIdx < tables.Count) PushNextTable();
        PushNoteRefsBefore(int.MaxValue);

        for (int i = 0; i < formatting.Footnotes.Count; i++)
            builder.PushFootnoteDefinition(formatting.Footnotes[i].Text, NoteKey(i), null);

        for (int i = 0; i < rtfImages.Count; i++)
        {
            var rtfImg = rtfImages[i];
            var image = new ExtractedImage
            {
                Data = rtfImg.Data,
                Format = rtfImg.Format,
                ImageIndex = (uint)i,
                IsMask = false,
                Description = "image",
                // image_kind::classify is skipped: ImageKind / KindConfidence left null.
            };
            builder.PushImage(null, image, null, null);
        }

        var (headers, footers) = RtfFurniture.Read(rtfContent);
        foreach (string header in headers)
        {
            uint idx = builder.PushParagraph(header, new(), null, null);
            builder.SetLayer(idx, ContentLayer.Header);
        }
        foreach (string footer in footers)
        {
            uint idx = builder.PushParagraph(footer, new(), null, null);
            builder.SetLayer(idx, ContentLayer.Footer);
        }

        return builder.Build();
    }

    // --- metadata map helpers ---

    private static string? TakeStr(Dictionary<string, RtfMetaValue> map, string key)
    {
        if (map.TryGetValue(key, out var v) && v.Kind == RtfMetaValue.ValueKind.Str)
        {
            map.Remove(key);
            return v.Str;
        }
        map.Remove(key);
        return null;
    }

    private static List<string>? TakeList(Dictionary<string, RtfMetaValue> map, string key)
    {
        if (map.TryGetValue(key, out var v) && v.Kind == RtfMetaValue.ValueKind.StrList)
        {
            map.Remove(key);
            return v.List;
        }
        map.Remove(key);
        return null;
    }

    private static Dictionary<string, JsonElement> ToAdditional(Dictionary<string, RtfMetaValue> map)
    {
        var additional = new Dictionary<string, JsonElement>();
        foreach (var (key, v) in map)
        {
            additional[key] = v.Kind switch
            {
                RtfMetaValue.ValueKind.Num => JsonSerializer.SerializeToElement(v.Num),
                RtfMetaValue.ValueKind.StrList => JsonSerializer.SerializeToElement(v.List),
                _ => JsonSerializer.SerializeToElement(v.Str),
            };
        }
        return additional;
    }

    private static string NoteKey(int index) => $"rtf-footnote-{index + 1}";

    // --- text helpers ---

    private static int ByteLen(string s) => Encoding.UTF8.GetByteCount(s);

    private static string? SliceBytes(byte[] bytes, int start, int end)
    {
        if (start < 0 || end < start || end > bytes.Length) return null;
        return Encoding.UTF8.GetString(bytes, start, end - start);
    }

    private static IEnumerable<string> SplitDoubleNewline(string text)
    {
        int start = 0;
        int idx;
        while ((idx = text.IndexOf("\n\n", start, StringComparison.Ordinal)) >= 0)
        {
            yield return text.Substring(start, idx - start);
            start = idx + 2;
        }
        yield return text.Substring(start);
    }
}
