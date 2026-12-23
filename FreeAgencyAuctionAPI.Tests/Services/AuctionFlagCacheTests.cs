using System;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.Services;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.Services
{
    public class AuctionFlagCacheTests
    {
        private DateTime _now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        private int _reads;

        private Func<Task<bool>> Db(bool value) => () => { _reads++; return Task.FromResult(value); };

        [Fact]
        public async Task FirstCall_ReadsDb()
        {
            var cache = new AuctionFlagCache(() => _now);
            Assert.True(await cache.IsAuctioning(1, Db(true)));
            Assert.Equal(1, _reads);
        }

        [Fact]
        public async Task WithinTtl_ServesCachedValue_NoDbRead()
        {
            var cache = new AuctionFlagCache(() => _now);
            await cache.IsAuctioning(1, Db(false));
            _now = _now.AddMinutes(110);
            Assert.False(await cache.IsAuctioning(1, Db(true))); // flipped in DB, still cached
            Assert.Equal(1, _reads);
        }

        [Fact]
        public async Task AfterTtl_RereadsDb()
        {
            var cache = new AuctionFlagCache(() => _now);
            await cache.IsAuctioning(1, Db(false));
            _now = _now.Add(AuctionFlagCache.Ttl);
            Assert.True(await cache.IsAuctioning(1, Db(true)));
            Assert.Equal(2, _reads);
        }

        [Fact]
        public async Task CachesPerLeague()
        {
            var cache = new AuctionFlagCache(() => _now);
            await cache.IsAuctioning(1, Db(true));
            Assert.False(await cache.IsAuctioning(2, Db(false)));
            Assert.Equal(2, _reads);
        }
    }
}
