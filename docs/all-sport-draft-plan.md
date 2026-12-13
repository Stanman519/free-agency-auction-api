# All-Sport Draft — implementation plan

Status: design. Written 2026-12-11. Target: first draft right after Super Bowl LXI (Feb 2027).

## Open questions (answer before/while building)
1. **Tiebreak 3, "scored most recently":** owner will decide later. The calculator implements tiebreaks 1, 2 and 4 now, with tiebreak 3 behind a pluggable step (default: skip).
2. **Golf ties across the 16th place at a single major:** apply the same rule as the 8th-place cutoff (each golfer gets the 16th-place sub-points)? Tentatively yes, for consistency.
3. **Golf eligible pool:** who's draftable? (assumed admin-curated, ~OWGR top 100 + LIV names)
4. **Non-MFL friends:** they get an `owner` row on first Auth0 login (`OwnerRepo.AddOwnerAndRelatedLeagues` with 0 franchises). Confirm that landing/`SmartHome` sends them somewhere sane.
5. **Feed writes:** should feed results apply automatically, or wait for admin approval? Recommended: apply automatically; admin edits always win (§3b).

### Decided (2026-12-11)
- **Ties across the 8th place:** every tied competitor gets at least the 8th-place points. The rule is to average the points table over `placefrom..min(placeto, tableSize)` (clamp, no zero-padding). For example, 2 tied at 8th get 20 each, 3 tied at 7th get 20 each, and 2 tied at 1st get (80+50)/2.
- **Late manual pick:** accepted if it wins the lock before the clock's autopick fires.
- **User-facing name for a friend group:** **"pool"**. This matches the `pool` table. "League" is reserved for sports leagues (NFL, NBA…), and MFL leagues stay separate.
- **Max pool size:** 15 (the WNBA has 15 teams; minimum 1 pick per sports league).
- **Entry fees:** not tracked.
- **Pick queue / member auto-draft toggle:** not in the MVP. When the clock expires, the system still autopicks by `defaultrank` so the draft never stalls.
- **Clock:** 12h default, no overnight pause by default; both configurable per pool.
- **Notifications:** SignalR in-app + an optional GroupMe bot per pool.
- **Creation:** admin (premium) only. Friends join by invite code.
- **Results:** automatic from free feeds (ESPN primary), with admin entry/override as the fallback (§3b).

## Fit with existing FanPools
| Spec says | FanPools reality | Plan |
|---|---|---|
| Azure Functions / Durable timers | Off Azure. Oracle VM, single auction-api container. Only `WinProcessorBackgroundService` (Channel). CF cron worker has 0 free trigger slots. | `DraftClockBackgroundService` (`BackgroundService` + `PeriodicTimer` 30s) in auction-api. No Functions. |
| Contests | `pool` + `pooluser` (over/under uses them; `owner.pools` already feeds GamesHome tile) | `pool.type='all-sport-draft'`, member = `pooluser`, typed settings in 1:1 `draftcontest`. |
| Schema changes | Hand-written SQL in `FreeAgencyAuctionAPI/SQL/YYYY-MM-topic.sql`, re-runnable, mapped manually in `AuctionContext.cs`. No EF migrations. | Same. `SQL/2027-01-all-sport-draft.sql` + `SQL/2027-01-all-sport-draft-seed.sql`. |
| Naming | lowercase, no underscores (`pooluser`, `ispaid`), `serial` PKs, `ux_`/`ix_` | Same. |
| Admin | `owner.premium` via `IAdminAuthorizationService.AuthorizeAdminAsync(sub)` | Admin = catalog, results, contest creation. Per-contest `pooluser.iscommissioner` for commish tools (admin also passes). |
| SignalR | One `AuctionHub` `/auction-hub`, `Clients.All`, no groups, no auth | New `DraftHub` `/draft-hub` with groups `draft-{poolId}`. Don't touch auction hub. |
| Concurrency | Auction has none; confidence uses tx + unique indexes | Row lock (`select ... for update`) on `draftcontest` + unique constraints. |
| Time zones | None used anywhere | `TimeZoneInfo.FindSystemTimeZoneById("America/New_York")` (tzdata in aspnet image). Only needed when quiet hours set. |
| Notifications | `IGMBot` RestEase client exists | Optional `draftcontest.groupmebotid`. |

**Name is a placeholder:** code uses neutral `MultiSportDraft` / route `/msd` / tables `draft*`+catalog names. Display name lives in `pool.name` and one frontend constant `MSD_GAME_NAME`.

