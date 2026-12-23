using System.Numerics;

namespace InkMotion;

internal static class InkCompositeParticleHulls
{
    public static List<Vector2[]> Project(InkCompositeScene3D scene, float width, float height, double seconds)
    {
        Matrix4x4 projection = InkCompositeScene3DRenderer.ViewProjection(scene, width, height);
        var hulls = new List<Vector2[]>();
        foreach (InkComposite3DObject item in scene.Objects.Where(item => item.Visible))
        {
            Matrix4x4 transform = InkCompositeScene3DRenderer.WorldMatrix(item, seconds) * projection;
            var points = new List<Vector2>();
            foreach (InkCompositeScene3DRenderer.Triangle triangle in InkCompositeScene3DRenderer.GetMesh(item))
            {
                var polygon = new List<Vector4>
                {
                    Vector4.Transform(new Vector4(triangle.A, 1), transform),
                    Vector4.Transform(new Vector4(triangle.B, 1), transform),
                    Vector4.Transform(new Vector4(triangle.C, 1), transform),
                };
                for (int plane = 0; plane < 6 && polygon.Count >= 3; plane++)
                {
                    var clipped = new List<Vector4>();
                    Vector4 previous = polygon[^1];
                    float previousDistance = InkCompositeScene3DRenderer.ClipDistance(previous, plane);
                    foreach (Vector4 current in polygon)
                    {
                        float currentDistance = InkCompositeScene3DRenderer.ClipDistance(current, plane);
                        if ((previousDistance >= 0) != (currentDistance >= 0))
                            clipped.Add(Vector4.Lerp(previous, current, previousDistance / (previousDistance - currentDistance)));
                        if (currentDistance >= 0) clipped.Add(current);
                        previous = current;
                        previousDistance = currentDistance;
                    }
                    polygon = clipped;
                }
                if (polygon.Count < 3 || polygon.Any(point => point.W <= 0 || !float.IsFinite(point.W))) continue;
                var projected = polygon.Select(point => new Vector2(
                    ((point.X / point.W) + 1) * width / (2 * height),
                    (1 - (point.Y / point.W)) / 2)).ToArray();
                if (projected.Any(point => !float.IsFinite(point.X) || !float.IsFinite(point.Y))) continue;
                bool hasArea = false;
                for (int index = 1; index < projected.Length - 1; index++)
                    hasArea |= Math.Abs(Cross(projected[index] - projected[0], projected[index + 1] - projected[0])) > 1e-8;
                if (hasArea) points.AddRange(projected);
            }
            Vector2[] hull = ConvexHull(points);
            if (hull.Length >= 3) hulls.Add(hull);
        }
        return hulls;
    }

    private static double Cross(Vector2 a, Vector2 b) => ((double)a.X * b.Y) - ((double)a.Y * b.X);

