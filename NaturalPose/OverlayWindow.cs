using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Client.Game.Control;

namespace NaturalPose;

/// <summary>
/// Full-screen, click-through overlay: bone dots to pick from, drag handles for hands, feet,
/// hips, head, elbows and knees, and a rotate gizmo for the selected bone.
/// </summary>
public sealed unsafe class OverlayWindow : Window
{
    private const int GizmoId = 0x4E50;
    private const float DragThreshold = 4f;

    private static readonly Vector4 HandleColor = new(0.75f, 0.45f, 1f, 1f);
    private static readonly Vector4 PinColor = new(1f, 0.8f, 0.25f, 1f);
    private static readonly Vector4 SelectedColor = new(1f, 0.85f, 0.2f, 1f);

    private readonly Configuration config;
    private readonly PoseState state;
    private readonly Vector2[] screen = new Vector2[1024];
    private readonly bool[] onScreen = new bool[1024];
    private bool wasUsingGizmo;

    // Mouse press on a dot that hasn't turned into a drag (yet).
    private int pressBone = -1;
    private Vector2 pressPos;
    private Vector2 lastMouse;

    public OverlayWindow(Configuration config, PoseState state)
        : base("##NaturalPoseOverlay")
    {
        this.config = config;
        this.state = state;
        IsOpen = true;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;
    }

    public override bool DrawConditions()
        => state.Mode != PoseMode.None && config.ShowOverlay && state.Selected >= 0 && !Plugin.GameGui.GameUiHidden;

    public override void PreDraw()
    {
        Flags = ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoDecoration
                | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing
                | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoNav;
        ImGuiHelpers.SetNextWindowPosRelativeMainViewport(Vector2.Zero);
        ImGui.SetNextWindowSize(ImGui.GetMainViewport().Size);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
    }

    public override void PostDraw() => ImGui.PopStyleVar(2);

    public override void Draw()
    {
        lock (state.Lock)
        {
            if (!state.Actors.TryGetValue(state.Selected, out var actor) || !actor.Valid || actor.Info is not { } info)
            {
                EndDrag(null);
                return;
            }
            var hovered = DrawBones(actor, info);
            if (config.Mirror)
                DrawMirrorMarker(actor, info);
            HandleMouse(actor, info, hovered);
            if (state.Drag == null && pressBone < 0)
                DrawGizmo(actor, info);
        }
    }

    private bool IsHandle(SkeletonInfo info, int i) => config.DragHandles && Handles.Kind(info.Names[i]) != HandleKind.None;

    private bool Shown(SkeletonInfo info, int i)
        => i == state.SelectedBone || config.ShowAllBonesInOverlay || info.Limits[i] != null
           || info.Names[i] is "n_hara" or "j_kosi";

