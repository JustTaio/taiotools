using System;
using System.Collections.Generic;
using System.Numerics;

namespace NaturalPose;

public enum LimitKind
{
    /// <summary>Ball joint: the bone may point anywhere inside an elliptical cone.</summary>
    Cone,
    /// <summary>Hinge: bends in one plane, with only a few degrees of wobble out of it.</summary>
    Hinge,
}

/// <summary>Anatomical directions, worked out from each skeleton's rest pose.</summary>
public enum Dir { Forward, Back, Up, Down, Out, In, Palm, Thumb }

/// <summary>Which direction along a bone gets tracked.</summary>
public enum AxisSource
{
    /// <summary>From the bone towards <see cref="LimitSpec.Child"/>.</summary>
    Child,
    /// <summary>From the parent towards the bone (for end bones such as finger tips).</summary>
    ParentDir,
    Up,
}

/// <summary>
/// One joint. Angles are degrees. A is the main swing direction (APos towards A, ANeg away from it),
/// B the secondary one. Twist is the roll allowed around the bone, either way.
/// "{s}" in a name expands to l and r.
/// </summary>
public sealed record LimitSpec(
    string Bone,
    string Label,
    LimitKind Kind,
    AxisSource Axis,
    string? Child,
    Dir? Center,
    Dir A, float APos, float ANeg,
    Dir B, float BPos, float BNeg,
    float Twist,
    string? RelativeTo = null,
    string? Note = null);

public static class JointTable
{
    // Hands down are the hardest part to get right, so they get notes the UI can show.
    private static readonly LimitSpec[] Specs =
    [
        // Torso. Each spine segment only gets its share of the total bend.
        new("j_kosi", "Hips", LimitKind.Cone, AxisSource.Up, null, null, Dir.Forward, 30, 20, Dir.Out, 20, 20, 25),
        new("j_sebo_a", "Lower spine", LimitKind.Cone, AxisSource.Child, "j_sebo_b", null, Dir.Forward, 35, 20, Dir.Out, 20, 20, 15),
        new("j_sebo_b", "Mid spine", LimitKind.Cone, AxisSource.Child, "j_sebo_c", null, Dir.Forward, 30, 15, Dir.Out, 15, 15, 15),
        new("j_sebo_c", "Chest", LimitKind.Cone, AxisSource.Child, "j_kubi", null, Dir.Forward, 25, 15, Dir.Out, 15, 15, 15),
        new("j_kubi", "Neck", LimitKind.Cone, AxisSource.Child, "j_kao", null, Dir.Forward, 45, 40, Dir.Out, 35, 35, 45),
        new("j_kao", "Head", LimitKind.Cone, AxisSource.ParentDir, null, null, Dir.Forward, 30, 30, Dir.Out, 25, 25, 40),

        // Arms. The shoulder cone is centred on "arm straight out sideways".
        new("j_sako_{s}", "Collarbone", LimitKind.Cone, AxisSource.Child, "j_ude_a_{s}", null, Dir.Forward, 15, 15, Dir.Up, 30, 10, 10),
        new("j_ude_a_{s}", "Upper arm", LimitKind.Cone, AxisSource.Child, "j_ude_b_{s}", Dir.Out, Dir.Forward, 145, 80, Dir.Up, 100, 115, 90),
        new("j_ude_b_{s}", "Elbow", LimitKind.Hinge, AxisSource.Child, "j_te_{s}", null, Dir.Forward, 150, 5, Dir.Up, 10, 10, 85,
            Note: "Turn the palm over with this bone's twist: the forearm does that, not the wrist."),
        new("j_te_{s}", "Wrist", LimitKind.Cone, AxisSource.Child, "j_naka_a_{s}", null, Dir.Palm, 80, 70, Dir.Thumb, 25, 35, 25,
            Note: "Wrist twist is small. Twist the elbow bone to turn the hand over."),

        // Fingers: the first joint swings and spreads, the second only curls.
        new("j_hito_a_{s}", "Index finger", LimitKind.Cone, AxisSource.Child, "j_hito_b_{s}", null, Dir.Palm, 90, 30, Dir.Thumb, 20, 20, 10),
        new("j_hito_b_{s}", "Index finger tip", LimitKind.Hinge, AxisSource.ParentDir, null, null, Dir.Palm, 110, 5, Dir.Thumb, 8, 8, 8),
        new("j_naka_a_{s}", "Middle finger", LimitKind.Cone, AxisSource.Child, "j_naka_b_{s}", null, Dir.Palm, 90, 30, Dir.Thumb, 15, 15, 10),
        new("j_naka_b_{s}", "Middle finger tip", LimitKind.Hinge, AxisSource.ParentDir, null, null, Dir.Palm, 110, 5, Dir.Thumb, 8, 8, 8),
        new("j_kusu_a_{s}", "Ring finger", LimitKind.Cone, AxisSource.Child, "j_kusu_b_{s}", null, Dir.Palm, 90, 30, Dir.Thumb, 15, 15, 10),
        new("j_kusu_b_{s}", "Ring finger tip", LimitKind.Hinge, AxisSource.ParentDir, null, null, Dir.Palm, 110, 5, Dir.Thumb, 8, 8, 8),
        new("j_ko_a_{s}", "Little finger", LimitKind.Cone, AxisSource.Child, "j_ko_b_{s}", null, Dir.Palm, 90, 30, Dir.Thumb, 15, 25, 10),
        new("j_ko_b_{s}", "Little finger tip", LimitKind.Hinge, AxisSource.ParentDir, null, null, Dir.Palm, 110, 5, Dir.Thumb, 8, 8, 8),
        new("j_oya_a_{s}", "Thumb", LimitKind.Cone, AxisSource.Child, "j_oya_b_{s}", null, Dir.Palm, 60, 30, Dir.Thumb, 40, 40, 30),
        new("j_oya_b_{s}", "Thumb tip", LimitKind.Cone, AxisSource.ParentDir, null, null, Dir.Palm, 80, 15, Dir.Thumb, 30, 30, 15),

        // Legs. FFXIV splits the knee over j_asi_b and j_asi_c, so the lower one is limited
        // relative to the thigh: bending both can't add up to more than one real knee.
        new("j_asi_a_{s}", "Thigh", LimitKind.Cone, AxisSource.Child, "j_asi_b_{s}", Dir.Down, Dir.Forward, 125, 25, Dir.Out, 50, 30, 40),
        new("j_asi_b_{s}", "Knee", LimitKind.Hinge, AxisSource.Child, "j_asi_d_{s}", null, Dir.Forward, 5, 150, Dir.Out, 5, 5, 30),
        new("j_asi_c_{s}", "Calf", LimitKind.Hinge, AxisSource.Child, "j_asi_d_{s}", null, Dir.Forward, 5, 150, Dir.Out, 5, 5, 30,
            RelativeTo: "j_asi_a_{s}", Note: "Shares the knee's range with the Knee bone."),
        new("j_asi_d_{s}", "Ankle", LimitKind.Cone, AxisSource.Child, "j_asi_e_{s}", null, Dir.Up, 25, 50, Dir.Out, 20, 25, 30),
        new("j_asi_e_{s}", "Toes", LimitKind.Hinge, AxisSource.ParentDir, null, null, Dir.Up, 60, 35, Dir.Out, 5, 5, 5),
    ];

