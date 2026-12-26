using Xunit;

namespace InkMotion.Tests;

public sealed class SubtitleSrtTests
{
    [Fact]
    public void ImportAndExport_PreservesMultilineAndOverlappingCues()
    {
        const string input = """
            1
            00:00:00,000 --> 00:00:01,000
            First line
            second line

            2
            00:00:00,480 --> 00:00:01,480
            Overlapping cue

            3
            00:00:01,520 --> 00:00:02,000
            Last cue
            """;

        IReadOnlyList<TimelineTrackProject> tracks = SubtitleSrt.Import(input, 25);
        Assert.Equal(2, tracks.Count);
        Assert.Equal(3, tracks.Sum(track => track.Clips.Count));
        Assert.All(tracks, track => Assert.Equal(TimelineTrackKind.Subtitle, track.Kind));
        Assert.Null(VideoTimelineEditing.Validate(tracks, 25));
        Assert.Equal(2, VideoTimelineEditing.GetVisibleLayers(tracks, 0.6, 25).Count);

        string exported = SubtitleSrt.Export(tracks, 25);
        Assert.Contains("00:00:00,000 --> 00:00:01,000\r\nFirst line\r\nsecond line", exported);
        Assert.Contains("00:00:00,480 --> 00:00:01,480\r\nOverlapping cue", exported);
        Assert.Contains("00:00:01,520 --> 00:00:02,000\r\nLast cue", exported);
        Assert.Equal(3, exported.Split("\r\n\r\n", StringSplitOptions.RemoveEmptyEntries).Length);

        var project = new EditorProject { VideoTracks = tracks.ToList() };
        EditorProject reopened = EditorProjectSerialiser.Deserialise(EditorProjectSerialiser.Serialise(project));
        Assert.All(reopened.VideoTracks, track => Assert.Equal(TimelineTrackKind.Subtitle, track.Kind));
    }

    [Theory]
    [InlineData("1\n00:00:02,000 --> 00:00:01,000\nBackwards")]
    [InlineData("1\n00:61:00,000 --> 00:61:01,000\nBad minutes")]
    [InlineData("1\nnot a timestamp\nNo time")]
    [InlineData("1\n00:00:01,000 --> 00:00:02,000\n")]
    public void Import_RejectsMalformedCues(string input)
    {
        Assert.Throws<InvalidDataException>(() => SubtitleSrt.Import(input, 24));
    }

    [Fact]
    public void Export_FormatsHoursBeyondOneDay()
    {
        var track = new TimelineTrackProject
        {
            Kind = TimelineTrackKind.Subtitle,
            Clips = [new() { StartFrame = 2_160_001, DurationSeconds = 1, Text = "Late cue" }],
        };

        string exported = SubtitleSrt.Export([track], 24);

        Assert.Contains("25:00:00,000 --> 25:00:01,000", exported);
    }

    [Fact]
    public void Formatting_OptInRoundTripsNestedRunsAndLeavesPlainModeUnchanged()
    {
        const string input = "1\n00:00:00,000 --> 00:00:01,000\nHello <B>bold <i>both</i></B>\n<u>under</u>!";
        TimelineClipProject literal = SubtitleSrt.Import(input, 25)[0].Clips[0];
        Assert.Contains("<B>bold", literal.Text);
        Assert.Empty(literal.SubtitleRuns);

        var tracks = SubtitleSrt.Import(input, 25, interpretFormatting: true);
        TimelineClipProject clip = tracks[0].Clips[0];
        Assert.Equal("Hello bold both\nunder!", clip.Text);
        Assert.Contains(clip.SubtitleRuns, run => run.Text == "both" && run.Bold && run.Italic);
        Assert.Contains(clip.SubtitleRuns, run => run.Text == "under" && run.Underline);
        string output = SubtitleSrt.Export(tracks, 25, includeFormatting: true);
        TimelineClipProject roundTrip = SubtitleSrt.Import(output, 25, interpretFormatting: true)[0].Clips[0];
        Assert.Equal(clip.Text, roundTrip.Text);
        Assert.Equal(clip.SubtitleRuns.Select(run => (run.Text, run.Bold, run.Italic, run.Underline)),
            roundTrip.SubtitleRuns.Select(run => (run.Text, run.Bold, run.Italic, run.Underline)));
        Assert.DoesNotContain("<b>", SubtitleSrt.Export(tracks, 25));
    }

    [Theory]
    [InlineData("<b>unclosed")]
    [InlineData("<b><i>crossed</b></i>")]
    [InlineData("</u>extra")]
    public void FormattedImport_RejectsUnbalancedTags(string text)
    {
        string input = $"1\n00:00:00,000 --> 00:00:01,000\n{text}";
        Assert.Throws<InvalidDataException>(() => SubtitleSrt.Import(input, 25, interpretFormatting: true));
    }

    [Fact]
    public void FormattedExport_ReportsUnsupportedPropertiesAndRejectsAmbiguousText()
    {
        var clip = new TimelineClipProject
        {
            StartFrame = 1, DurationSeconds = 1, Text = "Hello", FontFamily = "Segoe UI", FontSize = 48,
            Colour = 0xFFFFFFFF, TextBackgroundColour = 0xB0000000, X = 0.5, Y = 0.88,
            SubtitleRuns = [new SubtitleRun { Text = "Hello", Bold = true, RevealSeconds = 0.5, Colour = 0xFFFF0000 }],
        };
        var track = new TimelineTrackProject { Kind = TimelineTrackKind.Subtitle, Clips = [clip] };
        SubtitleExportResult result = SubtitleFormats.Export(".srt", [track], 25, srtFormatting: true);
        Assert.Contains("<b>Hello</b>", result.Content);
        Assert.Contains(result.Warnings, warning => warning.Contains("timing", StringComparison.Ordinal));
        clip.SubtitleRuns.Clear();
        clip.Text = "Literal <b> tag";
        Assert.Throws<InvalidDataException>(() => SubtitleSrt.Export([track], 25, includeFormatting: true));
        clip.Text = "First\n\nSecond";
        Assert.Throws<InvalidDataException>(() => SubtitleSrt.Export([track], 25));
    }
}
