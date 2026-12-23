using System.Text.Json.Serialization;

namespace InkMotion;

public enum TimelineTrackKind
{
    Video,
    Image,
    Text,
    Subtitle,
    Compound,
}

public sealed class VideoMulticamGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Multicam";
    public int StartFrame { get; set; } = 1;
    public List<VideoMulticamAngle> Angles { get; set; } = [];
    public List<VideoMulticamSwitch> Switches { get; set; } = [];
}

public sealed class VideoMulticamAngle
{
    public string TrackId { get; set; } = string.Empty;
    public string Name { get; set; } = "Camera";
}

public sealed record VideoMulticamSwitch(int Frame, string TrackId);

public static class VideoMulticamEditing
{
    public static void RemoveMissingTracks(IList<VideoMulticamGroup> groups, ISet<string> existingTrackIds)
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(existingTrackIds);
        foreach (VideoMulticamGroup group in groups)
        {
            group.Angles.RemoveAll(angle => !existingTrackIds.Contains(angle.TrackId));
            group.Switches.RemoveAll(item => !group.Angles.Any(angle => angle.TrackId == item.TrackId));
        }

        for (int index = groups.Count - 1; index >= 0; index--)
        {
            if (groups[index].Angles.Count < 2)
            {
                groups.RemoveAt(index);
            }
        }
    }

    public static IReadOnlyList<TimelineClipLocation> FilterVisibleLayers(
        IReadOnlyList<TimelineClipLocation> layers,
        IReadOnlyList<VideoMulticamGroup> groups,
        double seconds,
        double frameRate)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(groups);
        int frame = Math.Max(1, (int)Math.Floor(seconds * frameRate) + 1);
        var members = groups
            .Where(group => frame >= group.StartFrame)
            .SelectMany(group => group.Angles.Select(angle => (angle.TrackId, ActiveId: GetActiveTrackId(group, frame))))
            .ToDictionary(item => item.TrackId, item => item.ActiveId, StringComparer.Ordinal);
        return layers.Where(layer =>
            !members.TryGetValue(layer.Track.Id, out string? activeId) ||
            string.Equals(layer.Track.Id, activeId, StringComparison.Ordinal)).ToArray();
    }

    public static string GetActiveTrackId(VideoMulticamGroup group, int frame)
    {
        ArgumentNullException.ThrowIfNull(group);
        return group.Switches
            .Where(item => item.Frame <= frame)
            .OrderBy(item => item.Frame)
            .LastOrDefault()?.TrackId ?? group.Angles.FirstOrDefault()?.TrackId ?? string.Empty;
    }

    public static VideoMulticamGroup Clone(VideoMulticamGroup group) => new()
    {
        Id = group.Id,
        Name = group.Name,
        StartFrame = group.StartFrame,
        Angles = group.Angles.Select(angle => new VideoMulticamAngle
        {
            TrackId = angle.TrackId,
            Name = angle.Name,
        }).ToList(),
        Switches = group.Switches.ToList(),
    };

    public static void SetAngleAtFrame(VideoMulticamGroup group, int frame, string trackId)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentException.ThrowIfNullOrWhiteSpace(trackId);
        if (frame < group.StartFrame || !group.Angles.Any(angle => angle.TrackId == trackId))
        {
            throw new ArgumentOutOfRangeException(nameof(frame), "Choose a grouped camera at or after the multicamera start frame.");
        }

        group.Switches.RemoveAll(item => item.Frame == frame);
        if (GetActiveTrackId(group, frame - 1) != trackId)
        {
            group.Switches.Add(new VideoMulticamSwitch(frame, trackId));
            group.Switches.Sort((left, right) => left.Frame.CompareTo(right.Frame));
        }
    }
}

public static class VideoProxy
{
    public static bool IsAvailable(TimelineClipProject clip)
    {
        if (string.IsNullOrWhiteSpace(clip.ProxyPath) || !File.Exists(clip.ProxyPath))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(clip.SourcePath) || !File.Exists(clip.SourcePath) ||
            clip.ProxySourceLength is null || clip.ProxySourceLastWriteUtcTicks is null)
        {
            return true;
        }

