-- All-Sport Draft catalog fixes (Dec 2026). Seed already ran on Neon; this is the delta. Safe to re-run.
-- 1. WNBA 15th team: Houston Comets (ESPN id 4).
-- 2. CFB: 16 FBS teams the first seed missed (ESPN FBS group 80 has 138 real teams; seed had 122).

insert into competitor (sportleagueid, name, abbrev, logo, color, externalids)
select l.id, v.name, v.abbrev, v.logo, v.color, v.ext::jsonb from sportleague l, (values
  ('Houston Comets', 'HOU', 'https://a.espncdn.com/i/teamlogos/wnba/500/hou.png', 'ce0e2d', '{"espn": "4"}')
) v(name, abbrev, logo, color, ext) where l.code = 'WNBA'
on conflict (sportleagueid, name) do nothing;

insert into competitor (sportleagueid, name, abbrev, logo, color, externalids)
select l.id, v.name, v.abbrev, v.logo, v.color, v.ext::jsonb from sportleague l, (values
  ('Purdue Boilermakers', 'PUR', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2509.png', 'ceb888', '{"espn": "2509"}'),
  ('Sam Houston Bearkats', 'SHSU', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2534.png', 'f56423', '{"espn": "2534"}'),
  ('SMU Mustangs', 'SMU', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2567.png', 'a80000', '{"espn": "2567"}'),
  ('Southern Miss Golden Eagles', 'USM', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2572.png', 'ffc72c', '{"espn": "2572"}'),
  ('South Carolina Gamecocks', 'SC', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2579.png', '73000a', '{"espn": "2579"}'),
  ('Missouri State Bears', 'MOST', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2623.png', '5e0009', '{"espn": "2623"}'),
  ('TCU Horned Frogs', 'TCU', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2628.png', '4d1979', '{"espn": "2628"}'),
  ('Tennessee Volunteers', 'TENN', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2633.png', 'ff8200', '{"espn": "2633"}'),
  ('UTSA Roadrunners', 'UTSA', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2636.png', '0c2340', '{"espn": "2636"}'),
  ('UTEP Miners', 'UTEP', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2638.png', 'ff8200', '{"espn": "2638"}'),
  ('Texas Tech Red Raiders', 'TTU', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2641.png', 'da291c', '{"espn": "2641"}'),
  ('Toledo Rockets', 'TOL', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2649.png', '0b2240', '{"espn": "2649"}'),
  ('Troy Trojans', 'TROY', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2653.png', '862633', '{"espn": "2653"}'),
  ('Tulane Green Wave', 'TULN', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2655.png', '006747', '{"espn": "2655"}'),
  ('Western Michigan Broncos', 'WMU', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2711.png', '532e1f', '{"espn": "2711"}'),
  ('Wyoming Cowboys', 'WYO', 'https://a.espncdn.com/i/teamlogos/ncaa/500/2751.png', '492f24', '{"espn": "2751"}')
) v(name, abbrev, logo, color, ext) where l.code = 'CFB'
on conflict (sportleagueid, name) do nothing;

-- add every active WNBA/CFB competitor to its 2027 field (no-op for ones already there)
insert into seasoncompetitor (seasonid, competitorid)
select s.id, c.id from sportseason s
join sportleague l on l.id = s.sportleagueid and s.label = '2027' and l.code in ('WNBA', 'CFB')
join competitor c on c.sportleagueid = l.id and c.isactive
on conflict do nothing;

-- check: expect WNBA 15, CFB 138
select l.code, count(*) from seasoncompetitor sc join sportseason s on s.id = sc.seasonid join sportleague l on l.id = s.sportleagueid
where s.label = '2027' and l.code in ('WNBA', 'CFB') group by l.code;
