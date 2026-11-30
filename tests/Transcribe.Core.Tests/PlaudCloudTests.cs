using Transcribe.Core;

namespace Transcribe.Core.Tests;

public class PlaudCloudTests
{
    private static readonly string[] ExpectedLoginCommand = ["node", "cli", "login"];
    private static readonly string[] ExpectedFilesCommand = ["node", "cli", "files", "-p", "1", "-s", "100"];
    private static readonly string[] ExpectedSmallFilesCommand = ["node", "cli", "files", "-p", "1", "-s", "50"];
    private static readonly string[] ExpectedAudioCommand = ["node", "cli", "audio", "7f3a"];

    // The table is fixed-width (see PlaudCloud.ParseFiles); built with string.Join
    // (never a raw string literal) so it does not inherit the source file's
    // line endings.
    private static string Row(string id, string name, string date, string duration) =>
        " " + id.PadRight(34) + " " + name.PadRight(36) + " " + date.PadRight(12) + " " + duration;

    private static string Table(params string[] rows) => string.Join("\n",
    [
        " Files on this page: " + rows.Length,
        " " + "ID".PadRight(34) + " " + "NAME".PadRight(36) + " " + "DATE".PadRight(12) + " DURATION",
        " " + new string('─', 34 + 36 + 12 + 16),
        .. rows,
        " Page 1",
    ]);

    /// <summary>The CLI truncates names longer than 36 chars to 35 chars plus an ellipsis.</summary>
    private static readonly string TruncatedName = new string('m', 35) + "…";

    private static readonly string[] RealisticRows =
    [
        Row("7f3a9c2e1b4d5f608192", "Q3 planning", "2026-11-25", "12m05s"),
        Row("0123456789abcdef012345", TruncatedName, "2026-11-20", "1h20m"),
    ];

    private static readonly string AudioStdout = string.Join("\n",
    [
        "",
        "Audio Download URL:",
        "",
        "https://plaud-files.s3.us-east-1.amazonaws.com/files/7f3a/rec.flac?X-Amz-Expires=86400&X-Amz-Signature=abc",
        "",
        "Note: This URL expires in 24 hours.",
        "",
    ]);

    // -- command builders --------------------------------------------------------

    [Fact]
    public void CommandBuilders_MatchTheCliContract()
    {
        Assert.Equal(ExpectedLoginCommand, PlaudCloud.LoginCommand("node", "cli"));
        Assert.Equal(ExpectedFilesCommand, PlaudCloud.FilesCommand("node", "cli"));
        Assert.Equal(ExpectedSmallFilesCommand, PlaudCloud.FilesCommand("node", "cli", pageSize: 50));
        Assert.Equal(ExpectedAudioCommand, PlaudCloud.AudioUrlCommand("node", "cli", "7f3a"));
    }

    // -- files table ---------------------------------------------------------------

    [Fact]
    public void ParseFiles_ParsesTheFixedWidthTable()
    {
        var files = PlaudCloud.ParseFiles(Table(RealisticRows));
        Assert.Equal(2, files.Count);
        Assert.Equal("7f3a9c2e1b4d5f608192", files[0].Id);
        Assert.Equal("Q3 planning", files[0].Name);
        Assert.Equal(new DateTime(2026, 11, 25), files[0].Date);
        Assert.Equal(12 * 60_000 + 5_000, files[0].DurationMs);
        Assert.Equal("0123456789abcdef012345", files[1].Id);
        Assert.Equal(TruncatedName, files[1].Name);
        Assert.Equal(new DateTime(2026, 11, 20), files[1].Date);
        Assert.Equal(1 * 3_600_000 + 20 * 60_000, files[1].DurationMs);
    }

    [Fact]
    public void ParseFiles_EmptyPageYieldsNoFiles()
    {
        Assert.Empty(PlaudCloud.ParseFiles(Table()));
    }

    [Fact]
    public void ParseFiles_WithoutSeparatorThrows()
    {
        var exc = Assert.Throws<PlaudException>(() => PlaudCloud.ParseFiles("Files on this page: 2"));
        Assert.Contains("did not print a file table", exc.Message);
        Assert.NotEmpty(exc.Hint);
    }

