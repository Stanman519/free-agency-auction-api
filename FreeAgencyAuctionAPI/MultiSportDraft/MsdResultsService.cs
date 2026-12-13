#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.MultiSportDraft.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FreeAgencyAuctionAPI.MultiSportDraft
{
    /// <summary>Global catalog (leagues, seasons, fields, rounds, events) and results entry. Admin only.</summary>
    public interface IMsdResultsService
    {
        Task<MsdResult> Catalog();
        Task<MsdResult> SeasonDetail(int seasonId);
        Task<MsdResult> UpsertSeason(MsdActor actor, SeasonUpsertRequest req);
        Task<MsdResult> UpsertRound(MsdActor actor, int seasonId, RoundUpsertRequest req);
        Task<MsdResult> DeleteRound(MsdActor actor, int seasonId, int roundId);
        Task<MsdResult> UpsertEvent(MsdActor actor, int seasonId, EventUpsertRequest req);
        Task<MsdResult> DeleteEvent(MsdActor actor, int seasonId, int eventId);
        Task<MsdResult> UpsertCompetitor(MsdActor actor, CompetitorUpsertRequest req);
        Task<MsdResult> SetField(MsdActor actor, int seasonId, List<FieldEntryRequest> entries);
        Task<MsdResult> CopyField(MsdActor actor, int seasonId, int fromSeasonId);
        Task<MsdResult> GetTemplate(int year);
        Task<MsdResult> SetTemplate(MsdActor actor, int year, List<TemplateEntry> entries);
        Task<MsdResult> UpsertElimination(MsdActor actor, int seasonId, int competitorId, EliminationRequest req);
        Task<MsdResult> DeleteElimination(MsdActor actor, int seasonId, int competitorId);
        Task<MsdResult> ReplaceEventResults(MsdActor actor, int eventId, List<EventResultEntry> entries);
        Task<MsdResult> Recompute(int seasonId, MsdActor actor);
    }

    public class MsdResultsService : IMsdResultsService
    {
        private readonly AuctionContext _db;
        private readonly IMsdNotifier _notifier;
        private readonly ILogger<MsdResultsService> _logger;

        public MsdResultsService(AuctionContext db, IMsdNotifier notifier, ILogger<MsdResultsService> logger)
        {
            _db = db;
            _notifier = notifier;
            _logger = logger;
        }

        private void Audit(int? seasonId, MsdActor actor, string action, object payload) =>
            _db.GameAuditLogs.Add(new GameAuditLog
            {
                SeasonId = seasonId,
                ActorOwnerId = actor.IsSystem ? null : actor.OwnerId,
                Action = action,
                Payload = JsonSerializer.Serialize(payload),
                CreatedAt = DateTime.UtcNow
            });

        private static bool ValidStatus(string? s) =>
            s is MsdConstants.SeasonStatus.Upcoming or MsdConstants.SeasonStatus.Live or MsdConstants.SeasonStatus.Final;

        // ───────── Catalog reads ─────────

        public async Task<MsdResult> Catalog()
        {
            var leagues = await _db.SportLeagues.OrderBy(l => l.SortOrder).ThenBy(l => l.Code).ToListAsync();
            var seasons = await SeasonRows(null);
            var tables = await _db.ScoringTables.Select(t => new
            {
                t.Id, t.Name, t.Kind,
                Places = t.Places.OrderBy(p => p.Place).Select(p => new { p.Place, p.Points }).ToList()
            }).ToListAsync();
            var templateYears = await _db.ContestYearTemplates.Select(t => t.Year).Distinct().OrderByDescending(y => y).ToListAsync();
            return MsdResult.Success(new { leagues, seasons, scoringTables = tables, templateYears });
        }

        private async Task<List<SeasonAdminDto>> SeasonRows(int? onlySeasonId)
        {
            var q = _db.SportSeasons.AsQueryable();
            if (onlySeasonId != null) q = q.Where(s => s.Id == onlySeasonId);
            var rows = await q.Select(s => new SeasonAdminDto
            {
                Id = s.Id,
                SportLeagueId = s.SportLeagueId,
                LeagueCode = s.SportLeague.Code,
                LeagueName = s.SportLeague.Name,
                ScoringMethod = s.SportLeague.ScoringMethod,
                Label = s.Label,
                StartsOn = s.StartsOn,
                EndsOn = s.EndsOn,
                Status = s.Status,
                SubPointTableId = s.SubPointTableId,
                FieldSize = _db.SeasonCompetitors.Count(sc => sc.SeasonId == s.Id),
                Decided = _db.SeasonPlacements.Count(p => p.SeasonId == s.Id)
            }).ToListAsync();
            return rows.OrderBy(r => r.LeagueCode).ThenByDescending(r => r.Label).ToList();
        }

        public async Task<MsdResult> SeasonDetail(int seasonId)
        {
            var season = (await SeasonRows(seasonId)).FirstOrDefault();
            if (season == null) return MsdResult.NotFound();
            var rows = await (from sc in _db.SeasonCompetitors
                              join c in _db.Competitors on sc.CompetitorId equals c.Id
                              where sc.SeasonId == seasonId
                              select new { sc, c }).ToListAsync();
            var field = FieldMapper.ToDtos(rows.Select(r => (r.sc, r.c)));
            var eventIds = await _db.SeasonEvents.Where(e => e.SeasonId == seasonId).Select(e => e.Id).ToListAsync();
            return MsdResult.Success(new SeasonDetailDto
            {
                Season = season,
                Rounds = await _db.SeasonRounds.Where(r => r.SeasonId == seasonId).OrderBy(r => r.RoundOrder).ToListAsync(),
                Events = await _db.SeasonEvents.Where(e => e.SeasonId == seasonId).OrderBy(e => e.EventOrder).ToListAsync(),
                Field = field.OrderByDescending(f => f.TitleProb ?? -1m).ThenBy(f => f.DefaultRank ?? int.MaxValue).ThenBy(f => f.Name).ToList(),
                Eliminations = await _db.SeasonEliminations.Where(e => e.SeasonId == seasonId).ToListAsync(),
                EventResults = await _db.EventResults.Where(r => eventIds.Contains(r.EventId)).ToListAsync(),
                Placements = await _db.SeasonPlacements.Where(p => p.SeasonId == seasonId).OrderBy(p => p.PlaceFrom).ToListAsync()
            });
        }

        // ───────── Catalog writes ─────────

        public async Task<MsdResult> UpsertSeason(MsdActor actor, SeasonUpsertRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Label)) return MsdResult.BadRequest("Label is required.");
            if (req.Status != null && !ValidStatus(req.Status)) return MsdResult.BadRequest("Status must be upcoming, live or final.");
            var league = await _db.SportLeagues.FirstOrDefaultAsync(l => l.Id == req.SportLeagueId);
            if (league == null) return MsdResult.BadRequest("Unknown sports league.");
            if (await _db.SportSeasons.AnyAsync(s => s.SportLeagueId == req.SportLeagueId && s.Label == req.Label && s.Id != (req.Id ?? 0)))
                return MsdResult.Conflict("That season already exists.");

            SportSeason s;
            if (req.Id is int id)
            {
                s = await _db.SportSeasons.FirstOrDefaultAsync(x => x.Id == id) ?? null!;
                if (s == null) return MsdResult.NotFound();
            }
            else
            {
                s = new SportSeason { SportLeagueId = req.SportLeagueId };
                _db.SportSeasons.Add(s);
            }
            var statusChanged = req.Status != null && req.Status != s.Status;
            s.Label = req.Label.Trim();
            s.StartsOn = req.StartsOn;
            s.EndsOn = req.EndsOn;
            if (req.Status != null) s.Status = req.Status;
            s.SubPointTableId = req.SubPointTableId ?? s.SubPointTableId;
            Audit(req.Id, actor, req.Id == null ? "season.create" : "season.update", req);
            await _db.SaveChangesAsync();
            if (statusChanged) await Recompute(s.Id, actor); // golf placements appear when a season goes final
            return MsdResult.Success(new { s.Id });
        }

        public async Task<MsdResult> UpsertRound(MsdActor actor, int seasonId, RoundUpsertRequest req)
        {
            if (req.PlaceFrom < 2 || req.PlaceTo < req.PlaceFrom) return MsdResult.BadRequest("Places must be 2+ and from ≤ to (champion is place 1).");
            if (!await _db.SportSeasons.AnyAsync(s => s.Id == seasonId)) return MsdResult.NotFound();
            if (await _db.SeasonRounds.AnyAsync(r => r.SeasonId == seasonId && r.RoundOrder == req.RoundOrder && r.Id != (req.Id ?? 0)))
                return MsdResult.Conflict("Another round already has that order.");
            SeasonRound r;
            if (req.Id is int id)
            {
                r = await _db.SeasonRounds.FirstOrDefaultAsync(x => x.Id == id && x.SeasonId == seasonId) ?? null!;
                if (r == null) return MsdResult.NotFound();
            }
            else
            {
                r = new SeasonRound { SeasonId = seasonId };
                _db.SeasonRounds.Add(r);
            }
            r.Code = req.Code.Trim();
            r.Name = req.Name.Trim();
            r.RoundOrder = req.RoundOrder;
            r.PlaceFrom = req.PlaceFrom;
            r.PlaceTo = req.PlaceTo;
            r.FeedMatch = string.IsNullOrWhiteSpace(req.FeedMatch) ? null : req.FeedMatch;
            Audit(seasonId, actor, "round.upsert", req);
            await _db.SaveChangesAsync();
            await Recompute(seasonId, actor);
            return MsdResult.Success(new { r.Id });
        }

        public async Task<MsdResult> DeleteRound(MsdActor actor, int seasonId, int roundId)
        {
            var r = await _db.SeasonRounds.FirstOrDefaultAsync(x => x.Id == roundId && x.SeasonId == seasonId);
            if (r == null) return MsdResult.NotFound();
            if (await _db.SeasonEliminations.AnyAsync(e => e.RoundId == roundId))
                return MsdResult.Conflict("Results reference this round. Remove them first.");
            _db.SeasonRounds.Remove(r);
            Audit(seasonId, actor, "round.delete", new { roundId, r.Code });
            await _db.SaveChangesAsync();
            return MsdResult.Success();
        }

        public async Task<MsdResult> UpsertEvent(MsdActor actor, int seasonId, EventUpsertRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Name)) return MsdResult.BadRequest("Name is required.");
            if (req.Status != null && !ValidStatus(req.Status)) return MsdResult.BadRequest("Status must be upcoming, live or final.");
            if (!await _db.SportSeasons.AnyAsync(s => s.Id == seasonId)) return MsdResult.NotFound();
            SeasonEvent e;
            if (req.Id is int id)
            {
                e = await _db.SeasonEvents.FirstOrDefaultAsync(x => x.Id == id && x.SeasonId == seasonId) ?? null!;
                if (e == null) return MsdResult.NotFound();
            }
            else
            {
                e = new SeasonEvent { SeasonId = seasonId };
                _db.SeasonEvents.Add(e);
            }
            e.Name = req.Name.Trim();
            e.EventOrder = req.EventOrder;
            e.StartsOn = req.StartsOn;
            e.EndsOn = req.EndsOn;
            if (req.Status != null) e.Status = req.Status;
            e.ExternalId = string.IsNullOrWhiteSpace(req.ExternalId) ? null : req.ExternalId.Trim();
            Audit(seasonId, actor, "event.upsert", req);
            await _db.SaveChangesAsync();
            await Recompute(seasonId, actor);
            return MsdResult.Success(new { e.Id });
        }

        public async Task<MsdResult> DeleteEvent(MsdActor actor, int seasonId, int eventId)
        {
            var e = await _db.SeasonEvents.FirstOrDefaultAsync(x => x.Id == eventId && x.SeasonId == seasonId);
            if (e == null) return MsdResult.NotFound();
            _db.EventResults.RemoveRange(_db.EventResults.Where(r => r.EventId == eventId));
            _db.SeasonEvents.Remove(e);
            Audit(seasonId, actor, "event.delete", new { eventId, e.Name });
            await _db.SaveChangesAsync();
            await Recompute(seasonId, actor);
            return MsdResult.Success();
        }

        public async Task<MsdResult> UpsertCompetitor(MsdActor actor, CompetitorUpsertRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Name)) return MsdResult.BadRequest("Name is required.");
            if (!await _db.SportLeagues.AnyAsync(l => l.Id == req.SportLeagueId)) return MsdResult.BadRequest("Unknown sports league.");
            var name = req.Name.Trim();
            Competitor c;
            if (req.Id is int id)
            {
                c = await _db.Competitors.FirstOrDefaultAsync(x => x.Id == id) ?? null!;
                if (c == null) return MsdResult.NotFound();
            }
            else
            {
                c = await _db.Competitors.FirstOrDefaultAsync(x => x.SportLeagueId == req.SportLeagueId && x.Name == name)
                    ?? new Competitor { SportLeagueId = req.SportLeagueId };
                if (c.Id == 0) _db.Competitors.Add(c);
            }
            c.Name = name;
            c.Abbrev = req.Abbrev ?? c.Abbrev;
            c.Logo = req.Logo ?? c.Logo;
            c.Color = req.Color ?? c.Color;
            c.ShortName = req.ShortName ?? c.ShortName;
            c.Location = req.Location ?? c.Location;
            c.Nickname = req.Nickname ?? c.Nickname;
            c.AltColor = req.AltColor ?? c.AltColor;
            c.LogoDark = req.LogoDark ?? c.LogoDark;
            c.Country = req.Country ?? c.Country;
            await _db.SaveChangesAsync();
            if (req.AddToSeasonId is int sid
                && await _db.SportSeasons.AnyAsync(s => s.Id == sid && s.SportLeagueId == c.SportLeagueId)
                && !await _db.SeasonCompetitors.AnyAsync(sc => sc.SeasonId == sid && sc.CompetitorId == c.Id))
            {
                _db.SeasonCompetitors.Add(new SeasonCompetitor { SeasonId = sid, CompetitorId = c.Id });
            }
            Audit(req.AddToSeasonId, actor, "competitor.upsert", new { c.Id, req });
            await _db.SaveChangesAsync();
            return MsdResult.Success(new { c.Id });
        }

        public async Task<MsdResult> SetField(MsdActor actor, int seasonId, List<FieldEntryRequest> entries)
        {
            var season = await _db.SportSeasons.FirstOrDefaultAsync(s => s.Id == seasonId);
            if (season == null) return MsdResult.NotFound();
            var ids = entries.Select(e => e.CompetitorId).ToList();
            var valid = await _db.Competitors.Where(c => ids.Contains(c.Id) && c.SportLeagueId == season.SportLeagueId).Select(c => c.Id).ToListAsync();
            var bad = ids.Except(valid).ToList();
            if (bad.Count > 0) return MsdResult.BadRequest($"Competitors not in this league: {string.Join(",", bad)}");
            var existing = await _db.SeasonCompetitors.Where(sc => sc.SeasonId == seasonId && ids.Contains(sc.CompetitorId)).ToDictionaryAsync(sc => sc.CompetitorId);
            if (entries.Any(e => e.Remove))
            {
                var removeIds = entries.Where(e => e.Remove).Select(e => e.CompetitorId).ToList();
                var drafted = await _db.DraftPicks.Where(p => p.SeasonId == seasonId && removeIds.Contains(p.CompetitorId)).Select(p => p.CompetitorId).Distinct().ToListAsync();
                if (drafted.Count > 0) return MsdResult.Conflict($"Already drafted, can't remove: {string.Join(",", drafted)}");
            }
            foreach (var e in entries)
            {
                existing.TryGetValue(e.CompetitorId, out var sc);
                if (e.Remove)
                {
                    if (sc != null) _db.SeasonCompetitors.Remove(sc);
                    continue;
                }
                if (sc == null)
                {
                    sc = new SeasonCompetitor { SeasonId = seasonId, CompetitorId = e.CompetitorId };
                    _db.SeasonCompetitors.Add(sc);
                }
                sc.DefaultRank = e.DefaultRank;
                // null = not sent (rank-only save keeps the override); "" clears it
                if (e.DisplayName != null) sc.DisplayName = string.IsNullOrWhiteSpace(e.DisplayName) ? null : e.DisplayName.Trim();
                if (e.Conference != null) sc.Conference = string.IsNullOrWhiteSpace(e.Conference) ? null : e.Conference.Trim();
                if (e.Division != null) sc.Division = string.IsNullOrWhiteSpace(e.Division) ? null : e.Division.Trim();
                if (e.TitleOdds != null && e.TitleOdds != sc.TitleOdds)
                {
                    sc.TitleOdds = e.TitleOdds == 0 ? null : e.TitleOdds;
                    sc.OddsSource = "admin";
                    sc.OddsUpdatedAt = DateTime.UtcNow;
                }
            }
            Audit(seasonId, actor, "field.set", new { count = entries.Count });
            await _db.SaveChangesAsync();
            return MsdResult.Success();
        }

        public async Task<MsdResult> CopyField(MsdActor actor, int seasonId, int fromSeasonId)
        {
            var to = await _db.SportSeasons.FirstOrDefaultAsync(s => s.Id == seasonId);
            var from = await _db.SportSeasons.FirstOrDefaultAsync(s => s.Id == fromSeasonId);
            if (to == null || from == null) return MsdResult.NotFound();
            if (to.SportLeagueId != from.SportLeagueId) return MsdResult.BadRequest("Seasons are from different leagues.");
            var have = (await _db.SeasonCompetitors.Where(sc => sc.SeasonId == seasonId).Select(sc => sc.CompetitorId).ToListAsync()).ToHashSet();
            var source = await _db.SeasonCompetitors.Where(sc => sc.SeasonId == fromSeasonId).ToListAsync();
            var added = 0;
            foreach (var sc in source.Where(sc => !have.Contains(sc.CompetitorId)))
            {
                _db.SeasonCompetitors.Add(new SeasonCompetitor { SeasonId = seasonId, CompetitorId = sc.CompetitorId, DisplayName = sc.DisplayName, Logo = sc.Logo });
                added++;
            }
            var rounds = await _db.SeasonRounds.Where(r => r.SeasonId == fromSeasonId).ToListAsync();
            if (!await _db.SeasonRounds.AnyAsync(r => r.SeasonId == seasonId))
                foreach (var r in rounds)
                    _db.SeasonRounds.Add(new SeasonRound { SeasonId = seasonId, Code = r.Code, Name = r.Name, RoundOrder = r.RoundOrder, PlaceFrom = r.PlaceFrom, PlaceTo = r.PlaceTo, FeedMatch = r.FeedMatch });
            Audit(seasonId, actor, "field.copy", new { fromSeasonId, added });
            await _db.SaveChangesAsync();
            return MsdResult.Success(new { added });
        }

        public async Task<MsdResult> GetTemplate(int year)
        {
            var rows = await _db.ContestYearTemplates.Where(t => t.Year == year).ToListAsync();
            return MsdResult.Success(rows);
        }

        public async Task<MsdResult> SetTemplate(MsdActor actor, int year, List<TemplateEntry> entries)
        {
            foreach (var e in entries)
            {
                var row = await _db.ContestYearTemplates.FirstOrDefaultAsync(t => t.Year == year && t.SportLeagueId == e.SportLeagueId);
                if (e.Remove)
                {
                    if (row != null) _db.ContestYearTemplates.Remove(row);
                    continue;
                }
                if (!await _db.SportSeasons.AnyAsync(s => s.Id == e.SeasonId && s.SportLeagueId == e.SportLeagueId))
                    return MsdResult.BadRequest($"Season {e.SeasonId} isn't in league {e.SportLeagueId}.");
                if (row == null) _db.ContestYearTemplates.Add(new ContestYearTemplate { Year = year, SportLeagueId = e.SportLeagueId, SeasonId = e.SeasonId, MinPicks = e.MinPicks });
                else { row.SeasonId = e.SeasonId; row.MinPicks = e.MinPicks; }
            }
            Audit(null, actor, "template.set", new { year, entries });
            await _db.SaveChangesAsync();
            return MsdResult.Success();
        }

        // ───────── Results ─────────

        public async Task<MsdResult> UpsertElimination(MsdActor actor, int seasonId, int competitorId, EliminationRequest req)
        {
            var season = await _db.SportSeasons.Include(s => s.SportLeague).FirstOrDefaultAsync(s => s.Id == seasonId);
            if (season == null) return MsdResult.NotFound();
            if (season.SportLeague.ScoringMethod != MsdConstants.Method.Bracket) return MsdResult.BadRequest("This league scores by events, not a bracket.");
            if (!await _db.SeasonCompetitors.AnyAsync(sc => sc.SeasonId == seasonId && sc.CompetitorId == competitorId))
                return MsdResult.BadRequest("That team isn't in this season's field.");
            if (req.IsChampion == (req.RoundId != null)) return MsdResult.BadRequest("Pick either champion or the round they lost in.");
            if (req.RoundId is int rid && !await _db.SeasonRounds.AnyAsync(r => r.Id == rid && r.SeasonId == seasonId))
                return MsdResult.BadRequest("Unknown round.");
            if (req.IsChampion && await _db.SeasonEliminations.AnyAsync(e => e.SeasonId == seasonId && e.IsChampion && e.CompetitorId != competitorId))
                return MsdResult.Conflict("Another team is already champion. Change that row first.");

            var row = await _db.SeasonEliminations.FirstOrDefaultAsync(e => e.SeasonId == seasonId && e.CompetitorId == competitorId);
            var before = row == null ? null : new { row.RoundId, row.IsChampion, row.DecidedOn, row.Source };
            if (row == null)
            {
                row = new SeasonElimination { SeasonId = seasonId, CompetitorId = competitorId };
                _db.SeasonEliminations.Add(row);
            }
            row.RoundId = req.RoundId;
            row.IsChampion = req.IsChampion;
            row.DecidedOn = req.DecidedOn;
            row.Source = "admin";
            Audit(seasonId, actor, "result.elimination.upsert", new { competitorId, before, after = req });
            if (season.Status == MsdConstants.SeasonStatus.Upcoming) season.Status = MsdConstants.SeasonStatus.Live;
            await _db.SaveChangesAsync();
            return await Recompute(seasonId, actor);
        }

        public async Task<MsdResult> DeleteElimination(MsdActor actor, int seasonId, int competitorId)
        {
            var row = await _db.SeasonEliminations.FirstOrDefaultAsync(e => e.SeasonId == seasonId && e.CompetitorId == competitorId);
            if (row == null) return MsdResult.NotFound();
            _db.SeasonEliminations.Remove(row);
            Audit(seasonId, actor, "result.elimination.delete", new { competitorId, row.RoundId, row.IsChampion, row.DecidedOn });
            await _db.SaveChangesAsync();
            return await Recompute(seasonId, actor);
        }

        public async Task<MsdResult> ReplaceEventResults(MsdActor actor, int eventId, List<EventResultEntry> entries)
        {
            var evt = await _db.SeasonEvents.FirstOrDefaultAsync(e => e.Id == eventId);
            if (evt == null) return MsdResult.NotFound();
            if (entries.GroupBy(e => e.CompetitorId).Any(g => g.Count() > 1)) return MsdResult.BadRequest("A golfer is listed twice.");
            if (entries.Any(e => e.FinishPos is < 1)) return MsdResult.BadRequest("Finish positions start at 1.");
            var ids = entries.Select(e => e.CompetitorId).ToList();
            var inField = (await _db.SeasonCompetitors.Where(sc => sc.SeasonId == evt.SeasonId && ids.Contains(sc.CompetitorId)).Select(sc => sc.CompetitorId).ToListAsync()).ToHashSet();
            var missing = ids.Where(i => !inField.Contains(i)).ToList();
            if (missing.Count > 0) return MsdResult.BadRequest($"Not in this season's field: {string.Join(",", missing)}");

            var before = await _db.EventResults.Where(r => r.EventId == eventId).ToListAsync();
            _db.EventResults.RemoveRange(before);
            foreach (var e in entries)
                _db.EventResults.Add(new EventResult { EventId = eventId, CompetitorId = e.CompetitorId, FinishPos = e.FinishPos, Source = "admin" });
            Audit(evt.SeasonId, actor, "result.event.replace", new
            {
                eventId,
                before = before.Select(b => new { b.CompetitorId, b.FinishPos }),
                after = entries
            });
            var season = await _db.SportSeasons.FirstAsync(s => s.Id == evt.SeasonId);
            if (season.Status == MsdConstants.SeasonStatus.Upcoming) season.Status = MsdConstants.SeasonStatus.Live;
            await _db.SaveChangesAsync();
            return await Recompute(evt.SeasonId, actor);
        }

        /// <summary>Rewrites seasonplacement for one season from raw results, then tells every pool that uses the season.</summary>
        public async Task<MsdResult> Recompute(int seasonId, MsdActor actor)
        {
            var season = await _db.SportSeasons.Include(s => s.SportLeague).FirstOrDefaultAsync(s => s.Id == seasonId);
            if (season == null) return MsdResult.NotFound();

            IReadOnlyList<Placement> placements;
            if (season.SportLeague.ScoringMethod == MsdConstants.Method.AggregateEvents)
            {
                if (season.Status != MsdConstants.SeasonStatus.Final) placements = Array.Empty<Placement>();
                else
                {
                    var events = await _db.SeasonEvents.Where(e => e.SeasonId == seasonId).ToListAsync();
                    var eventIds = events.Select(e => e.Id).ToList();
                    var results = await _db.EventResults.Where(r => eventIds.Contains(r.EventId)).ToListAsync();
                    var sub = await SubPointTable(season);
                    var decided = events.Select(e => e.EndsOn ?? e.StartsOn).Where(d => d != null).Select(d => d!.Value).DefaultIfEmpty(DateOnly.FromDateTime(DateTime.UtcNow)).Max();
                    placements = new AggregateEventsPlacementStrategy()
                        .Compute(results.Select(r => new EventFinish(r.EventId, r.CompetitorId, r.FinishPos)), sub, int.MaxValue, decided)
                        .Placements;
                }
            }
            else
            {
                var rounds = await _db.SeasonRounds.Where(r => r.SeasonId == seasonId).ToListAsync();
                var elims = await _db.SeasonEliminations.Where(e => e.SeasonId == seasonId).ToListAsync();
                try
                {
                    placements = new BracketPlacementStrategy().Compute(
                        rounds.Select(r => new BracketRound(r.Id, r.RoundOrder, r.PlaceFrom, r.PlaceTo)),
                        elims.Select(e => new BracketElimination(e.CompetitorId, e.RoundId, e.IsChampion, e.DecidedOn)));
                }
                catch (ArgumentException ex) { return MsdResult.BadRequest(ex.Message); }
            }

            var old = await _db.SeasonPlacements.Where(p => p.SeasonId == seasonId).ToListAsync();
            _db.SeasonPlacements.RemoveRange(old);
            var now = DateTime.UtcNow;
            foreach (var p in placements)
                _db.SeasonPlacements.Add(new SeasonPlacement
                {
                    SeasonId = seasonId, CompetitorId = p.CompetitorId, PlaceFrom = p.PlaceFrom, PlaceTo = p.PlaceTo, DecidedOn = p.DecidedOn, ComputedAt = now
                });
            await _db.SaveChangesAsync();

            var poolIds = await _db.DraftContestSeasons.Where(s => s.SeasonId == seasonId).Select(s => s.PoolId).ToListAsync();
            await _notifier.StandingsChanged(poolIds);
            return MsdResult.Success(new { placements = placements.Count, pools = poolIds.Count });
        }

        private async Task<IReadOnlyDictionary<int, decimal>> SubPointTable(SportSeason season)
        {
            var tableId = season.SubPointTableId
                          ?? await _db.ScoringTables.Where(t => t.Kind == "subpoints").OrderBy(t => t.Id).Select(t => (int?)t.Id).FirstOrDefaultAsync();
            if (tableId == null) return new Dictionary<int, decimal>();
            return await _db.ScoringTablePlaces.Where(p => p.ScoringTableId == tableId).ToDictionaryAsync(p => p.Place, p => p.Points);
        }
    }
}
