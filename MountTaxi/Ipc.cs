using System;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin.Ipc;

namespace MountTaxi;

internal sealed class Ipc
{
    private readonly ICallGateSubscriber<uint, byte, bool> lsTeleport;
    private readonly ICallGateSubscriber<uint, bool> lsAethernetById;
    private readonly ICallGateSubscriber<string, bool> lsAethernetByName;
    private readonly ICallGateSubscriber<bool> lsIsBusy;
    private readonly ICallGateSubscriber<object> lsAbort;

    private readonly ICallGateSubscriber<bool> navIsReady;
    private readonly ICallGateSubscriber<float> navBuildProgress;
    private readonly ICallGateSubscriber<bool> navPathfindInProgress;
    private readonly ICallGateSubscriber<object> navPathfindCancelAll;
    private readonly ICallGateSubscriber<Vector3, bool, float, Vector3?> navPointOnFloor;
    private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> navNearestPoint;
    private readonly ICallGateSubscriber<Vector3, bool, float, bool> navMoveCloseTo;
    private readonly ICallGateSubscriber<bool> navSimplePathfindInProgress;
    private readonly ICallGateSubscriber<bool> navPathIsRunning;
    private readonly ICallGateSubscriber<object> navPathStop;

    public Ipc()
    {
        var pi = Plugin.PluginInterface;
        lsTeleport = pi.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport");
        lsAethernetById = pi.GetIpcSubscriber<uint, bool>("Lifestream.AethernetTeleportById");
        lsAethernetByName = pi.GetIpcSubscriber<string, bool>("Lifestream.AethernetTeleport");
        lsIsBusy = pi.GetIpcSubscriber<bool>("Lifestream.IsBusy");
        lsAbort = pi.GetIpcSubscriber<object>("Lifestream.Abort");

        navIsReady = pi.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
        navBuildProgress = pi.GetIpcSubscriber<float>("vnavmesh.Nav.BuildProgress");
        navPathfindInProgress = pi.GetIpcSubscriber<bool>("vnavmesh.Nav.PathfindInProgress");
        navPathfindCancelAll = pi.GetIpcSubscriber<object>("vnavmesh.Nav.PathfindCancelAll");
        navPointOnFloor = pi.GetIpcSubscriber<Vector3, bool, float, Vector3?>("vnavmesh.Query.Mesh.PointOnFloor");
        navNearestPoint = pi.GetIpcSubscriber<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPoint");
        navMoveCloseTo = pi.GetIpcSubscriber<Vector3, bool, float, bool>("vnavmesh.SimpleMove.PathfindAndMoveCloseTo");
        navSimplePathfindInProgress = pi.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress");
        navPathIsRunning = pi.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
        navPathStop = pi.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
    }

    public static bool LifestreamLoaded => IsLoaded("Lifestream");
    public static bool NavmeshLoaded => IsLoaded("vnavmesh");

    private static bool IsLoaded(string internalName) =>
        Plugin.PluginInterface.InstalledPlugins.Any(p => p.InternalName == internalName && p.IsLoaded);

    // Lifestream

    public bool Teleport(uint aetheryteId) => Try(() => lsTeleport.InvokeFunc(aetheryteId, 0));

    public bool AethernetTeleport(uint aetheryteId, string name) =>
        Try(() => lsAethernetById.InvokeFunc(aetheryteId)) ||
        (name.Length > 0 && Try(() => lsAethernetByName.InvokeFunc(name)));

    public bool LifestreamBusy => Try(() => lsIsBusy.InvokeFunc());

    public void LifestreamAbort() => Try(() => { lsAbort.InvokeAction(); return true; });

    // vnavmesh

    public bool NavReady => Try(() => navIsReady.InvokeFunc());

    // 0..1 while the mesh builds, negative when nothing is building.
    public float NavBuildProgress => Try(() => navBuildProgress.InvokeFunc(), -1f);

    public bool PathfindInProgress =>
        Try(() => navPathfindInProgress.InvokeFunc()) || Try(() => navSimplePathfindInProgress.InvokeFunc());

    public bool PathRunning => Try(() => navPathIsRunning.InvokeFunc());

    public Vector3? PointOnFloor(Vector3 p, bool allowUnlandable, float halfExtentXZ) =>
        Try(() => navPointOnFloor.InvokeFunc(p, allowUnlandable, halfExtentXZ), null);

    public Vector3? NearestPoint(Vector3 p, float halfExtentXZ, float halfExtentY) =>
        Try(() => navNearestPoint.InvokeFunc(p, halfExtentXZ, halfExtentY), null);

    public bool MoveCloseTo(Vector3 destination, bool fly, float range) =>
        Try(() => navMoveCloseTo.InvokeFunc(destination, fly, range));

    public void StopMoving()
    {
        Try(() => { navPathStop.InvokeAction(); return true; });
        Try(() => { navPathfindCancelAll.InvokeAction(); return true; });
    }

    private static T Try<T>(Func<T> call, T fallback = default!)
    {
        try
        {
            return call();
        }
        catch (Exception e)
        {
            Plugin.Log.Debug($"IPC call failed: {e.Message}");
            return fallback;
        }
    }
}
