using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.MultiSportDraft;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.MultiSportDraft
{
    /// <summary>Service flow on the InMemory provider (no row locks / unique indexes — those are verified on a Neon branch).</summary>
    public class MsdServiceTests
    {
        private const int Admin = 1, Bob = 2, Cat = 3, Dan = 4;
        private const int Year = 2027;

        private sealed class Harness
        {
            public AuctionContext Db = null!;
            public Mock<IMsdNotifier> Notifier = new();
            public DraftClockScheduler Clock = new();
            public DateTime Now = new(2027, 2, 15, 15, 0, 0, DateTimeKind.Utc);
            public MsdDraftService Draft = null!;
            public MsdPoolService Pools = null!;
            public MsdResultsService Results = null!;
            public int BigSeason, SmallSeason, GolfSeason, BigLeague = 1, SmallLeague = 2, GolfLeague = 3;
            public MsdActor A(int owner) => new(owner, owner == Admin);
        }

        private static Harness Build(string name, int bigTeams = 8, int smallTeams = 3)
        {
            var h = new Harness();
            h.Db = new AuctionContext(new DbContextOptionsBuilder<AuctionContext>().UseInMemoryDatabase(name).Options);
            var db = h.Db;
            foreach (var (id, n) in new[] { (Admin, "admin"), (Bob, "bob"), (Cat, "cat"), (Dan, "dan") })
                db.Owners.Add(new OwnerEntity { Ownerid = id, Displayname = n, authid = $"auth0|{n}", Avatar = "", Premium = id == Admin });

            db.SportLeagues.AddRange(
                new SportLeague { Id = 1, Code = "BIG", Name = "Big", ScoringMethod = "bracket", SortOrder = 1 },
                new SportLeague { Id = 2, Code = "SML", Name = "Small", ScoringMethod = "bracket", SortOrder = 2 },
                new SportLeague { Id = 3, Code = "GOLF", Name = "Golf", CompetitorType = "individual", ScoringMethod = "aggregate-events", SortOrder = 3 });
            db.ScoringTables.Add(new ScoringTable { Id = 1, Name = "Standard", Kind = "placement" });
            db.ScoringTables.Add(new ScoringTable { Id = 2, Name = "Golf", Kind = "subpoints" });
            foreach (var kv in Tables.Standard) db.ScoringTablePlaces.Add(new ScoringTablePlace { ScoringTableId = 1, Place = kv.Key, Points = kv.Value });
            foreach (var kv in Tables.GolfSub) db.ScoringTablePlaces.Add(new ScoringTablePlace { ScoringTableId = 2, Place = kv.Key, Points = kv.Value });

            h.BigSeason = 10; h.SmallSeason = 20; h.GolfSeason = 30;
            db.SportSeasons.AddRange(
                new SportSeason { Id = 10, SportLeagueId = 1, Label = "2027" },
                new SportSeason { Id = 20, SportLeagueId = 2, Label = "2027" },
                new SportSeason { Id = 30, SportLeagueId = 3, Label = "2027", SubPointTableId = 2 });
            void Comp(int id, int league, int season, int? rank)
            {
                db.Competitors.Add(new Competitor { Id = id, SportLeagueId = league, Name = $"C{id}" });
                db.SeasonCompetitors.Add(new SeasonCompetitor { SeasonId = season, CompetitorId = id, DefaultRank = rank });
            }
            for (var i = 1; i <= bigTeams; i++) Comp(100 + i, 1, 10, i);
            for (var i = 1; i <= smallTeams; i++) Comp(200 + i, 2, 20, i);
            for (var i = 1; i <= 10; i++) Comp(300 + i, 3, 30, i);
            db.SeasonRounds.AddRange(
                new SeasonRound { Id = 1, SeasonId = 10, Code = "F", Name = "Final", RoundOrder = 1, PlaceFrom = 2, PlaceTo = 2 },
                new SeasonRound { Id = 2, SeasonId = 10, Code = "SF", Name = "Semis", RoundOrder = 2, PlaceFrom = 3, PlaceTo = 4 });
            db.SeasonEvents.AddRange(
                new SeasonEvent { Id = 1, SeasonId = 30, Name = "Masters", EventOrder = 1 },
                new SeasonEvent { Id = 2, SeasonId = 30, Name = "PGA", EventOrder = 2 });
            db.ContestYearTemplates.AddRange(
                new ContestYearTemplate { Year = Year, SportLeagueId = 1, SeasonId = 10 },
                new ContestYearTemplate { Year = Year, SportLeagueId = 2, SeasonId = 20 },
                new ContestYearTemplate { Year = Year, SportLeagueId = 3, SeasonId = 30 });
            db.SaveChanges();

            h.Draft = new MsdDraftService(db, h.Notifier.Object, NullLogger<MsdDraftService>.Instance, () => h.Now, h.Clock);
            h.Pools = new MsdPoolService(db, h.Notifier.Object);
            h.Results = new MsdResultsService(db, h.Notifier.Object, NullLogger<MsdResultsService>.Instance);
            return h;
        }

        private static async Task<int> CreateStartedPool(Harness h, int rounds = 4)
        {
            var created = await h.Pools.Create(h.A(Admin), new CreatePoolRequest { Name = "Friends", Year = Year, Rounds = rounds });
            Assert.True(created.Ok, created.Error);
            var poolId = h.Db.DraftContests.Single().PoolId;
            var code = h.Db.DraftContests.Single().JoinCode;
            Assert.True((await h.Pools.Join(h.A(Bob), code)).Ok);
            Assert.True((await h.Pools.Join(h.A(Cat), code.ToLower())).Ok);
            var ids = h.Db.PoolUsers.Where(p => p.PoolId == poolId).OrderBy(p => p.OwnerId).Select(p => p.Id).ToList(); // admin, bob, cat
            Assert.True((await h.Draft.SetOrder(poolId, h.A(Admin), new SetOrderRequest { PoolUserIds = ids })).Ok);
            var start = await h.Draft.Start(poolId, h.A(Admin));
            Assert.True(start.Ok, start.Error);
            return poolId;
        }

        private static DraftStateDto State(Harness h, int poolId, int viewer = Admin) =>
            (DraftStateDto)h.Draft.GetState(poolId, h.A(viewer)).Result.Data!;

        [Fact]
        public async Task Create_requires_admin_and_template()
        {
            var h = Build(nameof(Create_requires_admin_and_template));
            Assert.Equal(403, (await h.Pools.Create(h.A(Bob), new CreatePoolRequest { Name = "x", Year = Year })).Status);
            Assert.Equal(400, (await h.Pools.Create(h.A(Admin), new CreatePoolRequest { Name = "x", Year = 1999 })).Status);
            var ok = await h.Pools.Create(h.A(Admin), new CreatePoolRequest { Name = "x", Year = Year });
            Assert.True(ok.Ok);
            Assert.Equal(3, h.Db.DraftContestSeasons.Count());
            Assert.True(h.Db.PoolUsers.Single().IsCommissioner);
        }

        [Fact]
        public async Task Join_caps_members_at_smallest_field()
        {
            var h = Build(nameof(Join_caps_members_at_smallest_field), smallTeams: 2);
            await h.Pools.Create(h.A(Admin), new CreatePoolRequest { Name = "x", Year = Year });
            var code = h.Db.DraftContests.Single().JoinCode;
            Assert.True((await h.Pools.Join(h.A(Bob), code)).Ok);
            Assert.Equal(409, (await h.Pools.Join(h.A(Cat), code)).Status);
            Assert.True((await h.Pools.Join(h.A(Bob), code)).Ok); // idempotent for existing members
            Assert.Equal(404, (await h.Pools.Join(h.A(Dan), "NOPE")).Status);
        }

        [Fact]
        public async Task Every_clock_start_schedules_the_clock_worker()
        {
            var h = Build(nameof(Every_clock_start_schedules_the_clock_worker));
            var poolId = await CreateStartedPool(h);
            DateTime Expires() => DateTime.SpecifyKind(h.Db.DraftContests.Single().ClockExpiresAt!.Value, DateTimeKind.Utc);
            Assert.Equal(Expires(), h.Clock.Peek().Next); // start

            h.Clock.Take(); h.Now = h.Now.AddHours(1);
            Assert.True((await h.Draft.MakePick(poolId, h.A(Admin), new MakePickRequest { OverallPick = 1, CompetitorId = 101 })).Ok);
            Assert.Equal(Expires(), h.Clock.Peek().Next); // manual pick

            h.Clock.Take();
            Assert.True((await h.Draft.Pause(poolId, h.A(Admin))).Ok);
            Assert.Null(h.Clock.Peek().Next); // paused: nothing to wake for

            Assert.True((await h.Draft.Resume(poolId, h.A(Admin))).Ok);
            Assert.Equal(Expires(), h.Clock.Peek().Next); // resume

            h.Clock.Take(); h.Now = Expires().AddSeconds(1);
            Assert.True(await h.Draft.AutopickIfExpired(poolId, h.Now));
            Assert.Equal(Expires(), h.Clock.Peek().Next); // autopick chains to the next pick

            h.Clock.Take();
            Assert.True((await h.Draft.Undo(poolId, h.A(Admin))).Ok);
            Assert.Equal(Expires(), h.Clock.Peek().Next); // undo
        }

        [Fact]
        public async Task Start_requires_order()
        {
            var h = Build(nameof(Start_requires_order));
            await h.Pools.Create(h.A(Admin), new CreatePoolRequest { Name = "x", Year = Year, Rounds = 4 });
            var poolId = h.Db.DraftContests.Single().PoolId;
            var r = await h.Draft.Start(poolId, h.A(Admin));
            Assert.Equal(400, r.Status);
            Assert.Contains("order", r.Error);
        }

        [Fact]
        public async Task Picks_follow_snake_and_turn_rules()
        {
            var h = Build(nameof(Picks_follow_snake_and_turn_rules));
            var poolId = await CreateStartedPool(h);
            var s = State(h, poolId);
            Assert.Equal("drafting", s.Status);
            Assert.Equal(h.Now.AddHours(12), s.ClockExpiresAt);

            // Bob can't pick on admin's turn; stale pick number is a conflict.
            Assert.Equal(403, (await h.Draft.MakePick(poolId, h.A(Bob), new MakePickRequest { OverallPick = 1, CompetitorId = 101 })).Status);
            // Admin is also commissioner, so picking on own turn is a normal pick.
            Assert.True((await h.Draft.MakePick(poolId, h.A(Admin), new MakePickRequest { OverallPick = 1, CompetitorId = 101 })).Ok);
            Assert.Equal(409, (await h.Draft.MakePick(poolId, h.A(Bob), new MakePickRequest { OverallPick = 1, CompetitorId = 102 })).Status);
            // Already drafted.
            Assert.Equal(400, (await h.Draft.MakePick(poolId, h.A(Bob), new MakePickRequest { OverallPick = 2, CompetitorId = 101 })).Status);
            Assert.True((await h.Draft.MakePick(poolId, h.A(Bob), new MakePickRequest { OverallPick = 2, CompetitorId = 102 })).Ok);
            Assert.True((await h.Draft.MakePick(poolId, h.A(Cat), new MakePickRequest { OverallPick = 3, CompetitorId = 103 })).Ok);
            // Round 2 snakes: Cat again.
            Assert.Equal(h.Db.PoolUsers.Single(p => p.OwnerId == Cat).Id, State(h, poolId).OnTheClockPoolUserId);
            h.Notifier.Verify(n => n.DraftChanged(poolId), Times.AtLeast(3));
        }

        [Fact]
        public async Task Small_league_flex_is_blocked_by_rule_two()
        {
            var h = Build(nameof(Small_league_flex_is_blocked_by_rule_two), smallTeams: 3);
            var poolId = await CreateStartedPool(h);
            await h.Draft.MakePick(poolId, h.A(Admin), new MakePickRequest { OverallPick = 1, CompetitorId = 201 });
            await h.Draft.MakePick(poolId, h.A(Bob), new MakePickRequest { OverallPick = 2, CompetitorId = 101 });
            await h.Draft.MakePick(poolId, h.A(Cat), new MakePickRequest { OverallPick = 3, CompetitorId = 102 });
            await h.Draft.MakePick(poolId, h.A(Cat), new MakePickRequest { OverallPick = 4, CompetitorId = 103 });
            await h.Draft.MakePick(poolId, h.A(Bob), new MakePickRequest { OverallPick = 5, CompetitorId = 104 });
            // Admin already has a small team; 2 left, Bob and Cat still need one each.
            var r = await h.Draft.MakePick(poolId, h.A(Admin), new MakePickRequest { OverallPick = 6, CompetitorId = 202 });
            Assert.Equal(400, r.Status);
            Assert.Contains(State(h, poolId).OnClockLegality, kv => kv.Key == h.SmallLeague && kv.Value != null);
        }

        [Fact]
        public async Task Commissioner_pick_for_member_undo_pause_resume()
        {
            var h = Build(nameof(Commissioner_pick_for_member_undo_pause_resume));
            var poolId = await CreateStartedPool(h);
            await h.Draft.MakePick(poolId, h.A(Admin), new MakePickRequest { OverallPick = 1, CompetitorId = 101 });

            // Admin (commish) picks for Bob.
            Assert.True((await h.Draft.MakePick(poolId, h.A(Admin), new MakePickRequest { OverallPick = 2, CompetitorId = 102 })).Ok);
            var pick2 = h.Db.DraftPicks.Single(p => p.OverallPick == 2);
            Assert.Equal(Admin, pick2.MadeByOwnerId);
            Assert.Equal(h.Db.PoolUsers.Single(p => p.OwnerId == Bob).Id, pick2.PoolUserId);

            // Non-commish can't undo; commish can.
            Assert.Equal(403, (await h.Draft.Undo(poolId, h.A(Bob))).Status);
            Assert.True((await h.Draft.Undo(poolId, h.A(Admin))).Ok);
            Assert.Equal(2, State(h, poolId).CurrentPick);
            Assert.False(h.Db.DraftPicks.Any(p => p.OverallPick == 2));

            // Pause keeps remaining time; resume restores it.
            h.Now = h.Now.AddHours(2);
            Assert.True((await h.Draft.Pause(poolId, h.A(Admin))).Ok);
            Assert.Equal(10 * 3600, State(h, poolId).PausedRemainingSec);
            Assert.Equal(409, (await h.Draft.MakePick(poolId, h.A(Bob), new MakePickRequest { OverallPick = 2, CompetitorId = 102 })).Status);
            h.Now = h.Now.AddDays(1);
            Assert.True((await h.Draft.Resume(poolId, h.A(Admin))).Ok);
            Assert.Equal(h.Now.AddHours(10), State(h, poolId).ClockExpiresAt);
            Assert.Contains(h.Db.GameAuditLogs, a => a.Action == "draft.undo");
        }

        [Fact]
        public async Task Expired_clock_autopicks_best_ranked_needed_league()
        {
            var h = Build(nameof(Expired_clock_autopicks_best_ranked_needed_league));
            var poolId = await CreateStartedPool(h);
            Assert.False(await h.Draft.AutopickIfExpired(poolId, h.Now.AddHours(11)));
            Assert.True(await h.Draft.AutopickIfExpired(poolId, h.Now.AddHours(12)));
            var p = h.Db.DraftPicks.Single();
            Assert.True(p.IsAutopick);
            Assert.Equal(101, p.CompetitorId); // BIG rank 1 (league order tie → rank → name)
            Assert.Equal(2, State(h, poolId).CurrentPick);
        }

        [Fact]
        public async Task Full_draft_completes_then_results_drive_standings()
        {
            var h = Build(nameof(Full_draft_completes_then_results_drive_standings));
            var poolId = await CreateStartedPool(h, rounds: 3);
            // Autopick everything: 3 members x 3 rounds.
            for (var i = 0; i < 9; i++)
            {
                h.Now = h.Now.AddHours(13);
                Assert.True(await h.Draft.AutopickIfExpired(poolId, h.Now));
            }
            Assert.Equal("drafted", State(h, poolId).Status);
            foreach (var m in h.Db.PoolUsers.Where(p => p.PoolId == poolId).ToList())
                Assert.Equal(3, h.Db.DraftPicks.Count(p => p.PoolUserId == m.Id && p.PoolId == poolId) );

            var bigPicks = h.Db.DraftPicks.Where(p => p.SeasonId == h.BigSeason).ToList();
            var champ = bigPicks[0];
            var runnerUp = bigPicks[1];
            var d = new DateOnly(2027, 6, 1);
            Assert.True((await h.Results.UpsertElimination(h.A(Admin), h.BigSeason, champ.CompetitorId, new EliminationRequest { IsChampion = true, DecidedOn = d })).Ok);
            Assert.True((await h.Results.UpsertElimination(h.A(Admin), h.BigSeason, runnerUp.CompetitorId, new EliminationRequest { RoundId = 1, DecidedOn = d })).Ok);
            // An undrafted team losing in the semis scores for nobody.
            var undrafted = Enumerable.Range(101, 8).First(id => bigPicks.All(p => p.CompetitorId != id));
            Assert.True((await h.Results.UpsertElimination(h.A(Admin), h.BigSeason, undrafted, new EliminationRequest { RoundId = 2, DecidedOn = d })).Ok);
            // Second champion is rejected.
            Assert.Equal(409, (await h.Results.UpsertElimination(h.A(Admin), h.BigSeason, undrafted, new EliminationRequest { IsChampion = true, DecidedOn = d })).Status);

            var home = (PoolHomeDto)(await h.Pools.Home(poolId, h.A(Admin))).Data!;
            Assert.Equal(130m, home.Standings.Sum(s => s.Points));
            Assert.Equal(80m, home.Standings.Single(s => s.PoolUserId == champ.PoolUserId).Points
                - (champ.PoolUserId == runnerUp.PoolUserId ? 50m : 0m));
            Assert.Equal(1, home.Standings[0].Rank);
            h.Notifier.Verify(n => n.StandingsChanged(It.Is<IEnumerable<int>>(ids => ids.Contains(poolId))), Times.AtLeastOnce());

            // Correction: champion row deleted → points drop.
            Assert.True((await h.Results.DeleteElimination(h.A(Admin), h.BigSeason, champ.CompetitorId)).Ok);
            home = (PoolHomeDto)(await h.Pools.Home(poolId, h.A(Admin))).Data!;
            Assert.Equal(50m, home.Standings.Sum(s => s.Points));
        }

        [Fact]
        public async Task Golf_placements_only_when_season_final()
        {
            var h = Build(nameof(Golf_placements_only_when_season_final));
            Assert.True((await h.Results.ReplaceEventResults(h.A(Admin), 1, new List<EventResultEntry>
            {
                new() { CompetitorId = 301, FinishPos = 1 },
                new() { CompetitorId = 302, FinishPos = 2 }, new() { CompetitorId = 303, FinishPos = 2 },
                new() { CompetitorId = 304, FinishPos = null }
            })).Ok);
            Assert.Empty(h.Db.SeasonPlacements);
            Assert.Equal("live", h.Db.SportSeasons.Single(s => s.Id == h.GolfSeason).Status);

            var season = h.Db.SportSeasons.Single(s => s.Id == h.GolfSeason);
            Assert.True((await h.Results.UpsertSeason(h.A(Admin), new SeasonUpsertRequest
            {
                Id = season.Id, SportLeagueId = 3, Label = season.Label, Status = "final"
            })).Ok);
            var placements = h.Db.SeasonPlacements.Where(p => p.SeasonId == h.GolfSeason).ToDictionary(p => p.CompetitorId);
            Assert.Equal((1, 1), (placements[301].PlaceFrom, placements[301].PlaceTo));
            Assert.Equal((2, 3), (placements[302].PlaceFrom, placements[302].PlaceTo));
            Assert.False(placements.ContainsKey(304));

            // Golfer not in field rejected.
            Assert.Equal(400, (await h.Results.ReplaceEventResults(h.A(Admin), 2, new List<EventResultEntry> { new() { CompetitorId = 101, FinishPos = 1 } })).Status);
        }

        [Fact]
        public async Task Replace_member_keeps_picks()
        {
            var h = Build(nameof(Replace_member_keeps_picks));
            var poolId = await CreateStartedPool(h);
            await h.Draft.MakePick(poolId, h.A(Admin), new MakePickRequest { OverallPick = 1, CompetitorId = 101 });
            await h.Draft.MakePick(poolId, h.A(Bob), new MakePickRequest { OverallPick = 2, CompetitorId = 102 });
            var bobPu = h.Db.PoolUsers.Single(p => p.OwnerId == Bob);
            Assert.True((await h.Draft.ReplaceMember(poolId, bobPu.Id, h.A(Admin), new ReplaceMemberRequest { NewOwnerId = Dan })).Ok);
            Assert.Equal(Dan, h.Db.PoolUsers.Single(p => p.Id == bobPu.Id).OwnerId);
            Assert.Equal(bobPu.Id, h.Db.DraftPicks.Single(p => p.OverallPick == 2).PoolUserId);
            Assert.Equal(409, (await h.Draft.ReplaceMember(poolId, bobPu.Id, h.A(Admin), new ReplaceMemberRequest { NewOwnerId = Cat })).Status);
        }

        [Fact]
        public async Task Home_forbidden_for_non_members_and_hides_join_code()
        {
            var h = Build(nameof(Home_forbidden_for_non_members_and_hides_join_code));
            var poolId = await CreateStartedPool(h);
            Assert.Equal(403, (await h.Pools.Home(poolId, h.A(Dan))).Status);
            var bobHome = (PoolHomeDto)(await h.Pools.Home(poolId, h.A(Bob))).Data!;
            Assert.Null(bobHome.JoinCode);
            var adminHome = (PoolHomeDto)(await h.Pools.Home(poolId, h.A(Admin))).Data!;
            Assert.NotNull(adminHome.JoinCode);
        }

        [Fact]
        public async Task Golf_undrafted_golfer_blocks_season_places_but_majors_use_real_finishes()
        {
            var h = Build(nameof(Golf_undrafted_golfer_blocks_season_places_but_majors_use_real_finishes));
            var poolId = await CreateStartedPool(h, rounds: 3);
            for (var i = 0; i < 9; i++)
            {
                h.Now = h.Now.AddHours(13);
                Assert.True(await h.Draft.AutopickIfExpired(poolId, h.Now));
            }
            var golfPicks = h.Db.DraftPicks.Where(p => p.SeasonId == h.GolfSeason).OrderBy(p => p.OverallPick).ToList();
            Assert.Equal(3, golfPicks.Count);
            int g1 = golfPicks[0].CompetitorId, g2 = golfPicks[1].CompetitorId, g3 = golfPicks[2].CompetitorId;
            var u = Enumerable.Range(301, 10).First(id => golfPicks.All(p => p.CompetitorId != id));

            // Major 1: undrafted U wins, G1 2nd, G2 3rd, G3 MC. Major 2: U wins, G2 2nd, G1 4th.
            Assert.True((await h.Results.ReplaceEventResults(h.A(Admin), 1, new List<EventResultEntry>
            {
                new() { CompetitorId = u, FinishPos = 1 }, new() { CompetitorId = g1, FinishPos = 2 },
                new() { CompetitorId = g2, FinishPos = 3 }, new() { CompetitorId = g3, FinishPos = null }
            })).Ok);
            Assert.True((await h.Results.ReplaceEventResults(h.A(Admin), 2, new List<EventResultEntry>
            {
                new() { CompetitorId = u, FinishPos = 1 }, new() { CompetitorId = g2, FinishPos = 2 }, new() { CompetitorId = g1, FinishPos = 4 }
            })).Ok);

            // Per major: real finish, no move-up past the undrafted winner (G1 = 2nd = 5, not 8).
            var lb = (GolfLeaderboardDto)(await h.Pools.GolfLeaderboard(poolId)).Data!;
            var line = lb.Lines.ToDictionary(l => l.CompetitorId);
            Assert.Equal(5m, line[g1].ByEvent[1].SubPoints);
            Assert.Equal(16m, line[u].SubPoints);
            Assert.Null(line[u].DraftedByPoolUserId);
            Assert.Equal(1, line[u].Rank);

            // Not final yet: golf scores nothing in the pool.
            var home = (PoolHomeDto)(await h.Pools.Home(poolId, h.A(Admin))).Data!;
            Assert.Equal(0m, home.Standings.Sum(s => s.Points));

            var season = h.Db.SportSeasons.Single(s => s.Id == h.GolfSeason);
            Assert.True((await h.Results.UpsertSeason(h.A(Admin), new SeasonUpsertRequest
            {
                Id = season.Id, SportLeagueId = 3, Label = season.Label, Status = "final"
            })).Ok);

            // Season: U 1st (80, scores for nobody). G1 and G2 tie on 8; G2's 2nd-best finish (3 vs 4) wins → G2 2nd = 50, G1 3rd = 30.
            home = (PoolHomeDto)(await h.Pools.Home(poolId, h.A(Admin))).Data!;
            decimal Pts(int poolUserId) => home.Standings.Single(s => s.PoolUserId == poolUserId).Points;
            Assert.Equal(50m, Pts(golfPicks[1].PoolUserId));
            Assert.Equal(30m, Pts(golfPicks[0].PoolUserId));
            Assert.Equal(0m, Pts(golfPicks[2].PoolUserId));
            Assert.Equal(80m, home.Standings.Sum(s => s.Points));
            Assert.False(home.UndraftedPenalty);

            // Undrafted penalty on: U (1st) is ahead of both → G2 25, G1 15, named on the pick.
            Assert.Equal(403, (await h.Draft.UpdateSettings(poolId, h.A(Dan), new PoolSettingsRequest { UndraftedPenalty = true })).Status);
            Assert.True((await h.Draft.UpdateSettings(poolId, h.A(Admin), new PoolSettingsRequest { UndraftedPenalty = true })).Ok);
            home = (PoolHomeDto)(await h.Pools.Home(poolId, h.A(Admin))).Data!;
            Assert.True(home.UndraftedPenalty);
            Assert.Equal(25m, Pts(golfPicks[1].PoolUserId));
            Assert.Equal(15m, Pts(golfPicks[0].PoolUserId));
            var g2Pick = home.Standings.SelectMany(s => s.Picks).Single(p => p.CompetitorId == g2);
            Assert.Equal(h.Db.Competitors.Single(c => c.Id == u).Name, g2Pick.BehindUndrafted);
            Assert.Null(home.Standings.SelectMany(s => s.Picks).Single(p => p.CompetitorId == g3).BehindUndrafted);
        }

        [Fact]
        public async Task SetField_odds_null_keeps_zero_clears_and_field_is_normalized()
        {
            var h = Build(nameof(SetField_odds_null_keeps_zero_clears_and_field_is_normalized));
            Assert.True((await h.Results.SetField(h.A(Admin), h.BigSeason, new List<FieldEntryRequest>
            {
                new() { CompetitorId = 101, DefaultRank = 1, TitleOdds = 100, Conference = "East" },
                new() { CompetitorId = 102, DefaultRank = 2, TitleOdds = 300 }
            })).Ok);
            var sc = h.Db.SeasonCompetitors.Single(x => x.SeasonId == h.BigSeason && x.CompetitorId == 101);
            Assert.Equal(("admin", "East"), (sc.OddsSource, sc.Conference));
            Assert.NotNull(sc.OddsUpdatedAt);

            var det = (SeasonDetailDto)(await h.Results.SeasonDetail(h.BigSeason)).Data!;
            var f = det.Field.ToDictionary(x => x.CompetitorId);
            Assert.Equal(0.666667m, f[101].TitleProb);      // 0.5 / 0.75
            Assert.Null(f[103].TitleProb);
            Assert.Equal(101, det.Field[0].CompetitorId);     // priced first

            Assert.True((await h.Results.SetField(h.A(Admin), h.BigSeason, new List<FieldEntryRequest> { new() { CompetitorId = 101, DefaultRank = 1 } })).Ok);
            Assert.Equal(100, h.Db.SeasonCompetitors.Single(x => x.SeasonId == h.BigSeason && x.CompetitorId == 101).TitleOdds);
            Assert.True((await h.Results.SetField(h.A(Admin), h.BigSeason, new List<FieldEntryRequest> { new() { CompetitorId = 101, DefaultRank = 1, TitleOdds = 0 } })).Ok);
            Assert.Null(h.Db.SeasonCompetitors.Single(x => x.SeasonId == h.BigSeason && x.CompetitorId == 101).TitleOdds);
        }

        [Fact]
        public async Task Join_after_start_conflicts_but_existing_member_still_ok()
        {
            var h = Build(nameof(Join_after_start_conflicts_but_existing_member_still_ok));
            var poolId = await CreateStartedPool(h);
            var code = h.Db.DraftContests.Single().JoinCode;
            Assert.Equal(409, (await h.Pools.Join(h.A(Dan), code)).Status);
            Assert.True((await h.Pools.Join(h.A(Bob), code)).Ok);
            Assert.Equal(3, h.Db.PoolUsers.Count(p => p.PoolId == poolId));
        }

        [Fact]
        public async Task SetField_rank_only_save_keeps_display_name_and_empty_clears_it()
        {
            var h = Build(nameof(SetField_rank_only_save_keeps_display_name_and_empty_clears_it));
            Assert.True((await h.Results.SetField(h.A(Admin), h.BigSeason,
                new List<FieldEntryRequest> { new() { CompetitorId = 101, DefaultRank = 1, DisplayName = "Las Vegas A's" } })).Ok);
            Assert.True((await h.Results.SetField(h.A(Admin), h.BigSeason,
                new List<FieldEntryRequest> { new() { CompetitorId = 101, DefaultRank = 5 } })).Ok);
            var sc = h.Db.SeasonCompetitors.Single(x => x.SeasonId == h.BigSeason && x.CompetitorId == 101);
            Assert.Equal(5, sc.DefaultRank);
            Assert.Equal("Las Vegas A's", sc.DisplayName);
            Assert.True((await h.Results.SetField(h.A(Admin), h.BigSeason,
                new List<FieldEntryRequest> { new() { CompetitorId = 101, DefaultRank = 5, DisplayName = "" } })).Ok);
            Assert.Null(h.Db.SeasonCompetitors.Single(x => x.SeasonId == h.BigSeason && x.CompetitorId == 101).DisplayName);
        }
        // ───────── Queue / autodraft ─────────

        private static int Pu(Harness h, int poolId, int owner) => h.Db.PoolUsers.Single(p => p.PoolId == poolId && p.OwnerId == owner).Id;
        private static DateTime ExpiresUtc(Harness h) => DateTime.SpecifyKind(h.Db.DraftContests.Single().ClockExpiresAt!.Value, DateTimeKind.Utc);
        private static async Task Pick(Harness h, int poolId, int owner, int overall, int comp) =>
            Assert.True((await h.Draft.MakePick(poolId, h.A(owner), new MakePickRequest { OverallPick = overall, CompetitorId = comp })).Ok);
        private static global::FreeAgencyAuctionAPI.MultiSportDraft.DraftPick PickAt(Harness h, int overall) => h.Db.DraftPicks.Single(p => p.OverallPick == overall);

        [Fact]
        public async Task Expired_clock_takes_first_available_queued_team_not_best_ranked()
        {
            var h = Build(nameof(Expired_clock_takes_first_available_queued_team_not_best_ranked));
            var poolId = await CreateStartedPool(h);
            Assert.True((await h.Draft.SetQueue(poolId, h.A(Bob), new List<int> { 105, 107 })).Ok);
            await Pick(h, poolId, Admin, 1, 105); // takes Bob's #1

            h.Now = ExpiresUtc(h).AddSeconds(1);
            Assert.True(await h.Draft.AutopickIfExpired(poolId, h.Now));
            var p = PickAt(h, 2);
            Assert.Equal(107, p.CompetitorId); // queue #2, not best-ranked 101
            Assert.True(p.IsAutopick);
            Assert.Contains(h.Db.GameAuditLogs, a => a.Action == "draft.autopick" && a.Payload.Contains("\"queue\""));
        }

        [Fact]
        public async Task Queue_skips_illegal_pick_and_falls_back_when_all_taken()
        {
            var h = Build(nameof(Queue_skips_illegal_pick_and_falls_back_when_all_taken));
            var poolId = await CreateStartedPool(h);
            // small league: 3 teams, 3 members each needing 1 → a second small team for Admin is illegal
            Assert.True((await h.Draft.SetQueue(poolId, h.A(Admin), new List<int> { 202, 106 })).Ok);
            Assert.True((await h.Draft.SetQueue(poolId, h.A(Cat), new List<int> { 103 })).Ok);
            await Pick(h, poolId, Admin, 1, 201);
            await Pick(h, poolId, Bob, 2, 103); // Cat's only queued team
            h.Now = ExpiresUtc(h).AddSeconds(1);
            Assert.True(await h.Draft.AutopickIfExpired(poolId, h.Now)); // Cat: queue all taken → normal autopick
            Assert.Equal(101, PickAt(h, 3).CompetitorId);
            Assert.Contains(h.Db.GameAuditLogs, a => a.Action == "draft.autopick" && a.Payload.Contains("\"auto\""));
            await Pick(h, poolId, Cat, 4, 102);
            await Pick(h, poolId, Bob, 5, 104);
            h.Now = ExpiresUtc(h).AddSeconds(1);
            Assert.True(await h.Draft.AutopickIfExpired(poolId, h.Now)); // Admin: 202 illegal → 106
            Assert.Equal(106, PickAt(h, 6).CompetitorId);
        }

        [Fact]
        public async Task Autodraft_member_coming_up_gets_deadline_now_and_worker_wakes_now()
        {
            var h = Build(nameof(Autodraft_member_coming_up_gets_deadline_now_and_worker_wakes_now));
            var poolId = await CreateStartedPool(h);
            Assert.True((await h.Draft.SetAutoDraft(poolId, h.A(Bob), true)).Ok);
            Assert.True((await h.Draft.SetQueue(poolId, h.A(Bob), new List<int> { 302 })).Ok);
            h.Clock.Take();
            await Pick(h, poolId, Admin, 1, 101);
            Assert.Equal(h.Now, ExpiresUtc(h));
            Assert.Equal(h.Now, h.Clock.Peek().Next);

            Assert.True(await h.Draft.AutopickIfExpired(poolId, h.Now));
            Assert.Equal(302, PickAt(h, 2).CompetitorId);
            Assert.Equal(h.Now.AddMinutes(h.Db.DraftContests.Single().PickClockMinutes), ExpiresUtc(h)); // Cat: normal clock
            Assert.True(State(h, poolId).Members.Single(m => m.OwnerId == Bob).AutoDraft);
        }

        [Fact]
        public async Task Autodraft_chain_runs_through_consecutive_autodrafters()
        {
            var h = Build(nameof(Autodraft_chain_runs_through_consecutive_autodrafters));
            var poolId = await CreateStartedPool(h);
            Assert.True((await h.Draft.SetAutoDraft(poolId, h.A(Bob), true)).Ok);
            Assert.True((await h.Draft.SetAutoDraft(poolId, h.A(Cat), true)).Ok);
            await Pick(h, poolId, Admin, 1, 101);
            for (var i = 0; i < 4; i++) Assert.True(await h.Draft.AutopickIfExpired(poolId, h.Now)); // B, C, C, B
            Assert.Equal(6, h.Db.DraftContests.Single().CurrentPick);   // Admin up, manual
            Assert.False(await h.Draft.AutopickIfExpired(poolId, h.Now));
            Assert.True(h.Db.DraftPicks.Where(p => p.OverallPick >= 2).All(p => p.IsAutopick));
        }

        [Fact]
        public async Task Turning_autodraft_on_while_on_the_clock_picks_now()
        {
            var h = Build(nameof(Turning_autodraft_on_while_on_the_clock_picks_now));
            var poolId = await CreateStartedPool(h);
            h.Clock.Take(); h.Notifier.Invocations.Clear();
            h.Now = h.Now.AddMinutes(5);
            Assert.True((await h.Draft.SetAutoDraft(poolId, h.A(Admin), true)).Ok);
            Assert.Equal(h.Now, ExpiresUtc(h));
            Assert.Equal(h.Now, h.Clock.Peek().Next);
            h.Notifier.Verify(n => n.DraftChanged(poolId), Times.Once);
            Assert.True(await h.Draft.AutopickIfExpired(poolId, h.Now));
            Assert.Equal(Admin, h.Db.PoolUsers.Single(p => p.Id == PickAt(h, 1).PoolUserId).OwnerId);
        }

        [Fact]
        public async Task Undo_back_to_autodraft_member_turns_autodraft_off()
        {
            var h = Build(nameof(Undo_back_to_autodraft_member_turns_autodraft_off));
            var poolId = await CreateStartedPool(h);
            Assert.True((await h.Draft.SetAutoDraft(poolId, h.A(Bob), true)).Ok);
            await Pick(h, poolId, Admin, 1, 101);
            Assert.True(await h.Draft.AutopickIfExpired(poolId, h.Now));
            Assert.True((await h.Draft.Undo(poolId, h.A(Admin))).Ok);
            Assert.False(h.Db.PoolUsers.Single(p => p.OwnerId == Bob).AutoDraft);
            Assert.Equal(2, h.Db.DraftContests.Single().CurrentPick);
            Assert.True(ExpiresUtc(h) > h.Now); // normal clock, no instant re-pick
            Assert.False(await h.Draft.AutopickIfExpired(poolId, h.Now));
        }

        [Fact]
        public async Task SetQueue_validates_dedupes_is_private_and_never_broadcasts()
        {
            var h = Build(nameof(SetQueue_validates_dedupes_is_private_and_never_broadcasts));
            var poolId = await CreateStartedPool(h);
            h.Notifier.Invocations.Clear();
            Assert.Equal(403, (await h.Draft.SetQueue(poolId, h.A(Dan), new List<int> { 101 })).Status);
            Assert.Equal(400, (await h.Draft.SetQueue(poolId, h.A(Bob), new List<int> { 101, 999 })).Status);
            Assert.Equal(400, (await h.Draft.SetQueue(poolId, h.A(Bob), Enumerable.Range(1, MsdDraftService.MaxQueue + 1).ToList())).Status);
            Assert.True((await h.Draft.SetQueue(poolId, h.A(Bob), new List<int> { 103, 101, 103, 201 })).Ok);
            Assert.Equal(new List<int> { 103, 101, 201 }, h.Db.PoolUsers.Single(p => p.OwnerId == Bob).DraftQueue);
            h.Notifier.Verify(n => n.DraftChanged(It.IsAny<int>()), Times.Never);

            await Pick(h, poolId, Admin, 1, 101);
            Assert.Equal(new List<int> { 103, 201 }, State(h, poolId, Bob).MyQueue); // taken dropped
            Assert.Empty(State(h, poolId, Cat).MyQueue);                              // not someone else's
            Assert.Equal(new List<int> { 103, 201 }, State(h, poolId, Bob).MyQueue);
            Assert.True((await h.Draft.SetQueue(poolId, h.A(Bob), new List<int>())).Ok);
            Assert.Empty(h.Db.PoolUsers.Single(p => p.OwnerId == Bob).DraftQueue);

            h.Db.DraftContests.Single().Status = MsdConstants.Status.Drafted;
            h.Db.SaveChanges();
            Assert.Equal(409, (await h.Draft.SetQueue(poolId, h.A(Bob), new List<int> { 102 })).Status);
            Assert.Equal(409, (await h.Draft.SetAutoDraft(poolId, h.A(Bob), true)).Status);
        }

        [Fact]
        public async Task Queue_can_be_set_in_lobby_before_start()
        {
            var h = Build(nameof(Queue_can_be_set_in_lobby_before_start));
            await h.Pools.Create(h.A(Admin), new CreatePoolRequest { Name = "x", Year = Year, Rounds = 4 });
            var poolId = h.Db.DraftContests.Single().PoolId;
            Assert.True((await h.Draft.SetQueue(poolId, h.A(Admin), new List<int> { 301, 101 })).Ok);
            Assert.True((await h.Draft.SetAutoDraft(poolId, h.A(Admin), true)).Ok);
            Assert.Null(h.Db.DraftContests.Single().ClockExpiresAt); // no clock in setup
            Assert.Equal(new List<int> { 301, 101 }, State(h, poolId).MyQueue);
        }

        // ───────── Co-managers (co-owned team) ─────────

        private static PoolUser Entry(Harness h, int owner) => h.Db.PoolUsers.Single(p => p.OwnerId == owner);
        private static async Task<int> CreateLobby(Harness h)
        {
            Assert.True((await h.Pools.Create(h.A(Admin), new CreatePoolRequest { Name = "Friends", Year = Year, Rounds = 4 })).Ok);
            var c = h.Db.DraftContests.Single();
            Assert.True((await h.Pools.Join(h.A(Bob), c.JoinCode)).Ok);
            Assert.True((await h.Pools.Join(h.A(Cat), c.JoinCode)).Ok);
            return c.PoolId;
        }

        [Fact]
        public async Task CoManager_add_rules_idempotent_conflicts_cap_and_join_blocked()
        {
            var h = Build(nameof(CoManager_add_rules_idempotent_conflicts_cap_and_join_blocked));
            foreach (var id in new[] { 5, 6, 7 }) h.Db.Owners.Add(new OwnerEntity { Ownerid = id, Displayname = $"o{id}", authid = $"auth0|o{id}", Avatar = "" });
            h.Db.SaveChanges();
            var poolId = await CreateLobby(h);
            var bob = Entry(h, Bob).Id;
            var cat = Entry(h, Cat).Id;
            h.Notifier.Invocations.Clear();

            Assert.Equal(403, (await h.Pools.AddCoManager(poolId, bob, Dan, h.A(Bob))).Status);   // not commissioner
            Assert.Equal(404, (await h.Pools.AddCoManager(poolId, 9999, Dan, h.A(Admin))).Status);
            Assert.Equal(400, (await h.Pools.AddCoManager(poolId, bob, 9999, h.A(Admin))).Status); // unknown owner
            Assert.True((await h.Pools.AddCoManager(poolId, bob, Dan, h.A(Admin))).Ok);
            Assert.True((await h.Pools.AddCoManager(poolId, bob, Dan, h.A(Admin))).Ok);           // idempotent
            Assert.True((await h.Pools.AddCoManager(poolId, bob, Bob, h.A(Admin))).Ok);           // primary: no-op
            Assert.Equal(new List<int> { Dan }, Entry(h, Bob).CoManagerIds);
            h.Notifier.Verify(n => n.DraftChanged(poolId), Times.AtLeastOnce());
            Assert.Single(h.Db.GameAuditLogs.Where(a => a.Action == "pool.add-comanager"));

            var own = await h.Pools.AddCoManager(poolId, bob, Cat, h.A(Admin));                  // has own entry
            Assert.Equal(409, own.Status);
            Assert.Contains("own entry", own.Error);
            var other = await h.Pools.AddCoManager(poolId, cat, Dan, h.A(Admin));                // co-manages Bob's
            Assert.Equal(409, other.Status);
            Assert.Contains("another entry", other.Error);

            // Dan can't sneak in as a second entry with the invite code.
            var members = h.Db.PoolUsers.Count();
            Assert.True((await h.Pools.Join(h.A(Dan), h.Db.DraftContests.Single().JoinCode)).Ok);
            Assert.Equal(members, h.Db.PoolUsers.Count());

            // cap
            Assert.True((await h.Pools.AddCoManager(poolId, bob, 5, h.A(Admin))).Ok);
            Assert.True((await h.Pools.AddCoManager(poolId, bob, 6, h.A(Admin))).Ok);
            Assert.Equal(400, (await h.Pools.AddCoManager(poolId, bob, 7, h.A(Admin))).Status);

            // remove
            Assert.Equal(403, (await h.Pools.RemoveCoManager(poolId, bob, 5, h.A(Bob))).Status);
            Assert.True((await h.Pools.RemoveCoManager(poolId, bob, 5, h.A(Admin))).Ok);
            Assert.True((await h.Pools.RemoveCoManager(poolId, bob, 5, h.A(Admin))).Ok);          // already gone: no-op
            Assert.Equal(new List<int> { Dan, 6 }, Entry(h, Bob).CoManagerIds);
            Assert.True((await h.Pools.AddCoManager(poolId, cat, 5, h.A(Admin))).Ok);             // free again
        }

        [Fact]
        public async Task CoManager_picks_queues_autodrafts_and_sees_the_entry_as_their_own()
        {
            var h = Build(nameof(CoManager_picks_queues_autodrafts_and_sees_the_entry_as_their_own));
            var poolId = await CreateStartedPool(h);   // slots: admin 1, bob 2, cat 3
            var bob = Entry(h, Bob).Id;
            Assert.Equal(403, (await h.Pools.Home(poolId, h.A(Dan))).Status);
            Assert.True((await h.Pools.AddCoManager(poolId, bob, Dan, h.A(Admin))).Ok);

            var st = State(h, poolId, Dan);
            Assert.Equal(bob, st.ViewerPoolUserId);
            Assert.False(st.ViewerIsCommissioner);
            var m = st.Members.Single(x => x.PoolUserId == bob);
            Assert.Equal("bob & dan", m.DisplayName);
            Assert.Equal(Dan, m.CoManagers.Single().OwnerId);
            Assert.Equal("dan", m.CoManagers.Single().DisplayName);

            await Pick(h, poolId, Admin, 1, 101);
            await Pick(h, poolId, Dan, 2, 102);                                                    // Dan picks for the entry
            Assert.Equal(bob, PickAt(h, 2).PoolUserId);
            Assert.Null(PickAt(h, 2).MadeByOwnerId);                                               // not a commissioner pick
            Assert.False(State(h, poolId).Picks.Single(p => p.OverallPick == 2).ByCommissioner);
            Assert.Equal(Dan, h.Db.GameAuditLogs.Single(a => a.Action == "draft.pick-by-comanager").ActorOwnerId);
            Assert.Equal(403, (await h.Draft.MakePick(poolId, h.A(Dan), new MakePickRequest { OverallPick = 3, CompetitorId = 103 })).Status); // Cat's

            // queue + autodraft are the entry's, shared by both
            Assert.True((await h.Draft.SetQueue(poolId, h.A(Dan), new List<int> { 104, 201 })).Ok);
            Assert.Equal(new List<int> { 104, 201 }, State(h, poolId, Bob).MyQueue);
            Assert.True((await h.Draft.SetAutoDraft(poolId, h.A(Dan), true)).Ok);
            Assert.True(Entry(h, Bob).AutoDraft);
            Assert.True(State(h, poolId, Bob).MyAutoDraft);

            // lists + home
            var mine = (List<PoolSummaryDto>)(await h.Pools.MyPools(h.A(Dan))).Data!;
            Assert.Equal(bob, mine.Single().MyPoolUserId);
            Assert.False(mine.Single().IsCommissioner);
            Assert.Null(mine.Single().JoinCode);
            var home = (PoolHomeDto)(await h.Pools.Home(poolId, h.A(Dan))).Data!;
            Assert.Equal(bob, home.MyPoolUserId);
            Assert.False(home.IsCommissioner);
            Assert.Null(home.JoinCode);
            Assert.Equal("bob & dan", home.Standings.Single(s => s.PoolUserId == bob).DisplayName);
            Assert.Equal(3, home.Standings.Count);                                                 // still one entry

            // removed → locked out again, entry and its picks stay with Bob
            Assert.True((await h.Pools.RemoveCoManager(poolId, bob, Dan, h.A(Admin))).Ok);
            Assert.Equal(403, (await h.Pools.Home(poolId, h.A(Dan))).Status);
            Assert.Equal(403, (await h.Draft.SetQueue(poolId, h.A(Dan), new List<int>())).Status);
            Assert.Equal(403, (await h.Draft.SetAutoDraft(poolId, h.A(Dan), false)).Status);
            Assert.Empty((List<PoolSummaryDto>)(await h.Pools.MyPools(h.A(Dan))).Data!);
            Assert.Null(State(h, poolId, Dan).ViewerPoolUserId);
            Assert.Equal(bob, PickAt(h, 2).PoolUserId);
        }

        [Fact]
        public async Task CoManager_of_commissioner_entry_gets_no_commissioner_rights()
        {
            var h = Build(nameof(CoManager_of_commissioner_entry_gets_no_commissioner_rights));
            var poolId = await CreateLobby(h);
            var bob = Entry(h, Bob).Id;
            Assert.True((await h.Pools.SetCommissioner(poolId, bob, h.A(Admin), true)).Ok);
            Assert.True((await h.Pools.AddCoManager(poolId, bob, Dan, h.A(Bob))).Ok);              // Bob (commish) can add

            Assert.True(State(h, poolId, Bob).ViewerIsCommissioner);
            Assert.False(State(h, poolId, Dan).ViewerIsCommissioner);
            Assert.Equal(403, (await h.Draft.UpdateSettings(poolId, h.A(Dan), new PoolSettingsRequest { Name = "hijack" })).Status);
            Assert.Equal(403, (await h.Pools.AddCoManager(poolId, Entry(h, Cat).Id, Admin, h.A(Dan))).Status);
            Assert.Equal(403, (await h.Pools.RemoveCoManager(poolId, bob, Dan, h.A(Dan))).Status);
            Assert.Equal(403, (await h.Draft.SetOrder(poolId, h.A(Dan), new SetOrderRequest { Random = true })).Status);
            var home = (PoolHomeDto)(await h.Pools.Home(poolId, h.A(Dan))).Data!;
            Assert.False(home.IsCommissioner);
            Assert.Null(home.JoinCode);
            Assert.NotNull(((PoolHomeDto)(await h.Pools.Home(poolId, h.A(Bob))).Data!).JoinCode);
        }

        [Fact]
        public async Task CoManager_cannot_be_made_primary_of_another_entry_and_groupme_names_both()
        {
            var h = Build(nameof(CoManager_cannot_be_made_primary_of_another_entry_and_groupme_names_both));
            var poolId = await CreateStartedPool(h);
            var bob = Entry(h, Bob).Id;
            Assert.True((await h.Pools.AddCoManager(poolId, bob, Dan, h.A(Admin))).Ok);
            Assert.Equal(409, (await h.Draft.ReplaceMember(poolId, Entry(h, Cat).Id, h.A(Admin), new ReplaceMemberRequest { NewOwnerId = Dan })).Status);

            Assert.True((await h.Draft.UpdateSettings(poolId, h.A(Admin), new PoolSettingsRequest { GroupMeBotId = "bot" })).Ok);
            h.Notifier.Invocations.Clear();
            await Pick(h, poolId, Admin, 1, 101);
            h.Notifier.Verify(n => n.GroupMe("bot", It.Is<string>(msg => msg.Contains("bob & dan is on the clock"))), Times.Once);
            await Pick(h, poolId, Dan, 2, 102);
            h.Notifier.Verify(n => n.GroupMe("bot", It.Is<string>(msg => msg.StartsWith("bob & dan took"))), Times.Once);
        }

        [Fact]
        public async Task CoManager_added_mid_draft_and_entry_autopicks_normally()
        {
            var h = Build(nameof(CoManager_added_mid_draft_and_entry_autopicks_normally));
            var poolId = await CreateStartedPool(h);
            await Pick(h, poolId, Admin, 1, 101);
            Assert.True((await h.Pools.AddCoManager(poolId, Entry(h, Bob).Id, Dan, h.A(Admin))).Ok);
            Assert.True((await h.Draft.SetQueue(poolId, h.A(Dan), new List<int> { 105 })).Ok);
            h.Now = h.Now.AddHours(13);
            Assert.True(await h.Draft.AutopickIfExpired(poolId, h.Now));
            Assert.Equal(105, PickAt(h, 2).CompetitorId);
            Assert.Equal(Entry(h, Bob).Id, PickAt(h, 2).PoolUserId);
        }
    }
}
