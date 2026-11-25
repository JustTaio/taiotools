using System;
using System.IO;
using System.Text.Json;

namespace LinerHonorific;

public sealed record Track(string Status, string Title, string Artist, string Album, long Updated);

public sealed class NowPlaying
{
    // The helper rewrites the file at least every 10 s.
    private const int StaleSeconds = 30;

    private readonly Configuration config;

    public NowPlaying(Configuration config) => this.config = config;

    public Track? Last { get; private set; }
    public string? Error { get; private set; }

    public string ResolvedPath =>
        string.IsNullOrWhiteSpace(config.NowPlayingPath) ? DefaultPath() : config.NowPlayingPath.Trim();

    public bool IsFresh => Last is { } t && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - t.Updated <= StaleSeconds;

    public bool IsPlaying => IsFresh && Last!.Status == "Playing" && Last.Title.Length > 0;

    public void Refresh()
    {
        try
        {
            var path = ResolvedPath;
            if (!File.Exists(path))
            {
                Last = null;
                Error = "file not found";
                return;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            Last = new Track(
                Str(root, "status"),
                Str(root, "title"),
                Str(root, "artist"),
                Str(root, "album"),
                root.TryGetProperty("updated", out var u) && u.TryGetInt64(out var v) ? v : 0);
            Error = null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // The helper swaps the file in with a rename, so this is rare; keep the last good read.
            Error = ex.Message;
        }
    }

    private static string Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

    // Wine maps Z:\ to / and passes $HOME through.
    private static string DefaultPath()
    {
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrEmpty(state) || !state.StartsWith('/'))
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrEmpty(home) || !home.StartsWith('/'))
                home = "/home/" + Environment.UserName;
            state = home.TrimEnd('/') + "/.local/state";
        }
        return "Z:" + (state.TrimEnd('/') + "/liner-nowplaying.json").Replace('/', '\\');
    }
}
