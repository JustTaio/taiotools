using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace LinerHonorific;

public sealed class ConfigWindow : Window
{
    private static readonly Vector4 Grey = new(0.6f, 0.6f, 0.6f, 1f);
    private static readonly Vector4 Good = new(0.5f, 0.9f, 0.5f, 1f);
    private static readonly Vector4 Bad = new(1f, 0.5f, 0.3f, 1f);

    private readonly Configuration config;
    private readonly TitleController controller;

    public ConfigWindow(Configuration config, TitleController controller)
        : base("Liner Honorific###LinerHonorificConfig", ImGuiWindowFlags.AlwaysAutoResize)
    {
        this.config = config;
        this.controller = controller;
    }

    public override void Draw()
    {
        var changed = false;

        changed |= ImGui.Checkbox("Show the Liner song as my title", ref config.Enabled);
        Hint("Toggle with /linertitle (or /linertitle on|off).");

        ImGui.Spacing();
        ImGui.SetNextItemWidth(280);
        changed |= ImGui.InputText("Template", ref config.Template, 128);
        Hint("Placeholders: {title} {artist} {album}. Put optional bits in [brackets],");
        Hint("e.g. \"♪ {title}[ - {artist}]\". Brackets vanish when empty, and artist");
        Hint("parts are dropped first if the title is over 32 characters.");

        ImGui.Spacing();
        var pos = config.IsPrefix ? 0 : 1;
        if (ImGui.RadioButton("Above name (prefix)", ref pos, 0)) changed = true;
        ImGui.SameLine();
        if (ImGui.RadioButton("Below name (suffix)", ref pos, 1)) changed = true;
        config.IsPrefix = pos == 0;

        changed |= ImGui.Checkbox("##useColor", ref config.UseColor);
        ImGui.SameLine();
        changed |= ImGui.ColorEdit3("Text colour", ref config.Color, ImGuiColorEditFlags.NoInputs);

        changed |= DrawGlow();

        ImGui.Separator();
        DrawStatus();

        if (ImGui.CollapsingHeader("Advanced"))
        {
            ImGui.SetNextItemWidth(380);
            changed |= ImGui.InputTextWithHint("Now-playing file", controller.NowPlaying.ResolvedPath, ref config.NowPlayingPath, 512);
            Hint("Leave empty to use $HOME/.local/state/liner-nowplaying.json via Z:\\.");
        }

        if (changed)
        {
            config.Save();
            controller.SettingsChanged();
        }
    }

    private bool DrawGlow()
    {
        var changed = false;
        var supporter = Supporter.IsSupporter;
        var gradient = config.GlowMode is GlowMode.TwoColour or GlowMode.Preset;

        string Label(GlowMode m) => m switch
        {
            GlowMode.None => "None",
            GlowMode.Solid => "Solid colour",
            GlowMode.TwoColour => "Two-colour gradient",
            _ => GradientPresets.Name(config.GradientPreset),
        };

        ImGui.SetNextItemWidth(200);
        if (ImGui.BeginCombo("Glow", Label(config.GlowMode)))
        {
            if (ImGui.Selectable("None", config.GlowMode == GlowMode.None))
            { config.GlowMode = GlowMode.None; changed = true; }
            if (ImGui.Selectable("Solid colour", config.GlowMode == GlowMode.Solid))
            { config.GlowMode = GlowMode.Solid; changed = true; }

            if (supporter)
            {
                ImGui.Separator();
                if (ImGui.Selectable("Two-colour gradient", config.GlowMode == GlowMode.TwoColour))
                { config.GlowMode = GlowMode.TwoColour; changed = true; }
                for (var i = 0; i < GradientPresets.Names.Length; i++)
                {
                    var selected = config.GlowMode == GlowMode.Preset && config.GradientPreset == i;
                    if (ImGui.Selectable($"{GradientPresets.Names[i]}##preset{i}", selected))
                    {
                        config.GlowMode = GlowMode.Preset;
                        config.GradientPreset = i;
                        changed = true;
                    }
                }
            }
            ImGui.EndCombo();
        }

        if (config.GlowMode is GlowMode.Solid or GlowMode.TwoColour)
        {
            ImGui.SameLine();
            changed |= ImGui.ColorEdit3("##glow1", ref config.Glow, ImGuiColorEditFlags.NoInputs);
        }
        if (config.GlowMode == GlowMode.TwoColour)
        {
            ImGui.SameLine();
            changed |= ImGui.ColorEdit3("##glow2", ref config.Glow2, ImGuiColorEditFlags.NoInputs);
        }

        if (gradient && supporter)
        {
            var anim = (int)config.GradientAnimation;
            if (ImGui.RadioButton("Wave", ref anim, (int)GradientAnimation.Wave)) changed = true;
            ImGui.SameLine();
            if (ImGui.RadioButton("Pulse", ref anim, (int)GradientAnimation.Pulse)) changed = true;
            ImGui.SameLine();
            if (ImGui.RadioButton("Static", ref anim, (int)GradientAnimation.Static)) changed = true;
            config.GradientAnimation = (GradientAnimation)anim;
        }

        if (gradient && !supporter)
            ImGui.TextColored(Bad, "Honorific's supporter features are off, so this shows as a solid glow.");
        if (!supporter)
            Hint("Gradients are Honorific supporter features (Honorific settings → Supporter Options).");

        return changed;
    }

    private void DrawStatus()
    {
        var np = controller.NowPlaying;
        var t = np.Last;

        if (t == null)
            ImGui.TextColored(Bad, $"Helper: no data ({np.Error ?? "not read yet"})");
        else if (!np.IsFresh)
            ImGui.TextColored(Bad, $"Helper: no data (last update {Ago(t.Updated)} ago, is liner-nowplaying running?)");
        else if (t.Status == "Closed")
            ImGui.TextColored(Good, "Helper: OK — Liner isn't open");
        else if (t.Title.Length == 0)
            ImGui.TextColored(Good, $"Helper: OK — {t.Status}");
        else
            ImGui.TextColored(Good, $"Helper: OK — {t.Status} \"{t.Title}\"{(t.Artist.Length > 0 ? $" by {t.Artist}" : "")}");

        if (!controller.Ipc.Available)
            ImGui.TextColored(Bad, "Honorific isn't loaded.");

        if (controller.CurrentTitle is { } title)
            ImGui.TextUnformatted($"Title now: 《{title}》");
        else if (t != null && np.IsFresh && t.Title.Length > 0)
            ImGui.TextColored(Grey, $"Would show: 《{TitleFormatter.Format(config.Template, t)}》");
        else
            ImGui.TextColored(Grey, "Title now: your normal Honorific title");
    }

    private static string Ago(long unix)
    {
        var s = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unix);
        return s < 120 ? $"{s}s" : s < 7200 ? $"{s / 60}m" : $"{s / 3600}h";
    }

    private static void Hint(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, Grey);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }
}
