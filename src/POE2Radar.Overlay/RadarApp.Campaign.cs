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
            // Load the character's set in every area; record only main-path areas and towns.
            MarkVisited(_live.LeagueName(areaInstance) + "/" + _live.PlayerName(localPlayer), areaCode,
                CampaignGuide.Shared.IndexOf(areaCode) >= 0 || ZoneGuide.Shared.Area(areaCode) is { Town: true });
        }
        if (_campaignPlaced || areaCode.Length == 0) return;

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
        if (!record || !visited.Add(areaCode)) return;
        _campaignVisited.Add(areaCode);
        try { File.WriteAllText(CampaignFile, JsonSerializer.Serialize(_campaignAll)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Campaign progress not saved: {ex.Message}"); }
    }
}
