using System.Numerics;
using V2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

/// <summary>
/// Expedition explosive planner. PURE LOGIC, no memory reads. Picks up to <c>charges</c> explosive spots, chained from
/// <c>start</c> (the detonator), each within <c>linkRange</c> of the previous one, to maximise the summed value of the
/// targets that fall inside any blast (<c>radius</c>). All distances are in terrain-grid units.
/// Beam search over candidate spots: every target, the midpoint of every target pair that one blast can cover, and a
/// coarse lattice of stepping stones so the chain can cross empty ground to reach a distant cluster.
/// </summary>
public static class ExpeditionPlanner
{
    public readonly record struct Target(V2 Pos, double Value);
    public sealed record Plan(IReadOnlyList<V2> Spots, double Value, int Covered);

    private const int MaxTargets = 128;   // coverage sets are UInt128 bitmasks
    private const int BeamWidth = 128;    // ponytail: beam search, not exact; widen if it misses obvious chains

    public static Plan Solve(V2 start, IReadOnlyList<Target> targets, int charges, float radius, float linkRange,
                             Func<V2, bool>? canPlace = null)
    {
        var tg = targets.Where(t => t.Value > 0).OrderByDescending(t => t.Value).Take(MaxTargets).ToArray();
        if (tg.Length == 0 || charges <= 0 || radius <= 0 || linkRange <= 0) return new Plan([], 0, 0);
        canPlace ??= _ => true;

        // Candidate spots.
        var cand = new List<V2>();
        foreach (var t in tg) cand.Add(t.Pos);
        for (var i = 0; i < tg.Length; i++)
            for (var j = i + 1; j < tg.Length; j++)
                if (V2.Distance(tg[i].Pos, tg[j].Pos) <= 2 * radius) cand.Add((tg[i].Pos + tg[j].Pos) / 2);
        var min = V2.Min(start, tg.Aggregate(tg[0].Pos, (a, t) => V2.Min(a, t.Pos)));
        var max = V2.Max(start, tg.Aggregate(tg[0].Pos, (a, t) => V2.Max(a, t.Pos)));
        var step = MathF.Max(linkRange * 0.5f, MathF.Max(max.X - min.X, max.Y - min.Y) / 30f);
        for (var x = min.X; x <= max.X; x += step)
            for (var y = min.Y; y <= max.Y; y += step) cand.Add(new V2(x, y));
        cand = cand.Where(canPlace).ToList();

        var cov = new UInt128[cand.Count];
        for (var c = 0; c < cand.Count; c++)
            for (var t = 0; t < tg.Length; t++)
                if (V2.DistanceSquared(cand[c], tg[t].Pos) <= radius * radius) cov[c] |= UInt128.One << t;

        double Gain(UInt128 bits)
        {
            double v = 0;
            var lo = (ulong)bits; var hi = (ulong)(bits >> 64);
            while (lo != 0) { v += tg[BitOperations.TrailingZeroCount(lo)].Value; lo &= lo - 1; }
            while (hi != 0) { v += tg[64 + BitOperations.TrailingZeroCount(hi)].Value; hi &= hi - 1; }
            return v;
        }

        // Node = one placed spot; Parent links rebuild the chain. Pos -1 = the detonator.
        var nodes = new List<(int Cand, int Parent, UInt128 Mask, double Value)>();
        var beam = new List<int>();
        nodes.Add((-1, -1, UInt128.Zero, 0)); beam.Add(0);
        var best = 0;
        var link2 = linkRange * linkRange;
        for (var depth = 0; depth < charges && beam.Count > 0; depth++)
        {
            var next = new List<int>();
            var seen = new HashSet<(int, UInt128)>();
            foreach (var ni in beam)
            {
                var n = nodes[ni];
                var from = n.Cand < 0 ? start : cand[n.Cand];
                for (var c = 0; c < cand.Count; c++)
                {
                    if (c == n.Cand || V2.DistanceSquared(from, cand[c]) > link2) continue;
                    var mask = n.Mask | cov[c];
                    if (!seen.Add((c, mask))) continue;
                    nodes.Add((c, ni, mask, n.Value + Gain(mask & ~n.Mask)));
                    next.Add(nodes.Count - 1);
                }
            }
            next.Sort((a, b) => nodes[b].Value.CompareTo(nodes[a].Value));
            beam = next.Count > BeamWidth ? next.GetRange(0, BeamWidth) : next;
            if (beam.Count > 0 && nodes[beam[0]].Value > nodes[best].Value + 1e-9) best = beam[0];
        }

        var spots = new List<V2>();
        for (var i = best; nodes[i].Cand >= 0; i = nodes[i].Parent) spots.Add(cand[nodes[i].Cand]);
        spots.Reverse();
        return new Plan(spots, nodes[best].Value, (int)UInt128.PopCount(nodes[best].Mask));
    }

