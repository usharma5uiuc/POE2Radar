using System.Text.Json;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Config;
using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

/// <summary>
/// Campaign guidance (5.4): per character, remember visited campaign areas (config/campaign_progress.json) and,
/// in each area, select the exit landmark toward the next main-path area as nav target 0 (first palette
/// colour, legend shows the destination). World thread only.
/// </summary>
public sealed partial class RadarApp
{
    private static string CampaignFile => Path.Combine(Path.GetDirectoryName(RadarSettings.FilePath)!, "campaign_progress.json");
    private Dictionary<string, HashSet<string>>? _campaignAll;   // "league/name" -> visited codes
    private HashSet<string> _campaignVisited = new(StringComparer.OrdinalIgnoreCase);
    private (nint, uint) _campaignArea = (-1, 0);
    private bool _campaignPlaced;            // target selected (or nothing to select) for this area
    private volatile string _campaignStatus = "off";

    private void UpdateCampaign(nint areaInstance, uint areaHash, nint localPlayer, string areaCode, NumVec2 player)
    {
        if (!_settings.CampaignMode) { _campaignStatus = "off"; return; }
        if ((areaInstance, areaHash) != _campaignArea)
        {
            _campaignArea = (areaInstance, areaHash);
            _campaignPlaced = false;
            _rewardsOffered.Clear();
            _rewardTargetIds.Clear();
            _rewardParsedMs = Environment.TickCount64;   // first parse uses the landmark list just read this tick
            if (_actTimes is not null) SaveActTimes();
            _campaignChar = _live.LeagueName(areaInstance) + "/" + _live.PlayerName(localPlayer);
            // Load the character's set in every area; record only main-path areas and towns.
            MarkVisited(_campaignChar, areaCode,
                CampaignGuide.Shared.IndexOf(areaCode) >= 0 || ZoneGuide.Shared.Area(areaCode) is { Town: true });
        }
        if (areaCode.Length == 0) return;
        UpdateCampaignRewards(areaInstance, areaCode, player);
        if (_campaignPlaced) return;

        if (CampaignGuide.Shared.Next(areaCode, _campaignVisited) is not { } next)
        {
            _campaignStatus = $"{ZoneGuide.Shared.FriendlyName(areaCode)}: no unvisited main-path area reachable through labelled exits (town, waypoint or ship next)";
            _campaignPlaced = true;
            return;
        }
        var hopName = ZoneGuide.Shared.FriendlyName(next.Hop);
        var targetName = ZoneGuide.Shared.FriendlyName(next.Target);
        // Exit landmarks whose curated label leads to the hop area. Landmarks fill in a few ticks after a zone
        // change, so keep trying until one shows up.
        // ponytail: nearest by straight line, not flow-field distance; switch to PathPlanner fields if two exits
        // to the same area mislead in practice.
        Poe2Live.Landmark? best = null;
        foreach (var lm in _landmarks)
            // Raw exit data first (handles tiles with two labels), then the curated label (covers user-added labels).
            if ((CampaignGuide.Shared.IsExitTo(areaCode, lm.Path, next.Hop)
                 || lm.CuratedName is { } label && CampaignGuide.Shared.Destinations(label).Contains(next.Hop, StringComparer.OrdinalIgnoreCase))
                && (best is null || NumVec2.DistanceSquared(lm.Center, player) < NumVec2.DistanceSquared(best.Value.Center, player)))
                best = lm;
        if (best is not { } exit)
        {
            _campaignStatus = $"next: {targetName}; looking for the exit to {hopName} (no labelled exit seen yet)";
            return;
        }
        var id = "t:" + exit.Key;
        lock (_navLock)
        {
            _selectedIds.Remove(id);
            _selectedIds.Insert(0, id);
            if (_selectedIds.Count > MaxSelectedTargets) _selectedIds.RemoveAt(_selectedIds.Count - 1);
        }
        _campaignPlaced = true;
        _campaignStatus = next.Hop == next.Target ? $"next: {targetName}" : $"next: {targetName} (via {hopName})";
        Console.WriteLine($"Campaign: {_campaignStatus}");
    }

