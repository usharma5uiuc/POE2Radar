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

    private void UpdateExpedition(uint areaHash, NumVec2 player)
    {
        var cfg = _settings.Expedition;
        if (!cfg.Enabled) { if (_expRender.Plan != null) _expRender = ExpeditionRender.Empty; return; }
        if (areaHash != _expRender.AreaHash) { _expInputHash = 0; _expRender = new ExpeditionRender(areaHash, null); }

        var targets = new List<ExpeditionPlanner.Target>();
        NumVec2? detonator = null;
        var anyMarker = false;
        foreach (var e in _entities)
        {
            var m = e.Metadata;
            if (m.IndexOf("Expedition", StringComparison.Ordinal) < 0) continue;
            if (m.IndexOf("Detonator", StringComparison.Ordinal) >= 0) { detonator = e.Grid; continue; }
            if (!m.EndsWith("ExpeditionMarker", StringComparison.Ordinal)) continue;
            anyMarker = true;
            if (e.IconComplete) continue;                       // already revealed
            var icon = _live.MinimapIconInfo(e.Address).Name;
            var v = icon is null ? 0
                  : cfg.GoldIcons.Contains(icon) ? cfg.CurrencyChestEx * cfg.GoldMultiplier
                  : icon == "RewardChestCurrency" ? cfg.CurrencyChestEx
                  : icon.StartsWith("RewardChest", StringComparison.Ordinal) ? cfg.OtherChestEx : 0;
            if (v > 0) targets.Add(new(e.Grid, v));
        }
        ExpeditionCensus(areaHash, anyMarker);
        if (cfg.IncludeRemnants && _monoRender.AreaHash == areaHash)
            foreach (var r in _monoRender.Markers)
                if (!r.Collected && r.BestEx > 0) targets.Add(new(r.Grid, r.BestEx));

        if (targets.Count == 0) { if (_expRender.Plan != null) _expRender = new ExpeditionRender(areaHash, null); return; }

        var start = detonator ?? player;
        // Replan only when the inputs change (and at most ~3×/s); the start is quantised so walking doesn't thrash it.
        var h = HashCode.Combine(cfg.Charges, cfg.BlastRadius, cfg.LinkRange, (int)start.X / 8, (int)start.Y / 8);
        foreach (var t in targets) h = HashCode.Combine(h, (int)t.Pos.X, (int)t.Pos.Y, t.Value);
        if (h == _expInputHash || DateTime.UtcNow < _expNextPlan) return;
        _expInputHash = h; _expNextPlan = DateTime.UtcNow.AddMilliseconds(300);

        Func<NumVec2, bool>? canPlace = null;
        if (_terrain is { } terrain)
        {
            var cells = new TerrainCellReader(terrain);
            canPlace = g => g.X >= 0 && g.Y >= 0 && g.X < cells.Width && g.Y < cells.Height && cells.Read((int)g.X, (int)g.Y) > 0;
        }
        var plan = ExpeditionPlanner.Solve(start, targets, cfg.Charges, cfg.BlastRadius, cfg.LinkRange, canPlace);
        _expRender = new ExpeditionRender(areaHash,
            new ExpeditionPlanRender(start, plan.Spots, cfg.BlastRadius, plan.Value, plan.Covered, targets.Count));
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
                    start = new { x = p.Start.X, y = p.Start.Y }, value = p.Value, covered = p.Covered, targets = p.Targets,
                    radius = p.Radius, spots = p.Spots.Select(s => new { x = s.X, y = s.Y }),
                },
            };
    }
}
