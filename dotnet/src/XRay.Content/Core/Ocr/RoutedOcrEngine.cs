using MynaOcr.Routing;

namespace XRay.Content.Core.Ocr;

/// <summary>
/// <see cref="OcrEngineKind.MynaWithPaddleOcrVL"/>: Myna reads and classifies every image, and an
/// image its page-type model calls a table or form page, or handwriting, is read again by
/// PaddleOCR-VL, which reads those better at many times the cost.
/// </summary>
/// <remarks>
/// <para>
/// Myna's reading always stands behind the second one: when PaddleOCR-VL's checkpoint is not
/// there (said once per document, as a warning), when it fails on an image, or when it reads
/// nothing. Only the Myna half can make the pass unavailable.
/// </para>
/// <para>
/// The categories are <see cref="PageClassifier"/>'s, from the page-type model's verdict checked
/// against Myna's reading. <c>Mixed</c> — the classifier unsure — keeps Myna's reading: in this
/// pass every image is recognised, figures and screenshots included, and sending each one the
/// classifier is unsure of to a recognizer that takes a minute a page would cost more than it
/// gains.
/// </para>
/// </remarks>
internal sealed class RoutedOcrEngine : IOcrEngine
{
    private readonly MynaOcrEngine _myna;
    private readonly PaddleOcrEngine _paddle;
    private bool _paddleUnavailable;

    public RoutedOcrEngine(OcrOptions options)
    {
        _myna = new MynaOcrEngine(options, classify: true);
        _paddle = new PaddleOcrEngine(options);
    }

    /// <summary>The categories PaddleOCR-VL reads instead of Myna.</summary>
    private static bool ForPaddle(PageCategory category) =>
        category is PageCategory.TableOrComplex or PageCategory.Handwritten;

    public OcrImageResult Recognize(ReadOnlySpan<byte> imageBytes, CancellationToken cancellationToken = default)
    {
        if (_myna.Read(imageBytes, cancellationToken) is not { } page) return OcrImageResult.Empty;

        var mine = _myna.Render(page);
        if (_paddleUnavailable || !ForPaddle(PageClassifier.Classify(page).Category)) return mine;

        try
        {
            var theirs = _paddle.Recognize(imageBytes, cancellationToken);
            return theirs.HasText ? theirs : mine;
        }
        catch (OcrUnavailableException e)
        {
            _paddleUnavailable = true;
            return mine with { Warning = $"{e.Message} Myna's reading is kept for the pages routed to it." };
        }
        catch (Exception e) when (e is not OperationCanceledException && Cancel.NotCancelling)
        {
            return mine with { Warning = $"PaddleOCR-VL failed, Myna's reading is kept: {e.Message}" };
        }
    }

    public void Dispose()
    {
        _myna.Dispose();
        _paddle.Dispose();
    }
}