        var source = new FileInfo(clip.SourcePath);
        try
        {
            return source.Length == clip.ProxySourceLength &&
                source.LastWriteTimeUtc.Ticks == clip.ProxySourceLastWriteUtcTicks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string GetRenderPath(TimelineClipProject clip) =>
        clip.UseProxy && IsAvailable(clip)
            ? clip.ProxyPath!
            : clip.SourcePath ?? string.Empty;
}

public sealed class TimelineTrackProject
{
    public string Id { get; set; } = VideoTimelineEditing.NewTrackId();
    public TimelineTrackKind Kind { get; set; }
    public string Name { get; set; } = "Video 1";
    public bool IsVisible { get; set; } = true;
    public bool IsLocked { get; set; }
    public bool IsMuted { get; set; }
    /// <summary>Submix bus for this video track's embedded audio, or null for the master mix.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AudioBusId { get; set; }
    public List<TimelineClipProject> Clips { get; set; } = [];
}

public sealed class TimelineClipProject
{
    public string Id { get; set; } = VideoTimelineEditing.NewClipId();
    public int StartFrame { get; set; } = 1;
    public string? SourcePath { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public VideoSourceTransferOverride SourceTransfer { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NestedName { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EditorProject? NestedProject { get; set; }
    public string? ProxyPath { get; set; }
    public bool UseProxy { get; set; }
    public long? ProxySourceLength { get; set; }
    public long? ProxySourceLastWriteUtcTicks { get; set; }
    public double SourceInSeconds { get; set; }
    public double? SourceOutSeconds { get; set; }
    /// <summary>Length of the source video, or 0 while it has not been probed.</summary>
    public double SourceDurationSeconds { get; set; }
    public double PlaybackSpeed { get; set; } = 1;
    public bool IsReversed { get; set; }
    /// <summary>Animated speed points; empty for constant speed. <see cref="PlaybackSpeed"/> holds their average.</summary>
    public List<VideoSpeedRampPoint> SpeedRamp { get; set; } = [];
    public bool ReverseEmbeddedAudio { get; set; } = true;
    /// <summary>Timeline length of image, title, and subtitle clips.</summary>
    public double DurationSeconds { get; set; } = VideoTimelineEditing.DefaultStillDurationSeconds;
    public double Opacity { get; set; } = 1;
    public List<VideoOpacityKeyframe> OpacityKeyframes { get; set; } = [];
    public double Volume { get; set; } = 1;
    public List<VideoClipVolumeKeyframe> VolumeKeyframes { get; set; } = [];
    public double EmbeddedAudioBalance { get; set; }
    public List<VideoClipBalanceKeyframe> EmbeddedAudioBalanceKeyframes { get; set; } = [];
    public double FadeInSeconds { get; set; }
    public double FadeOutSeconds { get; set; }
    public double TransitionInSeconds { get; set; }
    public double CropLeftPercent { get; set; }
    public double CropTopPercent { get; set; }
    public double CropRightPercent { get; set; }
    public double CropBottomPercent { get; set; }
    public List<VideoCropKeyframe> CropKeyframes { get; set; } = [];
    public double Exposure { get; set; }
    public double Contrast { get; set; }
    public double WhiteBalanceTemperature { get; set; }
    public double WhiteBalanceTint { get; set; }
    public double Saturation { get; set; } = 1;
    public double Gamma { get; set; } = 1;
    public VideoHslQualifier HslQualifier { get; set; } = new();
    public VideoShotMatch ShotMatch { get; set; } = new();
    public List<VideoColourGradingKeyframe> ColourGradingKeyframes { get; set; } = [];
    public List<VideoColourCurvePoint> MasterCurve { get; set; } = [new(0, 0), new(1, 1)];
    public List<VideoColourCurvePoint> RedCurve { get; set; } = [new(0, 0), new(1, 1)];
    public List<VideoColourCurvePoint> GreenCurve { get; set; } = [new(0, 0), new(1, 1)];
    public List<VideoColourCurvePoint> BlueCurve { get; set; } = [new(0, 0), new(1, 1)];
    public string? ColourLutPath { get; set; }
    public string? ColourSourceDescription { get; set; }
    public bool ChromaKeyEnabled { get; set; }
    public List<VideoChromaKeyEnabledKeyframe> ChromaKeyEnabledKeyframes { get; set; } = [];
    public uint ChromaKeyColour { get; set; } = 0xFF00FF00;
    public List<VideoChromaKeyColourKeyframe> ChromaKeyColourKeyframes { get; set; } = [];
    public double ChromaKeyTolerance { get; set; } = 0.1;
    public List<VideoChromaKeyKeyframe> ChromaKeyKeyframes { get; set; } = [];
    public bool ChromaKeyFeather { get; set; } = true;
    public List<VideoChromaKeyFeatherKeyframe> ChromaKeyFeatherKeyframes { get; set; } = [];
    public double ChromaKeySpillSuppression { get; set; }
    public List<VideoChromaKeySpillKeyframe> ChromaKeySpillKeyframes { get; set; } = [];
    public double BlurAmount { get; set; }
    public List<VideoBlurKeyframe> BlurKeyframes { get; set; } = [];
    public double SharpenAmount { get; set; }
    public List<VideoSharpenKeyframe> SharpenKeyframes { get; set; } = [];
    public List<VideoRollingShutterKeyframe> RollingShutterProfile { get; set; } = [];
    public double VignetteAmount { get; set; }
    public List<VideoVignetteKeyframe> VignetteKeyframes { get; set; } = [];
    public VideoMaskShape MaskShape { get; set; }
    public double MaskX { get; set; } = 0.5;
    public double MaskY { get; set; } = 0.5;
    public double MaskWidth { get; set; } = 1;
    public double MaskHeight { get; set; } = 1;
    public double MaskRotationDegrees { get; set; }
    public bool MaskInverted { get; set; }
    public List<VideoMaskShapeKeyframe> MaskShapeKeyframes { get; set; } = [];
    public List<VideoMaskInversionKeyframe> MaskInversionKeyframes { get; set; } = [];
    public double MaskFeather { get; set; }
    public List<VideoMaskFeatherKeyframe> MaskFeatherKeyframes { get; set; } = [];
    public List<VideoMaskKeyframe> MaskKeyframes { get; set; } = [];
    public double X { get; set; } = 0.5;
    public double Y { get; set; } = 0.5;
    public double Scale { get; set; } = 1;
    public double RotationDegrees { get; set; }
    public bool FlipHorizontal { get; set; }
    public bool FlipVertical { get; set; }
    public List<VideoClipFlipKeyframe> FlipKeyframes { get; set; } = [];
    public List<VideoTransformKeyframe> TransformKeyframes { get; set; } = [];
    public string Text { get; set; } = string.Empty;
    public string FontFamily { get; set; } = "Segoe UI";
    /// <summary>Font size in pixels relative to a 1080-pixel-high frame.</summary>
    public double FontSize { get; set; } = 72;
    public uint Colour { get; set; } = 0xFFFFFFFF;
    public uint TextBackgroundColour { get; set; }
    /// <summary>Optional word-level styling and timing; empty for plain titles and subtitles.</summary>
    public List<SubtitleRun> SubtitleRuns { get; set; } = [];
    /// <summary>Colour of timed runs before their reveal time.</summary>
    public uint SubtitleUpcomingColour { get; set; } = SubtitleRichText.DefaultUpcomingColour;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InkObjectTracking? ObjectTracking { get; set; }
}

public sealed record VideoColourCurvePoint(double Input, double Output);

public sealed record TimelineClipLocation(TimelineTrackProject Track, TimelineClipProject Clip);

public static class VideoTimelineEditing
{
    public const double DefaultStillDurationSeconds = 5;
    public const double MaximumStillDurationSeconds = 3600;
    public const double MinimumScale = 0.05;
    public const double MaximumScale = 4;
    public const double MinimumFontSize = 8;
    public const double MaximumFontSize = 400;
    public const double MinimumPlaybackSpeed = 0.25;
    public const double MaximumPlaybackSpeed = 4;
    private const double Tolerance = 1e-6;

    public static IReadOnlyList<string> ImageExtensions { get; } =
        Array.AsReadOnly(new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp" });

    public static string NewTrackId() => $"track-{Guid.NewGuid():N}";

    public static string NewClipId() => $"clip-{Guid.NewGuid():N}";

    public static string KindLabel(TimelineTrackKind kind) => kind switch
    {
        TimelineTrackKind.Video => "Video",
        TimelineTrackKind.Image => "Image",
        TimelineTrackKind.Text => "Title",
        TimelineTrackKind.Subtitle => "Subtitle",
        TimelineTrackKind.Compound => "Compound",
        _ => kind.ToString(),
    };

    public static double GetStartSeconds(TimelineClipProject clip, double frameRate) =>
        (clip.StartFrame - 1) / frameRate;

    public static double GetDurationSeconds(TimelineClipProject clip, TimelineTrackKind kind)
    {
        if (kind != TimelineTrackKind.Video)
        {
            return clip.DurationSeconds;
        }

        double end = clip.SourceOutSeconds ?? clip.SourceDurationSeconds;
        return Math.Max(0, end - clip.SourceInSeconds) / clip.PlaybackSpeed;
    }

    public static AudioTrackProject CreatePreviewAudioProject(
        TimelineClipLocation active,
        bool originalPreview,
        bool hasSoloAudio,
        IReadOnlyList<AudioBusProject>? buses = null)
    {
        ArgumentNullException.ThrowIfNull(active);
        TimelineClipProject clip = active.Clip;
        bool muted = clip.IsReversed ||
            (!originalPreview && (active.Track.IsMuted || hasSoloAudio || clip.Volume <= 0 ||
                !AudioBuses.IsAudible(buses, active.Track.AudioBusId)));
        return new AudioTrackProject
        {
            AudioPath = clip.SourcePath,
            SourceInSeconds = clip.SourceInSeconds,
            SourceOutSeconds = clip.SourceOutSeconds,
            Volume = originalPreview ? 1 : clip.Volume,
            Balance = originalPreview ? 0 : clip.EmbeddedAudioBalance,
            FadeInSeconds = originalPreview ? 0 : clip.FadeInSeconds,
            FadeOutSeconds = originalPreview ? 0 : clip.FadeOutSeconds,
            TempoPercent = clip.PlaybackSpeed * 100,
            Muted = muted,
            BusId = originalPreview ? null : AudioBuses.Find(buses, active.Track.AudioBusId)?.Id,
        };
    }

    public static double GetEndSeconds(TimelineClipProject clip, TimelineTrackKind kind, double frameRate) =>
        GetStartSeconds(clip, frameRate) + GetDurationSeconds(clip, kind);

    public static double FrameToSeconds(int frameNumber, double frameRate) => (frameNumber - 1) / frameRate;

    public static TimelineTrackProject CreateTrack(IReadOnlyCollection<TimelineTrackProject> tracks, TimelineTrackKind kind)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        string label = KindLabel(kind);
        int number = tracks.Count(track => track.Kind == kind) + 1;
        while (tracks.Any(track => string.Equals(track.Name, $"{label} {number}", StringComparison.OrdinalIgnoreCase)))
        {
            number++;
        }

        return new TimelineTrackProject { Kind = kind, Name = $"{label} {number}" };
    }

    /// <summary>
    /// Inserts a track of the given kind. Text and subtitle tracks go above everything, images above
    /// the video tracks, and video tracks below existing video tracks, so overlays stay visible by default.
    /// </summary>
    public static int InsertTrack(List<TimelineTrackProject> tracks, TimelineTrackProject track, int? aboveIndex = null)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(track);
        int index;
        if (aboveIndex is int requested)
        {
            index = Math.Clamp(requested, 0, tracks.Count);
        }
        else
        {
            index = track.Kind switch
            {
                TimelineTrackKind.Text or TimelineTrackKind.Subtitle => 0,
                TimelineTrackKind.Image => FirstIndexOrCount(tracks, existing => existing.Kind == TimelineTrackKind.Video),
                _ => tracks.Count,
            };
        }

        tracks.Insert(index, track);
        return index;
    }

    public static bool IsRangeFree(
        TimelineTrackProject track,
        double startSeconds,
        double durationSeconds,
        double frameRate,
        TimelineClipProject? ignore = null)
    {
        ArgumentNullException.ThrowIfNull(track);
        double end = startSeconds + durationSeconds;
        return track.Clips.All(existing =>
            ReferenceEquals(existing, ignore) ||
            GetEndSeconds(existing, track.Kind, frameRate) <= startSeconds + Tolerance ||
            GetStartSeconds(existing, frameRate) >= end - Tolerance);
    }

    /// <summary>
    /// Places a clip at its start frame on the preferred track when free; otherwise on another unlocked
    /// track of the same kind, or on a new track inserted above the preferred one.
    /// </summary>
    public static TimelineTrackProject PlaceClip(
        List<TimelineTrackProject> tracks,
        TimelineTrackKind kind,
        TimelineTrackProject? preferred,
        TimelineClipProject clip,
        double frameRate)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(clip);
        double start = GetStartSeconds(clip, frameRate);
        double duration = GetDurationSeconds(clip, kind);
        IEnumerable<TimelineTrackProject> candidates = tracks.Where(track => track.Kind == kind && !track.IsLocked);
        if (preferred is { IsLocked: false } && preferred.Kind == kind)
        {
            candidates = candidates.Where(track => !ReferenceEquals(track, preferred)).Prepend(preferred);
        }

        TimelineTrackProject? target = candidates.FirstOrDefault(track => IsRangeFree(track, start, duration, frameRate));
        if (target is null)
        {
            target = CreateTrack(tracks, kind);
            int? above = preferred is not null && preferred.Kind == kind ? tracks.IndexOf(preferred) : null;
            InsertTrack(tracks, target, above is >= 0 ? above : null);
        }

        target.Clips.Add(clip);
        SortClips(target);
        return target;
    }

    public static bool TryMove(TimelineTrackProject track, TimelineClipProject clip, int startFrame, double frameRate)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(clip);
        if (track.IsLocked || startFrame < 1)
        {
            return false;
        }

        if (!IsRangeFree(track, FrameToSeconds(startFrame, frameRate), GetDurationSeconds(clip, track.Kind), frameRate, clip))
        {
            return false;
        }

        clip.StartFrame = startFrame;
        SortClips(track);
        return true;
    }

