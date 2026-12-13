using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Overlay;

/// <summary>Control Center backend: offset health check (stage 1), error flags, recent log.</summary>
public sealed partial class RadarApp
{
    private volatile IReadOnlyList<FamilyResult> _health = [];
    private DateTime _healthAt;
    private int _healthRunning;
    private volatile float _lastFailRate;
    private volatile string _lastFailStatuses = "";

    /// <summary>Runs the offset health check on a worker thread with its own reader. loud: print every family
    /// (after a patch); otherwise one summary line plus any DRIFT lines.</summary>
    private void RunHealthCheckAsync(bool loud)
    {
        if (Interlocked.Exchange(ref _healthRunning, 1) == 1) return;
        new Thread(() =>
        {
            try
            {
                var res = OffsetHealth.Check(new MemoryReader(_process), _gameStateSlot).ToList();
                res.Add(VitalsFamily());
                _health = res;
                _healthAt = DateTime.Now;
                var bad = res.Where(f => !f.Ok).ToList();
                Console.WriteLine($"Offset health: {res.Count - bad.Count}/{res.Count} families pass" +
                                  (Bootstrap.PatchedFrom is not null ? " (game patched since the last run)" : "") + ".");
                foreach (var f in loud ? res : bad)
                    Console.WriteLine(f.Ok ? $"  PASS  {f.Family,-10} {f.Detail}" : "  " + OrCodes.Line(f.Code, $"{f.Family} DRIFT: {f.Detail}"));
                ResolvePendingOverride(bad.Count);
            }
            catch (Exception ex) { Console.Error.WriteLine($"Offset health check failed: {ex.Message}"); }
            finally { _healthRunning = 0; }
        }) { IsBackground = true, Name = "POE2Radar.Health" }.Start();
    }

    private FamilyResult VitalsFamily()
    {
        if (_live.VitalOffsets is not { } v)
            return new("Vitals", "OR-050", true, "not checked yet (no Life component read so far)");
        if (!v.EsKnown)
            return new("Vitals", "OR-051", false, $"EnergyShield 0x{Poe2.Life.EnergyShield:X} could not be confirmed; ES reads suppressed");
        var drift = v.Health != Poe2.Life.Health || v.EnergyShield != Poe2.Life.EnergyShield;
        return new("Vitals", "OR-050", !drift, drift
            ? $"self-healed: Health 0x{Poe2.Life.Health:X}->0x{v.Health:X}, ES 0x{Poe2.Life.EnergyShield:X}->0x{v.EnergyShield:X}"
            : $"Health 0x{v.Health:X}, ES 0x{v.EnergyShield:X}");
    }

    private object OffsetsJson() => new
    {
        build = Bootstrap.Build,
        patchedFrom = Bootstrap.PatchedFrom,
        checkedAt = _healthAt == default ? null : _healthAt.ToString("HH:mm:ss"),
        running = _healthRunning == 1,
        overrides = OffsetOverrides.Active.ToDictionary(o => o.Key, o => $"0x{OffsetOverrides.Defaults[o.Key]:X} -> 0x{o.Value:X}"),
        families = _health.Select(f => new { f.Family, f.Code, f.Ok, f.Detail }),
    };

    private record Flag(string Code, string Severity, string Title, string Detail, string Solution, string? Command);

    private static Flag OrFlag(string code, string severity, string title, string detail)
    {
        var e = OrCodes.All[code];
        return new(code, severity, title, detail, e.Solution, e.Command);
    }

