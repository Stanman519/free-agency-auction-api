-- All-Sport Draft: per-member pick queue + autodraft. Run on Neon BEFORE deploying the API (pooluser is read by O/U too). Safe to re-run.
alter table pooluser add column if not exists draftqueue int[] not null default '{}';
alter table pooluser add column if not exists autodraft boolean not null default false;
