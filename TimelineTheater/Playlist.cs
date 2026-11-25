using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TimelineTheater;

public sealed class Playlist : IDisposable
{
    private const int LoadMoreThreshold = 3;

    // Pages often hold only a few videos; page on until something turns up, but not forever.
    private const int MaxPagesPerFetch = 4;

    private readonly Configuration config;
    private readonly XClient client;
    private readonly VideoPlayer player;
    private readonly object sync = new();
    private readonly List<VideoItem> items = new();
    private readonly HashSet<string> seenMedia = new();

    private CancellationTokenSource? fetchCts;
    private FeedSource source;
    private string? cursor;
    private bool reachedEnd;
    private int generation;
    private int loadingGeneration = -1;

    // Next pressed past the end of what's loaded. Only acted on in Update, on the framework thread.
    private volatile bool advanceWhenLoaded;

    public Playlist(Configuration config, XClient client, VideoPlayer player)
    {
        this.config = config;
        this.client = client;
        this.player = player;
        source = FeedSource.FromConfig(config);
    }

    public FeedSource Source => source;

    public int Index { get; private set; } = -1;
    public bool Loading
    {
        get
        {
            lock (sync)
                return loadingGeneration == generation;
        }
    }
    public string? Error { get; set; }
    public bool HasLoadedOnce { get; private set; }
    public bool ReachedEnd => reachedEnd;

    public IReadOnlyList<VideoItem> Snapshot()
    {
        lock (sync)
            return items.ToArray();
    }

    public VideoItem? Current
    {
        get
        {
            lock (sync)
                return Index >= 0 && Index < items.Count ? items[Index] : null;
        }
    }

    public int Count
    {
        get
        {
            lock (sync)
                return items.Count;
        }
    }

    public void Refresh()
    {
        fetchCts?.Cancel();
        source = FeedSource.FromConfig(config);
        player.Stop();
        lock (sync)
        {
            items.Clear();
            seenMedia.Clear();
            Index = -1;
            cursor = null;
            reachedEnd = false;
            generation++;
        }
        advanceWhenLoaded = false;
        Error = null;
        _ = FetchMoreAsync(playFirst: true);
    }

    public void Select(int index)
    {
        VideoItem item;
        lock (sync)
        {
            if (index < 0 || index >= items.Count)
                return;
            Index = index;
            item = items[index];
        }
        advanceWhenLoaded = false;
        player.Load(item.MediaUrl);
        MaybeLoadMore();
    }

    public void Next()
    {
        if (Index + 1 < Count)
        {
            Select(Index + 1);
        }
        else if (!reachedEnd)
        {
            advanceWhenLoaded = true;
            MaybeLoadMore(force: true);
        }
    }

    public void Previous()
    {
        // Past the first few seconds, "previous" restarts this video.
        if (player.TimeMs > 3000 || Index <= 0)
            player.Replay();
        else
            Select(Index - 1);
    }

    public void Update()
    {
        if (advanceWhenLoaded)
        {
            if (Index + 1 < Count)
                Select(Index + 1);
            else if (reachedEnd && !Loading)
                advanceWhenLoaded = false;
        }

        if (player.ConsumeError() is { } err)
        {
            Error = err;
            // With no working player every video would fail; don't race through the list.
            if (config.AutoAdvance && !player.Broken)
                Next();
        }

        if (!player.ConsumeEndReached())
            return;

        if (config.LoopCurrent)
            player.Replay();
        else if (config.AutoAdvance)
            Next();
    }

    public void LoadMore()
    {
        if (!Loading && !reachedEnd)
            _ = FetchMoreAsync(playFirst: false);
    }

    private void MaybeLoadMore(bool force = false)
    {
        if (Loading || reachedEnd)
            return;
        if (force || Count - Index - 1 < LoadMoreThreshold)
            _ = FetchMoreAsync(playFirst: force);
    }

    private async Task FetchMoreAsync(bool playFirst)
    {
        int gen;
        string? pageCursor;
        FeedSource from;
        CancellationToken ct;
        lock (sync)
        {
            // A Refresh bumps the generation, so a fetch for the old list doesn't block the new one.
            if (loadingGeneration == generation)
                return;
            loadingGeneration = gen = generation;
            pageCursor = cursor;
            from = source;
            fetchCts = new CancellationTokenSource();
            ct = fetchCts.Token;
        }

        try
        {
            var added = 0;
            // Searches are left alone: "from:someone" should give everything they posted.
            var cap = from.Kind == TimelineKind.Search ? 0 : config.MaxPerAccount;
            for (var page = 0; page < MaxPagesPerFetch && added == 0; page++)
            {
                var result = await client.FetchAsync(from, pageCursor, ct);
                lock (sync)
                {
                    if (gen != generation)
                        return;

                    var perAccount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var v in result.Videos)
                    {
                        if (seenMedia.Contains(v.MediaUrl))
                            continue;
                        if (cap > 0)
                        {
                            var who = v.RetweetedBy ?? v.Handle;
                            var n = perAccount.GetValueOrDefault(who);
                            if (n >= cap)
                                continue;
                            perAccount[who] = n + 1;
                        }
                        seenMedia.Add(v.MediaUrl);
                        items.Add(v);
                        added++;
                    }

                    if (result.BottomCursor == null || result.BottomCursor == pageCursor || result.TweetsSeen == 0)
                    {
                        reachedEnd = true;
                        cursor = result.BottomCursor;
                        break;
                    }
                    cursor = pageCursor = result.BottomCursor;
                }
            }

            if (gen != generation)
                return;
            HasLoadedOnce = true;
            Error = null;
            if (added == 0 && Count == 0)
                Error = from.Kind == TimelineKind.Search
                    ? "No videos found for that search."
                    : "No videos found in the newest posts on this timeline.";

            if (added > 0 && (playFirst || Index < 0))
                advanceWhenLoaded = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (gen == generation)
        {
            Error = e is XApiException ? e.Message : $"Fetching the timeline failed: {e.Message}";
            if (e is not XApiException)
                Plugin.Log.Error(e, "Timeline fetch failed");
        }
        catch (Exception)
        {
        }
        finally
        {
            lock (sync)
                if (loadingGeneration == gen)
                    loadingGeneration = -1;
        }
    }

    public void Dispose() => fetchCts?.Cancel();
}
