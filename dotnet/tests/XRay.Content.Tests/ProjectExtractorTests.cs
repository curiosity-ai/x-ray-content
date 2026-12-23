using System.Diagnostics;
using System.Globalization;
using System.Text;
using XRay.Content.Core;
using XRay.Content.Extractors;
using XRay.Content.Internal.Project;
using XRay.Content.Types;
using Xunit;

namespace XRay.Content.Tests;

/// <summary>
/// Microsoft Project plans, an X-Ray addition with no upstream counterpart. The corpus tests read
/// <c>test_documents/project</c> and are skipped when it is absent.
/// </summary>
public sealed class ProjectExtractorTests
{
    private const string Plan = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Project xmlns="http://schemas.microsoft.com/project">
          <Name>bridge.xml</Name><Title>Bridge</Title><Manager>Mina</Manager><Company>Works</Company><Author>Ola</Author>
          <StartDate>2026-03-02T08:00:00</StartDate><FinishDate>2026-03-06T17:00:00</FinishDate>
          <MinutesPerDay>480</MinutesPerDay><MinutesPerWeek>2400</MinutesPerWeek><DaysPerMonth>20</DaysPerMonth>
          <Tasks>
            <Task><UID>0</UID><ID>0</ID><Name>bridge</Name><OutlineLevel>0</OutlineLevel></Task>
            <Task><UID>5</UID><ID>1</ID><Name>Survey | site</Name><WBS>1</WBS><OutlineLevel>1</OutlineLevel><Start>2026-03-02T08:00:00</Start>
              <Finish>2026-03-05T17:00:00</Finish><Duration>PT32H0M0S</Duration><DurationFormat>7</DurationFormat><PercentComplete>25</PercentComplete></Task>
            <Task><UID>6</UID><ID>2</ID><Name>Measure</Name><WBS>1.1</WBS><OutlineLevel>2</OutlineLevel><Start>2026-03-02T08:00:00</Start>
              <Finish>2026-03-03T17:00:00</Finish><Duration>PT16H0M0S</Duration><DurationFormat>39</DurationFormat><Notes>Bring the level.
        Ask for the key.</Notes></Task>
            <Task><UID>7</UID><ID>3</ID><IsNull>1</IsNull></Task>
            <Task><UID>8</UID><ID>4</ID><Name>Hand over</Name><WBS>2</WBS><OutlineLevel>1</OutlineLevel><Start>2026-03-06T17:00:00</Start><Milestone>1</Milestone>
              <Finish>2026-03-06T17:00:00</Finish><Duration>PT0H0M0S</Duration><DurationFormat>7</DurationFormat>
              <PredecessorLink><PredecessorUID>5</PredecessorUID><Type>1</Type></PredecessorLink>
              <PredecessorLink><PredecessorUID>6</PredecessorUID><Type>3</Type><LinkLag>9600</LinkLag><LagFormat>7</LagFormat></PredecessorLink></Task>
          </Tasks>
          <Resources><Resource><UID>0</UID><ID>0</ID></Resource>
            <Resource><UID>1</UID><ID>1</ID><Name>Anna</Name><Type>1</Type><Initials>A</Initials><EmailAddress>anna@example.com</EmailAddress></Resource>
            <Resource><UID>2</UID><ID>2</ID><Name>Sand</Name><Type>0</Type><MaterialLabel>t</MaterialLabel><Notes>Dry only.</Notes></Resource></Resources>
          <Assignments><Assignment><UID>1</UID><TaskUID>6</TaskUID><ResourceUID>1</ResourceUID><Units>0.5</Units></Assignment>
            <Assignment><UID>2</UID><TaskUID>6</TaskUID><ResourceUID>2</ResourceUID><Units>3</Units></Assignment>
            <Assignment><UID>3</UID><TaskUID>5</TaskUID><ResourceUID>-65535</ResourceUID><Units>1</Units></Assignment></Assignments>
        </Project>
        """;

    private const string Expected = """
        # Bridge

