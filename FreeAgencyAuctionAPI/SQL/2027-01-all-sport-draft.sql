-- All-Sport Draft (pool.type = 'all-sport-draft'). Design: docs/all-sport-draft-plan.md
-- Run on Neon (try a branch first) BEFORE deploying the matching API build. Safe to re-run.
-- Then run 2027-01-all-sport-draft-seed.sql for the catalog.

-- ───────── Catalog (global, shared by all pools) ─────────
create table if not exists sportleague (
  id serial primary key,
  code text not null,
  name text not null,
  competitortype text not null check (competitortype in ('team','individual')),
  scoringmethod text not null check (scoringmethod in ('bracket','aggregate-events')),
  sortorder int not null default 0,
  logo text,
  isactive boolean not null default true,
  feedprovider text,
  feedpath text,
  constraint ux_sportleague_code unique (code)
);

create table if not exists competitor (
  id serial primary key,
  sportleagueid int not null references sportleague(id),
  name text not null,
  abbrev text,
  logo text,
  color text,
  externalids jsonb not null default '{}',
  isactive boolean not null default true,
  constraint ux_competitor_league_name unique (sportleagueid, name)
);

create table if not exists scoringtable (
  id serial primary key,
  name text not null,
  kind text not null check (kind in ('placement','subpoints')),
  constraint ux_scoringtable_name unique (name)
);

create table if not exists scoringtableplace (
  scoringtableid int not null references scoringtable(id) on delete cascade,
  place int not null check (place >= 1),
  points numeric(9,4) not null,
  primary key (scoringtableid, place)
);

create table if not exists sportseason (
  id serial primary key,
  sportleagueid int not null references sportleague(id),
  label text not null,
  startson date,
  endson date,
  status text not null default 'upcoming' check (status in ('upcoming','live','final')),
  subpointtableid int references scoringtable(id),
  constraint ux_sportseason unique (sportleagueid, label)
);

create table if not exists seasoncompetitor (
  seasonid int not null references sportseason(id) on delete cascade,
  competitorid int not null references competitor(id),
  displayname text,
  logo text,
  defaultrank int,
  primary key (seasonid, competitorid)
);

create table if not exists seasonround (
  id serial primary key,
  seasonid int not null references sportseason(id) on delete cascade,
  code text not null,
  name text not null,
  roundorder int not null,
  placefrom int not null,
  placeto int not null,
  feedmatch text,
  constraint ux_seasonround unique (seasonid, roundorder),
  constraint ck_seasonround_places check (placefrom >= 2 and placeto >= placefrom)
);

create table if not exists seasonelimination (
  seasonid int not null references sportseason(id) on delete cascade,
  competitorid int not null references competitor(id),
  roundid int references seasonround(id) on delete cascade,
  ischampion boolean not null default false,
  decidedon date not null,
  source text not null default 'admin',
  primary key (seasonid, competitorid),
  constraint ck_elim check ((roundid is null) = ischampion)
);
create unique index if not exists ux_seasonelimination_champion on seasonelimination(seasonid) where ischampion;

create table if not exists seasonevent (
  id serial primary key,
  seasonid int not null references sportseason(id) on delete cascade,
  name text not null,
  eventorder int not null,
  startson date,
  endson date,
  status text not null default 'upcoming' check (status in ('upcoming','live','final')),
  externalid text,
  constraint ux_seasonevent unique (seasonid, name)
);

create table if not exists eventresult (
  eventid int not null references seasonevent(id) on delete cascade,
  competitorid int not null references competitor(id),
  finishpos int check (finishpos is null or finishpos >= 1),
  source text not null default 'admin',
  primary key (eventid, competitorid)
);

-- DERIVED: written only by the recompute step. Points are applied per pool at read time.
create table if not exists seasonplacement (
  seasonid int not null references sportseason(id) on delete cascade,
  competitorid int not null references competitor(id),
  placefrom int not null,
  placeto int not null,
  decidedon date not null,
  computedat timestamptz not null default now(),
  primary key (seasonid, competitorid)
);

