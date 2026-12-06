using System.Text;
using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

/// <summary>
/// <c>--preload [--needle Metadata/Monsters/] [--max-gb N]</c>: hunts the client's loaded-files table, the source
/// of PoE1-style preload alerts (which bosses / league encounters an area loaded). Read-only memory scan in two
/// passes over the game's private memory:
/// <list type="number">
/// <item>every UTF-16 string starting with the needle (file paths);</item>
/// <item>every std::wstring that points at one of them (ptr +0x00, length +0x10, capacity +0x18): the file
/// records, or other objects that hold a path (entity details).</item>
/// </list>
/// Then, around each holder, it looks for a 4-byte field shared by most records with few distinct small values:
/// the per-area load counter (PoE1's AreaChangeCount). The files whose counter equals the highest value are this
/// area's loads. Every run saves its path list; the next run (in a different zone) prints the paths that are new
/// since then, which is the preload list even if no counter is found. Run it once in town, then once in a map.
/// </summary>
internal static class PreloadProbe
{
    private const int Chunk = 8 << 20, WinBefore = 0x40, WinAfter = 0x60, MaxStrings = 400_000, MaxListed = 150;
    private static string SavePath => Path.Combine(Path.GetTempPath(), "poe2_preload_paths.txt");

    internal readonly record struct Holder(long Addr, string Path);

    public static int Run(ProcessHandle process, MemoryReader reader, string needle, double maxGb)
    {
        var regions = process.EnumerateReadableRegions(privateOnly: true).ToList();
        var total = regions.Sum(r => r.Size);
        var budget = (long)(maxGb * (1L << 30));
        Console.WriteLine($"{regions.Count} private regions, {total >> 20} MB (cap {budget >> 20} MB). Needle \"{needle}\" (UTF-16).");
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Pass 1: string bodies.
        var pat = Encoding.Unicode.GetBytes(needle);
        var strings = new HashSet<long>();
        ForEachChunk(reader, regions, budget, pat.Length, (addr, span) =>
        {
            for (var i = span.IndexOf(pat); i >= 0 && strings.Count < MaxStrings; )
            {
                if ((i & 1) == 0) strings.Add(addr + i);
                var next = span[(i + 1)..].IndexOf(pat);
                i = next < 0 ? -1 : i + 1 + next;
            }
        });
        Console.WriteLine($"pass 1: {strings.Count} path strings ({sw.ElapsedMilliseconds} ms)");
        if (strings.Count == 0) { Console.WriteLine("No paths found: try --needle Metadata/ or check the game is in an area."); return 1; }

        // Pass 2: std::wstring holders pointing at them.
        var holders = new List<Holder>();
        var seenAt = new HashSet<long>();
        ForEachChunk(reader, regions, budget, 0x20, (addr, span) =>
        {
            var start = (int)((8 - (addr & 7)) & 7);
            for (var i = start; i + 0x20 <= span.Length; i += 8)
            {
                var p = BitConverter.ToInt64(span[i..]);
                if (!strings.Contains(p)) continue;
                var len = BitConverter.ToInt64(span[(i + 0x10)..]);
                var cap = BitConverter.ToInt64(span[(i + 0x18)..]);
                if (len is < 8 or > 512 || cap < len || cap > 4096 || !seenAt.Add(addr + i)) continue;
                var text = ReadPath(reader, (nint)p, (int)len);
                if (text is not null) holders.Add(new Holder(addr + i, text));
            }
        });
        Console.WriteLine($"pass 2: {holders.Count} std::wstring holders ({sw.ElapsedMilliseconds} ms)\n");
        if (holders.Count == 0) { Console.WriteLine("No holders: paths may be stored as UTF-8 or raw pointers; report this."); return 1; }

        // Counter hunt: a field at a fixed offset from the holder, small values, few distinct, shared by most.
        var windows = new Dictionary<long, byte[]>();
        foreach (var h in holders)
        {
            var w = new byte[WinBefore + WinAfter];
            if (reader.TryReadBytes((nint)(h.Addr - WinBefore), w) == w.Length) windows[h.Addr] = w;
        }
        var cands = CounterCandidates(holders, windows);
        Console.WriteLine("Counter candidates (offset from the wstring; share = holders with a small value there):");
        foreach (var c in cands.Take(8))
            Console.WriteLine($"  {(c.Off < 0 ? "-" : "+")}0x{Math.Abs(c.Off):X2}: share {c.Share:P0}, {c.Distinct} distinct, max {c.Max} on {c.MaxCount} files");
        if (cands.Count == 0) Console.WriteLine("  none (the counter may live in a separate table; the path diff below still works)");

        if (cands.FirstOrDefault() is { MaxCount: > 0 } best)
        {
            var current = holders.Where(h => windows.TryGetValue(h.Addr, out var w) && Value(w, best.Off) == best.Max)
                .Select(h => h.Path).Distinct().OrderBy(p => p).ToList();
            Console.WriteLine($"\nFiles with the top counter value ({best.Max}) at {(best.Off < 0 ? "-" : "+")}0x{Math.Abs(best.Off):X2}: {current.Count}");
            foreach (var p in current.Take(MaxListed)) Console.WriteLine($"  {p}");
        }

        var paths = holders.Select(h => h.Path).ToHashSet();
        if (File.Exists(SavePath))
        {
            var before = File.ReadAllLines(SavePath).ToHashSet();
            var fresh = paths.Except(before).OrderBy(p => p).ToList();
            Console.WriteLine($"\nNew since the last run: {fresh.Count} paths");
            foreach (var p in fresh.Take(MaxListed)) Console.WriteLine($"  {p}");
        }
        File.WriteAllLines(SavePath, paths.OrderBy(p => p));
        Console.WriteLine($"\nSaved {paths.Count} paths to {SavePath}. Change zone and run again for the diff. Total {sw.ElapsedMilliseconds} ms.");
        return 0;
    }

