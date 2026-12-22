namespace XRay.Content.Internal.Djot;

/// <summary>
/// Event kinds emitted by <see cref="DjotParser"/>: the <c>jotdown</c> events the Djot extractor
/// (<c>crates/xberg/src/extractors/djot_format/extractor.rs</c>) reads. Typographic characters (smart quotes,
/// dashes, the ellipsis) are events of their own in jotdown; here they are part of the text, which is what the
/// extractor makes of them.
/// </summary>
internal enum DjotEventKind
{
    StartHeading, EndHeading,
    StartParagraph, EndParagraph,
    StartStrong, EndStrong,
    StartEmphasis, EndEmphasis,
    StartDelete, EndDelete,
    StartVerbatim, EndVerbatim,
    StartLink, EndLink,
    StartImage, EndImage,
    StartCodeBlock, EndCodeBlock,
    StartRawBlock, EndRawBlock,
    StartBlockquote, EndBlockquote,
    StartDiv, EndDiv,
    StartList, EndList,
    StartListItem, EndListItem,
    StartTerm, EndTerm,
    StartDetails, EndDetails,
    StartMath, EndMath,
    StartFootnote, EndFootnote,
    FootnoteReference,
    StartTable, EndTable,
    StartCaption, EndCaption,
    StartTableRow, EndTableRow,
    StartTableCell, EndTableCell,
    Str,
    Softbreak,
    Hardbreak,

    /// <summary>The text of a block whose inline markup is not read yet. Never reaches the extractor.</summary>
    Inline,
}

/// <summary>A Djot parse event with its payload.</summary>
/// <param name="Text">Text, code-block language, raw-block format, div class or footnote label.</param>
/// <param name="Level">Heading level.</param>
/// <param name="Flag">Whether a list is ordered or math is displayed.</param>
internal readonly record struct DjotEvent(DjotEventKind Kind, string Text = "", byte Level = 0, bool Flag = false, string? Url = null);
