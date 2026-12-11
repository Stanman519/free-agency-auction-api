-- One pick per (owner, matchup) and one prop pick per (owner, prop).
-- Guards against double-submit races. Safe to re-run. Run on Neon before deploying.

-- Dedupe extrapick (keep lowest id). As of 2026-12-11: owner 69 / prop 1 had 2 rows.
delete from extrapick a using extrapick b
where a.ownerid = b.ownerid and a.propid = b.propid and a.id > b.id;

delete from pick a using pick b
where a.ownerid = b.ownerid and a.matchupid = b.matchupid and a.id > b.id;

create unique index if not exists ux_pick_owner_matchup on pick (ownerid, matchupid);
create unique index if not exists ux_extrapick_owner_prop on extrapick (ownerid, propid);
