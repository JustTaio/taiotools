using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TimelineTheater;

public sealed record VideoItem(
    string TweetId,
    string Author,
    string Handle,
    string Text,
    string MediaUrl,
    int DurationMs,
    bool IsGif,
    string? RetweetedBy)
{
    public string TweetUrl => $"https://x.com/{Handle}/status/{TweetId}";
}

// Fixed per refresh so paging keeps using the same query.
public sealed record FeedSource(TimelineKind Kind, string Query = "", bool Top = false)
{
    public static FeedSource FromConfig(Configuration c) => new(c.Timeline, c.SearchQuery.Trim(), c.SearchTop);
}

public sealed class TimelinePage
{
    public List<VideoItem> Videos { get; } = new();
    public string? BottomCursor { get; set; }
    public int TweetsSeen { get; set; }
}

public sealed class XApiException(string message, bool authFailure = false) : Exception(message)
{
    public bool AuthFailure { get; } = authFailure;
}

// Read-only use of x.com's internal web API with a logged-in browser's session cookies.
public sealed class XClient : IDisposable
{
    // The public bearer token the x.com web app itself sends.
    private const string WebBearer =
        "AAAAAAAAAAAAAAAAAAAAANRILgAAAAAAnNwIzUejRCOuH5E6I8xnZz4puTs%3D1Zv7ttfk8LF81IUq16cHjhLTvJu4FA33AGWWjCpTnA";

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const string OpFollowing = "HomeLatestTimeline";
    private const string OpForYou = "HomeTimeline";
    private const string OpViewer = "Viewer";
    private const string OpSearch = "SearchTimeline";
    private static readonly string[] AllOps = { OpFollowing, OpForYou, OpViewer, OpSearch };

    private static readonly Dictionary<string, string> ChunkHints = new()
    {
        [OpFollowing] = "HomeTimeline",
        [OpForYou] = "HomeTimeline",
        [OpSearch] = "Search",
    };

    // Used when the web client's feature list couldn't be read. Missing required ones come back
    // as an error that FetchAsync retries with.
    private static readonly string[] BaselineFeatures =
    {
        "rweb_video_screen_enabled", "profile_label_improvements_pcf_label_in_post_enabled",
        "rweb_tipjar_consumption_enabled", "verified_phone_label_enabled",
        "creator_subscriptions_tweet_preview_api_enabled",
        "responsive_web_graphql_timeline_navigation_enabled",
        "responsive_web_graphql_skip_user_profile_image_extensions_enabled",
        "premium_content_api_read_enabled", "communities_web_enable_tweet_community_results_fetch",
        "c9s_tweet_anatomy_moderator_badge_enabled", "responsive_web_grok_analyze_button_fetch_trends_enabled",
        "articles_preview_enabled", "responsive_web_edit_tweet_api_enabled",
        "graphql_is_translatable_rweb_tweet_is_translatable_enabled", "view_counts_everywhere_api_enabled",
        "longform_notetweets_consumption_enabled", "responsive_web_twitter_article_tweet_consumption_enabled",
        "tweet_awards_web_tipping_enabled", "creator_subscriptions_quote_tweet_preview_enabled",
        "freedom_of_speech_not_reach_fetch_enabled", "standardized_nudges_misinfo",
        "tweet_with_visibility_results_prefer_gql_limited_actions_policy_enabled",
        "longform_notetweets_rich_text_read_enabled", "longform_notetweets_inline_media_enabled",
        "responsive_web_enhance_cards_enabled",
    };

    private static readonly Regex MainJsRegex = new(
        @"https://abs\.twimg\.com/responsive-web/client-web[^""']*/main\.[0-9a-zA-Z]+\.js", RegexOptions.Compiled);

    private static readonly Regex ChunkHashMapRegex = new(
        @"\+""\.""\+\(\{(?<map>[^}]*)\}\)\[\w+\]\+""a\.js""", RegexOptions.Compiled);