## 1. Database schema

All tables in `public`. Numeric points `numeric(9,4)`; all math in C# `decimal`, round only for display.

### Catalog (global, shared by all contests)
```sql
create table if not exists sportleague (
  id serial primary key,
  code text not null,                 -- NFL, NBA, MLB, NHL, MLS, WNBA, CFB, CBB, GOLF, UCL
  name text not null,
  competitortype text not null check (competitortype in ('team','individual')),
  scoringmethod text not null check (scoringmethod in ('bracket','aggregate-events')),
  sortorder int not null default 0,
  logo text,
  isactive boolean not null default true,
  feedprovider text,                  -- 'espn' | 'nhle' | 'mlbstats' | null = manual only
  feedpath text,                      -- ESPN '{sport}/{league}', e.g. 'basketball/nba', 'soccer/uefa.champions'
  constraint ux_sportleague_code unique (code)
);

create table if not exists competitor (       -- franchise or golfer; stable across seasons
  id serial primary key,
  sportleagueid int not null references sportleague(id),
  name text not null,
  abbrev text,
  logo text,
  color text,
  externalids jsonb not null default '{}',    -- {"espn":"13","sportsdata":"LAL"}
  isactive boolean not null default true,
  constraint ux_competitor_league_name unique (sportleagueid, name)
);

-- scoring tables: one shape for both placement points and golf sub-points
create table if not exists scoringtable (
  id serial primary key,
  name text not null,                          -- 'Standard 80/50/30/20', 'Golf majors 8/5/3/2/1'
  kind text not null check (kind in ('placement','subpoints'))
);
create table if not exists scoringtableplace (
  scoringtableid int not null references scoringtable(id) on delete cascade,
  place int not null check (place >= 1),
  points numeric(9,4) not null,
  primary key (scoringtableid, place)
);
-- seed: placement 1..8 = 80,50,30,30,20,20,20,20 ; subpoints 1=8,2=5,3-4=3,5-8=2,9-16=1

create table if not exists sportseason (
  id serial primary key,
  sportleagueid int not null references sportleague(id),
  label text not null,                         -- '2026-27', '2027'
  startson date, endson date,                  -- for timeline only
  status text not null default 'upcoming' check (status in ('upcoming','live','final')),
  subpointtableid int references scoringtable(id),   -- aggregate-events only
  constraint ux_sportseason unique (sportleagueid, label)
);

create table if not exists seasoncompetitor (  -- eligible pool per season (expansion, relocation)
  seasonid int not null references sportseason(id) on delete cascade,
  competitorid int not null references competitor(id),
  displayname text,                            -- per-season override (relocation/rename)
  logo text,
  defaultrank int,                             -- autopick order (preseason odds rank), null = last
  primary key (seasonid, competitorid)
);

create table if not exists seasonround (       -- bracket scoring rounds only
  id serial primary key,
  seasonid int not null references sportseason(id) on delete cascade,
  code text not null,                          -- 'SB','CONF','DIV'
  name text not null,
  roundorder int not null,                     -- 1 = final, 2 = semis, 3 = quarters
  placefrom int not null,                      -- losers here occupy places placefrom..placeto
  placeto int not null,                        -- final: 2..2, semis 3..4, QF 5..8
  feedmatch text,                              -- regex vs feed round label (ESPN notes/series title/season slug, NHL playoffRound, MLB gameType)
  constraint ux_seasonround unique (seasonid, roundorder)
);
-- champion = winner of roundorder 1 → place 1..1. Rounds before QF are simply not rows.

create table if not exists seasonelimination ( -- admin/feed input for bracket sports
  seasonid int not null references sportseason(id) on delete cascade,
  competitorid int not null references competitor(id),
  roundid int references seasonround(id),      -- null + ischampion = champion
  ischampion boolean not null default false,
  decidedon date not null,                     -- game date, used by tiebreak 3
  source text not null default 'admin',
  primary key (seasonid, competitorid),
  constraint ck_elim check ((roundid is null) = ischampion)
);

create table if not exists seasonevent (       -- golf majors (rows, configurable)
  id serial primary key,
  seasonid int not null references sportseason(id) on delete cascade,
  name text not null,
  eventorder int not null,
  startson date, endson date,
  status text not null default 'upcoming' check (status in ('upcoming','live','final')),
  externalid text,                             -- ESPN golf event id, e.g. '401703504' (2025 Masters)
  constraint ux_seasonevent unique (seasonid, name)
);
create table if not exists eventresult (
  eventid int not null references seasonevent(id) on delete cascade,
  competitorid int not null references competitor(id),
  finishpos int,                               -- null = MC/WD/DNP (0 pts). ties share finishpos.
  source text not null default 'admin',
  primary key (eventid, competitorid)
);

-- DERIVED, written only by recompute. Global per season. No points: contest table applied at read.
create table if not exists seasonplacement (
  seasonid int not null references sportseason(id) on delete cascade,
  competitorid int not null references competitor(id),
  placefrom int not null,                      -- tie/tier occupies placefrom..placeto
  placeto int not null,
  decidedon date not null,
  computedat timestamptz not null default now(),
  primary key (seasonid, competitorid)
);

-- default season per sports league for a contest year (copied into each new contest)
create table if not exists contestyeartemplate (
  year int not null,                           -- draft year, e.g. 2027
  sportleagueid int not null references sportleague(id),
  seasonid int not null references sportseason(id),
  minpicks int not null default 1,
  primary key (year, sportleagueid)
);
```
Key idea: **placement = a place range**. If k competitors share places p..p+k−1, each gets `avg(table[p..min(p+k−1, N)])`, where N is the table size. The range is clamped to the table, so a tie straddling the last scoring place still gets that place's points (decided). Examples:
- Bracket semifinal losers occupy places 3..4 → 30 each.
- Golf 3-way tie for 2nd at a major occupies places 2..4 → (5+3+3)/3 each.
- 2 tied at 8th → 20 each.

