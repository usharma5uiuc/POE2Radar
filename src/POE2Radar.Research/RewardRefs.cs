using System.Text;
using System.Text.Json;
using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

/// <summary>
/// <c>--reward-refs [--radius N] [--all] [--strings] [--prices path]</c>: finds entities whose memory names an item
/// before it drops (reward previews: monoliths, ritual, essences, league chests, new 1.0 content). For every entity
/// within the radius (default 120 grid cells; normal/magic monsters and ground items only with <c>--all</c>), walks
/// the entity object and each component two pointer hops deep and collects UTF-16 strings that are
/// <list type="bullet">
/// <item>a priced item: exact display name in the overlay price cache, or the basename of an art/metadata path that
/// matches a price-cache art key (e.g. "CurrencyRerollRare");</item>
/// <item>an item id: starts with "Metadata/Items/" (reported even when unpriced: new league items have no price yet).</item>
/// </list>
/// Each hit prints its path (component+offset, then the offset inside the pointed-to block). A path that repeats
/// across entities of one type is the field to promote into the overlay. <c>--strings</c> also prints every other
/// string found (noisy; for finding reward-type names that are not items).
/// </summary>
internal static class RewardRefs
{
    private const int RootBytes = 0x400, Hop2Bytes = 0x80, MaxHitsPerEntity = 40;

    internal readonly record struct Hit(string Path, string Text, string Tag);