    private static readonly Regex ChunkEntryRegex = new(@"(?<id>\d+):""(?<hash>[0-9a-f]+)""", RegexOptions.Compiled);

    private static readonly Regex ChunkNameRegex = new(
        @"(?<id>\d+):""(?<name>(?:bundle|shared|loader)[^""]*)""", RegexOptions.Compiled);

    private static readonly Regex MissingFeaturesRegex = new(
        @"following features cannot be null:\s*(?<names>[^""]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SizeInUrlRegex = new(@"/(?<w>\d+)x(?<h>\d+)/", RegexOptions.Compiled);
    private static readonly Regex TrailingTcoRegex = new(@"\s*https://t\.co/\w+\s*$", RegexOptions.Compiled);

    private readonly Configuration config;
    private readonly HttpClient http;
    private readonly ConcurrentDictionary<string, (string QueryId, string[] Features)> discovered = new();
    private readonly SemaphoreSlim discoverLock = new(1, 1);

    private volatile XCookies? firefox;

    public XClient(Configuration config)
    {
        this.config = config;
        // Keep the cookie database copy off the game's load path.
        Task.Run(ReloadFirefox);
        http = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
        })
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
    }

    public string? FirefoxStatus { get; private set; }

    private (string Auth, string Ct0)? ActiveCookies
    {
        get
        {
            if (config.UseFirefoxCookies && firefox is { } f)
                return (f.AuthToken, f.Ct0);
            if (!string.IsNullOrWhiteSpace(config.AuthToken) && !string.IsNullOrWhiteSpace(config.Ct0))
                return (config.AuthToken.Trim(), config.Ct0.Trim());
            return null;
        }
    }

    public bool HasCookies => ActiveCookies != null;

    public string CookieSource => config.UseFirefoxCookies && firefox is { } f
        ? $"Firefox ({f.ProfileName})"
        : HasCookies ? "pasted cookies" : "none";

    public void ReloadFirefox()
    {
        if (!config.UseFirefoxCookies)
        {
            firefox = null;
            FirefoxStatus = null;
            return;
        }
        firefox = FirefoxCookies.TryRead(config.FirefoxProfile, out var status);
        FirefoxStatus = status;
    }

    public void Dispose()
    {
        http.Dispose();
        discoverLock.Dispose();
    }

    public async Task<string> RediscoverAsync(CancellationToken ct)
    {
        await discoverLock.WaitAsync(ct);
        try
        {
            discovered.Clear();
            await DiscoverAsync(ct);
        }
        finally
        {
            discoverLock.Release();
        }

        var missing = AllOps.Where(op => !discovered.ContainsKey(op)).ToList();
        return missing.Count == 0
            ? $"Found all query IDs (Following = {discovered[OpFollowing].QueryId}, For You = {discovered[OpForYou].QueryId}, Search = {discovered[OpSearch].QueryId})."
            : $"Couldn't find: {string.Join(", ", missing)}.";
    }

    public async Task<string> GetScreenNameAsync(CancellationToken ct)
    {
        var (queryId, features) = await ResolveOperationAsync(OpViewer, ct);
        var variables = new JsonObject { ["withCommunitiesMemberships"] = true }.ToJsonString();
        var url = $"https://x.com/i/api/graphql/{queryId}/{OpViewer}" +
                  $"?variables={Uri.EscapeDataString(variables)}&features={Uri.EscapeDataString(FeaturesJson(features).ToJsonString())}";

        var json = await SendApiAsync(() => NewRequest(HttpMethod.Get, url), ct);
        var user = json?["data"]?["viewer"]?["user_results"]?["result"];
        var name = user?["core"]?["screen_name"]?.GetValue<string>()
                   ?? user?["legacy"]?["screen_name"]?.GetValue<string>()
                   ?? FindString(json, "screen_name");
        return name ?? throw new XApiException("Logged in, but X didn't return a screen name.");
    }

    private static string WithVideoFilter(string query)
    {
        var q = query.Trim();
        return q.Contains("filter:videos", StringComparison.OrdinalIgnoreCase)
               || q.Contains("filter:native_video", StringComparison.OrdinalIgnoreCase)
            ? q
            : q + " filter:videos";
    }

    private static JsonObject FeaturesJson(IEnumerable<string> features) =>
        new(features.Distinct().Select(f => KeyValuePair.Create(f, (JsonNode?)JsonValue.Create(true))));

    private static string? FindString(JsonNode? node, string key)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (k, v) in obj)
                {
                    if (k == key && v is JsonValue val && val.TryGetValue<string>(out var str))
                        return str;
                    if (FindString(v, key) is { } found)
                        return found;
                }
                break;
            case JsonArray arr:
                foreach (var v in arr)
                    if (FindString(v, key) is { } found)
                        return found;
                break;
        }
        return null;
    }

    public async Task<TimelinePage> FetchAsync(FeedSource source, string? cursor, CancellationToken ct)
    {
        var op = source.Kind switch
        {
            TimelineKind.Following => OpFollowing,
            TimelineKind.ForYou => OpForYou,
            _ => OpSearch,
        };
        var (queryId, features) = await ResolveOperationAsync(op, ct);

        JsonObject variables;
        if (source.Kind == TimelineKind.Search)
        {
            if (string.IsNullOrWhiteSpace(source.Query))
                throw new XApiException("Type something to search for first.");
            variables = new JsonObject
            {
                ["rawQuery"] = WithVideoFilter(source.Query),
                ["count"] = 20,
                ["querySource"] = "typed_query",
                ["product"] = source.Top ? "Top" : "Latest",
            };
        }
        else
        {
            variables = new JsonObject
            {
                ["count"] = 20,
                ["includePromotedContent"] = false,
                ["latestControlAvailable"] = true,
                ["requestContext"] = cursor == null ? "launch" : "ptr",
                ["withCommunity"] = true,
            };
            if (source.Kind == TimelineKind.ForYou)
                variables["seenTweetIds"] = new JsonArray();
        }
        if (cursor != null)
            variables["cursor"] = cursor;

        var featureSet = new HashSet<string>(features);
        for (var attempt = 0; ; attempt++)
        {
            var body = new JsonObject
            {
                ["variables"] = variables.DeepClone(),
                ["features"] = FeaturesJson(featureSet),
                ["queryId"] = queryId,
            };

            var bodyText = body.ToJsonString();
            HttpRequestMessage Build()
            {
                var req = NewRequest(HttpMethod.Post, $"https://x.com/i/api/graphql/{queryId}/{op}");
                req.Content = new StringContent(bodyText, Encoding.UTF8, "application/json");
                return req;
            }

            try
            {
                var json = await SendApiAsync(Build, ct);
                return ParseTimeline(json);
            }
            catch (XApiException e) when (attempt == 0 && MissingFeaturesRegex.Match(e.Message) is { Success: true } m)
            {
                foreach (var name in m.Groups["names"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    featureSet.Add(name);
                if (discovered.TryGetValue(op, out var d))
                    discovered[op] = (d.QueryId, featureSet.ToArray());
            }
        }
    }

    private async Task<(string QueryId, string[] Features)> ResolveOperationAsync(string op, CancellationToken ct)
    {
        var manual = op switch
        {
            OpFollowing => config.QueryIdFollowing,
            OpForYou => config.QueryIdForYou,
            OpSearch => config.QueryIdSearch,
            _ => "",
        };

        if (discovered.TryGetValue(op, out var hit))
            return string.IsNullOrWhiteSpace(manual) ? hit : (manual.Trim(), hit.Features);

        await discoverLock.WaitAsync(ct);
        try
        {
            if (!discovered.ContainsKey(op))
            {
                try
                {
                    await DiscoverAsync(ct);
                }
                catch (Exception e) when (e is not OperationCanceledException && !string.IsNullOrWhiteSpace(manual))
                {
                    Plugin.Log.Warning(e, "Query-ID discovery failed; using the manual ID.");
                }
            }
        }
        finally
        {
            discoverLock.Release();
        }

        if (discovered.TryGetValue(op, out hit))
            return string.IsNullOrWhiteSpace(manual) ? hit : (manual.Trim(), hit.Features);
        if (!string.IsNullOrWhiteSpace(manual))
            return (manual.Trim(), BaselineFeatures);

        throw new XApiException($"Couldn't find the {op} query ID in x.com's web client. Paste one in Settings > Advanced.");
    }

    private async Task DiscoverAsync(CancellationToken ct)
    {
        using var homeReq = NewRequest(HttpMethod.Get, "https://x.com/home", api: false);
        using var homeResp = await http.SendAsync(homeReq, ct);
        var html = await homeResp.Content.ReadAsStringAsync(ct);

        var mainJs = MainJsRegex.Match(html);
        if (!mainJs.Success)
            throw new XApiException("Couldn't find x.com's main script on the home page.");
        ScanForOperations(await GetScriptAsync(mainJs.Value, ct));
        if (AllOps.All(discovered.ContainsKey))
            return;

        // The timeline queries live in lazily loaded chunks: <name>.<hash>a.js next to main.js, with
        // webpack's id-to-name and id-to-hash maps in the home page.
        var hashMap = ChunkHashMapRegex.Match(html);
        if (!hashMap.Success)
        {
            Plugin.Log.Warning("Couldn't find x.com's script chunk map.");
            return;
        }
        var hashes = ChunkEntryRegex.Matches(hashMap.Groups["map"].Value)
            .GroupBy(m => m.Groups["id"].Value)
            .ToDictionary(g => g.Key, g => g.First().Groups["hash"].Value);
        var baseUrl = mainJs.Value[..(mainJs.Value.LastIndexOf('/') + 1)];

        var hints = AllOps.Where(op => !discovered.ContainsKey(op) && ChunkHints.ContainsKey(op))
            .Select(op => ChunkHints[op]).Distinct().ToList();
        var candidates = ChunkNameRegex.Matches(html)
            .Select(m => (Id: m.Groups["id"].Value, Name: m.Groups["name"].Value))
            .Where(c => hashes.ContainsKey(c.Id) && hints.Any(h => c.Name.Contains(h, StringComparison.Ordinal)))
            .DistinctBy(c => c.Id)
            .Take(24);

        foreach (var (id, name) in candidates)
        {
            if (AllOps.All(discovered.ContainsKey))
                break;
            try
            {
                ScanForOperations(await GetScriptAsync($"{baseUrl}{name}.{hashes[id]}a.js", ct));
            }
            catch (HttpRequestException e)
            {
                Plugin.Log.Warning($"Couldn't fetch script chunk {name}: {e.Message}");
            }
        }
    }

    private void ScanForOperations(string js)
    {
        foreach (var op in AllOps)
        {
            if (discovered.ContainsKey(op))
                continue;
            var m = Regex.Match(js,
                $@"queryId:""(?<id>[^""]+)"",operationName:""{op}"",operationType:""\w+"",metadata:\{{featureSwitches:\[(?<f>[^\]]*)\]");
            if (!m.Success)
                continue;

            var features = Regex.Matches(m.Groups["f"].Value, @"""([^""]+)""").Select(x => x.Groups[1].Value).ToArray();
            discovered[op] = (m.Groups["id"].Value, features.Length > 0 ? features : BaselineFeatures);
            Plugin.Log.Info($"Discovered {op} = {m.Groups["id"].Value} ({features.Length} features)");
        }
    }

    private async Task<string> GetScriptAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string url, bool api = true)
    {
        if (ActiveCookies is not var (auth, ct0))
            throw new XApiException(config.UseFirefoxCookies
                ? $"Not logged in. {FirefoxStatus ?? "Log into x.com in Firefox."}"
                : "Paste your auth_token and ct0 cookies in Settings first.");

        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("Cookie", $"auth_token={auth}; ct0={ct0}");
        req.Headers.UserAgent.ParseAdd(UserAgent);
        req.Headers.Referrer = new Uri("https://x.com/home");
        if (api)
        {
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {WebBearer}");
            req.Headers.TryAddWithoutValidation("x-csrf-token", ct0);
            req.Headers.TryAddWithoutValidation("x-twitter-auth-type", "OAuth2Session");
            req.Headers.TryAddWithoutValidation("x-twitter-active-user", "yes");
            req.Headers.TryAddWithoutValidation("x-twitter-client-language", "en");
        }
        return req;
    }

    // If X rejects the cookies and Firefox now has different ones, re-read them and try once more.
    private async Task<JsonNode?> SendApiAsync(Func<HttpRequestMessage> build, CancellationToken ct)
    {
        try
        {
            using var req = build();
            return await SendAsync(req, ct);
        }
        catch (XApiException e) when (e.AuthFailure && config.UseFirefoxCookies)
        {
            var before = ActiveCookies;
            ReloadFirefox();
            if (ActiveCookies == null || ActiveCookies.Equals(before))
                throw;

            using var retry = build();
            return await SendAsync(retry, ct);
        }
    }

    private async Task<JsonNode?> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);

        switch (resp.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                throw new XApiException($"X refused the login ({(int)resp.StatusCode}). Your login may have expired: log into x.com again in Firefox, or paste fresh cookies.", authFailure: true);
            case HttpStatusCode.TooManyRequests:
                throw new XApiException("X is rate-limiting this account. Wait a few minutes before refreshing.");
            case HttpStatusCode.NotFound when req.RequestUri?.AbsolutePath.Contains("/graphql/") == true:
                throw new XApiException("X returned 404 for a query. Its ID is probably stale: press \"Re-discover\" in Settings > Advanced.");
        }

        JsonNode? json;
        try
        {
            json = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new XApiException($"X returned {(int)resp.StatusCode} with a non-JSON body.");
        }

        if (json?["errors"] is JsonArray { Count: > 0 } errors && json["data"] == null)
            throw new XApiException(errors[0]?["message"]?.GetValue<string>() ?? "X returned an error.");
        if (!resp.IsSuccessStatusCode)
            throw new XApiException($"X returned {(int)resp.StatusCode}: {Truncate(text, 200)}");

        return json;
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private TimelinePage ParseTimeline(JsonNode? json)
    {
        var page = new TimelinePage();
        var data = json?["data"];
        var instructions = (data?["home"]?["home_timeline_urt"]?["instructions"]
                            ?? data?["search_by_raw_query"]?["search_timeline"]?["timeline"]?["instructions"]) as JsonArray;
        if (instructions == null)
            throw new XApiException("X's timeline response didn't have the expected shape.");

        foreach (var instr in instructions)
        {
            // Search sends later pages' cursors as a single replaced "entry".
            var entries = new List<JsonNode?>();
            if (instr?["entries"] is JsonArray list)
                entries.AddRange(list);
            if (instr?["entry"] is { } replaced)
                entries.Add(replaced);

            foreach (var entry in entries)
            {
                var entryId = entry?["entryId"]?.GetValue<string>() ?? "";
                var content = entry?["content"];
                if (content == null || entryId.StartsWith("promoted-"))
                    continue;

                if (entryId.StartsWith("cursor-bottom"))
                {
                    page.BottomCursor = content["value"]?.GetValue<string>();
                    continue;
                }

                if (content["itemContent"]?["tweet_results"]?["result"] is { } single)
                    AddTweet(page, single);
                if (content["items"] is JsonArray items)
                    foreach (var item in items)
                        if (item?["item"]?["itemContent"]?["tweet_results"]?["result"] is { } inner)
                            AddTweet(page, inner);
            }
        }
        return page;
    }

    private void AddTweet(TimelinePage page, JsonNode result)
    {
        var tweet = Unwrap(result);
        if (tweet == null)
            return;
        page.TweetsSeen++;

        string? retweetedBy = null;
        if (tweet["legacy"]?["retweeted_status_result"]?["result"] is { } rtNode && Unwrap(rtNode) is { } original)
        {
            retweetedBy = UserOf(tweet).Handle;
            tweet = original;
        }

        AddMedia(page, tweet, retweetedBy);
        if (tweet["quoted_status_result"]?["result"] is { } quoteNode && Unwrap(quoteNode) is { } quoted)
            AddMedia(page, quoted, retweetedBy);
    }

    private void AddMedia(TimelinePage page, JsonNode tweet, string? retweetedBy)
    {
        var legacy = tweet["legacy"];
        if (legacy?["extended_entities"]?["media"] is not JsonArray media)
            return;

        var id = tweet["rest_id"]?.GetValue<string>() ?? legacy["id_str"]?.GetValue<string>() ?? "";
        var (author, handle) = UserOf(tweet);
        var text = tweet["note_tweet"]?["note_tweet_results"]?["result"]?["text"]?.GetValue<string>()
                   ?? legacy["full_text"]?.GetValue<string>() ?? "";
        text = WebUtility.HtmlDecode(TrailingTcoRegex.Replace(text, ""));

        foreach (var m in media)
        {
            var type = m?["type"]?.GetValue<string>();
            var isGif = type == "animated_gif";
            if (type != "video" && !isGif)
                continue;
            if (isGif && !config.IncludeGifs)
                continue;

            var info = m!["video_info"];
            var url = PickVariant(info?["variants"] as JsonArray);
            if (url == null)
                continue;

            var duration = info?["duration_millis"]?.GetValue<int>() ?? 0;
            page.Videos.Add(new VideoItem(id, author, handle, text, url, duration, isGif, retweetedBy));
        }
    }

    private string? PickVariant(JsonArray? variants)
    {
        if (variants == null)
            return null;

        var cap = (int)config.Quality;
        var mp4s = variants
            .Where(v => v?["content_type"]?.GetValue<string>() == "video/mp4" && v["url"] != null)
            .Select(v =>
            {
                var url = v!["url"]!.GetValue<string>();
                var size = SizeInUrlRegex.Match(url);
                var shortSide = size.Success
                    ? Math.Min(int.Parse(size.Groups["w"].Value), int.Parse(size.Groups["h"].Value))
                    : 0;
                var bitrate = v["bitrate"]?.GetValue<int>() ?? 0;
                return (url, shortSide, bitrate);
            })
            .ToList();
        if (mp4s.Count == 0)
            return null;

        // Best that fits under the cap; if nothing fits, the smallest there is.
        var fitting = mp4s.Where(v => v.shortSide <= cap).ToList();
        var pick = fitting.Count > 0
            ? fitting.OrderByDescending(v => v.shortSide).ThenByDescending(v => v.bitrate).First()
            : mp4s.OrderBy(v => v.shortSide).ThenBy(v => v.bitrate).First();
        return pick.url;
    }

    private static JsonNode? Unwrap(JsonNode node)
    {
        return node["__typename"]?.GetValue<string>() switch
        {
            "TweetWithVisibilityResults" => node["tweet"],
            "TweetTombstone" or "TweetUnavailable" => null,
            _ => node,
        };
    }

    private static (string Name, string Handle) UserOf(JsonNode tweet)
    {
        var user = tweet["core"]?["user_results"]?["result"];
        // Newer responses keep these under "core", older ones under "legacy".
        var handle = user?["core"]?["screen_name"]?.GetValue<string>()
                     ?? user?["legacy"]?["screen_name"]?.GetValue<string>() ?? "unknown";
        var name = user?["core"]?["name"]?.GetValue<string>()
                   ?? user?["legacy"]?["name"]?.GetValue<string>() ?? handle;
        return (name, handle);
    }
}
