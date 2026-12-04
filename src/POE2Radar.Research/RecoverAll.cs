using System.Text.Json;
using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

/// <summary>
/// <c>--recover-all [--json] [--write-override] [--config DIR]</c>: chain recovery, then a shape search for
/// every offset family the health check fails, then a final health check with the candidates applied.
/// Prints old -> new per offset and paste-ready Poe2Offsets.cs lines. <c>--json</c> ends with one
/// "@@JSON {...}" line for the overlay's Recover button. <c>--write-override</c> asks y/N, then writes
/// config/offsets_override.json. Read-only toward the game.
/// </summary>
internal static class RecoverAll
{
    private sealed record Change(string Key, int Old, int New, string Evidence);
    private sealed record Unresolved(string Code, string Family, string Detail);

    private static bool Plausible(nint p) => p >= 0x10000 && p < 0x7FFFFFFFFFFF;
    private static nint Ptr(MemoryReader r, nint a) => r.TryReadStruct<nint>(a, out var p) && Plausible(p) ? p : 0;

    public static string DefaultConfigDir()
    {
        // Published layout: publish\research\POE2Radar.Research.exe next to publish\config.
        var up = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "config"));
        return Directory.Exists(up) ? up : Path.Combine(AppContext.BaseDirectory, "config");
    }

    public static int Run(ProcessHandle process, MemoryReader reader, bool json, bool writeOverride, string configDir)
    {
        var build = OffsetOverrides.BuildStamp(process, reader);
        var overridePath = Path.Combine(configDir, OffsetOverrides.FileName);
        foreach (var l in OffsetOverrides.Apply(overridePath, build)) Console.WriteLine(l);
        var start = OffsetOverrides.Fields.ToDictionary(f => f.Key, f => f.Value.Get());
        var changes = new Dictionary<string, Change>();
        var unresolved = new List<Unresolved>();
        string? proposedPattern = null;
        var patternCode = "ok";

        void Set(string key, int value, string evidence)
        {
            OffsetOverrides.Fields[key].Set(value);
            if (value != start[key]) changes[key] = new(key, start[key], value, evidence);
            else changes.Remove(key);
        }

        Console.WriteLine($"\n=== RECOVER ALL (build {build}) ===\n");

        // ── 1. GameState slot + chain ──
        var strictSlots = AobPatterns.GameStateRefs
            .SelectMany(p => AobScanner.ScanForResolvedAddresses(process, reader, p)).Distinct().ToList();
        var slot = strictSlots.FirstOrDefault(s => new Poe2Live(reader, s).TryResolve(out _, out _, out _));
        if (slot == 0)
        {
            var roots = Recovery.Roots(process, reader, out var relaxed);
            Console.WriteLine($"Strict pattern slots: {strictSlots.Count}; relaxed matches {relaxed}, GameState-shaped {roots.Count}.");
            if (strictSlots.Count == 0 && roots.Count > 0)
            {
                // OR-011: the strict pattern died but the relaxed cmp shape still finds GameState. Propose the
                // bytes actually at the site, with the rel32 wildcarded.
                var site = new byte[9];
                reader.TryReadBytes(roots[0].Site, site);
                proposedPattern = string.Join(" ", site.Select((b, i) => i is >= 3 and <= 6 ? "??" : b.ToString("X2")));
                patternCode = "OR-011";
            }
            if (Recovery.BruteForce(reader, roots) is { } hit)
            {
                Set("InGameState.AreaInstanceData", hit.AiOff, $"brute-force via {hit.Src}, player {hit.Meta}");
                var shift = hit.LpOff - Poe2.AreaInstance.LocalPlayer;
                Set("AreaInstance.LocalPlayer", hit.LpOff, "brute-force: Metadata/Characters/ entity");
                // ServerData sat 0x20 below LocalPlayer in every patch so far; validated by the health check below.
                Set("AreaInstance.ServerDataPtr", Poe2.AreaInstance.ServerDataPtr + shift, $"moved with LocalPlayer ({(shift >= 0 ? "+" : "-")}0x{Math.Abs(shift):X})");
                slot = hit.Slot;
            }
            else
            {
                if (roots.Count == 0) patternCode = "OR-010";
                unresolved.Add(new(roots.Count == 0 ? "OR-010" : "OR-021", "Chain",
                    roots.Count == 0 ? "no GameState-shaped slot from the relaxed scan" : "no LocalPlayer-shaped entity under any InGameState candidate"));
                return Finish(json, writeOverride, overridePath, build, slot, changes, unresolved, patternCode, proposedPattern, reader, null);
            }
        }

        var live = new Poe2Live(reader, slot);
        live.TryResolve(out var igs, out var ai, out var lp);
        var health = OffsetHealth.Check(reader, slot);
        bool Failing(string family) => health.Any(f => f.Family == family && !f.Ok);

        // ── 2. Shape searches for each failing family (nearest candidate to the current value wins) ──
        if (Failing("AreaInfo"))
        {
            var c = Nearest(Enumerable.Range(0, 0x81).Select(i => i * 8), Poe2.AreaInstance.AreaInfoPtr,
                off => OffsetHealth.ReadAreaInfo(reader, ai, off) is not null);
            if (c is { } off)
            {
                var shift = off - Poe2.AreaInstance.AreaInfoPtr;
                Set("AreaInstance.AreaInfoPtr", off, $"area code '{OffsetHealth.ReadAreaInfo(reader, ai, off)!.Value.Code}'");
                // Level and hash moved with AreaInfo in the 2026-09 and 2026-11 patches; validated below.
                if (Failing("AreaLevel")) Set("AreaInstance.CurrentAreaLevel", Poe2.AreaInstance.CurrentAreaLevel + shift, "moved with AreaInfoPtr");
                if (Failing("AreaHash")) Set("AreaInstance.CurrentAreaHash", Poe2.AreaInstance.CurrentAreaHash + shift, "moved with AreaInfoPtr");
            }
        }
        if (Failing("Entities"))
        {
            var c = Nearest(Enumerable.Range(0xC0, 0x80).Select(i => i * 8), Poe2.AreaInstance.AwakeEntities,
                off => OffsetHealth.ReadEntityMap(reader, ai, off, true) is not null
                       && OffsetHealth.ReadEntityMap(reader, ai, off + 0x10, false) is not null);
            if (c is { } off)
            {
                Set("AreaInstance.AwakeEntities", off, $"entity map, e.g. {OffsetHealth.ReadEntityMap(reader, ai, off, true)!.Value.Sample}");
                Set("AreaInstance.SleepingEntities", off + 0x10, "next map (+0x10)");
            }
        }
        if (Failing("Terrain"))
        {
            var c = Nearest(Enumerable.Range(0xE0, 0xA0).Select(i => i * 8), Poe2.AreaInstance.TerrainMetadata,
                off => OffsetHealth.ReadTerrainShape(reader, ai, off) is not null);
            if (c is { } off) Set("AreaInstance.TerrainMetadata", off, $"terrain {OffsetHealth.ReadTerrainShape(reader, ai, off)!.Value.TilesX}x{OffsetHealth.ReadTerrainShape(reader, ai, off)!.Value.TilesY} tiles, consistent");
        }
        if (Failing("ServerData"))
        {
            var c = Nearest(Enumerable.Range(0x80, 0x80).Select(i => i * 8), Poe2.AreaInstance.ServerDataPtr, off =>
            {
                var sd = Ptr(reader, ai + off);
                var league = sd == 0 ? "" : OffsetHealth.ReadStdWString(reader, sd + Poe2.ServerData.League);
                return league.Length > 0 && OffsetHealth.Printable(league);
            });
            if (c is { } off) Set("AreaInstance.ServerDataPtr", off, "league name readable");
        }
        if (Failing("UiRoot"))
        {
            var c = Nearest(Enumerable.Range(0x40, 0x60).Select(i => i * 8), Poe2.InGameState.UiRoot, off =>
            {
                var ui = Ptr(reader, igs + off);
                return ui != 0 && Ptr(reader, ui + Poe2.UiElement.Self) == ui;
            });
            if (c is { } off) Set("InGameState.UiRoot", off, "self-referencing UiElement (nearest)");
        }
        if (Failing("Camera"))
        {
            var c = Nearest(Enumerable.Range(0x40, 0x60).Select(i => i * 8), Poe2.InGameState.Camera, off =>
            {
                var cam = Ptr(reader, igs + off);
                return cam != 0 && reader.TryReadStruct<float>(cam + Poe2.Camera.Zoom, out var z) && Math.Abs(z - 1f) < 0.001f;
            });
            if (c is { } off) Set("InGameState.Camera", off, "camera zoom 1.0 (nearest)");
        }
        if (Failing("Map")) RecoverMap(reader, igs, Set);
        RecoverVitals(reader, live, lp, Set);

        // ── 3. Final check with every candidate applied ──
        var final = OffsetHealth.Check(reader, slot);
        foreach (var f in final.Where(f => !f.Ok))
            unresolved.Add(new(f.Code == "OR-030" ? "OR-031" : f.Code, f.Family, f.Detail));
        return Finish(json, writeOverride, overridePath, build, slot, changes, unresolved, patternCode, proposedPattern, reader, final);
    }

    private static int? Nearest(IEnumerable<int> offsets, int current, Func<int, bool> ok)
    {
        int? best = null;
        foreach (var off in offsets.OrderBy(o => Math.Abs(o - current)))
            if (ok(off)) { best = off; break; }
        return best;
    }

    /// <summary>Map elements are the only UiElements with DefaultShift == (0,-20). If none sits at the current
    /// offset, find the offset where (0,-20) appears and move Shift/Zoom with it (they kept their spacing in
    /// the 2026-09 patch). The visibility bit (UiElement.Flags) needs the interactive --map-watch.</summary>
    private static void RecoverMap(MemoryReader reader, nint igs, Action<string, int, string> set)
    {
        var root = Ptr(reader, igs + Poe2.InGameState.UiRoot);
        if (root == 0) return;
        var hits = new Dictionary<int, int>();
        var buf = new byte[0x600];
        var queue = new Queue<nint>([root]);
        var seen = new HashSet<nint>();
        while (queue.Count > 0 && seen.Count < 30000)
        {
            var el = queue.Dequeue();
            if (!seen.Add(el) || reader.TryReadBytes(el, buf) < buf.Length) continue;
            for (var off = 0x200; off + 8 <= buf.Length; off += 4)
                if (BitConverter.ToSingle(buf, off) == 0f && BitConverter.ToSingle(buf, off + 4) == -20f)
                    hits[off] = hits.GetValueOrDefault(off) + 1;
            var first = (nint)BitConverter.ToInt64(buf, Poe2.UiElement.Children);
            var last = (nint)BitConverter.ToInt64(buf, Poe2.UiElement.ChildrenEnd);
            var n = Plausible(first) && last > first ? (long)(last - first) / 8 : 0;
            for (long k = 0; k < Math.Min(n, 8192); k++)
                if (Ptr(reader, first + (nint)(k * 8)) is var c && c != 0) queue.Enqueue(c);
        }
        // Real map elements are few (2-6); a value that matches hundreds of elements is something else.
        var best = hits.Where(h => h.Value is >= 1 and <= 12).OrderBy(h => Math.Abs(h.Key - Poe2.MapUiElement.DefaultShift)).FirstOrDefault();
        if (best.Value == 0) return;
        var shift = best.Key - Poe2.MapUiElement.DefaultShift;
        set("MapUiElement.DefaultShift", best.Key, $"(0,-20) on {best.Value} UI element(s)");
        set("MapUiElement.Shift", Poe2.MapUiElement.Shift + shift, "moved with DefaultShift");
        set("MapUiElement.Zoom", Poe2.MapUiElement.Zoom + shift, "moved with DefaultShift");
    }

    /// <summary>Same tight-window relocation the overlay's runtime self-heal uses, applied to the local player.</summary>
    private static void RecoverVitals(MemoryReader reader, Poe2Live live, nint lp, Action<string, int, string> set)
    {
        if (!live.TryBarComponents(lp, out _, out var life) || life == 0) return;
        foreach (var key in new[] { "Life.Health", "Life.Mana", "Life.EnergyShield" })
        {
            var cur = OffsetOverrides.Fields[key].Get();
            if (reader.TryReadStruct<VitalStruct>(life + cur, out var v) && v.LooksValid()) continue;
            var c = Nearest(Enumerable.Range(0, 0x13).Select(i => cur - 0x18 + i * 4).Where(o => o >= 0x80), cur, off =>
                reader.TryReadStruct<VitalStruct>(life + off, out var x) && x.LooksValid()
                && x.ReservedFraction is >= 0 and <= 10000);
            if (c is { } off) set(key, off, "valid VitalStruct near the old offset");
        }
    }

    private static int Finish(bool json, bool writeOverride, string overridePath, string build, nint slot,
        Dictionary<string, Change> changes, List<Unresolved> unresolved, string patternCode, string? proposedPattern,
        MemoryReader reader, IReadOnlyList<FamilyResult>? final)
    {
        Console.WriteLine();
        if (patternCode != "ok")
            Console.WriteLine(OrCodes.Line(patternCode, proposedPattern is null
                ? "GameState pattern not found and the relaxed scan found nothing to propose."
                : $"Strict GameState pattern no longer matches. Proposed pattern: {proposedPattern}"));
        if (final is not null)
            foreach (var f in final) Console.WriteLine($"  {(f.Ok ? "PASS " : "DRIFT")} {f.Family,-10} {f.Detail}");

        Console.WriteLine(changes.Count == 0 ? "\nNo offset changes: the current offsets read correctly." : "\nChanges (old -> new):");
        foreach (var c in changes.Values)
            Console.WriteLine($"  {c.Key,-30} 0x{c.Old:X3} -> 0x{c.New:X3}   {c.Evidence}");
        foreach (var u in unresolved) Console.WriteLine(OrCodes.Line(u.Code, $"{u.Family}: {u.Detail}"));

        if (changes.Count > 0)
        {
            Console.WriteLine("\nPaste into Poe2Offsets.cs once confirmed live:");
            foreach (var c in changes.Values)
            {
                var name = c.Key[(c.Key.IndexOf('.') + 1)..];
                var d = c.New - c.Old;
                Console.WriteLine($"  [{c.Key[..c.Key.IndexOf('.')]}] public static int {name} = 0x{c.New:X3}; // ... patch {build} shifted {(d >= 0 ? "+" : "-")}0x{Math.Abs(d):X2} (was 0x{c.Old:X3}).");
            }
            Console.WriteLine("The map visibility bit is not covered here: finish with --map-watch (toggle the map with Tab).");
        }

        var valid = unresolved.Count == 0 && final is not null;
        if (json)
        {
            var payload = new
            {
                build,
                valid,
                slot = $"0x{slot:X}",
                pattern = new { code = patternCode, proposed = proposedPattern },
                changes = changes.Values.Select(c => new { c.Key, old = $"0x{c.Old:X}", @new = $"0x{c.New:X}", c.Evidence }),
                unresolved = unresolved.Select(u => new { u.Code, u.Family, u.Detail, solution = OrCodes.All[u.Code].Solution }),
                families = final?.Select(f => new { f.Family, f.Code, f.Ok, f.Detail }),
            };
            Console.WriteLine("@@JSON " + JsonSerializer.Serialize(payload, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        }

        if (writeOverride && changes.Count > 0)
        {
            if (!valid) Console.WriteLine("\nNot writing the override: some families still fail (see above).");
            else
            {
                Console.Write($"\nWrite these {changes.Count} value(s) to {overridePath}? [y/N] ");
                if (Console.ReadLine()?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var all = new Dictionary<string, int>(OffsetOverrides.Active);
                    OffsetOverrides.Save(overridePath, build, all);
                    Console.WriteLine("Written. Restart the overlay (or let it reattach) to use it.");
                }
            }
        }
        return valid ? 0 : 1;
    }
}
