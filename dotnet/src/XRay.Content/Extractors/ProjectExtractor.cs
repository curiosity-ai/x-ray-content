// Microsoft Project extractor. No Rust source: this format is an X-Ray addition beyond upstream xberg, which has no
// extractor for it. The readers are in Internal/Project; the native one derives from OfficeIMO.Project (MIT).

using System.Globalization;
using System.Text;
using System.Text.Json;
using XRay.Content.Core;
using XRay.Content.Internal.Project;
using XRay.Content.Types;

namespace XRay.Content.Extractors;

/// <summary>
/// Microsoft Project plans: <c>.mpp</c> and <c>.mpt</c> of Project 98 to today, <c>.mpx</c>, and Project XML (MSPDI).
/// </summary>
/// <remarks>
/// The title, a block with the plan's facts, the tasks as one table in outline order, the notes of the tasks, the
/// resources as a table and their notes. Dates are written <c>yyyy-MM-dd HH:mm</c> in the plan's own time.
/// Nothing is scheduled or calculated: a value the file does not state is left out.
/// </remarks>
public sealed class ProjectExtractor : IExtractor
{
    public IEnumerable<string> SupportedMimeTypes => [Mime.ProjectMimeType];

    public int Priority => 50;

    public InternalDocument Extract(ReadOnlySpan<byte> content, string mimeType, ExtractionConfig config)
    {
        var plan = Read(content);
        var budget = SecurityBudget.FromConfig(config);
        var builder = new InternalDocumentBuilder("project");
        string? title = plan.Title ?? NameWithoutExtension(plan.Name) ?? NameWithoutExtension(config.SourceName);
        if (title is not null) builder.PushTitle(title, null, null);

        // The row of the project itself repeats what the summary says.
        var project = plan.Tasks.Find(t => t.Level == 0);
        var tasks = plan.Tasks.Where(t => t.Level > 0).ToList();
        var start = plan.Start ?? project?.Start ?? tasks.Min(t => t.Start);
        var finish = plan.Finish ?? project?.Finish ?? tasks.Max(t => t.Finish);

        var facts = new List<(string, string)>();
        void Fact(string name, string? value) { if (!string.IsNullOrWhiteSpace(value)) facts.Add((name, value.Trim())); }
        Fact("Start", Date(start));
        Fact("Finish", Date(finish));
        Fact("Status date", Date(plan.StatusDate));
        Fact("Manager", plan.Manager);
        Fact("Company", plan.Company);
        Fact("Author", plan.Author);
        if (facts.Count > 0) builder.PushMetadataBlock(facts, null);
        Paragraphs(builder, plan.Comments ?? project?.Notes);

        if (tasks.Count > 0)
        {
            builder.PushHeading(2, "Tasks", null, null);
            Table(builder, budget, TaskRows(plan, tasks), "the task table");
        }
        TaskNotes(builder, tasks);

        var resources = plan.Resources.Where(r => r.Name is not null).ToList();
        if (resources.Count > 0)
        {
            builder.PushHeading(2, "Resources", null, null);
            Table(builder, budget, ResourceRows(resources), "the resource table");
        }
        if (resources.Exists(r => r.Notes is not null))
        {
            builder.PushHeading(2, "Resource notes", null, null);
            foreach (var resource in resources)
            {
                if (resource.Notes is null) continue;
                builder.PushHeading(3, resource.Name!, null, null);
                Paragraphs(builder, resource.Notes);
            }
        }

        var doc = builder.Build();
        budget.Cells.Report(doc.ProcessingWarnings, "project");
        foreach (string problem in plan.Problems)
            doc.ProcessingWarnings.Add(new ProcessingWarning { Source = "project", Message = problem });
        ContentLimit.Apply(doc, config.SecurityLimits);
        doc.MimeType = mimeType;
        doc.Metadata = BuildMetadata(plan, title, start, finish, tasks, resources.Count);
        return doc;
    }

