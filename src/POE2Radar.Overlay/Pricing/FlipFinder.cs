using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace POE2Radar.Overlay.Pricing;

/// <summary>
/// Exchange flip LEADS from poe.ninja's PoE2 exchange data (read-only: it only displays, never trades).
///
/// For every exchange item with real volume it pulls the per-pair rates (divine / exalted / chaos), converts each
/// to one unit through the core currencies' own rates, and looks for "buy X with A, sell X for B" where B is worth
/// more than A paid (then convert B back to A at the core rate). Rank = margin x a volume-based fill proxy.
///
/// These are AVERAGE rates over poe.ninja's sampling window, not the live order book: leads to verify in game.
/// Detail calls are throttled (cache 15 min, 2 at a time with a short pause, stop and back off on 429).
/// </summary>
public sealed class FlipFinder
{
    private static readonly string[] Core = { "divine", "exalted", "chaos" };
    private const string Overview = "https://poe.ninja/poe2/api/economy/exchange/current/overview";
    private const string Details = "https://poe.ninja/poe2/api/economy/exchange/current/details";
    private static readonly TimeSpan Refresh = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan DetailTtl = TimeSpan.FromMinutes(15);
    private const double MinItemVolDiv = 2;     // item's daily volume (all pairs) to bother fetching details
    private const double MinPairVolDiv = 0.5;   // each leg's daily volume to consider the loop at all
    private const double LowVolDiv = 5;         // below this on the thinner leg: "low volume"
    private const double MinMargin = 0.02;
    private const double CaptureShare = 0.10;   // profit/h assumes you fill 10% of the thinner leg's daily volume
    private const int MinItemsForRanking = 15;  // fewer priced items than this = "thin data", no ranking

    private readonly PriceBook _pb;
    private readonly ConcurrentDictionary<string, (DateTime At, List<Pair> Pairs)> _details = new();
    private volatile object _result = new { status = "not computed yet", thin = true, flips = Array.Empty<object>() };
    private volatile bool _running;
    private DateTime _computedAt = DateTime.MinValue;
    private string _lastLeague = "";
    private DateTime _backoffUntil = DateTime.MinValue;

    public sealed record Pair(string Id, double Rate, double Vol, DateTime? Latest, double? PrevRate, double? Median7);

    public FlipFinder(PriceBook pb) => _pb = pb;

    /// <summary>Latest result; kicks a background refresh when stale or the league changed.</summary>
    public object Json(string? leagueOverride)
    {
        var want = string.IsNullOrWhiteSpace(leagueOverride) ? "" : leagueOverride.Trim();
        if (!_running && (DateTime.UtcNow - _computedAt > Refresh || want != _lastLeague))
        {
            _running = true;
            _ = Task.Run(() => RunAsync(want));
        }
        return _result;
    }

