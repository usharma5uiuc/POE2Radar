using POE2Radar.Core.Game;

namespace POE2Radar.Core.Pathfinding;

/// <summary>
/// Single entry point for draw-only path planning on the radar overlay. Given the live
/// terrain grid and a start/goal in grid coordinates, returns a short list of smoothed
/// grid waypoints (the guidance line to draw), or an empty list if no path exists.
///
/// <para>The path is DRAW-ONLY: it is rendered as a guidance line and never drives input.
/// The grid is binary (0 = blocked, 1 = walkable), so A* runs with <c>flatCost: true</c> and
/// the smoother uses <c>minWalkable = 1</c>.</para>
///
/// <para>Owns and reuses a single <see cref="AStar"/> instance sized to the grid; it is
/// rebuilt only when the grid dimensions change (i.e. on a zone with a different-sized map).
/// Not thread-safe — call from a single tick loop.</para>
///
/// <para>2.5: a goal cell requested a SECOND time is treated as static and gets a <see cref="FlowField"/>;
/// every later plan toward it is a field walk instead of an A*. Goals that move (entity targets) change
/// cell between requests and keep using A*.</para>
/// </summary>
public sealed class PathPlanner
{
    private AStar? _astar;
    private int _gridWidth;
    private int _gridHeight;

    private const int MaxFields = 4;   // ponytail: ~w*h bytes each; LRU of 4 covers a normal target selection
    private byte[]? _fieldsFor;                                         // terrain the fields/goals belong to
    private readonly List<((int x, int y) goal, FlowField field)> _fields = new();   // most recent first
    private readonly HashSet<(int x, int y)> _goalsSeen = new();
    private float[] _dist = Array.Empty<float>();

    /// <summary>
    /// Plan a smoothed, draw-only path from <paramref name="start"/> to <paramref name="goal"/>
    /// (both in grid cells) over <paramref name="terrain"/>. Returns an empty list when no path
    /// is found.
    /// </summary>
    public IReadOnlyList<(int x, int y)> Plan(
        Poe2Live.TerrainData terrain, (int x, int y) start, (int x, int y) goal,
        int maxNodes = 1_000_000)
    {
        if (terrain.Width <= 0 || terrain.Height <= 0) return Array.Empty<(int, int)>();

        if (_astar is null || _gridWidth != terrain.Width || _gridHeight != terrain.Height)
        {
            _astar = new AStar(terrain.Width, terrain.Height);
            _gridWidth = terrain.Width;
            _gridHeight = terrain.Height;
        }

        var reader = new TerrainCellReader(terrain);
        if (!ReferenceEquals(_fieldsFor, terrain.Walkable))
        {
            _fieldsFor = terrain.Walkable; _fields.Clear(); _goalsSeen.Clear();
        }
        if (FieldFor(reader, goal)?.Walk(reader, start.x, start.y) is { } walked)
            return ToWaypoints(PathSmoother.Smooth(reader, walked, minWalkable: 1));

        var path = _astar.FindPath(
            reader,
            new PathCell(start.x, start.y),
            new PathCell(goal.x, goal.y),
            maxNodes,
            flatCost: true);

        if (!path.Found || path.Cells.Count == 0) return Array.Empty<(int, int)>();

        return ToWaypoints(PathSmoother.Smooth(reader, path.Cells, minWalkable: 1));
    }

    private FlowField? FieldFor(TerrainCellReader reader, (int x, int y) goal)
    {
        for (var i = 0; i < _fields.Count; i++)
        {
            if (_fields[i].goal != goal) continue;
            var hit = _fields[i];
            _fields.RemoveAt(i); _fields.Insert(0, hit);
            return hit.field;
        }
        if (_goalsSeen.Count > 512) _goalsSeen.Clear();   // moving targets leave a trail of one-off goals
        if (_goalsSeen.Add(goal)) return null;            // first request: A*; build on the repeat

        var n = reader.Width * reader.Height;
        if (_dist.Length < n) _dist = new float[n];
        var field = FlowField.Build(reader, goal.x, goal.y, _dist);
        if (field is null) return null;
        _fields.Insert(0, (goal, field));
        if (_fields.Count > MaxFields) _fields.RemoveAt(_fields.Count - 1);
        return field;
    }

    private static (int x, int y)[] ToWaypoints(IReadOnlyList<PathCell> smoothed)
    {
        var result = new (int x, int y)[smoothed.Count];
        for (var i = 0; i < smoothed.Count; i++)
            result[i] = (smoothed[i].X, smoothed[i].Y);
        return result;
    }
}
