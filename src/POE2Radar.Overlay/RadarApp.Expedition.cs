using POE2Radar.Core.Game;
using TerrainCellReader = POE2Radar.Core.Pathfinding.TerrainCellReader;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

/// <summary>
/// Expedition explosive planner (user 2026-12-12): plan the explosive chain that reveals the most value, drawn as
/// numbered blast rings. Targets: unrevealed <c>ExpeditionMarker</c>s valued by their map icon (currency chests first;
/// the gold currency icon is worth <see cref="Config.ExpeditionSettings.GoldMultiplier"/>× a chaos one) and unclaimed
/// remnant monoliths valued by their best priced reward. Also writes a census log (logs/expedition_scan.jsonl) of every
/// expedition entity + its map icon, so the gold-icon variant can be pinned from a real run.
/// </summary>
public sealed partial class RadarApp
{
    private sealed record ExpeditionRender(uint AreaHash, ExpeditionPlanRender? Plan)
    {
        public static readonly ExpeditionRender Empty = new(0, null);
    }
    private volatile ExpeditionRender _expRender = ExpeditionRender.Empty;
    private long _expInputHash;
    private DateTime _expNextPlan = DateTime.MinValue;
    // Per-area memory: entities stream in and out of the network bubble, so the detonator, the marker icons and the
    // placed explosives are remembered once seen, not re-derived from whatever is in range this tick.
    private uint _expArea;
    private readonly List<NumVec2> _expDetonators = new();
    private NumVec2? _expDet, _expFallbackStart;
    private readonly Dictionary<(int, int), (NumVec2 Pos, double Value, bool Revealed)> _expMarkers = new();
    private readonly Dictionary<(int, int), (NumVec2 Pos, DateTime First, bool Placed)> _expCharges = new();
    private const float BubbleRange = 120f;   // grid; an explosive gone from view inside this is gone (blown or undone)

    private void UpdateExpedition(uint areaHash, NumVec2 player)
    {
        var cfg = _settings.Expedition;
        if (!cfg.Enabled) { if (_expRender.Plan != null) _expRender = ExpeditionRender.Empty; return; }
        if (areaHash != _expArea)
        {
            _expArea = areaHash; _expInputHash = 0; _expDet = _expFallbackStart = null;
            _expDetonators.Clear(); _expMarkers.Clear(); _expCharges.Clear();
            _expRender = new ExpeditionRender(areaHash, null);
        }

        var now = DateTime.UtcNow;
        var anyMarker = false;
        var chargesInView = new HashSet<(int, int)>();
        var detonated = false;
        foreach (var e in _entities)
        {
            var m = e.Metadata;
            if (m.IndexOf("Expedition", StringComparison.Ordinal) < 0) continue;
            var cell = ((int)MathF.Round(e.Grid.X), (int)MathF.Round(e.Grid.Y));
            if (m.EndsWith("ExpeditionDetonator", StringComparison.Ordinal))
            {
                if (!_expDetonators.Any(d => NumVec2.Distance(d, e.Grid) < 5)) _expDetonators.Add(e.Grid);
            }
            else if (m.EndsWith("ExpeditionExplosive", StringComparison.Ordinal))
            {
                // The placement preview is the same entity and follows the cursor: count a charge as placed once it
                // has stayed on one cell for a second.
                chargesInView.Add(cell);
                if (!_expCharges.TryGetValue(cell, out var c)) _expCharges[cell] = (e.Grid, now, false);
                else if (!c.Placed && now - c.First > TimeSpan.FromSeconds(1)) _expCharges[cell] = c with { Placed = true };
            }
            else if (m.EndsWith("ExpeditionMarker", StringComparison.Ordinal))
            {
                anyMarker = true;
                var known = _expMarkers.TryGetValue(cell, out var old);
                if (e.IconComplete)
                {
                    if (known && !old.Revealed) detonated = true;   // a marker we saw buried just got revealed
                    _expMarkers[cell] = (e.Grid, 0, true); continue;
                }
                if (known && old.Revealed) continue;
                var icon = _live.MinimapIconInfo(e.Address).Name;
                var v = icon is null ? 0
                      : cfg.GoldIcons.Contains(icon) ? cfg.CurrencyChestEx * cfg.GoldMultiplier
                      : icon == "RewardChestCurrency" ? cfg.CurrencyChestEx
                      : icon.StartsWith("RewardChest", StringComparison.Ordinal) ? cfg.OtherChestEx : 0;
                _expMarkers[cell] = (e.Grid, v, false);
            }
        }
        // A detonation blows the whole chain, including charges out of view: start over from the detonator.
        if (detonated) _expCharges.Clear();
        // Forget a charge that left view while it should still be in range (blown, undone, or the moving preview).
        foreach (var k in _expCharges.Keys.ToList())
            if (!chargesInView.Contains(k) && NumVec2.Distance(_expCharges[k].Pos, player) < BubbleRange) _expCharges.Remove(k);
        ExpeditionCensus(areaHash, anyMarker);

        // The detonator in use: the nearest one seen, switching only when another is clearly nearer (grand expeditions
        // have several). Before any detonator is seen, a fixed start (where you were), never one that follows you.
        if (_expDetonators.Count > 0)
        {
            var near = _expDetonators.MinBy(d => NumVec2.Distance(d, player));
            if (_expDet is not { } cur || NumVec2.Distance(near, player) < 0.5f * NumVec2.Distance(cur, player)) _expDet = near;
        }
        var origin = _expDet ?? (_expFallbackStart ??= player);

        var placed = ExpeditionPlanner.OrderChain(origin, _expCharges.Values.Where(c => c.Placed).Select(c => c.Pos).ToList());
        var start = placed.Count > 0 ? placed[^1] : origin;
        var left = Math.Max(0, cfg.Charges - placed.Count);
        var r2 = cfg.BlastRadius * cfg.BlastRadius;
        bool Covered(NumVec2 p) => placed.Any(q => NumVec2.DistanceSquared(p, q) <= r2);

        var targets = new List<ExpeditionPlanner.Target>();
        foreach (var mk in _expMarkers.Values)
            if (!mk.Revealed && mk.Value > 0 && !Covered(mk.Pos)) targets.Add(new(mk.Pos, mk.Value));
        if (cfg.IncludeRemnants && _monoRender.AreaHash == areaHash)
            foreach (var r in _monoRender.Markers)
                if (!r.Collected && r.BestEx > 0 && !Covered(r.Grid)) targets.Add(new(r.Grid, r.BestEx));

        // Replan only when what matters changes (targets, placed charges, settings), never because you walked.
        var h = HashCode.Combine(left, cfg.BlastRadius, cfg.LinkRange, (int)start.X, (int)start.Y, placed.Count, (int)origin.X, (int)origin.Y);
        foreach (var t in targets) h = HashCode.Combine(h, (int)t.Pos.X, (int)t.Pos.Y, t.Value);
        if (h == _expInputHash || now < _expNextPlan) return;
        _expInputHash = h; _expNextPlan = now.AddMilliseconds(300);

        Func<NumVec2, bool>? canPlace = null;
        if (_terrain is { } terrain)
        {
            var cells = new TerrainCellReader(terrain);
            canPlace = g => g.X >= 0 && g.Y >= 0 && g.X < cells.Width && g.Y < cells.Height && cells.Read((int)g.X, (int)g.Y) > 0;
        }
        var plan = targets.Count == 0 || left == 0
            ? new ExpeditionPlanner.Plan([], 0, 0)
            : ExpeditionPlanner.Solve(start, targets, left, cfg.BlastRadius, cfg.LinkRange, canPlace);
        _expRender = new ExpeditionRender(areaHash, placed.Count == 0 && plan.Spots.Count == 0 ? null
            : new ExpeditionPlanRender(origin, placed, plan.Spots, cfg.BlastRadius, plan.Value, plan.Covered, targets.Count));
    }