    // ── Permanent rewards: curated labels carry them in parentheses, e.g. "Beira of the Rotten (10% Cold Res)". ──
    private static readonly string[] RewardWords = ["Passive", "Res", "Spirit", "Life", "Mana", "Jeweller", "Ascend", "Buff"];
    private const float RewardClaimRadius = 25f;                 // grid cells from the landmark centre
    private readonly HashSet<string> _rewardsOffered = [];       // reward keys selected once this area visit
    private IReadOnlyList<Poe2Live.Landmark>? _rewardSource;      // the landmark list _rewardLandmarks was parsed from
    private const long RewardRescanMs = 5000;
    private readonly Dictionary<string, string> _rewardTargetIds = [];   // reward key -> nav id last offered
    private long _rewardParsedMs;
    private readonly List<(Poe2Live.Landmark Lm, string Key)> _rewardLandmarks = [];

    /// <summary>Selects each unclaimed permanent-reward landmark in the area (after the exit), once per visit, so
    /// a manual deselect sticks. Reaching it marks the reward claimed for this character and drops the target.</summary>
    private void UpdateCampaignRewards(nint areaInstance, string areaCode, NumVec2 player)
    {
        // Re-read the area's landmarks and re-parse the rewards every RewardRescanMs: a large area's tiles are not
        // all readable on entry, and Poe2Live otherwise keeps the first (partial) landmark list for the whole visit.
        var nowMs = Environment.TickCount64;
        if (nowMs - _rewardParsedMs >= RewardRescanMs)
        {
            _rewardParsedMs = nowMs;
            _live.InvalidateLandmarks();
            _landmarks = _live.Landmarks(areaInstance);
            _rewardSource = null;
        }
        if (!ReferenceEquals(_rewardSource, _landmarks))
        {
            _rewardSource = _landmarks;
            _rewardLandmarks.Clear();
            foreach (var lm in _landmarks)
            {
                if (lm.CuratedName is not { } label) continue;
                var open = label.IndexOf('(');
                if (open < 0) continue;
                var reward = label[(open + 1)..].TrimEnd(')', ' ');
                if (RewardWords.Any(w => reward.Contains(w, StringComparison.Ordinal)))
                    _rewardLandmarks.Add((lm, $"reward:{areaCode}:{reward}"));
            }
        }
        if (_rewardLandmarks.Count == 0) return;

        // One target per reward (two labels can share one, e.g. Crowbell Start / Arena): the nearest landmark.
        var nearest = new Dictionary<string, Poe2Live.Landmark>();
        foreach (var (lm, key) in _rewardLandmarks)
        {
            if (_campaignVisited.Contains(key)) continue;
            if (!nearest.TryGetValue(key, out var cur) || NumVec2.DistanceSquared(lm.Center, player) < NumVec2.DistanceSquared(cur.Center, player))
                nearest[key] = lm;
        }
        foreach (var (key, lm) in nearest)
        {
            var id = "t:" + lm.Key;
            // ponytail: "claimed" = walked within RewardClaimRadius of the landmark, not a read of the quest flag;
            // walking past an arena without the kill counts too. Read the quest state if that misleads.
            if (NumVec2.Distance(lm.Center, player) < RewardClaimRadius)
            {
                RecordCampaign(_campaignChar, key);
                lock (_navLock)
                {
                    _selectedIds.Remove(id);
                    if (_rewardTargetIds.TryGetValue(key, out var offered)) _selectedIds.Remove(offered);
                }
                Console.WriteLine($"Campaign: reward reached ({key[7..]})");
                continue;
            }
            if (!_rewardsOffered.Add(key))
            {
                // Already offered. A rescan can move the landmark centre (more of its tiles loaded), which changes
                // its id: keep the same slot pointing at the reward if it is still selected.
                if (_rewardTargetIds.TryGetValue(key, out var old) && old != id)
                {
                    _rewardTargetIds[key] = id;
                    lock (_navLock)
                        if (_selectedIds.IndexOf(old) is var at and >= 0 && !_selectedIds.Contains(id)) _selectedIds[at] = id;
                }
                continue;
            }
            _rewardTargetIds[key] = id;
            lock (_navLock)
            {
                if (_selectedIds.Contains(id) || _selectedIds.Count >= MaxSelectedTargets) continue;
                _selectedIds.Insert(Math.Min(1, _selectedIds.Count), id);
            }
            Console.WriteLine($"Campaign: reward target {lm.CuratedName}");
        }
    }

    // ── Leveling HUD: XP multiplier + in-game time per act (config/campaign_times.json, "league/name" -> act -> s). ──
    private static string TimesFile => Path.Combine(Path.GetDirectoryName(RadarSettings.FilePath)!, "campaign_times.json");
    private Dictionary<string, Dictionary<int, double>>? _actTimes;
    private string _campaignChar = "";
    private long _hudLastMs;
    private DateTime _timesSavedUtc;
    private volatile string? _hudLine;
    private volatile int _hudTier;
    private int _bestFor = -1;
    private double _bestTime;

