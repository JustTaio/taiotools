using System;
using System.Collections.Generic;
using System.Numerics;

namespace NaturalPose;

/// <summary>What the overlay and window need about one bone, captured at the end of each frame.</summary>
public struct BoneView
{
    public Vector3 World;
    public Quaternion WorldRot;
    /// <summary>Model-space rotation the bone's offset is applied on top of.</summary>
    public Quaternion AnimRot;
    public LimitReading Reading;
    public bool HasReading;
}

/// <summary>Where posing happens: in GPose on any GPose actor, or on yourself in the world through LivePose.</summary>
public enum PoseMode { None, GPose, LivePose }

public enum HandleKind { None, Hand, Foot, Hips, Head, Elbow, Knee }

public static class Handles
{
    public static HandleKind Kind(string bone) => bone switch
    {
        "j_te_l" or "j_te_r" => HandleKind.Hand,
        "j_asi_d_l" or "j_asi_d_r" => HandleKind.Foot,
        "j_kosi" => HandleKind.Hips,
        "j_kao" => HandleKind.Head,
        "j_ude_b_l" or "j_ude_b_r" => HandleKind.Elbow,
        "j_asi_c_l" or "j_asi_c_r" => HandleKind.Knee,
        _ => HandleKind.None,
    };

    public static bool Pinnable(HandleKind kind) => kind is HandleKind.Hand or HandleKind.Foot;

    public static readonly string[] DefaultPins = ["j_asi_d_l", "j_asi_d_r"];
}

/// <summary>An in-progress handle drag. The overlay moves the target; the engine solves towards it.</summary>
public sealed class DragState
{
    public int Actor;
    public int Bone;
    public HandleKind Kind;
    public Vector3 TargetWorld;
    public bool Initialized;
    public Quaternion StartRot;
    /// <summary>Pinned bones' model-space position and rotation, captured when the drag began.</summary>
    public readonly Dictionary<int, (Vector3 Pos, Quaternion Rot)> Pins = new();
}

public sealed class ActorPose
{
    /// <summary>Per-bone rotation offset in the bone's own frame, by bone name (main body skeleton only).</summary>
    public readonly Dictionary<string, Quaternion> Offsets = new();
    /// <summary>Model-space move of the body root, from dragging the hips.</summary>
    public Vector3 HipShift;
    /// <summary>Hand shape per side ("l"/"r").</summary>
    public readonly Dictionary<string, HandShapeState> Shapes = new();
    public readonly HashSet<string> Pins = new(Handles.DefaultPins);
    /// <summary>Face/hair/tail skeleton bones: rotation offsets by name (set by loading a pose).</summary>
    public readonly Dictionary<string, Quaternion> PartialOffsets = new();
    /// <summary>Bones that came from a loaded pose and keep their exact look until edited (limits skip them).</summary>
    public readonly HashSet<string> Unclamped = new();

    public LoadRequest? PendingLoad;
    public string? SaveRequest;
    /// <summary>Pull every joint back within its limit on the next frame.</summary>
    public bool FitPending;

    private readonly Stack<Saved> undo = new();
    private readonly Stack<Saved> redo = new();

    public SkeletonInfo? Info;
    public BoneView[] Bones = [];
    public Quaternion SkeletonRot = Quaternion.Identity;
    public bool Valid;
    /// <summary>Last frame's incoming (pre-edit) local rotations, to spot a new pose arriving.</summary>
    public Quaternion[] Incoming = [];
    /// <summary>When edits were last cleared because a new pose came in.</summary>
    public DateTime ClearedForNewPose = DateTime.MinValue;
    /// <summary>Frames to skip new-pose detection for (right after handing edits to LivePose).</summary>
    public int QuietFrames;

    /// <summary>Paired subtrees (by root bone) to mirror to the other side this frame.</summary>
    public readonly HashSet<int> MirrorRoots = new();
    /// <summary>"l" or "r": copy that whole side to the other one this frame.</summary>
    public string? MirrorAllFrom;
    /// <summary>LivePose mode: hand the current edits to LivePose at the end of this frame.</summary>
    public bool BakePending;

    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;
    public bool IsEdited => Offsets.Count > 0 || HipShift != Vector3.Zero || Shapes.Count > 0 || PartialOffsets.Count > 0;

    private sealed record Saved(Dictionary<string, Quaternion> Offsets, Vector3 HipShift, Dictionary<string, HandShapeState> Shapes,
                                Dictionary<string, Quaternion> PartialOffsets, HashSet<string> Unclamped);

    private Saved Take()
    {
        var shapes = new Dictionary<string, HandShapeState>();
        foreach (var (k, v) in Shapes)
            shapes[k] = v.Clone();
        return new Saved(new Dictionary<string, Quaternion>(Offsets), HipShift, shapes,
                         new Dictionary<string, Quaternion>(PartialOffsets), new HashSet<string>(Unclamped));
    }

    private void Restore(Saved s)
    {
        Offsets.Clear();
        foreach (var (k, v) in s.Offsets)
            Offsets[k] = v;
        HipShift = s.HipShift;
        Shapes.Clear();
        foreach (var (k, v) in s.Shapes)
            Shapes[k] = v.Clone();
        PartialOffsets.Clear();
        foreach (var (k, v) in s.PartialOffsets)
            PartialOffsets[k] = v;
        Unclamped.Clear();
        Unclamped.UnionWith(s.Unclamped);
    }

    public void Snapshot()
    {
        undo.Push(Take());
        redo.Clear();
        if (undo.Count > 200)
        {
            var keep = undo.ToArray();
            undo.Clear();
            for (var i = 99; i >= 0; i--)
                undo.Push(keep[i]);
        }
    }

    public void Undo() => Swap(undo, redo);
    public void Redo() => Swap(redo, undo);

    private void Swap(Stack<Saved> from, Stack<Saved> to)
    {
        if (from.Count == 0)
            return;
        to.Push(Take());
        Restore(from.Pop());
    }

    /// <summary>Drop the edits (keeping pins) because a different pose was loaded underneath them.</summary>
    public void ClearForNewPose()
    {
        Snapshot();
        ClearLayer();
        ClearedForNewPose = DateTime.Now;
    }

    /// <summary>Drops the edits without an undo step (they now live in LivePose's pose).</summary>
    public void ClearLayer()
    {
        Offsets.Clear();
        HipShift = Vector3.Zero;
        Shapes.Clear();
        PartialOffsets.Clear();
        Unclamped.Clear();
    }

    public void ResetAll()
    {
        Snapshot();
        ClearLayer();
        Pins.Clear();
        Pins.UnionWith(Handles.DefaultPins);
    }
}

public sealed class PoseState
{
    public readonly object Lock = new();
    /// <summary>Keyed by object table index.</summary>
    public readonly Dictionary<int, ActorPose> Actors = new();
    public int Selected = -1;
    public int SelectedBone = -1;
    public DragState? Drag;
    public volatile PoseMode Mode;
    /// <summary>Last save/load result for the window.</summary>
    public string? Notice;
    public bool NoticeIsError;
    public DateTime NoticeTime;

    public void Tell(string text, bool error = false)
    {
        Notice = text;
        NoticeIsError = error;
        NoticeTime = DateTime.Now;
    }

    public ActorPose Get(int objectIndex)
    {
        if (!Actors.TryGetValue(objectIndex, out var pose))
            Actors[objectIndex] = pose = new ActorPose();
        return pose;
    }

    public void Clear()
    {
        lock (Lock)
        {
            Actors.Clear();
            Selected = -1;
            SelectedBone = -1;
            Drag = null;
        }
    }
}
