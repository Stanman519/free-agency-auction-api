#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using FreeAgencyAuctionAPI.MultiSportDraft;
using Microsoft.EntityFrameworkCore;

namespace FreeAgencyAuctionAPI
{
    // Draft-pool columns on the shared pooluser table (see SQL/2027-01-all-sport-draft.sql).
    public partial class PoolUser
    {
        public int? DraftSlot { get; set; }
        public bool IsCommissioner { get; set; }
        public int? ManualTiebreak { get; set; }
        /// <summary>Private pick queue (competitor ids, best first). Used when the clock expires or autodraft is on.</summary>
        public List<int> DraftQueue { get; set; } = new();
        /// <summary>Pick from the queue as soon as this member is on the clock.</summary>
        public bool AutoDraft { get; set; }
        /// <summary>Other owners who run this entry too (co-owned team): same pick/queue/autodraft rights. Not commissioner rights.</summary>
        public List<int> CoManagerIds { get; set; } = new();

        /// <summary>Primary owner first, then co-managers.</summary>
        public IEnumerable<int> ManagerIds => new[] { OwnerId }.Concat(CoManagerIds);
        public bool IsManagedBy(int ownerId) => OwnerId == ownerId || CoManagerIds.Contains(ownerId);
        /// <summary>Commissioner rights belong to the primary owner only.</summary>
        public bool IsCommissionerFor(int ownerId) => IsCommissioner && OwnerId == ownerId;

        /// <summary>EF-translatable form of <see cref="IsManagedBy"/>.</summary>
        public static System.Linq.Expressions.Expression<Func<PoolUser, bool>> ManagedBy(int ownerId) =>
            pu => pu.OwnerId == ownerId || pu.CoManagerIds.Contains(ownerId);

        /// <summary>"Alice &amp; Bob" for a co-managed entry.</summary>
        public string TeamName(IReadOnlyDictionary<int, string> names) =>
            string.Join(" & ", ManagerIds.Select(id => names.TryGetValue(id, out var n) ? n : $"Owner {id}"));
    }

    public partial class AuctionContext
    {
        public DbSet<SportLeague> SportLeagues { get; set; } = null!;
        public DbSet<Competitor> Competitors { get; set; } = null!;
        public DbSet<ScoringTable> ScoringTables { get; set; } = null!;
        public DbSet<ScoringTablePlace> ScoringTablePlaces { get; set; } = null!;
        public DbSet<SportSeason> SportSeasons { get; set; } = null!;
        public DbSet<SeasonCompetitor> SeasonCompetitors { get; set; } = null!;
        public DbSet<SeasonRound> SeasonRounds { get; set; } = null!;
        public DbSet<SeasonElimination> SeasonEliminations { get; set; } = null!;
        public DbSet<SeasonEvent> SeasonEvents { get; set; } = null!;
        public DbSet<EventResult> EventResults { get; set; } = null!;
        public DbSet<SeasonPlacement> SeasonPlacements { get; set; } = null!;
        public DbSet<ContestYearTemplate> ContestYearTemplates { get; set; } = null!;
        public DbSet<DraftContest> DraftContests { get; set; } = null!;
        public DbSet<DraftContestSeason> DraftContestSeasons { get; set; } = null!;
        public DbSet<DraftPick> DraftPicks { get; set; } = null!;
        public DbSet<GameAuditLog> GameAuditLogs { get; set; } = null!;

        partial void OnModelCreatingPartial(ModelBuilder mb)
        {
            mb.Entity<PoolUser>(e =>
            {
                e.Property(x => x.DraftSlot).HasColumnName("draftslot");
                e.Property(x => x.IsCommissioner).HasColumnName("iscommissioner");
                e.Property(x => x.ManualTiebreak).HasColumnName("manualtiebreak");
                e.Property(x => x.DraftQueue).HasColumnName("draftqueue");
                e.Property(x => x.AutoDraft).HasColumnName("autodraft");
                e.Property(x => x.CoManagerIds).HasColumnName("comanagerids");
            });

            mb.Entity<SportLeague>(e =>
            {
                e.ToTable("sportleague");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.Code).HasColumnName("code");
                e.Property(x => x.Name).HasColumnName("name");
                e.Property(x => x.CompetitorType).HasColumnName("competitortype");
                e.Property(x => x.ScoringMethod).HasColumnName("scoringmethod");
                e.Property(x => x.SortOrder).HasColumnName("sortorder");
                e.Property(x => x.Logo).HasColumnName("logo");
                e.Property(x => x.IsActive).HasColumnName("isactive");
                e.Property(x => x.FeedProvider).HasColumnName("feedprovider");
                e.Property(x => x.FeedPath).HasColumnName("feedpath");
            });

