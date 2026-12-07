-- S1.52 load generator: the data hash. Every row the copies were given, by its deterministic key and the values the generator chose (dates as days from the
-- anchor, the payroll month's start; the same seed on the same day gives the same hash, another day moves the roster and punch windows); rows the API wrote for the templates (random keys, clock times) and
-- the rows the engine writes in the scenarios are left out; a row copied with a key made from a template row's random key is hashed by its employee and values. Large parts are hashed per employee first (a text value is limited to 1 GB). Needs load_people.
with parts as (
    select 'persons' as part, string_agg(concat_ws('|', p.id, p.person_no, p.gender, p.date_of_birth - date '{{anchor}}'), ';' order by p.id) as h
    from hrm.persons p join load_people e on e.person_id = p.id
    union all
    select 'employments', string_agg(concat_ws('|', x.id, x.person_id, x.employee_no, x.status), ';' order by x.id) from hrm.employments x join load_people e on e.employment_id = x.id
    union all
    select 'assignments', string_agg(concat_ws('|', a.employment_id, a.valid_from - date '{{anchor}}', array_position('{{units}}'::uuid[], a.org_unit_id), a.manager_employment_id is not null), ';' order by a.employment_id, a.valid_from)
    from hrm.employment_assignments a join load_people e on e.employment_id = a.employment_id
    union all
    select 'pay', string_agg(concat_ws('|', c.employment_id, l.amount), ';' order by c.employment_id, l.amount)
    from hrm.compensation_lines l join hrm.compensation_assignments c on c.id = l.assignment_id join load_people e on e.employment_id = c.employment_id
    union all
    select 'leave', string_agg(concat_ws('|', q.employment_id, q.kind, q.quantity), ';' order by q.employment_id, q.kind, q.quantity) from hrm.leave_ledger q join load_people e on e.employment_id = q.employment_id
    union all
    select 'loans', string_agg(concat_ws('|', o.id, o.loan_no, o.principal), ';' order by o.id) from hrm.loans o join load_people e on e.employment_id = o.employment_id
    union all
    select 'devices', string_agg(concat_ws('|', m.id, m.device_user_no), ';' order by m.id) from hrm.device_user_maps m join load_people e on e.employment_id = m.employment_id
    union all
    select 'roster', string_agg(h, ';' order by g) from (
        select e.g, md5(string_agg(concat_ws('|', r.id, r.work_date - date '{{anchor}}', r.day_type, array_position('{{shifts}}'::uuid[], r.shift_id)), ';' order by r.id)) as h
        from hrm.roster_lines r join load_people e on e.employment_id = r.employment_id group by e.g) x
    union all
    select 'punches', string_agg(h, ';' order by g) from (
        select e.g, md5(string_agg(concat_ws('|', v.id, extract(epoch from v.event_at - (date '{{anchor}}' at time zone 'Asia/Karachi')), v.direction), ';' order by v.id)) as h
        from hrm.attendance_events v join load_people e on e.employment_id = v.employment_id where v.idempotency_key like 'load:%' group by e.g) x
    union all
    select 'days', string_agg(h, ';' order by g) from (
        select e.g, md5(string_agg(concat_ws('|', d.id, d.work_date - date '{{anchor}}', d.result, d.late_minutes), ';' order by d.id)) as h
        from hrm.attendance_days d join load_people e on e.employment_id = d.employment_id where d.id = md5('{{seed}}:y:' || e.g || ':' || d.work_date)::uuid group by e.g) x
    union all
    select 'results', string_agg(h, ';' order by g) from (
        select e.g, md5(string_agg(concat_ws('|', r.id, r.net, r.gross, (select count(*) from hrm.pay_result_lines l where l.result_id = r.id)), ';' order by r.id)) as h
        from hrm.pay_results r join load_people e on e.employment_id = r.employment_id group by e.g) x
)
select md5(string_agg(part || '=' || md5(coalesce(h, '')), ',' order by part)) from parts;