    // ── Census: one line per (area, metadata, icon, state, cell) to logs/expedition_scan.jsonl, only in areas with
    //    expedition markers. Marker icon + raw MinimapIcon bytes before the blast, and the chest that spawns after it,
    //    let the gold currency variant be read off a real run. ──
    private readonly HashSet<string> _expLogged = new();
    private uint _expLogArea;
    private DateTime _expLogNext = DateTime.MinValue;

    private void ExpeditionCensus(uint areaHash, bool anyMarker)
    {
        if (!anyMarker || DateTime.UtcNow < _expLogNext) return;
        _expLogNext = DateTime.UtcNow.AddSeconds(2);
        if (areaHash != _expLogArea) { _expLogArea = areaHash; _expLogged.Clear(); }
        if (_expLogged.Count > 4000) return;
        List<string>? lines = null;
        foreach (var e in _entities)
        {
            var m = e.Metadata;
            if (m.IndexOf("Expedition", StringComparison.Ordinal) < 0 && m.IndexOf("/Chests/", StringComparison.Ordinal) < 0) continue;
            if (m.IndexOf("ConnectorPole", StringComparison.Ordinal) >= 0 || m.IndexOf("/Monsters/", StringComparison.Ordinal) >= 0) continue;
            var (icon, raw) = _live.MinimapIconInfo(e.Address);
            var key = $"{m}|{icon}|{e.IconComplete}|{e.Opened}|{(int)e.Grid.X},{(int)e.Grid.Y}";
            if (!_expLogged.Add(key)) continue;
            (lines ??= new()).Add(System.Text.Json.JsonSerializer.Serialize(new
            {
                t = DateTime.Now.ToString("s"), area = areaHash, meta = m, icon, raw, done = e.IconComplete, open = e.Opened,
                x = (int)e.Grid.X, y = (int)e.Grid.Y,
            }));
        }
        if (lines == null) return;
        try
        {
            var file = Path.Combine(AppContext.BaseDirectory, "logs", "expedition_scan.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.AppendAllLines(file, lines);
        }
        catch { /* logging only */ }
    }

    /// <summary>/api/expedition: the current plan.</summary>
    private object ExpeditionApi()
    {
        var r = _expRender;
        return r.Plan is not { } p ? new { plan = (object?)null }
            : new
            {
                plan = (object?)new
                {
                    start = new { x = p.Start.X, y = p.Start.Y }, placed = p.Placed.Select(s => new { x = s.X, y = s.Y }), value = p.Value, covered = p.Covered, targets = p.Targets,
                    radius = p.Radius, spots = p.Spots.Select(s => new { x = s.X, y = s.Y }),
                },
            };
    }
}
