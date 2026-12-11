using System.Collections.Generic;
using System.Linq;
using FreeAgencyAuctionAPI.Models.Confidence;
using FreeAgencyAuctionAPI.Services;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.Services
{
    public class ConfidencePickValidationServiceTests
    {
        private readonly ConfidencePickValidationService _svc = new();

        private static NflPickSubmission Submission(int ownerId, int[] points, List<PropPickDTO> props = null) => new()
        {
            Picks = points.Select((pts, i) => new NflPicksDTO
            {
                OwnerId = ownerId,
                MatchupId = 100 + i,
                Choice = 1,
                Points = pts
            }).ToList(),
            Props = props ?? new List<PropPickDTO>()
        };

        [Theory]
        [InlineData(1, 6, new[] { 1, 2, 3, 4, 5, 6 })]
        [InlineData(2, 4, new[] { 4, 5, 6, 7 })]
        [InlineData(3, 2, new[] { 7, 8 })]
        [InlineData(4, 1, new[] { 9 })]
        public void ConfidencePoints_MatchesNflPlayoffScale(int week, int count, int[] expected)
        {
            Assert.Equal(expected, ConfidencePoints.Expected(week, count));
        }

        [Fact]
        public void ConfidencePoints_FallsBackTo1ToN_WhenScaleWouldGoBelowOne()
        {
            Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8 }, ConfidencePoints.Expected(1, 8));
        }

        [Fact]
        public void Valid_WildCardSubmission_Passes()
        {
            var r = _svc.ValidatePickSubmission(Submission(5, new[] { 6, 5, 4, 3, 2, 1 }), 6, 0, ConfidencePoints.Expected(1, 6));
            Assert.True(r.IsValid);
            Assert.Equal(5, r.OwnerId);
        }

        [Fact]
        public void ShiftedPoints_Rejected_WhenScaleProvided()
        {
            // 10..15 is gap-free but not the Wild Card scale — used to pass.
            var r = _svc.ValidatePickSubmission(Submission(5, new[] { 10, 11, 12, 13, 14, 15 }), 6, 0, ConfidencePoints.Expected(1, 6));
            Assert.False(r.IsValid);
        }

        [Fact]
        public void DivisionalScale_RejectsWildCardPoints()
        {
            var r = _svc.ValidatePickSubmission(Submission(5, new[] { 1, 2, 3, 4 }), 4, 0, ConfidencePoints.Expected(2, 4));
            Assert.False(r.IsValid);
            Assert.True(_svc.ValidatePickSubmission(Submission(5, new[] { 4, 5, 6, 7 }), 4, 0, ConfidencePoints.Expected(2, 4)).IsValid);
        }

        [Fact]
        public void WrongPickCount_Rejected()
        {
            var r = _svc.ValidatePickSubmission(Submission(5, new[] { 1, 2, 3 }), 6, 0, ConfidencePoints.Expected(1, 6));
            Assert.False(r.IsValid);
        }

        [Fact]
        public void DuplicatePoints_Rejected()
        {
            var r = _svc.ValidatePickSubmission(Submission(5, new[] { 1, 1, 3, 4, 5, 6 }), 6, 0);
            Assert.False(r.IsValid);
        }

        [Fact]
        public void DuplicateMatchups_Rejected()
        {
            var s = Submission(5, new[] { 1, 2 });
            s.Picks[1].MatchupId = s.Picks[0].MatchupId;
            Assert.False(_svc.ValidatePickSubmission(s, 2, 0).IsValid);
        }

        [Fact]
        public void MixedOwners_Rejected()
        {
            var s = Submission(5, new[] { 1, 2 });
            s.Picks[1].OwnerId = 6;
            Assert.False(_svc.ValidatePickSubmission(s, 2, 0).IsValid);
        }

        [Fact]
        public void MissingChoice_Rejected()
        {
            var s = Submission(5, new[] { 1, 2 });
            s.Picks[0].Choice = null;
            Assert.False(_svc.ValidatePickSubmission(s, 2, 0).IsValid);
        }

        [Theory]
        [InlineData("A", true)]
        [InlineData("B", true)]
        [InlineData("C", false)]
        [InlineData("", false)]
        public void PropChoice_MustBeAOrB(string choice, bool valid)
        {
            var s = Submission(5, new[] { 1, 2 }, new List<PropPickDTO> { new() { OwnerId = 5, PropId = 1, Choice = choice } });
            Assert.Equal(valid, _svc.ValidatePickSubmission(s, 2, 1).IsValid);
        }

        [Fact]
        public void PropOwnerMismatch_Rejected()
        {
            var s = Submission(5, new[] { 1, 2 }, new List<PropPickDTO> { new() { OwnerId = 9, PropId = 1, Choice = "A" } });
            Assert.False(_svc.ValidatePickSubmission(s, 2, 1).IsValid);
        }

        [Fact]
        public void MissingProps_Rejected_WhenExpected()
        {
            Assert.False(_svc.ValidatePickSubmission(Submission(5, new[] { 1, 2 }), 2, 1).IsValid);
        }
    }
}
