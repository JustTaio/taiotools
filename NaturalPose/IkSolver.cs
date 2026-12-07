using System;
using System.Collections.Generic;
using System.Numerics;

namespace NaturalPose;

/// <summary>
/// Drag-to-pose: moves a hand, foot, head or the hips towards a target and bends the rest of the
/// body to follow, checking the joint limits after every step so the result stays human.
/// </summary>
public sealed class IkSolver
{
    private const float Tolerance = 0.003f;

    private readonly PoseRig rig;
    private readonly SkeletonInfo info;
    private readonly bool limits;
    private readonly float leeway;
    private bool sagittalNow;

    /// <summary>
    /// Mirror mode: when a hand drag spills into the spine, the spine may only bend forwards or
    /// backwards, so the body stays symmetrical and the mirrored hand lands on the mirrored spot.
    /// </summary>
    public bool SagittalSpine { get; init; }

    public IkSolver(PoseRig rig, SkeletonInfo info, bool limits, float leeway)
    {
        this.rig = rig;
        this.info = info;
        this.limits = limits;
        this.leeway = leeway;
    }

    private int Idx(string name) => info.Index.TryGetValue(name, out var i) ? i : -1;

    private static string Side(string bone) => bone.EndsWith("_r") ? "r" : "l";

    public void Clamp(int j)
    {
        if (!limits || j < 0 || info.Limits[j] is not { } lim)
            return;
        var clamped = LimitSolver.Clamp(lim, rig.Rot[j], rig.Rot[lim.Reference], leeway, out var reading);
        if (reading.Clamped)
            rig.SetRot(j, clamped);
    }

    private float Error(int eff, Vector3 target) => Vector3.Distance(rig.Pos[eff], target);

    /// <summary>Turns bone j so the effector swings towards the target, by <paramref name="weight"/> of the way.</summary>
    private void RotateToward(int j, int eff, Vector3 target, float weight)
    {
        var toEff = rig.Pos[eff] - rig.Pos[j];
        var toTarget = target - rig.Pos[j];
        if (toEff.LengthSquared() < 1e-10f || toTarget.LengthSquared() < 1e-10f)
            return;
        var q = LimitSolver.FromTo(Vector3.Normalize(toEff), Vector3.Normalize(toTarget));
        if (sagittalNow && info.Twin[j] < 0)
            q = AboutBodyLeft(j, q);
        if (weight < 1f)
            q = Quaternion.Slerp(Quaternion.Identity, q, weight);
        rig.SetRot(j, q * rig.Rot[j]);
        Clamp(j);
    }

    /// <summary>Keeps only the part of a turn that bends forwards/backwards (about the body's left axis, as the parent sees it).</summary>
    private Quaternion AboutBodyLeft(int j, Quaternion q)
    {
        var p = info.Parents[j];
        var frame = p >= 0 ? rig.Rot[p] * Quaternion.Inverse(info.RestRot[p]) : Quaternion.Identity;
        var axis = Vector3.Normalize(Vector3.Transform(info.MirrorNormal, frame));
        var along = Vector3.Dot(new Vector3(q.X, q.Y, q.Z), axis);
        var twist = new Quaternion(axis * along, q.W);
        return twist.LengthSquared() < 1e-12f ? Quaternion.Identity : Quaternion.Normalize(twist);
    }

    private void Ccd(IReadOnlyList<int> chain, int eff, Vector3 target, int iterations, float spineWeight = 1f, int armBones = 0)
    {
        for (var it = 0; it < iterations; it++)
        {
            for (var k = 0; k < chain.Count; k++)
            {
                if (chain[k] < 0)
                    continue;
                RotateToward(chain[k], eff, target, k < armBones ? 1f : spineWeight);
            }
            if (Error(eff, target) < Tolerance)
                return;
        }
    }

