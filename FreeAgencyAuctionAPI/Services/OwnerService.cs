using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutoMapper;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.Repos;
using Microsoft.AspNetCore.Routing.Template;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StreamChat.Clients;
using StreamChat.Models;

namespace FreeAgencyAuctionAPI.Services
{
    public interface IOwnerService
    {
        public Task UpdateCapSpaceForOwners(List<int> capSpace, int leagueId);
        // accessToken: the caller's bearer token (used to read the trusted email from Auth0 /userinfo).
        // createSeparate: the user chose "this isn't me" on the link prompt.
        // Throws LinkRequiredException when a NEW login's email matches another profile.
        Task<OwnerDTO> SynchronizeAuthorizedUser(AuthUser user, string accessToken, bool createSeparate);
        // Links two Auth0 logins the caller has proven they control (merging profiles if both exist).
        Task<OwnerDTO> LinkIdentities(string callerSub, string callerAccessToken, string otherAccessToken);
        Task<OwnerDTO> GetOwnerDTOByAuthUserSub(string userSub);
        public Task<List<OpposingFranchiseDTO>> GetAllOwners(int leaugeId);
        public Task<OwnerDTO> Login(OwnerDTO owner);
        Task<OwnerDTO> CookieLogin(string login);
        Task<OwnerDTO> Register(OwnerDTO newUser);
        Task CreateTestLeague();

        //Task SendWinningMessageToChat(string name, int salary, int years, string ownername);
    }
    public class OwnerService : IOwnerService
    {
        private readonly IMapper _mapper;
        private readonly IOwnerRepo _repo;
        private readonly IMessageClient _messageClient;
        private readonly IUserClient _userClient;
        private readonly IMflApi _mfl;
        private readonly IGMBot _gm;
        private readonly IOptionsSnapshot<AppConfig> _options;
        private readonly IAuth0UserInfoClient _userInfo;

        public OwnerService(IMapper mapper, IOwnerRepo repo, IMessageClient messageClient, IUserClient userClient, IMflApi mfl, IGMBot gm, IOptionsSnapshot<AppConfig> options, IAuth0UserInfoClient userInfo)
        {
            _userInfo = userInfo;
            _mapper = mapper;
            _repo = repo;
            _messageClient = messageClient;
            _userClient = userClient;
            _mfl = mfl;
            _gm = gm;
            _options = options;
        }

        private string GetApiKey(int leagueId) =>
            _options.Value.Mfl?.MflApiKey?.FirstOrDefault(k => k.id == leagueId)?.key ?? string.Empty;
        public async Task UpdateCapSpaceForOwners(List<int> capSpace, int leagueId)
        {
            await _repo.UpdateCapRoomForAllOwners(capSpace, leagueId);

        }


        public async Task<List<OpposingFranchiseDTO>> GetAllOwners(int leagueId)
        {
            var ret = await _repo.GetAllOwners(leagueId);

            var owners = ret.Select(_ => new OpposingFranchiseDTO
            {
                CapRoom = _.Caproom ?? 0,
                YearsLeft = _.Yearsleft ?? 0,
                Mflfranchiseid = _.Mflfranchiseid,
                Leagueownerid = _.Leagueownerid,
                TeamName = _.Teamname,
                OwnerName = _.Owner.Displayname,
                Avatar = _.Owner.Avatar
            }).ToList();
            // owners.ForEach(o =>
            // {
            //     o.TipsUsed = allTips.FirstOrDefault(t => t.Key == o.OwnerId)?.Select(t => t).ToList();
            // });
            return owners;
        }

        public async Task<OwnerDTO> GetOwnerDTOByAuthUserSub(string userSub)
        {
            var dto = await _repo.GetOwnerByAuthId(userSub);
            dto.StreamToken = await GetStreamToken(dto);
            return dto;
        }


        public static string ProviderOf(string sub) =>
            string.IsNullOrEmpty(sub) || !sub.Contains('|') ? sub : sub.Substring(0, sub.IndexOf('|'));

        // Trusted email for this login: cached on owneridentity, else fetched once from Auth0 /userinfo.
        private async Task<string> GetTrustedEmail(string sub, string accessToken, bool cacheOnIdentity)
        {
            if (cacheOnIdentity)
            {
                var cached = await _repo.GetIdentityEmail(sub);
                if (cached != null) return cached;
            }
            var info = await _userInfo.GetAsync(accessToken);
            if (info == null || info.Sub != sub) return null;   // lookup failed: don't cache, retry next login
            var email = (info.Email ?? "").Trim().ToLowerInvariant();
            if (cacheOnIdentity) await _repo.SetIdentityContact(sub, email, ProviderOf(sub));
            return email;
        }