    public static readonly Dictionary<string, LimitSpec> ByBone = Expand();

    private static readonly Dictionary<string, string> ExtraLabels = new()
    {
        ["n_root"] = "Root",
        ["n_hara"] = "Body",
        ["j_mune_l"] = "Left breast",
        ["j_mune_r"] = "Right breast",
        ["j_ago"] = "Jaw",
        ["n_sippo_a"] = "Tail",
    };

    public static string Label(string bone)
    {
        if (ByBone.TryGetValue(bone, out var spec))
            return spec.Label;
        return ExtraLabels.TryGetValue(bone, out var label) ? label : bone;
    }

    private static Dictionary<string, LimitSpec> Expand()
    {
        var result = new Dictionary<string, LimitSpec>();
        foreach (var spec in Specs)
        {
            if (!spec.Bone.Contains("{s}"))
            {
                result[spec.Bone] = spec;
                continue;
            }
            foreach (var (side, word) in new[] { ("l", "Left"), ("r", "Right") })
            {
                string Sub(string? s) => s?.Replace("{s}", side)!;
                result[Sub(spec.Bone)] = spec with
                {
                    Bone = Sub(spec.Bone),
                    Label = $"{word} {spec.Label.ToLowerInvariant()}",
                    Child = Sub(spec.Child),
                    RelativeTo = Sub(spec.RelativeTo),
                };
            }
        }
        return result;
    }
}

/// <summary>A limit tied to one skeleton, with all directions resolved in rest-pose model space.</summary>
public sealed class ResolvedLimit
{
    public required LimitSpec Spec;
    public int Bone;
    /// <summary>Bone the limit is measured against (normally the parent).</summary>
    public int Reference;
    public Quaternion RefRest;
    public Quaternion BoneRest;
    /// <summary>Tracked direction at rest; also the twist axis.</summary>
    public Vector3 Axis;
    /// <summary>Cone centre (the tracked direction at rest unless the spec names a fixed one).</summary>
    public Vector3 N;
    public Vector3 A;
    public Vector3 B;
}

public readonly record struct LimitReading(float Swing, float SwingMax, float Twist, float TwistMax, bool Clamped);

public static class LimitSolver
{
    private const float Deg = MathF.PI / 180f;

