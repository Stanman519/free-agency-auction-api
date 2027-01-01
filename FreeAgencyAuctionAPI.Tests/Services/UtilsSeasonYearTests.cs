using System;
using System.Collections.Generic;
using FreeAgencyAuctionAPI.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.Services
{
    // Pure helpers only: Utils.SeasonStartMonth is static and other test classes run in parallel.
    public class UtilsSeasonYearTests
    {
        private static DateTime At(int month, int day = 15) => new DateTime(2027, month, day, 12, 0, 0, DateTimeKind.Utc);

        [Theory]
        [InlineData(1, 2026)]  // Jan: MFL hasn't opened 2027 yet
        [InlineData(2, 2026)]
        [InlineData(3, 2027)]
        [InlineData(12, 2027)]
        public void SeasonYearAt_DefaultMarchRollover(int month, int expected)
        {
            Assert.Equal(expected, Utils.SeasonYearAt(At(month), Utils.DefaultSeasonStartMonth));
        }

        [Fact]
        public void SeasonYearAt_AprilRollover_MarchIsLastSeason()
        {
            Assert.Equal(2026, Utils.SeasonYearAt(At(3, 31), 4));
            Assert.Equal(2027, Utils.SeasonYearAt(At(4, 1), 4));
        }

        [Fact]
        public void SeasonYearAt_StartMonthJanuary_AlwaysCalendarYear()
        {
            Assert.Equal(2027, Utils.SeasonYearAt(At(1, 1), 1));
        }

        [Theory]
        [InlineData("2", 2)]
        [InlineData("0", 1)]
        [InlineData("13", 12)]
        public void ReadSeasonStartMonth_ReadsAndClamps(string configured, int expected)
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Mfl:SeasonStartMonth"] = configured })
                .Build();
            Assert.Equal(expected, Utils.ReadSeasonStartMonth(config));
        }

        [Fact]
        public void ReadSeasonStartMonth_Missing_DefaultsToMarch()
        {
            Assert.Equal(3, Utils.ReadSeasonStartMonth(new ConfigurationBuilder().Build()));
        }
    }
}