            mb.Entity<Competitor>(e =>
            {
                e.ToTable("competitor");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.SportLeagueId).HasColumnName("sportleagueid");
                e.Property(x => x.Name).HasColumnName("name");
                e.Property(x => x.Abbrev).HasColumnName("abbrev");
                e.Property(x => x.Logo).HasColumnName("logo");
                e.Property(x => x.Color).HasColumnName("color");
                e.Property(x => x.ShortName).HasColumnName("shortname");
                e.Property(x => x.Location).HasColumnName("location");
                e.Property(x => x.Nickname).HasColumnName("nickname");
                e.Property(x => x.AltColor).HasColumnName("altcolor");
                e.Property(x => x.LogoDark).HasColumnName("logodark");
                e.Property(x => x.Country).HasColumnName("country");
                e.Property(x => x.Metadata).HasColumnName("metadata").HasColumnType("jsonb");
                e.Property(x => x.ExternalIds).HasColumnName("externalids").HasColumnType("jsonb");
                e.Property(x => x.IsActive).HasColumnName("isactive");
                e.HasOne(x => x.SportLeague).WithMany().HasForeignKey(x => x.SportLeagueId);
            });

            mb.Entity<ScoringTable>(e =>
            {
                e.ToTable("scoringtable");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.Name).HasColumnName("name");
                e.Property(x => x.Kind).HasColumnName("kind");
            });

            mb.Entity<ScoringTablePlace>(e =>
            {
                e.ToTable("scoringtableplace");
                e.HasKey(x => new { x.ScoringTableId, x.Place });
                e.Property(x => x.ScoringTableId).HasColumnName("scoringtableid");
                e.Property(x => x.Place).HasColumnName("place");
                e.Property(x => x.Points).HasColumnName("points").HasColumnType("numeric(9,4)");
                e.HasOne(x => x.ScoringTable).WithMany(t => t.Places).HasForeignKey(x => x.ScoringTableId);
            });

            mb.Entity<SportSeason>(e =>
            {
                e.ToTable("sportseason");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.SportLeagueId).HasColumnName("sportleagueid");
                e.Property(x => x.Label).HasColumnName("label");
                e.Property(x => x.StartsOn).HasColumnName("startson");
                e.Property(x => x.EndsOn).HasColumnName("endson");
                e.Property(x => x.Status).HasColumnName("status");
                e.Property(x => x.SubPointTableId).HasColumnName("subpointtableid");
                e.HasOne(x => x.SportLeague).WithMany().HasForeignKey(x => x.SportLeagueId);
            });

            mb.Entity<SeasonCompetitor>(e =>
            {
                e.ToTable("seasoncompetitor");
                e.HasKey(x => new { x.SeasonId, x.CompetitorId });
                e.Property(x => x.SeasonId).HasColumnName("seasonid");
                e.Property(x => x.CompetitorId).HasColumnName("competitorid");
                e.Property(x => x.DisplayName).HasColumnName("displayname");
                e.Property(x => x.Logo).HasColumnName("logo");
                e.Property(x => x.DefaultRank).HasColumnName("defaultrank");
                e.Property(x => x.Conference).HasColumnName("conference");
                e.Property(x => x.Division).HasColumnName("division");
                e.Property(x => x.TitleOdds).HasColumnName("titleodds");
                e.Property(x => x.OddsSource).HasColumnName("oddssource");
                e.Property(x => x.OddsUpdatedAt).HasColumnName("oddsupdatedat");
                e.Property(x => x.Metadata).HasColumnName("metadata").HasColumnType("jsonb");
                e.HasOne(x => x.Competitor).WithMany().HasForeignKey(x => x.CompetitorId);
            });

            mb.Entity<SeasonRound>(e =>
            {
                e.ToTable("seasonround");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.SeasonId).HasColumnName("seasonid");
                e.Property(x => x.Code).HasColumnName("code");
                e.Property(x => x.Name).HasColumnName("name");
                e.Property(x => x.RoundOrder).HasColumnName("roundorder");
                e.Property(x => x.PlaceFrom).HasColumnName("placefrom");
                e.Property(x => x.PlaceTo).HasColumnName("placeto");
                e.Property(x => x.FeedMatch).HasColumnName("feedmatch");
            });

            mb.Entity<SeasonElimination>(e =>
            {
                e.ToTable("seasonelimination");
                e.HasKey(x => new { x.SeasonId, x.CompetitorId });
                e.Property(x => x.SeasonId).HasColumnName("seasonid");
                e.Property(x => x.CompetitorId).HasColumnName("competitorid");
                e.Property(x => x.RoundId).HasColumnName("roundid");
                e.Property(x => x.IsChampion).HasColumnName("ischampion");
                e.Property(x => x.DecidedOn).HasColumnName("decidedon");
                e.Property(x => x.Source).HasColumnName("source");
            });

            mb.Entity<SeasonEvent>(e =>
            {
                e.ToTable("seasonevent");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.SeasonId).HasColumnName("seasonid");
                e.Property(x => x.Name).HasColumnName("name");
                e.Property(x => x.EventOrder).HasColumnName("eventorder");
                e.Property(x => x.StartsOn).HasColumnName("startson");
                e.Property(x => x.EndsOn).HasColumnName("endson");
                e.Property(x => x.Status).HasColumnName("status");
                e.Property(x => x.ExternalId).HasColumnName("externalid");
            });

            mb.Entity<EventResult>(e =>
            {
                e.ToTable("eventresult");
                e.HasKey(x => new { x.EventId, x.CompetitorId });
                e.Property(x => x.EventId).HasColumnName("eventid");
                e.Property(x => x.CompetitorId).HasColumnName("competitorid");
                e.Property(x => x.FinishPos).HasColumnName("finishpos");
                e.Property(x => x.Source).HasColumnName("source");
            });

            mb.Entity<SeasonPlacement>(e =>
            {
                e.ToTable("seasonplacement");
                e.HasKey(x => new { x.SeasonId, x.CompetitorId });
                e.Property(x => x.SeasonId).HasColumnName("seasonid");
                e.Property(x => x.CompetitorId).HasColumnName("competitorid");
                e.Property(x => x.PlaceFrom).HasColumnName("placefrom");
                e.Property(x => x.PlaceTo).HasColumnName("placeto");
                e.Property(x => x.DecidedOn).HasColumnName("decidedon");
                e.Property(x => x.ComputedAt).HasColumnName("computedat").HasColumnType("timestamp with time zone");
            });

            mb.Entity<ContestYearTemplate>(e =>
            {
                e.ToTable("contestyeartemplate");
                e.HasKey(x => new { x.Year, x.SportLeagueId });
                e.Property(x => x.Year).HasColumnName("year");
                e.Property(x => x.SportLeagueId).HasColumnName("sportleagueid");
                e.Property(x => x.SeasonId).HasColumnName("seasonid");
                e.Property(x => x.MinPicks).HasColumnName("minpicks");
            });

            mb.Entity<DraftContest>(e =>
            {
                e.ToTable("draftcontest");
                e.HasKey(x => x.PoolId);
                e.Property(x => x.PoolId).HasColumnName("poolid").ValueGeneratedNever();
                e.Property(x => x.Rounds).HasColumnName("rounds");
                e.Property(x => x.PickClockMinutes).HasColumnName("pickclockminutes");
                e.Property(x => x.QuietStart).HasColumnName("quietstart");
                e.Property(x => x.QuietEnd).HasColumnName("quietend");
                e.Property(x => x.TimeZone).HasColumnName("timezone");
                e.Property(x => x.PlacementTableId).HasColumnName("placementtableid");
                e.Property(x => x.Status).HasColumnName("status");
                e.Property(x => x.CurrentPick).HasColumnName("currentpick");
                e.Property(x => x.ClockStartedAt).HasColumnName("clockstartedat").HasColumnType("timestamp with time zone");
                e.Property(x => x.ClockExpiresAt).HasColumnName("clockexpiresat").HasColumnType("timestamp with time zone");
                e.Property(x => x.PausedRemainingSec).HasColumnName("pausedremainingsec");
                e.Property(x => x.JoinCode).HasColumnName("joincode");
                e.Property(x => x.GroupMeBotId).HasColumnName("groupmebotid");
                e.Property(x => x.PreviousPoolId).HasColumnName("previouspoolid");
                e.Property(x => x.UndraftedPenalty).HasColumnName("undraftedpenalty");
                e.HasOne(x => x.Pool).WithOne().HasForeignKey<DraftContest>(x => x.PoolId);
            });

            mb.Entity<DraftContestSeason>(e =>
            {
                e.ToTable("draftcontestseason");
                e.HasKey(x => new { x.PoolId, x.SportLeagueId });
                e.Property(x => x.PoolId).HasColumnName("poolid");
                e.Property(x => x.SportLeagueId).HasColumnName("sportleagueid");
                e.Property(x => x.SeasonId).HasColumnName("seasonid");
                e.Property(x => x.MinPicks).HasColumnName("minpicks");
                e.HasOne(x => x.Season).WithMany().HasForeignKey(x => x.SeasonId);
            });

            mb.Entity<DraftPick>(e =>
            {
                e.ToTable("draftpick");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.PoolId).HasColumnName("poolid");
                e.Property(x => x.OverallPick).HasColumnName("overallpick");
                e.Property(x => x.Round).HasColumnName("round");
                e.Property(x => x.PoolUserId).HasColumnName("pooluserid");
                e.Property(x => x.SportLeagueId).HasColumnName("sportleagueid");
                e.Property(x => x.SeasonId).HasColumnName("seasonid");
                e.Property(x => x.CompetitorId).HasColumnName("competitorid");
                e.Property(x => x.IsAutopick).HasColumnName("isautopick");
                e.Property(x => x.MadeByOwnerId).HasColumnName("madebyownerid");
                e.Property(x => x.PickedAt).HasColumnName("pickedat").HasColumnType("timestamp with time zone");
                e.HasIndex(x => new { x.PoolId, x.OverallPick }).IsUnique().HasDatabaseName("ux_draftpick_slot");
                e.HasIndex(x => new { x.PoolId, x.CompetitorId }).IsUnique().HasDatabaseName("ux_draftpick_competitor");
            });

            mb.Entity<GameAuditLog>(e =>
            {
                e.ToTable("gameauditlog");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.PoolId).HasColumnName("poolid");
                e.Property(x => x.SeasonId).HasColumnName("seasonid");
                e.Property(x => x.ActorOwnerId).HasColumnName("actorownerid");
                e.Property(x => x.Action).HasColumnName("action");
                e.Property(x => x.Payload).HasColumnName("payload").HasColumnType("jsonb");
                e.Property(x => x.CreatedAt).HasColumnName("createdat").HasColumnType("timestamp with time zone");
            });
        }
    }
}

