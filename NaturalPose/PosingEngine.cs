using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using SceneObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;

namespace NaturalPose;

/// <summary>
/// Applies the pose every frame, right after the game has run animation, IK and physics on the
/// skeletons (the same point Brio uses): hand shapes, the hips move, per-bone offsets with joint
/// limits, and any handle drag in progress.
/// </summary>
public sealed unsafe class PosingEngine : IDisposable
{
    // Same function Brio hooks: runs once a frame after the skeletons have been animated.
    private const string UpdateBonePhysicsSig = "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 41 54 41 56 48 83 EC ?? 48 8B 59 ?? 45 33 E4";

    private delegate nint UpdateBonePhysicsDelegate(nint a1);

    private Hook<UpdateBonePhysicsDelegate> hook;
    private readonly nint hookAddress;
    private bool brioLoadedAtHook;
    private readonly Configuration config;
    private readonly PoseState state;
    private bool gposing;

    // Per-frame scratch, sized to the largest skeleton seen.
    private Quaternion[] animLocal = [];
    private Quaternion[] baseLocal = [];
    private Quaternion?[] shapeLocal = [];
    private float[] shapeStrength = [];
    private readonly Dictionary<SkeletonInfo, PoseRig> rigs = new();

    public string? Error { get; private set; }

    public PosingEngine(Configuration config, PoseState state)
    {
        this.config = config;
        this.state = state;
        hookAddress = Plugin.SigScanner.ScanText(UpdateBonePhysicsSig);
        hook = CreateHook();
        Plugin.Framework.Update += OnFrameworkUpdate;
        Plugin.PluginInterface.ActivePluginsChanged += OnPluginsChanged;
    }

    public void Dispose()
    {
        Plugin.PluginInterface.ActivePluginsChanged -= OnPluginsChanged;
        Plugin.Framework.Update -= OnFrameworkUpdate;
        hook.Dispose();
    }

