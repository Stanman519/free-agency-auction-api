-- All-Sport Draft: add 15th WNBA team (Houston Comets, ESPN id 4) to catalog + 2027 field. Seed already ran on Neon; this is the delta. Safe to re-run.
insert into competitor (sportleagueid, name, abbrev, logo, color, externalids)
select l.id, 'Houston Comets', 'HOU', 'https://a.espncdn.com/i/teamlogos/wnba/500/hou.png', 'ce0e2d', '{"espn": "4"}'::jsonb
from sportleague l where l.code = 'WNBA'
on conflict (sportleagueid, name) do nothing;

insert into seasoncompetitor (seasonid, competitorid)
select s.id, c.id from sportseason s
join sportleague l on l.id = s.sportleagueid and l.code = 'WNBA' and s.label = '2027'
join competitor c on c.sportleagueid = l.id and c.name = 'Houston Comets'
on conflict do nothing;
