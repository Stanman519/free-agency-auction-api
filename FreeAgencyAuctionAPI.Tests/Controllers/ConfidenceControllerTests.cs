using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using AutoMapper;
using FreeAgencyAuctionAPI.FreeAgencyAuctionAPI;
using FreeAgencyAuctionAPI.Mapping;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.Models.Confidence;
using FreeAgencyAuctionAPI.Repos;
using FreeAgencyAuctionAPI.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.Controllers
{
    public class ConfidenceControllerTests
    {
        private const int Year = 2027;
        private const string AliceSub = "google-oauth2|alice";
        private const string AliceAltSub = "auth0|alice-password";
        private const string BobSub = "auth0|bob";
        private const string AdminSub = "google-oauth2|admin";
        private const int AliceId = 1, BobId = 2, AdminId = 3;

        private static AuctionContext BuildDb()
        {
            var opts = new DbContextOptionsBuilder<AuctionContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options;
            var db = new AuctionContext(opts);

            var alice = new OwnerEntity { Ownerid = AliceId, authid = AliceSub, Displayname = "Alice", Avatar = "" };
            alice.Identities.Add(new OwnerIdentityEntity { AuthId = AliceSub });
            alice.Identities.Add(new OwnerIdentityEntity { AuthId = AliceAltSub });
            db.Owners.Add(alice);
            db.Owners.Add(new OwnerEntity { Ownerid = BobId, authid = BobSub, Displayname = "Bob", Avatar = "" });
            db.Owners.Add(new OwnerEntity { Ownerid = AdminId, authid = AdminSub, Displayname = "Admin", Avatar = "", Premium = true });

            for (var t = 1; t <= 12; t++)
                db.NflTeams.Add(new NflTeam { Id = t, Tricode = $"T{t}", Name = $"Team{t}", City = "", League = "NFL" });

            // Wild Card week: 6 games, teams (1v2)...(11v12)
            for (var i = 0; i < 6; i++)
                db.NflTeamMatchups.Add(new NflTeamMatchup { Id = 100 + i, Left = 2 * i + 1, Right = 2 * i + 2, Year = Year, Week = 1, Pickable = true });

            db.Props.Add(new Prop { Id = 50, Prompt = "Longest TD?", OptionA = "over", OptionB = "under", Year = Year, Week = 1, Pickable = true });
            db.SaveChanges();
            return db;
        }

        private static IMapper BuildMapper() => new MapperConfiguration(cfg =>
        {
            cfg.AddProfile<MatchupProfile>();
            cfg.AddProfile<NflPickProfile>();
            cfg.AddProfile<NflPropProfile>();
            cfg.AddProfile<NflTeamProfile>();
            cfg.AddProfile<NflTeamBaseProfile>();
            cfg.AddProfile<OwnerProfile>();
        }).CreateMapper();

        private static ClaimsPrincipal Principal(string sub) => sub == null
            ? new ClaimsPrincipal(new ClaimsIdentity())
            : new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, sub) }, "Bearer"));

        private static ConfidenceController Controller(AuctionContext db, string sub, Mock<IGMBot> gm = null)
        {
            var c = new ConfidenceController(
                new Mock<ILogger<ConfidenceController>>().Object,
                db,
                BuildMapper(),
                (gm ?? new Mock<IGMBot>()).Object,
                new ConfidencePickValidationService(),
                new AdminAuthorizationService(db, new Mock<ILogger<AdminAuthorizationService>>().Object));
            c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(sub) } };
            return c;
        }

        private static NflPickSubmission WildCardPicks(int ownerId, bool withProp = true) => new()
        {
            Picks = Enumerable.Range(0, 6).Select(i => new NflPicksDTO
            {
                OwnerId = ownerId,
                MatchupId = 100 + i,
                Choice = 2 * i + 1,
                Points = 6 - i
            }).ToList(),
            Props = withProp ? new List<PropPickDTO> { new() { OwnerId = ownerId, PropId = 50, Choice = "A" } } : new()
        };

        private static int Status(IActionResult r) => r switch
        {
            ObjectResult o => o.StatusCode ?? 200,
            StatusCodeResult s => s.StatusCode,
            _ => throw new InvalidOperationException(r.GetType().Name)
        };

        // ---- picks ----

        [Fact]
        public async Task SavePicks_FirstSubmission_InsertsAndNotifiesAfterSave()
        {
            var db = BuildDb();
            var gm = new Mock<IGMBot>();
            var r = await Controller(db, AliceSub, gm).SaveOrOverwriteMyPicks(WildCardPicks(AliceId));

            Assert.Equal(200, Status(r));
            Assert.Equal(6, db.NflPicks.Count(p => p.OwnerId == AliceId));
            Assert.Equal(1, db.ExtraPicks.Count(p => p.OwnerId == AliceId));
            gm.Verify(g => g.NotifyMflError(It.IsAny<BotMessage>()), Times.Once);
        }

        [Fact]
        public async Task SavePicks_Resubmit_UpdatesInPlace_NoDuplicates_NoSecondNotification()
        {
            var db = BuildDb();
            var gm = new Mock<IGMBot>();
            await Controller(db, AliceSub, gm).SaveOrOverwriteMyPicks(WildCardPicks(AliceId));

            var again = WildCardPicks(AliceId);
            again.Picks[0].Choice = 2; // flip first game
            again.Props[0].Choice = "B";
            var r = await Controller(db, AliceSub, gm).SaveOrOverwriteMyPicks(again);

            Assert.Equal(200, Status(r));
            Assert.Equal(6, db.NflPicks.Count(p => p.OwnerId == AliceId));
            Assert.Equal(2, db.NflPicks.Single(p => p.OwnerId == AliceId && p.MatchupId == 100).Choice);
            Assert.Equal("B", db.ExtraPicks.Single(p => p.OwnerId == AliceId).Choice);
            gm.Verify(g => g.NotifyMflError(It.IsAny<BotMessage>()), Times.Once);
        }

        [Fact]
        public async Task SavePicks_LinkedSecondIdentity_ResolvesToSameOwner()
        {
            var db = BuildDb();
            var r = await Controller(db, AliceAltSub).SaveOrOverwriteMyPicks(WildCardPicks(AliceId));
            Assert.Equal(200, Status(r));
            Assert.Equal(6, db.NflPicks.Count(p => p.OwnerId == AliceId));
        }

        [Fact]
        public async Task SavePicks_UsesTokenSub_IgnoresSpoofedUserParam()
        {
            var db = BuildDb();
            // Bob's token, but ?user= claims Alice and body claims Alice's owner id.
            var r = await Controller(db, BobSub).SaveOrOverwriteMyPicks(WildCardPicks(AliceId), AliceSub);
            Assert.Equal(403, Status(r));
            Assert.Empty(db.NflPicks);
        }

        [Fact]
        public async Task SavePicks_Unauthenticated_Rejected()
        {
            var db = BuildDb();
            var r = await Controller(db, null).SaveOrOverwriteMyPicks(WildCardPicks(AliceId), AliceSub);
            Assert.Equal(401, Status(r));
        }

        [Fact]
        public async Task SavePicks_PartialWeek_Rejected()
        {
            var db = BuildDb();
            var s = WildCardPicks(AliceId);
            s.Picks = s.Picks.Take(3).ToList();
            s.Picks.ForEach(p => p.Points = p.Points - 3); // 3,2,1
            var r = await Controller(db, AliceSub).SaveOrOverwriteMyPicks(s);
            Assert.Equal(400, Status(r));
            Assert.Empty(db.NflPicks);
        }

        [Fact]
        public async Task SavePicks_WrongPointScale_Rejected()
        {
            var db = BuildDb();
            var s = WildCardPicks(AliceId);
            s.Picks.ForEach(p => p.Points += 10);
            Assert.Equal(400, Status(await Controller(db, AliceSub).SaveOrOverwriteMyPicks(s)));
        }

        [Fact]
        public async Task SavePicks_ChoiceNotInMatchup_Rejected()
        {
            var db = BuildDb();
            var s = WildCardPicks(AliceId);
            s.Picks[0].Choice = 12;
            Assert.Equal(400, Status(await Controller(db, AliceSub).SaveOrOverwriteMyPicks(s)));
        }

        [Fact]
        public async Task SavePicks_AfterLock_Rejected()
        {
            var db = BuildDb();
            await Controller(db, AdminSub).MakeAllMatchupsUnpickable(Year);
            Assert.Equal(400, Status(await Controller(db, AliceSub).SaveOrOverwriteMyPicks(WildCardPicks(AliceId))));
        }

        // ---- lock / admin ----

        [Fact]
        public async Task Lock_NonAdmin_Forbidden_AndNothingLocked()
        {
            var db = BuildDb();
            var r = await Controller(db, AliceSub).MakeAllMatchupsUnpickable(Year, AdminSub);
            Assert.Equal(403, Status(r));
            Assert.True(db.NflTeamMatchups.All(m => m.Pickable));
        }

        [Fact]
        public async Task Lock_Admin_LocksMatchupsAndProps()
        {
            var db = BuildDb();
            Assert.Equal(200, Status(await Controller(db, AdminSub).MakeAllMatchupsUnpickable(Year)));
            Assert.True(db.NflTeamMatchups.All(m => !m.Pickable));
            Assert.True(db.Props.All(p => !p.Pickable));
        }

        [Fact]
        public async Task DecideWinner_BeforeLock_Rejected_AfterLock_Saved()
        {
            var db = BuildDb();
            var admin = Controller(db, AdminSub);
            Assert.Equal(400, Status(await admin.PostRealMatchupWinner(100, 1)));

            await admin.MakeAllMatchupsUnpickable(Year);
            Assert.Equal(200, Status(await Controller(db, AdminSub).PostRealMatchupWinner(100, 1)));
            Assert.Equal(1, db.NflTeamMatchups.Single(m => m.Id == 100).Winner);
        }

        [Fact]
        public async Task DecideWinner_TeamNotInMatchup_Rejected()
        {
            var db = BuildDb();
            await Controller(db, AdminSub).MakeAllMatchupsUnpickable(Year);
            Assert.Equal(400, Status(await Controller(db, AdminSub).PostRealMatchupWinner(100, 5)));
        }

        [Fact]
        public async Task DecideProp_BeforeLock_Rejected()
        {
            var db = BuildDb();
            Assert.Equal(400, Status(await Controller(db, AdminSub).PostPropAnswer(50, "A")));
        }

        [Fact]
        public async Task SetCurrent_OnlyClearsSameYear()
        {
            var db = BuildDb();
            db.NflTeamMatchups.Add(new NflTeamMatchup { Id = 900, Left = 1, Right = 2, Year = 2026, Week = 4, IsCurrentGame = true });
            db.SaveChanges();

            Assert.Equal(200, Status(await Controller(db, AdminSub).SetCurrentGame(100)));
            Assert.True(db.NflTeamMatchups.Single(m => m.Id == 100).IsCurrentGame);
            Assert.True(db.NflTeamMatchups.Single(m => m.Id == 900).IsCurrentGame);
        }

        [Fact]
        public async Task Unpaid_ListsOnlyThisYearsEntrants()
        {
            var db = BuildDb();
            await Controller(db, AliceSub).SaveOrOverwriteMyPicks(WildCardPicks(AliceId));

            var r = (OkObjectResult)await Controller(db, AdminSub).GetUnpaidOwners(year: Year);
            var owners = Assert.IsAssignableFrom<IEnumerable<OwnerDTO>>(r.Value).ToList();
            Assert.Single(owners);
            Assert.Equal(AliceId, owners[0].OwnerId);
        }

        // ---- community stats ----

        [Fact]
        public async Task CommunityStats_WhilePickable_Blocked()
        {
            var db = BuildDb();
            await Controller(db, AliceSub).SaveOrOverwriteMyPicks(WildCardPicks(AliceId));
            var gm = new Mock<IGMBot>();
            var r = await Controller(db, BobSub, gm).GetCommunityStats(Year, 1);
            Assert.Equal(400, Status(r));
            gm.Verify(g => g.NotifyMflError(It.IsAny<BotMessage>()), Times.Once);
        }

        [Fact]
        public async Task CommunityStats_AfterLock_ReturnsPercentages()
        {
            var db = BuildDb();
            await Controller(db, AliceSub).SaveOrOverwriteMyPicks(WildCardPicks(AliceId));
            var bob = WildCardPicks(BobId);
            bob.Picks[0].Choice = 2;
            await Controller(db, BobSub).SaveOrOverwriteMyPicks(bob);
            await Controller(db, AdminSub).MakeAllMatchupsUnpickable(Year);

            var r = (OkObjectResult)await Controller(db, BobSub).GetCommunityStats(Year, 1);
            var stats = Assert.IsAssignableFrom<IEnumerable<MatchupCommunityStats>>(r.Value).ToList();
            var first = stats.Single(s => s.MatchupId == 100);
            Assert.Equal(0.5m, first.LPct);
            Assert.Equal(0.5m, first.RPct);
            Assert.Equal(1m, stats.Single(s => s.MatchupId == 101).LPct);
        }

        [Fact]
        public async Task CommunityStats_DemoYear_AllowedWhilePickable()
        {
            var db = BuildDb();
            db.NflTeamMatchups.Add(new NflTeamMatchup { Id = 700, Left = 1, Right = 2, Year = -1, Week = 1, Pickable = true });
            db.NflPicks.Add(new Pick { Id = 7000, OwnerId = BobId, MatchupId = 700, Choice = 1, Points = 1 });
            db.SaveChanges();
            Assert.Equal(200, Status(await Controller(db, null).GetCommunityStats(-1, 1)));
        }

        [Fact]
        public async Task CommunityStats_Anonymous_RealYear_Unauthorized()
        {
            var db = BuildDb();
            Assert.Equal(401, Status(await Controller(db, null).GetCommunityStats(Year, 1)));
        }

        // ---- matchups / results ----

        [Fact]
        public async Task Matchups_ReturnsHighestWeek_WithSameWeekProps_AndCallerPicks()
        {
            var db = BuildDb();
            await Controller(db, AliceSub).SaveOrOverwriteMyPicks(WildCardPicks(AliceId));
            // Next-week prop posted early must NOT show with this week's games.
            db.Props.Add(new Prop { Id = 51, Prompt = "next", OptionA = "a", OptionB = "b", Year = Year, Week = 2, Pickable = true });
            db.SaveChanges();

            var r = (OkObjectResult)await Controller(db, AliceSub).GetCurrentMatchupsForm(Year);
            var form = Assert.IsType<MatchupForm>(r.Value);
            Assert.Equal(6, form.Matchups.Count);
            Assert.All(form.Matchups, m => Assert.NotNull(m.Pick));
            Assert.Single(form.Props);
            Assert.Equal(50, form.Props[0].Id);
            Assert.Equal("A", form.Props[0].Pick.Choice);
        }

        [Fact]
        public async Task Matchups_SpoofedUserParam_DoesNotLeakOthersPicks()
        {
            var db = BuildDb();
            await Controller(db, AliceSub).SaveOrOverwriteMyPicks(WildCardPicks(AliceId));
            var r = (OkObjectResult)await Controller(db, BobSub).GetCurrentMatchupsForm(Year, AliceSub);
            var form = Assert.IsType<MatchupForm>(r.Value);
            Assert.All(form.Matchups, m => Assert.Null(m.Pick));
        }

        [Fact]
        public async Task Results_ScoresCorrectPicks_PropTiebreak_AndRanks()
        {
            var db = BuildDb();
            await Controller(db, AliceSub).SaveOrOverwriteMyPicks(WildCardPicks(AliceId)); // picks all Left
            var bob = WildCardPicks(BobId);
            bob.Props[0].Choice = "B";
            await Controller(db, BobSub).SaveOrOverwriteMyPicks(bob); // same picks, wrong prop
            var admin = Controller(db, AdminSub);
            await admin.MakeAllMatchupsUnpickable(Year);
            await Controller(db, AdminSub).PostRealMatchupWinner(100, 1); // 6 pts to both
            await Controller(db, AdminSub).PostRealMatchupWinner(101, 4); // Right wins, nobody scores
            await Controller(db, AdminSub).PostPropAnswer(50, "A");

            var r = (OkObjectResult)await Controller(db, AliceSub).GetCurrentPoolResults(Year);
            var results = Assert.IsAssignableFrom<List<ConfidencePlayerResult>>(r.Value);
            var a = results.Single(x => x.OwnerId == AliceId);
            var b = results.Single(x => x.OwnerId == BobId);
            Assert.Equal(6, a.TotalPoints);
            Assert.Equal(6, b.TotalPoints);
            Assert.Equal(1, a.ExtraPoints);
            Assert.Equal(1, a.Rank);
            Assert.Equal(2, b.Rank);
        }
    }
}
