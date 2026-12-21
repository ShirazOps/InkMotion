using System.Globalization;
using System.Text;

namespace InkMotion;

internal static class InkPhonemeImport
{
    private const int MaximumFileBytes = 8 * 1024 * 1024;
    private const int MaximumIntervals = 100000;
    private const double BoundaryTolerance = 1e-9;
    private const double DurationTolerance = 0.02;

    private sealed record Phone(double Start, double End, InkViseme? Mouth, bool IsSpeech);

    internal static (InkLipSync Sync, int UnknownIntervals) Import(string path, AudioTrackProject track,
        double sourceDuration, double frameRate, InkLipSync library, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(track.AudioPath) || !AudioClipEditing.HasValidClipSettings(track) ||
            !double.IsFinite(sourceDuration) || sourceDuration <= 0 ||
            !double.IsFinite(frameRate) || frameRate is < 1 or > 120)
            throw new InvalidDataException("Choose a loaded audio clip with valid timing before importing phonemes.");

        double duration = AudioClipEditing.GetTimelineDuration(track, sourceDuration);
        double start = AudioClipEditing.GetClipStartSeconds(track, frameRate);
        double end = start + duration;
        if (duration <= 0 || duration * frameRate > InkLipSyncs.MaximumAnalysisFrames || end > 86400)
            throw new InvalidDataException("Import into an audible clip of at most 72,000 frames within the first 24 timeline hours.");
        int frames = ExportPlanning.GetFrameCount(duration, frameRate);
        if (frames == 0) throw new InvalidDataException("The selected audio range is too short to produce a mouth cue.");

        using var file = File.OpenRead(path);
        if (file.Length > MaximumFileBytes)
            throw new InvalidDataException("TextGrid files must be at most 8 MiB.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException error)
        { throw new InvalidDataException("Save the TextGrid as UTF-8 long text, not binary or UTF-16.", error); }

        List<Phone> phones = ReadTextGrid(text, sourceDuration, token);
        double sourceEnd = AudioClipEditing.GetClipEnd(track.SourceInSeconds, track.SourceOutSeconds, sourceDuration);
        int unknown = phones.Count(phone => phone.Mouth is null && phone.Start < sourceEnd && phone.End > track.SourceInSeconds);
        if (phones.Any(phone => phone.Mouth is null) && !phones.Any(phone => phone.IsSpeech))
            throw new InvalidDataException("The phones tier has unknown labels and no recognised English ARPABET speech labels.");

        InkLipSync result = InkLipSyncs.Clone(library);
        result.AudioSignature = InkLipSyncs.Signature(track, frameRate);
        result.StartSeconds = start;
        result.EndSeconds = end;
        result.Enabled = true;
        result.Cues.Clear();
        int index = 0;
        for (int frame = 0; frame < frames; frame++)
        {
            token.ThrowIfCancellationRequested();
            double seconds = (track.StartFrame - 1d + frame) / frameRate;
            if (seconds >= end) break;
            double sourceSeconds = AudioClipEditing.TimelineToSourceSeconds(track, frame / frameRate);
            while (index < phones.Count && sourceSeconds >= phones[index].End - BoundaryTolerance) index++;
            InkViseme mouth = index < phones.Count ? phones[index].Mouth ?? InkViseme.Closed : InkViseme.Closed;
            if (result.Cues.Count == 0 || result.Cues[^1].Mouth != mouth)
                result.Cues.Add(new(seconds, mouth));
        }
        result.Cues.Add(new(end, InkViseme.Closed));
        InkLipSyncs.Validate(result);
        return (result, unknown);
    }

