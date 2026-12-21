#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FreeAgencyAuctionAPI.MultiSportDraft
{
    /// <summary>All-Sport Draft API. Route prefix "msd" is the neutral code name; the display name is a frontend constant.</summary>
    [ApiController]
    [Route("msd")]
    [Authorize]
    public class MultiSportDraftController : ControllerBase
    {
        private readonly AuctionContext _db;
        private readonly IMsdDraftService _draft;
        private readonly IMsdPoolService _pools;
        private readonly IMsdResultsService _results;
        private readonly IMsdOddsService _odds;

        public MultiSportDraftController(AuctionContext db, IMsdDraftService draft, IMsdPoolService pools, IMsdResultsService results, IMsdOddsService odds)
        {
            _db = db;
            _draft = draft;
            _pools = pools;
            _results = results;
            _odds = odds;
        }

        private async Task<MsdActor?> Actor()
        {
            var sub = User.GetAuth0Sub();
            if (string.IsNullOrEmpty(sub)) return null;
            var owner = await _db.Owners.Where(o => o.authid == sub || o.Identities.Any(i => i.AuthId == sub))
                .Select(o => new { o.Ownerid, o.Premium }).FirstOrDefaultAsync();
            return owner == null ? null : new MsdActor(owner.Ownerid, owner.Premium == true);
        }

        private IActionResult ToHttp(MsdResult r) => r.Status switch
        {
            200 => Ok(r.Data),
            _ => StatusCode(r.Status, new ErrorResponse(r.Error ?? "Request failed.") )
        };

        private async Task<IActionResult> Run(System.Func<MsdActor, Task<MsdResult>> f, bool adminOnly = false)
        {
            var actor = await Actor();
            if (actor == null) return Unauthorized(new ErrorResponse("Sign in first."));
            if (adminOnly && !actor.IsAdmin) return StatusCode(403, new ErrorResponse("Admins only."));
            return ToHttp(await f(actor));
        }

        // ───────── Pools ─────────
        [HttpGet("pools")] public Task<IActionResult> MyPools() => Run(a => _pools.MyPools(a));
        [HttpPost("join/{code}")] public Task<IActionResult> Join(string code) => Run(a => _pools.Join(a, code));
        [HttpGet("pools/{poolId:int}")] public Task<IActionResult> Home(int poolId) => Run(a => _pools.Home(poolId, a));
        [HttpGet("pools/{poolId:int}/golf")] public Task<IActionResult> Golf(int poolId) => Run(async a =>
            await IsMemberOrAdmin(poolId, a) ? await _pools.GolfLeaderboard(poolId) : MsdResult.Forbidden());

        // ───────── Draft room ─────────
        [HttpGet("pools/{poolId:int}/draft")] public Task<IActionResult> DraftState(int poolId) => Run(async a =>
            await IsMemberOrAdmin(poolId, a) ? await _draft.GetState(poolId, a) : MsdResult.Forbidden());
        [HttpGet("pools/{poolId:int}/field")] public Task<IActionResult> Field(int poolId) => Run(async a =>
            await IsMemberOrAdmin(poolId, a) ? await _draft.GetField(poolId) : MsdResult.Forbidden());
        [HttpPost("pools/{poolId:int}/picks")] public Task<IActionResult> Pick(int poolId, [FromBody] MakePickRequest req) => Run(a => _draft.MakePick(poolId, a, req));

        // ───────── Commissioner ─────────
        [HttpPut("pools/{poolId:int}/queue")] public Task<IActionResult> Queue(int poolId, [FromBody] SetQueueRequest req) => Run(a => _draft.SetQueue(poolId, a, req.CompetitorIds));
        [HttpPut("pools/{poolId:int}/autodraft/{on:bool}")] public Task<IActionResult> AutoDraft(int poolId, bool on) => Run(a => _draft.SetAutoDraft(poolId, a, on));

        [HttpPut("pools/{poolId:int}/order")] public Task<IActionResult> Order(int poolId, [FromBody] SetOrderRequest req) => Run(a => _draft.SetOrder(poolId, a, req));
        [HttpPost("pools/{poolId:int}/start")] public Task<IActionResult> Start(int poolId) => Run(a => _draft.Start(poolId, a));
        [HttpPost("pools/{poolId:int}/pause")] public Task<IActionResult> Pause(int poolId) => Run(a => _draft.Pause(poolId, a));
        [HttpPost("pools/{poolId:int}/resume")] public Task<IActionResult> Resume(int poolId) => Run(a => _draft.Resume(poolId, a));
        [HttpPost("pools/{poolId:int}/undo")] public Task<IActionResult> Undo(int poolId) => Run(a => _draft.Undo(poolId, a));
        [HttpPut("pools/{poolId:int}/settings")] public Task<IActionResult> Settings(int poolId, [FromBody] PoolSettingsRequest req) => Run(a => _draft.UpdateSettings(poolId, a, req));
        [HttpPut("pools/{poolId:int}/members/{poolUserId:int}/owner")]
        public Task<IActionResult> Replace(int poolId, int poolUserId, [FromBody] ReplaceMemberRequest req) => Run(a => _draft.ReplaceMember(poolId, poolUserId, a, req));
        [HttpPut("pools/{poolId:int}/members/{poolUserId:int}/commissioner/{value:bool}")]
        public Task<IActionResult> Commish(int poolId, int poolUserId, bool value) => Run(a => _pools.SetCommissioner(poolId, poolUserId, a, value));
        [HttpPut("pools/{poolId:int}/members/{poolUserId:int}/comanagers/{ownerId:int}")]
        public Task<IActionResult> AddCoManager(int poolId, int poolUserId, int ownerId) => Run(a => _pools.AddCoManager(poolId, poolUserId, ownerId, a));
        [HttpDelete("pools/{poolId:int}/members/{poolUserId:int}/comanagers/{ownerId:int}")]
        public Task<IActionResult> RemoveCoManager(int poolId, int poolUserId, int ownerId) => Run(a => _pools.RemoveCoManager(poolId, poolUserId, ownerId, a));
        [HttpDelete("pools/{poolId:int}/members/{poolUserId:int}")]
        public Task<IActionResult> Remove(int poolId, int poolUserId) => Run(a => _pools.RemoveMember(poolId, poolUserId, a));
        [HttpGet("owners")] public Task<IActionResult> Owners([FromQuery] string q) => Run(async a =>
            a.IsAdmin || await _db.PoolUsers.AnyAsync(pu => pu.OwnerId == a.OwnerId && pu.IsCommissioner)
                ? await _pools.SearchOwners(q) : MsdResult.Forbidden());

        // ───────── Admin: pools ─────────
        [HttpGet("admin/pools")] public Task<IActionResult> AllPools() => Run(_ => _pools.AllPools(), adminOnly: true);
        [HttpPost("admin/pools")] public Task<IActionResult> Create([FromBody] CreatePoolRequest req) => Run(a => _pools.Create(a, req), adminOnly: true);

        // ───────── Admin: catalog ─────────
        [HttpGet("admin/catalog")] public Task<IActionResult> Catalog() => Run(_ => _results.Catalog(), adminOnly: true);
        [HttpGet("admin/seasons/{seasonId:int}")] public Task<IActionResult> Season(int seasonId) => Run(_ => _results.SeasonDetail(seasonId), adminOnly: true);
        [HttpPut("admin/seasons")] public Task<IActionResult> UpsertSeason([FromBody] SeasonUpsertRequest req) => Run(a => _results.UpsertSeason(a, req), adminOnly: true);
        [HttpPut("admin/seasons/{seasonId:int}/rounds")]
        public Task<IActionResult> UpsertRound(int seasonId, [FromBody] RoundUpsertRequest req) => Run(a => _results.UpsertRound(a, seasonId, req), adminOnly: true);
        [HttpDelete("admin/seasons/{seasonId:int}/rounds/{roundId:int}")]
        public Task<IActionResult> DeleteRound(int seasonId, int roundId) => Run(a => _results.DeleteRound(a, seasonId, roundId), adminOnly: true);
        [HttpPut("admin/seasons/{seasonId:int}/events")]
        public Task<IActionResult> UpsertEvent(int seasonId, [FromBody] EventUpsertRequest req) => Run(a => _results.UpsertEvent(a, seasonId, req), adminOnly: true);
        [HttpDelete("admin/seasons/{seasonId:int}/events/{eventId:int}")]
        public Task<IActionResult> DeleteEvent(int seasonId, int eventId) => Run(a => _results.DeleteEvent(a, seasonId, eventId), adminOnly: true);
        [HttpPut("admin/seasons/{seasonId:int}/field")]
        public Task<IActionResult> SetField(int seasonId, [FromBody] List<FieldEntryRequest> entries) => Run(a => _results.SetField(a, seasonId, entries), adminOnly: true);
        [HttpPost("admin/seasons/{seasonId:int}/copy-field/{fromSeasonId:int}")]
        public Task<IActionResult> CopyField(int seasonId, int fromSeasonId) => Run(a => _results.CopyField(a, seasonId, fromSeasonId), adminOnly: true);
        [HttpPut("admin/competitors")] public Task<IActionResult> UpsertCompetitor([FromBody] CompetitorUpsertRequest req) => Run(a => _results.UpsertCompetitor(a, req), adminOnly: true);
        [HttpGet("admin/templates/{year:int}")] public Task<IActionResult> Template(int year) => Run(_ => _results.GetTemplate(year), adminOnly: true);
        [HttpPut("admin/templates/{year:int}")]
        public Task<IActionResult> SetTemplate(int year, [FromBody] List<TemplateEntry> entries) => Run(a => _results.SetTemplate(a, year, entries), adminOnly: true);

        [HttpPost("admin/odds/refresh")] public Task<IActionResult> RefreshOdds([FromBody] OddsRefreshRequest req) => Run(a => _odds.Refresh(a, req), adminOnly: true);

        // ───────── Admin: results ─────────
        [HttpPut("admin/seasons/{seasonId:int}/eliminations/{competitorId:int}")]
        public Task<IActionResult> Elim(int seasonId, int competitorId, [FromBody] EliminationRequest req) => Run(a => _results.UpsertElimination(a, seasonId, competitorId, req), adminOnly: true);
        [HttpDelete("admin/seasons/{seasonId:int}/eliminations/{competitorId:int}")]
        public Task<IActionResult> DeleteElim(int seasonId, int competitorId) => Run(a => _results.DeleteElimination(a, seasonId, competitorId), adminOnly: true);
        [HttpPut("admin/events/{eventId:int}/results")]
        public Task<IActionResult> EventResults(int eventId, [FromBody] List<EventResultEntry> entries) => Run(a => _results.ReplaceEventResults(a, eventId, entries), adminOnly: true);
        [HttpPost("admin/seasons/{seasonId:int}/recompute")]
        public Task<IActionResult> Recompute(int seasonId) => Run(a => _results.Recompute(seasonId, a), adminOnly: true);

        private async Task<bool> IsMemberOrAdmin(int poolId, MsdActor a) =>
            a.IsAdmin || await _db.PoolUsers.Where(pu => pu.PoolId == poolId).AnyAsync(PoolUser.ManagedBy(a.OwnerId));
    }
}
