namespace InkMotion;

public static class InkEditing
{
    public static List<EditorFrame> CopyCelRange(IReadOnlyList<EditorFrame> frames, int first, int last)
    {
        ValidateRange(frames, first, last);
        List<EditorFrame> copies = frames.Skip(first).Take(last - first + 1).Select(Clone).ToList();
        var layerIds = frames.SelectMany(frame => frame.LayerStrokes.Keys)
            .Distinct(StringComparer.Ordinal).ToArray();

        for (int index = first; index <= last && !frames[index].IsKeyframe; index++)
        {
            MaterializeDisplayedDrawing(frames, index, copies[index - first], layerIds);
        }
        for (int index = last; index >= first && !frames[index].IsKeyframe; index--)
        {
            MaterializeDisplayedDrawing(frames, index, copies[index - first], layerIds);
        }

        return copies;
    }

    private static void ValidateRange(IReadOnlyList<EditorFrame> frames, int first, int last)
    {
        if (first < 0 || last < first || last >= frames.Count || last - first >= 10000)
        {
            throw new InvalidOperationException("Choose an existing inclusive range of at most 10,000 cels.");
        }
    }

    private static void ValidateCelRange(IReadOnlyList<EditorFrame> frames, int first, int last)
    {
        ValidateRange(frames, first, last);
        if (!frames[first].IsKeyframe || !frames[last].IsKeyframe)
        {
            throw new InvalidOperationException("Set keyframes on the first and last cels to keep the range's animation self-contained.");
        }
    }

    private static void MaterializeDisplayedDrawing(IReadOnlyList<EditorFrame> frames, int index,
        EditorFrame target, IReadOnlyList<string> layerIds)
    {
        target.Strokes = CloneStrokes(InkAnimation.GetDisplayedStrokes(frames, index).ToList());
        foreach (string layerId in layerIds)
        {
            List<List<InkPoint>> strokes = CloneStrokes(InkAnimation.GetDisplayedStrokes(
                frames, index, frame => ExportPlanning.GetLayerStrokes(frame, layerId)).ToList());
            if (strokes.Count > 0)
            {
                target.LayerStrokes[layerId] = strokes;
            }
            else
            {
                target.LayerStrokes.Remove(layerId);
            }
        }

        target.IsKeyframe = true;
    }

    public static int PasteCelRange(List<EditorFrame> frames, IReadOnlyList<EditorFrame> clipboard, int before)
    {
        if (before < 0 || before > frames.Count || clipboard.Count is < 1 or > 10000 ||
            !clipboard[0].IsKeyframe || !clipboard[^1].IsKeyframe)
        {
            throw new InvalidOperationException("Copy a valid cel range and choose an insertion position from 1 to the cel count plus one.");
        }

        if ((long)frames.Count + clipboard.Count > int.MaxValue ||
            frames.Concat(clipboard).Any(frame => frame.ExposureFrames < 1) ||
            frames.Sum(frame => (long)frame.ExposureFrames) +
                clipboard.Sum(frame => (long)frame.ExposureFrames) > int.MaxValue)
        {
            throw new InvalidOperationException("The pasted range would exceed the cel timeline limit.");
        }

        List<EditorFrame> copies = clipboard.Select(Clone).ToList();
        frames.InsertRange(before, copies);
        RenumberCels(frames);
        return before;
    }

    public static int MoveCelRange(List<EditorFrame> frames, int first, int last, int before)
    {
        ValidateCelRange(frames, first, last);
        if (before < 0 || before > frames.Count)
        {
            throw new InvalidOperationException("Choose an insertion position from 1 to the cel count plus one.");
        }

        if (before >= first && before <= last + 1)
        {
            return first;
        }

        int count = last - first + 1;
        List<EditorFrame> range = frames.GetRange(first, count);
        int destination = before > last ? before - count : before;
        frames.RemoveRange(first, count);
        frames.InsertRange(destination, range);
        RenumberCels(frames);
        return destination;
    }

