// Written for this package from Microsoft's published schema of the Project XML format.

using System.Globalization;
using System.Text;
using System.Xml;
using XRay.Content.Core;

namespace XRay.Content.Internal.Project;

/// <summary>
/// Reads Microsoft Project's XML format (MSPDI). The file is streamed: a large plan is hundreds of megabytes, most of
/// them hour-by-hour values that no part of the extraction needs.
/// </summary>
internal static class MspdiReader
{
    public const string Namespace = "http://schemas.microsoft.com/project";

    public static ProjectPlan Read(ReadOnlySpan<byte> content)
    {
        var plan = new ProjectPlan { Format = "MSPDI" };
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
        };
        try
        {
            using var stream = Cancel.Poll(new MemoryStream(content.ToArray(), writable: false));
            using var reader = XmlReader.Create(stream, settings);
            reader.MoveToContent();
            if (reader.LocalName != "Project" || !IsNamespace(reader.NamespaceURI))
                throw new InvalidDataException("The XML file is not a Microsoft Project plan");
            try { ReadProject(plan, reader); }
            catch (XmlException) when (plan.Tasks.Count > 0)
            {
                plan.Problem("The file is damaged; what follows the damage was not read");
            }
        }
        catch (XmlException e)
        {
            throw new InvalidDataException("The Project XML file is damaged: " + e.Message, e);
        }
        plan.NumberOutline();
        var byUid = plan.TasksByUid();
        foreach (var task in plan.Tasks)
            foreach (var link in task.Links)
                if (link.External is null) link.Predecessor = byUid.GetValueOrDefault(link.PredecessorUid);
        plan.Bind();
        return plan;
    }

    /// <summary>Project 2007 and later add a version to the namespace in some of their files.</summary>
    public static bool IsNamespace(string name) =>
        name.StartsWith(Namespace, StringComparison.OrdinalIgnoreCase) && (name.Length == Namespace.Length || name[Namespace.Length] == '/');

    /// <summary>Call <paramref name="child"/> for each child element. It reads the element or leaves it, and then it is skipped.</summary>
    private static void Children(XmlReader reader, Action<string> child)
    {
        if (reader.IsEmptyElement) { reader.Read(); return; }
        int depth = reader.Depth;
        reader.Read();
        while (!reader.EOF && reader.Depth > depth)
        {
            if (reader.NodeType != XmlNodeType.Element) { reader.Read(); continue; }
            var at = (IXmlLineInfo)reader;
            var before = (at.LineNumber, at.LinePosition);
            child(reader.LocalName);
            if (reader.NodeType == XmlNodeType.Element && before == (at.LineNumber, at.LinePosition)) reader.Skip();
        }
        if (reader.NodeType == XmlNodeType.EndElement) reader.Read();
    }

    /// <summary>The text of an element without child elements, and the reader after it.</summary>
    private static string Text(XmlReader reader)
    {
        if (reader.IsEmptyElement) { reader.Read(); return ""; }
        int depth = reader.Depth;
        var text = new StringBuilder();
        reader.Read();
        while (!reader.EOF && reader.Depth > depth)
        {
            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace) text.Append(reader.Value);
            if (reader.NodeType == XmlNodeType.Element) reader.Skip(); else reader.Read();
        }
        if (reader.NodeType == XmlNodeType.EndElement) reader.Read();
        return text.ToString();
    }

    private static string? Words(XmlReader reader) => Text(reader).Trim() is { Length: > 0 } text ? text : null;

    private static int? Integer(XmlReader reader) => decimal.TryParse(Text(reader), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal value)
        && Math.Abs(value) <= int.MaxValue ? (int)value : null;

    private static decimal? Number(XmlReader reader) =>
        decimal.TryParse(Text(reader), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal value) && Math.Abs(value) < 1e15m ? value : null;

    private static bool Flag(XmlReader reader) => Text(reader).Trim() is "1" or "true";

    /// <summary>Dates are the plan's own time. A producer that adds an offset still means the time it writes.</summary>
    private static DateTime? Date(XmlReader reader)
    {
        string text = Text(reader).Trim();
        if (text.Length > 19) text = text[..19];
        return DateTime.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            && date.Year > 1900 ? date : null;
    }

    /// <summary>The minutes of an XML duration such as <c>PT16H30M0S</c>. Project writes hours and less.</summary>
    private static decimal? Minutes(XmlReader reader)
    {
        try { return (decimal)XmlConvert.ToTimeSpan(Text(reader).Trim()).Ticks / TimeSpan.TicksPerMinute; }
        catch (Exception e) when (e is FormatException or OverflowException) { return null; }
    }

    private static void ReadProject(ProjectPlan plan, XmlReader reader)
    {
        int? perDay = null, perWeek = null, perMonth = null;
        Children(reader, name =>
        {
            switch (name)
            {
                case "Name": plan.Name = Words(reader); break;
                case "Title": plan.Title = Words(reader); break;
                case "Subject": plan.Subject = Words(reader); break;
                case "Company": plan.Company = Words(reader); break;
                case "Manager": plan.Manager = Words(reader); break;
                case "Author": plan.Author = Words(reader); break;
                case "CreationDate": plan.Created = Stamp(Date(reader)); break;
                case "LastSaved": plan.Modified = Stamp(Date(reader)); break;
                case "StartDate": plan.Start = Date(reader); break;
                case "FinishDate": plan.Finish = Date(reader); break;
                case "StatusDate": plan.StatusDate = Date(reader); break;
                case "CurrencySymbol": plan.CurrencySymbol = Words(reader); break;
                case "MinutesPerDay": perDay = Integer(reader); break;
                case "MinutesPerWeek": perWeek = Integer(reader); break;
                case "DaysPerMonth": perMonth = Integer(reader); break;
                case "Tasks": Children(reader, _ => ReadTask(plan, reader)); break;
                case "Resources": Children(reader, _ => ReadResource(plan, reader)); break;
                case "Assignments": Children(reader, _ => ReadAssignment(plan, reader)); break;
            }
        });
        plan.SetWorkingTime(perDay, perWeek, perMonth);
    }

    private static string? Stamp(DateTime? date) => date?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    private static void ReadTask(ProjectPlan plan, XmlReader reader)
    {
        Cancel.ThrowIfRequested();
        var task = new PlanTask { Uid = -1 };
        bool blank = false;
        decimal? minutes = null;
        int? format = null;
        Children(reader, name =>
        {
            switch (name)
            {
                case "UID": task.Uid = Integer(reader) ?? -1; break;
                case "ID": task.Id = Integer(reader); break;
                case "Name": task.Name = Words(reader); break;
                case "IsNull": blank = Flag(reader); break;
                case "WBS": task.Wbs = Words(reader); break;
                case "OutlineLevel": task.Level = Math.Clamp(Integer(reader) ?? 1, 0, 1000); break;
                case "Start": task.Start = Date(reader); break;
                case "Finish": task.Finish = Date(reader); break;
                case "Deadline": task.Deadline = Date(reader); break;
                case "Duration": minutes = Minutes(reader); break;
                case "DurationFormat": format = Integer(reader); break;
                case "PercentComplete": task.PercentComplete = Integer(reader); break;
                case "Milestone": task.Milestone = Flag(reader); break;
                case "Summary": task.Summary = Flag(reader); break;
                case "Active": task.Active = Flag(reader); break;
                case "Contact": task.Contact = Words(reader); break;
                case "Notes": task.Notes = Words(reader)?.ReplaceLineEndings("\n"); break;
                case "SubprojectName": task.Subproject = Words(reader); break;
                case "PredecessorLink": task.Links.Add(ReadLink(reader)); break;
            }
        });
        if (minutes is { } length) task.Duration = PlanDuration.FromFormat(length, format);
        if (blank || task is { Name: null, Start: null, Finish: null, Duration: null }) return;
        if (task.Uid < 0) task.Uid = task.Id ?? -1;
        plan.Tasks.Add(task);
    }

    private static PlanLink ReadLink(XmlReader reader)
    {
        var link = new PlanLink { PredecessorUid = -1 };
        decimal? lag = null;
        int? format = null;
        bool external = false;
        Children(reader, name =>
        {
            switch (name)
            {
                case "PredecessorUID": link.PredecessorUid = Integer(reader) ?? -1; break;
                case "Type": link.Type = Integer(reader) is >= 0 and <= 3 and var type ? (PlanLinkType)type : PlanLinkType.FinishToStart; break;
                case "CrossProject": external = Flag(reader); break;
                case "CrossProjectName": link.External = Words(reader); break;
                case "LinkLag": lag = Number(reader); break;
                case "LagFormat": format = Integer(reader); break;
            }
        });
        if (!external) link.External = null;
        // The lag is in tenths of a minute, or in percent of the predecessor's duration.
        if (format is 19 or 20 or 51 or 52) link.LagPercent = lag;
        else if (lag is { } tenths) link.Lag = PlanDuration.FromFormat(tenths / 10, format);
        return link;
    }

    private static void ReadResource(ProjectPlan plan, XmlReader reader)
    {
        Cancel.ThrowIfRequested();
        var resource = new PlanResource { Uid = -1 };
        bool blank = false, cost = false;
        Children(reader, name =>
        {
            switch (name)
            {
                case "UID": resource.Uid = Integer(reader) ?? -1; break;
                case "ID": resource.Id = Integer(reader); break;
                case "Name": resource.Name = Words(reader); break;
                case "Type": resource.Type = Integer(reader) switch { 0 => PlanResourceType.Material, 2 => PlanResourceType.Cost, _ => PlanResourceType.Work }; break;
                case "IsCostResource": cost = Flag(reader); break;
                case "IsNull": blank = Flag(reader); break;
                case "Initials": resource.Initials = Words(reader); break;
                case "Group": resource.Group = Words(reader); break;
                case "EmailAddress": resource.Email = Words(reader); break;
                case "MaterialLabel": resource.MaterialLabel = Words(reader); break;
                case "Notes": resource.Notes = Words(reader)?.ReplaceLineEndings("\n"); break;
            }
        });
        if (cost) resource.Type = PlanResourceType.Cost;
        if (!blank) plan.Resources.Add(resource);
    }

    private static void ReadAssignment(ProjectPlan plan, XmlReader reader)
    {
        Cancel.ThrowIfRequested();
        var assignment = new PlanAssignment { TaskUid = -1, ResourceUid = -1 };
        Children(reader, name =>
        {
            switch (name)
            {
                case "TaskUID": assignment.TaskUid = Integer(reader) ?? -1; break;
                case "ResourceUID": assignment.ResourceUid = Integer(reader) ?? -1; break;
                case "Units": assignment.Units = Number(reader); break;
                case "Notes": assignment.Notes = Words(reader)?.ReplaceLineEndings("\n"); break;
            }
        });
        plan.Assignments.Add(assignment);
    }
}
