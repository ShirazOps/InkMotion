using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;
using Windows.UI;

namespace InkMotion;

/// <summary>
/// Drawing shared by the live preview and the exporter, so titles, images and ink render identically at any
/// output size. Positions are normalised to the frame; sizes are scaled from their authored reference.
/// </summary>
public static partial class TimelineCompositor
{
    /// <summary>Title font sizes are authored against a 1080-pixel-high frame.</summary>
    public const double TitleReferenceHeight = 1080;

    public static Color ToColour(uint argb) => Color.FromArgb(
        (byte)(argb >> 24),
        (byte)(argb >> 16),
        (byte)(argb >> 8),
        (byte)argb);

    public static Color WithOpacity(Color colour, double opacity) =>
        Color.FromArgb((byte)(colour.A * Math.Clamp(opacity, 0, 1)), colour.R, colour.G, colour.B);

    /// <summary>True when an enabled node graph or any visible layer needs offscreen rendering (blend modes, layer effects, clipping masks or occlusion mattes).</summary>
    public static bool RequiresLayerCompositing(EditorProject project)
    {
        if (project.CompositeGraph is { Enabled: true }) return true;
        InkGroupLayout? layout = null;
        return project.InkLayers.Any(layer => layer.IsVisible &&
            (layer.ClipToLayerBelow || layer.IsHoldout || RequiresOffscreen(layer)) &&
            (layout ??= InkGroupLayout.Resolve(project.InkLayerGroups)).IsVisible(layer));
    }

    private static bool RequiresOffscreen(InkLayerProject layer) =>
        layer.BlendMode != InkLayerBlendMode.Normal || InkLayerEffects.HasEffects(layer);

    public static double GetInkWidth(InkPoint point) =>
        point.BrushWidth * (0.25 + (1.5 * point.Pressure));

    /// <summary>Fits a source into the frame preserving aspect ratio, then scales and centres it on (x, y).</summary>
    public static Rect GetFitRect(Size source, double width, double height, double scale, double x, double y)
    {
        if (source.Width <= 0 || source.Height <= 0 || width <= 0 || height <= 0)
        {
            return Rect.Empty;
        }

        double fit = Math.Min(width / source.Width, height / source.Height) * scale;
        double drawWidth = source.Width * fit;
        double drawHeight = source.Height * fit;
        return new Rect((x * width) - (drawWidth / 2), (y * height) - (drawHeight / 2), drawWidth, drawHeight);
    }

