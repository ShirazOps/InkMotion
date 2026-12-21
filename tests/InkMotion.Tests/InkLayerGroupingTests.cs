using System.Numerics;
using Xunit;

namespace InkMotion.Tests;

public sealed class InkLayerGroupingTests
{
    [Theory]
    [InlineData(0, -0.5, 0.25, -180, 0.5)]
    [InlineData(2, -0.5, 0.25, -180, 0.5)]
    [InlineData(3.5, -0.125, -0.125, 0, 1.25)]
    [InlineData(5, 0.25, -0.5, 180, 2)]
    [InlineData(10, 0.25, -0.5, 180, 2)]
    public void GetValue_AnimatedGroup_InterpolatesAndHolds(
        double frame, double offsetX, double offsetY, double rotation, double scale)
    {
        var group = new InkLayerGroup
        {
            TransformKeyframes = [new(2, new(-0.5, 0.25, -180, 0.5)), new(5, new(0.25, -0.5, 180, 2))],
        };

        Assert.Equal(new InkGroupTransform(offsetX, offsetY, rotation, scale), InkGroupTransformKeyframes.GetValue(group, frame));
    }

    [Fact]
    public void Resolve_AnimatedAncestors_ComposeAtTheSameFrame()
    {
        InkLayerGroup[] groups =
        [
            new() { Id = "child", ParentId = "parent",
                TransformKeyframes = [new(2, new(0, 0, 0, 1)), new(6, new(0.2, 0, 0, 1))] },
            new() { Id = "parent",
                TransformKeyframes = [new(0, new(0, 0, 0, 1)), new(8, new(0, -0.2, 180, 2))] },
        ];

        InkGroupPlacement placement = InkGroupLayout.Resolve(groups, 200, 100, frame: 4)["child"];
        Vector2 screen = Vector2.Transform(new(100, 50), placement.Transform);
        Assert.True(Vector2.Distance(new(100, 70), screen) < 0.001);
        Assert.True(placement.TryMapToLayer(screen, 200, 100, out Vector2 local));
        Assert.True(Vector2.Distance(new(100, 50), local) < 0.001);
    }

    [Fact]
    public void Deserialise_Version99Group_PreservesStaticTransform()
    {
        EditorProject restored = EditorProjectSerialiser.Deserialise("""
            {"Version":99,"InkLayerGroups":[{"Id":"group","OffsetX":0.25,"RotationDegrees":90,"Scale":2}]}
            """);

        InkLayerGroup group = Assert.Single(restored.InkLayerGroups);
        Assert.Empty(group.TransformKeyframes);
        Assert.Equal(new InkGroupTransform(0.25, 0, 90, 2), InkGroupTransformKeyframes.GetValue(group, 48));
    }

    [Fact]
    public void SetAtFrame_DeserialisedGroup_DoesNotChangeSnapshotOrDuplicateKeys()
    {
        var project = new EditorProject
        {
            InkLayerGroups = [new() { Id = "group", TransformKeyframes = [new(4, new(0.25, 0, 60, 2))] }],
        };
        EditorProject restored = EditorProjectSerialiser.Deserialise(EditorProjectSerialiser.Serialise(project));
        EditorProject snapshot = CompoundTimelines.Clone(restored);
        InkLayerGroup group = Assert.Single(restored.InkLayerGroups);

        InkGroupTransformKeyframes.SetAtFrame(group, 2, new(0, 0, 0, 1));
        InkGroupTransformKeyframes.SetAtFrame(group, 4, new(0.5, 0, 90, 1));

        Assert.Equal(new[] { 2, 4 }, group.TransformKeyframes.Select(key => key.Frame));
        Assert.Equal(0.5, group.TransformKeyframes[1].Transform.OffsetX);
        Assert.Equal(new InkGroupTransformKeyframe(4, new(0.25, 0, 60, 2)),
            Assert.Single(snapshot.InkLayerGroups[0].TransformKeyframes));
    }

    [Fact]
    public void UpdateGroup_TransformKeyChangeWithLockedDescendant_IsRefused()
    {
        List<InkLayerGroup> groups = [new() { Id = "parent" }, new() { Id = "child", ParentId = "parent" }];
        InkLayerGroup edited = InkLayerGrouping.Clone(groups[0]);
        InkGroupTransformKeyframes.SetAtFrame(edited, 5, new(0.5, 0, 0, 1));

        Assert.Throws<InvalidOperationException>(() =>
            InkLayerGrouping.UpdateGroup(groups, new[] { new InkLayerProject { GroupId = "child", IsLocked = true } }, edited));
        Assert.Empty(groups[0].TransformKeyframes);
    }