    private static bool BrioLoaded()
    {
        foreach (var plugin in Plugin.PluginInterface.InstalledPlugins)
            if (plugin.IsLoaded && string.Equals(plugin.InternalName, "Brio", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// Brio hooks the same function. Whichever hook was made last runs its pose work last, so
    /// re-hooking after Brio loads keeps Natural Pose on top of Brio's pose. Otherwise Brio's
    /// pose lands on top of ours, and the overlay and drags work on a skeleton nobody can see.
    /// </summary>
    private Hook<UpdateBonePhysicsDelegate> CreateHook()
    {
        brioLoadedAtHook = BrioLoaded();
        var created = Plugin.GameInterop.HookFromAddress<UpdateBonePhysicsDelegate>(hookAddress, Detour);
        created.Enable();
        return created;
    }

    private void Rehook()
    {
        hook.Dispose();
        hook = CreateHook();
        Plugin.Log.Debug("Natural Pose: re-hooked to run after Brio");
    }

    private void OnPluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (args.Kind == PluginListInvalidationKind.Unloaded)
            return;
        foreach (var name in args.AffectedInternalNames)
            if (string.Equals(name, "Brio", StringComparison.OrdinalIgnoreCase))
            {
                Plugin.Framework.RunOnFrameworkThread(Rehook);
                return;
            }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var now = Plugin.ClientState.IsGPosing;
        if (gposing && !now)
        {
            // GPose actors and their skeletons are gone; start clean next time.
            state.Clear();
            SkeletonInfo.ClearCache();
            rigs.Clear();
        }
        // In case Brio's load slipped past the plugin-change event.
        if (now && !gposing && !brioLoadedAtHook && BrioLoaded())
            Rehook();
        gposing = now;
    }

    private nint Detour(nint a1)
    {
        var result = hook.Original(a1);
        if (!gposing)
            return result;
        try
        {
            lock (state.Lock)
            {
                if (state.Selected >= 0)
                    state.Get(state.Selected);
                foreach (var (index, actor) in state.Actors)
                    actor.Valid = ApplyActor(index, actor);
            }
            Error = null;
        }
        catch (Exception e)
        {
            if (Error == null)
                Plugin.Log.Error(e, "Natural Pose: applying the pose failed");
            Error = e.Message;
        }
        return result;
    }

    private static GameObject* GetObject(int index)
    {
        var objects = GameObjectManager.Instance()->Objects.IndexSorted;
        if (index < 0 || index >= objects.Length)
            return null;
        return objects[index].Value;
    }

    public static CharacterBase* GetCharacterBase(int index)
    {
        var go = GetObject(index);
        if (go == null || go->DrawObject == null)
            return null;
        var draw = go->DrawObject;
        if (draw->Object.GetObjectType() != SceneObjectType.CharacterBase)
            return null;
        return (CharacterBase*)draw;
    }

    private static hkQsTransformf* Model(hkaPose* pose, int i, bool propagate)
        => pose->AccessBoneModelSpace(i, propagate ? hkaPose.PropagateOrNot.Propagate : hkaPose.PropagateOrNot.DontPropagate);

    private static Quaternion ReadRot(hkaPose* pose, int i) => ToQ(Model(pose, i, false)->Rotation);

    private static Vector3 ReadPos(hkaPose* pose, int i)
    {
        var t = Model(pose, i, false)->Translation;
        return new Vector3(t.X, t.Y, t.Z);
    }

    private void EnsureScratch(int count)
    {
        if (animLocal.Length >= count)
            return;
        animLocal = new Quaternion[count];
        baseLocal = new Quaternion[count];
        shapeLocal = new Quaternion?[count];
        shapeStrength = new float[count];
    }

    /// <summary>Body root that the hips drag moves: the parent of j_kosi (n_hara), or j_kosi itself.</summary>
    public static int HipRoot(SkeletonInfo info)
    {
        if (!info.Index.TryGetValue("j_kosi", out var hips))
            return -1;
        var p = info.Parents[hips];
        return p >= 0 && info.Names[p] != "n_root" ? p : hips;
    }

    private bool ApplyActor(int index, ActorPose actor)
    {
        var cb = GetCharacterBase(index);
        if (cb == null)
            return false;
        var skel = cb->Skeleton;
        if (skel == null || skel->PartialSkeletonCount < 1 || skel->PartialSkeletons == null)
            return false;
        var pose = skel->PartialSkeletons[0].GetHavokPose(0);
        if (pose == null || pose->Skeleton == null)
            return false;

        var info = SkeletonInfo.Get(pose->Skeleton);
        if (!ReferenceEquals(actor.Info, info) || actor.Bones.Length != info.Names.Length)
        {
            actor.Info = info;
            actor.Bones = new BoneView[info.Names.Length];
        }

        var count = info.Names.Length;
        EnsureScratch(count);
        var limitsOn = config.LimitsEnabled;
        var leeway = config.Leeway;
        var drag = state.Drag is { } d && d.Actor == index ? d : null;
        var touched = false;

        // 1. The animation's own local rotations, before anything here changes them.
        for (var i = 0; i < count; i++)
        {
            var p = info.Parents[i];
            var rot = ReadRot(pose, i);
            animLocal[i] = p >= 0 && p < i ? Quaternion.Normalize(Quaternion.Inverse(ReadRot(pose, p)) * rot) : rot;
            baseLocal[i] = animLocal[i];
            shapeLocal[i] = null;
        }

        if (DetectNewPose(actor, info, count))
        {
            if (drag != null)
                state.Drag = drag = null;
        }

        // 2. Hand shapes replace the animation's fingers (blended by strength).
        foreach (var (side, shape) in actor.Shapes)
            foreach (var (bone, local) in HandShapes.Locals(info, side, shape.Shape))
            {
                shapeLocal[bone] = local;
                shapeStrength[bone] = shape.Strength;
            }

        // 3. Hips move.
        var hipRoot = HipRoot(info);
        if (hipRoot >= 0 && actor.HipShift != Vector3.Zero)
        {
            var t = Model(pose, hipRoot, true);
            SetTranslation(t, new Vector3(t->Translation.X, t->Translation.Y, t->Translation.Z) + actor.HipShift);
            touched = true;
        }

        // 4. Per-bone offsets, clamped to the joint limits.
        for (var i = 0; i < count; i++)
        {
            ref var view = ref actor.Bones[i];
            view.HasReading = false;
            var hasOffset = actor.Offsets.TryGetValue(info.Names[i], out var offset);
            var shaped = shapeLocal[i] is { } shapeRot;
            if (!hasOffset && !shaped)
                continue;
            if (!hasOffset)
                offset = Quaternion.Identity;

            var p = info.Parents[i];
            var parentRot = p >= 0 ? ReadRot(pose, p) : Quaternion.Identity;
            if (shaped)
                baseLocal[i] = Quaternion.Normalize(Quaternion.Slerp(animLocal[i], shapeLocal[i]!.Value, shapeStrength[i]));

            var limit = limitsOn ? info.Limits[i] : null;
            var refRot = limit != null ? ReadRot(pose, limit.Reference) : Quaternion.Identity;

            var anim = Quaternion.Normalize(parentRot * baseLocal[i]);
            var target = Quaternion.Normalize(anim * offset);
            if (limit != null)
            {
                target = LimitSolver.Clamp(limit, target, refRot, leeway, out view.Reading);
                view.HasReading = true;
                // Drop the part that went past the limit, so dragging back responds straight away.
                if (view.Reading.Clamped && hasOffset)
                    actor.Offsets[info.Names[i]] = Quaternion.Normalize(Quaternion.Inverse(anim) * target);
            }

            Model(pose, i, true)->Rotation = FromQ(target);
            touched = true;
        }

        // 5. Handle drag in progress.
        if (drag != null && drag.Bone >= 0 && drag.Bone < count)
        {
            SolveDrag(pose, skel, info, actor, drag, hipRoot, limitsOn, leeway);
            touched = true;
        }

        if (touched)
        {
            ReparentPartials(skel, pose, info);
            UpdateAttachments(cb);
        }

        // 6. Capture world transforms for the overlay and gizmo.
        var skelPos = (Vector3)skel->Transform.Position;
        var skelRot = (Quaternion)skel->Transform.Rotation;
        var skelScale = (Vector3)skel->Transform.Scale;
        actor.SkeletonRot = skelRot;
        for (var i = 0; i < count; i++)
        {
            ref var view = ref actor.Bones[i];
            var rot = ReadRot(pose, i);
            var pos = ReadPos(pose, i);
            view.World = skelPos + Vector3.Transform(pos * skelScale, skelRot);
            view.WorldRot = skelRot * rot;
            var p = info.Parents[i];
            view.AnimRot = p >= 0 ? Quaternion.Normalize(ReadRot(pose, p) * baseLocal[i]) : baseLocal[i];

            if (!view.HasReading && info.Limits[i] is { } lim)
            {
                LimitSolver.Clamp(lim, rot, ReadRot(pose, lim.Reference), leeway, out view.Reading);
                view.Reading = view.Reading with { Clamped = false };
                view.HasReading = true;
            }
        }
        return true;
    }

    // A pose import swaps most of the body in one frame; animation and other posing tools move a few bones at a time.
    private const float JumpAngle = 20f * MathF.PI / 180f;
    private const int JumpBones = 5;

    /// <summary>
    /// When a whole new pose arrives underneath (a Brio pose import, a reset, a new animation),
    /// edits made for the old one would land on top of it and twist it, so clear them. Undo brings them back.
    /// </summary>
    private bool DetectNewPose(ActorPose actor, SkeletonInfo info, int count)
    {
        if (actor.Incoming.Length != count)
        {
            actor.Incoming = new Quaternion[count];
            Array.Copy(animLocal, actor.Incoming, count);
            return false;
        }

        var jumps = 0;
        for (var i = 0; i < count; i++)
        {
            if (info.Limits[i] != null)
            {
                var dot = MathF.Min(1f, MathF.Abs(Quaternion.Dot(actor.Incoming[i], animLocal[i])));
                if (2f * MathF.Acos(dot) > JumpAngle)
                    jumps++;
            }
            actor.Incoming[i] = animLocal[i];
        }

        if (jumps < JumpBones || !actor.IsEdited)
            return false;
        actor.ClearForNewPose();
        return true;
    }

    private void SolveDrag(hkaPose* pose, FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel, SkeletonInfo info,
                           ActorPose actor, DragState drag, int hipRoot, bool limitsOn, float leeway)
    {
        var count = info.Names.Length;
        if (!rigs.TryGetValue(info, out var rig))
            rigs[info] = rig = new PoseRig(info.Parents);
        for (var i = 0; i < count; i++)
        {
            rig.Pos[i] = ReadPos(pose, i);
            rig.Rot[i] = ReadRot(pose, i);
        }
        rig.LoadLocals();

        if (!drag.Initialized)
        {
            drag.Initialized = true;
            drag.StartRot = rig.Rot[drag.Bone];
            drag.Pins.Clear();
            foreach (var name in actor.Pins)
                if (info.Index.TryGetValue(name, out var pin))
                    drag.Pins[pin] = (rig.Pos[pin], rig.Rot[pin]);
        }

        // World -> model space.
        var skelPos = (Vector3)skel->Transform.Position;
        var skelRot = (Quaternion)skel->Transform.Rotation;
        var skelScale = (Vector3)skel->Transform.Scale;
        var target = Vector3.Transform(drag.TargetWorld - skelPos, Quaternion.Inverse(skelRot)) / skelScale;

        var hipBefore = hipRoot >= 0 ? rig.Pos[hipRoot] : Vector3.Zero;
        var solver = new IkSolver(rig, info, limitsOn, leeway);
        var side = info.Names[drag.Bone].EndsWith("_r") ? "r" : "l";
        switch (drag.Kind)
        {
            case HandleKind.Hand:
                solver.Arm(side, target, spill: true);
                break;
            case HandleKind.Foot:
                solver.Leg(side, target);
                solver.Keep(drag.Bone, drag.StartRot);
                break;
            case HandleKind.Head:
                solver.Head(target, drag.StartRot);
                break;
            case HandleKind.Elbow:
            case HandleKind.Knee:
                solver.Swivel(info.Names[drag.Bone], target);
                break;
            case HandleKind.Hips:
                solver.Hips(hipRoot, drag.Bone, target, drag.Pins);
                break;
        }
        solver.HoldPins(drag.Pins, drag.Bone);

        // Write back, and store the result as ordinary offsets (plus the hips move).
        if (rig.RootMoved && hipRoot >= 0)
        {
            SetTranslation(Model(pose, hipRoot, true), rig.Pos[hipRoot]);
            actor.HipShift += rig.Pos[hipRoot] - hipBefore;
        }
        for (var i = 0; i < count; i++)
        {
            if (!rig.Changed[i])
                continue;
            actor.Offsets[info.Names[i]] = Quaternion.Normalize(Quaternion.Inverse(baseLocal[i]) * rig.LocalRot[i]);
            Model(pose, i, true)->Rotation = FromQ(rig.Rot[i]);
        }
    }

    /// <summary>Face, hair and tail skeletons hang off a body bone; make them follow it.</summary>
    private static void ReparentPartials(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skel, hkaPose* bodyPose, SkeletonInfo body)
    {
        for (var p = 1; p < skel->PartialSkeletonCount; p++)
        {
            var partial = &skel->PartialSkeletons[p];
            var pose = partial->GetHavokPose(0);
            if (pose == null || pose->Skeleton == null || pose->Skeleton->Bones.Length == 0)
                continue;
            var root = partial->ConnectedBoneIndex;
            if (root < 0 || root >= pose->Skeleton->Bones.Length)
                root = 0;
            var name = pose->Skeleton->Bones[root].Name.String;
            if (name == null || !body.Index.TryGetValue(name, out var bodyIndex))
                continue;

            var src = Model(bodyPose, bodyIndex, false);
            var dst = Model(pose, root, true);
            dst->Translation = src->Translation;
            dst->Rotation = src->Rotation;
            dst->Scale = src->Scale;
        }
    }

    /// <summary>Weapons and other attached models: let the game move them onto their (moved) bones.</summary>
    private static void UpdateAttachments(CharacterBase* cb)
    {
        var first = cb->DrawObject.Object.ChildObject;
        var child = first;
        var guard = 0;
        while (child != null && guard++ < 32)
        {
            if (child->GetObjectType() == SceneObjectType.CharacterBase)
                ((CharacterBaseAttach*)child)->Attach.Task.Execute(null);
            child = child->NextSiblingObject;
            if (child == first)
                break;
        }
    }

    public static Quaternion ToQ(hkQuaternionf q) => new(q.X, q.Y, q.Z, q.W);

    public static hkQuaternionf FromQ(Quaternion q) => new() { X = q.X, Y = q.Y, Z = q.Z, W = q.W };

    private static void SetTranslation(hkQsTransformf* t, Vector3 v)
    {
        t->Translation.X = v.X;
        t->Translation.Y = v.Y;
        t->Translation.Z = v.Z;
    }

    // Layout from Brio's BrioCharacterBase / Attach.
    [StructLayout(LayoutKind.Explicit)]
    private struct CharacterBaseAttach
    {
        [FieldOffset(0xD8)] public AttachData Attach;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct AttachData
    {
        [FieldOffset(0x0)] public Task Task;
    }
}
