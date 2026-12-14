using RestEase;
using System.Threading.Tasks;

namespace FreeAgencyAuctionAPI.Repos
{
    // Free, unofficial, no API key required. Base: https://sports.core.api.espn.com/v2/sports/football/leagues/nfl
    // site.api.espn.com (the old host) is blocked by ESPN's Akamai edge for Oracle Cloud IPs (403 for every UA,
    // Dec 2026); sports.core.api.espn.com still answers from the VM.
    // Raw string on purpose: the payload is full of "$ref" keys, which Newtonsoft treats as reference metadata.
    // Parsed by Models.EspnStandingsParser.
    [Header("User-Agent", "curl/8.5.0")]
    public interface IEspnApi
    {
        /// <summary>Regular-season (type 2) overall standings, group 9 = whole NFL (all 32 teams).</summary>
        [Get("seasons/{season}/types/2/groups/9/standings/0")]
        Task<string> GetNflStandingsByYear([Path] int season);
    }
}
