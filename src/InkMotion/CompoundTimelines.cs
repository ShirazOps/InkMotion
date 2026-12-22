namespace InkMotion;

public static class CompoundTimelines
{
    public const int MaximumDepth = 4;
    public const double MaximumDurationSeconds = 24 * 60 * 60;

    public static EditorProject Clone(EditorProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return new EditorProject
        {
            Version = project.Version,
            FrameRate = project.FrameRate,
            CanvasSize = project.CanvasSize,
            Colour = project.Colour,
            VideoPath = project.VideoPath,
            VideoTracks = project.VideoTracks.Select(VideoTimelineEditing.Clone).ToList(),
            VideoMulticamGroups = project.VideoMulticamGroups.Select(VideoMulticamEditing.Clone).ToList(),
            Markers = project.Markers.Select(TimelineMarkers.Clone).ToList(),
            AudioPath = project.AudioPath,
            AudioVolume = project.AudioVolume,
            AudioMuted = project.AudioMuted,
            AudioTracks = project.AudioTracks.Select(AudioClipEditing.Clone).ToList(),
            AudioMixLayout = project.AudioMixLayout,
            AudioBuses = project.AudioBuses.Select(AudioBuses.Clone).ToList(),
            InkLayers = project.InkLayers.Select(InkEditing.CloneLayer).ToList(),
            InkLayerGroups = project.InkLayerGroups.Select(InkLayerGrouping.Clone).ToList(),
            CharacterRig = project.CharacterRig is null ? null : InkCharacterRigs.Clone(project.CharacterRig),
            ActiveInkLayerId = project.ActiveInkLayerId,
            CompositeGraph = project.CompositeGraph is null ? null : InkCompositeGraphs.Clone(project.CompositeGraph),
            SelectedFrameIndex = project.SelectedFrameIndex,
            Frames = project.Frames.Select(frame => InkEditing.Clone(frame, preserveDrawingLink: true)).ToList(),
        };
    }

    public static IEnumerable<EditorProject> Projects(EditorProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var pending = new Stack<EditorProject>();
        var visited = new HashSet<EditorProject>(ReferenceEqualityComparer.Instance);
        pending.Push(project);
        while (pending.TryPop(out EditorProject? current))
        {
            if (!visited.Add(current))
            {
                throw new InvalidDataException("Compound timelines cannot contain cycles or share mutable projects.");
            }

            yield return current;
            foreach (EditorProject nested in current.VideoTracks.SelectMany(track => track.Clips)
                .Select(clip => clip.NestedProject).OfType<EditorProject>())
            {
                pending.Push(nested);
            }
        }
    }

    public static IEnumerable<string> ReferencedPaths(EditorProject project) =>
        Projects(project).SelectMany(current =>
            current.AudioTracks.Select(track => track.AudioPath)
                .Concat(current.VideoTracks.SelectMany(track => track.Clips)
                    .SelectMany(clip => new[] { clip.SourcePath, clip.ProxyPath, clip.ColourLutPath })))
            .OfType<string>()
            .Where(path => !string.IsNullOrWhiteSpace(path));

    public static int Depth(EditorProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.VideoTracks.SelectMany(track => track.Clips)
            .Select(clip => clip.NestedProject is null ? 0 : 1 + Depth(clip.NestedProject))
            .DefaultIfEmpty(0)
            .Max();
    }

    public static double GetAudioGain(TimelineClipProject clip, double elapsedSeconds)
    {
        ArgumentNullException.ThrowIfNull(clip);
        double remaining = clip.DurationSeconds - elapsedSeconds;
        if (elapsedSeconds < 0 || remaining <= 0)
        {
            return 0;
        }

        double gain = clip.Volume;
        if (clip.FadeInSeconds > 0 && elapsedSeconds < clip.FadeInSeconds)
        {
            gain *= elapsedSeconds / clip.FadeInSeconds;
        }
        if (clip.FadeOutSeconds > 0 && remaining < clip.FadeOutSeconds)
        {
            gain *= remaining / clip.FadeOutSeconds;
        }
        return gain;
    }

    public static string? TryCreateTrack(
        EditorProject project, string trackId, int ancestorDepth, out TimelineTrackProject? compoundTrack) =>
        TryCreateTracks(project, [trackId], ancestorDepth, out compoundTrack);

    public static string? TryCreateTracks(
        EditorProject project, string[] trackIds, int ancestorDepth,
        out TimelineTrackProject? compoundTrack)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(trackIds);
        compoundTrack = null;
        var ids = trackIds.ToHashSet(StringComparer.Ordinal);
        List<TimelineTrackProject> tracks = project.VideoTracks.Where(track => ids.Contains(track.Id)).ToList();
        if (tracks.Count == 0 || tracks.Count != trackIds.Length || tracks.Count != ids.Count ||
            tracks.Any(track => track.IsLocked || track.Clips.Count == 0))
        {
            return "Select unlocked tracks containing at least one clip each.";
        }