    [Fact]
    public void Validate_NestedAnimatedScaleOutsideSafeRange_IsRefused()
    {
        InkLayerGroup[] groups =
        [
            new() { Id = "parent", Scale = 8 },
            new() { Id = "child", ParentId = "parent", TransformKeyframes = [new(0, new(0, 0, 0, 1)), new(3, new(0, 0, 0, 9))] },
        ];

        Assert.Contains("combined ink group scale range", InkLayerGrouping.Validate(groups, []));
    }

    [Fact]
    public void TryRemoveAtFrame_FinalKey_KeepsItsPoseAsTheStaticTransform()
    {
        var pose = new InkGroupTransform(0.5, 0, 45, 2);
        var group = new InkLayerGroup { TransformKeyframes = [new(4, pose)] };

        Assert.True(InkGroupTransformKeyframes.TryRemoveAtFrame(group, 4));
        Assert.Empty(group.TransformKeyframes);
        Assert.Equal(pose, InkGroupTransformKeyframes.GetValue(group, 0));
    }

    [Fact]
    public void Deserialise_DuplicateTransformKeyframes_IsRefused()
    {
        string json = EditorProjectSerialiser.Serialise(new EditorProject
        {
            InkLayerGroups = [new() { TransformKeyframes = [new(4, new(0, 0, 0, 1)), new(5, new(0.5, 0, 0, 1))] }],
        });

        Assert.Throws<InvalidDataException>(() =>
            EditorProjectSerialiser.Deserialise(json.Replace("\"Frame\": 5", "\"Frame\": 4", StringComparison.Ordinal)));
    }

    [Fact]
    public void NestedGroupsRoundTripAndCloneWithoutSharing()
    {
        var project = new EditorProject
        {
            InkLayerGroups =
            [
                new() { Id = "character", Name = "Character", IsVisible = false, RotationDegrees = 30 },
                new() { Id = "face", Name = "Face", ParentId = "character", OffsetX = 0.2, OffsetY = -0.3, Scale = 2 },
            ],
            InkLayers = [new() { GroupId = "face" }, new() { Id = "ink-2", Name = "Detail" }],
        };
        EditorProject restored = EditorProjectSerialiser.Deserialise(EditorProjectSerialiser.Serialise(project));
        EditorProject snapshot = CompoundTimelines.Clone(restored);
        restored.InkLayerGroups[0].Name = "Changed";
        restored.InkLayerGroups[0].IsVisible = true;
        restored.InkLayerGroups[1].Scale = 1;
        restored.InkLayers[0].GroupId = null;
        Assert.Equal("Character / Face", InkLayerGrouping.Path(snapshot.InkLayerGroups, snapshot.InkLayers[0].GroupId));
        Assert.False(snapshot.InkLayerGroups[0].IsVisible);
        Assert.Equal(30, snapshot.InkLayerGroups[0].RotationDegrees);
        InkLayerGroup child = snapshot.InkLayerGroups[1];
        Assert.Equal((0.2, -0.3, 2d), (child.OffsetX, child.OffsetY, child.Scale));
        Assert.Equal(new[] { "ink-1", "ink-2" }, snapshot.InkLayers.Select(layer => layer.Id));
    }

    [Fact]
    public void Resolve_ChildBeforeParent_MapsThroughParentAndBackOnWideCanvas()
    {
        InkLayerGroup[] groups = [
            new() { Id = "child", ParentId = "parent", OffsetX = 0.1 },
            new() { Id = "parent", RotationDegrees = 90, Scale = 1.5, OffsetY = -0.1 },
        ];
        InkGroupLayout layout = InkGroupLayout.Resolve(groups, 200, 100);
        InkGroupPlacement placement = layout["child"];
        Vector2 screen = Vector2.Transform(new Vector2(100, 50), placement.Transform);
        Assert.True(Vector2.Distance(screen, new Vector2(100, 70)) < 0.001);
        Assert.True(placement.TryMapToLayer(screen, 200, 100, out Vector2 local));
        Assert.True(Vector2.Distance(local, new Vector2(100, 50)) < 0.001);
        Assert.False(placement.TryMapToLayer(new(0, 0), 200, 100, out _));
    }