    [Fact]
    public void ParseFiles_SkipsBlankShortAndEmptyIdLines()
    {
        var rows = new[]
        {
            "",
            "short",
            new string(' ', 50), // long, but no id
            Row("abc123", "call", "2026-11-01", "45s"),
        };
        var files = PlaudCloud.ParseFiles(Table(rows));
        Assert.Single(files);
        Assert.Equal("abc123", files[0].Id);
        Assert.Equal(45_000, files[0].DurationMs);
    }

    [Fact]
    public void ParseFiles_ALineWithoutNameDateOrDuration()
    {
        // only the id column plus a truncated name: name falls back to the line remainder
        var line = " " + "abc123".PadRight(34) + " " + "short";
        var files = PlaudCloud.ParseFiles(" " + new string('─', 98) + "\n" + line + "\n Page 1");
        Assert.Single(files);
        Assert.Equal("abc123", files[0].Id);
        Assert.Equal("short", files[0].Name);
        Assert.Null(files[0].Date);
        Assert.Null(files[0].DurationMs);
    }

    [Fact]
    public void ParseFiles_HandlesOutputWithoutThePageFooter()
    {
        var text = " " + new string('─', 98) + "\n" + Row("abc123", "call", "2026-11-01", "45s");
        var files = PlaudCloud.ParseFiles(text);
        Assert.Single(files);
        Assert.Equal("abc123", files[0].Id);
    }

    [Fact]
    public void ParseFiles_MissingDurationAndDateAreNull()
    {
        var files = PlaudCloud.ParseFiles(Table([Row("abc123", "call", "not-a-date", "-")]));
        Assert.Single(files);
        Assert.Null(files[0].DurationMs);
        Assert.Null(files[0].Date);
    }

    // -1 stands for "null" (xunit cannot box a nullable from an attribute literal)
    [Theory]
    [InlineData("1h20m", 4_800_000)]
    [InlineData("1h05m", 3_900_000)]
    [InlineData("12m05s", 725_000)]
    [InlineData("45s", 45_000)]
    [InlineData("0s", 0)]
    [InlineData("-", -1)]
    [InlineData("", -1)]
    [InlineData("garbage", -1)]
    public void ParseDuration_HandlesAllCliForms(string text, long expected)
    {
        var actual = PlaudCloud.ParseDuration(text);
        if (expected < 0)
        {
            Assert.Null(actual);
        }
        else
        {
            Assert.Equal(expected, actual);
        }
    }

    // -- audio URL -----------------------------------------------------------------

    [Fact]
    public void ParseAudioUrl_ExtractsThePresignedUrl()
    {
        Assert.Equal(
            "https://plaud-files.s3.us-east-1.amazonaws.com/files/7f3a/rec.flac?X-Amz-Expires=86400&X-Amz-Signature=abc",
            PlaudCloud.ParseAudioUrl(AudioStdout));
    }

    [Fact]
    public void ParseAudioUrl_AcceptsPlainHttp()
    {
        Assert.Equal("http://intra.test/files/rec.flac", PlaudCloud.ParseAudioUrl("Audio Download URL:\nhttp://intra.test/files/rec.flac\n"));
    }

    [Fact]
    public void ParseAudioUrl_WithoutUrlThrows()
    {
        var exc = Assert.Throws<PlaudException>(() => PlaudCloud.ParseAudioUrl("Audio not available for this recording."));
        Assert.Contains("did not print a download URL", exc.Message);
        Assert.Contains("Audio not available", exc.Message);
    }

    [Fact]
    public void ParseAudioUrl_EmptyOutputThrows()
    {
        var exc = Assert.Throws<PlaudException>(() => PlaudCloud.ParseAudioUrl(""));
        Assert.Contains("did not print a download URL", exc.Message);
    }

    // -- failure mapping ---------------------------------------------------------------

