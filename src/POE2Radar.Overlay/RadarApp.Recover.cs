using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay;

/// <summary>
/// Stage 3: the Control Center's "Recover offsets" and "Map check" buttons. Both run the shipped Research
/// exe (publish\research) as a child process, which inherits the overlay's elevation; the overlay itself
/// only parses the result. Apply writes config/offsets_override.json and reattaches; if the health check
/// after reattach is worse than before, the previous override is restored (OR-070).
/// </summary>
public sealed partial class RadarApp
{
    private sealed class Job
    {
        public required string Kind;
        public volatile bool Running = true;
        public readonly List<string> Lines = [];
        public JsonElement? Result;                     // recover: the @@JSON payload
        public Dictionary<string, int> Proposed = [];   // key -> new offset, what Apply would write
        public string Verdict = "";
        public bool Valid;
    }

    private volatile Job? _job;

    /// <summary>Set when Run returned so Program reattaches (new offsets applied or rolled back).</summary>
    public bool ReattachRequested { get; private set; }

    private static string ResearchExe => Path.Combine(AppContext.BaseDirectory, "research", "POE2Radar.Research.exe");
    private static string PendingPath => Program.OverridePath + ".pending";

    private object StartJob(string kind)
    {
        if (_job is { Running: true }) return new { error = "a job is already running" };
        if (!File.Exists(ResearchExe))
            return new { error = $"Research not found at {ResearchExe}. Rebuild with publish.ps1 (it ships research\\)." };
        var job = new Job { Kind = kind };
        _job = job;
        var args = kind == "recover"
            ? $"--recover-all --json --pid {_process.ProcessId} --config \"{Path.GetDirectoryName(Program.OverridePath)}\""
            : $"--map-watch --secs 15 --pid {_process.ProcessId}";
        new Thread(() => RunJob(job, args)) { IsBackground = true, Name = "POE2Radar.Recover" }.Start();
        return JobJson();
    }

