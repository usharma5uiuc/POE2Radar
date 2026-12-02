namespace POE2Radar.Core.Pathfinding;

/// <summary>
/// Records which grid cells the player has been near, so the renderer can dim the unexplored part of
/// the map. Pure visual bookkeeping: reads nothing, writes nothing to the game.
/// <para>One byte per terrain cell. Each <see cref="Update"/> stamps a disc of <see cref="RevealRadius"/>
/// cells around the player. The grid resets when the area hash or terrain size changes, so returning to
/// the same instance (town portal back in) keeps what was explored.</para>
/// </summary>
public sealed class ExplorationTracker
{
    private byte[] _seen = [];
    private int _w, _h, _lastCx = int.MinValue, _lastCy;
    private uint _area;

    /// <summary>Radius, in grid cells, of the disc revealed around the player each update.</summary>
    public int RevealRadius { get; set; } = 36;

    /// <summary>Bumped whenever the grid changes (new cells revealed or a reset); cheap rebuild key.</summary>
    public int Version { get; private set; }

    public int Width => _w;
    public int Height => _h;

    /// <summary>Per-cell flags, row-major, nonzero = explored. Length Width*Height.</summary>
    public ReadOnlySpan<byte> Seen => _seen;

    public bool IsExplored(int x, int y) => (uint)x < (uint)_w && (uint)y < (uint)_h && _seen[y * _w + x] != 0;

    public void Update(float playerGridX, float playerGridY, uint areaHash, int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        if (areaHash != _area || width != _w || height != _h)
        {
            _seen = new byte[width * height];
            _w = width; _h = height; _area = areaHash; _lastCx = int.MinValue;
            Version++;
        }

        int cx = (int)playerGridX, cy = (int)playerGridY;
        if (cx == _lastCx && cy == _lastCy) return;
        _lastCx = cx; _lastCy = cy;

        var r = RevealRadius;
        var added = false;
        for (var y = Math.Max(0, cy - r); y <= Math.Min(_h - 1, cy + r); y++)
        {
            var dy = y - cy;
            for (var x = Math.Max(0, cx - r); x <= Math.Min(_w - 1, cx + r); x++)
            {
                var dx = x - cx;
                if (dx * dx + dy * dy > r * r) continue;
                ref var c = ref _seen[y * _w + x];
                if (c == 0) { c = 1; added = true; }
            }
        }
        if (added) Version++;
    }
}
