using System;
using Dalamud.Configuration;

namespace MountTaxi;

public enum MountChoice
{
    Roulette,
    Specific,
    RandomTwoSeater,
    RandomFourSeater,
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public bool AutoStart = false;

    public MountChoice Mount = MountChoice.Roulette;

    public uint SpecificMountId = 0;

    public bool DismountOnArrival = true;

    public bool WaitForPassengers = false;

    // yalms
    public float WalkDistance = 30f;

    public bool Quiet = false;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