    private void RunJob(Job job, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(ResearchExe, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                RedirectStandardInput = true, WorkingDirectory = Path.GetDirectoryName(ResearchExe)!,
            };
            using var p = Process.Start(psi)!;
            p.ErrorDataReceived += (_, e) => { if (e.Data is { } d) lock (job.Lines) job.Lines.Add("! " + d); };
            p.BeginErrorReadLine();
            while (p.StandardOutput.ReadLine() is { } line)
            {
                if (line.StartsWith("@@JSON ", StringComparison.Ordinal))
                    job.Result = JsonDocument.Parse(line[7..]).RootElement.Clone();
                else lock (job.Lines) job.Lines.Add(line);
            }
            p.WaitForExit();
            if (job.Kind == "recover") EvaluateRecover(job);
            else EvaluateMapCheck(job);
        }
        catch (Exception ex) { job.Verdict = "Could not run Research: " + ex.Message; }
        finally { job.Running = false; }
    }

    private static void EvaluateRecover(Job job)
    {
        if (job.Result is not { } r) { job.Verdict = "Research ended without a result (see output)."; return; }
        job.Valid = r.GetProperty("valid").GetBoolean();
        foreach (var c in r.GetProperty("changes").EnumerateArray())
            if (OffsetOverrides.TryParseHex(c.GetProperty("new").GetString()!, out var v))
                job.Proposed[c.GetProperty("key").GetString()!] = v;
        job.Verdict = job.Proposed.Count == 0
            ? (job.Valid ? "Nothing changed: the current offsets read correctly." : "No candidates found; see the unresolved codes.")
            : job.Valid ? $"{job.Proposed.Count} offset(s) recovered and validated. Apply to use them."
                        : $"{job.Proposed.Count} candidate(s), but some families still fail: not applicable.";
    }

    // MapWatch prints "  0x<el>  +0x168  0x00502EF1 -> 0x005026F1   bits 0x00000800" per changed dword.
    private static readonly Regex MapLine = new(@"\+0x([0-9A-F]+)\s+0x[0-9A-F]+ -> 0x[0-9A-F]+\s+bits 0x([0-9A-F]+)");

    private static void EvaluateMapCheck(Job job)
    {
        var visBit = 1u << Poe2.UiElement.FlagVisibleBit;
        var hits = new HashSet<int>();
        lock (job.Lines)
            foreach (var m in job.Lines.Select(l => MapLine.Match(l)).Where(m => m.Success))
                if ((Convert.ToUInt32(m.Groups[2].Value, 16) & visBit) != 0) hits.Add(Convert.ToInt32(m.Groups[1].Value, 16));
        if (hits.Contains(Poe2.UiElement.Flags)) { job.Valid = true; job.Verdict = $"Visibility bit confirmed at +0x{Poe2.UiElement.Flags:X}. Nothing to change."; }
        else if (hits.Count == 1)
        {
            var off = hits.First();
            job.Valid = true;
            job.Proposed["UiElement.Flags"] = off;
            job.Verdict = $"Visibility bit moved: +0x{Poe2.UiElement.Flags:X} -> +0x{off:X}. Apply to use it.";
        }
        else job.Verdict = hits.Count == 0
            ? "No toggle seen. Press Tab several times during the 15 s, then try again. " + OrCodes.All["OR-040"].Solution
            : $"Several offsets toggled the bit ({string.Join(", ", hits.Select(h => $"+0x{h:X}"))}): pick one by hand.";
    }

    private object JobJson()
    {
        var j = _job;
        if (j is null) return new { kind = (string?)null };
        string[] lines;
        lock (j.Lines) lines = j.Lines.TakeLast(400).ToArray();
        return new
        {
            kind = j.Kind, running = j.Running, verdict = j.Verdict, valid = j.Valid,
            canApply = !j.Running && j.Valid && j.Proposed.Count > 0,
            proposed = j.Proposed.ToDictionary(p => p.Key, p => $"0x{OffsetOverrides.Fields[p.Key].Get():X} -> 0x{p.Value:X}"),
            result = j.Result, lines,
        };
    }

    private object ApplyRecovery()
    {
        var j = _job;
        if (j is null || j.Running || !j.Valid || j.Proposed.Count == 0) return new { error = "nothing to apply" };
        var path = Program.OverridePath;
        var merged = new Dictionary<string, int>(OffsetOverrides.Active);
        foreach (var (k, v) in j.Proposed) merged[k] = v;
        var failingBefore = _health.Count(f => !f.Ok);
        File.WriteAllText(PendingPath, JsonSerializer.Serialize(new PendingOverride(File.Exists(path) ? File.ReadAllText(path) : null, failingBefore)));
        OffsetOverrides.Save(path, Bootstrap.Build, merged);
        Console.WriteLine($"Offset override written ({string.Join(", ", j.Proposed.Select(p => $"{p.Key}=0x{p.Value:X}"))}). Reattaching...");
        _job = null;
        ReattachRequested = true;
        _shutdown = true;
        return new { ok = true };
    }

    private sealed record PendingOverride(string? Previous, int FailingBefore);

    /// <summary>After the health check following an Apply: keep the override if no more families fail than
    /// before, else restore the previous file and reattach (OR-070).</summary>
    private void ResolvePendingOverride(int failingNow)
    {
        if (!File.Exists(PendingPath)) return;
        PendingOverride? pending = null;
        try { pending = JsonSerializer.Deserialize<PendingOverride>(File.ReadAllText(PendingPath)); } catch (JsonException) { }
        if (pending is not null && failingNow > pending.FailingBefore && RollbackPendingOverride(
                $"{failingNow} families fail with the new override (was {pending.FailingBefore})"))
        {
            ReattachRequested = true;
            _shutdown = true;
            return;
        }
        File.Delete(PendingPath);
        Console.WriteLine("Offset override validated by the health check and kept. Commit the values to Poe2Offsets.cs " +
                          "when convenient (research --recover-all prints the lines).");
    }

    /// <summary>Restore the override file saved before the last Apply. False when no Apply is pending.</summary>
    public static bool RollbackPendingOverride(string reason)
    {
        if (!File.Exists(PendingPath)) return false;
        try
        {
            var pending = JsonSerializer.Deserialize<PendingOverride>(File.ReadAllText(PendingPath));
            if (pending?.Previous is { } prev) File.WriteAllText(Program.OverridePath, prev);
            else File.Delete(Program.OverridePath);
        }
        catch (JsonException) { File.Delete(Program.OverridePath); }
        File.Delete(PendingPath);
        Console.WriteLine(OrCodes.Line("OR-070", $"Applied override failed validation ({reason}); previous override restored."));
        return true;
    }
}