    public static int DeleteCelRange(List<EditorFrame> frames, int first, int last)
    {
        ValidateCelRange(frames, first, last);
        if (last - first + 1 == frames.Count)
        {
            throw new InvalidOperationException("Keep at least one cel in the animation.");
        }

        frames.RemoveRange(first, last - first + 1);
        RenumberCels(frames);
        return Math.Min(first, frames.Count - 1);
    }

    private static void RenumberCels(List<EditorFrame> frames)
    {
        for (int index = 0; index < frames.Count; index++)
        {
            frames[index].Number = index + 1;
        }
    }

    public static bool FlipLayer(List<InkLayerProject> layers, List<EditorFrame> frames, string id, bool horizontal)
    {
        InkLayerProject? layer = layers.FirstOrDefault(candidate => candidate.Id == id);
        if (layer is null || layer.IsLocked || layer.ObjectTracking is { Enabled: true })
        {
            throw new InvalidOperationException("Select an unlocked ink layer and turn Follow object off before flipping its original drawings.");
        }

        var drawings = frames.Select(frame => CloneStrokes(ExportPlanning.GetLayerStrokes(frame, id))).ToList();
        bool changed = false;
        foreach (InkPoint point in drawings.SelectMany(drawing => drawing).SelectMany(stroke => stroke))
        {
            double position = horizontal ? point.X : point.Y;
            if (!double.IsFinite(position) || position is < 0 or > 1)
            {
                throw new InvalidOperationException("Layer coordinates must be finite and inside the canvas before flipping.");
            }

            changed |= position != 0.5;
            if (horizontal)
            {
                point.X = 1 - position;
            }
            else
            {
                point.Y = 1 - position;
            }
        }

        if (!changed)
        {
            return false;
        }

        for (int index = 0; index < frames.Count; index++)
        {
            if (id == ExportPlanning.BaseInkLayerId)
            {
                frames[index].Strokes = drawings[index];
            }
            else if (frames[index].LayerStrokes.ContainsKey(id))
            {
                frames[index].LayerStrokes[id] = drawings[index];
            }
        }

        return true;
    }

    public static int RepeatCelRange(List<EditorFrame> frames, int first, int last, int additionalCopies)
    {
        if (first < 0 || last < first || last >= frames.Count ||
            additionalCopies is < 1 or > 100)
        {
            throw new InvalidOperationException("Choose an existing inclusive cel range and 1-100 additional copies.");
        }

        if (!frames[first].IsKeyframe || !frames[last].IsKeyframe)
        {
            throw new InvalidOperationException("Set keyframes on the first and last cels of the cycle so its tween boundaries are self-contained.");
        }

        long added = (long)(last - first + 1) * additionalCopies;
        long cycleExposure = frames.Skip(first).Take(last - first + 1).Sum(frame => (long)frame.ExposureFrames);
        long totalExposure = frames.Sum(frame => (long)frame.ExposureFrames) + cycleExposure * additionalCopies;
        if (added > 10000 || (long)frames.Count + added > int.MaxValue || totalExposure > int.MaxValue)
        {
            throw new InvalidOperationException("Repeat fewer cels: one operation can add at most 10,000 cels and must fit the timeline frame limit.");
        }

        List<EditorFrame> source = frames.GetRange(first, last - first + 1);
        var copies = new List<EditorFrame>((int)added);
        for (int copy = 0; copy < additionalCopies; copy++)
        {
            copies.AddRange(source.Select(Clone));
        }

        frames.InsertRange(last + 1, copies);
        for (int index = 0; index < frames.Count; index++)
        {
            frames[index].Number = index + 1;
        }

        return last + 1;
    }

