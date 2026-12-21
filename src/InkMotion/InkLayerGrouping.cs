using System.Numerics;

namespace InkMotion;

public sealed class InkLayerGroup
{
    public string Id { get; set; } = $"group-{Guid.NewGuid():N}";
    public string Name { get; set; } = "Group";
    public string? ParentId { get; set; }
    public bool IsVisible { get; set; } = true;
    public double OffsetX { get; set; }
    public double OffsetY { get; set; }
    public double RotationDegrees { get; set; }
    public double Scale { get; set; } = 1;
    public List<InkGroupTransformKeyframe> TransformKeyframes { get; set; } = [];
}

internal readonly record struct InkGroupPlacement(bool IsVisible, Matrix3x2 Transform)
{
    public static InkGroupPlacement Identity => new(true, Matrix3x2.Identity);

    public bool TryMapToLayer(Vector2 point, float width, float height, out Vector2 local)
    {
        local = default;
        if (!IsVisible || !Matrix3x2.Invert(Transform, out Matrix3x2 inverse)) return false;
        local = Vector2.Transform(point, inverse);
        return local.X >= 0 && local.Y >= 0 && local.X <= width && local.Y <= height;
    }
}

internal sealed class InkGroupLayout
{
    private readonly Dictionary<string, InkGroupPlacement> _placements = new(StringComparer.Ordinal);
    private static readonly InkGroupLayout Empty = new();

    public InkGroupPlacement this[string? id] => id is null ? InkGroupPlacement.Identity : _placements[id];
    public bool IsVisible(InkLayerProject layer) => layer.IsVisible && this[layer.GroupId].IsVisible;

    public static InkGroupLayout Resolve(IReadOnlyList<InkLayerGroup> groups, float width = 1, float height = 1,
        double frame = 0)
    {
        if (groups.Count == 0) return Empty;
        var layout = new InkGroupLayout();
        var lookup = groups.ToDictionary(group => group.Id, StringComparer.Ordinal);
        var centre = new Vector2(width / 2, height / 2);

        InkGroupPlacement Place(InkLayerGroup group, int depth)
        {
            if (layout._placements.TryGetValue(group.Id, out var existing)) return existing;
            if (depth > InkLayerGrouping.MaximumDepth)
                throw new InvalidDataException("Ink groups cannot contain cycles or exceed 32 levels.");
            InkGroupPlacement parent = group.ParentId is null
                ? InkGroupPlacement.Identity : Place(lookup[group.ParentId], depth + 1);
            InkGroupTransform transform = InkGroupTransformKeyframes.GetValue(group, frame);
            Matrix3x2 local = Matrix3x2.CreateScale((float)transform.Scale, centre) *
                Matrix3x2.CreateRotation((float)(transform.RotationDegrees * Math.PI / 180), centre) *
                Matrix3x2.CreateTranslation((float)(transform.OffsetX * width), (float)(transform.OffsetY * height));
            return layout._placements[group.Id] = new(group.IsVisible && parent.IsVisible, local * parent.Transform);
        }

        foreach (InkLayerGroup group in groups) Place(group, 1);
        return layout;
    }
}

public static class InkLayerGrouping
{
    public const int MaximumGroups = 1000;
    public const int MaximumDepth = 32;

    public static InkLayerGroup Clone(InkLayerGroup group) => new()
    {
        Id = group.Id, Name = group.Name, ParentId = group.ParentId, IsVisible = group.IsVisible,
        OffsetX = group.OffsetX, OffsetY = group.OffsetY, RotationDegrees = group.RotationDegrees, Scale = group.Scale,
        TransformKeyframes = [.. group.TransformKeyframes],
    };

