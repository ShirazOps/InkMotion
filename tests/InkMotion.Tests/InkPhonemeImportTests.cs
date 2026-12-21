using System.Text;
using Xunit;

namespace InkMotion.Tests;

public sealed class InkPhonemeImportTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"inkmotion-phones-{Guid.NewGuid():N}.TextGrid");
    private readonly AudioTrackProject _clip = new() { AudioPath = "hello-move.wav" };

    public void Dispose() => File.Delete(_path);

    private static string TextGrid(params (string Name, (string End, string Label)[] Intervals)[] tiers)
    {
        var text = new StringBuilder($"""
            File type = "ooTextFile"
            Object class = "TextGrid"

            xmin = 0
            xmax = 1.5
            tiers? <exists>
            size = {tiers.Length}
            item []:

            """);
        for (int tier = 0; tier < tiers.Length; tier++)
        {
            var (name, intervals) = tiers[tier];
            text.AppendLine($"    item [{tier + 1}]:");
            text.AppendLine($"        class = \"IntervalTier\"\n        name = \"{name}\"\n        xmin = 0\n        xmax = 1.5");
            text.AppendLine($"        intervals: size = {intervals.Length}");
            string start = "0";
            for (int index = 0; index < intervals.Length; index++)
            {
                var (end, label) = intervals[index];
                text.AppendLine($"        intervals [{index + 1}]:\n            xmin = {start}\n            xmax = {end}\n            text = \"{label}\"");
                start = end;
            }
        }
        return text.ToString();
    }

    private static string Alignment(string tier = "phones") => TextGrid(
        ("words", [("0.095", ""), ("0.56", "hello"), ("0.65", ""), ("1.10", "move"), ("1.5", "")]),
        (tier, [("0.095", "sil"), ("0.17", "HH"), ("0.27", "AH0"), ("0.35", "L"), ("0.56", "OW1"),
            ("0.65", "sp"), ("0.75", "M"), ("1", "UW1"), ("1.10", "V"), ("1.20", "spn"), ("1.5", "")]));

    [Theory]
    [InlineData("phones")]
    [InlineData("speaker - phones")]
    public void Import_Alignment_MapsSpeechSilenceAndUnknownLabelsAtFrameStarts(string tier)
    {
        File.WriteAllText(_path, Alignment(tier), Encoding.UTF8);
        var (sync, unknown) = InkPhonemeImport.Import(_path, _clip, 1.5, 30, InkLipSyncs.Starter(), CancellationToken.None);

        Assert.Equal(1, unknown);
        Assert.Equal(new InkMouthCue[]
        {
            new(0, InkViseme.Closed), new(0.1, InkViseme.Open), new(0.3, InkViseme.Wide),
            new(11d / 30, InkViseme.Round), new(17d / 30, InkViseme.Closed), new(23d / 30, InkViseme.Round),
            new(1, InkViseme.Teeth), new(1.1, InkViseme.Closed), new(1.5, InkViseme.Closed),
        }, sync.Cues);
    }

    [Fact]
    public void Import_TrimmedDoubleTempoClip_ClipsAndPersistsEditableCues()
    {
        File.WriteAllText(_path, Alignment());
        _clip.StartFrame = 61;
        _clip.SourceInSeconds = 0.2;
        _clip.SourceOutSeconds = 1.13;
        _clip.TempoPercent = 200;
        InkLipSync library = InkLipSyncs.Starter(x: 0.4);
        var (sync, unknown) = InkPhonemeImport.Import(_path, _clip, 1.5, 60, library, CancellationToken.None);

        Assert.Equal(1, unknown);
        Assert.Equal(1, sync.StartSeconds);
        Assert.Equal(1.465, sync.EndSeconds, 10);
        Assert.Equal(InkViseme.Closed, InkLipSyncs.Evaluate(sync, 0.99));
        Assert.Equal(InkViseme.Open, InkLipSyncs.Evaluate(sync, 1));
        Assert.Equal(InkViseme.Wide, InkLipSyncs.Evaluate(sync, 1.05));
        Assert.Equal(InkViseme.Round, InkLipSyncs.Evaluate(sync, 1.1));
        Assert.Equal(InkViseme.Teeth, InkLipSyncs.Evaluate(sync, 1.4));
        Assert.Equal(InkViseme.Closed, InkLipSyncs.Evaluate(sync, 1.45));
        Assert.Equal(InkViseme.Closed, InkLipSyncs.Evaluate(sync, sync.EndSeconds));
        Assert.Empty(library.Cues);
        Assert.Equal(library.Mouths[InkViseme.Open][0][0].X, sync.Mouths[InkViseme.Open][0][0].X);

        InkLipSyncs.SetCue(sync, 1.4, InkViseme.Open);
        var project = new EditorProject { AudioTracks = [_clip], FrameRate = 60 };
        project.InkLayers[0].LipSync = sync;
        EditorProject restored = EditorProjectSerialiser.Deserialise(EditorProjectSerialiser.Serialise(project));
        InkLipSync restoredSync = Assert.IsType<InkLipSync>(restored.InkLayers[0].LipSync);
        Assert.Equal(InkViseme.Open, InkLipSyncs.Evaluate(restoredSync, 1.4));
        Assert.True(InkLipSyncs.IsSourceCurrent(restoredSync, restored));
        restored.AudioTracks[0].TempoPercent = 100;
        Assert.False(InkLipSyncs.IsSourceCurrent(restoredSync, restored));
    }

    [Theory]
    [InlineData("ooTextFile", "ooTextFile short", "long-text")]
    [InlineData("name = \"phones\"", "name = \"phonetics\"", "No phones")]
    [InlineData("name = \"words\"", "name = \"second - phones\"", "More than one phones")]
    [InlineData("xmin = 0.35", "xmin = 0.36", "without gaps or overlaps")]
    [InlineData("xmin = 0.35", "xmin = 0.34", "without gaps or overlaps")]
    [InlineData("xmin = 0.35", "xmin = NaN", "finite time")]
    [InlineData("text = \"spn\"", "text = \"spn", "quoted label")]
    [InlineData("xmax = 1.5", "xmax = 1.4", "match its duration")]
    public void Import_InvalidAlignment_DoesNotReplacePreviousCues(string oldText, string newText, string errorText)
    {
        File.WriteAllText(_path, Alignment());
        var (original, _) = InkPhonemeImport.Import(_path, _clip, 1.5, 24, InkLipSyncs.Starter(), CancellationToken.None);
        InkMouthCue[] cues = original.Cues.ToArray();
        File.WriteAllText(_path, Alignment().Replace(oldText, newText, StringComparison.Ordinal));

        InvalidDataException error = Assert.Throws<InvalidDataException>(() =>
            InkPhonemeImport.Import(_path, _clip, 1.5, 24, original, CancellationToken.None));

        Assert.Contains(errorText, error.Message);
        Assert.Equal(cues, original.Cues);
    }

    [Fact]
    public void Import_OnlyUnsupportedSpeechLabels_ReportsUnsupportedAlphabet()
    {
        File.WriteAllText(_path, TextGrid(("phones", [("0.2", ""), ("1.5", "\u0259")])));

        InvalidDataException error = Assert.Throws<InvalidDataException>(() =>
            InkPhonemeImport.Import(_path, _clip, 1.5, 24, InkLipSyncs.Starter(), CancellationToken.None));

        Assert.Contains("no recognised English ARPABET", error.Message);
    }
}
