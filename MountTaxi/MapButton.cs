using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace MountTaxi;

internal sealed class MapButton : Window
{
    private readonly Taxi taxi;

    public MapButton(Taxi taxi)
        : base("##MountTaxiMapButton",
            ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove)
    {
        this.taxi = taxi;
        IsOpen = true;
        RespectCloseHotkey = false;
        PositionCondition = ImGuiCond.Always;
    }

    public override unsafe bool DrawConditions()
    {
        if (Plugin.ObjectTable.LocalPlayer == null || (!taxi.Active && Taxi.CurrentFlag() == null))
            return false;

        var addon = (AtkUnitBase*)Plugin.GameGui.GetAddonByName("AreaMap").Address;
        if (addon == null || !addon->IsVisible || addon->RootNode == null)
            return false;

        var scale = addon->Scale;
        var width = addon->RootNode->Width * scale;
        var viewport = ImGuiHelpers.MainViewport;
        var right = new Vector2(addon->X + width + 4f, addon->Y + 8f * scale);

        Position = right.X + 140f > viewport.Size.X
            ? viewport.Pos + new Vector2(addon->X - 150f, addon->Y + 8f * scale)
            : viewport.Pos + right;
        return true;
    }

    public override void Draw()
    {
        if (taxi.Active)
        {
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Stop, "Stop taxi"))
                taxi.Stop("Ride cancelled.");
        }
        else if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Taxi, "Taxi to flag"))
        {
            taxi.Start(auto: false);
        }
    }
}