    public static void DrawFitted(
        CanvasDrawingSession session,
        CanvasBitmap bitmap,
        Rect sourceRect,
        float width,
        float height,
        double scale,
        double x,
        double y,
        float opacity,
        double rotationDegrees = 0,
        TimelineClipProject? colourGrade = null,
        VideoColourGradingEffect? colourGradeEffect = null,
        VideoChromaKeyEffect? chromaKeyEffect = null,
        VideoBlurCanvasEffect? blurEffect = null,
        VideoVignetteCanvasEffect? vignetteEffect = null,
        int clipFrameOffset = 0,
        VideoSharpenCanvasEffect? sharpenEffect = null,
        VideoColourGradingValue? animatedColourGrade = null,
        double? animatedVignetteAmount = null,
        double? animatedBlurAmount = null,
        double? animatedSharpenAmount = null,
        double? animatedChromaKeyTolerance = null,
        double? animatedChromaKeySpillSuppression = null,
        bool? animatedChromaKeyFeather = null,
        uint? animatedChromaKeyColour = null,
        bool? animatedChromaKeyEnabled = null,
        bool flipHorizontal = false,
        bool flipVertical = false)
    {
        Rect destination = GetFitRect(new Size(sourceRect.Width, sourceRect.Height), width, height, scale, x, y);
        if (!destination.IsEmpty && opacity > 0)
        {
            Matrix3x2 previous = session.Transform;
            VideoColourGradingEffect? temporaryColourGradeEffect = null;
            try
            {
                Vector2 centre = new((float)(x * width), (float)(y * height));
                Matrix3x2 flip = Matrix3x2.CreateScale(
                    flipHorizontal ? -1 : 1, flipVertical ? -1 : 1, centre);
                Matrix3x2 rotation = Matrix3x2.CreateRotation(
                    (float)(rotationDegrees * Math.PI / 180), centre);
                session.Transform = flip * rotation * previous;
                VideoColourGradingValue gradingValue = animatedColourGrade ??
                    (colourGrade is null
                        ? new VideoColourGradingValue(0, 0, 0, 0, 1, 1)
                        : VideoColourGradingKeyframes.GetStaticValue(colourGrade));
                double vignetteAmount = animatedVignetteAmount ?? colourGrade?.VignetteAmount ?? 0;
                double blurAmount = animatedBlurAmount ?? colourGrade?.BlurAmount ?? 0;
                double sharpenAmount = animatedSharpenAmount ?? colourGrade?.SharpenAmount ?? 0;
                double chromaKeyTolerance = animatedChromaKeyTolerance ?? colourGrade?.ChromaKeyTolerance ?? 0;
                double chromaKeySpillSuppression = animatedChromaKeySpillSuppression ??
                    colourGrade?.ChromaKeySpillSuppression ?? 0;
                bool chromaKeyFeather = animatedChromaKeyFeather ?? colourGrade?.ChromaKeyFeather ?? false;
                uint chromaKeyColour = animatedChromaKeyColour ?? colourGrade?.ChromaKeyColour ?? 0xFF00FF00;
                bool chromaKeyEnabled = animatedChromaKeyEnabled ?? colourGrade?.ChromaKeyEnabled ?? false;
                if (colourGrade is null || VideoColourGrading.IsNeutral(colourGrade, gradingValue))
                {
                    ICanvasImage output = bitmap;
                    if (colourGrade is not null && !string.IsNullOrWhiteSpace(colourGrade.ColourLutPath))
                    {
                        VideoColourGradingEffect effect = colourGradeEffect ??
                            (temporaryColourGradeEffect = new VideoColourGradingEffect());
                        output = effect.GetOutput(bitmap, colourGrade, gradingValue);
                    }

                    if (chromaKeyEnabled && colourGrade is not null)
                    {
                        output = (chromaKeyEffect ??
                            throw new InvalidOperationException("The active chroma-key effect was not provided."))
                            .GetOutput(output, colourGrade, chromaKeyTolerance, chromaKeySpillSuppression,
                                chromaKeyFeather, chromaKeyColour);
                    }

                    if (colourGrade is not null && blurAmount > 0)
                    {
                        output = (blurEffect ??
                            throw new InvalidOperationException("The active blur effect was not provided."))
                            .GetOutput(output, colourGrade, blurAmount);
                    }

                    if (colourGrade is not null && vignetteAmount > 0)
                    {
                        output = (vignetteEffect ??
                            throw new InvalidOperationException("The active vignette effect was not provided."))
                            .GetOutput(output, colourGrade, vignetteAmount);
                    }

                    if (colourGrade is not null && sharpenAmount > 0)
                    {
                        output = (sharpenEffect ??
                            throw new InvalidOperationException("The active sharpen effect was not provided."))
                            .GetOutput(output, colourGrade, sharpenAmount);
                    }

                    DrawWithMask(session, output, destination, sourceRect, opacity, colourGrade, clipFrameOffset, width, height);
                }
                else
                {
                    VideoColourGradingEffect effect = colourGradeEffect ??
                        (temporaryColourGradeEffect = new VideoColourGradingEffect());
                    ICanvasImage output = effect.GetOutput(bitmap, colourGrade, gradingValue);
                    if (chromaKeyEnabled)
                    {
                        output = (chromaKeyEffect ??
                            throw new InvalidOperationException("The active chroma-key effect was not provided."))
                            .GetOutput(output, colourGrade, chromaKeyTolerance, chromaKeySpillSuppression,
                                chromaKeyFeather, chromaKeyColour);
                    }

                    if (blurAmount > 0)
                    {
                        output = (blurEffect ??
                            throw new InvalidOperationException("The active blur effect was not provided."))
                            .GetOutput(output, colourGrade, blurAmount);
                    }

                    if (vignetteAmount > 0)
                    {
                        output = (vignetteEffect ??
                            throw new InvalidOperationException("The active vignette effect was not provided."))
                            .GetOutput(output, colourGrade, vignetteAmount);
                    }

                    if (sharpenAmount > 0)
                    {
                        output = (sharpenEffect ??
                            throw new InvalidOperationException("The active sharpen effect was not provided."))
                            .GetOutput(output, colourGrade, sharpenAmount);
                    }

                    DrawWithMask(session, output, destination, sourceRect, opacity, colourGrade, clipFrameOffset, width, height);
                }
            }

            finally
            {
                temporaryColourGradeEffect?.Dispose();
                session.Transform = previous;
            }
        }
    }

    private static void DrawWithMask(
        CanvasDrawingSession session,
        ICanvasImage output,
        Rect destination,
        Rect sourceRect,
        float opacity,
        TimelineClipProject? clip,
        int clipFrameOffset,
        float width,
        float height)
    {
        if (clip is null || VideoMaskShapeKeyframes.GetValue(clip, clipFrameOffset) == VideoMaskShape.None)
        {
            session.DrawImage(output, destination, sourceRect, opacity);
            return;
        }

        VideoClipMask.DrawMaskedImage(
            session, output, destination, sourceRect, opacity, clip, clipFrameOffset, width, height);
    }

