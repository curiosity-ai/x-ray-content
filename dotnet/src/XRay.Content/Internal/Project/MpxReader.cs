// Derived from OfficeIMO.Project (MIT, Copyright (c) 2022 Evotec): Mpx/ProjectMpxRecords.cs, ProjectMpxCodec*.cs,
// ProjectMpxFields.cs and ProjectMpxValues.cs. Changed: reading only, into ProjectPlan; a value that cannot be read is
// left out instead of failing the file, and records may stand in any order. See README.md.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using XRay.Content.Core;

namespace XRay.Content.Internal.Project;

/// <summary>
/// Reads the Microsoft Project Exchange format (.mpx), a text file with one numbered record per line. How numbers,
/// dates and units are written is stated in the file, partly by the language of its field names.
/// </summary>
internal static partial class MpxReader
{
    public static bool IsMpx(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 5 && bytes.StartsWith("MPX"u8) && bytes[3] is > 32 and < 127 and not (byte)'"' && !char.IsAsciiLetterOrDigit((char)bytes[3])
        && bytes[4] is >= 32 or (byte)'\t';

    public static ProjectPlan Read(ReadOnlySpan<byte> content)
    {
        if (!IsMpx(content)) throw new InvalidDataException("The MPX file does not start with its creation record");
        char separator = (char)content[3];
        int end = content.IndexOfAny((byte)'\r', (byte)'\n');
        var first = Split(Encoding.ASCII.GetString(end < 0 ? content : content[..end]), separator, 1).FirstOrDefault() ?? [];
        var encoding = Encodings.ForWindowsCodepage(Get(first, 3).ToUpperInvariant() switch
        {
            "437" => 437, "850" => 850, "MAC" => 10000, _ => 1252,
        });
        var plan = new ProjectPlan { Format = "MPX", Producer = Has(first, 1) ? first[1] : null };
        var reader = new Records(plan, separator);
        var records = Split(encoding.GetString(content), separator, int.MaxValue).ToList();
        reader.Read(records);
        if (reader.Unreadable > 0) plan.Problem($"{reader.Unreadable} of the values of the file could not be read");
        return plan;
    }

    private static string Get(string[] record, int index) => index < record.Length ? record[index] : "";
    private static bool Has(string[] record, int index) => Get(record, index) is { Length: > 0 } value && !value.Equals("NA", StringComparison.OrdinalIgnoreCase);

    /// <summary>The fields of each line. A field in quotation marks can hold the separator, and a doubled mark is one.</summary>
    private static IEnumerable<string[]> Split(string text, char separator, int maximum)
    {
        int at = 0, produced = 0;
        while (at < text.Length && produced < maximum)
        {
            Cancel.ThrowIfRequested();
            int end = text.AsSpan(at).IndexOfAny('\r', '\n');
            end = end < 0 ? text.Length : at + end;
            if (end > at)
            {
                yield return Fields(text.AsSpan(at, end - at), separator);
                produced++;
            }
            at = end + 1;
        }
    }

    private static string[] Fields(ReadOnlySpan<char> line, char separator)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        bool quoted = false, wasQuoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < line.Length && line[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == separator) Finish();
            else if (c == '"' && field.ToString().AsSpan().Trim().Length == 0) { field.Clear(); quoted = wasQuoted = true; }
            else field.Append(c);
        }
        Finish();
        return fields.ToArray();

