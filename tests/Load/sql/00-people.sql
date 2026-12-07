-- S1.52 load generator, step 0: who the copies are. Deterministic: every key and every varied value is a function of the seed and the copy's number g.
-- Placeholders (a name in double braces) are filled by LoadGenerator with values the generator itself made (keys, dates, numbers): never user input.
create or replace function pg_temp.h(t text) returns integer language sql immutable as $$ select (('x' || substr(md5(t), 1, 8))::bit(32)::bigint % 2147483647)::integer $$;

drop table if exists load_people;
create temp table load_people as
select g,
       g % 3 as s,
       case when g <= {{sample}} then 1 else 2 + (g % ({{unit_count}} - 1)) end as unit_idx,
       md5('{{seed}}:p:' || g)::uuid as person_id,
       md5('{{seed}}:e:' || g)::uuid as employment_id,
       md5('{{seed}}:c:' || g)::uuid as comp_id,
       'L' || lpad(g::text, 6, '0') as employee_no,
       ('{{templates}}'::uuid[])[1 + g % 3] as template_id,
       (40000 + (pg_temp.h('{{seed}}:b:' || g) % 120) * 500)::numeric(19, 4) as basic_amount
from generate_series(1, {{clones}}) g;
create unique index on load_people (g);
create unique index on load_people (employment_id);
analyze load_people;

-- Everyone a payroll history row is written for: the copies and the three template employees (numbers -1 to -3).
drop table if exists load_paid;
create temp table load_paid as
select g, employment_id, template_id from load_people
union all
select -(i), t, t from unnest('{{templates}}'::uuid[]) with ordinality as x(t, i);
analyze load_paid;
