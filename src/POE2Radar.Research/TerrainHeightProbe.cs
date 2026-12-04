using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

/// <summary>
/// <c>--terrain-height</c>: validates the height-adjusted terrain inputs (adapted from the MIT community fork):
/// tile height multiplier, the player's Render.TerrainHeight, the rotation-table AOB, and the per-cell height
/// at the player vs Render.TerrainHeight (they should be close on flat ground).
/// </summary>
internal static class TerrainHeightProbe
{
    public static int Run(ProcessHandle process, MemoryReader reader)
    {
        nint slot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, reader, pat).Distinct())
                if (slot == 0 && new Poe2Live(reader, s).TryResolve(out _, out _, out _)) slot = s;
        if (slot == 0) { Console.Error.WriteLine("Could not resolve chain (in game?)."); return 1; }

        var live = new Poe2Live(reader, slot);
        if (!live.TryResolve(out _, out var ai, out var lp)) { Console.Error.WriteLine("not in game"); return 1; }
        var grid = live.PlayerGrid(lp);
        var terrainH = live.PlayerTerrainHeight(lp);

        var terrain = ai + Poe2.AreaInstance.TerrainMetadata;
        reader.TryReadStruct<long>(terrain + Poe2.Terrain.TotalTiles, out var tilesX);
        reader.TryReadStruct<long>(terrain + Poe2.Terrain.TotalTiles + 8, out var tilesY);
        reader.TryReadStruct<short>(terrain + Poe2.Terrain.TileHeightMultiplier, out var mul);
        Console.WriteLine($"tiles={tilesX}x{tilesY}  TileHeightMultiplier(+0x{Poe2.Terrain.TileHeightMultiplier:X})={mul}");
        Console.WriteLine($"Render.TerrainHeight(+0x{Poe2.Render.TerrainHeight:X}) = {terrainH:F2}");

        var haveRot = TerrainHeightGrid.TryReadRotationTables(process, reader, out var sel, out var help);
        Console.WriteLine($"rotation AOB hit={haveRot}  selector=[{string.Join(' ', sel.Select(b => b.ToString("X2")))}]  helperLen={help.Length}");

        var data = live.Terrain(ai);
        if (data is null || grid is null) { Console.Error.WriteLine("terrain or player grid unread"); return 1; }
        var heights = live.TerrainHeights(ai, data.Width, data.Height);
        Console.WriteLine($"walkable {data.Width}x{data.Height}  heights={(heights is null ? "null" : "ok")}");
        if (heights is null) return 1;

        var (px, py) = ((int)grid.Value.X, (int)grid.Value.Y);
        if (px >= 0 && py >= 0 && px < data.Width && py < data.Height)
        {
            var cellH = heights[py * data.Width + px];
            Console.WriteLine($"height at player = {cellH:F2}  vs Render.TerrainHeight {terrainH:F2}  (delta {terrainH - cellH:F2})");
            Console.WriteLine($"pixel shift at player = {TerrainHeightGrid.HeightToPixelShift(cellH)}");
        }
        Console.WriteLine($"height range {heights.Min():F1} .. {heights.Max():F1}");
        return 0;
    }
}