    [Fact]
    public void HasInk_HiddenAncestor_SuppressesEditingAndExportWithoutChangingChildren()
    {
        var project = new EditorProject
        {
            InkLayerGroups = [new() { Id = "a", IsVisible = false }, new() { Id = "b", ParentId = "a" }],
            InkLayers = [new() { GroupId = "b" }, new() { Id = "other", GroupId = "b", IsVisible = false }],
            Frames = [new() { Strokes = [[new() { X = 0.5, Y = 0.5 }]], ExposureFrames = 3 }],
        };
        InkGroupPlacement hidden = InkGroupLayout.Resolve(project.InkLayerGroups)["b"];
        Assert.False(hidden.TryMapToLayer(new(10, 10), 100, 100, out _));
        Assert.False(ExportPlanning.HasInk(project));
        Assert.Equal(0, ExportPlanning.GetInkDurationSeconds(project));
        project.InkLayerGroups[0].IsVisible = true;
        Assert.True(project.InkLayerGroups[1].IsVisible);
        Assert.True(project.InkLayers[0].IsVisible);
        Assert.False(project.InkLayers[1].IsVisible);
        Assert.Equal(3 / project.FrameRate, ExportPlanning.GetInkDurationSeconds(project));
    }

    [Fact]
    public void MoveInStack_InterleavedDescendants_MoveAsOneStableBlock()
    {
        List<InkLayerGroup> groups = [new() { Id = "a" }, new() { Id = "b", ParentId = "a" }];
        List<InkLayerProject> layers =
        [
            new() { Id = "first", GroupId = "a" }, new() { Id = "outside" },
            new() { Id = "second", GroupId = "b" }, new() { Id = "above" }, new() { Id = "top" },
        ];
        InkLayerGrouping.MoveInStack(groups, layers, "a", raise: true);
        Assert.Equal(new[] { "outside", "above", "first", "second", "top" }, layers.Select(layer => layer.Id));
        InkLayerGrouping.MoveInStack(groups, layers, "a", raise: false);
        Assert.Equal(new[] { "outside", "first", "second", "above", "top" }, layers.Select(layer => layer.Id));
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("member")]
    [InlineData("clipped")]
    [InlineData("holdout")]
    public void MoveInStack_ProtectedBoundary_RejectsEntireMove(string boundary)
    {
        List<InkLayerGroup> groups = [new() { Id = "a" }];
        List<InkLayerProject> layers =
        [
            new() { Id = "lower", GroupId = "a", IsLocked = boundary == "member" },
            new() { Id = "upper", IsLocked = boundary == "locked", IsHoldout = boundary == "holdout" },
            new() { Id = "detail", ClipToLayerBelow = boundary == "clipped" },
        ];
        Assert.Throws<InvalidOperationException>(() => InkLayerGrouping.MoveInStack(groups, layers, "a", true));
        Assert.Equal(new[] { "lower", "upper", "detail" }, layers.Select(layer => layer.Id));
    }

    [Fact]
    public void UpdateGroup_ExcessiveScaleOrLockedDescendant_RejectsWithoutMutation()
    {
        List<InkLayerGroup> groups = [new() { Id = "a" }, new() { Id = "b", ParentId = "a", Scale = 10 }];
        List<InkLayerProject> layers = [new() { GroupId = "b" }];
        var update = new InkLayerGroup { Id = "a", Scale = 7 };
        Assert.Throws<InvalidOperationException>(() => InkLayerGrouping.UpdateGroup(groups, layers, update));
        update.Scale = 2;
        layers[0].IsLocked = true;
        Assert.Throws<InvalidOperationException>(() => InkLayerGrouping.UpdateGroup(groups, layers, update));
        Assert.Equal(1, groups[0].Scale);
    }

    [Fact]
    public void Ungroup_RemovingCompensatingScale_RejectsWithoutDetachingMembers()
    {
        List<InkLayerGroup> groups =
        [
            new() { Id = "a", Scale = 10 }, new() { Id = "b", ParentId = "a", Scale = 0.1 },
            new() { Id = "c", ParentId = "b", Scale = 10 },
        ];
        List<InkLayerProject> layers = [new() { GroupId = "b" }];
        Assert.Throws<InvalidOperationException>(() => InkLayerGrouping.Ungroup(groups, layers, "b"));
        Assert.Equal("b", groups[2].ParentId);
        Assert.Equal("b", layers[0].GroupId);
    }

