using System.IO.Compression;
using System.Text;

namespace XRay.Content.Tests;

/// <summary>Writes small workbooks in each container, for tests that need to know every cell.</summary>
internal static class SyntheticSheets
{
    public const string XlsxMime = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string XlsbMime = "application/vnd.ms-excel.sheet.binary.macroEnabled.12";
    public const string XlsMime = "application/vnd.ms-excel";
    public const string OdsMime = "application/vnd.oasis.opendocument.spreadsheet";

    private const string Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static byte[] Zip(params (string Name, byte[] Data)[] parts)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in parts)
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(data);
            }
        return ms.ToArray();
    }

    // ── xlsx ────────────────────────────────────────────────────────────────

    /// <summary>A workbook from the body of each worksheet element, plus any further parts, which replace its own of the same name.</summary>
    public static byte[] Xlsx((string Name, string Body)[] sheets, params (string Name, string Xml)[] parts)
    {
        var all = new List<(string, byte[])>
        {
            ("xl/workbook.xml", Utf8($"<workbook xmlns:r=\"{Office}\"><sheets>" + string.Concat(sheets.Select((s, i) =>
                $"<sheet name=\"{s.Name}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>")) + "</sheets></workbook>")),
            ("xl/_rels/workbook.xml.rels", Utf8(Rels(sheets.Select((_, i) =>
                ($"rId{i + 1}", "worksheet", $"worksheets/sheet{i + 1}.xml", false)).ToArray()))),
        };
        for (int i = 0; i < sheets.Length; i++)
            all.Add(($"xl/worksheets/sheet{i + 1}.xml", Utf8($"<worksheet xmlns:r=\"{Office}\">{sheets[i].Body}</worksheet>")));
        all.RemoveAll(a => parts.Any(p => p.Name == a.Item1));
        all.AddRange(parts.Select(p => (p.Name, Utf8(p.Xml))));
        return Zip(all.ToArray());
    }

    public static string Rels(params (string Id, string Kind, string Target, bool External)[] rels) =>
        "<Relationships>" + string.Concat(rels.Select(r =>
            $"<Relationship Id=\"{r.Id}\" Type=\"{Office}/{r.Kind}\" Target=\"{r.Target}\"{(r.External ? " TargetMode=\"External\"" : "")}/>"))
        + "</Relationships>";

    /// <summary>A sheetData element holding rows of inline strings.</summary>
    public static string SheetData(int rows, int cols, string prefix)
    {
        var sb = new StringBuilder("<sheetData>");
        for (int r = 1; r <= rows; r++)
        {
            sb.Append("<row r=\"").Append(r).Append("\">");
            for (int c = 0; c < cols; c++)
                sb.Append("<c r=\"").Append((char)('A' + c)).Append(r).Append("\" t=\"str\"><v>")
                  .Append(prefix).Append(r).Append((char)('a' + c)).Append("</v></c>");
            sb.Append("</row>");
        }
        return sb.Append("</sheetData>").ToString();
    }

    // ── xls ─────────────────────────────────────────────────────────────────

    public static byte[] Record(int type, params byte[][] data)
    {
        byte[] body = data.SelectMany(d => d).ToArray();
        return [.. U16(type), .. U16(body.Length), .. body];
    }

    /// <summary>A BIFF8 workbook from the records of each sheet, without their BOF and EOF.</summary>
    public static byte[] Xls(params (string Name, byte[][] Records)[] sheets)
    {
        byte[] Bof(int kind) => Record(0x0809, U16(0x0600), U16(kind), new byte[12]);
        byte[] eof = Record(0x000A);
        byte[] BoundSheet(string name, int at) =>
            Record(0x0085, U32(at), U16(0), [(byte)name.Length, 0], Encoding.Latin1.GetBytes(name));

        int globals = Bof(5).Length + sheets.Sum(s => BoundSheet(s.Name, 0).Length) + eof.Length;
        var bodies = sheets.Select(s => Bof(0x10).Concat(s.Records.SelectMany(r => r)).Concat(eof).ToArray()).ToList();
        var stream = new List<byte>(Bof(5));
        int offset = globals;
        for (int i = 0; i < sheets.Length; i++)
        {
            stream.AddRange(BoundSheet(sheets[i].Name, offset));
            offset += bodies[i].Length;
        }
        stream.AddRange(eof);
        foreach (var body in bodies) stream.AddRange(body);
        return CfbBuilder.Build(("Workbook", stream.ToArray()));
    }

    public static byte[] XlsLabel(int row, int col, string text) =>
        Record(0x0204, U16(row), U16(col), U16(0), U16(text.Length), [0], Encoding.Latin1.GetBytes(text));

    public static byte[][] XlsLabels(int rows, int cols, string prefix) =>
        (from r in Enumerable.Range(0, rows)
         from c in Enumerable.Range(0, cols)
         select XlsLabel(r, c, $"{prefix}{r + 1}{(char)('a' + c)}")).ToArray();

    // ── xlsb ────────────────────────────────────────────────────────────────

    public static byte[] Record12(int id, params byte[][] data)
    {
        byte[] body = data.SelectMany(d => d).ToArray();
        var head = new List<byte>();
        if (id < 0x80) head.Add((byte)id);
        else { head.Add((byte)((id & 0x7F) | 0x80)); head.Add((byte)(id >> 7)); }
        int len = body.Length;
        do { head.Add((byte)((len & 0x7F) | (len > 0x7F ? 0x80 : 0))); len >>= 7; } while (len > 0);
        return [.. head, .. body];
    }

    public static byte[] Wide(string text) => [.. U32(text.Length), .. Encoding.Unicode.GetBytes(text)];

    public static byte[] Xlsb((string Name, byte[][] Records)[] sheets, params (string Name, byte[] Data)[] parts)
    {
        var all = new List<(string, byte[])>
        {
            ("xl/workbook.bin", sheets.SelectMany((s, i) =>
                Record12(0x009C, U32(0), U32(i + 1), Wide($"rId{i + 1}"), Wide(s.Name))).ToArray()),
            ("xl/_rels/workbook.bin.rels", Utf8(Rels(sheets.Select((_, i) =>
                ($"rId{i + 1}", "worksheet", $"worksheets/sheet{i + 1}.bin", false)).ToArray()))),
        };
        for (int i = 0; i < sheets.Length; i++)
            all.Add(($"xl/worksheets/sheet{i + 1}.bin", sheets[i].Records.SelectMany(r => r).ToArray()));
        all.AddRange(parts);
        return Zip(all.ToArray());
    }

    public static byte[][] XlsbCells(int rows, int cols, string prefix)
    {
        var records = new List<byte[]>();
        for (int r = 0; r < rows; r++)
        {
            records.Add(Record12(0x0000, U32(r), new byte[13]));
            for (int c = 0; c < cols; c++)
                records.Add(Record12(0x0006, U32(c), U32(0), Wide($"{prefix}{r + 1}{(char)('a' + c)}")));
        }
        return records.ToArray();
    }

    // ── ods ─────────────────────────────────────────────────────────────────

    public static byte[] Ods((string Name, string Body)[] tables, params (string Name, string Xml)[] parts)
    {
        string xml = "<office:document-content"
            + " xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\""
            + " xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\""
            + " xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\""
            + " xmlns:draw=\"urn:oasis:names:tc:opendocument:xmlns:drawing:1.0\""
            + " xmlns:calcext=\"urn:org:documentfoundation:names:experimental:calc:xmlns:calcext:1.0\""
            + " xmlns:dc=\"http://purl.org/dc/elements/1.1/\""
            + " xmlns:xlink=\"http://www.w3.org/1999/xlink\"><office:body><office:spreadsheet>"
            + string.Concat(tables.Select(t => $"<table:table table:name=\"{t.Name}\">{t.Body}</table:table>"))
            + "</office:spreadsheet></office:body></office:document-content>";
        return Zip([("content.xml", Utf8(xml)), .. parts.Select(p => (p.Name, Utf8(p.Xml)))]);
    }

    public static string OdsRows(int rows, int cols, string prefix) => string.Concat(
        Enumerable.Range(1, rows).Select(r => "<table:table-row>" + string.Concat(
            Enumerable.Range(0, cols).Select(c => OdsCell($"{prefix}{r}{(char)('a' + c)}"))) + "</table:table-row>"));

    public static string OdsCell(string text) =>
        $"<table:table-cell office:value-type=\"string\"><text:p>{text}</text:p></table:table-cell>";

    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
    public static byte[] U16(int v) => BitConverter.GetBytes((ushort)v);
    public static byte[] U32(int v) => BitConverter.GetBytes(v);
}
