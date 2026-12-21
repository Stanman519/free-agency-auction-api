#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FreeAgencyAuctionAPI.MultiSportDraft;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace FreeAgencyAuctionAPI.Tests.MultiSportDraft
{
    public class MsdOddsTests
    {
        private static string Ref(int id) => $"http://sports.core.api.espn.com/v2/sports/basketball/leagues/nba/seasons/2027/teams/{id}?lang=en&region=us";

        private static string EspnJson(string marketName, string? type, params (int Id, string Odds)[] books) => $@"{{
  ""count"": 2,
  ""items"": [
    {{ ""name"": ""NBA - Eastern Conference - Winner"", ""futures"": [ {{ ""books"": [ {{ ""team"": {{ ""$ref"": ""{Ref(99)}"" }}, ""value"": ""+100"" }} ] }} ] }},
    {{ ""name"": ""{marketName}"", {(type == null ? "" : $@"""type"": ""{type}"",")}
       ""futures"": [ {{ ""provider"": {{ ""name"": ""DraftKings"" }}, ""books"": [ {string.Join(",", books.Select(b => $@"{{ ""team"": {{ ""$ref"": ""{Ref(b.Id)}"" }}, ""value"": ""{b.Odds}"" }}"))} ] }} ] }}
  ]
}}";

        private static string OddsApiJson(params (string Book, (string Name, int Price)[] Outcomes)[] books) => "[{\"id\":\"x\",\"bookmakers\":[" +
            string.Join(",", books.Select(b => $"{{\"key\":\"{b.Book}\",\"markets\":[{{\"key\":\"outrights\",\"outcomes\":[" +
                string.Join(",", b.Outcomes.Select(o => $"{{\"name\":\"{o.Name}\",\"price\":{o.Price}}}")) + "]}]}")) + "]}]";

        // ───────── parsers ─────────

        [Fact]
        public void Espn_picks_winLeague_market_not_conference()
        {
            var rows = EspnFutures.ParseTitleWinner(EspnJson("NBA - Winner", "winLeague", (24, "+260"), (2, "+750"), (13, "-110")));
            Assert.Equal(new[] { ("24", 260), ("2", 750), ("13", -110) }, rows.ToArray());
        }

        [Fact]
        public void Espn_untyped_title_market_found_by_name()
        {
            var rows = EspnFutures.ParseTitleWinner(EspnJson("WNBA - Winner", null, (5, "+370"), (6, "EVEN")));
            Assert.Equal(new[] { ("5", 370), ("6", 100) }, rows.ToArray());
        }

        [Fact]
        public void Espn_no_title_market_is_empty()
        {
            var json = @"{""count"":1,""items"":[{""name"":""NHL - Hart Trophy Winner"",""futures"":[{""books"":[{""athlete"":{},""value"":""-750""}]}]}]}";
            Assert.Empty(EspnFutures.ParseTitleWinner(json));
            Assert.Empty(EspnFutures.ParseTitleWinner(@"{""count"":0,""items"":[]}"));
        }

        [Fact]
        public void OddsApi_median_across_books_and_active_keys()
        {
            var json = OddsApiJson(
                ("dk", new[] { ("Scottie Scheffler", 350), ("Rory McIlroy", 800) }),
                ("fd", new[] { ("Scottie Scheffler", 400), ("Rory McIlroy", 700) }),
                ("mgm", new[] { ("Scottie Scheffler", 300) }));
            var rows = OddsApiFeed.ParseOutrights(json).ToDictionary(r => r.Name, r => r.Odds);
            Assert.Equal(350, rows["Scottie Scheffler"]);
            Assert.Contains(rows["Rory McIlroy"], new[] { 700, 800 });

            var keys = OddsApiFeed.ParseActiveKeys(@"[{""key"":""golf_masters_tournament_winner"",""active"":true},{""key"":""old_one"",""active"":false}]");
            Assert.Contains("golf_masters_tournament_winner", keys);
            Assert.DoesNotContain("old_one", keys);
        }

        [Theory]
        [InlineData("+450", 450)]
        [InlineData("-120", -120)]
        [InlineData("EVEN", 100)]
        [InlineData("", null)]
        [InlineData("OFF", null)]
        [InlineData("+50", null)]
        public void Parse_american(string s, int? expected) => Assert.Equal(expected, OddsText.ParseAmerican(s));

        [Theory]
        [InlineData("2027", 2027)]
        [InlineData("2026-27", 2027)]
        [InlineData("2099-00", 2100)]
        [InlineData("spring", null)]
        public void Espn_year_from_label(string label, int? year) => Assert.Equal(year, OddsSources.EspnYear(label));

        [Fact]
        public void Names_normalize_accents_and_punctuation()
        {
            Assert.Equal(OddsText.NormName("Ludvig Aberg"), OddsText.NormName("Ludvig Åberg"));
            Assert.Equal(OddsText.NormName("J.T. Poston"), OddsText.NormName("JT Poston"));
        }

        // ───────── service ─────────

        private sealed class Fixture
        {
            public AuctionContext Db = null!;
            public Mock<IOddsFeedClient> Feed = new();
            public MsdOddsService Svc = null!;
            public static readonly DateTime Now = new(2027, 2, 10, 12, 0, 0, DateTimeKind.Utc);
            public SeasonCompetitor Sc(int competitorId) => Db.SeasonCompetitors.Single(s => s.CompetitorId == competitorId);
        }

        private static Fixture Build(string name, bool oddsApi = true)
        {
            var f = new Fixture { Db = new AuctionContext(new DbContextOptionsBuilder<AuctionContext>().UseInMemoryDatabase(name).Options) };
            var db = f.Db;
            db.SportLeagues.AddRange(
                new SportLeague { Id = 1, Code = "NBA", Name = "NBA", SortOrder = 1, FeedProvider = "espn", FeedPath = "basketball/nba" },
                new SportLeague { Id = 2, Code = "NHL", Name = "NHL", SortOrder = 2, FeedProvider = "espn", FeedPath = "hockey/nhl" },
                new SportLeague { Id = 3, Code = "GOLF", Name = "Golf", CompetitorType = "individual", ScoringMethod = "aggregate-events", SortOrder = 3, FeedProvider = "espn", FeedPath = "golf/pga" },
                new SportLeague { Id = 4, Code = "MLS", Name = "MLS", SortOrder = 4, FeedProvider = "espn", FeedPath = "soccer/usa.1" });
            db.SportSeasons.AddRange(
                new SportSeason { Id = 10, SportLeagueId = 1, Label = "2026-27" },
                new SportSeason { Id = 20, SportLeagueId = 2, Label = "2026-27" },
                new SportSeason { Id = 30, SportLeagueId = 3, Label = "2027" },
                new SportSeason { Id = 40, SportLeagueId = 4, Label = "2027" });
            foreach (var (lg, s) in new[] { (1, 10), (2, 20), (3, 30), (4, 40) })
                db.ContestYearTemplates.Add(new ContestYearTemplate { Year = 2027, SportLeagueId = lg, SeasonId = s });

            void Comp(int id, int lg, int season, string n, string? espn = null, string? loc = null, string? nick = null)
            {
                db.Competitors.Add(new Competitor { Id = id, SportLeagueId = lg, Name = n, Location = loc, Nickname = nick, ExternalIds = espn == null ? "{}" : $"{{\"espn\":\"{espn}\"}}" });
                db.SeasonCompetitors.Add(new SeasonCompetitor { SeasonId = season, CompetitorId = id });
            }
            Comp(101, 1, 10, "Boston Celtics", "2");
            Comp(102, 1, 10, "Oklahoma City Thunder", "25");
            Comp(103, 1, 10, "Washington Wizards", "27");
            Comp(201, 2, 20, "Florida Panthers", "26");
            Comp(202, 2, 20, "Utah Mammoth", "129764", "Utah", "Mammoth");
            Comp(301, 3, 30, "Scottie Scheffler", "9478");
            Comp(302, 3, 30, "Ludvig Åberg", "4375972");
            Comp(401, 4, 40, "Inter Miami CF", "20232");
            db.SaveChanges();

            f.Feed.SetupGet(x => x.OddsApiConfigured).Returns(oddsApi);
            f.Feed.Setup(x => x.EspnFutures(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(@"{""count"":0,""items"":[]}");
            f.Feed.Setup(x => x.EspnFutures("basketball", "nba", 2027)).ReturnsAsync(EspnJson("NBA - Winner", "winLeague", (25, "+200"), (2, "+600"), (777, "+5000")));
            f.Feed.Setup(x => x.OddsApiSports()).ReturnsAsync(@"[{""key"":""icehockey_nhl_championship_winner"",""active"":true},{""key"":""golf_pga_championship_winner"",""active"":true}]");
            f.Feed.Setup(x => x.OddsApiOutrights("icehockey_nhl_championship_winner"))
                .ReturnsAsync((OddsApiJson(("dk", new[] { ("Florida Panthers", 650), ("Utah Mammoth", 2500), ("Seattle Kraken", 9000) })), 497));
            f.Feed.Setup(x => x.OddsApiOutrights("golf_pga_championship_winner"))
                .ReturnsAsync((OddsApiJson(("dk", new[] { ("Scottie Scheffler", 400), ("Ludvig Aberg", 2200) })), 496));
            f.Svc = new MsdOddsService(db, f.Feed.Object, NullLogger<MsdOddsService>.Instance, () => Fixture.Now);
            return f;
        }

        private static async Task<OddsRefreshResult> Run(Fixture f, bool overwrite = false)
        {
            var r = await f.Svc.Refresh(new MsdActor(1, true), new OddsRefreshRequest { Year = 2027, OverwriteManual = overwrite });
            Assert.Equal(200, r.Status);
            return (OddsRefreshResult)r.Data!;
        }

        [Fact]
        public async Task Refresh_espn_first_odds_api_fallback_golf_by_name_mls_skipped()
        {
            var f = Build(nameof(Refresh_espn_first_odds_api_fallback_golf_by_name_mls_skipped));
            var res = await Run(f);

            Assert.Equal(200, f.Sc(102).TitleOdds);
            Assert.Equal(600, f.Sc(101).TitleOdds);
            Assert.Null(f.Sc(103).TitleOdds);
            Assert.Equal("espn", f.Sc(102).OddsSource);
            Assert.Equal(Fixture.Now, f.Sc(102).OddsUpdatedAt);
            var nba = res.Leagues.Single(l => l.Code == "NBA");
            Assert.Equal(2, nba.Updated);
            Assert.Equal(new[] { "espn team 777" }, nba.Unmatched);

            // ESPN had no NHL market → Odds API, matched by name
            Assert.Equal(650, f.Sc(201).TitleOdds);
            Assert.Equal(2500, f.Sc(202).TitleOdds);
            Assert.Equal("the-odds-api:icehockey_nhl_championship_winner", f.Sc(201).OddsSource);
            Assert.Equal(new[] { "Seattle Kraken" }, res.Leagues.Single(l => l.Code == "NHL").Unmatched);

            // golf: Masters not offered → next major; accents matched
            Assert.Equal(400, f.Sc(301).TitleOdds);
            Assert.Equal(2200, f.Sc(302).TitleOdds);
            f.Feed.Verify(x => x.OddsApiOutrights("golf_masters_tournament_winner"), Times.Never);
            f.Feed.Verify(x => x.EspnFutures("golf", It.IsAny<string>(), It.IsAny<int>()), Times.Never);

            var mls = res.Leagues.Single(l => l.Code == "MLS");
            Assert.Null(mls.Source);
            Assert.Contains("Admin", mls.Note);
            Assert.Equal(496, res.OddsApiCreditsRemaining);
            Assert.Single(f.Db.GameAuditLogs.Where(a => a.Action == "odds.refresh"));
        }

        [Theory]
        [InlineData("Matthew Fitzpatrick", "m|fitzpatrick")]
        [InlineData("Eugenio Lopez Chacarra", "e|chacarra")]
        [InlineData("Davis Love III", "d|love")]
        [InlineData("Scheffler", null)]
        public void Person_key_is_initial_and_last_name(string name, string? key) => Assert.Equal(key, OddsText.PersonKey(name));

        [Fact]
        public async Task Golf_matches_name_variants_adds_missing_priced_golfers_skips_ambiguous()
        {
            var f = Build(nameof(Golf_matches_name_variants_adds_missing_priced_golfers_skips_ambiguous));
            void Golfer(int id, string n, bool inField)
            {
                f.Db.Competitors.Add(new Competitor { Id = id, SportLeagueId = 3, Name = n });
                if (inField) f.Db.SeasonCompetitors.Add(new SeasonCompetitor { SeasonId = 30, CompetitorId = id });
            }
            Golfer(303, "Matt Fitzpatrick", true);
            Golfer(304, "Alex Fitzpatrick", true);
            Golfer(305, "Andy Fitzpatrick", true);   // clashes with Alex on a|fitzpatrick
            Golfer(306, "Tom Kim", true);
            Golfer(307, "Tony Finau", false);        // in the catalog, not in this season's field
            f.Db.SaveChanges();
            f.Feed.Setup(x => x.OddsApiOutrights("golf_pga_championship_winner")).ReturnsAsync((OddsApiJson(("dk", new[]
            {
                ("Scottie Scheffler", 400), ("Matthew Fitzpatrick", 3500), ("Joohyung Kim", 6000),
                ("Tony Finau", 5000), ("Tiger Woods", 25000), ("Alexander Fitzpatrick", 20000)
            })), 495));

            var res = await Run(f);
            var golf = res.Leagues.Single(l => l.Code == "GOLF");
            Assert.Equal(3500, f.Sc(303).TitleOdds);
            Assert.Equal(6000, f.Sc(306).TitleOdds);
            Assert.Null(f.Db.SeasonCompetitors.Single(s => s.CompetitorId == 304).TitleOdds); // ambiguous, not guessed
            Assert.Equal(2, golf.Added);
            Assert.Equal(new[] { "Alexander Fitzpatrick" }, golf.Unmatched);

            // Finau: existing catalog row reused. Tiger: new competitor. Both priced, in the field.
            Assert.Equal(5000, f.Sc(307).TitleOdds);
            var tiger = f.Db.Competitors.Single(c => c.Name == "Tiger Woods");
            Assert.Equal(3, tiger.SportLeagueId);
            Assert.Equal(25000, f.Db.SeasonCompetitors.Single(s => s.SeasonId == 30 && s.CompetitorId == tiger.Id).TitleOdds);
            Assert.Single(f.Db.Competitors.Where(c => c.Name == "Tony Finau"));
            Assert.Equal(6, golf.FieldSize); // before adds: 2 base + 4 in-field

            // Second refresh adds nothing new.
            Assert.Equal(0, (await Run(f)).Leagues.Single(l => l.Code == "GOLF").Added);
        }

        [Fact]
        public async Task Manual_odds_kept_unless_overwrite_and_stale_feed_odds_cleared()
        {
            var f = Build(nameof(Manual_odds_kept_unless_overwrite_and_stale_feed_odds_cleared));
            f.Sc(101).TitleOdds = 300; f.Sc(101).OddsSource = "admin";
            f.Sc(103).TitleOdds = 9000; f.Sc(103).OddsSource = "espn";
            f.Sc(401).TitleOdds = 1200; f.Sc(401).OddsSource = "admin";
            f.Db.SaveChanges();

            var res = await Run(f);
            Assert.Equal(300, f.Sc(101).TitleOdds);
            Assert.Null(f.Sc(103).TitleOdds);
            Assert.Equal(1200, f.Sc(401).TitleOdds);
            var nba = res.Leagues.Single(l => l.Code == "NBA");
            Assert.Equal((1, 1, 1), (nba.Updated, nba.Cleared, nba.KeptManual));

            await Run(f, overwrite: true);
            Assert.Equal(600, f.Sc(101).TitleOdds);
            Assert.Equal("espn", f.Sc(101).OddsSource);
            Assert.Equal(1200, f.Sc(401).TitleOdds); // no MLS feed → untouched
        }

        [Fact]
        public async Task No_key_espn_still_works_others_say_key_missing()
        {
            var f = Build(nameof(No_key_espn_still_works_others_say_key_missing), oddsApi: false);
            var res = await Run(f);
            Assert.Equal(200, f.Sc(102).TitleOdds);
            Assert.Null(f.Sc(201).TitleOdds);
            Assert.Contains("key not set", res.Leagues.Single(l => l.Code == "NHL").Note);
            Assert.Contains("key not set", res.Leagues.Single(l => l.Code == "GOLF").Note);
            f.Feed.Verify(x => x.OddsApiSports(), Times.Never);
            Assert.False(res.OddsApiConfigured);
        }

        [Fact]
        public void Commence_parsed_and_earlier_season_detected()
        {
            var json = @"[{""id"":""a"",""commence_time"":""2026-12-18T01:15:00Z"",""bookmakers"":[]}]";
            var c = OddsApiFeed.ParseCommence(json);
            Assert.Equal(new DateTime(2026, 12, 18, 1, 15, 0, DateTimeKind.Utc), c);
            Assert.True(OddsApiFeed.IsEarlierSeason(c, new DateOnly(2027, 9, 9)));   // NFL 2027 vs SB LXI market
            Assert.True(OddsApiFeed.IsEarlierSeason(new DateTime(2027, 1, 26), new DateOnly(2027, 8, 28))); // CFP Jan 2027 vs CFB 2027
            Assert.False(OddsApiFeed.IsEarlierSeason(new DateTime(2027, 6, 20), new DateOnly(2026, 10, 7))); // NHL final in its season
            Assert.False(OddsApiFeed.IsEarlierSeason(new DateTime(2027, 4, 8, 11, 40, 0), new DateOnly(2027, 4, 8))); // Masters
            Assert.False(OddsApiFeed.IsEarlierSeason(new DateTime(2027, 9, 9), new DateOnly(2027, 9, 9)));
            Assert.False(OddsApiFeed.IsEarlierSeason(null, new DateOnly(2027, 9, 9)));
            Assert.False(OddsApiFeed.IsEarlierSeason(c, null));
        }

        [Fact]
        public async Task Last_seasons_market_kept_as_tagged_stand_in_then_replaced_by_real_board()
        {
            var f = Build(nameof(Last_seasons_market_kept_as_tagged_stand_in_then_replaced_by_real_board));
            f.Db.SportSeasons.Single(s => s.Id == 20).StartsOn = new DateOnly(2027, 10, 7); // NHL season = next year's
            f.Sc(202).TitleOdds = 4000; f.Sc(202).OddsSource = "admin";
            f.Db.SaveChanges();
            string Json(int price, string commence) =>
                OddsApiJson(("dk", new[] { ("Florida Panthers", price) })).Replace("\"id\":\"x\"", $"\"id\":\"x\",\"commence_time\":\"{commence}\"");
            f.Feed.Setup(x => x.OddsApiOutrights("icehockey_nhl_championship_winner")).ReturnsAsync((Json(500, "2026-12-18T01:15:00Z"), 495));

            var res = await Run(f);
            var nhl = res.Leagues.Single(l => l.Code == "NHL");
            Assert.True(nhl.Proxy);
            Assert.Contains("this season", nhl.Note);
            Assert.Equal(500, f.Sc(201).TitleOdds);
            Assert.True(OddsSources.IsProxy(f.Sc(201).OddsSource));
            Assert.Equal(4000, f.Sc(202).TitleOdds); // manual untouched
            var dto = FieldMapper.ToDtos(f.Db.SeasonCompetitors.Where(s => s.SeasonId == 20).ToList()
                .Select(sc => (sc, f.Db.Competitors.Single(c => c.Id == sc.CompetitorId))));
            Assert.True(dto.Single(d => d.CompetitorId == 201).OddsIsProxy);
            Assert.False(dto.Single(d => d.CompetitorId == 202).OddsIsProxy);

            // real next-season board appears → replaces the stand-in, tag gone
            f.Feed.Setup(x => x.OddsApiOutrights("icehockey_nhl_championship_winner")).ReturnsAsync((Json(900, "2027-10-07T23:00:00Z"), 494));
            res = await Run(f);
            Assert.False(res.Leagues.Single(l => l.Code == "NHL").Proxy);
            Assert.Equal(900, f.Sc(201).TitleOdds);
            Assert.False(OddsSources.IsProxy(f.Sc(201).OddsSource));
        }

        [Fact]
        public async Task Unknown_year_is_not_found()
        {
            var f = Build(nameof(Unknown_year_is_not_found));
            var r = await f.Svc.Refresh(new MsdActor(1, true), new OddsRefreshRequest { Year = 2031 });
            Assert.Equal(404, r.Status);
        }
    }
}
