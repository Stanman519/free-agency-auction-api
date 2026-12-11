using Bogus.DataSets;
using FreeAgencyAuctionAPI.Filters;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.Repos;
using FreeAgencyAuctionAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using RestEase;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace FreeAgencyAuctionAPI
{
    [Authorize]
    [ApiController]
    [Route("dashboard")]
    public class DashboardController : ControllerBase
    {
        private readonly IOwnerService _oService;
        private readonly ILogger<DashboardController> _logger;
        private AuctionContext _db;
        private readonly IGMBot _gm;
        private ILeagueService _leagueService;
        private readonly IMflService _mfl;
        private readonly IPlayerRepo _pRepo;
        private readonly IOwnerRepo _oRepo;


        public DashboardController(ILeagueService leagueService, IMflService mfl, IOwnerService ownerServiceLayer, IPlayerRepo prepo, ILogger<DashboardController> logger, AuctionContext db, IGMBot gm, IOwnerRepo oRepo)
        {
            _leagueService = leagueService;
            _mfl = mfl;
            _pRepo = prepo;
            _oService = ownerServiceLayer;
            _logger = logger;
            _db = db;
            _gm = gm;
            _oRepo = oRepo;
        }

        [HttpGet("test-stuff")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> AddNflTeams()
        {


            return Ok(new
            {
                matchups = await _db.NflTeamMatchups.ToListAsync(),
                teams = await _db.NflTeams.ToListAsync(),
                picks = await _db.NflPicks.ToListAsync()

            });

        }

        /*        [HttpPost("add-nfl-teams")]
                [Produces("application/json")]
                [ProducesResponseType(StatusCodes.Status200OK)]
                [ProducesResponseType(StatusCodes.Status400BadRequest)]
                public async Task<IActionResult> AddNflTeams([Body] List<NflTeam> teams)
                {
                    await _db.NflTeams.AddRangeAsync(teams);
                    await _db.SaveChangesAsync();
                    return Ok();

                }*/

        /*        [HttpPost("games-home")] 
                public Task<IActionResult> GetGamesMenu([Body] AuthUser user)
                {
                    if (string.IsNullOrEmpty(user.Sub)) return new BadRequestResult();
                }*/




        // The Auth0 user id must come from the validated JWT, not the request body —
        // otherwise any logged-in caller could post someone else's sub and get their profile.
        private bool BindSubFromToken(AuthUser user)
        {
            var sub = User.GetAuth0Sub();
            if (sub == null || user == null) return false;
            if (!string.IsNullOrEmpty(user.Sub) && user.Sub != sub)
                _logger.LogWarning("Body sub {BodySub} does not match token sub {Sub}; using token sub", user.Sub, sub);
            user.Sub = sub;
            return true;
        }

        // THESE ARE THE NEW CALLS TO SPLIT INTO
        [HttpPost("auth")]
        public async Task<IActionResult> SynchronizeAuth0ToDbOwner([Body] AuthUser user, [Query] string leagueId, [FromQuery] bool createSeparate = false)
        {
            if (!BindSubFromToken(user)) return Unauthorized();
            var hasLogin = !string.IsNullOrEmpty(user.Sub);
            if (!hasLogin) return new BadRequestResult();
            try
            {
                return Ok(await _oService.SynchronizeAuthorizedUser(user, BearerToken(), createSeparate));
            }
            catch (LinkRequiredException e)
            {
                return LinkRequired(e);
            }
        }

        public class LinkIdentityBody
        {
            public string OtherAccessToken { get; set; }
        }

        // Caller proves control of BOTH logins: their own via this request's JWT, the other via a
        // second access token obtained from a fresh login (popup). Then the profiles are linked/merged.
        [HttpPost("link-identity")]
        public async Task<IActionResult> LinkIdentity([FromBody] LinkIdentityBody body)
        {
            var sub = User.GetAuth0Sub();
            if (sub == null) return Unauthorized();
            if (string.IsNullOrWhiteSpace(body?.OtherAccessToken)) return BadRequest(new ErrorResponse("Missing other login."));
            try
            {
                return Ok(await _oService.LinkIdentities(sub, BearerToken(), body.OtherAccessToken));
            }
            catch (ArgumentException e)
            {
                return BadRequest(new ErrorResponse(e.Message));
            }
        }

        private string BearerToken()
        {
            var header = Request?.Headers?.Authorization.ToString() ?? "";
            return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header.Substring(7).Trim() : null;
        }

        private IActionResult LinkRequired(LinkRequiredException e) =>
            StatusCode(StatusCodes.Status409Conflict, new
            {
                code = "LINK_REQUIRED",
                existingProvider = e.ExistingProvider,
                friendlyMessage = "You already have a profile under another login."
            });

        //get tag candidates
        [HttpGet("league/{leagueId}/owners/{leagueOwnerId}/mfl/{mflFranchiseId}/tag-candidates")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetFranchiseTagCandidates([Path] int leagueId, [Path] int leagueOwnerId, [Path] int mflFranchiseId)
        {
            var tags = await _mfl.GetFranchiseTagCandidates(leagueId, leagueOwnerId, mflFranchiseId);
            return Ok(tags);
        }

        //get taxi players
        [HttpGet("league/{leagueId}/owners/{leagueOwnerId}/mfl/{mflFranchiseId}/taxi-squad")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetTaxiSqauadPlayers([Path] int leagueId, [Path] int leagueOwnerId, [Path] int mflFranchiseId)
        {
            var taxi = await _mfl.GetTaxiSquadPlayers(leagueId, leagueOwnerId, mflFranchiseId);
            return Ok(taxi);
        }

        // get cut candidates
        [HttpGet("league/{leagueId}/owners/{leagueOwnerId}/mfl/{mflFranchiseId}/buyout-candidates")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetBuyoutCandidates([Path] int leagueId, [Path] int leagueOwnerId, [Path] int mflFranchiseId)
        {
            var candidates = await _mfl.GetBuyoutCandidates(leagueId, leagueOwnerId, mflFranchiseId);
            return Ok(candidates);
        }
        // get waiver extension candidates
        [HttpGet("league/{leagueId}/owners/{leagueOwnerId}/mfl/{mflFranchiseId}/waiver-extensions")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetWaiverExtensionCandidates([Path] int leagueId, [Path] int leagueOwnerId, [Path] int mflFranchiseId)
        {
            var alreadyUsedExtension = await _db.WaiverExtensions.FirstOrDefaultAsync(w => w.Year == DateTime.UtcNow.Year && leagueId == w.LeagueId && leagueOwnerId == w.LeagueOwnerId);
            if (alreadyUsedExtension != null) return Ok(new List<PlayerDTO>());
            var candidates = await _mfl.GetWaiverExtensionCandidates(leagueId, leagueOwnerId, mflFranchiseId);
            return Ok(candidates);
        }

        // get 5th year option candidates
        [HttpGet("league/{leagueId}/owners/{leagueOwnerId}/mfl/{mflFranchiseId}/fifth-year-option-candidates")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetFifthYearOptionCandidates([Path] int leagueId, [Path] int leagueOwnerId, [Path] int mflFranchiseId)
        {
            var candidates = await _mfl.GetFifthYearOptionCandidates(leagueId, leagueOwnerId, mflFranchiseId);
            return Ok(candidates);
        }

        // League-wide (not per-franchise) 5th-year-option projections — used by the
        // dead-cap-tracker GroupMe bot's #options command. Cross-service, unauthenticated
        // read-only call, same pattern as /free-agency/bid and /free-agency/leagues/{id}/headlines.
        [AllowAnonymous]
        [HttpGet("leagues/{leagueId}/fifth-year-option-projections")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<IActionResult> GetFifthYearOptionProjections([Path] int leagueId)
        {
            var rosters = await _mfl.GetMflRosters(leagueId);
            var projections = await _mfl.GetProjectedFifthYearOptionSalaries(leagueId, rosters);
            var result = projections.Select(p => new { MflPlayerId = int.Parse(p.Key), ProjectedSalary = p.Value }).ToList();
            return Ok(result);
        }

        // get league transactions and team dead caps
        [HttpGet("leagues/{leagueId}/league-caps")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetLeagueTransactionsAndCaps([Path] int leagueId)
        {
            var deadCapTask = _leagueService.GetDeadCapData(leagueId);
            var capRoomTask = _mfl.GetSalaryCapRoom(leagueId);
            await Task.WhenAll(deadCapTask, capRoomTask);
            var deadCapData = deadCapTask.Result;
            var capRoomList = capRoomTask.Result;
            foreach (var team in deadCapData.TeamDeadCapData)
                team.CapRoom = capRoomList.FirstOrDefault(o => o.Mflfranchiseid == team.FranchiseId)?.Caproom ?? 0;
            return Ok(deadCapData);
        }

        [HttpGet("leagues/{leagueId}/recent-moves")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<IActionResult> GetRecentMoves([Path] int leagueId)
        {
            var moves = await _mfl.GetRecentMoves(leagueId);
            return Ok(moves);
        }

        [HttpGet("leagues/{leagueId}/trade-bait")]
        [AllowAnonymous]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<IActionResult> GetTradeBait([Path] int leagueId)
        {
            var tradeBait = await _mfl.GetTradeBaitForLeague(leagueId);
            return Ok(tradeBait);
        }



        // if multi leagues ever becomes a thing, need a get leagues endpoint. but not necessary rn



        [HttpPost("league-home")] //NEED TO CHANGE NAME ON CLIENT
        public async Task<IActionResult> GetOnLoadInfo([Body] AuthUser user, [Query] string leagueId)
        {
            // this is fucking disgusting. separate into multiple calls.
            var dashboard = new LeagueDashboardDTO();
            OwnerDTO profile = null;
            int? chosenLeagueId = null;
            if (!BindSubFromToken(user)) return Unauthorized();
            var hasLogin = !string.IsNullOrEmpty(user.Sub);
            var safeLeagueId = 0;
            var queryLeague = false;
            if (!string.IsNullOrEmpty(leagueId))
            {
                queryLeague = true;
                int.TryParse(leagueId, out safeLeagueId);
            }
            if (!hasLogin) return new BadRequestResult();

            try
            {
                profile = await _oService.SynchronizeAuthorizedUser(user, BearerToken(), false);
            }
            catch (LinkRequiredException e)
            {
                return LinkRequired(e);
            }
            dashboard.Profile = profile;

            if (profile.Leagues.Any())
            {

            }
            var chosenLeague = (queryLeague && safeLeagueId != 0 && profile.Leagues.Any(l => l.League.LeagueId == safeLeagueId)) ?
                                    profile.Leagues.FirstOrDefault(l => l.League.LeagueId == safeLeagueId) :
                                    profile.Leagues.FirstOrDefault();

            chosenLeagueId = chosenLeague?.League?.LeagueId ?? null;
            if (profile != null && chosenLeagueId != null)
            {
                var offseasonTask = _mfl.GetTagAndTaxiInfos((int)chosenLeagueId, chosenLeague);
                var capSpaceTask = _mfl.GetSalaryCapRoom((int)chosenLeagueId);
                await Task.WhenAll(offseasonTask, capSpaceTask);

                var ownerOffseasonData = offseasonTask.Result;
                chosenLeague.TagCandidates = ownerOffseasonData.TagCandidates;
                chosenLeague.TaxiPlayers = ownerOffseasonData.TaxiPlayers;
                chosenLeague.CutCandidates = ownerOffseasonData.CutCandidates;

                // refresh stale LeagueOwners.Caproom — see WinProcessor / 5YO endpoint pattern.
                // Why: dashboard reads capRoom from DB; offseason actions (tags, extensions, salary
                // adjustments) don't persist a recompute, so values drift between auctions.
                var capSpace = capSpaceTask.Result;
                var capList = capSpace.OrderBy(c => c.Mflfranchiseid).Select(c => c.Caproom ?? 0).ToList();
                await _oRepo.UpdateCapRoomForAllOwners(capList, (int)chosenLeagueId);

                // profile was loaded AsNoTracking before the save — patch in-memory so this
                // response carries fresh values rather than the stale read.
                foreach (var lo in profile.Leagues.Where(l => l.League.LeagueId == chosenLeagueId))
                {
                    var fresh = capSpace.FirstOrDefault(c => c.Mflfranchiseid == lo.Mflfranchiseid);
                    if (fresh != null) lo.CapRoom = fresh.Caproom ?? 0;
                }
            }

            try
            {
                if (chosenLeagueId != null)
                {
                    dashboard.Leagues = profile.Leagues.Select(l => l.League).ToList();
                }
                return Ok(dashboard);
            }
            catch (Exception e)
            {
                return BadRequest();
            }

        }
        [HttpPost("waiver-extension")]
        public async Task<IActionResult> SubmitWaiverExtension([FromBody] FranchiseTagRequestBody body)
        {
            var alreadyExtended = await _db.WaiverExtensions
                .AnyAsync(w => w.LeagueOwnerId == body.leagueOwnerId && w.PlayerId == body.mflPlayerId && w.Year == DateTime.UtcNow.Year);
            if (alreadyExtended)
                return Conflict(new ErrorResponse("This player has already been extended this year."));

            var playerEntity = await _pRepo.GetPlayerById(body.mflPlayerId);
            var playerName = playerEntity?.Fullname ?? body.mflPlayerId.ToString();
            var waiver = new WaiverExtension
            {
                LeagueId = body.leagueId,
                LeagueOwnerId = body.leagueOwnerId,
                Year = DateTime.UtcNow.Year,
                PlayerId = body.mflPlayerId
            };
            await _pRepo.AddWaiverExtensionForTeam(waiver);
            var existingTags = await _mfl.GetPlayerContractStatusFromMfl(body.leagueId, body.mflPlayerId);
            var combinedTags = MflService.AddTag(existingTags, "WVR-EXT");
            await _mfl.AddPlayerToTeam(body.leagueId, body.mflPlayerId, body.mflFranchiseId, playerName);
            await _mfl.GiveNewContractToPlayer(body.leagueId, body.mflPlayerId, body.tagSalary, false, playerName, contractStatus: combinedTags);
            return NoContent();
        }

        [HttpPost("fifth-year-option")]
        public async Task<IActionResult> SignFifthYearOption([FromBody] FifthYearOptionRequestBody body)
        {
            var candidates = await _mfl.GetFifthYearOptionCandidates(body.leagueId, body.leagueOwnerId, body.mflFranchiseId);
            var match = candidates.FirstOrDefault(c => c.Player.MflId == body.mflPlayerId);
            if (match == null)
            {
                var botId = Utils.leagueBotDict.TryGetValue(body.leagueId, out var x) ? x : string.Empty;
                await _gm.NotifyMflError(new BotMessage($"5th yr option rejected — player {body.mflPlayerId} not eligible for franchise {body.mflFranchiseId} in league {body.leagueId}", botId));
                return BadRequest(new { friendlyMessage = "Player is no longer eligible for a 5th year option." });
            }

            var player = await _mfl.GetMflPlayerById(body.leagueId, body.mflPlayerId);
            var fullName = $"{player.first_name} {player.last_name}";
            await _mfl.AddPlayerToTeam(body.leagueId, body.mflPlayerId, body.mflFranchiseId, fullName);
            try
            {
                // The expiring rookie-scale tag (R1-2022, etc.) is superseded by the option
                // year — replace it rather than stack alongside a now-inaccurate rookie tag.
                var existingTags = await _mfl.GetPlayerContractStatusFromMfl(body.leagueId, body.mflPlayerId);
                var combinedTags = MflService.ReplaceTagsWithPrefix(existingTags, "R", "5YO");
                await _mfl.GiveNewContractToPlayer(body.leagueId, body.mflPlayerId, match.OptionSalary, 1,
                    $"{fullName} signed to a 5th year option: 1 yr, ${match.OptionSalary}", contractStatus: combinedTags);
            }
            catch (Exception e)
            {
                // GiveNewContractToPlayer already logged + posted to the GroupMe error bot before rethrowing.
                _logger.LogError(e, "5th year option MFL write failed for league {leagueId} player {mflPlayerId}", body.leagueId, body.mflPlayerId);
                return BadRequest(new ErrorResponse(e.Message));
            }

            var capSpace = await _mfl.GetSalaryCapRoom(body.leagueId);
            var capList = capSpace.OrderBy(c => c.Mflfranchiseid).Select(c => c.Caproom ?? 0).ToList();
            await _oRepo.UpdateCapRoomForAllOwners(capList, body.leagueId);

            return NoContent();
        }

        [HttpGet("leagues/{leagueId}/years/{year}/playerIds/{playerIds}")]
        public async Task<IActionResult> GetDetailsForPlayerIds([FromRoute] int leagueId, [FromRoute] int year, [FromRoute] string playerIds)
        {
            var players = await _mfl.GetMflPlayersByIds(leagueId, year, playerIds);

            return Ok(players);
        }

        [HttpGet("leagues/{leagueId}/years/{year}/franchises/{franchiseId}/full-mfl-league")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetBigLeagueObject([FromRoute] int leagueId, [FromRoute] int year, [FromRoute] int franchiseId)
        {
            return Ok(await _mfl.GetMflLeagueRootAndAssets(leagueId, year, franchiseId));
        }

        [HttpPost("tag-player")]
        public async Task<IActionResult> FranchiseTagPlayer([FromBody] FranchiseTagRequestBody body)
        {
            var player = await _mfl.GetMflPlayerById(body.leagueId, body.mflPlayerId);
            var tag = new FranchiseTagPlayer
            {
                Mflleagueid = body.leagueId,
                Leagueownerid = body.leagueOwnerId,
                Year = DateTime.UtcNow.Year,
                Tagprice = body.tagSalary,
                Position = player.position,
                Originalsalary = 0,
                Fullname = $"{player.first_name} {player.last_name}",
                Mflplayerid = body.mflPlayerId
            };
            await _pRepo.AddFranchiseTagForTeam(tag);
            var tagCount = _pRepo.GetAllTagsForLeague(body.leagueId).Count(t => t.Mflplayerid == body.mflPlayerId);
            // A prior tag (TAG-1) is superseded by this one (TAG-2) — replace, don't stack —
            // but any unrelated tag the player carries (e.g. a rookie tag, unlikely but possible) stays.
            var existingTags = await _mfl.GetPlayerContractStatusFromMfl(body.leagueId, body.mflPlayerId);
            var combinedTags = MflService.ReplaceTagsWithPrefix(existingTags, "TAG-", $"TAG-{tagCount}");
            await _mfl.AddPlayerToTeam(body.leagueId, body.mflPlayerId, body.mflFranchiseId);
            await _mfl.GiveNewContractToPlayer(body.leagueId, body.mflPlayerId, body.tagSalary, true, $"{player.first_name} {player.last_name}", contractStatus: combinedTags);
            return NoContent();
        }
        [HttpPost("taxi-cut")]
        public async Task<IActionResult> CutTaxiPlayer([FromBody] CutRequestBody body)
        {
            await _mfl.FreeDropTaxiPlayer(body);
            return NoContent();

        }
        [HttpPost("buyout")]
        public async Task<IActionResult> BuyoutPlayer([FromBody] CutRequestBody body)
        {
            await _mfl.BuyoutPlayer(body);
            return NoContent();

        }

        [HttpGet("league/{leagueId}/trades/{tradeId}/{leagueOwnerId}/mfl/{mflFranchiseId}/reject-trade/comments/{comments}")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> RejectPendingTrade([Path] int leagueId, [Path] int tradeId, [Path] int leagueOwnerId, [Path] int mflFranchiseId, [Path] string comments)
        {
            var year = DateTime.UtcNow.Year;
            var response = "reject";
            await _mfl.ResponseToMflTrade(year, leagueId, tradeId, response, comments, mflFranchiseId.ToString("D4"));
            return Ok();
        }

        [HttpGet("league/{leagueId}/trades/{tradeId}/{leagueOwnerId}/mfl/{mflFranchiseId}/revoke-trade/comments/{comments}")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> Revoke([Path] int leagueId, [Path] int tradeId, [Path] int leagueOwnerId, [Path] int mflFranchiseId, [Path] string comments)
        {
            var year = DateTime.UtcNow.Year;
            var response = "revoke";
            await _mfl.ResponseToMflTrade(year, leagueId, tradeId, response, comments, mflFranchiseId.ToString("D4"));
            return Ok();
        }
        [HttpGet("league/{leagueId}/trades/{tradeId}/{leagueOwnerId}/mfl/{mflFranchiseId}/accept-trade")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> Accept([Path] int leagueId, [Path] int tradeId, [Path] int leagueOwnerId, [Path] int mflFranchiseId)
        {
            var year = DateTime.UtcNow.Year;
            var response = "accept";
            await _mfl.ResponseToMflTrade(year, leagueId, tradeId, response, string.Empty, mflFranchiseId.ToString("D4"));
            return Ok();
        }

        [HttpGet("league/{leagueId}/owners/{leagueOwnerId}/mfl/{mflFranchiseId}/pending-trades")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetMyPendingTrades([Path] int leagueId, [Path] int leagueOwnerId, [Path] int mflFranchiseId)
        {
            var taxi = await _mfl.GetMyPendingTrades(leagueId, mflFranchiseId);
            return Ok(taxi);
        }
        [HttpPost("propose-trade")]
        public async Task<IActionResult> ProposeTrade([FromBody] TradeRequest body)
        {
            var now = DateTime.UtcNow;
            body.Expires = ((DateTimeOffset)now.AddDays(7)).ToUnixTimeSeconds();
            //do some verification
            // make guid
            body.CommentGuid = Guid.NewGuid();
            body.NormalizeCapEats();
            var currentTrades = await _mfl.GetMyPendingTrades(body.LeagueId, body.SenderId);
            //check if there are any trades out there where all the assets are the same to cancel them.
            var potentialDupeTrades = currentTrades.tradeRequests
                .Where(t => (t.SenderId == body.SenderId && t.ReceiverId == body.ReceiverId) ||
                (t.SenderId == body.ReceiverId && t.ReceiverId == body.SenderId)).ToList();
            var dupe = potentialDupeTrades.FirstOrDefault(p =>
            {
                var sendingInts = p.SendingAssets.Where(sa => !string.IsNullOrEmpty(sa.MflId)).Select(sa => sa.MflId);
                var receivingInts = p.ReceivingAssets.Where(sa => !string.IsNullOrEmpty(sa.MflId)).Select(sa => sa.MflId);
                var newSendings = body.SendingAssets.Where(sa => !string.IsNullOrEmpty(sa.MflId)).Select(sa => sa.MflId);
                var newRecevings = body.ReceivingAssets.Where(sa => !string.IsNullOrEmpty(sa.MflId)).Select(sa => sa.MflId);

                return
                    (sendingInts.SequenceEqual(newSendings) && receivingInts.SequenceEqual(newRecevings)) ||
                    (sendingInts.SequenceEqual(newRecevings) && receivingInts.SequenceEqual(newSendings));

            });

            if (dupe != null)
            {
                //revoke duplicate trade so new one doesnt fail.
                var response = dupe.SenderId == body.SenderId ? "revoke" : "reject";
                await _mfl.ResponseToMflTrade(now.Year, body.LeagueId, int.Parse(dupe.TradeId), response, "Revoked to prevent duplicate mfl trade.", body.SenderId.ToString("D4"));
            }

            

            var dbProp = new Proposal
            {
                CapEatCandidates = body.SendingAssets
                    .Where(_ => _.CapEats.Count > 0).ToList()
                    .Concat(body.ReceivingAssets.Where(r => r.CapEats.Count > 0))
                        .SelectMany(_ => _.CapEats)
                        .Select(_ => new CapEatCandidate
                        {
                            EaterId = _.EaterId,
                            LeagueId = body.LeagueId,
                            CapAdjustment = _.Amount,
                            MflPlayerId = _.MflId,
                            ReceiverId = _.ReceiverId,
                            Year = _.Year
                        }).ToList(),
                ReceiverId = body.ReceiverId,
                Expires = body.Expires,
                LeagueId = body.LeagueId,
                SenderId = body.SenderId
            };

            try
            {
                await _db.Proposals.AddAsync(dbProp);
                _db.SaveChanges();
            }
            catch (Exception ex)
            {
                return BadRequest(new ErrorResponse($"couldn't save to database: {ex.Message}"));
            }
            try
            {
                await _mfl.ProposeMflTrade(body);
                return Ok();
            }
            catch (Exception e)
            {
                return BadRequest(new ErrorResponse(e.Message));
            }

            // post trade to mfl
            // retry?

            //

            return Ok();

        }
        // get all holdout players in league
        [HttpGet("league/{leagueId}/holdout-players")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetAllHoldoutPlayers([Path] int leagueId)
        {
            var x = await _mfl.GetHoldoutPlayers(leagueId);
            return Ok(x);
        }

        // HOLDOUT ENDPOINTS
        
        // 1. Generate holdouts for a league (admin endpoint)
        [AllowAnonymous]
        [AdminApiKey]
        [HttpPost("league/{leagueId}/year/{year}/generate-holdouts")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GenerateHoldouts([Path] int leagueId, [Path] int year)
        {
            try
            {
                var holdouts = await _mfl.GenerateAndSaveHoldouts(leagueId, year);
                
                if (!holdouts.Any())
                {
                    return BadRequest(new ErrorResponse($"Holdouts already exist for league {leagueId} year {year}, or no eligible players found."));
                }
                
                return Ok(holdouts);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error generating holdouts");
                return BadRequest(new ErrorResponse(e.Message));
            }
        }

        // 2. Get holdouts for a specific owner
        [HttpGet("league/{leagueId}/owners/{leagueOwnerId}/holdouts")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> GetOwnerHoldouts([Path] int leagueId, [Path] int leagueOwnerId)
        {
            try
            {
                var holdouts = await _pRepo.GetHoldoutsForOwner(leagueOwnerId, Utils.CurrentYear);
                
                var holdoutDTOs = holdouts.Select(h => new HoldoutDTO
                {
                    Id = h.Id,
                    LeagueId = h.LeagueId,
                    LeagueOwnerId = h.LeagueOwnerId,
                    Year = h.Year,
                    Player = new PlayerDTO
                    {
                        MflId = h.Player.Mflid,
                        FirstName = h.Player.Firstname,
                        LastName = h.Player.Lastname,
                        FullName = h.Player.Fullname,
                        Position = h.Player.Position,
                        Team = h.Player.Team,
                        Age = h.Player.Age,
                        Headshot = h.Player.Headshot,
                        ActionShot = h.Player.Actionshot
                    },
                    OriginalSalary = h.OriginalSalary,
                    HoldoutSalary = h.HoldoutSalary,
                    Status = h.Status,
                    ScoreTier = h.ScoreTier,
                    SalaryComparison = h.SalaryComparison,
                    YearsRemaining = h.YearsRemaining
                }).ToList();

                return Ok(holdoutDTOs);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error getting owner holdouts");
                return BadRequest(new ErrorResponse(e.Message));
            }
        }

        // 3. Respond to a holdout (Accept or Deny)
        [HttpPost("holdout-response")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<IActionResult> RespondToHoldout([FromBody] HoldoutResponseBody body)
        {
            try
            {
                // Validate status
                if (body.status != "Accepted" && body.status != "Denied")
                {
                    return BadRequest(new ErrorResponse("Status must be either 'Accepted' or 'Denied'"));
                }

                // Get the holdout
                var holdout = await _pRepo.GetHoldoutById(body.holdoutId);
                if (holdout == null)
                {
                    return BadRequest(new ErrorResponse($"Holdout with id {body.holdoutId} not found"));
                }

                // Check if already processed
                if (holdout.Status != "Pending")
                {
                    return BadRequest(new ErrorResponse($"Holdout has already been {holdout.Status.ToLower()}"));
                }

                // If accepted, update MFL contract first — only persist to DB if MFL succeeds
                if (body.status == "Accepted")
                {
                    var player = await _mfl.GetMflPlayerById(body.leagueId, body.mflPlayerId);
                    var playerName = !string.IsNullOrWhiteSpace(player.first_name)
                        ? $"{player.first_name} {player.last_name}"
                        : player.name;

                    var rosters = await _mfl.GetMflRosters(body.leagueId);
                    var franchise = rosters.FirstOrDefault(f => int.Parse(f.id) == body.mflFranchiseId);
                    var playerRosterEntry = franchise?.player.FirstOrDefault(p => p.id == body.mflPlayerId.ToString());
                    var currentContractYears = playerRosterEntry != null && int.TryParse(playerRosterEntry.contractYear, out var cy)
                        ? cy
                        : holdout.YearsRemaining;

                    // Accepting resolves the holdout — HOLDOUT no longer applies, but any other
                    // tag the player carries (e.g. a rookie-scale tag) must be preserved.
                    var remainingTags = MflService.RemoveTag(playerRosterEntry?.contractStatus, "HOLDOUT");

                    var holdoutMessage = $"{holdout.LeagueOwner.Teamname} accepted {playerName}'s holdout - contract updated from ${holdout.OriginalSalary} to ${holdout.HoldoutSalary}";
                    await _mfl.GiveNewContractToPlayer(body.leagueId, body.mflPlayerId, holdout.HoldoutSalary, currentContractYears, holdoutMessage, contractStatus: remainingTags);
                }

                await _pRepo.UpdateHoldoutStatus(body.holdoutId, body.status);

                return NoContent();
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error responding to holdout");
                return BadRequest(new ErrorResponse(e.Message));
            }
        }

        // Called by dead-cap-tracker's completed-trade poll (hits MFL's actual transaction
        // log, so it catches trades accepted in-app, commish-forced, or made directly on
        // MFL) — moves a Pending holdout's LeagueOwnerId to whichever franchise now has the
        // player, so the new owner (not the old one) sees and can pay it. Cross-service,
        // unauthenticated write, same pattern as /free-agency/bid.
        [AllowAnonymous]
        [HttpPost("leagues/{leagueId}/holdouts/reassign-owner")]
        [Produces("application/json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<IActionResult> ReassignHoldoutOwner([FromRoute] int leagueId, [FromBody] HoldoutReassignOwnerBody body)
        {
            var reassigned = await _pRepo.ReassignHoldoutOwner(leagueId, body.mflPlayerId, body.newMflFranchiseId, Utils.CurrentYear);
            return Ok(new { reassigned });
        }

        // Same person, two Auth0 accounts (e.g. Google then email/password): fold drop into keep.
        [AdminApiKey]
        [HttpPost("admin/owners/{keepOwnerId}/merge/{dropOwnerId}")]
        public async Task<IActionResult> MergeOwners([FromRoute] int keepOwnerId, [FromRoute] int dropOwnerId)
        {
            try
            {
                return Ok(await _oRepo.MergeOwners(keepOwnerId, dropOwnerId));
            }
            catch (KeyNotFoundException e)
            {
                return NotFound(new ErrorResponse(e.Message));
            }
            catch (ArgumentException e)
            {
                return BadRequest(new ErrorResponse(e.Message));
            }
        }

        [HttpPost("admin/leagues/{leagueId}/true-up-salary-caps")]
        public async Task<IActionResult> TrueUpSalaryCaps([FromRoute] int leagueId)
        {
            try
            {
                var capSpace = (await _mfl.GetSalaryCapRoom(leagueId))
                    .OrderBy(c => c.Mflfranchiseid)
                    .ToList();

                var owners = await _db.LeagueOwners.Where(l => l.Leagueid == leagueId).ToListAsync();

                var updates = new List<object>();
                foreach (var mflFranchise in capSpace)
                {
                    var owner = owners.FirstOrDefault(o => o.Mflfranchiseid == mflFranchise.Mflfranchiseid);
                    var newCap = mflFranchise.Caproom ?? 0;
                    var oldCap = owner?.Caproom;
                    if (owner != null) owner.Caproom = newCap;
                    updates.Add(new
                    {
                        mflFranchiseId = mflFranchise.Mflfranchiseid,
                        oldCap,
                        newCap,
                        matched = owner != null
                    });
                }

                var rowsSaved = await _db.SaveChangesAsync();

                return Ok(new
                {
                    leagueId,
                    mflFranchisesReturned = capSpace.Count,
                    ownersInDb = owners.Count,
                    rowsSaved,
                    updates
                });
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error truing up salary caps for league {LeagueId}", leagueId);
                return BadRequest(new ErrorResponse(e.Message));
            }
        }

        // Diagnostic: every round-1 pick from a given draft year, whether they're still
        // rostered, their computed rookie/option salary vs their actual current salary —
        // used to see why an entire draft class isn't showing expected tags.
        [AllowAnonymous]
        [AdminApiKey]
        [HttpGet("admin/leagues/{leagueId}/years/{draftYear}/round1-picks")]
        public async Task<IActionResult> GetRound1PicksDiagnostics([FromRoute] int leagueId, [FromRoute] int draftYear)
        {
            var result = await _mfl.GetRound1PicksDiagnostics(leagueId, draftYear);
            return Ok(result);
        }

        // Diagnostic: exact draft-pick info + position for one player in one draft year —
        // used to verify the rookie-scale salary table lookup the audit relies on.
        [AllowAnonymous]
        [AdminApiKey]
        [HttpGet("admin/leagues/{leagueId}/years/{draftYear}/players/{mflPlayerId}/draft-pick-info")]
        public async Task<IActionResult> GetDraftPickInfo([FromRoute] int leagueId, [FromRoute] int draftYear, [FromRoute] int mflPlayerId)
        {
            var info = await _mfl.GetDraftPickDiagnostics(leagueId, draftYear, mflPlayerId);
            return Ok(info);
        }

        // Diagnostic: one player's raw MFL contractYear/salary for an arbitrary historical
        // year — used to trace exactly when/where a contract-length discrepancy originated.
        [AllowAnonymous]
        [AdminApiKey]
        [HttpGet("admin/leagues/{leagueId}/years/{year}/players/{mflPlayerId}/historical-contract")]
        public async Task<IActionResult> GetHistoricalContract([FromRoute] int leagueId, [FromRoute] int year, [FromRoute] int mflPlayerId)
        {
            var snapshot = await _mfl.GetLeagueRosterSnapshotForYear(leagueId, year);
            var player = snapshot.FirstOrDefault(p => p.MflPlayerId == mflPlayerId);
            return Ok(player);
        }

        [AllowAnonymous]
        [AdminApiKey]
        [HttpPost("admin/leagues/{leagueId}/years/{year}/generate-franchise-tag-values")]
        public async Task<IActionResult> GenerateFranchiseTagValues([FromRoute] int leagueId, [FromRoute] int year)
        {
            var result = await _mfl.GenerateFranchiseTagValues(leagueId, year);
            return Ok(result);
        }

        // Read-only report — never writes to MFL. Lists players who should carry a
        // short contractStatus tag (rookie deal, franchise tag count, waiver extension,
        // accepted holdout) but don't yet, for manual review before any backfill.
        [AllowAnonymous]
        [AdminApiKey]
        [HttpGet("admin/leagues/{leagueId}/contract-status-audit")]
        public async Task<IActionResult> GetContractStatusAudit([FromRoute] int leagueId)
        {
            var result = await _mfl.GetContractStatusAudit(leagueId);
            return Ok(result);
        }

        // Applies one contractStatus backfill from the audit list above. Preserves the
        // player's existing salary/contractYear exactly as supplied — this must only ever
        // annotate a contract, never change its terms. Silent on success (no GroupMe post,
        // this isn't a real transaction), but re-reads MFL afterward to confirm the
        // attribute actually landed, since MFL silently drops it if the league's Contract
        // Status salary-cap setting is off.
        [AllowAnonymous]
        [AdminApiKey]
        [HttpPost("admin/leagues/{leagueId}/players/{mflPlayerId}/apply-contract-status")]
        public async Task<IActionResult> ApplyContractStatus([FromRoute] int leagueId, [FromRoute] int mflPlayerId, [FromBody] ApplyContractStatusBody body)
        {
            try
            {
                await _mfl.GiveNewContractToPlayer(leagueId, mflPlayerId, body.Salary, body.ContractYear,
                    $"[contract-status backfill] {mflPlayerId} -> {body.ContractStatus}",
                    contractStatus: body.ContractStatus, announceOnSuccess: false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "apply-contract-status failed for league {leagueId} player {mflPlayerId}", leagueId, mflPlayerId);
                return BadRequest(new ErrorResponse(e.Message));
            }

            // The write above already succeeded — a failure here (e.g. MFL rate-limiting the
            // very next request) must not be reported as a write failure. Surface it as
            // "couldn't verify" instead of throwing, so the caller knows to re-check later
            // rather than assuming the contractStatus was never set.
            string confirmed;
            try
            {
                confirmed = await _mfl.GetPlayerContractStatusFromMfl(leagueId, mflPlayerId);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "apply-contract-status write succeeded but verification read failed for league {leagueId} player {mflPlayerId}", leagueId, mflPlayerId);
                return Ok(new { applied = body.ContractStatus, confirmedOnMfl = (string)null, matched = (bool?)null, verificationError = e.Message });
            }

            var matched = confirmed == body.ContractStatus;
            if (!matched)
            {
                _logger.LogWarning(
                    "contractStatus write for league {leagueId} player {mflPlayerId} did not verify — sent {sent}, MFL now shows {confirmed}. " +
                    "Check that the league's Contract Status salary-cap setting is enabled.",
                    leagueId, mflPlayerId, body.ContractStatus, confirmed ?? "(null)");
            }

            return Ok(new { applied = body.ContractStatus, confirmedOnMfl = confirmed, matched });
        }

        // Diagnostic: full holdout history for one player, across all years — useful for
        // figuring out why the contract-status audit did or didn't flag someone.
        [AllowAnonymous]
        [AdminApiKey]
        [HttpGet("admin/leagues/{leagueId}/players/{mflPlayerId}/holdout-history")]
        public async Task<IActionResult> GetPlayerHoldoutHistory([FromRoute] int leagueId, [FromRoute] int mflPlayerId)
        {
            var holdouts = await _db.Holdouts
                .Where(h => h.LeagueId == leagueId && h.PlayerId == mflPlayerId)
                .OrderBy(h => h.Year)
                .Select(h => new { h.Year, h.Status, h.OriginalSalary, h.HoldoutSalary, h.YearsRemaining })
                .ToListAsync();
            return Ok(holdouts);
        }

        // Diagnostic: every ACCEPTED holdout ever recorded for the league, any year —
        // used to size up how many players the audit's exact-salary-match logic silently
        // misses because a past holdout raise moved them off the clean rookie-scale number.
        [AllowAnonymous]
        [AdminApiKey]
        [HttpGet("admin/leagues/{leagueId}/all-accepted-holdouts")]
        public async Task<IActionResult> GetAllAcceptedHoldouts([FromRoute] int leagueId)
        {
            var holdouts = await _db.Holdouts
                .Where(h => h.LeagueId == leagueId && h.Status == "Accepted")
                .OrderBy(h => h.Year)
                .Select(h => new { h.PlayerId, h.Year, h.OriginalSalary, h.HoldoutSalary })
                .ToListAsync();
            return Ok(holdouts);
        }

        // Read-only full-roster snapshot (salary/contractYear/contractStatus for every
        // player) — a before/after safety check around batch contractStatus writes.
        [AllowAnonymous]
        [AdminApiKey]
        [HttpGet("admin/leagues/{leagueId}/roster-snapshot")]
        public async Task<IActionResult> GetLeagueRosterSnapshot([FromRoute] int leagueId)
        {
            var result = await _mfl.GetLeagueRosterSnapshot(leagueId);
            return Ok(result);
        }

        // need config for threshholds of position rankings
    }
}