    public static void DrawTitle(
        CanvasDrawingSession session,
        TimelineClipProject clip,
        float width,
        float height,
        float opacity,
        VideoTransformValue transform,
        double? timelineSeconds = null,
        IReadOnlyList<TimelineTrackProject>? videoTracks = null,
        double? clipSeconds = null)
    {
        float fontSize = (float)(clip.FontSize * transform.Scale * height / TitleReferenceHeight);
        double seconds = timelineSeconds ?? clip.ObjectTracking?.StartSeconds ?? 0;
        if (fontSize < 1 || string.IsNullOrWhiteSpace(clip.Text) ||
            !InkObjectMotion.IsVisible(clip.ObjectTracking, seconds) ||
            (videoTracks is not null && !InkObjectMotion.IsSourceCurrent(clip.ObjectTracking, videoTracks)))
        {
            return;
        }

        InkObjectMotion.Draw(session, clip.ObjectTracking, seconds, width, height, drawing =>
        {
            drawing.Transform = Matrix3x2.CreateRotation(
                (float)(transform.RotationDegrees * Math.PI / 180),
                new Vector2((float)(transform.X * width), (float)(transform.Y * height))) * drawing.Transform;
            DrawTitleText(drawing, clip, width, height, opacity, fontSize, transform, clipSeconds);
        });
    }

    private static void DrawTitleText(
        CanvasDrawingSession session,
        TimelineClipProject clip,
        float width,
        float height,
        float opacity,
        float fontSize,
        VideoTransformValue transform,
        double? clipSeconds)
    {
        float boxWidth = width * 0.9f * (float)transform.Scale;
        float boxHeight = height * (float)transform.Scale;
        using CanvasTextLayout layout = CreateTitleLayout(session, clip, boxWidth, boxHeight, fontSize);
        var origin = new Vector2(
            (float)(transform.X * width) - (boxWidth / 2),
            (float)(transform.Y * height) - (boxHeight / 2));
        float clampedOpacity = Math.Clamp(opacity, 0, 1);
        Color colour = ToColour(clip.Colour);
        byte alpha = (byte)(colour.A * clampedOpacity);
        Color background = ToColour(clip.TextBackgroundColour);
        Rect textBounds = GetTitleBounds(layout, origin, fontSize);
        session.FillRectangle(textBounds, Color.FromArgb(
            (byte)(background.A * clampedOpacity), background.R, background.G, background.B));
        float shadowOffset = Math.Max(1, fontSize * 0.04f);
        Color shadow = Color.FromArgb((byte)(alpha * 0.6), 0, 0, 0);
        if (!SubtitleRichText.HasRuns(clip))
        {
            session.DrawTextLayout(layout, origin + new Vector2(shadowOffset), shadow);
            session.DrawTextLayout(layout, origin, Color.FromArgb(alpha, colour.R, colour.G, colour.B));
            return;
        }

        IReadOnlyList<SubtitleStyledRange> ranges = SubtitleRichText.GetStyledRanges(clip, clipSeconds);
        foreach (SubtitleStyledRange range in ranges)
        {
            Color runColour = ToColour(range.Colour);
            layout.SetColor(range.Start, range.Length, Color.FromArgb((byte)(runColour.A * 0.6 * clampedOpacity), 0, 0, 0));
        }
        session.DrawTextLayout(layout, origin + new Vector2(shadowOffset), shadow);
        foreach (SubtitleStyledRange range in ranges)
        {
            Color runColour = ToColour(range.Colour);
            layout.SetColor(range.Start, range.Length,
                Color.FromArgb((byte)(runColour.A * clampedOpacity), runColour.R, runColour.G, runColour.B));
        }
        session.DrawTextLayout(layout, origin, Color.FromArgb(alpha, colour.R, colour.G, colour.B));
    }

    public static Rect GetTitleBounds(ICanvasResourceCreator device, TimelineClipProject clip,
        float width, float height, VideoTransformValue transform)
    {
        float fontSize = (float)(clip.FontSize * transform.Scale * height / TitleReferenceHeight);
        float boxWidth = width * 0.9f * (float)transform.Scale;
        float boxHeight = height * (float)transform.Scale;
        using CanvasTextLayout layout = CreateTitleLayout(device, clip, boxWidth, boxHeight, fontSize);
        return GetTitleBounds(layout, new Vector2((float)(transform.X * width) - boxWidth / 2,
            (float)(transform.Y * height) - boxHeight / 2), fontSize);
    }

    private static CanvasTextLayout CreateTitleLayout(ICanvasResourceCreator device,
        TimelineClipProject clip, float boxWidth, float boxHeight, float fontSize)
    {
        using var format = new CanvasTextFormat
        {
            FontFamily = clip.FontFamily,
            FontSize = Math.Max(1, fontSize),
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center,
            WordWrapping = CanvasWordWrapping.WholeWord,
        };
        var layout = new CanvasTextLayout(device, clip.Text, format, boxWidth, boxHeight);
        if (SubtitleRichText.HasRuns(clip))
        {
            foreach (SubtitleStyledRange range in SubtitleRichText.GetStyledRanges(clip, null))
            {
                if (range.Bold)
                {
                    layout.SetFontWeight(range.Start, range.Length, Microsoft.UI.Text.FontWeights.Bold);
                }
                if (range.Italic)
                {
                    layout.SetFontStyle(range.Start, range.Length, Windows.UI.Text.FontStyle.Italic);
                }
                if (range.Underline)
                {
                    layout.SetUnderline(range.Start, range.Length, true);
                }
            }
        }

        return layout;
    }