    private int DrawBones(ActorPose actor, SkeletonInfo info)
    {
        var dl = ImGui.GetWindowDrawList();
        var count = Math.Min(info.Names.Length, screen.Length);
        for (var i = 0; i < count; i++)
            onScreen[i] = Plugin.GameGui.WorldToScreen(actor.Bones[i].World, out screen[i]);

        // Lines to the nearest ancestor that also has a dot.
        var lineColor = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.35f));
        for (var i = 0; i < count; i++)
        {
            if (!onScreen[i] || !Shown(info, i))
                continue;
            var p = info.Parents[i];
            while (p >= 0 && !Shown(info, p))
                p = info.Parents[p];
            if (p >= 0 && p < count && onScreen[p])
                dl.AddLine(screen[p], screen[i], lineColor, 1.5f);
        }

        // Pick the closest dot under the mouse; handles are bigger, so easier to hit.
        var mouse = ImGui.GetMousePos();
        var hovered = -1;
        var best = float.MaxValue;
        for (var i = 0; i < count; i++)
        {
            if (!onScreen[i] || !Shown(info, i))
                continue;
            var r = Radius(info, i) + 3;
            var dist = Vector2.DistanceSquared(mouse, screen[i]);
            if (dist <= r * r && dist < best)
            {
                best = dist;
                hovered = i;
            }
        }

        var dragging = state.Drag?.Bone;
        for (var i = 0; i < count; i++)
        {
            if (!onScreen[i] || !Shown(info, i))
                continue;
            var radius = Radius(info, i);
            var status = StatusColor(actor, info, i);
            var hot = i == hovered || i == dragging;

            if (IsHandle(info, i))
            {
                dl.AddCircleFilled(screen[i], radius, ImGui.GetColorU32(HandleColor with { W = hot ? 0.9f : 0.55f }));
                dl.AddCircleFilled(screen[i], radius * 0.45f, status);
                if (actor.Pins.Contains(info.Names[i]))
                    dl.AddCircle(screen[i], radius + 4, ImGui.GetColorU32(PinColor), 16, 2.5f);
            }
            else if (hot)
            {
                dl.AddCircleFilled(screen[i], radius + 1, status);
            }
            else
            {
                dl.AddCircle(screen[i], radius, status, 12, 2f);
            }
            if (i == state.SelectedBone)
                dl.AddCircle(screen[i], radius + 2, ImGui.GetColorU32(SelectedColor), 16, 2f);
        }
        return hovered;
    }

    private float Radius(SkeletonInfo info, int i) => IsHandle(info, i) ? config.DotSize + 4 : config.DotSize;

    private static uint StatusColor(ActorPose actor, SkeletonInfo info, int i)
    {
        if (info.Limits[i] == null)
            return ImGui.GetColorU32(new Vector4(0.6f, 0.8f, 1f, 0.9f));
        var reading = actor.Bones[i].Reading;
        var nearLimit = actor.Bones[i].HasReading && (reading.Clamped
                        || Math.Abs(reading.Swing) >= reading.SwingMax - 2f || Math.Abs(reading.Twist) >= reading.TwistMax - 2f);
        return nearLimit
            ? ImGui.GetColorU32(new Vector4(1f, 0.45f, 0.3f, 1f))
            : ImGui.GetColorU32(new Vector4(0.45f, 1f, 0.55f, 0.9f));
    }

    private void HandleMouse(ActorPose actor, SkeletonInfo info, int hovered)
    {
        var mouse = ImGui.GetMousePos();

        if (state.Drag is { } drag)
        {
            ImGui.SetNextFrameWantCaptureMouse(true);
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                EndDrag(actor);
            else
                MoveTarget(drag, mouse);
            return;
        }

        if (pressBone >= 0)
        {
            ImGui.SetNextFrameWantCaptureMouse(true);
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                // A click, not a drag: select the bone for the rotate gizmo.
                state.SelectedBone = pressBone;
                pressBone = -1;
            }
            else if (Vector2.Distance(mouse, pressPos) > DragThreshold && IsHandle(info, pressBone))
            {
                actor.Snapshot();
                state.SelectedBone = pressBone;
                state.Drag = new DragState
                {
                    Actor = state.Selected,
                    Bone = pressBone,
                    Kind = Handles.Kind(info.Names[pressBone]),
                    TargetWorld = actor.Bones[pressBone].World,
                };
                lastMouse = pressPos;
                pressBone = -1;
                MoveTarget(state.Drag, mouse);
            }
            return;
        }

        var gizmoBusy = ImGuizmo.IsOver() || ImGuizmo.IsUsing();
        // The overlay takes no inputs, so this is only true over another window.
        if (hovered < 0 || gizmoBusy || ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow))
            return;

        ImGui.SetNextFrameWantCaptureMouse(true);
        var name = info.Names[hovered];
        var kind = IsHandle(info, hovered) ? Handles.Kind(name) : HandleKind.None;
        var tip = JointTable.Label(name);
        if (kind != HandleKind.None)
            tip += Handles.Pinnable(kind)
                ? actor.Pins.Contains(name) ? "\nDrag to move · right-click to unpin" : "\nDrag to move · right-click to pin"
                : "\nDrag to move";
        ImGui.SetTooltip(tip);

        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            pressBone = hovered;
            pressPos = mouse;
        }
        else if (ImGui.IsMouseClicked(ImGuiMouseButton.Right) && Handles.Pinnable(kind))
        {
            var pin = !actor.Pins.Contains(name);
            SetPin(actor, name, pin);
            if (config.Mirror && info.Twin[hovered] >= 0)
                SetPin(actor, info.Names[info.Twin[hovered]], pin);
        }
    }

    private static void SetPin(ActorPose actor, string bone, bool pinned)
    {
        if (pinned)
            actor.Pins.Add(bone);
        else
            actor.Pins.Remove(bone);
    }

    private void EndDrag(ActorPose? actor)
    {
        if (state.Drag != null && actor != null && state.Mode == PoseMode.LivePose)
            actor.BakePending = true;
        state.Drag = null;
        pressBone = -1;
    }

    /// <summary>A small tag above the head while mirror mode is on.</summary>
    private void DrawMirrorMarker(ActorPose actor, SkeletonInfo info)
    {
        if (!info.Index.TryGetValue("j_kao", out var head) || head >= screen.Length || !onScreen[head])
            return;
        const string text = "Mirror L/R";
        var size = ImGui.CalcTextSize(text);
        var pos = screen[head] - new Vector2(size.X / 2, size.Y + 28);
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(pos - new Vector2(5, 2), pos + size + new Vector2(5, 2), ImGui.GetColorU32(new Vector4(0.1f, 0.1f, 0.15f, 0.75f)), 4f);
        dl.AddText(pos, ImGui.GetColorU32(HandleColor), text);
    }

    /// <summary>
    /// Turns this frame's mouse movement into a move of the 3D target: across the screen at the
    /// same distance from the camera, or towards/away from it while Alt is held.
    /// </summary>
    private void MoveTarget(DragState drag, Vector2 mouse)
    {
        var delta = mouse - lastMouse;
        lastMouse = mouse;
        if (delta == Vector2.Zero || !TryGetCamera(out var view, out _))
            return;
        if (!Matrix4x4.Invert(view, out var camWorld))
            return;

        var target = drag.TargetWorld;
        var camPos = camWorld.Translation;
        var toTarget = target - camPos;
        var dist = toTarget.Length();
        if (dist < 1e-4f)
            return;
        var forward = toTarget / dist;

        if (ImGui.GetIO().KeyAlt)
        {
            // Drag up to push away, down to pull closer.
            drag.TargetWorld = target + forward * (-delta.Y * dist * 0.004f);
            return;
        }

        var right = Vector3.Cross(forward, Vector3.UnitY);
        right = right.LengthSquared() < 1e-6f ? Vector3.UnitX : Vector3.Normalize(right);
        var up = Vector3.Normalize(Vector3.Cross(right, forward));

        // How the screen position responds to small moves along right/up (signs come out of this,
        // so the camera's axis conventions don't matter).
        var h = MathF.Max(0.01f, dist * 0.01f);
        if (!Plugin.GameGui.WorldToScreen(target, out var s0)
            || !Plugin.GameGui.WorldToScreen(target + right * h, out var s1)
            || !Plugin.GameGui.WorldToScreen(target + up * h, out var s2))
            return;
        var jr = (s1 - s0) / h;
        var ju = (s2 - s0) / h;
        var det = jr.X * ju.Y - ju.X * jr.Y;
        if (MathF.Abs(det) < 1e-6f)
            return;
        var a = (delta.X * ju.Y - ju.X * delta.Y) / det;
        var b = (jr.X * delta.Y - delta.X * jr.Y) / det;
        drag.TargetWorld = target + right * a + up * b;
    }

    private static bool TryGetCamera(out Matrix4x4 view, out Matrix4x4 proj)
    {
        view = proj = Matrix4x4.Identity;
        var cam = CameraManager.Instance()->GetActiveCamera();
        if (cam == null)
            return false;
        var sceneCam = &cam->CameraBase.SceneCamera;
        var renderCam = sceneCam->RenderCamera;
        if (renderCam == null)
            return false;

        view = sceneCam->ViewMatrix;
        view.M44 = 1;
        proj = renderCam->ProjectionMatrix;
        var far = renderCam->FarPlane;
        var near = renderCam->NearPlane;
        proj.M33 = -(far + near) / (far - near);
        proj.M43 = -(2f * far * near) / (far - near);
        return true;
    }

    private void DrawGizmo(ActorPose actor, SkeletonInfo info)
    {
        var bone = state.SelectedBone;
        if (bone < 0 || bone >= actor.Bones.Length || !TryGetCamera(out var view, out var proj))
            return;

        ref var b = ref actor.Bones[bone];
        var matrix = Matrix4x4.CreateFromQuaternion(b.WorldRot) * Matrix4x4.CreateTranslation(b.World);

        ImGuizmo.BeginFrame();
        ImGuizmo.SetID(GizmoId);
        var vp = ImGui.GetMainViewport();
        ImGuizmo.SetRect(vp.Pos.X, vp.Pos.Y, vp.Size.X, vp.Size.Y);
        ImGuizmo.SetOrthographic(false);
        ImGuizmo.SetDrawlist();
        ImGuizmo.Enable(ImGuizmo.IsUsing() || !ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow));

        var mode = config.GizmoLocal ? ImGuizmoMode.Local : ImGuizmoMode.World;
        var changed = ImGuizmo.Manipulate((float*)&view, (float*)&proj, ImGuizmoOperation.Rotate, mode, (float*)&matrix);
        ImGuizmo.Enable(true);

        var usingNow = ImGuizmo.IsUsing();
        if (usingNow && !wasUsingGizmo)
            actor.Snapshot();
        if (!usingNow && wasUsingGizmo && state.Mode == PoseMode.LivePose)
            actor.BakePending = true;
        wasUsingGizmo = usingNow;
        if (ImGuizmo.IsOver() || usingNow)
            ImGui.SetNextFrameWantCaptureMouse(true);

        if (!changed || !Matrix4x4.Decompose(matrix, out _, out var worldRot, out _))
            return;

        // World -> model space, then express as an offset on top of the animated rotation.
        var modelRot = Quaternion.Inverse(actor.SkeletonRot) * Quaternion.Normalize(worldRot);
        actor.Offsets[info.Names[bone]] = Quaternion.Normalize(Quaternion.Inverse(b.AnimRot) * modelRot);
        actor.Unclamped.Remove(info.Names[bone]);
        if (config.Mirror)
            actor.MirrorRoots.Add(Mirror.PairRoot(info, bone));
    }
}
