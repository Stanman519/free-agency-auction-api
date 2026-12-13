# Multi-pool, multi-sport, and Omni fantasy: schema design

Status: design only. Build it after the 2027 NFL playoffs. Written 2026-12-11.

## Where things stand now

| Concept | Today | Problem |
|---|---|---|
| Confidence pool | `matchup`, `prop`, `pick`, `extrapick`, scoped by `year` (calendar year of the games; -1 = demo) | One pool per year. You can't run two pools at once, and there's no sport. |
| Confidence payment | `owner.confidencepaid` (one global bool) | Not per season, so it needs a manual SQL reset every year. |
| Confidence titles | `owner.confidence_titles` (JSON) | Nothing writes it. It's maintained by hand. |
| Over/under | `pool` (type, league, year, opendate, startdate) + `pooluser` (ispaid) + `overunderpick` | Already per-pool. This is the model to copy. |
| Teams | `nflteam` (has a `league` string column) | NFL-only by name, though the column already allows other sports. |
| Fantasy leagues | `league` (PK = MFL id) + `leagueowner` (owner↔league join) | Tied to MFL. The ids 13894/26548 are hardcoded in several places. |
| Users | `owner` + `owneridentity` (many Auth0 subs → one owner) | Good as is. Keep it. |

## Phase A: put confidence on `pool` (unlocks concurrent pools)

```sql
alter table pool add column sport text not null default 'NFL';
alter table pool add column entryfee numeric(8,2) not null default 0;
alter table pool add column settings jsonb not null default '{}';
-- e.g. {"pointsByWeek": {"1":[1..6],"2":[4..7],"3":[7,8],"4":[9]}, "propWeight": 0.1,
--       "payouts": [{"maxEntrants":10,"split":[1.0]}, ...]}

alter table matchup add column poolid int references pool(id);
alter table matchup add column kickoff_utc timestamptz;      -- enables auto-lock
alter table matchup add column external_game_id text;        -- ESPN/SportsData id, for auto results
alter table prop    add column poolid int references pool(id);
```

- **Type:** `pool.type = 'confidence'` (over/under already uses `'over-under-wins'`).
- **Backfill:** add one `pool` row for each past year (2025, 2026, plus a demo pool to replace year -1). Set `matchup.poolid` and `prop.poolid` from the year. Add `pooluser` rows from the distinct pick owners, with `ispaid` copied from `owner.confidencepaid` for the latest year only.
- **API:** routes become `/confidence/pools/{poolId}/...`. Keep the year-based routes for one season as aliases that resolve "the confidence pool for year X".
- **Payment:** use `pooluser.ispaid`, then drop `owner.confidencepaid`. The existing over/under paid endpoints already work this way.
- **Titles:** work them out from final pool results (rank 1 in each pool). `confidence_titles` becomes a cached field or gets dropped.
- **Points:** read from `pool.settings.pointsByWeek`, with `ConfidencePoints.Expected` as the fallback. The frontend reads the scale from the API instead of `Common.tsx`.
- **Auto-lock:** a cron job (fanpools-cron-worker) locks any matchup where `kickoff_utc <= now()`. This replaces the manual "LOCK ALL" button and allows locking game by game later.
- **Joining:** add `POST /pools/{id}/join`, which creates the `pooluser`. Today you enter just by submitting picks.

## Phase B: multi-sport

- Rename the concept from `nflteam` to `sportteam`. Keep the table name and add a view if renaming is too invasive. The `league` column becomes `sport` (NFL, NBA, NHL, MLB, CFB, CBB).
- Seed team rows for each sport, with logos and colours. The team-picker filters by `pool.sport`.
- Round names and the points scale live in `pool.settings`. Examples:
  - NBA playoffs: 8 / 4 / 2 / 1 series.
  - March Madness: 32 / 16 / 8 / 4 / 2 / 1 games, which means the scale must allow more than 9 points.
- Rename the DTOs `NflMatchup` / `NflTeam` to `Matchup` / `Team` on the frontend.

## Phase C: Omnifantasy (draft teams across sports, scored by postseason finish)

> **Superseded by [all-sport-draft-plan.md](all-sport-draft-plan.md)** (results are shared across contests, scoring tables are data, plus golf tie math and commissioner tools). The research notes below are kept for reference.

