using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SQLite;

namespace TimelineTheater;

public sealed record FirefoxProfile(string Name, string Directory, bool IsDefault);

public sealed record XCookies(string AuthToken, string Ct0, string ProfileName);

// Firefox keeps cookies unencrypted in cookies.sqlite. Under Wine the Linux home is reachable as Z:\.
public static class FirefoxCookies
{
    public static List<FirefoxProfile> FindProfiles()
    {
        var result = new List<FirefoxProfile>();
        foreach (var root in CandidateRoots().Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var ini = Path.Combine(root, "profiles.ini");
            if (!File.Exists(ini))
                continue;
            try
            {
                result.AddRange(ParseProfilesIni(root, File.ReadAllLines(ini)));
            }
            catch (Exception e)
            {
                Plugin.Log.Warning(e, $"Couldn't read {ini}");
            }
        }

        return result
            .Where(p => File.Exists(Path.Combine(p.Directory, "cookies.sqlite")))
            .GroupBy(p => p.Directory, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .OrderByDescending(p => p.IsDefault)
            .ToList();
    }

    public static XCookies? TryRead(string profileName, out string status)
    {
        var profiles = FindProfiles();
        if (profiles.Count == 0)
        {
            status = "No Firefox profile found.";
            return null;
        }

        var profile = string.IsNullOrWhiteSpace(profileName)
            ? profiles[0]
            : profiles.FirstOrDefault(p => p.Name == profileName);
        if (profile == null)
        {
            status = $"Firefox profile \"{profileName}\" not found.";
            return null;
        }

        // Firefox keeps the database open with recent writes in the -wal file; read a private copy of both.
        var temp = Path.Combine(Path.GetTempPath(), $"TimelineTheater-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var db = Path.Combine(temp, "cookies.sqlite");
            CopyShared(Path.Combine(profile.Directory, "cookies.sqlite"), db);
            var wal = Path.Combine(profile.Directory, "cookies.sqlite-wal");
            if (File.Exists(wal))
                CopyShared(wal, db + "-wal");

            var rows = new List<CookieRow>();
            using (var conn = new SQLiteConnection(db, SQLiteOpenFlags.ReadWrite))
            {
                // Raw statements, not conn.Query<T>: Dalamud's shared SQLite-net caches row types across plugin reloads.
                var stmt = SQLite3.Prepare2(conn.Handle,
                    "SELECT name, value, expiry FROM moz_cookies " +
                    "WHERE name IN ('auth_token', 'ct0') AND host IN ('.x.com', 'x.com') " +
                    "ORDER BY lastAccessed DESC");
                try
                {
                    while (SQLite3.Step(stmt) == SQLite3.Result.Row)
                        rows.Add(new CookieRow(SQLite3.ColumnString(stmt, 0), SQLite3.ColumnString(stmt, 1), SQLite3.ColumnInt64(stmt, 2)));
                }
                finally
                {
                    SQLite3.Finalize(stmt);
                }
            }

            var auth = Pick(rows, "auth_token");
            var ct0 = Pick(rows, "ct0");
            if (auth == null || ct0 == null)
            {
                status = $"No x.com login in Firefox profile \"{profile.Name}\". Log into x.com in Firefox.";
                return null;
            }

            status = $"Using the x.com login from Firefox profile \"{profile.Name}\".";
            return new XCookies(auth, ct0, profile.Name);
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "Reading Firefox cookies failed");
            status = $"Couldn't read Firefox's cookies: {e.Message}";
            return null;
        }
        finally
        {
            try
            {
                Directory.Delete(temp, true);
            }
            catch
            {
            }
        }
    }

    private static string? Pick(List<CookieRow> rows, string name)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return rows
            .Where(r => r.Name == name && !string.IsNullOrEmpty(r.Value))
            // Seconds, or milliseconds in newer Firefox versions.
            .Where(r => (r.Expiry > 100_000_000_000 ? r.Expiry / 1000 : r.Expiry) > now)
            .Select(r => r.Value)
            .FirstOrDefault();
    }

    private static void CopyShared(string from, string to)
    {
        using var src = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = File.Create(to);
        src.CopyTo(dst);
    }

    private static IEnumerable<string> CandidateRoots()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData))
            yield return Path.Combine(appData, "Mozilla", "Firefox");

        // Linux Firefox seen from inside Wine. Newer versions use ~/.config/mozilla.
        foreach (var home in LinuxHomes())
        {
            yield return Path.Combine(home, ".config", "mozilla", "firefox");
            yield return Path.Combine(home, ".mozilla", "firefox");
            yield return Path.Combine(home, ".var", "app", "org.mozilla.firefox", ".mozilla", "firefox");
            yield return Path.Combine(home, "snap", "firefox", "common", ".mozilla", "firefox");
        }
    }

    private static IEnumerable<string> LinuxHomes()
    {
        var wineHome = Environment.GetEnvironmentVariable("WINEHOMEDIR");
        if (!string.IsNullOrEmpty(wineHome))
            yield return wineHome.Replace(@"\??\", "");

        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrEmpty(home) && home.StartsWith('/'))
            yield return "Z:" + home.Replace('/', '\\');

        var user = Environment.GetEnvironmentVariable("USER");
        if (!string.IsNullOrEmpty(user))
            yield return $@"Z:\home\{user}";
    }

    private static IEnumerable<FirefoxProfile> ParseProfilesIni(string root, string[] lines)
    {
        // An [Install...] section's Default= names the profile Firefox actually opens; it beats Default=1.
        var sections = new List<(string Header, Dictionary<string, string> Values)>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
                sections.Add((line[1..^1], new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));
            else if (sections.Count > 0 && line.IndexOf('=') is var eq and > 0)
                sections[^1].Values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }

        var installDefault = sections
            .Where(s => s.Header.StartsWith("Install", StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Values.GetValueOrDefault("Default"))
            .FirstOrDefault(v => !string.IsNullOrEmpty(v));

        foreach (var (header, values) in sections)
        {
            if (!header.StartsWith("Profile", StringComparison.OrdinalIgnoreCase) || !values.TryGetValue("Path", out var path))
                continue;

            var relative = values.GetValueOrDefault("IsRelative", "1") == "1";
            var dir = relative
                ? Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))
                : (path.StartsWith('/') ? "Z:" + path.Replace('/', '\\') : path);
            var name = values.GetValueOrDefault("Name", path);
            var isDefault = installDefault != null
                ? string.Equals(installDefault, path, StringComparison.OrdinalIgnoreCase)
                : values.GetValueOrDefault("Default") == "1";
            yield return new FirefoxProfile(name, dir, isDefault);
        }
    }

    private sealed record CookieRow(string Name, string Value, long Expiry);
}
