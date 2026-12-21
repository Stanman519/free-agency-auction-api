-- All-Sport Draft: hand-entered title odds (source 'admin' = Refresh odds won't overwrite). Safe to re-run.
-- MLS 2027: GiveMeSport "supercomputer" MLS Cup chances (Dec 20 2026), % converted to American odds (rounded to 10).
-- UCL 2026-27: sportsbook winner odds pasted Dec 2026. Slovan Bratislava had no price → left blank.

update seasoncompetitor sc set titleodds = v.odds, oddssource = 'admin', oddsupdatedat = now()
from (values
  ('Sporting Kansas City', 24900),
  ('CF Montréal', 19900),
  ('D.C. United', 16570),
  ('Austin FC', 14190),
  ('Toronto FC', 12400),
  ('Atlanta United FC', 9900),
  ('San Diego FC', 8230),
  ('Red Bull New York', 8230),
  ('New York City FC', 6570),
  ('Colorado Rapids', 6570),
  ('Minnesota United FC', 5460),
  ('LA Galaxy', 4900),
  ('Real Salt Lake', 4900),
  ('Orlando City SC', 3900),
  ('Portland Timbers', 3900),
  ('FC Cincinnati', 3470),
  ('Seattle Sounders FC', 3230),
  ('Columbus Crew', 3230),
  ('LAFC', 2760),
  ('Houston Dynamo FC', 2760),
  ('Philadelphia Union', 2400),
  ('St. Louis CITY SC', 2400),
  ('San Jose Earthquakes', 2120),
  ('Charlotte FC', 2120),
  ('Chicago Fire FC', 1900),
  ('FC Dallas', 1720),
  ('New England Revolution', 1440),
  ('Inter Miami CF', 1150),
  ('Vancouver Whitecaps', 1010),
  ('Nashville SC', 670)
) v(name, odds), competitor c, sportleague l, contestyeartemplate t
where l.code = 'MLS' and c.sportleagueid = l.id and c.name = v.name
  and t.year = 2027 and t.sportleagueid = l.id and sc.seasonid = t.seasonid and sc.competitorid = c.id;

update seasoncompetitor sc set titleodds = v.odds, oddssource = 'admin', oddsupdatedat = now()
from (values
  ('Barcelona', 310),
  ('Real Madrid', 420),
  ('Paris Saint-Germain', 420),
  ('Arsenal', 550),
  ('Bayern Munich', 850),
  ('Manchester City', 1300),
  ('Liverpool', 1400),
  ('Atlético Madrid', 4000),
  ('Internazionale', 4000),
  ('Como', 5000),
  ('Aston Villa', 6000),
  ('Borussia Dortmund', 6000),
  ('Manchester United', 6000),
  ('AS Roma', 8000),
  ('Real Betis', 8000),
  ('Sporting CP', 10000),
  ('Napoli', 10000),
  ('FC Porto', 10000),
  ('RB Leipzig', 12500),
  ('Villarreal', 12500),
  ('Galatasaray', 15000),
  ('VfB Stuttgart', 15000),
  ('Club Brugge', 17500),
  ('Fenerbahce', 20000),
  ('Bodo/Glimt', 22500),
  ('PSV Eindhoven', 22500),
  ('Lens', 50000),
  ('Feyenoord Rotterdam', 50000),
  ('Viking FK', 50000),
  ('Shakhtar Donetsk', 50000),
  ('Lille', 50000),
  ('LASK Linz', 50000),
  ('AEK Athens', 50000),
  ('Slavia Prague', 50000),
  ('Sabah FK', 50000)
) v(name, odds), competitor c, sportleague l, contestyeartemplate t
where l.code = 'UCL' and c.sportleagueid = l.id and c.name = v.name
  and t.year = 2027 and t.sportleagueid = l.id and sc.seasonid = t.seasonid and sc.competitorid = c.id;

-- check: expect MLS 30 priced, UCL 35 priced
select l.code, count(sc.titleodds) priced, count(*) field
from contestyeartemplate t join sportleague l on l.id = t.sportleagueid join seasoncompetitor sc on sc.seasonid = t.seasonid
where t.year = 2027 and l.code in ('MLS', 'UCL') group by l.code;
