using POE2Radar.Core;
using POE2Radar.Core.Game;
using POE2Radar.Overlay;

if (args.Contains("--selftest")) { ExpeditionPlanner.SelfTest(); Console.WriteLine("ExpeditionPlanner.SelfTest: OK"); return HideoutMemory.SelfTest(); }
if (args.Length > 0 && args[0] == "--flips") return await POE2Radar.Overlay.Pricing.FlipFinder.PrintTop(args.Length > 1 ? args[1] : null);

LogTee.Install();

Console.WriteLine("POE2Radar — map/radar overlay");
Console.WriteLine("=============================");

RadarApp? current = null;
var userQuit = false;
Console.CancelKeyPress += (_, e) => { e.Cancel = true; userQuit = true; current?.RequestShutdown(); };

// Attach → resolve → run. When the game exits, tear everything down and wait for it to come back (C4).
for (var first = true; !userQuit; first = false)
{
    ProcessHandle? attached;
    try { attached = ProcessHandle.AttachToPoE(); }
    catch (System.ComponentModel.Win32Exception ex)
    {
        Console.Error.WriteLine(ex.NativeErrorCode == 5 ? OrCodes.Line("OR-002", ex.Message) : ex.Message);
        return 3;
    }
    using var process = attached;
    if (process is null)
    {
        if (first)
        {
            Console.Error.WriteLine(OrCodes.Line("OR-001", $"PoE2 not running. Looked for: {string.Join(", ", ProcessHandle.DefaultProcessNames.Select(n => n + ".exe"))}."));
            return 1;
        }
        Thread.Sleep(2000);
        continue;
    }
    Console.WriteLine($"Attached to {process.ProcessName} (PID {process.ProcessId})");

    var reader = new MemoryReader(process);
    // Stage 2: drift-prone offsets from config/offsets_override.json (only when its build matches the game).
    foreach (var line in OffsetOverrides.Apply(OverridePath, OffsetOverrides.BuildStamp(process, reader)))
        Console.WriteLine(line);
    var slot = Bootstrap.ResolveGameStateSlot(process, reader);
    if (slot == 0)
    {
        if (RadarApp.RollbackPendingOverride("the GameState chain did not resolve")) continue;
        if (first) return 2;
        Console.WriteLine("Game not ready yet (still loading?). Retrying in 5 s.");
        Thread.Sleep(5000);
        continue;
    }

    Console.WriteLine();
    Console.WriteLine("Radar running. Open the in-game map to see terrain + entities.");
    Console.WriteLine("Atlas: open it in-game; rings are auto-positioned. F10 over a tile = inspect its map/content/biome.");
    Console.WriteLine("Ctrl+C to exit.");

    using (var app = new RadarApp(process, reader, slot))
    {
        current = app;
        app.Run();
        current = null;
        if (app.ReattachRequested) { Console.WriteLine("Reattaching with the new offsets..."); continue; }
        if (!app.GameExited) break;
    }
    Console.WriteLine("\nPoE2 closed. Waiting for it to restart (Ctrl+C to quit)...");
}

Console.WriteLine("Done.");
return 0;

static partial class Program
{
    internal static string OverridePath => Path.Combine(Path.GetDirectoryName(POE2Radar.Overlay.Config.RadarSettings.FilePath)!, OffsetOverrides.FileName);
}