Researched 2026-12-11 from the [official rules](https://omni-fantasy.firebaseapp.com/Rules.html), the [2025 Substack rules](https://omnifantasyleague.substack.com/p/omnifantasy-2024-rules) and [Ben Gretch's setup guide](https://bengretch.substack.com/p/how-to-create-your-own-omnifantasy). It is **not** a player-roster fantasy game. It's a futures draft:

- **Draft:** a snake draft of *teams* (for golf and tennis, *individuals*) across about 13-16 events. Every drafter needs at least 1 pick per event. Extra "flex" rounds (typically 5) can go to any event. A pick is illegal if it leaves you more unfilled events than picks remaining, or if it blocks another drafter from filling their minimums (e.g. 12 WNBA teams with 10 drafters means only 2 WNBA flex picks in the whole draft).
- **Season:** Super Bowl to Super Bowl. The draft starts right after the Super Bowl and runs 3-4 weeks. Each event is tagged with the season it counts (NBA/NHL 2024-25, MLB 2025, NFL 2025-26, ...).
- **Pick timer:** 8 hours per pick, paused 12am-8am. You're notified when it's your turn. A missed pick can be made late, and the next drafter can pick meanwhile.
- **Scoring** is identical for every event, top 8 only: 1st 80, 2nd 50, 3rd-4th 30, 5th-8th 20. Points for an undrafted team are lost, and the next finisher does not move up.
- **Bracket events** score by round of elimination: champion, runner-up, semis, quarters. Example: both NFL conference-final losers get 30. NFL/NBA playoffs past the quarterfinal round score nothing.
- **Non-bracket events** turn a sub-score into a 1st-8th ranking, then use the same 80/50/30/20 table:
  - Golf: the majors (+ the Players), each scored 8/5/3/3/2x4/1x8.
  - Tennis: the four slams, scored 8/5/3/2/1 by round reached.
  - F1: the season driver standings.
  - NASCAR: the playoff elimination rounds.
  - LoL: the Worlds bracket.
  - Ties in a sub-score average the points of the places they cover.
- **Overall tiebreak** (Substack version): most 1st-place finishes, then most 2nds, and so on through 8th. Then points by draft round. Then points closest to the end of the league year.
- **No** trades, waivers or free agency. Picks are final.

### Schema (reuses `pool` / `pooluser` as the league and its entrants)

```sql
-- pool.type = 'omni'; pool.settings = {"flexRounds":5,"pickTimerHours":8,"quietHours":[0,8],
--   "pointsByPlace":[80,50,30,30,20,20,20,20]}

create table omnievent (                  -- one per sport-season in a league year
  id serial primary key,
  poolid int not null references pool(id) on delete cascade,
  code text not null,                     -- 'NFL','NBA','PGA','ATP','F1',...
  seasonlabel text not null,              -- '2026-27', '2027'
  kind text not null,                     -- bracket|golf|tennis|standings|nascar
  status text not null default 'open',    -- open|inprogress|final
  unique (poolid, code)
);

create table competitor (                 -- a team OR an individual (golfer, driver, player)
  id serial primary key,
  sport text not null,
  name text not null,
  teamid int references nflteam(id),      -- set for team sports (sportteam later)
  externalids jsonb not null default '{}',
  logo text
);

create table omnieventfield (             -- which competitors are draftable in an event
  eventid int not null references omnievent(id) on delete cascade,
  competitorid int not null references competitor(id),
  primary key (eventid, competitorid)
);

create table omnipick (
  id serial primary key,
  poolid int not null references pool(id) on delete cascade,
  pooluserid int not null references pooluser(id),
  eventid int not null references omnievent(id),
  competitorid int not null references competitor(id),
  overallpick int not null,               -- 1..N, snake order derived from pooluser draft slot
  pickedat timestamptz not null default now(),
  unique (poolid, eventid, competitorid), -- no duplicate picks
  unique (poolid, overallpick)
);

create table omniresult (                 -- final placement, entered by admin or a feed
  eventid int not null references omnievent(id) on delete cascade,
  competitorid int not null references competitor(id),
  place int not null,                     -- 1..8 (ties share a place)
  points numeric(6,2) not null,           -- after tie averaging
  primary key (eventid, competitorid)
);

create table omnisubresult (              -- golf/tennis per-tournament sub-scores, feeds omniresult
  eventid int not null references omnievent(id) on delete cascade,
  tournament text not null,               -- 'Masters 2027'
  competitorid int not null references competitor(id),
  finish int,                              -- position or round reached
  subpoints numeric(6,2) not null,
  primary key (eventid, tournament, competitorid)
);

alter table pooluser add column draftslot int;   -- 1..N, set when the draft order is drawn
```

- **Draft engine** (server-side, all in one transaction):
  - Work out whose turn it is from the snake order and the count of picks made.
  - Check that the competitor is in the event field and not already taken.
  - Enforce the feasibility rules.
  - Advance the clock.
- **Notifications:** SignalR is already in the auction API, so "on the clock" can be pushed live, plus GroupMe or email. The auction's timer code can likely be reused for the pick clock.
- **Standings** are computed: sum `omniresult.points` per pooluser through `omnipick`, then apply the tiebreak cascade. No stored totals.
- **Results entry:** start with an admin screen to enter final placements per event. There are only about 16 events a year, so it's manual. Automate the big four with ESPN later.
- **Open questions for the owner:**
  - Which events to include (UFL? WNBA with more than 12 drafters? golf, tennis, NASCAR, LoL?).
  - Number of flex rounds.
  - Timer and quiet hours.
  - Which tiebreak version to use.
  - Whether to have promotion/relegation tiers.
  - Whether to allow an autodraft.

## Hardcoded ids to remove first

These should read from the `league` table instead:

- Auction API:
  - `Services/Utils.cs:34-37` (GroupMe bot per league)
  - `Services/PlayerService.cs:74`
  - `appsettings.json` MFL key array
- Bot API: `Services/Utils.cs:34-115` (group↔league maps, start years, franchise/member maps). Move these to `league` columns.
- Frontend: `LEAGUES = [13894, 26548]` in `AuctionPauseAdmin.tsx`, `FranchiseTagAdmin.tsx`, `SalaryCapTrueUpAdmin.tsx`. Replace with the leagues returned by the API.
- `fanpools-cron-worker/src/index.js` league list: replace with an API call that lists active leagues.

## Order of work

1. Phase A (confidence → pool) right after the Super Bowl, while the stakes are low.
2. Remove the hardcoded league ids.
3. Phase C (Omnifantasy). The draft should start right after the Super Bowl (~Feb 2027), so the draft engine and admin results entry come first; results aren't needed until the NBA/NHL playoffs (Apr-Jun).
4. Phase B (multi-sport confidence) whenever it's wanted. March Madness is the cheapest place to start.
