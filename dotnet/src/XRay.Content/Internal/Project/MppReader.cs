// Derived from OfficeIMO.Project (MIT, Copyright (c) 2022 Evotec): Native/ProjectNativeCodec*.cs,
// Native/ProjectNativeProfile.cs and Native/ProjectNativeNotes.cs. Changed: reading only, into ProjectPlan; the
// checks that only an editor needs are gone (project GUID, calendars, a producer's version number), and a damaged
// row is left out instead of failing the file. See README.md.

using System.Text;
using XRay.Content.Core;
using XRay.Content.Internal.Cfb;
using XRay.Content.Internal.Rtf;

namespace XRay.Content.Internal.Project;

/// <summary>
/// Reads a plan of Microsoft Project (.mpp, .mpt). Project 98, 2000-2003, 2007 and 2010 to today write four variants
/// of one layout; the file's own field maps say where each value is.
/// </summary>
internal static class MppReader
{
    /// <summary>The variants, newest first: a file saved for an older version can have the headers of both.</summary>
    private static readonly int[] Versions = [14, 12, 9, 8];

    private static string Suffix(int version) => version == 8 ? "" : version.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Root(int version) => "   1" + Suffix(version);

    /// <summary>Which variant a compound file is, or null when it is no plan.</summary>
    public static int? Version(CompoundFile file)
    {
        foreach (int version in Versions)
            if (file.Exists("Props" + Suffix(version)) && file.Exists(Root(version) + "/Props")) return version;
        return null;
    }

    public static ProjectPlan Read(ReadOnlySpan<byte> content)
    {
        var file = CompoundFile.Open(content);
        int version = Version(file) ?? throw new InvalidDataException("The compound file has no Microsoft Project plan");
        string root = Root(version);
        var plan = new ProjectPlan { Format = "MPP" + version };

        var header = MppProperties.Read(file.TryReadStream("Props" + Suffix(version)) ?? []);
        // A plan with a password for opening it is encrypted, and 0x35400004 checks that password. One that only asks for a
        // password before saving is not; new versions set both bits for it, so the bits alone do not tell.
        if (header.TryGetValue(0x35400000, out var protection) && protection.Length > 0 && (protection.Span[0] & 1) != 0
            && header.TryGetValue(0x35400004, out var check) && check.Span.ContainsAnyExcept((byte)0))
            throw new DocumentPasswordRequiredException("The Project plan is protected with a password");
        if (header.TryGetValue(0x35400010, out var producer)) plan.Producer = NullIfEmpty(producer.Text());

        var properties = MppProperties.Read(file.TryReadStream(root + "/Props") ?? [], legacyExternal: version == 8);
        ReadSettings(plan, properties);
        ReadSummary(plan, file.TryReadStream("\u0005SummaryInformation"), document: false);
        ReadSummary(plan, file.TryReadStream("\u0005DocumentSummaryInformation"), document: true);

        // Without its tasks a plan is nothing. The other tables only add to them.
        var tasks = Table(file, root, properties, version, "Task", 0x14)
            ?? throw new InvalidDataException("The Project file has no task table");
        ReadTasks(plan, tasks);
        Try(plan, "resources", () => ReadResources(plan, Table(file, root, properties, version, "Rsc", 0x15)));
        Try(plan, "assignments", () => ReadAssignments(plan, Table(file, root, properties, version, "Assn", 0x17)));
        Try(plan, "task links", () => ReadLinks(plan, Table(file, root, properties, version, "Cons", 0x18)));
        return plan;
    }

    private static void Try(ProjectPlan plan, string what, Action read)
    {
        try { read(); }
        catch (InvalidDataException) { plan.Problem($"The plan's {what} are damaged and could not all be read"); }
    }