    [Fact]
    public void DescribeFailure_AuthFailed()
    {
        var exc = PlaudCloud.DescribeFailure(PlaudCloud.ExitAuthFailed, "", "AUTH_FAILED");
        Assert.Contains("login is missing", exc.Message);
        Assert.Contains("browser", exc.Hint);
    }

    [Fact]
    public void DescribeFailure_Unreachable()
    {
        var exc = PlaudCloud.DescribeFailure(PlaudCloud.ExitUnreachable, "", "");
        Assert.Contains("could not be reached", exc.Message);
        Assert.Contains("internet", exc.Hint);
    }

    [Fact]
    public void DescribeFailure_Timeout()
    {
        var exc = PlaudCloud.DescribeFailure(PlaudCloud.ExitTimeout, "", "");
        Assert.Contains("timed out", exc.Message);
        Assert.NotEmpty(exc.Hint);
    }

    [Theory]
    [InlineData(1, "", "boom", "the plaud cloud CLI failed with exit code 1: boom")]
    [InlineData(9, "line1\nline2", "", "the plaud cloud CLI failed with exit code 9: line2")]
    [InlineData(7, "", "", "the plaud cloud CLI failed with exit code 7")]
    public void DescribeFailure_GenericTakesTheLastLine(int rc, string stdout, string stderr, string expected)
    {
        var exc = PlaudCloud.DescribeFailure(rc, stdout, stderr);
        Assert.Equal(expected, exc.Message);
    }

    // -- runners over the injected seam -------------------------------------------------

    private sealed class FakeCommand
    {
        public List<(string[] Command, int TimeoutMs, IDictionary<string, string>? Environment)> Calls { get; } = [];
        public int Exit { get; set; }
        public string Stdout { get; set; } = "";

        public (int, string, string) Run(string[] command, int timeoutMs, IDictionary<string, string>? environment, CancellationToken cancellationToken)
        {
            Calls.Add((command, timeoutMs, environment));
            return (Exit, Stdout, "");
        }
    }

    [Fact]
    public async Task ListCloud_BuildsCommandParsesAndPassesTheEnvironment()
    {
        var command = new FakeCommand { Stdout = Table(RealisticRows) };
        var environment = new Dictionary<string, string> { ["USERPROFILE"] = "home" };
        var files = await Task.Run(
            () => PlaudCloud.ListCloud("node", "cli", command.Run, environment));
        Assert.Equal(2, files.Count);
        var call = command.Calls[0];
        Assert.Equal(PlaudCloud.FilesCommand("node", "cli"), call.Command);
        Assert.Equal(PlaudCloud.ListTimeoutMs, call.TimeoutMs);
        Assert.Same(environment, call.Environment);
    }

    [Fact]
    public async Task ListCloud_NonZeroExitThrows()
    {
        var command = new FakeCommand { Exit = PlaudCloud.ExitAuthFailed };
        await Assert.ThrowsAsync<PlaudException>(
            () => Task.Run(() => PlaudCloud.ListCloud("node", "cli", command.Run, new Dictionary<string, string>())));
    }

    [Fact]
    public async Task GetAudioUrl_BuildsCommandAndParses()
    {
        var command = new FakeCommand { Stdout = AudioStdout };
        var url = await Task.Run(
            () => PlaudCloud.GetAudioUrl("node", "cli", "7f3a", command.Run, new Dictionary<string, string>()));
        Assert.StartsWith("https://", url);
        Assert.Equal(PlaudCloud.AudioUrlCommand("node", "cli", "7f3a"), command.Calls[0].Command);
        Assert.Equal(PlaudCloud.AudioTimeoutMs, command.Calls[0].TimeoutMs);
    }

    [Fact]
    public async Task GetAudioUrl_AuthFailureSurfacesTheHint()
    {
        var command = new FakeCommand { Exit = PlaudCloud.ExitUnreachable };
        var exc = await Assert.ThrowsAsync<PlaudException>(
            () => Task.Run(() => PlaudCloud.GetAudioUrl("node", "cli", "7f3a", command.Run, new Dictionary<string, string>())));
        Assert.Contains("could not be reached", exc.Message);
    }
}
