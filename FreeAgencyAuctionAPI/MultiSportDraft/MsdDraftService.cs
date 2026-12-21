#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.MultiSportDraft.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace FreeAgencyAuctionAPI.MultiSportDraft
{
    /// <summary>Who is calling: owner row + whether they're a site admin (owner.premium).</summary>
    public sealed record MsdActor(int OwnerId, bool IsAdmin)
    {
        public static readonly MsdActor System = new(0, true);
        public bool IsSystem => OwnerId == 0;
    }

    public interface IMsdDraftService
    {
        Task<MsdResult> GetState(int poolId, MsdActor? viewer);
        Task<MsdResult> GetField(int poolId);
        Task<MsdResult> MakePick(int poolId, MsdActor actor, MakePickRequest req);
        Task<bool> AutopickIfExpired(int poolId, DateTime nowUtc);
        Task<MsdResult> SetOrder(int poolId, MsdActor actor, SetOrderRequest req);
        Task<MsdResult> Start(int poolId, MsdActor actor);
        Task<MsdResult> Pause(int poolId, MsdActor actor);
        Task<MsdResult> Resume(int poolId, MsdActor actor);
        Task<MsdResult> Undo(int poolId, MsdActor actor);
        Task<MsdResult> ReplaceMember(int poolId, int poolUserId, MsdActor actor, ReplaceMemberRequest req);
        Task<MsdResult> UpdateSettings(int poolId, MsdActor actor, PoolSettingsRequest req);
        Task<MsdResult> SetQueue(int poolId, MsdActor actor, List<int> competitorIds);
        Task<MsdResult> SetAutoDraft(int poolId, MsdActor actor, bool on);
    }

    public class MsdDraftService : IMsdDraftService
    {
        private readonly AuctionContext _db;
        private readonly IMsdNotifier _notifier;
        private readonly ILogger<MsdDraftService> _logger;
        private readonly Func<DateTime> _now;
        private readonly IDraftClockScheduler? _clock;

        public MsdDraftService(AuctionContext db, IMsdNotifier notifier, ILogger<MsdDraftService> logger, IDraftClockScheduler clock)
            : this(db, notifier, logger, () => DateTime.UtcNow, clock) { }

        public MsdDraftService(AuctionContext db, IMsdNotifier notifier, ILogger<MsdDraftService> logger, Func<DateTime> now, IDraftClockScheduler? clock = null)
        {
            _db = db;
            _notifier = notifier;
            _logger = logger;
            _now = now;
            _clock = clock;
        }

        // ───────── Loading ─────────

        private sealed class Loaded
        {
            public DraftContest Contest = null!;
            public Pool Pool = null!;
            public List<PoolUser> Members = new();
            public List<DraftContestSeason> Seasons = new();
            public List<SportLeague> Leagues = new();
            public List<DraftPick> Picks = new();
            public List<FieldCompetitorDto> Field = new();
            public DraftSnapshot Snapshot = null!;

            public List<PoolUser> Ordered => Members.Where(m => m.DraftSlot != null).OrderBy(m => m.DraftSlot).ToList();

            public PoolUser? OnTheClock()
            {
                var ordered = Ordered;
                if (ordered.Count == 0 || ordered.Count != Members.Count) return null;
                var total = SnakeOrder.TotalPicks(ordered.Count, Contest.Rounds);
                if (Contest.CurrentPick < 1 || Contest.CurrentPick > total) return null;
                var (_, slot) = SnakeOrder.SlotFor(Contest.CurrentPick, ordered.Count);
                return ordered[slot - 1];
            }
        }

        private async Task<Loaded?> Load(int poolId)
        {
            var contest = await _db.DraftContests.FirstOrDefaultAsync(c => c.PoolId == poolId);
            if (contest == null) return null;
            var l = new Loaded
            {
                Contest = contest,
                Pool = await _db.Pools.FirstAsync(p => p.Id == poolId),
                Members = await _db.PoolUsers.Where(pu => pu.PoolId == poolId).ToListAsync(),
                Seasons = await _db.DraftContestSeasons.Where(s => s.PoolId == poolId).ToListAsync(),
                Picks = await _db.DraftPicks.Where(p => p.PoolId == poolId).OrderBy(p => p.OverallPick).ToListAsync(),
            };
            var leagueIds = l.Seasons.Select(s => s.SportLeagueId).ToList();
            l.Leagues = await _db.SportLeagues.Where(x => leagueIds.Contains(x.Id)).ToListAsync();

            var seasonIds = l.Seasons.Select(s => s.SeasonId).ToList();
            var seasonToLeague = l.Seasons.ToDictionary(s => s.SeasonId, s => s.SportLeagueId);
            var fieldRows = await (from sc in _db.SeasonCompetitors
                                   join c in _db.Competitors on sc.CompetitorId equals c.Id
                                   where seasonIds.Contains(sc.SeasonId) && c.IsActive
                                   select new { sc, c }).ToListAsync();
            l.Field = FieldMapper.ToDtos(fieldRows.Select(r => (r.sc, r.c)));
            foreach (var f in l.Field) f.SportLeagueId = seasonToLeague[f.SeasonId];

            l.Snapshot = new DraftSnapshot(
                contest.Rounds,
                l.Members.Select(m => new DraftMember(m.Id, m.DraftSlot ?? int.MaxValue)),
                l.Seasons.Select(s => new DraftLeagueRequirement(s.SportLeagueId, s.MinPicks)),
                l.Field.Select(f => new FieldCompetitor(f.CompetitorId, f.SportLeagueId, f.DefaultRank, f.Name, f.TitleProb)),
                l.Picks.Select(p => new DraftedPick(p.PoolUserId, p.SportLeagueId, p.CompetitorId)));
            return l;
        }

        private bool CanCommish(Loaded l, MsdActor actor) =>
            actor.IsAdmin || l.Members.Any(m => m.OwnerId == actor.OwnerId && m.IsCommissioner);

        /// <summary>Row lock on the draftcontest so picks, clock autopicks and commish actions serialize. No-op on non-relational (tests).</summary>
        private async Task<IDbContextTransaction?> LockAsync(int poolId)
        {
            if (!_db.Database.IsRelational()) return null;
            var tx = await _db.Database.BeginTransactionAsync();
            await _db.Database.ExecuteSqlInterpolatedAsync($"select poolid from draftcontest where poolid = {poolId} for update");
            return tx;
        }

        /// <summary>Npgsql legacy timestamp mode reads timestamptz as Local kind; normalize before any arithmetic.</summary>
        internal static DateTime AsUtc(DateTime d) => d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : d.ToUniversalTime();
        internal static DateTime? AsUtc(DateTime? d) => d == null ? null : AsUtc(d.Value);

        private TimeZoneInfo Tz(DraftContest c)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(c.TimeZone); }
            catch (Exception) { return TimeZoneInfo.Utc; }
        }

        private DateTime? _pendingWake;

        private void StartClock(DraftContest c, DateTime now, TimeSpan? duration = null)
        {
            c.ClockStartedAt = now;
            c.ClockExpiresAt = PickClock.Deadline(now, duration ?? TimeSpan.FromMinutes(c.PickClockMinutes), c.QuietStart, c.QuietEnd, Tz(c));
            c.PausedRemainingSec = null;
            QueueWake(c.ClockExpiresAt.Value);
        }

        /// <summary>
        /// Clock for whoever is now on the clock. Autodraft members get a deadline of now (ignores quiet hours), so the
        /// clock worker picks for them right away: no extra timer or polling, same path as an expired clock.
        /// </summary>
        private void ArmClock(Loaded l, DateTime now, TimeSpan? duration = null)
        {
            var c = l.Contest;
            if (l.OnTheClock() is { AutoDraft: true })
            {
                c.ClockStartedAt = now;
                c.ClockExpiresAt = now;
                c.PausedRemainingSec = null;
                QueueWake(now);
            }
            else StartClock(c, now, duration);
        }

        private void QueueWake(DateTime dueUtc) => _pendingWake = _pendingWake == null || dueUtc < _pendingWake ? dueUtc : _pendingWake;

        /// <summary>
        /// Tell the clock worker after commit: a wake before commit would read the old deadline and, for an
        /// autodraft deadline of "now", sleep until the old one.
        /// </summary>
        private void FlushWake()
        {
            if (_pendingWake is DateTime due) _clock?.Schedule(due);
            _pendingWake = null;
        }

        private void Audit(int poolId, MsdActor actor, string action, object payload) =>
            _db.GameAuditLogs.Add(new GameAuditLog
            {
                PoolId = poolId,
                ActorOwnerId = actor.IsSystem ? null : actor.OwnerId,
                Action = action,
                Payload = JsonSerializer.Serialize(payload),
                CreatedAt = _now()
            });

        private static bool IsUniqueViolation(DbUpdateException e) =>
            e.InnerException is PostgresException pg && pg.SqlState == PostgresErrorCodes.UniqueViolation;

        // ───────── Reads ─────────

        public async Task<MsdResult> GetState(int poolId, MsdActor? viewer)
        {
            var l = await Load(poolId);
            if (l == null) return MsdResult.NotFound();
            return MsdResult.Success(await BuildState(l, viewer));
        }

        public async Task<MsdResult> GetField(int poolId)
        {
            var l = await Load(poolId);
            if (l == null) return MsdResult.NotFound();
            return MsdResult.Success(l.Field.OrderByDescending(f => f.TitleProb ?? -1m).ThenBy(f => f.DefaultRank ?? int.MaxValue).ThenBy(f => f.Name).ToList());
        }

        private async Task<DraftStateDto> BuildState(Loaded l, MsdActor? viewer)
        {
            var c = l.Contest;
            var ownerIds = l.Members.SelectMany(m => m.ManagerIds).Distinct().ToList();
            var owners = await _db.Owners.Where(o => ownerIds.Contains(o.Ownerid))
                .Select(o => new { o.Ownerid, o.Displayname, o.Ownername, o.Avatar }).ToListAsync();
            var ownerById = owners.ToDictionary(o => o.Ownerid);
            var nameById = owners.ToDictionary(o => o.Ownerid, o => o.Displayname ?? o.Ownername ?? $"Owner {o.Ownerid}");
            var seasonIds = l.Seasons.Select(s => s.SeasonId).ToList();
            var seasons = await _db.SportSeasons.Where(s => seasonIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id);
            var fieldById = l.Field.GroupBy(f => f.CompetitorId).ToDictionary(g => g.Key, g => g.First());
            var onClock = c.Status is MsdConstants.Status.Drafting or MsdConstants.Status.Paused ? l.OnTheClock() : null;
            var me = viewer == null ? null : l.Members.FirstOrDefault(m => m.IsManagedBy(viewer.OwnerId));
            var total = SnakeOrder.TotalPicks(Math.Max(l.Members.Count, 1), c.Rounds);

            var state = new DraftStateDto
            {
                PoolId = c.PoolId,
                Name = l.Pool.Name,
                Year = l.Pool.Year,
                Status = c.Status,
                Rounds = c.Rounds,
                CurrentPick = c.CurrentPick,
                TotalPicks = l.Members.Count == 0 ? 0 : total,
                CurrentRound = onClock == null ? null : SnakeOrder.SlotFor(c.CurrentPick, l.Members.Count).Round,
                OnTheClockPoolUserId = onClock?.Id,
                ClockStartedAt = AsUtc(c.ClockStartedAt),
                ClockExpiresAt = AsUtc(c.ClockExpiresAt),
                PausedRemainingSec = c.PausedRemainingSec,
                PickClockMinutes = c.PickClockMinutes,
                QuietStart = c.QuietStart?.ToString("HH:mm"),
                QuietEnd = c.QuietEnd?.ToString("HH:mm"),
                TimeZone = c.TimeZone,
                UndraftedPenalty = c.UndraftedPenalty,
                ServerNow = _now(),
                ViewerPoolUserId = me?.Id,
                ViewerIsCommissioner = me != null && me.IsCommissionerFor(viewer!.OwnerId),
                ViewerIsAdmin = viewer?.IsAdmin ?? false,
                MyQueue = me == null ? new() : me.DraftQueue.Where(id => !l.Snapshot.IsTaken(id)).ToList(),
                MyAutoDraft = me?.AutoDraft ?? false,
                Members = l.Members.OrderBy(m => m.DraftSlot ?? int.MaxValue).ThenBy(m => m.Id).Select(m => new DraftMemberDto
                {
                    PoolUserId = m.Id,
                    OwnerId = m.OwnerId,
                    DisplayName = m.TeamName(nameById),
                    Avatar = ownerById.TryGetValue(m.OwnerId, out var o2) ? o2.Avatar : null,
                    CoManagers = m.CoManagerIds.Select(id => new CoManagerDto { OwnerId = id, DisplayName = nameById.GetValueOrDefault(id, $"Owner {id}") }).ToList(),
                    Slot = m.DraftSlot,
                    IsCommissioner = m.IsCommissioner,
                    AutoDraft = m.AutoDraft,
                    PicksMade = l.Snapshot.PicksMade(m.Id),
                    Unfilled = l.Snapshot.Unfilled(m.Id).ToDictionary(kv => kv.Key, kv => kv.Value)
                }).ToList(),
                Leagues = l.Seasons.Select(s =>
                {
                    var lg = l.Leagues.First(x => x.Id == s.SportLeagueId);
                    var ss = seasons.TryGetValue(s.SeasonId, out var x2) ? x2 : null;
                    return new DraftLeagueDto
                    {
                        SportLeagueId = lg.Id,
                        Code = lg.Code,
                        Name = lg.Name,
                        Logo = lg.Logo,
                        SortOrder = lg.SortOrder,
                        SeasonId = s.SeasonId,
                        SeasonLabel = ss?.Label ?? "",
                        SeasonStatus = ss?.Status ?? "",
                        StartsOn = ss?.StartsOn,
                        EndsOn = ss?.EndsOn,
                        MinPicks = s.MinPicks,
                        FieldSize = l.Field.Count(f => f.SportLeagueId == lg.Id),
                        Available = l.Snapshot.Available(lg.Id),
                        ScoringMethod = lg.ScoringMethod
                    };
                }).OrderBy(x => x.SortOrder).ThenBy(x => x.Code).ToList(),
                Picks = l.Picks.Select(p => new DraftPickDto
                {
                    OverallPick = p.OverallPick,
                    Round = p.Round,
                    PoolUserId = p.PoolUserId,
                    SportLeagueId = p.SportLeagueId,
                    SeasonId = p.SeasonId,
                    CompetitorId = p.CompetitorId,
                    CompetitorName = fieldById.TryGetValue(p.CompetitorId, out var f) ? f.Name : $"#{p.CompetitorId}",
                    Abbrev = fieldById.TryGetValue(p.CompetitorId, out var f2) ? f2.Abbrev : null,
                    Logo = fieldById.TryGetValue(p.CompetitorId, out var f3) ? f3.Logo : null,
                    IsAutopick = p.IsAutopick,
                    ByCommissioner = p.MadeByOwnerId != null,
                    PickedAt = AsUtc(p.PickedAt)
                }).ToList()
            };
            if (onClock != null)
                state.OnClockLegality = l.Seasons.ToDictionary(s => s.SportLeagueId,
                    s => PickValidator.ValidateLeague(l.Snapshot, onClock.Id, s.SportLeagueId).Reason);
            return state;
        }

        // ───────── Picks ─────────

        public async Task<MsdResult> MakePick(int poolId, MsdActor actor, MakePickRequest req)
        {
            await using var tx = await LockAsync(poolId);
            var l = await Load(poolId);
            if (l == null) return MsdResult.NotFound();
            var c = l.Contest;
            if (c.Status != MsdConstants.Status.Drafting) return MsdResult.Conflict($"Draft is {c.Status}.");
            if (req.OverallPick != c.CurrentPick) return MsdResult.Conflict("That pick was already made. Refreshing.");
            var onClock = l.OnTheClock();
            if (onClock == null) return MsdResult.Conflict("Draft order is not set.");

            var isSelf = onClock.IsManagedBy(actor.OwnerId);
            if (!isSelf && !CanCommish(l, actor)) return MsdResult.Forbidden("It's not your pick.");

            var result = await Commit(l, onClock, req.CompetitorId, isAutopick: false, madeBy: isSelf ? null : actor.OwnerId, actor);
            if (!result.Ok) { _pendingWake = null; return result; }
            if (tx != null) await tx.CommitAsync();
            FlushWake();
            await AfterPick(l, onClock, req.CompetitorId, isAutopick: false);
            return result;
        }

        public async Task<bool> AutopickIfExpired(int poolId, DateTime nowUtc)
        {
            await using var tx = await LockAsync(poolId);
            var l = await Load(poolId);
            if (l == null) return false;
            var c = l.Contest;
            if (c.Status != MsdConstants.Status.Drafting || c.ClockExpiresAt == null || AsUtc(c.ClockExpiresAt.Value) > AsUtc(nowUtc)) return false;
            var onClock = l.OnTheClock();
            if (onClock == null) return false;
            var (choice, fromQueue) = QueuePicker.Choose(l.Snapshot, onClock.Id, onClock.DraftQueue);
            if (choice == null)
            {
                _logger.LogError("Autopick found no legal pick for pool {PoolId} pick {Pick}", poolId, c.CurrentPick);
                return false;
            }
            var result = await Commit(l, onClock, choice.CompetitorId, isAutopick: true, madeBy: null, MsdActor.System,
                source: fromQueue ? "queue" : (onClock.AutoDraft ? "autodraft" : "auto"));
            if (!result.Ok) { _pendingWake = null; return false; }
            if (tx != null) await tx.CommitAsync();
            FlushWake();
            await AfterPick(l, onClock, choice.CompetitorId, isAutopick: true);
            return true;
        }

        private async Task<MsdResult> Commit(Loaded l, PoolUser picker, int competitorId, bool isAutopick, int? madeBy, MsdActor actor, string? source = null)
        {
            var c = l.Contest;
            var check = PickValidator.Validate(l.Snapshot, picker.Id, competitorId);
            if (!check.Ok) return MsdResult.BadRequest(check.Reason!);

            var entry = l.Field.First(f => f.CompetitorId == competitorId);
            var (round, _) = SnakeOrder.SlotFor(c.CurrentPick, l.Members.Count);
            var now = _now();
            _db.DraftPicks.Add(new DraftPick
            {
                PoolId = c.PoolId,
                OverallPick = c.CurrentPick,
                Round = round,
                PoolUserId = picker.Id,
                SportLeagueId = entry.SportLeagueId,
                SeasonId = entry.SeasonId,
                CompetitorId = competitorId,
                IsAutopick = isAutopick,
                MadeByOwnerId = madeBy,
                PickedAt = now
            });
            // co-owned entry: record which co-manager made the pick (the pick itself is the entry's own)
            var byCoManager = !isAutopick && madeBy == null && picker.CoManagerIds.Contains(actor.OwnerId);
            if (madeBy != null || isAutopick || byCoManager)
                Audit(c.PoolId, actor, isAutopick ? "draft.autopick" : byCoManager ? "draft.pick-by-comanager" : "draft.pick-for-member",
                    new { overallPick = c.CurrentPick, pooluserid = picker.Id, competitorId, source });

            var total = SnakeOrder.TotalPicks(l.Members.Count, c.Rounds);
            c.CurrentPick++;
            if (c.CurrentPick > total)
            {
                c.Status = MsdConstants.Status.Drafted;
                c.ClockStartedAt = null;
                c.ClockExpiresAt = null;
            }
            else ArmClock(l, now);

            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException e) when (IsUniqueViolation(e))
            {
                return MsdResult.Conflict("That pick was just taken. Refreshing.");
            }
            return MsdResult.Success(new { overallPick = c.CurrentPick - 1, competitorId });
        }

        private async Task AfterPick(Loaded l, PoolUser picker, int competitorId, bool isAutopick)
        {
            await _notifier.DraftChanged(l.Contest.PoolId);
            if (string.IsNullOrWhiteSpace(l.Contest.GroupMeBotId)) return;
            try
            {
                var fresh = await Load(l.Contest.PoolId);
                if (fresh == null) return;
                var names = await OwnerNames(fresh.Members.SelectMany(m => m.ManagerIds));
                var entry = l.Field.First(f => f.CompetitorId == competitorId);
                var league = l.Leagues.First(x => x.Id == entry.SportLeagueId);
                var msg = $"{picker.TeamName(names)} {(isAutopick ? "was autopicked" : "took")} {entry.Name} ({league.Code}).";
                var next = fresh.OnTheClock();
                if (fresh.Contest.Status == MsdConstants.Status.Drafted) msg += " The draft is complete!";
                else if (next != null && fresh.Contest.ClockExpiresAt != null)
                    msg += $" {next.TeamName(names)} is on the clock until {FormatLocal(fresh.Contest, fresh.Contest.ClockExpiresAt.Value)}.";
                await _notifier.GroupMe(l.Contest.GroupMeBotId, msg);
            }
            catch (Exception e) { _logger.LogWarning(e, "Pick GroupMe message failed"); }
        }

        private async Task<Dictionary<int, string>> OwnerNames(IEnumerable<int> ownerIds)
        {
            var ids = ownerIds.ToList();
            return await _db.Owners.Where(o => ids.Contains(o.Ownerid))
                .ToDictionaryAsync(o => o.Ownerid, o => o.Displayname ?? o.Ownername ?? $"Owner {o.Ownerid}");
        }

        private string FormatLocal(DraftContest c, DateTime utc)
        {
            var tz = Tz(c);
            var local = TimeZoneInfo.ConvertTimeFromUtc(AsUtc(utc), tz);
            var abbr = c.TimeZone switch
            {
                "America/New_York" => "ET",
                "America/Chicago" => "CT",
                "America/Denver" => "MT",
                "America/Los_Angeles" => "PT",
                _ => c.TimeZone
            };
            return $"{local:ddd h:mm tt} {abbr}";
        }

        // ───────── Commissioner tools ─────────

        public async Task<MsdResult> SetOrder(int poolId, MsdActor actor, SetOrderRequest req)
        {
            await using var tx = await LockAsync(poolId);
            var l = await Load(poolId);
            if (l == null) return MsdResult.NotFound();
            if (!CanCommish(l, actor)) return MsdResult.Forbidden();
            if (l.Contest.Status != MsdConstants.Status.Setup) return MsdResult.Conflict("Draft order can only change before the draft starts.");

            List<int> order;
            if (req.Random) order = l.Members.Select(m => m.Id).OrderBy(_ => Random.Shared.Next()).ToList();
            else
            {
                order = req.PoolUserIds;
                if (order.Count != l.Members.Count || !order.ToHashSet().SetEquals(l.Members.Select(m => m.Id)))
                    return MsdResult.BadRequest("Order must list every member exactly once.");
            }

            // Two saves so the partial unique index on (poolid, draftslot) never sees a duplicate mid-update.
            foreach (var m in l.Members) m.DraftSlot = null;
            await _db.SaveChangesAsync();
            for (var i = 0; i < order.Count; i++) l.Members.First(m => m.Id == order[i]).DraftSlot = i + 1;
            Audit(poolId, actor, "draft.set-order", new { random = req.Random, order });
            await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            await _notifier.DraftChanged(poolId);
            return MsdResult.Success(order);
        }

        public async Task<MsdResult> Start(int poolId, MsdActor actor)
        {
            await using var tx = await LockAsync(poolId);
            var l = await Load(poolId);
            if (l == null) return MsdResult.NotFound();
            if (!CanCommish(l, actor)) return MsdResult.Forbidden();
            var c = l.Contest;
            if (c.Status != MsdConstants.Status.Setup) return MsdResult.Conflict($"Draft is already {c.Status}.");
            if (l.Members.Count == 0) return MsdResult.BadRequest("No members yet.");
            var slots = l.Members.Select(m => m.DraftSlot).ToList();
            if (slots.Any(s => s == null) || !slots.Select(s => s!.Value).OrderBy(s => s).SequenceEqual(Enumerable.Range(1, l.Members.Count)))
                return MsdResult.BadRequest("Set the draft order first.");
            var errors = PickValidator.ValidateSetup(l.Members.Count, c.Rounds,
                l.Seasons.Select(s => new DraftLeagueRequirement(s.SportLeagueId, s.MinPicks)),
                l.Snapshot.Field);
            if (errors.Count > 0) return MsdResult.BadRequest(string.Join(" ", errors));

            c.Status = MsdConstants.Status.Drafting;
            c.CurrentPick = 1;
            ArmClock(l, _now());
            Audit(poolId, actor, "draft.start", new { members = l.Members.Count, c.Rounds });
            await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            FlushWake();
            await _notifier.DraftChanged(poolId);
            var names = await OwnerNames(l.Members.SelectMany(m => m.ManagerIds));
            var first = l.OnTheClock();
            if (first != null)
                await _notifier.GroupMe(c.GroupMeBotId,
                    $"The {l.Pool.Name} draft is live! {first.TeamName(names)} is on the clock until {FormatLocal(c, c.ClockExpiresAt!.Value)}.");
            return MsdResult.Success();
        }

        public async Task<MsdResult> Pause(int poolId, MsdActor actor)
        {
            await using var tx = await LockAsync(poolId);
            var l = await Load(poolId);
            if (l == null) return MsdResult.NotFound();
            if (!CanCommish(l, actor)) return MsdResult.Forbidden();
            var c = l.Contest;
            if (c.Status != MsdConstants.Status.Drafting) return MsdResult.Conflict("Draft isn't running.");
            var now = _now();
            c.PausedRemainingSec = c.ClockExpiresAt == null ? c.PickClockMinutes * 60 : Math.Max(60, (int)(AsUtc(c.ClockExpiresAt.Value) - now).TotalSeconds);
            c.ClockExpiresAt = null;
            c.Status = MsdConstants.Status.Paused;
            Audit(poolId, actor, "draft.pause", new { c.CurrentPick, c.PausedRemainingSec });
            await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            await _notifier.DraftChanged(poolId);
            return MsdResult.Success();
        }

        public async Task<MsdResult> Resume(int poolId, MsdActor actor)
        {
            await using var tx = await LockAsync(poolId);
            var l = await Load(poolId);
            if (l == null) return MsdResult.NotFound();
            if (!CanCommish(l, actor)) return MsdResult.Forbidden();
            var c = l.Contest;
            if (c.Status != MsdConstants.Status.Paused) return MsdResult.Conflict("Draft isn't paused.");
            var remaining = TimeSpan.FromSeconds(c.PausedRemainingSec ?? c.PickClockMinutes * 60);
            c.Status = MsdConstants.Status.Drafting;
            ArmClock(l, _now(), remaining);
            Audit(poolId, actor, "draft.resume", new { c.CurrentPick, remainingSec = (int)remaining.TotalSeconds });
            await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            FlushWake();
            await _notifier.DraftChanged(poolId);
            return MsdResult.Success();
        }

        public async Task<MsdResult> Undo(int poolId, MsdActor actor)
        {
            await using var tx = await LockAsync(poolId);
            var l = await Load(poolId);
            if (l == null) return MsdResult.NotFound();
            if (!CanCommish(l, actor)) return MsdResult.Forbidden();
            var c = l.Contest;
            if (c.Status is not (MsdConstants.Status.Drafting or MsdConstants.Status.Paused or MsdConstants.Status.Drafted))
                return MsdResult.Conflict("Nothing to undo.");
            var last = l.Picks.OrderByDescending(p => p.OverallPick).FirstOrDefault();
            if (last == null) return MsdResult.Conflict("No picks yet.");

            _db.DraftPicks.Remove(last);
            c.CurrentPick = last.OverallPick;
            // otherwise autodraft would instantly re-make the pick that was just undone
            var back = l.OnTheClock();
            var autodraftOff = back is { AutoDraft: true };
            if (autodraftOff) back!.AutoDraft = false;
            if (c.Status == MsdConstants.Status.Paused) c.PausedRemainingSec = c.PickClockMinutes * 60;
            else
            {
                c.Status = MsdConstants.Status.Drafting;
                StartClock(c, _now());
            }
            Audit(poolId, actor, "draft.undo", new { last.OverallPick, last.PoolUserId, last.CompetitorId, last.IsAutopick, autodraftOff });
            await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            FlushWake();
            await _notifier.DraftChanged(poolId);
            return MsdResult.Success();
        }

        // ───────── Queue / autodraft (member's own) ─────────

        public const int MaxQueue = 60;

        /// <summary>
        /// Replace the caller's whole queue (client debounces edits into one call). 1 field check + 1 update.
        /// No broadcast: the queue is private and every broadcast makes every viewer refetch state.
        /// </summary>
        public async Task<MsdResult> SetQueue(int poolId, MsdActor actor, List<int> competitorIds)
        {
            var c = await _db.DraftContests.AsNoTracking().FirstOrDefaultAsync(x => x.PoolId == poolId);
            if (c == null) return MsdResult.NotFound();
            if (c.Status is MsdConstants.Status.Drafted or MsdConstants.Status.Final) return MsdResult.Conflict("The draft is over.");
            var me = await _db.PoolUsers.Where(pu => pu.PoolId == poolId).FirstOrDefaultAsync(PoolUser.ManagedBy(actor.OwnerId));
            if (me == null) return MsdResult.Forbidden("Join this pool first.");

            var ids = (competitorIds ?? new()).Distinct().ToList();
            if (ids.Count > MaxQueue) return MsdResult.BadRequest($"Queue is limited to {MaxQueue}.");
            if (ids.Count > 0)
            {
                var seasonIds = await _db.DraftContestSeasons.Where(s => s.PoolId == poolId).Select(s => s.SeasonId).ToListAsync();
                var inField = await _db.SeasonCompetitors.Where(sc => seasonIds.Contains(sc.SeasonId) && ids.Contains(sc.CompetitorId))
                    .Select(sc => sc.CompetitorId).Distinct().ToListAsync();
                var bad = ids.Except(inField).ToList();
                if (bad.Count > 0) return MsdResult.BadRequest("Some of those aren't draftable in this pool.");
            }
            me.DraftQueue = ids;
            await _db.SaveChangesAsync();
            return MsdResult.Success(ids);
        }

        public async Task<MsdResult> SetAutoDraft(int poolId, MsdActor actor, bool on)
        {
            await using var tx = await LockAsync(poolId);
            var l = await Load(poolId);
            if (l == null) return MsdResult.NotFound();
            var me = l.Members.FirstOrDefault(m => m.IsManagedBy(actor.OwnerId));
            if (me == null) return MsdResult.Forbidden("Join this pool first.");
            if (l.Contest.Status is MsdConstants.Status.Drafted or MsdConstants.Status.Final) return MsdResult.Conflict("The draft is over.");
            if (me.AutoDraft == on) return MsdResult.Success(new { autoDraft = on });
            me.AutoDraft = on;
            // already on the clock → pick now
            if (on && l.Contest.Status == MsdConstants.Status.Drafting && l.OnTheClock()?.Id == me.Id) ArmClock(l, _now());
            Audit(poolId, actor, on ? "draft.autodraft-on" : "draft.autodraft-off", new { pooluserid = me.Id });
            await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            FlushWake();
            await _notifier.DraftChanged(poolId);
            return MsdResult.Success(new { autoDraft = on });
        }

        public async Task<MsdResult> ReplaceMember(int poolId, int poolUserId, MsdActor actor, ReplaceMemberRequest req)
        {
            await using var tx = await LockAsync(poolId);
            var l = await Load(poolId);
            if (l == null) return MsdResult.NotFound();
            if (!CanCommish(l, actor)) return MsdResult.Forbidden();
            var member = l.Members.FirstOrDefault(m => m.Id == poolUserId);
            if (member == null) return MsdResult.NotFound("Member not found.");
            if (!await _db.Owners.AnyAsync(o => o.Ownerid == req.NewOwnerId)) return MsdResult.BadRequest("That user doesn't exist.");
            if (l.Members.Any(m => m.IsManagedBy(req.NewOwnerId))) return MsdResult.Conflict("That user is already in this pool.");
            var oldOwner = member.OwnerId;
            member.OwnerId = req.NewOwnerId;
            Audit(poolId, actor, "draft.replace-member", new { poolUserId, oldOwner, newOwner = req.NewOwnerId });
            await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            await _notifier.DraftChanged(poolId);
            return MsdResult.Success();
        }

        public async Task<MsdResult> UpdateSettings(int poolId, MsdActor actor, PoolSettingsRequest req)
        {
            await using var tx = await LockAsync(poolId);
            var l = await Load(poolId);
            if (l == null) return MsdResult.NotFound();
            if (!CanCommish(l, actor)) return MsdResult.Forbidden();
            var c = l.Contest;
            var setup = c.Status == MsdConstants.Status.Setup;
            var before = new { c.Rounds, c.PickClockMinutes, c.QuietStart, c.QuietEnd, c.TimeZone, c.PlacementTableId, c.UndraftedPenalty, l.Pool.Name };

            if (!string.IsNullOrWhiteSpace(req.Name)) l.Pool.Name = req.Name.Trim();
            if (req.PickClockMinutes is int mins)
            {
                if (mins < 1 || mins > 7 * 24 * 60) return MsdResult.BadRequest("Pick clock must be 1 minute to 7 days.");
                c.PickClockMinutes = mins;
            }
            if (req.QuietStart != null || req.QuietEnd != null)
            {
                if (!TryTime(req.QuietStart, out var qs) || !TryTime(req.QuietEnd, out var qe)) return MsdResult.BadRequest("Quiet hours must be HH:mm.");
                if ((qs == null) != (qe == null)) return MsdResult.BadRequest("Set both quiet-hours bounds or neither.");
                c.QuietStart = qs;
                c.QuietEnd = qe;
            }
            if (!string.IsNullOrWhiteSpace(req.TimeZone))
            {
                try { TimeZoneInfo.FindSystemTimeZoneById(req.TimeZone); }
                catch (Exception) { return MsdResult.BadRequest("Unknown time zone."); }
                c.TimeZone = req.TimeZone;
            }
            // Scoring rule; changeable any time (standings are computed on read), audited below.
            if (req.UndraftedPenalty is bool pen) c.UndraftedPenalty = pen;
            if (req.GroupMeBotId != null) c.GroupMeBotId = string.IsNullOrWhiteSpace(req.GroupMeBotId) ? null : req.GroupMeBotId.Trim();

            if (req.Rounds != null || req.PlacementTableId != null || req.Leagues != null)
            {
                if (!setup) return MsdResult.Conflict("Rounds, points table and sports can only change before the draft starts.");
                if (req.Rounds is int r)
                {
                    if (r < 1 || r > 40) return MsdResult.BadRequest("Rounds must be 1–40.");
                    c.Rounds = r;
                }
                if (req.PlacementTableId is int tid)
                {
                    if (!await _db.ScoringTables.AnyAsync(t => t.Id == tid && t.Kind == "placement")) return MsdResult.BadRequest("Unknown points table.");
                    c.PlacementTableId = tid;
                }
                foreach (var lg in req.Leagues ?? new List<PoolLeagueSetting>())
                {
                    var existing = l.Seasons.FirstOrDefault(s => s.SportLeagueId == lg.SportLeagueId);
                    if (lg.Remove)
                    {
                        if (existing != null) _db.DraftContestSeasons.Remove(existing);
                        continue;
                    }
                    if (!await _db.SportSeasons.AnyAsync(s => s.Id == lg.SeasonId && s.SportLeagueId == lg.SportLeagueId))
                        return MsdResult.BadRequest($"Season {lg.SeasonId} doesn't belong to league {lg.SportLeagueId}.");
                    if (lg.MinPicks < 0) return MsdResult.BadRequest("Min picks can't be negative.");
                    if (existing == null)
                        _db.DraftContestSeasons.Add(new DraftContestSeason { PoolId = poolId, SportLeagueId = lg.SportLeagueId, SeasonId = lg.SeasonId, MinPicks = lg.MinPicks });
                    else { existing.SeasonId = lg.SeasonId; existing.MinPicks = lg.MinPicks; }
                }
            }
            Audit(poolId, actor, "pool.settings", new { before, request = req });
            await _db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            await _notifier.DraftChanged(poolId);
            return MsdResult.Success();
        }

        private static bool TryTime(string? s, out TimeOnly? t)
        {
            t = null;
            if (string.IsNullOrWhiteSpace(s)) return true;
            if (TimeOnly.TryParse(s, out var v)) { t = v; return true; }
            return false;
        }
    }
}
