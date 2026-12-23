using System.Numerics;
using System.Text.Json;
using Xunit;

namespace InkMotion.Tests;

public sealed class InkCompositeParticleInteractionTests
{
    [Fact]
    public void ForcesAttractOrRepelAndRemainDeterministic()
    {
        var obstacles = new[] { new InkCompositeParticleInteraction.Obstacle(new Vector2(1, 0), 0.1f) };
        var settings = new InkCompositeParticleSettings { Gravity = 0, InteractionForce = 0.1 };
        Vector2 attracted = InkCompositeParticleInteraction.Simulate(settings, Vector2.Zero, Vector2.Zero, 1, obstacles);
        Assert.True(attracted.X > 0);
        Assert.Equal(attracted, InkCompositeParticleInteraction.Simulate(settings, Vector2.Zero, Vector2.Zero, 1, obstacles));
        settings.InteractionForce = -0.1;
        Vector2 repelled = InkCompositeParticleInteraction.Simulate(settings, Vector2.Zero, Vector2.Zero, 1, obstacles);
        Assert.True(repelled.X < 0);
    }

    [Fact]
    public void SweptCollisionBouncesEvenWhenMovingQuickly()
    {
        var obstacles = new[] { new InkCompositeParticleInteraction.Obstacle(new Vector2(1, 0), 0.1f) };
        var settings = new InkCompositeParticleSettings { Gravity = 0, CollideWithObjects = true, Restitution = 1 };
        Vector2 bounced = InkCompositeParticleInteraction.Simulate(settings, Vector2.Zero, new Vector2(2, 0), 1, obstacles);
        Assert.True(bounced.X < 0.8f, $"Unexpected position: {bounced}");
        settings.CollideWithObjects = false;
        Vector2 unimpeded = InkCompositeParticleInteraction.Simulate(settings, Vector2.Zero, new Vector2(2, 0), 1, obstacles);
        Assert.InRange(unimpeded.X, 1.99f, 2.01f);
    }

    [Fact]
    public void SceneProjectionUsesCameraAndIgnoresInvisibleObjects()
    {
        var scene = new InkCompositeScene3D
        {
            CameraYaw = 0, CameraPitch = 0,
            Objects = [new() { Shape = InkComposite3DShape.Cube }, new() { Visible = false }],
        };
        List<InkCompositeParticleInteraction.Obstacle> obstacles = InkCompositeParticleInteraction.Project(scene, 200, 100);
        InkCompositeParticleInteraction.Obstacle obstacle = Assert.Single(obstacles);
        Assert.InRange(obstacle.Centre.X, 0.999f, 1.001f);
        Assert.InRange(obstacle.Centre.Y, 0.499f, 0.501f);
        Assert.True(obstacle.Radius > 0);
    }

    [Fact]
    public void InteractionScenePersistsAndRejectsMissingOrWrongNode()
    {
        var particle = InkCompositeGraphs.CreateNode(InkCompositeNodeKind.Particles, "particles", 0, 0);
        particle.Particles!.InteractionSceneId = "scene";
        particle.Particles.InteractionForce = -0.4;
        particle.Particles.CollideWithObjects = true;
        var scene = InkCompositeGraphs.CreateNode(InkCompositeNodeKind.Scene3D, "scene", 0, 0);
        var output = InkCompositeGraphs.CreateNode(InkCompositeNodeKind.Output, "output", 0, 0);
        output.Inputs[0] = particle.Id;
        var project = new EditorProject { CompositeGraph = new() { Enabled = true, Nodes = [particle, scene, output] } };
        Assert.Null(InkCompositeGraphs.Validate(project.CompositeGraph));
        EditorProject restored = EditorProjectSerialiser.Deserialise(EditorProjectSerialiser.Serialise(project));
        InkCompositeParticleSettings saved = restored.CompositeGraph!.Nodes[0].Particles!;
        Assert.Equal("scene", saved.InteractionSceneId);
        Assert.Equal(-0.4, saved.InteractionForce);
        Assert.True(saved.CollideWithObjects);
        project.CompositeGraph.Nodes.Remove(scene);
        Assert.NotNull(InkCompositeGraphs.Validate(project.CompositeGraph));
        project.CompositeGraph.Nodes.Add(InkCompositeGraphs.CreateNode(InkCompositeNodeKind.Picture, "scene", 0, 0));
        Assert.NotNull(InkCompositeGraphs.Validate(project.CompositeGraph));
        EditorProject oldProject = EditorProjectSerialiser.Deserialise("""{"Version":92}""");
        Assert.Equal(EditorProject.CurrentVersion, oldProject.Version);
        Assert.Null(new InkCompositeParticleSettings().InteractionSceneId);
    }

