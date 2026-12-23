using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;

namespace FreeAgencyAuctionAPI.Services
{
    /// <summary>
    /// Caches League.Isauctioning per league so the 10-min headline cron doesn't wake Neon year-round
    /// (Neon bills compute by time awake; every query restarts its 5-min idle timer).
    /// The flag is flipped by hand ~once a year: a 2h lag is fine, and an API restart clears the cache.
    /// </summary>
    public class AuctionFlagCache
    {
        public static readonly TimeSpan Ttl = TimeSpan.FromHours(2);

        private readonly ConcurrentDictionary<int, (bool IsAuctioning, DateTime ReadAt)> _flags = new();
        private readonly Func<DateTime> _now;

        public AuctionFlagCache() : this(() => DateTime.UtcNow) { }
        public AuctionFlagCache(Func<DateTime> now) => _now = now;

        public async Task<bool> IsAuctioning(int leagueId, Func<Task<bool>> readFromDb)
        {
            var now = _now();
            if (_flags.TryGetValue(leagueId, out var hit) && now - hit.ReadAt < Ttl) return hit.IsAuctioning;
            var fresh = await readFromDb();
            _flags[leagueId] = (fresh, now);
            return fresh;
        }
    }
}
