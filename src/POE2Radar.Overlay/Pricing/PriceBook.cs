using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// Result of a price lookup. <see cref="Exalted"/> is the item's value in Exalted Orbs (PoE2's base
/// economy unit). <see cref="Quantity"/> is the listing count / trade volume — a confidence signal:
/// low-volume rows are often mislisted (a 2-listing leveling unique priced at 5000 div).
/// </summary>
public readonly record struct PriceResult(string Name, double Exalted, int Quantity, string Category)
{
    public bool LowConfidence(int minQty) => Quantity < minQty;
}

/// <summary>
/// Centralized price source, ported in spirit from the user's PoE1 NinjaPriceService and built around
/// the live <b>poe.ninja</b> PoE2 economy API (the gold-standard source, estimated off the official trade
/// API). Fetches the current league's currency-like + unique prices, converts everything to Exalted, and
/// indexes them by normalized name AND by 2D-art basename (the bridge to in-game item reads: a dropped
/// item's RenderItem .dds basename equals poe.ninja's icon basename), caches to disk, and refreshes on a
/// TTL. Reads are lock-free off volatile snapshots; the whole index is swapped atomically.
///
/// <para>Two poe.ninja endpoints, both returning all rows in one (un-paginated) response:</para>
/// <list type="bullet">
///   <item><b>exchange</b> (<c>.../exchange/current/overview?type=…</c>) — fungible/currency-like rows.
///   <c>items[]</c> maps id→name/image, <c>lines[]</c> carries the price; joined by id.</item>
///   <item><b>stash item</b> (<c>.../stash/current/item/overview?type=Unique…</c>) — uniques, with
///   name/icon/price/listingCount all inline on each <c>lines[]</c> row.</item>
/// </list>
///
/// <para>Price unit: every line's <c>primaryValue</c> is in <b>Divine Orbs</b> (validated against known
/// anchors — Divine=1, Exalted≈0.0066, and the dirt-cheap unique floor ≈0.0017 div), and
/// <c>core.rates.exalted</c> is Exalted-per-Divine, so <c>ex = primaryValue × rates.exalted</c> uniformly.</para>
///
/// <para>League names come from poe.ninja's own <c>/poe2/api/data/index-state</c> (<c>economyLeagues</c>,
/// newest challenge league first). poe2scout's <c>/Leagues</c> was used before; by 2026-12 it serves an HTML
/// page instead of JSON. A new league is picked up from game memory (<see cref="SetDetectedLeague"/>), and
/// unknown categories just return no rows, so a league with nothing indexed yet backs off instead of spinning.</para>
///
/// <para>This is the recyclable data source: ground-loot valuation, runeforge rewards, expedition choices,
/// ritual/vendor overlays all consume <see cref="TryByArt"/> / <see cref="TryByName"/>.</para>
/// </summary>
public sealed class PriceBook
{
    // poe.ninja "stash item" overview types (icon → art basename + price inline per line). Mostly
    // uniques, plus PrecursorTablets (the atlas/tower tablets — Overseer/Breach/Ritual/… Tablet), which
    // share this endpoint's shape rather than the exchange one.
    private static readonly string[] UniqueTypes =
        { "UniqueWeapons", "UniqueArmours", "UniqueAccessories", "UniqueFlasks", "UniqueJewels",
          "UniqueTablets", "PrecursorTablets", "UniqueCharms" };

    // poe.ninja "exchange" currency-like types. Superset of the old poe2scout set — includes
    // SoulCores (poe2scout's "ultimatum"), UncutGems (Uncut Skill/Spirit/Support Gem by level) and
    // LineageSupportGems (named, tradeable). NOTE: individual CUT active skill gems (e.g. "Rain of
    // Blades") are not a traded market on poe.ninja or anywhere — only UncutGems carry a value.
    // "Verisium" is the Expedition-2 / rune-crafting currency family (Runes of Aldur): the Alloys
    // (Mystic/Prismatic/Swift/Runic/… Alloy), Verisium, Starlit Ores, and Crests — the runeforge reward
    // pool. Without it those rewards have no price and draw no overlay label.
    internal static readonly string[] ExchangeTypes =
        { "Currency", "Runes", "Fragments", "Essences", "Expedition", "Verisium", "Breach", "Ritual",
          "Delirium", "UncutGems", "Abyss", "SoulCores", "LineageSupportGems", "Idols" };