    /// <summary>Moves a clip to another track of the same kind, keeping its timing.</summary>
    public static bool TryMoveToTrack(TimelineTrackProject from, TimelineTrackProject to, TimelineClipProject clip, double frameRate)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(clip);
        if (ReferenceEquals(from, to) || from.Kind != to.Kind || from.IsLocked || to.IsLocked ||
            !IsRangeFree(to, GetStartSeconds(clip, frameRate), GetDurationSeconds(clip, from.Kind), frameRate))
        {
            return false;
        }

        from.Clips.Remove(clip);
        to.Clips.Add(clip);
        SortClips(to);
        return true;
    }

    public static bool TryTrimStart(TimelineTrackProject track, TimelineClipProject clip, int playheadFrame, double frameRate)
    {
        if (!TryGetOffset(track, clip, playheadFrame, frameRate, out double offset))
        {
            return false;
        }

        if (track.Kind == TimelineTrackKind.Compound &&
            clip.DurationSeconds - offset < 1 / frameRate - Tolerance)
        {
            return false;
        }

        if (track.Kind == TimelineTrackKind.Video)
        {
            double sourceOffset = VideoSpeedRamp.GetSourceElapsed(clip, offset);
            List<VideoSpeedRampPoint>? ramp = VideoSpeedRamp.Slice(
                clip, offset, GetDurationSeconds(clip, track.Kind));
            if (clip.IsReversed)
            {
                clip.SourceOutSeconds = (clip.SourceOutSeconds ?? clip.SourceDurationSeconds) - sourceOffset;
            }
            else
            {
                clip.SourceInSeconds += sourceOffset;
            }
            VideoSpeedRamp.Apply(clip, ramp);
        }
        else
        {
            clip.DurationSeconds -= offset;
            SubtitleRichText.ShiftEarlier(clip, offset);
            if (track.Kind == TimelineTrackKind.Compound)
            {
                clip.SourceInSeconds += offset;
            }
        }

        VideoTransformKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoCropKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoClipMask.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoMaskShapeKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoMaskInversionKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoMaskFeatherKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoClipFlipKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoOpacityKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoClipVolumeKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoClipBalanceKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoColourGradingKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoVignetteKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoBlurKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoSharpenKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoChromaKeyKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoChromaKeyEnabledKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoChromaKeyColourKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoChromaKeyFeatherKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        VideoChromaKeySpillKeyframes.TrimStart(clip, (int)Math.Round(offset * frameRate));
        clip.StartFrame = playheadFrame;
        ClampFades(clip, track.Kind);
        return true;
    }

    public static bool TryTrimEnd(TimelineTrackProject track, TimelineClipProject clip, int playheadFrame, double frameRate)
    {
        if (!TryGetOffset(track, clip, playheadFrame, frameRate, out double offset))
        {
            return false;
        }

        if (track.Kind == TimelineTrackKind.Compound && offset < 1 / frameRate - Tolerance)
        {
            return false;
        }

        if (track.Kind == TimelineTrackKind.Video)
        {
            double sourceOffset = VideoSpeedRamp.GetSourceElapsed(clip, offset);
            List<VideoSpeedRampPoint>? ramp = VideoSpeedRamp.Slice(clip, 0, offset);
            VideoSpeedRamp.Apply(clip, ramp);
            clip.SourceOutSeconds = clip.IsReversed
                ? clip.SourceOutSeconds ?? clip.SourceDurationSeconds
                : clip.SourceInSeconds + sourceOffset;
            if (clip.IsReversed)
            {
                clip.SourceInSeconds = clip.SourceOutSeconds.Value - sourceOffset;
            }
        }
        else
        {
            clip.DurationSeconds = offset;
            SubtitleRichText.ClampToDuration(clip, offset);
        }

        VideoTransformKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoCropKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoClipMask.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoMaskShapeKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoMaskInversionKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoMaskFeatherKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoClipFlipKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoOpacityKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoClipVolumeKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoClipBalanceKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoColourGradingKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoVignetteKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoBlurKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoSharpenKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoChromaKeyKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoChromaKeyEnabledKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoChromaKeyColourKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoChromaKeyFeatherKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        VideoChromaKeySpillKeyframes.TrimEnd(clip, (int)Math.Round(offset * frameRate));
        ClampFades(clip, track.Kind);
        return true;
    }

