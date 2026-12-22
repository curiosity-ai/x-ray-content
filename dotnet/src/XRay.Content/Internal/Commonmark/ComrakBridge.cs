using System.Text;
using XRay.Content.Rendering;
using XRay.Content.Core.Ocr;
using XRay.Content.Types;

namespace XRay.Content.Internal.Commonmark;

/// <summary>
/// Port of <c>crates/xberg/src/rendering/comrak_bridge.rs</c>: builds a comrak-equivalent AST
/// (<see cref="MdNode"/>) from an <see cref="InternalDocument"/>. The AST is then serialized by
/// <see cref="CommonMarkFormatter"/> or <see cref="HtmlFormatter"/>.
/// </summary>
internal static class ComrakBridge
{
    private enum ContainerKind { List, BlockQuote, Group }

    private sealed class ContainerEntry
    {
        public MdNode Node = null!;
        public ContainerKind Kind;

        /// <summary>The node may be an empty list that only marks where the next item goes.</summary>
        public bool EmptyListCursor;
    }

    /// <summary>What the tree is written as. The two differ in how a table without a header row is
    /// built: GFM needs one, HTML does not.</summary>
    internal enum Target { Markdown, Html }

    public static MdNode Build(InternalDocument doc) => Build(doc, Target.Markdown);