    /// <summary>
    /// Clamps a bone's model-space rotation so its rotation relative to the reference bone stays
    /// inside the limit. Returns the clamped rotation.
    /// </summary>
    public static Quaternion Clamp(ResolvedLimit lim, Quaternion boneRot, Quaternion refRot, float leewayDeg, out LimitReading reading)
    {
        var spec = lim.Spec;
        var leeway = leewayDeg * Deg;
        var clamped = false;

        // Rotation away from rest, expressed in the rest-pose frame where Forward/Up/Out mean something.
        var q = Quaternion.Normalize(lim.RefRest * Quaternion.Inverse(refRot) * boneRot * Quaternion.Inverse(lim.BoneRest));
        if (q.W < 0)
            q = -q;

        // Twist around the bone.
        var twistMax = spec.Twist * Deg + leeway;
        var twist = 2f * MathF.Atan2(Vector3.Dot(new Vector3(q.X, q.Y, q.Z), lim.Axis), q.W);
        if (twist > MathF.PI) twist -= 2 * MathF.PI;
        if (twist < -MathF.PI) twist += 2 * MathF.PI;
        if (MathF.Abs(twist) > twistMax)
        {
            var swing = q * Quaternion.Inverse(Quaternion.CreateFromAxisAngle(lim.Axis, twist));
            twist = Math.Clamp(twist, -twistMax, twistMax);
            q = swing * Quaternion.CreateFromAxisAngle(lim.Axis, twist);
            clamped = true;
        }

        // Swing: where the bone points.
        var d = Vector3.Normalize(Vector3.Transform(lim.Axis, q));
        var limited = spec.Kind == LimitKind.Hinge
            ? ClampHinge(lim, d, leeway, out var swingAngle, out var swingMax)
            : ClampCone(lim, d, leeway, out swingAngle, out swingMax);
        if (Vector3.Dot(limited, d) < 0.99999f)
        {
            q = FromTo(d, limited) * q;
            clamped = true;
        }

        reading = new LimitReading(swingAngle / Deg, swingMax / Deg, twist / Deg, twistMax / Deg, clamped);
        if (!clamped)
            return boneRot;
        return Quaternion.Normalize(refRot * Quaternion.Inverse(lim.RefRest) * q * lim.BoneRest);
    }

    private static Vector3 ClampCone(ResolvedLimit lim, Vector3 d, float leeway, out float theta, out float max)
    {
        var s = lim.Spec;
        var x = Vector3.Dot(d, lim.N);
        var a = Vector3.Dot(d, lim.A);
        var b = Vector3.Dot(d, lim.B);
        var side = MathF.Sqrt(a * a + b * b);
        theta = MathF.Atan2(side, x);

        float ca, sb;
        if (side < 1e-6f)
        {
            ca = 1;
            sb = 0;
        }
        else
        {
            ca = a / side;
            sb = b / side;
        }

        var limA = MathF.Max((ca >= 0 ? s.APos : s.ANeg) * Deg + leeway, 0.5f * Deg);
        var limB = MathF.Max((sb >= 0 ? s.BPos : s.BNeg) * Deg + leeway, 0.5f * Deg);
        max = 1f / MathF.Sqrt(ca * ca / (limA * limA) + sb * sb / (limB * limB));
        max = MathF.Min(max, MathF.PI);

        if (theta <= max)
            return d;
        return Vector3.Normalize(MathF.Cos(max) * lim.N + MathF.Sin(max) * (ca * lim.A + sb * lim.B));
    }

    private static Vector3 ClampHinge(ResolvedLimit lim, Vector3 d, float leeway, out float angle, out float max)
    {
        var s = lim.Spec;
        var x = Vector3.Dot(d, lim.N);
        var a = Vector3.Dot(d, lim.A);
        var b = Math.Clamp(Vector3.Dot(d, lim.B), -1f, 1f);

        // Bend inside the hinge plane, and wobble out of it.
        angle = MathF.Atan2(a, x);
        var beta = MathF.Asin(b);
        var hi = s.APos * Deg + leeway;
        var lo = -(s.ANeg * Deg + leeway);
        var bHi = s.BPos * Deg + leeway;
        var bLo = -(s.BNeg * Deg + leeway);
        max = angle >= 0 ? hi : -lo;

        var newAngle = Math.Clamp(angle, lo, hi);
        var newBeta = Math.Clamp(beta, bLo, bHi);
        if (newAngle == angle && newBeta == beta)
            return d;
        var inPlane = MathF.Cos(newAngle) * lim.N + MathF.Sin(newAngle) * lim.A;
        return Vector3.Normalize(MathF.Cos(newBeta) * inPlane + MathF.Sin(newBeta) * lim.B);
    }

    public static Quaternion FromTo(Vector3 from, Vector3 to)
    {
        var dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        var axis = Vector3.Cross(from, to);
        if (axis.LengthSquared() < 1e-12f)
        {
            if (dot > 0)
                return Quaternion.Identity;
            axis = Vector3.Cross(from, MathF.Abs(from.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY);
        }
        return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(dot));
    }
}
