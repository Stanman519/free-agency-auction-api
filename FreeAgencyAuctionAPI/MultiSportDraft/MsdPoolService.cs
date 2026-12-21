#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.MultiSportDraft.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace FreeAgencyAuctionAPI.MultiSportDraft
{
    public interface IMsdPoolService
    {
        Task<MsdResult> Create(MsdActor actor, CreatePoolRequest req);
        Task<MsdResult> Join(MsdActor actor, string code);
        Task<MsdResult> MyPools(MsdActor actor);
        Task<MsdResult> AllPools();
        Task<MsdResult> Home(int poolId, MsdActor? viewer);
        Task<MsdResult> GolfLeaderboard(int poolId);
        Task<MsdResult> SetCommissioner(int poolId, int poolUserId, MsdActor actor, bool value);
        Task<MsdResult> RemoveMember(int poolId, int poolUserId, MsdActor actor);
        Task<MsdResult> AddCoManager(int poolId, int poolUserId, int ownerId, MsdActor actor);
        Task<MsdResult> RemoveCoManager(int poolId, int poolUserId, int ownerId, MsdActor actor);
        Task<MsdResult> SearchOwners(string q);
    }

    public class MsdPoolService : IMsdPoolService
    {
        private readonly AuctionContext _db;
        private readonly IMsdNotifier _notifier;

        public MsdPoolService(AuctionContext db, IMsdNotifier notifier)
        {
            _db = db;
            _notifier = notifier;
        }

        private static string NewJoinCode()
        {
            const string alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789"; // no 0/O/1/I/L
            Span<byte> bytes = stackalloc byte[8];
            RandomNumberGenerator.Fill(bytes);
            var chars = new char[8];
            for (var i = 0; i < 8; i++) chars[i] = alphabet[bytes[i] % alphabet.Length];
            return new string(chars);
        }

        private async Task<bool> CanCommish(int poolId, MsdActor actor) =>
            actor.IsAdmin || await _db.PoolUsers.AnyAsync(pu => pu.PoolId == poolId && pu.OwnerId == actor.OwnerId && pu.IsCommissioner);

        public async Task<MsdResult> Create(MsdActor actor, CreatePoolRequest req)
        {
            if (!actor.IsAdmin) return MsdResult.Forbidden("Only admins can create pools.");
            if (string.IsNullOrWhiteSpace(req.Name)) return MsdResult.BadRequest("Name is required.");
            var template = await _db.ContestYearTemplates.Where(t => t.Year == req.Year).ToListAsync();
            if (template.Count == 0) return MsdResult.BadRequest($"No season template for {req.Year}. Set one up in the catalog first.");
            var table = await _db.ScoringTables.Where(t => t.Kind == "placement").OrderBy(t => t.Id).FirstOrDefaultAsync();
            if (table == null) return MsdResult.BadRequest("No placement points table. Run the seed script.");

            var now = DateTime.UtcNow;
            var pool = new Pool
            {
                Type = MsdConstants.PoolType,
                League = "MULTI",
                Year = req.Year,
                Name = req.Name.Trim(),
                OpenDate = now,
                StartDate = now
            };
            _db.Pools.Add(pool);
            await _db.SaveChangesAsync();

            var contest = new DraftContest
            {
                PoolId = pool.Id,
                Rounds = req.Rounds ?? 14,
                PickClockMinutes = req.PickClockMinutes ?? 720,
                PlacementTableId = table.Id,
                JoinCode = NewJoinCode()
            };
            _db.DraftContests.Add(contest);
            foreach (var t in template)
                _db.DraftContestSeasons.Add(new DraftContestSeason { PoolId = pool.Id, SportLeagueId = t.SportLeagueId, SeasonId = t.SeasonId, MinPicks = t.MinPicks });
            if (req.JoinAsCommissioner)
                _db.PoolUsers.Add(new PoolUser { PoolId = pool.Id, OwnerId = actor.OwnerId, IsCommissioner = true });
            _db.GameAuditLogs.Add(new GameAuditLog
            {
                PoolId = pool.Id, ActorOwnerId = actor.OwnerId, Action = "pool.create",
                Payload = JsonSerializer.Serialize(req), CreatedAt = now
            });
            await _db.SaveChangesAsync();
            return MsdResult.Success(new { poolId = pool.Id, joinCode = contest.JoinCode });
        }

        public async Task<MsdResult> Join(MsdActor actor, string code)
        {
            var norm = (code ?? "").Trim().ToUpperInvariant();
            var poolId = await _db.DraftContests.AsNoTracking().Where(c => c.JoinCode == norm).Select(c => (int?)c.PoolId).FirstOrDefaultAsync();
            if (poolId == null) return MsdResult.NotFound("That invite code doesn't match a pool.");

            // Same row lock as Start/SetOrder: a join can't land between "order set" and "draft started".
            await using var tx = await LockAsync(poolId.Value);
            var contest = await _db.DraftContests.AsNoTracking().FirstAsync(c => c.PoolId == poolId);
            if (await _db.PoolUsers.Where(pu => pu.PoolId == contest.PoolId).AnyAsync(PoolUser.ManagedBy(actor.OwnerId)))
                return MsdResult.Success(new { poolId = contest.PoolId, alreadyMember = true });
            if (contest.Status != MsdConstants.Status.Setup) return MsdResult.Conflict("This pool's draft has already started.");

            var members = await _db.PoolUsers.CountAsync(pu => pu.PoolId == contest.PoolId);
            var max = await MaxMembers(contest.PoolId);
            if (members >= max) return MsdResult.Conflict($"This pool is full ({max} max).");

            _db.PoolUsers.Add(new PoolUser { PoolId = contest.PoolId, OwnerId = actor.OwnerId });
            _db.GameAuditLogs.Add(new GameAuditLog
            {
                PoolId = contest.PoolId, ActorOwnerId = actor.OwnerId, Action = "pool.join", Payload = "{}", CreatedAt = DateTime.UtcNow
            });
            try
            {
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException pg && pg.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                // double-submit that slipped past the check (ux_pooluser_pool_owner)
                return MsdResult.Success(new { poolId = contest.PoolId, alreadyMember = true });
            }
            if (tx != null) await tx.CommitAsync();
            await _notifier.DraftChanged(contest.PoolId);
            return MsdResult.Success(new { poolId = contest.PoolId, alreadyMember = false });
        }

        /// <summary>Row lock on draftcontest, shared with MsdDraftService. No-op on non-relational (tests).</summary>
        private async Task<IDbContextTransaction?> LockAsync(int poolId)
        {
            if (!_db.Database.IsRelational()) return null;
            var tx = await _db.Database.BeginTransactionAsync();
            await _db.Database.ExecuteSqlInterpolatedAsync($"select poolid from draftcontest where poolid = {poolId} for update");
            return tx;
        }

        /// <summary>Largest pool where every member can still fill every required league: min over leagues of field / minpicks.</summary>
        private async Task<int> MaxMembers(int poolId)
        {
            var seasons = await _db.DraftContestSeasons.Where(s => s.PoolId == poolId && s.MinPicks > 0).ToListAsync();
            if (seasons.Count == 0) return 30;
            var max = int.MaxValue;
            foreach (var s in seasons)
            {
                var field = await _db.SeasonCompetitors.CountAsync(sc => sc.SeasonId == s.SeasonId);
                max = Math.Min(max, field / s.MinPicks);
            }
            return Math.Min(max, 30);
        }

        public async Task<MsdResult> MyPools(MsdActor actor)
        {
            var mine = await (from pu in _db.PoolUsers
                              join p in _db.Pools on pu.PoolId equals p.Id
                              join c in _db.DraftContests on p.Id equals c.PoolId
                              where (pu.OwnerId == actor.OwnerId || pu.CoManagerIds.Contains(actor.OwnerId)) && p.Type == MsdConstants.PoolType
                              select new { pu, p, c }).ToListAsync();
            var result = new List<PoolSummaryDto>();
            foreach (var x in mine.OrderByDescending(x => x.p.Year).ThenBy(x => x.p.Name))
            {
                var members = await _db.PoolUsers.Where(pu => pu.PoolId == x.p.Id).ToListAsync();
                var myTurn = false;
                if (x.c.Status == MsdConstants.Status.Drafting && members.All(m => m.DraftSlot != null))
                {
                    var (_, slot) = SnakeOrder.SlotFor(x.c.CurrentPick, members.Count);
                    myTurn = x.pu.DraftSlot == slot;
                }
                result.Add(new PoolSummaryDto
                {
                    PoolId = x.p.Id,
                    Name = x.p.Name,
                    Year = x.p.Year,
                    Status = x.c.Status,
                    MemberCount = members.Count,
                    MyPoolUserId = x.pu.Id,
                    IsCommissioner = x.pu.IsCommissionerFor(actor.OwnerId),
                    MyTurn = myTurn,
                    ClockExpiresAt = MsdDraftService.AsUtc(x.c.ClockExpiresAt),
                    JoinCode = x.pu.IsCommissionerFor(actor.OwnerId) || actor.IsAdmin ? x.c.JoinCode : null
                });
            }
            return MsdResult.Success(result);
        }

        public async Task<MsdResult> AllPools()
        {
            var rows = await (from p in _db.Pools
                              join c in _db.DraftContests on p.Id equals c.PoolId
                              where p.Type == MsdConstants.PoolType
                              select new PoolSummaryDto
                              {
                                  PoolId = p.Id,
                                  Name = p.Name,
                                  Year = p.Year,
                                  Status = c.Status,
                                  MemberCount = _db.PoolUsers.Count(pu => pu.PoolId == p.Id),
                                  ClockExpiresAt = c.ClockExpiresAt,
                                  JoinCode = c.JoinCode
                              }).ToListAsync();
            foreach (var r in rows) r.ClockExpiresAt = MsdDraftService.AsUtc(r.ClockExpiresAt);
            return MsdResult.Success(rows.OrderByDescending(r => r.Year).ThenBy(r => r.Name).ToList());
        }

        public async Task<MsdResult> Home(int poolId, MsdActor? viewer)
        {
            var contest = await _db.DraftContests.FirstOrDefaultAsync(c => c.PoolId == poolId);
            if (contest == null) return MsdResult.NotFound();
            var pool = await _db.Pools.FirstAsync(p => p.Id == poolId);
            var members = await _db.PoolUsers.Where(pu => pu.PoolId == poolId).ToListAsync();
            var me = viewer == null ? null : members.FirstOrDefault(m => m.IsManagedBy(viewer.OwnerId));
            if (me == null && viewer?.IsAdmin != true) return MsdResult.Forbidden("You're not in this pool.");
            var meCommish = me != null && me.IsCommissionerFor(viewer!.OwnerId);

            var ownerIds = members.SelectMany(m => m.ManagerIds).Distinct().ToList();
            var owners = await _db.Owners.Where(o => ownerIds.Contains(o.Ownerid))
                .Select(o => new { o.Ownerid, o.Displayname, o.Ownername, o.Avatar }).ToDictionaryAsync(o => o.Ownerid);
            var ownerNames = owners.ToDictionary(kv => kv.Key, kv => kv.Value.Displayname ?? kv.Value.Ownername ?? $"Owner {kv.Key}");
            var seasonsMap = await _db.DraftContestSeasons.Where(s => s.PoolId == poolId).ToListAsync();
            var seasonIds = seasonsMap.Select(s => s.SeasonId).ToList();
            var seasons = await _db.SportSeasons.Include(s => s.SportLeague).Where(s => seasonIds.Contains(s.Id)).ToListAsync();
            var picks = await _db.DraftPicks.Where(p => p.PoolId == poolId).ToListAsync();
            var placements = await _db.SeasonPlacements.Where(p => seasonIds.Contains(p.SeasonId)).ToListAsync();
            var compIds = picks.Select(p => p.CompetitorId).Distinct().ToList();
            var comps = await (from c in _db.Competitors
                               where compIds.Contains(c.Id)
                               select new { c.Id, c.Name, c.Logo }).ToDictionaryAsync(c => c.Id);
            var overrides = await _db.SeasonCompetitors.Where(sc => seasonIds.Contains(sc.SeasonId) && compIds.Contains(sc.CompetitorId))
                .Select(sc => new { sc.SeasonId, sc.CompetitorId, sc.DisplayName, sc.Logo }).ToListAsync();
            var table = await _db.ScoringTablePlaces.Where(p => p.ScoringTableId == contest.PlacementTableId).ToDictionaryAsync(p => p.Place, p => p.Points);

            var placementByKey = placements.ToDictionary(p => (p.SeasonId, p.CompetitorId),
                p => new Placement(p.CompetitorId, p.PlaceFrom, p.PlaceTo, p.DecidedOn));
            var nflSeasonIds = seasons.Where(s => s.SportLeague?.Code == "NFL").Select(s => s.Id).ToHashSet();
            var standings = ContestStandingsCalculator.Compute(
                members.Select(m => new StandingMember(m.Id)),
                picks.Select(p => new StandingPick(p.PoolUserId, p.Round, p.SeasonId, p.CompetitorId)),
                placementByKey, table, nflSeasonIds, undraftedPenalty: contest.UndraftedPenalty);
            var behindIds = standings.SelectMany(r => r.Picks).Where(sp => sp.BehindUndraftedId != null)
                .Select(sp => sp.BehindUndraftedId!.Value).Distinct().ToList();
            var behindNames = behindIds.Count == 0
                ? new Dictionary<(int, int), string>()
                : await (from sc in _db.SeasonCompetitors
                         join c in _db.Competitors on sc.CompetitorId equals c.Id
                         where seasonIds.Contains(sc.SeasonId) && behindIds.Contains(sc.CompetitorId)
                         select new { sc.SeasonId, sc.CompetitorId, Name = sc.DisplayName ?? c.Name })
                    .ToDictionaryAsync(x => (x.SeasonId, x.CompetitorId), x => x.Name);

            var seasonById = seasons.ToDictionary(s => s.Id);
            var pickByKey = picks.ToDictionary(p => (p.PoolUserId, p.SeasonId, p.CompetitorId));

            string State(SportSeason s, ScoredPick sp) =>
                sp.Placement != null ? "placed" : s.Status == MsdConstants.SeasonStatus.Final ? "out" : "alive";

            var dto = new PoolHomeDto
            {
                PoolId = poolId,
                Name = pool.Name,
                Year = pool.Year,
                Status = contest.Status,
                Rounds = contest.Rounds,
                JoinCode = meCommish || viewer?.IsAdmin == true ? contest.JoinCode : null,
                MyPoolUserId = me?.Id,
                IsCommissioner = meCommish,
                IsAdmin = viewer?.IsAdmin ?? false,
                UndraftedPenalty = contest.UndraftedPenalty,
                PointsTable = table.OrderBy(kv => kv.Key).Select(kv => new PlacementPointDto { Place = kv.Key, Points = kv.Value }).ToList(),
                Standings = standings.Select(r =>
                {
                    var m = members.First(x => x.Id == r.PoolUserId);
                    owners.TryGetValue(m.OwnerId, out var o);
                    var rowPicks = r.Picks.Select(sp =>
                    {
                        var s = seasonById[sp.Pick.SeasonId];
                        var dp = pickByKey[(sp.Pick.PoolUserId, sp.Pick.SeasonId, sp.Pick.CompetitorId)];
                        var ov = overrides.FirstOrDefault(x => x.SeasonId == s.Id && x.CompetitorId == sp.Pick.CompetitorId);
                        comps.TryGetValue(sp.Pick.CompetitorId, out var c);
                        return new StandingPickDto
                        {
                            Round = sp.Pick.Round,
                            OverallPick = dp.OverallPick,
                            SportLeagueId = s.SportLeagueId,
                            LeagueCode = s.SportLeague.Code,
                            CompetitorId = sp.Pick.CompetitorId,
                            CompetitorName = ov?.DisplayName ?? c?.Name ?? "",
                            Logo = ov?.Logo ?? c?.Logo,
                            PlaceFrom = sp.Placement?.PlaceFrom,
                            PlaceTo = sp.Placement?.PlaceTo,
                            Points = Math.Round(sp.Points, 2),
                            BehindUndrafted = sp.BehindUndraftedId is int bid ? behindNames.GetValueOrDefault((s.Id, bid), $"#{bid}") : null,
                            State = State(s, sp)
                        };
                    }).OrderBy(p => p.OverallPick).ToList();
                    return new StandingRowDto
                    {
                        PoolUserId = r.PoolUserId,
                        OwnerId = m.OwnerId,
                        DisplayName = m.TeamName(ownerNames),
                        Avatar = o?.Avatar,
                        Rank = r.Rank,
                        Points = Math.Round(r.Points, 2),
                        PlaceCounts = r.PlaceCounts.ToList(),
                        Alive = rowPicks.Count(p => p.State == "alive"),
                        Picks = rowPicks
                    };
                }).ToList(),
                Leagues = seasonsMap.Select(sm =>
                {
                    var s = seasonById[sm.SeasonId];
                    return new DraftLeagueDto
                    {
                        SportLeagueId = s.SportLeagueId,
                        Code = s.SportLeague.Code,
                        Name = s.SportLeague.Name,
                        Logo = s.SportLeague.Logo,
                        SortOrder = s.SportLeague.SortOrder,
                        SeasonId = s.Id,
                        SeasonLabel = s.Label,
                        SeasonStatus = s.Status,
                        StartsOn = s.StartsOn,
                        EndsOn = s.EndsOn,
                        MinPicks = sm.MinPicks,
                        ScoringMethod = s.SportLeague.ScoringMethod
                    };
                }).OrderBy(l => l.SortOrder).ToList(),
                Timeline = seasons.Select(s => new TimelineSeasonDto
                {
                    SportLeagueId = s.SportLeagueId,
                    Code = s.SportLeague.Code,
                    Name = s.SportLeague.Name,
                    SeasonId = s.Id,
                    Label = s.Label,
                    Status = s.Status,
                    StartsOn = s.StartsOn,
                    EndsOn = s.EndsOn,
                    Drafted = picks.Count(p => p.SeasonId == s.Id),
                    DraftedPlaced = picks.Count(p => p.SeasonId == s.Id && placementByKey.ContainsKey((s.Id, p.CompetitorId))),
                    PlacementsDecided = placements.Count(p => p.SeasonId == s.Id)
                }).OrderBy(t => t.EndsOn ?? DateOnly.MaxValue).ThenBy(t => t.Code).ToList()
            };
            return MsdResult.Success(dto);
        }

        public async Task<MsdResult> GolfLeaderboard(int poolId)
        {
            var golfSeason = await (from dcs in _db.DraftContestSeasons
                                    join s in _db.SportSeasons on dcs.SeasonId equals s.Id
                                    join l in _db.SportLeagues on s.SportLeagueId equals l.Id
                                    where dcs.PoolId == poolId && l.ScoringMethod == MsdConstants.Method.AggregateEvents
                                    select s).FirstOrDefaultAsync();
            if (golfSeason == null) return MsdResult.Success(null);

            var events = await _db.SeasonEvents.Where(e => e.SeasonId == golfSeason.Id).OrderBy(e => e.EventOrder).ToListAsync();
            var eventIds = events.Select(e => e.Id).ToList();
            var results = await _db.EventResults.Where(r => eventIds.Contains(r.EventId)).ToListAsync();
            var tableId = golfSeason.SubPointTableId
                          ?? await _db.ScoringTables.Where(t => t.Kind == "subpoints").OrderBy(t => t.Id).Select(t => (int?)t.Id).FirstOrDefaultAsync();
            var sub = tableId == null
                ? new Dictionary<int, decimal>()
                : await _db.ScoringTablePlaces.Where(p => p.ScoringTableId == tableId).ToDictionaryAsync(p => p.Place, p => p.Points);
            var agg = new AggregateEventsPlacementStrategy().Compute(
                results.Select(r => new EventFinish(r.EventId, r.CompetitorId, r.FinishPos)), sub, int.MaxValue, DateOnly.FromDateTime(DateTime.UtcNow));

            var drafted = await _db.DraftPicks.Where(p => p.PoolId == poolId && p.SeasonId == golfSeason.Id)
                .ToDictionaryAsync(p => p.CompetitorId, p => p.PoolUserId);
            var draftedIds = drafted.Keys.ToList();
            var names = await (from sc in _db.SeasonCompetitors
                               join c in _db.Competitors on sc.CompetitorId equals c.Id
                               where sc.SeasonId == golfSeason.Id
                               select new { c.Id, Name = sc.DisplayName ?? c.Name }).ToDictionaryAsync(x => x.Id, x => x.Name);
            var tieCounts = results.Where(r => r.FinishPos != null).GroupBy(r => (r.EventId, r.FinishPos)).ToDictionary(g => g.Key, g => g.Count());

            var lines = agg.Leaderboard
                .Where(l => l.SubPoints > 0 || drafted.ContainsKey(l.CompetitorId))
                .Select(l => new GolfLineDto
                {
                    CompetitorId = l.CompetitorId,
                    Name = names.GetValueOrDefault(l.CompetitorId, $"#{l.CompetitorId}"),
                    SubPoints = Math.Round(l.SubPoints, 2),
                    Rank = l.Rank,
                    RankTo = l.RankTo,
                    DraftedByPoolUserId = drafted.TryGetValue(l.CompetitorId, out var pu) ? pu : null,
                    ByEvent = results.Where(r => r.CompetitorId == l.CompetitorId).ToDictionary(r => r.EventId, r => new GolfCellDto
                    {
                        FinishPos = r.FinishPos,
                        Tied = r.FinishPos != null && tieCounts.GetValueOrDefault((r.EventId, r.FinishPos)) > 1,
                        SubPoints = Math.Round(l.SubPointsByEvent.GetValueOrDefault(r.EventId), 2)
                    })
                }).ToList();
            // Drafted golfers with no results yet still show up.
            foreach (var id in draftedIds.Where(id => lines.All(x => x.CompetitorId != id)))
                lines.Add(new GolfLineDto { CompetitorId = id, Name = names.GetValueOrDefault(id, $"#{id}"), Rank = 0, RankTo = 0, DraftedByPoolUserId = drafted[id] });

            return MsdResult.Success(new GolfLeaderboardDto
            {
                SeasonId = golfSeason.Id,
                Label = golfSeason.Label,
                Status = golfSeason.Status,
                Events = events.Select(e => new GolfEventDto { Id = e.Id, Name = e.Name, EventOrder = e.EventOrder, Status = e.Status, StartsOn = e.StartsOn }).ToList(),
                Lines = lines
            });
        }

        public async Task<MsdResult> SetCommissioner(int poolId, int poolUserId, MsdActor actor, bool value)
        {
            if (!await CanCommish(poolId, actor)) return MsdResult.Forbidden();
            var pu = await _db.PoolUsers.FirstOrDefaultAsync(x => x.Id == poolUserId && x.PoolId == poolId);
            if (pu == null) return MsdResult.NotFound();
            pu.IsCommissioner = value;
            _db.GameAuditLogs.Add(new GameAuditLog
            {
                PoolId = poolId, ActorOwnerId = actor.OwnerId, Action = "pool.set-commissioner",
                Payload = JsonSerializer.Serialize(new { poolUserId, value }), CreatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
            await _notifier.DraftChanged(poolId);
            return MsdResult.Success();
        }

        public const int MaxCoManagers = 3;

        /// <summary>
        /// Co-owned team: another owner runs this entry too (pick, queue, autodraft). Any draft status.
        /// The owner can't already be in the pool (own entry or co-managing another); remove their entry first (setup only).
        /// Same row lock as Join so a join and an add can't both land.
        /// </summary>
        public async Task<MsdResult> AddCoManager(int poolId, int poolUserId, int ownerId, MsdActor actor)
        {
            if (!await CanCommish(poolId, actor)) return MsdResult.Forbidden();
            if (!await _db.DraftContests.AnyAsync(c => c.PoolId == poolId)) return MsdResult.NotFound();
            await using var tx = await LockAsync(poolId);
            var members = await _db.PoolUsers.Where(x => x.PoolId == poolId).ToListAsync();
            var pu = members.FirstOrDefault(x => x.Id == poolUserId);
            if (pu == null) return MsdResult.NotFound("Member not found.");
            if (!await _db.Owners.AnyAsync(o => o.Ownerid == ownerId)) return MsdResult.BadRequest("That user doesn't exist.");
            if (pu.IsManagedBy(ownerId)) return MsdResult.Success(); // already on this entry
            var other = members.FirstOrDefault(x => x.IsManagedBy(ownerId));
            if (other != null)
                return MsdResult.Conflict(other.OwnerId == ownerId
                    ? "That user has their own entry in this pool. Remove it first (before the draft starts), then add them here."
                    : "That user already co-manages another entry in this pool.");
            if (pu.CoManagerIds.Count >= MaxCoManagers) return MsdResult.BadRequest($"An entry can have at most {MaxCoManagers} co-managers.");
            pu.CoManagerIds = pu.CoManagerIds.Append(ownerId).ToList(); // new list so EF sees the change
            _db.GameAuditLogs.Add(new GameAuditLog
            {
                PoolId = poolId, ActorOwnerId = actor.OwnerId, Action = "pool.add-comanager",
                Payload = JsonSerializer.Serialize(new { poolUserId, ownerId }), CreatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            await _notifier.DraftChanged(poolId);
            return MsdResult.Success();
        }

        public async Task<MsdResult> RemoveCoManager(int poolId, int poolUserId, int ownerId, MsdActor actor)
        {
            if (!await CanCommish(poolId, actor)) return MsdResult.Forbidden();
            var pu = await _db.PoolUsers.FirstOrDefaultAsync(x => x.Id == poolUserId && x.PoolId == poolId);
            if (pu == null) return MsdResult.NotFound("Member not found.");
            if (!pu.CoManagerIds.Contains(ownerId)) return MsdResult.Success();
            pu.CoManagerIds = pu.CoManagerIds.Where(id => id != ownerId).ToList();
            _db.GameAuditLogs.Add(new GameAuditLog
            {
                PoolId = poolId, ActorOwnerId = actor.OwnerId, Action = "pool.remove-comanager",
                Payload = JsonSerializer.Serialize(new { poolUserId, ownerId }), CreatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
            await _notifier.DraftChanged(poolId);
            return MsdResult.Success();
        }

        public async Task<MsdResult> RemoveMember(int poolId, int poolUserId, MsdActor actor)
        {
            if (!await CanCommish(poolId, actor)) return MsdResult.Forbidden();
            if (!await _db.DraftContests.AnyAsync(c => c.PoolId == poolId)) return MsdResult.NotFound();
            await using var tx = await LockAsync(poolId);
            var contest = await _db.DraftContests.AsNoTracking().FirstAsync(c => c.PoolId == poolId);
            if (contest.Status != MsdConstants.Status.Setup) return MsdResult.Conflict("Use 'replace member' once the draft has started.");
            var pu = await _db.PoolUsers.FirstOrDefaultAsync(x => x.Id == poolUserId && x.PoolId == poolId);
            if (pu == null) return MsdResult.NotFound();
            _db.PoolUsers.Remove(pu);
            // Slots no longer contiguous; commissioner must set the order again.
            foreach (var m in await _db.PoolUsers.Where(x => x.PoolId == poolId && x.Id != poolUserId).ToListAsync()) m.DraftSlot = null;
            _db.GameAuditLogs.Add(new GameAuditLog
            {
                PoolId = poolId, ActorOwnerId = actor.OwnerId, Action = "pool.remove-member",
                Payload = JsonSerializer.Serialize(new { poolUserId, pu.OwnerId }), CreatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            await _notifier.DraftChanged(poolId);
            return MsdResult.Success();
        }

        public async Task<MsdResult> SearchOwners(string q)
        {
            q = (q ?? "").Trim().ToLower();
            if (q.Length < 2) return MsdResult.Success(Array.Empty<object>());
            var rows = await _db.Owners
                .Where(o => !o.istest && ((o.Displayname ?? "").ToLower().Contains(q) || (o.Ownername ?? "").ToLower().Contains(q)))
                .OrderBy(o => o.Displayname)
                .Take(20)
                .Select(o => new { ownerId = o.Ownerid, displayName = o.Displayname ?? o.Ownername, o.Avatar })
                .ToListAsync();
            return MsdResult.Success(rows);
        }
    }
}
