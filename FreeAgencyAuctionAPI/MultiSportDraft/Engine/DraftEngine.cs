#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FreeAgencyAuctionAPI.MultiSportDraft.Engine
{
    // Pure, DB-free draft logic. Everything here is deterministic and unit tested.

    public sealed record DraftMember(int PoolUserId, int Slot);
    public sealed record DraftLeagueRequirement(int SportLeagueId, int MinPicks);
    public sealed record DraftedPick(int PoolUserId, int SportLeagueId, int CompetitorId);
    /// <param name="TitleProb">Normalized title probability within its season (see <see cref="Odds"/>); null = no odds.</param>
    public sealed record FieldCompetitor(int CompetitorId, int SportLeagueId, int? DefaultRank, string Name, decimal? TitleProb = null);

    public static class Odds
    {
        /// <summary>American odds → implied probability (includes the book's vig). +450 → 0.1818, -120 → 0.5455.</summary>
        public static decimal? Implied(int? american) => american switch
        {
            null or 0 => null,
            > 0 => 100m / (american.Value + 100m),
            _ => -american.Value / (-american.Value + 100m)
        };

        /// <summary>
        /// Implied probabilities scaled so one season's field sums to 1, which strips the vig. Books pad long fields
        /// (CBB, golf) far more than short ones (NFL), so raw implied probs aren't comparable across sports; normalized ones are.
        /// </summary>
        public static Dictionary<T, decimal> Normalize<T>(IEnumerable<(T Key, int? American)> field) where T : notnull
        {
            var implied = field.Select(f => (f.Key, P: Implied(f.American))).Where(x => x.P != null).ToList();
            var sum = implied.Sum(x => x.P!.Value);
            return sum <= 0 ? new Dictionary<T, decimal>() : implied.ToDictionary(x => x.Key, x => x.P!.Value / sum);
        }
    }

    public static class SnakeOrder
    {
        /// <summary>1-based overall pick → 1-based round and draft slot. Odd rounds ascend, even rounds descend.</summary>
        public static (int Round, int Slot) SlotFor(int overallPick, int memberCount)
        {
            if (memberCount < 1) throw new ArgumentOutOfRangeException(nameof(memberCount));
            if (overallPick < 1) throw new ArgumentOutOfRangeException(nameof(overallPick));
            var round = (overallPick - 1) / memberCount + 1;
            var pos = (overallPick - 1) % memberCount + 1;
            var slot = round % 2 == 1 ? pos : memberCount + 1 - pos;
            return (round, slot);
        }

        public static int TotalPicks(int memberCount, int rounds) => memberCount * rounds;
    }

    /// <summary>Immutable view of a draft, enough to validate picks and autopick.</summary>
    public sealed class DraftSnapshot
    {
        public int Rounds { get; }
        public IReadOnlyList<DraftMember> Members { get; }
        public IReadOnlyDictionary<int, int> MinPicksByLeague { get; }
        public IReadOnlyList<FieldCompetitor> Field { get; }
        public IReadOnlyList<DraftedPick> Picks { get; }

        private readonly HashSet<int> _taken;
        private readonly Dictionary<int, FieldCompetitor> _fieldById;
        private readonly Dictionary<(int member, int league), int> _countByMemberLeague;
        private readonly Dictionary<int, int> _picksByMember;
        private readonly Dictionary<int, int> _availableByLeague;

        public DraftSnapshot(int rounds, IEnumerable<DraftMember> members, IEnumerable<DraftLeagueRequirement> leagues,
            IEnumerable<FieldCompetitor> field, IEnumerable<DraftedPick> picks)
        {
            Rounds = rounds;
            Members = members.OrderBy(m => m.Slot).ToList();
            MinPicksByLeague = leagues.ToDictionary(l => l.SportLeagueId, l => l.MinPicks);
            Field = field.Where(f => MinPicksByLeague.ContainsKey(f.SportLeagueId)).ToList();
            Picks = picks.ToList();

            _taken = Picks.Select(p => p.CompetitorId).ToHashSet();
            _fieldById = Field.ToDictionary(f => f.CompetitorId);
            _countByMemberLeague = Picks.GroupBy(p => (p.PoolUserId, p.SportLeagueId)).ToDictionary(g => g.Key, g => g.Count());
            _picksByMember = Picks.GroupBy(p => p.PoolUserId).ToDictionary(g => g.Key, g => g.Count());
            _availableByLeague = MinPicksByLeague.Keys.ToDictionary(
                l => l, l => Field.Count(f => f.SportLeagueId == l && !_taken.Contains(f.CompetitorId)));
        }

        public bool IsTaken(int competitorId) => _taken.Contains(competitorId);
        public FieldCompetitor? FieldEntry(int competitorId) => _fieldById.TryGetValue(competitorId, out var f) ? f : null;
        public int Count(int poolUserId, int sportLeagueId) => _countByMemberLeague.TryGetValue((poolUserId, sportLeagueId), out var c) ? c : 0;
        public int PicksMade(int poolUserId) => _picksByMember.TryGetValue(poolUserId, out var c) ? c : 0;
        public int Available(int sportLeagueId) => _availableByLeague.TryGetValue(sportLeagueId, out var c) ? c : 0;

        /// <summary>Leagues where the member still owes picks, with how many.</summary>
        public IReadOnlyDictionary<int, int> Unfilled(int poolUserId) => MinPicksByLeague
            .Select(kv => (kv.Key, need: Math.Max(0, kv.Value - Count(poolUserId, kv.Key))))
            .Where(x => x.need > 0)
            .ToDictionary(x => x.Key, x => x.need);

        /// <summary>Total picks other members still owe in a league.</summary>
        public int OthersNeed(int poolUserId, int sportLeagueId)
        {
            var min = MinPicksByLeague.TryGetValue(sportLeagueId, out var m) ? m : 0;
            return Members.Where(x => x.PoolUserId != poolUserId).Sum(x => Math.Max(0, min - Count(x.PoolUserId, sportLeagueId)));
        }
    }

    public sealed record PickCheck(bool Ok, string? Reason)
    {
        public static readonly PickCheck Legal = new(true, null);
        public static PickCheck Illegal(string reason) => new(false, reason);
    }

    public static class PickValidator
    {
        /// <summary>Server-side check for one pick. Does not check whose turn it is (caller does).</summary>
        public static PickCheck Validate(DraftSnapshot s, int poolUserId, int competitorId)
        {
            var entry = s.FieldEntry(competitorId);
            if (entry == null) return PickCheck.Illegal("Not in this pool's field.");
            if (s.IsTaken(competitorId)) return PickCheck.Illegal("Already drafted.");
            return ValidateLeague(s, poolUserId, entry.SportLeagueId);
        }

        /// <summary>Legality depends only on the league once the competitor is available, so the UI can grey out whole leagues.</summary>
        public static PickCheck ValidateLeague(DraftSnapshot s, int poolUserId, int sportLeagueId)
        {
            if (!s.MinPicksByLeague.TryGetValue(sportLeagueId, out var minL)) return PickCheck.Illegal("League not in this pool.");
            if (s.Members.All(m => m.PoolUserId != poolUserId)) return PickCheck.Illegal("Not a member of this pool.");

            var made = s.PicksMade(poolUserId);
            if (made >= s.Rounds) return PickCheck.Illegal("All picks already made.");
            if (s.Available(sportLeagueId) < 1) return PickCheck.Illegal("No competitors left in this league.");

            // Rule 1: own requirements stay satisfiable.
            var mineBefore = s.Count(poolUserId, sportLeagueId);
            var picksRemainingAfter = s.Rounds - made - 1;
            var unfilledAfter = s.MinPicksByLeague.Sum(kv =>
                Math.Max(0, kv.Value - (s.Count(poolUserId, kv.Key) + (kv.Key == sportLeagueId ? 1 : 0))));
            if (picksRemainingAfter < unfilledAfter)
                return PickCheck.Illegal($"You still need {unfilledAfter} required league(s) with {picksRemainingAfter} pick(s) left.");

            // Rule 2: a flex pick can't strand other members' requirements.
            var isFlex = mineBefore >= minL;
            if (isFlex)
            {
                var availableAfter = s.Available(sportLeagueId) - 1;
                var othersNeed = s.OthersNeed(poolUserId, sportLeagueId);
                if (availableAfter < othersNeed)
                    return PickCheck.Illegal($"Only {availableAfter + 1} left and {othersNeed} still needed by others.");
            }
            return PickCheck.Legal;
        }

        /// <summary>Pool setup sanity: guarantees a legal pick always exists for everyone.</summary>
        public static IReadOnlyList<string> ValidateSetup(int memberCount, int rounds,
            IEnumerable<DraftLeagueRequirement> leagues, IEnumerable<FieldCompetitor> field)
        {
            var errors = new List<string>();
            var reqs = leagues.ToList();
            var fieldList = field.ToList();
            var requiredPicks = reqs.Sum(r => r.MinPicks);
            if (memberCount < 1) errors.Add("Pool needs at least one member.");
            if (rounds < requiredPicks) errors.Add($"Rounds ({rounds}) must be at least the required picks ({requiredPicks}).");
            foreach (var r in reqs)
            {
                var size = fieldList.Count(f => f.SportLeagueId == r.SportLeagueId);
                if (size < memberCount * r.MinPicks)
                    errors.Add($"League {r.SportLeagueId}: field of {size} is smaller than {memberCount} members x {r.MinPicks} required.");
            }
            var leagueIds = reqs.Select(r => r.SportLeagueId).ToHashSet();
            var total = fieldList.Count(f => leagueIds.Contains(f.SportLeagueId));
            if (total < memberCount * rounds)
                errors.Add($"Total field ({total}) is smaller than members x rounds ({memberCount * rounds}).");
            return errors;
        }
    }

    public static class QueuePicker
    {
        /// <summary>
        /// First queued competitor that is still available and legal for this member; else the normal autopick.
        /// FromQueue says which, for the audit log.
        /// </summary>
        public static (FieldCompetitor? Pick, bool FromQueue) Choose(DraftSnapshot s, int poolUserId, IReadOnlyList<int>? queue)
        {
            foreach (var id in queue ?? Array.Empty<int>())
            {
                if (s.IsTaken(id) || !PickValidator.Validate(s, poolUserId, id).Ok) continue;
                var f = s.Field.FirstOrDefault(x => x.CompetitorId == id);
                if (f != null) return (f, true);
            }
            return (Autopicker.Choose(s, poolUserId), false);
        }
    }

    public static class Autopicker
    {
        /// <summary>
        /// Best legal available competitor. Order: leagues the member still needs first, then title probability
        /// (comparable across sports; null last), then default rank (null last), then name.
        /// Returns null only if nothing is legal (prevented by setup validation).
        /// </summary>
        public static FieldCompetitor? Choose(DraftSnapshot s, int poolUserId)
        {
            var unfilled = s.Unfilled(poolUserId);
            var legalByLeague = s.MinPicksByLeague.Keys.ToDictionary(l => l, l => PickValidator.ValidateLeague(s, poolUserId, l).Ok);
            return s.Field
                .Where(f => !s.IsTaken(f.CompetitorId) && legalByLeague[f.SportLeagueId])
                .OrderBy(f => unfilled.ContainsKey(f.SportLeagueId) ? 0 : 1)
                .ThenByDescending(f => f.TitleProb ?? -1m)
                .ThenBy(f => f.DefaultRank ?? int.MaxValue)
                .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.CompetitorId)
                .FirstOrDefault();
        }
    }

    public static class PickClock
    {
        /// <summary>
        /// Deadline for a pick clock of <paramref name="duration"/> starting at <paramref name="startUtc"/>,
        /// not counting time inside the daily quiet window (local time in <paramref name="tz"/>).
        /// No quiet window (either bound null, or equal) means plain start + duration.
        /// </summary>
        public static DateTime Deadline(DateTime startUtc, TimeSpan duration, TimeOnly? quietStart, TimeOnly? quietEnd, TimeZoneInfo tz)
        {
            startUtc = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc);
            if (quietStart == null || quietEnd == null || quietStart == quietEnd) return startUtc + duration;

            var cursor = startUtc;
            var remaining = duration;
            foreach (var (wStart, wEnd) in QuietWindows(startUtc, quietStart.Value, quietEnd.Value, tz))
            {
                if (wEnd <= cursor) continue;
                if (wStart <= cursor) { cursor = wEnd; continue; }
                var gap = wStart - cursor;
                if (remaining <= gap) return cursor + remaining;
                remaining -= gap;
                cursor = wEnd;
            }
            return cursor + remaining; // unreachable in practice (windows are effectively unbounded)
        }

        public static bool IsQuiet(DateTime utc, TimeOnly? quietStart, TimeOnly? quietEnd, TimeZoneInfo tz)
        {
            if (quietStart == null || quietEnd == null || quietStart == quietEnd) return false;
            utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
            return QuietWindows(utc, quietStart.Value, quietEnd.Value, tz).Take(3).Any(w => w.start <= utc && utc < w.end);
        }

        private static IEnumerable<(DateTime start, DateTime end)> QuietWindows(DateTime fromUtc, TimeOnly qs, TimeOnly qe, TimeZoneInfo tz)
        {
            var localDay = TimeZoneInfo.ConvertTimeFromUtc(fromUtc, tz).Date.AddDays(-1);
            for (var i = 0; i < 3660; i++)
            {
                var d = localDay.AddDays(i);
                var s = d + qs.ToTimeSpan();
                var e = (qe > qs ? d : d.AddDays(1)) + qe.ToTimeSpan();
                yield return (LocalToUtc(s, tz), LocalToUtc(e, tz));
            }
        }

        private static DateTime LocalToUtc(DateTime local, TimeZoneInfo tz)
        {
            local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            if (tz.IsInvalidTime(local)) local = local.AddHours(1); // spring-forward gap
            return TimeZoneInfo.ConvertTimeToUtc(local, tz);
        }
    }
}
