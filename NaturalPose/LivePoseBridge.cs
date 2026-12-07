using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace NaturalPose;

/// <summary>
/// Talks to LivePose (Simple Heels' /heels livepose module), which poses you outside GPose and
/// shares the pose with others through a Simple Heels sync tag. Natural Pose's finished edits are
/// added to LivePose's pose for the current emote as ordinary per-bone changes, then the tag is
/// republished so synced players see them too.
/// </summary>
public sealed unsafe class LivePoseBridge
{
    private const string TagName = "LivePose_v2";
    private const int MaxUndo = 100;

    private readonly ICallGateSubscriber<(int, int)> apiVersion;
    private readonly ICallGateSubscriber<ushort, string> getPose;
    private readonly ICallGateSubscriber<ushort, string, bool> setPose;
    private readonly ICallGateSubscriber<int, string, string, object?> setTag;
    private readonly ICallGateSubscriber<int, string, object?> removeTag;

    private readonly List<string> undo = new();
    private readonly Stack<string> redo = new();
    private DateTime nextCheck = DateTime.MinValue;

    public bool Available { get; private set; }
    /// <summary>Why the last change didn't go through, if it didn't.</summary>
    public string? Problem { get; private set; }
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;

    /// <summary>A turn on a face/hair/tail skeleton bone. Face bones are kept per expression in LivePose.</summary>
    public readonly record struct PartialTurn(int Partial, string Bone, Quaternion Rotation, bool Face);

    public LivePoseBridge()
    {
        var pi = Plugin.PluginInterface;
        apiVersion = pi.GetIpcSubscriber<(int, int)>("LivePose.ApiVersion");
        getPose = pi.GetIpcSubscriber<ushort, string>("LivePose.GetPose");
        setPose = pi.GetIpcSubscriber<ushort, string, bool>("LivePose.SetPose");
        setTag = pi.GetIpcSubscriber<int, string, string, object?>("SimpleHeels.SetTag");
        removeTag = pi.GetIpcSubscriber<int, string, object?>("SimpleHeels.RemoveTag");
    }

    /// <summary>Checks about once a second whether LivePose is running.</summary>
    public void Poll()
    {
        if (DateTime.Now < nextCheck)
            return;
        nextCheck = DateTime.Now.AddSeconds(1);
        try
        {
            apiVersion.InvokeFunc();
            Available = true;
        }
        catch
        {
            Available = false;
        }
    }

    public void ForgetHistory()
    {
        undo.Clear();
        redo.Clear();
        Problem = null;
    }

    /// <summary>Adds rotation changes (in each bone's own frame) and a body move to the current emote's pose.</summary>
    public bool Bake(IReadOnlyDictionary<string, Quaternion> rotations, string? hipBone, Vector3 hipShift,
                     IReadOnlyList<PartialTurn>? partials = null)
        => Edit((root, pose) =>
        {
            if (hipBone != null && hipShift != Vector3.Zero)
                Stacks(pose, hipBone, 0).Add(Stack(hipShift, Quaternion.Identity));
            foreach (var (bone, rot) in rotations)
                Stacks(pose, bone, 0).Add(Stack(Vector3.Zero, rot));
            if (partials == null || partials.Count == 0)
                return;
            JsonArray? face = null;
            foreach (var turn in partials)
            {
                var target = turn.Face ? face ??= FacePose(root, pose) : pose;
                Stacks(target, turn.Bone, turn.Partial).Add(Stack(Vector3.Zero, turn.Rotation));
            }
        });

    public bool ResetBone(string bone) => Edit((_, pose) =>
    {
        for (var i = pose.Count - 1; i >= 0; i--)
            if (IsBone(pose[i], bone, 0))
                pose.RemoveAt(i);
    });

    /// <summary>Clears the pose for the emote you're doing now (other emotes keep theirs).</summary>
    public bool ResetCurrent() => Edit((_, pose) => pose.Clear());

    public void Undo()
    {
        if (undo.Count == 0 || Read() is not { } current)
            return;
        redo.Push(current);
        var previous = undo[^1];
        undo.RemoveAt(undo.Count - 1);
        Send(previous);
    }

    public void Redo()
    {
        if (redo.Count == 0 || Read() is not { } current)
            return;
        Remember(current);
        Send(redo.Pop());
    }

    private string? Read()
    {
        try
        {
            var json = getPose.InvokeFunc(0);
            if (!string.IsNullOrWhiteSpace(json))
                return json;
            Problem = "LivePose isn't posing you yet. Open it once with /heels livepose.";
        }
        catch (Exception e)
        {
            Problem = $"Couldn't read the LivePose pose: {e.Message}";
        }
        return null;
    }

    private void Remember(string json)
    {
        undo.Add(json);
        if (undo.Count > MaxUndo)
            undo.RemoveAt(0);
    }