The same rule works for bracket sports and golf, and because points aren't stored, each pool can have its own points table without re-storing results.

### Contest (per friend group per year)
```sql
-- pool row: type='all-sport-draft', year=2027 (draft year), name, league=null
create table if not exists draftcontest (
  poolid int primary key references pool(id) on delete cascade,
  rounds int not null default 14,
  pickclockminutes int not null default 720,   -- 12h
  quietstart time, quietend time,              -- null = no pause (default)
  timezone text not null default 'America/New_York',
  placementtableid int not null references scoringtable(id),
  status text not null default 'setup'
    check (status in ('setup','drafting','paused','drafted','final')),
  currentpick int not null default 1,          -- overall pick number on the clock
  clockstartedat timestamptz, clockexpiresat timestamptz,
  pausedremainingsec int,
  joincode text not null,                      -- invite link for friends
  groupmebotid text,
  previouspoolid int references pool(id),      -- rollover lineage
  constraint ux_draftcontest_joincode unique (joincode)
);

create table if not exists draftcontestseason (
  poolid int not null references draftcontest(poolid) on delete cascade,
  sportleagueid int not null references sportleague(id),
  seasonid int not null references sportseason(id),
  minpicks int not null default 1,
  primary key (poolid, sportleagueid)
);
create index if not exists ix_draftcontestseason_season on draftcontestseason(seasonid);

alter table pooluser add column if not exists draftslot int;
alter table pooluser add column if not exists iscommissioner boolean not null default false;
alter table pooluser add column if not exists manualtiebreak int;   -- tiebreak 4, lower wins
create unique index if not exists ux_pooluser_pool_owner on pooluser(poolid, ownerid);
create unique index if not exists ux_pooluser_pool_slot on pooluser(poolid, draftslot) where draftslot is not null;

create table if not exists draftpick (
  id serial primary key,
  poolid int not null references draftcontest(poolid) on delete cascade,
  overallpick int not null,
  round int not null,
  pooluserid int not null references pooluser(id),
  sportleagueid int not null references sportleague(id),
  seasonid int not null references sportseason(id),
  competitorid int not null references competitor(id),
  isautopick boolean not null default false,
  madebyownerid int references owner(ownerid),  -- commish proxy pick
  pickedat timestamptz not null default now(),
  constraint ux_draftpick_slot unique (poolid, overallpick),
  constraint ux_draftpick_competitor unique (poolid, competitorid)
);
create index if not exists ix_draftpick_season_comp on draftpick(seasonid, competitorid);

create table if not exists gameauditlog (
  id serial primary key,
  poolid int, seasonid int,
  actorownerid int,                            -- null = system (clock/autopick)
  action text not null,                        -- 'result.elimination.upsert','draft.undo','draft.replace-member',...
  payload jsonb not null,                      -- before/after
  createdat timestamptz not null default now()
);
create index if not exists ix_gameauditlog_pool on gameauditlog(poolid, createdat);
```
- **Replace member:** swap `pooluser.ownerid`; picks hang off `pooluserid`, so they stay. Audited.
- `IOwnerRepo.MergeOwners` already merges `pooluser`; add `draftpick.madebyownerid` + `gameauditlog.actorownerid`.
- `ux_pooluser_pool_owner`: check existing data for dupes first (over/under).

