using System;
using Dalamud.Plugin.Services;

namespace LinerHonorific;

public sealed class TitleController : IDisposable
{
    private static readonly TimeSpan ReadInterval = TimeSpan.FromSeconds(2);
    // Avoids flicker between tracks.
    private static readonly TimeSpan PauseGrace = TimeSpan.FromSeconds(5);
    // Honorific forgets IPC titles on zoning/login; re-sending the same title isn't re-broadcast.
    private static readonly TimeSpan ResendInterval = TimeSpan.FromSeconds(5);

    private readonly Configuration config;
    private readonly HonorificIpc ipc;

    private DateTime nextRead = DateTime.MinValue;
    private DateTime lastSentAt = DateTime.MinValue;
    private DateTime? notPlayingSince;
    private bool resendNow;

    public NowPlaying NowPlaying { get; }

    public string? CurrentTitle { get; private set; }
    private string? currentJson;

    public HonorificIpc Ipc => ipc;

    public TitleController(Configuration config)
    {
        this.config = config;
        NowPlaying = new NowPlaying(config);
        ipc = new HonorificIpc();
        ipc.TitlesLost += OnTitlesLost;
        Plugin.Framework.Update += OnUpdate;
    }

    public void SettingsChanged()
    {
        nextRead = DateTime.MinValue;
        resendNow = true;
    }

    private void OnTitlesLost() => resendNow = true;

    private void OnUpdate(IFramework framework)
    {
        var now = DateTime.UtcNow;
        if (now < nextRead && !resendNow) return;
        if (now >= nextRead)
        {
            NowPlaying.Refresh();
            nextRead = now + ReadInterval;
        }

        string? wanted;
        if (!config.Enabled)
        {
            wanted = null;
            notPlayingSince = null;
        }
        else if (NowPlaying.IsPlaying)
        {
            wanted = TitleFormatter.Format(config.Template, NowPlaying.Last!);
            notPlayingSince = null;
        }
        else if (CurrentTitle != null)
        {
            notPlayingSince ??= now;
            wanted = now - notPlayingSince < PauseGrace ? CurrentTitle : null;
        }
        else
        {
            wanted = null;
        }

        if (string.IsNullOrEmpty(wanted))
        {
            if (currentJson != null) Clear();
            resendNow = false;
            return;
        }

        var json = HonorificIpc.BuildTitleJson(wanted, config, Supporter.IsSupporter);

        if (json == currentJson && !resendNow && now - lastSentAt < ResendInterval) return;
        if (Plugin.ObjectTable.LocalPlayer == null) return;  // loading screen or logged out

        if (ipc.SetLocalTitle(json))
        {
            if (json != currentJson)
                Plugin.Log.Debug($"Title -> {wanted}");
            currentJson = json;
            CurrentTitle = wanted;
            lastSentAt = now;
            resendNow = false;
        }
    }

    private void Clear()
    {
        if (Plugin.ObjectTable.LocalPlayer != null)
            ipc.ClearLocalTitle();
        Plugin.Log.Debug("Title cleared");
        currentJson = null;
        CurrentTitle = null;
        notPlayingSince = null;
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        ipc.TitlesLost -= OnTitlesLost;
        if (currentJson != null)
            Plugin.Framework.RunOnFrameworkThread(Clear).Wait();
        ipc.Dispose();
    }
}
