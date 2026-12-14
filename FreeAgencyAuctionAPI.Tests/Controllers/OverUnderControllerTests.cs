using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using AutoMapper;
using FreeAgencyAuctionAPI.Mapping;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.OverUnders;
using FreeAgencyAuctionAPI.Repos;
using FreeAgencyAuctionAPI.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.Controllers
{
    public class OverUnderControllerTests
    {
        private const int OpenPoolId = 1;
        private const int ClosedPoolId = 2;
        private const int OwnerId = 42;

        private AuctionContext BuildDb(string name)
        {
            var opts = new DbContextOptionsBuilder<AuctionContext>().UseInMemoryDatabase(name).Options;
            var db = new AuctionContext(opts);
            db.Pools.Add(new Pool
            {
                Id = OpenPoolId,
                Year = 2026,
                Type = "over-under-wins",
                League = "NFL",
                Name = "open",
                OpenDate = DateTime.UtcNow.AddDays(-1),
                StartDate = DateTime.UtcNow.AddDays(14)
            });
            db.Pools.Add(new Pool
            {
                Id = ClosedPoolId,
                Year = 2024,
                Type = "over-under-wins",
                League = "NFL",
                Name = "closed",
                OpenDate = DateTime.UtcNow.AddYears(-2),
                StartDate = DateTime.UtcNow.AddYears(-2).AddDays(30)
            });
            db.Owners.Add(new OwnerEntity { Ownerid = OwnerId, authid = OwnerSub, Displayname = "me", Avatar = "" });
            db.Owners.Add(new OwnerEntity { Ownerid = OtherOwnerId, authid = "auth0|other", Displayname = "other", Avatar = "" });
            db.SaveChanges();
            return db;
        }

        private const string OwnerSub = "auth0|owner42";
        private const int OtherOwnerId = 43;

        private static ControllerContext WithSub(string sub) => new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = sub == null
                    ? new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity())
                    : new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                        new[] { new System.Security.Claims.Claim("sub", sub) }, "Bearer"))
            }
        };

        // Use the app's real mapping profile — a mocked IMapper returns null and
        // the save path would NRE on it rather than exercising anything useful.
        private static IMapper BuildMapper() =>
            new MapperConfiguration(cfg => cfg.AddProfile<OverUnderPickProfile>())
                .CreateMapper();

        private OverUnderController BuildController(
            AuctionContext db,
            IAdminAuthorizationService adminAuthService = null,
            IEspnApi espnApi = null,
            string sub = OwnerSub)
        {
            var c = new OverUnderController(
                db,
                BuildMapper(),
                new Mock<ILogger<OverUnderController>>().Object,
                espnApi ?? new Mock<IEspnApi>().Object,
                adminAuthService ?? new Mock<IAdminAuthorizationService>().Object);
            c.ControllerContext = WithSub(sub);
            return c;
        }

        [Fact]
        public async Task SavePicks_ForAnotherOwner_Forbidden()
        {
            var db = BuildDb(nameof(SavePicks_ForAnotherOwner_Forbidden));
            var result = await BuildController(db).UpsertTeamWinTotals(OpenPoolId, OtherOwnerId, Picks(OpenPoolId));
            Assert.Equal(403, Assert.IsType<ObjectResult>(result).StatusCode);
            Assert.Empty(db.OverUnderPicks.ToList());
        }

        [Fact]
        public async Task SavePicks_Unauthenticated_Unauthorized()
        {
            var db = BuildDb(nameof(SavePicks_Unauthenticated_Unauthorized));
            var result = await BuildController(db, sub: null).UpsertTeamWinTotals(OpenPoolId, OwnerId, Picks(OpenPoolId));
            Assert.IsType<UnauthorizedResult>(result);
        }

        [Fact]
        public async Task SavePicks_SecondFreshSubmit_ReusesPoolUser()
        {
            var db = BuildDb(nameof(SavePicks_SecondFreshSubmit_ReusesPoolUser));
            await BuildController(db).UpsertTeamWinTotals(OpenPoolId, OwnerId, Picks(OpenPoolId));
            await BuildController(db).UpsertTeamWinTotals(OpenPoolId, OwnerId, Picks(OpenPoolId));
            Assert.Single(db.PoolUsers.Where(u => u.PoolId == OpenPoolId && u.OwnerId == OwnerId).ToList());
        }

        private static List<OverUnderPickDTO> Picks(int poolId) => new()
        {
            new OverUnderPickDTO { LineId = 1, IsOver = true, LineAdjustment = 0, PoolId = poolId },
            new OverUnderPickDTO { LineId = 2, IsOver = false, LineAdjustment = 1, PoolId = poolId },
        };

        [Fact]
        public async Task SavePicks_RejectsPool_ThatHasAlreadyStarted()
        {
            var db = BuildDb(nameof(SavePicks_RejectsPool_ThatHasAlreadyStarted));
            var controller = BuildController(db);

            var result = await controller.UpsertTeamWinTotals(ClosedPoolId, OwnerId, Picks(ClosedPoolId));

            Assert.IsType<BadRequestObjectResult>(result);
            Assert.Empty(db.OverUnderPicks.ToList());
        }

        [Fact]
        public async Task SavePicks_AcceptsPool_StillOpen()
        {
            var db = BuildDb(nameof(SavePicks_AcceptsPool_StillOpen));
            var controller = BuildController(db);

            var result = await controller.UpsertTeamWinTotals(OpenPoolId, OwnerId, Picks(OpenPoolId));

            Assert.IsType<OkObjectResult>(result);
            Assert.Equal(2, db.OverUnderPicks.Count());
        }

        [Fact]
        public async Task SavePicks_ReturnsNotFound_ForUnknownPool()
        {
            var db = BuildDb(nameof(SavePicks_ReturnsNotFound_ForUnknownPool));
            var controller = BuildController(db);

            var result = await controller.UpsertTeamWinTotals(9999, OwnerId, Picks(9999));

            Assert.IsType<NotFoundObjectResult>(result);
        }

        [Fact]
        public async Task GetAllUsersAndPicks_ReturnsNotFound_ForUnknownPool()
        {
            var db = BuildDb(nameof(GetAllUsersAndPicks_ReturnsNotFound_ForUnknownPool));
            var controller = BuildController(db);

            // Previously dereferenced a null pool and threw.
            var result = await controller.GetAllUsersAndPicksForPool(9999);

            Assert.IsType<NotFoundObjectResult>(result);
        }

        private static void AddOwner(AuctionContext db, int ownerId, string authId = null, bool premium = false)
        {
            // BuildDb seeds the caller (42) and another owner (43); don't double-add.
            if (db.Owners.Local.Any(o => o.Ownerid == ownerId)) return;
            db.Owners.Add(new OwnerEntity
            {
                Ownerid = ownerId,
                Ownername = $"owner{ownerId}",
                Displayname = $"Owner {ownerId}",
                authid = authId,
                Premium = premium,
                Avatar = "",
                istest = false,
            });
            db.SaveChanges();
        }

        private static Mock<IAdminAuthorizationService> AdminAuthMock(bool authenticated, bool authorized, OwnerEntity owner = null)
        {
            var mock = new Mock<IAdminAuthorizationService>();
            var result = !authenticated
                ? AdminAuthResult.Unauthenticated()
                : authorized
                    ? AdminAuthResult.Authorized(owner)
                    : AdminAuthResult.Unauthorized(owner);
            mock.Setup(m => m.AuthorizeAdminAsync(It.IsAny<string>())).ReturnsAsync(result);
            return mock;
        }

        [Fact]
        public async Task GetUnpaidPoolUsers_ReturnsUnauthorized_WhenNotAuthenticated()
        {
            var db = BuildDb(nameof(GetUnpaidPoolUsers_ReturnsUnauthorized_WhenNotAuthenticated));
            var controller = BuildController(db, AdminAuthMock(authenticated: false, authorized: false).Object);

            var result = await controller.GetUnpaidPoolUsers(OpenPoolId);

            Assert.IsType<UnauthorizedObjectResult>(result);
        }

        [Fact]
        public async Task GetUnpaidPoolUsers_ReturnsForbidden_WhenNotAdmin()
        {
            var db = BuildDb(nameof(GetUnpaidPoolUsers_ReturnsForbidden_WhenNotAdmin));
            var nonAdmin = new OwnerEntity { Ownerid = 1, Premium = false };
            var controller = BuildController(db, AdminAuthMock(authenticated: true, authorized: false, nonAdmin).Object);

            var result = await controller.GetUnpaidPoolUsers(OpenPoolId);

            var status = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status403Forbidden, status.StatusCode);
        }

        [Fact]
        public async Task GetUnpaidPoolUsers_ReturnsOnlyUnpaidPoolUsers_ForThatPool()
        {
            var db = BuildDb(nameof(GetUnpaidPoolUsers_ReturnsOnlyUnpaidPoolUsers_ForThatPool));
            AddOwner(db, OwnerId);
            AddOwner(db, OwnerId + 1);
            db.PoolUsers.Add(new PoolUser { Id = 1, PoolId = OpenPoolId, OwnerId = OwnerId, IsPaid = false });
            db.PoolUsers.Add(new PoolUser { Id = 2, PoolId = OpenPoolId, OwnerId = OwnerId + 1, IsPaid = true });
            db.PoolUsers.Add(new PoolUser { Id = 3, PoolId = ClosedPoolId, OwnerId = OwnerId, IsPaid = false });
            db.SaveChanges();
            var admin = new OwnerEntity { Ownerid = 99, Premium = true };
            var controller = BuildController(db, AdminAuthMock(authenticated: true, authorized: true, admin).Object);

            var result = await controller.GetUnpaidPoolUsers(OpenPoolId);

            var ok = Assert.IsType<OkObjectResult>(result);
            var unpaid = Assert.IsAssignableFrom<List<OverUnderController.PoolUserDTO>>(ok.Value);
            var single = Assert.Single(unpaid);
            Assert.Equal(1, single.Id);
        }

        [Fact]
        public async Task MarkPoolUsersAsPaid_ReturnsForbidden_WhenNotAdmin()
        {
            var db = BuildDb(nameof(MarkPoolUsersAsPaid_ReturnsForbidden_WhenNotAdmin));
            var nonAdmin = new OwnerEntity { Ownerid = 1, Premium = false };
            var controller = BuildController(db, AdminAuthMock(authenticated: true, authorized: false, nonAdmin).Object);

            var result = await controller.MarkPoolUsersAsPaid(OpenPoolId, new List<int> { 1 });

            var status = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status403Forbidden, status.StatusCode);
        }

        [Fact]
        public async Task MarkPoolUsersAsPaid_ReturnsBadRequest_WhenNoMatchingPoolUsers()
        {
            var db = BuildDb(nameof(MarkPoolUsersAsPaid_ReturnsBadRequest_WhenNoMatchingPoolUsers));
            var admin = new OwnerEntity { Ownerid = 99, Premium = true };
            var controller = BuildController(db, AdminAuthMock(authenticated: true, authorized: true, admin).Object);

            var result = await controller.MarkPoolUsersAsPaid(OpenPoolId, new List<int> { 12345 });

            Assert.IsType<BadRequestObjectResult>(result);
        }

        [Fact]
        public async Task MarkPoolUsersAsPaid_SetsIsPaid_ForMatchingPoolUsersInThatPoolOnly()
        {
            var db = BuildDb(nameof(MarkPoolUsersAsPaid_SetsIsPaid_ForMatchingPoolUsersInThatPoolOnly));
            AddOwner(db, OwnerId);
            AddOwner(db, OwnerId + 1);
            db.PoolUsers.Add(new PoolUser { Id = 1, PoolId = OpenPoolId, OwnerId = OwnerId, IsPaid = false });
            db.PoolUsers.Add(new PoolUser { Id = 2, PoolId = ClosedPoolId, OwnerId = OwnerId + 1, IsPaid = false });
            db.SaveChanges();
            var admin = new OwnerEntity { Ownerid = 99, Premium = true };
            var controller = BuildController(db, AdminAuthMock(authenticated: true, authorized: true, admin).Object);

            var result = await controller.MarkPoolUsersAsPaid(OpenPoolId, new List<int> { 1, 2 });

            Assert.IsType<OkObjectResult>(result);
            Assert.True(db.PoolUsers.Single(p => p.Id == 1).IsPaid);
            Assert.False(db.PoolUsers.Single(p => p.Id == 2).IsPaid);
        }

        private static int CurrentSeasonYear() =>
            DateTime.UtcNow.Month < 4 ? DateTime.UtcNow.Year - 1 : DateTime.UtcNow.Year;

        // ESPN core-API shape (sports.core.api.espn.com): teams only as $ref links (id 9 = GB, 28 = WSH).
        private static string EspnResponse(params (int espnTeamId, double wins, double losses, double ties)[] teams) =>
            "{\"$ref\":\"http://sports.core.api.espn.com/v2/sports/football/leagues/nfl/seasons/2026/types/2/groups/9/standings/0\",\"standings\":["
            + string.Join(",", teams.Select(t =>
                $"{{\"team\":{{\"$ref\":\"http://sports.core.api.espn.com/v2/sports/football/leagues/nfl/seasons/2026/teams/{t.espnTeamId}?lang=en&region=us\"}},"
                + "\"records\":["
                + "{\"name\":\"Home\",\"stats\":[{\"name\":\"wins\",\"value\":99.0}]},"
                + $"{{\"$ref\":\"x\",\"id\":\"0\",\"name\":\"overall\",\"type\":\"total\",\"stats\":["
                + "{\"name\":\"OTLosses\",\"value\":0.0},{\"name\":\"clinchPlayoffDate\"},"
                + $"{{\"name\":\"losses\",\"value\":{t.losses:0.0}}},"
                + $"{{\"name\":\"ties\",\"value\":{t.ties:0.0}}},"
                + $"{{\"name\":\"wins\",\"value\":{t.wins:0.0}}}]}}]}}"))
            + "]}";

        [Fact]
        public async Task UpdateNFLTeamWins_MapsEspnAbbreviationsToTricodes_AndUpdatesRealWins()
        {
            var db = BuildDb(nameof(UpdateNFLTeamWins_MapsEspnAbbreviationsToTricodes_AndUpdatesRealWins));
            var year = CurrentSeasonYear();
            var packers = new NflTeam { Id = 1, Tricode = "GBP" };
            var commanders = new NflTeam { Id = 2, Tricode = "WAS" };
            db.NflTeams.AddRange(packers, commanders);
            db.SeasonWins.Add(new SeasonWins { Id = 1, FranchiseId = 1, Year = year, RealWins = 0, GamesRemaining = 17 });
            db.SeasonWins.Add(new SeasonWins { Id = 2, FranchiseId = 2, Year = year, RealWins = 0, GamesRemaining = 17 });
            db.SaveChanges();

            var espnApi = new Mock<IEspnApi>();
            espnApi
                .Setup(a => a.GetNflStandingsByYear(year))
                .ReturnsAsync(EspnResponse((9, 10, 5, 1), (28, 3, 12, 0)));
            var controller = BuildController(db, espnApi: espnApi.Object);

            var result = await controller.UpdateNFLTeamWins();

            Assert.IsType<OkResult>(result);
            var packerWins = db.SeasonWins.Single(w => w.FranchiseId == 1);
            Assert.Equal(10, packerWins.RealWins);
            Assert.Equal(1, packerWins.GamesRemaining); // 17 - (10+5+1)
            var commandersWins = db.SeasonWins.Single(w => w.FranchiseId == 2);
            Assert.Equal(3, commandersWins.RealWins);
            Assert.Equal(2, commandersWins.GamesRemaining); // 17 - (3+12+0)
        }

        [Fact]
        public async Task UpdateNFLTeamWins_ReturnsBadRequest_WhenEspnCallFails()
        {
            var db = BuildDb(nameof(UpdateNFLTeamWins_ReturnsBadRequest_WhenEspnCallFails));
            var espnApi = new Mock<IEspnApi>();
            espnApi
                .Setup(a => a.GetNflStandingsByYear(It.IsAny<int>()))
                .ThrowsAsync(new HttpRequestException("boom"));
            var controller = BuildController(db, espnApi: espnApi.Object);

            var result = await controller.UpdateNFLTeamWins();

            Assert.IsType<BadRequestObjectResult>(result);
        }

        [Fact]
        public async Task UpdateNFLTeamWins_EmptyStandings_IsBadRequest_AndChangesNothing()
        {
            var db = BuildDb(nameof(UpdateNFLTeamWins_EmptyStandings_IsBadRequest_AndChangesNothing));
            var espnApi = new Mock<IEspnApi>();
            espnApi.Setup(a => a.GetNflStandingsByYear(It.IsAny<int>())).ReturnsAsync("{\"standings\":[]}");
            var controller = BuildController(db, espnApi: espnApi.Object);

            Assert.IsType<BadRequestObjectResult>(await controller.UpdateNFLTeamWins());
        }

        [Fact]
        public void EspnStandingsParser_UsesOverallRecord_MapsIds_SkipsUnknownTeams()
        {
            var json = EspnResponse((9, 10, 5, 1), (28, 3, 12, 0), (31, 1, 1, 0)); // 31 = unused id
            var parsed = EspnStandingsParser.Parse(json);
            Assert.Equal(2, parsed.Count);
            Assert.Equal(new EspnTeamRecord("GB", 10, 5, 1), parsed[0]);   // not the "Home" record's 99 wins
            Assert.Equal(new EspnTeamRecord("WSH", 3, 12, 0), parsed[1]);
        }

        [Fact]
        public void EspnStandingsParser_All32TeamIdsMapToKnownTricodes()
        {
            Assert.Equal(32, EspnStandingsParser.TeamIdToAbbreviation.Count);
            var json = EspnResponse(EspnStandingsParser.TeamIdToAbbreviation.Keys.Select(id => (id, 1.0, 0.0, 0.0)).ToArray());
            Assert.Equal(32, EspnStandingsParser.Parse(json).Select(r => r.Abbreviation).Distinct().Count());
        }
    }
}
