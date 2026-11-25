using System;
using System.Numerics;
using Dalamud.Configuration;

namespace LinerHonorific;

public enum GlowMode
{
    None,
    Solid,
    TwoColour,
    Preset,
}

// Same order and values as Honorific's GradientAnimationStyle.
public enum GradientAnimation
{
    Pulse = 0,
    Wave = 1,
    Static = 2,
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 2;

    public bool Enabled = true;

    // Placeholders {title} {artist} {album}. [Bracketed] text is dropped when a placeholder in it is empty,
    // and dropped first (artist, then album) when the title is too long.
    public string Template = "♪ {title}";

    public bool IsPrefix = true;

    public bool UseColor = false;
    public Vector3 Color = new(1f, 1f, 1f);

    public GlowMode GlowMode = GlowMode.None;
    public Vector3 Glow = new(0.4f, 0.6f, 1f);
    public Vector3 Glow2 = new(1f, 0.4f, 0.8f);
    public int GradientPreset = 0;
    public GradientAnimation GradientAnimation = GradientAnimation.Wave;

    // As seen from Wine. Empty = work it out from $HOME.
    public string NowPlayingPath = "";

    // v1 only: replaced by GlowMode.
    public bool UseGlow = false;

    public void Migrate()
    {
        if (Version < 2)
        {
            GlowMode = UseGlow ? GlowMode.Solid : GlowMode.None;
            Version = 2;
            Save();
        }
    }

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