namespace FreeAgencyAuctionAPI.MultiSportDraft
{
    public static class MsdConstants
    {
        /// <summary>pool.type for this game. User-facing name lives in pool.name + the frontend constant.</summary>
        public const string PoolType = "all-sport-draft";

        public static class Status
        {
            public const string Setup = "setup";
            public const string Drafting = "drafting";
            public const string Paused = "paused";
            public const string Drafted = "drafted";
            public const string Final = "final";
        }

        public static class SeasonStatus
        {
            public const string Upcoming = "upcoming";
            public const string Live = "live";
            public const string Final = "final";
        }

        public static class Method
        {
            public const string Bracket = "bracket";
            public const string AggregateEvents = "aggregate-events";
        }
    }

    public class SportLeague
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string CompetitorType { get; set; } = "team";
        public string ScoringMethod { get; set; } = MsdConstants.Method.Bracket;
        public int SortOrder { get; set; }
        public string? Logo { get; set; }
        public bool IsActive { get; set; } = true;
        public string? FeedProvider { get; set; }
        public string? FeedPath { get; set; }
    }

    public class Competitor
    {
        public int Id { get; set; }
        public int SportLeagueId { get; set; }
        public string Name { get; set; } = "";
        public string? Abbrev { get; set; }
        public string? Logo { get; set; }
        public string? Color { get; set; }
        public string? ShortName { get; set; }
        public string? Location { get; set; }
        public string? Nickname { get; set; }
        public string? AltColor { get; set; }
        public string? LogoDark { get; set; }
        public string? Country { get; set; }
        public string Metadata { get; set; } = "{}";
        public string ExternalIds { get; set; } = "{}";
        public bool IsActive { get; set; } = true;
        public virtual SportLeague SportLeague { get; set; } = null!;
    }

    public class ScoringTable
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "placement";
        public virtual ICollection<ScoringTablePlace> Places { get; set; } = new List<ScoringTablePlace>();
    }

    public class ScoringTablePlace
    {
        public int ScoringTableId { get; set; }
        public int Place { get; set; }
        public decimal Points { get; set; }
        public virtual ScoringTable ScoringTable { get; set; } = null!;
    }

    public class SportSeason
    {
        public int Id { get; set; }
        public int SportLeagueId { get; set; }
        public string Label { get; set; } = "";
        public DateOnly? StartsOn { get; set; }
        public DateOnly? EndsOn { get; set; }
        public string Status { get; set; } = MsdConstants.SeasonStatus.Upcoming;
        public int? SubPointTableId { get; set; }
        public virtual SportLeague SportLeague { get; set; } = null!;
    }

    public class SeasonCompetitor
    {
        public int SeasonId { get; set; }
        public int CompetitorId { get; set; }
        public string? DisplayName { get; set; }
        public string? Logo { get; set; }
        public int? DefaultRank { get; set; }
        public string? Conference { get; set; }
        public string? Division { get; set; }
        /// <summary>American odds to win the title (+450 / -120). Golf: per-major win odds.</summary>
        public int? TitleOdds { get; set; }
        public string? OddsSource { get; set; }
        public DateTime? OddsUpdatedAt { get; set; }
        public string Metadata { get; set; } = "{}";
        public virtual Competitor Competitor { get; set; } = null!;
    }

    public class SeasonRound
    {
        public int Id { get; set; }
        public int SeasonId { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public int RoundOrder { get; set; }
        public int PlaceFrom { get; set; }
        public int PlaceTo { get; set; }
        public string? FeedMatch { get; set; }
    }

    public class SeasonElimination
    {
        public int SeasonId { get; set; }
        public int CompetitorId { get; set; }
        public int? RoundId { get; set; }
        public bool IsChampion { get; set; }
        public DateOnly DecidedOn { get; set; }
        public string Source { get; set; } = "admin";
    }

    public class SeasonEvent
    {
        public int Id { get; set; }
        public int SeasonId { get; set; }
        public string Name { get; set; } = "";
        public int EventOrder { get; set; }
        public DateOnly? StartsOn { get; set; }
        public DateOnly? EndsOn { get; set; }
        public string Status { get; set; } = MsdConstants.SeasonStatus.Upcoming;
        public string? ExternalId { get; set; }
    }

    public class EventResult
    {
        public int EventId { get; set; }
        public int CompetitorId { get; set; }
        public int? FinishPos { get; set; }
        public string Source { get; set; } = "admin";
    }

    public class SeasonPlacement
    {
        public int SeasonId { get; set; }
        public int CompetitorId { get; set; }
        public int PlaceFrom { get; set; }
        public int PlaceTo { get; set; }
        public DateOnly DecidedOn { get; set; }
        public DateTime ComputedAt { get; set; }
    }

    public class ContestYearTemplate
    {
        public int Year { get; set; }
        public int SportLeagueId { get; set; }
        public int SeasonId { get; set; }
        public int MinPicks { get; set; } = 1;
    }

    public class DraftContest
    {
        public int PoolId { get; set; }
        public int Rounds { get; set; } = 14;
        public int PickClockMinutes { get; set; } = 720;
        public TimeOnly? QuietStart { get; set; }
        public TimeOnly? QuietEnd { get; set; }
        public string TimeZone { get; set; } = "America/New_York";
        public int PlacementTableId { get; set; }
        public string Status { get; set; } = MsdConstants.Status.Setup;
        public int CurrentPick { get; set; } = 1;
        public DateTime? ClockStartedAt { get; set; }
        public DateTime? ClockExpiresAt { get; set; }
        public int? PausedRemainingSec { get; set; }
        public string JoinCode { get; set; } = "";
        public string? GroupMeBotId { get; set; }
        public int? PreviousPoolId { get; set; }
        /// <summary>Drafted teams finishing a full round behind an undrafted team score half.</summary>
        public bool UndraftedPenalty { get; set; }
        public virtual Pool Pool { get; set; } = null!;
    }

    public class DraftContestSeason
    {
        public int PoolId { get; set; }
        public int SportLeagueId { get; set; }
        public int SeasonId { get; set; }
        public int MinPicks { get; set; } = 1;
        public virtual SportSeason Season { get; set; } = null!;
    }

    public class DraftPick
    {
        public int Id { get; set; }
        public int PoolId { get; set; }
        public int OverallPick { get; set; }
        public int Round { get; set; }
        public int PoolUserId { get; set; }
        public int SportLeagueId { get; set; }
        public int SeasonId { get; set; }
        public int CompetitorId { get; set; }
        public bool IsAutopick { get; set; }
        public int? MadeByOwnerId { get; set; }
        public DateTime PickedAt { get; set; }
    }

    public class GameAuditLog
    {
        public int Id { get; set; }
        public int? PoolId { get; set; }
        public int? SeasonId { get; set; }
        public int? ActorOwnerId { get; set; }
        public string Action { get; set; } = "";
        public string Payload { get; set; } = "{}";
        public DateTime CreatedAt { get; set; }
    }
}