### Standings: compute on read (no table)
Contest ≤ 15 members × ~14 picks. `GET standings` = load picks + `seasonplacement` rows for contest seasons → `ContestStandingsCalculator` in memory. "Recompute" = rewrite `seasonplacement` for one season (tx: delete + insert) on any result write, then push `StandingsChanged` to every contest mapped to that season (`ix_draftcontestseason_season`). Materialize later only if slow.

## 2. Multiple contests + years
- Many `pool` rows of type `all-sport-draft`; everything keyed by `poolid`.
- **Create (admin):** pick year → copies `contestyeartemplate` rows into `draftcontestseason`, default placement table, generates `joincode`. Admin can override season/minpicks per sports league.
- **Join:** `/msd/join/{code}` → creates `pooluser` (status must be `setup`).
- **Start next year (phase 3):** `POST /msd/contests/{poolId}/rollover {year, order:'random'|'reverse-standings'}` → new pool + draftcontest (copy settings, `previouspoolid`), copy poolusers (incl. commish), new `draftslot`s.

## 3. Results (once per sports season, all pools benefit)

### 3a. Manual entry / override (admin)
- `PUT /msd/admin/seasons/{id}/eliminations/{competitorId}` `{roundId|null, isChampion, decidedOn}` — upsert. `DELETE` same route to correct. Idempotent.
- `PUT /msd/admin/events/{eventId}/results` `[{competitorId, finishPos|null}]` — replace-set for that event (tx).
- `PUT /msd/admin/seasons/{id}` status/dates; `PUT /msd/admin/seasons/{id}/competitors` pool + `defaultrank`.
- Every write: tx → write input → `ISeasonPlacementService.Recompute(seasonId)` → audit (before/after) → commit → SignalR `StandingsChanged` per affected contest → optional GroupMe ("NBA: Celtics eliminated in conf finals — Dave +30").
- Bracket placements appear as teams are eliminated (live scoring). Golf placements written only when season status = `final`; before that the leaderboard shows provisional ranks.
- **Validation:** competitor must be in season field; ≤ 1 champion; round's loser count warning if > placeto−placefrom+1 (still works — avg rule).
### 3b. Automated feeds (free, no keys)
Researched and live-probed on 2026-12-11 against completed 2025 postseasons. **Every endpoint below returned 200 with the fields shown.** All are unofficial or undocumented, so they could change without notice. That is why manual entry (3a) stays as the override.

**Primary: the ESPN "hidden" site API, one adapter for all 10 sports.** No key. Host `https://site.api.espn.com`; if it returns 403, fall back to `https://site.web.api.espn.com` (community reports of 403s in Aug 2026).

| League | Scoreboard (`/apis/site/v2/sports/{feedpath}/scoreboard?dates=YYYYMMDD`) | How a round is identified | How elimination is detected |
|---|---|---|---|
| NFL | `football/nfl` (+ `seasontype=3&week=N`) | `competitions[0].notes[0].headline`, e.g. "AFC Championship" | final + `competitors[].winner=false` |
| NBA | `basketball/nba` | notes, e.g. "NBA Finals - Game 7" | `competitions[0].series.completed=true`, loser = `winner=false` |
| NHL | `hockey/nhl` | notes, e.g. "Stanley Cup Final - Game 6" | `series.completed` |
| MLB | `baseball/mlb` | notes, e.g. "World Series - Game 7" | `series.completed` |
| WNBA | `basketball/wnba` | notes, e.g. "WNBA Finals - Game 4" | `series.completed` |
| CBB | `basketball/mens-college-basketball` (+ `groups=100` for the tournament) | notes, e.g. "Men's Basketball Championship - National Championship" (Elite 8 / Final 4 likewise) | single game, final |
| CFB | `football/college-football` (+ `seasontype=3`) | notes, e.g. "College Football Playoff Quarterfinal at the Rose Bowl…", "…Semifinal…", "…National Championship…" | single game, final. Filter out FCS ("FCS Championship"). |
| MLS | `soccer/usa.1` | `events[].season.slug`, e.g. `eastern-conference-playoffs---semifinals`, `mls-cup` | final, `winner` (penalties resolved in the winner flag) |
| UCL | `soccer/uefa.champions` | `season.slug` `quarterfinals` / `series.title` "Quarterfinals"; the final has slug `final` | 2-leg tie: `series.completed=true` + `series.competitors[].winner`; final: `winner` |
| Golf | leaderboard `https://site.web.api.espn.com/apis/site/v2/sports/golf/leaderboard?event={espnEventId}` | per golfer `status.position.displayName` "T5" / `status.position.id` 5 / `isTie`; `status.type.name` `STATUS_FINISH` / `STATUS_CUT` (WD/DQ map to 0) | event final → `finishpos = position.id` (ties share it); cut/WD = null |

