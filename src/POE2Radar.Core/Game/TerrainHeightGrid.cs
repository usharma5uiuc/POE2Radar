using POE2Radar.Core.Pathfinding;

namespace POE2Radar.Core.Game;

/// <summary>
/// Per-cell terrain height used by the map overlay (ported from the MIT-licensed community POE2Radar fork). Ported from GameHelper2
/// <c>AreaInstance.GetTerrainHeight</c> + Radar <c>GenerateMapTexture</c>:
/// <c>height = (TileHeight * TileHeightMultiplier + subTile) * 7.8125 * -1</c>,
/// then walkable pixels are shifted <c>(x - hPx, y - hPx)</c> before the isometric quad
/// is drawn with <c>deltaZ = -player.TerrainHeight</c>.
/// </summary>
public static class TerrainHeightGrid
{
    public const int RotationSelectorLen = 9;
    public const int RotatorHelperLen = 25;
    private const int SelectorLeaDisp = 17;
    private const int SelectorLeaInstrLen = 21;

    private static readonly object TablesLock = new();
    private static byte[]? _selector;
    private static byte[]? _helper;
    private static bool _scanned;

    /// <summary>GH2 Radar: <c>(int)(gridHeight / (WorldToGridConvertor * 2))</c> pixel shift.</summary>
    public static int HeightToPixelShift(float gridHeight)
        => (int)(gridHeight / (GridConstants.GridToWorld * 2f));

    /// <summary>
    /// Load the 9-byte rotation selector and 25-byte rotator helper from the game's .text RIP LEAs.
    /// Cached for the process lifetime. Returns false when the AOB misses (subtile rotation then skipped).
    /// </summary>
    public static bool TryReadRotationTables(ProcessHandle process, MemoryReader reader, out byte[] selector, out byte[] helper)
    {
        lock (TablesLock)
        {
            if (_scanned)
            {
                selector = _selector ?? [];
                helper = _helper ?? [];
                return selector.Length == RotationSelectorLen && helper.Length == RotatorHelperLen
                       && selector.Any(b => b != 0);
            }

            _scanned = true;
            selector = [];
            helper = [];
            foreach (var (sectionBase, bytes) in AobScanner.ReadExecutableSections(process, reader))
            {
                var matches = AobScanner.FindPattern(bytes, AobPatterns.TerrainRotatorFunction.Bytes);
                foreach (var matchOffset in matches)
                {
                    var selAddr = AobScanner.ResolveRipRelative(sectionBase, matchOffset, SelectorLeaDisp, SelectorLeaInstrLen, bytes);
                    var helpAddr = AobScanner.ResolveRipRelative(sectionBase, matchOffset,
                        AobPatterns.TerrainRotatorFunction.DispOffset, AobPatterns.TerrainRotatorFunction.InstrLen, bytes);
                    if (selAddr == 0 || helpAddr == 0) continue;
                    var sel = new byte[RotationSelectorLen];
                    var help = new byte[RotatorHelperLen];
                    if (reader.TryReadBytes(selAddr, sel) != sel.Length) continue;
                    if (reader.TryReadBytes(helpAddr, help) != help.Length) continue;
                    _selector = sel;
                    _helper = help;
                    selector = sel;
                    helper = help;
                    return sel.Any(b => b != 0);
                }
            }

            _selector = [];
            _helper = [];
            return false;
        }
    }

