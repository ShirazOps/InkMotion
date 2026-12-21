using Xunit;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;

namespace InkMotion.Tests;

public sealed class InkColourSamplingTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Sample_NestedPlacement_TransformsOnlyGroupMembersAndHonoursParentVisibility(bool graph, bool animated)
    {
        using var device = new CanvasDevice(true);
        var project = new EditorProject
        {
            InkLayerGroups = [new() { Id = "a", RotationDegrees = 90, Scale = 1.5 },
                new() { Id = "b", ParentId = "a", OffsetX = 0.1 }],
            InkLayers = [new() { GroupId = "b" }, new() { Id = "ink-2" }],
            Frames = [new()
            {
                Strokes = [[new() { X = 0.5, Y = 0.5, BrushWidth = 12, BrushColour = 0xFFFF0000 }]],
                LayerStrokes = new() { ["ink-2"] = [[new() { X = 0.2, Y = 0.5, BrushWidth = 12, BrushColour = 0xFF00FF00 }]] },
            }],
        };
        if (animated)
        {
            project.InkLayerGroups[1].OffsetX = 0;
            project.InkLayerGroups[1].TransformKeyframes =
                [new(0, new(0, 0, 0, 1)), new(2, new(0.2, 0, 0, 1))];
        }
        if (graph) project.CompositeGraph = InkCompositeGraphs.FromLayerStack(project.InkLayers);
        uint Sample(int x, int y) => InkColourSampling.Sample(device, project, 0, 200, 100, x, y, 1 / project.FrameRate);

        Assert.Equal(0xFFFF0000u, Sample(100, 80));
        Assert.Equal(0u, Sample(100, 50));
        Assert.Equal(0xFF00FF00u, Sample(40, 50));
        project.InkLayerGroups[0].IsVisible = false;
        Assert.Equal(0u, Sample(100, 80));
        Assert.Equal(0xFF00FF00u, Sample(40, 50));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void Sample_GroupedClipOrHoldout_UsesTransformedMaskInStackAndGraph(bool holdout, bool graph, bool automatic)
    {
        using var device = new CanvasDevice(true);
        var project = new EditorProject
        {
            InkLayerGroups = [new() { Id = "a", OffsetX = 0.3 }],
            InkLayers = [new(), new() { Id = "ink-2", GroupId = "a", ClipToLayerBelow = !holdout, IsHoldout = holdout }],
            Frames = [new()
            {
                Strokes = [InkStrokeEditing.CreateShape(InkShape.Rectangle, 0.1, 0.4, 0.9, 0.6, 1, 0xFF0000FF, filled: true)],
                LayerStrokes = new() { ["ink-2"] = [InkStrokeEditing.CreateShape(InkShape.Rectangle,
                    0.2, 0.1, 0.4, 0.9, 1, 0xFFFF0000, filled: true)] },
            }],
        };
        if (automatic)
        {
            project.Frames[0].LayerStrokes.Clear();
            project.InkLayers[1].AutoMatte = new()
            {
                SourceClipId = "source", EndSeconds = 1,
                Keys = [new(0, 0.5, 0.5, 1, [[0.2, 0.1, 0.4, 0.1, 0.4, 0.9, 0.2, 0.9]])],
            };
        }
        if (graph) project.CompositeGraph = InkCompositeGraphs.FromLayerStack(project.InkLayers);
        uint Sample(int x, int y) => InkColourSampling.Sample(device, project, 0, 100, 100, x, y);

        Assert.Equal(0xFF0000FFu, Sample(30, 50));
        Assert.Equal(holdout ? 0u : 0xFFFF0000u, Sample(60, 50));
        Assert.Equal(0u, Sample(60, 25));
        project.InkLayerGroups[0].IsVisible = false;
        Assert.Equal(0xFF0000FFu, Sample(60, 50));
    }

    [Fact]
    public void Sample_GroupedPixelation_UsesTheWholeTranslatedPixelCell()
    {
        using var device = new CanvasDevice(true);
        var project = new EditorProject
        {
            InkLayerGroups = [new() { Id = "group", OffsetX = 0.3 }],
            InkLayers = [new() { GroupId = "group", PixelSize = 10 }],
            Frames = [new() { Strokes = [InkStrokeEditing.CreateShape(InkShape.Rectangle,
                0.12, 0.3, 0.16, 0.6, 1, 0xFFFF0000, filled: true)] }],
        };
        uint Sample(int x) => InkColourSampling.Sample(device, project, 0, 100, 100, x, 45);
        uint outsideStroke = Sample(48);
        Assert.InRange(outsideStroke >> 24, 1u, 254u);
        Assert.Equal(Sample(44), outsideStroke);
        Assert.Equal(0u, Sample(14));
    }

    [Fact]
    public void CompositeSamplesMediaThenInkOverThePreviewBackgroundWithoutChangingProject()
    {
        using var device = new CanvasDevice(true);
        using var image = CanvasBitmap.CreateFromColors(device, [Microsoft.UI.Colors.Blue], 1, 1);
        var project = new EditorProject
        {
            InkLayers = [new() { Id = "ink-1", Opacity = 0.5, IsLocked = true }],
            Frames = [new()
            {
                Strokes = [[new() { X = 0.5, Y = 0.5, BrushWidth = 30, Pressure = 1, BrushColour = 0xFFFF0000 }]],
            }],
        };
        string before = EditorProjectSerialiser.Serialise(project);
        void DrawMedia(CanvasDrawingSession session, float width, float height) =>
            session.DrawImage(image, new Rect(25, 25, 50, 50), image.Bounds);

        uint mixed = InkColourSampling.SampleComposite(device, project, 0, 100, 100, 50, 50,
            0xFF07080A, DrawMedia);

        Assert.Equal(0xFF7F0080u, mixed);
        Assert.Equal(0xFF0000FFu, InkColourSampling.SampleComposite(device, project, 0,
            100, 100, 30, 30, 0xFF07080A, DrawMedia));
        Assert.Equal(0xFF07080Au, InkColourSampling.SampleComposite(device, project, 0,
            100, 100, 1, 1, 0xFF07080A, DrawMedia));
        Assert.Equal(before, EditorProjectSerialiser.Serialise(project));
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(50, 50)]
    [InlineData(70, 30)]
    [InlineData(99, 99)]
    public void CompositePixelMatchesFullFrameWithTransformedMediaAndText(int x, int y)
    {
        using var device = new CanvasDevice(true);
        using var image = CanvasBitmap.CreateFromColors(device, [Microsoft.UI.Colors.Green], 1, 1);
        var project = new EditorProject();
        var clip = new TimelineClipProject { Text = "Preview", Colour = 0xFF00FFFF, FontSize = 300 };
        void DrawMedia(CanvasDrawingSession session, float width, float height)
        {
            TimelineCompositor.DrawFitted(session, image, image.Bounds, width, height,
                0.5, 0.6, 0.4, 0.5f, rotationDegrees: 25);
            TimelineCompositor.DrawTitle(
                session, clip, width, height, 1, VideoTransformKeyframes.GetValue(clip, 0));
        }

        using var target = new CanvasRenderTarget(device, 100, 100, 96);
        using (CanvasDrawingSession session = target.CreateDrawingSession())
        {
            session.Clear(TimelineCompositor.ToColour(0xFF07080A));
            DrawMedia(session, 100, 100);
            TimelineCompositor.DrawInkFrame(session, project, 0, 100, 100, 1);
        }

        byte[] expected = target.GetPixelBytes(x, y, 1, 1);
        uint actual = InkColourSampling.SampleComposite(device, project, 0, 100, 100,
            x, y, 0xFF07080A, DrawMedia);

        Assert.Equal(InkColourSampling.FromPremultipliedBgra(expected[0], expected[1], expected[2], expected[3]), actual);
    }

    [Fact]
    public void CompositeDoesNotReturnAColourWhenMediaRenderingFails()
    {
        using var device = new CanvasDevice(true);
        Assert.Throws<InvalidOperationException>(() => InkColourSampling.SampleComposite(
            device, new EditorProject(), 0, 100, 100, 50, 50, 0xFF07080A,
            (_, _, _) => throw new InvalidOperationException("Media unavailable.")));
    }

    [Fact]
    public void SamplesRenderedInkWithOpacityAndExcludesHiddenLayersWithoutChangingTheProject()
    {
        using var device = new CanvasDevice(true);
        var project = new EditorProject
        {
            InkLayers = [
                new() { Id = "ink-1", Opacity = 0.5, IsLocked = true },
                new() { Id = "hidden", IsVisible = false }],
            Frames = [new()
            {
                Strokes = [[new() { X = 0.5, Y = 0.5, BrushWidth = 30, Pressure = 1, BrushColour = 0xFFFF0000 }]],
                LayerStrokes = new()
                {
                    ["hidden"] = [[new() { X = 0.5, Y = 0.5, BrushWidth = 30, Pressure = 1, BrushColour = 0xFF00FF00 }]],
                },
            }],
        };
        string before = EditorProjectSerialiser.Serialise(project);
        uint sampled = InkColourSampling.Sample(device, project, 0, 100, 100, 50, 50);
        Assert.Equal(0x7FFF0000u, sampled);
        Assert.Equal(0u, InkColourSampling.Sample(device, project, 0, 100, 100, 1, 1));
        Assert.Equal(before, EditorProjectSerialiser.Serialise(project));
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(12.75, 6.5, 12, 6)]
    [InlineData(100, 50, 99, 49)]
    public void MapsCanvasCoordinatesToPixelsIncludingTheFarEdge(double x, double y, int expectedX, int expectedY)
    {
        Assert.Equal((expectedX, expectedY), InkColourSampling.GetPixel(x, y, 100, 50));
    }

    [Fact]
    public void HandlesFractionalCanvasBounds()
    {
        Assert.Equal((100, 50), InkColourSampling.GetPixel(100.25, 50.5, 100.25, 50.5));
    }

    [Fact]
    public void GraphSamplingHandlesFractionalCanvasBounds()
    {
        using var device = new CanvasDevice(true);
        InkCompositeNode picture = InkCompositeGraphs.CreateNode(InkCompositeNodeKind.Picture, "picture", 0, 0);
        InkCompositeNode output = InkCompositeGraphs.CreateNode(InkCompositeNodeKind.Output, "output", 0, 0);
        output.Inputs[0] = picture.Id;
        var project = new EditorProject
        {
            CompositeGraph = new InkCompositeGraph { Enabled = true, Nodes = [picture, output] },
        };
        Assert.Equal(0xFF112233u, InkColourSampling.SampleComposite(device, project, 0,
            100.25, 50.5, 100.25, 50.5, 0xFF112233, (_, _, _) => { }));
    }

    [Theory]
    [InlineData(double.NaN, 0, 100, 50)]
    [InlineData(0, double.PositiveInfinity, 100, 50)]
    [InlineData(-1, 0, 100, 50)]
    [InlineData(0, 51, 100, 50)]
    [InlineData(0, 0, 0, 50)]
    public void RejectsInvalidAndOutsideCoordinates(double x, double y, double width, double height)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => InkColourSampling.GetPixel(x, y, width, height));
    }

    [Theory]
    [InlineData(0, 0, 255, 255, 0xFFFF0000u)]
    [InlineData(128, 64, 0, 128, 0x800080FFu)]
    [InlineData(12, 34, 56, 255, 0xFF38220Cu)]
    [InlineData(0, 0, 0, 0, 0u)]
    [InlineData(255, 255, 255, 0, 0u)]
    public void ConvertsPremultipliedPixelBytesToStraightArgb(byte blue, byte green, byte red, byte alpha, uint expected)
    {
        Assert.Equal(expected, InkColourSampling.FromPremultipliedBgra(blue, green, red, alpha));
    }
}
