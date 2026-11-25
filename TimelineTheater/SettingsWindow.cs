using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace TimelineTheater;

public sealed class SettingsWindow : Window
{
    private static readonly Vector4 Dim = new(0.65f, 0.65f, 0.65f, 1f);
    private static readonly Vector4 Good = new(0.5f, 0.9f, 0.5f, 1f);
    private static readonly Vector4 Bad = new(1f, 0.5f, 0.3f, 1f);

    private static readonly QualityCap[] Qualities = { QualityCap.P360, QualityCap.P720, QualityCap.Best };
    private static readonly string[] QualityNames = { "360p", "720p", "Best available" };

    private readonly Configuration config;
    private readonly XClient client;
    private readonly Playlist playlist;

    private string? loginStatus;
    private bool loginOk;
    private bool testing;
    private List<FirefoxProfile>? profiles;
    private bool rediscovering;
    private bool rediscoverOk;
    private string? rediscoverStatus;

    public SettingsWindow(Configuration config, XClient client, Playlist playlist)
        : base("Timeline Theater Settings###TimelineTheaterSettings", ImGuiWindowFlags.AlwaysAutoResize)
    {
        this.config = config;
        this.client = client;
        this.playlist = playlist;
    }

    public override void Draw()
    {
        var changed = false;

        ImGui.TextUnformatted("Login");
        ImGui.Separator();

        if (ImGui.Checkbox("Use my x.com login from Firefox", ref config.UseFirefoxCookies))
        {
            changed = true;
            client.ReloadFirefox();
            loginStatus = null;
        }
        Hint("Read straight from Firefox each time it's needed and kept in memory only. Log into x.com in Firefox and it just works.");

        if (config.UseFirefoxCookies)
        {
            profiles ??= FirefoxCookies.FindProfiles();
            var names = new[] { "Firefox's default profile" }.Concat(profiles.Select(p => p.Name)).ToArray();
            var sel = string.IsNullOrEmpty(config.FirefoxProfile)
                ? 0
                : Math.Max(0, profiles.FindIndex(p => p.Name == config.FirefoxProfile) + 1);
            ImGui.SetNextItemWidth(260);
            if (ImGui.Combo("Profile", ref sel, names, names.Length))
            {
                config.FirefoxProfile = sel == 0 ? "" : profiles[sel - 1].Name;
                changed = true;
                client.ReloadFirefox();
                loginStatus = null;
            }
            ImGui.SameLine();
            if (ImGui.Button("Re-read"))
            {
                profiles = null;
                client.ReloadFirefox();
                loginStatus = null;
            }

            if (client.FirefoxStatus != null)
            {
                ImGui.PushTextWrapPos(420);
                ImGui.TextColored(client.CookieSource.StartsWith("Firefox") ? Good : Bad, client.FirefoxStatus);
                ImGui.PopTextWrapPos();
            }
        }

        if (ImGui.TreeNode(config.UseFirefoxCookies ? "Paste cookies instead (fallback)" : "Paste cookies"))
        {
            ImGui.PushTextWrapPos(420);
            ImGui.TextColored(Dim,
                "In your browser on x.com: F12 > Storage (Firefox) or Application (Chrome) > Cookies > https://x.com. " +
                "Copy the values of auth_token and ct0. Pasted cookies are saved in plain text in this plugin's config.");
            ImGui.PopTextWrapPos();

            ImGui.SetNextItemWidth(320);
            changed |= ImGui.InputText("auth_token", ref config.AuthToken, 256, ImGuiInputTextFlags.Password);
            ImGui.SetNextItemWidth(320);
            changed |= ImGui.InputText("ct0", ref config.Ct0, 512, ImGuiInputTextFlags.Password);
            ImGui.TreePop();
        }

        using (ImRaii.Disabled(testing || !client.HasCookies))
        {
            if (ImGui.Button(testing ? "Testing…" : "Test login"))
                _ = TestLoginAsync();
        }
        if (loginStatus != null)
        {
            ImGui.SameLine();
            ImGui.TextColored(loginOk ? Good : Bad, loginStatus);
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("Videos");
        ImGui.Separator();

        var q = Math.Max(0, Array.IndexOf(Qualities, config.Quality));
        ImGui.SetNextItemWidth(200);
        if (ImGui.Combo("Max quality", ref q, QualityNames, QualityNames.Length))
        {
            config.Quality = Qualities[q];
            changed = true;
        }
        Hint("Applies to videos loaded after the change. Higher costs more frame time under Wine.");

        if (ImGui.Checkbox("Include GIFs", ref config.IncludeGifs))
            changed = true;
        Hint("Applies on the next refresh.");

        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderInt("Max videos per account", ref config.MaxPerAccount, 0, 20,
                config.MaxPerAccount == 0 ? "No limit" : "%d"))
        {
            config.MaxPerAccount = Math.Clamp(config.MaxPerAccount, 0, 20);
            changed = true;
        }
        Hint("Following and For You only, not searches. Counted per batch of about 100 posts; " +
             "a retweet counts toward whoever retweeted it, so one heavy retweeter can't fill the list. " +
             "Applies on the next refresh.");

        ImGui.Spacing();
        ImGui.TextUnformatted("Playback");
        ImGui.Separator();
        changed |= ImGui.Checkbox("Loop the current video", ref config.LoopCurrent);
        changed |= ImGui.Checkbox("Go to the next video when one ends", ref config.AutoAdvance);
        Hint("Only when looping is off. Unticked, playback stops at the end.");
        changed |= ImGui.Checkbox("Mute during combat", ref config.MuteInCombat);

        ImGui.Spacing();
        ImGui.TextUnformatted("Window");
        ImGui.Separator();
        if (ImGui.Checkbox("Stay open during cutscenes and area changes", ref config.KeepVisible))
        {
            changed = true;
            Plugin.ApplyUiHide(config);
        }
        Hint("Also keeps it up in gpose. Hiding the game UI yourself still hides it.");

        ImGui.Spacing();
        if (ImGui.CollapsingHeader("Advanced"))
        {
            ImGui.PushTextWrapPos(420);
            ImGui.TextColored(Dim,
                "Query IDs are found automatically in x.com's web client. If X changes it and fetching breaks, " +
                "try Re-discover first, or paste IDs here (leave blank for automatic).");
            ImGui.PopTextWrapPos();
            ImGui.SetNextItemWidth(260);
            changed |= ImGui.InputText("HomeLatestTimeline (Following)", ref config.QueryIdFollowing, 64);
            ImGui.SetNextItemWidth(260);
            changed |= ImGui.InputText("HomeTimeline (For You)", ref config.QueryIdForYou, 64);
            ImGui.SetNextItemWidth(260);
            changed |= ImGui.InputText("SearchTimeline (Search)", ref config.QueryIdSearch, 64);
            using (ImRaii.Disabled(rediscovering || !client.HasCookies))
            {
                if (ImGui.Button(rediscovering ? "Searching…" : "Re-discover"))
                    _ = RediscoverAsync();
            }
            if (rediscoverStatus != null)
            {
                ImGui.SameLine();
                ImGui.PushTextWrapPos(420);
                ImGui.TextColored(rediscoverOk ? Good : Bad, rediscoverStatus);
                ImGui.PopTextWrapPos();
            }
        }

        if (changed)
            config.Save();
    }

    private async Task TestLoginAsync()
    {
        testing = true;
        loginStatus = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var name = await client.GetScreenNameAsync(cts.Token);
            loginOk = true;
            loginStatus = $"Logged in as @{name} (via {client.CookieSource})";
        }
        catch (Exception e)
        {
            loginOk = false;
            loginStatus = e is XApiException ? e.Message : $"Failed: {e.Message}";
        }
        finally
        {
            testing = false;
        }
    }

    private async Task RediscoverAsync()
    {
        rediscovering = true;
        rediscoverStatus = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            rediscoverStatus = await client.RediscoverAsync(cts.Token);
            rediscoverOk = rediscoverStatus.StartsWith("Found");
            if (rediscoverOk)
                playlist.Refresh();
        }
        catch (Exception e)
        {
            rediscoverOk = false;
            rediscoverStatus = e is XApiException ? e.Message : $"Failed: {e.Message}";
        }
        finally
        {
            rediscovering = false;
        }
    }

    private static void Hint(string text)
    {
        ImGui.SameLine();
        ImGui.TextColored(Dim, "(?)");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }
}
