using System;
using System.Collections.Generic;
using System.Numerics;

namespace NaturalPose;

public enum HandShape { Relaxed, Grip, Fist, Point, Pinch, Spread, Flat }

public sealed class HandShapeState
{
    public HandShape Shape;
    public float Strength = 1f;

    public HandShapeState Clone() => new() { Shape = Shape, Strength = Strength };
}

/// <summary>Finger poses as curl/spread angles, turned into bone rotations through each finger's limit frame.</summary>
public static class HandShapes
{
    public static readonly string[] Fingers = ["oya", "hito", "naka", "kusu", "ko"];

    /// <summary>(first joint curl, second joint curl, spread towards the thumb) in degrees, per finger.</summary>
    private static readonly Dictionary<HandShape, (float A, float B, float Spread)[]> Table = new()
    {
        //                     thumb           index           middle         ring            little
        [HandShape.Flat] = [(0, 0, 0), (0, 0, 0), (0, 0, 0), (0, 0, 0), (0, 0, 0)],
        [HandShape.Relaxed] = [(15, 15, 5), (20, 25, 2), (25, 30, 0), (30, 35, -2), (35, 40, -5)],
        [HandShape.Grip] = [(35, 25, 10), (55, 60, 0), (60, 65, 0), (60, 65, 0), (60, 65, 0)],
        [HandShape.Fist] = [(50, 60, 0), (90, 105, 0), (90, 105, 0), (90, 105, 0), (90, 105, 0)],
        [HandShape.Point] = [(45, 50, 0), (0, 0, 3), (90, 105, 0), (90, 105, 0), (90, 105, 0)],
        [HandShape.Pinch] = [(45, 40, -10), (45, 50, 0), (30, 35, 0), (30, 35, 0), (35, 40, 0)],
        [HandShape.Spread] = [(0, 0, 25), (0, 0, 15), (0, 0, 0), (0, 0, -10), (0, 0, -20)],
    };

    public static bool IsHandBone(string bone)
    {
        if (bone is "j_te_l" or "j_te_r")
            return true;
        foreach (var f in Fingers)
            if (bone.StartsWith($"j_{f}_"))
                return true;
        return false;
    }

    /// <summary>Local rotations the shape wants for one hand's finger bones, by bone index.</summary>
    public static IEnumerable<(int Bone, Quaternion Local)> Locals(SkeletonInfo info, string side, HandShape shape)
    {
        var angles = Table[shape];
        for (var f = 0; f < Fingers.Length; f++)
        {
            var (a, b, spread) = angles[f];
            if (Local(info, $"j_{Fingers[f]}_a_{side}", a, spread) is { } first)
                yield return first;
            if (Local(info, $"j_{Fingers[f]}_b_{side}", b, 0) is { } second)
                yield return second;
        }
    }

    private static (int, Quaternion)? Local(SkeletonInfo info, string bone, float curlDeg, float spreadDeg)
    {
        if (!info.Index.TryGetValue(bone, out var i) || info.Limits[i] is not { } lim)
            return null;
        const float deg = MathF.PI / 180f;
        // Rotating about N x A swings the finger from its rest direction N towards the palm A.
        var curl = Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(lim.N, lim.A)), curlDeg * deg);
        var spread = Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(lim.N, lim.B)), spreadDeg * deg);
        var q = curl * spread;
        // Same frame as the limit solver: q is the change from rest, seen with the parent at rest.
        return (i, Quaternion.Normalize(Quaternion.Inverse(lim.RefRest) * q * lim.BoneRest));
    }
}
