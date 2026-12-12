using System.Text.Json;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay;

/// <summary>
/// Remembers PLAYER HIDEOUTS on the atlas after their region unloads (the game only keeps nearby atlas
/// regions loaded). Only hideouts: bosses, halls, citadels etc. stay live-only.
///
/// Positions: a node's relPos (+0x118) has pan (and possibly zoom) baked in, so it is not stable. Each node we
/// see on screen gets a CANONICAL position (an "anchor") in a frame fixed by the first atlas read; every pass
/// fits relPos = s * canon + t (uniform scale + translate, least squares with one outlier-trim refit) over the
/// loaded nodes whose anchors are known, then places unloaded hideouts at s * canon + t. New on-screen nodes
/// get anchors through the current fit, so the frame chains across regions as you pan.
///
/// Keyed per league + character (each character has its own atlas), persisted to config/hideout_memory.json
/// (atomic write, throttled). Thread-safe: world thread updates, API thread reads/clears.
/// </summary>
public sealed class HideoutMemory
{
    public sealed record Entry(int GridX, int GridY, string Owner, string Reward, string RewardId, string Map, float CX, float CY, DateTime LastSeenUtc);

    private sealed class Book
    {
        public Dictionary<string, float[]> Anchors { get; set; } = new();   // "gx,gy" -> [cx, cy]
        public List<Entry> Hideouts { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly TimeSpan EmptyGrace = TimeSpan.FromSeconds(5);   // owner/reward land after the node exists
    private static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(10);

    private readonly object _lock = new();
    private readonly string _path;
    private Dictionary<string, Book> _all = new();
    private string _key = "";
    private Book _book = new();
    private readonly Dictionary<(int, int), (float X, float Y)> _anchors = new();
    private readonly Dictionary<(int, int), Entry> _hideouts = new();
    private readonly Dictionary<(int, int), DateTime> _emptySince = new();
    private (float S, float Tx, float Ty)? _fit;
    private bool _dirty;
    private DateTime _lastSave = DateTime.MinValue;

    /// <summary>Bumps whenever the remembered set changes (feeds the atlas freeze signature).</summary>
    public int Version { get; private set; }
    public string Key { get { lock (_lock) return _key; } }
    public int Count { get { lock (_lock) return _hideouts.Count; } }
    public int AnchorCount { get { lock (_lock) return _anchors.Count; } }
    public (float S, float Tx, float Ty)? LastFit { get { lock (_lock) return _fit; } }

    public HideoutMemory(string path)
    {
        _path = path;
        try { if (File.Exists(path)) _all = JsonSerializer.Deserialize<Dictionary<string, Book>>(File.ReadAllText(path), Json) ?? new(); }
        catch (Exception ex) { Console.Error.WriteLine($"Hideout memory: could not read {path} ({ex.Message}); starting empty."); }
    }

    /// <summary>Switch to the book for this league + character (a new league starts empty).</summary>
    public void SetKey(string league, string character)
    {
        var key = $"{league}|{character}";
        lock (_lock)
        {
            if (key == _key) return;
            _key = key;
            if (!_all.TryGetValue(key, out var b)) _all[key] = b = new Book();
            _book = b;
            _anchors.Clear(); _hideouts.Clear(); _emptySince.Clear(); _fit = null;
            foreach (var (k, v) in b.Anchors)
                if (ParseGrid(k) is { } g && v.Length == 2) _anchors[g] = (v[0], v[1]);
            foreach (var e in b.Hideouts) _hideouts[(e.GridX, e.GridY)] = e;
            Version++;
        }
    }

    /// <summary>Forget every remembered hideout and anchor for the current key.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _anchors.Clear(); _hideouts.Clear(); _emptySince.Clear(); _fit = null;
            _dirty = true; Version++;
            _lastSave = DateTime.MinValue;
        }
        SaveIfDue(DateTime.UtcNow);
    }