    private void UpdateLevelingHud(string areaCode, int areaLevel)
    {
        var nowMs = Environment.TickCount64;
        var dt = (nowMs - _hudLastMs) / 1000.0;
        _hudLastMs = nowMs;
        if (!_settings.ShowLevelingHud) { _hudLine = null; return; }

        // No monsters in town, so no XP figure there (it would read as a false over-level warning).
        var town = ZoneGuide.Shared.Area(areaCode) is { Town: true } || areaCode.Contains("Hideout", StringComparison.OrdinalIgnoreCase);
        var xp = town ? 1 : ZoneGuide.XpMultiplier(_charLevel, areaLevel);
        var line = town ? "" : $"XP {xp * 100:0}%";
        if (_settings.CampaignMode && _campaignChar.Length > 0 && ZoneGuide.Shared.Area(areaCode) is { Act: > 0 } area)
        {
            _actTimes ??= LoadActTimes();
            if (!_actTimes.TryGetValue(_campaignChar, out var mine)) _actTimes[_campaignChar] = mine = [];
            // ponytail: gaps over 5 s between world ticks (loading screens, game hung) are not counted, so the
            // timer is "in-game time minus long loads"; count them if you want wall-clock splits.
            if (dt is > 0 and < 5) mine[area.Act] = mine.GetValueOrDefault(area.Act) + dt;
            line += $"{(line.Length > 0 ? " | " : "")}Act {area.Act} {Clock(mine.GetValueOrDefault(area.Act))}";
            // Best = fastest finished run of this act (a later act was started) over every character. Only changes
            // when some character enters a new act, so it is recomputed on act change, not every tick.
            if (_bestFor != area.Act)
            {
                _bestFor = area.Act;
                _bestTime = _actTimes.Values.Where(t => t.ContainsKey(area.Act + 1) && t.ContainsKey(area.Act))
                    .Select(t => t[area.Act]).DefaultIfEmpty(0).Min();
            }
            var best = _bestTime;
            if (best > 0) line += $" (best {Clock(best)})";
            if (DateTime.UtcNow - _timesSavedUtc > TimeSpan.FromSeconds(30)) SaveActTimes();
        }
        _hudLine = line;
        _hudTier = xp >= 0.999 ? 0 : xp >= 0.7 ? 1 : 2;
    }

    private static string Clock(double s) => TimeSpan.FromSeconds(s).ToString(s >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    private static Dictionary<string, Dictionary<int, double>> LoadActTimes()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, Dictionary<int, double>>>(File.ReadAllText(TimesFile)) ?? []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    private void SaveActTimes()
    {
        _timesSavedUtc = DateTime.UtcNow;
        try { File.WriteAllText(TimesFile, JsonSerializer.Serialize(_actTimes)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Act times not saved: {ex.Message}"); }
    }

    private void MarkVisited(string character, string areaCode, bool record)
    {
        if (_campaignAll is null)
        {
            try { _campaignAll = JsonSerializer.Deserialize<Dictionary<string, HashSet<string>>>(File.ReadAllText(CampaignFile)); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            _campaignAll ??= [];
        }
        if (!_campaignAll.TryGetValue(character, out var visited))
        {
            // First time this character is seen: count every main-path area before this one as done, so a
            // character already mid-campaign is not sent back to the start of the act.
            visited = new(StringComparer.OrdinalIgnoreCase);
            var idx = CampaignGuide.Shared.IndexOf(areaCode);
            for (var i = 0; i < idx; i++) visited.Add(CampaignGuide.Shared.MainPath[i]);
            _campaignAll[character] = visited;
        }
        _campaignVisited = new HashSet<string>(visited, StringComparer.OrdinalIgnoreCase);
        if (record) RecordCampaign(character, areaCode);
    }

    /// <summary>Adds an area code or reward key to the character's saved progress and writes the file.</summary>
    private void RecordCampaign(string character, string entry)
    {
        if (_campaignAll is null || !_campaignAll.TryGetValue(character, out var visited) || !visited.Add(entry)) return;
        _campaignVisited.Add(entry);
        try { File.WriteAllText(CampaignFile, JsonSerializer.Serialize(_campaignAll)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Campaign progress not saved: {ex.Message}"); }
    }
}
