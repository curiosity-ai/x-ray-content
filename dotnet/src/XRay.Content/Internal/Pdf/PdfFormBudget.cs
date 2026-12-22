using XRay.Content.Core;

namespace XRay.Content.Internal.Pdf;

/// <summary>
/// Bounds what one page may ask for by drawing Form XObjects. Forms draw one another by reference, so a depth
/// limit alone lets a few hundred bytes request a number of draws exponential in that depth.
/// </summary>
internal sealed class PdfFormBudget
{
    /// <summary>Form content read for one page, counting a form every time it is drawn.</summary>
    private const long MaxBytes = 64L * 1024 * 1024;

    /// <summary>What drawing a form costs even when it is empty.</summary>
    private const int OverheadBytes = 4096;

    private readonly HashSet<PdfStream> _active = new(ReferenceEqualityComparer.Instance);
    private long _bytes;

    /// <summary>Whether the page has used up its budget, so that forms it draws from here on are left out.</summary>
    public bool Spent => _bytes > MaxBytes;

    /// <summary>False for a form that is already being drawn, or once the page has used up its budget.</summary>
    public bool TryEnter(PdfStream form) => !Spent && _active.Add(form);

    /// <summary>Record that a form's content was left out because of <see cref="Spent"/>.</summary>
    public static void NoteSpent() =>
        Core.LimitWarnings.Note("pdf_form_content", "pdf",
            $"A page draws reusable content (Form XObjects) of more than {MaxBytes >> 20} MB; what it draws past "
            + "that was not read.");

    public void Charge(byte[] content) => _bytes += content.LongLength + OverheadBytes;

    public void Leave(PdfStream form) => _active.Remove(form);
}