    /// <summary>One atlas pass: refit the transform, learn anchors for on-screen nodes, and refresh/drop
    /// remembered hideouts that are loaded. <paramref name="pscale"/> is relPos -> screen px (for the
    /// on-screen test; off-screen culled nodes have noisy relPos, so they never seed anchors).</summary>
    public void Update(IReadOnlyList<Poe2Atlas.AtlasNodeLive> nodes, float pscale, float winW, float winH, DateTime now)
    {
        if (nodes.Count == 0) return;
        lock (_lock)
        {
            bool OnScreen(in Poe2Atlas.AtlasNodeLive n)
            {
                float sx = n.X * pscale, sy = n.Y * pscale;
                return float.IsFinite(sx) && float.IsFinite(sy) && sx >= 0 && sy >= 0 && sx <= winW && sy <= winH;
            }

            // Fit over loaded nodes with anchors; prefer on-screen ones (clean relPos), else all known.
            var pairs = new List<(float cx, float cy, float rx, float ry)>();
            foreach (var n in nodes)
                if (OnScreen(n) && _anchors.TryGetValue(n.Grid, out var a)) pairs.Add((a.X, a.Y, n.X, n.Y));
            if (pairs.Count < 3)
            {
                pairs.Clear();
                foreach (var n in nodes)
                    if (float.IsFinite(n.X) && float.IsFinite(n.Y) && _anchors.TryGetValue(n.Grid, out var a)) pairs.Add((a.X, a.Y, n.X, n.Y));
            }

            if (_anchors.Count == 0)
                _fit = (1f, 0f, 0f);   // first read: the canonical frame IS this view
            else if (Fit(pairs, out var s, out var tx, out var ty, out var inliers) && inliers >= 3)
                _fit = (s, tx, ty);
            else
                _fit = null;            // no overlap with anything known: can't place or learn this pass

            if (_fit is not { } f) return;

            foreach (var n in nodes)
            {
                if (OnScreen(n) && !_anchors.ContainsKey(n.Grid))
                {
                    _anchors[n.Grid] = ((n.X - f.Tx) / f.S, (n.Y - f.Ty) / f.S);
                    _dirty = true;
                }

                var isHideout = n.HideoutOwner.Length > 0 || n.HideoutReward.Length > 0;
                var known = _hideouts.ContainsKey(n.Grid);
                if (n.Completed)
                {
                    if (known) { _hideouts.Remove(n.Grid); _dirty = true; Version++; }
                    continue;
                }
                if (!isHideout)
                {
                    if (!known) continue;
                    if (!_emptySince.TryGetValue(n.Grid, out var since)) _emptySince[n.Grid] = now;
                    else if (now - since > EmptyGrace) { _hideouts.Remove(n.Grid); _emptySince.Remove(n.Grid); _dirty = true; Version++; }
                    continue;
                }
                _emptySince.Remove(n.Grid);
                var c = _anchors.TryGetValue(n.Grid, out var an) ? an : ((n.X - f.Tx) / f.S, (n.Y - f.Ty) / f.S);
                var prev = known ? _hideouts[n.Grid] : null;
                var e = new Entry(n.GridX, n.GridY, n.HideoutOwner, n.HideoutReward, n.HideoutRewardId,
                    n.MapName.Length > 0 ? n.MapName : prev?.Map ?? "", c.Item1, c.Item2, now);
                if (prev is null || prev.Owner != e.Owner || prev.Reward != e.Reward || prev.Map != e.Map) { _dirty = true; Version++; }
                else if ((now - prev.LastSeenUtc).TotalMinutes >= 1) _dirty = true;   // keep lastSeen roughly fresh on disk
                _hideouts[n.Grid] = e;
            }
        }
        SaveIfDue(now);
    }

    /// <summary>Remembered hideouts NOT in <paramref name="loaded"/>, placed in current relPos space by the
    /// last fit (empty when there is no fit, e.g. the view has no overlap with known anchors).</summary>
    public List<(Entry E, float X, float Y)> Unloaded(HashSet<(int, int)> loaded)
    {
        var list = new List<(Entry, float, float)>();
        lock (_lock)
        {
            if (_fit is not { } f) return list;
            foreach (var (g, e) in _hideouts)
                if (!loaded.Contains(g)) list.Add((e, f.S * e.CX + f.Tx, f.S * e.CY + f.Ty));
        }
        return list;
    }

    /// <summary>Place any grid with a known anchor in current relPos space by the last fit (false without one).</summary>
    public bool TryPlace((int, int) grid, out float x, out float y)
    {
        x = y = 0;
        lock (_lock)
        {
            if (_fit is not { } f || !_anchors.TryGetValue(grid, out var a)) return false;
            x = f.S * a.X + f.Tx; y = f.S * a.Y + f.Ty;
            return true;
        }
    }

    /// <summary>Every remembered hideout (loaded or not) for the current key.</summary>
    public List<Entry> All() { lock (_lock) return _hideouts.Values.ToList(); }

