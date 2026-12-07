using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Windowing;

namespace NaturalPose;

public sealed class MainWindow : Window
{
    private static readonly Vector4 On = new(0.25f, 0.65f, 0.35f, 1f);
    private static readonly Vector4 Off = new(0.6f, 0.25f, 0.25f, 1f);
    private static readonly Vector4 Dim = new(0.65f, 0.65f, 0.65f, 1f);
    private static readonly Vector4 Warn = new(1f, 0.55f, 0.35f, 1f);

    private readonly Configuration config;
    private readonly PoseState state;
    private readonly LivePoseBridge livePose;
    private readonly Func<string?> engineError;
    private string filter = string.Empty;
    /// <summary>LivePose mode: hand shapes go straight into LivePose, so the strength is picked first.</summary>
    private float pickStrength = 1f;

    public MainWindow(Configuration config, PoseState state, LivePoseBridge livePose, Func<string?> engineError)
        : base("Natural Pose###NaturalPoseMain")
    {
        this.config = config;
        this.state = state;
        this.livePose = livePose;
        this.engineError = engineError;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(340, 420), MaximumSize = new Vector2(2000, 2000) };
        Size = new Vector2(380, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var mode = state.Mode;
        if (mode == PoseMode.None)
        {
            if (Plugin.InCombat && livePose.Available)
                ImGui.TextWrapped("Posing is paused while you're in combat.");
            else if (livePose.Available)
                ImGui.TextWrapped("Getting ready...");
            else
                ImGui.TextWrapped("Enter GPose to start posing.\n\nTo pose yourself out in the world, turn on LivePose in Simple Heels (/heels livepose). Synced friends then see your pose too.");
            return;
        }
        if (engineError() is { } error)
            ImGui.TextColored(Warn, $"Posing error: {error}");

        DrawLimitsButton();
        ImGui.Separator();
        if (mode == PoseMode.LivePose)
        {
            ImGui.TextWrapped("Posing yourself through LivePose. Each finished edit is saved to your LivePose pose for this emote, and synced friends see it.");
            if (livePose.Problem is { } problem)
                ImGui.TextColored(Warn, problem);
        }
        else
        {
            DrawActorPicker();
        }

        lock (state.Lock)
        {
            if (state.Selected < 0 || !state.Actors.TryGetValue(state.Selected, out var actor) || !actor.Valid || actor.Info is not { } info)
            {
                ImGui.TextColored(Dim, "Pick an actor to pose.");
                return;
            }
            DrawToolbar(actor, info);
            ImGui.Separator();
            DrawSelectedBone(actor, info);
            ImGui.Separator();
            DrawBoneList(actor, info);
        }
    }

