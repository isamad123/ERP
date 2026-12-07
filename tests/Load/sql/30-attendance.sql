-- S1.52 load generator, step 3: attendance. Roster lines are copies of the template's published lines (same shift, same weekly off); punches follow each copy's
-- roster: in at the shift start give or take a few minutes (some late), out after the shift end, one working day in 23 without punches (absent). The sample
-- unit's employees punch the whole payroll month (the engine works it out in the scenario); everyone punches the days of the nightly run.
insert into hrm.roster_lines
select r.*
from load_people p
join hrm.roster_lines t on t.employment_id = p.template_id,
lateral jsonb_populate_record(null::hrm.roster_lines, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:r:' || p.g || ':' || t.work_date)::uuid, 'employment_id', p.employment_id)) r;

insert into hrm.attendance_events
select x.*
from load_people p
join hrm.roster_lines l on l.employment_id = p.employment_id and l.day_type = 'working'
    and l.work_date between (case when p.g <= {{sample}} then date '{{p_start}}' else date '{{nightly_from}}' end) and date '{{nightly_to}}'
join hrm.shifts sh on sh.id = l.shift_id
cross join lateral (select pg_temp.h('{{seed}}:t:' || p.g || ':' || l.work_date) as k) k
cross join lateral (values
    ('in', l.work_date + sh.start_time + ((k.k % 25) - 5) * interval '1 minute'),
    ('out', l.work_date + (case when sh.crosses_midnight then 1 else 0 end) + sh.end_time + (k.k % 31) * interval '1 minute')) v(direction, local_at)
cross join lateral (select e from hrm.attendance_events e where e.employment_id = p.template_id order by e.id limit 1) t,
lateral jsonb_populate_record(null::hrm.attendance_events, to_jsonb(t.e) || jsonb_build_object(
    'id', md5('{{seed}}:t:' || p.g || ':' || l.work_date || ':' || v.direction)::uuid, 'employment_id', p.employment_id,
    'event_date', v.local_at::date, 'event_at', (v.local_at at time zone 'Asia/Karachi'), 'direction', v.direction,
    'received_at', (v.local_at at time zone 'Asia/Karachi'), 'created_at', (v.local_at at time zone 'Asia/Karachi'),
    'idempotency_key', 'load:' || p.g || ':' || l.work_date || ':' || v.direction, 'supersedes_event_id', null, 'device_id', null)) x
where k.k % 23 <> 0;

-- Attendance periods of the history months (the lock unit): copies of the template run's period, locked by that month's history run; the payroll month's
-- period stays as the application left it.
insert into hrm.attendance_periods
select r.*
from hrm.pay_periods pp
join hrm.attendance_periods t on t.id = '{{history_attendance_period}}'::uuid,
lateral jsonb_populate_record(null::hrm.attendance_periods, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:ap:' || to_char(pp.start_date, 'YYYYMM'))::uuid, 'pay_period_id', pp.id, 'period_start', pp.start_date, 'period_end', pp.end_date,
    'locked_by_run_id', md5('{{seed}}:run:' || to_char(pp.start_date, 'YYYYMM'))::uuid)) r
where pp.pay_group_id = '{{group}}'::uuid and pp.start_date >= date '{{hist_from}}' and pp.end_date < date '{{p_start}}'
  and not exists (select 1 from hrm.attendance_periods a where a.pay_period_id = pp.id);

-- Day results at rest: every day of the history months for every copy, and the payroll month for everyone outside the sample unit (the sample's month is
-- the engine's). Copies of a day the real engine wrote, with the result varied as a month of a real company varies.
insert into hrm.attendance_days
select x.*
from load_people p
cross join generate_series(date '{{hist_from}}', date '{{p_end}}', interval '1 day') d(day)
cross join lateral (select pg_temp.h('{{seed}}:y:' || p.g || ':' || d.day::date) as k) k
cross join lateral (select case when extract(dow from d.day) = 0 then 'weekly_off' when k.k % 23 = 0 then 'absent' when k.k % 29 = 0 then 'on_leave'
                                 when k.k % 11 = 0 then 'late' when k.k % 37 = 0 then 'half_day' else 'present' end as result) r
join hrm.attendance_periods ap on ap.pay_group_id = '{{group}}'::uuid and d.day::date between ap.period_start and ap.period_end
cross join (select a from hrm.attendance_days a where a.id = '{{day_template}}'::uuid) t,
lateral jsonb_populate_record(null::hrm.attendance_days, to_jsonb(t.a) || jsonb_build_object(
    'id', md5('{{seed}}:y:' || p.g || ':' || d.day::date)::uuid, 'employment_id', p.employment_id, 'work_date', d.day::date, 'period_id', ap.id,
    'day_type', case when r.result = 'weekly_off' then 'weekly_off' else 'working' end,
    'shift_id', case when r.result = 'weekly_off' then null else ('{{shifts}}'::uuid[])[1 + p.s] end,
    'result', r.result, 'late_minutes', case when r.result = 'late' then 5 + k.k % 40 else 0 end,
    'worked_minutes', case r.result when 'present' then 480 when 'late' then 450 when 'half_day' then 240 else 0 end,
    'first_in', null, 'last_out', null, 'superseded_at', null)) x
where not (p.g <= {{sample}} and d.day >= date '{{p_start}}');