    private static Vector2[] ConvexHull(List<Vector2> points)
    {
        Vector2[] sorted = points.Distinct().OrderBy(point => point.X).ThenBy(point => point.Y).ToArray();
        if (sorted.Length < 3) return [];
        var hull = new List<Vector2>();
        foreach (Vector2 point in sorted)
        {
            while (hull.Count >= 2 && Cross(hull[^1] - hull[^2], point - hull[^1]) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }
        int lowerCount = hull.Count;
        for (int index = sorted.Length - 2; index >= 0; index--)
        {
            Vector2 point = sorted[index];
            while (hull.Count > lowerCount && Cross(hull[^1] - hull[^2], point - hull[^1]) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }
        hull.RemoveAt(hull.Count - 1);
        return hull.Count >= 3 ? [.. hull] : [];
    }

    public static void Move(ref Vector2 position, ref Vector2 velocity, float dt, float radius,
        float restitution, IReadOnlyList<Vector2[]> hulls)
    {
        for (int iteration = 0; iteration < 32 && dt > 1e-7f; iteration++)
        {
            bool penetrating = false;
            foreach (Vector2[] hull in hulls)
            {
                if (!Penetration(position, radius, hull, out Vector2 normal, out float depth)) continue;
                position += normal * (depth + 0.0001f);
                float inward = Vector2.Dot(velocity, normal);
                if (inward < 0) velocity -= (1 + restitution) * inward * normal;
                penetrating = true;
            }
            if (penetrating)
            {
                if (iteration == 7) EscapeOverlaps(ref position, ref velocity, radius, restitution, hulls);
                continue;
            }

            Vector2 displacement = velocity * dt;
            float earliest = 1;
            Vector2 hitNormal = default;
            bool hit = false;
            foreach (Vector2[] hull in hulls)
            {
                for (int index = 0; index < hull.Length; index++)
                {
                    Vector2 a = hull[index], b = hull[(index + 1) % hull.Length];
                    Vector2 edge = b - a;
                    float length = edge.Length();
                    Vector2 normal = new(edge.Y / length, -edge.X / length);
                    float approach = Vector2.Dot(displacement, normal);
                    if (approach < -1e-10f)
                    {
                        float fraction = (radius - Vector2.Dot(position - a, normal)) / approach;
                        Vector2 contact = position + (fraction * displacement) - (radius * normal);
                        float along = Vector2.Dot(contact - a, edge) / (length * length);
                        if (fraction >= 0 && fraction <= earliest && along >= 0 && along <= 1)
                        {
                            earliest = fraction;
                            hitNormal = normal;
                            hit = true;
                        }
                    }
                    Vector2 relative = position - a;
                    float quadratic = displacement.LengthSquared();
                    float linear = Vector2.Dot(relative, displacement);
                    float discriminant = (linear * linear) - (quadratic * (relative.LengthSquared() - (radius * radius)));
                    if (quadratic <= 1e-12f || linear >= 0 || discriminant < 0) continue;
                    float vertexFraction = (-linear - MathF.Sqrt(discriminant)) / quadratic;
                    if (vertexFraction < 0 || vertexFraction > earliest) continue;
                    Vector2 vertexNormal = position + (vertexFraction * displacement) - a;
                    if (vertexNormal.LengthSquared() < 1e-12f) continue;
                    earliest = vertexFraction;
                    hitNormal = Vector2.Normalize(vertexNormal);
                    hit = true;
                }
            }
            if (!hit)
            {
                position += displacement;
                return;
            }
            position += displacement * earliest;
            velocity -= (1 + restitution) * Vector2.Dot(velocity, hitNormal) * hitNormal;
            position += hitNormal * 0.0001f;
            dt *= 1 - earliest;
        }
    }

    private static void EscapeOverlaps(ref Vector2 position, ref Vector2 velocity, float radius, float restitution,
        IReadOnlyList<Vector2[]> hulls)
    {
        Vector2 start = position, best = position, bestDirection = default;
        float bestDistance = float.PositiveInfinity;
        foreach (Vector2 direction in new[] { Vector2.UnitX, -Vector2.UnitX, Vector2.UnitY, -Vector2.UnitY })
        {
            Vector2 candidate = start;
            for (int pass = 0; pass <= hulls.Count; pass++)
            {
                bool moved = false;
                foreach (Vector2[] hull in hulls)
                {
                    if (!Penetration(candidate, radius, hull, out _, out _)) continue;
                    float low = 0;
                    float high = hull.Max(vertex => Vector2.Dot(vertex - candidate, direction)) + radius + 0.001f;
                    for (int search = 0; search < 24; search++)
                    {
                        float middle = (low + high) / 2;
                        if (Penetration(candidate + (direction * middle), radius, hull, out _, out _)) low = middle;
                        else high = middle;
                    }
                    candidate += direction * (high + 0.0001f);
                    moved = true;
                }
                if (!moved) break;
            }
            float distance = Vector2.DistanceSquared(start, candidate);
            if (distance >= bestDistance || hulls.Any(hull => Penetration(candidate, radius, hull, out _, out _))) continue;
            bestDistance = distance;
            best = candidate;
            bestDirection = direction;
        }
        if (!float.IsFinite(bestDistance))
            throw new InvalidOperationException("Could not resolve overlapping projected particle collision hulls.");
        position = best;
        float inward = Vector2.Dot(velocity, bestDirection);
        if (inward < 0) velocity -= (1 + restitution) * inward * bestDirection;
    }

    private static bool Penetration(Vector2 position, float radius, Vector2[] hull, out Vector2 normal, out float depth)
    {
        bool inside = true;
        float closestSquared = float.PositiveInfinity;
        Vector2 closest = default, edgeNormal = default;
        for (int index = 0; index < hull.Length; index++)
        {
            Vector2 a = hull[index], edge = hull[(index + 1) % hull.Length] - a;
            float lengthSquared = edge.LengthSquared();
            if (Cross(edge, position - a) < 0) inside = false;
            float along = Math.Clamp(Vector2.Dot(position - a, edge) / lengthSquared, 0, 1);
            Vector2 candidate = a + (along * edge);
            float distanceSquared = Vector2.DistanceSquared(position, candidate);
            if (distanceSquared >= closestSquared) continue;
            closestSquared = distanceSquared;
            closest = candidate;
            edgeNormal = Vector2.Normalize(new Vector2(edge.Y, -edge.X));
        }
        float distance = MathF.Sqrt(closestSquared);
        normal = distance > 1e-7f ? (inside ? closest - position : position - closest) / distance : edgeNormal;
        depth = inside ? radius + distance : radius - distance;
        return depth > 0;
    }
}