    public static string? Validate(IReadOnlyList<InkLayerGroup>? groups, IReadOnlyList<InkLayerProject> layers)
    {
        if (groups is null || groups.Count > MaximumGroups ||
            groups.Any(group => group is null || string.IsNullOrWhiteSpace(group.Id) ||
                string.IsNullOrWhiteSpace(group.Name) || group.Name.Length > 200) ||
            groups.Select(group => group.Id).Distinct(StringComparer.Ordinal).Count() != groups.Count)
        {
            return "Ink groups must have unique ids and non-empty names, with at most 1,000 groups.";
        }

        var lookup = groups.ToDictionary(group => group.Id, StringComparer.Ordinal);
        var scaleBounds = new Dictionary<string, (double Min, double Max)>(StringComparer.Ordinal);
        foreach (InkLayerGroup group in groups)
        {
            if (!InkGroupTransformKeyframes.IsValid(InkGroupTransformKeyframes.GetStaticValue(group)))
                return "Use a group scale of 10 to 1,000%, rotation from -360 to 360 degrees and offsets from -100 to 100%.";

            if (group.TransformKeyframes is null) return "Ink group transform keyframes must be a list.";
            int previous = -1;
            double min = double.PositiveInfinity, max = 0;
            foreach (InkGroupTransformKeyframe key in group.TransformKeyframes)
            {
                if (key is null || key.Frame <= previous || key.Frame == int.MaxValue ||
                    !InkGroupTransformKeyframes.IsValid(key.Transform))
                    return "Ink group transform keyframes must have distinct, increasing timeline frames and valid transforms.";
                previous = key.Frame;
                min = Math.Min(min, key.Transform.Scale);
                max = Math.Max(max, key.Transform.Scale);
            }
            scaleBounds[group.Id] = group.TransformKeyframes.Count == 0 ? (group.Scale, group.Scale) : (min, max);
        }

        foreach (InkLayerGroup group in groups)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            InkLayerGroup? current = group;
            double minimumScale = 1, maximumScale = 1;
            while (current is not null)
            {
                if (!visited.Add(current.Id) || visited.Count > MaximumDepth)
                {
                    return "Ink groups cannot contain cycles or exceed 32 levels.";
                }
                var (min, max) = scaleBounds[current.Id];
                minimumScale *= min;
                maximumScale *= max;
                if (current.ParentId is null)
                {
                    break;
                }
                if (!lookup.TryGetValue(current.ParentId, out current))
                {
                    return "Ink group parents must refer to existing groups.";
                }
            }
            // Linear interpolation stays inside each group's key range, even when ancestors have different key times.
            if (minimumScale < 1d / 64 || maximumScale > 64)
                return minimumScale == maximumScale
                    ? "The combined ink group scale must be between 1/64 and 64."
                    : "The combined ink group scale range must stay between 1/64 and 64.";
        }