    private static MppTable? Table(CompoundFile file, string root, Dictionary<uint, MppValue> properties, int version, string name, uint id)
    {
        string table = "TBknd" + name;
        if (version == 8)
            return properties.TryGetValue(0x02000000 | (id - 0x13), out var descriptor) ? new MppTable(file, root, table, descriptor) : null;
        if (!properties.TryGetValue(0x03000000 | id, out var map)) return null;
        return new MppTable(file, root, table, map, properties.TryGetValue(0x00020000 | id, out var extended) ? extended : null, version);
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static void ReadSettings(ProjectPlan plan, Dictionary<uint, MppValue> values)
    {
        MppValue? Get(uint id, int length) => values.TryGetValue(id, out var value) && value.Length >= length ? value : null;
        plan.Name = NullIfEmpty(Get(0x02400008, 2)?.Text());
        plan.Start = Get(0x02400002, 4)?.Date();
        plan.Finish = Get(0x02400003, 4)?.Date();
        plan.StatusDate = Get(0x0240003E, 4)?.Date();
        plan.CalendarName = NullIfEmpty(Get(0x0240000E, 2)?.Text());
        plan.CurrencySymbol = NullIfEmpty(Get(0x02400010, 2)?.Text());
        plan.SetWorkingTime(Get(0x0240001D, 4)?.Int32(), Get(0x0240001E, 4)?.Int32(), Get(0x0240138F, 2)?.UInt16());
    }

    private static void ReadTasks(ProjectPlan plan, MppTable table)
    {
        var seen = new HashSet<int>();
        foreach (var record in table.Records)
        {
            Cancel.ThrowIfRequested();
            if (record.Integer(0x0B400056) is not (>= 0 and var uid)) continue;
            record.Uid = uid;
            var task = new PlanTask
            {
                Uid = uid,
                Id = record.Integer(0x0B400017),
                Name = record.Text(0x0B40000E),
                Wbs = record.Text(0x0B400010),
                Contact = record.Text(0x0B400070),
                Level = Math.Clamp(record.Integer(0x0B4000F9) ?? (uid == 0 ? 0 : 1), 0, 1000),
                Summary = record.Boolean(0x0B40005C) == true,
                Milestone = record.Boolean(0x0B400018) == true,
                Active = record.Boolean(0x0B4004FF) != false,
                Start = record.Date(0x0B400023),
                Finish = record.Date(0x0B400024),
                Deadline = record.Date(0x0B4001B5),
                Duration = Duration(record, 0x0B40001D, 0x0B4000B5),
                PercentComplete = record.Integer(0x0B400020) is >= 0 and <= 100 and var percent ? percent : null,
            };
            if (record.Boolean(0x0B400500) == true)
            {
                // Scheduled by hand: the first set holds what automatic scheduling would give, this one what Project shows.
                task.Start = record.Date(0x0B400503) ?? task.Start;
                task.Finish = record.Date(0x0B400504) ?? task.Finish;
                task.Duration = Duration(record, 0x0B400508, 0x0B4000B5) ?? task.Duration;
            }
            // A row the plan leaves blank has a record with a number and nothing else.
            if (task is { Name: null, Start: null, Finish: null, Duration: null }) continue;
            if (!seen.Add(uid)) continue;
            if (record.Boolean(0x0B4000C7) != false || table.IsLegacy8) task.Notes = Notes(plan, record.Value(0x0B40000F));
            plan.Tasks.Add(task);
        }
        // OrderBy is stable, so rows without a number keep the file's order, after the others.
        plan.Tasks = plan.Tasks.OrderBy(t => t.Id ?? int.MaxValue).ToList();
        if (table.Unreadable > 0) plan.Problem($"The file is damaged: {table.Unreadable} of the values of its tasks could not be read");
        plan.NumberOutline();
    }

    private static PlanDuration? Duration(MppRecord record, uint id, uint format) =>
        record.Integer(id) is { } tenths ? PlanDuration.FromFormat(tenths / 10m, record.Integer(format)) : null;

    private static void ReadResources(ProjectPlan plan, MppTable? table)
    {
        if (table is null) return;
        var seen = new HashSet<int>();
        foreach (var record in table.Records)
        {
            Cancel.ThrowIfRequested();
            if (record.Integer(0x0C40001B) is not (>= 0 and var uid)) continue;
            record.Uid = uid;
            var resource = new PlanResource
            {
                Uid = uid,
                Id = record.Integer(0x0C400000),
                Name = record.Text(0x0C400001),
                Initials = record.Text(0x0C400002),
                Group = record.Text(0x0C400003),
                Email = record.Text(0x0C400023),
                MaterialLabel = record.Text(0x0C40012B),
                // Project 98 knows people and equipment only.
                Type = table.IsLegacy8 || record.Boolean(0x0C40012A) == true && record.Boolean(0x0C4002DF) != true ? PlanResourceType.Work
                    : record.Boolean(0x0C4002DF) == true ? PlanResourceType.Cost : PlanResourceType.Material,
            };
            if (!seen.Add(uid)) continue;
            if (record.Boolean(0x0C400054) != false) resource.Notes = Notes(plan, record.Value(0x0C400014));
            plan.Resources.Add(resource);
        }
        plan.Resources = plan.Resources.OrderBy(r => r.Id ?? int.MaxValue).ToList();
    }

    private static void ReadAssignments(ProjectPlan plan, MppTable? table)
    {
        if (table is null) return;
        foreach (var record in table.Records)
        {
            Cancel.ThrowIfRequested();
            if (record.Integer(0x0F400000) is not (>= 0 and var uid)) continue;
            record.Uid = uid;
            var assignment = new PlanAssignment
            {
                TaskUid = record.Integer(0x0F400001) ?? -1,
                ResourceUid = record.Integer(0x0F400002) ?? -1,
                Units = record.Number(0x0F400007) / 10000m,
            };
            if (!table.IsLegacy8 && record.Boolean(0x0F400046) != false) assignment.Notes = Notes(plan, record.Value(0x0F400047));
            plan.Assignments.Add(assignment);
        }
        plan.Bind();
    }

    private static void ReadLinks(ProjectPlan plan, MppTable? table)
    {
        if (table is null) return;
        var byUid = plan.TasksByUid();
        foreach (var record in table.Records)
        {
            Cancel.ThrowIfRequested();
            if (record.Integer(0x0E400000) is not >= 0) continue;
            int predecessor = record.Integer(0x0E400002) ?? -1;
            if (!byUid.TryGetValue(record.Integer(0x0E400005) ?? -1, out var successor)) continue;
            var link = new PlanLink
            {
                PredecessorUid = predecessor,
                Predecessor = byUid.GetValueOrDefault(predecessor),
                Type = record.Integer(0x0E400007) is >= 0 and <= 3 and var type ? (PlanLinkType)type : PlanLinkType.FinishToStart,
            };
            int format = record.Integer(0x0E40000A) ?? 7;
            if (format is 19 or 20 or 51 or 52) link.LagPercent = record.Integer(0x0E400009);
            else link.Lag = Duration(record, 0x0E400009, 0x0E40000A);
            successor.Links.Add(link);
        }
    }

    /// <summary>Notes are RTF in every version, with zeros after the end.</summary>
    private static string? Notes(ProjectPlan plan, MppValue? value)
    {
        if (value is not { Length: > 5 } source) return null;
        var bytes = source.Span.TrimEnd((byte)0);
        if (!bytes.StartsWith("{\\rtf"u8)) return null;
        try { return RtfPlainText.Read(bytes)?.Replace("\0", ""); }
        catch (Exception e) when (Cancel.NotCancelling && e is not SecurityException)
        {
            plan.Problem("The formatted text of a note is damaged and could not be read");
            return null;
        }
    }

    /// <summary>The document properties, which are ordinary OLE property sets.</summary>
    private static void ReadSummary(ProjectPlan plan, byte[]? stream, bool document)
    {
        if (stream is null || stream.Length < 56) return;
        var bytes = new MppValue(stream);
        int set = bytes.Int32(44);
        if (set < 48 || set > stream.Length - 8) return;
        int count = Math.Min(bytes.Int32(set + 4), (stream.Length - set - 8) / 8);
        MppValue? At(uint id)
        {
            for (int i = 0; i < count; i++)
                if (bytes.UInt32(set + 8 + i * 8) == id)
                    return bytes.Clip(unchecked(set + bytes.Int32(set + 12 + i * 8)), stream.Length);
            return null;
        }
        var encoding = Encodings.ForWindowsCodepage(At(1) is { Length: >= 6 } page && page.Int32() == 2 ? page.UInt16(4) : 1252u);
        string? Text(uint id)
        {
            if (At(id) is not { Length: >= 8 } value) return null;
            int length = value.Int32(4);
            if (length <= 0) return null;
            return value.Int32() switch
            {
                30 when length <= value.Length - 8 => NullIfEmpty(encoding.GetString(value.Slice(8, length).Span).Split('\0')[0]),
                31 when length <= (value.Length - 8) / 2 => NullIfEmpty(value.Slice(8, length * 2).Text()),
                _ => null,
            };
        }
        string? Time(uint id)
        {
            if (At(id) is not { Length: >= 12 } value || value.Int32() != 64) return null;
            long ticks = (long)(value.UInt32(4) | (ulong)value.UInt32(8) << 32);
            // Hundreds of nanoseconds since 1601. A small value is a length of time, and zero is no date.
            return ticks is > 100_000_000_000_000_000 and < 2_000_000_000_000_000_000
                ? DateTime.FromFileTimeUtc(ticks).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) : null;
        }
        if (document)
        {
            plan.Manager = Text(14);
            plan.Company = Text(15);
            return;
        }
        plan.Title = Text(2);
        plan.Subject = Text(3);
        plan.Author = Text(4);
        plan.Keywords = Text(5);
        plan.Comments = Text(6);
        plan.LastAuthor = Text(8);
        plan.Created = Time(12);
        plan.Modified = Time(13);
    }
}