    /// <summary>Order already-placed charges along their chain: greedy nearest-next from the detonator (each charge is
    /// linked to the one before it, so the nearest unvisited one is the next link).</summary>
    public static List<V2> OrderChain(V2 start, IReadOnlyList<V2> charges)
    {
        var left = charges.ToList();
        var chain = new List<V2>(left.Count);
        var at = start;
        while (left.Count > 0)
        {
            var i = 0;
            for (var j = 1; j < left.Count; j++) if (V2.DistanceSquared(at, left[j]) < V2.DistanceSquared(at, left[i])) i = j;
            at = left[i]; chain.Add(at); left.RemoveAt(i);
        }
        return chain;
    }

    /// <summary>Runnable check (POE2Radar.Overlay.exe --selftest).</summary>
    public static void SelfTest()
    {
        static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL expedition: " + what); }
        var start = V2.Zero;
        // A near pair, a gold chest worth 3, and a big prize far out of reach.
        var t = new[]
        {
            new Target(new(40, 0), 1), new Target(new(45, 3), 1), new Target(new(80, 0), 3), new Target(new(0, -500), 100),
        };
        var p = Solve(start, t, 3, 10, 50);
        Check(Math.Abs(p.Value - 5) < 1e-9, $"value {p.Value}, want 5");
        var prev = start;
        foreach (var s in p.Spots) { Check(V2.Distance(prev, s) <= 50 + 1e-3, "link range broken"); prev = s; }
        // The prize sits 90 out with link 30: the chain must cross empty ground (stepping stones) to reach it.
        var far = Solve(start, [new Target(new(90, 0), 5), new Target(new(0, 25), 1)], 4, 5, 30);
        Check(far.Value >= 5, $"stepping stones failed: {far.Value}");
        // Blocked ground is never used.
        var blocked = Solve(start, [new Target(new(20, 0), 1)], 2, 5, 50, v => v.X < 10);
        Check(blocked.Spots.All(s => s.X < 10), "placed on blocked ground");
        var chain = OrderChain(new(0, 0), [new(200, 0), new(100, 0), new(300, 10)]);
        Check(chain[0].X == 100 && chain[1].X == 200 && chain[2].X == 300, "chain order");
        // Grand-expedition size: 100 targets over 600×600, 8 charges, must plan fast enough for the world thread.
        var rng = new Random(7);
        var many = Enumerable.Range(0, 100).Select(_ => new Target(new(rng.NextSingle() * 600, rng.NextSingle() * 600), 1 + rng.Next(3))).ToArray();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var big = Solve(new(300, 300), many, 8, 30, 90);
        Check(sw.ElapsedMilliseconds < 1500 && big.Spots.Count > 0, $"big plan {sw.ElapsedMilliseconds} ms, {big.Spots.Count} spots");
        Console.WriteLine($"ExpeditionPlanner: 100 targets, 8 charges → {big.Value} in {sw.ElapsedMilliseconds} ms");
    }
}
