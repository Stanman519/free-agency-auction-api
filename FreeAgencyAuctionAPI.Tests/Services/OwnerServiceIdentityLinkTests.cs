using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutoMapper;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.Repos;
using FreeAgencyAuctionAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using StreamChat.Clients;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.Services
{
    public class OwnerServiceIdentityLinkTests
    {
        private const string GoogleSub = "google-oauth2|111";
        private const string PasswordSub = "auth0|abc";
        private const string Email = "pat@gmail.com";

        private readonly Mock<IAuth0UserInfoClient> _userInfo = new();
        private readonly Mock<IGMBot> _gm = new();

        private static AuctionContext NewDb() =>
            new(new DbContextOptionsBuilder<AuctionContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private OwnerService Service(AuctionContext db)
        {
            var opts = new Mock<IOptionsSnapshot<AppConfig>>();
            opts.Setup(o => o.Value).Returns(new AppConfig());
            return new OwnerService(
                Mock.Of<IMapper>(),
                new OwnerRepo(db, Mock.Of<ILogger<OwnerRepo>>()),
                Mock.Of<IMessageClient>(),
                Mock.Of<IUserClient>(),
                Mock.Of<IMflApi>(),
                _gm.Object,
                opts.Object,
                _userInfo.Object);
        }

        private void Token(string token, string sub, string email) =>
            _userInfo.Setup(u => u.GetAsync(token)).ReturnsAsync(new Auth0UserInfo { Sub = sub, Email = email });

        private static async Task<OwnerEntity> SeedOwner(AuctionContext db, string sub, string email, bool withLeague = false, int picks = 0)
        {
            var owner = new OwnerEntity { authid = sub, Ownername = "Pat", Displayname = "Pat", PasswordHash = "", ConfidenceTitles = "[]", Avatar = "" };
            owner.Identities.Add(new OwnerIdentityEntity { AuthId = sub, Email = email, Provider = OwnerService.ProviderOf(sub) });
            if (withLeague) owner.Leagueowners.Add(new LeagueOwnerEntity { Leagueid = 13894, Mflfranchiseid = 1, Teamname = "T" });
            db.Owners.Add(owner);
            await db.SaveChangesAsync();
            for (var i = 0; i < picks; i++)
                db.NflPicks.Add(new Pick { OwnerId = owner.Ownerid, MatchupId = 1000 + i, Points = 1 });
            await db.SaveChangesAsync();
            return owner;
        }

        // ---- new login detection ----

        [Fact]
        public async Task NewLogin_EmailMatchesOtherProfile_RequiresLink_AndCreatesNothing()
        {
            var db = NewDb();
            await SeedOwner(db, GoogleSub, Email);
            Token("pw-token", PasswordSub, "Pat@Gmail.com");

            var ex = await Assert.ThrowsAsync<LinkRequiredException>(() =>
                Service(db).SynchronizeAuthorizedUser(new AuthUser { Sub = PasswordSub }, "pw-token", false));

            Assert.Equal("google-oauth2", ex.ExistingProvider);
            Assert.Equal(1, db.Owners.Count());
        }

        [Fact]
        public async Task NewLogin_CreateSeparate_MakesProfile_StoresEmail_AndAlerts()
        {
            var db = NewDb();
            await SeedOwner(db, GoogleSub, Email);
            Token("pw-token", PasswordSub, Email);

            var dto = await Service(db).SynchronizeAuthorizedUser(new AuthUser { Sub = PasswordSub }, "pw-token", true);

            Assert.Equal(2, db.Owners.Count());
            Assert.Equal(Email, db.OwnerIdentities.Single(i => i.AuthId == PasswordSub).Email);
            _gm.Verify(g => g.NotifyMflError(It.IsAny<BotMessage>()), Times.Once);
        }

        [Fact]
        public async Task NewLogin_NoMatch_CreatesProfile_WithEmail()
        {
            var db = NewDb();
            Token("pw-token", PasswordSub, Email);

            var dto = await Service(db).SynchronizeAuthorizedUser(new AuthUser { Sub = PasswordSub }, "pw-token", false);

            Assert.True(dto.OwnerId > 0);
            var identity = db.OwnerIdentities.Single(i => i.AuthId == PasswordSub);
            Assert.Equal(Email, identity.Email);
            Assert.Equal("auth0", identity.Provider);
        }

        [Fact]
        public async Task NewLogin_UserInfoForDifferentSub_IsIgnored_NoFalseLinkPrompt()
        {
            var db = NewDb();
            await SeedOwner(db, GoogleSub, Email);
            Token("pw-token", "auth0|someone-else", Email);

            var dto = await Service(db).SynchronizeAuthorizedUser(new AuthUser { Sub = PasswordSub }, "pw-token", false);
            Assert.True(dto.OwnerId > 0);
        }

        // ---- existing logins ----

        [Fact]
        public async Task ExistingLogin_BackfillsEmailOnce_AndFlagsDuplicate()
        {
            var db = NewDb();
            await SeedOwner(db, GoogleSub, Email);
            await SeedOwner(db, PasswordSub, null);   // pre-fix duplicate, email unknown
            Token("pw-token", PasswordSub, Email);
            var svc = Service(db);

            var dto = await svc.SynchronizeAuthorizedUser(new AuthUser { Sub = PasswordSub }, "pw-token", false);
            await svc.SynchronizeAuthorizedUser(new AuthUser { Sub = PasswordSub }, "pw-token", false);

            Assert.Equal("google-oauth2", dto.DuplicateLoginProvider);
            _userInfo.Verify(u => u.GetAsync("pw-token"), Times.Once);   // cached after first
        }

        [Fact]
        public async Task ExistingLogin_NoOtherProfile_NoDuplicateFlag()
        {
            var db = NewDb();
            await SeedOwner(db, GoogleSub, Email);
            var dto = await Service(db).SynchronizeAuthorizedUser(new AuthUser { Sub = GoogleSub }, "g-token", false);
            Assert.Null(dto.DuplicateLoginProvider);
            _userInfo.Verify(u => u.GetAsync(It.IsAny<string>()), Times.Never);
        }

        // ---- user-proved linking ----

        [Fact]
        public async Task Link_NewLoginToExistingProfile_AddsIdentity()
        {
            var db = NewDb();
            var google = await SeedOwner(db, GoogleSub, Email);
            Token("g-token", GoogleSub, Email);
            Token("pw-token", PasswordSub, Email);

            // Caller is the new password login (no profile yet); proves Google via popup token.
            var dto = await Service(db).LinkIdentities(PasswordSub, "pw-token", "g-token");

            Assert.Equal(google.Ownerid, dto.OwnerId);
            Assert.Equal(1, db.Owners.Count());
            Assert.Equal(google.Ownerid, db.OwnerIdentities.Single(i => i.AuthId == PasswordSub).OwnerId);
        }

        [Fact]
        public async Task Link_TwoExistingProfiles_MergesIntoOneWithLeagues()
        {
            var db = NewDb();
            var withLeague = await SeedOwner(db, PasswordSub, Email, withLeague: true);
            var confidenceOnly = await SeedOwner(db, GoogleSub, Email, picks: 6);
            Token("g-token", GoogleSub, Email);
            Token("pw-token", PasswordSub, Email);

            var dto = await Service(db).LinkIdentities(GoogleSub, "g-token", "pw-token");

            Assert.Equal(withLeague.Ownerid, dto.OwnerId);
            Assert.All(db.OwnerIdentities.ToList(), i => Assert.Equal(withLeague.Ownerid, i.OwnerId));
            Assert.All(db.NflPicks.ToList(), p => Assert.Equal(withLeague.Ownerid, p.OwnerId));
            Assert.Null(dto.DuplicateLoginProvider);
        }

        [Fact]
        public async Task Link_InvalidOtherToken_Rejected()
        {
            var db = NewDb();
            await SeedOwner(db, GoogleSub, Email);
            _userInfo.Setup(u => u.GetAsync("forged")).ReturnsAsync((Auth0UserInfo)null);
            await Assert.ThrowsAsync<ArgumentException>(() => Service(db).LinkIdentities(GoogleSub, "g-token", "forged"));
        }

        [Fact]
        public async Task Link_SameLogin_Rejected()
        {
            var db = NewDb();
            await SeedOwner(db, GoogleSub, Email);
            Token("g-token-2", GoogleSub, Email);
            await Assert.ThrowsAsync<ArgumentException>(() => Service(db).LinkIdentities(GoogleSub, "g-token", "g-token-2"));
        }
    }
}
