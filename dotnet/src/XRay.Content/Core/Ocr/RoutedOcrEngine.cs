using NanoOcr;
using NanoOcr.Routing;

namespace XRay.Content.Core.Ocr;

/// <summary>
/// <see cref="OcrEngineKind.NanoOcrWithPaddleOcrVL"/>: NanoOCR reads and classifies every image, and an
/// image NanoOCR's measured routing table (<see cref="PageRouting"/>) sends to PaddleOCR-VL —
/// handwriting, and photos dense with text (receipts, photographed pages) — is read again by it.
/// </summary>
/// <remarks>
/// <para>
/// NanoOCR's reading always stands behind the second one: when PaddleOCR-VL's checkpoint is not
/// there (said once per document, as a warning), when it fails on an image, or when it reads
/// nothing. Only the NanoOCR half can make the pass unavailable.
/// </para>
/// <para>
/// Two departures from <see cref="PageRouting"/>, both because this pass has no third engine and
/// reads every figure. <c>Photo</c> (a scene) stays with NanoOCR: its recommended engine, Florence-2,
/// is not part of this package, and PaddleOCR-VL reads scenes no better than NanoOCR (Total-Text
/// word F1 0.185 against 0.141). <c>Mixed</c> stays with NanoOCR too: in a document's figures and
/// screenshots most unsure verdicts are pictures with little text, and sending each to a
/// recognizer that takes a minute a page would cost more than it gains; <c>PageRouting</c> sends
/// it on because on whole scanned pages it means a page NanoOCR read poorly. A page NanoOCR keeps (printed
/// text, tables) is still read again when <see cref="TableEscalation"/> scores one of its tables as
/// likely read wrong or likely missed, the same rule <c>PageRouting.Recommend(RoutedPage,
/// TableEscalationOptions)</c> applies: on 115 OmniDocBench pages it recovers 72% of the table
/// structure PaddleOCR-VL would add by re-reading 38% of those pages.
/// </para>
/// </remarks>
internal sealed class RoutedOcrEngine : IOcrEngine
{
    private readonly NanoOcrEngine _nano;
    private readonly PaddleOcrEngine _paddle;
    private bool _paddleUnavailable;

    public RoutedOcrEngine(OcrOptions options)
    {
        _nano = new NanoOcrEngine(options, classify: true);
        _paddle = new PaddleOcrEngine(options);
    }

    /// <summary>Whether PaddleOCR-VL reads this page instead of NanoOCR.</summary>
    private static bool ForPaddle(OcrPage page, PageClassification classification) =>
        classification.Category is not (PageCategory.Mixed or PageCategory.Photo)
        && PageRouting.Recommend(new RoutedPage(page, classification), TableEscalationOptions.Default).Engine == OcrEngine.PaddleOcrVL;

    public OcrImageResult Recognize(ReadOnlySpan<byte> imageBytes, CancellationToken cancellationToken = default)
    {
        if (_nano.Read(imageBytes, cancellationToken) is not { } page) return OcrImageResult.Empty;

        var mine = _nano.Render(page);
        if (_paddleUnavailable || !ForPaddle(page, PageClassifier.Classify(page, PageClassifierOptions.Default))) return mine;

        try
        {
            var theirs = _paddle.Recognize(imageBytes, cancellationToken);
            return theirs.HasText ? theirs : mine;
        }
        catch (OcrUnavailableException e)
        {
            _paddleUnavailable = true;
            return mine with { Warning = $"{e.Message} NanoOCR's reading is kept for the pages routed to it." };
        }
        catch (Exception e) when (e is not OperationCanceledException && Cancel.NotCancelling)
        {
            return mine with { Warning = $"PaddleOCR-VL failed, NanoOCR's reading is kept: {e.Message}" };
        }
    }

    public void Dispose()
    {
        _nano.Dispose();
        _paddle.Dispose();
    }
}
