using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Utility;

namespace TimelineTheater;

public sealed class MainWindow : Window
{
    private static readonly Vector4 Dim = new(0.65f, 0.65f, 0.65f, 1f);
    private static readonly Vector4 ErrorColor = new(1f, 0.5f, 0.3f, 1f);

    private readonly Configuration config;
    private readonly XClient client;
    private readonly VideoPlayer player;
    private readonly Playlist playlist;
    private readonly SettingsWindow settings;

    private static readonly string[] SourceNames = { "Following", "For You", "Search" };
    private static readonly string[] OrderNames = { "Latest", "Top" };

    private const string SearchHelp =
        "X search syntax, the same as on x.com. Only videos come back.\n\n" +
        "#ffxiv              posts with that hashtag\n" +
        "glamour \"new mount\"  words, or an exact phrase\n" +
        "from:someone        posts by one account\n" +
        "-word               leave out posts with that word\n" +
        "min_faves:100       at least 100 likes\n" +
        "lang:ja             posts in one language\n" +
        "-filter:replies     no replies\n\n" +
        "Combine them: #ffxiv min_faves:50 -filter:replies";

    private string searchText;
    private bool focusSearch;
    private float scrub;
    private bool scrubbing;
    private int lastScrolledIndex = -1;

    public MainWindow(Configuration config, XClient client, VideoPlayer player, Playlist playlist, SettingsWindow settings)
        : base("Timeline Theater###TimelineTheaterMain")
    {
        this.config = config;
        this.client = client;
        this.player = player;
        this.playlist = playlist;
        this.settings = settings;
        searchText = config.SearchQuery;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(320, 240),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        Size = new Vector2(560, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void OnOpen()
    {
        // You may have logged into x.com in Firefox since the plugin started.
        if (!client.HasCookies && config.UseFirefoxCookies)
            client.ReloadFirefox();
        if (client.HasCookies && !playlist.HasLoadedOnce && !playlist.Loading)
            playlist.Refresh();
    }

    public override void OnClose() => player.Pause();

    public override void Draw()
    {
        if (!client.HasCookies)
        {
            ImGui.TextWrapped(config.UseFirefoxCookies
                ? $"Not logged in. {client.FirefoxStatus ?? "Log into x.com in Firefox."} Then reopen this window, or paste cookies in Settings."
                : "Not logged in. Paste your x.com auth_token and ct0 cookies in Settings.");
            if (ImGui.Button("Open settings"))
                settings.IsOpen = true;
            return;
        }

        DrawSourceBar();

        var style = ImGui.GetStyle();
        var lineH = ImGui.GetFrameHeightWithSpacing();
        var controlsH = ImGui.GetTextLineHeightWithSpacing() + lineH * 2 + style.ItemSpacing.Y
                        + (playlist.Error != null ? ImGui.GetTextLineHeightWithSpacing() : 0);
        var avail = ImGui.GetContentRegionAvail();
        var listH = config.CompactMode ? 0f : Math.Max(120f, avail.Y * 0.35f);
        var videoH = Math.Max(60f, avail.Y - controlsH - listH - style.ItemSpacing.Y);

        DrawVideo(new Vector2(avail.X, videoH));
        DrawInfo();
        DrawScrubber();
        DrawButtons();

        if (playlist.Error != null)
            ImGui.TextColored(ErrorColor, playlist.Error);

        if (!config.CompactMode)
            DrawList();
    }

    private void DrawSourceBar()
    {
        var kind = (int)config.Timeline;
        ImGui.SetNextItemWidth(110 * ImGuiHelpers.GlobalScale);
        if (ImGui.Combo("##source", ref kind, SourceNames, SourceNames.Length))
        {
            config.Timeline = (TimelineKind)kind;
            config.Save();
            if (config.Timeline != TimelineKind.Search)
                playlist.Refresh();
            else if (!string.IsNullOrWhiteSpace(searchText))
                RunSearch(searchText);
            else
                focusSearch = true;
        }

        if (config.Timeline != TimelineKind.Search)
            return;

        var style = ImGui.GetStyle();
        var orderW = 80 * ImGuiHelpers.GlobalScale;
        var helpW = ImGui.CalcTextSize("(?)").X;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(80f,
            ImGui.GetContentRegionAvail().X - orderW - ImGui.GetFrameHeight() - helpW - style.ItemSpacing.X * 3));
        if (focusSearch)
        {
            ImGui.SetKeyboardFocusHere();
            focusSearch = false;
        }
        if (ImGui.InputTextWithHint("##search", "#ffxiv, from:someone, min_faves:100…", ref searchText, 256,
                ImGuiInputTextFlags.EnterReturnsTrue))
            RunSearch(searchText);
        var boxMin = ImGui.GetItemRectMin();
        var boxMax = ImGui.GetItemRectMax();

        ImGui.SameLine();
        var order = config.SearchTop ? 1 : 0;
        ImGui.SetNextItemWidth(orderW);
        if (ImGui.Combo("##order", ref order, OrderNames, OrderNames.Length))
        {
            config.SearchTop = order == 1;
            config.Save();
            if (!string.IsNullOrWhiteSpace(searchText))
                RunSearch(searchText);
        }
        Tip("Latest: newest first. Top: X's ranking of popular posts.");

        ImGui.SameLine();
        using (ImRaii.Disabled(config.RecentSearches.Count == 0))
        {
            if (ImGuiComponents.IconButton("recent", FontAwesomeIcon.History))
                ImGui.OpenPopup("##recent");
        }
        Tip("Recent searches");

        ImGui.SameLine();
        ImGui.TextColored(Dim, "(?)");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(SearchHelp);

        DrawRecentPopup(new Vector2(boxMin.X, boxMax.Y), boxMax.X - boxMin.X);
    }

    private void DrawRecentPopup(Vector2 pos, float width)
    {
        ImGui.SetNextWindowPos(pos);
        ImGui.SetNextWindowSizeConstraints(new Vector2(width, 0), new Vector2(float.MaxValue, float.MaxValue));
        using var popup = ImRaii.Popup("##recent");
        if (!popup)
            return;

        string? run = null, remove = null;
        for (var i = 0; i < config.RecentSearches.Count; i++)
        {
            var q = config.RecentSearches[i];
            using var id = ImRaii.PushId(i);
            if (ImGuiComponents.IconButton("remove", FontAwesomeIcon.Times))
                remove = q;
            ImGui.SameLine();
            if (ImGui.Selectable(q))
                run = q;
        }

        if (remove != null)
        {
            config.RecentSearches.Remove(remove);
            config.Save();
            if (config.RecentSearches.Count == 0)
                ImGui.CloseCurrentPopup();
        }
        if (run != null)
        {
            searchText = run;
            RunSearch(run);
        }
    }

    private void RunSearch(string query)
    {
        var q = query.Trim();
        if (q.Length == 0)
            return;

        config.Timeline = TimelineKind.Search;
        config.SearchQuery = q;
        config.RecentSearches.RemoveAll(r => string.Equals(r, q, StringComparison.OrdinalIgnoreCase));
        config.RecentSearches.Insert(0, q);
        if (config.RecentSearches.Count > 10)
            config.RecentSearches.RemoveRange(10, config.RecentSearches.Count - 10);
        config.Save();
        playlist.Refresh();
    }

    private void DrawVideo(Vector2 area)
    {
        var dl = ImGui.GetWindowDrawList();
        var origin = ImGui.GetCursorScreenPos();
        dl.AddRectFilled(origin, origin + area, 0xFF000000);

        var tex = player.HasMedia ? player.GetTexture() : null;
        if (tex != null)
        {
            var scale = Math.Min(area.X / tex.Width, area.Y / tex.Height);
            var size = new Vector2(tex.Width * scale, tex.Height * scale);
            var pos = origin + (area - size) / 2f;
            dl.AddImage(tex.Handle, pos, pos + size);
        }
        else
        {
            var msg = playlist.Loading
                ? (playlist.Source.Kind == TimelineKind.Search ? "Searching…" : "Loading timeline…")
                : player.HasMedia ? "Buffering…" : "No video";
            var ts = ImGui.CalcTextSize(msg);
            dl.AddText(origin + (area - ts) / 2f, 0xFFAAAAAA, msg);
        }

        ImGui.InvisibleButton("##video", area);
        if (ImGui.IsItemClicked())
            player.TogglePause();
    }

    private void DrawInfo()
    {
        var cur = playlist.Current;
        if (cur == null)
        {
            ImGui.TextColored(Dim, playlist.Count > 0 ? "Pick a video below." : " ");
            return;
        }

        ImGui.TextUnformatted(cur.Author);
        ImGui.SameLine();
        ImGui.TextColored(Dim, $"@{cur.Handle}" + (cur.RetweetedBy != null ? $"  ·  reposted by @{cur.RetweetedBy}" : ""));
        if (!string.IsNullOrWhiteSpace(cur.Text) && ImGui.IsItemHovered())
        {
            using var _ = ImRaii.Tooltip();
            ImGui.PushTextWrapPos(400);
            ImGui.TextUnformatted(cur.Text);
            ImGui.PopTextWrapPos();
        }
    }

    private void DrawScrubber()
    {
        var length = player.LengthMs;
        var time = player.TimeMs;
        if (!scrubbing)
            scrub = length > 0 ? Math.Clamp((float)time / length, 0f, 1f) : 0f;

        var shown = scrubbing ? (long)(scrub * length) : time;
        ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("##scrub", ref scrub, 0f, 1f, $"{FormatTime(shown)} / {FormatTime(length)}");
        scrubbing = ImGui.IsItemActive();
        if (ImGui.IsItemDeactivatedAfterEdit())
            player.SeekToFraction(scrub);
    }

    private void DrawButtons()
    {
        if (ImGuiComponents.IconButton("prev", FontAwesomeIcon.StepBackward))
            playlist.Previous();
        Tip("Previous video (restarts this one if you're past 3 seconds)");

        ImGui.SameLine();
        if (ImGuiComponents.IconButton("back5", FontAwesomeIcon.Backward))
            player.SeekBy(-5000);
        Tip("Back 5 seconds");

        ImGui.SameLine();
        if (ImGuiComponents.IconButton("play", player.IsPlaying ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play))
            player.TogglePause();

        ImGui.SameLine();
        if (ImGuiComponents.IconButton("fwd5", FontAwesomeIcon.Forward))
            player.SeekBy(5000);
        Tip("Forward 5 seconds");

        ImGui.SameLine();
        if (ImGuiComponents.IconButton("next", FontAwesomeIcon.StepForward))
            playlist.Next();
        Tip("Next video");

        ImGui.SameLine();
        if (ToggleIcon("loop", FontAwesomeIcon.Redo, config.LoopCurrent))
        {
            config.LoopCurrent = !config.LoopCurrent;
            config.Save();
        }
        Tip(config.LoopCurrent ? "Loop this video: on" : "Loop this video: off");

        ImGui.SameLine();
        if (ImGuiComponents.IconButton("mute", config.Muted ? FontAwesomeIcon.VolumeMute : FontAwesomeIcon.VolumeUp))
        {
            config.Muted = !config.Muted;
            config.Save();
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(90);
        if (ImGui.SliderInt("##vol", ref config.Volume, 0, 100, "%d%%"))
            config.Muted = false;
        if (ImGui.IsItemDeactivatedAfterEdit())
            config.Save();

        var right = ImGui.GetFrameHeight() * 4 + ImGui.GetStyle().ItemSpacing.X * 3;
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - right));

        using (ImRaii.Disabled(playlist.Current == null))
        {
            if (ImGuiComponents.IconButton("open", FontAwesomeIcon.ExternalLinkAlt) && playlist.Current is { } cur)
                Util.OpenLink(cur.TweetUrl);
        }
        Tip("Open this post on x.com");

        ImGui.SameLine();
        using (ImRaii.Disabled(playlist.Loading))
        {
            if (ImGuiComponents.IconButton("refresh", FontAwesomeIcon.SyncAlt))
                playlist.Refresh();
        }
        Tip("Refresh timeline");

        ImGui.SameLine();
        if (ToggleIcon("compact", FontAwesomeIcon.Compress, config.CompactMode))
        {
            config.CompactMode = !config.CompactMode;
            config.Save();
        }
        Tip("Compact mode (hide the list)");

        ImGui.SameLine();
        if (ImGuiComponents.IconButton("settings", FontAwesomeIcon.Cog))
            settings.Toggle();
    }

