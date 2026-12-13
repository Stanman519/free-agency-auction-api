using System;
using System.Collections.Generic;
using System.Linq;
using FreeAgencyAuctionAPI.MultiSportDraft.Engine;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.MultiSportDraft
{
    public class SnakeOrderTests
    {
        [Theory]
        [InlineData(1, 4, 1, 1)]
        [InlineData(4, 4, 1, 4)]
        [InlineData(5, 4, 2, 4)]
        [InlineData(8, 4, 2, 1)]
        [InlineData(9, 4, 3, 1)]
        [InlineData(3, 1, 3, 1)]
        public void SlotFor_snakes(int overall, int members, int round, int slot)
        {
            Assert.Equal((round, slot), SnakeOrder.SlotFor(overall, members));
        }
    }

    public class PickValidatorTests
    {
        // Leagues: 1 = big (30 teams), 2 = small (WNBA-like)
        private static List<FieldCompetitor> Field(int big, int small) =>
            Enumerable.Range(1, big).Select(i => new FieldCompetitor(100 + i, 1, i, $"Big{i}"))
                .Concat(Enumerable.Range(1, small).Select(i => new FieldCompetitor(200 + i, 2, i, $"Small{i}")))
                .ToList();

        private static DraftSnapshot Snap(int members, int rounds, List<FieldCompetitor> field, IEnumerable<DraftedPick> picks,
            int minBig = 1, int minSmall = 1) =>
            new(rounds,
                Enumerable.Range(1, members).Select(i => new DraftMember(i, i)),
                new[] { new DraftLeagueRequirement(1, minBig), new DraftLeagueRequirement(2, minSmall) },
                field, picks);

        [Fact]
        public void Legal_when_no_pressure()
        {
            var s = Snap(2, 4, Field(30, 10), Array.Empty<DraftedPick>());
            Assert.True(PickValidator.Validate(s, 1, 101).Ok);
            Assert.True(PickValidator.Validate(s, 1, 201).Ok);
        }

        [Fact]
        public void Rejects_taken_and_unknown()
        {
            var s = Snap(2, 4, Field(30, 10), new[] { new DraftedPick(2, 1, 101) });
            Assert.Equal("Already drafted.", PickValidator.Validate(s, 1, 101).Reason);
            Assert.False(PickValidator.Validate(s, 1, 999).Ok);
        }

        [Fact]
        public void Small_league_with_no_slack_blocks_flex()
        {
            // 3 members, small league has exactly 3 teams → no flex picks there.
            var s = Snap(3, 4, Field(30, 3), new[] { new DraftedPick(1, 2, 201) });
            var r = PickValidator.Validate(s, 1, 202); // member 1 already has a small team → flex
            Assert.False(r.Ok);
            Assert.Contains("still needed by others", r.Reason);
            Assert.True(PickValidator.Validate(s, 2, 202).Ok); // member 2 still needs it → required pick is fine
        }

        [Fact]
        public void Small_league_with_slack_allows_limited_flex()
        {
            // 3 members, 4 small teams → exactly one flex pick in the whole draft.
            var picks = new List<DraftedPick> { new(1, 2, 201) };
            var s = Snap(3, 4, Field(30, 4), picks);
            Assert.True(PickValidator.Validate(s, 1, 202).Ok);
            picks.Add(new DraftedPick(1, 2, 202));
            s = Snap(3, 4, Field(30, 4), picks);
            Assert.False(PickValidator.Validate(s, 1, 203).Ok);
        }

        [Fact]
        public void Last_pick_must_fill_last_need()
        {
            // 2 rounds, member 1 already took a big team → last pick must be small.
            var s = Snap(2, 2, Field(30, 10), new[] { new DraftedPick(1, 1, 101) });
            Assert.False(PickValidator.Validate(s, 1, 102).Ok);
            Assert.True(PickValidator.Validate(s, 1, 201).Ok);
        }

        [Fact]
        public void Two_needs_with_one_pick_left_rejected()
        {
            // 3 rounds, two flex big picks already → the third must be... but 2 needs remain impossible → already stuck is prevented earlier.
            var s = Snap(1, 3, Field(30, 10), new[] { new DraftedPick(1, 1, 101) });
            // After a 2nd big pick: 1 pick left, 1 need (small) → ok.
            Assert.True(PickValidator.Validate(s, 1, 102).Ok);
            // With minSmall = 2: after a 2nd big pick, 1 pick left but 2 small needed → rejected.
            var s2 = Snap(1, 3, Field(30, 10), new[] { new DraftedPick(1, 1, 101) }, minSmall: 2);
            Assert.False(PickValidator.Validate(s2, 1, 102).Ok);
            Assert.True(PickValidator.Validate(s2, 1, 201).Ok);
        }

        [Fact]
        public void Flex_unlimited_in_big_league()
        {
            var picks = Enumerable.Range(1, 5).Select(i => new DraftedPick(1, 1, 100 + i)).ToList();
            var s = Snap(2, 10, Field(30, 10), picks);
            Assert.True(PickValidator.Validate(s, 1, 110).Ok);
        }

        [Fact]
        public void Setup_validation_catches_small_fields()
        {
            var errors = PickValidator.ValidateSetup(16, 14,
                new[] { new DraftLeagueRequirement(1, 1), new DraftLeagueRequirement(2, 1) }, Field(30, 15));
            Assert.Contains(errors, e => e.Contains("League 2"));
            Assert.Contains(errors, e => e.Contains("members x rounds"));
            Assert.Empty(PickValidator.ValidateSetup(4, 3,
                new[] { new DraftLeagueRequirement(1, 1), new DraftLeagueRequirement(2, 1) }, Field(30, 15)));
        }
    }

    public class OddsTests
    {
        [Theory]
        [InlineData(450, 0.181818)]
        [InlineData(100, 0.5)]
        [InlineData(-120, 0.545455)]
        [InlineData(-300, 0.75)]
        public void American_odds_to_implied(int american, double expected) =>
            Assert.Equal((decimal)expected, Math.Round(Odds.Implied(american)!.Value, 6));

        [Fact]
        public void Zero_and_null_mean_no_odds() =>
            Assert.True(Odds.Implied(0) == null && Odds.Implied(null) == null);

        [Fact]
        public void Normalize_strips_vig_and_skips_missing()
        {
            // +100 and +100 = 0.5 + 0.5; +300 = 0.25 → sum 1.25 → 0.4/0.4/0.2.
            var n = Odds.Normalize(new (int, int?)[] { (1, 100), (2, 100), (3, 300), (4, null) });
            Assert.Equal(0.4m, n[1]);
            Assert.Equal(0.2m, n[3]);
            Assert.False(n.ContainsKey(4));
            Assert.Empty(Odds.Normalize(new (int, int?)[] { (1, null) }));
        }
    }

    public class AutopickerTests
    {
        [Fact]
        public void Title_probability_beats_per_sport_rank_across_leagues()
        {
            // Both leagues unfilled: league 2's #1 (10%) loses to league 1's #3 (25%). Unpriced fall back to rank.
            var field = new List<FieldCompetitor>
            {
                new(1, 1, 3, "Big 3", 0.25m), new(2, 2, 1, "Small 1", 0.10m), new(3, 1, 1, "Big unpriced")
            };
            var s = new DraftSnapshot(2, new[] { new DraftMember(1, 1) },
                new[] { new DraftLeagueRequirement(1, 1), new DraftLeagueRequirement(2, 1) }, field, Array.Empty<DraftedPick>());
            Assert.Equal(1, Autopicker.Choose(s, 1)!.CompetitorId);
        }

        [Fact]
        public void Prefers_unfilled_league_then_rank()
        {
            var field = new List<FieldCompetitor>
            {
                new(1, 1, 1, "Big best"), new(2, 1, 2, "Big 2"), new(3, 1, 3, "Big 3"),
                new(4, 2, 5, "Small 5"), new(5, 2, null, "Small unranked"), new(6, 2, 2, "Small 2")
            };
            var s = new DraftSnapshot(3, new[] { new DraftMember(1, 1) },
                new[] { new DraftLeagueRequirement(1, 1), new DraftLeagueRequirement(2, 1) }, field,
                new[] { new DraftedPick(1, 1, 1) });
            Assert.Equal(6, Autopicker.Choose(s, 1)!.CompetitorId);
        }

        [Fact]
        public void Skips_illegal_flex()
        {
            var field = new List<FieldCompetitor>
            {
                new(1, 2, 1, "Small 1"), new(2, 2, 2, "Small 2"), new(3, 1, 9, "Big"), new(7, 1, 10, "Big 2")
            };
            // Member 1 has filled both leagues; small league has 1 left and member 2 needs it → must take Big.
            var s = new DraftSnapshot(4, new[] { new DraftMember(1, 1), new DraftMember(2, 2) },
                new[] { new DraftLeagueRequirement(1, 1), new DraftLeagueRequirement(2, 1) }, field,
                new[] { new DraftedPick(1, 2, 1), new DraftedPick(1, 1, 99) });
            Assert.Equal(3, Autopicker.Choose(s, 1)!.CompetitorId);
        }
    }

    public class PickClockTests
    {
        private static readonly TimeZoneInfo Ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

        [Fact]
        public void No_quiet_hours_is_plain_addition()
        {
            var start = new DateTime(2027, 2, 15, 3, 0, 0, DateTimeKind.Utc);
            Assert.Equal(start.AddHours(12), PickClock.Deadline(start, TimeSpan.FromHours(12), null, null, Ny));
        }

        [Fact]
        public void Skips_overnight_window()
        {
            // 8pm ET Feb 15 = 01:00Z Feb 16. 8h clock, quiet 00:00–08:00 ET → 4h before midnight, 4h after 8am → 12pm ET = 17:00Z.
            var start = new DateTime(2027, 2, 16, 1, 0, 0, DateTimeKind.Utc);
            var d = PickClock.Deadline(start, TimeSpan.FromHours(8), new TimeOnly(0, 0), new TimeOnly(8, 0), Ny);
            Assert.Equal(new DateTime(2027, 2, 16, 17, 0, 0, DateTimeKind.Utc), d);
        }

        [Fact]
        public void Start_inside_window_waits_for_end()
        {
            // 2am ET = 07:00Z. Clock starts at 8am ET (13:00Z) → +1h = 14:00Z.
            var start = new DateTime(2027, 2, 16, 7, 0, 0, DateTimeKind.Utc);
            var d = PickClock.Deadline(start, TimeSpan.FromHours(1), new TimeOnly(0, 0), new TimeOnly(8, 0), Ny);
            Assert.Equal(new DateTime(2027, 2, 16, 14, 0, 0, DateTimeKind.Utc), d);
        }

        [Fact]
        public void Spans_multiple_nights()
        {
            // 16 active hours/day. 40h clock from 8am ET Mon → Mon 16h, Tue 16h, Wed 8h → Wed 4pm ET.
            var start = new DateTime(2027, 2, 15, 13, 0, 0, DateTimeKind.Utc); // Mon 8am ET
            var d = PickClock.Deadline(start, TimeSpan.FromHours(40), new TimeOnly(0, 0), new TimeOnly(8, 0), Ny);
            Assert.Equal(new DateTime(2027, 2, 17, 21, 0, 0, DateTimeKind.Utc), d);
        }

        [Fact]
        public void Crossing_midnight_window_and_dst()
        {
            // DST starts 2027-03-14 2am ET. Quiet 23:00–07:00. Start Sat 3/13 10pm EST (03:00Z 3/14), 2h clock
            // → 1h to 11pm, resume 7am EDT (11:00Z) + 1h = 12:00Z.
            var start = new DateTime(2027, 3, 14, 3, 0, 0, DateTimeKind.Utc);
            var d = PickClock.Deadline(start, TimeSpan.FromHours(2), new TimeOnly(23, 0), new TimeOnly(7, 0), Ny);
            Assert.Equal(new DateTime(2027, 3, 14, 12, 0, 0, DateTimeKind.Utc), d);
        }
    }
}
