namespace InkMotion;

public readonly record struct InkGroupTransform(double OffsetX, double OffsetY, double RotationDegrees, double Scale);

public sealed record InkGroupTransformKeyframe(int Frame, InkGroupTransform Transform);

internal static class InkGroupTransformKeyframes
{
    public static InkGroupTransform GetStaticValue(InkLayerGroup group) =>
        new(group.OffsetX, group.OffsetY, group.RotationDegrees, group.Scale);

    public static void SetStaticValue(InkLayerGroup group, InkGroupTransform value) =>
        (group.OffsetX, group.OffsetY, group.RotationDegrees, group.Scale) = value;

    public static InkGroupTransform GetValue(InkLayerGroup group, double frame)
    {
        List<InkGroupTransformKeyframe> keys = group.TransformKeyframes;
        if (keys.Count == 0) return GetStaticValue(group);
        int right = LowerBound(keys, frame);
        if (right == 0) return keys[0].Transform;
        if (right == keys.Count) return keys[^1].Transform;
        if (keys[right].Frame == frame) return keys[right].Transform;

        InkGroupTransformKeyframe previous = keys[right - 1], next = keys[right];
        double amount = (frame - previous.Frame) / (next.Frame - previous.Frame);
        return new(
            Interpolate(previous.Transform.OffsetX, next.Transform.OffsetX, amount),
            Interpolate(previous.Transform.OffsetY, next.Transform.OffsetY, amount),
            Interpolate(previous.Transform.RotationDegrees, next.Transform.RotationDegrees, amount),
            Interpolate(previous.Transform.Scale, next.Transform.Scale, amount));
    }

    public static int IndexAtFrame(InkLayerGroup group, int frame)
    {
        int index = LowerBound(group.TransformKeyframes, frame);
        return index < group.TransformKeyframes.Count && group.TransformKeyframes[index].Frame == frame ? index : -1;
    }

    public static void SetAtFrame(InkLayerGroup group, int frame, InkGroupTransform transform)
    {
        List<InkGroupTransformKeyframe> keys = group.TransformKeyframes;
        int index = LowerBound(keys, frame);
        var key = new InkGroupTransformKeyframe(frame, transform);
        if (index < keys.Count && keys[index].Frame == frame) keys[index] = key;
        else keys.Insert(index, key);
    }

    public static bool TryRemoveAtFrame(InkLayerGroup group, int frame)
    {
        int index = IndexAtFrame(group, frame);
        if (index < 0) return false;
        if (group.TransformKeyframes.Count == 1) SetStaticValue(group, group.TransformKeyframes[index].Transform);
        group.TransformKeyframes.RemoveAt(index);
        return true;
    }

    public static bool IsValid(InkGroupTransform value) =>
        value.Scale is >= 0.1 and <= 10 && Math.Abs(value.RotationDegrees) <= 360 &&
        Math.Abs(value.OffsetX) <= 1 && Math.Abs(value.OffsetY) <= 1;

    private static double Interpolate(double from, double to, double amount) => from + (to - from) * amount;

    private static int LowerBound(List<InkGroupTransformKeyframe> keys, double frame)
    {
        int low = 0, high = keys.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (keys[middle].Frame < frame) low = middle + 1;
            else high = middle;
        }
        return low;
    }
}