    internal static MdNode Build(InternalDocument doc, Target output)
    {
        var root = new MdNode(NodeType.Document);
        var footnotes = new FootnoteCollector(doc);
        var state = new RenderState();
        var consolidated = ConsolidateParagraphs(doc.Elements);
        var paragraphItems = output == Target.Markdown ? SourceLists.ParagraphItems(doc.Elements) : new HashSet<int>();

        var containerStack = new List<ContainerEntry>();

        MdNode CurrentParent() => containerStack.Count > 0 ? containerStack[^1].Node : root;

        // The bullet list closed last and whether only page breaks have followed it. PDF assembly closes
        // its lists at every page end, so a list that opens right after continues this one; elsewhere two
        // lists around a page break are two lists.
        MdNode? pagedList = null;
        bool crossedPageBreak = false;
        bool listsCloseAtPageEnds = doc.SourceFormat == "pdf";

        // For each open group whether it is a record and what its container ended with when it opened;
        // and where the last record that wrote something closed. A record that opens right there is set
        // apart by a thematic break.
        var openRecords = new Stack<(bool IsRecord, MdNode? LastAtOpen)>();
        (MdNode Parent, MdNode Last)? closedRecord = null;
        MdNode? lastRawBlock = null;

        int consolidatedIndex = 0;
        foreach (var ce in consolidated)
        {
            Cancel.Every(consolidatedIndex++, 0x3FF);
            ElementKind elemKind;
            string elemText;
            IReadOnlyList<TextAnnotation> elemAnnotations;
            ushort elemDepth;
            Dictionary<string, string>? elemAttributes;
            int? origIdx;

            if (ce.MergedText is not null)
            {
                elemKind = ElementKind.Paragraph;
                elemText = ce.MergedText;
                elemAnnotations = ce.MergedAnnotations!;
                elemDepth = 0;
                elemAttributes = null;
                origIdx = null;
            }
            else
            {
                var elem = doc.Elements[ce.OriginalIndex];
                if (!RenderCommon.IsBodyElement(elem)) continue;
                if (RenderCommon.IsContainerEnd(elem))
                {
                    RenderCommon.HandleContainerEnd(elem.Kind, state);
                    switch (elem.Kind.Tag)
                    {
                        case ElementKindTag.ListEnd:
                            pagedList = listsCloseAtPageEnds
                                ? containerStack.FindLast(entry => entry.Kind == ContainerKind.List)?.Node
                                : null;
                            crossedPageBreak = false;
                            PopContainer(containerStack, ContainerKind.List);
                            break;
                        case ElementKindTag.QuoteEnd: PopContainer(containerStack, ContainerKind.BlockQuote); break;
                        case ElementKindTag.GroupEnd:
                            PopContainer(containerStack, ContainerKind.Group);
                            closedRecord = null;
                            if (openRecords.TryPop(out var record) && record.IsRecord
                                && CurrentParent() is { LastChild: { } last } container && !ReferenceEquals(last, record.LastAtOpen))
                            {
                                closedRecord = (container, last);
                            }
                            break;
                    }
                    if (elem.Kind.Tag != ElementKindTag.ListEnd) pagedList = null;
                    continue;
                }
                state.PopToDepth(elem.Depth);
                elemKind = elem.Kind;
                elemText = elem.Text;
                elemAnnotations = elem.Annotations;
                elemDepth = elem.Depth;
                elemAttributes = elem.Attributes;
                origIdx = ce.OriginalIndex;
            }

            if (elemKind.Tag == ElementKindTag.PageBreak) crossedPageBreak = true;
            else if (elemKind.Tag != ElementKindTag.ListStart || elemKind.Ordered) pagedList = null;

            bool HasAttribute(string key) => elemAttributes is not null && elemAttributes.ContainsKey(key);
            bool hardLineBreaks = HasAttribute(InternalElement.HardLineBreaksAttribute);

            var parent = CurrentParent();
            void ReplaceOpenList(MdNode list, bool cursor)
            {
                if (containerStack.Count == 0 || !ReferenceEquals(containerStack[^1].Node, parent)) return;
                containerStack[^1].Node = list;
                containerStack[^1].EmptyListCursor |= cursor;
            }

            // List nodes can only contain Item children; redirect non-Item blocks to the last Item.
            if (parent.Type == NodeType.List
                && elemKind.Tag != ElementKindTag.ListItem && elemKind.Tag != ElementKindTag.ListEnd)
            {
                MdNode? lastItem = null;
                foreach (var c in parent.Children())
                    if (c.Type is NodeType.Item or NodeType.TaskItem) lastItem = c;
                if (lastItem is not null) parent = lastItem;
                else
                {
                    var implicitItem = new MdNode(NodeType.Item) { List = parent.List };
                    parent.Append(implicitItem);
                    parent = implicitItem;
                }
            }

            switch (elemKind.Tag)
            {
                case ElementKindTag.Title:
                {
                    var heading = new MdNode(NodeType.Heading) { Heading = new NodeHeading { Level = 1 } };
                    BuildInlines(heading, elemText, elemAnnotations);
                    parent.Append(heading);
                    break;
                }
                case ElementKindTag.Heading:
                {
                    var heading = new MdNode(NodeType.Heading)
                    {
                        Heading = new NodeHeading { Level = Math.Clamp(elemKind.Level, MinHeadingLevel, MaxHeadingLevel) },
                    };
                    if (SourceLabel(elemAttributes) is { } label) AppendLabel(heading, label);
                    BuildInlines(heading, elemText, elemAnnotations);
                    if (doc.SourceFormat == "xml" && elemAttributes is not null)
                    {
                        foreach (string value in RenderCommon.ReadableXmlAttributeValues(elemAttributes))
                        {
                            AppendText(heading, " ");
                            AppendText(heading, value);
                        }
                    }
                    parent.Append(heading);
                    break;
                }
                case ElementKindTag.Paragraph:
                {
                    if (elemText.Length == 0 && elemAnnotations.Count == 0) continue;
                    if (elemAnnotations.Count == 0 && HasAttribute(InternalElement.MarkdownRowLinesAttribute))
                    {
                        AppendRowLines(parent, elemText);
                        break;
                    }
                    if (output == Target.Markdown && elemAnnotations.Count == 0 && HasAttribute(InternalElement.MarkdownLineBreaksAttribute))
                    {
                        AppendLinesKept(parent, elemText);
                        break;
                    }
                    var para = new MdNode(NodeType.Paragraph);
                    if (hardLineBreaks) BuildInlinesWithBreaks(para, elemText, elemAnnotations, () => new MdNode(NodeType.LineBreak));
                    else BuildInlines(para, elemText, elemAnnotations);
                    parent.Append(para);
                    break;
                }
                case ElementKindTag.ListItem:
                {
                    // CommonMark can only number an item with a decimal that follows the one before it. A label
                    // like "B." or "(a)" is written as text behind a bullet, and a decimal label starts or
                    // continues an ordered list, so no printed number is replaced by a synthesized one.
                    string? sourceLabel = SourceLabel(elemAttributes);
                    int? ordinal = elemKind.Ordered && sourceLabel is not null ? RenderCommon.DecimalOrdinal(sourceLabel) : null;
                    bool numbered = elemKind.Ordered && (sourceLabel is null || ordinal is not null);
                    var itemList = new NodeList
                    {
                        ListType = numbered ? ListType.Ordered : ListType.Bullet,
                        BulletChar = (byte)'-',
                        Start = ordinal ?? 1,
                        Tight = true,
                        Delimiter = ListDelimType.Period,
                    };

                    MdNode itemPara;
                    if (origIdx is int itemIndex && paragraphItems.Contains(itemIndex))
                    {
                        itemPara = SourceLists.Paragraph(parent, list => ReplaceOpenList(list, cursor: true));
                    }
                    else
                    {
                        var (listParent, numberedItem) =
                            SourceLists.ItemParent(parent, itemList, ordinal, list => ReplaceOpenList(list, cursor: false));
                        itemPara = new MdNode(NodeType.Paragraph);
                        var item = new MdNode(NodeType.Item) { List = numberedItem };
                        item.Append(itemPara);
                        listParent.Append(item);
                    }

                    if (sourceLabel is not null && ordinal is null) itemPara.Append(MkText(sourceLabel + " "));
                    var (itemText, itemAnnotations) = StripRedundantListMarker(elemText, elemAnnotations, elemKind.Ordered);
                    if (hardLineBreaks) BuildInlinesWithBreaks(itemPara, itemText, itemAnnotations, () => new MdNode(NodeType.LineBreak));
                    else BuildInlines(itemPara, itemText, itemAnnotations);
                    break;
                }
                case ElementKindTag.Code:
                {
                    string lang = elemAttributes is not null && elemAttributes.TryGetValue("language", out var l) ? l : "";
                    var codeBlock = new MdNode(NodeType.CodeBlock)
                    {
                        CodeBlock = new NodeCodeBlock
                        {
                            Fenced = true, FenceChar = (byte)'`', FenceLength = 3, FenceOffset = 0,
                            Info = lang, Literal = elemText, Closed = true,
                        },
                    };
                    parent.Append(codeBlock);
                    break;
                }
                case ElementKindTag.Formula:
                {
                    var math = new MdNode(NodeType.Math)
                    {
                        Math = new NodeMath { DollarMath = true, DisplayMath = true, Literal = elemText },
                    };
                    var para = new MdNode(NodeType.Paragraph);
                    para.Append(math);
                    parent.Append(para);
                    break;
                }
                case ElementKindTag.Table:
                {
                    int ti = (int)elemKind.TableIndex;
                    if (ti >= 0 && ti < doc.Tables.Count)
                    {
                        var table = doc.Tables[ti];
                        if (output == Target.Html && BuildRetainedGridHtml(table) is { } gridNode)
                        {
                            parent.Append(gridNode);
                            break;
                        }
                        // A grid whose every row is empty has no columns to align, and a table node
                        // with zero columns renders as a bare row of pipes. Fall through to the
                        // pre-rendered markdown, if the extractor left any.
                        var tableNode = BuildTable(table, RendersHeaderRow(table, doc.SourceFormat, output), output);
                        if (tableNode is not null)
                        {
                            parent.Append(tableNode);
                        }
                        else if (table.Markdown.Trim().Length > 0)
                        {
                            var para = new MdNode(NodeType.Paragraph);
                            para.Append(MkText(table.Markdown));
                            parent.Append(para);
                        }
                    }
                    break;
                }
                case ElementKindTag.Image:
                {
                    int ii = (int)elemKind.ImageIndex;
                    ExtractedImage? image = ii >= 0 && ii < doc.Images.Count ? doc.Images[ii] : null;
                    string desc = image?.Description ?? "";
                    string url;
                    if (image is null)
                    {
                        if (desc.Length == 0) continue;
                        url = "";
                    }
                    else if (image.Data.Length > 0) url = $"image_{elemKind.ImageIndex}.{image.Format}";
                    else if (image.SourcePath is { } path && LinkUrl.IsSafeImage(path)) url = path;
                    else url = $"image_{elemKind.ImageIndex}.bin";

                    var para = new MdNode(NodeType.Paragraph);
                    var imgNode = new MdNode(NodeType.Image) { Link = new NodeLink { Url = url, Title = "" } };
                    imgNode.Append(MkText(desc));
                    para.Append(imgNode);
                    parent.Append(para);

                    if (origIdx is int imageElement && RenderCommon.ImageOcrText(doc, doc.Elements[imageElement]) is { } ocrText)
                    {
                        if (HasAttribute(InternalElement.MarkdownRowLinesAttribute))
                        {
                            AppendRowLines(parent, ocrText);
                        }
                        else
                        {
                            var ocrPara = new MdNode(NodeType.Paragraph);
                            AppendText(ocrPara, ocrText);
                            parent.Append(ocrPara);
                        }
                    }
                    break;
                }
                case ElementKindTag.FootnoteRef:
                {
                    if (origIdx is int marked && RenderCommon.HasInlineMarker(doc.Elements[marked])) break;
                    uint? n = origIdx is int oi ? footnotes.RefNumber((uint)oi) : null;
                    if (n is uint num)
                    {
                        var fnref = new MdNode(NodeType.FootnoteReference)
                        {
                            FootnoteReference = new NodeFootnoteReference
                            {
                                Name = num.ToString(), RefNum = (int)num, Ix = (int)num,
                            },
                        };
                        MdNode inlineParent;
                        var last = parent.LastChild;
                        // A reference follows the block that cites it, so it joins that block.
                        if (last is { Type: NodeType.Paragraph or NodeType.Heading }) inlineParent = last;
                        else
                        {
                            inlineParent = new MdNode(NodeType.Paragraph);
                            parent.Append(inlineParent);
                        }
                        inlineParent.Append(fnref);
                    }
                    break;
                }
                case ElementKindTag.FootnoteDefinition:
                case ElementKindTag.Citation:
                case ElementKindTag.CommentDefinition:
                    break; // rendered at the end
                case ElementKindTag.CommentRef:
                    break;
                case ElementKindTag.PageBreak:
                    break;
                case ElementKindTag.Slide:
                {
                    parent.Append(new MdNode(NodeType.ThematicBreak));
                    if (elemText.Length > 0)
                    {
                        var heading = new MdNode(NodeType.Heading) { Heading = new NodeHeading { Level = 2 } };
                        BuildInlines(heading, elemText, elemAnnotations);
                        parent.Append(heading);
                    }
                    break;
                }
                case ElementKindTag.DefinitionTerm:
                {
                    var dt = new MdNode(NodeType.Paragraph);
                    BuildInlines(dt, elemText, elemAnnotations);
                    parent.Append(dt);
                    break;
                }
                case ElementKindTag.DefinitionDescription:
                {
                    var dd = new MdNode(NodeType.Paragraph);
                    BuildInlines(dd, ": " + elemText, Array.Empty<TextAnnotation>());
                    parent.Append(dd);
                    break;
                }
                case ElementKindTag.Admonition:
                {
                    string kindStr = elemAttributes is not null && elemAttributes.TryGetValue("kind", out var k) ? k : "note";
                    string? title = elemAttributes is not null && elemAttributes.TryGetValue("title", out var t) ? t : null;
                    AlertType? alertType = kindStr.ToLowerInvariant() switch
                    {
                        "note" => AlertType.Note,
                        "tip" or "hint" => AlertType.Tip,
                        "important" => AlertType.Important,
                        "warning" or "warn" => AlertType.Warning,
                        "caution" or "danger" or "error" => AlertType.Caution,
                        _ => null,
                    };
                    if (alertType is AlertType at)
                    {
                        var alert = new MdNode(NodeType.Alert)
                        {
                            Alert = new NodeAlert { AlertType = at, Title = title },
                        };
                        if (elemText.Length > 0)
                        {
                            var para = new MdNode(NodeType.Paragraph);
                            BuildInlines(para, elemText, elemAnnotations);
                            alert.Append(para);
                        }
                        parent.Append(alert);
                    }
                    else
                    {
                        var bq = new MdNode(NodeType.BlockQuote);
                        string titleDisplay = title ?? kindStr;
                        var titlePara = new MdNode(NodeType.Paragraph);
                        var strong = new MdNode(NodeType.Strong);
                        strong.Append(MkText(titleDisplay));
                        titlePara.Append(strong);
                        bq.Append(titlePara);
                        if (elemText.Length > 0)
                        {
                            var bodyPara = new MdNode(NodeType.Paragraph);
                            BuildInlines(bodyPara, elemText, elemAnnotations);
                            bq.Append(bodyPara);
                        }
                        parent.Append(bq);
                    }
                    break;
                }
                case ElementKindTag.RawBlock when SpeakerNotes.Is(elemKind, elemAttributes):
                    parent.Append(output == Target.Markdown
                        ? new MdNode(NodeType.Raw)
                        {
                            Literal = LiteralSpan.Mark(LiteralSpan.WithoutMarkers(SpeakerNotes.Markdown(elemText))) + RawSeparator,
                            IsLiteralSpan = true,
                        }
                        : new MdNode(NodeType.HtmlBlock) { Literal = SpeakerNotes.Html(elemText) });
                    break;
                case ElementKindTag.RawBlock:
                {
                    // Consecutive raw blocks form one run, a block to a line, and a blank line ends the run, so
                    // the next block starts on a line of its own.
                    if (parent.LastChild is { } previousRaw && ReferenceEquals(previousRaw, lastRawBlock))
                    {
                        string run = previousRaw.Literal[..^RawSeparator.Length];
                        previousRaw.Literal = run + (run.EndsWith('\n') ? "" : "\n") + elemText + RawSeparator;
                        break;
                    }
                    lastRawBlock = new MdNode(NodeType.Raw) { Literal = elemText + RawSeparator };
                    parent.Append(lastRawBlock);
                    break;
                }
                case ElementKindTag.MetadataBlock:
                {
                    var entries = RenderCommon.ParseMetadataEntries(elemText);
                    if (entries.Count > 0)
                    {
                        foreach (var (key, value) in entries)
                        {
                            var para = new MdNode(NodeType.Paragraph);
                            var strong = new MdNode(NodeType.Strong);
                            strong.Append(MkText(key));
                            para.Append(strong);
                            para.Append(MkText(": " + value));
                            parent.Append(para);
                        }
                    }
                    else if (elemText.Length > 0)
                    {
                        var para = new MdNode(NodeType.Paragraph);
                        para.Append(MkText(elemText));
                        parent.Append(para);
                    }
                    break;
                }
                case ElementKindTag.OcrText:
                {
                    if (elemText.Length > 0)
                    {
                        // Recognised text the OCR pass marked as markdown goes through verbatim:
                        // as a paragraph's words it would be escaped, turning a recognised heading
                        // into `\## Heading` and a recognised table into its own source.
                        if (elemAttributes is { } attributes
                            && attributes.ContainsKey(OcrProcessor.MarkdownAttribute))
                        {
                            parent.Append(new MdNode(NodeType.Raw)
                            {
                                Literal = output == Target.Markdown
                                    ? LiteralSpan.Mark(LiteralSpan.WithoutMarkers(elemText)) + RawSeparator
                                    : elemText,
                                IsLiteralSpan = output == Target.Markdown,
                            });
                            break;
                        }

                        var para = new MdNode(NodeType.Paragraph);
                        BuildInlines(para, elemText, elemAnnotations);
                        parent.Append(para);
                    }
                    break;
                }
                case ElementKindTag.ListStart:
                {
                    state.PushContainer(NestingKind.ListKind(elemKind.Ordered, 0), elemDepth);
                    bool resumes = pagedList is { List.ListType: ListType.Bullet } && crossedPageBreak
                        && ReferenceEquals(pagedList.Parent, parent) && ReferenceEquals(parent.LastChild, pagedList);
                    if (resumes)
                    {
                        containerStack.Add(new ContainerEntry { Node = pagedList!, Kind = ContainerKind.List });
                        pagedList = null;
                        break;
                    }
                    pagedList = null;
                    var listMeta = new NodeList
                    {
                        ListType = elemKind.Ordered ? ListType.Ordered : ListType.Bullet,
                        BulletChar = (byte)'-', Start = 1, Tight = true, Delimiter = ListDelimType.Period,
                    };
                    var listNode = new MdNode(NodeType.List) { List = listMeta };

                    MdNode target;
                    if (parent.Type == NodeType.List)
                    {
                        MdNode? lastItem = null;
                        foreach (var c in parent.Children())
                            if (c.Type is NodeType.Item or NodeType.TaskItem) lastItem = c;
                        if (lastItem is not null) target = lastItem;
                        else
                        {
                            var item = new MdNode(NodeType.Item) { List = listMeta };
                            parent.Append(item);
                            target = item;
                        }
                    }
                    else target = parent;
                    target.Append(listNode);
                    containerStack.Add(new ContainerEntry { Node = listNode, Kind = ContainerKind.List });
                    break;
                }
                case ElementKindTag.QuoteStart:
                {
                    state.PushContainer(NestingKind.BlockQuote, elemDepth);
                    var bq = new MdNode(NodeType.BlockQuote);
                    parent.Append(bq);
                    containerStack.Add(new ContainerEntry { Node = bq, Kind = ContainerKind.BlockQuote });
                    break;
                }
                case ElementKindTag.GroupStart:
                {
                    bool isRecord = elemAttributes is not null && elemAttributes.TryGetValue("label", out var groupLabel)
                        && groupLabel == InternalElement.RecordGroupLabel;
                    var container = CurrentParent();
                    if (isRecord && closedRecord is { } closed && ReferenceEquals(closed.Parent, container)
                        && ReferenceEquals(container.LastChild, closed.Last))
                    {
                        parent.Append(new MdNode(NodeType.ThematicBreak));
                    }
                    openRecords.Push((isRecord, container.LastChild));
                    state.PushContainer(NestingKind.Group, elemDepth);
                    containerStack.Add(new ContainerEntry { Node = parent, Kind = ContainerKind.Group });
                    break;
                }
                case ElementKindTag.ListEnd:
                case ElementKindTag.QuoteEnd:
                case ElementKindTag.GroupEnd:
                    break; // handled above
            }
        }

        // Footnote definitions.
        foreach (var entry in footnotes.Definitions)
        {
            var fndef = new MdNode(NodeType.FootnoteDefinition)
            {
                FootnoteDefinition = new NodeFootnoteDefinition { Name = entry.Number.ToString(), TotalReferences = 1 },
            };
            var para = new MdNode(NodeType.Paragraph);
            BuildInlines(para, entry.Text, entry.Annotations);
            fndef.Append(para);
            root.Append(fndef);
        }

        // Citations (as footnote definitions).
        foreach (var elem in doc.Elements)
        {
            if (elem.Kind.Tag == ElementKindTag.Citation)
            {
                string key = elem.Anchor ?? "?";
                var fndef = new MdNode(NodeType.FootnoteDefinition)
                {
                    FootnoteDefinition = new NodeFootnoteDefinition { Name = key, TotalReferences = 1 },
                };
                var para = new MdNode(NodeType.Paragraph);
                para.Append(MkText(elem.Text));
                fndef.Append(para);
                root.Append(fndef);
            }
        }

        // Comment definitions are not tracked by the footnote collector, so they are surfaced
        // the same way citations are above — keyed by anchor — rather than dropped.
        foreach (var elem in doc.Elements)
        {
            if (elem.Kind.Tag == ElementKindTag.CommentDefinition)
            {
                string key = elem.Anchor ?? "?";
                var fndef = new MdNode(NodeType.FootnoteDefinition)
                {
                    FootnoteDefinition = new NodeFootnoteDefinition { Name = key, TotalReferences = 1 },
                };
                var para = new MdNode(NodeType.Paragraph);
                BuildInlines(para, elem.Text, elem.Annotations);
                fndef.Append(para);
                root.Append(fndef);
            }
        }

        TrimInlineEnds(root);
        return root;
    }

