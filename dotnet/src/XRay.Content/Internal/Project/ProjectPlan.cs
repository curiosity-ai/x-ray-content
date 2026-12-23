// The model the three Project readers fill. Not derived from another project.

using System.Globalization;

namespace XRay.Content.Internal.Project;

/// <summary>A project plan as its file states it: dates are the plan's local wall-clock time, with no time zone.</summary>
internal sealed class ProjectPlan
{
    /// <summary>How the file is written: <c>MPP8</c>, <c>MPP9</c>, <c>MPP12</c>, <c>MPP14</c>, <c>MPX</c> or <c>MSPDI</c>.</summary>
    public string Format = "";

    public string? Name;
    public string? Title;
    public string? Subject;
    public string? Keywords;
    public string? Comments;
    public string? Manager;
    public string? Company;
    public string? Author;
    public string? LastAuthor;
    public string? Producer;
    public string? Created;
    public string? Modified;
    public string? CalendarName;
    public string? CurrencySymbol;
    public DateTime? Start;
    public DateTime? Finish;
    public DateTime? StatusDate;
    public int MinutesPerDay = 480;
    public int MinutesPerWeek = 2400;
    public int DaysPerMonth = 20;

    /// <summary>The tasks in the order of their rows. Rows the plan leaves blank are not among them.</summary>
    public List<PlanTask> Tasks = [];
    public List<PlanResource> Resources = [];
    public List<PlanAssignment> Assignments = [];

    /// <summary>What a damaged file did not give, one line each.</summary>
    public List<string> Problems = [];

    public void Problem(string message)
    {
        if (Problems.Count < 20 && !Problems.Contains(message)) Problems.Add(message);
    }

    /// <summary>The working minutes one unit of a duration stands for.</summary>
    public decimal MinutesPer(PlanUnit unit, bool elapsed) => unit switch
    {
        PlanUnit.Minute => 1,
        PlanUnit.Hour => 60,
        PlanUnit.Day => elapsed ? 1440 : MinutesPerDay,
        PlanUnit.Week => elapsed ? 10080 : MinutesPerWeek,
        _ => elapsed ? 43200 : (decimal)MinutesPerDay * DaysPerMonth,
    };

    /// <summary>Settings a damaged file can hold would divide by zero.</summary>
    public void SetWorkingTime(int? perDay, int? perWeek, int? daysPerMonth)
    {
        if (perDay is > 0 and <= 1440) MinutesPerDay = perDay.Value;
        if (perWeek is > 0 and <= 10080) MinutesPerWeek = perWeek.Value;
        if (daysPerMonth is > 0 and <= 31) DaysPerMonth = daysPerMonth.Value;
    }

    public Dictionary<int, PlanTask> TasksByUid()
    {
        var result = new Dictionary<int, PlanTask>(Tasks.Count);
        foreach (var task in Tasks) result.TryAdd(task.Uid, task);
        return result;
    }

    /// <summary>Connect the assignments with the tasks and resources they name.</summary>
    public void Bind()
    {
        var tasks = TasksByUid();
        var resources = new Dictionary<int, PlanResource>(Resources.Count);
        foreach (var resource in Resources) resources.TryAdd(resource.Uid, resource);
        foreach (var assignment in Assignments)
        {
            assignment.Resource = resources.GetValueOrDefault(assignment.ResourceUid);
            if (tasks.TryGetValue(assignment.TaskUid, out var task)) task.Assignments.Add(assignment);
        }
    }

    /// <summary>
    /// Give every task an outline number (1.2.3) where the file has no WBS code of its own: Project shows the outline
    /// number in that case. The row of the project itself, level zero, is 0.
    /// </summary>
    public void NumberOutline()
    {
        var counters = new List<int>();
        foreach (var task in Tasks)
        {
            int level = task.Level;
            if (level <= 0) { task.Wbs ??= "0"; continue; }
            while (counters.Count < level) counters.Add(0);
            if (counters.Count > level) counters.RemoveRange(level, counters.Count - level);
            counters[level - 1]++;
            // A level that was skipped has no task to be numbered by.
            for (int i = 0; i < level - 1; i++) if (counters[i] == 0) counters[i] = 1;
            if (string.IsNullOrEmpty(task.Wbs)) task.Wbs = string.Join('.', counters);
        }
    }
}

internal enum PlanUnit { Minute, Hour, Day, Week, Month }

/// <summary>A length of time: its minutes, and the unit the plan shows it in.</summary>
internal readonly record struct PlanDuration(decimal Minutes, PlanUnit Unit, bool Elapsed, bool Estimated)
{
    /// <summary>
    /// The unit of one of Project's duration formats: 3 to 12 are minutes to months, the even ones elapsed; 32 more
    /// says the duration is an estimate. Another value is days, which is what Project shows by default.
    /// </summary>
    public static PlanDuration FromFormat(decimal minutes, int? format)
    {
        int value = format is 21 or null ? 7 : format == 53 ? 39 : format.Value;
        bool estimated = (value & 32) != 0;
        value &= ~32;
        if (value is < 3 or > 12) value = 7;
        return new PlanDuration(minutes, (PlanUnit)((value - 3) / 2), value % 2 == 0, estimated);
    }

    public string Text(ProjectPlan plan, bool brief = false)
    {
        decimal count = decimal.Round(Minutes / plan.MinutesPer(Unit, Elapsed), 2, MidpointRounding.AwayFromZero);
        string number = count.ToString("0.##", CultureInfo.InvariantCulture);
        string unit = Unit switch
        {
            PlanUnit.Minute => "min",
            PlanUnit.Hour => brief ? "h" : "hr",
            PlanUnit.Day => brief ? "d" : "day",
            PlanUnit.Week => brief ? "w" : "wk",
            _ => "mon",
        };
        if (Elapsed) unit = "e" + unit;
        if (brief) return number + unit;
        return number + " " + unit + (count is 1 or -1 ? "" : "s") + (Estimated ? "?" : "");
    }
}

internal enum PlanLinkType { FinishToFinish, FinishToStart, StartToFinish, StartToStart }

/// <summary>What a task waits for. A predecessor in another plan has its path and no task here.</summary>
internal sealed class PlanLink
{
    public int PredecessorUid;
    public PlanTask? Predecessor;
    public string? External;
    public PlanLinkType Type = PlanLinkType.FinishToStart;
    public PlanDuration? Lag;
    public decimal? LagPercent;
}

internal sealed class PlanTask
{
    public int Uid;
    public int? Id;
    public string? Name;
    public string? Wbs;
    public string? Notes;
    public string? Contact;
    public string? Subproject;
    /// <summary>1 for a task at the top; 0 for the row that stands for the whole project.</summary>
    public int Level = 1;
    public DateTime? Start;
    public DateTime? Finish;
    public PlanDuration? Duration;
    public int? PercentComplete;
    public bool Milestone;
    public bool Summary;
    public bool Active = true;
    public DateTime? Deadline;
    public List<PlanLink> Links = [];
    public List<PlanAssignment> Assignments = [];
}

internal enum PlanResourceType { Work, Material, Cost }

internal sealed class PlanResource
{
    public int Uid;
    public int? Id;
    public string? Name;
    public string? Initials;
    public string? Group;
    public string? Email;
    public string? MaterialLabel;
    public string? Notes;
    public PlanResourceType Type;
}

internal sealed class PlanAssignment
{
    public int TaskUid;
    public int ResourceUid;
    public PlanResource? Resource;
    /// <summary>1 is the whole resource; null when the file does not say.</summary>
    public decimal? Units;
    public string? Notes;
}