    /// <summary><c>--preload-files [--max N]</c>: the GameHelper2-style read. Resolves the File Root and AreaChangeCounter
    /// patterns, finds the root buckets (vector-shaped fields of the root array; their stride is printed so the
    /// layout can be pinned), treats every heap pointer in the bucket data as a FileInfo candidate (path wstring
    /// +0x08, area-change count +0x38) and lists the files whose count equals the live counter: this area's
    /// preloads. Cheap (no full-memory scan): this is the read the overlay would do on zone change.</summary>
    public static int RunFiles(ProcessHandle process, MemoryReader reader, int maxListed)
    {
        var counters = AobPatterns.AreaChangeCounterRefs.SelectMany(p => AobScanner.ScanForResolvedAddresses(process, reader, p)).Distinct().ToList();
        var slots = AobPatterns.FileRootRefs.SelectMany(p => AobScanner.ScanForResolvedAddresses(process, reader, p)).Distinct().ToList();
        Console.WriteLine($"AreaChangeCounter matches: {counters.Count}  {string.Join(", ", counters.Select(a => $"0x{a:X}={ReadInt(reader, a)}"))}");
        Console.WriteLine($"File Root matches: {slots.Count}  {string.Join(", ", slots.Select(a => $"0x{a:X}")) }");
        if (counters.Count == 0 || slots.Count == 0) { Console.WriteLine("A pattern no longer matches (drifted); report this output."); return 1; }

        var files = new Dictionary<long, (string? Path, int Count, nint NamePtr, int Len)>();
        foreach (var slot in slots)
        {
            var array = ReadPtr(reader, slot);
            var head = new byte[0x800];
            var got = array == 0 ? 0 : reader.TryReadBytes(array, head);
            var buckets = new List<(int Off, long First, long Last)>();
            for (var off = 0; off + 16 <= got; off += 8)
            {
                var first = BitConverter.ToInt64(head, off);
                var last = BitConverter.ToInt64(head, off + 8);
                if (IsHeap(first) && last > first && last - first <= 64 << 20 && (last - first) % 8 == 0
                    && !buckets.Any(b => b.First == first)) buckets.Add((off, first, last));
            }
            var strides = buckets.Zip(buckets.Skip(1), (a, b) => b.Off - a.Off).Distinct();
            Console.WriteLine($"slot 0x{slot:X} -> array 0x{array:X}: {buckets.Count} bucket(s), offset stride(s) {string.Join("/", strides.Select(s => $"0x{s:X}"))}");
            foreach (var (_, first, last) in buckets)
            {
                var data = new byte[last - first];
                var dg = reader.TryReadBytes((nint)first, data);
                var info = new byte[0x40];
                for (var i = 0; i + 8 <= dg; i += 8)
                {
                    var p = BitConverter.ToInt64(data, i);
                    if (!IsHeap(p) || files.ContainsKey(p) || reader.TryReadBytes((nint)p, info) != info.Length) continue;
                    var namePtr = BitConverter.ToInt64(info, 0x08);
                    var len = BitConverter.ToInt64(info, 0x18);
                    var cap = BitConverter.ToInt64(info, 0x20);
                    var count = BitConverter.ToInt32(info, 0x38);
                    if (!IsHeap(namePtr) || len is < 8 or > 512 || cap < len || cap > 4096 || count is < 0 or > 10_000_000) continue;
                    files[p] = (null, count, (nint)namePtr, (int)len);
                }
            }
        }
        Console.WriteLine($"{files.Count} file entries");
        if (files.Count == 0) return 1;

        var histogram = files.Values.GroupBy(f => f.Count).OrderByDescending(g => g.Key).Take(6).Select(g => $"{g.Key}:{g.Count()}");
        Console.WriteLine($"area-change counts (newest first, value:files): {string.Join("  ", histogram)}");
        // The live counter is the candidate whose value the newest files carry.
        var counter = counters.Select(a => ReadInt(reader, a)).OrderByDescending(v => files.Values.Count(f => f.Count == v)).First();
        var current = files.Values.Where(f => f.Count == counter && f.Count > 2)
            .Select(f => ReadPath(reader, f.NamePtr, f.Len)?.Split('@')[0]).OfType<string>().Distinct().OrderBy(s => s).ToList();
        Console.WriteLine($"\nCounter {counter}: {current.Count} files loaded for this area" + (current.Count == 0 ? " (none: the counter or count offset is wrong)" : ""));
        foreach (var path in current.Where(s => s.StartsWith("Metadata/", StringComparison.Ordinal)).Take(maxListed)) Console.WriteLine($"  {path}");
        var save = Path.Combine(Path.GetTempPath(), "poe2_preload_current.txt");
        File.WriteAllLines(save, current);
        Console.WriteLine($"\nAll {current.Count} paths (incl. Art/ etc.) saved to {save}.");
        return 0;
    }

