using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.Havok.Animation.Rig;

namespace NaturalPose;

/// <summary>Bone names, hierarchy, rest pose and resolved limits of one Havok skeleton.</summary>
public sealed unsafe class SkeletonInfo
{
    public readonly string[] Names;
    public readonly int[] Parents;
    public readonly Vector3[] RestPos;
    public readonly Quaternion[] RestRot;
    public readonly ResolvedLimit?[] Limits;
    public readonly List<int>[] Children;
    public readonly Dictionary<string, int> Index = new();
    /// <summary>The other side's bone (_l ↔ _r), or -1 for centre and unpaired bones.</summary>
    public readonly int[] Twin;
    /// <summary>Body's left direction in model space: the normal of the left/right mirror plane.</summary>
    public Vector3 MirrorNormal { get; private set; } = Vector3.UnitX;

    private static readonly Dictionary<nint, SkeletonInfo> Cache = new();

    public static SkeletonInfo Get(hkaSkeleton* skeleton)
    {
        var key = (nint)skeleton;
        if (Cache.TryGetValue(key, out var info) && info.Names.Length == skeleton->Bones.Length)
            return info;
        info = new SkeletonInfo(skeleton);
        Cache[key] = info;
        return info;
    }

    public static void ClearCache() => Cache.Clear();

    private SkeletonInfo(hkaSkeleton* skeleton) : this(Read(skeleton))
    {
    }

    private static (string[], int[], Vector3[], Quaternion[]) Read(hkaSkeleton* skeleton)
    {
        var count = skeleton->Bones.Length;
        var names = new string[count];
        var parents = new int[count];
        var pos = new Vector3[count];
        var rot = new Quaternion[count];
        for (var i = 0; i < count; i++)
        {
            names[i] = skeleton->Bones[i].Name.String ?? $"bone {i}";
            parents[i] = i < skeleton->ParentIndices.Length ? skeleton->ParentIndices[i] : -1;
            var local = skeleton->ReferencePose[i];
            pos[i] = new Vector3(local.Translation.X, local.Translation.Y, local.Translation.Z);
            rot[i] = Quaternion.Normalize(new Quaternion(local.Rotation.X, local.Rotation.Y, local.Rotation.Z, local.Rotation.W));
        }
        return (names, parents, pos, rot);
    }

    /// <summary>From plain arrays: names, parent indices and the rest pose's local transforms.</summary>
    public SkeletonInfo((string[] Names, int[] Parents, Vector3[] LocalPos, Quaternion[] LocalRot) rest)
    {
        var count = rest.Names.Length;
        Names = rest.Names;
        Parents = rest.Parents;
        RestPos = new Vector3[count];
        RestRot = new Quaternion[count];
        Limits = new ResolvedLimit?[count];
        Children = new List<int>[count];
        Twin = new int[count];

        for (var i = 0; i < count; i++)
        {
            Children[i] = [];
            Index.TryAdd(Names[i], i);
            var t = rest.LocalPos[i];
            var r = rest.LocalRot[i];
            var p = Parents[i];
            // Havok keeps parents ahead of their children, so one pass is enough.
            if (p >= 0 && p < i)
            {
                Children[p].Add(i);
                RestPos[i] = RestPos[p] + Vector3.Transform(t, RestRot[p]);
                RestRot[i] = RestRot[p] * r;
            }
            else
            {
                RestPos[i] = t;
                RestRot[i] = r;
            }
        }

        for (var i = 0; i < count; i++)
        {
            Twin[i] = -1;
            var name = Names[i];
            if (name.Length < 3 || name[^2] != '_' || (name[^1] != 'l' && name[^1] != 'r'))
                continue;
            var other = name[..^1] + (name[^1] == 'l' ? "r" : "l");
            if (Index.TryGetValue(other, out var t))
                Twin[i] = t;
        }

        ResolveLimits();
    }

    private Vector3? Pos(string name) => Index.TryGetValue(name, out var i) ? RestPos[i] : null;

    private static Vector3 Orthogonal(Vector3 v, Vector3 against)
    {
        var o = v - Vector3.Dot(v, against) * against;
        return o.LengthSquared() < 1e-8f ? Vector3.Zero : Vector3.Normalize(o);
    }

