-- S1.52 load generator, step 1: people, employments, their events, assignments, pay, payout accounts and leave balances, as copies of the rows the real
-- services wrote for the template employee of the copy's shift (every column as the application writes it), with new keys and the varied values.
insert into hrm.persons
select r.*
from load_people p
join hrm.employments te on te.id = p.template_id
join hrm.persons t on t.id = te.person_id,
lateral jsonb_populate_record(null::hrm.persons, to_jsonb(t) || jsonb_build_object(
    'id', p.person_id, 'person_no', 'LP' || lpad(p.g::text, 6, '0'), 'first_name', 'Load', 'last_name', 'Person ' || p.g,
    'gender', case when p.g % 3 = 0 then 'female' else 'male' end,
    'date_of_birth', date '{{anchor}}' - (7300 + pg_temp.h('{{seed}}:d:' || p.g) % 14600))) r;

insert into hrm.employments
select r.*
from load_people p
join hrm.employments t on t.id = p.template_id,
lateral jsonb_populate_record(null::hrm.employments, to_jsonb(t) || jsonb_build_object(
    'id', p.employment_id, 'person_id', p.person_id, 'employee_no', p.employee_no, 'user_ref', null, 'previous_employment_id', null)) r;

insert into hrm.employment_events
select r.*
from load_people p
join hrm.employment_events t on t.employment_id = p.template_id,
lateral jsonb_populate_record(null::hrm.employment_events, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:v:' || p.g || ':' || t.id)::uuid, 'employment_id', p.employment_id)) r;

insert into hrm.employment_assignments
select r.*
from load_people p
join hrm.employment_assignments t on t.employment_id = p.template_id,
lateral jsonb_populate_record(null::hrm.employment_assignments, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:a:' || p.g || ':' || t.id)::uuid, 'employment_id', p.employment_id,
    'event_id', md5('{{seed}}:v:' || p.g || ':' || t.event_id)::uuid,
    'org_unit_id', ('{{units}}'::uuid[])[p.unit_idx],
    'manager_employment_id', case when p.g between {{inbox_from}} and {{inbox_to}} then '{{manager}}'::uuid else null end)) r;

insert into hrm.compensation_assignments
select r.*
from load_people p
join hrm.compensation_assignments t on t.employment_id = p.template_id,
lateral jsonb_populate_record(null::hrm.compensation_assignments, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:c:' || p.g || ':' || t.id)::uuid, 'employment_id', p.employment_id,
    'event_id', case when t.event_id is null then null else md5('{{seed}}:v:' || p.g || ':' || t.event_id)::uuid end)) r;

insert into hrm.compensation_lines
select r.*
from load_people p
join hrm.compensation_assignments c on c.employment_id = p.template_id
join hrm.compensation_lines t on t.assignment_id = c.id,
lateral jsonb_populate_record(null::hrm.compensation_lines, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:l:' || p.g || ':' || t.id)::uuid, 'assignment_id', md5('{{seed}}:c:' || p.g || ':' || c.id)::uuid,
    'amount', case when t.component_id = '{{basic}}'::uuid then p.basic_amount else t.amount end)) r;

-- Each copy's account has blind indexes of its own, so no two employees share an account (no duplicate flag).
insert into hrm.employee_bank_accounts
select r.*
from load_people p
join hrm.employee_bank_accounts t on t.employment_id = p.template_id,
lateral jsonb_populate_record(null::hrm.employee_bank_accounts, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:k:' || p.g || ':' || t.id)::uuid, 'employment_id', p.employment_id,
    'iban_hmac', '\x' || md5('{{seed}}:i:' || p.g),
    'account_number_hmac', case when t.account_number_hmac is null then null else '\x' || md5('{{seed}}:n:' || p.g) end)) r;

insert into hrm.leave_ledger
select r.*
from load_people p
join hrm.leave_ledger t on t.employment_id = p.template_id,
lateral jsonb_populate_record(null::hrm.leave_ledger, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:q:' || p.g || ':' || t.id)::uuid, 'employment_id', p.employment_id,
    'quantity', t.quantity + pg_temp.h('{{seed}}:q:' || p.g) % 10)) r;
