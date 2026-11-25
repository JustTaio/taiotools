using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;

namespace MountTaxi;

internal sealed record MountInfo(uint Id, string Name, int Seats);

internal static class Mounts
{
    public const uint RouletteAction = 9;
    public const uint DismountAction = 23;

    private static List<MountInfo>? all;
    private static readonly Random Rng = new();

    public static IReadOnlyList<MountInfo> All => all ??= Plugin.DataManager.GetExcelSheet<Mount>()
        .Where(m => m.RowId != 0 && !m.Singular.IsEmpty)
        .Select(m => new MountInfo(m.RowId, Capitalise(m.Singular.ExtractText()), m.ExtraSeats + 1))
        .Where(m => m.Name.Length > 0)
        .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    public static unsafe bool IsUnlocked(uint id)
    {
        var ps = PlayerState.Instance();
        return ps != null && ps->IsMountUnlocked(id);
    }

    public static IEnumerable<MountInfo> Owned => All.Where(m => IsUnlocked(m.Id));

    public static MountInfo? Get(uint id) => All.FirstOrDefault(m => m.Id == id);

    public static int SeatsOf(uint id) => Get(id)?.Seats ?? 1;

    public static MountInfo? RandomBySeats(bool fourOrMore)
    {
        var pool = Owned.Where(m => fourOrMore ? m.Seats >= 4 : m.Seats == 2).ToList();
        return pool.Count == 0 ? null : pool[Rng.Next(pool.Count)];
    }

    public static unsafe bool Summon(uint? id)
    {
        var am = ActionManager.Instance();
        if (am == null)
            return false;

        var (type, action) = id is { } m ? (ActionType.Mount, m) : (ActionType.GeneralAction, RouletteAction);
        if (am->GetActionStatus(type, action) != 0)
            return false;
        return am->UseAction(type, action);
    }

    // While flying, the first use lands and the next gets off.
    public static unsafe bool Dismount()
    {
        var am = ActionManager.Instance();
        if (am == null || am->GetActionStatus(ActionType.GeneralAction, DismountAction) != 0)
            return false;
        return am->UseAction(ActionType.GeneralAction, DismountAction);
    }

    private static string Capitalise(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