    /// <summary>Active conditions for the Control Center, ok ones included so the panel shows what was checked.</summary>
    private List<Flag> BuildFlags()
    {
        var flags = new List<Flag>();
        foreach (var f in _health)
            flags.Add(OrFlag(f.Code, f.Ok ? "ok" : f.Code == "OR-050" ? "warn" : "error", $"{f.Family} offsets", f.Detail));
        if (_health.Count == 0)
            flags.Add(new("", "warn", "Offset health", "not run yet", "Press Re-check.", null));

        var hot = _lastFailRate >= HotFailPerSec;
        flags.Add(OrFlag("OR-060", hot ? (_failHotWindows >= 3 ? "error" : "warn") : "ok", "Read failures",
            $"{_lastFailRate:F0}/s non-null over the last minute" + (_lastFailStatuses.Length > 0 ? $" ({_lastFailStatuses})" : "")
            + (hot ? $", high {_failHotWindows} minute(s) in a row" : "")));

        flags.Add(new("", _window.UsesComposition || _settings.LegacyLayeredPresent ? "ok" : "warn", "Renderer",
            _window.UsesComposition ? "DirectComposition" : "layered window" + (_settings.LegacyLayeredPresent ? " (forced by setting)" : " (DirectComposition failed to start)"),
            "If the overlay is blank or not transparent, toggle LegacyLayeredPresent and restart.", null));

        if (_settings.CampaignMode)
            flags.Add(new("", _campaignStatus.StartsWith("next:", StringComparison.Ordinal) && !_campaignStatus.Contains("looking") ? "ok" : "warn",
                "Campaign guidance", _campaignStatus, "Exits come from curated landmark labels; hubs (town, waypoint, ship) are not routed.", null));

        flags.Add(new("", Bootstrap.PatchedFrom is null ? "ok" : "warn", "Game build",
            Bootstrap.PatchedFrom is null ? Bootstrap.Build : $"patched {Bootstrap.PatchedFrom} -> {Bootstrap.Build}",
            "After a patch, check the offset families above; recover any that drifted.", null));
        return flags;
    }

    /// <summary>Control Center routes for <see cref="Web.ApiServer.ControlHandler"/>; null = not ours.</summary>
    private object? HandleControl(string path, string method, string body)
    {
        switch (path)
        {
            case "/api/offsets":
                if (method == "POST") RunHealthCheckAsync(loud: true);
                return OffsetsJson();
            case "/api/flags":
                return new { flags = BuildFlags() };
            case "/api/log":
                return new { lines = LogTee.Recent() };
            case "/api/recover":
                // POST {"kind":"recover"|"mapcheck"} starts a job; POST {"apply":true} applies the last result.
                if (method == "POST")
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("apply", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.True) return ApplyRecovery();
                    var kind = root.TryGetProperty("kind", out var k) ? k.GetString() : null;
                    return kind is "recover" or "mapcheck" ? StartJob(kind) : new { error = "kind must be recover or mapcheck" };
                }
                return JobJson();
            case "/api/hideout-memory":
                // POST {"forget":true} drops every remembered hideout (and the position anchors) for this league + character.
                if (method == "POST" && body.Contains("\"forget\"") && body.Contains("true")) _hideoutMem.Clear();
                return new { enabled = _settings.HideoutMemory, key = _hideoutMem.Key, count = _hideoutMem.Count, anchors = _hideoutMem.AnchorCount };
            case "/api/expedition":
                return ExpeditionApi();
            case "/api/buffs":
                // The local player's active buffs (id, seconds total/left, charges); total/left are null when permanent.
                lock (_liveApi)
                {
                    if (!_liveApi.TryResolve(out _, out _, out var lp) || _liveApi.PlayerBuffs(lp) is not { } buffs)
                        return new { inGame = false, buffs = Array.Empty<object>() };
                    static float? Finite(float f) => float.IsFinite(f) ? MathF.Round(f, 2) : null;
                    return new { inGame = true, buffs = buffs.OrderBy(b => b.Id).Select(b => new { id = b.Id, total = Finite(b.TotalTime), left = Finite(b.TimeLeft), charges = b.Charges }) };
                }
            case "/api/quest-scan":
                // Quest-relevant entities seen in the current area (also appended to logs/quest_scan.jsonl).
                return new { area = _qsAreaName, entries = _qsCurrent };
            case "/api/flips":
                // Exchange flip leads from poe.ninja averages (read-only; kicks a throttled background refresh).
                _flips ??= new Pricing.FlipFinder(_priceBook);
                return _flips.Json(System.Web.HttpUtility.ParseQueryString(body).Get("league"));
            default:
                return null;
        }
    }
}
