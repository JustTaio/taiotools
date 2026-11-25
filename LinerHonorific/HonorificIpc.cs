using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;

namespace LinerHonorific;

// IPC titles take priority over the configured one and are in memory only: Honorific drops them
// on logout, zoning and reload.
public sealed class HonorificIpc : IDisposable
{
    private const int LocalPlayerIndex = 0;

    private readonly ICallGateSubscriber<int, string, object> setTitle;
    private readonly ICallGateSubscriber<int, object> clearTitle;
    private readonly ICallGateSubscriber<object> ready;
    private readonly ICallGateSubscriber<object> disposing;

    public event Action? TitlesLost;

    public bool Available { get; private set; } = true;

    public HonorificIpc()
    {
        var pi = Plugin.PluginInterface;
        setTitle = pi.GetIpcSubscriber<int, string, object>("Honorific.SetCharacterTitle");
        clearTitle = pi.GetIpcSubscriber<int, object>("Honorific.ClearCharacterTitle");
        ready = pi.GetIpcSubscriber<object>("Honorific.Ready");
        disposing = pi.GetIpcSubscriber<object>("Honorific.Disposing");
        ready.Subscribe(OnTitlesLost);
        disposing.Subscribe(OnTitlesLost);
    }

    private void OnTitlesLost() => TitlesLost?.Invoke();

    // Framework thread only: Honorific reads the object table.
    public bool SetLocalTitle(string json) => Try(() => setTitle.InvokeAction(LocalPlayerIndex, json));

    public bool ClearLocalTitle() => Try(() => clearTitle.InvokeAction(LocalPlayerIndex));

    private bool Try(Action call)
    {
        try
        {
            call();
            Available = true;
            return true;
        }
        catch (IpcNotReadyError)
        {
            Available = false;
            return false;
        }
    }

    // Honorific's TitleData via Newtonsoft: colours as {"X","Y","Z"} in 0..1. GradientColourSet is a preset
    // index, or -1 for a two-colour gradient between Glow and Color3.
    public static string BuildTitleJson(string title, Configuration config, bool supporter)
    {
        var mode = config.GlowMode;
        if (!supporter && mode is GlowMode.TwoColour or GlowMode.Preset)
            mode = GlowMode.Solid;

        var data = new Dictionary<string, object?>
        {
            ["Title"] = title,
            ["IsPrefix"] = config.IsPrefix,
            ["IsOriginal"] = false,
            ["Color"] = config.UseColor ? Vec(config.Color) : null,
            ["Glow"] = mode is GlowMode.Solid or GlowMode.TwoColour ? Vec(config.Glow) : null,
        };
        if (mode == GlowMode.TwoColour)
        {
            data["Color3"] = Vec(config.Glow2);
            data["GradientColourSet"] = -1;
            data["GradientAnimationStyle"] = (int)config.GradientAnimation;
        }
        else if (mode == GlowMode.Preset)
        {
            data["GradientColourSet"] = config.GradientPreset;
            data["GradientAnimationStyle"] = (int)config.GradientAnimation;
        }
        return JsonSerializer.Serialize(data);
    }

    private static object Vec(Vector3 v) => new { v.X, v.Y, v.Z };

    public void Dispose()
    {
        ready.Unsubscribe(OnTitlesLost);
        disposing.Unsubscribe(OnTitlesLost);
    }
}
