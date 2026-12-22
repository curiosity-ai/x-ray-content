using XRay.Content.Core;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>WordPerfect notes in plain output, on a corpus document. Skipped when the corpus is absent.</summary>
public sealed class OfficeWordPerfectTests
{
    [Fact]
    public void PlainOutputKeepsTheNotes()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "../../../../../../test_documents/wordperfect/corel_wp6.wpd");
        if (!File.Exists(path)) return;

        string plain = OfficeTestFiles.Extract(File.ReadAllBytes(path), "application/vnd.wordperfect", OutputFormat.Plain).Content;

        Assert.Contains("[^1]: E wordt op vrijwel dezelfde manier berekend", plain, StringComparison.Ordinal);
    }
}
