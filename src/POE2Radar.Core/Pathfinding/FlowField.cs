namespace POE2Radar.Core.Pathfinding;

/// <summary>
/// Reverse-Dijkstra direction field toward one fixed goal (ExileApi Radar's approach). Built once per
/// static target per area; afterwards a route from ANY start is an O(path length) walk instead of an A*.
/// One byte per cell: the index into <see cref="AStar.Neighbors"/> of the step that leads toward the goal.
/// Same 8-neighbour costs and no-corner-cutting rule as <see cref="AStar"/>, flat cost (binary grid).
/// </summary>
public sealed class FlowField
{
    private const byte Unreached = 255, AtGoal = 254;

    private readonly byte[] _dir;
    private readonly int _w, _h, _goalIdx;

    private FlowField(byte[] dir, int w, int h, int goalIdx) { _dir = dir; _w = w; _h = h; _goalIdx = goalIdx; }

    /// <summary>Flood the whole reachable region from the goal (snapped to walkable like A*). Null when the
    /// goal has no walkable cell nearby. <paramref name="dist"/> is caller-owned scratch of length w*h.</summary>
    public static FlowField? Build(ICellReader pf, int gx, int gy, float[] dist)
    {
        int w = pf.Width, h = pf.Height;
        gx = Math.Clamp(gx, 0, w - 1); gy = Math.Clamp(gy, 0, h - 1);
        if (pf.Read(gx, gy) == 0) (gx, gy) = AStar.SnapToWalkable(pf, gx, gy);
        if (pf.Read(gx, gy) == 0) return null;

        var dir = new byte[w * h];
        Array.Fill(dir, Unreached);
        Array.Fill(dist, float.PositiveInfinity, 0, w * h);
        var goalIdx = gy * w + gx;
        dir[goalIdx] = AtGoal; dist[goalIdx] = 0f;

        var open = new PriorityQueue<int, float>();
        open.Enqueue(goalIdx, 0f);
        while (open.TryDequeue(out var idx, out var g))
        {
            if (g > dist[idx]) continue;   // stale entry
            int cx = idx % w, cy = idx / w;
            var nb = AStar.Neighbors;
            for (var k = 0; k < nb.Length; k++)
            {
                var (dx, dy, cost) = nb[k];
                int nx = cx + dx, ny = cy + dy;
                if ((uint)nx >= (uint)w || (uint)ny >= (uint)h || pf.Read(nx, ny) == 0) continue;
                if (dx != 0 && dy != 0 && (pf.Read(nx, cy) == 0 || pf.Read(cx, ny) == 0)) continue;
                var nIdx = ny * w + nx;
                var t = g + cost;
                if (t >= dist[nIdx]) continue;
                dist[nIdx] = t;
                dir[nIdx] = (byte)(k ^ 1);   // Neighbors pairs opposites at k, k^1: step back toward idx
                open.Enqueue(nIdx, t);
            }
        }
        return new FlowField(dir, w, h, goalIdx);
    }

    /// <summary>Cells from <paramref name="sx"/>,<paramref name="sy"/> to the goal. A blocked start snaps to the
    /// nearest walkable cell, as in <see cref="AStar"/>. Null when the start can't reach the goal.</summary>
    public List<PathCell>? Walk(ICellReader pf, int sx, int sy)
    {
        sx = Math.Clamp(sx, 0, _w - 1); sy = Math.Clamp(sy, 0, _h - 1);
        if (pf.Read(sx, sy) == 0) (sx, sy) = AStar.SnapToWalkable(pf, sx, sy);
        var idx = sy * _w + sx;
        if (_dir[idx] == Unreached) return null;

        var cells = new List<PathCell>();
        for (var guard = 0; guard <= _w * _h; guard++)
        {
            int x = idx % _w, y = idx / _w;
            cells.Add(new PathCell(x, y));
            if (idx == _goalIdx) return cells;
            var (dx, dy, _) = AStar.Neighbors[_dir[idx]];
            idx = (y + dy) * _w + (x + dx);
        }
        return null;   // unreachable: a field with a cycle would be a bug
    }
}
