-- Run ONCE at the start of each confidence season (before Wild Card picks open).
-- owner.confidencepaid is a single global flag (not per year), so last season's
-- payments carry over until this runs. NOT safe to re-run mid-season.
-- Replaced by pooluser.ispaid once confidence moves onto the pool table (docs/multi-pool-design.md).
update owner set confidencepaid = false where confidencepaid;