    /// <summary>Splits a clip at the playhead in place; the right-hand part stays on the same track.</summary>
    public static TimelineClipProject? Split(TimelineTrackProject track, TimelineClipProject clip, int playheadFrame, double frameRate)
    {
        if (!TryGetOffset(track, clip, playheadFrame, frameRate, out double offset))
        {
            return null;
        }

        if (track.Kind == TimelineTrackKind.Compound &&
            (offset < 1 / frameRate - Tolerance ||
             clip.DurationSeconds - offset < 1 / frameRate - Tolerance))
        {
            return null;
        }

        TimelineClipProject right = Clone(clip);
        right.Id = NewClipId();
        right.StartFrame = playheadFrame;
        right.TransitionInSeconds = 0;
        VideoTransformKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoCropKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoClipMask.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoMaskShapeKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoMaskInversionKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoMaskFeatherKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoClipFlipKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoOpacityKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoClipVolumeKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoClipBalanceKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoColourGradingKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoVignetteKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoBlurKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoSharpenKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoChromaKeyKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoChromaKeyEnabledKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoChromaKeyColourKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoChromaKeyFeatherKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        VideoChromaKeySpillKeyframes.Split(clip, right, (int)Math.Round(offset * frameRate));
        if (track.Kind == TimelineTrackKind.Video)
        {
            double sourceSplit = GetSourceBoundarySeconds(clip, FrameToSeconds(playheadFrame, frameRate), frameRate);
            double duration = GetDurationSeconds(clip, track.Kind);
            List<VideoSpeedRampPoint>? leftRamp = VideoSpeedRamp.Slice(clip, 0, offset);
            List<VideoSpeedRampPoint>? rightRamp = VideoSpeedRamp.Slice(clip, offset, duration);
            if (clip.IsReversed)
            {
                right.SourceOutSeconds = sourceSplit;
                clip.SourceInSeconds = sourceSplit;
            }
            else
            {
                right.SourceInSeconds = sourceSplit;
                clip.SourceOutSeconds = sourceSplit;
            }
            VideoSpeedRamp.Apply(clip, leftRamp);
            VideoSpeedRamp.Apply(right, rightRamp);
        }
        else
        {
            right.DurationSeconds = clip.DurationSeconds - offset;
            clip.DurationSeconds = offset;
            SubtitleRichText.ShiftEarlier(right, offset);
            SubtitleRichText.ClampToDuration(clip, offset);
            if (track.Kind == TimelineTrackKind.Compound)
            {
                right.SourceInSeconds += offset;
            }
        }

        clip.FadeOutSeconds = 0;
        right.FadeInSeconds = 0;
        ClampFades(clip, track.Kind);
        ClampFades(right, track.Kind);
        track.Clips.Add(right);
        SortClips(track);
        return right;
    }

    public static bool Delete(TimelineTrackProject track, TimelineClipProject clip)
    {
        ArgumentNullException.ThrowIfNull(track);
        return !track.IsLocked && track.Clips.Remove(clip);
    }

    /// <summary>Deletes a clip and closes the gap by moving later clips on the same track earlier.</summary>
    public static bool RippleDelete(TimelineTrackProject track, TimelineClipProject clip, double frameRate)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(clip);
        if (track.IsLocked || !track.Clips.Contains(clip))
        {
            return false;
        }

        double end = GetEndSeconds(clip, track.Kind, frameRate);
        int shift = (int)Math.Floor(GetDurationSeconds(clip, track.Kind) * frameRate + Tolerance);
        track.Clips.Remove(clip);
        foreach (TimelineClipProject later in track.Clips.Where(other => GetStartSeconds(other, frameRate) >= end - Tolerance))
        {
            later.StartFrame = Math.Max(1, later.StartFrame - shift);
        }