- Teams/ids: `/apis/site/v2/sports/{feedpath}/teams` gives `team.id`. Store it once in `competitor.externalids.espn` during seeding; the ids matched our probes (e.g. OKC 25, FLA 26, LAD 19, Arsenal 359).
- Golfers: the ESPN athlete id (`competitors[].id`, e.g. McIlroy 3470) goes in `externalids.espn`. Majors list: `golf/pga/scoreboard?dates=YYYY` calendar, or the admin pastes 4 event ids into `seasonevent.externalid` once a year.
- Golf playoffs: the playoff winner gets `order` 1 / `position` 1 and the loser 2, even with the same score. Use `position`, not score.

**Official-ish fallbacks** (also free, no key, probed OK):
- NHL: `https://api-web.nhle.com/v1/playoff-bracket/{year}` gives `series[]` with `playoffRound` (1–4), `seriesAbbrev` (R1, …, SCF), `winningTeamId` and `losingTeamId`. It's the cleanest source of any league.
- MLB: `https://statsapi.mlb.com/api/v1/schedule/postseason/series?season={y}&sportId=1` gives `games[].gameType` (F = Wild Card, D = Division Series, L = LCS, W = World Series) and `teams.{home,away}.isWinner` per game. A series ends when a team reaches the wins needed. MLB's copyright notice (gdx.mlb.com/components/copyright.txt) covers non-commercial use; fine for a private friends app.
- Others considered: TheSportsDB (free key `123`, 30 req/min, limited results per call; playoff round fields unverified), football-data.org (free tier has UCL, 10 req/min, needs registration + token), henrygd/ncaa-api (wraps ncaa.com, has `/brackets/basketball-men/d1/{year}`, 5 req/s; self-hostable). None beats ESPN for coverage. SportsData.io (already used for NFL wins) is paid per sport.

**Design:**
```csharp
interface ISeasonResultsProvider {           // one impl per feedprovider: EspnResultsProvider, NhleResultsProvider, MlbStatsResultsProvider
  Task<IReadOnlyList<FeedElimination>> GetEliminations(SportSeason s, DateOnly from, DateOnly to);  // {externalTeamId, roundLabel, decidedOn, isChampion}
  Task<IReadOnlyList<FeedFinish>> GetEventResults(SeasonEvent e);                                  // {externalAthleteId, finishPos?, isFinal}
}
```
- `ResultsFeedBackgroundService`: runs in-process like the draft clock, because the Cloudflare cron worker has no free slots. Every 30 min, only for seasons with status `live`, it fetches the days since the last run.
- Round mapping is data, not code: the feed's round label is matched against `seasonround.feedmatch` regexes, e.g. NBA `Finals` → roundorder 1, `Conference Finals` → 2, `Semifinals` → 3. Non-scoring rounds (first round, wild card) match nothing and are ignored.
- **Write policy:** a feed upserts rows with `source='espn'|'nhle'|'mlbstats'`. It never overwrites a row whose `source='admin'`, so admin corrections always win. Every insert or change goes through the same path as manual entry (recompute → audit → SignalR → GroupMe). An unknown team id or an unmatched scoring round raises an admin alert via a GroupMe/admin message; it never guesses.
- Golf: when an event is final, the feed replaces that event's `eventresult` rows (except `source='admin'` rows). Golfers not in the eligible field are skipped.
- Admin screen shows per season: last feed run, rows written, and warnings, plus a "run now" button (`POST /msd/admin/seasons/{id}/feed/run`).
- Tests: provider parsers run against saved JSON fixtures captured from these 2025 endpoints (store them in `FreeAgencyAuctionAPI.Tests/Fixtures/feeds/`). No live calls in tests.

