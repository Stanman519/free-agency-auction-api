#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FreeAgencyAuctionAPI.MultiSportDraft.Engine
{
    /// <summary>A competitor's final spot in one sports season: it occupies places PlaceFrom..PlaceTo (a tie or a bracket tier).</summary>
    public sealed record Placement(int CompetitorId, int PlaceFrom, int PlaceTo, DateOnly DecidedOn);

    public static class PlacementPoints
    {
        /// <summary>Totals are rounded before comparing so repeating decimals (11/3) don't break ties.</summary>
        public const int CompareDecimals = 6;

        /// <summary>
        /// Points for occupying places from..to: average of table[from..min(to, N)] where N = last place in the table.
        /// Clamped, so a tie straddling the last scoring place still gets that place's points. Places past N score 0.
        /// </summary>
        public static decimal For(IReadOnlyDictionary<int, decimal> table, int from, int to)
        {
            if (table.Count == 0 || to < from) return 0m;
            var n = table.Keys.Max();
            if (from > n) return 0m;
            var last = Math.Min(to, n);
            decimal sum = 0m;
            for (var p = from; p <= last; p++) sum += table.TryGetValue(p, out var v) ? v : 0m;
            return sum / (last - from + 1);
        }

        public static decimal Round(decimal d) => Math.Round(d, CompareDecimals);
    }

    public sealed record BracketRound(int RoundId, int RoundOrder, int PlaceFrom, int PlaceTo);
    public sealed record BracketElimination(int CompetitorId, int? RoundId, bool IsChampion, DateOnly DecidedOn);

    public interface IPlacementStrategy
    {
        string Method { get; }
    }

    public sealed class BracketPlacementStrategy : IPlacementStrategy
    {
        public string Method => "bracket";

        public IReadOnlyList<Placement> Compute(IEnumerable<BracketRound> rounds, IEnumerable<BracketElimination> eliminations)
        {
            var byId = rounds.ToDictionary(r => r.RoundId);
            var result = new List<Placement>();
            foreach (var e in eliminations)
            {
                if (e.IsChampion) { result.Add(new Placement(e.CompetitorId, 1, 1, e.DecidedOn)); continue; }
                if (e.RoundId is int rid && byId.TryGetValue(rid, out var r))
                    result.Add(new Placement(e.CompetitorId, r.PlaceFrom, r.PlaceTo, e.DecidedOn));
                else
                    throw new ArgumentException($"Elimination for competitor {e.CompetitorId} references unknown round {e.RoundId}.");
            }
            return result;
        }
    }

    public sealed record EventFinish(int EventId, int CompetitorId, int? FinishPos);

    public sealed record GolferLine(int CompetitorId, decimal SubPoints, IReadOnlyList<int> Finishes,
        IReadOnlyDictionary<int, decimal> SubPointsByEvent, int Rank, int RankTo);

    public sealed record AggregateResult(IReadOnlyList<GolferLine> Leaderboard, IReadOnlyList<Placement> Placements);

    public sealed class AggregateEventsPlacementStrategy : IPlacementStrategy
    {
        public string Method => "aggregate-events";

        /// <param name="finishes">All event results so far (null finish = MC/WD/DNP).</param>
        /// <param name="subPointTable">place → sub-points at a single event.</param>
        /// <param name="placementTableSize">How many season places score (8). Placements beyond it are dropped.</param>
        public AggregateResult Compute(IEnumerable<EventFinish> finishes, IReadOnlyDictionary<int, decimal> subPointTable,
            int placementTableSize, DateOnly decidedOn)
        {
            var list = finishes.ToList();

            // 1. Sub-points per event, ties share the clamped range average.
            var subByGolferEvent = new Dictionary<(int golfer, int evt), decimal>();
            foreach (var evt in list.GroupBy(f => f.EventId))
            {
                foreach (var tie in evt.Where(f => f.FinishPos.HasValue).GroupBy(f => f.FinishPos!.Value))
                {
                    var k = tie.Count();
                    var pts = PlacementPoints.For(subPointTable, tie.Key, tie.Key + k - 1);
                    foreach (var f in tie) subByGolferEvent[(f.CompetitorId, evt.Key)] = pts;
                }
            }

            // 2. Season lines.
            var lines = list.GroupBy(f => f.CompetitorId).Select(g => new
            {
                CompetitorId = g.Key,
                Total = g.Sum(f => subByGolferEvent.TryGetValue((g.Key, f.EventId), out var v) ? v : 0m),
                Finishes = g.Where(f => f.FinishPos.HasValue).Select(f => f.FinishPos!.Value).OrderBy(x => x).ToList(),
                ByEvent = g.ToDictionary(f => f.EventId, f => subByGolferEvent.TryGetValue((g.Key, f.EventId), out var v) ? v : 0m)
            }).ToList();

            var ordered = lines
                .OrderByDescending(l => PlacementPoints.Round(l.Total))
                .ThenBy(l => l.Finishes, FinishVectorComparer.Instance)
                .ThenBy(l => l.CompetitorId)
                .ToList();

            // 3. Group exact ties (same rounded total and same finish vector) into place ranges.
            var leaderboard = new List<GolferLine>();
            var placements = new List<Placement>();
            var i = 0;
            while (i < ordered.Count)
            {
                var j = i + 1;
                while (j < ordered.Count
                       && PlacementPoints.Round(ordered[j].Total) == PlacementPoints.Round(ordered[i].Total)
                       && FinishVectorComparer.Instance.Compare(ordered[j].Finishes, ordered[i].Finishes) == 0) j++;
                var from = i + 1;
                var to = j;
                for (var x = i; x < j; x++)
                {
                    var l = ordered[x];
                    leaderboard.Add(new GolferLine(l.CompetitorId, l.Total, l.Finishes, l.ByEvent, from, to));
                    if (l.Total > 0 && from <= placementTableSize)
                        placements.Add(new Placement(l.CompetitorId, from, to, decidedOn));
                }
                i = j;
            }
            return new AggregateResult(leaderboard, placements);
        }

        /// <summary>Best finish first (lower is better), then second-best…; a missing finish is worse than any finish.</summary>
        private sealed class FinishVectorComparer : IComparer<IReadOnlyList<int>>
        {
            public static readonly FinishVectorComparer Instance = new();
            public int Compare(IReadOnlyList<int>? a, IReadOnlyList<int>? b)
            {
                a ??= Array.Empty<int>(); b ??= Array.Empty<int>();
                var n = Math.Max(a.Count, b.Count);
                for (var i = 0; i < n; i++)
                {
                    var x = i < a.Count ? a[i] : int.MaxValue;
                    var y = i < b.Count ? b[i] : int.MaxValue;
                    if (x != y) return x.CompareTo(y);
                }
                return 0;
            }
        }
    }

    public sealed record StandingMember(int PoolUserId, int? ManualTiebreak);
    public sealed record StandingPick(int PoolUserId, int Round, int SeasonId, int CompetitorId);

    /// <param name="BehindUndraftedId">Undrafted competitor that finished a full round ahead and cut this pick's points (undrafted-penalty pools).</param>
    public sealed record ScoredPick(StandingPick Pick, Placement? Placement, decimal Points, int? BehindUndraftedId = null);

    public sealed record StandingRow(int PoolUserId, decimal Points, int Rank, IReadOnlyList<int> PlaceCounts,
        IReadOnlyList<decimal> PointsByRound, IReadOnlyList<ScoredPick> Picks);

    public static class ContestStandingsCalculator
    {
        public const decimal UndraftedPenaltyFactor = 0.5m;

        /// <summary>
        /// Standings for one pool. Placements are global per season (keyed by season + competitor);
        /// undrafted placements simply don't match a pick, so their points are lost and nobody moves up.
        /// undraftedPenalty: a drafted pick placed strictly below (PlaceFrom &gt; PlaceTo) any undrafted competitor in the
        /// same season scores × <see cref="UndraftedPenaltyFactor"/>. Same tier (lost in the same round) is not penalized.
        /// Tiebreaks: (1) most 1st places, then 2nd… by PlaceFrom; (2) points by draft round 1..R;
        /// (3) optional custom comparer (owner TBD); (4) commissioner's manual order; else shared rank.
        /// </summary>
        public static IReadOnlyList<StandingRow> Compute(
            IEnumerable<StandingMember> members,
            IEnumerable<StandingPick> picks,
            IReadOnlyDictionary<(int SeasonId, int CompetitorId), Placement> placements,
            IReadOnlyDictionary<int, decimal> placementTable,
            int rounds,
            IComparer<StandingRow>? tiebreak3 = null,
            bool undraftedPenalty = false)
        {
            var maxPlace = placementTable.Count == 0 ? 0 : placementTable.Keys.Max();
            var memberList = members.ToList();
            var pickList = picks.ToList();
            var byMember = pickList.GroupBy(p => p.PoolUserId).ToDictionary(g => g.Key, g => g.ToList());

            // Per season: undrafted placements, worst first, so the first one ahead of a pick is the closest.
            var undraftedBySeason = new Dictionary<int, List<Placement>>();
            if (undraftedPenalty)
            {
                var drafted = pickList.Select(p => (p.SeasonId, p.CompetitorId)).ToHashSet();
                undraftedBySeason = placements.Where(kv => !drafted.Contains(kv.Key))
                    .GroupBy(kv => kv.Key.SeasonId)
                    .ToDictionary(g => g.Key, g => g.Select(kv => kv.Value).OrderByDescending(x => x.PlaceTo).ToList());
            }

            var rows = memberList.Select(m =>
            {
                var scored = (byMember.TryGetValue(m.PoolUserId, out var ps) ? ps : new List<StandingPick>())
                    .Select(p =>
                    {
                        placements.TryGetValue((p.SeasonId, p.CompetitorId), out var pl);
                        var pts = pl == null ? 0m : PlacementPoints.For(placementTable, pl.PlaceFrom, pl.PlaceTo);
                        int? behind = null;
                        if (pl != null && pts > 0 && undraftedBySeason.TryGetValue(p.SeasonId, out var und))
                        {
                            var ahead = und.FirstOrDefault(u => u.PlaceTo < pl.PlaceFrom);
                            if (ahead != null) { behind = ahead.CompetitorId; pts *= UndraftedPenaltyFactor; }
                        }
                        return new ScoredPick(p, pl, pts, behind);
                    })
                    .OrderBy(s => s.Pick.Round)
                    .ToList();
                var placeCounts = Enumerable.Range(1, maxPlace)
                    .Select(place => scored.Count(s => s.Placement != null && s.Points > 0 && s.Placement.PlaceFrom == place))
                    .ToList();
                var byRound = Enumerable.Range(1, Math.Max(rounds, 0))
                    .Select(r => scored.Where(s => s.Pick.Round == r).Sum(s => s.Points))
                    .ToList();
                return (row: new StandingRow(m.PoolUserId, scored.Sum(s => s.Points), 0, placeCounts, byRound, scored), m.ManualTiebreak);
            }).ToList();

            int Cmp((StandingRow row, int? manual) a, (StandingRow row, int? manual) b, bool includeManual)
            {
                var c = PlacementPoints.Round(b.row.Points).CompareTo(PlacementPoints.Round(a.row.Points));
                if (c != 0) return c;
                for (var i = 0; i < a.row.PlaceCounts.Count; i++)
                    if ((c = b.row.PlaceCounts[i].CompareTo(a.row.PlaceCounts[i])) != 0) return c;
                for (var i = 0; i < a.row.PointsByRound.Count; i++)
                    if ((c = PlacementPoints.Round(b.row.PointsByRound[i]).CompareTo(PlacementPoints.Round(a.row.PointsByRound[i]))) != 0) return c;
                if (tiebreak3 != null && (c = tiebreak3.Compare(a.row, b.row)) != 0) return c;
                if (includeManual && a.manual.HasValue && b.manual.HasValue && (c = a.manual.Value.CompareTo(b.manual.Value)) != 0) return c;
                return 0;
            }

            var sorted = rows
                .OrderBy(x => x, Comparer<(StandingRow row, int? manual)>.Create((a, b) => Cmp(a, b, true)))
                .ThenBy(x => x.row.PoolUserId)
                .ToList();

            var result = new List<StandingRow>();
            for (var i = 0; i < sorted.Count; i++)
            {
                var rank = i > 0 && Cmp(sorted[i - 1], sorted[i], true) == 0 ? result[i - 1].Rank : i + 1;
                result.Add(sorted[i].row with { Rank = rank });
            }
            return result;
        }
    }
}