    /// <summary>
    /// Analytic two-bone IK (shoulder-elbow-wrist, hip-knee-ankle). The middle joint stays on the
    /// side of <paramref name="pole"/>.
    /// </summary>
    public void TwoBone(int a, int b, int c, Vector3 target, Vector3 pole)
    {
        if (a < 0 || b < 0 || c < 0)
            return;
        var pa = rig.Pos[a];
        var l1 = Vector3.Distance(rig.Pos[b], pa);
        var l2 = Vector3.Distance(rig.Pos[c], rig.Pos[b]);
        var to = target - pa;
        var dist = to.Length();
        if (dist < 1e-5f || l1 < 1e-5f || l2 < 1e-5f)
            return;
        var u = to / dist;
        dist = Math.Clamp(dist, MathF.Abs(l1 - l2) + 1e-4f, (l1 + l2) * 0.9999f);

        var v = pole - pa;
        v -= Vector3.Dot(v, u) * u;
        if (v.LengthSquared() < 1e-10f)
        {
            v = rig.Pos[b] - pa;
            v -= Vector3.Dot(v, u) * u;
        }
        if (v.LengthSquared() < 1e-10f)
            v = Vector3.Cross(u, MathF.Abs(u.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);
        v = Vector3.Normalize(v);

        var cos = Math.Clamp((l1 * l1 + dist * dist - l2 * l2) / (2 * l1 * dist), -1f, 1f);
        var newB = pa + u * (l1 * cos) + v * (l1 * MathF.Sqrt(1 - cos * cos));

        rig.SetRot(a, LimitSolver.FromTo(Vector3.Normalize(rig.Pos[b] - pa), Vector3.Normalize(newB - pa)) * rig.Rot[a]);
        AlignHinge(a, b, target);
        var toC = rig.Pos[c] - rig.Pos[b];
        var toT = target - rig.Pos[b];
        if (toC.LengthSquared() > 1e-10f && toT.LengthSquared() > 1e-10f)
            rig.SetRot(b, LimitSolver.FromTo(Vector3.Normalize(toC), Vector3.Normalize(toT)) * rig.Rot[b]);
    }

    /// <summary>
    /// Rolls the upper bone around its own length so the middle joint's hinge bends straight
    /// towards the target. Without this the elbow or knee would have to bend sideways, which its
    /// limit doesn't allow. Rolling keeps the middle joint where it is.
    /// </summary>
    private void AlignHinge(int a, int b, Vector3 target)
    {
        if (info.Limits[b] is not { Spec.Kind: LimitKind.Hinge } lim)
            return;
        var along = rig.Pos[b] - rig.Pos[a];
        var reach = target - rig.Pos[b];
        if (along.LengthSquared() < 1e-10f || reach.LengthSquared() < 1e-10f)
            return;
        along = Vector3.Normalize(along);
        var wanted = Vector3.Cross(along, Vector3.Normalize(reach));
        if (wanted.LengthSquared() < 0.0025f)
            return; // Nearly straight: any roll will do, so leave it.
        wanted = Vector3.Normalize(wanted);

        // The hinge's bend axis right now; flexing turns about it (or its opposite for knees).
        var toCurrent = rig.Rot[lim.Reference] * Quaternion.Inverse(lim.RefRest);
        var hinge = Vector3.Transform(Vector3.Normalize(Vector3.Cross(lim.N, lim.A)), toCurrent);
        if (lim.Spec.ANeg > lim.Spec.APos)
            hinge = -hinge;

        var h = hinge - Vector3.Dot(hinge, along) * along;
        var w = wanted - Vector3.Dot(wanted, along) * along;
        if (h.LengthSquared() < 1e-8f || w.LengthSquared() < 1e-8f)
            return;
        h = Vector3.Normalize(h);
        w = Vector3.Normalize(w);
        var angle = MathF.Atan2(Vector3.Dot(Vector3.Cross(h, w), along), Vector3.Dot(h, w));
        rig.SetRot(a, Quaternion.CreateFromAxisAngle(along, angle) * rig.Rot[a]);
    }

    /// <summary>Where the middle joint should point when the limb is nearly straight, from its hinge limit.</summary>
    private Vector3 PoleFor(int b, float reach)
    {
        var bend = rig.Pos[b];
        if (info.Limits[b] is not { } lim)
            return bend;
        // The child swings towards the flex side, so the joint itself sticks out the other way.
        var flexRest = lim.Spec.APos >= lim.Spec.ANeg ? lim.A : -lim.A;
        var toCurrent = rig.Rot[lim.Reference] * Quaternion.Inverse(lim.RefRest);
        return bend - Vector3.Transform(flexRest, toCurrent) * reach;
    }

    private Vector3 LimbPole(int a, int b, int c)
    {
        var u = rig.Pos[b] - rig.Pos[a];
        var w = rig.Pos[c] - rig.Pos[b];
        var straight = u.LengthSquared() < 1e-10f || w.LengthSquared() < 1e-10f
                       || Vector3.Dot(Vector3.Normalize(u), Vector3.Normalize(w)) > 0.99f;
        return straight ? PoleFor(b, u.Length()) : rig.Pos[b];
    }

    // --- Limbs ---

    public void Arm(string side, Vector3 target, bool spill)
    {
        int a = Idx($"j_ude_a_{side}"), b = Idx($"j_ude_b_{side}"), c = Idx($"j_te_{side}");
        if (a < 0 || b < 0 || c < 0)
            return;
        TwoBone(a, b, c, target, LimbPole(a, b, c));
        Clamp(a);
        Clamp(b);
        var chain = new List<int> { b, a };
        Ccd(chain, c, target, 4, armBones: 2);
        if (!spill || Error(c, target) < Tolerance)
            return;

        // Out of reach: shrug, then bend the spine one segment at a time.
        foreach (var extra in new[] { $"j_sako_{side}", "j_sebo_c", "j_sebo_b", "j_sebo_a" })
        {
            var e = Idx(extra);
            if (e < 0)
                continue;
            chain.Add(e);
            sagittalNow = SagittalSpine;
            Ccd(chain, c, target, 6, spineWeight: 0.6f, armBones: 2);
            sagittalNow = false;
            if (Error(c, target) < Tolerance)
                return;
        }
    }

    public void Leg(string side, Vector3 target)
    {
        int a = Idx($"j_asi_a_{side}"), b = Idx($"j_asi_c_{side}"), c = Idx($"j_asi_d_{side}");
        if (a < 0 || b < 0 || c < 0)
            return;
        TwoBone(a, b, c, target, LimbPole(a, b, c));
        Clamp(a);
        Clamp(Idx($"j_asi_b_{side}"));
        Clamp(b);
        Ccd(new[] { b, a }, c, target, 4, armBones: 2);
    }

    public void Head(Vector3 target, Quaternion keepRot)
    {
        var head = Idx("j_kao");
        if (head < 0)
            return;
        var chain = new List<int>();
        foreach (var name in new[] { "j_kubi", "j_sebo_c", "j_sebo_b" })
        {
            var j = Idx(name);
            if (j < 0)
                continue;
            chain.Add(j);
            Ccd(chain, head, target, 6, spineWeight: 0.7f, armBones: 1);
            if (Error(head, target) < Tolerance)
                break;
        }
        Keep(head, keepRot);
    }

    /// <summary>Elbow or knee drag: swing the joint towards the target, keeping the hand or foot where it is.</summary>
    public void Swivel(string bone, Vector3 poleTarget)
    {
        var side = Side(bone);
        int a, b, c;
        if (bone.StartsWith("j_ude_b"))
            (a, b, c) = (Idx($"j_ude_a_{side}"), Idx($"j_ude_b_{side}"), Idx($"j_te_{side}"));
        else
            (a, b, c) = (Idx($"j_asi_a_{side}"), Idx($"j_asi_c_{side}"), Idx($"j_asi_d_{side}"));
        if (a < 0 || b < 0 || c < 0)
            return;
        var end = rig.Pos[c];
        var endRot = rig.Rot[c];
        TwoBone(a, b, c, end, poleTarget);
        Clamp(a);
        Clamp(b);
        // If a limit pulled the hand or foot off its spot, settle back onto it from wherever the joint ended up.
        if (Error(c, end) > Tolerance)
        {
            TwoBone(a, b, c, end, rig.Pos[b]);
            Clamp(a);
            Clamp(b);
            Ccd(new[] { b, a }, c, end, 4, armBones: 2);
        }
        Keep(c, endRot);
    }

    /// <summary>Move the hips; the hips stop where a pinned foot would leave the ground.</summary>
    public void Hips(int hipRoot, int hips, Vector3 target, IReadOnlyDictionary<int, (Vector3 Pos, Quaternion Rot)> pins)
    {
        if (hipRoot < 0 || hips < 0)
            return;
        var delta = target - rig.Pos[hips];
        var feet = new List<(Vector3 Hip, float Reach, Vector3 Pin)>();
        foreach (var side in new[] { "l", "r" })
        {
            int a = Idx($"j_asi_a_{side}"), b = Idx($"j_asi_c_{side}"), c = Idx($"j_asi_d_{side}");
            if (a < 0 || b < 0 || c < 0 || !pins.TryGetValue(c, out var pin))
                continue;
            var reach = (Vector3.Distance(rig.Pos[a], rig.Pos[b]) + Vector3.Distance(rig.Pos[b], rig.Pos[c])) * 0.995f;
            feet.Add((rig.Pos[a], reach, pin.Pos));
        }

        bool Reachable(float s)
        {
            foreach (var (hip, reach, pin) in feet)
                if (Vector3.Distance(hip + delta * s, pin) > reach)
                    return false;
            return true;
        }

        var scale = 1f;
        if (!Reachable(1f))
        {
            float lo = 0, hi = 1;
            for (var i = 0; i < 20; i++)
            {
                var mid = (lo + hi) / 2;
                if (Reachable(mid)) lo = mid;
                else hi = mid;
            }
            scale = lo;
        }
        if (scale > 0)
            rig.SetPos(hipRoot, rig.Pos[hipRoot] + delta * scale);
    }

    /// <summary>Puts a bone back to a model-space rotation (within its limit).</summary>
    public void Keep(int j, Quaternion rot)
    {
        if (j < 0)
            return;
        rig.SetRot(j, rot);
        Clamp(j);
    }

    /// <summary>Re-solve pinned hands and feet so they stay where they were when the drag began.</summary>
    public void HoldPins(IReadOnlyDictionary<int, (Vector3 Pos, Quaternion Rot)> pins, int dragged)
    {
        foreach (var (bone, pin) in pins)
        {
            if (bone == dragged)
                continue;
            var name = info.Names[bone];
            if (name.StartsWith("j_te_"))
                Arm(Side(name), pin.Pos, spill: false);
            else if (name.StartsWith("j_asi_d_"))
                Leg(Side(name), pin.Pos);
            else
                continue;
            Keep(bone, pin.Rot);
        }
    }
}
