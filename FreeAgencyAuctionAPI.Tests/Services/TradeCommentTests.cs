using System.Collections.Generic;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.Services;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.Services
{
    public class TradeCommentTests
    {
        private static TradeOfferAsset Player(string id, string name, params (int year, int amt)[] eats)
        {
            var a = new TradeOfferAsset { MflId = id, PlayerDetails = new PlayerDTO { FullName = name } };
            foreach (var (y, amt) in eats) a.CapEats.Add(new CapEat { Year = y, Amount = amt });
            return a;
        }

        private static TradeRequest Trade(List<TradeOfferAsset> send, List<TradeOfferAsset> recv) => new()
        {
            SenderTeamName = "Team A",
            ReceiverTeamName = "Team B",
            SendingAssets = send,
            ReceivingAssets = recv
        };

        [Fact]
        public void BothSides_FormatsCompactLine()
        {
            var c = MflService.BuildTradeComment(Trade(
                new() { Player("1", "Josh Allen", (2026, 10), (2027, 5)), Player("2", "Mike Evans", (2026, 3)) },
                new() { Player("3", "CeeDee Lamb", (2027, 4)) }));

            Assert.Equal("Cap eats (fanpools.net) | Team A eats: Josh Allen 2026 $10, 2027 $5; Mike Evans 2026 $3 | Team B eats: CeeDee Lamb 2027 $4 | Counter w/ cap eats at fanpools.net", c);
        }

        [Fact]
        public void ZeroYears_Omitted()
        {
            var c = MflService.BuildTradeComment(Trade(
                new() { Player("1", "Josh Allen", (2026, 10), (2027, 0)) }, new()));

            Assert.Contains("Josh Allen 2026 $10 |", c);
            Assert.DoesNotContain("2027", c);
            Assert.DoesNotContain("$0", c);
        }

        [Fact]
        public void AllZeroPlayer_AndEmptySide_Omitted()
        {
            var c = MflService.BuildTradeComment(Trade(
                new() { Player("1", "Josh Allen", (2026, 10)), Player("2", "Zero Guy", (2026, 0)) },
                new() { Player("3", "Also Zero", (2027, 0)) }));

            Assert.DoesNotContain("Zero Guy", c);
            Assert.DoesNotContain("Team B", c);
        }

        [Fact]
        public void NoEats_SimpleTag()
        {
            var c = MflService.BuildTradeComment(Trade(
                new() { Player("1", "Josh Allen") }, new() { Player("2", "Zero", (2026, 0)) }));

            Assert.Equal("Sent via fanpools.net", c);
        }

        [Fact]
        public void Picks_Skipped()
        {
            var c = MflService.BuildTradeComment(Trade(
                new() { Player("DP_0_1", "Pick", (2026, 5)), Player("FP_0001_2027_1", "Future", (2026, 5)) }, new()));

            Assert.Equal("Sent via fanpools.net", c);
        }

        [Fact]
        public void NullPlayerDetails_FallsBackToId()
        {
            var a = new TradeOfferAsset { MflId = "999", CapEats = new() { new CapEat { Year = 2026, Amount = 2 } } };
            var c = MflService.BuildTradeComment(Trade(new() { a }, new()));

            Assert.Contains("999 2026 $2", c);
        }

        // dead-cap-tracker PostTradeOffersToGroup relies on "fanpools.net" to skip dupe GroupMe tags
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AlwaysContainsFanpools_NoJunkChars(bool withEats)
        {
            var send = withEats ? new List<TradeOfferAsset> { Player("1", "X", (2026, 1)) } : new List<TradeOfferAsset>();
            var c = MflService.BuildTradeComment(Trade(send, new()));

            Assert.Contains("fanpools.net", c);
            Assert.DoesNotContain("*", c);
            Assert.DoesNotContain("- - -", c);
        }
    }
}
