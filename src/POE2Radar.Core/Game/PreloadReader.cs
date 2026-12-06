namespace POE2Radar.Core.Game;

/// <summary>
/// The client's loaded-files table, read the way GameHelper2's PreloadAlert does (its public source): the
/// <see cref="AobPatterns.FileRootRefs"/> slot points at the root buckets, each bucket's data holds pointers to
/// FileInfo records (path std::wstring <c>+0x08</c>, area-change count <c>+0x38</c>), and
/// <see cref="AobPatterns.AreaChangeCounterRefs"/> is the live counter. A file was loaded for the current area when
/// its count equals the counter. ✓ validated live 2026-12-05 on 0.5.5 (Research <c>--preload-files</c>): one match
/// per pattern, ~28k entries, ~8k for a map, growing as the map streams in.
/// <para>Buckets are found by shape (vector-like First/Last pairs in the root array) and every heap pointer in
/// their data is checked against the FileInfo shape, so the bucket-node layout does not need to be known.
/// Not thread-safe: give it its own <see cref="MemoryReader"/>.</para>
/// </summary>
public sealed class PreloadReader
{
    public const int PathOffset = 0x08, CountOffset = 0x38, IgnoreFirstAreas = 2;
    private const int RootHeadBytes = 0x800, InfoBytes = 0x40;

    private readonly MemoryReader _reader;
    private readonly nint _rootSlot, _counter;
    private readonly Dictionary<(long Info, long Name), string?> _paths = new();
    private readonly byte[] _info = new byte[InfoBytes];

    public readonly record struct FileEntry(nint Info, int Count, nint NamePtr, int Len);

    private PreloadReader(MemoryReader reader, nint rootSlot, nint counter)
    {
        _reader = reader;
        _rootSlot = rootSlot;
        _counter = counter;
    }

    /// <summary>Resolves both patterns (one .text scan each). Null when either no longer matches.</summary>
    public static PreloadReader? Create(ProcessHandle process, MemoryReader reader)
    {
        var slot = AobPatterns.FileRootRefs.SelectMany(p => AobScanner.ScanForResolvedAddresses(process, reader, p)).FirstOrDefault();
        var counter = AobPatterns.AreaChangeCounterRefs.SelectMany(p => AobScanner.ScanForResolvedAddresses(process, reader, p)).FirstOrDefault();
        return slot == 0 || counter == 0 ? null : new PreloadReader(reader, slot, counter);
    }

    public int Counter => _reader.TryReadStruct<int>(_counter, out var v) ? v : -1;

    /// <summary>Every FileInfo-shaped entry reachable from the root buckets (count re-read each call).</summary>
    public List<FileEntry> Entries()
    {
        var result = new List<FileEntry>(32768);
        if (!_reader.TryReadStruct<nint>(_rootSlot, out var array) || !IsHeap(array)) return result;
        var head = new byte[RootHeadBytes];
        var got = _reader.TryReadBytes(array, head);
        var seenData = new HashSet<long>();
        var seenInfo = new HashSet<long>();
        for (var off = 0; off + 16 <= got; off += 8)
        {
            var first = BitConverter.ToInt64(head, off);
            var last = BitConverter.ToInt64(head, off + 8);
            if (!IsHeap(first) || last <= first || last - first > 64 << 20 || (last - first) % 8 != 0 || !seenData.Add(first)) continue;
            var data = new byte[last - first];
            var dg = _reader.TryReadBytes((nint)first, data);
            for (var i = 0; i + 8 <= dg; i += 8)
            {
                var p = BitConverter.ToInt64(data, i);
                if (!IsHeap(p) || !seenInfo.Add(p) || _reader.TryReadBytes((nint)p, _info) != InfoBytes) continue;
                var namePtr = BitConverter.ToInt64(_info, PathOffset);
                var len = BitConverter.ToInt64(_info, PathOffset + 0x10);
                var cap = BitConverter.ToInt64(_info, PathOffset + 0x18);
                var count = BitConverter.ToInt32(_info, CountOffset);
                if (!IsHeap(namePtr) || len is < 8 or > 512 || cap < len || cap > 4096 || count is < 0 or > 10_000_000) continue;
                result.Add(new FileEntry((nint)p, count, (nint)namePtr, (int)len));
            }
        }
        return result;
    }

    /// <summary>The entry's path, cached per (record, string) address pair; null when unreadable.</summary>
    public string? Path(FileEntry e)
    {
        if (_paths.TryGetValue((e.Info, e.NamePtr), out var s)) return s;
        if (_paths.Count > 200_000) _paths.Clear();
        var buf = new byte[e.Len * 2];
        s = _reader.TryReadBytes(e.NamePtr, buf) == buf.Length ? System.Text.Encoding.Unicode.GetString(buf) : null;
        if (s is not null && !s.All(c => c is >= ' ' and < (char)0x7F)) s = null;
        return _paths[(e.Info, e.NamePtr)] = s;
    }

    /// <summary>Paths loaded for the current area (count == counter, past the first <see cref="IgnoreFirstAreas"/>
    /// login areas), cut at '@' like GameHelper2. Empty right after login.</summary>
    public HashSet<string> CurrentArea(out int counter)
    {
        counter = Counter;
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (counter <= IgnoreFirstAreas) return set;
        foreach (var e in Entries())
            if (e.Count == counter && Path(e) is { } p)
                set.Add(p.IndexOf('@') is var at and >= 0 ? p[..at] : p);
        return set;
    }

    private static bool IsHeap(long p) => (ulong)p is >= 0x10000 and <= 0x7FFFFFFFFFFF;
}