    private static Rect GetTitleBounds(CanvasTextLayout layout, Vector2 origin, float fontSize)
    {
        Rect bounds = layout.LayoutBounds;
        double padding = fontSize * 0.12;
        return new Rect(origin.X + bounds.X - padding, origin.Y + bounds.Y - padding,
            Math.Max(1, bounds.Width) + padding * 2, Math.Max(1, bounds.Height) + padding * 2);
    }

    /// <summary>Draws a pressure-sensitive stroke; <paramref name="widthScale"/> maps authored brush sizes to the target.</summary>
    public static void DrawInkStroke(
        CanvasDrawingSession session,
        IReadOnlyList<InkPoint> stroke,
        Color colour,
        float width,
        float height,
        float widthScale)
    {
        if (stroke.Count > 0 && stroke[0].AlphaLocked)
            throw new InvalidOperationException("Alpha-locked strokes need preceding layer pixels; use DrawInkStrokes.");
        DrawInkStrokeCore(session, stroke, colour, width, height, widthScale);
    }

    private static void DrawInkStrokeCore(
        CanvasDrawingSession session, IReadOnlyList<InkPoint> stroke, Color colour,
        float width, float height, float widthScale)
    {
        if (stroke.Count > 0 && stroke[0].BrushTexture is InkBrushTexture.Smudge or InkBrushTexture.Blur)
        {
            throw new InvalidOperationException("Drawing modifiers require preceding drawing-layer pixels; use DrawInkStrokes.");
        }

        if (stroke.Count >= 3 && stroke[0].IsFilled)
        {
            using var path = new CanvasPathBuilder(session);
            path.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Alternate);
            path.BeginFigure((float)(stroke[0].X * width), (float)(stroke[0].Y * height));
            foreach (InkPoint point in stroke.Skip(1))
            {
                path.AddLine((float)(point.X * width), (float)(point.Y * height));
            }
            path.EndFigure(CanvasFigureLoop.Closed);
            using var geometry = CanvasGeometry.CreatePath(path);
            session.FillGeometry(geometry, colour);
            return;
        }

        if (stroke.Count > 0 && stroke[0].BrushTexture == InkBrushTexture.Grain)
        {
            InkGrainBrush.Draw(session, stroke, colour, width, height, widthScale);
            return;
        }

        if (stroke.Count > 0 && stroke[0].BrushTexture is
            InkBrushTexture.Calligraphy or InkBrushTexture.Airbrush or InkBrushTexture.DryBristle)
        {
            InkProceduralBrush.Draw(session, stroke, colour, width, height, widthScale);
            return;
        }