        SortClips(track);
        return true;
    }

    public static bool MoveTrack(List<TimelineTrackProject> tracks, TimelineTrackProject track, int direction)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        int index = tracks.IndexOf(track);
        int target = index + Math.Sign(direction);
        if (index < 0 || direction == 0 || target < 0 || target >= tracks.Count)
        {
            return false;
        }

        tracks.RemoveAt(index);
        tracks.Insert(target, track);
        return true;
    }

    public static TimelineClipLocation? FindClipAt(TimelineTrackProject track, double seconds, double frameRate)
    {
        ArgumentNullException.ThrowIfNull(track);
        TimelineClipProject? clip = track.Clips.FirstOrDefault(candidate =>
            GetStartSeconds(candidate, frameRate) <= seconds + Tolerance &&
            seconds < GetEndSeconds(candidate, track.Kind, frameRate) - Tolerance);
        return clip is null ? null : new TimelineClipLocation(track, clip);
    }

    public static TimelineClipLocation? FindClip(IEnumerable<TimelineTrackProject> tracks, string? clipId)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        if (clipId is null)
        {
            return null;
        }

        foreach (TimelineTrackProject track in tracks)
        {
            TimelineClipProject? clip = track.Clips.FirstOrDefault(candidate => candidate.Id == clipId);
            if (clip is not null)
            {
                return new TimelineClipLocation(track, clip);
            }
        }

        return null;
    }

    /// <summary>Returns the top-most visible video clip at the given time (tracks are ordered top to bottom).</summary>
    public static TimelineClipLocation? GetActiveVideoClip(IEnumerable<TimelineTrackProject> tracks, double seconds, double frameRate)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        foreach (TimelineTrackProject track in tracks)
        {
            if (track.Kind == TimelineTrackKind.Video && track.IsVisible && FindClipAt(track, seconds, frameRate) is { } location)
            {
                return location;
            }
        }

        return null;
    }

    /// <summary>Returns every visible video clip in bottom-to-top compositing order, expanding active dissolves.</summary>
    public static IReadOnlyList<TimelineClipLocation> GetVisibleVideoLayers(
        IReadOnlyList<TimelineTrackProject> tracks,
        double seconds,
        double frameRate,
        IReadOnlyList<VideoMulticamGroup>? multicamGroups = null) =>
        GetVisibleLayers(tracks, seconds, frameRate, multicamGroups)
            .Where(location => location.Track.Kind == TimelineTrackKind.Video)
            .ToArray();

    /// <summary>Returns visible image, title, and subtitle clips at the given time in drawing order (bottom track first).</summary>
    public static IReadOnlyList<TimelineClipLocation> GetVisibleOverlays(
        IReadOnlyList<TimelineTrackProject> tracks,
        double seconds,
        double frameRate)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        var overlays = new List<TimelineClipLocation>();
        for (int index = tracks.Count - 1; index >= 0; index--)
        {
            TimelineTrackProject track = tracks[index];
            if (track.Kind != TimelineTrackKind.Video && track.IsVisible && FindClipAt(track, seconds, frameRate) is { } location)
            {
                overlays.Add(location);
            }
        }

        return overlays;
    }

    /// <summary>
    /// Returns every visible clip at the given time, of any kind, in compositing order (bottom track first).
    /// Export uses this so video, image, title, and subtitle tracks stack as they are ordered on the timeline.
    /// </summary>
    public static IReadOnlyList<TimelineClipLocation> GetVisibleLayers(
        IReadOnlyList<TimelineTrackProject> tracks,
        double seconds,
        double frameRate,
        IReadOnlyList<VideoMulticamGroup>? multicamGroups = null)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        var layers = new List<TimelineClipLocation>();
        for (int index = tracks.Count - 1; index >= 0; index--)
        {
            TimelineTrackProject track = tracks[index];
            if (!track.IsVisible)
            {
                continue;
            }

            if (track.Kind == TimelineTrackKind.Video && VideoTransitions.GetAt(track, seconds, frameRate) is { } transition)
            {
                layers.Add(new TimelineClipLocation(track, transition.OutgoingClip));
                layers.Add(new TimelineClipLocation(track, transition.IncomingClip));
            }
            else if (FindClipAt(track, seconds, frameRate) is { } location)
            {
                layers.Add(location);
            }
        }

        return multicamGroups is { Count: > 0 }
            ? VideoMulticamEditing.FilterVisibleLayers(layers, multicamGroups, seconds, frameRate)
            : layers;
    }

    public static double GetSourceSeconds(TimelineClipProject clip, double timelineSeconds, double frameRate)
    {
        if (!clip.IsReversed)
        {
            return GetSourceBoundarySeconds(clip, timelineSeconds, frameRate);
        }

        // A reversed frame shows the source just before its boundary, one project frame's worth of source earlier.
        return VideoSpeedRamp.IsRamped(clip)
            ? GetSourceBoundarySeconds(clip, timelineSeconds + (1 / frameRate), frameRate)
            : GetSourceBoundarySeconds(clip, timelineSeconds, frameRate) - (clip.PlaybackSpeed / frameRate);
    }

    public static double GetSourceBoundarySeconds(TimelineClipProject clip, double timelineSeconds, double frameRate)
    {
        double elapsed = VideoSpeedRamp.GetSourceElapsed(clip, timelineSeconds - GetStartSeconds(clip, frameRate));
        return clip.IsReversed
            ? (clip.SourceOutSeconds ?? clip.SourceDurationSeconds) - elapsed
            : clip.SourceInSeconds + elapsed;
    }

    /// <summary>Timeline time at which a clip reaches a source time, following its speed ramp if it has one.</summary>
    public static double GetTimelineSecondsForSource(TimelineClipProject clip, double sourceSeconds, double frameRate)
    {
        double sourceElapsed = clip.IsReversed
            ? (clip.SourceOutSeconds ?? clip.SourceDurationSeconds) - sourceSeconds
            : sourceSeconds - clip.SourceInSeconds;
        return GetStartSeconds(clip, frameRate) + VideoSpeedRamp.GetTimelineElapsed(clip, sourceElapsed);
    }

    public static bool TrySetPlaybackSpeed(
        TimelineTrackProject track,
        TimelineClipProject clip,
        double speed,
        double frameRate)
    {
        if (!double.IsFinite(speed) || speed is < MinimumPlaybackSpeed or > MaximumPlaybackSpeed)
        {
            return false;
        }

        List<VideoSpeedRampPoint>? ramp = null;
        if (VideoSpeedRamp.IsRamped(clip))
        {
            // Changing the speed of a ramped clip rescales the ramp so its shape is kept.
            ramp = VideoSpeedRamp.Rescale(clip.SpeedRamp, speed);
            if (ramp is null)
            {
                return false;
            }
        }

        return TryApplyTiming(track, clip, speed, ramp, frameRate);
    }

    /// <summary>Replaces a video clip's speed ramp; an empty list keeps its current average as a constant speed.</summary>
    public static bool TrySetSpeedRamp(
        TimelineTrackProject track,
        TimelineClipProject clip,
        IReadOnlyList<VideoSpeedRampPoint> points,
        double frameRate)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (VideoSpeedRamp.ValidatePoints(points) is not null)
        {
            return false;
        }

        double speed = points.Count == 0 ? clip.PlaybackSpeed : VideoSpeedRamp.GetAverageSpeed(points);
        return TryApplyTiming(track, clip, speed, points.ToList(), frameRate);
    }

    private static bool TryApplyTiming(
        TimelineTrackProject track,
        TimelineClipProject clip,
        double speed,
        List<VideoSpeedRampPoint>? ramp,
        double frameRate)
    {
        if (track.IsLocked || track.Kind != TimelineTrackKind.Video || !track.Clips.Contains(clip) ||
            !double.IsFinite(speed) || speed is < MinimumPlaybackSpeed or > MaximumPlaybackSpeed ||
            !double.IsFinite(frameRate) || frameRate <= 0 ||
            !IsValidPlaybackDuration(clip, speed, frameRate) ||
            !IsRangeFree(track, GetStartSeconds(clip, frameRate), GetPlaybackDuration(clip, speed), frameRate, clip))
        {
            return false;
        }

        double previousDuration = GetDurationSeconds(clip, track.Kind);
        clip.PlaybackSpeed = speed;
        if (ramp is not null)
        {
            VideoSpeedRamp.Apply(clip, ramp);
        }
        double newDuration = GetDurationSeconds(clip, track.Kind);
        ClampFades(clip, track.Kind);
        if (newDuration < previousDuration - Tolerance)
        {
            int retainedFrames = (int)Math.Clamp(Math.Ceiling(newDuration * frameRate - Tolerance), 1, int.MaxValue);
            VideoTransformKeyframes.TrimEnd(clip, retainedFrames);
            VideoCropKeyframes.TrimEnd(clip, retainedFrames);
            VideoClipMask.TrimEnd(clip, retainedFrames);
            VideoMaskShapeKeyframes.TrimEnd(clip, retainedFrames);
            VideoMaskInversionKeyframes.TrimEnd(clip, retainedFrames);
            VideoMaskFeatherKeyframes.TrimEnd(clip, retainedFrames);
            VideoClipFlipKeyframes.TrimEnd(clip, retainedFrames);
            VideoOpacityKeyframes.TrimEnd(clip, retainedFrames);
            VideoClipVolumeKeyframes.TrimEnd(clip, retainedFrames);
            VideoClipBalanceKeyframes.TrimEnd(clip, retainedFrames);
            VideoColourGradingKeyframes.TrimEnd(clip, retainedFrames);
            VideoVignetteKeyframes.TrimEnd(clip, retainedFrames);
            VideoBlurKeyframes.TrimEnd(clip, retainedFrames);
            VideoSharpenKeyframes.TrimEnd(clip, retainedFrames);
            VideoChromaKeyKeyframes.TrimEnd(clip, retainedFrames);
            VideoChromaKeyEnabledKeyframes.TrimEnd(clip, retainedFrames);
            VideoChromaKeyColourKeyframes.TrimEnd(clip, retainedFrames);
            VideoChromaKeyFeatherKeyframes.TrimEnd(clip, retainedFrames);
            VideoChromaKeySpillKeyframes.TrimEnd(clip, retainedFrames);
        }
        VideoTransitions.ClearInvalid([track], frameRate);
        return true;
    }

    public static bool TrySetReversed(
        TimelineTrackProject track,
        TimelineClipProject clip,
        bool reversed,
        double frameRate)
    {
        if (track.IsLocked || track.Kind != TimelineTrackKind.Video || !track.Clips.Contains(clip) ||
            !double.IsFinite(frameRate) || frameRate <= 0)
        {
            return false;
        }

        clip.IsReversed = reversed;
        VideoTransitions.ClearInvalid([track], frameRate);
        return true;
    }

    /// <summary>Clip opacity at a timeline time, including fade-in and fade-out ramps.</summary>
    public static double GetOpacity(TimelineClipProject clip, TimelineTrackKind kind, double timelineSeconds, double frameRate)
    {
        double elapsed = timelineSeconds - GetStartSeconds(clip, frameRate);
        double remaining = GetDurationSeconds(clip, kind) - elapsed;
        if (elapsed < 0 || remaining <= 0)
        {
            return 0;
        }

        double opacity = VideoOpacityKeyframes.GetOpacityAtTime(clip, timelineSeconds, frameRate);
        if (clip.FadeInSeconds > 0 && elapsed < clip.FadeInSeconds)
        {
            opacity *= elapsed / clip.FadeInSeconds;
        }

        if (clip.FadeOutSeconds > 0 && remaining < clip.FadeOutSeconds)
        {
            opacity *= remaining / clip.FadeOutSeconds;
        }

        return Math.Clamp(opacity, 0, 1);
    }

    public static double GetOpacity(TimelineClipLocation location, double timelineSeconds, double frameRate) =>
        VideoTransitions.GetOpacity(location, timelineSeconds, frameRate);

    public static void ClampFades(TimelineClipProject clip, TimelineTrackKind kind)
    {
        ArgumentNullException.ThrowIfNull(clip);
        double duration = GetDurationSeconds(clip, kind);
        if (duration <= 0)
        {
            return;
        }

        clip.FadeInSeconds = Math.Clamp(clip.FadeInSeconds, 0, duration);
        clip.FadeOutSeconds = Math.Clamp(clip.FadeOutSeconds, 0, duration - clip.FadeInSeconds);
    }

    public static double GetTimelineEndSeconds(IEnumerable<TimelineTrackProject> tracks, double frameRate)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        double end = 0;
        foreach (TimelineTrackProject track in tracks)
        {
            foreach (TimelineClipProject clip in track.Clips)
            {
                end = Math.Max(end, GetEndSeconds(clip, track.Kind, frameRate));
            }
        }

        return end;
    }

    /// <summary>Sets the timeline length of a still, title, or subtitle clip when the new range stays free.</summary>
    public static bool TrySetStillDuration(TimelineTrackProject track, TimelineClipProject clip, double seconds, double frameRate)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(clip);
        if (track.IsLocked || track.Kind == TimelineTrackKind.Video ||
            !double.IsFinite(seconds) || seconds <= 0 ||
            seconds > (track.Kind == TimelineTrackKind.Compound
                ? CompoundTimelines.MaximumDurationSeconds
                : MaximumStillDurationSeconds) ||
            (track.Kind == TimelineTrackKind.Compound &&
                (seconds < 1 / frameRate - Tolerance ||
                 clip.SourceInSeconds + seconds > clip.SourceDurationSeconds + Tolerance)) ||
            !IsRangeFree(track, GetStartSeconds(clip, frameRate), seconds, frameRate, clip))
        {
            return false;
        }

        clip.DurationSeconds = seconds;
        SubtitleRichText.ClampToDuration(clip, seconds);
        VideoTransformKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoCropKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoClipMask.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoMaskShapeKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoMaskInversionKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoMaskFeatherKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoClipFlipKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoOpacityKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoClipVolumeKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoClipBalanceKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoColourGradingKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoVignetteKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoBlurKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoSharpenKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoChromaKeyKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoChromaKeyEnabledKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoChromaKeyColourKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoChromaKeyFeatherKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        VideoChromaKeySpillKeyframes.TrimEnd(clip, (int)Math.Ceiling((seconds * frameRate) - Tolerance));
        ClampFades(clip, track.Kind);
        return true;
    }

    /// <summary>
    /// Re-times clip start frames for a new project frame rate, keeping their start times as close as
    /// possible while never letting a clip start before the previous clip on its track ends.
    /// </summary>
    public static void RescaleFrameRate(IEnumerable<TimelineTrackProject> tracks, double oldFrameRate, double newFrameRate)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        if (oldFrameRate <= 0 || newFrameRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newFrameRate));
        }

        foreach (TimelineTrackProject track in tracks)
        {
            SortClips(track);
            double previousEnd = 0;
            foreach (TimelineClipProject clip in track.Clips)
            {
                double start = (clip.StartFrame - 1) / oldFrameRate;
                int rounded = (int)Math.Round(start * newFrameRate, MidpointRounding.AwayFromZero);
                int earliest = (int)Math.Ceiling(previousEnd * newFrameRate - Tolerance);
                clip.StartFrame = Math.Max(rounded, earliest) + 1;
                foreach (VideoTransformKeyframe keyframe in clip.TransformKeyframes)
                {
                    keyframe.FrameOffset = (int)Math.Round(keyframe.FrameOffset * newFrameRate / oldFrameRate);
                }
                clip.TransformKeyframes = clip.TransformKeyframes
                    .OrderBy(keyframe => keyframe.FrameOffset)
                    .GroupBy(keyframe => keyframe.FrameOffset)
                    .Select(group => group.Last())
                    .ToList();
                VideoCropKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoClipMask.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoMaskShapeKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoMaskInversionKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoMaskFeatherKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoClipFlipKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoOpacityKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoClipVolumeKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoClipBalanceKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoColourGradingKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoVignetteKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoBlurKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoSharpenKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoChromaKeyKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoChromaKeyEnabledKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoChromaKeyColourKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoChromaKeyFeatherKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                VideoChromaKeySpillKeyframes.RescaleFrameRate(clip, oldFrameRate, newFrameRate);
                previousEnd = GetEndSeconds(clip, track.Kind, newFrameRate);
            }
        }
    }

    public static void SortClips(TimelineTrackProject track)
    {
        ArgumentNullException.ThrowIfNull(track);
        track.Clips.Sort((first, second) => first.StartFrame.CompareTo(second.StartFrame));
    }

    public static TimelineTrackProject Clone(TimelineTrackProject track) => new()
    {
        Id = track.Id,
        Kind = track.Kind,
        Name = track.Name,
        IsVisible = track.IsVisible,
        IsLocked = track.IsLocked,
        IsMuted = track.IsMuted,
        AudioBusId = track.AudioBusId,
        Clips = track.Clips.Select(Clone).ToList(),
    };

    public static TimelineClipProject CopyForPlacement(TimelineClipProject source, int startFrame)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (startFrame < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(startFrame));
        }

        TimelineClipProject copy = Clone(source);
        copy.Id = Guid.NewGuid().ToString("N");
        copy.StartFrame = startFrame;
        copy.TransitionInSeconds = 0;
        copy.ObjectTracking = null;
        return copy;
    }

    public static TimelineClipProject Clone(TimelineClipProject clip) => new()
    {
        Id = clip.Id,
        StartFrame = clip.StartFrame,
        SourcePath = clip.SourcePath,
        SourceTransfer = clip.SourceTransfer,
        NestedName = clip.NestedName,
        NestedProject = clip.NestedProject is null ? null : CompoundTimelines.Clone(clip.NestedProject),
        ProxyPath = clip.ProxyPath,
        UseProxy = clip.UseProxy,
        ProxySourceLength = clip.ProxySourceLength,
        ProxySourceLastWriteUtcTicks = clip.ProxySourceLastWriteUtcTicks,
        SourceInSeconds = clip.SourceInSeconds,
        SourceOutSeconds = clip.SourceOutSeconds,
        SourceDurationSeconds = clip.SourceDurationSeconds,
        PlaybackSpeed = clip.PlaybackSpeed,
        IsReversed = clip.IsReversed,
        SpeedRamp = clip.SpeedRamp?.ToList() ?? [],
        ReverseEmbeddedAudio = clip.ReverseEmbeddedAudio,
        DurationSeconds = clip.DurationSeconds,
        Opacity = clip.Opacity,
        OpacityKeyframes = VideoOpacityKeyframes.CloneKeys(clip.OpacityKeyframes),
        Volume = clip.Volume,
        VolumeKeyframes = VideoClipVolumeKeyframes.CloneKeys(clip.VolumeKeyframes),
        EmbeddedAudioBalance = clip.EmbeddedAudioBalance,
        EmbeddedAudioBalanceKeyframes = VideoClipBalanceKeyframes.CloneKeys(clip.EmbeddedAudioBalanceKeyframes),
        FadeInSeconds = clip.FadeInSeconds,
        FadeOutSeconds = clip.FadeOutSeconds,
        TransitionInSeconds = clip.TransitionInSeconds,
        CropLeftPercent = clip.CropLeftPercent,
        CropTopPercent = clip.CropTopPercent,
        CropRightPercent = clip.CropRightPercent,
        CropBottomPercent = clip.CropBottomPercent,
        CropKeyframes = VideoCropKeyframes.CloneKeys(clip.CropKeyframes),
        Exposure = clip.Exposure,
        Contrast = clip.Contrast,
        WhiteBalanceTemperature = clip.WhiteBalanceTemperature,
        WhiteBalanceTint = clip.WhiteBalanceTint,
        Saturation = clip.Saturation,
        Gamma = clip.Gamma,
        HslQualifier = clip.HslQualifier with { },
        ShotMatch = clip.ShotMatch with { },
        ColourGradingKeyframes = VideoColourGradingKeyframes.CloneKeys(clip.ColourGradingKeyframes),
        MasterCurve = clip.MasterCurve?.ToList() ?? [],
        RedCurve = clip.RedCurve?.ToList() ?? [],
        GreenCurve = clip.GreenCurve?.ToList() ?? [],
        BlueCurve = clip.BlueCurve?.ToList() ?? [],
        ColourLutPath = clip.ColourLutPath,
        ColourSourceDescription = clip.ColourSourceDescription,
        ChromaKeyEnabled = clip.ChromaKeyEnabled,
        ChromaKeyEnabledKeyframes = VideoChromaKeyEnabledKeyframes.CloneKeys(clip.ChromaKeyEnabledKeyframes),
        ChromaKeyColour = clip.ChromaKeyColour,
        ChromaKeyColourKeyframes = VideoChromaKeyColourKeyframes.CloneKeys(clip.ChromaKeyColourKeyframes),
        ChromaKeyTolerance = clip.ChromaKeyTolerance,
        ChromaKeyKeyframes = VideoChromaKeyKeyframes.CloneKeys(clip.ChromaKeyKeyframes),
        ChromaKeyFeather = clip.ChromaKeyFeather,
        ChromaKeyFeatherKeyframes = VideoChromaKeyFeatherKeyframes.CloneKeys(clip.ChromaKeyFeatherKeyframes),
        ChromaKeySpillSuppression = clip.ChromaKeySpillSuppression,
        ChromaKeySpillKeyframes = VideoChromaKeySpillKeyframes.CloneKeys(clip.ChromaKeySpillKeyframes),
        BlurAmount = clip.BlurAmount,
        BlurKeyframes = VideoBlurKeyframes.CloneKeys(clip.BlurKeyframes),
        SharpenAmount = clip.SharpenAmount,
        SharpenKeyframes = VideoSharpenKeyframes.CloneKeys(clip.SharpenKeyframes),
        RollingShutterProfile = VideoRollingShutter.CloneProfile(clip.RollingShutterProfile),
        VignetteAmount = clip.VignetteAmount,
        VignetteKeyframes = VideoVignetteKeyframes.CloneKeys(clip.VignetteKeyframes),
        MaskShape = clip.MaskShape,
        MaskX = clip.MaskX,
        MaskY = clip.MaskY,
        MaskWidth = clip.MaskWidth,
        MaskHeight = clip.MaskHeight,
        MaskRotationDegrees = clip.MaskRotationDegrees,
        MaskInverted = clip.MaskInverted,
        MaskShapeKeyframes = VideoMaskShapeKeyframes.CloneKeys(clip.MaskShapeKeyframes),
        MaskInversionKeyframes = VideoMaskInversionKeyframes.CloneKeys(clip.MaskInversionKeyframes),
        MaskFeather = clip.MaskFeather,
        MaskFeatherKeyframes = VideoMaskFeatherKeyframes.CloneKeys(clip.MaskFeatherKeyframes),
        MaskKeyframes = clip.MaskKeyframes.Select(key => new VideoMaskKeyframe
        {
            FrameOffset = key.FrameOffset,
            X = key.X,
            Y = key.Y,
            Width = key.Width,
            Height = key.Height,
            RotationDegrees = key.RotationDegrees,
        }).ToList(),
        X = clip.X,
        Y = clip.Y,
        Scale = clip.Scale,
        RotationDegrees = clip.RotationDegrees,
        FlipHorizontal = clip.FlipHorizontal,
        FlipVertical = clip.FlipVertical,
        FlipKeyframes = VideoClipFlipKeyframes.CloneKeys(clip.FlipKeyframes),
        TransformKeyframes = VideoTransformKeyframes.CloneKeys(clip.TransformKeyframes),
        Text = clip.Text,
        FontFamily = clip.FontFamily,
        FontSize = clip.FontSize,
        Colour = clip.Colour,
        TextBackgroundColour = clip.TextBackgroundColour,
        SubtitleRuns = SubtitleRichText.CloneRuns(clip.SubtitleRuns ?? []),
        SubtitleUpcomingColour = clip.SubtitleUpcomingColour,
        ObjectTracking = clip.ObjectTracking is null ? null : InkObjectMotion.Clone(clip.ObjectTracking),
    };

    /// <summary>Validates a timeline, returning an error message or null when it is valid.</summary>
    public static string? Validate(IReadOnlyList<TimelineTrackProject>? tracks, double frameRate)
    {
        if (tracks is null || tracks.Any(track => track is null || track.Clips is null))
        {
            return "Timeline tracks are missing.";
        }

        if (tracks.Any(track => string.IsNullOrWhiteSpace(track.Id) || string.IsNullOrWhiteSpace(track.Name) ||
                track.Name.Length > 64 || !Enum.IsDefined(track.Kind)) ||
            tracks.Select(track => track.Id).Distinct(StringComparer.Ordinal).Count() != tracks.Count)
        {
            return "Timeline tracks must have unique ids, a name, and a supported kind.";
        }

        List<TimelineClipProject> clips = tracks.SelectMany(track => track.Clips).ToList();
        if (clips.Any(clip => clip is null || string.IsNullOrWhiteSpace(clip.Id)) ||
            clips.Select(clip => clip.Id).Distinct(StringComparer.Ordinal).Count() != clips.Count)
        {
            return "Timeline clips must have unique ids.";
        }

        foreach (TimelineTrackProject track in tracks)
        {
            foreach (TimelineClipProject clip in track.Clips)
            {
                if (!IsValidClip(clip, track.Kind))
                {
                    return $"A clip on {track.Name} has invalid timing, source, or styling.";
                }

                if (track.Kind is TimelineTrackKind.Video or TimelineTrackKind.Compound &&
                    clip.SourceDurationSeconds > 0 &&
                    GetDurationSeconds(clip, track.Kind) < (1 / frameRate) - Tolerance)
                {
                    return $"A video or compound clip on {track.Name} must span at least one project frame.";
                }

                if (VideoTransformKeyframes.Validate(clip, track.Kind, frameRate) is string keyframeError)
                {
                    return keyframeError;
                }

                if (VideoOpacityKeyframes.Validate(clip, track.Kind, frameRate) is string opacityError)
                {
                    return opacityError;
                }

                if (VideoClipVolumeKeyframes.Validate(clip, track.Kind, frameRate) is string volumeKeyframeError)
                {
                    return volumeKeyframeError;
                }
                if (VideoClipBalanceKeyframes.Validate(clip, track.Kind, frameRate) is string balanceKeyframeError)
                {
                    return balanceKeyframeError;
                }

                if (VideoColourGradingKeyframes.Validate(clip, track.Kind, frameRate) is string gradingKeyframeError)
                {
                    return gradingKeyframeError;
                }

                if (VideoVignetteKeyframes.Validate(clip, track.Kind, frameRate) is string vignetteKeyframeError)
                {
                    return vignetteKeyframeError;
                }

                if (VideoBlurKeyframes.Validate(clip, track.Kind, frameRate) is string blurKeyframeError)
                {
                    return blurKeyframeError;
                }

                if (VideoSharpenKeyframes.Validate(clip, track.Kind, frameRate) is string sharpenKeyframeError)
                {
                    return sharpenKeyframeError;
                }

                if (VideoChromaKeyKeyframes.Validate(clip, track.Kind, frameRate) is string chromaKeyKeyframeError)
                {
                    return chromaKeyKeyframeError;
                }
                if (VideoChromaKeyEnabledKeyframes.Validate(clip, track.Kind, frameRate) is string chromaKeyEnabledKeyframeError)
                {
                    return chromaKeyEnabledKeyframeError;
                }
                if (VideoClipFlipKeyframes.Validate(clip, track.Kind, frameRate) is string flipKeyframeError)
                {
                    return flipKeyframeError;
                }
                if (VideoChromaKeyColourKeyframes.Validate(clip, track.Kind, frameRate) is string chromaKeyColourKeyframeError)
                {
                    return chromaKeyColourKeyframeError;
                }
                if (VideoChromaKeyFeatherKeyframes.Validate(clip, track.Kind, frameRate) is string chromaKeyFeatherKeyframeError)
                {
                    return chromaKeyFeatherKeyframeError;
                }

                if (VideoCrop.Validate(clip, track.Kind, frameRate) is string cropError)
                {
                    return cropError;
                }

                if (VideoColourGrading.Validate(clip, track.Kind) is string colourError)
                {
                    return colourError;
                }

                if (VideoChromaKey.Validate(clip, track.Kind) is string chromaKeyError)
                {
                    return chromaKeyError;
                }
                if (VideoChromaKeySpillKeyframes.Validate(clip, track.Kind, frameRate) is string chromaKeySpillError)
                {
                    return chromaKeySpillError;
                }
                try
                {
                    VideoRollingShutter.ValidateProfile(clip.RollingShutterProfile);
                    if (clip.RollingShutterProfile.Count > 0 && track.Kind != TimelineTrackKind.Video)
                    {
                        return "Rolling-shutter correction is supported only for video clips.";
                    }
                }
                catch (InvalidDataException ex)
                {
                    return ex.Message;
                }

                if (VideoBlurEffect.Validate(clip, track.Kind) is string blurError)
                {
                    return blurError;
                }

                if (VideoSharpen.Validate(clip, track.Kind) is string sharpenError)
                {
                    return sharpenError;
                }

                if (VideoVignette.Validate(clip, track.Kind) is string vignetteError)
                {
                    return vignetteError;
                }

                if (VideoClipMask.Validate(clip, track.Kind, frameRate) is string maskError)
                {
                    return maskError;
                }
                if (VideoMaskFeatherKeyframes.Validate(clip, track.Kind, frameRate) is string maskFeatherError)
                {
                    return maskFeatherError;
                }
                if (VideoMaskInversionKeyframes.Validate(clip, track.Kind, frameRate) is string maskInversionError)
                {
                    return maskInversionError;
                }
                if (VideoMaskShapeKeyframes.Validate(clip, track.Kind, frameRate) is string maskShapeKeyframeError)
                {
                    return maskShapeKeyframeError;
                }
            }

            TimelineClipProject[] ordered = track.Clips.OrderBy(clip => clip.StartFrame).ToArray();
            for (int index = 1; index < ordered.Length; index++)
            {
                if (GetEndSeconds(ordered[index - 1], track.Kind, frameRate) > GetStartSeconds(ordered[index], frameRate) + Tolerance)
                {
                    return $"Clips on {track.Name} overlap.";
                }
            }

            if (VideoTransitions.Validate(track, frameRate) is string transitionError)
            {
                return transitionError;
            }
        }

        return null;
    }

    private static bool IsValidClip(TimelineClipProject clip, TimelineTrackKind kind)
    {
        if (kind != TimelineTrackKind.Compound && (clip.NestedName is not null || clip.NestedProject is not null))
        {
            return false;
        }

        bool common = clip.StartFrame >= 1 &&
            Enum.IsDefined(clip.SourceTransfer) &&
            (kind == TimelineTrackKind.Video || clip.SourceTransfer == VideoSourceTransferOverride.Auto) &&
            IsUnit(clip.Opacity) &&
            IsFiniteNonNegative(clip.FadeInSeconds) &&
            IsFiniteNonNegative(clip.FadeOutSeconds) &&
            IsUnit(clip.X) &&
            IsUnit(clip.Y) &&
            double.IsFinite(clip.RotationDegrees) &&
            clip.RotationDegrees is >= -180 and <= 180 &&
            (kind is TimelineTrackKind.Text or TimelineTrackKind.Subtitle || clip.SubtitleRuns is { Count: 0 });
        if (!common)
        {
            return false;
        }

        switch (kind)
        {
            case TimelineTrackKind.Video:
                double sourceEnd = clip.SourceOutSeconds ?? clip.SourceDurationSeconds;
                if (clip.ObjectTracking is not null) return false;
                return !string.IsNullOrWhiteSpace(clip.SourcePath) &&
                    IsUnit(clip.Volume) &&
                    double.IsFinite(clip.EmbeddedAudioBalance) &&
                    clip.EmbeddedAudioBalance is >= -1 and <= 1 &&
                    IsFiniteNonNegative(clip.SourceInSeconds) &&
                    IsFiniteNonNegative(clip.SourceDurationSeconds) &&
                    double.IsFinite(clip.PlaybackSpeed) &&
                    clip.PlaybackSpeed is >= MinimumPlaybackSpeed and <= MaximumPlaybackSpeed &&
                    VideoSpeedRamp.IsValid(clip) &&
                    double.IsFinite(sourceEnd) &&
                    // An unprobed source with no out point is allowed; its length is resolved when the media opens.
                    ((clip.SourceOutSeconds is null && clip.SourceDurationSeconds == 0) || sourceEnd > clip.SourceInSeconds) &&
                    (clip.SourceDurationSeconds == 0 || sourceEnd <= clip.SourceDurationSeconds + Tolerance) &&
                    double.IsFinite(clip.TransitionInSeconds) && clip.TransitionInSeconds >= 0 &&
                    double.IsFinite(clip.Scale) && clip.Scale is >= MinimumScale and <= MaximumScale;
            case TimelineTrackKind.Image:
                return clip.ObjectTracking is null &&
                    !string.IsNullOrWhiteSpace(clip.SourcePath) &&
                    clip.TransitionInSeconds == 0 &&
                    IsValidStillDuration(clip.DurationSeconds) &&
                    double.IsFinite(clip.Scale) &&
                    clip.Scale is >= MinimumScale and <= MaximumScale;
            case TimelineTrackKind.Text:
            case TimelineTrackKind.Subtitle:
                return !string.IsNullOrWhiteSpace(clip.Text) &&
                    clip.TransitionInSeconds == 0 &&
                    clip.Text.Length <= 2048 &&
                    IsValidStillDuration(clip.DurationSeconds) &&
                    !string.IsNullOrWhiteSpace(clip.FontFamily) &&
                    clip.FontFamily.Length <= 128 &&
                    double.IsFinite(clip.FontSize) &&
                    clip.FontSize is >= MinimumFontSize and <= MaximumFontSize &&
                    SubtitleRichText.IsValid(clip, kind) &&
                    (clip.ObjectTracking is null || InkObjectMotion.IsValid(clip.ObjectTracking));
            case TimelineTrackKind.Compound:
                return clip.NestedProject is not null &&
                    !string.IsNullOrWhiteSpace(clip.NestedName) && clip.NestedName.Length <= 64 &&
                    clip.SourcePath is null && clip.ProxyPath is null && !clip.UseProxy &&
                    clip.ObjectTracking is null && clip.SourceOutSeconds is null &&
                    double.IsFinite(clip.SourceInSeconds) && clip.SourceInSeconds >= 0 &&
                    double.IsFinite(clip.SourceDurationSeconds) &&
                    clip.SourceDurationSeconds is > 0 and <= CompoundTimelines.MaximumDurationSeconds &&
                    double.IsFinite(clip.DurationSeconds) && clip.DurationSeconds > 0 &&
                    clip.SourceInSeconds + clip.DurationSeconds <= clip.SourceDurationSeconds + Tolerance &&
                    IsUnit(clip.Volume) &&
                    clip.PlaybackSpeed == 1 && !clip.IsReversed && clip.SpeedRamp is { Count: 0 } &&
                    clip.TransitionInSeconds == 0 &&
                    clip.X == 0.5 && clip.Y == 0.5 && clip.Scale == 1 &&
                    clip.RotationDegrees == 0 && !clip.FlipHorizontal && !clip.FlipVertical &&
                    VideoColourGrading.IsNeutral(clip) && string.IsNullOrWhiteSpace(clip.ColourLutPath) &&
                    !clip.ChromaKeyEnabled && clip.BlurAmount == 0 && clip.SharpenAmount == 0 &&
                    clip.VignetteAmount == 0;
            default:
                return clip.ObjectTracking is null;
        }
    }

    private static bool TryGetOffset(
        TimelineTrackProject track,
        TimelineClipProject clip,
        int playheadFrame,
        double frameRate,
        out double offset)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(clip);
        offset = FrameToSeconds(playheadFrame, frameRate) - GetStartSeconds(clip, frameRate);
        return !track.IsLocked &&
            track.Clips.Contains(clip) &&
            offset > Tolerance &&
            offset < GetDurationSeconds(clip, track.Kind) - Tolerance;
    }

    private static bool IsValidStillDuration(double seconds) =>
        double.IsFinite(seconds) && seconds > 0 && seconds <= MaximumStillDurationSeconds;

    private static bool IsValidPlaybackDuration(TimelineClipProject clip, double speed, double frameRate)
    {
        double sourceDuration = Math.Max(0, (clip.SourceOutSeconds ?? clip.SourceDurationSeconds) - clip.SourceInSeconds);
        return sourceDuration == 0 || sourceDuration / speed >= (1 / frameRate) - Tolerance;
    }

    private static double GetPlaybackDuration(TimelineClipProject clip, double speed) =>
        Math.Max(0, (clip.SourceOutSeconds ?? clip.SourceDurationSeconds) - clip.SourceInSeconds) / speed;

    private static bool IsUnit(double value) => double.IsFinite(value) && value is >= 0 and <= 1;

    private static bool IsFiniteNonNegative(double value) => double.IsFinite(value) && value >= 0;

    private static int FirstIndexOrCount(List<TimelineTrackProject> tracks, Func<TimelineTrackProject, bool> predicate)
    {
        int index = tracks.FindIndex(track => predicate(track));
        return index < 0 ? tracks.Count : index;
    }
}
