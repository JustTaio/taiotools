using System.Collections.Generic;
using System.Numerics;

namespace NaturalPose;

/// <summary>
/// Left/right mirroring. A bone's pose is taken as its change from the rest pose, seen with its
/// parent at rest, reflected through the body's centre plane, and put on the other side's bone.
/// Working per bone relative to its parent keeps the mirror relative to the body, so a twisted or
/// leaning spine doesn't stop the limbs matching.
/// </summary>
public static class Mirror
{
    /// <summary>Mirror image of a rotation through the plane with normal <paramref name="n"/>.</summary>
    public static Quaternion Reflect(Quaternion q, Vector3 n)
    {
        // A rotation's axis is an axial vector: it reflects and then flips sign.
        var v = new Vector3(q.X, q.Y, q.Z);
        var r = 2f * Vector3.Dot(v, n) * n - v;
        return new Quaternion(r, q.W);
    }

    /// <summary>The local rotation <paramref name="dst"/> needs to mirror <paramref name="src"/>'s local rotation.</summary>
    public static Quaternion Local(SkeletonInfo info, int src, int dst, Quaternion srcLocal)
    {
        var ps = info.Parents[src];
        var pd = info.Parents[dst];
        var restParentSrc = ps >= 0 ? info.RestRot[ps] : Quaternion.Identity;
        var restParentDst = pd >= 0 ? info.RestRot[pd] : Quaternion.Identity;
        var delta = restParentSrc * srcLocal * Quaternion.Inverse(info.RestRot[src]);
        var mirrored = Reflect(delta, info.MirrorNormal);
        return Quaternion.Normalize(Quaternion.Inverse(restParentDst) * mirrored * info.RestRot[dst]);
    }

    /// <summary>The highest paired ancestor of a paired bone (the collarbone for anything in the arm), or -1.</summary>
    public static int PairRoot(SkeletonInfo info, int bone)
    {
        if (bone < 0 || info.Twin[bone] < 0)
            return -1;
        while (info.Parents[bone] is var p && p >= 0 && info.Twin[p] >= 0)
            bone = p;
        return bone;
    }

    /// <summary>Paired roots on one side ("l"/"r"): every subtree hanging off a centre bone.</summary>
    public static IEnumerable<int> Roots(SkeletonInfo info, string side)
    {
        for (var i = 0; i < info.Names.Length; i++)
            if (info.Twin[i] >= 0 && info.Names[i].EndsWith("_" + side) && PairRoot(info, i) == i)
                yield return i;
    }

    /// <summary>The bone and everything under it, parents first.</summary>
    public static List<int> Subtree(SkeletonInfo info, int root)
    {
        var list = new List<int> { root };
        for (var k = 0; k < list.Count; k++)
            list.AddRange(info.Children[list[k]]);
        list.Sort();
        return list;
    }
}
