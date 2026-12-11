using System.Collections.Generic;
using System.Linq;

namespace FreeAgencyAuctionAPI.Services
{
    /// <summary>
    /// NFL playoff confidence point scale. Each round continues from the previous:
    /// Wild Card (6 games) 1-6, Divisional (4) 4-7, Conference (2) 7-8, Super Bowl (1) 9.
    /// i.e. the top value for week w is 5 + w. Mirrors react-fa-auction Common.tsx confidencePoints.
    /// </summary>
    public static class ConfidencePoints
    {
        public static List<int> Expected(int week, int matchupCount)
        {
            if (matchupCount <= 0) return new List<int>();
            var top = week >= 1 ? 5 + week : matchupCount;
            var bottom = top - matchupCount + 1;
            // Non-standard week/count combos (bonus games, test pools) fall back to 1..N.
            if (bottom < 1) return Enumerable.Range(1, matchupCount).ToList();
            return Enumerable.Range(bottom, matchupCount).ToList();
        }
    }
}