    private static ProjectPlan Read(ReadOnlySpan<byte> content)
    {
        try
        {
            if (MpxReader.IsMpx(content)) return MpxReader.Read(content);
            return content.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0]) ? MppReader.Read(content) : MspdiReader.Read(content);
        }
        catch (Exception e) when (Cancel.NotCancelling && e is ArgumentException or IndexOutOfRangeException or OverflowException or FormatException)
        {
            throw new InvalidDataException("The Microsoft Project file is damaged: " + e.Message, e);
        }
    }

    private static string? NameWithoutExtension(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        // The name can be a Windows path, on whichever system this runs.
        string last = name.Trim().Split('/', '\\')[^1];
        string extension = Path.GetExtension(last);
        if (extension.ToLowerInvariant() is ".mpp" or ".mpt" or ".mpx" or ".xml") last = last[..^extension.Length];
        return last.Length == 0 ? null : last;
    }

    private static string? Date(DateTime? date) => date?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static void Table(InternalDocumentBuilder builder, SecurityBudget budget, List<List<string>> rows, string what)
    {
        rows = budget.Cells.Fit(rows, what);
        if (rows.Count > 0) builder.PushTableFromCells(rows, null, null);
    }

    private static void Paragraphs(InternalDocumentBuilder builder, string? text)
    {
        if (text is null) return;
        foreach (string line in text.ReplaceLineEndings("\n").Split('\n'))
            if (line.Trim() is { Length: > 0 } paragraph) builder.PushParagraph(paragraph, [], null, null);
    }

    private static List<List<string>> TaskRows(ProjectPlan plan, List<PlanTask> tasks)
    {
        var rows = new List<List<string>>(tasks.Count + 1)
        {
            new() { "ID", "WBS", "Task", "Start", "Finish", "Duration", "% Complete", "Predecessors", "Resources" },
        };
        foreach (var task in tasks)
        {
            Cancel.ThrowIfRequested();
            rows.Add(
            [
                task.Id?.ToString(CultureInfo.InvariantCulture) ?? "",
                task.Wbs ?? "",
                Name(task),
                Date(task.Start) ?? "",
                Date(task.Finish) ?? "",
                task.Duration?.Text(plan) ?? "",
                task.PercentComplete is { } percent ? percent.ToString(CultureInfo.InvariantCulture) + "%" : "",
                string.Join(", ", task.Links.Select(link => Predecessor(plan, link))),
                string.Join(", ", task.Assignments.Select(Resource).Where(r => r is not null)),
            ]);
        }
        return rows;
    }

    /// <summary>
    /// A dot per level under the first keeps the outline in every output format; spaces would not survive Markdown.
    /// </summary>
    private static string Name(PlanTask task)
    {
        var text = new StringBuilder();
        for (int i = 1; i < Math.Min(task.Level, 20); i++) text.Append("· ");
        text.Append(OneLine(task.Name));
        if (task.Milestone) text.Append(" (milestone)");
        if (!task.Active) text.Append(" (inactive)");
        return text.ToString().Trim();
    }

    private static string OneLine(string? text) => text is null ? "" : text.ReplaceLineEndings(" ").Trim();

    /// <summary>As Project writes it: the row, the type of link unless it is finish to start, and the lag: <c>3SS+2d</c>.</summary>
    private static string Predecessor(ProjectPlan plan, PlanLink link)
    {
        string name = link.External is { } external ? external
            : (link.Predecessor?.Id ?? link.Predecessor?.Uid ?? link.PredecessorUid).ToString(CultureInfo.InvariantCulture);
        string lag = link.LagPercent is { } percent and not 0 ? percent.ToString("+0.##;-0.##", CultureInfo.InvariantCulture) + "%"
            : link.Lag is { Minutes: not 0 } length ? (length.Minutes > 0 ? "+" : "") + length.Text(plan, brief: true) : "";
        string type = link.Type switch
        {
            PlanLinkType.FinishToFinish => "FF",
            PlanLinkType.StartToFinish => "SF",
            PlanLinkType.StartToStart => "SS",
            _ => lag.Length > 0 ? "FS" : "",
        };
        return name + type + lag;
    }

    private static string? Resource(PlanAssignment assignment)
    {
        if (assignment.Resource is not { Name: { } name } resource) return null;
        name = OneLine(name);
        if (assignment.Units is not { } units || units == 1 && resource.Type == PlanResourceType.Work || resource.Type == PlanResourceType.Cost) return name;
        return resource.Type == PlanResourceType.Material
            ? $"{name}[{units.ToString("0.##", CultureInfo.InvariantCulture)}{(resource.MaterialLabel is { } label ? " " + label : "")}]"
            : $"{name}[{(units * 100).ToString("0.##", CultureInfo.InvariantCulture)}%]";
    }

    private static void TaskNotes(InternalDocumentBuilder builder, List<PlanTask> tasks)
    {
        bool any = false;
        foreach (var task in tasks)
        {
            Cancel.ThrowIfRequested();
            var notes = task.Assignments.Where(a => a.Notes is not null).ToList();
            if (task.Notes is null && notes.Count == 0) continue;
            if (!any) builder.PushHeading(2, "Task notes", null, null);
            any = true;
            builder.PushHeading(3, $"{task.Wbs} {OneLine(task.Name)}".Trim(), null, null);
            Paragraphs(builder, task.Notes);
            foreach (var assignment in notes)
                Paragraphs(builder, assignment.Resource?.Name is { } name ? $"{OneLine(name)}: {assignment.Notes}" : assignment.Notes);
        }
    }

    private static List<List<string>> ResourceRows(List<PlanResource> resources)
    {
        var rows = new List<List<string>>(resources.Count + 1) { new() { "ID", "Name", "Type", "Initials", "Group", "E-mail" } };
        foreach (var resource in resources)
        {
            Cancel.ThrowIfRequested();
            string type = resource.Type.ToString();
            rows.Add(
            [
                resource.Id?.ToString(CultureInfo.InvariantCulture) ?? "",
                OneLine(resource.Name),
                resource.MaterialLabel is { } label && resource.Type == PlanResourceType.Material ? $"{type} ({label})" : type,
                OneLine(resource.Initials),
                OneLine(resource.Group),
                OneLine(resource.Email),
            ]);
        }
        return rows;
    }

    private static Metadata BuildMetadata(ProjectPlan plan, string? title, DateTime? start, DateTime? finish, List<PlanTask> tasks, int resources)
    {
        var additional = new Dictionary<string, JsonElement>();
        void Add(string key, object? value)
        {
            if (value is not null and not "") additional[key] = JsonSerializer.SerializeToElement(value, Json.Options);
        }
        Add("project_format", plan.Format);
        Add("project_name", plan.Name);
        Add("project_start", Stamp(start));
        Add("project_finish", Stamp(finish));
        Add("status_date", Stamp(plan.StatusDate));
        Add("manager", plan.Manager);
        Add("company", plan.Company);
        Add("calendar", plan.CalendarName);
        Add("producer", plan.Producer);
        Add("task_count", tasks.Count);
        Add("milestone_count", tasks.Count(t => t.Milestone));
        Add("resource_count", resources);
        Add("assignment_count", plan.Assignments.Count(a => a.Resource is not null));
        return new Metadata
        {
            Title = title,
            Subject = plan.Subject,
            Authors = plan.Author is null ? null : [plan.Author],
            CreatedBy = plan.Author,
            ModifiedBy = plan.LastAuthor,
            Keywords = plan.Keywords?.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            CreatedAt = plan.Created,
            ModifiedAt = plan.Modified,
            Additional = additional,
        };

        static string? Stamp(DateTime? date) => date?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
    }
}
