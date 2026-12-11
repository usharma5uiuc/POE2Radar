namespace POE2Radar.Core.Game;

/// <summary>One offset family's health: <see cref="Ok"/> = the committed (or overridden) offsets read a
/// value of the expected shape. <see cref="Code"/> is the OR code shown when it is not ok.</summary>
public sealed record FamilyResult(string Family, string Code, bool Ok, string Detail);

/// <summary>
/// Stage 1 offset health check: validates each drift-prone offset family by shape against the live game
/// (area code ASCII, level 1..100, entity map nodes reaching "Metadata/" paths, terrain self-consistency,
/// UiRoot self-reference, camera zoom 1.0, map element found). Read-only, returns data; the overlay and
/// Research decide how to print it. Searching for replacement offsets lives in Research.
/// </summary>
public static class OffsetHealth
{
    private static bool Plausible(nint p) => p >= 0x10000 && p < 0x7FFFFFFFFFFF;
    private static nint Ptr(MemoryReader r, nint a) => r.TryReadStruct<nint>(a, out var p) && Plausible(p) ? p : 0;

    public static bool AsciiCode(string s)
        => s.Length is >= 3 and <= 40 && s.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_' or '-');

    public static bool Printable(string s) => s.Length is >= 1 and <= 64 && s.All(c => c is >= ' ' and <= '~');

    public static string ReadStdWString(MemoryReader r, nint addr)
    {
        if (!r.TryReadStruct<int>(addr + 0x10, out var len) || len <= 0 || len > 1024) return string.Empty;
        if (len < 8) return r.ReadStringUtf16(addr, len);
        var p = Ptr(r, addr);
        return p == 0 ? string.Empty : r.ReadStringUtf16(p, len);
    }

    /// <summary>First "Metadata/..." path reachable from a std::map head within a few nodes, else "".</summary>
    public static string SampleEntityMetadata(MemoryReader r, nint head)
    {
        var node = Ptr(r, head + Poe2.StdMapNode.Parent);
        for (var i = 0; i < 24 && node != 0; i++)
        {
            var ent = Ptr(r, node + Poe2.StdMapNode.ValueEntityPtr);
            var details = ent == 0 ? 0 : Ptr(r, ent + Poe2.Entity.EntityDetailsPtr);
            if (details != 0)
            {
                var meta = ReadStdWString(r, details + Poe2.EntityDetails.Name);
                if (meta.StartsWith("Metadata/", StringComparison.Ordinal)) return meta;
            }
            node = Ptr(r, node + Poe2.StdMapNode.Left);
        }
        return string.Empty;
    }

    /// <summary>Area code + name through an AreaInfo pointer, or null when it is not a WorldAreas row.</summary>
    public static (string Code, string Name)? ReadAreaInfo(MemoryReader r, nint areaInstance, int off)
    {
        var info = Ptr(r, areaInstance + off);
        var codePtr = info == 0 ? 0 : Ptr(r, info + Poe2.AreaInfo.Code);
        if (codePtr == 0) return null;
        var code = r.ReadStringUtf16(codePtr, 40);
        if (!AsciiCode(code)) return null;
        var namePtr = Ptr(r, info + Poe2.AreaInfo.Name);
        return (code, namePtr == 0 ? "" : r.ReadStringUtf16(namePtr, 60));
    }

    /// <summary>Terrain struct at areaInstance+off is self-consistent (bytesPerRow*2 ~= tilesX*23, rows = tilesY*23).</summary>
    public static (long TilesX, long TilesY)? ReadTerrainShape(MemoryReader r, nint areaInstance, int off)
    {
        var b = areaInstance + off;
        if (!r.TryReadStruct<long>(b + Poe2.Terrain.TotalTiles, out var tx) || !r.TryReadStruct<long>(b + Poe2.Terrain.TotalTiles + 8, out var ty)) return null;
        if (tx is < 1 or > 4096 || ty is < 1 or > 4096) return null;
        var st = Ptr(r, b + Poe2.Terrain.GridWalkableData);
        if (st == 0 || !r.TryReadStruct<nint>(b + Poe2.Terrain.GridWalkableData + 8, out var en) || en <= st) return null;
        var bytes = (long)(en - st);
        if (!r.TryReadStruct<int>(b + Poe2.Terrain.BytesPerRow, out var bpr) || bpr is < 4 or > 8192) return null;
        var ok = Math.Abs(bpr * 2L - tx * Poe2.Terrain.TileGridCells) <= 1 && bytes % bpr == 0
                 && bytes / bpr == ty * Poe2.Terrain.TileGridCells;
        return ok ? (tx, ty) : null;
    }

    /// <summary>{head, size} at areaInstance+off is an entity std::map: size sane and a node reaches a Metadata/ path.</summary>
    public static (int Size, string Sample)? ReadEntityMap(MemoryReader r, nint areaInstance, int off, bool requireSample)
    {
        var head = Ptr(r, areaInstance + off);
        if (head == 0 || !r.TryReadStruct<int>(areaInstance + off + 8, out var size) || size is < 0 or > 100000) return null;
        var sample = size > 0 ? SampleEntityMetadata(r, head) : "";
        if (requireSample && sample.Length == 0) return null;
        return (size, sample);
    }

