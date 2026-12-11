using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.Models;
using FreeAgencyAuctionAPI.Repos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FreeAgencyAuctionAPI.Services
{
    public interface IPlayerIdCsvSource
    {
        Task<string> GetCsvAsync();
    }

    // DynastyProcess crosswalk: mfl_id <-> espn_id/sleeper_id/etc + bio data. Updated regularly upstream.
    public class DynastyProcessCsvSource : IPlayerIdCsvSource
    {
        public const string Url = "https://raw.githubusercontent.com/dynastyprocess/data/master/files/db_playerids.csv";
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        public Task<string> GetCsvAsync() => Http.GetStringAsync(Url);
    }

    public record PlayerSyncResult(int Inserted, int Updated);

    public interface IPlayerSyncService
    {
        Task<PlayerSyncResult> SyncAsync();
    }

    /// <summary>
    /// Replaces AuctionPlayerDbLoader's ESPN scrape. Universe = MFL's current-year player list
    /// (canonical; gates the auction FA pool), enriched with DynastyProcess bio + ESPN id → headshot URL.
    /// </summary>
    public class PlayerSyncService : IPlayerSyncService
    {
        public static readonly HashSet<string> RelevantPositions = new() { "QB", "RB", "WR", "TE" };
        private const string EspnHeadshotFormat = "https://a.espncdn.com/i/headshots/nfl/players/full/{0}.png";

        private readonly AuctionContext _db;
        private readonly IGlobalMflApi _mfl;
        private readonly IPlayerIdCsvSource _csv;
        private readonly ILogger<PlayerSyncService> _logger;

        public PlayerSyncService(AuctionContext db, IGlobalMflApi mfl, IPlayerIdCsvSource csv, ILogger<PlayerSyncService> logger)
        {
            _db = db;
            _mfl = mfl;
            _csv = csv;
            _logger = logger;
        }

        public async Task<PlayerSyncResult> SyncAsync()
        {
            var mflTask = _mfl.GetAllPlayers(Utils.CurrentYear);
            var csvTask = _csv.GetCsvAsync();
            await Task.WhenAll(mflTask, csvTask);

            var mflPlayers = (mflTask.Result?.players?.player ?? new List<MflPlayerDetails>())
                .Where(p => RelevantPositions.Contains(p.position ?? "") && int.TryParse(p.id, out _))
                .DistinctBy(p => p.id) // dup id → duplicate-key insert would fail whole batch
                .ToList();
            var dpById = ParseCsv(csvTask.Result);

            var ids = mflPlayers.Select(p => int.Parse(p.id)).ToList();
            var existing = await _db.Players.Where(p => ids.Contains(p.Mflid)).ToDictionaryAsync(p => p.Mflid);

            int inserted = 0, updated = 0;
            var today = DateTime.UtcNow.Date;
            foreach (var mfl in mflPlayers)
            {
                var id = int.Parse(mfl.id);
                dpById.TryGetValue(id, out var dp);
                if (existing.TryGetValue(id, out var entity))
                {
                    if (ApplyUpdate(entity, mfl, dp, today)) updated++;
                }
                else
                {
                    _db.Players.Add(BuildNew(id, mfl, dp, today));
                    inserted++;
                }
            }

            await _db.SaveChangesAsync();
            _logger.LogInformation("Player sync: {Inserted} inserted, {Updated} updated ({Total} MFL skill players)",
                inserted, updated, mflPlayers.Count);
            return new PlayerSyncResult(inserted, updated);
        }

        public static PlayerEntity BuildNew(int id, MflPlayerDetails mfl, DpPlayer dp, DateTime today)
        {
            // MFL name is canonical (matches existing rows); DP name only if MFL's is blank
            var (mflFirst, mflLast) = SplitMflName(mfl.name);
            string first = mflFirst, last = mflLast, full = $"{mflFirst} {mflLast}".Trim();
            if (full.Length == 0 && dp?.Name != null)
            {
                full = dp.Name;
                var sp = dp.Name.IndexOf(' ');
                first = sp > 0 ? dp.Name[..sp] : dp.Name;
                last = sp > 0 ? dp.Name[(sp + 1)..] : "";
            }
            return new PlayerEntity
            {
                Mflid = id,
                Firstname = Trunc(first),
                Lastname = Trunc(last),
                Fullname = Trunc(full),
                Position = mfl.position,
                Team = mfl.team,
                Age = AgeOn(dp?.Birthdate, today),
                Height = dp?.Height,
                Weight = dp?.Weight,
                College = dp?.College,
                Draftyear = dp?.DraftYear,
                Draftround = dp?.DraftRound,
                Draftpick = dp?.DraftPick,
                Espnid = dp?.EspnId,
                Headshot = HeadshotUrl(dp?.EspnId),
                Lastseasonpts = 0, // matches old loader + RefreshLastSeasonPoints default
            };
        }

        /// <returns>true if anything changed</returns>
        public static bool ApplyUpdate(PlayerEntity e, MflPlayerDetails mfl, DpPlayer dp, DateTime today)
        {
            var changed = false;
            if (!string.IsNullOrEmpty(mfl.team) && e.Team != mfl.team) { e.Team = mfl.team; changed = true; }
            var age = AgeOn(dp?.Birthdate, today);
            if (age.HasValue && e.Age != age) { e.Age = age; changed = true; }
            if (string.IsNullOrWhiteSpace(e.Espnid) && dp?.EspnId != null) { e.Espnid = dp.EspnId; changed = true; }
            if (string.IsNullOrWhiteSpace(e.Headshot) && dp?.EspnId != null) { e.Headshot = HeadshotUrl(dp.EspnId); changed = true; }
            return changed;
        }

        public static string HeadshotUrl(string espnId) =>
            string.IsNullOrWhiteSpace(espnId) ? null : string.Format(EspnHeadshotFormat, espnId);

        public static int? AgeOn(DateTime? birthdate, DateTime today)
        {
            if (birthdate == null) return null;
            var b = birthdate.Value;
            var age = today.Year - b.Year;
            if (b.Date > today.AddYears(-age)) age--;
            return age;
        }

        // MFL format: "Last, First"
        public static (string first, string last) SplitMflName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return ("", "");
            var parts = name.Split(',', 2);
            return parts.Length == 2 ? (parts[1].Trim(), parts[0].Trim()) : ("", name.Trim());
        }

        private static string Trunc(string s) => s != null && s.Length > 50 ? s[..50] : s; // varchar(50) cols

        // ---------- CSV ----------

        public class DpPlayer
        {
            public int MflId { get; set; }
            public string Name { get; set; }
            public string Position { get; set; }
            public string EspnId { get; set; }
            public string SleeperId { get; set; }
            public DateTime? Birthdate { get; set; }
            public int? Height { get; set; }
            public int? Weight { get; set; }
            public string College { get; set; }
            public int? DraftYear { get; set; }
            public int? DraftRound { get; set; }
            public int? DraftPick { get; set; }
        }

        public static Dictionary<int, DpPlayer> ParseCsv(string csv)
        {
            var result = new Dictionary<int, DpPlayer>();
            if (string.IsNullOrEmpty(csv)) return result;
            var lines = csv.Split('\n');
            var header = SplitCsvLine(lines[0].TrimEnd('\r'));
            var col = header.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => x.i);
            string Get(List<string> row, string name)
            {
                if (!col.TryGetValue(name, out var i) || i >= row.Count) return null;
                var v = row[i];
                return string.IsNullOrWhiteSpace(v) || v == "NA" ? null : v;
            }
            int? GetInt(List<string> row, string name) =>
                int.TryParse(Get(row, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

            foreach (var raw in lines.Skip(1))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0) continue;
                var row = SplitCsvLine(line);
                var mflId = GetInt(row, "mfl_id");
                if (mflId == null || result.ContainsKey(mflId.Value)) continue;
                result[mflId.Value] = new DpPlayer
                {
                    MflId = mflId.Value,
                    Name = Get(row, "name"),
                    Position = Get(row, "position"),
                    EspnId = Get(row, "espn_id"),
                    SleeperId = Get(row, "sleeper_id"),
                    Birthdate = DateTime.TryParseExact(Get(row, "birthdate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var bd) ? bd : null,
                    Height = GetInt(row, "height"),
                    Weight = GetInt(row, "weight"),
                    College = Get(row, "college"),
                    DraftYear = GetInt(row, "draft_year"),
                    DraftRound = GetInt(row, "draft_round"),
                    DraftPick = GetInt(row, "draft_pick"),
                };
            }
            return result;
        }

        public static List<string> SplitCsvLine(string line)
        {
            var fields = new List<string>();
            var sb = new StringBuilder();
            var inQuotes = false;
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (inQuotes)
                {
                    if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else if (c == '"') inQuotes = false;
                    else sb.Append(c);
                }
                else if (c == '"') inQuotes = true;
                else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(c);
            }
            fields.Add(sb.ToString());
            return fields;
        }
    }
}
