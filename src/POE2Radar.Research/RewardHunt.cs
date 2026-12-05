using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research;

/// <summary>
/// <c>--reward-hunt [--secs N]</c>: finds where the client keeps permanent campaign rewards (+2 passive items and
/// quest passives, resistances, spirit) and the passive-point counts, so campaign mode can read "claimed" instead of
/// guessing from proximity. One interactive run: snapshot, a still control period (marks fields that change on
/// their own), then one in-game action per Enter, each diffed against the previous snapshot.
/// <para>Snapshotted: ServerData, ServerDataStructure (PlayerServerData[0]) and the Player component, plus the
/// contents of every StdVector-shaped field in them (quest-state and passive-id lists are vectors in PoE1).
/// Reported first: dwords that went up by exactly 2 (the +2 passive count), then single-bit flips (quest flags),
/// then vector size changes, then other small-value changes. Stay in one zone during a run: ServerData can move
/// on a zone change, which forces a re-baseline.</para>
/// </summary>
internal static class RewardHunt
{
    private const int RootWindow = 0x8000, PlayerWindow = 0x1000, MaxVecBytes = 0x10000, MaxLines = 60;

    internal readonly record struct Region(nint Addr, byte[] Bytes);
    internal readonly record struct Change(string Region, int Off, uint Old, uint New, string Kind);

    public static int Run(ProcessHandle process, MemoryReader reader, int controlSecs)
    {
        nint slot = 0;
        foreach (var pat in AobPatterns.GameStateRefs)
            foreach (var s in AobScanner.ScanForResolvedAddresses(process, reader, pat).Distinct())
                if (slot == 0 && new Poe2Live(reader, s).TryResolve(out _, out _, out _)) slot = s;
        if (slot == 0) { Console.Error.WriteLine("Could not resolve chain (in game?)."); return 1; }
        var live = new Poe2Live(reader, slot);

        Console.WriteLine("Reward hunt. Stand still in one zone with the reward ready (item on the ground or in your");
        Console.WriteLine("inventory, or the quest one step from done). Each step: do ONE thing, then press Enter.");
        Console.WriteLine("Good steps, in order: pick up the item; use it (+2 passives); spend one passive point;");
        Console.WriteLine("refund it. Type c + Enter for another still control period, q + Enter to quit.\n");

        var prev = Snap(live, reader);
        if (prev is null) { Console.Error.WriteLine("ServerData unread (in game?)."); return 1; }
        var volatileKeys = new HashSet<(string, int)>();
        Control(live, reader, ref prev, volatileKeys, controlSecs);

        for (var step = 1; ; )
        {
            Console.Write($"\nStep {step} (Enter / c / q): ");
            var line = Console.ReadLine()?.Trim();
            if (line is null || line == "q") return 0;
            if (line == "c") { Control(live, reader, ref prev, volatileKeys, controlSecs); continue; }
            var cur = Snap(live, reader);
            if (cur is null) { Console.WriteLine("  snapshot failed (zoning?); try again."); continue; }
            if (MovedRoots(prev, cur) is { } moved)
            {
                Console.WriteLine($"  {moved} moved (zone change?). Re-baselined; redo the step.");
                prev = cur;
                continue;
            }
            var changes = Diff(prev, cur).Where(c => !volatileKeys.Contains((c.Region, c.Off))).ToList();
            Console.WriteLine($"  step {step}: {changes.Count} change(s) outside the volatile set (level {live.PlayerLevel(LocalPlayer(live))})");
            foreach (var kind in new[] { "+2", "bit", "count", "small" })
            {
                var some = changes.Where(c => c.Kind == kind).ToList();
                if (some.Count == 0) continue;
                Console.WriteLine($"  -- {kind} ({some.Count}) --");
                foreach (var c in some.Take(MaxLines))
                    Console.WriteLine(kind == "count"
                        ? $"    {c.Region}: {c.Old} -> {c.New} bytes"
                        : $"    {c.Region}+0x{c.Off:X4}: 0x{c.Old:X8} -> 0x{c.New:X8}  ({(int)c.Old} -> {(int)c.New})");
            }
            prev = cur;
            step++;
        }
    }