    public static IReadOnlyList<FamilyResult> Check(MemoryReader r, nint gameStateSlot)
    {
        var res = new List<FamilyResult>();
        var live = new Poe2Live(r, gameStateSlot);
        if (!live.TryResolve(out var igs, out var ai, out var lp))
        {
            res.Add(new("Chain", "OR-020", false, live.DescribeResolveFailure()));
            return res;
        }
        res.Add(new("Chain", "OR-020", true, $"LocalPlayer +0x{Poe2.AreaInstance.LocalPlayer:X} -> 0x{lp:X}"));

        var info = ReadAreaInfo(r, ai, Poe2.AreaInstance.AreaInfoPtr);
        res.Add(new("AreaInfo", "OR-030", info is not null,
            info is { } i ? $"+0x{Poe2.AreaInstance.AreaInfoPtr:X} code '{i.Code}' name '{i.Name}'"
                          : $"+0x{Poe2.AreaInstance.AreaInfoPtr:X} does not lead to an ASCII area code"));

        r.TryReadStruct<byte>(ai + Poe2.AreaInstance.CurrentAreaLevel, out var level);
        res.Add(new("AreaLevel", "OR-030", level is >= 1 and <= 100, $"+0x{Poe2.AreaInstance.CurrentAreaLevel:X} = {level}"));

        r.TryReadStruct<uint>(ai + Poe2.AreaInstance.CurrentAreaHash, out var h1);
        Thread.Sleep(50);
        r.TryReadStruct<uint>(ai + Poe2.AreaInstance.CurrentAreaHash, out var h2);
        res.Add(new("AreaHash", "OR-030", h1 != 0 && h1 != 0xFFFFFFFF && h1 == h2,
            $"+0x{Poe2.AreaInstance.CurrentAreaHash:X} = 0x{h1:X8}{(h1 != h2 ? $" then 0x{h2:X8} (unstable)" : "")}"));

        var awake = ReadEntityMap(r, ai, Poe2.AreaInstance.AwakeEntities, requireSample: true);
        var sleeping = ReadEntityMap(r, ai, Poe2.AreaInstance.SleepingEntities, requireSample: false);
        res.Add(new("Entities", "OR-030", awake is not null && sleeping is not null,
            $"Awake +0x{Poe2.AreaInstance.AwakeEntities:X} {(awake is { } a ? $"size {a.Size}, e.g. {a.Sample}" : "not an entity map")}; " +
            $"Sleeping +0x{Poe2.AreaInstance.SleepingEntities:X} {(sleeping is { } s ? $"size {s.Size}" : "not a map")}"));

        var terrain = ReadTerrainShape(r, ai, Poe2.AreaInstance.TerrainMetadata);
        res.Add(new("Terrain", "OR-030", terrain is not null,
            $"+0x{Poe2.AreaInstance.TerrainMetadata:X} " + (terrain is { } t ? $"{t.TilesX}x{t.TilesY} tiles, consistent" : "inconsistent tile/grid sizes")));

        var sd = Ptr(r, ai + Poe2.AreaInstance.ServerDataPtr);
        var league = sd == 0 ? "" : ReadStdWString(r, sd + Poe2.ServerData.League);
        res.Add(new("ServerData", "OR-030", league.Length > 0 && Printable(league),
            $"+0x{Poe2.AreaInstance.ServerDataPtr:X} league '{league}'"));

        var ui = Ptr(r, igs + Poe2.InGameState.UiRoot);
        res.Add(new("UiRoot", "OR-030", ui != 0 && Ptr(r, ui + Poe2.UiElement.Self) == ui,
            $"InGameState +0x{Poe2.InGameState.UiRoot:X} -> 0x{ui:X} {(ui != 0 && Ptr(r, ui + Poe2.UiElement.Self) == ui ? "self-ref" : "no self-ref")}"));

        var cam = Ptr(r, igs + Poe2.InGameState.Camera);
        var zoom = 0f;
        var camOk = cam != 0 && r.TryReadStruct(cam + Poe2.Camera.Zoom, out zoom) && Math.Abs(zoom - 1f) < 0.001f;
        res.Add(new("Camera", "OR-030", camOk, $"InGameState +0x{Poe2.InGameState.Camera:X} zoom {zoom}"));

        var map = live.ReadMap(igs, ai);
        res.Add(new("Map", "OR-040", map.Zoom > 0,
            map.Zoom > 0 ? $"map element found (zoom {map.Zoom}, open={map.IsVisible})"
                         : $"no UI element with DefaultShift (0,-20) at +0x{Poe2.MapUiElement.DefaultShift:X}"));
        return res;
    }
}