    /// <summary>
    /// Flat <c>y * width + x</c> grid of GH2 world-height values, or null when the tile grid is unreadable.
    /// Width/height must match the walkable bitmap.
    /// </summary>
    public static float[]? TryBuild(MemoryReader reader, nint areaInstance, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        var terrain = areaInstance + Poe2.AreaInstance.TerrainMetadata;
        if (!reader.TryReadStruct<long>(terrain + Poe2.Terrain.TotalTiles, out var tilesX) || tilesX <= 0) return null;
        if (!reader.TryReadStruct<long>(terrain + Poe2.Terrain.TotalTiles + 8, out var tilesY) || tilesY <= 0) return null;
        if (!reader.TryReadStruct<short>(terrain + Poe2.Terrain.TileHeightMultiplier, out var tileMul)) return null;

        var cell = Poe2.Terrain.TileGridCells;
        var ghW = (int)tilesX * cell;
        var ghH = (int)tilesY * cell;
        if (ghW <= 0 || ghH <= 0) return null;

        var first = reader.TryReadStruct<nint>(terrain + Poe2.Terrain.TileDetailsPtr, out var fp) ? fp : 0;
        if (first == 0 || !reader.TryReadStruct<nint>(terrain + Poe2.Terrain.TileDetailsPtr + 8, out var last) || last == 0)
            return null;
        var tileCount = ((long)last - (long)first) / Poe2.TileStructureSize;
        if (tileCount != tilesX * tilesY || tileCount is <= 0 or > 1_000_000) return null;

        var tileHeights = new short[tileCount];
        var rotations = new byte[tileCount];
        var subPtrs = new nint[tileCount];
        for (long i = 0; i < tileCount; i++)
        {
            var tile = first + (nint)(i * Poe2.TileStructureSize);
            if (!reader.TryReadStruct<nint>(tile + Poe2.TileStructure.SubTileDetailsPtr, out subPtrs[i])) continue;
            reader.TryReadStruct<short>(tile + Poe2.TileStructure.TileHeight, out tileHeights[i]);
            reader.TryReadStruct<byte>(tile + Poe2.TileStructure.RotationSelector, out rotations[i]);
        }

        var subCache = new Dictionary<nint, sbyte[]>();
        foreach (var ptr in subPtrs)
        {
            if (ptr == 0 || subCache.ContainsKey(ptr)) continue;
            subCache[ptr] = ReadSubTileHeights(reader, ptr);
        }

        TryReadRotationTables(reader.Process, reader, out var rotationHelper, out var rotatorMetrixHelper);
        var rotateSubtiles = rotationHelper.Length == RotationSelectorLen
                             && rotatorMetrixHelper.Length == RotatorHelperLen
                             && rotationHelper.Any(b => b != 0);

        var result = new float[width * height];
        var tilesXi = (int)tilesX;
        var fillW = Math.Min(width, ghW);
        var fillH = Math.Min(height, ghH);
        Parallel.For(0, fillH, y =>
        {
            for (var x = 0; x < fillW; x++)
            {
                var tileIndex = (y / cell) * tilesXi + (x / cell);
                if ((uint)tileIndex >= (uint)tileCount) continue;
                var subTileHeight = 0;
                if (rotateSubtiles && subCache.TryGetValue(subPtrs[tileIndex], out var subArr))
                    subTileHeight = RotatedSubTileHeight(subArr, rotations[tileIndex], rotationHelper, rotatorMetrixHelper,
                        x % cell, y % cell);
                var h = tileHeights[tileIndex] * (float)tileMul + subTileHeight;
                result[y * width + x] = h * Poe2.Terrain.TileHeightFinalMultiplier * -1f;
            }
        });
        return result;
    }

    public static int GetSubTerrainHeight(sbyte[] arr, int y, int x)
    {
        if ((uint)x >= (uint)Poe2.Terrain.TileGridCells || (uint)y >= (uint)Poe2.Terrain.TileGridCells) return 0;
        if (arr.Length == 0) return 0;
        var index = y * Poe2.Terrain.TileGridCells + x;
        return arr.Length switch
        {
            0x01 => arr[0],
            0x45 => arr[(byte)arr[(index >> 3) + 2] >> ((index & 7) << 0) & 0x01],
            0x89 => arr[(byte)arr[(index >> 2) + 4] >> ((index & 3) << 1) & 0x03],
            0x119 => arr[(byte)arr[(index >> 1) + 16] >> ((index & 1) << 2) & 0x0F],
            _ => index < arr.Length ? arr[index] : 0,
        };
    }

    private static int RotatedSubTileHeight(sbyte[] subArr, byte rotationSelector, byte[] rotationHelper, byte[] rotatorMetrixHelper,
        int gridXremaining, int gridYremaining)
    {
        var rotationSelected = rotationSelector < rotationHelper.Length
            ? rotationHelper[rotationSelector] * 3 : 24;
        if (rotationSelected > 24) rotationSelected = 24;

        var rotatorMetrix = new int[4]
        {
            Poe2.Terrain.TileGridCells - gridXremaining - 1,
            gridXremaining,
            Poe2.Terrain.TileGridCells - gridYremaining - 1,
            gridYremaining,
        };

        int rotatedX0 = rotatorMetrixHelper[rotationSelected];
        int rotatedX1 = rotatorMetrixHelper[rotationSelected + 1];
        int rotatedY0 = rotatorMetrixHelper[rotationSelected + 2];
        var rotatedY1 = rotatedX0 == 0 ? 2 : 0;
        var finalRotatedX = rotatorMetrix[rotatedX0 * 2 + rotatedX1];
        var finalRotatedY = rotatorMetrix[rotatedY0 + rotatedY1];
        return GetSubTerrainHeight(subArr, finalRotatedY, finalRotatedX);
    }

    private static sbyte[] ReadSubTileHeights(MemoryReader reader, nint subTileDetails)
    {
        var vecFirst = reader.TryReadStruct<nint>(subTileDetails, out var f) ? f : 0;
        if (vecFirst == 0 || !reader.TryReadStruct<nint>(subTileDetails + 8, out var vecLast) || vecLast == 0)
            return [];
        var n = (long)vecLast - (long)vecFirst;
        if (n is <= 0 or > 4096) return [];
        var raw = new byte[n];
        if (reader.TryReadBytes(vecFirst, raw) != raw.Length) return [];
        var signed = new sbyte[raw.Length];
        Buffer.BlockCopy(raw, 0, signed, 0, raw.Length);
        return signed;
    }
}
