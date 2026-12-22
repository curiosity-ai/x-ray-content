using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Cfb;

namespace XRay.Content.Internal.Doc;

/// <summary>Text of a <c>.doc</c> that has no piece table: Word 6/95, and a damaged file. Ports the
/// fallbacks of <c>extraction/doc/mod.rs</c>.</summary>
internal static class DocPlainText
{
    /// <summary>Word 6/95 keeps the text in one run at a known offset.</summary>
    public static string Word6(byte[] wordDoc)
    {
        if (wordDoc.Length < 0x50) throw new InvalidDataException("Word 6/95 file too short");
        long length = OleUtil.U32(wordDoc, 0x34), start = OleUtil.U32(wordDoc, 0x18);
        if (start + length > wordDoc.Length) return Readable(wordDoc);
        var text = new StringBuilder((int)length);
        for (int i = (int)start; i < start + length; i++) text.Append(OleUtil.Cp1252ToChar(wordDoc[i]));
        return DocTextRules.Normalize(text.ToString());
    }

    public static string Contiguous(byte[] wordDoc, long length)
    {
        if (wordDoc.Length < 0x20) return Readable(wordDoc);
        long start = OleUtil.U32(wordDoc, 0x18), end = OleUtil.U32(wordDoc, 0x1C);
        if (start == 0 || start >= wordDoc.Length) return Readable(wordDoc);
        int fcMin = (int)start, dataLen = (int)Math.Min(Math.Max(0, end - start), wordDoc.Length - start);
        if (dataLen == 0) return Readable(wordDoc);

        int nullCount = 0;
        for (int i = fcMin; i < fcMin + dataLen; i++) if (wordDoc[i] == 0) nullCount++;
        bool isUnicode = dataLen >= length * 2 || nullCount > dataLen / 4;

        var sb = new StringBuilder();
        if (isUnicode)
        {
            int taken = 0;
            for (int k = fcMin; k + 1 < fcMin + dataLen && taken < length; k += 2, taken++)
            {
                ushort cu = (ushort)(wordDoc[k] | (wordDoc[k + 1] << 8));
                sb.Append((char)cu);
            }
        }
        else
        {
            int taken = 0;
            for (int k = fcMin; k < fcMin + dataLen && taken < length; k++, taken++)
                sb.Append(OleUtil.Cp1252ToChar(wordDoc[k]));
        }
        string normalized = DocTextRules.Normalize(sb.ToString());
        return normalized.Length == 0 ? Readable(wordDoc) : normalized;
    }

    /// <summary>Every readable run of bytes in the stream.</summary>
    public static string Readable(byte[] wordDoc)
    {
        var result = new StringBuilder();
        var run = new StringBuilder();
        for (int i = 256; i < wordDoc.Length; i++)
        {
            Cancel.Every(i, 0x3FFF);
            byte b = wordDoc[i];
            if (b == 0x0D || b == 0x0A || b == 0x09 || (b >= 0x20 && b <= 0xFE))
                run.Append(OleUtil.Cp1252ToChar(b));
            else if (run.Length > 0)
            {
                if (run.Length >= 3) { if (result.Length > 0) result.Append(' '); result.Append(run); }
                run.Clear();
            }
        }
        if (run.Length >= 3) { if (result.Length > 0) result.Append(' '); result.Append(run); }
        if (result.Length == 0) throw new InvalidDataException("No text content found in DOC file");
        return DocTextRules.Normalize(result.ToString());
    }
}