create table if not exists contestyeartemplate (
  year int not null,
  sportleagueid int not null references sportleague(id),
  seasonid int not null references sportseason(id),
  minpicks int not null default 1 check (minpicks >= 0),
  primary key (year, sportleagueid)
);

-- ───────── Pools (one per friend group per year) ─────────
create table if not exists draftcontest (
  poolid int primary key references pool(id) on delete cascade,
  rounds int not null default 14 check (rounds >= 1),
  pickclockminutes int not null default 720 check (pickclockminutes >= 1),
  quietstart time,
  quietend time,
  timezone text not null default 'America/New_York',
  placementtableid int not null references scoringtable(id),
  status text not null default 'setup' check (status in ('setup','drafting','paused','drafted','final')),
  currentpick int not null default 1,
  clockstartedat timestamptz,
  clockexpiresat timestamptz,
  pausedremainingsec int,
  joincode text not null,
  groupmebotid text,
  previouspoolid int references pool(id),
  constraint ux_draftcontest_joincode unique (joincode)
);
create index if not exists ix_draftcontest_clock on draftcontest(clockexpiresat) where status = 'drafting';

create table if not exists draftcontestseason (
  poolid int not null references draftcontest(poolid) on delete cascade,
  sportleagueid int not null references sportleague(id),
  seasonid int not null references sportseason(id),
  minpicks int not null default 1 check (minpicks >= 0),
  primary key (poolid, sportleagueid)
);
create index if not exists ix_draftcontestseason_season on draftcontestseason(seasonid);

alter table pooluser add column if not exists draftslot int;
alter table pooluser add column if not exists iscommissioner boolean not null default false;
alter table pooluser add column if not exists manualtiebreak int;

-- Check first: select poolid, ownerid, count(*) from pooluser group by 1,2 having count(*) > 1;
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
  madebyownerid int references owner(ownerid),
  pickedat timestamptz not null default now(),
  constraint ux_draftpick_slot unique (poolid, overallpick),
  constraint ux_draftpick_competitor unique (poolid, competitorid)
);
create index if not exists ix_draftpick_season_comp on draftpick(seasonid, competitorid);
create index if not exists ix_draftpick_pooluser on draftpick(pooluserid);

create table if not exists gameauditlog (
  id serial primary key,
  poolid int,
  seasonid int,
  actorownerid int,
  action text not null,
  payload jsonb not null default '{}',
  createdat timestamptz not null default now()
);
create index if not exists ix_gameauditlog_pool on gameauditlog(poolid, createdat);
create index if not exists ix_gameauditlog_season on gameauditlog(seasonid, createdat);

-- ───────── Competitor metadata (branding, odds) ─────────
-- competitor = stable identity/branding; seasoncompetitor = things that change per season (odds, conference).
-- name stays the full display name ("Kansas City Chiefs", "Alabama Crimson Tide", "Scottie Scheffler").
alter table competitor add column if not exists shortname text;   -- board cells: "Chiefs", "Alabama", "Scheffler"
alter table competitor add column if not exists location text;    -- city or school: "Kansas City", "Alabama"
alter table competitor add column if not exists nickname text;    -- mascot: "Chiefs", "Crimson Tide"
alter table competitor add column if not exists altcolor text;    -- secondary hex; color = primary
alter table competitor add column if not exists logodark text;    -- logo variant for dark backgrounds
alter table competitor add column if not exists country text;     -- golfers, UCL clubs (ISO code)
alter table competitor add column if not exists metadata jsonb not null default '{}';  -- anything else, no migration needed

alter table seasoncompetitor add column if not exists conference text;   -- per season: realignment
alter table seasoncompetitor add column if not exists division text;
alter table seasoncompetitor add column if not exists titleodds int;     -- American odds to win it all (+450, -120); golf = per-major win odds
alter table seasoncompetitor add column if not exists oddssource text;   -- 'admin', 'the-odds-api', ...
alter table seasoncompetitor add column if not exists oddsupdatedat timestamptz;
alter table seasoncompetitor add column if not exists metadata jsonb not null default '{}';