    [Fact]
    public void MissingCollisionModePreservesCircularBehaviourAndNewModePersists()
    {
        var old = JsonSerializer.Deserialize<InkCompositeParticleSettings>("""{"CollideWithObjects":true,"Gravity":0,"Restitution":1}""")!;
        Assert.Equal(InkCompositeParticleCollisionMode.CircularBounds, old.CollisionMode);
        var obstacles = new[] { new InkCompositeParticleInteraction.Obstacle(new Vector2(1, 0), 0.1f) };
        Vector2 legacy = InkCompositeParticleInteraction.Simulate(old, Vector2.Zero, new Vector2(2, 0), 1, obstacles);
        Assert.True(legacy.X < 0.8f);
        old.CollisionMode = InkCompositeParticleCollisionMode.ProjectedConvexHull;
        var restored = JsonSerializer.Deserialize<InkCompositeParticleSettings>(JsonSerializer.Serialize(old))!;
        Assert.Equal(old.CollisionMode, restored.CollisionMode);
        Assert.True(InkCompositeParticles.IsValid(restored));
        restored.CollisionMode = (InkCompositeParticleCollisionMode)99;
        Assert.False(InkCompositeParticles.IsValid(restored));
    }

    [Fact]
    public void HullProjectionAppliesTranslationScaleRotationAndSpin()
    {
        var item = new InkComposite3DObject { Shape = InkComposite3DShape.Plane, X = 0.5, ScaleX = 2, ScaleY = 1 };
        var scene = new InkCompositeScene3D { CameraYaw = 0, CameraPitch = 0, Objects = [item] };
        Vector2[] original = Assert.Single(InkCompositeParticleHulls.Project(scene, 100, 100, 0));
        float focal = 1 / MathF.Tan(MathF.PI / 8);
        Assert.InRange(original.Min(p => p.X), 0.5f - (0.5f * focal / 8) - 0.0001f, 0.5f - (0.5f * focal / 8) + 0.0001f);
        Assert.InRange(original.Max(p => p.X), 0.5f + (1.5f * focal / 8) - 0.0001f, 0.5f + (1.5f * focal / 8) + 0.0001f);
        item.RotationZ = 90;
        Vector2[] rotated = Assert.Single(InkCompositeParticleHulls.Project(scene, 100, 100, 0));
        Assert.InRange(rotated.Max(p => p.X) - rotated.Min(p => p.X), focal / 8 - 0.0001f, focal / 8 + 0.0001f);
        Assert.InRange(rotated.Max(p => p.Y) - rotated.Min(p => p.Y), focal / 4 - 0.0001f, focal / 4 + 0.0001f);
        item.RotationZ = 0;
        item.SpinZ = 90;
        Assert.Equal(rotated, Assert.Single(InkCompositeParticleHulls.Project(scene, 100, 100, 1)));
    }

    [Fact]
    public void HullProjectionClipsAndIgnoresInvisibleOrDegenerateGeometry()
    {
        var scene = new InkCompositeScene3D
        {
            CameraYaw = 0, CameraPitch = 0,
            Objects =
            [
                new() { Shape = InkComposite3DShape.Plane, Visible = false },
                new() { Shape = InkComposite3DShape.Plane, Z = 5 },
                new() { Shape = InkComposite3DShape.Plane, X = 50 },
                new() { Shape = InkComposite3DShape.Plane, RotationY = 90 },
                new() { Shape = InkComposite3DShape.Plane, X = 1.5, ScaleX = 4 },
            ],
        };
        Vector2[] clipped = Assert.Single(InkCompositeParticleHulls.Project(scene, 100, 100, 0));
        Assert.All(clipped, point => { Assert.InRange(point.X, -0.0001f, 1.0001f); Assert.InRange(point.Y, -0.0001f, 1.0001f); });
        Assert.Contains(clipped, point => point.X > 0.999f);
        scene.Objects.Add(new() { Shape = InkComposite3DShape.Cube, Z = 3.95 });
        Assert.Equal(2, InkCompositeParticleHulls.Project(scene, 100, 100, 0).Count);
    }

