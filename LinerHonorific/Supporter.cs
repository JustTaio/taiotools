using System;
using System.IO;
using System.Text.Json;

namespace LinerHonorific;

// Honorific's gradients are supporter-only (an honour-system checkbox); only offered while
// IsSupporter is set in Honorific's own config file.
public static class Supporter
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);
    private static DateTime nextCheck = DateTime.MinValue;
    private static bool isSupporter;

    public static bool IsSupporter
    {
        get
        {
            if (DateTime.UtcNow >= nextCheck)
            {
                isSupporter = Read();
                nextCheck = DateTime.UtcNow + CheckInterval;
            }
            return isSupporter;
        }
    }

    public static void Recheck() => nextCheck = DateTime.MinValue;

    private static bool Read()
    {
        try
        {
            var dir = Plugin.PluginInterface.ConfigDirectory.Parent;
            if (dir == null) return false;
            var path = Path.Combine(dir.FullName, "Honorific.json");
            if (!File.Exists(path)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("IsSupporter", out var v) && v.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return isSupporter;  // the file may be mid-write
        }
    }
}

// In Honorific's order (Gradient/GradientSystem.cs ColourSets).
public static class GradientPresets
{
    public static readonly string[] Names =
    [
        "Pride Rainbow", "Transgender", "Lesbian", "Bisexual",
        "Black & White", "Black & Red", "Black & Blue", "Black & Yellow",
        "Black & Green", "Black & Pink", "Black & Cyan", "Cherry Blossom",
        "Golden", "Pastel Rainbow", "Dark Rainbow", "Non-binary",
    ];

    public static string Name(int i) => i >= 0 && i < Names.Length ? Names[i] : $"Preset {i}";
}
