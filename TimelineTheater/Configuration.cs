using System;
using System.Collections.Generic;
using Dalamud.Configuration;

namespace TimelineTheater;

public enum TimelineKind
{
    Following,
    ForYou,
    Search,
}

public enum QualityCap
{
    P360 = 360,
    P720 = 720,
    Best = int.MaxValue,
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    // Cookies read from Firefox are kept in memory only.
    public bool UseFirefoxCookies = true;

    // Blank = Firefox's default profile.
    public string FirefoxProfile = "";

    // Pasted fallback, stored in plain text.
    public string AuthToken = "";

    public string Ct0 = "";

    public TimelineKind Timeline = TimelineKind.Following;

    // Raw X search syntax; filter:videos is added when sent.
    public string SearchQuery = "";

    public bool SearchTop = false;

    public List<string> RecentSearches = new();

    public QualityCap Quality = QualityCap.P720;
    public bool IncludeGifs = true;

    // Timelines only, per page X sends (about 100 posts). A retweet counts toward the retweeter. 0 = no limit.
    public int MaxPerAccount = 3;

    public bool LoopCurrent = false;

    // With loop off: true = next video at the end, false = stop.
    public bool AutoAdvance = true;

    public int Volume = 70;
    public bool Muted = false;
    public bool MuteInCombat = false;

    public bool CompactMode = false;

    public bool KeepVisible = false;

    // Manual GraphQL query-ID overrides. Blank = discover from x.com's web client.
    public string QueryIdFollowing = "";
    public string QueryIdForYou = "";
    public string QueryIdSearch = "";

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