    private void DrawList()
    {
        using var child = ImRaii.Child("##list", new Vector2(-1, -1), true);
        if (!child)
            return;

        var items = playlist.Snapshot();
        var current = playlist.Index;
        for (var i = 0; i < items.Count; i++)
        {
            var v = items[i];
            var text = v.Text.ReplaceLineEndings(" ");
            if (text.Length > 90)
                text = text[..90] + "…";
            var tag = v.IsGif ? "GIF" : FormatTime(v.DurationMs);
            var label = $"[{tag}] {v.Author} @{v.Handle}: {text}###item{i}";

            if (ImGui.Selectable(label, i == current))
                playlist.Select(i);

            if (i == current && lastScrolledIndex != current)
            {
                ImGui.SetScrollHereY(0.5f);
                lastScrolledIndex = current;
            }
        }

        if (playlist.Loading)
            ImGui.TextColored(Dim, "Loading…");
        else if (items.Count > 0 && !playlist.ReachedEnd && ImGui.Button("Load more"))
            playlist.LoadMore();
    }

    private static bool ToggleIcon(string id, FontAwesomeIcon icon, bool on)
    {
        using var color = ImRaii.PushColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive), on);
        return ImGuiComponents.IconButton(id, icon);
    }

    private static void Tip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(text);
    }

    private static string FormatTime(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }
}