    private const string NinjaExchange = "https://poe.ninja/poe2/api/economy/exchange/current/overview";
    private const string NinjaStashItem = "https://poe.ninja/poe2/api/economy/stash/current/item/overview";

    internal static readonly HttpClient Http = CreateHttp();
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _cachePath;
    private readonly object _gate = new();

    // Atomically-swapped snapshots (volatile; lock-free reads on the tick/render thread).
    private volatile Dictionary<string, PricedItem> _byArt = new(StringComparer.OrdinalIgnoreCase);
    private volatile Dictionary<string, PricedItem> _byName = new(StringComparer.OrdinalIgnoreCase);

    private volatile bool _fetching;
    private DateTime _lastFetchUtc = DateTime.MinValue;
    private string _league = "";
    private string? _leagueOverride;
    private volatile string? _detectedLeague; // league name read from game memory (Poe2Live.LeagueName)

    public double ExPerDivine { get; private set; } = 1;

    // Mature-economy reference: each unique's price RANK among all uniques (percentile, 1 = most expensive),
    // the highest seen in any league this tool has priced (price_reference.json next to the cache). Every patch
    // resets the economy: a fresh league has no listings for chase uniques (Mageblood) and deflated prices,
    // while an old league or Standard is hyperinflated (hundreds of ex per div), so absolute values don't carry
    // across leagues but ranks do. Callers use it as a tier floor. Low-volume rows are skipped so one troll
    // listing can't pin a leveling unique at the top forever.
    private const int ReferenceMinQty = 5;
    private volatile Dictionary<string, double> _refRank = new(StringComparer.OrdinalIgnoreCase);
    private string RefPath => Path.Combine(Path.GetDirectoryName(_cachePath) ?? "", "price_reference.json");
    // The live book's own unique ranks (same rule; empty while the league is too thin to rank).
    private volatile Dictionary<string, double> _liveRank = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Best price rank (0..1, 1 = most expensive unique) from the live league or the mature reference.</summary>
    public double UniqueRank(string? name) => Math.Max(ReferenceRank(name),
        !string.IsNullOrWhiteSpace(name) && _liveRank.TryGetValue(Normalize(name), out var d) ? d : 0);
    public double ReferenceRank(string? name) =>
        !string.IsNullOrWhiteSpace(name) && _refRank.TryGetValue(Normalize(name), out var d) ? d : 0;
    public double ExPerChaos { get; private set; } = 1;
    public bool IsLoaded => _byName.Count > 0 || _byArt.Count > 0;
    public int ItemCount => _byArt.Count + _byName.Count;
    public string League => _league;
    public string Status { get; private set; } = "not started";
    public DateTime LastFetchUtc => _lastFetchUtc;
    public int RefreshIntervalMinutes { get; set; } = 30;

    private sealed record PricedItem(string Name, double Exalted, int Quantity, string Category);