    public void SaveIfDue(DateTime now)
    {
        string json;
        lock (_lock)
        {
            if (!_dirty || now - _lastSave < SaveEvery || _key.Length == 0) return;
            _book.Anchors = _anchors.ToDictionary(kv => $"{kv.Key.Item1},{kv.Key.Item2}", kv => new[] { kv.Value.X, kv.Value.Y });
            _book.Hideouts = _hideouts.Values.ToList();
            json = JsonSerializer.Serialize(_all, Json);
            _dirty = false; _lastSave = now;
        }
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);   // atomic replace: a crash never leaves a half-written file
        }
        catch (Exception ex) { Console.Error.WriteLine($"Hideout memory: save failed ({ex.Message})."); }
    }

    private static (int, int)? ParseGrid(string k)
    {
        var p = k.Split(',');
        return p.Length == 2 && int.TryParse(p[0], out var x) && int.TryParse(p[1], out var y) ? (x, y) : null;
    }

    /// <summary>Least-squares r = s*c + t (uniform scale + translate), then one refit without outliers
    /// (residual over max(3x median, 1 unit)). False when degenerate (fewer than 3 points, no spread, s &lt;= 0).</summary>
    public static bool Fit(IReadOnlyList<(float cx, float cy, float rx, float ry)> pts, out float s, out float tx, out float ty, out int inliers)
    {
        s = 1; tx = ty = 0; inliers = 0;
        if (!Solve(pts, out s, out tx, out ty)) return false;
        float s0 = s, tx0 = tx, ty0 = ty;
        var res = pts.Select(p => Math.Sqrt(Sq(s0 * p.cx + tx0 - p.rx) + Sq(s0 * p.cy + ty0 - p.ry))).ToArray();
        var med = res.OrderBy(r => r).ElementAt(res.Length / 2);
        var cut = Math.Max(3 * med, 1.0);
        var keep = pts.Where((_, i) => res[i] <= cut).ToList();
        inliers = keep.Count;
        if (keep.Count < pts.Count && !Solve(keep, out s, out tx, out ty)) return false;
        return s > 0;

        static double Sq(double v) => v * v;
    }

    private static bool Solve(IReadOnlyList<(float cx, float cy, float rx, float ry)> pts, out float s, out float tx, out float ty)
    {
        s = 1; tx = ty = 0;
        if (pts.Count < 3) return false;
        double mcx = 0, mcy = 0, mrx = 0, mry = 0;
        foreach (var p in pts) { mcx += p.cx; mcy += p.cy; mrx += p.rx; mry += p.ry; }
        mcx /= pts.Count; mcy /= pts.Count; mrx /= pts.Count; mry /= pts.Count;
        double num = 0, den = 0;
        foreach (var p in pts)
        {
            double dx = p.cx - mcx, dy = p.cy - mcy;
            num += dx * (p.rx - mrx) + dy * (p.ry - mry);
            den += dx * dx + dy * dy;
        }
        if (den < 1e-6) return false;
        s = (float)(num / den);
        tx = (float)(mrx - s * mcx);
        ty = (float)(mry - s * mcy);
        return float.IsFinite(s) && s > 0;
    }

    /// <summary>Runnable check (POE2Radar.Overlay.exe --selftest): the fit recovers a known pan/zoom with an
    /// outlier present, and placement of a far node round-trips.</summary>
    public static int SelfTest()
    {
        static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL: " + what); }
        var canon = new (float x, float y)[] { (0, 0), (100, 0), (0, 100), (100, 100), (50, 50), (200, 30), (30, 220), (150, 150) };
        const float S = 1.37f, Tx = -812.5f, Ty = 433.25f;
        var pts = canon.Select(c => (c.x, c.y, S * c.x + Tx, S * c.y + Ty)).ToList();
        pts[5] = (pts[5].x, pts[5].y, pts[5].Item3 + 400, pts[5].Item4 - 300);   // a culled node's junk relPos
        Check(Fit(pts, out var s, out var tx, out var ty, out var inl), "fit failed");
        Check(inl == canon.Length - 1, $"outlier not dropped (inliers {inl})");
        Check(Math.Abs(s - S) < 1e-3 && Math.Abs(tx - Tx) < 0.05 && Math.Abs(ty - Ty) < 0.05, $"fit off: s={s} t=({tx},{ty})");
        // A hideout far away (unloaded) lands where the true transform puts it.
        float fx = 5000, fy = -3000;
        Check(Math.Abs(s * fx + tx - (S * fx + Tx)) < 2 && Math.Abs(s * fy + ty - (S * fy + Ty)) < 2, "far placement off");
        Check(!Fit(pts.Take(2).ToList(), out _, out _, out _, out _), "2 points must not fit");
        Check(!Fit(Enumerable.Repeat((1f, 1f, 2f, 2f), 5).ToList(), out _, out _, out _, out _), "no spread must not fit");
        Console.WriteLine("HideoutMemory.SelfTest: OK");
        return 0;
    }
}
