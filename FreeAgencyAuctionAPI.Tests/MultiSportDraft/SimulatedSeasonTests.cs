using System;
using System.Collections.Generic;
using System.Linq;
using FreeAgencyAuctionAPI.MultiSportDraft.Engine;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.MultiSportDraft
{
    /// <summary>
    /// Full-season simulation on the pure engine: random members/order, random legal picks (humans) mixed with
    /// autopicks (absent members), then random bracket + golf results, then standings invariants.
    /// </summary>
    public class SimulatedSeasonTests
    {
        // Ten v1 leagues: (id, field size, isGolf)
        private static readonly (int Id, int Size, bool Golf)[] Leagues =
        {
            (1, 32, false),  // NFL
            (2, 30, false),  // NBA
            (3, 30, false),  // MLB
            (4, 32, false),  // NHL
            (5, 30, false),  // MLS
            (6, 15, false),  // WNBA (smallest)
            (7, 68, false),  // CFB field
            (8, 68, false),  // CBB field
            (9, 60, true),   // Golf
            (10, 36, false)  // UCL
        };

        private static List<FieldCompetitor> BuildField(Random rng) =>
            Leagues.SelectMany(l => Enumerable.Range(1, l.Size)
                    .OrderBy(_ => rng.Next())
                    .Select((i, rank) => new FieldCompetitor(l.Id * 1000 + i, l.Id, rank % 3 == 0 ? null : rank + 1, $"L{l.Id}-{i}")))
                .ToList();

        private static (List<DraftMember> members, List<DraftedPick> picks) Draft(Random rng, int memberCount, int rounds, List<FieldCompetitor> field)
        {
            var members = Enumerable.Range(1, memberCount).Select(i => new DraftMember(i, i)).ToList();
            var reqs = Leagues.Select(l => new DraftLeagueRequirement(l.Id, 1)).ToList();
            Assert.Empty(PickValidator.ValidateSetup(memberCount, rounds, reqs, field));
            var picks = new List<DraftedPick>();
            var absent = members.Where(_ => rng.NextDouble() < 0.25).Select(m => m.PoolUserId).ToHashSet();

            for (var overall = 1; overall <= memberCount * rounds; overall++)
            {
                var (_, slot) = SnakeOrder.SlotFor(overall, memberCount);
                var picker = members[slot - 1].PoolUserId;
                var snap = new DraftSnapshot(rounds, members, reqs, field, picks);
                FieldCompetitor choice;
                if (absent.Contains(picker))
                {
                    choice = Autopicker.Choose(snap, picker)!;
                    Assert.NotNull(choice);
                }
                else
                {
                    var legal = field.Where(f => !snap.IsTaken(f.CompetitorId) && PickValidator.Validate(snap, picker, f.CompetitorId).Ok).ToList();
                    Assert.NotEmpty(legal); // never deadlocked
                    // Humans love small leagues: bias flex picks toward WNBA to stress rule 2.
                    var wnba = legal.Where(f => f.SportLeagueId == 6).ToList();
                    choice = wnba.Count > 0 && rng.NextDouble() < 0.4 ? wnba[rng.Next(wnba.Count)] : legal[rng.Next(legal.Count)];
                }
                Assert.True(PickValidator.Validate(snap, picker, choice.CompetitorId).Ok);
                picks.Add(new DraftedPick(picker, choice.SportLeagueId, choice.CompetitorId));
            }
            return (members, picks);
        }

        [Fact]
        public void Five_hundred_random_drafts_always_complete_and_meet_requirements()
        {
            for (var seed = 1; seed <= 500; seed++)
            {
                var rng = new Random(seed);
                var memberCount = rng.Next(2, 16); // up to 15 (WNBA size)
                var rounds = rng.Next(10, 17);
                var field = BuildField(rng);
                var (members, picks) = Draft(rng, memberCount, rounds, field);

                Assert.Equal(memberCount * rounds, picks.Count);
                Assert.Equal(picks.Count, picks.Select(p => p.CompetitorId).Distinct().Count());
                foreach (var m in members)
                {
                    Assert.Equal(rounds, picks.Count(p => p.PoolUserId == m.PoolUserId));
                    foreach (var l in Leagues)
                        Assert.True(picks.Any(p => p.PoolUserId == m.PoolUserId && p.SportLeagueId == l.Id),
                            $"seed {seed}: member {m.PoolUserId} missing league {l.Id}");
                }
            }
        }

        [Fact]
        public void Full_season_standings_award_exactly_the_drafted_placements()
        {
            var rng = new Random(2027);
            const int memberCount = 12, rounds = 14;
            var field = BuildField(rng);
            var (members, picks) = Draft(rng, memberCount, rounds, field);

            // Results: each bracket league crowns 1 champ, 1 runner-up, 2 semis, 4 QF losers (random teams).
            var placements = new Dictionary<(int, int), Placement>();
            var rounds3 = new[] { new BracketRound(1, 1, 2, 2), new BracketRound(2, 2, 3, 4), new BracketRound(3, 3, 5, 8) };
            foreach (var l in Leagues.Where(l => !l.Golf))
            {
                var teams = field.Where(f => f.SportLeagueId == l.Id).OrderBy(_ => rng.Next()).Take(8).ToList();
                var elims = new List<BracketElimination> { new(teams[0].CompetitorId, null, true, Tables.D), new(teams[1].CompetitorId, 1, false, Tables.D) };
                elims.AddRange(teams.Skip(2).Take(2).Select(t => new BracketElimination(t.CompetitorId, 2, false, Tables.D)));
                elims.AddRange(teams.Skip(4).Take(4).Select(t => new BracketElimination(t.CompetitorId, 3, false, Tables.D)));
                foreach (var p in new BracketPlacementStrategy().Compute(rounds3, elims)) placements[(l.Id, p.CompetitorId)] = p;
            }

            // Golf: 4 majors, 40 golfers each, finishes 1..40 with random ties and missed cuts.
            var golfers = field.Where(f => f.SportLeagueId == 9).ToList();
            var finishes = new List<EventFinish>();
            for (var e = 1; e <= 4; e++)
            {
                var order = golfers.OrderBy(_ => rng.Next()).ToList();
                int idx = 0, pos = 1;
                while (idx < order.Count && idx < 40)
                {
                    var tie = Math.Min(rng.NextDouble() < 0.3 ? rng.Next(2, 4) : 1, 40 - idx);
                    for (var t = 0; t < tie; t++) finishes.Add(new EventFinish(e, order[idx++].CompetitorId, pos));
                    pos += tie;
                }
                while (idx < order.Count) finishes.Add(new EventFinish(e, order[idx++].CompetitorId, null));
            }
            var golf = new AggregateEventsPlacementStrategy().Compute(finishes, Tables.GolfSub, 8, Tables.D);
            foreach (var p in golf.Placements) placements[(9, p.CompetitorId)] = p;

            // Season id == league id in this fixture.
            var rows = ContestStandingsCalculator.Compute(
                members.Select(m => new StandingMember(m.PoolUserId, null)),
                picks.Select((p, i) => new StandingPick(p.PoolUserId, i / memberCount + 1, p.SportLeagueId, p.CompetitorId)),
                placements, Tables.Standard, rounds);

            var draftedIds = picks.Select(p => (p.SportLeagueId, p.CompetitorId)).ToHashSet();
            var expected = placements.Where(kv => draftedIds.Contains(kv.Key))
                .Sum(kv => PlacementPoints.For(Tables.Standard, kv.Value.PlaceFrom, kv.Value.PlaceTo));
            Assert.Equal(PlacementPoints.Round(expected), PlacementPoints.Round(rows.Sum(r => r.Points)));

            // Each bracket league pays out at most 80+50+30*2+20*4 = 270, only to drafted teams.
            Assert.True(rows.Sum(r => r.Points) <= 270m * 9 + 270m);
            Assert.Equal(1, rows[0].Rank);
            Assert.True(rows.Zip(rows.Skip(1)).All(p => p.First.Points >= p.Second.Points));
        }
    }
}
