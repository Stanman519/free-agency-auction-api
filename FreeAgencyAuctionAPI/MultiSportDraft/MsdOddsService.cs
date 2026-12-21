#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FreeAgencyAuctionAPI.MultiSportDraft
{
    // ───────── Parsers (pure) ─────────

    /// <summary>
    /// ESPN core API futures: GET {sport}/leagues/{league}/seasons/{year}/futures. Free, no key, works from the VM.
    /// Teams come as $ref URLs (".../teams/24?...") → ESPN team id, matched against competitor.externalids.espn.
    /// </summary>
    public static class EspnFutures
    {
        private static readonly Regex TeamId = new(@"/teams/(\d+)", RegexOptions.Compiled);
        private static readonly Regex NotTitle = new(@"conference|division|league\b|trophy|mvp|award|reg\.? ?season|final ?4|player|rookie|coach|to make|wins",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Title-winner market → (espnTeamId, american odds). Empty when the season has no title market yet.</summary>
        public static List<(string EspnId, int Odds)> ParseTitleWinner(string json)
        {
            var result = new List<(string, int)>();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var items)) return result;
            JsonElement? market = null;
            foreach (var i in items.EnumerateArray())
                if (Str(i, "type") == "winLeague") { market = i; break; }
            if (market == null)
                foreach (var i in items.EnumerateArray())
                {
                    var name = Str(i, "name") ?? "";
                    if ((name.Contains("Winner") || name.Contains("Championship")) && !NotTitle.IsMatch(name)) { market = i; break; }
                }
            if (market == null || !market.Value.TryGetProperty("futures", out var futures)) return result;
            foreach (var f in futures.EnumerateArray())
            {
                if (!f.TryGetProperty("books", out var books)) continue;
                foreach (var b in books.EnumerateArray())
                {
                    var r = b.TryGetProperty("team", out var t) ? Str(t, "$ref") : null;
                    var m = r == null ? null : TeamId.Match(r);
                    var odds = OddsText.ParseAmerican(Str(b, "value"));
                    if (m is { Success: true } && odds != null && result.All(x => x.Item1 != m.Groups[1].Value))
                        result.Add((m.Groups[1].Value, odds.Value));
                }
                if (result.Count > 0) break; // first provider with prices
            }
            return result;
        }

        private static string? Str(JsonElement e, string p) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>The Odds API v4 (the-odds-api.com). Free tier 500 credits/mo; one outrights call = 1 credit (1 region, 1 market).</summary>
    public static class OddsApiFeed
    {
        /// <summary>GET /v4/sports (free) → keys currently offered.</summary>
        public static HashSet<string> ParseActiveKeys(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return keys;
            foreach (var s in doc.RootElement.EnumerateArray())
                if (s.TryGetProperty("key", out var k) && (!s.TryGetProperty("active", out var a) || a.ValueKind != JsonValueKind.False))
                    keys.Add(k.GetString() ?? "");
            return keys;
        }

        /// <summary>Earliest commence_time in an outrights response. Odds API markets carry no season, so this is the only hint of which one it is.</summary>
        public static DateTime? ParseCommence(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            DateTime? min = null;
            foreach (var ev in doc.RootElement.EnumerateArray())
                if (ev.TryGetProperty("commence_time", out var c) && c.ValueKind == JsonValueKind.String &&
                    DateTime.TryParse(c.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) &&
                    (min == null || t < min)) min = t;
            return min;
        }

        /// <summary>
        /// True when the market resolves/starts long before the season does, i.e. it's the previous season's market
        /// (Dec 2026: Super Bowl winner = LXI, NCAAF = Jan 2027 CFP, while the pool counts the 2027 seasons).
        /// commence_time is the final for some sports and the next game for others, hence the wide window.
        /// </summary>
        public static bool IsEarlierSeason(DateTime? commence, DateOnly? seasonStart) =>
            commence != null && seasonStart != null && commence.Value < seasonStart.Value.ToDateTime(TimeOnly.MinValue).AddDays(-EarlierSeasonDays);

        public const int EarlierSeasonDays = 180;

        /// <summary>GET /v4/sports/{key}/odds?markets=outrights&amp;oddsFormat=american → (name, median american odds across books).</summary>
        public static List<(string Name, int Odds)> ParseOutrights(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var byName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return new();
            foreach (var ev in doc.RootElement.EnumerateArray())
            {
                if (!ev.TryGetProperty("bookmakers", out var books)) continue;
                foreach (var bk in books.EnumerateArray())
                {
                    if (!bk.TryGetProperty("markets", out var markets)) continue;
                    foreach (var mk in markets.EnumerateArray())
                    {
                        if (!mk.TryGetProperty("key", out var key) || key.GetString() != "outrights") continue;
                        foreach (var o in mk.GetProperty("outcomes").EnumerateArray())
                        {
                            var name = o.TryGetProperty("name", out var n) ? n.GetString() : null;
                            if (string.IsNullOrWhiteSpace(name) || !o.TryGetProperty("price", out var p) || p.ValueKind != JsonValueKind.Number) continue;
                            if (!byName.TryGetValue(name, out var list)) byName[name] = list = new List<int>();
                            list.Add((int)Math.Round(p.GetDecimal()));
                        }
                    }
                }
            }
            return byName.Select(kv => (kv.Key, OddsText.MedianAmerican(kv.Value))).ToList();
        }
    }

    public static class OddsText
    {
        public static int? ParseAmerican(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();
            if (s.Equals("EVEN", StringComparison.OrdinalIgnoreCase) || s.Equals("EV", StringComparison.OrdinalIgnoreCase)) return 100;
            return int.TryParse(s.TrimStart('+'), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) && v != 0 && Math.Abs(v) >= 100 ? v : null;
        }

        /// <summary>Median by implied probability (american odds aren't linear across ±100).</summary>
        public static int MedianAmerican(List<int> odds)
        {
            var sorted = odds.OrderBy(o => Engine.Odds.Implied(o) ?? 0m).ToList();
            return sorted[sorted.Count / 2];
        }

        /// <summary>Known name a book uses → the name in our catalog (normalized both sides).</summary>
        public static readonly IReadOnlyDictionary<string, string> PersonAliases = new Dictionary<string, string>
        {
            [NormName("Joohyung Kim")] = NormName("Tom Kim"),
            [NormName("Byeong Hun An")] = NormName("Ben An"),
        };

        private static readonly HashSet<string> Suffixes = new(StringComparer.OrdinalIgnoreCase) { "jr", "sr", "ii", "iii", "iv" };

        /// <summary>
        /// Loose key for a person: first initial + last name ("Matthew Fitzpatrick" and "Matt Fitzpatrick" → "m|fitzpatrick";
        /// "Eugenio Lopez Chacarra" → "e|chacarra"). Only used when it's unique in the field.
        /// </summary>
        public static string? PersonKey(string? name)
        {
            var parts = (name ?? "").Split(new[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim('.', ',')).Where(p => p.Length > 0 && !Suffixes.Contains(p)).ToList();
            if (parts.Count < 2) return null;
            var first = NormName(parts[0]);
            var last = NormName(parts[^1]);
            return first.Length == 0 || last.Length == 0 ? null : $"{first[0]}|{last}";
        }

        /// <summary>Lowercase, accents stripped, letters/digits only: "Ludvig Åberg" → "ludvigaberg".</summary>
        public static string NormName(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            var sb = new StringBuilder();
            foreach (var c in s.Normalize(NormalizationForm.FormD))
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(c))
                    sb.Append(char.ToLowerInvariant(c));
            return sb.ToString().Replace("ø", "o").Replace("æ", "ae").Replace("ß", "ss");
        }
    }

    /// <summary>Where each league's title odds come from. ESPN first (free); Odds API fallback/only. Keys not offered are skipped for free.</summary>
    public static class OddsSources
    {
        /// <summary>Suffix on seasoncompetitor.oddssource: prices are the current season's, standing in for the drafted one.</summary>
        public const string ProxyTag = "#current-season";
        public static bool IsProxy(string? oddsSource) => oddsSource != null && oddsSource.EndsWith(ProxyTag, StringComparison.Ordinal);

        public static readonly IReadOnlyDictionary<string, string[]> OddsApiKeys = new Dictionary<string, string[]>
        {
            ["NFL"] = new[] { "americanfootball_nfl_super_bowl_winner" },
            ["NBA"] = new[] { "basketball_nba_championship_winner" },
            ["NHL"] = new[] { "icehockey_nhl_championship_winner" },
            ["MLB"] = new[] { "baseball_mlb_world_series_winner" },
            ["CFB"] = new[] { "americanfootball_ncaaf_championship_winner" },
            ["CBB"] = new[] { "basketball_ncaab_championship_winner" },
            ["WNBA"] = new[] { "basketball_wnba_championship_winner" },
            ["UCL"] = new[] { "soccer_uefa_champs_league_winner" },
            // next major with a market wins; per-major odds are a fine proxy for season strength
            ["GOLF"] = new[] { "golf_masters_tournament_winner", "golf_pga_championship_winner", "golf_us_open_winner", "golf_the_open_championship_winner" },
        };

        /// <summary>"2027" → 2027, "2026-27" → 2027 (ESPN names seasons by the year they end).</summary>
        public static int? EspnYear(string label)
        {
            var m = Regex.Match(label ?? "", @"^(\d{4})(?:-(\d{2}))?$");
            if (!m.Success) return null;
            var start = int.Parse(m.Groups[1].Value);
            return m.Groups[2].Success ? start / 100 * 100 + int.Parse(m.Groups[2].Value) + (int.Parse(m.Groups[2].Value) < start % 100 ? 100 : 0) : start;
        }

        /// <summary>sportleague.feedpath "basketball/nba" → ("basketball","nba").</summary>
        public static (string Sport, string League)? EspnPath(string? feedPath)
        {
            var p = (feedPath ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
            return p.Length == 2 ? (p[0], p[1]) : null;
        }
    }

    // ───────── HTTP ─────────

    public interface IOddsFeedClient
    {
        bool OddsApiConfigured { get; }
        /// <summary>null = not found / error.</summary>
        Task<string?> EspnFutures(string sport, string league, int year);
        Task<string?> OddsApiSports();
        Task<(string? Json, int? Remaining)> OddsApiOutrights(string sportKey);
    }

    public class OddsFeedClient : IOddsFeedClient
    {
        private readonly HttpClient _http;
        private readonly string? _key;
        private readonly ILogger<OddsFeedClient> _logger;

        public OddsFeedClient(HttpClient http, IConfiguration config, ILogger<OddsFeedClient> logger)
        {
            _http = http;
            _key = config["OddsApi:ApiKey"];
            _logger = logger;
            if (!_http.DefaultRequestHeaders.UserAgent.Any()) _http.DefaultRequestHeaders.UserAgent.ParseAdd("curl/8.5.0");
        }

        public bool OddsApiConfigured => !string.IsNullOrWhiteSpace(_key);

        public Task<string?> EspnFutures(string sport, string league, int year) =>
            Get($"https://sports.core.api.espn.com/v2/sports/{sport}/leagues/{league}/seasons/{year}/futures?limit=100");

        public Task<string?> OddsApiSports() =>
            OddsApiConfigured ? Get($"https://api.the-odds-api.com/v4/sports?apiKey={_key}") : Task.FromResult<string?>(null);

        public async Task<(string? Json, int? Remaining)> OddsApiOutrights(string sportKey)
        {
            if (!OddsApiConfigured) return (null, null);
            try
            {
                using var res = await _http.GetAsync($"https://api.the-odds-api.com/v4/sports/{sportKey}/odds?apiKey={_key}&regions=us&markets=outrights&oddsFormat=american");
                int? remaining = res.Headers.TryGetValues("x-requests-remaining", out var v) && int.TryParse(v.FirstOrDefault(), out var r) ? r : null;
                if (!res.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Odds API {Key} returned {Status}", sportKey, (int)res.StatusCode);
                    return (null, remaining);
                }
                return (await res.Content.ReadAsStringAsync(), remaining);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Odds API {Key} failed", sportKey);
                return (null, null);
            }
        }

        private async Task<string?> Get(string url)
        {
            try
            {
                using var res = await _http.GetAsync(url);
                if (res.IsSuccessStatusCode) return await res.Content.ReadAsStringAsync();
                _logger.LogWarning("Odds feed {Host} returned {Status}", new Uri(url).Host, (int)res.StatusCode);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Odds feed {Host} failed", new Uri(url).Host);
            }
            return null;
        }
    }

    // ───────── Service ─────────

    public class OddsRefreshRequest
    {
        public int Year { get; set; }
        /// <summary>false (default) = keep odds typed by hand in Admin.</summary>
        public bool OverwriteManual { get; set; }
    }

    public class OddsRefreshLeague
    {
        public string Code { get; set; } = "";
        public string Season { get; set; } = "";
        public string? Source { get; set; }
        public int Updated { get; set; }
        public int Cleared { get; set; }
        public int KeptManual { get; set; }
        /// <summary>Golfers priced by the feed but missing from the field, added to it.</summary>
        public int Added { get; set; }
        public int FieldSize { get; set; }
        /// <summary>Prices are this season's, standing in until next season's board is posted.</summary>
        public bool Proxy { get; set; }
        public List<string> Unmatched { get; set; } = new();
        public string? Note { get; set; }
    }

    public class OddsRefreshResult
    {
        public List<OddsRefreshLeague> Leagues { get; set; } = new();
        public bool OddsApiConfigured { get; set; }
        public int? OddsApiCreditsRemaining { get; set; }
        public DateTime RefreshedAt { get; set; }
    }

    public interface IMsdOddsService
    {
        Task<MsdResult> Refresh(MsdActor actor, OddsRefreshRequest req);
    }

    public class MsdOddsService : IMsdOddsService
    {
        public const string SourceEspn = "espn";
        public const string SourceOddsApi = "the-odds-api";
        public const string SourceAdmin = "admin";

        private readonly AuctionContext _db;
        private readonly IOddsFeedClient _feed;
        private readonly ILogger<MsdOddsService> _logger;
        private readonly Func<DateTime> _now;

        public MsdOddsService(AuctionContext db, IOddsFeedClient feed, ILogger<MsdOddsService> logger) : this(db, feed, logger, () => DateTime.UtcNow) { }

        public MsdOddsService(AuctionContext db, IOddsFeedClient feed, ILogger<MsdOddsService> logger, Func<DateTime> now)
        {
            _db = db;
            _feed = feed;
            _logger = logger;
            _now = now;
        }

        public async Task<MsdResult> Refresh(MsdActor actor, OddsRefreshRequest req)
        {
            var seasons = await (from t in _db.ContestYearTemplates
                                 join s in _db.SportSeasons on t.SeasonId equals s.Id
                                 join l in _db.SportLeagues on t.SportLeagueId equals l.Id
                                 where t.Year == req.Year
                                 orderby l.SortOrder
                                 select new { Season = s, League = l }).ToListAsync();
            if (seasons.Count == 0) return MsdResult.NotFound($"No season template for {req.Year}.");

            var now = _now();
            var result = new OddsRefreshResult { OddsApiConfigured = _feed.OddsApiConfigured, RefreshedAt = now };
            HashSet<string>? activeKeys = null;
            if (_feed.OddsApiConfigured)
            {
                var sportsJson = await _feed.OddsApiSports();
                activeKeys = sportsJson == null ? null : OddsApiFeed.ParseActiveKeys(sportsJson);
            }

            foreach (var x in seasons)
            {
                var line = new OddsRefreshLeague { Code = x.League.Code, Season = x.Season.Label };
                result.Leagues.Add(line);
                var field = await (from sc in _db.SeasonCompetitors
                                   join c in _db.Competitors on sc.CompetitorId equals c.Id
                                   where sc.SeasonId == x.Season.Id
                                   select new { Sc = sc, C = c }).ToListAsync();
                line.FieldSize = field.Count;
                if (field.Count == 0) { line.Note = "Empty field."; continue; }

                // 1. ESPN (team leagues): match by ESPN team id
                Dictionary<SeasonCompetitor, int>? priced = null;
                var unmatched = new List<string>();
                var path = OddsSources.EspnPath(x.League.FeedPath);
                var year = OddsSources.EspnYear(x.Season.Label);
                if (x.League.CompetitorType == "team" && x.League.FeedProvider == "espn" && path != null && year != null)
                {
                    var json = await _feed.EspnFutures(path.Value.Sport, path.Value.League, year.Value);
                    var rows = json == null ? new() : EspnFutures.ParseTitleWinner(json);
                    if (rows.Count > 0)
                    {
                        var byEspn = new Dictionary<string, SeasonCompetitor>();
                        foreach (var f in field)
                        {
                            var id = EspnId(f.C.ExternalIds);
                            if (id != null) byEspn[id] = f.Sc;
                        }
                        priced = new();
                        foreach (var (espnId, odds) in rows)
                            if (byEspn.TryGetValue(espnId, out var sc)) priced[sc] = odds;
                            else unmatched.Add($"espn team {espnId}");
                        line.Source = SourceEspn;
                    }
                }

                // 2. The Odds API: first offered key with prices, matched by name
                if (priced == null && OddsSources.OddsApiKeys.TryGetValue(x.League.Code, out var keys))
                {
                    if (!_feed.OddsApiConfigured) line.Note = "No ESPN market; Odds API key not set.";
                    else if (activeKeys == null) line.Note = "Odds API unreachable.";
                    else
                    {
                        foreach (var key in keys.Where(activeKeys.Contains))
                        {
                            var (json, remaining) = await _feed.OddsApiOutrights(key);
                            if (remaining != null) result.OddsApiCreditsRemaining = remaining;
                            var rows = json == null ? new() : OddsApiFeed.ParseOutrights(json);
                            if (rows.Count == 0) continue;
                            var commence = OddsApiFeed.ParseCommence(json!);
                            // Next season's board isn't posted yet (e.g. Dec: Super Bowl market = this season's game).
                            // Keep this season's prices as a stand-in, tagged so the draft room marks them with *.
                            // The first refresh after the real board appears overwrites them.
                            var proxy = OddsApiFeed.IsEarlierSeason(commence, x.Season.StartsOn);
                            var byName = new Dictionary<string, SeasonCompetitor>();
                            foreach (var f in field)
                                foreach (var n in Names(f.C, f.Sc))
                                    byName.TryAdd(n, f.Sc);
                            var byPerson = x.League.CompetitorType == "individual"
                                ? UniquePersonKeys(field.Select(f => (f.Sc, f.Sc.DisplayName ?? f.C.Name)))
                                : new Dictionary<string, SeasonCompetitor>();
                            priced = new();
                            foreach (var (name, odds) in rows)
                            {
                                var sc = MatchName(name, byName, byPerson);
                                if (sc != null) priced.TryAdd(sc, odds);
                                else unmatched.Add(name);
                            }
                            // Golf: a priced golfer missing from the field is added, so he can be drafted and (when
                            // undrafted) still takes his real finish. Not from a stand-in board (last season's names).
                            if (x.League.CompetitorType == "individual" && !proxy && unmatched.Count > 0)
                            {
                                // Skip a name whose initial+last matches anyone in the field (ambiguous, e.g. two "a|fitzpatrick"): leave it unmatched for Admin.
                                var fieldKeys = field.Select(f => OddsText.PersonKey(f.Sc.DisplayName ?? f.C.Name)).Where(k => k != null).ToHashSet();
                                var toAdd = rows.Where(r => unmatched.Contains(r.Name) && !fieldKeys.Contains(OddsText.PersonKey(r.Name))).ToList();
                                var added = await AddMissingGolfers(x.League.Id, x.Season.Id, toAdd, byName);
                                foreach (var (sc, odds) in added) { priced[sc] = odds; field.Add(new { Sc = sc, C = sc.Competitor }); }
                                unmatched.RemoveAll(n => byName.ContainsKey(OddsText.NormName(n)));
                                line.Added = added.Count;
                            }
                            line.Source = $"{SourceOddsApi}:{key}{(proxy ? OddsSources.ProxyTag : "")}";
                            if (proxy)
                            {
                                line.Proxy = true;
                                line.Note = $"Next season's odds aren't posted yet; using this season's (shown with *). Refresh after {commence:MMM d}.";
                            }
                            break;
                        }
                        if (priced == null) line.Note = "No market offered yet.";
                    }
                }
                else if (priced == null) line.Note = "No odds feed for this league; enter in Admin.";

                if (priced == null) continue;
                line.Unmatched = unmatched.Take(15).ToList();
                if (unmatched.Count > 15) line.Unmatched.Add($"+{unmatched.Count - 15} more");

                // write: priced → odds; unpriced feed rows → cleared (stale); admin rows kept unless overwrite
                foreach (var f in field)
                {
                    var sc = f.Sc;
                    if (sc.OddsSource == SourceAdmin && sc.TitleOdds != null && !req.OverwriteManual) { line.KeptManual++; continue; }
                    if (priced.TryGetValue(sc, out var odds))
                    {
                        sc.TitleOdds = odds;
                        sc.OddsSource = line.Source;
                        sc.OddsUpdatedAt = now;
                        line.Updated++;
                    }
                    else if (sc.TitleOdds != null)
                    {
                        sc.TitleOdds = null;
                        sc.OddsSource = line.Source;
                        sc.OddsUpdatedAt = now;
                        line.Cleared++;
                    }
                }
            }

            _db.GameAuditLogs.Add(new GameAuditLog
            {
                ActorOwnerId = actor.IsSystem ? null : actor.OwnerId,
                Action = "odds.refresh",
                Payload = JsonSerializer.Serialize(result.Leagues.Select(l => new { l.Code, l.Source, l.Updated, l.Cleared, l.KeptManual, l.Added, l.Note })),
                CreatedAt = now
            });
            await _db.SaveChangesAsync();
            _logger.LogInformation("Odds refresh {Year}: {Summary}", req.Year,
                string.Join(", ", result.Leagues.Select(l => $"{l.Code}={l.Updated}{(l.Source == null ? "(skip)" : "")}")));
            return MsdResult.Success(result);
        }

        /// <summary>Exact normalized name, then a known alias, then first initial + last name (individuals only).</summary>
        public static SeasonCompetitor? MatchName(string feedName, IReadOnlyDictionary<string, SeasonCompetitor> byName,
            IReadOnlyDictionary<string, SeasonCompetitor> byPerson)
        {
            var n = OddsText.NormName(feedName);
            if (byName.TryGetValue(n, out var sc)) return sc;
            if (OddsText.PersonAliases.TryGetValue(n, out var alias) && byName.TryGetValue(alias, out sc)) return sc;
            var pk = OddsText.PersonKey(feedName);
            return pk != null && byPerson.TryGetValue(pk, out sc) ? sc : null;
        }

        /// <summary>Person key → competitor, dropping keys two field entries share (e.g. two "j|thomas").</summary>
        public static Dictionary<string, SeasonCompetitor> UniquePersonKeys(IEnumerable<(SeasonCompetitor Sc, string Name)> field)
        {
            var result = new Dictionary<string, SeasonCompetitor>();
            var clash = new HashSet<string>();
            foreach (var (sc, name) in field)
            {
                var k = OddsText.PersonKey(name);
                if (k == null || clash.Contains(k)) continue;
                if (!result.TryAdd(k, sc)) { result.Remove(k); clash.Add(k); }
            }
            return result;
        }

        /// <summary>Feed golfers not in the season field: reuse the league's competitor row by name, else create one; add to the field.</summary>
        private async Task<List<(SeasonCompetitor Sc, int Odds)>> AddMissingGolfers(int leagueId, int seasonId,
            List<(string Name, int Odds)> rows, Dictionary<string, SeasonCompetitor> byName)
        {
            var added = new List<(SeasonCompetitor, int)>();
            if (rows.Count == 0) return added;
            var existing = new Dictionary<string, Competitor>();
            foreach (var c in await _db.Competitors.Where(c => c.SportLeagueId == leagueId).ToListAsync())
                existing.TryAdd(OddsText.NormName(c.Name), c);
            foreach (var (name, odds) in rows)
            {
                var key = OddsText.NormName(name);
                if (key.Length == 0 || byName.ContainsKey(key)) continue;
                if (!existing.TryGetValue(key, out var comp) && OddsText.PersonAliases.TryGetValue(key, out var alias)) existing.TryGetValue(alias, out comp);
                if (comp == null)
                {
                    comp = new Competitor { SportLeagueId = leagueId, Name = name.Trim() };
                    _db.Competitors.Add(comp);
                    existing[key] = comp;
                }
                var sc = new SeasonCompetitor { SeasonId = seasonId, Competitor = comp };
                _db.SeasonCompetitors.Add(sc);
                byName[key] = sc;
                added.Add((sc, odds));
            }
            return added;
        }

        private static string? EspnId(string externalIds)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(externalIds) ? "{}" : externalIds);
                return doc.RootElement.TryGetProperty("espn", out var v) ? (v.ValueKind == JsonValueKind.Number ? v.GetRawText() : v.GetString()) : null;
            }
            catch (JsonException) { return null; }
        }

        private static IEnumerable<string> Names(Competitor c, SeasonCompetitor sc) =>
            new[] { sc.DisplayName, c.Name, $"{c.Location} {c.Nickname}" }
                .Select(OddsText.NormName).Where(n => n.Length > 0);
    }
}