        **Start**: 2026-03-02 08:00

        **Finish**: 2026-03-06 17:00

        **Manager**: Mina

        **Company**: Works

        **Author**: Ola

        ## Tasks

        | ID | WBS | Task | Start | Finish | Duration | % Complete | Predecessors | Resources |
        | --- | --- | --- | --- | --- | --- | --- | --- | --- |
        | 1 | 1 | Survey \| site | 2026-03-02 08:00 | 2026-03-05 17:00 | 4 days | 25% |  |  |
        | 2 | 1.1 | · Measure | 2026-03-02 08:00 | 2026-03-03 17:00 | 2 days? |  |  | Anna[50%], Sand[3 t] |
        | 4 | 2 | Hand over (milestone) | 2026-03-06 17:00 | 2026-03-06 17:00 | 0 days |  | 1, 2SS+2d |  |

        ## Task notes

        ### 1.1 Measure

        Bring the level.

        Ask for the key.

        ## Resources

        | ID | Name | Type | Initials | Group | E-mail |
        | --- | --- | --- | --- | --- | --- |
        | 1 | Anna | Work | A |  | anna@example.com |
        | 2 | Sand | Material (t) |  |  |  |

        ## Resource notes

        ### Sand

        Dry only.

        """;

    private static readonly string Corpus = Path.Combine(CorpusRoot(), "project");

    /// <summary>A folder of the corpus, or null when it is not there.</summary>
    internal static string? CorpusFolder(string name) => Path.Combine(CorpusRoot(), name) is var folder && Directory.Exists(folder) ? folder : null;

    private static string CorpusRoot()
    {
        if (Environment.GetEnvironmentVariable("XRAY_TEST_DOCUMENTS") is { Length: > 0 } configured) return configured;
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (Directory.Exists(Path.Combine(folder.FullName, "test_documents"))) return Path.Combine(folder.FullName, "test_documents");
        return "test_documents";
    }

    private static ExtractionResult Run(byte[] bytes, string name, ExtractionConfig? config = null) =>
        new Extractor().Extract(ExtractInput.FromBytes(bytes, "application/octet-stream", name), config ?? new ExtractionConfig { OutputFormat = OutputFormat.Markdown });

    private static ExtractedDocument Extract(byte[] bytes, string name, ExtractionConfig? config = null)
    {
        var result = Run(bytes, name, config);
        Assert.Empty(result.Errors);
        return Assert.Single(result.Results);
    }

    [Fact]
    public void ProjectXmlGivesTheWholePlan()
    {
        var doc = Extract(Encoding.UTF8.GetBytes(Plan), "bridge.xml");

        Assert.Equal(Mime.ProjectMimeType, doc.MimeType);
        Assert.Equal(Expected.ReplaceLineEndings("\n"), doc.Content);
        Assert.Equal("Bridge", doc.Metadata.Title);
        Assert.Equal(["Ola"], doc.Metadata.Authors);
        Assert.Equal((3, 1, 2, 2), (Count("task_count"), Count("milestone_count"), Count("resource_count"), Count("assignment_count")));
        Assert.Equal("2026-03-02T08:00:00", doc.Metadata.Additional["project_start"].GetString());
        Assert.Equal(2, doc.Tables.Count);
        int Count(string key) => doc.Metadata.Additional[key].GetInt32();
    }

    [Fact]
    public void TheCultureDoesNotMatter()
    {
        // Made by hand, because the tests may run without culture data.
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NumberDecimalSeparator = culture.NumberFormat.PercentDecimalSeparator = ",";
        culture.NumberFormat.NegativeSign = "~";
        culture.DateTimeFormat.DateSeparator = ".";
        culture.DateTimeFormat.TimeSeparator = "h";
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            Assert.Equal(Expected.ReplaceLineEndings("\n"), Extract(Encoding.UTF8.GetBytes(Plan), "bridge.xml").Content);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void AnOffsetInADateIsNotAppliedToThisMachinesTimeZone()
    {
        var plan = MspdiReader.Read(Encoding.UTF8.GetBytes(Plan.Replace("2026-03-02T08:00:00</StartDate>", "2026-03-02T08:00:00+09:00</StartDate>", StringComparison.Ordinal)));
        Assert.Equal(new DateTime(2026, 3, 2, 8, 0, 0), plan.Start);
    }

    [Fact]
    public void ProjectXmlOnOneLineReadsTheSame()
    {
        string line = string.Concat(Plan.Split('\n').Select(l => l.Trim()));
        Assert.Equal([5, 6, 8], MspdiReader.Read(Encoding.UTF8.GetBytes(line)).Tasks.Where(t => t.Level > 0).Select(t => t.Uid));
    }

    [Theory]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup/></Project>")]
    [InlineData("<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><ItemGroup/></Project>")]
    [InlineData("<notes xmlns:p=\"http://schemas.microsoft.com/project\"><p:Project/></notes>")]
    [InlineData("<Report xmlns=\"http://schemas.microsoft.com/project\"/>")]
    public void OtherXmlStaysXml(string xml) =>
        Assert.Equal("application/xml", Mime.DetectMimeTypeFromBytes(Encoding.UTF8.GetBytes(xml)));

    [Fact]
    public void AnExchangeFileIsRead()
    {
        const string mpx = "MPX,Microsoft Project for Windows,4.0,ANSI\r\n"
            + "11,1,0,1,8,40,10,15,0,1\r\n12,1,1,480,-,:,,,0,0\r\n30,Roof,Firm,Lea,Standard,02.03.2026\r\n"
            + "40,ID,Unique ID,Name\r\n41,40,49,1\r\n50,1,1,Carpenter\r\n"
            + "60,ID,Unique ID,Name,Outline Level,Duration,% Complete,Start,Finish,Predecessors\r\n61,90,98,1,3,40,44,50,51,70\r\n"
            + "70,1,1,\"Beams, large\",1,2d,50%,02-03-2026,03-03-2026,\r\n71,Oak only\r\n75,1,1\r\n70,2,2,Tiles,2,1d,0%,04-03-2026,04-03-2026,1FS+1d\r\n";
        var doc = Extract(Encoding.Latin1.GetBytes(mpx), "roof.mpx");

        Assert.Equal(Mime.ProjectMimeType, doc.MimeType);
        Assert.Contains("| 1 | 1 | Beams, large | 2026-03-02 00:00 | 2026-03-03 00:00 | 2 days | 50% |  | Carpenter |", doc.Content, StringComparison.Ordinal);
        Assert.Contains("| 2 | 1.1 | · Tiles | 2026-03-04 00:00 | 2026-03-04 00:00 | 1 day | 0% | 1FS+1d |  |", doc.Content, StringComparison.Ordinal);
        Assert.Contains("Oak only", doc.Content, StringComparison.Ordinal);
        Assert.StartsWith("# Roof\n", doc.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtensionsAndMimeTypesAreKnown()
    {
        foreach (string name in (string[])["a.mpp", "a.MPT", "a.mpx"])
            Assert.Equal(Mime.ProjectMimeType, Mime.DetectMimeType(name, checkExists: false));
        Assert.Equal(Mime.ProjectMimeType, Mime.Normalize("application/x-project"));
        Assert.IsType<ProjectExtractor>(Registry.RegisterDefaults().ForMime(Mime.ProjectMimeType));
    }

    [Theory]
    [InlineData("delivery")]
    [InlineData("relationships")]
    [InlineData("resources")]
    [InlineData("notes")]
    [InlineData("resource-notes")]
    public void ANativePlanReadsLikeProjectsOwnExportOfIt(string name)
    {
        if (!Directory.Exists(Corpus)) return;
        string native = Tables(name + ".mpp"), export = Tables(name + ".xml");
        Assert.Equal(export, native);
        Assert.Contains("| ID | WBS |", native, StringComparison.Ordinal);

        // The export leaves out who manages the plan.
        static string Tables(string file)
        {
            string text = Extract(File.ReadAllBytes(Path.Combine(Corpus, "evotec", file)), "noname").Content;
            return text[text.IndexOf("## Tasks", StringComparison.Ordinal)..];
        }
    }

    [Theory]
    [InlineData("evotec/relationships.mpp", "MPP14", 10)]
    [InlineData("evotec/relationships-project2007.mpp", "MPP12", 10)]
    [InlineData("evotec/write-reserved.mpp", "MPP14", 4)]
    [InlineData("tika/testPROJECT2003.mpp", "MPP9", 3)]
    [InlineData("tika/testPROJECT2007.mpp", "MPP12", 3)]
    [InlineData("evotec/mpx/de.mpx", "MPX", 3)]
    [InlineData("evotec/mpx/es.mpx", "MPX", 3)]
    [InlineData("evotec/mpx/fr.mpx", "MPX", 3)]
    [InlineData("evotec/mpx/it.mpx", "MPX", 3)]
    [InlineData("evotec/mpx/pt.mpx", "MPX", 3)]
    public void EachGenerationIsReadWithoutAWarning(string file, string format, int tasks)
    {
        if (!Directory.Exists(Corpus)) return;
        // No name and no type, so the content alone has to say what it is.
        var doc = Extract(File.ReadAllBytes(Path.Combine(Corpus, file)), "noname");
        Assert.Equal(Mime.ProjectMimeType, doc.MimeType);
        Assert.Equal(format, doc.Metadata.Additional["project_format"].GetString());
        Assert.Equal(tasks, doc.Metadata.Additional["task_count"].GetInt32());
        Assert.Empty(doc.ProcessingWarnings);
        Assert.Matches(@"\| 20\d\d-\d\d-\d\d \d\d:\d\d \|", doc.Content);
    }

    [Fact]
    public void TheLocalizedExchangeFilesAgree()
    {
        if (!Directory.Exists(Corpus)) return;
        var texts = ((string[])["de", "es", "fr", "it", "pt"]).Select(l => Extract(File.ReadAllBytes(Path.Combine(Corpus, "evotec/mpx", l + ".mpx")), "a.mpx").Content).Distinct();
        Assert.Contains("| 3 | 1.2 | · Build |", Assert.Single(texts), StringComparison.Ordinal);
    }

    [Fact]
    public void APlanWithAPasswordIsATypedError()
    {
        if (!Directory.Exists(Corpus)) return;
        var error = Assert.Single(Run(File.ReadAllBytes(Path.Combine(Corpus, "evotec/read-protected.mpp")), "a.mpp").Errors);
        Assert.Equal(("password_required", 1010u), (error.ErrorType, error.Code));
    }

    [Theory]
    [InlineData("tika/testPROJECT2003.mpp")]
    [InlineData("tika/testPROJECT2007.mpp")]
    [InlineData("evotec/resource-notes.mpp")]
    public void DamagedNativePlansEndInAParseError(string file)
    {
        if (!Directory.Exists(Corpus)) return;
        Damage(File.ReadAllBytes(Path.Combine(Corpus, file)), 300);
    }

    [Fact]
    public void DamagedXmlEndsInAParseError() => Damage(Encoding.UTF8.GetBytes(Plan), 600);

    [Fact]
    public void DamagedExchangeFilesEndInAParseError()
    {
        if (!Directory.Exists(Corpus)) return;
        Damage(File.ReadAllBytes(Path.Combine(Corpus, "evotec/mpx/de.mpx")), 600);
    }

    /// <summary>Cuts and corrupts the file; whatever comes of it, it is a result or this package's parse error, soon, on a small stack.</summary>
    private static void Damage(byte[] original, int rounds)
    {
        var random = new Random(4711);
        var extractor = new ProjectExtractor();
        Exception? wrong = null;
        var thread = new Thread(() =>
        {
            for (int round = 0; round < rounds && wrong is null; round++)
            {
                byte[] bytes = round % 3 == 0 ? original[..random.Next(original.Length)] : (byte[])original.Clone();
                if (round % 3 != 0)
                    for (int i = 0, n = 1 << random.Next(9); i < n; i++)
                        bytes[random.Next(bytes.Length)] = random.Next(3) switch { 0 => 0xFF, 1 => 0, _ => (byte)random.Next(256) };
                var clock = Stopwatch.StartNew();
                try { extractor.Extract(bytes, Mime.ProjectMimeType, new ExtractionConfig()); }
                catch (Exception e) when (e is InvalidDataException or DocumentPasswordRequiredException) { }
                catch (Exception e) { wrong = new InvalidOperationException($"round {round}", e); }
                if (clock.Elapsed > TimeSpan.FromSeconds(10)) wrong = new TimeoutException($"round {round} took {clock.Elapsed}");
            }
        }, 1 << 20);
        thread.Start();
        thread.Join();
        Assert.Null(wrong);
    }

    [Fact]
    public void DeeplyNestedXmlDoesNotOverflowTheStack()
    {
        string deep = "<Project xmlns=\"http://schemas.microsoft.com/project\"><Tasks><Task><UID>1</UID>" + string.Concat(Enumerable.Repeat("<a>", 200_000));
        Assert.NotEmpty(Run(Encoding.UTF8.GetBytes(deep), "a.xml").Errors);
    }

    [Fact]
    public void AnEntityBombIsRefused()
    {
        string bomb = "<!DOCTYPE Project [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;\">]><Project xmlns=\"http://schemas.microsoft.com/project\"><Title>&b;</Title></Project>";
        Assert.Throws<InvalidDataException>(() => MspdiReader.Read(Encoding.UTF8.GetBytes(bomb)));
    }

    private static byte[] Large(int tasks)
    {
        var xml = new StringBuilder("<Project xmlns=\"http://schemas.microsoft.com/project\"><Title>Large</Title><Tasks>");
        for (int i = 1; i <= tasks; i++)
            xml.Append(CultureInfo.InvariantCulture, $"<Task><UID>{i}</UID><ID>{i}</ID><Name>Task {i}</Name><OutlineLevel>{1 + i % 5}</OutlineLevel><Start>2026-03-02T08:00:00</Start><Finish>2026-03-02T17:00:00</Finish><Duration>PT8H0M0S</Duration><DurationFormat>7</DurationFormat><PredecessorLink><PredecessorUID>{i - 1}</PredecessorUID><Type>1</Type></PredecessorLink></Task>");
        return Encoding.UTF8.GetBytes(xml.Append("</Tasks></Project>").ToString());
    }

    [Fact]
    public void FiftyThousandTasksAreRead()
    {
        byte[] bytes = Large(50_000);
        var clock = Stopwatch.StartNew();
        var doc = Extract(bytes, "large.xml");
        Assert.Contains("| 50000 |", doc.Content, StringComparison.Ordinal);
        Assert.Empty(doc.ProcessingWarnings);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"took {clock.Elapsed}");
    }

    [Fact]
    public void ALimitOnCellsKeepsTheStartAndWarns()
    {
        var doc = Extract(Large(1000), "large.xml", new ExtractionConfig { OutputFormat = OutputFormat.Markdown, SecurityLimits = new SecurityLimits { MaxTableCells = 900 } });
        Assert.Contains("| Task 1 |", doc.Content.Replace("· ", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("Task 500 ", doc.Content, StringComparison.Ordinal);
        Assert.Contains(doc.ProcessingWarnings, w => w.Source == "project");
    }

    [Fact]
    public void CancellationStopsTheExtraction()
    {
        byte[] bytes = Large(400_000);
        using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            new Extractor().Extract(ExtractInput.FromBytes(bytes, "application/octet-stream", "a.xml"), new ExtractionConfig(), source.Token));
    }
}
