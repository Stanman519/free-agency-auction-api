using System;
using System.Collections.Generic;
using System.Linq;
using FreeAgencyAuctionAPI.MultiSportDraft.Engine;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.MultiSportDraft
{
    public static class Tables
    {
        public static readonly IReadOnlyDictionary<int, decimal> Standard = new Dictionary<int, decimal>
        {
            [1] = 80, [2] = 50, [3] = 30, [4] = 30, [5] = 20, [6] = 20, [7] = 20, [8] = 20
        };

        public static readonly IReadOnlyDictionary<int, decimal> GolfSub = Enumerable.Range(1, 16).ToDictionary(p => p, p => p switch
        {
            1 => 8m, 2 => 5m, 3 or 4 => 3m, >= 5 and <= 8 => 2m, _ => 1m
        });

        public static readonly DateOnly D = new(2027, 6, 1);
    }

    public class PlacementPointsTests
    {
        [Theory]
        [InlineData(1, 1, 80)]
        [InlineData(2, 2, 50)]
        [InlineData(3, 4, 30)]
        [InlineData(5, 8, 20)]
        [InlineData(1, 2, 65)]   // two tied for 1st split 80+50
        [InlineData(8, 9, 20)]   // tie straddling 8th: clamped → each gets 8th-place points
        [InlineData(7, 9, 20)]
        [InlineData(9, 10, 0)]   // fully outside the table
        public void Clamped_range_average(int from, int to, decimal expected)
        {
            Assert.Equal(expected, PlacementPoints.For(Tables.Standard, from, to));
        }

        [Fact]
        public void Three_way_tie_for_second_at_a_major()
        {
            Assert.Equal(PlacementPoints.Round(11m / 3), PlacementPoints.Round(PlacementPoints.For(Tables.GolfSub, 2, 4)));
        }

        [Fact]
        public void Tie_straddling_16th_gets_16th_points()
        {
            Assert.Equal(1m, PlacementPoints.For(Tables.GolfSub, 15, 18));
        }
    }

    public class BracketStrategyTests
    {
        private static readonly BracketRound[] Rounds =
        {
            new(10, 1, 2, 2), new(11, 2, 3, 4), new(12, 3, 5, 8)
        };

        [Fact]
        public void Maps_tiers()
        {
            var p = new BracketPlacementStrategy().Compute(Rounds, new[]
            {
                new BracketElimination(1, null, true, Tables.D),
                new BracketElimination(2, 10, false, Tables.D),
                new BracketElimination(3, 11, false, Tables.D),
                new BracketElimination(4, 12, false, Tables.D)
            }).ToDictionary(x => x.CompetitorId);
            Assert.Equal((1, 1), (p[1].PlaceFrom, p[1].PlaceTo));
            Assert.Equal((2, 2), (p[2].PlaceFrom, p[2].PlaceTo));
            Assert.Equal((3, 4), (p[3].PlaceFrom, p[3].PlaceTo));
            Assert.Equal((5, 8), (p[4].PlaceFrom, p[4].PlaceTo));
        }

        [Fact]
        public void Unknown_round_throws()
        {
            Assert.Throws<ArgumentException>(() => new BracketPlacementStrategy().Compute(Rounds,
                new[] { new BracketElimination(1, 999, false, Tables.D) }));
        }
    }

    public class GolfStrategyTests
    {
        private static AggregateResult Run(params EventFinish[] f) =>
            new AggregateEventsPlacementStrategy().Compute(f, Tables.GolfSub, 8, Tables.D);

        [Fact]
        public void Ties_split_sub_points_and_missed_cut_is_zero()
        {
            var r = Run(
                new EventFinish(1, 1, 1),
                new EventFinish(1, 2, 2), new EventFinish(1, 3, 2), new EventFinish(1, 4, 2),
                new EventFinish(1, 5, null));
            var byId = r.Leaderboard.ToDictionary(l => l.CompetitorId);
            Assert.Equal(8m, byId[1].SubPoints);
            Assert.Equal(PlacementPoints.Round(11m / 3), PlacementPoints.Round(byId[2].SubPoints));
            Assert.Equal(0m, byId[5].SubPoints);
            Assert.DoesNotContain(r.Placements, p => p.CompetitorId == 5);
        }

        [Fact]
        public void Season_tie_broken_by_best_finish_then_second_best()
        {
            // A: 1st (8) + MC = 8. B: 2nd (5) + 3rd-alone (3) = 8. A has the better best finish.
            var r = Run(
                new EventFinish(1, 1, 1), new EventFinish(2, 1, null),
                new EventFinish(1, 2, 2), new EventFinish(2, 2, 3),
                new EventFinish(2, 9, 1)); // someone else wins event 2
            var a = r.Placements.Single(p => p.CompetitorId == 1);
            var b = r.Placements.Single(p => p.CompetitorId == 2);
            Assert.True(a.PlaceFrom < b.PlaceFrom);

            // C and D both 8 pts from 2nd+3rd vs 2nd+3rd → still tied: share places.
            var r2 = Run(
                new EventFinish(1, 3, 2), new EventFinish(2, 3, 3),
                new EventFinish(1, 4, 3), new EventFinish(2, 4, 2),
                new EventFinish(1, 8, 1), new EventFinish(2, 7, 1));
            var c = r2.Placements.Single(p => p.CompetitorId == 3);
            var d = r2.Placements.Single(p => p.CompetitorId == 4);
            Assert.Equal((c.PlaceFrom, c.PlaceTo), (d.PlaceFrom, d.PlaceTo));
            Assert.Equal(c.PlaceFrom + 1, c.PlaceTo);
        }

        [Fact]
        public void Repeating_decimals_do_not_break_exact_ties()
        {
            // A: three T2 (3-way) finishes = 11/3 * 3 = 11. B: 1st (8) + 3rd alone (3) = 11. Tie on points,
            // broken by best finish (B has a win). Totals must compare equal after rounding.
            var f = new List<EventFinish>();
            for (var e = 1; e <= 3; e++)
            {
                f.Add(new EventFinish(e, 1, 2)); f.Add(new EventFinish(e, 10 + e, 2)); f.Add(new EventFinish(e, 20 + e, 2));
                f.Add(new EventFinish(e, 30 + e, 1));
            }
            f.Add(new EventFinish(4, 2, 1)); f.Add(new EventFinish(5, 2, 3));
            f.Add(new EventFinish(5, 50, 1)); f.Add(new EventFinish(5, 51, 2));
            var lb = new AggregateEventsPlacementStrategy().Compute(f, Tables.GolfSub, 100, Tables.D).Leaderboard.ToDictionary(l => l.CompetitorId);
            Assert.Equal(PlacementPoints.Round(lb[1].SubPoints), PlacementPoints.Round(lb[2].SubPoints));
            Assert.True(lb[2].Rank < lb[1].Rank);
        }

        [Fact]
        public void Unbreakable_tie_straddling_8th_gets_8th_points_each()
        {
            // 7 golfers with distinct wins in 7 events, then 2 identical golfers tied for 8th.
            var f = new List<EventFinish>();
            for (var i = 1; i <= 7; i++) f.Add(new EventFinish(i, i, 1));
            f.Add(new EventFinish(1, 100, 9)); f.Add(new EventFinish(1, 101, 9));
            var r = new AggregateEventsPlacementStrategy().Compute(f, Tables.GolfSub, 8, Tables.D);
            var p = r.Placements.Single(x => x.CompetitorId == 100);
            Assert.Equal((8, 9), (p.PlaceFrom, p.PlaceTo));
            Assert.Equal(20m, PlacementPoints.For(Tables.Standard, p.PlaceFrom, p.PlaceTo));
        }
    }

    public class StandingsTests
    {
        private static Dictionary<(int, int), Placement> P(params (int season, int comp, int from, int to)[] xs) =>
            xs.ToDictionary(x => (x.season, x.comp), x => new Placement(x.comp, x.from, x.to, Tables.D));

        [Fact]
        public void Undrafted_champion_scores_for_nobody_and_runner_up_stays_50()
        {
            var placements = P((1, 10, 1, 1), (1, 11, 2, 2));
            var rows = ContestStandingsCalculator.Compute(
                new[] { new StandingMember(1), new StandingMember(2) },
                new[] { new StandingPick(1, 1, 1, 11), new StandingPick(2, 1, 1, 12) },
                placements, Tables.Standard);
            Assert.Equal(50m, rows.Single(r => r.PoolUserId == 1).Points);
            Assert.Equal(0m, rows.Single(r => r.PoolUserId == 2).Points);
        }

        [Fact]
        public void Tiebreak_most_champions_first()
        {
            // M1: champion (80). M2: 50 + 30 = 80 → M1 wins on champions.
            var placements = P((1, 1, 1, 1), (1, 2, 2, 2), (2, 3, 3, 4));
            var rows = ContestStandingsCalculator.Compute(
                new[] { new StandingMember(1), new StandingMember(2) },
                new[] { new StandingPick(1, 1, 1, 1), new StandingPick(2, 1, 1, 2), new StandingPick(2, 2, 2, 3) },
                placements, Tables.Standard);
            Assert.Equal(1, rows[0].PoolUserId);
            Assert.Equal(1, rows[0].Rank);
            Assert.Equal(2, rows[1].Rank);
        }

        [Fact]
        public void Tiebreak_nfl_points_after_place_counts()
        {
            // Both 50 total, one runner-up each. M2's runner-up is in the NFL (season 9) → M2 ahead.
            var placements = P((1, 1, 2, 2), (9, 2, 2, 2));
            var rows = ContestStandingsCalculator.Compute(
                new[] { new StandingMember(1), new StandingMember(2) },
                new[] { new StandingPick(1, 1, 1, 1), new StandingPick(2, 2, 9, 2) },
                placements, Tables.Standard, new HashSet<int> { 9 });
            Assert.Equal(2, rows[0].PoolUserId);
            Assert.Equal(50m, rows[0].TiebreakPoints);
            Assert.Equal(new[] { 1, 2 }, rows.Select(r => r.Rank).ToArray());
        }

        [Fact]
        public void Tiebreak_place_counts_beat_nfl_points()
        {
            // M1: champion elsewhere (80). M2: NFL runner-up 50 + 3rd-4th 30 = 80. M1 wins on champions despite 0 NFL pts.
            var placements = P((1, 1, 1, 1), (9, 2, 2, 2), (1, 3, 3, 4));
            var rows = ContestStandingsCalculator.Compute(
                new[] { new StandingMember(1), new StandingMember(2) },
                new[] { new StandingPick(1, 1, 1, 1), new StandingPick(2, 1, 9, 2), new StandingPick(2, 2, 1, 3) },
                placements, Tables.Standard, new HashSet<int> { 9 });
            Assert.Equal(1, rows[0].PoolUserId);
        }

        [Fact]
        public void Tied_on_everything_shares_rank()
        {
            var placements = P((1, 1, 3, 4), (1, 2, 3, 4));
            var picks = new[] { new StandingPick(1, 1, 1, 1), new StandingPick(2, 1, 1, 2), new StandingPick(3, 1, 1, 3) };
            var rows = ContestStandingsCalculator.Compute(
                new[] { new StandingMember(1), new StandingMember(2), new StandingMember(3) },
                picks, placements, Tables.Standard, new HashSet<int> { 9 });
            Assert.Equal(new[] { 1, 1, 3 }, rows.Select(r => r.Rank).ToArray());
        }

        [Fact]
        public void Nfl_tiebreak_uses_penalized_points()
        {
            // Undrafted NFL champ (5) halves the drafted runner-up (6): NFL tiebreak counts the 25 actually scored.
            var placements = P((9, 5, 1, 1), (9, 6, 2, 2));
            var rows = ContestStandingsCalculator.Compute(
                new[] { new StandingMember(1) },
                new[] { new StandingPick(1, 1, 9, 6) },
                placements, Tables.Standard, new HashSet<int> { 9 }, undraftedPenalty: true);
            Assert.Equal(25m, rows[0].TiebreakPoints);
        }

        // NFL-ish: undrafted 20 lost in semis (3-4). Drafted 21 lost the other semi (3-4), 22 lost divisional (5-8),
        // 23 won it all, 24 lost wild card (9-14, 0 pts).
        private static readonly Dictionary<(int, int), Placement> Nfl =
            P((1, 23, 1, 1), (1, 20, 3, 4), (1, 21, 3, 4), (1, 22, 5, 8), (1, 24, 9, 14));
        private static readonly StandingPick[] NflPicks =
            { new(1, 1, 1, 21), new(1, 2, 1, 22), new(2, 1, 1, 23), new(2, 2, 1, 24) };
        private static readonly StandingMember[] Two = { new(1), new(2) };

        [Fact]
        public void Penalty_off_scores_actual_places()
        {
            var rows = ContestStandingsCalculator.Compute(Two, NflPicks, Nfl, Tables.Standard);
            var m1 = rows.Single(r => r.PoolUserId == 1);
            Assert.Equal(30m + 20m, m1.Points);
            Assert.All(m1.Picks, p => Assert.Null(p.BehindUndraftedId));
        }

        [Fact]
        public void Penalty_halves_teams_a_full_round_behind_undrafted_same_round_untouched()
        {
            var rows = ContestStandingsCalculator.Compute(Two, NflPicks, Nfl, Tables.Standard, undraftedPenalty: true);
            var m1 = rows.Single(r => r.PoolUserId == 1);
            var semi = m1.Picks.Single(p => p.Pick.CompetitorId == 21);
            var div = m1.Picks.Single(p => p.Pick.CompetitorId == 22);
            Assert.Equal(30m, semi.Points);          // lost same round as the undrafted team
            Assert.Null(semi.BehindUndraftedId);
            Assert.Equal(10m, div.Points);           // 20 → half
            Assert.Equal(20, div.BehindUndraftedId);
            Assert.Equal(40m, m1.Points);

            var m2 = rows.Single(r => r.PoolUserId == 2);
            Assert.Equal(80m, m2.Points);            // champion is above everyone
            Assert.Null(m2.Picks.Single(p => p.Pick.CompetitorId == 24).BehindUndraftedId); // 0 pts, nothing to cut
        }

        [Fact]
        public void Penalty_is_flat_half_not_stacked_and_blames_closest_undrafted()
        {
            // Undrafted champion (30) and undrafted runner-up (31) both ahead of drafted semifinalist 32.
            var pl = P((1, 30, 1, 1), (1, 31, 2, 2), (1, 32, 3, 4));
            var rows = ContestStandingsCalculator.Compute(new[] { new StandingMember(1) },
                new[] { new StandingPick(1, 1, 1, 32) }, pl, Tables.Standard, undraftedPenalty: true);
            var p = rows[0].Picks.Single();
            Assert.Equal(15m, p.Points);
            Assert.Equal(31, p.BehindUndraftedId);
        }

        [Fact]
        public void Penalty_only_counts_undrafted_in_the_same_season()
        {
            // Undrafted champion in season 2 doesn't touch season 1.
            var pl = P((2, 40, 1, 1), (1, 41, 2, 2), (2, 42, 2, 2));
            var rows = ContestStandingsCalculator.Compute(new[] { new StandingMember(1) },
                new[] { new StandingPick(1, 1, 1, 41), new StandingPick(1, 2, 2, 42) }, pl, Tables.Standard, undraftedPenalty: true);
            Assert.Equal(50m, rows[0].Picks.Single(x => x.Pick.CompetitorId == 41).Points);
            Assert.Equal(25m, rows[0].Picks.Single(x => x.Pick.CompetitorId == 42).Points);
        }

        [Fact]
        public void Penalty_ignores_teams_drafted_by_anyone_in_the_pool()
        {
            // 50 is drafted by member 2, so member 1's runner-up behind it keeps full points.
            var pl = P((1, 50, 1, 1), (1, 51, 2, 2));
            var rows = ContestStandingsCalculator.Compute(Two,
                new[] { new StandingPick(1, 1, 1, 51), new StandingPick(2, 1, 1, 50) }, pl, Tables.Standard, undraftedPenalty: true);
            Assert.Equal(50m, rows.Single(r => r.PoolUserId == 1).Points);
        }
    }
}