    public static InkLayerProject MergeLayerDown(List<InkLayerProject> layers, List<EditorFrame> frames, string id)
    {
        int index = layers.FindIndex(layer => layer.Id == id);
        if (index <= 0 || id == ExportPlanning.BaseInkLayerId)
        {
            throw new InvalidOperationException("Select a non-base ink layer with a layer beneath it.");
        }

        InkLayerProject source = layers[index];
        InkLayerProject target = layers[index - 1];
        if (source.GroupId != target.GroupId)
            throw new InvalidOperationException("Move both layers into the same group before merging their drawings.");
        if (source.RigBinding is not null || target.RigBinding is not null || source.LipSync is not null || target.LipSync is not null)
        {
            throw new InvalidOperationException("Unbind both layers from character rigs and clear lip-sync before merging their drawings.");
        }
        if (frames.SelectMany(frame => ExportPlanning.GetLayerStrokes(frame, source.Id))
            .Any(stroke => stroke.Count > 0 && (stroke[0].AlphaLocked ||
                stroke[0].BrushTexture is InkBrushTexture.Smudge or InkBrushTexture.Blur)))
        {
            throw new InvalidOperationException("Remove drawing modifiers and alpha-locked strokes from the upper layer before merging; merging would change their preceding artwork.");
        }
        if (source.ClipToLayerBelow || target.ClipToLayerBelow ||
            (index + 1 < layers.Count && layers[index + 1].ClipToLayerBelow))
        {
            throw new InvalidOperationException("Release clipping masks on both layers and on any layer clipped to the upper layer before merging.");
        }
        if (source.IsHoldout || target.IsHoldout)
        {
            throw new InvalidOperationException("Occlusion matte layers cannot be merged; turn off Occlusion matte first.");
        }
        if (source.IsLocked || target.IsLocked || !source.IsVisible || !target.IsVisible ||
            source.ObjectTracking is not null || target.ObjectTracking is not null ||
            !double.IsFinite(source.Opacity) || source.Opacity != target.Opacity ||
            source.BlendMode != InkLayerBlendMode.Normal || target.BlendMode != InkLayerBlendMode.Normal ||
            InkLayerEffects.HasEffects(source) || InkLayerEffects.HasEffects(target))
        {
            throw new InvalidOperationException("Unlock and show both adjacent layers, give them matching opacity, set both to Normal blend mode, turn off layer effects and clear object tracking before merging.");
        }

        var drawings = new List<List<List<InkPoint>>>(frames.Count);
        for (int frame = 0; frame < frames.Count; frame++)
        {
            var combined = InkAnimation.GetDisplayedStrokes(frames, frame,
                cel => ExportPlanning.GetLayerStrokes(cel, target.Id)).ToList();
            combined.AddRange(InkAnimation.GetDisplayedStrokes(frames, frame,
                cel => ExportPlanning.GetLayerStrokes(cel, source.Id)));
            drawings.Add(CloneStrokes(combined));
        }

        for (int frame = 0; frame < frames.Count; frame++)
        {
            if (target.Id == ExportPlanning.BaseInkLayerId)
            {
                frames[frame].Strokes = drawings[frame];
            }
            else
            {
                frames[frame].LayerStrokes[target.Id] = drawings[frame];
            }

            frames[frame].LayerStrokes.Remove(source.Id);
        }

        layers.RemoveAt(index);
        return target;
    }

    public static InkLayerProject DuplicateLayer(List<InkLayerProject> layers, List<EditorFrame> frames, string id)
    {
        int index = layers.FindIndex(layer => layer.Id == id);
        if (index < 0)
        {
            throw new InvalidOperationException("Select an existing ink layer to duplicate.");
        }

        InkLayerProject copy = CloneLayer(layers[index]);
        copy.Id = $"ink-{Guid.NewGuid():N}";
        copy.Name += " copy";
        copy.IsLocked = false;
        copy.ObjectTracking = null;
        copy.AutoMatte = null;
        List<List<List<InkPoint>>> drawings = frames.Select(frame => CloneStrokes(ExportPlanning.GetLayerStrokes(frame, id))).ToList();
        for (int frame = 0; frame < frames.Count; frame++)
        {
            if (drawings[frame].Count > 0)
            {
                frames[frame].LayerStrokes.Add(copy.Id, drawings[frame]);
            }
        }

        layers.Insert(index + 1, copy);
        return copy;
    }

    public static void RemoveLayer(List<InkLayerProject> layers, List<EditorFrame> frames, string id)
    {
        InkLayerProject? layer = layers.FirstOrDefault(layer => layer.Id == id);
        if (layer is null || id == ExportPlanning.BaseInkLayerId || layer.IsLocked ||
            (layer.IsVisible && layers.Count(candidate => candidate.IsVisible) == 1))
        {
            throw new InvalidOperationException("Keep the base layer and at least one visible layer; unlock the drawing before removing it.");
        }

        layers.Remove(layer);
        foreach (EditorFrame frame in frames)
        {
            frame.LayerStrokes.Remove(id);
        }
    }

