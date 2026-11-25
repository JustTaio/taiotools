using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;

namespace MountTaxi;

internal readonly record struct Flag(uint TerritoryId, uint MapId, float X, float Z)
{
    public Vector2 Position => new(X, Z);
}

internal sealed class Taxi : IDisposable
{
    private enum Stage { Idle, Teleporting, Aethernet, WaitNavmesh, Mounting, WaitPassengers, Moving, Landing }

    private const float ArriveDistance = 3f;
    private const float PathEndTolerance = 6f;
    private const long StuckWindowMs = 5000;
    private const long PassengerWaitMs = 30000;

    private const uint HousingWardUse = 13;
    private const uint HousingInteriorUse = 14;

    private readonly Configuration config;
    private readonly Ipc ipc;
    private readonly IDtrBarEntry dtr;
    private readonly HashSet<string> warnedOnce = new();
    private static Configuration? sharedConfig;

    private Stage stage = Stage.Idle;
    private long stageStart;
    private Flag rideFlag;
    private Route? route;
    private Vector3 destination;
    private uint? rideMount;

    private bool sawZoning;
    private long zoningEnded;

    private int mountAttempts;
    private long lastMountAttempt;

    private bool fly;
    private bool forceGround;
    private bool sawFlight;
    private bool moveRequested;
    private int moveRetries;
    private long lastProgressCheck;
    private Vector3 lastProgressPos;
    private bool navmeshWaitAnnounced;

    private long lastDismountAttempt;

    private bool initialised;
    private Flag? lastSeenFlag;

    public Taxi(Configuration config, Ipc ipc)
    {
        this.config = config;
        this.ipc = ipc;
        sharedConfig = config;
        dtr = Plugin.DtrBar.Get("MountTaxi");
        dtr.OnClick = _ =>
        {
            if (Active)
                Stop("Ride cancelled.");
            else
                Start(auto: false);
        };
        dtr.Tooltip = "Mount Taxi: click to ride to your flag, or to stop a ride.";
        UpdateDtr();
        Plugin.Framework.Update += OnUpdate;
    }