## 4. Draft engine
Files (auction-api, existing layout): `MultiSportDraft/MultiSportDraftController.cs` (route `msd`), `Services/MultiSportDraft/*.cs` (interface + class per file, like `AdminAuthorizationService`), entities appended in `AuctionContext.cs`, DTOs `Models/MultiSportDraft/`.

Pure, DB-free core (all unit tested):
- `SnakeOrder.SlotFor(overallPick, memberCount)` → round, slot (odd round asc, even desc).
- `PickValidator.Validate(DraftSnapshot, pooluserId, competitorId)` → ok | reason. Snapshot = members, minpicks per sports league, picks, available counts.
  1. Competitor in the contest's season field and not taken.
  2. **Own:** `picksRemainingAfter >= Σ_L max(0, minpicks_L − mine_L after)`.
  3. **Others:** if pick is flex for me (`mine_L >= minpicks_L` before), then `availableAfter_L >= Σ_{others} max(0, minpicks_L − theirs_L)`.
  - Also used to return `legal`/`reason` per competitor in `GET draft-state` so UI greys out illegal picks.
- **No-deadlock guarantee:** setup check `Σ season field sizes ≥ members × rounds` and `pool_L ≥ members × minpicks_L`. Then a legal pick always exists (available − remaining picks never goes negative, so "every league saturated with a flex pick left" can't happen). Assert in simulation tests.
- `PickClock.Deadline(start, minutes, quietStart?, quietEnd?, tz)` — skips quiet window; no-op when null (default).
- `Autopicker.Choose(snapshot, member, ranks)` — best `defaultrank` (then name) among legal picks; if own rule is tight, restricted to unfilled leagues.

Flow `POST /msd/contests/{poolId}/picks {overallPick, competitorId}`:
1. tx; `select ... from draftcontest where poolid=@p for update` (raw SQL via `FromSqlRaw`).
2. status = drafting; `overallPick == currentpick` (stale client → 409 + fresh state); caller is the slot owner (or commish/admin → `madebyownerid`).
3. Build snapshot, validate, insert `draftpick`, `currentpick++`, set clock (or status `drafted` at end), commit.
4. Unique constraints are the backstop (`23505` → 409).
5. Broadcast `DraftStateChanged` to `draft-{poolId}`; GroupMe "X took Lakers (NBA). Y on the clock until 8:15pm ET".

`DraftClockBackgroundService` (every 30s): ids where `status='drafting' and clockexpiresat <= now()` → per contest same locked tx, re-check expiry + currentpick, autopick (`isautopick=true`, actor null), broadcast. Manual pick that wins the lock first is accepted (decided). Single container today; lock makes multi-instance safe anyway.

Commish (`iscommissioner` or admin; all audited):
- `PUT order` (manual list or `{random:true}`; only in `setup`).
- `POST start`, `POST pause` (store remaining sec), `POST resume` (expires = now + remaining).
- `POST undo` — delete pick `currentpick−1`, step back, full fresh clock.
- Pick for member = same pick endpoint.
- `PUT members/{pooluserId}/owner` replace member.
- `PUT settings` (rounds/clock/quiet/minpicks/table) only in `setup` (clock changes allowed while paused).

SignalR `Hub/DraftHub.cs` at `/draft-hub`: client calls `JoinContest(poolId)` → `Groups.AddToGroupAsync`. Events (payload = full `DraftStateDTO`, small): `DraftStateChanged`, `StandingsChanged {poolId}`. No hub auth v1 (matches auction; data not sensitive). Client refetches `GET draft-state` on reconnect.

## 5. Scoring engine
```csharp
interface IPlacementStrategy { string Method; IReadOnlyList<Placement> Compute(SeasonInputs in); }
// Placement { CompetitorId, PlaceFrom, PlaceTo, DecidedOn }
```
- `BracketPlacementStrategy`: champion → 1..1; each elimination → its round's placefrom..placeto. Generic per `seasonround` rows, no sport code checks.
- `AggregateEventsPlacementStrategy` (golf):
  1. Per event: group by `finishpos`; k tied at p share the clamped range average of the sub-point table (exact `decimal`). MC/WD/DNP/null = 0.
  2. Season total per golfer; sort desc; tiebreak by sorted finish vectors (best finish asc, then 2nd-best…; missing = ∞).
  3. Still-tied groups occupy place ranges. Only ranges starting ≤ table size kept.
  - Always recomputed from raw finishes (never summing rounded stored values) → no 3.6667×3 drift.
- `PlacementPoints(table, from, to)` = avg of `table[from..min(to, N)]` (clamped; see §1 key idea). One helper used for both placement points and golf sub-points.
- `ContestStandingsCalculator`: per member sum points of picks with placements (undrafted placements simply unmatched → points lost, no move-up). Tiebreaks:
  1. Count vector by place-band start (1, 2, 3, 5 …) lexicographic desc.
  2. Points by draft round 1..R lexicographic desc.
  3. TBD by owner (open q 1). Pluggable step; default no-op. `decidedon` is stored so a "most recent" rule is possible.
  4. `pooluser.manualtiebreak`; else shared rank.
- **Per-contest "move up" (later):** flag `draftcontest.placementmode='global'|'drafted-only'`; calculator re-ranks only drafted competitors. Code cost small (on-read calc). Real cost is data: needs *every* elimination round entered (e.g. NFL wild-card losers) and full golf finish lists, plus whole-bracket ordering rules within a round. Feasible, ~1–2 days + heavier entry.

## 6. Frontend (react-fa-auction)
Follow existing: plain thunks + reducer (`UPDATE_*` replace pattern, `ConfidenceReducer.ts`), axios via `services/axiosInstance.ts`, terminal theme + MUI `sx`, `nonAuction/terminal` primitives.

New files:
- `services/MultiSportDraftApiSvc.ts`; `redux/reducers/MultiSportDraftReducer.ts` (add to `RootReducer.ts`); `redux/actions/MultiSportDraftActions.ts`; `models/MultiSportDraftDTOs.ts`.
- `signalR/draftSignalR.ts`: separate connection to `/draft-hub` (don't extend `signalRContex.ts`'s hard-coded auction events). Start in contest pages, `invoke('JoinContest')` on start + `onreconnected`, then refetch state. Fixes noted auction bugs (set connected after `start()` resolves).
- Extract countdown from `components/lot/timer.tsx` into `components/shared/CountdownClock.tsx` (endTime → display, red <1h for draft); auction `Timer` wraps it.

Routes (`App.tsx`, `PrivateRoute`):
- `/msd` — my pools list (UI says "pool"). `/msd/join/:code` — join screen (works for brand-new non-MFL users).
- `/msd/:poolId` — pool home, tabs: **Standings | Draft | My Picks | Timeline | Golf | Rules**.
- `/msd/:poolId/draft` — full-screen draft room.

Components (`components/games/MultiSportDraft/`):
- **DraftRoom** — `AuctionHome` grid skeleton (`240px | 1fr | 420px`): left = on-the-clock card + `CountdownClock` + "Your needs" chips; center = **AvailableList** (filter by sport, search, rank, legal/illegal greyed with reason tooltip, confirm dialog); right = **DraftBoard** (toggle by-member grid rounds×members / by-sport columns). **RequirementsStrip**: unfilled required leagues per member. Pick moment = reuse `SoldMoment` pattern. **CommishPanel** drawer (start/pause/resume/undo/pick-for/order/replace) when commish or premium.
- **StandingsTable** — like `OverUnders/StandingsRow` grid; row expands to that member's picks with status (alive/out/placed + points).
- **MyPicksBySport** — one card per sports league: picks, status, points.
- **SeasonTimeline** — rows per sports season: upcoming/live/final chip, date bar, drafted-alive counts.
- **GolfLeaderboard** — majors as columns (finish + sub-pts), total, provisional place, owner tag.
- Entry: GamesHome tile in `THA_GAMES` enabled when `owner.pools.some(p => p.type === 'all-sport-draft')`; `menuBar.tsx` Games section + `MobileDrawer` link.
- Admin (`components/confidence/admin/AdminHome.tsx`, premium-gated, new sections): **MsdContestAdmin** (create contest, settings, members, commish flag, join link), **MsdCatalogAdmin** (seasons, pools, rounds, default ranks, majors), **MsdResultsAdmin** (pick season → team list with elimination-round dropdown + date; golf event → finish grid with ties). Optimized for phone entry.

Mobile (<720 / MUI `md`): draft room becomes bottom tabs **Clock | Available | Board | Mine** (pattern from auction's drawers/full-screen dialog); clock + "on the clock" banner sticky under 52px menu bar; board horizontal scroll with sticky member column, default to by-sport view; standings collapse to rank/name/points + expand. Check 390/768/1280.

Demo mode: out of v1 (`isBlockedInDemo` already blocks writes if added later).

## 7. Testing
Backend `FreeAgencyAuctionAPI.Tests/Services/MultiSportDraft/` (xUnit + Moq; pure classes need no DB):
- **PickValidator:** WNBA-size league blocking flex (15 teams, 15 members → 0 flex), last round must fill last need, two needs with one pick left rejected, flex unlimited when no pressure, minpicks=2 league, already taken, not in pool.
- **SnakeOrder:** odd/even rounds, 1 member, last pick.
- **PickClock:** no quiet hours, start inside quiet window, spans multiple nights, DST change.
- **Autopicker:** respects tight own-requirement, skips illegal flex, null ranks last.
- **Golf:** 3-way tie for 2nd = 11/3 each; tie straddling 16th (clamped → 1 each); MC = 0; season tie broken by best finish, then 2nd-best; unbreakable tie splits placement points; 2 tied at 8th → 20 each (clamp).
- **Feed parsers:** saved 2025 JSON fixtures per provider → expected eliminations/finishes; `feedmatch` regex per round; admin-sourced rows never overwritten; unknown team id → warning, no write.
- **Bracket:** champion/runner-up/semis/QF ranges; correction (re-upsert) changes placement.
- **Standings:** undrafted champion → nobody scores, 2nd stays 50; tiebreak chain 1→4.
- **Simulated season fixture:** 12 members, 10 leagues, 14 rounds, autopicker drafts entire board for 500 random seeds → every member meets requirements, no illegal pick, no deadlock; then fixture results for all 10 seasons (incl. golf ties) → expected standings snapshot.
- Controller tests (InMemory, `WithSub` pattern from `OverUnderControllerTests.cs`): auth, commish gating, stale `overallPick` → 409. Note: InMemory ignores locks/unique indexes → race safety verified manually on a Neon branch (two parallel pick POSTs, pick vs clock).
Frontend: jest pure-logic tests (snake slot helper, points formatting), Playwright MCP visual pass at 390/768/1280.

## 8. Phasing
- **MVP-1, draft (by ~Feb 7 2027):** SQL + seed (10 sports, 2027 template, seasons, team pools; golfer pool), `draftcontest` create/join/settings, draft engine + clock worker + autopick by `defaultrank` (seeded via SQL), commish tools, DraftHub, GroupMe, draft room + contest home (standings shows 0s), admin contest screen.
- **MVP-2, results (by ~Apr 5 2027 — Masters ~Apr 8, NBA/NHL/UCL QF April; CBB Elite 8 is late March, so enter it manually if the feed slips):** results admin (3a), placement strategies, standings, timeline, golf leaderboard, my-picks-by-sport, **ESPN feed + `ResultsFeedBackgroundService`** (3b). Seed `externalids.espn` for all teams in MVP-1 so the feed only needs parsing.
- **Phase 3:** NHL/MLB official fallback providers, rollover flow, admin UI for default ranks, member pick queue / auto-draft toggle, move-up option, demo mode, side props, more sports (tennis/NASCAR/WCBB = catalog rows + strategy if new method).

## 9. Risks
- **Timeline:** ~8 weeks to MVP-1 alongside other offseason work (holdouts, tags, auction). Results can trail.
- **Naming:** UI calls a friend group a **pool** (decided). Code/schema still say "contest" (`draftcontest`); keep UI copy consistent and avoid "league" for groups. The eligible competitors per season are called the "field" in UI, so "pool" isn't overloaded.
- **Unofficial feeds:** ESPN can change shape or block (403 reports, date-range params broke in Sep 2026 per community; single-date queries work). Mitigations: single-day queries, `site.web` fallback, parser fixtures, feed warnings, manual override always available.
- **Draft length:** 12h clock, no pause, 168 picks → weeks; info changes mid-draft (NBA trade deadline, CBB). Shorter clock or queue mitigates.
- **No cron slots:** CF worker at 5/5 triggers → in-process clock worker is the only timer option; VM restart = clock resumes on next tick (state in DB, safe).
- **Single admin for results:** feeds cover most of the ~200 result rows a year. Manual entry is the fallback; audit logging plus idempotent upserts make fixes safe.
- **`ux_pooluser_pool_owner`** may fail if over/under has dup rows — check first.
- **Golf field size:** golfers not in the season's field can't be drafted; field must be set before draft.
- **SignalR unauthenticated** groups — fine for non-sensitive data; revisit if contests get private chat.
- **Npgsql legacy timestamp mode** (`Program.cs`) — keep all clock values UTC `DateTime`.