    private void ResolveLimits()
    {
        // Body frame from the rest pose itself, so it works whichever way the rig's axes point.
        var up = Vector3.UnitY;
        if (Pos("j_kosi") is { } hips && Pos("j_kubi") is { } neck && (neck - hips).LengthSquared() > 1e-8f)
            up = Vector3.Normalize(neck - hips);

        var forward = Vector3.UnitZ;
        if (Pos("j_asi_d_l") is { } ankle && Pos("j_asi_e_l") is { } toe)
        {
            var f = Orthogonal(toe - ankle, up);
            if (f != Vector3.Zero)
                forward = f;
        }
        forward = Orthogonal(forward, up);
        if (forward == Vector3.Zero)
            forward = Vector3.UnitZ;

        var left = Vector3.Cross(up, forward);
        if (Pos("j_ude_a_l") is { } la && Pos("j_ude_a_r") is { } ra)
        {
            var l = Orthogonal(Orthogonal(la - ra, up), forward);
            if (l != Vector3.Zero)
                left = l;
        }

        MirrorNormal = Vector3.Normalize(left);

        foreach (var (bone, spec) in JointTable.ByBone)
        {
            if (!Index.TryGetValue(bone, out var idx))
                continue;
            var reference = spec.RelativeTo != null && Index.TryGetValue(spec.RelativeTo, out var r) ? r : Parents[idx];
            if (reference < 0)
                continue;

            var side = bone.EndsWith("_r") ? "r" : "l";
            var outward = bone.EndsWith("_r") ? -left : left;
            var (palm, thumb) = HandFrame(side, outward, up, forward);

            Vector3 Direction(Dir dir) => dir switch
            {
                Dir.Forward => forward,
                Dir.Back => -forward,
                Dir.Up => up,
                Dir.Down => -up,
                Dir.Out => outward,
                Dir.In => -outward,
                Dir.Palm => palm,
                Dir.Thumb => thumb,
                _ => up,
            };

            var axis = Vector3.Zero;
            switch (spec.Axis)
            {
                case AxisSource.Child when spec.Child != null && Index.TryGetValue(spec.Child, out var c):
                    axis = RestPos[c] - RestPos[idx];
                    break;
                case AxisSource.Up:
                    axis = up;
                    break;
            }
            if (axis.LengthSquared() < 1e-8f && Parents[idx] >= 0)
                axis = RestPos[idx] - RestPos[Parents[idx]];
            if (axis.LengthSquared() < 1e-8f)
                axis = up;
            axis = Vector3.Normalize(axis);

            var n = spec.Center is { } center ? Direction(center) : axis;
            var a = Orthogonal(Direction(spec.A), n);
            if (a == Vector3.Zero)
                a = Orthogonal(MathF.Abs(n.Y) < 0.9f ? up : forward, n);
            var b = Orthogonal(Orthogonal(Direction(spec.B), n), a);
            if (b == Vector3.Zero)
                b = Vector3.Normalize(Vector3.Cross(n, a));

            Limits[idx] = new ResolvedLimit
            {
                Spec = spec,
                Bone = idx,
                Reference = reference,
                RefRest = RestRot[reference],
                BoneRest = RestRot[idx],
                Axis = axis,
                N = n,
                A = a,
                B = b,
            };
        }
    }

    /// <summary>
    /// Palm normal and thumb-side direction of one hand, from where the finger roots sit.
    /// The handedness factor flips the cross product on the mirrored side.
    /// </summary>
    private (Vector3 Palm, Vector3 Thumb) HandFrame(string side, Vector3 outward, Vector3 up, Vector3 forward)
    {
        var fallback = (-up, forward);
        if (Pos($"j_te_{side}") is not { } wrist || Pos($"j_naka_a_{side}") is not { } middle
            || Pos($"j_hito_a_{side}") is not { } index || Pos($"j_ko_a_{side}") is not { } little)
            return fallback;

        var along = middle - wrist;
        if (along.LengthSquared() < 1e-8f)
            return fallback;
        along = Vector3.Normalize(along);
        var thumb = Orthogonal(index - little, along);
        if (thumb == Vector3.Zero)
            return fallback;
        var handedness = MathF.Sign(Vector3.Dot(Vector3.Cross(outward, up), forward));
        if (handedness == 0)
            handedness = 1;
        var palm = Vector3.Normalize(Vector3.Cross(along, thumb) * handedness);
        return (palm, thumb);
    }
}