    public static InkLayerProject CloneLayer(InkLayerProject layer) => new()
    {
        Id = layer.Id,
        Name = layer.Name,
        GroupId = layer.GroupId,
        IsVisible = layer.IsVisible,
        IsLocked = layer.IsLocked,
        AlphaLock = layer.AlphaLock,
        Opacity = layer.Opacity,
        BlendMode = layer.BlendMode,
        GlowRadius = layer.GlowRadius,
        GlowIntensity = layer.GlowIntensity,
        GlowColour = layer.GlowColour,
        PixelSize = layer.PixelSize,
        ClipToLayerBelow = layer.ClipToLayerBelow,
        IsHoldout = layer.IsHoldout,
        AutoMatte = layer.AutoMatte is null ? null : InkAutoMattes.Clone(layer.AutoMatte),
        ObjectTracking = layer.ObjectTracking is null ? null : InkObjectMotion.Clone(layer.ObjectTracking),
        RigBinding = layer.RigBinding is null ? null : InkCharacterRigs.Clone(layer.RigBinding),
        LipSync = layer.LipSync is null ? null : InkLipSyncs.Clone(layer.LipSync),
    };

    public static EditorFrame Clone(EditorFrame frame) => Clone(frame, preserveDrawingLink: false);

    public static EditorFrame Clone(EditorFrame frame, bool preserveDrawingLink) => new()
    {
        Number = frame.Number,
        GroupName = frame.GroupName,
        DrawingLinkId = preserveDrawingLink ? frame.DrawingLinkId : "",
        ExposureFrames = frame.ExposureFrames,
        IsKeyframe = frame.IsKeyframe,
        InterpolationMode = frame.InterpolationMode,
        TextOverlays = frame.TextOverlays.Select(text => new InkTextOverlay
        {
            Text = text.Text,
            X = text.X,
            Y = text.Y,
            FontFamily = text.FontFamily,
            FontSize = text.FontSize,
            Colour = text.Colour,
            StyleRanges = text.StyleRanges.Select(range => InkTextEditing.CopyStyle(range, range.Start, range.Length)).ToList(),
            ObjectTracking = text.ObjectTracking is null ? null : InkObjectMotion.Clone(text.ObjectTracking),
        }).ToList(),
        Strokes = CloneStrokes(frame.Strokes),
        LayerStrokes = frame.LayerStrokes.ToDictionary(pair => pair.Key, pair => CloneStrokes(pair.Value), StringComparer.Ordinal),
    };

    public static List<List<InkPoint>> CloneStrokes(List<List<InkPoint>> strokes) =>
        strokes.Select(stroke => stroke.Select(point => new InkPoint
        {
            X = point.X,
            Y = point.Y,
            Pressure = point.Pressure,
            BrushWidth = point.BrushWidth,
            BrushColour = point.BrushColour,
            BrushTexture = point.BrushTexture,
            IsFilled = point.IsFilled,
            AlphaLocked = point.AlphaLocked,
        }).ToList()).ToList();

    public static int InsertCopy(List<EditorFrame> frames, int afterIndex, EditorFrame source)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(source);
        if (afterIndex < 0 || afterIndex >= frames.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(afterIndex));
        }

        int inserted = afterIndex + 1;
        frames.Insert(inserted, Clone(source));
        for (int index = 0; index < frames.Count; index++)
        {
            frames[index].Number = index + 1;
        }

        return inserted;
    }

    public static bool MoveLayer(List<InkLayerProject> layers, string id, int offset)
    {
        int index = layers.FindIndex(layer => layer.Id == id);
        int target = index + offset;
        if (index < 0 || target < 0 || target >= layers.Count || Math.Abs(offset) != 1 ||
            layers[index].IsLocked || layers[target].IsLocked)
        {
            return false;
        }

        (layers[index], layers[target]) = (layers[target], layers[index]);
        return true;
    }
}
