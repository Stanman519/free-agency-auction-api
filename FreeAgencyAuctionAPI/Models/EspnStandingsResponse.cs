using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FreeAgencyAuctionAPI.Models
{
    public record EspnTeamRecord(string Abbreviation, int Wins, int Losses, int Ties);

    /// <summary>
    /// Parses ESPN core-API standings: { "standings": [ { "team": { "$ref": ".../teams/9?..." },
    /// "records": [ { "name": "overall", "stats": [ { "name": "wins", "value": 10.0 }, ... ] } ] } ] }.
    /// Teams come only as $ref links, so the ESPN team id is mapped to ESPN's abbreviation here.
    /// </summary>
    public static class EspnStandingsParser
    {
        // ESPN NFL team ids (stable; 31/32 unused). Abbreviations match the site API's, so the
        // controller's ESPN→MFL tricode map still applies.
        public static readonly IReadOnlyDictionary<int, string> TeamIdToAbbreviation = new Dictionary<int, string>
        {
            [1] = "ATL", [2] = "BUF", [3] = "CHI", [4] = "CIN", [5] = "CLE", [6] = "DAL", [7] = "DEN", [8] = "DET",
            [9] = "GB", [10] = "TEN", [11] = "IND", [12] = "KC", [13] = "LV", [14] = "LAR", [15] = "MIA", [16] = "MIN",
            [17] = "NE", [18] = "NO", [19] = "NYG", [20] = "NYJ", [21] = "PHI", [22] = "ARI", [23] = "PIT", [24] = "LAC",
            [25] = "SF", [26] = "SEA", [27] = "TB", [28] = "WSH", [29] = "CAR", [30] = "JAX", [33] = "BAL", [34] = "HOU",
        };

        private static readonly Regex TeamIdInRef = new(@"/teams/(\d+)", RegexOptions.Compiled);

        public static List<EspnTeamRecord> Parse(string json)
        {
            var result = new List<EspnTeamRecord>();
            if (string.IsNullOrWhiteSpace(json)) return result;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("standings", out var standings) || standings.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var entry in standings.EnumerateArray())
            {
                if (!entry.TryGetProperty("team", out var team) || !team.TryGetProperty("$ref", out var teamRef)) continue;
                var m = TeamIdInRef.Match(teamRef.GetString() ?? "");
                if (!m.Success || !TeamIdToAbbreviation.TryGetValue(int.Parse(m.Groups[1].Value), out var abbr)) continue;
                if (!entry.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array) continue;

                JsonElement? overall = null;
                foreach (var r in records.EnumerateArray())
                    if (r.TryGetProperty("name", out var n) && n.GetString() == "overall") { overall = r; break; }
                if (overall == null || !overall.Value.TryGetProperty("stats", out var stats)) continue;

                int Stat(string name)
                {
                    foreach (var s in stats.EnumerateArray())
                        if (s.TryGetProperty("name", out var sn) && sn.GetString() == name && s.TryGetProperty("value", out var v))
                            return (int)v.GetDouble();
                    return 0;
                }
                result.Add(new EspnTeamRecord(abbr, Stat("wins"), Stat("losses"), Stat("ties")));
            }
            return result;
        }
    }
}
