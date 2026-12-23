using System.Text;
using XRay.Content.Internal.Rtf;

namespace XRay.Content.Internal.Project;

/// <summary>The text of a note: a line per paragraph, and per table row with a tab between its cells.</summary>
internal static class RtfPlainText
{
    public static string? Read(ReadOnlySpan<byte> rtf)
    {
        var result = RtfTextPass.Read(Encoding.UTF8.GetString(RtfParser.ExpandBinaryPayloads(rtf) ?? rtf));
        var lines = new List<string>();
        int table = 0, index = 0;
        bool inTable = false;
        void Rows()
        {
            if (table < result.Tables.Count) lines.AddRange(result.Tables[table++].Cells.Select(row => string.Join('\t', row)));
        }
        foreach (string paragraph in result.Text.Split("\n\n"))
        {
            // The text has a placeholder paragraph per table row, and the rows are beside it.
            bool row = index < result.ParaMetas.Count && result.ParaMetas[index].IsTable;
            index++;
            if (paragraph.Trim().Length == 0) continue;
            if (inTable && !row) Rows();
            inTable = row;
            if (!row) lines.Add(paragraph.Trim());
        }
        if (inTable) Rows();
        string text = string.Join('\n', lines).Trim();
        return text.Length == 0 ? null : text;
    }
}