    private static int ReadInt(MemoryReader reader, nint a) => reader.TryReadStruct<int>(a, out var v) ? v : -1;
    private static nint ReadPtr(MemoryReader reader, nint a) => reader.TryReadStruct<nint>(a, out var p) && IsHeap(p) ? p : 0;
    private static bool IsHeap(long p) => (ulong)p is >= 0x10000 and <= 0x7FFFFFFFFFFF;

    internal readonly record struct Candidate(int Off, double Share, int Distinct, uint Max, int MaxCount);

    /// <summary>Offsets (relative to the wstring) whose 4-byte value is in 1..1,000,000 for at least half the holders,
    /// with 2..256 distinct values and not part of a usual heap pointer; best share first, then fewer distinct
    /// values. The wstring itself is skipped. Right after login every file may share one value: then only the
    /// path diff between runs works.</summary>
    internal static List<Candidate> CounterCandidates(List<Holder> holders, Dictionary<long, byte[]> windows)
    {
        var list = new List<Candidate>();
        for (var off = -WinBefore; off + 4 <= WinAfter; off += 4)
        {
            if (off is >= 0 and < 0x20) continue;
            var counts = new Dictionary<uint, int>();
            var small = 0;
            var pointers = 0;
            foreach (var w in windows.Values)
            {
                // Either half of a qword that is usually a heap pointer is not a counter (its high dword is "small").
                var q = BitConverter.ToUInt64(w, WinBefore + (off & ~7));
                if (q is >= 0x1_0000_0000 and <= 0x7FFF_FFFF_FFFF) pointers++;
                var v = Value(w, off);
                if (v is 0 or >= 1_000_000) continue;
                small++;
                counts[v] = counts.GetValueOrDefault(v) + 1;
            }
            // A load counter differs between older files and this area's: at least 2 distinct values.
            if (windows.Count == 0 || small < windows.Count / 2 || pointers > windows.Count / 2
                || counts.Count is < 2 or > 256) continue;
            var max = counts.Keys.Max();
            list.Add(new Candidate(off, (double)small / windows.Count, counts.Count, max, counts[max]));
        }
        return list.OrderByDescending(c => c.Share).ThenBy(c => c.Distinct).ToList();
    }

    internal static uint Value(byte[] window, int off) => BitConverter.ToUInt32(window, WinBefore + off);

    private static string? ReadPath(MemoryReader reader, nint addr, int len)
    {
        var buf = new byte[len * 2];
        if (reader.TryReadBytes(addr, buf) != buf.Length) return null;
        var s = Encoding.Unicode.GetString(buf);
        return s.All(c => c is >= ' ' and < (char)0x7F) ? s : null;
    }

    /// <summary>Reads every region in chunks (overlapping by <paramref name="overlap"/> bytes so a match across a
    /// chunk edge is still seen once) until the byte budget is spent.</summary>
    private static void ForEachChunk(MemoryReader reader, List<(nint Address, long Size)> regions, long budget, int overlap,
        SpanAction act)
    {
        var buf = new byte[Chunk + overlap];
        long done = 0;
        foreach (var (baseAddr, size) in regions)
        {
            for (long off = 0; off < size && done < budget; off += Chunk)
            {
                var want = (int)Math.Min(Chunk + overlap, size - off);
                var got = reader.TryReadBytes((nint)(baseAddr + off), buf.AsSpan(0, want));
                done += Math.Min(Chunk, want);
                if (got > 0) act((long)baseAddr + off, buf.AsSpan(0, got));
            }
            if (done >= budget) { Console.WriteLine($"  (stopped at the {budget >> 20} MB cap)"); return; }
        }
    }

    private delegate void SpanAction(long addr, ReadOnlySpan<byte> span);
}
