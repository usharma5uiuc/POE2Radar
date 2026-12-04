using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay;

/// <summary>
/// Resolves the PoE2 GameState global-pointer slot via the "Game States" AOB pattern, validated
/// by confirming the full chain resolves to a real local player. Returns the slot address (the
/// thing the RIP-relative instruction points at); deref it each tick to get the live GameState.
/// </summary>
internal static class Bootstrap
{
    /// <summary>Running game build, "&lt;moduleSize&gt;-&lt;PEtimestamp&gt;" (set on every resolve attempt).</summary>
    public static string Build { get; private set; } = "";
    /// <summary>Previous build when the game was patched since the last successful run, else null.</summary>
    public static string? PatchedFrom { get; private set; }

    public static nint ResolveGameStateSlot(ProcessHandle process, MemoryReader reader)
    {
        if (AobPatterns.GameStateRefs.Length == 0)
        {
            Console.Error.WriteLine("No GameState AOB patterns committed.");
            return 0;
        }

        // PE header: e_lfanew at +0x3C, TimeDateStamp at NT header +8. Changes on every game patch.
        reader.TryReadStruct<int>(process.MainModuleBase + 0x3C, out var lfanew);
        reader.TryReadStruct<uint>(process.MainModuleBase + lfanew + 8, out var stamp);
        var build = Build = $"{process.MainModuleSize:X}-{stamp:X8}";
        var buildFile = Path.Combine(Path.GetDirectoryName(POE2Radar.Overlay.Config.RadarSettings.FilePath)!, "last_game_build.txt");
        var lastBuild = File.Exists(buildFile) ? File.ReadAllText(buildFile).Trim() : null;
        PatchedFrom = lastBuild is not null && lastBuild != build ? lastBuild : null;
        if (PatchedFrom is not null)
            Console.WriteLine($"Game patched since the last successful run (build {lastBuild} -> {build}). If anything " +
                "reads wrong, the offset health check below says which family.");

        Console.WriteLine("Scanning for GameState via 'Game States' AOB pattern...");
        Poe2Live? firstHit = null;
        foreach (var pattern in AobPatterns.GameStateRefs)
        {
            foreach (var slot in AobScanner.ScanForResolvedAddresses(process, reader, pattern).Distinct())
            {
                var live = new Poe2Live(reader, slot);
                firstHit ??= live;
                if (live.TryResolve(out _, out _, out var localPlayer))
                {
                    Console.WriteLine($"  GameState slot: 0x{slot:X16}  (LocalPlayer 0x{localPlayer:X16})");
                    if (lastBuild != build)
                        try { File.WriteAllText(buildFile, build); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    return slot;
                }
            }
        }

        if (firstHit is null)
        {
            Console.Error.WriteLine(OrCodes.Line("OR-010", $"No GameState AOB match ({AobPatterns.GameStateRefs.Length} pattern(s); module " +
                $"{Path.GetFileName(process.ModulePath)} size 0x{process.MainModuleSize:X}, PE timestamp 0x{stamp:X8}). " +
                "If --recover-all finds a relaxed match it reports OR-011 with a proposed pattern instead."));
            return 0;
        }
        Console.Error.WriteLine(OrCodes.Line("OR-020", "Pattern matched but no slot resolved to an in-game chain. " + firstHit.DescribeResolveFailure()));
        return 0;
    }
}