    [Fact]
    public void MergeLayerDown_DifferentGroups_DoesNotCombineLocalDrawings()
    {
        List<InkLayerProject> layers = [new(), new() { Id = "ink-2", GroupId = "a" }];
        Assert.Throws<InvalidOperationException>(() => InkEditing.MergeLayerDown(layers, [new()], "ink-2"));
        Assert.Equal(2, layers.Count);
    }

    [Fact]
    public void LegacyProjectMigratesUngrouped()
    {
        EditorProject restored = EditorProjectSerialiser.Deserialise("""{"Version":98}""");
        Assert.Equal(EditorProject.CurrentVersion, restored.Version);
        Assert.Empty(restored.InkLayerGroups);
        Assert.Null(restored.InkLayers[0].GroupId);
    }

    [Fact]
    public void InvalidReparentLeavesHierarchyUnchanged()
    {
        var groups = new List<InkLayerGroup>
        {
            new() { Id = "parent", Name = "Parent" },
            new() { Id = "child", Name = "Child", ParentId = "parent" },
        };
        var layers = new List<InkLayerProject> { new() { GroupId = "child" } };
        Assert.Throws<InvalidOperationException>(() => InkLayerGrouping.MoveGroup(groups, layers, "parent", "child"));
        Assert.Throws<InvalidOperationException>(() => InkLayerGrouping.MoveGroup(groups, layers, "child", "missing"));
        Assert.Null(groups[0].ParentId);
        Assert.Equal("parent", groups[1].ParentId);
        Assert.Equal("child", layers[0].GroupId);
    }

    [Fact]
    public void ExcessiveDepthIsRejectedWithoutMutation()
    {
        var groups = Enumerable.Range(0, InkLayerGrouping.MaximumDepth)
            .Select(index => new InkLayerGroup { Id = $"g{index}", Name = $"Group {index}", ParentId = index == 0 ? null : $"g{index - 1}" })
            .ToList();
        groups.Add(new() { Id = "extra", Name = "Extra" });
        Assert.Throws<InvalidOperationException>(() =>
            InkLayerGrouping.MoveGroup(groups, new[] { new InkLayerProject() }, "extra", $"g{InkLayerGrouping.MaximumDepth - 1}"));
        Assert.Null(groups[^1].ParentId);
    }

    [Fact]
    public void UngroupPromotesChildrenWithoutChangingLayerOrderOrDrawings()
    {
        var groups = new List<InkLayerGroup>
        {
            new() { Id = "parent", Name = "Parent" },
            new() { Id = "middle", Name = "Middle", ParentId = "parent" },
            new() { Id = "child", Name = "Child", ParentId = "middle" },
        };
        var layers = new List<InkLayerProject>
        {
            new() { GroupId = "middle" },
            new() { Id = "ink-2", Name = "Detail", GroupId = "child" },
        };
        InkLayerGrouping.Ungroup(groups, layers, "middle");
        Assert.Equal("parent", groups[1].ParentId);
        Assert.Equal("parent", layers[0].GroupId);
        Assert.Equal("child", layers[1].GroupId);
        Assert.Equal(new[] { "ink-1", "ink-2" }, layers.Select(layer => layer.Id));
    }

    [Theory]
    [InlineData("""{"Version":99,"InkLayerGroups":[{"Id":"a","Name":"A","ParentId":"a"}]}""")]
    [InlineData("""{"Version":99,"InkLayerGroups":[{"Id":"a","Name":"A","ParentId":"missing"}]}""")]
    [InlineData("""{"Version":99,"InkLayerGroups":[{"Id":"a","Name":"A"},{"Id":"a","Name":"B"}]}""")]
    [InlineData("""{"Version":99,"InkLayers":[{"Id":"ink-1","Name":"Ink","GroupId":"missing"}]}""")]
    [InlineData("""{"Version":99,"InkLayerGroups":[{"Scale":0}]}""")]
    [InlineData("""{"Version":99,"InkLayerGroups":[{"OffsetY":-2}]}""")]
    [InlineData("""{"Version":99,"InkLayerGroups":[{"RotationDegrees":361}]}""")]
    public void InvalidSavedGroupsAreRejected(string json) =>
        Assert.Throws<InvalidDataException>(() => EditorProjectSerialiser.Deserialise(json));
}