        for (int i = 0; i < stroke.Count; i++)
        {
            InkPoint point = stroke[i];
            var position = new Vector2((float)(point.X * width), (float)(point.Y * height));
            double brush = GetInkWidth(point) * widthScale;
            session.FillCircle(position, (float)(brush / 2), colour);
            if (i == 0)
            {
                continue;
            }

            InkPoint previous = stroke[i - 1];
            session.DrawLine(
                new Vector2((float)(previous.X * width), (float)(previous.Y * height)),
                position,
                colour,
                (float)(((GetInkWidth(previous) * widthScale) + brush) / 2));
        }
    }

    public static void DrawInkStrokes(CanvasDrawingSession session, IReadOnlyList<List<InkPoint>> strokes,
        Func<InkPoint, Color> colour, float width, float height, float sizeScale, double opacity = 1)
    {
        bool hasAlphaLock = strokes.Any(stroke => stroke.Count > 0 && stroke[0].AlphaLocked);
        if (!strokes.Any(stroke => stroke.Count > 0 && stroke[0].BrushTexture is
            InkBrushTexture.Smudge or InkBrushTexture.Blur) && !hasAlphaLock)
        {
            foreach (List<InkPoint> stroke in strokes.Where(stroke => stroke.Count > 0))
                DrawInkStroke(session, stroke, WithOpacity(colour(stroke[0]), opacity), width, height, sizeScale);
            return;
        }

        // Smudge edits raw BGRA bytes, so this drawing-layer buffer stays 8-bit even inside an HDR composite.
        using CanvasRenderTarget layer = new(session, MathF.Ceiling(width), MathF.Ceiling(height), 96,
            Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
        using (CanvasDrawingSession drawing = layer.CreateDrawingSession())
            drawing.Clear(Microsoft.UI.Colors.Transparent);
        using CanvasRenderTarget? paint = hasAlphaLock ? new(session, MathF.Ceiling(width), MathF.Ceiling(height), 96,
            Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied) : null;
        foreach (List<InkPoint> stroke in strokes.Where(stroke => stroke.Count > 0))
        {
            byte[]? previous = stroke[0].AlphaLocked ? layer.GetPixelBytes() : null;
            if (stroke[0].BrushTexture == InkBrushTexture.Smudge)
            {
                byte[] pixels = layer.GetPixelBytes();
                InkSmudge.Apply(pixels, (int)layer.Size.Width, (int)layer.Size.Height, stroke, width, height, sizeScale);
                layer.SetPixelBytes(pixels);
            }
            else if (stroke[0].BrushTexture == InkBrushTexture.Blur)
            {
                InkBlur.Apply(layer, stroke, width, height, sizeScale);
            }
            else
            {
                using (CanvasDrawingSession drawing = (previous is null ? layer : paint!).CreateDrawingSession())
                {
                    if (previous is not null) drawing.Clear(Microsoft.UI.Colors.Transparent);
                    DrawInkStrokeCore(drawing, stroke,
                        previous is not null ? colour(stroke[0]) : WithOpacity(colour(stroke[0]), opacity), width, height, sizeScale);
                }
                if (previous is not null)
                {
                    InkAlphaLock.Paint(previous, paint!.GetPixelBytes());
                    layer.SetPixelBytes(previous);
                }
            }
            if (previous is not null && stroke[0].BrushTexture is InkBrushTexture.Smudge or InkBrushTexture.Blur)
            {
                byte[] modified = layer.GetPixelBytes();
                InkAlphaLock.RestoreAlpha(previous, modified);
                layer.SetPixelBytes(modified);
            }
        }
        session.DrawImage(layer);
    }

    public static void DrawInkText(
        CanvasDrawingSession session,
        InkTextOverlay overlay,
        double opacity,
        float width,
        float height,
        float sizeScale)
    {
        float fontSize = (float)(overlay.FontSize * sizeScale);
        if (fontSize < 1 || string.IsNullOrWhiteSpace(overlay.Text))
        {
            return;
        }

        using CanvasTextLayout layout = CreateInkTextLayout(session, overlay, fontSize, opacity);
        session.DrawTextLayout(layout,
            new Vector2((float)(overlay.X * width), (float)(overlay.Y * height)),
            WithOpacity(ToColour(overlay.Colour), opacity));
    }

    public static Rect GetInkTextBounds(ICanvasResourceCreator device, InkTextOverlay overlay,
        float width, float height, float sizeScale = 1)
    {
        if (overlay.FontSize * sizeScale < 1 || string.IsNullOrWhiteSpace(overlay.Text))
        {
            return Rect.Empty;
        }

        using CanvasTextLayout layout = CreateInkTextLayout(device, overlay, (float)(overlay.FontSize * sizeScale));
        Rect bounds = layout.DrawBounds;
        return new Rect(bounds.X + overlay.X * width, bounds.Y + overlay.Y * height, bounds.Width, bounds.Height);
    }

    public static CanvasTextLayout CreateInkTextLayout(ICanvasResourceCreator device, InkTextOverlay overlay,
        float fontSize, double opacity = 1)
    {
        using var format = new CanvasTextFormat
        {
            FontFamily = overlay.FontFamily,
            FontSize = fontSize,
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center,
            WordWrapping = CanvasWordWrapping.NoWrap,
        };
        var layout = new CanvasTextLayout(device, overlay.Text, format, 0, 0);
        try
        {
            foreach (InkTextStyleRange range in overlay.StyleRanges)
            {
                layout.SetFontFamily(range.Start, range.Length, range.FontFamily);
                layout.SetFontSize(range.Start, range.Length, (float)(range.FontSize * fontSize / overlay.FontSize));
                layout.SetFontWeight(range.Start, range.Length,
                    new Windows.UI.Text.FontWeight { Weight = (ushort)(range.Bold ? 700 : 400) });
                layout.SetFontStyle(range.Start, range.Length,
                    range.Italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal);
                layout.SetUnderline(range.Start, range.Length, range.Underline);
                layout.SetColor(range.Start, range.Length, WithOpacity(ToColour(range.Colour), opacity));
            }
            return layout;
        }
        catch
        {
            layout.Dispose();
            throw;
        }
    }

    internal static void DrawInGroup(CanvasDrawingSession session, InkGroupPlacement group, Action draw)
    {
        if (!group.IsVisible) return;
        if (group.Transform.IsIdentity)
        {
            draw();
            return;
        }
        Matrix3x2 original = session.Transform;
        session.Transform = group.Transform * original;
        try { draw(); }
        finally { session.Transform = original; }
    }

    /// <summary>Draws normal-mode layers and text into an existing session. Use CompositeInkFrame for blend modes.</summary>
    public static void DrawInkFrame(
        CanvasDrawingSession session,
        EditorProject project,
        int frameIndex,
        float width,
        float height,
        float sizeScale,
        double? timelineSeconds = null)
    {
        if (RequiresLayerCompositing(project))
        {
            throw new InvalidOperationException("Blend-mode and effect layers require a background image; use CompositeInkFrame.");
        }

        double seconds = timelineSeconds ?? InkTimeline.GetStartFramePosition(project.Frames, frameIndex) / project.FrameRate;
        InkGroupLayout layout = InkGroupLayout.Resolve(project.InkLayerGroups, width, height, seconds * project.FrameRate);
        foreach (InkLayerProject layer in project.InkLayers.Where(layout.IsVisible))
        {
            if (!InkObjectMotion.IsVisible(layer.ObjectTracking, seconds) ||
                !InkObjectMotion.IsSourceCurrent(layer.ObjectTracking, project.VideoTracks)) continue;
            DrawInGroup(session, layout[layer.GroupId], () =>
                DrawInkLayer(session, project, layer, frameIndex, width, height, sizeScale, seconds));
        }

        foreach (InkTextOverlay overlay in project.Frames[frameIndex].TextOverlays)
        {
            if (!InkObjectMotion.IsVisible(overlay.ObjectTracking, seconds) ||
                !InkObjectMotion.IsSourceCurrent(overlay.ObjectTracking, project.VideoTracks)) continue;
            InkObjectMotion.Draw(session, overlay.ObjectTracking, seconds, width, height, drawing =>
                DrawInkText(drawing, overlay, 1, width, height, sizeScale));
        }
    }

    [ThreadStatic] private static bool t_highPrecision;

    /// <summary>True for half-float images, which hold the HDR working space (values above 1 and below 0).</summary>
    public static bool IsHighPrecision(ICanvasImage image) =>
        image is CanvasBitmap { Format: Windows.Graphics.DirectX.DirectXPixelFormat.R16G16B16A16Float };

    /// <summary>
    /// Composites ink over <paramref name="background"/>. Intermediate targets match a half-float background,
    /// so HDR highlights survive blend modes, masks and the node graph instead of clipping to SDR.
    /// </summary>
    public static CanvasRenderTarget CompositeInkFrame(
        ICanvasResourceCreator device,
        ICanvasImage background,
        float targetWidth,
        float targetHeight,
        EditorProject project,
        int frameIndex,
        float width,
        float height,
        float sizeScale,
        double? timelineSeconds = null,
        Matrix3x2? contentTransform = null)
    {
        ArgumentNullException.ThrowIfNull(background);
        bool previous = t_highPrecision;
        t_highPrecision = IsHighPrecision(background);
        try
        {
            return CompositeInkFrameCore(device, background, targetWidth, targetHeight, project, frameIndex,
                width, height, sizeScale, timelineSeconds, contentTransform);
        }
        finally
        {
            t_highPrecision = previous;
        }
    }

    private static CanvasRenderTarget CompositeInkFrameCore(
        ICanvasResourceCreator device,
        ICanvasImage background,
        float targetWidth,
        float targetHeight,
        EditorProject project,
        int frameIndex,
        float width,
        float height,
        float sizeScale,
        double? timelineSeconds,
        Matrix3x2? contentTransform)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(background);
        ArgumentNullException.ThrowIfNull(project);
        if (frameIndex < 0 || frameIndex >= project.Frames.Count ||
            !float.IsFinite(targetWidth) || targetWidth <= 0 ||
            !float.IsFinite(targetHeight) || targetHeight <= 0 ||
            !float.IsFinite(width) || width <= 0 ||
            !float.IsFinite(height) || height <= 0 ||
            !float.IsFinite(sizeScale) || sizeScale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameIndex), "The ink frame and composition dimensions must be valid.");
        }

        Matrix3x2 drawingTransform = contentTransform ?? Matrix3x2.Identity;
        double seconds = timelineSeconds ?? InkTimeline.GetStartFramePosition(project.Frames, frameIndex) / project.FrameRate;
        InkGroupLayout layout = InkGroupLayout.Resolve(project.InkLayerGroups, width, height, seconds * project.FrameRate);
        if (project.CompositeGraph is { Enabled: true } graph)
        {
            return CompositeGraphFrame(device, background, targetWidth, targetHeight, project, graph, frameIndex,
                width, height, sizeScale, seconds, drawingTransform, layout);
        }

        CanvasRenderTarget current = CreateTarget(device, targetWidth, targetHeight);
        CanvasRenderTarget? clipBase = null;
        try
        {
            using (CanvasDrawingSession session = current.CreateDrawingSession())
            {
                session.Clear(Color.FromArgb(0, 0, 0, 0));
                session.DrawImage(background);
            }

            for (int layerIndex = 0; layerIndex < project.InkLayers.Count; layerIndex++)
            {
                InkLayerProject layer = project.InkLayers[layerIndex];
                bool clipped = layer.ClipToLayerBelow && !layer.IsHoldout;
                if (!clipped)
                {
                    clipBase?.Dispose();
                    clipBase = null;
                }

                bool paintedVisible = InkAutoMattes.IsPaintedVisible(layer, project.VideoTracks, seconds);
                if (!layout.IsVisible(layer) ||
                    (!paintedVisible && !InkAutoMattes.IsActive(layer, project.VideoTracks, seconds)) ||
                    (clipped && clipBase is null))
                {
                    continue;
                }

                Matrix3x2 layerTransform = layout[layer.GroupId].Transform * drawingTransform;
                if (layer.IsHoldout)
                {
                    CanvasRenderTarget restored = ApplyHoldout(device, current, background, project, layer, frameIndex,
                        targetWidth, targetHeight, width, height, sizeScale, seconds, layerTransform);
                    current.Dispose();
                    current = restored;
                    continue;
                }

                bool isClipBase = !clipped && HasVisibleClippedLayerAbove(project.InkLayers, layerIndex, layout);
                if (!clipped && !isClipBase && !RequiresOffscreen(layer))
                {
                    using CanvasDrawingSession session = current.CreateDrawingSession();
                    session.Transform = layerTransform;
                    DrawInkLayer(session, project, layer, frameIndex, width, height, sizeScale, seconds);
                    continue;
                }

                CanvasRenderTarget foreground = CreateTarget(device, targetWidth, targetHeight);
                try
                {
                    using (CanvasDrawingSession session = foreground.CreateDrawingSession())
                    {
                        session.Clear(Color.FromArgb(0, 0, 0, 0));
                        session.Transform = layerTransform;
                        DrawInkLayer(session, project, layer, frameIndex, width, height, sizeScale, seconds);
                    }

                    if (InkLayerEffects.HasPixelation(layer))
                    {
                        InkLayerEffects.ApplyPixelation(foreground, layer, sizeScale);
                    }

                    if (InkLayerEffects.HasGlow(layer))
                    {
                        CanvasRenderTarget glowing = InkLayerEffects.ApplyGlow(device, foreground, layer, sizeScale);
                        foreground.Dispose();
                        foreground = glowing;
                    }

                    if (clipped)
                    {
                        CanvasRenderTarget masked = ApplyClippingMask(device, foreground, clipBase!, targetWidth, targetHeight);
                        foreground.Dispose();
                        foreground = masked;
                    }
                }
                catch
                {
                    foreground.Dispose();
                    throw;
                }

                if (isClipBase)
                {
                    clipBase = foreground;
                }

                try
                {
                    if (layer.BlendMode == InkLayerBlendMode.Normal)
                    {
                        using CanvasDrawingSession session = current.CreateDrawingSession();
                        session.DrawImage(foreground);
                        continue;
                    }

                    CanvasRenderTarget next = CreateTarget(device, targetWidth, targetHeight);
                    try
                    {
                        using CanvasDrawingSession session = next.CreateDrawingSession();
                        session.Clear(Color.FromArgb(0, 0, 0, 0));
                        using var effect = new BlendEffect
                        {
                            Background = current,
                            Foreground = foreground,
                            Mode = GetBlendEffectMode(layer.BlendMode),
                        };
                        session.DrawImage(effect);
                    }
                    catch
                    {
                        next.Dispose();
                        throw;
                    }

                    current.Dispose();
                    current = next;
                }
                finally
                {
                    if (!isClipBase)
                    {
                        foreground.Dispose();
                    }
                }
            }

            clipBase?.Dispose();
            clipBase = null;

            using (CanvasDrawingSession session = current.CreateDrawingSession())
            {
                session.Transform = drawingTransform;
                foreach (InkTextOverlay overlay in project.Frames[frameIndex].TextOverlays)
                {
                    if (!InkObjectMotion.IsVisible(overlay.ObjectTracking, seconds) ||
                        !InkObjectMotion.IsSourceCurrent(overlay.ObjectTracking, project.VideoTracks))
                    {
                        continue;
                    }

                    InkObjectMotion.Draw(session, overlay.ObjectTracking, seconds, width, height, drawing =>
                        DrawInkText(drawing, overlay, 1, width, height, sizeScale));
                }
            }

            return current;
        }
        catch
        {
            clipBase?.Dispose();
            current.Dispose();
            throw;
        }
    }

    /// <summary>True when a visible layer directly above (before the next unclipped layer) clips to this layer.</summary>
    private static bool HasVisibleClippedLayerAbove(IReadOnlyList<InkLayerProject> layers, int index, InkGroupLayout layout)
    {
        for (int above = index + 1; above < layers.Count && layers[above].ClipToLayerBelow && !layers[above].IsHoldout; above++)
        {
            if (layout.IsVisible(layers[above]))
            {
                return true;
            }
        }

        return false;
    }

    private static CanvasRenderTarget ApplyClippingMask(
        ICanvasResourceCreator device,
        CanvasRenderTarget foreground,
        CanvasRenderTarget clipBase,
        float targetWidth,
        float targetHeight)
    {
        CanvasRenderTarget masked = CreateTarget(device, targetWidth, targetHeight);
        try
        {
            using CanvasDrawingSession session = masked.CreateDrawingSession();
            session.Clear(Color.FromArgb(0, 0, 0, 0));
            using var effect = new AlphaMaskEffect { Source = foreground, AlphaMask = clipBase };
            session.DrawImage(effect);
            return masked;
        }
        catch
        {
            masked.Dispose();
            throw;
        }
    }

    private static void DrawInkLayer(
        CanvasDrawingSession session,
        EditorProject project,
        InkLayerProject layer,
        int frameIndex,
        float width,
        float height,
        float sizeScale,
        double seconds)
    {
        IReadOnlyList<List<InkPoint>> strokes = InkCharacterRigs.Strokes(project, frameIndex, layer, seconds, width, height);
        InkObjectMotion.Draw(session, layer.ObjectTracking, seconds, width, height, drawing =>
            DrawInkStrokes(drawing, strokes,
                point => ToColour(point.BrushColour), width, height, sizeScale, layer.Opacity));
    }

    /// <summary>
    /// Removes lower ink where the holdout layer is painted and restores the original background there.
    /// The matte strength follows painted alpha and layer opacity, so soft brushes give soft occlusion edges.
    /// </summary>
    private static CanvasRenderTarget ApplyHoldout(
        ICanvasResourceCreator device,
        CanvasRenderTarget current,
        ICanvasImage background,
        EditorProject project,
        InkLayerProject layer,
        int frameIndex,
        float targetWidth,
        float targetHeight,
        float width,
        float height,
        float sizeScale,
        double seconds,
        Matrix3x2 drawingTransform)
    {
        using CanvasRenderTarget matte = CreateTarget(device, targetWidth, targetHeight);
        using (CanvasDrawingSession session = matte.CreateDrawingSession())
        {
            session.Clear(Color.FromArgb(0, 0, 0, 0));
            session.Transform = drawingTransform;
            if (InkAutoMattes.IsPaintedVisible(layer, project.VideoTracks, seconds))
                DrawInkLayer(session, project, layer, frameIndex, width, height, sizeScale, seconds);
            InkAutoMattes.Draw(session, layer.AutoMatte, project.VideoTracks, seconds, width, height,
                Color.FromArgb((byte)Math.Round(255 * Math.Clamp(layer.Opacity, 0, 1)), 255, 255, 255));
        }

        CanvasRenderTarget restored = CreateTarget(device, targetWidth, targetHeight);
        try
        {
            using CanvasDrawingSession session = restored.CreateDrawingSession();
            session.Clear(Color.FromArgb(0, 0, 0, 0));
            using var outside = new CompositeEffect { Mode = CanvasComposite.DestinationOut };
            outside.Sources.Add(current);
            outside.Sources.Add(matte);
            using var inside = new CompositeEffect { Mode = CanvasComposite.DestinationIn };
            inside.Sources.Add(background);
            inside.Sources.Add(matte);
            using var combined = new CompositeEffect { Mode = CanvasComposite.Add };
            combined.Sources.Add(outside);
            combined.Sources.Add(inside);
            session.DrawImage(combined);
            return restored;
        }
        catch
        {
            restored.Dispose();
            throw;
        }
    }

    /// <summary>Draws one layer's current cel in a single tint, used to show an occlusion matte while it is edited.</summary>
    public static void DrawLayerTint(CanvasDrawingSession session, EditorProject project, InkLayerProject layer,
        int frameIndex, float width, float height, double seconds, Color tint)
    {
        if (!layer.IsVisible) return;
        DrawInGroup(session, InkGroupLayout.Resolve(project.InkLayerGroups, width, height,
            seconds * project.FrameRate)[layer.GroupId], () =>
        {
            if (layer.IsHoldout) InkAutoMattes.Draw(session, layer.AutoMatte, project.VideoTracks, seconds, width, height, tint);
            if (!InkObjectMotion.IsVisible(layer.ObjectTracking, seconds) ||
                !InkObjectMotion.IsSourceCurrent(layer.ObjectTracking, project.VideoTracks)) return;
            IReadOnlyList<List<InkPoint>> strokes = InkCharacterRigs.Strokes(project, frameIndex, layer, seconds, width, height);
            InkObjectMotion.Draw(session, layer.ObjectTracking, seconds, width, height, drawing =>
                DrawInkStrokes(drawing, strokes,
                    point => Color.FromArgb((byte)(tint.A * (point.BrushColour >> 24) / 255), tint.R, tint.G, tint.B),
                    width, height, 1));
        });
    }

    private static CanvasRenderTarget CreateTarget(ICanvasResourceCreator device, float width, float height) =>
        new(device, width, height, 96,
            t_highPrecision
                ? Windows.Graphics.DirectX.DirectXPixelFormat.R16G16B16A16Float
                : Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
            CanvasAlphaMode.Premultiplied);

    private static BlendEffectMode GetBlendEffectMode(InkLayerBlendMode mode) => mode switch
    {
        InkLayerBlendMode.Multiply => BlendEffectMode.Multiply,
        InkLayerBlendMode.Screen => BlendEffectMode.Screen,
        InkLayerBlendMode.Add => BlendEffectMode.LinearDodge,
        InkLayerBlendMode.Overlay => BlendEffectMode.Overlay,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Normal does not use a blend effect."),
    };
}