        void Finish()
        {
            fields.Add(wasQuoted ? field.ToString() : field.ToString().Trim(' ', '\t'));
            field.Clear();
            wasQuoted = false;
        }
    }

    // The numbers of the fields used here; the exchange format's specification lists them all.
    private const int TaskName = 1, TaskWbs = 2, TaskLevel = 3, TaskNotes = 14, TaskContact = 15, TaskDuration = 40, TaskPercent = 44,
        TaskStart = 50, TaskFinish = 51, TaskPredecessors = 70, TaskSuccessors = 71, TaskUidPredecessors = 74, TaskUidSuccessors = 75,
        TaskMilestone = 81, TaskId = 90, TaskUid = 98, TaskSummary = 120;
    private const int ResourceName = 1, ResourceInitials = 2, ResourceGroup = 3, ResourceNotes = 10, ResourceEmail = 11, ResourceId = 40, ResourceUid = 49;

    private static readonly Dictionary<string, int> TaskNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Name"] = TaskName, ["WBS"] = TaskWbs, ["Outline Level"] = TaskLevel, ["Notes"] = TaskNotes, ["Contact"] = TaskContact,
        ["Duration"] = TaskDuration, ["% Complete"] = TaskPercent, ["Start"] = TaskStart, ["Finish"] = TaskFinish,
        ["Predecessors"] = TaskPredecessors, ["Successors"] = TaskSuccessors, ["Unique ID Predecessors"] = TaskUidPredecessors,
        ["Unique ID Successors"] = TaskUidSuccessors, ["Milestone"] = TaskMilestone, ["ID"] = TaskId, ["Unique ID"] = TaskUid, ["Summary"] = TaskSummary,
    };
    private static readonly Dictionary<string, int> ResourceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Name"] = ResourceName, ["Initials"] = ResourceInitials, ["Group"] = ResourceGroup, ["Notes"] = ResourceNotes,
        ["Email Address"] = ResourceEmail, ["ID"] = ResourceId, ["Unique ID"] = ResourceUid,
    };

    private sealed class Records(ProjectPlan plan, char separator)
    {
        private readonly Values _values = new(plan);
        private readonly Dictionary<int, PlanTask> _tasksById = [], _tasksByUid = [];
        private readonly Dictionary<int, PlanResource> _resourcesById = [], _resourcesByUid = [];
        private readonly List<(PlanTask Task, string Text, bool Uids, bool Successors)> _links = [];
        private int[] _taskFields = [], _resourceFields = [];
        public int Unreadable;

        public void Read(List<string[]> records)
        {
            _values.ReadLanguage(records);
            PlanTask? task = null;
            PlanResource? resource = null;
            int row = 0;
            foreach (var r in records)
            {
                Cancel.Every(row++, 0xFF);
                if (!int.TryParse(r[0], NumberStyles.None, CultureInfo.InvariantCulture, out int kind)) continue;
                switch (kind)
                {
                    case 10:
                        if (Has(r, 1)) plan.CurrencySymbol = r[1];
                        if (Get(r, 5).Length == 1) _values.DecimalSeparator = r[5];
                        if (Get(r, 4).Length <= 1) _values.GroupSeparator = Get(r, 4);
                        break;
                    case 11:
                        if (Integer(Get(r, 1)) is >= 0 and <= 3 and var unit) _values.DefaultUnit = (PlanUnit)unit;
                        plan.SetWorkingTime((int?)(_values.Number(Get(r, 4)) * 60), (int?)(_values.Number(Get(r, 5)) * 60), null);
                        break;
                    case 12:
                        if (Integer(Get(r, 1)) is >= 0 and <= 2 and var order) _values.DateOrder = order;
                        if (Get(r, 4).Length == 1) _values.DateSeparator = r[4];
                        if (Get(r, 5).Length == 1) _values.TimeSeparator = r[5];
                        if (Has(r, 6)) _values.Am = r[6];
                        if (Has(r, 7)) _values.Pm = r[7];
                        break;
                    case 30:
                        if (Has(r, 1)) plan.Name = r[1];
                        if (Has(r, 2)) plan.Company = r[2];
                        if (Has(r, 3)) plan.Manager = r[3];
                        if (Has(r, 4)) plan.CalendarName = r[4];
                        plan.Start = Date(Get(r, 5));
                        plan.Finish = Date(Get(r, 6));
                        break;
                    case 40 when _resourceFields.Length == 0: _resourceFields = Named(r, ResourceNames); break;
                    case 41: _resourceFields = Numbered(r); break;
                    case 50: resource = ReadResource(r); break;
                    case 51 when resource is not null && Has(r, 1): resource.Notes = Lines(r[1]); break;
                    case 60 when _taskFields.Length == 0: _taskFields = Named(r, TaskNames); break;
                    case 61: _taskFields = Numbered(r); break;
                    case 70: task = ReadTask(r); break;
                    case 71 when task is not null && Has(r, 1): task.Notes = Lines(r[1]); break;
                    case 75 when task is not null: ReadAssignment(task, r); break;
                }
            }
            ResolveLinks();
            plan.Tasks = plan.Tasks.OrderBy(t => t.Id ?? int.MaxValue).ToList();
            plan.NumberOutline();
            plan.Bind();
        }

        private static int[] Numbered(string[] r) => r.Skip(1).Select(v => Integer(v) ?? -1).ToArray();
        private static int[] Named(string[] r, Dictionary<string, int> names) => r.Skip(1).Select(v => names.GetValueOrDefault(v, -1)).ToArray();

        /// <summary>A line break inside a note is written as the character 127.</summary>
        private static string Lines(string text) => text.Replace('\u007F', '\n').Trim();

        private DateTime? Date(string value) => Read(value, _values.Date);
        private PlanDuration? Duration(string value) => Read(value, _values.Duration);

        private T? Read<T>(string value, Func<string, T?> parse) where T : struct
        {
            if (value.Length == 0 || value.Equals("NA", StringComparison.OrdinalIgnoreCase)) return null;
            var result = parse(value);
            if (result is null) Unreadable++;
            return result;
        }

        private PlanTask? ReadTask(string[] r)
        {
            var task = new PlanTask { Uid = -1 };
            bool blank = true;
            for (int i = 0; i < _taskFields.Length && i + 1 < r.Length; i++)
            {
                if (!Has(r, i + 1)) continue;
                string value = r[i + 1];
                switch (_taskFields[i])
                {
                    case TaskId: task.Id = Integer(value); continue;
                    case TaskUid: task.Uid = Integer(value) ?? -1; continue;
                    case TaskLevel: task.Level = Math.Clamp(Integer(value) ?? 1, 0, 1000); continue;
                    case TaskName: task.Name = value; blank = false; break;
                    case TaskWbs: task.Wbs = value; break;
                    case TaskNotes: task.Notes = Lines(value); break;
                    case TaskContact: task.Contact = value; break;
                    case TaskDuration: task.Duration = Duration(value); blank &= task.Duration is null; break;
                    case TaskPercent: task.PercentComplete = Read(value, _values.Percent); break;
                    case TaskStart: task.Start = Date(value); blank &= task.Start is null; break;
                    case TaskFinish: task.Finish = Date(value); break;
                    case TaskMilestone: task.Milestone = _values.Flag(value); break;
                    case TaskSummary: task.Summary = _values.Flag(value); break;
                    case TaskPredecessors: _links.Add((task, value, false, false)); break;
                    case TaskUidPredecessors: _links.Add((task, value, true, false)); break;
                    case TaskSuccessors: _links.Add((task, value, false, true)); break;
                    case TaskUidSuccessors: _links.Add((task, value, true, true)); break;
                }
            }
            if (blank) return null;
            task.Id ??= plan.Tasks.Count + 1;
            if (task.Uid < 0) task.Uid = task.Id.Value;
            _tasksById.TryAdd(task.Id.Value, task);
            if (!_tasksByUid.TryAdd(task.Uid, task)) return null;
            plan.Tasks.Add(task);
            return task;
        }

        private PlanResource? ReadResource(string[] r)
        {
            var resource = new PlanResource { Uid = -1 };
            for (int i = 0; i < _resourceFields.Length && i + 1 < r.Length; i++)
            {
                if (!Has(r, i + 1)) continue;
                string value = r[i + 1];
                switch (_resourceFields[i])
                {
                    case ResourceId: resource.Id = Integer(value); break;
                    case ResourceUid: resource.Uid = Integer(value) ?? -1; break;
                    case ResourceName: resource.Name = value; break;
                    case ResourceInitials: resource.Initials = value; break;
                    case ResourceGroup: resource.Group = value; break;
                    case ResourceEmail: resource.Email = value; break;
                    case ResourceNotes: resource.Notes = Lines(value); break;
                }
            }
            resource.Id ??= plan.Resources.Count + 1;
            if (resource.Uid < 0) resource.Uid = resource.Id.Value;
            _resourcesById.TryAdd(resource.Id.Value, resource);
            if (!_resourcesByUid.TryAdd(resource.Uid, resource)) return null;
            plan.Resources.Add(resource);
            return resource;
        }

        private void ReadAssignment(PlanTask task, string[] r)
        {
            PlanResource? resource = null;
            if (Integer(Get(r, 13)) is { } uid) _resourcesByUid.TryGetValue(uid, out resource);
            if (resource is null && Integer(Get(r, 1)) is { } id) _resourcesById.TryGetValue(id, out resource);
            string units = Get(r, 2);
            plan.Assignments.Add(new PlanAssignment
            {
                TaskUid = task.Uid,
                ResourceUid = resource?.Uid ?? -1,
                Units = units.EndsWith('%') ? _values.Number(units[..^1]) / 100 : _values.Number(units),
            });
        }

        private void ResolveLinks()
        {
            var seen = new HashSet<(int, int)>();
            foreach (var (task, text, uids, successors) in _links)
            {
                Cancel.ThrowIfRequested();
                // Where the decimal sign is also the list separator, only a single number is not ambiguous.
                string[] parts = _values.DecimalSeparator == separator.ToString() ? [text] : text.Split(separator, StringSplitOptions.RemoveEmptyEntries);
                foreach (string part in parts)
                {
                    var match = LinkPattern().Match(part);
                    if (!match.Success) { Unreadable++; continue; }
                    if (Integer(match.Groups[1].Value) is not { } number || !(uids ? _tasksByUid : _tasksById).TryGetValue(number, out var other)) { Unreadable++; continue; }
                    var (predecessor, successor) = successors ? (task, other) : (other, task);
                    if (!seen.Add((predecessor.Uid, successor.Uid))) continue;
                    var link = new PlanLink { PredecessorUid = predecessor.Uid, Predecessor = predecessor, Type = _values.LinkType(match.Groups[2].Value) };
                    string lag = match.Groups[3].Value.Trim();
                    if (lag.EndsWith('%')) link.LagPercent = _values.Number(lag[..^1]);
                    else if (lag.Length > 0) link.Lag = Duration(lag);
                    successor.Links.Add(link);
                }
            }
        }
    }

    private static int? Integer(string value) =>
        int.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out int number) ? number : null;

    [GeneratedRegex(@"^\s*(\d+)\s*([A-Za-z]{2})?\s*([+-].*)?\s*$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"^\s*([+-]?[\d.,\s]*\d)\s*(\p{L}*)\.?\s*(\?)?\s*$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DurationPattern();

    /// <summary>Values as the file writes them. Neither this machine's settings nor today's date matter.</summary>
    private sealed class Values(ProjectPlan plan)
    {
        /// <summary>The words of one language: yes, the units from minutes to months, the mark of an elapsed one, and the link types FF, FS, SF and SS.</summary>
        private sealed record Language(string Yes, string[] Units, string Elapsed, bool ElapsedLast, string[] Links);

        private static readonly string[] EnglishLinks = ["FF", "FS", "SF", "SS"];
        private Language? _language;
        private string[]? _dayNames;
        public string DecimalSeparator = ".", GroupSeparator = ",", DateSeparator = "/", TimeSeparator = ":", Am = "AM", Pm = "PM";
        public int DateOrder;
        public PlanUnit DefaultUnit = PlanUnit.Day;

        /// <summary>
        /// The language follows from the names of two task fields. The record with their names comes with one that has
        /// their numbers, after dates that need the language, so it is looked up first.
        /// </summary>
        public void ReadLanguage(List<string[]> records)
        {
            string[]? names = records.Find(r => r[0] == "60"), numbers = records.Find(r => r[0] == "61");
            if (names is null || numbers is null) return;
            int name = Array.IndexOf(numbers, "1", 1), level = Array.IndexOf(numbers, "3", 1);
            if (name < 0 || level < 0) return;
            _language = (Get(names, name), Get(names, level)) switch
            {
                ("Name", "Gliederungsebene") => new("Ja", ["m", "h", "t", "w", "mon"], "f", false, ["EE", "EA", "AE", "AA"]),
                ("Nom", "Niveau hiérarchique") => new("Oui", ["m", "h", "j", "s", "ms"], "e", true, ["FF", "FD", "DF", "DD"]),
                ("Nome", "Livello Esterno") => new("Si", ["r", "o", "g", "s", "m"], "t", false, ["FF", "FI", "IF", "II"]),
                ("Nome", "Nível Externo") => new("Sim", ["m", "h", "d", "s", "mes"], "e", false, ["TT", "TI", "IT", "II"]),
                ("Nombre", "Nivel de Esquema") => new("Sí", ["m", "h", "d", "s", "ms"], "e", false, ["FF", "FC", "CF", "CC"]),
                _ => null,
            };
            if (_language?.Yes == "Ja") _dayNames = ["So", "Mo", "Di", "Mi", "Do", "Fr", "Sa"];
        }

        // One producer writes the Spanish word with a soft hyphen after it.
        public bool Flag(string value) => value.Trim('\u00AD') is var word
            && (word is "1" || word.Equals("Yes", StringComparison.OrdinalIgnoreCase) || word.Equals("True", StringComparison.OrdinalIgnoreCase)
                || _language is { } l && word.Equals(l.Yes, StringComparison.OrdinalIgnoreCase));

        public PlanLinkType LinkType(string value)
        {
            int index = _language is { } l ? Array.FindIndex(l.Links, t => t.Equals(value, StringComparison.OrdinalIgnoreCase)) : -1;
            if (index < 0) index = Array.FindIndex(EnglishLinks, t => t.Equals(value, StringComparison.OrdinalIgnoreCase));
            return index < 0 ? PlanLinkType.FinishToStart : (PlanLinkType)index;
        }

        public decimal? Number(string value)
        {
            if (value.Length == 0) return null;
            var format = (NumberFormatInfo)CultureInfo.InvariantCulture.NumberFormat.Clone();
            format.NumberDecimalSeparator = DecimalSeparator;
            format.NumberGroupSeparator = GroupSeparator.Length == 0 || GroupSeparator == DecimalSeparator ? "\u00A0" : GroupSeparator;
            return decimal.TryParse(value, NumberStyles.Number, format, out decimal number) && Math.Abs(number) < 1e15m ? number : null;
        }

        public int? Percent(string value) =>
            Number(value.TrimEnd('%')) is >= 0 and <= 100 and var number ? (int)decimal.Round(number, 0, MidpointRounding.AwayFromZero) : null;

        public PlanDuration? Duration(string value)
        {
            var match = DurationPattern().Match(value);
            if (!match.Success || Number(match.Groups[1].Value.Trim()) is not { } count) return null;
            string word = match.Groups[2].Value.ToLowerInvariant();
            var (unit, elapsed) = (DefaultUnit, false);
            if (word.Length > 0)
            {
                if (Unit(word, _language) is { } found) (unit, elapsed) = found;
                else if (Unit(word, null) is { } english) (unit, elapsed) = english;
                else return null;
            }
            return new PlanDuration(count * plan.MinutesPer(unit, elapsed), unit, elapsed, match.Groups[3].Success);
        }

        private static (PlanUnit, bool)? Unit(string word, Language? language)
        {
            if (Plain(word) is { } unit) return (unit, false);
            string mark = language?.Elapsed ?? "e";
            if (word.Length <= mark.Length) return null;
            if (language is { ElapsedLast: true })
                return word.EndsWith(mark, StringComparison.Ordinal) && Plain(word[..^mark.Length]) is { } last ? (last, true) : null;
            return word.StartsWith(mark, StringComparison.Ordinal) && Plain(word[mark.Length..]) is { } first ? (first, true) : null;

            PlanUnit? Plain(string text)
            {
                if (language is not null) return Array.IndexOf(language.Units, text) is >= 0 and var i ? (PlanUnit)i : null;
                return text switch
                {
                    "m" or "min" or "mins" or "minute" or "minutes" => PlanUnit.Minute,
                    "h" or "hr" or "hrs" or "hour" or "hours" => PlanUnit.Hour,
                    "d" or "dy" or "day" or "days" => PlanUnit.Day,
                    "w" or "wk" or "wks" or "week" or "weeks" => PlanUnit.Week,
                    "mo" or "mon" or "mons" or "mth" or "month" or "months" => PlanUnit.Month,
                    _ => null,
                };
            }
        }

        private static readonly string[] Times = ["", " H:m", " H:m:s", " h:m tt", " h:m:s tt", " h tt"];
        private string[]? _patterns;
        private DateTimeFormatInfo[]? _formats;

        public DateTime? Date(string value)
        {
            if (_patterns is null)
            {
                string[] numeric = DateOrder switch
                {
                    0 => ["M/d/yyyy", "M/d/yy"],
                    1 => ["d/M/yyyy", "d/M/yy"],
                    _ => ["yyyy/M/d", "yy/M/d"],
                };
                string[] dates = [.. numeric, "d MMMM yyyy", "d MMM yyyy", "d MMMM yy", "d MMM yy", "MMMM d yyyy", "MMM d yyyy", "MMM d, yyyy", "d-MMM-yyyy", "d-MMM-yy"];
                _patterns = [.. from date in dates from day in (string[])["", "ddd ", "dddd ", "ddd, "] from time in Times select day + date + time];
                _formats = _dayNames is null ? [Format(null)] : [Format(_dayNames), Format(null)];
            }
            foreach (var format in _formats!)
                if (DateTime.TryParseExact(value, _patterns, format, DateTimeStyles.AllowWhiteSpaces, out var result)) return result;
            return null;
        }

        private DateTimeFormatInfo Format(string[]? dayNames)
        {
            var format = (DateTimeFormatInfo)CultureInfo.InvariantCulture.DateTimeFormat.Clone();
            format.Calendar = new GregorianCalendar { TwoDigitYearMax = 2049 };
            format.DateSeparator = DateSeparator;
            format.TimeSeparator = TimeSeparator;
            format.AMDesignator = Am;
            format.PMDesignator = Pm;
            if (dayNames is not null) format.AbbreviatedDayNames = dayNames;
            return format;
        }
    }
}