    private async Task RunAsync(string leagueOverride)
    {
        try
        {
            var league = leagueOverride.Length > 0 ? leagueOverride : _pb.League.Length > 0 ? _pb.League : await _pb.ResolveLeagueAsync();
            _lastLeague = leagueOverride;
            if (league.Length == 0) { _result = Thin("", "no league detected yet"); return; }
            var lg = Uri.EscapeDataString(league);

            var flips = new List<Flip>();
            int scanned = 0, withDetails = 0, skipped = 0;
            string primary = "divine"; double divPerPrimary = 1;
            foreach (var type in PriceBook.ExchangeTypes)
            {
                if (DateTime.UtcNow < _backoffUntil) break;
                JsonDocument doc;
                try
                {
                    using var ov = await PriceBook.Http.GetAsync($"{Overview}?league={lg}&type={type}");
                    if (ov.StatusCode == HttpStatusCode.TooManyRequests) { _backoffUntil = DateTime.UtcNow + (ov.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(2)); break; }
                    if (!ov.IsSuccessStatusCode) continue;
                    doc = JsonDocument.Parse(await ov.Content.ReadAsStringAsync());
                }
                catch { continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("core", out var core) || !core.TryGetProperty("rates", out var ratesEl)) continue;
                    var rates = new Dictionary<string, double>();
                    foreach (var r in ratesEl.EnumerateObject()) if (r.Value.TryGetDouble(out var v) && v > 0) rates[r.Name] = v;
                    primary = core.TryGetProperty("primary", out var pe) ? pe.GetString() ?? "divine" : "divine";
                    rates[primary] = 1;   // rates are "units per 1 primary"
                    if (!Core.All(rates.ContainsKey)) continue;   // a fresh league with no core rates yet
                    divPerPrimary = 1 / rates["divine"];

                    var meta = new Dictionary<string, (string Name, string DetailsId)>();
                    if (root.TryGetProperty("items", out var items))
                        foreach (var it in items.EnumerateArray())
                            if (it.TryGetProperty("id", out var id) && it.TryGetProperty("detailsId", out var did))
                                meta[id.GetString() ?? ""] = (it.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "", did.GetString() ?? "");
                    if (!root.TryGetProperty("lines", out var lines)) continue;

                    var todo = new List<(string Id, string Name, string DetailsId)>();
                    foreach (var ln in lines.EnumerateArray())
                    {
                        scanned++;
                        var id = ln.GetProperty("id").GetString() ?? "";
                        var vol = ln.TryGetProperty("volumePrimaryValue", out var ve) && ve.TryGetDouble(out var vv) ? vv * divPerPrimary : 0;
                        if (vol < MinItemVolDiv || !meta.TryGetValue(id, out var m) || m.DetailsId.Length == 0) continue;
                        todo.Add((id, m.Name, m.DetailsId));
                    }

                    using var gate = new SemaphoreSlim(2);
                    var results = await Task.WhenAll(todo.Select(async t =>
                    {
                        await gate.WaitAsync();
                        try { var r = await GetPairsAsync(lg, type, t.DetailsId); await Task.Delay(150); return (t, pairs: r); }   // pace: poe.ninja 429s a burst of ~250 calls
                        finally { gate.Release(); }
                    }));
                    foreach (var (t, pairs) in results)
                    {
                        if (pairs == null) { skipped++; continue; }
                        withDetails++;
                        if (Evaluate(t.Name, type, t.Id, pairs, rates, divPerPrimary) is { } f) flips.Add(f);
                    }
                }
            }

            _computedAt = DateTime.UtcNow;
            var note = "poe.ninja average rates, not the live order book: verify each step in game before trading. "
                     + $"Profit/h is an estimate assuming you fill {CaptureShare:P0} of the thinner leg's daily volume.";
            if (withDetails < MinItemsForRanking && _backoffUntil > DateTime.UtcNow)
            {
                _result = Thin(league, $"poe.ninja rate limit: retrying after {_backoffUntil.ToLocalTime():HH:mm:ss} ({skipped} items waiting).", scanned, withDetails, skipped);
                _computedAt = _backoffUntil - Refresh;   // retry right after the backoff
                return;
            }
            if (withDetails < MinItemsForRanking)
            {
                _result = Thin(league, $"thin data: {withDetails} items have enough volume for pair rates (need {MinItemsForRanking}). "
                    + "Normal for the first hours or days of a new league; check back later.", scanned, withDetails, skipped);
                return;
            }
            _result = new
            {
                league, status = $"ranked {flips.Count} leads from {withDetails} items", thin = false, note,
                primary, computedAt = _computedAt, scanned, withDetails, skipped,
                backoff = _backoffUntil > DateTime.UtcNow ? "poe.ninja rate limit hit; some items wait for the next refresh" : null,
                // rank: each confidence flag halves the weight (displayed profit stays raw)
                flips = flips.OrderByDescending(f => f.ProfitPerHourDiv * Math.Pow(0.5, f.Flags.Length)).Take(50).Select(f => f.ToJson()).ToArray(),
            };
        }
        catch (Exception ex) { _result = Thin(_lastLeague, $"failed: {ex.Message}"); _computedAt = DateTime.UtcNow - Refresh + TimeSpan.FromMinutes(2); }
        finally { _running = false; }
    }

    /// <summary>Console mode (POE2Radar.Overlay.exe --flips [league]): one pass, prints the top 10.</summary>
    public static async Task<int> PrintTop(string? league)
    {
        var f = new FlipFinder(new PriceBook(Path.Combine(Path.GetTempPath(), "poe2radar_flips_price_cache.json")));
        await f.RunAsync(league ?? "");
        var j = JsonSerializer.Serialize(f._result, new JsonSerializerOptions { WriteIndented = true });
        using var doc = JsonDocument.Parse(j);
        var r = doc.RootElement;
        // Missing keys print "?" (a failed or thin pass has no flips; a flip may lack optional fields).
        static string P(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) ? v.ToString() : "?";
        static IEnumerable<JsonElement> A(JsonElement e, string k) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];
        Console.WriteLine($"{P(r, "league")}: {P(r, "status")} (thin={P(r, "thin")})");
        var i = 0;
        foreach (var fl in A(r, "flips").Take(10))
        {
            Console.WriteLine($"{++i,2}. {P(fl, "name")} [{P(fl, "type")}] {P(fl, "buy")}->{P(fl, "sell")}  margin {P(fl, "marginPct")}%  vol {P(fl, "volDiv")} div/day  ~{P(fl, "profitPerHourDiv")} div/h  {P(fl, "confidence")} {string.Join(", ", A(fl, "flags").Select(x => x.ToString()))}");
            foreach (var st in A(fl, "steps")) Console.WriteLine($"      - {st}");
        }
        return 0;
    }

    private static object Thin(string league, string status, int scanned = 0, int withDetails = 0, int skipped = 0) =>
        new { league, status, thin = true, scanned, withDetails, skipped, flips = Array.Empty<object>() };

    private async Task<List<Pair>?> GetPairsAsync(string lg, string type, string detailsId)
    {
        var key = $"{lg}|{type}|{detailsId}";
        if (_details.TryGetValue(key, out var c) && DateTime.UtcNow - c.At < DetailTtl) return c.Pairs;
        if (DateTime.UtcNow < _backoffUntil) return c.Pairs;   // rate-limited: stale cache or nothing
        try
        {
            using var resp = await PriceBook.Http.GetAsync($"{Details}?league={lg}&type={type}&id={Uri.EscapeDataString(detailsId)}");
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _backoffUntil = DateTime.UtcNow + (resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(2));
                return c.Pairs;
            }
            if (!resp.IsSuccessStatusCode) return c.Pairs;
            var pairs = ParsePairs(await resp.Content.ReadAsStringAsync());
            _details[key] = (DateTime.UtcNow, pairs);
            return pairs;
        }
        catch { return c.Pairs; }
    }

    internal static List<Pair> ParsePairs(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<Pair>();
        if (!doc.RootElement.TryGetProperty("pairs", out var pairs)) return list;
        foreach (var p in pairs.EnumerateArray())
        {
            var id = p.GetProperty("id").GetString() ?? "";
            if (!Core.Contains(id) || !p.TryGetProperty("rate", out var re) || !re.TryGetDouble(out var rate) || rate <= 0) continue;
            var vol = p.TryGetProperty("volumePrimaryValue", out var ve) && ve.TryGetDouble(out var v) ? v : 0;
            DateTime? latest = null; double? prev = null, med = null;
            if (p.TryGetProperty("history", out var h) && h.ValueKind == JsonValueKind.Array)
            {
                var hs = h.EnumerateArray()
                    .Select(x => (t: x.TryGetProperty("timestamp", out var ts) && ts.TryGetDateTime(out var d) ? d : DateTime.MinValue,
                                  r: x.TryGetProperty("rate", out var hr) && hr.TryGetDouble(out var rr) ? rr : 0))
                    .Where(x => x.r > 0).OrderByDescending(x => x.t).ToList();
                if (hs.Count > 0) latest = hs[0].t;
                if (hs.Count > 1) prev = hs[1].r;
                var last7 = hs.Take(7).Select(x => x.r).OrderBy(x => x).ToList();
                if (last7.Count >= 3) med = last7[last7.Count / 2];
            }
            list.Add(new Pair(id, rate, vol, latest, prev, med));
        }
        return list;
    }

    internal sealed record Flip(string Name, string Type, string Buy, string Sell, double Margin, double BuyVolDiv, double SellVolDiv,
        double ProfitPerHourDiv, string[] Steps, string[] Flags)
    {
        public object ToJson() => new
        {
            name = Name, type = Type, buy = Buy, sell = Sell, marginPct = Math.Round(Margin * 100, 1),
            volDiv = Math.Round(Math.Min(BuyVolDiv, SellVolDiv), 1), buyVolDiv = Math.Round(BuyVolDiv, 1), sellVolDiv = Math.Round(SellVolDiv, 1),
            profitPerHourDiv = Math.Round(ProfitPerHourDiv, 3), steps = Steps, flags = Flags,
            confidence = Flags.Length == 0 ? "high" : Flags.Length == 1 ? "medium" : "low",
        };
    }

    /// <summary>One item: implied value through each core pair (in primary units), cheapest pair = buy side,
    /// dearest = sell side. Null when there's no loop worth showing.</summary>
    internal static Flip? Evaluate(string name, string type, string itemId, List<Pair> pairs, Dictionary<string, double> rates, double divPerPrimary)
    {
        var legs = pairs.Where(p => p.Id != itemId && rates.ContainsKey(p.Id) && p.Vol * divPerPrimary >= MinPairVolDiv)
            .Select(p => (p, implied: p.Rate / rates[p.Id])).ToList();
        if (legs.Count < 2) return null;
        var buy = legs.MinBy(l => l.implied);
        var sell = legs.MaxBy(l => l.implied);
        var margin = sell.implied / buy.implied - 1;
        if (margin < MinMargin) return null;
        double bv = buy.p.Vol * divPerPrimary, sv = sell.p.Vol * divPerPrimary;
        var profitH = margin * Math.Min(bv, sv) / 24 * CaptureShare;

        var flags = new List<string>();
        if (Math.Min(bv, sv) < LowVolDiv) flags.Add("low volume");
        var now = DateTime.UtcNow;
        if (new[] { buy.p, sell.p }.Any(p => p.Latest is not { } t || now - t > TimeSpan.FromHours(48))) flags.Add("stale history");
        if (new[] { buy.p, sell.p }.Any(p => (p.PrevRate is { } pr && Math.Abs(p.Rate / pr - 1) > 0.3) || (p.Median7 is { } md && Math.Abs(p.Rate / md - 1) > 0.3)))
            flags.Add("rate jump");
        if (margin > 0.5) flags.Add("margin suspiciously high");

        // Core ratio: how many buy-currency one sell-currency is worth (rates are per 1 primary).
        var coreRatio = rates[buy.p.Id] / rates[sell.p.Id];
        var steps = new[]
        {
            $"Buy {name} with {Cap(buy.p.Id)}: about {Fmt(buy.p.Rate)} {buy.p.Id} each ({Fmt(1 / buy.p.Rate)} per {buy.p.Id})",
            $"Sell {name} for {Cap(sell.p.Id)}: about {Fmt(sell.p.Rate)} {sell.p.Id} each ({Fmt(1 / sell.p.Rate)} per {sell.p.Id})",
            $"Convert {Cap(sell.p.Id)} back to {Cap(buy.p.Id)} at about {Fmt(coreRatio)} {buy.p.Id} per {sell.p.Id} (core rate)",
        };
        return new Flip(name, type, buy.p.Id, sell.p.Id, margin, bv, sv, profitH, steps, flags.ToArray());

        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        static string Fmt(double v) => v >= 100 ? v.ToString("0") : v >= 1 ? v.ToString("0.##") : v.ToString("0.####");
    }
}