    /// <summary>What ends a run of raw blocks.</summary>
    private const string RawSeparator = "\n\n";

    private static string? SourceLabel(Dictionary<string, string>? attributes) =>
        attributes is not null && attributes.TryGetValue(InternalElement.ListItemSourceLabelAttribute, out var label) && label.Length > 0
            ? label
            : null;

    private static void AppendRowLines(MdNode parent, string text)
    {
        foreach (string line in RenderCommon.SplitLines(text))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            var paragraph = new MdNode(NodeType.Paragraph);
            AppendText(paragraph, trimmed);
            parent.Append(paragraph);
        }
    }

    /// <summary>A paragraph per run of lines, each line on its own, since a table's rows must stay rows.</summary>
    private static void AppendLinesKept(MdNode parent, string text)
    {
        MdNode? paragraph = null;
        foreach (string line in RenderCommon.SplitLines(MarkdownPrepare.UnixLines(text)))
        {
            string kept = RenderCommon.NormalizeInlineText(line).Trim();
            if (kept.Length == 0)
            {
                paragraph = null;
                continue;
            }
            if (paragraph is null) parent.Append(paragraph = new MdNode(NodeType.Paragraph));
            else paragraph.Append(new MdNode(NodeType.SoftBreak));
            paragraph.Append(new MdNode(NodeType.Text) { Literal = kept });
        }
    }

    /// <summary>
    /// Drops the blanks that end a paragraph, heading or cell: the writer would keep them as character
    /// references, and they carry no content.
    /// </summary>
    private static void TrimInlineEnds(MdNode root)
    {
        foreach (var node in root.Descendants())
        {
            if (node.Type is not (NodeType.Paragraph or NodeType.Heading or NodeType.TableCell)) continue;
            while (node.LastChild is { Type: NodeType.Text } last)
            {
                last.Literal = last.Literal.TrimEnd(' ', '\t', '\r', '\n');
                if (last.Literal.Length > 0) break;
                last.Detach();
            }
        }
    }

    private static void PopContainer(List<ContainerEntry> stack, ContainerKind target)
    {
        for (int i = stack.Count - 1; i >= 0; i--)
        {
            if (stack[i].Kind == target)
            {
                if (stack[i].EmptyListCursor && stack[i].Node.FirstChild is null) stack[i].Node.Detach();
                stack.RemoveAt(i);
                return;
            }
        }
    }

    // ---- node constructors ----------------------------------------------

    private static MdNode MkText(string text) =>
        new(NodeType.Text) { Literal = RenderCommon.NormalizeInlineText(text) };

    /// <summary>
    /// Appends text, with an underscore that would open emphasis as a literal one: a run opens only when no letter or digit precedes it and a non-blank follows, so an
    /// underscore inside a word and a fill-in blank stay as they are.
    /// </summary>
    private static void AppendText(MdNode parent, string text)
    {
        string normalized = RenderCommon.NormalizeInlineText(text);
        int start = 0;
        for (int i = normalized.IndexOf('_'); i >= 0; i = i < normalized.Length ? normalized.IndexOf('_', i) : -1)
        {
            int end = i;
            while (end < normalized.Length && normalized[end] == '_') end++;
            bool opens = end < normalized.Length && !char.IsWhiteSpace(normalized[end])
                && !(i > 0 && char.IsLetterOrDigit(normalized[i - 1]));
            if (opens)
            {
                if (start < i) parent.Append(new MdNode(NodeType.Text) { Literal = normalized[start..i] });
                for (int k = i; k < end; k++) parent.Append(MdNode.LiteralUnderscore());
                start = end;
            }
            i = end;
        }
        if (start < normalized.Length) parent.Append(new MdNode(NodeType.Text) { Literal = normalized[start..] });
    }

    /// <summary>
    /// A heading's source label and a space. The Markdown renderer drops a backslash before <c>*</c>,
    /// <c>[</c> and <c>]</c>, so those are written as character references to stay literal.
    /// </summary>
    private static void AppendLabel(MdNode heading, string label)
    {
        label = label.Replace('\r', ' ').Replace('\n', ' ');
        // After the `#` marks "1." is no list marker, but the writer would escape a text that is one.
        bool ordinal = label.Length is >= 2 and <= 10 && label[^1] is '.' or ')'
            && label.AsSpan(0, label.Length - 1).IndexOfAnyExceptInRange('0', '9') < 0;
        if (ordinal)
        {
            heading.Append(new MdNode(NodeType.Raw) { Literal = label });
        }
        else
        {
            int start = 0;
            for (int i = 0; i < label.Length; i++)
            {
                if (label[i] is not ('*' or '[' or ']')) continue;
                AppendText(heading, label[start..i]);
                heading.Append(new MdNode(NodeType.Raw) { Literal = $"&#{(int)label[i]};" });
                start = i + 1;
            }
            AppendText(heading, label[start..]);
        }
        AppendText(heading, " ");
    }

    /// <summary>Lower bound comrak accepts for a heading level.</summary>
    private const byte MinHeadingLevel = 1;

    /// <summary>Upper bound comrak accepts for a heading level.</summary>
    private const byte MaxHeadingLevel = 6;

    /// <summary>Bullet glyphs a list item's own text may redundantly carry.</summary>
    private static readonly char[] BulletMarkerChars = { '-', '*', '\u2022', '\u2023', '\u25E6' };

    /// <summary>
    /// Length, in UTF-16 units, of a list marker at the head of <paramref name="text"/> that the
    /// enclosing list will render for itself — or 0 if the text carries none.
    /// </summary>
    /// <remarks>
    /// Structure detection reads a numbered marker as part of the line's own text, so an item's
    /// text can still start with "1. " even though the element is correctly flagged as an ordered
    /// list item. Left in place, the renderer emits its own "1. " marker followed by the untouched
    /// label — and the CommonMark writer then backslash-escapes that second period, to keep it from
    /// being misread as a second list start on re-parse, producing "1. 1\. Land Use…".
    /// </remarks>
    private static int RedundantListMarkerLength(string text, bool ordered)
    {
        if (text.Length == 0) return 0;

        if (Array.IndexOf(BulletMarkerChars, text[0]) >= 0)
        {
            int afterBullet = 1;
            int bulletSpaces = 0;
            while (afterBullet + bulletSpaces < text.Length && text[afterBullet + bulletSpaces] == ' ') bulletSpaces++;
            return bulletSpaces > 0 ? afterBullet + bulletSpaces : 0;
        }

        // A bullet item gets "-", so a number at its head is content, such as the day in "14. März".
        if (!ordered) return 0;

        int digits = 0;
        while (digits < text.Length && text[digits] is >= '0' and <= '9') digits++;
        if (digits == 0 || digits >= text.Length) return 0;

        if (text[digits] is not ('.' or ')')) return 0;

        int afterDelimiter = digits + 1;
        int spaces = 0;
        while (afterDelimiter + spaces < text.Length && text[afterDelimiter + spaces] == ' ') spaces++;
        return spaces > 0 ? afterDelimiter + spaces : 0;
    }

    /// <summary>
    /// <paramref name="text"/> without the marker the enclosing list renders anyway, with the
    /// annotation offsets shifted to match. See <see cref="RedundantListMarkerLength"/>.
    /// </summary>
    private static (string Text, IReadOnlyList<TextAnnotation> Annotations) StripRedundantListMarker(
        string text, IReadOnlyList<TextAnnotation> annotations, bool ordered)
    {
        int markerLen = RedundantListMarkerLength(text, ordered);
        if (markerLen == 0) return (text, annotations);

        uint offset = (uint)Encoding.UTF8.GetByteCount(text.AsSpan(0, markerLen));
        var adjusted = new List<TextAnnotation>(annotations.Count);
        foreach (var ann in annotations)
        {
            if (ann.End <= offset) continue;
            adjusted.Add(new TextAnnotation
            {
                Start = ann.Start > offset ? ann.Start - offset : 0,
                End = ann.End - offset,
                Kind = ann.Kind,
            });
        }
        return (text[markerLen..], adjusted);
    }

    /// <summary>
    /// Whether the table's first row is written as its header. A retained grid records the source's
    /// per-cell role, so where it still describes the table it decides. Otherwise only a declared
    /// header row (<see cref="Table.HasHeaderRow"/>) counts, except in Markdown, which has no
    /// headerless table: there the first row is the header unless the source proved it is not.
    /// A DOCX grid is retained for its merges and its source declares no table headerless.
    /// </summary>
    private static bool RendersHeaderRow(Table table, string sourceFormat, Target output)
    {
        if (output == Target.Html) return table.HasHeaderRow;

        if (sourceFormat != "docx" && table.RetainedGrid is { } grid && table.RetainedGridOccupancy() is not null
            && grid.Cells.Exists(c => c.Row == 0))
        {
            return grid.Cells.Exists(c => c is { Row: 0, IsHeader: true });
        }
        return table.HasHeader;
    }

    /// <summary>
    /// Build a table subtree, or <c>null</c> when the grid has no columns and the caller has to fall
    /// back on the pre-rendered markdown. Without a header, Markdown gets an empty header row ahead of
    /// the data, since promoting the first data row would relabel it as the column names; HTML gets
    /// none.
    /// </summary>
    private static MdNode? BuildTable(Table table, bool hasHeader, Target output)
    {
        var cells = table.Cells;
        int numCols = cells.Count > 0 ? cells.Max(r => r.Count) : 0;
        if (numCols == 0) return null;

        int nonEmpty = cells.Sum(r => r.Count(c => c.Length > 0));
        int syntheticHeaderRows = hasHeader || output == Target.Html ? 0 : 1;
        var annotations = AnnotationsByCell(table);

        var tableNode = new MdNode(NodeType.Table)
        {
            Table = new NodeTable
            {
                Alignments = Enumerable.Repeat(TableAlignment.None, numCols).ToList(),
                NumColumns = numCols,
                NumRows = cells.Count + syntheticHeaderRows,
                NumNonemptyCells = nonEmpty,
            },
        };

        if (syntheticHeaderRows > 0)
        {
            var emptyHeader = new MdNode(NodeType.TableRow) { TableRowHeader = true };
            for (int col = 0; col < numCols; col++) emptyHeader.Append(new MdNode(NodeType.TableCell));
            tableNode.Append(emptyHeader);
        }

        for (int rowIdx = 0; rowIdx < cells.Count; rowIdx++)
        {
            Cancel.Every(rowIdx, 0xFF);
            var row = cells[rowIdx];
            var rowNode = new MdNode(NodeType.TableRow) { TableRowHeader = hasHeader && rowIdx == 0 };
            for (int col = 0; col < numCols; col++)
            {
                var cellNode = new MdNode(NodeType.TableCell);
                string content = col < row.Count ? row[col] : "";
                if (content.Length > 0)
                    BuildCellInlines(cellNode, content, CellAnnotations(annotations, rowIdx, col), table.HardLineBreaks);
                rowNode.Append(cellNode);
            }
            tableNode.Append(rowNode);
        }
        return tableNode;
    }

    /// <summary>One table with <see cref="Table.CellAnnotations"/> as Markdown, written the way the
    /// document renderer writes it. Port of <c>render_annotated_table</c>
    /// (<c>rendering/table_math.rs</c>).</summary>
    internal static string RenderAnnotatedTable(Table table)
    {
        var root = new MdNode(NodeType.Document);
        if (BuildTable(table, table.HasHeader, Target.Markdown) is not { } node) return "";
        root.Append(node);
        var (masked, spans) = LiteralSpan.Mask(CommonMarkFormatter.Format(root));
        return LiteralSpan.Restore(masked, spans);
    }

    /// <summary>
    /// A cell's inlines. Neither a GFM cell nor comrak's cell node can hold a line break, so one that
    /// the source asked for is written as <c>&lt;br&gt;</c> in both formats.
    /// </summary>
    private static void BuildCellInlines(
        MdNode cell, string content, IReadOnlyList<TextAnnotation> annotations, bool hardLineBreaks)
    {
        if (hardLineBreaks)
            BuildInlinesWithBreaks(cell, content, annotations, () => new MdNode(NodeType.HtmlInline) { Literal = "<br>" });
        else
            BuildInlines(cell, content, annotations);
    }

    private static Dictionary<(int Row, int Col), List<TextAnnotation>>? AnnotationsByCell(Table table)
    {
        if (table.CellAnnotations is not { Count: > 0 } records) return null;

        var byCell = new Dictionary<(int, int), List<TextAnnotation>>();
        foreach (var record in records)
        {
            var key = ((int)record.Row, (int)record.Col);
            if (!byCell.TryGetValue(key, out var list)) byCell[key] = list = new();
            list.Add(record.Annotation);
        }
        return byCell;
    }

    private static IReadOnlyList<TextAnnotation> CellAnnotations(
        Dictionary<(int Row, int Col), List<TextAnnotation>>? byCell, int row, int col) =>
        byCell is not null && byCell.TryGetValue((row, col), out var list) ? list : Array.Empty<TextAnnotation>();

    // ---- tables with merged cells, as HTML ------------------------------

    /// <summary>
    /// The HTML of a table whose source grid is retained: its spans, and each cell's own
    /// <c>&lt;th&gt;</c> or <c>&lt;td&gt;</c> role. <c>null</c> when there is no grid that still
    /// describes the table.
    /// </summary>
    private static MdNode? BuildRetainedGridHtml(Table table)
    {
        if (table.RetainedGrid is not { } grid || table.RetainedGridOccupancy() is not { } occupied) return null;

        var anchors = new Dictionary<(int, int), GridCell>(grid.Cells.Count);
        foreach (var cell in grid.Cells) anchors[((int)cell.Row, (int)cell.Col)] = cell;
        var annotations = AnnotationsByCell(table);
        int headerRows = ClosedHeaderRows(grid);

        var html = new StringBuilder("<table>\n");
        if (headerRows > 0)
        {
            html.Append("<thead>\n");
            AppendRows(0, headerRows);
            html.Append("</thead>\n");
        }
        html.Append("<tbody>\n");
        AppendRows(headerRows, (int)grid.Rows);
        html.Append("</tbody>\n</table>\n");
        return new MdNode(NodeType.HtmlBlock) { Literal = html.ToString() };

        void AppendRows(int from, int to)
        {
            for (int row = from; row < to; row++)
            {
                Cancel.Every(row, 0xFF);
                html.Append("<tr>");
                for (int col = 0; col < (int)grid.Cols; col++)
                {
                    if (anchors.TryGetValue((row, col), out var cell))
                        AppendGridCell(html, cell, CellAnnotations(annotations, row, col), table.HardLineBreaks);
                    else if (!occupied[row, col])
                        html.Append("<td></td>");
                }
                html.Append("</tr>\n");
            }
        }
    }

    private static void AppendGridCell(
        StringBuilder html, GridCell cell, IReadOnlyList<TextAnnotation> annotations, bool hardLineBreaks)
    {
        string tag = cell.IsHeader ? "th" : "td";
        html.Append('<').Append(tag);
        if (cell.RowSpan > 1) html.Append(" rowspan=\"").Append(cell.RowSpan).Append('"');
        if (cell.ColSpan > 1) html.Append(" colspan=\"").Append(cell.ColSpan).Append('"');
        html.Append('>');

        var inline = new MdNode(NodeType.Paragraph);
        if (hardLineBreaks) BuildInlinesWithBreaks(inline, cell.Content, annotations, () => new MdNode(NodeType.LineBreak));
        else BuildInlines(inline, cell.Content, annotations);
        html.Append(HtmlFormatter.FormatChildren(inline)).Append("</").Append(tag).Append('>');
    }

    /// <summary>
    /// How many leading rows may form the <c>&lt;thead&gt;</c>: the run of rows covered by header
    /// cells alone. Where a header cell spans past that run, a row group cannot hold it, so the run
    /// ends before the row the cell starts in and its cells keep their <c>&lt;th&gt;</c> role in the body.
    /// </summary>
    private static int ClosedHeaderRows(TableGrid grid)
    {
        // Difference arrays over the rows, so the pass is linear in the cells whatever they span.
        int rows = (int)grid.Rows;
        var covering = new long[rows + 1];
        var data = new long[rows + 1];
        var crossed = new long[rows + 2];
        foreach (var cell in grid.Cells)
        {
            int start = (int)cell.Row;
            if (start >= rows) continue;
            int end = (int)Math.Min((long)start + cell.RowSpan, rows);
            covering[start]++;
            covering[end]--;
            if (!cell.IsHeader)
            {
                data[start]++;
                data[end]--;
            }
            else if (start + 1 < end)
            {
                crossed[start + 1]++;
                crossed[end]--;
            }
        }

        int headerRows = 0;
        long covered = 0, dataCells = 0;
        for (int row = 0; row < rows; row++)
        {
            covered += covering[row];
            dataCells += data[row];
            if (covered == 0 || dataCells != 0) break;
            headerRows = row + 1;
        }

        var crossing = new bool[rows + 1];
        long running = 0;
        for (int boundary = 0; boundary <= rows; boundary++)
        {
            running += crossed[boundary];
            crossing[boundary] = running > 0;
        }
        while (headerRows > 0 && crossing[headerRows]) headerRows--;
        return headerRows;
    }

    // ---- inline annotation building -------------------------------------

    /// <summary>Annotations over the same range nest without using up text, so their nesting is bounded
    /// (<c>MAX_INLINE_ANNOTATION_DEPTH</c>).</summary>
    private const int MaxAnnotationDepth = 32;

    private static void BuildInlines(MdNode parent, string text, IReadOnlyList<TextAnnotation> annotations, int depth = 0)
    {
        if (annotations.Count == 0 || depth >= MaxAnnotationDepth)
        {
            if (text.Length > 0) AppendText(parent, text);
            return;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(text);
        uint len = (uint)bytes.Length;

        var sorted = NestedInline.Sorted(bytes, annotations);

        uint pos = 0;
        int idx = 0;
        while (idx < sorted.Count)
        {
            var ann = sorted[idx];
            uint start = (uint)CeilCharBoundary(bytes, (int)Math.Min(ann.Start, len));
            uint end = (uint)FloorCharBoundary(bytes, (int)Math.Min(ann.End, len));

            if (start < pos) { idx++; continue; }
            if (start >= end) { idx++; continue; }

            if (start > pos)
            {
                string gap = Encoding.UTF8.GetString(bytes, (int)pos, (int)(start - pos));
                AppendText(parent, gap);
            }

            string span = Encoding.UTF8.GetString(bytes, (int)start, (int)(end - start));

            var inner = new List<TextAnnotation>();
            for (int j = idx + 1; j < sorted.Count; j++)
            {
                var ia = sorted[j];
                uint iStart = (uint)CeilCharBoundary(bytes, (int)Math.Min(ia.Start, len));
                if (iStart >= end) break; // sorted by start, so nothing further can lie inside
                uint iEnd = (uint)FloorCharBoundary(bytes, (int)Math.Min(ia.End, len));
                if (iStart >= start && iEnd <= end && iStart < iEnd)
                    inner.Add(new TextAnnotation { Start = iStart - start, End = iEnd - start, Kind = ia.Kind });
            }

            AppendAnnotatedSpan(parent, span, ann.Kind, inner, depth + 1);
            pos = end;

            idx++;
            while (idx < sorted.Count)
            {
                uint ns = (uint)CeilCharBoundary(bytes, (int)Math.Min(sorted[idx].Start, len));
                if (ns < end) idx++;
                else break;
            }
        }

        if (pos < bytes.Length)
        {
            string tail = Encoding.UTF8.GetString(bytes, (int)pos, (int)(len - pos));
            AppendText(parent, tail);
        }
    }

    /// <summary>
    /// The inlines of a text whose <c>\n</c> are line breaks the source asked for. Each line is built
    /// on its own with the annotations clipped to it, since a text node folds a newline into a space.
    /// A blank line adds no break.
    /// </summary>
    private static void BuildInlinesWithBreaks(
        MdNode parent, string text, IReadOnlyList<TextAnnotation> annotations, Func<MdNode> lineBreak)
    {
        bool first = true;
        uint offset = 0;
        foreach (string line in text.Split('\n'))
        {
            uint lineStart = offset;
            offset += (uint)Encoding.UTF8.GetByteCount(line) + 1;
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;

            uint start = lineStart + (uint)Encoding.UTF8.GetByteCount(line.AsSpan(0, line.Length - line.TrimStart().Length));
            uint end = start + (uint)Encoding.UTF8.GetByteCount(trimmed);
            var clipped = new List<TextAnnotation>();
            foreach (var annotation in annotations)
            {
                uint from = Math.Max(annotation.Start, start), to = Math.Min(annotation.End, end);
                if (from < to) clipped.Add(new TextAnnotation { Start = from - start, End = to - start, Kind = annotation.Kind });
            }

            if (!first) parent.Append(lineBreak());
            first = false;
            BuildInlines(parent, trimmed, clipped);
        }
    }

    private static void AppendAnnotatedSpan(MdNode parent, string span, AnnotationKind kind, List<TextAnnotation> inner, int depth)
    {
        if (TexText.AnnotatedMath(span, kind) is { } math)
        {
            parent.Append(new MdNode(NodeType.Math)
            {
                Math = new NodeMath { DollarMath = true, DisplayMath = math.Display, Literal = math.Tex },
            });
            return;
        }

        string leadingWs = "", trimmed = span, trailingWs = "";
        bool isEmphKind = kind.Which is AnnotationKind.Tag.Bold or AnnotationKind.Tag.Italic or AnnotationKind.Tag.Strikethrough;
        if (isEmphKind)
        {
            trimmed = span.Trim();
            if (trimmed.Length == 0)
            {
                if (span.Length > 0) parent.Append(MkText(span));
                return;
            }
            leadingWs = span.Substring(0, span.Length - span.TrimStart().Length);
            trailingWs = span.Substring(span.TrimEnd().Length);
        }

        uint leadingLen = (uint)Encoding.UTF8.GetByteCount(leadingWs);
        uint trimmedLen = (uint)Encoding.UTF8.GetByteCount(trimmed);
        List<TextAnnotation> innerForNode;
        if (leadingLen == 0) innerForNode = inner;
        else
        {
            innerForNode = new List<TextAnnotation>();
            foreach (var ia in inner)
            {
                uint ist = ia.Start >= leadingLen ? ia.Start - leadingLen : 0;
                uint ie = Math.Min(ia.End >= leadingLen ? ia.End - leadingLen : 0, trimmedLen);
                if (ist < ie) innerForNode.Add(new TextAnnotation { Start = ist, End = ie, Kind = ia.Kind });
            }
        }

        if (leadingWs.Length > 0) parent.Append(MkText(leadingWs));

        switch (kind.Which)
        {
            case AnnotationKind.Tag.Bold:
            {
                var strong = new MdNode(NodeType.Strong);
                BuildInlines(strong, trimmed, innerForNode, depth);
                parent.Append(strong);
                break;
            }
            case AnnotationKind.Tag.Italic:
            {
                var emph = new MdNode(NodeType.Emph);
                BuildInlines(emph, trimmed, innerForNode, depth);
                parent.Append(emph);
                break;
            }
            case AnnotationKind.Tag.Code:
            {
                if (trimmed.Length > 0)
                {
                    var code = new MdNode(NodeType.Code)
                    {
                        Code = new NodeCode { NumBackticks = 1, Literal = RenderCommon.NormalizeInlineText(trimmed) },
                    };
                    parent.Append(code);
                }
                break;
            }
            case AnnotationKind.Tag.Strikethrough:
            {
                var strike = new MdNode(NodeType.Strikethrough);
                BuildInlines(strike, trimmed, innerForNode, depth);
                parent.Append(strike);
                break;
            }
            case AnnotationKind.Tag.Underline:
            {
                var u = new MdNode(NodeType.Underline);
                BuildInlines(u, trimmed, innerForNode, depth);
                parent.Append(u);
                break;
            }
            case AnnotationKind.Tag.Subscript:
            {
                var sub = new MdNode(NodeType.Subscript);
                BuildInlines(sub, trimmed, innerForNode, depth);
                parent.Append(sub);
                break;
            }
            case AnnotationKind.Tag.Superscript:
            {
                var sup = new MdNode(NodeType.Superscript);
                BuildInlines(sup, trimmed, innerForNode, depth);
                parent.Append(sup);
                break;
            }
            case AnnotationKind.Tag.Highlight:
            {
                var hl = new MdNode(NodeType.Highlight);
                BuildInlines(hl, trimmed, innerForNode, depth);
                parent.Append(hl);
                break;
            }
            case AnnotationKind.Tag.Link:
            {
                if (!LinkUrl.IsSafeLink(kind.Url ?? ""))
                {
                    BuildInlines(parent, trimmed, inner, depth);
                    break;
                }
                var link = new MdNode(NodeType.Link)
                {
                    Link = new NodeLink { Url = kind.Url ?? "", Title = kind.Title ?? "" },
                };
                BuildInlines(link, trimmed, inner, depth);
                parent.Append(link);
                break;
            }
            default: // Color, FontSize, Custom
            {
                if (kind.NoteLabelIn(trimmed) is { } label && int.TryParse(label, out int number))
                {
                    parent.Append(new MdNode(NodeType.FootnoteReference)
                    {
                        FootnoteReference = new NodeFootnoteReference { Name = label, RefNum = number, Ix = number },
                    });
                    break;
                }
                // These add no markup of their own; what they hold is kept only for a formula inside it.
                byte[] utf8 = Encoding.UTF8.GetBytes(trimmed);
                if (innerForNode.Exists(a => TexText.IsValidMath(utf8, a)))
                    BuildInlines(parent, trimmed, innerForNode.FindAll(a => !NestedInline.IsTransparent(a.Kind)), depth);
                else
                    AppendText(parent, trimmed);
                break;
            }
        }

        if (trailingWs.Length > 0) parent.Append(MkText(trailingWs));
    }

    private static int CeilCharBoundary(byte[] bytes, int index)
    {
        if (index >= bytes.Length) return bytes.Length;
        int i = index;
        while (i < bytes.Length && (bytes[i] & 0xC0) == 0x80) i++;
        return i;
    }

    private static int FloorCharBoundary(byte[] bytes, int index)
    {
        if (index >= bytes.Length) return bytes.Length;
        int i = index;
        while (i > 0 && (bytes[i] & 0xC0) == 0x80) i--;
        return i;
    }

    // ---- paragraph consolidation ----------------------------------------

    private sealed class ConsolidatedElement
    {
        public int OriginalIndex;
        public string? MergedText;
        public List<TextAnnotation>? MergedAnnotations;
    }

    private static List<ConsolidatedElement> ConsolidateParagraphs(List<InternalElement> elements)
    {
        var result = new List<ConsolidatedElement>(elements.Count);
        int i = 0;
        while (i < elements.Count)
        {
            Cancel.Every(i, 0x3FF);
            var elem = elements[i];
            AnnotationKind? uniform = null;
            if (elem.Kind.Tag == ElementKindTag.Paragraph && elem.Layer == ContentLayer.Body && elem.Text.Length > 0
                && elem.Attribute(InternalElement.HardLineBreaksAttribute) is null)
                uniform = UniformAnnotationKind(elem);

            if (uniform is not null)
            {
                var merged = new StringBuilder(elem.Text);
                int j = i + 1;
                while (j < elements.Count)
                {
                    if (EndsAtSentenceBoundary(merged)) break;
                    var next = elements[j];
                    if (next.Kind.Tag != ElementKindTag.Paragraph || next.Layer != ContentLayer.Body || next.Text.Length == 0
                        || next.Attribute(InternalElement.HardLineBreaksAttribute) is not null)
                        break;
                    var nextKind = UniformAnnotationKind(next);
                    if (nextKind is not null && nextKind.Which == uniform.Which)
                    {
                        merged.Append(' ').Append(next.Text);
                        j++;
                        continue;
                    }
                    break;
                }

                if (j > i + 1)
                {
                    string mergedText = merged.ToString();
                    var ann = new TextAnnotation
                    {
                        Start = 0,
                        End = (uint)Encoding.UTF8.GetByteCount(mergedText),
                        Kind = uniform,
                    };
                    result.Add(new ConsolidatedElement
                    {
                        MergedText = mergedText,
                        MergedAnnotations = new List<TextAnnotation> { ann },
                    });
                    i = j;
                    continue;
                }
            }

            result.Add(new ConsolidatedElement { OriginalIndex = i });
            i++;
        }
        return result;
    }

    private static AnnotationKind? UniformAnnotationKind(InternalElement elem)
    {
        AnnotationKind? formatting = null;
        if (elem.Annotations.Count == 0) return null;
        byte[] utf8 = Encoding.UTF8.GetBytes(elem.Text);
        int textLen = utf8.Length;
        if (elem.Annotations.Exists(a => TexText.IsValidMath(utf8, a))) return null;
        foreach (var ann in elem.Annotations)
        {
            switch (ann.Kind.Which)
            {
                case AnnotationKind.Tag.Bold:
                case AnnotationKind.Tag.Italic:
                case AnnotationKind.Tag.Strikethrough:
                    if (ann.Start == 0 && ann.End >= textLen)
                    {
                        if (formatting is not null) return null;
                        formatting = ann.Kind;
                    }
                    else return null;
                    break;
            }
        }
        return formatting;
    }

    private static bool EndsAtSentenceBoundary(StringBuilder text)
    {
        int last = text.Length - 1;
        while (last >= 0 && char.IsWhiteSpace(text[last])) last--;
        return last >= 0 && text[last] is '.' or '!' or '?' or ':';
    }
}
