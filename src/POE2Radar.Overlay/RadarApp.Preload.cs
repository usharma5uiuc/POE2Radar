using POE2Radar.Core;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;

namespace POE2Radar.Overlay;

/// <summary>
/// Preload alerts: what the current area loaded (the client's loaded-files table, <see cref="PreloadReader"/>),
/// matched against <c>config/preload_alerts.txt</c> and shown in a HUD box under the nav header. Scanned on a
/// background task with its own reader, on zone change and then every <see cref="PreloadRescanMs"/>, because a
/// map keeps loading files as it streams in. <c>/api/preloads</c> lists this area's entity paths for writing rules.
/// </summary>
public sealed partial class RadarApp
{
    private static string PreloadAlertsFile => Path.Combine(Path.GetDirectoryName(RadarSettings.FilePath)!, "preload_alerts.txt");
    private const long PreloadRescanMs = 5000;
    private PreloadReader? _preloadReader;                       // scan task only
    private volatile bool _preloadUnavailable;
    private Task? _preloadTask;                                  // world thread
    private long _preloadScanMs;                                 // world thread
    private volatile uint _preloadArea;
    private volatile IReadOnlyList<string> _preloadHits = [];    // alert labels, file order
    private volatile IReadOnlyList<string> _preloadFiles = [];   // this area's entity paths (no file extension)
    private (DateTime Stamp, List<(string Pattern, string Label)> Rules) _preloadRules = (default, []);  // scan task only

    private const string DefaultPreloadAlerts = """
        # POE2Radar preload alerts: one rule per line, <path>;<label>
        # A path ending in * matches any loaded entity path (no file extension) that starts with it; otherwise the
        # path must match exactly. This area's entity paths: http://localhost:7777/api/preloads (or Research
        # --preload-files). Edits apply within 5 s. Starter rules, from paths seen on 0.5.5:
        Metadata/Monsters/RogueExiles/*;Rogue exile
        Metadata/Monsters/LeagueIncursionNew/MiniBosses/*;Incursion miniboss

        """;

    /// <summary>World thread: clears on zone change and starts a scan when due and none is running.</summary>
    private void UpdatePreloads(uint areaHash)
    {
        if (!_settings.ShowPreloadAlerts || _preloadUnavailable) { _preloadHits = []; return; }
        if (areaHash != _preloadArea) { _preloadArea = areaHash; _preloadHits = []; _preloadFiles = []; _preloadScanMs = 0; }
        var now = Environment.TickCount64;
        if (now - _preloadScanMs < PreloadRescanMs || _preloadTask is { IsCompleted: false }) return;
        _preloadScanMs = now;
        _preloadTask = Task.Run(() => ScanPreloads(areaHash));
    }

    private void ScanPreloads(uint area)
    {
        try
        {
            _preloadReader ??= PreloadReader.Create(_process, new MemoryReader(_process));
            if (_preloadReader is null)
            {
                _preloadUnavailable = true;
                Console.WriteLine("Preload alerts: File Root / AreaChangeCounter pattern not found (patch drift); disabled.");
                return;
            }
            var files = _preloadReader.CurrentArea(out _);
            if (area != _preloadArea) return;   // zone changed mid-scan
            _preloadFiles = files.Where(IsEntityPath).Order(StringComparer.Ordinal).ToList();
            _preloadHits = MatchPreloads(LoadPreloadRules(), files);
        }
        catch (Exception ex) { Console.WriteLine($"Preload scan failed: {ex.Message}"); }
    }

    /// <summary>A path with no file extension in its last segment: an entity type, not an asset/template file
    /// (.ao/.ot/.tok load in whole families, so they say little about what is in the area).</summary>
    internal static bool IsEntityPath(string p) => p.StartsWith("Metadata/", StringComparison.Ordinal) && p.LastIndexOf('.') < p.LastIndexOf('/');

    /// <summary>Labels of the rules that hit, in rule order, each once. Prefix rules only consider entity paths.</summary>
    internal static List<string> MatchPreloads(List<(string Pattern, string Label)> rules, IReadOnlySet<string> files)
    {
        var hits = new List<string>();
        foreach (var (pattern, label) in rules)
        {
            // ponytail: a prefix rule scans every file (rules x files, ~10 x 10k every 5 s); index by folder if rules grow large.
            var hit = pattern.EndsWith('*')
                ? files.Any(f => f.StartsWith(pattern[..^1], StringComparison.Ordinal) && IsEntityPath(f))
                : files.Contains(pattern);
            if (hit && !hits.Contains(label)) hits.Add(label);
        }
        return hits;
    }

    /// <summary>"path;label" lines; '#' comments and blanks skipped; a missing label uses the path's last segment.</summary>
    internal static List<(string Pattern, string Label)> ParsePreloadRules(IEnumerable<string> lines)
    {
        var rules = new List<(string, string)>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var semi = line.IndexOf(';');
            var path = (semi < 0 ? line : line[..semi]).Trim();
            var label = semi < 0 ? "" : line[(semi + 1)..].Trim();
            if (path.Length == 0) continue;
            if (label.Length == 0) label = path.TrimEnd('*', '/')[(path.TrimEnd('*', '/').LastIndexOf('/') + 1)..];
            rules.Add((path, label));
        }
        return rules;
    }

    private List<(string Pattern, string Label)> LoadPreloadRules()
    {
        var file = PreloadAlertsFile;
        if (!File.Exists(file)) File.WriteAllText(file, DefaultPreloadAlerts);
        var stamp = File.GetLastWriteTimeUtc(file);
        if (stamp != _preloadRules.Stamp) _preloadRules = (stamp, ParsePreloadRules(File.ReadAllLines(file)));
        return _preloadRules.Rules;
    }

    private object PreloadsJson() => new
    {
        enabled = _settings.ShowPreloadAlerts,
        available = !_preloadUnavailable,
        alerts = _preloadHits,
        files = _preloadFiles,
        rulesFile = PreloadAlertsFile,
    };
}
