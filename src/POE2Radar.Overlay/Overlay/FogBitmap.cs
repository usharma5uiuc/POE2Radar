using System.Runtime.InteropServices;
using POE2Radar.Core.Pathfinding;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace POE2Radar.Overlay;

/// <summary>
/// "Explored vs unexplored" tint: one pixel per grid cell, a translucent dark wash over walkable cells the
/// player has not been near. Explored cells and walls stay transparent. Draw-only.
/// <para>Rebuilt when the tracker's <see cref="ExplorationTracker.Version"/> changes, at most every
/// <see cref="MinRebuildMs"/> while walking, so the per-frame cost is one bitmap draw.</para>
/// </summary>
public sealed class FogBitmap : IDisposable
{
    private const long MinRebuildMs = 250;
    private const byte FogAlpha = 110;   // ~0.43: dims rather than hides (black, so premultiplied RGB = 0)

    private readonly ID2D1RenderTarget _renderTarget;
    private ID2D1Bitmap? _bitmap;
    private byte[] _pixels = [];
    private int _builtVersion = -1, _builtW, _builtH;
    private long _builtAt;

    public FogBitmap(ID2D1RenderTarget renderTarget) { _renderTarget = renderTarget; }

    public ID2D1Bitmap? Bitmap => _bitmap;

    public void EnsureBuilt(byte[] walkable, ExplorationTracker explored)
    {
        int w = explored.Width, h = explored.Height;
        if (w <= 0 || h <= 0 || walkable.Length < w * h || explored.Version == _builtVersion) return;
        var now = Environment.TickCount64;
        var resized = w != _builtW || h != _builtH;
        if (!resized && _bitmap is not null && now - _builtAt < MinRebuildMs) return;

        if (_pixels.Length != w * h * 4) _pixels = new byte[w * h * 4];
        var seen = explored.Seen;
        for (var i = 0; i < w * h; i++)
            _pixels[i * 4 + 3] = walkable[i] != 0 && seen[i] == 0 ? FogAlpha : (byte)0;

        _bitmap?.Dispose();
        var props = new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied));
        var pinned = GCHandle.Alloc(_pixels, GCHandleType.Pinned);
        try { _bitmap = _renderTarget.CreateBitmap(new SizeI(w, h), pinned.AddrOfPinnedObject(), (uint)(w * 4), props); }
        finally { pinned.Free(); }

        _builtVersion = explored.Version; _builtW = w; _builtH = h; _builtAt = now;
    }

    public void Dispose() { _bitmap?.Dispose(); _bitmap = null; }
}
