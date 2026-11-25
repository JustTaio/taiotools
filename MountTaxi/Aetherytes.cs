using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using Map = Lumina.Excel.Sheets.Map;

namespace MountTaxi;

internal sealed record AetherytePoint(uint Id, uint TerritoryId, Vector2 Position, bool IsMain, byte Group, string Name);

internal sealed record Route(AetherytePoint Teleport, AetherytePoint? Shard, float DistanceToFlag)
{
    public AetherytePoint Landing => Shard ?? Teleport;
}

internal static class Aetherytes
{
    private static List<AetherytePoint>? all;

    public static IReadOnlyList<AetherytePoint> All => all ??= Load();

    public static unsafe Route? Nearest(uint territoryId, Vector2 flag)
    {
        var ui = UIState.Instance();
        if (ui == null)
            return null;

        Route? best = null;
        foreach (var a in All)
        {
            if (a.TerritoryId != territoryId || !ui->IsAetheryteUnlocked(a.Id))
                continue;

            Route route;
            if (a.IsMain)
            {
                route = new Route(a, null, Vector2.Distance(a.Position, flag));
            }
            else
            {
                var main = MainCrystal(a.Group);
                if (main == null || !ui->IsAetheryteUnlocked(main.Id))
                    continue;
                route = new Route(main, a, Vector2.Distance(a.Position, flag));
            }

            // Prefer a plain teleport over a teleport + aethernet hop that only saves a few yalms.
            var distance = route.Shard == null ? route.DistanceToFlag : route.DistanceToFlag + 20f;
            var bestDistance = best == null ? float.MaxValue : best.Shard == null ? best.DistanceToFlag : best.DistanceToFlag + 20f;
            if (distance < bestDistance)
                best = route;
        }
        return best;
    }

    private static AetherytePoint? MainCrystal(byte group) =>
        group == 0 ? null : All.FirstOrDefault(a => a.IsMain && a.Group == group);

    private const byte AetheryteMarker = 3;
    private const byte AethernetMarker = 4;

    private static List<AetherytePoint> Load()
    {
        var result = new List<AetherytePoint>();
        var positions = IndexMarkers();

        foreach (var row in Plugin.DataManager.GetExcelSheet<Aetheryte>())
        {
            if (row.Territory.RowId == 0 || row.Invisible)
                continue;
            // Shards in no aethernet network can't be reached by Lifestream's aethernet.
            if (!row.IsAetheryte && row.AethernetGroup == 0)
                continue;

            var key = row.IsAetheryte
                ? (AetheryteMarker, row.RowId, row.Territory.RowId)
                : (AethernetMarker, row.AethernetName.RowId, row.Territory.RowId);
            if (!positions.TryGetValue(key, out var position))
                continue;

            var name = row.IsAetheryte
                ? row.PlaceName.ValueNullable?.Name.ExtractText() ?? ""
                : row.AethernetName.ValueNullable?.Name.ExtractText() ?? "";

            result.Add(new AetherytePoint(row.RowId, row.Territory.RowId, position, row.IsAetheryte, row.AethernetGroup, name));
        }

        Plugin.Log.Debug($"Loaded {result.Count} aetherytes and aethernet shards.");
        return result;
    }

    // Markers are in 2048px map texture space, so each is converted back with its own map's scale and offset.
    // The Aetheryte sheet's Level column holds layout IDs, not Level rows, so it can't be used.
    private static Dictionary<(byte, uint, uint), Vector2> IndexMarkers()
    {
        var index = new Dictionary<(byte, uint, uint), Vector2>();
        var markers = Plugin.DataManager.GetSubrowExcelSheet<MapMarker>();

        foreach (var map in Plugin.DataManager.GetExcelSheet<Map>())
        {
            if (map.TerritoryType.RowId == 0 || map.SizeFactor == 0 || !markers.TryGetRow(map.MapMarkerRange, out var list))
                continue;

            var scale = map.SizeFactor / 100f;
            foreach (var m in list)
            {
                if (m.DataType is not (AetheryteMarker or AethernetMarker))
                    continue;
                var world = new Vector2((m.X - 1024f) / scale - map.OffsetX, (m.Y - 1024f) / scale - map.OffsetY);
                index.TryAdd((m.DataType, m.DataKey.RowId, map.TerritoryType.RowId), world);
            }
        }
        return index;
    }
}