    private void DrawLimitsButton()
    {
        var on = config.LimitsEnabled;
        ImGui.PushStyleColor(ImGuiCol.Button, on ? On : Off);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, (on ? On : Off) * 1.15f);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, (on ? On : Off) * 0.9f);
        if (ImGui.Button(on ? "Realistic limits: ON" : "Realistic limits: OFF", new Vector2(-1, 36)))
        {
            config.LimitsEnabled = !on;
            config.Save();
        }
        ImGui.PopStyleColor(3);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("When on, edited joints stop at what a real body can do:\nelbows and knees bend one way, heads don't spin, fingers don't bend backwards.");

        ImGui.SetNextItemWidth(160);
        if (ImGui.Checkbox("Mirror left/right", ref config.Mirror))
            config.Save();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Whatever you do to one arm, leg, hand or foot happens to the other side too.\nThe spine, neck, head and hips stay free.");

        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderFloat("Leeway", ref config.Leeway, 0f, 30f, "+%.0f°"))
            config.Save();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Extra degrees on every limit, for more stylised poses.");

        if (ImGui.Checkbox("Bone overlay", ref config.ShowOverlay))
            config.Save();
        ImGui.SameLine();
        if (ImGui.Checkbox("All bones", ref config.ShowAllBonesInOverlay))
            config.Save();
        ImGui.SameLine();
        if (ImGui.Checkbox("Local gizmo", ref config.GizmoLocal))
            config.Save();
        if (ImGui.Checkbox("Drag handles", ref config.DragHandles))
            config.Save();
        ImGui.SameLine();
        if (ImGui.Checkbox("Open when entering GPose", ref config.OpenOnGpose))
            config.Save();
    }

    private void DrawActorPicker()
    {
        string Name(IGameObject o) => $"{o.Name.TextValue} ##{o.ObjectIndex}";

        IGameObject? current = null;
        foreach (var o in Plugin.ObjectTable)
            if (o.ObjectIndex == state.Selected)
                current = o;

        // Default to whoever GPose has targeted.
        if (current == null && Plugin.TargetManager.GPoseTarget is ICharacter target)
        {
            lock (state.Lock)
            {
                state.Selected = target.ObjectIndex;
                state.SelectedBone = -1;
            }
            current = target;
        }

        ImGui.SetNextItemWidth(-90);
        if (ImGui.BeginCombo("##actor", current != null ? current.Name.TextValue : "Select actor"))
        {
            foreach (var o in Plugin.ObjectTable)
            {
                // GPose actors live from index 200 up.
                if (o.ObjectIndex < 200 || o is not ICharacter)
                    continue;
                if (ImGui.Selectable(Name(o), o.ObjectIndex == state.Selected))
                    Select(o.ObjectIndex);
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        if (ImGui.Button("Target", new Vector2(-1, 0)) && Plugin.TargetManager.GPoseTarget is ICharacter t)
            Select(t.ObjectIndex);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Pose the actor GPose has targeted.");
    }

    private void Select(int index)
    {
        lock (state.Lock)
        {
            if (state.Selected != index)
                state.SelectedBone = -1;
            state.Selected = index;
        }
    }

    private void DrawToolbar(ActorPose actor, SkeletonInfo info)
    {
        var live = state.Mode == PoseMode.LivePose;
        var bone = state.SelectedBone;
        var hasBone = bone >= 0 && bone < info.Names.Length;

        ImGui.BeginDisabled(live ? !livePose.CanUndo : !actor.CanUndo);
        if (ImGui.Button("Undo"))
        {
            if (live)
                livePose.Undo();
            else
                actor.Undo();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(live ? !livePose.CanRedo : !actor.CanRedo);
        if (ImGui.Button("Redo"))
        {
            if (live)
                livePose.Redo();
            else
                actor.Redo();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();

        ImGui.BeginDisabled(live ? !hasBone : !(hasBone && actor.Offsets.ContainsKey(info.Names[bone])));
        if (ImGui.Button("Reset bone"))
        {
            if (live)
            {
                livePose.ResetBone(info.Names[bone]);
            }
            else
            {
                actor.Snapshot();
                actor.Offsets.Remove(info.Names[bone]);
            }
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(!live && !actor.IsEdited);
        if (ImGui.Button("Reset pose"))
        {
            if (live)
            {
                livePose.ResetCurrent();
                actor.ClearLayer();
                actor.Pins.Clear();
                actor.Pins.UnionWith(Handles.DefaultPins);
            }
            else
            {
                actor.ResetAll();
            }
        }
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(live
                ? "Clears your LivePose pose for the emote you're doing now, and puts the pins back on the feet."
                : "Clears every bone edit, the hips move and hand shapes, and puts the pins back on the feet.");

        if (ImGui.Button("Copy left to right"))
            CopySide(actor, "l");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Makes the right side mirror the left: arms, legs, hands and feet.");
        ImGui.SameLine();
        if (ImGui.Button("Copy right to left"))
            CopySide(actor, "r");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Makes the left side mirror the right: arms, legs, hands and feet.");

        DrawFileButtons(actor, live);

        if (!live && (DateTime.Now - actor.ClearedForNewPose).TotalSeconds < 10)
            ImGui.TextColored(Warn, "A new pose was loaded (e.g. a Brio import), so this actor's edits were cleared. Undo brings them back.");
        ImGui.TextColored(Dim, "Drag purple handles to move · right-click a hand or foot to pin it.");
        ImGui.TextColored(Dim, "Hold Alt while dragging to move towards or away from the camera.");
        ImGui.TextColored(Dim, "Tip: pause motion in GPose so the animation holds still.");
    }

    private void DrawFileButtons(ActorPose actor, bool live)
    {
        if (ImGui.Button("Save pose"))
        {
            var name = $"Natural Pose {DateTime.Now:yyyy-MM-dd HHmm}";
            Plugin.FileDialogs.SaveFileDialog("Save pose", "Brio pose{.pose}", name, PoseFile.Extension, (ok, path) =>
            {
                if (!ok)
                    return;
                Remember(path);
                lock (state.Lock)
                    if (state.Actors.TryGetValue(state.Selected, out var a))
                        a.SaveRequest = path;
            }, PoseFile.StartFolder(config.LastPoseFolder), true);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Saves what you see as a Brio .pose file (body, face and hair). Brio can load it too.");
        ImGui.SameLine();
        if (ImGui.Button("Load pose"))
            OpenLoad(bodyOnly: false);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Loads a Brio .pose file: body and facial expression.");
        ImGui.SameLine();
        if (ImGui.Button("Load body only"))
            OpenLoad(bodyOnly: true);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Loads only the body from a Brio .pose file; the head and face stay as they are.");

        if (ImGui.Checkbox("Include hips position", ref config.LoadHips))
            config.Save();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Also moves the hips to where they are in the file, for sitting or kneeling poses.\nOff: only joint turns load, so the pose fits this body.");
        ImGui.SameLine();
        if (ImGui.Button("Fit to limits"))
        {
            if (!live)
                actor.Snapshot();
            actor.FitPending = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Loaded poses keep their exact look. This pulls every joint back within its limit.");

        if (state.Notice is { } notice && (DateTime.Now - state.NoticeTime).TotalSeconds < 8)
            ImGui.TextColored(state.NoticeIsError ? Warn : Dim, notice);
    }

    private void OpenLoad(bool bodyOnly)
    {
        var hips = config.LoadHips;
        Plugin.FileDialogs.OpenFileDialog(bodyOnly ? "Load body from pose" : "Load pose", "Brio pose{.pose}", (ok, paths) =>
        {
            if (!ok || paths.Count == 0)
                return;
            var path = paths[0];
            Remember(path);
            try
            {
                var bones = PoseFile.Read(path);
                lock (state.Lock)
                    if (state.Actors.TryGetValue(state.Selected, out var a))
                        a.PendingLoad = new LoadRequest(bones, bodyOnly, hips);
            }
            catch (Exception e)
            {
                state.Tell($"Couldn't load {System.IO.Path.GetFileName(path)}: {e.Message}", true);
            }
        }, 1, PoseFile.StartFolder(config.LastPoseFolder), true);
    }

    private void Remember(string path)
    {
        config.LastPoseFolder = System.IO.Path.GetDirectoryName(path);
        config.Save();
    }

    private void CopySide(ActorPose actor, string from)
    {
        if (state.Mode != PoseMode.LivePose)
            actor.Snapshot();
        actor.MirrorAllFrom = from;
        if (state.Mode == PoseMode.LivePose)
            actor.BakePending = true;
    }

    private void DrawSelectedBone(ActorPose actor, SkeletonInfo info)
    {
        var bone = state.SelectedBone;
        if (bone < 0 || bone >= info.Names.Length)
        {
            ImGui.TextColored(Dim, "Click a bone dot on screen, or pick one below.");
            return;
        }

        var name = info.Names[bone];
        ImGui.TextUnformatted(JointTable.Label(name));
        ImGui.SameLine();
        ImGui.TextColored(Dim, name);

        if (HandShapes.IsHandBone(name))
            DrawHandShapes(actor, name.EndsWith("_r") ? "r" : "l");

        if (info.Limits[bone] is not { } limit)
        {
            ImGui.TextColored(Dim, "No limit on this bone; it moves freely.");
            return;
        }

        var view = actor.Bones[bone];
        if (view.HasReading)
        {
            var r = view.Reading;
            var bend = limit.Spec.Kind == LimitKind.Hinge ? "Bend" : "Swing";
            ImGui.TextUnformatted($"{bend} {Math.Abs(r.Swing):0}° of {r.SwingMax:0}°   Twist {r.Twist:0}° of ±{r.TwistMax:0}°");
            if (config.LimitsEnabled && r.Clamped)
            {
                ImGui.SameLine();
                ImGui.TextColored(Warn, "at limit");
            }
        }
        if (limit.Spec.Note is { } note)
            ImGui.TextColored(Dim, note);
        if (!config.LimitsEnabled)
            ImGui.TextColored(Warn, "Limits are off: anything goes.");
    }

    private void DrawHandShapes(ActorPose actor, string side)
    {
        var both = config.ShapeBothHands || config.Mirror;
        var live = state.Mode == PoseMode.LivePose;
        var sides = both ? new[] { "l", "r" } : new[] { side };
        actor.Shapes.TryGetValue(side, out var current);

        ImGui.TextColored(Dim, both ? "Hand shape (both hands)" : "Hand shape");
        var first = true;
        foreach (var shape in Enum.GetValues<HandShape>())
        {
            if (!first)
                ImGui.SameLine();
            first = false;
            var active = current?.Shape == shape;
            if (active)
                ImGui.PushStyleColor(ImGuiCol.Button, On);
            if (ImGui.SmallButton(shape.ToString()))
            {
                actor.Snapshot();
                var strength = live ? pickStrength : current?.Strength ?? 1f;
                foreach (var s in sides)
                {
                    actor.Shapes[s] = new HandShapeState { Shape = shape, Strength = strength };
                    ClearFingerOffsets(actor, s);
                }
                if (live)
                    actor.BakePending = true;
            }
            if (active)
                ImGui.PopStyleColor();
        }

        ImGui.BeginDisabled(config.Mirror);
        if (ImGui.Checkbox("Both hands", ref config.ShapeBothHands))
            config.Save();
        ImGui.EndDisabled();
        if (live)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(120);
            var percent = pickStrength * 100f;
            if (ImGui.SliderFloat("Strength", ref percent, 0f, 100f, "%.0f%%"))
                pickStrength = percent / 100f;
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("How strongly the next shape you pick bends the fingers.");
        }
        else if (current != null)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(120);
            var strength = current.Strength * 100f;
            if (ImGui.SliderFloat("Strength", ref strength, 0f, 100f, "%.0f%%"))
                foreach (var s in sides)
                    if (actor.Shapes.TryGetValue(s, out var st))
                        st.Strength = strength / 100f;
            if (ImGui.IsItemActivated())
                actor.Snapshot();
            ImGui.SameLine();
            if (ImGui.SmallButton("Clear"))
            {
                actor.Snapshot();
                foreach (var s in sides)
                    actor.Shapes.Remove(s);
            }
        }
    }

    /// <summary>A new shape replaces the fingers, so earlier tweaks to them go.</summary>
    private static void ClearFingerOffsets(ActorPose actor, string side)
    {
        foreach (var f in HandShapes.Fingers)
        {
            foreach (var bone in new[] { $"j_{f}_a_{side}", $"j_{f}_b_{side}" })
            {
                actor.Offsets.Remove(bone);
                actor.Unclamped.Remove(bone);
            }
        }
    }

    private void DrawBoneList(ActorPose actor, SkeletonInfo info)
    {
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##filter", "Search bones", ref filter, 64);

        if (!ImGui.BeginChild("##bones", new Vector2(0, 0), true))
        {
            ImGui.EndChild();
            return;
        }

        if (filter.Length > 0)
        {
            for (var i = 0; i < info.Names.Length; i++)
            {
                var label = JointTable.Label(info.Names[i]);
                if (!label.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    && !info.Names[i].Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;
                BoneSelectable(actor, info, i);
            }
        }
        else
        {
            for (var i = 0; i < info.Names.Length; i++)
                if (info.Parents[i] < 0)
                    BoneNode(actor, info, i);
        }

        ImGui.EndChild();
    }

    private string BoneText(ActorPose actor, SkeletonInfo info, int i)
    {
        var name = info.Names[i];
        var label = JointTable.Label(name);
        var text = label == name ? name : $"{label}  ({name})";
        if (actor.Offsets.ContainsKey(name))
            text += "  *";
        return $"{text}##{i}";
    }

    private void BoneSelectable(ActorPose actor, SkeletonInfo info, int i)
    {
        if (ImGui.Selectable(BoneText(actor, info, i), state.SelectedBone == i))
            state.SelectedBone = i;
    }

    private void BoneNode(ActorPose actor, SkeletonInfo info, int i)
    {
        var flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (info.Children[i].Count == 0)
            flags |= ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen;
        if (state.SelectedBone == i)
            flags |= ImGuiTreeNodeFlags.Selected;
        // Keep the main chain open so the body is one click away.
        if (info.Limits[i] != null || info.Names[i] is "n_root" or "n_hara")
            ImGui.SetNextItemOpen(true, ImGuiCond.Once);

        var open = ImGui.TreeNodeEx(BoneText(actor, info, i), flags);
        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen())
            state.SelectedBone = i;

        if (info.Children[i].Count == 0 || !open)
            return;
        foreach (var c in info.Children[i])
            BoneNode(actor, info, c);
        ImGui.TreePop();
    }
}
