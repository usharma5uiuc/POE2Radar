namespace POE2Radar.Core.Game;

/// <summary>
/// Offset-recovery error codes (OFFSET_RECOVERY_PLAN.md). One catalogue shared by the terminal, the
/// dashboard flags and Research, so the text a user sees is the same everywhere.
/// </summary>
public static class OrCodes
{
    public sealed record Entry(string Code, string Meaning, bool NeedsRe, string Solution, string? Command);

    private const string Research = @"research\POE2Radar.Research.exe";

    public static readonly IReadOnlyDictionary<string, Entry> All = new Entry[]
    {
        new("OR-001", "PoE2 process not found", false,
            "Start the game first (the overlay waits for it after the first attach).", null),
        new("OR-002", "OpenProcess access denied", false,
            "Run the overlay elevated (Run as Administrator), or as the same Windows user as the game.", null),
        new("OR-010", "GameState pattern not found", true,
            "Reverse engineering needed: the code around the 'Game States' pattern changed. Find the xrefs of the " +
            "\"Game States\" string in the new exe (Ghidra, see HANDOFF_RE.md) and look for the cmp [rip+X], reg + jnz " +
            "shape the old pattern matched.", $"{Research} --recover-all"),
        new("OR-011", "Strict pattern failed, relaxed scan found a candidate", false,
            "Paste the proposed pattern into AobPatterns.GameStateRefs, rebuild, and confirm the chain resolves.",
            $"{Research} --recover-all"),
        new("OR-020", "Pointer chain hop failed", false,
            "Run the recovery: it brute-forces InGameState -> AreaInstance -> LocalPlayer and can write the override file.",
            $"{Research} --recover-all --write-override"),
        new("OR-021", "No consistent shift for a chain hop", true,
            "Reverse engineering needed: inspect the hop's object with --devtree and compare against GameHelper2's layout.",
            $"{Research} --devtree"),
        new("OR-030", "Field family drifted", false,
            "Run the recovery (Control Center: Recover offsets) and apply the proposed values after checking them.",
            $"{Research} --recover-all --write-override"),
        new("OR-031", "Field family has no candidate of the expected shape", true,
            "Reverse engineering needed: the structure changed shape. Run the matching --find-* probe or --devtree.",
            $"{Research} --verify-fields"),
        new("OR-040", "Map UI element not found", false,
            "Toggle the map with Tab during the map check (Control Center: Map check), then apply the result.",
            $"{Research} --map-watch"),
        new("OR-050", "Vital offset drifted (self-healed at runtime)", false,
            "Nothing breaks; confirm with --vitals and commit the relocated value to Poe2.Life.", $"{Research} --vitals"),
        new("OR-051", "Vital offset could not be healed", false,
            "HP bars / ES stay off until fixed. Run --vitals and commit the value it shows.", $"{Research} --vitals"),
        new("OR-060", "Read failures stay high", false,
            "Run the offset health check (Control Center); most likely one OR-030 family drifted.",
            $"{Research} --recover-all"),
        new("OR-070", "Applied override failed validation", false,
            "The previous override file was restored. Check the failing family and re-run the recovery.",
            $"{Research} --recover-all"),
        new("OR-090", "Offset outside the recovery's coverage", true,
            "Use the matching probe: --inventory, --atlas-probe, --atlas-graph or --itemdump.", null),
    }.ToDictionary(e => e.Code);

    /// <summary>Terminal line: "[OR-030] detail" plus the expected solution.</summary>
    public static string Line(string code, string detail)
    {
        var e = All[code];
        var cmd = e.Command is null ? "" : $"  Run: {e.Command}";
        return $"[{code}] {detail}\n         Expected solution: {e.Solution}{cmd}";
    }
}