    private static void Control(Poe2Live live, MemoryReader reader, ref Dictionary<string, Region> prev,
        HashSet<(string, int)> volatileKeys, int secs)
    {
        Console.WriteLine($"Control: hold still for {secs} s (no pickups, no skills)...");
        for (var i = 0; i < secs; i++)
        {
            Thread.Sleep(1000);
            if (Snap(live, reader) is not { } cur) continue;
            if (MovedRoots(prev, cur) is null)
                foreach (var c in Diff(prev, cur)) volatileKeys.Add((c.Region, c.Off));
            prev = cur;
        }
        Console.WriteLine($"  {volatileKeys.Count} volatile field(s) will be ignored.");
    }

    private static nint LocalPlayer(Poe2Live live) => live.TryResolve(out _, out _, out var lp) ? lp : 0;

    private static string? MovedRoots(Dictionary<string, Region> a, Dictionary<string, Region> b)
    {
        foreach (var root in new[] { "SD", "SDS", "Player" })
            if (a.TryGetValue(root, out var x) != b.TryGetValue(root, out var y) || x.Addr != y.Addr) return root;
        return null;
    }

    /// <summary>Roots plus the contents of every vector-shaped field in them. Region names are stable across
    /// snapshots ("SD", "SD+0x2F0[]"), so a reallocated vector still compares by content.</summary>
    private static Dictionary<string, Region>? Snap(Poe2Live live, MemoryReader reader)
    {
        if (!live.TryResolve(out _, out var ai, out var lp)) return null;
        var sd = Ptr(reader, ai + Poe2.AreaInstance.ServerDataPtr);
        if (sd == 0) return null;
        var sds = reader.TryReadStruct<StdVector>(sd + Poe2.ServerData.PlayerServerDataVec, out var v) ? Ptr(reader, (nint)v.First) : 0;
        var regions = new Dictionary<string, Region>();
        foreach (var (name, addr, size) in new[] { ("SD", sd, RootWindow), ("SDS", sds, RootWindow), ("Player", live.PlayerComponent(lp), PlayerWindow) })
        {
            if (addr == 0) continue;
            var buf = new byte[size];
            var got = reader.TryReadBytes(addr, buf);
            if (got <= 0) continue;
            regions[name] = new Region(addr, buf[..got]);
            for (var off = 0; off + 24 <= got; off += 8)
            {
                var first = BitConverter.ToInt64(buf, off);
                var last = BitConverter.ToInt64(buf, off + 8);
                var cap = BitConverter.ToInt64(buf, off + 16);
                if (first <= 0x10000 || first > 0x7FFFFFFFFFFF || last <= first || cap < last || last - first > MaxVecBytes) continue;
                var vb = new byte[last - first];
                var vg = reader.TryReadBytes((nint)first, vb);
                if (vg > 0) regions[$"{name}+0x{off:X4}[]"] = new Region((nint)first, vb[..vg]);
            }
        }
        return regions;
    }

    private static nint Ptr(MemoryReader reader, nint addr)
        => reader.TryReadStruct<nint>(addr, out var p) && (ulong)p is >= 0x10000 and <= 0x7FFFFFFFFFFF ? p : 0;

    /// <summary>Dword changes between two snapshots, classified. Pointer/float churn (both values large) is dropped;
    /// a vector whose byte length changed is one "count" change (Old/New = byte lengths) at offset -1, plus its
    /// common prefix compared as usual. Regions present in only one snapshot are reported as count changes.</summary>
    internal static IEnumerable<Change> Diff(Dictionary<string, Region> a, Dictionary<string, Region> b)
    {
        foreach (var name in a.Keys.Union(b.Keys))
        {
            var x = a.TryGetValue(name, out var ra) ? ra.Bytes : [];
            var y = b.TryGetValue(name, out var rb) ? rb.Bytes : [];
            if (x.Length != y.Length) yield return new Change(name, -1, (uint)x.Length, (uint)y.Length, "count");
            var n = Math.Min(x.Length, y.Length);
            for (var off = 0; off + 4 <= n; off += 4)
            {
                var o = BitConverter.ToUInt32(x, off);
                var c = BitConverter.ToUInt32(y, off);
                if (o == c || o >= 0x0010_0000u && c >= 0x0010_0000u) continue;
                var kind = c - o == 2 && o < 0x10000 ? "+2"
                    : System.Numerics.BitOperations.PopCount(o ^ c) == 1 ? "bit"
                    : "small";
                yield return new Change(name, off, o, c, kind);
            }
        }
    }
}
