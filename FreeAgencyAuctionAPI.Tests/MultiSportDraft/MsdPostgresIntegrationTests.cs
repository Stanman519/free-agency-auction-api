using System;
using System.Linq;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.MultiSportDraft;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.MultiSportDraft
{
    /// <summary>Runs only when MSD_PG is set (a throwaway Postgres with SQL/2027-01-all-sport-draft*.sql applied).</summary>
    public sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MSD_PG")))
                Skip = "Set MSD_PG to a throwaway Postgres connection string to run.";
        }
    }

    /// <summary>
    /// Verifies what InMemory can't: real column mappings, the draftcontest row lock and unique constraints
    /// under concurrent picks (two members racing, a pick racing the clock).
    /// </summary>
    public class MsdPostgresIntegrationTests
    {
        // Match production (Program.cs): legacy timestamp mode.
        static MsdPostgresIntegrationTests() => AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

        private static AuctionContext Ctx() =>
            new(new DbContextOptionsBuilder<AuctionContext>().UseNpgsql(Environment.GetEnvironmentVariable("MSD_PG")).Options);

        private static (MsdDraftService draft, MsdPoolService pools, MsdResultsService results, AuctionContext db) Services(Func<DateTime>? now = null)
        {
            var db = Ctx();
            var n = new Mock<IMsdNotifier>().Object;
            return (new MsdDraftService(db, n, NullLogger<MsdDraftService>.Instance, now ?? (() => DateTime.UtcNow)),
                new MsdPoolService(db, n),
                new MsdResultsService(db, n, NullLogger<MsdResultsService>.Instance), db);
        }

        /// <summary>Cleanup truncates draft/result tables. Refuse to touch a DB that has real owners (Neon prod/dev).</summary>
        private static async Task AssertThrowaway(AuctionContext db)
        {
            var realOwners = await db.Owners.CountAsync(o => !(o.Displayname ?? "").StartsWith("msdtest"));
            if (realOwners > 0)
                throw new InvalidOperationException(
                    $"MSD_PG points at a database with {realOwners} real owners. These tests truncate draft/result tables; use a throwaway Postgres.");
        }

        private static async Task<(int poolId, int[] owners)> Setup()
        {
            using var db = Ctx();
            await AssertThrowaway(db);
            await db.Database.ExecuteSqlRawAsync("truncate draftpick, gameauditlog, draftcontestseason, draftcontest, seasonplacement, seasonelimination, eventresult restart identity cascade");
            await db.Database.ExecuteSqlRawAsync(
                "delete from pooluser where poolid in (select id from pool where type = 'all-sport-draft'); " +
                "delete from pool where type = 'all-sport-draft'; delete from owner where displayname like 'msdtest%'");
            var owners = new[] { "msdtest-admin", "msdtest-b", "msdtest-c" }.Select((n, i) => new global::FreeAgencyAuctionAPI.Models.OwnerEntity
            {
                Displayname = n, Ownername = n, authid = $"auth0|{n}", Avatar = "", Premium = i == 0, PasswordHash = "", StreamToken = ""
            }).ToList();
            db.Owners.AddRange(owners);
            await db.SaveChangesAsync();
            var ids = owners.Select(o => o.Ownerid).ToArray();

            var (draft, pools, _, sdb) = Services();
            await using var _d = sdb;
            var admin = new MsdActor(ids[0], true);
            var created = await pools.Create(admin, new CreatePoolRequest { Name = "PG pool", Year = 2027, Rounds = 12 });
            Assert.True(created.Ok, created.Error);
            var poolId = sdb.DraftContests.OrderByDescending(c => c.PoolId).First().PoolId;
            var code = sdb.DraftContests.Single(c => c.PoolId == poolId).JoinCode;
            Assert.True((await pools.Join(new MsdActor(ids[1], false), code)).Ok);
            Assert.True((await pools.Join(new MsdActor(ids[2], false), code)).Ok);
            var order = sdb.PoolUsers.Where(p => p.PoolId == poolId).OrderBy(p => p.OwnerId).Select(p => p.Id).ToList();
            var set = await draft.SetOrder(poolId, admin, new SetOrderRequest { PoolUserIds = order });
            Assert.True(set.Ok, set.Error);
            var start = await draft.Start(poolId, admin);
            Assert.True(start.Ok, start.Error);
            return (poolId, ids);
        }

        private static async Task<int> AnyLegalCompetitor(int poolId, int poolUserOwnerId)
        {
            var (draft, _, _, db) = Services();
            await using var _d = db;
            var state = (DraftStateDto)(await draft.GetState(poolId, new MsdActor(poolUserOwnerId, true))).Data!;
            var legalLeague = state.OnClockLegality.First(kv => kv.Value == null).Key;
            var taken = state.Picks.Select(p => p.CompetitorId).ToHashSet();
            var field = (System.Collections.Generic.List<FieldCompetitorDto>)(await draft.GetField(poolId)).Data!;
            return field.First(f => f.SportLeagueId == legalLeague && !taken.Contains(f.CompetitorId)).CompetitorId;
        }

        [PostgresFact]
        public async Task Queue_int_array_round_trips_and_autodraft_picks_from_it_under_the_lock()
        {
            var (poolId, owners) = await Setup();
            var (draft, _, _, db) = Services();
            await using var _d = db;
            var a = new MsdActor(owners[0], true);
            var q = (await draft.GetField(poolId)).Data as System.Collections.Generic.List<FieldCompetitorDto>;
            var wanted = q!.Where(f => f.SportLeagueId == q![0].SportLeagueId).Skip(3).Take(3).Select(f => f.CompetitorId).ToList();
            Assert.True((await draft.SetQueue(poolId, a, wanted)).Ok);

            await using (var fresh = Ctx())
                Assert.Equal(wanted, fresh.PoolUsers.Single(p => p.PoolId == poolId && p.OwnerId == owners[0]).DraftQueue);

            // admin is on the clock (pick 1): turning autodraft on arms the clock to now; the worker path picks queue #1
            Assert.True((await draft.SetAutoDraft(poolId, a, true)).Ok);
            var (draft2, _, _, db2) = Services();
            await using var _d2 = db2;
            Assert.True(await draft2.AutopickIfExpired(poolId, DateTime.UtcNow.AddSeconds(1)));
            await using var check = Ctx();
            var pick = check.DraftPicks.Single(p => p.PoolId == poolId && p.OverallPick == 1);
            Assert.Equal(wanted[0], pick.CompetitorId);
            Assert.True(pick.IsAutopick);
        }

        [PostgresFact]
        public async Task CoManager_int_array_queries_translate_and_round_trip()
        {
            var (poolId, owners) = await Setup();
            int dan;
            await using (var odb = Ctx())
            {
                var o = new global::FreeAgencyAuctionAPI.Models.OwnerEntity { Displayname = "msdtest-d", Ownername = "msdtest-d", authid = "auth0|msdtest-d", Avatar = "", PasswordHash = "", StreamToken = "" };
                odb.Owners.Add(o);
                await odb.SaveChangesAsync();
                dan = o.Ownerid;
            }
            var (draft, pools, _, db) = Services();
            await using var _d = db;
            var bobEntry = db.PoolUsers.Single(p => p.PoolId == poolId && p.OwnerId == owners[1]).Id;
            var add = await pools.AddCoManager(poolId, bobEntry, dan, new MsdActor(owners[0], true));
            Assert.True(add.Ok, add.Error);

            await using (var fresh = Ctx())
            {
                Assert.Equal(new System.Collections.Generic.List<int> { dan }, fresh.PoolUsers.Single(p => p.Id == bobEntry).CoManagerIds);
                // the server-side filter used by the controller / queue / join
                Assert.True(await fresh.PoolUsers.Where(p => p.PoolId == poolId).AnyAsync(PoolUser.ManagedBy(dan)));
                Assert.False(await fresh.PoolUsers.Where(p => p.PoolId == poolId).AnyAsync(PoolUser.ManagedBy(-1)));
            }
            var d = new MsdActor(dan, false);
            var mine = (System.Collections.Generic.List<PoolSummaryDto>)(await pools.MyPools(d)).Data!;
            Assert.Equal(bobEntry, mine.Single(p => p.PoolId == poolId).MyPoolUserId);
            var code = db.DraftContests.Single(c => c.PoolId == poolId).JoinCode;
            Assert.True((await pools.Join(d, code)).Ok);
            Assert.Equal(3, db.PoolUsers.Count(p => p.PoolId == poolId));
            Assert.True((await draft.SetQueue(poolId, d, new System.Collections.Generic.List<int>())).Ok);
        }

        [PostgresFact]
        public async Task Concurrent_picks_for_the_same_slot_only_one_wins()
        {
            var (poolId, owners) = await Setup();
            var comp = await AnyLegalCompetitor(poolId, owners[0]);
            var a = Services(); var b = Services();
            await using var _a = a.db; await using var _b = b.db;
            // Admin (on the clock) and admin-as-commish race the same pick number with different/same competitors.
            var t1 = a.draft.MakePick(poolId, new MsdActor(owners[0], true), new MakePickRequest { OverallPick = 1, CompetitorId = comp });
            var t2 = b.draft.MakePick(poolId, new MsdActor(owners[0], true), new MakePickRequest { OverallPick = 1, CompetitorId = comp });
            var results = await Task.WhenAll(t1, t2);
            Assert.Equal(1, results.Count(r => r.Ok));
            Assert.Equal(409, results.Single(r => !r.Ok).Status);
            await using var db = Ctx();
            Assert.Equal(1, await db.DraftPicks.CountAsync(p => p.PoolId == poolId));
            Assert.Equal(2, (await db.DraftContests.SingleAsync(c => c.PoolId == poolId)).CurrentPick);
        }

        [PostgresFact]
        public async Task Pick_racing_the_clock_produces_exactly_one_pick()
        {
            var (poolId, owners) = await Setup();
            var comp = await AnyLegalCompetitor(poolId, owners[0]);
            await using (var expire = Ctx())
                await expire.Database.ExecuteSqlInterpolatedAsync($"update draftcontest set clockexpiresat = now() - interval '1 minute' where poolid = {poolId}");
            var a = Services(); var clock = Services();
            await using var _a = a.db; await using var _c = clock.db;
            var manual = a.draft.MakePick(poolId, new MsdActor(owners[0], true), new MakePickRequest { OverallPick = 1, CompetitorId = comp });
            var auto = clock.draft.AutopickIfExpired(poolId, DateTime.UtcNow);
            await Task.WhenAll(manual, auto);
            await using var db = Ctx();
            Assert.Equal(1, await db.DraftPicks.CountAsync(p => p.PoolId == poolId && p.OverallPick == 1));
            Assert.True((await manual).Ok ^ await auto);
        }

        [PostgresFact]
        public async Task Results_round_trip_and_standings()
        {
            var (poolId, owners) = await Setup();
            var admin = new MsdActor(owners[0], true);
            var comp = await AnyLegalCompetitor(poolId, owners[0]);
            var s = Services();
            await using var _s = s.db;
            Assert.True((await s.draft.MakePick(poolId, admin, new MakePickRequest { OverallPick = 1, CompetitorId = comp })).Ok);
            var pick = await s.db.DraftPicks.SingleAsync(p => p.PoolId == poolId);
            var r = await s.results.UpsertElimination(admin, pick.SeasonId, comp, new EliminationRequest { IsChampion = true, DecidedOn = new DateOnly(2027, 6, 10) });
            if (await s.db.SportLeagues.AnyAsync(l => l.Id == pick.SportLeagueId && l.ScoringMethod == "bracket"))
            {
                Assert.True(r.Ok, r.Error);
                var home = (PoolHomeDto)(await s.pools.Home(poolId, admin)).Data!;
                Assert.Equal(80m, home.Standings.Single(x => x.OwnerId == owners[0]).Points);
                Assert.True((await s.results.DeleteElimination(admin, pick.SeasonId, comp)).Ok);
            }
            // Settings with TimeOnly round-trip, then pause/resume/undo on real rows.
            Assert.True((await s.draft.UpdateSettings(poolId, admin, new PoolSettingsRequest { QuietStart = "00:00", QuietEnd = "08:00", PickClockMinutes = 480 })).Ok);
            Assert.True((await s.draft.Pause(poolId, admin)).Ok);
            Assert.True((await s.draft.Resume(poolId, admin)).Ok);
            Assert.True((await s.draft.Undo(poolId, admin)).Ok);
            await using var db = Ctx();
            var c = await db.DraftContests.SingleAsync(x => x.PoolId == poolId);
            Assert.Equal(new TimeOnly(0, 0), c.QuietStart);
            Assert.Equal(1, c.CurrentPick);
            Assert.True(await db.GameAuditLogs.AnyAsync(a => a.PoolId == poolId && a.Action == "draft.undo"));
        }
    }
}