    private static List<Phone> ReadTextGrid(string text, double sourceDuration, CancellationToken token)
    {
        using var reader = new StringReader(text);
        int lineNumber = 0;
        string? ReadLine()
        {
            string? line;
            do { line = reader.ReadLine(); lineNumber++; } while (line is not null && string.IsNullOrWhiteSpace(line));
            return line?.Trim();
        }
        InvalidDataException Invalid(string expected) => new($"TextGrid line {lineNumber}: {expected}");
        void Expect(string expected)
        {
            if (ReadLine() != expected) throw Invalid($"Expected {expected} in a long-text TextGrid.");
        }
        string Value(string key)
        {
            string? line = ReadLine();
            if (line is null || !line.StartsWith(key, StringComparison.Ordinal))
                throw Invalid($"Expected {key} in a long-text TextGrid.");
            return line[key.Length..].TrimStart();
        }
        double Time(string key)
        {
            if (!double.TryParse(Value(key), NumberStyles.Float, CultureInfo.InvariantCulture, out double time) ||
                !double.IsFinite(time) || time is < 0 or > 86400)
                throw Invalid("Expected a finite time between 0 and 86,400 seconds.");
            return time;
        }
        int Count(string key, int maximum)
        {
            if (!int.TryParse(Value(key), NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
                count < 1 || count > maximum)
                throw Invalid($"Expected a count between 1 and {maximum}.");
            return count;
        }
        string Quoted(string key)
        {
            string value = Value(key);
            if (value.Length < 2 || value[0] != '"' || value[^1] != '"')
                throw Invalid("Expected a quoted label on one line.");
            string contents = value[1..^1];
            for (int index = 0; index < contents.Length; index++)
                if (contents[index] == '"' && (++index == contents.Length || contents[index] != '"'))
                    throw Invalid("Double any quote inside a TextGrid label.");
            return contents.Replace("\"\"", "\"", StringComparison.Ordinal);
        }

        if (ReadLine() != "File type = \"ooTextFile\"")
            throw Invalid("Expected a UTF-8 Praat long-text TextGrid; short text and binary are not supported.");
        Expect("Object class = \"TextGrid\"");
        double gridStart = Time("xmin =");
        double gridEnd = Time("xmax =");
        if (gridStart != 0 || gridEnd <= 0 || Math.Abs(gridEnd - sourceDuration) > DurationTolerance)
            throw Invalid("Align the original untrimmed audio: the TextGrid must start at zero and match its duration within 20 ms.");
        Expect("tiers? <exists>");
        int tiers = Count("size =", 64);
        Expect("item []:");
        List<Phone>? phones = null;
        int remaining = MaximumIntervals;
        for (int tier = 1; tier <= tiers; tier++)
        {
            Expect(FormattableString.Invariant($"item [{tier}]:"));
            Expect("class = \"IntervalTier\"");
            string name = Quoted("name =");
            bool isPhones = name.Equals("phones", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(" - phones", StringComparison.OrdinalIgnoreCase);
            if (isPhones && phones is not null)
                throw Invalid("More than one phones tier found. Export just one speaker's phones tier.");
            double tierStart = Time("xmin =");
            double tierEnd = Time("xmax =");
            if (tierStart != gridStart || tierEnd != gridEnd)
                throw Invalid("Each interval tier must cover the full TextGrid time range.");
            if (remaining == 0) throw Invalid("A TextGrid may contain at most 100,000 intervals in total.");
            int count = Count("intervals: size =", remaining);
            remaining -= count;
            List<Phone>? tierPhones = isPhones ? new(count) : null;
            double previousEnd = tierStart;
            for (int interval = 1; interval <= count; interval++)
            {
                token.ThrowIfCancellationRequested();
                Expect(FormattableString.Invariant($"intervals [{interval}]:"));
                double lower = Time("xmin =");
                double upper = Time("xmax =");
                if (lower != previousEnd || upper <= lower || upper > tierEnd)
                    throw Invalid("Intervals must be contiguous, ordered and positive, without gaps or overlaps.");
                string label = Quoted("text =");
                if (tierPhones is not null)
                {
                    (InkViseme? mouth, bool speech) = MapLabel(label);
                    tierPhones.Add(new(lower, upper, mouth, speech));
                }
                previousEnd = upper;
            }
            if (previousEnd != tierEnd) throw Invalid("Intervals must reach the end of their tier.");
            if (tierPhones is not null) phones = tierPhones;
        }
        if (ReadLine() is not null) throw Invalid("Unexpected content after the declared tiers.");
        return phones ?? throw new InvalidDataException("No phones interval tier found. Use an MFA TextGrid with one 'phones' or 'speaker - phones' tier.");
    }

    private static (InkViseme? Mouth, bool IsSpeech) MapLabel(string label)
    {
        string phone = label.Trim().ToUpperInvariant();
        bool stressed = phone.Length == 3 && phone[^1] is '0' or '1' or '2';
        string vowel = stressed ? phone[..^1] : phone;
        InkViseme? vowelMouth = vowel switch
        {
            "AA" or "AE" or "AH" or "AW" or "AY" or "ER" => InkViseme.Open,
            "EH" or "EY" or "IH" or "IY" => InkViseme.Wide,
            "AO" or "OW" or "OY" or "UH" or "UW" => InkViseme.Round,
            _ => null,
        };
        if (vowelMouth.HasValue || stressed) return (vowelMouth, vowelMouth.HasValue);
        return phone switch
        {
            "" or "SIL" or "SP" or "PAU" or "<SIL>" => (InkViseme.Closed, false),
            "B" or "M" or "P" => (InkViseme.Closed, true),
            "CH" or "DH" or "F" or "JH" or "S" or "SH" or "TH" or "V" or "Z" or "ZH" => (InkViseme.Teeth, true),
            "HH" => (InkViseme.Open, true),
            "D" or "G" or "K" or "L" or "N" or "NG" or "T" or "Y" => (InkViseme.Wide, true),
            "R" or "W" => (InkViseme.Round, true),
            _ => (null, false),
        };
    }
}
