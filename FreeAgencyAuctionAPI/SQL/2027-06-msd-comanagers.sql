-- All-Sport Draft: co-managed entries (co-owned team). Re-runnable. Run on Neon BEFORE deploying the API.
-- Extra owners who run a pooluser entry alongside its owner (pick, queue, autodraft; not commissioner rights).
alter table pooluser add column if not exists comanagerids int[] not null default '{}';

-- check
select count(*) as poolusers, count(*) filter (where cardinality(comanagerids) > 0) as with_comanagers from pooluser;
