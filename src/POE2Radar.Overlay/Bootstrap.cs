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
    public static nint ResolveGameStateSlot(ProcessHandle process, MemoryReader reader)
    {
        if (AobPatterns.GameStateRefs.Length == 0)
        {
            Console.Error.WriteLine("No GameState AOB patterns committed.");
            return 0;
        }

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
                    return slot;
                }
            }
        }

        if (firstHit is null)
        {
            // PE header: e_lfanew at +0x3C, TimeDateStamp at NT header +8. Changes on every game patch.
            reader.TryReadStruct<int>(process.MainModuleBase + 0x3C, out var lfanew);
            reader.TryReadStruct<uint>(process.MainModuleBase + lfanew + 8, out var stamp);
            Console.Error.WriteLine($"No GameState AOB match ({AobPatterns.GameStateRefs.Length} pattern(s); module " +
                $"{Path.GetFileName(process.ModulePath)} size 0x{process.MainModuleSize:X}, PE timestamp 0x{stamp:X8}).");
            Console.Error.WriteLine("Game likely patched: run POE2Radar.Research --recover, then --verify-fields, then --map-watch.");
            return 0;
        }
        Console.Error.WriteLine("Pattern matched but no slot resolved to an in-game chain.");
        Console.Error.WriteLine("  " + firstHit.DescribeResolveFailure());
        return 0;
    }
}
