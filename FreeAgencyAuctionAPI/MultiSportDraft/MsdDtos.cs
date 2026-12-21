#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FreeAgencyAuctionAPI.MultiSportDraft
{
    /// <summary>Service outcome: Status is an HTTP status code; Data is returned on success.</summary>
    public sealed record MsdResult(int Status, string? Error = null, object? Data = null)
    {
        public bool Ok => Status is >= 200 and < 300;
        public static MsdResult Success(object? data = null) => new(200, null, data);
        public static MsdResult BadRequest(string e) => new(400, e);
        public static MsdResult Forbidden(string e = "Not allowed.") => new(403, e);
        public static MsdResult NotFound(string e = "Not found.") => new(404, e);
        public static MsdResult Conflict(string e, object? data = null) => new(409, e, data);
    }

    // ───────── Draft room ─────────
    public class DraftStateDto
    {
        public int PoolId { get; set; }
        public string Name { get; set; } = "";
        public int Year { get; set; }
        public string Status { get; set; } = "";
        public int Rounds { get; set; }
        public int CurrentPick { get; set; }
        public int TotalPicks { get; set; }
        public int? CurrentRound { get; set; }
        public int? OnTheClockPoolUserId { get; set; }
        public DateTime? ClockStartedAt { get; set; }
        public DateTime? ClockExpiresAt { get; set; }
        public int? PausedRemainingSec { get; set; }
        public int PickClockMinutes { get; set; }
        public string? QuietStart { get; set; }
        public string? QuietEnd { get; set; }
        public string TimeZone { get; set; } = "";
        /// <summary>Drafted teams a full round behind an undrafted team score half.</summary>
        public bool UndraftedPenalty { get; set; }
        public DateTime ServerNow { get; set; }
        public int? ViewerPoolUserId { get; set; }
        public bool ViewerIsCommissioner { get; set; }
        public bool ViewerIsAdmin { get; set; }
        /// <summary>Viewer's own queue, already-taken ids dropped. Never other members'.</summary>
        public List<int> MyQueue { get; set; } = new();
        public bool MyAutoDraft { get; set; }
        public List<DraftMemberDto> Members { get; set; } = new();
        public List<DraftLeagueDto> Leagues { get; set; } = new();
        public List<DraftPickDto> Picks { get; set; } = new();
        /// <summary>sportLeagueId → null if legal for the member on the clock, else the reason.</summary>
        public Dictionary<int, string?> OnClockLegality { get; set; } = new();
    }

    public class DraftMemberDto
    {
        public int PoolUserId { get; set; }
        public int OwnerId { get; set; }
        public string DisplayName { get; set; } = "";
        public string? Avatar { get; set; }
        public int? Slot { get; set; }
        public bool IsCommissioner { get; set; }
        public bool AutoDraft { get; set; }
        /// <summary>Co-owners who also run this entry. DisplayName already reads "Alice &amp; Bob".</summary>
        public List<CoManagerDto> CoManagers { get; set; } = new();
        public int PicksMade { get; set; }
        /// <summary>sportLeagueId → picks still owed.</summary>
        public Dictionary<int, int> Unfilled { get; set; } = new();
    }

    public class CoManagerDto
    {
        public int OwnerId { get; set; }
        public string DisplayName { get; set; } = "";
    }

    public class DraftLeagueDto
    {
        public int SportLeagueId { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Logo { get; set; }
        public int SortOrder { get; set; }
        public int SeasonId { get; set; }
        public string SeasonLabel { get; set; } = "";
        public string SeasonStatus { get; set; } = "";
        public DateOnly? StartsOn { get; set; }
        public DateOnly? EndsOn { get; set; }
        public int MinPicks { get; set; }
        public int FieldSize { get; set; }
        public int Available { get; set; }
        public string ScoringMethod { get; set; } = "";
    }

    public class DraftPickDto
    {
        public int OverallPick { get; set; }
        public int Round { get; set; }
        public int PoolUserId { get; set; }
        public int SportLeagueId { get; set; }
        public int SeasonId { get; set; }
        public int CompetitorId { get; set; }
        public string CompetitorName { get; set; } = "";
        public string? Abbrev { get; set; }
        public string? Logo { get; set; }
        public bool IsAutopick { get; set; }
        public bool ByCommissioner { get; set; }
        public DateTime PickedAt { get; set; }
    }

    public class FieldCompetitorDto
    {
        public int CompetitorId { get; set; }
        public int SportLeagueId { get; set; }
        public int SeasonId { get; set; }
        public string Name { get; set; } = "";
        public string? Abbrev { get; set; }
        public string? Logo { get; set; }
        public string? Color { get; set; }
        public int? DefaultRank { get; set; }
        public string? ShortName { get; set; }
        public string? Location { get; set; }
        public string? Nickname { get; set; }
        public string? AltColor { get; set; }
        public string? LogoDark { get; set; }
        public string? Country { get; set; }
        public string? Conference { get; set; }
        public string? Division { get; set; }
        public int? TitleOdds { get; set; }
        /// <summary>Title probability normalized within the season (sums to 1). Cross-sport sort key.</summary>
        public decimal? TitleProb { get; set; }
        public DateTime? OddsUpdatedAt { get; set; }
        /// <summary>Odds are the current season's, standing in for the drafted season (UI shows *).</summary>
        public bool OddsIsProxy { get; set; }
    }

    public static class FieldMapper
    {
        /// <summary>Season field rows → DTOs, with title odds normalized per season.</summary>
        public static List<FieldCompetitorDto> ToDtos(IEnumerable<(SeasonCompetitor Sc, Competitor C)> rows)
        {
            var list = rows.ToList();
            var probs = list.GroupBy(r => r.Sc.SeasonId)
                .SelectMany(g => Engine.Odds.Normalize(g.Select(r => (r.Sc.CompetitorId, r.Sc.TitleOdds))).Select(kv => (g.Key, kv.Key, kv.Value)))
                .ToDictionary(x => (x.Item1, x.Item2), x => x.Item3);
            return list.Select(r => new FieldCompetitorDto
            {
                CompetitorId = r.C.Id,
                SportLeagueId = r.C.SportLeagueId,
                SeasonId = r.Sc.SeasonId,
                Name = r.Sc.DisplayName ?? r.C.Name,
                Abbrev = r.C.Abbrev,
                Logo = r.Sc.Logo ?? r.C.Logo,
                Color = r.C.Color,
                DefaultRank = r.Sc.DefaultRank,
                ShortName = r.C.ShortName,
                Location = r.C.Location,
                Nickname = r.C.Nickname,
                AltColor = r.C.AltColor,
                LogoDark = r.C.LogoDark,
                Country = r.C.Country,
                Conference = r.Sc.Conference,
                Division = r.Sc.Division,
                TitleOdds = r.Sc.TitleOdds,
                TitleProb = probs.TryGetValue((r.Sc.SeasonId, r.C.Id), out var p) ? Math.Round(p, 6) : null,
                OddsUpdatedAt = r.Sc.OddsUpdatedAt,
                OddsIsProxy = r.Sc.TitleOdds != null && OddsSources.IsProxy(r.Sc.OddsSource)
            }).ToList();
        }
    }

    public class SetQueueRequest
    {
        public List<int> CompetitorIds { get; set; } = new();
    }

    public class MakePickRequest
    {
        public int OverallPick { get; set; }
        public int CompetitorId { get; set; }
    }

    public class SetOrderRequest
    {
        public bool Random { get; set; }
        /// <summary>Pool user ids in draft-slot order (ignored when Random).</summary>
        public List<int> PoolUserIds { get; set; } = new();
    }

    public class ReplaceMemberRequest
    {
        public int NewOwnerId { get; set; }
    }

    public class PoolSettingsRequest
    {
        public string? Name { get; set; }
        public int? Rounds { get; set; }
        public int? PickClockMinutes { get; set; }
        public string? QuietStart { get; set; }   // "HH:mm" or "" to clear
        public string? QuietEnd { get; set; }
        public string? TimeZone { get; set; }
        public string? GroupMeBotId { get; set; }
        public bool? UndraftedPenalty { get; set; }
        public int? PlacementTableId { get; set; }
        public List<PoolLeagueSetting>? Leagues { get; set; }
    }

    public class PoolLeagueSetting
    {
        public int SportLeagueId { get; set; }
        public int SeasonId { get; set; }
        public int MinPicks { get; set; } = 1;
        public bool Remove { get; set; }
    }

    // ───────── Pool home / lists ─────────
    public class PoolSummaryDto
    {
        public int PoolId { get; set; }
        public string Name { get; set; } = "";
        public int Year { get; set; }
        public string Status { get; set; } = "";
        public int MemberCount { get; set; }
        public int? MyPoolUserId { get; set; }
        public bool IsCommissioner { get; set; }
        public bool MyTurn { get; set; }
        public DateTime? ClockExpiresAt { get; set; }
        public string? JoinCode { get; set; }
    }

    public class PoolHomeDto
    {
        public int PoolId { get; set; }
        public string Name { get; set; } = "";
        public int Year { get; set; }
        public string Status { get; set; } = "";
        public int Rounds { get; set; }
        public string? JoinCode { get; set; }
        public int? MyPoolUserId { get; set; }
        public bool IsCommissioner { get; set; }
        public bool IsAdmin { get; set; }
        public bool UndraftedPenalty { get; set; }
        public List<PlacementPointDto> PointsTable { get; set; } = new();
        public List<StandingRowDto> Standings { get; set; } = new();
        public List<DraftLeagueDto> Leagues { get; set; } = new();
        public List<TimelineSeasonDto> Timeline { get; set; } = new();
    }

    public class PlacementPointDto
    {
        public int Place { get; set; }
        public decimal Points { get; set; }
    }

    public class StandingRowDto
    {
        public int PoolUserId { get; set; }
        public int OwnerId { get; set; }
        public string DisplayName { get; set; } = "";
        public string? Avatar { get; set; }
        public int Rank { get; set; }
        public decimal Points { get; set; }
        public List<int> PlaceCounts { get; set; } = new();
        public int Alive { get; set; }
        public List<StandingPickDto> Picks { get; set; } = new();
    }

    public class StandingPickDto
    {
        public int Round { get; set; }
        public int OverallPick { get; set; }
        public int SportLeagueId { get; set; }
        public string LeagueCode { get; set; } = "";
        public int CompetitorId { get; set; }
        public string CompetitorName { get; set; } = "";
        public string? Logo { get; set; }
        public int? PlaceFrom { get; set; }
        public int? PlaceTo { get; set; }
        public decimal Points { get; set; }
        /// <summary>Set when the undrafted penalty halved this pick: the undrafted team that finished ahead.</summary>
        public string? BehindUndrafted { get; set; }
        /// <summary>alive | placed | out</summary>
        public string State { get; set; } = "alive";
    }

    public class TimelineSeasonDto
    {
        public int SportLeagueId { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public int SeasonId { get; set; }
        public string Label { get; set; } = "";
        public string Status { get; set; } = "";
        public DateOnly? StartsOn { get; set; }
        public DateOnly? EndsOn { get; set; }
        public int Drafted { get; set; }
        public int DraftedPlaced { get; set; }
        public int PlacementsDecided { get; set; }
    }

    public class GolfLeaderboardDto
    {
        public int SeasonId { get; set; }
        public string Label { get; set; } = "";
        public string Status { get; set; } = "";
        public List<GolfEventDto> Events { get; set; } = new();
        public List<GolfLineDto> Lines { get; set; } = new();
    }

    public class GolfEventDto
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int EventOrder { get; set; }
        public string Status { get; set; } = "";
        public DateOnly? StartsOn { get; set; }
    }

    public class GolfLineDto
    {
        public int CompetitorId { get; set; }
        public string Name { get; set; } = "";
        public decimal SubPoints { get; set; }
        public int Rank { get; set; }
        public int RankTo { get; set; }
        public int? DraftedByPoolUserId { get; set; }
        public Dictionary<int, GolfCellDto> ByEvent { get; set; } = new();
    }

    public class GolfCellDto
    {
        public int? FinishPos { get; set; }
        public bool Tied { get; set; }
        public decimal SubPoints { get; set; }
    }

    // ───────── Admin ─────────
    public class CreatePoolRequest
    {
        public string Name { get; set; } = "";
        public int Year { get; set; }
        public int? Rounds { get; set; }
        public int? PickClockMinutes { get; set; }
        public bool JoinAsCommissioner { get; set; } = true;
    }

    public class SeasonUpsertRequest
    {
        public int? Id { get; set; }
        public int SportLeagueId { get; set; }
        public string Label { get; set; } = "";
        public DateOnly? StartsOn { get; set; }
        public DateOnly? EndsOn { get; set; }
        public string? Status { get; set; }
        public int? SubPointTableId { get; set; }
    }

    public class RoundUpsertRequest
    {
        public int? Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public int RoundOrder { get; set; }
        public int PlaceFrom { get; set; }
        public int PlaceTo { get; set; }
        public string? FeedMatch { get; set; }
    }

    public class EventUpsertRequest
    {
        public int? Id { get; set; }
        public string Name { get; set; } = "";
        public int EventOrder { get; set; }
        public DateOnly? StartsOn { get; set; }
        public DateOnly? EndsOn { get; set; }
        public string? Status { get; set; }
        public string? ExternalId { get; set; }
    }

    public class FieldEntryRequest
    {
        public int CompetitorId { get; set; }
        public int? DefaultRank { get; set; }
        public string? DisplayName { get; set; }
        /// <summary>null = leave as is, 0 = clear.</summary>
        public int? TitleOdds { get; set; }
        /// <summary>null = leave as is, "" = clear.</summary>
        public string? Conference { get; set; }
        public string? Division { get; set; }
        public bool Remove { get; set; }
    }

    public class CompetitorUpsertRequest
    {
        public int? Id { get; set; }
        public int SportLeagueId { get; set; }
        public string Name { get; set; } = "";
        public string? Abbrev { get; set; }
        public string? Logo { get; set; }
        public string? Color { get; set; }
        // null = leave as is
        public string? ShortName { get; set; }
        public string? Location { get; set; }
        public string? Nickname { get; set; }
        public string? AltColor { get; set; }
        public string? LogoDark { get; set; }
        public string? Country { get; set; }
        /// <summary>Also add to this season's field.</summary>
        public int? AddToSeasonId { get; set; }
    }

    public class EliminationRequest
    {
        public int? RoundId { get; set; }
        public bool IsChampion { get; set; }
        public DateOnly DecidedOn { get; set; }
    }

    public class EventResultEntry
    {
        public int CompetitorId { get; set; }
        public int? FinishPos { get; set; }
    }

    public class TemplateEntry
    {
        public int SportLeagueId { get; set; }
        public int SeasonId { get; set; }
        public int MinPicks { get; set; } = 1;
        public bool Remove { get; set; }
    }

    public class SeasonAdminDto
    {
        public int Id { get; set; }
        public int SportLeagueId { get; set; }
        public string LeagueCode { get; set; } = "";
        public string LeagueName { get; set; } = "";
        public string ScoringMethod { get; set; } = "";
        public string Label { get; set; } = "";
        public DateOnly? StartsOn { get; set; }
        public DateOnly? EndsOn { get; set; }
        public string Status { get; set; } = "";
        public int? SubPointTableId { get; set; }
        public int FieldSize { get; set; }
        public int Decided { get; set; }
    }

    public class SeasonDetailDto
    {
        public SeasonAdminDto Season { get; set; } = new();
        public List<SeasonRound> Rounds { get; set; } = new();
        public List<SeasonEvent> Events { get; set; } = new();
        public List<FieldCompetitorDto> Field { get; set; } = new();
        public List<SeasonElimination> Eliminations { get; set; } = new();
        public List<EventResult> EventResults { get; set; } = new();
        public List<SeasonPlacement> Placements { get; set; } = new();
    }
}
