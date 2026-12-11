using System.Net.Http;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.Services;
using RestEase;


namespace FreeAgencyAuctionAPI.Repos
{
    [Header("User-Agent", "CapnCrunch")]
    public interface IGlobalMflApi
    {
        [Header("cookie")]
        public string CommishCookie { get; set; }


        [Get("{year}/import?TYPE=fcfsWaiver&L={leagueId}&ADD={playerId}&DROP=&FRANCHISE_ID={franchiseId}")]
        Task<HttpResponseMessage> AddPlayerToMflTeam([Path] int leagueId, [Path] int playerId, [Path] string franchiseId, [Path] int year);

        [Get("{year}/export?TYPE=adp&PERIOD=ALL&FCOUNT=*&IS_PPR=1&IS_KEEPER=&IS_MOCK=-1&CUTOFF=&DETAILS=&JSON=1")]
        Task<AdpRoot> GetMflAdp([Path] int year);

        // All players MFL knows for the year (no DETAILS → id/name/team/position only)
        [Get("{year}/export?TYPE=players&JSON=1")]
        Task<MflPlayerDetailsRoot> GetAllPlayers([Path] int year);
    }
}
