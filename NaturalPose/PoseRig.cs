using System.Numerics;

namespace NaturalPose;

/// <summary>
/// A plain copy of a skeleton's model-space pose that the IK solver can work on without touching
/// game memory. Changes are written back to the game in one go afterwards.
/// </summary>
public sealed class PoseRig
{
    public readonly int Count;
    public readonly int[] Parent;
    public readonly Vector3[] Pos;
    public readonly Quaternion[] Rot;
    public readonly Vector3[] LocalPos;
    public readonly Quaternion[] LocalRot;
    public readonly bool[] Changed;
    public bool RootMoved;

    public PoseRig(int[] parents)
    {
        Count = parents.Length;
        Parent = parents;
        Pos = new Vector3[Count];
        Rot = new Quaternion[Count];
        LocalPos = new Vector3[Count];
        LocalRot = new Quaternion[Count];
        Changed = new bool[Count];
    }

    /// <summary>Call after filling <see cref="Pos"/> and <see cref="Rot"/>.</summary>
    public void LoadLocals()
    {
        RootMoved = false;
        for (var i = 0; i < Count; i++)
        {
            Changed[i] = false;
            var p = Parent[i];
            if (p >= 0 && p < i)
            {
                var inv = Quaternion.Inverse(Rot[p]);
                LocalRot[i] = Quaternion.Normalize(inv * Rot[i]);
                LocalPos[i] = Vector3.Transform(Pos[i] - Pos[p], inv);
            }
            else
            {
                LocalRot[i] = Rot[i];
                LocalPos[i] = Pos[i];
            }
        }
    }

    /// <summary>Recomputes model space from <paramref name="from"/> on (parents come before children).</summary>
    public void Fk(int from)
    {
        for (var i = from; i < Count; i++)
        {
            var p = Parent[i];
            if (p < 0 || p >= i)
                continue;
            Pos[i] = Pos[p] + Vector3.Transform(LocalPos[i], Rot[p]);
            Rot[i] = Quaternion.Normalize(Rot[p] * LocalRot[i]);
        }
    }

    public void SetRot(int j, Quaternion modelRot)
    {
        Rot[j] = Quaternion.Normalize(modelRot);
        var p = Parent[j];
        LocalRot[j] = p >= 0 && p < j ? Quaternion.Normalize(Quaternion.Inverse(Rot[p]) * Rot[j]) : Rot[j];
        Changed[j] = true;
        Fk(j + 1);
    }

    public void SetPos(int j, Vector3 modelPos)
    {
        Pos[j] = modelPos;
        var p = Parent[j];
        LocalPos[j] = p >= 0 && p < j ? Vector3.Transform(modelPos - Pos[p], Quaternion.Inverse(Rot[p])) : modelPos;
        RootMoved = true;
        Fk(j + 1);
    }
}
