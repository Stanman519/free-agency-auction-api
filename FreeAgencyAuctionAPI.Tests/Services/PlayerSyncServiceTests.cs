using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.Repos;
using FreeAgencyAuctionAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.Services
{
    public class PlayerSyncServiceTests
    {
        private const string Header = "mfl_id,sleeper_id,espn_id,name,position,team,birthdate,height,weight,college,draft_year,draft_round,draft_pick";

        private static AuctionContext NewDb() =>
            new AuctionContext(new DbContextOptionsBuilder<AuctionContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private static PlayerSyncService NewService(AuctionContext db, List<MflPlayerDetails> mflPlayers, string csv)
        {
            var mfl = new Mock<IGlobalMflApi>();
            mfl.Setup(x => x.GetAllPlayers(It.IsAny<int>())).ReturnsAsync(new MflPlayerDetailsRoot
            {
                players = new MflPlayerDetailsParent { player = mflPlayers }
            });
            var src = new Mock<IPlayerIdCsvSource>();
            src.Setup(x => x.GetCsvAsync()).ReturnsAsync(csv);
            return new PlayerSyncService(db, mfl.Object, src.Object, NullLogger<PlayerSyncService>.Instance);
        }

        [Fact]
        public void ParseCsv_HandlesQuotesNaAndDuplicates()
        {
            var csv = Header + "\r\n" +
                      "17462,13269,4837248,Fernando Mendoza,QB,LVR,2003-10-01,77,225,Indiana,2026,1,1\r\n" +
                      "100,NA,NA,\"Smith, Jr. Bob\",WR,FA,NA,NA,NA,\"Texas \"\"A&M\"\"\",NA,NA,NA\r\n" +
                      "NA,1,2,No Mfl,RB,FA,NA,NA,NA,NA,NA,NA,NA\r\n" +
                      "100,9,9,Dupe,WR,FA,NA,NA,NA,NA,NA,NA,NA\r\n";

            var map = PlayerSyncService.ParseCsv(csv);

            Assert.Equal(2, map.Count);
            var m = map[17462];
            Assert.Equal("4837248", m.EspnId);
            Assert.Equal("13269", m.SleeperId);
            Assert.Equal(new DateTime(2003, 10, 1), m.Birthdate);
            Assert.Equal(77, m.Height);
            Assert.Equal(1, m.DraftRound);
            var s = map[100];
            Assert.Equal("Smith, Jr. Bob", s.Name);
            Assert.Equal("Texas \"A&M\"", s.College);
            Assert.Null(s.EspnId);
            Assert.Null(s.Birthdate);
        }

        [Theory]
        [InlineData("2003-10-01", "2026-12-09", 23)]
        [InlineData("2003-12-10", "2026-12-09", 22)]
        [InlineData("2003-12-09", "2026-12-09", 23)]
        public void AgeOn_CountsBirthday(string birth, string today, int expected)
        {
            Assert.Equal(expected, PlayerSyncService.AgeOn(DateTime.Parse(birth), DateTime.Parse(today)));
        }

        [Fact]
        public void SplitMflName_LastCommaFirst()
        {
            Assert.Equal(("Fernando", "Mendoza"), PlayerSyncService.SplitMflName("Mendoza, Fernando"));
            Assert.Equal(("", "Bills"), PlayerSyncService.SplitMflName("Bills"));
        }

        [Fact]
        public async Task SyncAsync_InsertsNewSkillPlayers_WithHeadshotFromEspnId()
        {
            using var db = NewDb();
            var csv = Header + "\n17462,13269,4837248,Fernando Mendoza,QB,LVR,2003-10-01,77,225,Indiana,2026,1,1\n";
            var svc = NewService(db, new List<MflPlayerDetails>
            {
                new() { id = "17462", name = "Mendoza, Fernando", team = "LVR", position = "QB" },
                new() { id = "555", name = "Kicker, Guy", team = "DAL", position = "PK" },     // filtered
                new() { id = "556", name = "Nobody, Noname", team = "FA", position = "WR" },   // not in CSV
            }, csv);

            var result = await svc.SyncAsync();

            Assert.Equal(2, result.Inserted);
            var p = db.Players.Single(x => x.Mflid == 17462);
            Assert.Equal("Fernando", p.Firstname);
            Assert.Equal("Mendoza", p.Lastname);
            Assert.Equal("LVR", p.Team);
            Assert.Equal("4837248", p.Espnid);
            Assert.Equal("https://a.espncdn.com/i/headshots/nfl/players/full/4837248.png", p.Headshot);
            Assert.Equal(2026, p.Draftyear);
            var n = db.Players.Single(x => x.Mflid == 556);
            Assert.Equal("Noname", n.Firstname);
            Assert.Null(n.Headshot);
            Assert.False(db.Players.Any(x => x.Mflid == 555));
        }

        [Fact]
        public async Task SyncAsync_PrefersMflName_DedupesIds_DefaultsLastSeasonPts()
        {
            using var db = NewDb();
            var csv = Header + "\n10,,1,Amon-Ra St. Brown Jr.,WR,DET,NA,NA,NA,NA,NA,NA,NA\n";
            var svc = NewService(db, new List<MflPlayerDetails>
            {
                new() { id = "10", name = "St. Brown, Amon-Ra", team = "DET", position = "WR" },
                new() { id = "10", name = "St. Brown, Amon-Ra", team = "DET", position = "WR" },
            }, csv);

            var result = await svc.SyncAsync();

            Assert.Equal(1, result.Inserted);
            var p = db.Players.Single();
            Assert.Equal("Amon-Ra", p.Firstname);
            Assert.Equal("St. Brown", p.Lastname);
            Assert.Equal("Amon-Ra St. Brown", p.Fullname);
            Assert.Equal(0m, p.Lastseasonpts);
        }

        [Fact]
        public async Task SyncAsync_MflReturnsNothing_NoChanges()
        {
            using var db = NewDb();
            var svc = NewService(db, null, Header + "\n");
            var result = await svc.SyncAsync();
            Assert.Equal(0, result.Inserted + result.Updated);
        }

        [Fact]
        public async Task SyncAsync_UpdatesTeam_FillsMissingHeadshot_KeepsNamesAndExistingHeadshot()
        {
            using var db = NewDb();
            db.Players.AddRange(
                new PlayerEntity { Mflid = 1, Firstname = "Keep", Lastname = "Me", Team = "DAL", Headshot = "custom.png", Espnid = "old" },
                new PlayerEntity { Mflid = 2, Firstname = "No", Lastname = "Shot", Team = "NYG" },
                new PlayerEntity { Mflid = 3, Firstname = "Same", Lastname = "Guy", Team = "SFO", Headshot = "x", Espnid = "3" });
            await db.SaveChangesAsync();
            var csv = Header + "\n1,,111,Different Name,WR,KCC,NA,NA,NA,NA,NA,NA,NA\n2,,222,No Shot,RB,NYG,NA,NA,NA,NA,NA,NA,NA\n";
            var svc = NewService(db, new List<MflPlayerDetails>
            {
                new() { id = "1", name = "Me, Keep", team = "KCC", position = "WR" },
                new() { id = "2", name = "Shot, No", team = "NYG", position = "RB" },
                new() { id = "3", name = "Guy, Same", team = "SFO", position = "TE" },
            }, csv);

            var result = await svc.SyncAsync();

            Assert.Equal(0, result.Inserted);
            Assert.Equal(2, result.Updated);
            var p1 = db.Players.Single(x => x.Mflid == 1);
            Assert.Equal("KCC", p1.Team);
            Assert.Equal("Keep", p1.Firstname);
            Assert.Equal("custom.png", p1.Headshot);
            Assert.Equal("old", p1.Espnid);
            var p2 = db.Players.Single(x => x.Mflid == 2);
            Assert.Equal("222", p2.Espnid);
            Assert.Equal("https://a.espncdn.com/i/headshots/nfl/players/full/222.png", p2.Headshot);
        }
    }
}
