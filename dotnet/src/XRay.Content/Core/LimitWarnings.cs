using System.Globalization;
using System.Text;
using XRay.Content.Types;

namespace XRay.Content.Core;

/// <summary>
/// What the limits left out of the document being extracted on this logical call chain.
/// </summary>
/// <remarks>
/// <para>
/// A limit is often reached far below anything that holds the document's warning list: in a content
/// stream parser, in the name tree of a PDF, while a part of an Office file inflates. Such code calls
/// <see cref="Note"/> or <see cref="NoteItem"/>, and <see cref="Extractor"/> turns the record into
/// <see cref="ProcessingWarning"/>s when the extraction ends. It is ambient for the reason
/// <see cref="Cancel"/> is, and it has a second merit here: a best-effort handler that absorbs the
/// exception a limit raised cannot absorb the record of it.
/// </para>
/// <para>
/// Each limit yields one warning per document, however often it was reached.
/// </para>
/// </remarks>
internal static class LimitWarnings
{
    /// <summary>Items one warning lists before the rest are only counted.</summary>
    private const int MaxNamed = 20;

    /// <summary>Items one warning tells apart, so that none is counted twice.</summary>
    private const int MaxRemembered = 10_000;

    /// <summary>Characters of an item's name that are shown. Names come from the file.</summary>
    private const int MaxNameLength = 200;

    private static readonly AsyncLocal<Scope?> Ambient = new();

    /// <summary>Start the record of one document. A nested extraction has one of its own.</summary>
    public static Scope Begin()
    {
        var scope = new Scope(Ambient.Value);
        Ambient.Value = scope;
        return scope;
    }

    /// <summary>Record that <paramref name="limit"/> was reached. Only the first message is kept.</summary>
    public static void Note(string limit, string source, string message) =>
        Ambient.Value?.Add(limit, source, message, null);

    /// <summary>
    /// Record one thing <paramref name="limit"/> left out. The warning reads
    /// "<paramref name="lead"/>: item, item and N more."
    /// </summary>
    public static void NoteItem(string limit, string source, string lead, string item) =>
        Ambient.Value?.Add(limit, source, lead, item);

    /// <summary>Record that a warning about <paramref name="limit"/> is in the document already.</summary>
    public static void MarkReached(string limit) => Ambient.Value?.Add(limit, "", null, null);

    /// <summary>
    /// Tell the document being extracted that limits cut <paramref name="child"/>, a document inside
    /// it. The child's own warnings have the details; a reader of the parent has to know to look.
    /// </summary>
    public static void NoteChild(string source, string path, ExtractedDocument child)
    {
        foreach (string limit in child.LimitsReached ?? [])
            NoteItem("inside:" + limit, source,
                $"The limit {limit} was reached inside, so not all of the content was extracted (each one's own warnings say more)", path);
    }

    internal sealed class Scope(Scope? outer) : IDisposable
    {
        private sealed class Entry
        {
            public required string Limit;
            public required string Source;
            public string? Message;
            public List<string>? Items;
            public HashSet<string>? Seen;
            public long Count;
        }

        private readonly List<Entry> _entries = new();

        public void Add(string limit, string source, string? message, string? item)
        {
            // Pages and layers are read in parallel, all into the one document.
            lock (_entries)
            {
                var entry = _entries.Find(e => e.Limit == limit);
                if (entry is null)
                    _entries.Add(entry = new Entry { Limit = limit, Source = source, Message = message });
                if (item is null) return;
                // The same thing can be met twice, by two passes over a page. A hostile file can name
                // any number of things, so past a point they are counted without being remembered.
                entry.Seen ??= new HashSet<string>(StringComparer.Ordinal);
                if (entry.Seen.Count < MaxRemembered ? !entry.Seen.Add(item) : entry.Seen.Contains(item)) return;
                entry.Count++;
                entry.Items ??= new List<string>();
                if (entry.Items.Count < MaxNamed) entry.Items.Add(item);
            }
        }

        /// <summary>Move the record into <paramref name="document"/>.</summary>
        public void MoveTo(ExtractedDocument document)
        {
            MoveTo(document.ProcessingWarnings, out var limits);
            if (limits.Count > 0) document.LimitsReached = limits;
        }

        public void MoveTo(List<ProcessingWarning> warnings, out List<string> limits)
        {
            limits = new List<string>();
            lock (_entries)
            {
                foreach (var entry in _entries)
                {
                    string limit = entry.Limit.StartsWith("inside:", StringComparison.Ordinal)
                        ? entry.Limit["inside:".Length..] : entry.Limit;
                    if (!limits.Contains(limit)) limits.Add(limit);
                    if (entry.Message is { } message)
                        warnings.Add(new ProcessingWarning { Source = entry.Source, Message = Describe(message, entry) });
                }
                _entries.Clear();
            }
        }

        private static string Describe(string message, Entry entry)
        {
            if (entry.Items is not { Count: > 0 } items) return message;
            var text = new StringBuilder(message).Append(": ").AppendJoin(", ", items.Select(Shorten));
            if (entry.Count > items.Count)
                text.Append(" and ").Append(Number(entry.Count - items.Count)).Append(" more");
            return text.Append('.').ToString();
        }

        private static string Shorten(string name)
        {
            if (name.Length <= MaxNameLength) return name;
            int end = char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
            return name[..end] + "...";
        }

        public void Dispose() => Ambient.Value = outer;
    }

    public static string Number(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
}