        public async Task<OwnerDTO> SynchronizeAuthorizedUser(AuthUser user, string accessToken, bool createSeparate)
        {
            // Fast path: authid already linked
            var dto = await _repo.GetOwnerByAuthId(user.Sub);
            if (dto != null && dto.OwnerId > 0)
            {
                var knownEmail = await GetTrustedEmail(user.Sub, accessToken, cacheOnIdentity: true);
                if (!string.IsNullOrEmpty(knownEmail))
                    dto.DuplicateLoginProvider = (await _repo.FindOtherOwnerByEmail(knownEmail, dto.OwnerId))?.Provider;
                dto.StreamToken = await GetStreamToken(dto);
                return dto;
            }

            var email = await GetTrustedEmail(user.Sub, accessToken, cacheOnIdentity: false);

            // First Auth0 login for this user — try to match against existing owner rows
            // by walking MFL franchises across all leagues and matching on email/username/name.
            var matchingFranchises = new List<FranchisePlusAssets>();
            var leagueIds = await _repo.GetAllRealLeagueIds();
            foreach (var leagueId in leagueIds)
            {
                try
                {
                    var root = await _mfl.GetBigLeagueObject(leagueId, Utils.CurrentYear, GetApiKey(leagueId));
                    var franchises = root?.league?.franchises?.franchise;
                    if (franchises == null) continue;
                    var foundFranchise = franchises.FirstOrDefault(franchise =>
                        (!string.IsNullOrEmpty(franchise.email) && franchise.email.Equals(user.Email, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(franchise.username) && (
                            franchise.username.Equals(user.Nickname, StringComparison.OrdinalIgnoreCase) ||
                            franchise.username.Equals(user.PreferredUsername, StringComparison.OrdinalIgnoreCase))) ||
                        (!string.IsNullOrEmpty(franchise.owner_name) && franchise.owner_name.Equals(user.Name, StringComparison.OrdinalIgnoreCase))
                    );
                    if (foundFranchise != null)
                    {
                        foundFranchise.leagueId = leagueId;
                        matchingFranchises.Add(foundFranchise);
                    }
                }
                catch
                {
                    // MFL API hiccup — don't block login on one league
                }
            }

            // Try linking to the existing owner row those franchises point at
            if (matchingFranchises.Count > 0)
            {
                dto = await _repo.LinkExistingOwnerByMflFranchises(user, matchingFranchises);
            }

            // No existing owner found → before creating one, check whether this email already
            // belongs to another profile. If so, ask the user to prove it (link) instead of
            // silently creating a duplicate.
            if (dto == null || dto.OwnerId < 1)
            {
                var existing = string.IsNullOrEmpty(email) ? null : await _repo.FindOtherOwnerByEmail(email, null);
                if (existing != null && !createSeparate)
                    throw new LinkRequiredException(existing.Provider);

                dto = await _repo.AddOwnerAndRelatedLeagues(user, matchingFranchises);

                if (existing != null)
                {
                    try
                    {
                        await _gm.NotifyMflError(new BotMessage(
                            $"New profile {dto.OwnerId} created despite email match with owner {existing.OwnerId} (user chose 'not me'). Review for a possible dup.",
                            string.Empty));
                    }
                    catch { /* alert is best-effort */ }
                }
            }

            if (email != null) await _repo.SetIdentityContact(user.Sub, email, ProviderOf(user.Sub));
            dto.StreamToken = await GetStreamToken(dto);
            return dto;
        }

        public async Task<OwnerDTO> LinkIdentities(string callerSub, string callerAccessToken, string otherAccessToken)
        {
            // The caller's sub comes from their validated JWT. The other token is proven by Auth0
            // itself: /userinfo only answers for a live token, and tells us whose it is.
            var other = await _userInfo.GetAsync(otherAccessToken);
            if (other == null) throw new ArgumentException("Couldn't verify the other login. Try again.");
            if (other.Sub == callerSub) throw new ArgumentException("Those are the same login.");

            var callerOwner = await _repo.GetOwnerIdBySub(callerSub);
            var otherOwner = await _repo.GetOwnerIdBySub(other.Sub);
            var otherEmail = (other.Email ?? "").Trim().ToLowerInvariant();

            if (callerOwner == null && otherOwner == null)
                throw new ArgumentException("Neither login has a profile yet.");

            if (callerOwner == null)
            {
                var callerEmail = await GetTrustedEmail(callerSub, callerAccessToken, cacheOnIdentity: false);
                await _repo.AddIdentity(otherOwner!.Value, callerSub, callerEmail, ProviderOf(callerSub));
            }
            else if (otherOwner == null)
            {
                await _repo.AddIdentity(callerOwner.Value, other.Sub, otherEmail, ProviderOf(other.Sub));
            }
            else if (callerOwner != otherOwner)
            {
                var a = await _repo.GetOwnerFootprint(callerOwner.Value);
                var b = await _repo.GetOwnerFootprint(otherOwner.Value);
                // Keep the profile with league teams, then more picks, then the older one.
                var keepCaller = a.Leagues != b.Leagues ? a.Leagues > b.Leagues
                    : a.Picks != b.Picks ? a.Picks > b.Picks
                    : callerOwner.Value < otherOwner.Value;
                var keep = keepCaller ? callerOwner.Value : otherOwner.Value;
                var drop = keepCaller ? otherOwner.Value : callerOwner.Value;
                await _repo.MergeOwners(keep, drop);
                try
                {
                    await _gm.NotifyMflError(new BotMessage($"Self-service link: merged owner {drop} into {keep}.", string.Empty));
                }
                catch { /* best-effort */ }
            }

            await _repo.SetIdentityContact(other.Sub, otherEmail, ProviderOf(other.Sub));
            return await SynchronizeAuthorizedUser(new AuthUser { Sub = callerSub }, callerAccessToken, createSeparate: false);
        }




        public async Task<OwnerDTO> Login(OwnerDTO owner)
        {
            var plaintextBytes= System.Text.Encoding.UTF8.GetBytes(owner.Password);
            owner.Password = Convert.ToBase64String(plaintextBytes);

           
            var dbOwner =  await _repo.Login(owner);
            dbOwner.StreamToken = _userClient.CreateToken(dbOwner.Ownername);
            return dbOwner;
        }

        //saving to db doesn't work?
        public async Task<string> GetStreamToken(OwnerDTO owner)
        {

            try
            {
                return _userClient.CreateToken($"{owner.OwnerId}");
            }
            catch (Exception e)
            {
                await _gm.NotifyMflError(new BotMessage($"stream error: {e.Message}", string.Empty));
            }
            return "";
            //await _repo.UpdateOwnerStreamToken(owner, token);
/*            owner.StreamToken = token;
            return owner;*/
        }



        public async Task<OwnerDTO> CookieLogin(string login)
        {
            Console.WriteLine(login);
            var ownerArr = login.Split(",");
            var loginAttempt = new OwnerDTO
            {
                Ownername = ownerArr[0],
                Password = ownerArr[1]
            };
            var dbOwner =  await _repo.Login(loginAttempt);
            if (dbOwner != null) dbOwner.StreamToken = _userClient.CreateToken(dbOwner.Ownername);

            return dbOwner;
        }

        public async Task<OwnerDTO> Register(OwnerDTO newUser)
        {
            var plaintextBytes= System.Text.Encoding.UTF8.GetBytes(newUser.Password);
            newUser.Password = System.Convert.ToBase64String(plaintextBytes);
            
            var entity = _mapper.Map<OwnerDTO, OwnerEntity>(newUser);
            entity.Premium = false;
            var dbOwner = _mapper.Map<OwnerEntity, OwnerDTO>(await _repo.Register(entity));

            dbOwner.StreamToken = _userClient.CreateToken(dbOwner.Ownername);
            return dbOwner;
        }

        public async Task CreateTestLeague()
        {
            await _repo.MakeTestLeague();
        }
        //TODO: THESE GM MESSAGES NEED TO BE LEAGUE SPECIFIC!
        //This should bee somewheere else but the client needs to be wired up in startup and I'm doing this during the auction
        /*        public async Task SendWinningMessageToChat(string name, int salary, int years, string ownername)
                { 
                    await _messageClient.SendMessageAsync("messaging","chat", "cap",$"{ownername} acquired {name} at ${salary}, {years} years.");
                }*/
    }
}

namespace FreeAgencyAuctionAPI.Services
{
    /// <summary>A new login's email matches an existing profile; the user must link or opt out.</summary>
    public class LinkRequiredException : Exception
    {
        public string ExistingProvider { get; }
        public LinkRequiredException(string existingProvider) : base("LINK_REQUIRED")
        {
            ExistingProvider = existingProvider;
        }
    }
}
