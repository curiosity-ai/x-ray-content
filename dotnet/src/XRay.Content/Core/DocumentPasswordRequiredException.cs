namespace XRay.Content.Core;

/// <summary>
/// Thrown when a document is encrypted with a password and its format cannot be decrypted here. Through
/// <see cref="Extractor"/> it is an error item of type <c>"password_required"</c> (code 1010), as for a PDF.
/// </summary>
public sealed class DocumentPasswordRequiredException : Exception
{
    public DocumentPasswordRequiredException(string message) : base(message) { }
}
