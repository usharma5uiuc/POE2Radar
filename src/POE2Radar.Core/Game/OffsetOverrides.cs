using System.Globalization;
using System.Text.Json;

namespace POE2Radar.Core.Game;

/// <summary>
/// Stage 2: runtime override for the drift-prone offsets, from <c>config/offsets_override.json</c>:
/// <c>{ "build": "&lt;moduleSize&gt;-&lt;PEtimestamp&gt;", "offsets": { "AreaInstance.LocalPlayer": "0x5E0" } }</c>.
/// Applied only when the build matches the running game, so a stale file can never apply to a new patch.
/// Source is never edited; a confirmed override still gets committed to <see cref="Poe2"/>.
/// </summary>
public static class OffsetOverrides
{
    public const string FileName = "offsets_override.json";

    public static readonly IReadOnlyDictionary<string, (Func<int> Get, Action<int> Set)> Fields =
        new Dictionary<string, (Func<int>, Action<int>)>
        {
            ["InGameState.AreaInstanceData"] = (() => Poe2.InGameState.AreaInstanceData, v => Poe2.InGameState.AreaInstanceData = v),
            ["InGameState.UiRoot"] = (() => Poe2.InGameState.UiRoot, v => Poe2.InGameState.UiRoot = v),
            ["InGameState.Camera"] = (() => Poe2.InGameState.Camera, v => Poe2.InGameState.Camera = v),
            ["AreaInstance.AreaInfoPtr"] = (() => Poe2.AreaInstance.AreaInfoPtr, v => Poe2.AreaInstance.AreaInfoPtr = v),
            ["AreaInstance.LocalPlayer"] = (() => Poe2.AreaInstance.LocalPlayer, v => Poe2.AreaInstance.LocalPlayer = v),
            ["AreaInstance.ServerDataPtr"] = (() => Poe2.AreaInstance.ServerDataPtr, v => Poe2.AreaInstance.ServerDataPtr = v),
            ["AreaInstance.AwakeEntities"] = (() => Poe2.AreaInstance.AwakeEntities, v => Poe2.AreaInstance.AwakeEntities = v),
            ["AreaInstance.SleepingEntities"] = (() => Poe2.AreaInstance.SleepingEntities, v => Poe2.AreaInstance.SleepingEntities = v),
            ["AreaInstance.TerrainMetadata"] = (() => Poe2.AreaInstance.TerrainMetadata, v => Poe2.AreaInstance.TerrainMetadata = v),
            ["AreaInstance.CurrentAreaLevel"] = (() => Poe2.AreaInstance.CurrentAreaLevel, v => Poe2.AreaInstance.CurrentAreaLevel = v),
            ["AreaInstance.CurrentAreaHash"] = (() => Poe2.AreaInstance.CurrentAreaHash, v => Poe2.AreaInstance.CurrentAreaHash = v),
            ["UiElement.Flags"] = (() => Poe2.UiElement.Flags, v => Poe2.UiElement.Flags = v),
            ["UiElement.RelativePos"] = (() => Poe2.UiElement.RelativePos, v => Poe2.UiElement.RelativePos = v),
            ["UiElement.LocalScaleMul"] = (() => Poe2.UiElement.LocalScaleMul, v => Poe2.UiElement.LocalScaleMul = v),
            ["UiElement.SizeW"] = (() => Poe2.UiElement.SizeW, v => Poe2.UiElement.SizeW = v),
            ["UiElement.SizeH"] = (() => Poe2.UiElement.SizeH, v => Poe2.UiElement.SizeH = v),
            ["MapUiElement.Shift"] = (() => Poe2.MapUiElement.Shift, v => Poe2.MapUiElement.Shift = v),
            ["MapUiElement.DefaultShift"] = (() => Poe2.MapUiElement.DefaultShift, v => Poe2.MapUiElement.DefaultShift = v),
            ["MapUiElement.Zoom"] = (() => Poe2.MapUiElement.Zoom, v => Poe2.MapUiElement.Zoom = v),
            ["Life.Health"] = (() => Poe2.Life.Health, v => Poe2.Life.Health = v),
            ["Life.Mana"] = (() => Poe2.Life.Mana, v => Poe2.Life.Mana = v),
            ["Life.EnergyShield"] = (() => Poe2.Life.EnergyShield, v => Poe2.Life.EnergyShield = v),
        };

    /// <summary>Compiled-in values, captured before any override is applied.</summary>
    public static readonly IReadOnlyDictionary<string, int> Defaults = Fields.ToDictionary(f => f.Key, f => f.Value.Get());

    /// <summary>Keys currently overridden (value differs from the compiled default).</summary>
    public static IReadOnlyDictionary<string, int> Active
        => Fields.Where(f => f.Value.Get() != Defaults[f.Key]).ToDictionary(f => f.Key, f => f.Value.Get());

    public sealed record OverrideFile(string Build, Dictionary<string, string> Offsets);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <summary>"&lt;moduleSize&gt;-&lt;PEtimestamp&gt;" of the running game; changes with every patch.</summary>
    public static string BuildStamp(ProcessHandle process, MemoryReader reader)
    {
        reader.TryReadStruct<int>(process.MainModuleBase + 0x3C, out var lfanew);
        reader.TryReadStruct<uint>(process.MainModuleBase + lfanew + 8, out var stamp);
        return $"{process.MainModuleSize:X}-{stamp:X8}";
    }

    public static bool TryParseHex(string s, out int v)
    {
        s = s.Trim();
        return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v)
            : int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
    }

    /// <summary>Reset every field to its default, then apply the file if its build matches. Returns log lines.</summary>
    public static List<string> Apply(string path, string build)
    {
        foreach (var (k, f) in Fields) f.Set(Defaults[k]);
        var log = new List<string>();
        if (!File.Exists(path)) return log;
        OverrideFile? file;
        try { file = JsonSerializer.Deserialize<OverrideFile>(File.ReadAllText(path), Json); }
        catch (Exception ex) { log.Add($"Offset override {path} unreadable, ignored: {ex.Message}"); return log; }
        if (file?.Offsets is null) return log;
        if (!string.Equals(file.Build, build, StringComparison.OrdinalIgnoreCase))
        {
            log.Add($"Offset override is for build {file.Build}, game is {build}: ignored (delete it or re-run the recovery).");
            return log;
        }
        foreach (var (key, val) in file.Offsets)
        {
            if (!Fields.TryGetValue(key, out var f)) { log.Add($"Offset override: unknown key '{key}', skipped."); continue; }
            if (!TryParseHex(val, out var v) || v is < 0 or > 0x10000) { log.Add($"Offset override: bad value '{val}' for {key}, skipped."); continue; }
            f.Set(v);
            log.Add($"Offset override: {key} 0x{Defaults[key]:X} -> 0x{v:X}");
        }
        return log;
    }

    public static void Save(string path, string build, IReadOnlyDictionary<string, int> offsets)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var file = new OverrideFile(build, offsets.ToDictionary(o => o.Key, o => $"0x{o.Value:X}"));
        File.WriteAllText(path, JsonSerializer.Serialize(file, Json));
    }
}
