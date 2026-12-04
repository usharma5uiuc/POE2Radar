using System.Reflection;
using System.Text.Json;

namespace POE2Radar.Core.Game;

/// <summary>
/// Campaign guidance (5.4): which area to head for next and through which exit. Data only, no game reads.
/// <c>campaign_progression.json</c> gives the main-path order; the exit graph comes from the destination labels
/// in <c>CustomLandmarks.json</c> (area -> labelled exit tiles -> destination area). The next target is the
/// earliest unvisited main-path area reachable from here through labelled exits; the exit to take is the
/// first hop of that route, so a target two areas away routes to the intermediate area's exit.
/// </summary>
public sealed class CampaignGuide
{
    private readonly List<string> _main = [];
    private readonly Dictionary<string, int> _index = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase); // label -> code
    private readonly List<(string Norm, string Code)> _names = [];                               // normalized area name -> code
    private readonly Dictionary<string, HashSet<string>> _graph = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(string Tile, string Code)>> _exits = new(StringComparer.OrdinalIgnoreCase); // area -> tile file -> dest

    public static CampaignGuide Shared { get; } = Load();

    public IReadOnlyList<string> MainPath => _main;
    public int IndexOf(string code) => _index.TryGetValue(code, out var i) ? i : -1;

    private static string Norm(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Area codes an exit label leads to ("The Grelwood", "Ogham Farmlands Or Deadend" -> G1_13_1).
    /// Longest matching area-name prefix wins; unrelated labels (bosses, chests) match nothing.</summary>
    public IReadOnlyList<string> Destinations(string label)
    {
        if (_aliases.TryGetValue(label.Trim(), out var a)) return [a];
        var n = Norm(label);
        var best = 0;
        var codes = new List<string>();
        foreach (var (name, code) in _names)
        {
            // Prefix match, or contained for longer names ("Arena / Hunting Grounds"); short names like "Keth" only as
            // a prefix so "The Heart of Keth" (a boss) does not count as an exit to Keth.
            var hit = name.Length >= 4 && n.StartsWith(name, StringComparison.Ordinal) || name.Length >= 8 && n.Contains(name, StringComparison.Ordinal);
            if (!hit || name.Length < best) continue;
            if (name.Length > best) { best = name.Length; codes.Clear(); }
            codes.Add(code);
        }
        return codes;
    }

    /// <summary>True when a tile in <paramref name="area"/> is a labelled exit to <paramref name="dest"/>. Uses every raw
    /// label for the tile file, so a tile file with two labels (Keth's stairs: "The Lost City" and "Looted Vault")
    /// counts for both, where the overlay's curated label shows only one.</summary>
    public bool IsExitTo(string area, string tilePath, string dest)
    {
        if (!_exits.TryGetValue(area, out var list)) return false;
        foreach (var (tile, code) in list)
            if (string.Equals(code, dest, StringComparison.OrdinalIgnoreCase) && tilePath.Contains(tile, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>Next unvisited main-path area reachable from <paramref name="current"/> and the first hop toward
    /// it (an area adjacent to current), or null when nothing is reachable through labelled exits.</summary>
    public (string Target, string Hop)? Next(string current, IReadOnlySet<string> visited)
    {
        var parent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [current] = "" };
        var queue = new Queue<string>([current]);
        string? best = null;
        while (queue.Count > 0)
        {
            var x = queue.Dequeue();
            if (x != current && !visited.Contains(x) && _index.TryGetValue(x, out var i) && (best is null || i < _index[best]))
                best = x;
            if (!_graph.TryGetValue(x, out var next)) continue;
            foreach (var y in next)
                if (parent.TryAdd(y, x)) queue.Enqueue(y);
        }
        if (best is null) return null;
        var hop = best;
        while (!string.Equals(parent[hop], current, StringComparison.OrdinalIgnoreCase)) hop = parent[hop];
        return (best, hop);
    }

    private static CampaignGuide Load()
    {
        var g = new CampaignGuide();
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var res = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("campaign_progression.json", StringComparison.OrdinalIgnoreCase));
            if (res is null) return g;
            using var doc = JsonDocument.Parse(asm.GetManifestResourceStream(res)!);
            foreach (var code in doc.RootElement.GetProperty("mainPath").EnumerateArray())
            {
                g._index[code.GetString()!] = g._main.Count;
                g._main.Add(code.GetString()!);
            }
            if (doc.RootElement.TryGetProperty("aliases", out var al))
                foreach (var p in al.EnumerateObject()) g._aliases[p.Name] = p.Value.GetString()!;

            // Every campaign area name (G1_.. G4_), so labels can point at optional areas too (they are routed
            // through, never targeted).
            foreach (var code in ZoneGuide.Shared.Codes.Where(c => c.Length > 2 && c[0] == 'G' && char.IsDigit(c[1])))
                if (ZoneGuide.Shared.Area(code) is { Name.Length: > 0 } z) g._names.Add((Norm(z.Name), code));

            // Raw CustomLandmarks.json, not CustomLandmarkData.Load(): that collapses entries for the same tile file
            // at different spots (Keth's stairs lead to both "The Lost City" and "Looted Vault").
            var lmRes = asm.GetManifestResourceNames().First(n => n.EndsWith("CustomLandmarks.json", StringComparison.OrdinalIgnoreCase));
            using var lm = JsonDocument.Parse(asm.GetManifestResourceStream(lmRes)!);
            foreach (var areaProp in lm.RootElement.EnumerateObject())
                foreach (var tile in areaProp.Value.EnumerateObject())
                    foreach (var d in g.Destinations(tile.Value.GetString() ?? ""))
                    {
                        var area = areaProp.Name;
                        if (string.Equals(d, area, StringComparison.OrdinalIgnoreCase)) continue;
                        (g._graph.TryGetValue(area, out var set) ? set : g._graph[area] = new(StringComparer.OrdinalIgnoreCase)).Add(d);
                        // Same key cleanup as CustomLandmarkData ("x.tdtx:4-y:2" -> "x.tdt").
                        var tileKey = tile.Name.Split(':')[0].Replace(".tdtx", ".tdt");
                        (g._exits.TryGetValue(area, out var ex) ? ex : g._exits[area] = []).Add((tileKey, d));
                    }
        }
        catch (Exception ex) { Console.Error.WriteLine($"CampaignGuide load failed: {ex.Message}"); }
        return g;
    }
}