    public bool Active => stage != Stage.Idle;

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        if (Active)
            Stop(null);
        dtr.Remove();
    }

    public static void Notify(string message)
    {
        if (sharedConfig?.Quiet == true)
            return;
        Plugin.Chat.Print(message, "MountTaxi");
    }

    public static void Error(string message) => Plugin.Chat.PrintError(message, "MountTaxi");

    private void Say(string message)
    {
        if (!config.Quiet)
            Plugin.Chat.Print(message, "MountTaxi");
    }

    private void WarnOnce(string key, string message)
    {
        if (warnedOnce.Add(key))
            Plugin.Chat.Print(message, "MountTaxi");
    }

    public static unsafe Flag? CurrentFlag()
    {
        var agent = AgentMap.Instance();
        if (agent == null || agent->FlagMarkerCount == 0)
            return null;
        var f = agent->FlagMapMarkers[0];
        return new Flag(f.TerritoryId, f.MapId, f.XFloat, f.YFloat);
    }

    private void WatchFlag()
    {
        if (Plugin.ObjectTable.LocalPlayer == null)
        {
            initialised = false;
            return;
        }

        var flag = CurrentFlag();
        if (!initialised)
        {
            // Don't react to a flag that was already there when we loaded or logged in.
            initialised = true;
            lastSeenFlag = flag;
            return;
        }

        if (flag == lastSeenFlag)
            return;
        lastSeenFlag = flag;

        if (Active)
        {
            if (flag == null)
            {
                Stop("Flag cleared, ride cancelled.");
            }
            else if (flag.Value != rideFlag)
            {
                if (config.AutoStart)
                {
                    StopQuietly();
                    Say("Flag moved, re-routing.");
                    Start(auto: true);
                }
                else
                {
                    Stop("Flag moved, ride cancelled.");
                }
            }
            return;
        }

        if (flag != null && config.AutoStart)
            Start(auto: true);
    }

    public void Start(bool auto)
    {
        if (Active)
            StopQuietly();

        if (!Ipc.LifestreamLoaded || !Ipc.NavmeshLoaded)
        {
            var missing = string.Join(" and ", new[] { Ipc.LifestreamLoaded ? null : "Lifestream", Ipc.NavmeshLoaded ? null : "vnavmesh" }.Where(n => n != null));
            Error($"Mount Taxi needs {missing} installed and enabled.");
            return;
        }

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null)
            return;

        if (CurrentFlag() is not { } flag)
        {
            Error("Place a flag on the map first.");
            return;
        }

        if (RefusalReason(player.IsDead) is { } reason)
        {
            Error(reason);
            return;
        }

        var territories = Plugin.DataManager.GetExcelSheet<TerritoryType>();
        if (territories.GetRowOrDefault(flag.TerritoryId) is { } flagZone && flagZone.TerritoryIntendedUse.RowId == HousingWardUse)
        {
            Error("Flags in residential wards aren't supported yet.");
            return;
        }

        var here = Plugin.ClientState.TerritoryType;
        var playerXZ = new Vector2(player.Position.X, player.Position.Z);
        var nearest = Aetherytes.Nearest(flag.TerritoryId, flag.Position);

        Route? chosen;
        if (here == flag.TerritoryId && (nearest == null || Vector2.Distance(playerXZ, flag.Position) <= nearest.DistanceToFlag))
        {
            chosen = null;
        }
        else if (nearest == null)
        {
            Error($"No unlocked aetheryte serves {ZoneName(flag.TerritoryId)}.");
            return;
        }
        else
        {
            chosen = nearest;
        }

        rideFlag = flag;
        lastSeenFlag = flag;
        route = chosen;
        rideMount = null;
        forceGround = false;
        moveRetries = 0;
        navmeshWaitAnnounced = false;

        Plugin.Log.Info($"Ride to {ZoneName(flag.TerritoryId)} ({flag.X:F0}, {flag.Z:F0}), auto={auto}, route={chosen?.Teleport.Name ?? "none"}{(chosen?.Shard != null ? $" -> {chosen.Shard.Name}" : "")}");

        if (chosen != null)
            Enter(Stage.Teleporting);
        else
            Enter(Stage.WaitNavmesh);
    }

    public void Stop(string? message)
    {
        StopQuietly();
        if (message != null)
            Say(message);
    }

    private void StopQuietly()
    {
        if (stage is Stage.Teleporting or Stage.Aethernet)
            ipc.LifestreamAbort();
        ipc.StopMoving();
        stage = Stage.Idle;
        UpdateDtr();
    }

    private void Fail(string message)
    {
        StopQuietly();
        Error(message);
    }

    private static string? RefusalReason(bool dead)
    {
        var c = Plugin.Condition;
        if (Plugin.ClientState.IsPvP)
            return "Mount Taxi doesn't work in PvP.";
        if (c[ConditionFlag.BoundByDuty] || c[ConditionFlag.BoundByDuty56] || c[ConditionFlag.BoundByDuty95])
            return "Mount Taxi doesn't work in duties.";
        var here = Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(Plugin.ClientState.TerritoryType);
        if (here?.TerritoryIntendedUse.RowId == HousingInteriorUse)
            return "Leave the house first.";
        if (dead)
            return "You can't take a taxi while knocked out.";
        if (c[ConditionFlag.InCombat])
            return "You're in combat.";
        if (c[ConditionFlag.Crafting] || c[ConditionFlag.ExecutingCraftingAction] || c[ConditionFlag.PreparingToCraft])
            return "Finish crafting first.";
        if (c[ConditionFlag.Gathering] || c[ConditionFlag.ExecutingGatheringAction])
            return "Finish gathering first.";
        if (c[ConditionFlag.BetweenAreas] || c[ConditionFlag.BetweenAreas51] || c[ConditionFlag.OccupiedInCutSceneEvent] ||
            c[ConditionFlag.WatchingCutscene] || c[ConditionFlag.OccupiedInQuestEvent] || c[ConditionFlag.OccupiedInEvent])
            return "You're busy right now.";
        return null;
    }

    private void Enter(Stage next)
    {
        stage = next;
        stageStart = Now;

        switch (next)
        {
            case Stage.Teleporting:
                sawZoning = false;
                Say($"Teleporting to {route!.Teleport.Name}.");
                if (!ipc.Teleport(route.Teleport.Id))
                    Fail($"Couldn't teleport to {route.Teleport.Name}.");
                break;

            case Stage.Aethernet:
                sawZoning = false;
                Say($"Taking the aethernet to {route!.Shard!.Name}.");
                if (!ipc.AethernetTeleport(route.Shard.Id, route.Shard.Name))
                    Fail($"Couldn't take the aethernet to {route.Shard.Name}.");
                break;

            case Stage.Mounting:
                mountAttempts = 0;
                lastMountAttempt = 0;
                rideMount = PickMount();
                break;

            case Stage.WaitPassengers:
                Say("Waiting for passengers (up to 30 seconds).");
                break;

            case Stage.Moving:
                StartMoving();
                break;

            case Stage.Landing:
                lastDismountAttempt = 0;
                break;
        }
        UpdateDtr();
    }

    private void OnUpdate(IFramework framework)
    {
        WatchFlag();
        if (!Active)
            return;

        if (Plugin.Condition[ConditionFlag.InCombat])
        {
            Fail("Entered combat, ride cancelled.");
            return;
        }

        switch (stage)
        {
            case Stage.Teleporting:
                if (ZoningDone(15000, "The teleport didn't happen."))
                    Enter(route!.Shard != null ? Stage.Aethernet : Stage.WaitNavmesh);
                break;
            case Stage.Aethernet:
                if (ZoningDone(45000, "The aethernet hop didn't happen."))
                    Enter(Stage.WaitNavmesh);
                break;
            case Stage.WaitNavmesh:
                UpdateWaitNavmesh();
                break;
            case Stage.Mounting:
                UpdateMounting();
                break;
            case Stage.WaitPassengers:
                UpdatePassengers();
                break;
            case Stage.Moving:
                UpdateMoving();
                break;
            case Stage.Landing:
                UpdateLanding();
                break;
        }

        if (Active && stage is Stage.Moving or Stage.WaitNavmesh)
            UpdateDtr();
    }

    private bool ZoningDone(long timeoutMs, string timeoutMessage)
    {
        var c = Plugin.Condition;
        var zoning = c[ConditionFlag.BetweenAreas] || c[ConditionFlag.BetweenAreas51];
        if (zoning)
        {
            sawZoning = true;
            zoningEnded = 0;
            return false;
        }

        if (!sawZoning)
        {
            // Lifestream may still be walking to the shard; only time out once it's idle.
            if (Now - stageStart > timeoutMs && !ipc.LifestreamBusy && !c[ConditionFlag.Casting])
                Fail(timeoutMessage);
            return false;
        }

        if (Plugin.ObjectTable.LocalPlayer == null || ipc.LifestreamBusy)
            return false;
        if (zoningEnded == 0)
            zoningEnded = Now;
        return Now - zoningEnded > 1000;
    }

    private void UpdateWaitNavmesh()
    {
        if (!ipc.NavReady)
        {
            if (!navmeshWaitAnnounced)
            {
                navmeshWaitAnnounced = true;
                var progress = ipc.NavBuildProgress;
                Say(progress >= 0 ? $"Waiting for navmesh ({progress * 100:F0}%)." : "Waiting for navmesh.");
            }
            return;
        }

        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null)
            return;

        var target = new Vector3(rideFlag.X, 1024f, rideFlag.Z);
        var ground = ipc.PointOnFloor(target, false, 5f)
                     ?? ipc.PointOnFloor(target, true, 10f)
                     ?? ipc.NearestPoint(new Vector3(rideFlag.X, player.Position.Y, rideFlag.Z), 10f, 1024f);
        if (ground == null)
        {
            Fail("Couldn't find any ground near the flag.");
            return;
        }
        destination = ground.Value;

        var zone = Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(Plugin.ClientState.TerritoryType);
        var canMount = zone?.Mount ?? false;
        var distance = HorizontalDistance(player.Position, destination);

        if (distance <= ArriveDistance)
        {
            Say("You're already at the flag.");
            StopQuietly();
            return;
        }

        if (Plugin.Condition[ConditionFlag.Mounted] || !canMount || distance < config.WalkDistance)
            Enter(Stage.Moving);
        else
            Enter(Stage.Mounting);
    }

    private uint? PickMount()
    {
        switch (config.Mount)
        {
            case MountChoice.Specific:
                if (config.SpecificMountId != 0 && Mounts.IsUnlocked(config.SpecificMountId))
                    return config.SpecificMountId;
                WarnOnce("specific", "Your chosen mount isn't set or isn't unlocked; using Mount Roulette.");
                return null;
            case MountChoice.RandomTwoSeater:
            case MountChoice.RandomFourSeater:
                var four = config.Mount == MountChoice.RandomFourSeater;
                if (Mounts.RandomBySeats(four) is { } pick)
                    return pick.Id;
                WarnOnce(four ? "four" : "two", $"You don't own any {(four ? "4-seat" : "2-seat")} mounts; using Mount Roulette.");
                return null;
            default:
                return null;
        }
    }

    private void UpdateMounting()
    {
        var c = Plugin.Condition;
        if (c[ConditionFlag.Mounted])
        {
            if (config.WaitForPassengers && Plugin.PartyList.Length > 1 && CurrentSeats() > 1)
                Enter(Stage.WaitPassengers);
            else
                Enter(Stage.Moving);
            return;
        }

        if (c[ConditionFlag.Casting] || c[ConditionFlag.Jumping] || Now - lastMountAttempt < 2500)
            return;

        if (mountAttempts >= 4)
        {
            Fail("Couldn't summon a mount.");
            return;
        }

        if (mountAttempts == 0)
            Say(rideMount is { } id ? $"Mounting {Mounts.Get(id)?.Name ?? "mount"}." : "Mounting (Mount Roulette).");

        mountAttempts++;
        lastMountAttempt = Now;
        Mounts.Summon(rideMount);
    }

    private unsafe int CurrentSeats()
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null)
            return 1;
        var character = (Character*)player.Address;
        return Mounts.SeatsOf(character->Mount.MountId);
    }

    private unsafe int PassengerCount()
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null)
            return 0;
        var character = (Character*)player.Address;
        var self = player.EntityId;
        var count = 0;
        foreach (var id in character->Mount.MountedEntityIds)
        {
            if (id != 0 && id != 0xE0000000 && id != self)
                count++;
        }
        return count;
    }

    private void UpdatePassengers()
    {
        if (!Plugin.Condition[ConditionFlag.Mounted])
        {
            Fail("You got off the mount, ride cancelled.");
            return;
        }

        var wanted = Math.Min(CurrentSeats() - 1, Plugin.PartyList.Length - 1);
        var have = PassengerCount();
        if (have >= wanted)
        {
            Say(have == 1 ? "Passenger aboard." : $"{have} passengers aboard.");
            Enter(Stage.Moving);
        }
        else if (Now - stageStart > PassengerWaitMs)
        {
            Say(have == 0 ? "No passengers boarded; leaving anyway." : $"Leaving with {have} of {wanted} passengers.");
            Enter(Stage.Moving);
        }
    }

    private unsafe bool CanFlyHere()
    {
        var zone = Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(Plugin.ClientState.TerritoryType);
        if (zone == null || zone.Value.AetherCurrentCompFlgSet.RowId == 0)
            return false;
        var ps = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
        return ps != null && ps->IsAetherCurrentZoneComplete(zone.Value.AetherCurrentCompFlgSet.RowId);
    }

    private void StartMoving()
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        var mounted = Plugin.Condition[ConditionFlag.Mounted];
        fly = mounted && !forceGround && CanFlyHere();
        sawFlight = Plugin.Condition[ConditionFlag.InFlight];
        moveRequested = false;
        lastProgressCheck = Now;
        lastProgressPos = player?.Position ?? Vector3.Zero;

        if (moveRetries == 0 && player != null)
        {
            var distance = HorizontalDistance(player.Position, destination);
            var how = fly ? "Flying" : mounted ? "Riding" : "Walking";
            Say($"{how} to the flag ({distance:F0}y).");
        }
        RequestMove();
    }

    private void RequestMove()
    {
        // False while an earlier pathfind is still queued; UpdateMoving retries.
        moveRequested = ipc.MoveCloseTo(destination, fly, 1.5f);
        if (moveRequested)
        {
            lastProgressCheck = Now;
            stageStart = Now;
        }
    }

    private void UpdateMoving()
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null)
            return;

        if (!moveRequested)
        {
            if (Now - stageStart > 5000)
                Fail("vnavmesh wouldn't start a path.");
            else
                RequestMove();
            return;
        }

        if (Plugin.Condition[ConditionFlag.InFlight])
            sawFlight = true;

        var distance = HorizontalDistance(player.Position, destination);
        if (distance <= ArriveDistance)
        {
            Arrive();
            return;
        }

        var running = ipc.PathRunning;
        var pathfinding = ipc.PathfindInProgress;

        if (pathfinding)
        {
            lastProgressCheck = Now;
            lastProgressPos = player.Position;
            return;
        }

        if (!running)
        {
            // Give vnavmesh a moment to hand the path over before reading "not running" as "done".
            if (Now - stageStart < 1500)
                return;
            if (distance <= PathEndTolerance)
                Arrive();
            else
                OnStuck(distance);
            return;
        }

        if (Now - lastProgressCheck >= StuckWindowMs)
        {
            if (Vector3.Distance(player.Position, lastProgressPos) < 1f)
            {
                OnStuck(distance);
                return;
            }
            lastProgressCheck = Now;
            lastProgressPos = player.Position;
        }
    }

    private void OnStuck(float distance)
    {
        ipc.StopMoving();
        if (moveRetries == 0)
        {
            moveRetries++;
            // A fly path that never got airborne usually means flying isn't available here.
            if (fly && !sawFlight)
                forceGround = true;
            Plugin.Log.Info($"Path stalled {distance:F0}y from the flag, retrying (ground={forceGround}).");
            Enter(Stage.Moving);
            return;
        }
        Fail($"Got stuck {distance:F0}y from the flag, ride cancelled.");
    }

    private void Arrive()
    {
        ipc.StopMoving();
        if (Plugin.Condition[ConditionFlag.Mounted] && config.DismountOnArrival)
        {
            Enter(Stage.Landing);
            return;
        }
        Say("Arrived at the flag.");
        StopQuietly();
    }

    private void UpdateLanding()
    {
        if (!Plugin.Condition[ConditionFlag.Mounted])
        {
            Say("Arrived at the flag.");
            StopQuietly();
            return;
        }

        if (Now - stageStart > 10000)
        {
            Say("Arrived at the flag (couldn't dismount here).");
            StopQuietly();
            return;
        }

        if (Now - lastDismountAttempt >= 1000)
        {
            lastDismountAttempt = Now;
            Mounts.Dismount();
        }
    }

    private void UpdateDtr()
    {
        string text = stage switch
        {
            Stage.Idle => "Taxi: idle",
            Stage.Teleporting => "Taxi: teleporting",
            Stage.Aethernet => "Taxi: aethernet",
            Stage.WaitNavmesh => ipc.NavBuildProgress is var p and >= 0 ? $"Taxi: navmesh {p * 100:F0}%" : "Taxi: navmesh",
            Stage.Mounting => "Taxi: mounting",
            Stage.WaitPassengers => "Taxi: boarding",
            Stage.Moving => MovingText(),
            Stage.Landing => "Taxi: landing",
            _ => "Taxi",
        };
        if (dtr.Text?.TextValue != text)
            dtr.Text = text;
    }

    private string MovingText()
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        var how = fly ? "flying" : Plugin.Condition[ConditionFlag.Mounted] ? "riding" : "walking";
        return player == null ? $"Taxi: {how}" : $"Taxi: {how} {HorizontalDistance(player.Position, destination):F0}y";
    }

    private static long Now => Environment.TickCount64;

    private static float HorizontalDistance(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    private static string ZoneName(uint territoryId) =>
        Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territoryId)?.PlaceName.ValueNullable?.Name.ExtractText() is { Length: > 0 } name
            ? name
            : $"zone {territoryId}";
}
