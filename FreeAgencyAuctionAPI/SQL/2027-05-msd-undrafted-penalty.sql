-- All-Sport Draft: per-pool "undrafted penalty" scoring rule. Re-runnable. Run on Neon BEFORE deploying the API.
-- On: a drafted team that finishes a full round behind an undrafted team (same sport) scores half.
alter table draftcontest add column if not exists undraftedpenalty boolean not null default false;

-- check
select poolid, undraftedpenalty from draftcontest order by poolid;