        return layers.Any(layer => layer.GroupId is not null && !lookup.ContainsKey(layer.GroupId))
            ? "Ink layers must refer to an existing group."
            : null;
    }

    private static HashSet<string> Descendants(IReadOnlyList<InkLayerGroup> groups, string id)
    {
        var children = groups.ToLookup(group => group.ParentId);
        var result = new HashSet<string>(StringComparer.Ordinal) { id };
        var pending = new Stack<string>();
        pending.Push(id);
        while (pending.TryPop(out string? parent))
            foreach (InkLayerGroup child in children[parent])
                if (result.Add(child.Id)) pending.Push(child.Id);
        return result;
    }

    private static void RequireUnlocked(IReadOnlyList<InkLayerGroup> groups, IReadOnlyList<InkLayerProject> layers, string id)
    {
        var members = Descendants(groups, id);
        if (layers.Any(layer => layer.IsLocked && layer.GroupId is string key && members.Contains(key)))
            throw new InvalidOperationException("Unlock the group's layers before changing their placement.");
    }

    internal static void UpdateGroup(List<InkLayerGroup> groups, IReadOnlyList<InkLayerProject> layers,
        InkLayerGroup replacement)
    {
        int index = groups.FindIndex(group => group.Id == replacement.Id);
        if (index < 0) throw new InvalidOperationException("Select an existing group.");
        InkLayerGroup old = groups[index];
        if (old.ParentId != replacement.ParentId || old.OffsetX != replacement.OffsetX ||
            old.OffsetY != replacement.OffsetY || old.Scale != replacement.Scale ||
            old.RotationDegrees != replacement.RotationDegrees ||
            !old.TransformKeyframes.SequenceEqual(replacement.TransformKeyframes))
            RequireUnlocked(groups, layers, old.Id);
        var candidate = groups.ToList();
        candidate[index] = replacement;
        if (Validate(candidate, layers) is string error) throw new InvalidOperationException(error);
        groups[index] = replacement;
    }

    public static void MoveGroup(List<InkLayerGroup> groups, IReadOnlyList<InkLayerProject> layers,
        string id, string? parentId)
    {
        InkLayerGroup group = groups.FirstOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException("Select an existing group.");
        InkLayerGroup moved = Clone(group);
        moved.ParentId = parentId;
        UpdateGroup(groups, layers, moved);
    }

    public static void Ungroup(List<InkLayerGroup> groups, IReadOnlyList<InkLayerProject> layers, string id)
    {
        InkLayerGroup group = groups.FirstOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException("Select an existing group.");
        RequireUnlocked(groups, layers, id);
        // Removing a shrinking parent can put the surviving subtree outside the combined scale limit.
        var candidate = groups.Where(item => item.Id != id).Select(Clone).ToList();
        foreach (InkLayerGroup child in candidate.Where(item => item.ParentId == id))
            child.ParentId = group.ParentId;
        if (Validate(candidate, layers.Where(layer => layer.GroupId != id).ToList()) is string error)
            throw new InvalidOperationException(error);
        foreach (InkLayerGroup child in groups.Where(item => item.ParentId == id))
        {
            child.ParentId = group.ParentId;
        }
        foreach (InkLayerProject layer in layers.Where(item => item.GroupId == id))
        {
            layer.GroupId = group.ParentId;
        }
        groups.Remove(group);
    }

    public static void MoveInStack(IReadOnlyList<InkLayerGroup> groups, List<InkLayerProject> layers,
        string id, bool raise)
    {
        var members = Descendants(groups, id);
        bool Included(InkLayerProject layer) => layer.GroupId is string key && members.Contains(key);
        var block = layers.Where(Included).ToList();
        if (block.Count == 0) throw new InvalidOperationException("Add a layer to the group first.");

        // Gather interleaved members at the leading edge, then pass one neighbouring layer if possible.
        int first = layers.IndexOf(block[0]);
        int last = layers.IndexOf(block[^1]);
        int start = raise ? first : Math.Max(0, first - 1);
        int end = raise ? Math.Min(layers.Count - 1, last + 1) : last;
        var range = layers.GetRange(start, end - start + 1);
        if (range.Count == block.Count) throw new InvalidOperationException("Group is already at the stack edge.");
        if (range.Any(layer => layer.IsLocked || layer.IsHoldout))
            throw new InvalidOperationException("Cannot move a group through a drawing lock or an occlusion matte.");
        var others = range.Where(layer => !Included(layer));
        var candidate = layers.ToList();
        candidate.RemoveRange(start, range.Count);
        candidate.InsertRange(start, raise ? others.Concat(block) : block.Concat(others));

        static IEnumerable<(string Id, string? Base)> ClippingLinks(List<InkLayerProject> stack)
        {
            string? clipBase = null;
            foreach (InkLayerProject layer in stack)
            {
                if (layer.IsHoldout) clipBase = null;
                else if (layer.ClipToLayerBelow) yield return (layer.Id, clipBase);
                else clipBase = layer.Id;
            }
        }
        if (!ClippingLinks(layers).ToHashSet().SetEquals(ClippingLinks(candidate)))
            throw new InvalidOperationException("Move clipped layers together with their base or release the clipping mask.");

        layers.Clear();
        layers.AddRange(candidate);
    }

    public static string Path(IReadOnlyList<InkLayerGroup> groups, string? id) =>
        Path(groups.ToDictionary(group => group.Id, StringComparer.Ordinal), id);

    internal static string Path(IReadOnlyDictionary<string, InkLayerGroup> groups, string? id)
    {
        if (id is null)
        {
            return "No group";
        }
        var names = new List<string>();
        while (id is not null)
        {
            if (names.Count >= MaximumDepth || !groups.TryGetValue(id, out InkLayerGroup? group))
                throw new InvalidDataException("Invalid ink group path.");
            names.Add(group.Name);
            id = group.ParentId;
        }
        names.Reverse();
        return string.Join(" / ", names);
    }
}
