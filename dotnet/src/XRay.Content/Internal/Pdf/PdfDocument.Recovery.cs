// What the reader does where the cross-reference table or the page tree does not hold what the file
// does. Ports crates/xberg-native-pdf/src/document/objects.rs (scan_for_object,
// recover_from_object_streams) and document/pages.rs (scan_for_page_refs,
// page_with_inherited_attributes).
using XRay.Content.Core;

namespace XRay.Content.Internal.Pdf;

public sealed partial class PdfDocument
{
    private readonly HashSet<int> _markedFree = new();
    private Dictionary<int, (int Offset, int Gen)>? _headerOffsets;
    private bool _objectStreamsSwept;

    /// <summary>Where each <c>n g obj</c> header of the file starts, the last of a number standing. Read once, on the first need.</summary>
    private Dictionary<int, (int Offset, int Gen)> HeaderOffsets => _headerOffsets ??= ScanHeaders();

    private Dictionary<int, (int Offset, int Gen)> ScanHeaders()
    {
        var found = new Dictionary<int, (int, int)>();
        for (int i = 0; i + 3 <= _buf.Length; i++)
        {
            Cancel.Every(i, 0xFFFF);
            if (_buf[i] != (byte)'o' || !Match(i, "obj")) continue;
            int gen = NumberBefore(i, out int genStart);
            if (gen < 0 || genStart == 0 || !IsWhite(_buf[genStart - 1])) continue;
            int num = NumberBefore(genStart, out int numStart);
            if (num >= 0) found[num] = (numStart, gen);
        }
        return found;
    }

    /// <summary>The integer that ends before <paramref name="end"/>, white space allowed between; -1 when there is none.</summary>
    private int NumberBefore(int end, out int start)
    {
        int j = end - 1;
        for (int spaces = 0; j >= 0 && IsWhite(_buf[j]) && spaces < 16; spaces++) j--;
        int last = j;
        while (j >= 0 && last - j < 10 && _buf[j] is >= (byte)'0' and <= (byte)'9') j--;
        start = j + 1;
        long value = 0;
        for (int k = start; k <= last; k++) value = value * 10 + (_buf[k] - '0');
        return start <= last && value <= int.MaxValue ? (int)value : -1;
    }

    /// <summary>The object number of the <c>n g obj</c> header at <paramref name="offset"/>, or -1 when none stands there.</summary>
    private int HeaderNumberAt(int offset)
    {
        int p = offset;
        int num = NumberAt(ref p);
        if (num < 0 || NumberAt(ref p) < 0) return -1;
        SkipBlank(ref p);
        return Match(p, "obj") ? num : -1;
    }

    private int NumberAt(ref int p)
    {
        SkipBlank(ref p);
        int start = p;
        long value = 0;
        while (p < _buf.Length && p - start < 10 && _buf[p] is >= (byte)'0' and <= (byte)'9') value = value * 10 + (_buf[p++] - '0');
        return p > start && value <= int.MaxValue ? (int)value : -1;
    }

    private void SkipBlank(ref int p)
    {
        while (p < _buf.Length)
        {
            if (IsWhite(_buf[p])) p++;
            else if (_buf[p] == (byte)'%') while (p < _buf.Length && _buf[p] is not (10 or 13)) p++;
            else break;
        }
    }

    /// <summary>
    /// An object the table does not list, or lists as free: the file is searched for its header, and
    /// for one listed as free the object streams are searched too, since some producers mark the
    /// objects they compressed that way.
    /// </summary>
    private bool TryRecoverEntry(int num, out XrefEntry entry)
    {
        entry = default;
        if (HeaderOffsets.TryGetValue(num, out var at))
        {
            entry = _xref[num] = new XrefEntry { Offset = at.Offset, Gen = at.Gen };
            return true;
        }
        if (!_markedFree.Contains(num)) return false;
        SweepObjectStreams();
        return _xref.TryGetValue(num, out entry);
    }

    private void SweepObjectStreams()
    {
        if (_objectStreamsSwept) return;
        _objectStreamsSwept = true;
        foreach (var (num, at) in HeaderOffsets)
            if (!_xref.ContainsKey(num))
                _xref[num] = new XrefEntry { Offset = at.Offset, Gen = at.Gen };
        RegisterObjectStreams();
    }

    /// <summary>
    /// Whether an attribute a page may inherit has a value: a reference counts only when something
    /// other than null stands behind it.
    /// </summary>
    private bool IsResolvable(PdfObject? value)
    {
        if (value is null) return false;
        return value is not PdfRef || Resolve(value) is not (PdfNull or PdfRef);
    }

    /// <summary>
    /// The page objects the tree does not reach, in object order, those that carry <c>/Type /Page</c>
    /// before those that only look like pages. <paramref name="declared"/> bounds them when the tree
    /// holds pages of its own.
    /// </summary>
    private void CollectPagesOutsideTheTree(HashSet<PdfDict> reached, long declared)
    {
        bool fromTree = _pages!.Count > 0;
        SweepObjectStreams();
        var numbers = new List<int>(_xref.Keys);
        numbers.Sort();
        var untyped = new List<int>();
        foreach (int num in numbers)
        {
            Cancel.ThrowIfRequested();
            if (LoadObject(num, _xref[num].Gen) is not PdfDict dict || reached.Contains(dict)) continue;
            var type = dict.Get("Type");
            if (type.AsName() == "Page") { if (!Add(num, dict)) return; }
            else if (type is null or PdfNull && dict.Has("Parent") && !dict.Has("Subtype")
                && (dict.Has("MediaBox") || dict.Has("Contents") || dict.Has("Resources"))) untyped.Add(num);
        }
        foreach (int num in untyped)
            if (LoadObject(num, _xref[num].Gen) is PdfDict dict && !Add(num, dict)) return;

        bool Add(int num, PdfDict dict)
        {
            // A tree says how many pages there are; what is left over is an earlier revision's.
            if (fromTree && _pages!.Count >= declared) return false;
            if (_pages!.Count >= MaxPageCount)
            {
                LimitWarnings.Note("pdf_pages", "pdf", $"Only the first {LimitWarnings.Number(MaxPageCount)} pages were read.");
                return false;
            }
            _pages.Add(WithInheritedAttributes(dict));
            _pageRefs?.Add(new PdfRef(num, _xref[num].Gen));
            return true;
        }
    }

    private PdfDict WithInheritedAttributes(PdfDict page)
    {
        var merged = new PdfDict();
        foreach (var kv in page.Map) merged.Map[kv.Key] = kv.Value;
        var visited = new HashSet<PdfDict> { page };
        var parent = Resolve(page.Get("Parent")).AsDict();
        for (int depth = 0; depth < 100 && parent is not null && visited.Add(parent) && parent.Get("Type").AsName() is null or "Pages"; depth++)
        {
            foreach (var k in InheritableKeys)
                if (!IsResolvable(merged.Get(k)) && IsResolvable(parent!.Get(k))) merged.Map[k] = parent.Map[k];
            parent = Resolve(parent!.Get("Parent")).AsDict();
        }
        return merged;
    }
}