    private bool Edit(Action<JsonObject, JsonArray> change)
    {
        if (Read() is not { } json)
            return false;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root)
            {
                Problem = "LivePose sent a pose this version doesn't understand.";
                return false;
            }
            change(root, CurrentPose(root));
            Remember(json);
            redo.Clear();
            Send(root.ToJsonString());
            return true;
        }
        catch (Exception e)
        {
            Plugin.Log.Error(e, "Natural Pose: changing the LivePose pose failed");
            Problem = $"Couldn't change the LivePose pose: {e.Message}";
            return false;
        }
    }

    private void Send(string json)
    {
        try
        {
            setPose.InvokeAction(0, json);
            Problem = null;
        }
        catch (Exception e)
        {
            Problem = $"Couldn't send the pose to LivePose: {e.Message}";
            return;
        }
        // LivePose applies a new pose on its next tick; share it once it has.
        Plugin.Framework.RunOnTick(Publish, delayTicks: 3);
    }

    /// <summary>Republishes the Simple Heels tag, which is how synced players get the pose.</summary>
    private void Publish()
    {
        try
        {
            var json = getPose.InvokeFunc(0);
            if (string.IsNullOrWhiteSpace(json))
                removeTag.InvokeAction(0, TagName);
            else
                setTag.InvokeAction(0, TagName, Compress(json));
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Natural Pose: couldn't update the Simple Heels sync tag");
        }
    }

    private static string Compress(string text)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionMode.Compress))
            gzip.Write(Encoding.UTF8.GetBytes(text));
        return Convert.ToBase64String(output.ToArray());
    }

    // --- LivePose's pose JSON ---

    /// <summary>The emote LivePose keys poses by: the base and upper-body animation timelines.</summary>
    private static (ushort Main, ushort Upper, ushort Face) ActiveTimelines()
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null)
            return (0, 0, 0);
        var chr = (Character*)player.Address;
        var seq = &chr->Timeline.TimelineSequencer;
        return ((ushort)seq->GetSlotTimeline(0), (ushort)seq->GetSlotTimeline(1), (ushort)seq->GetSlotTimeline(2));
    }

    /// <summary>LivePose keeps face bones per facial expression; this is the list for the current one.</summary>
    private static JsonArray FacePose(JsonObject root, JsonArray bodyPose)
    {
        if (root["CursedPose"] is JsonArray)
            return bodyPose;
        var face = ActiveTimelines().Face;
        if (root["FacePoses"] is not JsonArray faces)
            root["FacePoses"] = faces = new JsonArray();
        foreach (var entry in faces)
        {
            if (entry is not JsonObject e || Int(e["TimelineId"]) != face)
                continue;
            if (e["Pose"] is not JsonArray pose)
                e["Pose"] = pose = new JsonArray();
            return pose;
        }
        var created = new JsonArray();
        faces.Add(new JsonObject { ["TimelineId"] = face, ["SecondaryTimelineId"] = 0, ["Pose"] = created });
        return created;
    }

    private static int Int(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out var i) ? i : -1;

    private static JsonArray CurrentPose(JsonObject root)
    {
        // "Cursed mode" keeps one pose for everything instead of one per emote.
        if (root["CursedPose"] is JsonArray cursed)
            return cursed;

        var (main, upper, _) = ActiveTimelines();
        if (root["BodyPoses"] is not JsonArray bodies)
            root["BodyPoses"] = bodies = new JsonArray();
        foreach (var entry in bodies)
        {
            if (entry is not JsonObject e || Int(e["TimelineId"]) != main || Int(e["SecondaryTimelineId"]) != upper)
                continue;
            if (e["Pose"] is not JsonArray pose)
                e["Pose"] = pose = new JsonArray();
            return pose;
        }
        var created = new JsonArray();
        bodies.Add(new JsonObject { ["TimelineId"] = main, ["SecondaryTimelineId"] = upper, ["Pose"] = created });
        return created;
    }

    private static bool IsBone(JsonNode? entry, string bone, int partial)
    {
        if (entry?["BonePoseInfoId"] is not JsonObject id)
            return false;
        if ((string?)id["BoneName"] != bone || Int(id["Partial"]) != partial)
            return false;
        // The body skeleton's slot ("Character"), written as a number or a name.
        return id["Slot"] is JsonValue slot
               && ((slot.TryGetValue<int>(out var n) && n == 0) || (slot.TryGetValue<string>(out var s) && s == "Character"));
    }

    private static JsonArray Stacks(JsonArray pose, string bone, int partial)
    {
        foreach (var entry in pose)
        {
            if (!IsBone(entry, bone, partial))
                continue;
            if (entry!["Stacks"] is not JsonArray stacks)
                entry["Stacks"] = stacks = new JsonArray();
            return stacks;
        }
        var created = new JsonArray();
        pose.Add(new JsonObject
        {
            ["BonePoseInfoId"] = new JsonObject { ["BoneName"] = bone, ["Partial"] = partial, ["Slot"] = 0 },
            ["Stacks"] = created,
        });
        return created;
    }

    private static JsonObject Vec(Vector3 v) => new() { ["X"] = v.X, ["Y"] = v.Y, ["Z"] = v.Z };

    /// <summary>One change: move in model space, then turn in the bone's own frame; both carry on to the children.</summary>
    private static JsonObject Stack(Vector3 move, Quaternion turn) => new()
    {
        ["Transform"] = new JsonObject
        {
            ["Position"] = Vec(move),
            ["Rotation"] = new JsonObject { ["X"] = turn.X, ["Y"] = turn.Y, ["Z"] = turn.Z, ["W"] = turn.W },
            ["Scale"] = Vec(Vector3.Zero),
        },
        // TransformComponents.Position | Rotation
        ["Propogate"] = 3,
    };
}
