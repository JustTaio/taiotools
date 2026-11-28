using System;
using Dalamud.Configuration;

namespace NaturalPose;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public bool LimitsEnabled = true;
    public bool OpenOnGpose = true;
    public bool ShowOverlay = true;
    public bool ShowAllBonesInOverlay;
    public bool DragHandles = true;
    public bool ShapeBothHands;
    public bool GizmoLocal = true;
    /// <summary>Extra degrees added to every limit, for stylised poses.</summary>
    public float Leeway;
    public float DotSize = 5f;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