    public static int Run(ProcessHandle process, MemoryReader reader, float radius, bool all, bool strings, string? pricesPath)
    {
        nint slot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, reader, pat).Distinct())
                if (slot == 0 && new Poe2Live(reader, s).TryResolve(out _, out _, out _)) slot = s;
        if (slot == 0) { Console.Error.WriteLine("Could not resolve chain (in game?)."); return 1; }
        var live = new Poe2Live(reader, slot);
        if (!live.TryResolve(out _, out var ai, out var lp) || live.PlayerGrid(lp) is not { } me)
        { Console.Error.WriteLine("not in game"); return 1; }

        var prices = LoadPrices(pricesPath);
        Console.WriteLine($"price cache: {(prices.Count == 0 ? "none found (pass --prices <price_cache.json>)" : $"{prices.Count} keys")}");

        var ents = live.Entities(ai)
            .Where(e => System.Numerics.Vector2.Distance(e.Grid, me) <= radius && e.Category != Poe2Live.EntityCategory.Player)
            .Where(e => all || !(e.Category == Poe2Live.EntityCategory.Monster && e.Rarity is Poe2Live.Rarity.Normal or Poe2Live.Rarity.Magic)
                            && !e.Metadata.Contains("WorldItem", StringComparison.Ordinal))
            .OrderBy(e => System.Numerics.Vector2.DistanceSquared(e.Grid, me))
            .ToList();
        Console.WriteLine($"{ents.Count} entities within {radius} cells{(all ? "" : " (normal/magic monsters and ground items skipped; --all to include)")}\n");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var stringCache = new Dictionary<nint, string?>();
        var withHits = 0;
        foreach (var e in ents)
        {
            var hits = Scan(reader, e.Address, prices, stringCache, strings);
            if (hits.Count == 0) continue;
            withHits++;
            Console.WriteLine($"{e.Metadata}  [{e.Category}{(e.Rarity != Poe2Live.Rarity.NonMonster ? " " + e.Rarity : "")}, id {e.Id}, {System.Numerics.Vector2.Distance(e.Grid, me):F0} cells]");
            foreach (var h in hits.Take(MaxHitsPerEntity)) Console.WriteLine($"    {h.Tag,-14} {h.Path,-34} {h.Text}");
            if (hits.Count > MaxHitsPerEntity) Console.WriteLine($"    ... {hits.Count - MaxHitsPerEntity} more");
        }
        Console.WriteLine($"\n{withHits}/{ents.Count} entities with hits, {sw.ElapsedMilliseconds} ms.");
        Console.WriteLine("Promote a path that repeats on every entity of one type (same component + offsets).");
        return 0;
    }

    /// <summary>The entity object and every component, two hops deep. Hits are deduplicated by text.</summary>
    private static List<Hit> Scan(MemoryReader reader, nint entity, Dictionary<string, double> prices,
        Dictionary<nint, string?> cache, bool strings)
    {
        var hits = new List<Hit>();
        var seen = new HashSet<string>();
        var roots = new List<(string, nint)> { ("Entity", entity) };
        roots.AddRange(Components(reader, entity));
        var block = new byte[RootBytes];
        var inner = new byte[Hop2Bytes];
        foreach (var (name, root) in roots)
        {
            var got = reader.TryReadBytes(root, block);
            for (var off = 0; off + 8 <= got; off += 8)
            {
                var p = (nint)BitConverter.ToInt64(block, off);
                if (!IsHeap(p)) continue;
                Add($"{name}+0x{off:X}", p);
                var g2 = reader.TryReadBytes(p, inner);
                for (var o2 = 0; o2 + 8 <= g2; o2 += 8)
                {
                    var q = (nint)BitConverter.ToInt64(inner, o2);
                    if (IsHeap(q) && q != p) Add($"{name}+0x{off:X}>+0x{o2:X}", q);
                }
            }
        }
        return hits;

        void Add(string path, nint addr)
        {
            if (!cache.TryGetValue(addr, out var text)) cache[addr] = text = ReadUtf16(reader, addr);
            if (text is null || !seen.Add(text)) return;
            var tag = Classify(text, prices);
            if (tag is not null || strings) hits.Add(new Hit(path, text, tag ?? "string"));
        }
    }

    /// <summary>"priced N ex" when the name or a path's basename is in the price cache, "item-id" for an unpriced
    /// "Metadata/Items/..." path, else null.</summary>
    internal static string? Classify(string text, Dictionary<string, double> prices)
    {
        if (prices.TryGetValue(text, out var ex)) return $"priced {ex:0.#}ex";
        var slash = text.LastIndexOf('/');
        if (slash >= 0)
        {
            var baseName = text[(slash + 1)..];
            var dot = baseName.LastIndexOf('.');
            if (dot > 0) baseName = baseName[..dot];
            if (prices.TryGetValue(baseName, out ex)) return $"priced {ex:0.#}ex";
        }
        return text.StartsWith("Metadata/Items/", StringComparison.Ordinal) ? "item-id" : null;
    }

    /// <summary>A null-terminated UTF-16 string of 3..128 printable chars with at least one letter, else null.</summary>
    internal static string? ReadUtf16(MemoryReader reader, nint addr)
    {
        Span<byte> buf = stackalloc byte[258];
        var got = reader.TryReadBytes(addr, buf);
        return Utf16At(buf[..Math.Max(got, 0)]);
    }

    internal static string? Utf16At(ReadOnlySpan<byte> buf)
    {
        var sb = new StringBuilder();
        var letters = 0;
        for (var i = 0; i + 1 < buf.Length; i += 2)
        {
            var c = (char)(buf[i] | buf[i + 1] << 8);
            if (c == 0) return sb.Length >= 3 && letters > 0 ? sb.ToString() : null;
            if (c < 0x20 || c is > (char)0x7E and < (char)0xA0 || c > 0x24F && c != '’') return null;
            if (char.IsLetter(c)) letters++;
            sb.Append(c);
        }
        return null;   // no terminator within 128 chars
    }

    private static bool IsHeap(nint p) => (ulong)p is >= 0x10000 and <= 0x7FFFFFFFFFFF && (p & 1) == 0;

    /// <summary>(component name, address) pairs, via the same ComponentLookUp bucket walk as Poe2Live.</summary>
    internal static List<(string, nint)> Components(MemoryReader reader, nint entity)
    {
        var list = new List<(string, nint)>();
        var details = Ptr(reader, entity + Poe2.Entity.EntityDetailsPtr);
        var lookup = details == 0 ? 0 : Ptr(reader, details + Poe2.EntityDetails.ComponentLookUpPtr);
        if (lookup == 0 || !reader.TryReadStruct<StdVector>(entity + Poe2.Entity.ComponentList, out var cl)) return list;
        var compCount = ((long)cl.Last - (long)cl.First) / 8;
        var bFirst = Ptr(reader, lookup + Poe2.ComponentLookUp.NameAndIndexBucket);
        if (!reader.TryReadStruct<nint>(lookup + Poe2.ComponentLookUp.NameAndIndexBucket + 8, out var bLast)) return list;
        var entries = ((long)bLast - (long)bFirst) / Poe2.ComponentLookUp.EntryStride;
        if (compCount is <= 0 or > 256 || bFirst == 0 || entries is <= 0 or > 256) return list;
        for (long i = 0; i < entries; i++)
        {
            var en = bFirst + (nint)(i * Poe2.ComponentLookUp.EntryStride);
            if (!reader.TryReadStruct<int>(en + 8, out var index) || index < 0 || index >= compCount) continue;
            var addr = Ptr(reader, (nint)cl.First + (nint)(index * 8));
            if (addr != 0) list.Add((reader.ReadStringUtf8(Ptr(reader, en), 40), addr));
        }
        return list;
    }

    private static nint Ptr(MemoryReader reader, nint addr)
        => reader.TryReadStruct<nint>(addr, out var p) && IsHeap(p) ? p : 0;

    /// <summary>Price-cache keys (display names and art basenames) → exalted value. Looks next to the exe and in the
    /// overlay's config folder when no path is given.</summary>
    internal static Dictionary<string, double> LoadPrices(string? path)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        var dir = AppContext.BaseDirectory;
        var file = path ?? new[] { Path.Combine(dir, "config", "price_cache.json"), Path.Combine(dir, "..", "config", "price_cache.json") }
            .FirstOrDefault(File.Exists);
        if (file is null || !File.Exists(file)) return result;
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        foreach (var table in new[] { "ByName", "ByArt" })
            if (doc.RootElement.TryGetProperty(table, out var t))
                foreach (var kv in t.EnumerateObject())
                {
                    var ex = kv.Value.TryGetProperty("Exalted", out var v) ? v.GetDouble() : 0;
                    result.TryAdd(kv.Name, ex);
                    if (kv.Value.TryGetProperty("Name", out var n) && n.GetString() is { Length: > 0 } name) result.TryAdd(name, ex);
                }
        return result;
    }
}
