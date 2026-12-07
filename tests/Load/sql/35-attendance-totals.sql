-- S1.52b (CR-130 a, R-524): the monthly totals of the copied day results. The copies above run with triggers off, so the trigger
-- hrm.tg_attendance_month_totals did not see them; this is the fill of the S1.52b migration (rules.yaml slice S1.52b), for the employments and months
-- that have no totals yet (the templates' days were written by the engine with the trigger on).
insert into hrm.attendance_month_totals (
        id, company_id, employment_id, month, last_day, days, scheduled_days,
        present_days, absent_days, late_days, half_days, leave_days, holiday_days, weekly_off_days, duty_days, incomplete_days,
        worked_minutes, late_minutes, early_minutes, overtime_minutes,
        created_at, created_by, updated_at, updated_by, row_version)
select md5('{{seed}}:mt:' || g.employment_id || ':' || g.month)::uuid,
       g.company_id, g.employment_id, g.month, g.last_day, g.days, g.scheduled_days,
       g.present_days, g.absent_days, g.late_days, g.half_days, g.leave_days, g.holiday_days, g.weekly_off_days, g.duty_days, g.incomplete_days,
       g.worked_minutes, g.late_minutes, g.early_minutes, g.overtime_minutes,
       g.stamp, g.actor, g.stamp, g.actor, 1
from (
  select d.company_id, d.employment_id, date_trunc('month', d.work_date)::date as month, max(d.work_date) as last_day, count(*)::int as days,
         (count(*) filter (where d.day_type = 'working'))::int as scheduled_days,
         (count(*) filter (where d.result = 'present'))::int as present_days,
         (count(*) filter (where d.result = 'absent'))::int as absent_days,
         (count(*) filter (where d.result = 'late'))::int as late_days,
         (count(*) filter (where d.result = 'half_day'))::int as half_days,
         (count(*) filter (where d.result = 'on_leave'))::int as leave_days,
         (count(*) filter (where d.result = 'holiday'))::int as holiday_days,
         (count(*) filter (where d.result = 'weekly_off'))::int as weekly_off_days,
         (count(*) filter (where d.result = 'on_duty'))::int as duty_days,
         (count(*) filter (where d.result = 'incomplete'))::int as incomplete_days,
         coalesce(sum(d.worked_minutes), 0)::bigint as worked_minutes, coalesce(sum(d.late_minutes), 0)::bigint as late_minutes,
         coalesce(sum(d.early_minutes), 0)::bigint as early_minutes, coalesce(sum(d.overtime_minutes), 0)::bigint as overtime_minutes,
         max(d.updated_at) as stamp, max(d.updated_by::text)::uuid as actor
  from hrm.attendance_days d
  where d.superseded_at is null
    and not exists (select 1 from hrm.attendance_month_totals x where x.employment_id = d.employment_id and x.month = date_trunc('month', d.work_date)::date)
  group by d.company_id, d.employment_id, date_trunc('month', d.work_date)::date
) g;
