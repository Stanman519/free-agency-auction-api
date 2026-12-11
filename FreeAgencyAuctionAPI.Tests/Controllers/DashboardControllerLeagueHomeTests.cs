using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.Repos;
using FreeAgencyAuctionAPI.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.Controllers
{
    public class DashboardControllerLeagueHomeTests
    {
        private static AuctionContext NewDb(string name)
        {
            var opts = new DbContextOptionsBuilder<AuctionContext>().UseInMemoryDatabase(name).Options;
            return new AuctionContext(opts);
        }

        private static OwnerDTO BuildProfile(int leagueId, params (int franchiseId, int staleCap)[] owners)
        {
            return new OwnerDTO
            {
                OwnerId = 1,
                Leagues = owners.Select(o => new LeagueOwnerDTO
                {
                    Mflfranchiseid = o.franchiseId,
                    CapRoom = o.staleCap,
                    League = new LeagueDTO { LeagueId = leagueId }
                }).ToList()
            };
        }

        [Fact]
        public async Task GetOnLoadInfo_RefreshesCaproomFromMfl_AndPatchesProfileInMemory()
        {
            var leagueId = 13894;
            var db = NewDb(nameof(GetOnLoadInfo_RefreshesCaproomFromMfl_AndPatchesProfileInMemory));
            db.LeagueOwners.AddRange(
                new LeagueOwnerEntity { Leagueownerid = 1, Leagueid = leagueId, Mflfranchiseid = 1, Caproom = 211 },
                new LeagueOwnerEntity { Leagueownerid = 2, Leagueid = leagueId, Mflfranchiseid = 2, Caproom = 250 });
            await db.SaveChangesAsync();

            var profile = BuildProfile(leagueId, (1, 211), (2, 250));

            var ownerSvcMock = new Mock<IOwnerService>();
            ownerSvcMock.Setup(s => s.SynchronizeAuthorizedUser(It.IsAny<AuthUser>(), It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync(profile);

            var mflMock = new Mock<IMflService>();
            mflMock.Setup(m => m.GetTagAndTaxiInfos(leagueId, It.IsAny<LeagueOwnerDTO>()))
                   .ReturnsAsync(new LeagueOwnerDTO
                   {
                       TagCandidates = new List<TagCandidate>(),
                       TaxiPlayers = new List<PlayerDTO>(),
                       CutCandidates = new List<PlayerDTO>()
                   });
            mflMock.Setup(m => m.GetSalaryCapRoom(leagueId)).ReturnsAsync(new List<LeagueOwnerEntity>
            {
                new LeagueOwnerEntity { Mflfranchiseid = 1, Caproom = 132 },
                new LeagueOwnerEntity { Mflfranchiseid = 2, Caproom = 175 },
            });

            var ownerRepoMock = new Mock<IOwnerRepo>();
            List<int> capturedCapList = null;
            int capturedLeagueId = 0;
            ownerRepoMock.Setup(r => r.UpdateCapRoomForAllOwners(It.IsAny<List<int>>(), It.IsAny<int>()))
                .Callback<List<int>, int>((list, lid) => { capturedCapList = list; capturedLeagueId = lid; })
                .Returns(Task.CompletedTask);

            var controller = new DashboardController(
                Mock.Of<ILeagueService>(),
                mflMock.Object,
                ownerSvcMock.Object,
                Mock.Of<IPlayerRepo>(),
                Mock.Of<ILogger<DashboardController>>(),
                db,
                Mock.Of<IGMBot>(),
                ownerRepoMock.Object);
            controller.ControllerContext = WithSub("auth0|x");

            var result = await controller.GetOnLoadInfo(new AuthUser { Sub = "auth0|x" }, leagueId.ToString());

            Assert.IsType<OkObjectResult>(result);
            mflMock.Verify(m => m.GetSalaryCapRoom(leagueId), Times.Once);
            ownerRepoMock.Verify(r => r.UpdateCapRoomForAllOwners(It.IsAny<List<int>>(), leagueId), Times.Once);

            Assert.Equal(leagueId, capturedLeagueId);
            Assert.Equal(new[] { 132, 175 }, capturedCapList.ToArray());

            var franchise1 = profile.Leagues.First(l => l.Mflfranchiseid == 1);
            var franchise2 = profile.Leagues.First(l => l.Mflfranchiseid == 2);
            Assert.Equal(132, franchise1.CapRoom);
            Assert.Equal(175, franchise2.CapRoom);
        }

        [Fact]
        public async Task GetOnLoadInfo_NoChosenLeague_SkipsCapRefresh()
        {
            var db = NewDb(nameof(GetOnLoadInfo_NoChosenLeague_SkipsCapRefresh));
            var profile = new OwnerDTO { OwnerId = 1, Leagues = new List<LeagueOwnerDTO>() };

            var ownerSvcMock = new Mock<IOwnerService>();
            ownerSvcMock.Setup(s => s.SynchronizeAuthorizedUser(It.IsAny<AuthUser>(), It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync(profile);

            var mflMock = new Mock<IMflService>();
            var ownerRepoMock = new Mock<IOwnerRepo>();

            var controller = new DashboardController(
                Mock.Of<ILeagueService>(),
                mflMock.Object,
                ownerSvcMock.Object,
                Mock.Of<IPlayerRepo>(),
                Mock.Of<ILogger<DashboardController>>(),
                db,
                Mock.Of<IGMBot>(),
                ownerRepoMock.Object);
            controller.ControllerContext = WithSub("auth0|x");

            await controller.GetOnLoadInfo(new AuthUser { Sub = "auth0|x" }, null);

            mflMock.Verify(m => m.GetSalaryCapRoom(It.IsAny<int>()), Times.Never);
            ownerRepoMock.Verify(r => r.UpdateCapRoomForAllOwners(It.IsAny<List<int>>(), It.IsAny<int>()), Times.Never);
        }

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

        private DashboardController BareController(AuctionContext db, Mock<IOwnerService> ownerSvc) => new(
            Mock.Of<ILeagueService>(), Mock.Of<IMflService>(), ownerSvc.Object, Mock.Of<IPlayerRepo>(),
            Mock.Of<ILogger<DashboardController>>(), db, Mock.Of<IGMBot>(), Mock.Of<IOwnerRepo>());

        [Fact]
        public async Task Auth_UsesTokenSub_NotBodySub()
        {
            var db = NewDb(nameof(Auth_UsesTokenSub_NotBodySub));
            var ownerSvc = new Mock<IOwnerService>();
            AuthUser captured = null;
            ownerSvc.Setup(s => s.SynchronizeAuthorizedUser(It.IsAny<AuthUser>(), It.IsAny<string>(), It.IsAny<bool>()))
                .Callback<AuthUser, string, bool>((u, _, _) => captured = u)
                .ReturnsAsync(new OwnerDTO { OwnerId = 1, Leagues = new List<LeagueOwnerDTO>() });
            var controller = BareController(db, ownerSvc);
            controller.ControllerContext = WithSub("auth0|me");

            var result = await controller.SynchronizeAuth0ToDbOwner(new AuthUser { Sub = "auth0|victim" }, null);

            Assert.IsType<OkObjectResult>(result);
            Assert.Equal("auth0|me", captured.Sub);
        }

        [Fact]
        public async Task Auth_LinkRequired_Returns409_WithExistingProvider()
        {
            var db = NewDb(nameof(Auth_LinkRequired_Returns409_WithExistingProvider));
            var ownerSvc = new Mock<IOwnerService>();
            ownerSvc.Setup(s => s.SynchronizeAuthorizedUser(It.IsAny<AuthUser>(), It.IsAny<string>(), false))
                .ThrowsAsync(new LinkRequiredException("google-oauth2"));
            var controller = BareController(db, ownerSvc);
            controller.ControllerContext = WithSub("auth0|new");

            var result = await controller.SynchronizeAuth0ToDbOwner(new AuthUser(), null);

            var obj = Assert.IsType<ObjectResult>(result);
            Assert.Equal(409, obj.StatusCode);
            Assert.Contains("google-oauth2", System.Text.Json.JsonSerializer.Serialize(obj.Value));
        }

        [Fact]
        public async Task LinkIdentity_PassesTokenSubAndBothTokens()
        {
            var db = NewDb(nameof(LinkIdentity_PassesTokenSubAndBothTokens));
            var ownerSvc = new Mock<IOwnerService>();
            ownerSvc.Setup(s => s.LinkIdentities("auth0|me", "my-token", "other-token"))
                .ReturnsAsync(new OwnerDTO { OwnerId = 7, Leagues = new List<LeagueOwnerDTO>() });
            var controller = BareController(db, ownerSvc);
            controller.ControllerContext = WithSub("auth0|me");
            controller.ControllerContext.HttpContext.Request.Headers.Authorization = "Bearer my-token";

            var result = await controller.LinkIdentity(new DashboardController.LinkIdentityBody { OtherAccessToken = "other-token" });

            Assert.IsType<OkObjectResult>(result);
        }

        [Fact]
        public async Task Auth_NoToken_Unauthorized()
        {
            var db = NewDb(nameof(Auth_NoToken_Unauthorized));
            var ownerSvc = new Mock<IOwnerService>();
            var controller = BareController(db, ownerSvc);
            controller.ControllerContext = WithSub(null);

            Assert.IsType<UnauthorizedResult>(await controller.SynchronizeAuth0ToDbOwner(new AuthUser { Sub = "auth0|victim" }, null));
            Assert.IsType<UnauthorizedResult>(await controller.GetOnLoadInfo(new AuthUser { Sub = "auth0|victim" }, null));
            ownerSvc.Verify(s => s.SynchronizeAuthorizedUser(It.IsAny<AuthUser>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        }
    }
}
