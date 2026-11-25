using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace MountTaxi;

public sealed class ConfigWindow : Window
{
    private static readonly (MountChoice Choice, string Label)[] Choices =
    [
        (MountChoice.Roulette, "Mount Roulette"),
        (MountChoice.Specific, "A specific mount"),
        (MountChoice.RandomTwoSeater, "Random 2-seater"),
        (MountChoice.RandomFourSeater, "Random 4-seater (or bigger)"),
    ];

    private readonly Configuration config;
    private string mountFilter = "";

    public ConfigWindow(Configuration config)
        : base("Mount Taxi###MountTaxiConfig", ImGuiWindowFlags.AlwaysAutoResize)
    {
        this.config = config;
    }

    public override void Draw()
    {
        var changed = false;

        ImGui.TextUnformatted("Use /taxi, the button beside the map, or the server info bar entry.");
        ImGui.Spacing();

        changed |= ImGui.Checkbox("Start automatically when a flag is placed", ref config.AutoStart);
        Hint("Off: rides only start when you ask. Moving the flag mid-ride re-routes when this is on.");

        ImGui.Separator();

        var current = Array.FindIndex(Choices, c => c.Choice == config.Mount);
        ImGui.SetNextItemWidth(260);
        if (ImGui.BeginCombo("Mount", Choices[Math.Max(current, 0)].Label))
        {
            foreach (var (choice, label) in Choices)
            {
                if (ImGui.Selectable(label, choice == config.Mount))
                {
                    config.Mount = choice;
                    changed = true;
                }
            }
            ImGui.EndCombo();
        }

        if (config.Mount == MountChoice.Specific)
            changed |= DrawMountPicker();
        else if (config.Mount is MountChoice.RandomTwoSeater or MountChoice.RandomFourSeater)
            DrawPoolSummary(config.Mount == MountChoice.RandomFourSeater);

        changed |= ImGui.Checkbox("Wait for passengers", ref config.WaitForPassengers);
        Hint("On a multi-seat mount in a party: wait until the seats fill, up to 30 seconds.");

        var walk = config.WalkDistance;
        ImGui.SetNextItemWidth(220);
        if (ImGui.SliderFloat("Walk instead of mounting under", ref walk, 0f, 100f, "%.0f yalms"))
        {
            config.WalkDistance = walk;
            changed = true;
        }

        ImGui.Separator();

        changed |= ImGui.Checkbox("Dismount on arrival", ref config.DismountOnArrival);
        changed |= ImGui.Checkbox("Quiet mode", ref config.Quiet);
        Hint("Only show errors in chat, not each step of the ride.");

        if (!Ipc.LifestreamLoaded || !Ipc.NavmeshLoaded)
        {
            ImGui.Spacing();
            if (!Ipc.LifestreamLoaded)
                ImGui.TextColored(new Vector4(1f, 0.5f, 0.3f, 1f), "Lifestream isn't installed or enabled.");
            if (!Ipc.NavmeshLoaded)
                ImGui.TextColored(new Vector4(1f, 0.5f, 0.3f, 1f), "vnavmesh isn't installed or enabled.");
        }

        if (changed)
            config.Save();
    }

    private bool DrawMountPicker()
    {
        var changed = false;
        var selected = Mounts.Get(config.SpecificMountId);
        ImGui.SetNextItemWidth(260);
        if (ImGui.BeginCombo("Which mount", selected?.Name ?? "Choose..."))
        {
            ImGui.SetNextItemWidth(240);
            ImGui.InputTextWithHint("##filter", "Search", ref mountFilter, 64);

            var owned = Mounts.Owned
                .Where(m => mountFilter.Length == 0 || m.Name.Contains(mountFilter, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (owned.Count == 0)
                ImGui.TextDisabled(Plugin.ObjectTable.LocalPlayer == null ? "Log in to see your mounts." : "No matching mounts.");

            foreach (var m in owned)
            {
                var label = m.Seats > 1 ? $"{m.Name} ({m.Seats} seats)##{m.Id}" : $"{m.Name}##{m.Id}";
                if (ImGui.Selectable(label, m.Id == config.SpecificMountId))
                {
                    config.SpecificMountId = m.Id;
                    changed = true;
                }
            }
            ImGui.EndCombo();
        }
        return changed;
    }

    private static void DrawPoolSummary(bool fourOrMore)
    {
        if (Plugin.ObjectTable.LocalPlayer == null)
            return;
        var count = Mounts.Owned.Count(m => fourOrMore ? m.Seats >= 4 : m.Seats == 2);
        Hint(count == 0
            ? "You don't own any yet; Mount Roulette will be used."
            : $"Picks from the {count} you own, a new one each ride.");
    }

    private static void Hint(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.6f, 0.6f, 0.6f, 1f));
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }
}