        TimelineTrackProject firstTrack = tracks[0];
        if (project.VideoTracks.IndexOf(tracks[^1]) - project.VideoTracks.IndexOf(firstTrack) + 1 != tracks.Count)
        {
            return "Select adjacent tracks to preserve their stacking order.";
        }

        if (project.VideoMulticamGroups.Any(group => group.Angles.Any(angle => ids.Contains(angle.TrackId))))
        {
            return "Remove the selected tracks from their multicamera groups before creating a compound.";
        }

        var clips = tracks.SelectMany(track => track.Clips.Select(clip => new TimelineClipLocation(track, clip))).ToList();
        var clipIds = clips.Select(location => location.Clip.Id).ToHashSet(StringComparer.Ordinal);
        bool hasDependentTracking =
            clips.Any(location => location.Clip.ObjectTracking is not null) ||
            project.VideoTracks.SelectMany(item => item.Clips)
                .Any(clip => clip.ObjectTracking is { } tracking && clipIds.Contains(tracking.SourceClipId)) ||
            project.InkLayers.Any(layer =>
                (layer.ObjectTracking is { } tracking && clipIds.Contains(tracking.SourceClipId)) ||
                (layer.AutoMatte is { } matte && clipIds.Contains(matte.SourceClipId))) ||
            project.Frames.SelectMany(frame => frame.TextOverlays)
                .Any(text => text.ObjectTracking is { } tracking && clipIds.Contains(tracking.SourceClipId));
        if (hasDependentTracking ||
            project.AudioTracks.Any(audio => audio.LinkedVideoClipId is string id && clipIds.Contains(id)))
        {
            return "Unlink audio and clear tracking or automatic mattes that reference the selected tracks before creating a compound.";
        }

        // Keep the shared destination in the parent so its bus chain, effects, mute and solo remain live.
        string?[] audioRoutes = tracks.Where(track => track.Kind is TimelineTrackKind.Video or TimelineTrackKind.Compound)
            .Select(track => track.AudioBusId).Distinct(StringComparer.Ordinal).ToArray();
        if (audioRoutes.Length > 1)
        {
            return "Select video and compound tracks routed to the same audio destination.";
        }

        int firstFrame = clips.Min(location => location.Clip.StartFrame);
        double start = VideoTimelineEditing.FrameToSeconds(firstFrame, project.FrameRate);
        double end = clips.Max(location => VideoTimelineEditing.GetEndSeconds(location.Clip, location.Track.Kind, project.FrameRate));
        double duration = end - start;
        if (clips.Any(location => VideoTimelineEditing.GetDurationSeconds(location.Clip, location.Track.Kind) <= 0) ||
            !double.IsFinite(duration) || duration < 1 / project.FrameRate - 1e-8 ||
            duration > MaximumDurationSeconds)
        {
            return "Every clip needs a known duration; the compound must span at least one frame and no more than 24 hours.";
        }

        bool singleTrack = tracks.Count == 1;
        var nested = new EditorProject
        {
            FrameRate = project.FrameRate,
            CanvasSize = project.CanvasSize,
            Colour = project.Colour,
            AudioMixLayout = project.AudioMixLayout,
            VideoTracks = tracks.Select(VideoTimelineEditing.Clone).ToList(),
        };
        foreach (TimelineTrackProject innerTrack in nested.VideoTracks)
        {
            if (singleTrack)
            {
                innerTrack.IsVisible = true;
                innerTrack.IsMuted = false;
            }
            innerTrack.AudioBusId = null;
            foreach (TimelineClipProject clip in innerTrack.Clips)
            {
                clip.StartFrame -= firstFrame - 1;
            }
        }
        if (ancestorDepth + 1 + Depth(nested) > MaximumDepth)
        {
            return $"Compound timelines can be nested at most {MaximumDepth} levels deep.";
        }

        string name = singleTrack ? firstTrack.Name : "Compound timeline";
        compoundTrack = new TimelineTrackProject
        {
            Id = firstTrack.Id,
            Kind = TimelineTrackKind.Compound,
            Name = name,
            IsVisible = !singleTrack || firstTrack.IsVisible,
            IsMuted = singleTrack && firstTrack.IsMuted,
            AudioBusId = audioRoutes.FirstOrDefault(),
            Clips =
            [
                new TimelineClipProject
                {
                    StartFrame = firstFrame,
                    SourceDurationSeconds = duration,
                    DurationSeconds = duration,
                    NestedName = name,
                    NestedProject = nested,
                },
            ],
        };
        return null;
    }
}
