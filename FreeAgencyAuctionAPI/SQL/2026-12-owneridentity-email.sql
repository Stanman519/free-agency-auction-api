-- Email + provider per Auth0 login, filled server-side from Auth0 /userinfo on next login.
-- Used to DETECT likely duplicate profiles and prompt a user-proved link (never auto-merge).
-- Run on Neon BEFORE deploying the matching API build. Safe to re-run.
alter table owneridentity add column if not exists email text;
alter table owneridentity add column if not exists provider text;
update owneridentity set provider = split_part(authid, '|', 1) where provider is null;
create index if not exists ix_owneridentity_email on owneridentity (lower(email));