    [Fact]
    public void HullCollisionUsesSurfaceRadiusAndRestitutionWithoutTriangleSeams()
    {
        var scene = new InkCompositeScene3D { CameraYaw = 0, CameraPitch = 0,
            Objects = [new() { Shape = InkComposite3DShape.Plane }] };
        List<Vector2[]> hulls = InkCompositeParticleHulls.Project(scene, 100, 100, 0);
        Assert.Equal(4, Assert.Single(hulls).Length);
        var settings = new InkCompositeParticleSettings { Gravity = 0, CollideWithObjects = true,
            CollisionMode = InkCompositeParticleCollisionMode.ProjectedConvexHull, Size = 0.1, Restitution = 1 };
        float left = hulls[0].Min(p => p.X);
        Vector2 bounced = InkCompositeParticleInteraction.Simulate(settings, new(left - 0.2f, 0.5f), new(1, 0), 0.3, [], hulls);
        Assert.InRange(bounced.X, left - 0.21f, left - 0.19f);
        Vector2 missed = InkCompositeParticleInteraction.Simulate(settings, new(left - 0.2f, 0.05f), new(1, 0), 0.3, [], hulls);
        Assert.InRange(missed.X, left + 0.099f, left + 0.101f);
        settings.Restitution = 0;
        Vector2 stopped = InkCompositeParticleInteraction.Simulate(settings, new(left - 0.2f, 0.5f), new(1, 0), 0.3, [], hulls);
        Assert.InRange(stopped.X, left - 0.051f, left - 0.049f);
        Assert.Equal(stopped, InkCompositeParticleInteraction.Simulate(settings, new(left - 0.2f, 0.5f), new(1, 0), 0.3, [], hulls));
    }

    [Fact]
    public void ImportedOverlappingTrianglesProduceOneHullAndMultipleObjectsCollide()
    {
        var a = new InkMeshVertex(-1, -1, 0);
        var b = new InkMeshVertex(1, -1, 0);
        var c = new InkMeshVertex(1, 1, 0);
        var d = new InkMeshVertex(-1, 1, 0);
        var scene = new InkCompositeScene3D
        {
            CameraYaw = 0, CameraPitch = 0,
            Objects =
            [
                new() { Shape = InkComposite3DShape.Mesh, Mesh = new InkCompositeMesh
                    { Triangles = [new(a, b, c), new(a, c, d), new(a, b, d)] } },
                new() { Shape = InkComposite3DShape.Plane, X = 2 },
            ],
        };
        List<Vector2[]> hulls = InkCompositeParticleHulls.Project(scene, 100, 100, 0);
        Assert.Equal(2, hulls.Count);
        Assert.Equal(4, hulls[0].Length);
        var settings = new InkCompositeParticleSettings { Gravity = 0, CollideWithObjects = true,
            CollisionMode = InkCompositeParticleCollisionMode.ProjectedConvexHull, Restitution = 1 };
        float right = hulls[1].Max(point => point.X);
        Vector2 result = InkCompositeParticleInteraction.Simulate(settings, new(right + 0.1f, 0.5f),
            new(-1, 0), 0.3, [], hulls);
        Assert.True(result.X > right + 0.1f);
    }

    [Fact]
    public void HullMissDoesNotBounceFromTheLargerCircularProxy()
    {
        var scene = new InkCompositeScene3D
        {
            CameraYaw = 0, CameraPitch = 0,
            Objects = [new() { Shape = InkComposite3DShape.Plane, ScaleX = 2, ScaleY = 0.5 }],
        };
        var settings = new InkCompositeParticleSettings { Gravity = 0, CollideWithObjects = true, Restitution = 1 };
        List<InkCompositeParticleInteraction.Obstacle> circles = InkCompositeParticleInteraction.Project(scene, 100, 100);
        List<Vector2[]> hulls = InkCompositeParticleHulls.Project(scene, 100, 100, 0);
        Vector2 start = new(0.1f, 0.7f), velocity = Vector2.UnitX;
        Vector2 circular = InkCompositeParticleInteraction.Simulate(settings, start, velocity, 0.7, circles);
        settings.CollisionMode = InkCompositeParticleCollisionMode.ProjectedConvexHull;
        Vector2 hull = InkCompositeParticleInteraction.Simulate(settings, start, velocity, 0.7, circles, hulls);
        Assert.True(circular.X < 0.6f);
        Assert.InRange(hull.X, 0.799f, 0.801f);
    }

    [Fact]
    public void OverlappingObjectsDoNotTrapAnInitiallyEmbeddedParticle()
    {
        Vector2[] left = [new(0, 0), new(2, 0), new(2, 20), new(0, 20)];
        Vector2[] right = [new(1, 0), new(3, 0), new(3, 20), new(1, 20)];
        var settings = new InkCompositeParticleSettings { Gravity = 0, CollideWithObjects = true,
            CollisionMode = InkCompositeParticleCollisionMode.ProjectedConvexHull, Size = 0.1 };
        Vector2 result = InkCompositeParticleInteraction.Simulate(settings, new(1.5f, 10), Vector2.Zero, 0.1, [], [left, right]);
        Assert.True(result.Y < -0.049f || result.Y > 20.049f || result.X < -0.049f || result.X > 3.049f);
    }
}
