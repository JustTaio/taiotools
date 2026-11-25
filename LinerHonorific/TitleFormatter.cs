using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LinerHonorific;

// When too long, optional parts with {artist} go first, then {album}, then the text is cut with "…".
public static partial class TitleFormatter
{
    public const int MaxLength = 32; // Honorific's Plugin.MaxTitleLength (UTF-16 units)

    // Liner reports this as the album when a track has none.
    private const string PlaceholderAlbum = "Liner";

    private sealed record Segment(string Text, bool Optional);

    public static string Format(string template, Track track)
    {
        var values = new Dictionary<string, string>
        {
            ["title"] = Clean(track.Title),
            ["artist"] = Clean(track.Artist),
            ["album"] = track.Album == PlaceholderAlbum ? "" : Clean(track.Album),
        };
        var segments = Parse(template);

        var result = Render(segments, values, dropArtist: false, dropAlbum: false);
        if (result.Length > MaxLength)
            result = Render(segments, values, dropArtist: true, dropAlbum: false);
        if (result.Length > MaxLength)
            result = Render(segments, values, dropArtist: true, dropAlbum: true);
        return Truncate(result);
    }

    private static List<Segment> Parse(string template)
    {
        var segments = new List<Segment>();
        var sb = new StringBuilder();
        var inOptional = false;
        foreach (var c in template)
        {
            if (c == '[' && !inOptional || c == ']' && inOptional)
            {
                if (sb.Length > 0) segments.Add(new Segment(sb.ToString(), inOptional));
                sb.Clear();
                inOptional = c == '[';
            }
            else
            {
                sb.Append(c);
            }
        }
        if (sb.Length > 0) segments.Add(new Segment(sb.ToString(), inOptional));
        return segments;
    }

    private static string Render(List<Segment> segments, Dictionary<string, string> values, bool dropArtist, bool dropAlbum)
    {
        var sb = new StringBuilder();
        foreach (var seg in segments)
        {
            if (seg.Optional)
            {
                var names = Placeholder().Matches(seg.Text).Select(m => m.Groups[1].Value.ToLowerInvariant()).ToList();
                if (names.Any(n => values.TryGetValue(n, out var v) && v.Length == 0)) continue;
                if (dropArtist && names.Contains("artist")) continue;
                if (dropAlbum && names.Contains("album")) continue;
            }
            sb.Append(Placeholder().Replace(seg.Text, m =>
                values.TryGetValue(m.Groups[1].Value.ToLowerInvariant(), out var v) ? v : m.Value));
        }
        return Whitespace().Replace(sb.ToString(), " ").Trim();
    }

    // Honorific rejects control characters.
    private static string Clean(string s) =>
        Whitespace().Replace(new string(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray()), " ").Trim();

    private static string Truncate(string s)
    {
        if (s.Length <= MaxLength) return s;
        var cut = MaxLength - 1;
        if (char.IsHighSurrogate(s[cut - 1])) cut--; // don't split an emoji / astral character
        return s[..cut].TrimEnd() + "…";
    }

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