    public PriceBook(string cachePath, string? leagueOverride = null)
    {
        _cachePath = cachePath;
        _leagueOverride = string.IsNullOrWhiteSpace(leagueOverride) ? null : leagueOverride.Trim();
        try { if (File.Exists(RefPath)) _refRank = new(JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(RefPath)) ?? new(), StringComparer.OrdinalIgnoreCase); }
        catch { }
        TryLoadCache();
    }

    private static HttpClient CreateHttp()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("POE2Radar-PriceBook");
        return c;
    }

    /// <summary>Set/clear a manual league (e.g. from settings); triggers a refresh if it changed.</summary>
    public void SetLeagueOverride(string? league)
    {
        var v = string.IsNullOrWhiteSpace(league) ? null : league.Trim();
        if (v == _leagueOverride) return;
        _leagueOverride = v;
        _lastFetchUtc = _retryAtUtc = DateTime.MinValue; // force the next RefreshIfDue to re-fetch
    }

    private string[] _extraTypes = [];

    /// <summary>Extra poe.ninja categories from settings (comma separated), for a new league mechanic's
    /// currency that the built-in lists don't know yet. "Unique*" names use the stash endpoint, the rest the
    /// exchange one. Built-in names are ignored. Triggers a re-fetch when the set changes.</summary>
    public void SetExtraTypes(string? csv)
    {
        var v = (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => !ExchangeTypes.Contains(t, StringComparer.OrdinalIgnoreCase) && !UniqueTypes.Contains(t, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (v.SequenceEqual(_extraTypes, StringComparer.OrdinalIgnoreCase)) return;
        _extraTypes = v;
        _lastFetchUtc = _retryAtUtc = DateTime.MinValue;
    }

    /// <summary>True for a category that came from <see cref="SetExtraTypes"/>.</summary>
    public bool IsExtraType(string category) => _extraTypes.Contains(category, StringComparer.OrdinalIgnoreCase);

    /// <summary>Report the league read from game memory (Poe2Live.LeagueName, e.g. "HC Runes of Aldur").
    /// When no manual override is set, this is what we price against — it disambiguates the softcore vs
    /// hardcore league that poe2scout reports both as current. Triggers a re-fetch when it changes.</summary>
    public void SetDetectedLeague(string? league)
    {
        var v = string.IsNullOrWhiteSpace(league) ? null : league.Trim();
        if (v == _detectedLeague) return;
        _detectedLeague = v;
        if (_leagueOverride == null) _lastFetchUtc = _retryAtUtc = DateTime.MinValue; // only matters when auto-detecting
    }

    /// <summary>Call periodically (cheap when not due). Kicks a background fetch when stale and not already running.</summary>
    public void RefreshIfDue()
    {
        if (_fetching) return;
        if (DateTime.UtcNow - _lastFetchUtc < TimeSpan.FromMinutes(RefreshIntervalMinutes)) return;
        if (DateTime.UtcNow < _retryAtUtc) return;
        _fetching = true;
        _ = Task.Run(FetchAsync);
    }

    public void ForceRefresh()
    {
        if (_fetching) return;
        _fetching = true;
        _ = Task.Run(FetchAsync);
    }

    /// <summary>Look up a unique by its 2D-art basename (e.g. "Earthbound") — the in-game item read key.</summary>
    public PriceResult? TryByArt(string? artBasename)
    {
        if (string.IsNullOrWhiteSpace(artBasename)) return null;
        return _byArt.TryGetValue(artBasename.Trim(), out var p)
            ? new PriceResult(p.Name, p.Exalted, p.Quantity, p.Category) : null;
    }

    /// <summary>Look up any priced item (unique or currency) by display name.</summary>
    public PriceResult? TryByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return _byName.TryGetValue(Normalize(name), out var p)
            ? new PriceResult(p.Name, p.Exalted, p.Quantity, p.Category) : null;
    }

    /// <summary>Convert an Exalted value to a short display string in the largest sensible unit.</summary>
    public string Format(double ex)
    {
        if (ExPerDivine > 1 && ex >= ExPerDivine) return $"{ex / ExPerDivine:0.##} div";
        return $"{ex:0.##} ex";
    }

    // ── fetch ────────────────────────────────────────────────────────────────

    // A failed or empty fetch (offline, or a league poe.ninja has not indexed yet, which is normal for the first
    // hours of a new league) used to leave _lastFetchUtc stale, so RefreshIfDue refired the ~22 requests on the
    // next world tick, forever. Now it waits this long before trying again.
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);
    private DateTime _retryAtUtc = DateTime.MinValue;

    private void FetchFailed(string status, string league)
    {
        _retryAtUtc = DateTime.UtcNow + RetryAfterFailure;
        // Prices from a different league (the cache from last league) are wrong for this economy: show none.
        if (league.Length > 0 && !string.Equals(league, _league, StringComparison.OrdinalIgnoreCase) && IsLoaded)
        {
            _byArt = new(StringComparer.OrdinalIgnoreCase);
            _byName = new(StringComparer.OrdinalIgnoreCase);
            status += $"; cleared old '{_league}' prices";
            _league = "";
        }
        Status = $"{status}; retry in {RetryAfterFailure.TotalMinutes:0} min";
    }

    private async Task FetchAsync()
    {
        var league = "";
        try
        {
            Status = "fetching…";
            await SeedReferenceAsync().ConfigureAwait(false);
            league = await ResolveLeagueAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(league)) { FetchFailed("no league", league); return; }
            var lg = Uri.EscapeDataString(league);

            var byArt = new Dictionary<string, PricedItem>(StringComparer.OrdinalIgnoreCase);
            var byName = new Dictionary<string, PricedItem>(StringComparer.OrdinalIgnoreCase);

            // Rates default to "not yet known"; the first overview response that carries core.rates sets
            // them, and ApplyRates fixes ExPerDivine/ExPerChaos for the rest of the fetch + conversions.
            double exPerPrimary = 0;

            foreach (var type in ExchangeTypes)
                await FetchExchangeAsync(lg, type, byArt, byName, () => exPerPrimary, r => exPerPrimary = r).ConfigureAwait(false);
            foreach (var type in UniqueTypes)
                await FetchUniquesAsync(lg, type, byArt, byName, () => exPerPrimary, r => exPerPrimary = r).ConfigureAwait(false);
            foreach (var type in _extraTypes)
            {
                if (type.StartsWith("Unique", StringComparison.OrdinalIgnoreCase))
                    await FetchUniquesAsync(lg, type, byArt, byName, () => exPerPrimary, r => exPerPrimary = r).ConfigureAwait(false);
                else
                    await FetchExchangeAsync(lg, type, byArt, byName, () => exPerPrimary, r => exPerPrimary = r).ConfigureAwait(false);
            }

            if (byArt.Count == 0 && byName.Count == 0) { FetchFailed($"no prices for '{league}' yet", league); return; }

            _byArt = byArt;
            _byName = byName;
            _league = league;
            MergeReference(byName);
            _lastFetchUtc = DateTime.UtcNow;
            Status = $"loaded {byName.Count} by name + {byArt.Count} by art for '{league}'";
            SaveCache();
        }
        catch (Exception ex) { FetchFailed($"fetch failed: {ex.Message}", league); }
        finally { _fetching = false; }
    }

    /// <summary>Resolve the league to price against. Precedence: (1) a manual override from settings;
    /// (2) the league read from game memory (<see cref="SetDetectedLeague"/>), matched against poe.ninja's
    /// economy leagues for canonical casing; SSF has no economy, so "SSF X" prices against "X"; used as-is if
    /// the list is unreachable, since the in-game string already matches poe.ninja verbatim; (3) poe.ninja's
    /// newest softcore economy league (a character in a private or unknown league lands here too).</summary>
    internal async Task<string> ResolveLeagueAsync()
    {
        if (_leagueOverride != null) return _leagueOverride;
        var detected = _detectedLeague;
        List<NinjaLeague> leagues;
        try
        {
            var json = await Http.GetStringAsync(NinjaIndexState).ConfigureAwait(false);
            leagues = JsonSerializer.Deserialize<NinjaIndexStateDto>(json, Json)?.EconomyLeagues ?? new();
        }
        catch
        {
            return detected ?? ""; // list unreachable: trust the in-game string (already poe.ninja-shaped)
        }
        return PickLeague(leagues, detected);
    }

    internal static string PickLeague(IReadOnlyList<NinjaLeague> leagues, string? detected)
    {
        if (detected != null)
        {
            foreach (var name in new[] { detected, StripSsf(detected) })
                if (leagues.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)) is { } m)
                    return m.Name;
            if (leagues.Count == 0) return StripSsf(detected);
        }
        var pick = leagues.FirstOrDefault(l => !l.Hardcore && !l.IsPrivate) ?? leagues.FirstOrDefault();
        return pick?.Name ?? detected ?? "";
    }

    // "SSF Forbidden Rites" -> "Forbidden Rites"; "SSF HC X" / "HC SSF X" -> "HC X".
    private static string StripSsf(string league)
    {
        var parts = league.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(p => !p.Equals("SSF", StringComparison.OrdinalIgnoreCase)).ToList();
        var hc = parts.RemoveAll(p => p.Equals("HC", StringComparison.OrdinalIgnoreCase)) > 0;
        return (hc ? "HC " : "") + string.Join(' ', parts);
    }

    // Convert poe.ninja core → Exalted per PRIMARY unit (what every line's primaryValue is in), and set
    // ExPerDivine / ExPerChaos. rates are "units per 1 primary". The primary changed from divine (0.x leagues)
    // to exalted in 1.0 (2026-12-11: primary "exalted", rates {divine 0.034, chaos 0.561}); assuming divine
    // multiplied every 1.0 price by a stale ex/div (a Divine read as 50k ex). Returns 0 if not derivable.
    private double ApplyRates(NinjaCore? core)
    {
        if (core?.Rates == null) return 0;
        var primary = string.IsNullOrEmpty(core.Primary) ? "divine" : core.Primary;
        double Per(string id) => id == primary ? 1 : core.Rates.TryGetValue(id, out var v) && v > 0 ? v : 0;
        var exPerPrimary = primary == "exalted" ? 1 : Per("exalted");   // ex units per 1 primary
        if (exPerPrimary <= 0) return 0;
        if (Per("divine") is var d && d > 0) ExPerDivine = exPerPrimary / d;
        if (Per("chaos") is var c && c > 0) ExPerChaos = exPerPrimary / c;
        return exPerPrimary;
    }

    private async Task FetchExchangeAsync(string leagueEscaped, string type,
        Dictionary<string, PricedItem> byArt, Dictionary<string, PricedItem> byName,
        Func<double> getRate, Action<double> setRate)
    {
        try
        {
            var url = $"{NinjaExchange}?league={leagueEscaped}&type={type}";
            var data = JsonSerializer.Deserialize<NinjaOverview>(await Http.GetStringAsync(url).ConfigureAwait(false), Json);
            if (data?.Lines == null) return;
            if (getRate() <= 0) setRate(ApplyRates(data.Core));   // rate = Exalted per primary unit
            var rate = getRate();
            if (rate <= 0) return; // can't price without a rate

            // items[] maps id → name/image; join the priced lines[] to it by id.
            var meta = new Dictionary<string, NinjaItem>(StringComparer.Ordinal);
            if (data.Items != null)
                foreach (var it in data.Items)
                    if (!string.IsNullOrEmpty(it.Id)) meta[it.Id] = it;

            foreach (var ln in data.Lines)
            {
                if (ln.Id.ValueKind != JsonValueKind.String) continue; // exchange ids are strings
                var id = ln.Id.GetString();
                if (string.IsNullOrEmpty(id) || !meta.TryGetValue(id, out var m)) continue;
                if (string.IsNullOrWhiteSpace(m.Name) || ln.PrimaryValue <= 0) continue;
                var ex = ln.PrimaryValue * rate;
                var qty = (int)Math.Clamp(ln.VolumePrimaryValue ?? 0, 0, int.MaxValue);
                var item = new PricedItem(m.Name.Trim(), ex, qty, type);
                Upsert(byName, Normalize(m.Name), item);
                var art = ArtBasenameFromIcon(m.Image);
                if (art != null) Upsert(byArt, art, item, preferVolume: true);
            }
        }
        catch { /* a missing/empty category is fine — skip it */ }
    }

    private async Task FetchUniquesAsync(string leagueEscaped, string type,
        Dictionary<string, PricedItem> byArt, Dictionary<string, PricedItem> byName,
        Func<double> getRate, Action<double> setRate)
    {
        try
        {
            var url = $"{NinjaStashItem}?league={leagueEscaped}&type={type}";
            var data = JsonSerializer.Deserialize<NinjaOverview>(await Http.GetStringAsync(url).ConfigureAwait(false), Json);
            if (data?.Lines == null) return;
            if (getRate() <= 0) setRate(ApplyRates(data.Core));   // rate = Exalted per primary unit
            var rate = getRate();
            if (rate <= 0) return;

            foreach (var ln in data.Lines)
            {
                if (string.IsNullOrWhiteSpace(ln.Name) || ln.PrimaryValue <= 0) continue;
                var ex = ln.PrimaryValue * rate;
                var item = new PricedItem(ln.Name.Trim(), ex, ln.ListingCount ?? 0, type);
                Upsert(byName, Normalize(ln.Name), item);
                var art = ArtBasenameFromIcon(ln.Icon);
                if (art != null) Upsert(byArt, art, item, preferVolume: true);
            }
        }
        catch { }
    }

    /// <summary>Insert/replace on a key collision. By NAME (unique keys) keep the higher value. By ART,
    /// currency TIERS share one icon (Exalted/Greater/Perfect Exalted → same "CurrencyAddModToRare" art),
    /// so keeping the most VALUABLE made every plain Exalted inherit Perfect Exalted's price — instead keep
    /// the MOST-TRADED listing (<paramref name="preferVolume"/>), which is the common drop.</summary>
    private static void Upsert(Dictionary<string, PricedItem> map, string key, PricedItem item, bool preferVolume = false)
    {
        if (string.IsNullOrEmpty(key)) return;
        if (!map.TryGetValue(key, out var cur)) { map[key] = item; return; }
        var replace = preferVolume
            ? item.Quantity > cur.Quantity || (item.Quantity == cur.Quantity && item.Exalted > cur.Exalted)
            : item.Exalted > cur.Exalted;
        if (replace) map[key] = item;
    }

    /// <summary>poe.ninja icon → basename. ".../<hash>/Earthbound.png" → "Earthbound" (handles both the
    /// absolute web.poecdn.com unique icons and the relative "/gen/image/.../X.png" currency images).</summary>
    private static string? ArtBasenameFromIcon(string? iconUrl)
    {
        if (string.IsNullOrWhiteSpace(iconUrl)) return null;
        var noQuery = iconUrl.Split('?')[0];
        var seg = noQuery.Split('/').LastOrDefault();
        if (string.IsNullOrWhiteSpace(seg)) return null;
        var dot = seg.LastIndexOf('.');
        var name = dot > 0 ? seg[..dot] : seg;
        return name.Length >= 2 ? name : null;
    }

    private static string Normalize(string s) => s.Trim();

    // ── disk cache ─────────────────────────────────────────────────────────────

    private sealed class CacheDto
    {
        public string League { get; set; } = "";
        public DateTime FetchedUtc { get; set; }
        public double ExPerDivine { get; set; }
        public double ExPerChaos { get; set; }
        public Dictionary<string, PricedItem> ByArt { get; set; } = new();
        public Dictionary<string, PricedItem> ByName { get; set; } = new();
    }

    private void TryLoadCache()
    {
        try
        {
            if (!File.Exists(_cachePath)) { Status = "no cache; will fetch"; return; }
            var dto = JsonSerializer.Deserialize<CacheDto>(File.ReadAllText(_cachePath), Json);
            if (dto == null) return;
            // Honor a configured league: a cache for a different league shouldn't be used.
            if (_leagueOverride != null && !string.Equals(dto.League, _leagueOverride, StringComparison.OrdinalIgnoreCase)) return;
            _byArt = new Dictionary<string, PricedItem>(dto.ByArt, StringComparer.OrdinalIgnoreCase);
            _byName = new Dictionary<string, PricedItem>(dto.ByName, StringComparer.OrdinalIgnoreCase);
            _league = dto.League;
            _lastFetchUtc = dto.FetchedUtc;
            if (dto.ExPerDivine > 0) ExPerDivine = dto.ExPerDivine;
            if (dto.ExPerChaos > 0) ExPerChaos = dto.ExPerChaos;
            MergeReference(dto.ByName);
            Status = $"cache: {ItemCount} entries for '{_league}'";
        }
        catch (Exception ex) { Status = $"cache load failed: {ex.Message}"; }
    }

    internal static Dictionary<string, double> UniqueRanks(IEnumerable<(string Name, double Exalted, int Quantity, string Category)> rows)
    {
        var u = rows.Where(p => p.Quantity >= ReferenceMinQty && p.Exalted > 0 && p.Category.StartsWith("Unique", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Exalted).ToList();
        var ranks = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < u.Count; i++) ranks[u[i].Name] = u.Count == 1 ? 1 : (double)i / (u.Count - 1);
        return ranks;
    }

    private void MergeReference(Dictionary<string, PricedItem> byName, bool live = true)
    {
        var ranks = UniqueRanks(byName.Values.Select(p => (Normalize(p.Name), p.Exalted, p.Quantity, p.Category)));
        if (ranks.Count < 50) { if (live) _liveRank = new(StringComparer.OrdinalIgnoreCase); return; }   // too thin to rank (first hours of a league)
        if (live) _liveRank = ranks;
        var r = new Dictionary<string, double>(_refRank, StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var (k, d) in ranks)
            if (!r.TryGetValue(k, out var old) || d > old) { r[k] = d; changed = true; }
        if (!changed) return;
        _refRank = r;
        try { File.WriteAllText(RefPath, JsonSerializer.Serialize(r)); } catch { }
    }

    /// <summary>Seed the reference ranks once (when empty) from poe.ninja's most recent ENDED challenge league
    /// (index-state oldEconomyLeagues): the most mature economy available, and poe.ninja does not price Standard
    /// uniques at all. Rank-only, so the rate is a dummy 1 and never touches ExPerDivine.</summary>
    private async Task SeedReferenceAsync()
    {
        if (_refRank.Count > 0) return;
        try
        {
            var dto = JsonSerializer.Deserialize<NinjaIndexStateDto>(await Http.GetStringAsync(NinjaIndexState).ConfigureAwait(false), Json);
            var old = dto?.OldEconomyLeagues?.FirstOrDefault(l => l.Indexed && !l.Hardcore && !l.IsPrivate);
            if (old == null) return;
            var byName = new Dictionary<string, PricedItem>(StringComparer.OrdinalIgnoreCase);
            var byArt = new Dictionary<string, PricedItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in UniqueTypes)
                await FetchUniquesAsync(Uri.EscapeDataString(old.Name), t, byArt, byName, () => 1, _ => { }).ConfigureAwait(false);
            MergeReference(byName, live: false);
        }
        catch { }
    }

    private void SaveCache()
    {
        try
        {
            var dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var dto = new CacheDto
            {
                League = _league, FetchedUtc = _lastFetchUtc, ExPerDivine = ExPerDivine, ExPerChaos = ExPerChaos,
                ByArt = new(_byArt), ByName = new(_byName),
            };
            File.WriteAllText(_cachePath, JsonSerializer.Serialize(dto, Json));
        }
        catch { }
    }

    // ── DTOs ─────────────────────────────────────────────────────────────────────

    // poe.ninja /poe2/api/data/index-state: economyLeagues = leagues with an economy, newest first.
    private const string NinjaIndexState = "https://poe.ninja/poe2/api/data/index-state";
    private sealed class NinjaIndexStateDto
    {
        public List<NinjaLeague>? EconomyLeagues { get; set; }
        public List<NinjaLeague>? OldEconomyLeagues { get; set; }
    }
    internal sealed record NinjaLeague(string Name, bool Hardcore = false, bool IsPrivate = false, bool Indexed = false);

    // poe.ninja overview (both exchange + stash item share this shape).
    private sealed class NinjaOverview
    {
        public NinjaCore? Core { get; set; }
        public List<NinjaLine>? Lines { get; set; }
        public List<NinjaItem>? Items { get; set; }   // exchange only (id→name/image); empty for uniques
    }
    private sealed class NinjaCore
    {
        public Dictionary<string, double>? Rates { get; set; }   // "units per 1 primary": divine, chaos (exalted when primary is divine)
        public string? Primary { get; set; }
        public string? Secondary { get; set; }
    }
    private sealed class NinjaItem
    {
        public string Id { get; set; } = "";       // string id ("exalted", "divine", …) on exchange
        public string Name { get; set; } = "";
        public string? Image { get; set; }
    }
    private sealed class NinjaLine
    {
        // id is a string on the exchange endpoint and a number on the uniques endpoint — read raw and
        // branch on ValueKind (uniques carry name/icon inline so their id is unused).
        public JsonElement Id { get; set; }
        public string? Name { get; set; }            // uniques: display name
        public string? Icon { get; set; }            // uniques: absolute art url
        public double PrimaryValue { get; set; }     // value in core.primary units (exalted in 1.0, divine before)
        public double? VolumePrimaryValue { get; set; } // exchange: trade volume (confidence)
        public int? ListingCount { get; set; }       // uniques: listing count (confidence)
    }
}
