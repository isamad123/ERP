-- S1.52 load generator, step 4: payroll results at rest. The template employees' month before the payroll month was calculated, approved and locked through
-- the real API ({{history_run}}); every copy gets that month's employee row, result and lines of its template, and every earlier month of the history gets a locked
-- run of its own with the same rows for every employee (templates included). Traces are not copied: no report reads them (their size per employee is measured
-- on the scenario's own run).
drop table if exists load_runs;
create temp table load_runs as
select pp.id as period_id, pp.start_date, pp.end_date, pp.tax_year,
       case when pp.id = (select pay_period_id from hrm.pay_runs where id = '{{history_run}}'::uuid) then '{{history_run}}'::uuid else md5('{{seed}}:run:' || to_char(pp.start_date, 'YYYYMM'))::uuid end as run_id,
       to_char(pp.start_date, 'YYYYMM') as month
from hrm.pay_periods pp
where pp.pay_group_id = '{{group}}'::uuid and pp.start_date >= date '{{hist_from}}' and pp.end_date < date '{{p_start}}';
analyze load_runs;

insert into hrm.pay_runs
select r.*
from load_runs lr
cross join (select t from hrm.pay_runs t where t.id = '{{history_run}}'::uuid) t,
lateral jsonb_populate_record(null::hrm.pay_runs, to_jsonb(t.t) || jsonb_build_object(
    'id', lr.run_id, 'run_no', 'LH-' || to_char(lr.start_date, 'YYYYMM'), 'pay_period_id', lr.period_id, 'workflow_instance_id', null, 'calc_job_run_id', null)) r
where lr.run_id <> '{{history_run}}'::uuid;

insert into hrm.pay_run_employees
select r.*
from load_runs lr
cross join load_paid p
join hrm.pay_run_employees t on t.pay_run_id = '{{history_run}}'::uuid and t.employment_id = p.template_id,
lateral jsonb_populate_record(null::hrm.pay_run_employees, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:re:' || lr.month || ':' || p.g)::uuid, 'pay_run_id', lr.run_id, 'employment_id', p.employment_id,
    'period_start', lr.start_date, 'period_end', lr.end_date)) r
where not (lr.run_id = '{{history_run}}'::uuid and p.g < 0);

insert into hrm.pay_results
select r.*
from load_runs lr
cross join load_paid p
join hrm.pay_results t on t.pay_run_id = '{{history_run}}'::uuid and t.employment_id = p.template_id,
lateral jsonb_populate_record(null::hrm.pay_results, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:rs:' || lr.month || ':' || p.g)::uuid, 'pay_run_id', lr.run_id, 'employment_id', p.employment_id,
    'pay_period_id', lr.period_id, 'tax_year', lr.tax_year, 'corrects_result_id', null)) r
where not (lr.run_id = '{{history_run}}'::uuid and p.g < 0);

insert into hrm.pay_result_lines
select r.*
from load_runs lr
cross join load_paid p
join hrm.pay_results tr on tr.pay_run_id = '{{history_run}}'::uuid and tr.employment_id = p.template_id
join hrm.pay_result_lines t on t.result_id = tr.id,
lateral jsonb_populate_record(null::hrm.pay_result_lines, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:rl:' || lr.month || ':' || p.g || ':' || t.id)::uuid, 'result_id', md5('{{seed}}:rs:' || lr.month || ':' || p.g)::uuid,
    'pay_period_id', lr.period_id, 'employment_id', p.employment_id)) r
where not (lr.run_id = '{{history_run}}'::uuid and p.g < 0);
